using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using AbxrLib.Runtime.Core;
using AbxrLib.Runtime.Core.UI;
using AbxrLib.Runtime.Services.Pairing;
using AbxrLib.Runtime.Services.Platform;
using AbxrLib.Runtime.Services.Transport;
using AbxrLib.Runtime.Types;
using Newtonsoft.Json;
using UnityEngine;
using UnityEngine.Networking;

namespace AbxrLib.Runtime.Services.Auth
{
    public class AbxrAuthService : IAbxrAuthBridge
    {
        // ── Callbacks ────────────────────────────────────────────────
        /// <summary>
        /// Invoked when authentication needs user input (e.g. PIN or username).
        /// Handler receives (type, prompt, domain, error). Show your UI; when the user submits, call the subsystem's SubmitInput (exposed as Abxr.OnInputSubmitted).
        /// For OnInputRequested only one handler is allowed at a time; use assignment (=), not subscribe (+=).
        /// </summary>
        public Action<string, string, string, string> OnInputRequested;
        public Action OnSucceeded;
        public Action<string> OnFailed;
        /// <summary>A failure that is an expected state, not a fault (no organization identity, a suspended pairing). Reported without an error log.</summary>
        internal Action<string> OnFailedQuietly;

        // OnAuthCompleted reasons for passcode pairing (SDK-59 RFC D2, §07). Display text, not identifiers.
        internal const string NoIdentityMessage = "No organization identity";
        internal const string AccessSuspendedMessage = "Access suspended";
        internal const string PairingRevokedMessage = "Pairing revoked";
        /// <summary>lib-backend's error for an instance token with no live instance behind it.</summary>
        internal const string InvalidInstanceTokenError = "Invalid AppInstanceToken";

        /// <summary>
        /// Fired only when the re-auth triggered by SetUserData (authMechanism type=custom) completes. Not fired for normal session auth.
        /// Subsystem forwards to Abxr.OnUserDataSyncCompleted. Do not add to public documentation.
        /// </summary>
        internal Action<bool, string> OnUserDataSyncCompleted;

        // ── Public state ─────────────────────────────────────────────
        public bool Authenticated { get; private set; }
        public AuthResponse ResponseData { get; private set; } = new();

        /// <summary>
        /// This session's device sign-in got a token, which proves the connection. The PIN or email step may still be open:
        /// <see cref="Authenticated"/> waits for it, but replaying earlier sessions doesn't need it.
        /// </summary>
        internal bool DeviceSignedIn => !string.IsNullOrEmpty(ResponseData?.Token) && !string.IsNullOrEmpty(ResponseData?.Secret);

        // ── Constants ────────────────────────────────────────────────
        private const float ReAuthPollSeconds = 60f;
        private const int ReAuthThresholdSeconds = 120;
        /// <summary>Cap for the device-auth retry wait, which doubles from sendRetryIntervalSeconds after each transient failure.</summary>
        private const int MaxAuthRetryIntervalSeconds = 60;
        private static readonly WaitForSeconds ReAuthWait = new WaitForSeconds(ReAuthPollSeconds);

        // ── Internal state ───────────────────────────────────────────
        private readonly AuthPayload _payload;
        /// <summary>Runtime auth values: loaded from Configuration then updated by GetArborData, GetQueryData, intent, SetOrgId/SetAuthSecret. Holds authMechanism (from GET config when not already set, or set by tests); copied to _authMechanism so we can mutate prompt for user input.</summary>
        private readonly RuntimeAuthConfig _runtimeAuth = new RuntimeAuthConfig();
        /// <summary>Working copy of _runtimeAuth.authMechanism for this session; prompt is temporarily set to user input in KeyboardAuthenticate. All code uses this.</summary>
        private AuthMechanism _authMechanism;
        private DateTime _tokenExpiry = DateTime.MinValue;
        private bool _inputRequestPending;
        /// <summary>True when the API rejected our credentials (401/403 or explicit error). No further auth attempts this session; Authenticate() will no-op and report failure.</summary>
        private bool _credentialsRejectedByApi;
        private bool _appTokenAsOrgTokenLogged;

        /// <summary>True when OnInputRequested was invoked and we are waiting for the app to call SubmitInput (OnInputSubmitted). Used so clients can show/hide QR-for-auth UI via IsQRScanForAuthAvailable() without tracking state themselves.</summary>
        internal bool IsInputRequestPending => _inputRequestPending;
        /// <summary>True from a sign-in submit until its answer arrives, while the UI shows Processing. IsInputRequestPending is already false then.</summary>
        internal bool IsUserAuthSubmitInFlight { get; private set; }
        
        private bool _stopping;
        private bool _attemptActive;
        internal bool IsAuthenticationAttemptActive => _attemptActive;
        /// <summary>Set while AuthSucceeded raises OnAuthCompleted(true), when it syncs user data right after.</summary>
        private bool _userDataSyncStarting;
        /// <summary>
        /// A sign-in is out, or about to start, that may name the session's user: an attempt, SetUserData's sync, the sync of
        /// user data set before the session signed in, or a token refresh. User-scope storage waits for its answer.
        /// </summary>
        internal bool UserMayStillBeNamed => _attemptActive || _userDataSyncStarting;
        /// <summary>Bumped when the session is cleared (EndSession, StartNewSession). An auth coroutine remembers the value it started
        /// under and, once it changes, stops without applying its result or reporting, since that session no longer exists.</summary>
        private int _sessionGeneration;
        private bool _isAuthStarted;
        /// <summary>True after <see cref="Authenticate"/> has scheduled <c>AuthenticateCoroutine</c> at least once this process; never cleared in production. Use to gate one-time configuration before auth.</summary>
        internal bool HasAuthenticationStarted => _isAuthStarted;
        /// <summary>Testing only. Clears <see cref="HasAuthenticationStarted"/> so tests can run multiple auth scenarios in one session.</summary>
        internal void ResetAuthStartedForTesting() => _isAuthStarted = false;
        /// <summary>
        /// True once an <see cref="Authenticate"/> attempt has run, whatever came of it (signed in, failed, ended quietly).
        /// An auth handoff delivered before that is applied by the first attempt; one delivered after starts a new session.
        /// </summary>
        internal bool HasAttemptedAuthentication { get; private set; }
        /// <summary>Testing only. Tests that invoke <see cref="OnInputRequested"/> directly bypass the request bookkeeping; this restores it.</summary>
        internal void SetInputRequestPendingForTesting(bool pending) => _inputRequestPending = pending;
        internal void SetUserAuthSubmitInFlightForTesting(bool inFlight) => IsUserAuthSubmitInFlight = inFlight;
        private Coroutine _reAuthCoroutine;
        private Coroutine _retryCoroutine;
        private Dictionary<string, string> _userData;
        /// <summary>True while the auth request is from SetUserData re-auth; ensures we send type=custom with userData instead of current _authMechanism (e.g. email).</summary>
        private bool _setUserDataReAuthActive;

        /// <summary>Set when user auth was satisfied by MDM SSO + access token JWT before <see cref="AuthSucceeded"/> so JWT is not merged twice.</summary>
        private bool _ssoUserDataMergedBeforeAuthSucceeded;

        private readonly MonoBehaviour _runner;
        private readonly ArborMdmClient _ArborMdmClient;
        private Func<IAbxrTransport> _getTransport;
        /// <summary>Passcode pairing (SDK-60). Null when nothing attached it; identity then works as it did before pairing.</summary>
        private IPairedCredential _pairing;
        /// <summary>The app instance the current attempt authenticates as, in paired mode. Null otherwise.</summary>
        private string _pairedInstanceId;
        
        private const string DeviceIdKey = "abxrlib_device_id";
        
        // Store entered email/text value for email and text auth methods
        private string _enteredAuthValue;
        
        // Auth handoff for external launcher apps
        private bool _sessionUsedAuthHandoff;
        private string _returnToPackage;
        /// <summary>True when a valid auth_handoff was parsed; AuthenticateCoroutine skips device AuthRequestCoroutine and completes after GET config (same as normal flow).</summary>
        private bool _deviceAuthDeferredByHandoff;
        /// <summary>True while identity settles for an attempt that read a valid auth_handoff, which it applies after validation.</summary>
        private bool _authHandoffPending;
        /// <summary>The handed-over session, kept until AuthenticateCoroutine gives it to the transport.</summary>
        private string _handoffSessionJson;
        /// <summary>True when this attempt was let through on the handed-over session alone, with nothing to run device auth with.</summary>
        private bool _attemptAdmittedByHandoff;
        /// <summary>The launcher's session id, for a session adopted from a handoff (<see cref="HandoffSessionId"/>).</summary>
        private string _handoffSessionId;
        /// <summary>The token a handoff carried, to tell whether the session still runs on it (<see cref="TokenIsTheLaunchers"/>).</summary>
        private string _handoffToken;

        /// <summary>
        /// True when this session came from an auth handoff, and while an attempt that read one settles identity. The
        /// subsystem keeps recording for it while the app is unpaired, since the launcher's session is the opt-in (SDK-80).
        /// </summary>
        internal bool HasAuthHandoff => _sessionUsedAuthHandoff || _authHandoffPending;

#if UNITY_WEBGL && !UNITY_EDITOR
        /// <summary>WebGL: pre-filled assessment PIN from org token JWT claim <c>pin</c> (preferred) or from <c>assessment_pin</c>/<c>assessmentPin</c> URL query. When set, GET config can be overridden to assessmentPin and the first user-auth attempt auto-submits this value.</summary>
        private string _webglQueryAssessmentPin;
        /// <summary>After one auto-submit from <see cref="_webglQueryAssessmentPin"/>, further attempts use the normal PIN prompt (retry flow).</summary>
        private bool _webglUrlPinAutoSubmitAttempted;
#endif

        /// <summary>
        /// True only when we completed authentication via ArborInsightsClient this session.
        /// Set once when auth succeeds through the service transport. Used only to skip re-auth polling
        /// (ReAuthPollCoroutine) when the service handles re-auth; data routing is via the transport, not this flag.
        /// </summary>
        private bool _usedArborInsightsClientForSession = false;

        /// <summary>
        /// True when this session authenticated via ArborInsightsClient. When true, re-auth polling is skipped
        /// (the service handles token refresh). Data/events/telemetry/storage routing is via the current transport.
        /// </summary>
        public bool UsingArborInsightsClientForData() => _usedArborInsightsClientForSession;

        /// <summary>When true, Authenticate() skips LoadRuntimeAuthFromConfig() and uses the already-set _runtimeAuth (set via SetRuntimeAuthForTesting). Testing only.</summary>
        private bool _useInjectedRuntimeAuthForTesting;

        public AbxrAuthService(MonoBehaviour coroutineRunner, ArborMdmClient ArborMdmClient)
        {
            _runner = coroutineRunner;
            _ArborMdmClient = ArborMdmClient;

            _payload = new AuthPayload
            {
                partner = "none",
                deviceId = SystemInfo.deviceUniqueIdentifier,
                sessionId = Guid.NewGuid().ToString(),
                osVersion = SystemInfo.operatingSystem,
                appVersion = Application.version,
                unityVersion = Application.unityVersion,
                abxrLibType = "unity",
                abxrLibVersion = AbxrLibVersion.Version
            };
            
            GetConfigData();
#if UNITY_ANDROID && !UNITY_EDITOR
            GetArborData();
            if (_runtimeAuth.useAppTokens && string.IsNullOrEmpty(_runtimeAuth.orgToken))
            {
                string orgTokenIntent = Utils.GetAndroidIntentParam("org_token");
                if (!string.IsNullOrEmpty(orgTokenIntent))
                {
                    _runtimeAuth.orgToken = orgTokenIntent;
                    _runtimeAuth.CopyAuthFieldsTo(_payload);
                }
            }
#elif UNITY_WEBGL && !UNITY_EDITOR
            GetQueryData();
            _payload.deviceId = GetOrCreateDeviceId();
#elif (UNITY_STANDALONE_WIN || UNITY_STANDALONE_OSX) && !UNITY_EDITOR
            GetQueryData();
#endif
            SetSessionData();

            // Do not block on ArborInsightsClient here: bind is started before this constructor runs,
            // and auth waits for service ready in a coroutine so the scene can load without lag.
        }

        internal void SetTransportGetter(Func<IAbxrTransport> getter) => _getTransport = getter;

        internal void SetPairedCredential(IPairedCredential pairing) => _pairing = pairing;

        /// <summary>The org settings an offline launch needs (offline RFC D4, D7). Null when nothing attached it.</summary>
        private OfflineSettingsCache _offlineSettings;
        internal void SetOfflineSettings(OfflineSettingsCache settings) => _offlineSettings = settings;

        /// <summary>Raised when GET config arrives, with the config as received, so the subsystem can apply the org's telemetry setting.</summary>
        internal Action<ConfigPayload> OnConfigReceived;

        /// <summary>
        /// Raised instead of <see cref="OnSucceeded"/> when a session that already reported success offline (a cached email or
        /// text sign-in) finishes signing in online, so the app doesn't hear OnAuthCompleted(true) twice.
        /// </summary>
        internal Action OnSucceededAfterOfflineSignIn;

        internal const string PinNeedsConnectionMessage = "A connection is needed to sign in with a PIN.";

        /// <summary>The app, org and paired instance this session signs in as: the offline settings cache's key.</summary>
        private string _identityKey;
        internal string IdentityKeyForTesting => _identityKey;
        /// <summary>The offline sign-in prompt is open: the next submit is saved, not sent.</summary>
        private bool _offlinePromptPending;
        /// <summary>This session reported OnAuthCompleted(true) from an offline sign-in, which the online sign-in completes later.</summary>
        private bool _offlineSignInReported;
        /// <summary>The offline sign-in was skipped (guest access), so the online one skips the prompt too.</summary>
        private bool _offlineSignInSkipped;
        /// <summary>What SetUserData added before the session signed in online, synced once it does.</summary>
        private Dictionary<string, string> _offlineUserData;
        /// <summary>The session's device authentication hasn't finished: its first request is out, or it's retrying offline.</summary>
        private bool _deviceAuthPending;
        /// <summary>StartNewSession scheduled this session's sign-in for a later frame, while pairing resolves.</summary>
        private bool _signInScheduled;

        /// <summary>
        /// The org ID the backend returned for this session's sign-in or handoff (SDK-106). Until the session signs in online,
        /// the one the last online sign-in as this identity returned, so an offline launch or a re-auth has it too. Null when
        /// neither has one, once signed in online without one (a backend from before SDK-100 or a launcher before 3.1 didn't
        /// say), and once the instance it signed in as is revoked.
        /// </summary>
        internal string SignInOrgId
        {
            get
            {
                if (_signInOrgIdRevoked) return null;
                string orgId = ResponseData?.OrgId;
                if (!string.IsNullOrEmpty(orgId)) return orgId;
                if (Authenticated) return null;
                string cached = _offlineSettings?.Get(_identityKey)?.orgId;
                return string.IsNullOrEmpty(cached) ? null : cached;
            }
        }

        private bool _signInOrgIdRevoked;

        /// <summary>
        /// The instance this session signed in as was revoked, here or by a replay: its org ID is no longer GetOrgId()'s, though
        /// the session runs on until its next attempt (SDK-106).
        /// </summary>
        internal void DropRevokedSignInOrgId() => _signInOrgIdRevoked = true;

        /// <summary>The App Token a pairing redeem proves the build with. Empty in legacy (app id) mode, which can't pair.</summary>
        internal string AppTokenForPairing => _runtimeAuth.useAppTokens ? _runtimeAuth.appToken ?? "" : "";

        // ── Public API ───────────────────────────────────────────────
        
        /// <param name="clearStateFirst">If true (default), clears auth state before running. If false, caller has already cleared and set session (e.g. StartNewSession).</param>
        public void Authenticate(bool clearStateFirst = true)
        {
            _signInScheduled = false;
            if (_stopping || _attemptActive) return;
            if (_credentialsRejectedByApi)
            {
                Logcat.Warning("Authentication was rejected by the API. No further auth attempts will be made this session; app will run without data collection.");
                OnFailed?.Invoke("Authentication was rejected by the API. No further attempts will be made.");
                return;
            }
            _attemptActive = true;
            HasAttemptedAuthentication = true;
            StopReAuthPolling();
            if (clearStateFirst)
                ClearAuthenticationState();
            // Set again once this attempt has an identity. One that ends without one leaves nothing for SignInOrgId to read.
            _identityKey = null;
            _signInOrgIdRevoked = false;

            // Load runtime auth from Configuration, then apply GetArborData/GetQueryData/intent so runtime config reflects all sources.
            // When tests inject runtime auth, skip loading from Configuration so the injected values are used.
            if (!_useInjectedRuntimeAuthForTesting)
                LoadRuntimeAuthFromConfig();

            // GetArborData() no-ops when ArborMdmClient is not available; when available it applies device/org from MDM.
            GetArborData();

            // Apply Abxr.SetOrgId/SetAuthSecret/SetDeviceId into runtime auth (after config load so overrides win; after GetArborData so MDM can have set org token first).
            ApplyAbxrOverridesToRuntimeAuth();

            // When using app tokens with no org token yet, build dynamic org token from overrides (SetOrgId/SetAuthSecret) or from MDM (already set in GetArborData). Same logic as GetArborData but for when MDM is not connected—overrides supply orgId and authSecret (fingerprint) to sign the JWT.
            if (_runtimeAuth.useAppTokens && string.IsNullOrEmpty(_runtimeAuth.orgToken) && !string.IsNullOrEmpty(_runtimeAuth.orgId) && !string.IsNullOrEmpty(_runtimeAuth.authSecret))
            {
                try
                {
                    string dynamicToken = Utils.BuildOrgTokenDynamic(_runtimeAuth.orgId, _runtimeAuth.authSecret);
                    if (!string.IsNullOrEmpty(dynamicToken))
                        _runtimeAuth.orgToken = dynamicToken;
                }
                catch (Exception ex)
                {
                    Logcat.Error($"BuildOrgTokenDynamic from overrides failed: {ex.Message}");
                }
            }

#if UNITY_ANDROID && !UNITY_EDITOR
            if (_runtimeAuth.useAppTokens && string.IsNullOrEmpty(_runtimeAuth.orgToken))
            {
                string orgTokenIntent = Utils.GetAndroidIntentParam("org_token");
                if (!string.IsNullOrEmpty(orgTokenIntent))
                    _runtimeAuth.orgToken = orgTokenIntent;
            }
#elif UNITY_WEBGL && !UNITY_EDITOR
            GetQueryData();
#elif (UNITY_STANDALONE_WIN || UNITY_STANDALONE_OSX) && !UNITY_EDITOR
            GetQueryData();
#endif
            // Last, so every source above wins: a Development build with no org signs in as the org that owns the app (SDK-85).
            // That is an org credential, so a Development build never pairs. Said once per launch: the sign-in that
            // follows looks like any other, including when an org id was set without its secret.
            if (_runtimeAuth.UseAppTokenAsOrgTokenInDevelopment() && !_appTokenAsOrgTokenLogged)
            {
                _appTokenAsOrgTokenLogged = true;
                Logcat.Info("No organization was supplied, so this Development build is using the App Token as the " +
                            "Organization Token: it reports to the organization that owns the app.");
            }

            // Auth handoff (intent / CLI / test inject). Read before the pairing gate, since a launcher's session is an identity
            // too (SDK-80), and applied after validation. Only a session with a token stands in for an identity.
            string handoff = TakeAuthHandoffSession(out bool handoffHasToken);
            bool identified;
            _authHandoffPending = handoffHasToken;
            try { identified = ApplyPairingIdentity(); }
            finally { _authHandoffPending = false; }
            if (!identified) return;

            // Paired mode has no org credential by design, and neither does an app let through on a handed-off session
            // alone; the app side is still checked.
            bool admittedByHandoff = handoffHasToken && _pairedInstanceId == null && !_runtimeAuth.HasOrgCredential();
            _attemptAdmittedByHandoff = admittedByHandoff;
            var validationError = _pairedInstanceId != null || admittedByHandoff
                ? _runtimeAuth.IsValid() : _runtimeAuth.IsValidToSend();
            if (validationError != null)
            {
                _attemptActive = false;
                OnFailed?.Invoke(validationError);
                return;
            }
            _runtimeAuth.CopyAuthFieldsTo(_payload);
            // Offline RFC D8: the title the session started with, so a replay days later files it under that name. A paired
            // headset's name lives in the Portal and isn't sent.
            string deviceTitle = _pairedInstanceId == null ? Abxr.GetDeviceTitle() : null;
            _payload.deviceTitle = string.IsNullOrEmpty(deviceTitle) ? null : deviceTitle;
            _identityKey = OfflineSettingsCache.KeyOf(_payload);

            // On success, session is loaded and AuthenticateCoroutine skips device auth but still runs GET config.
            if (handoff != null)
            {
                Logcat.Info("Processing authentication handoff from external launcher");
                if (!ParseAuthResponse(handoff, true))
                {
                    Logcat.Warning("auth_handoff was present but the session could not be applied; continuing with device authentication.");
                    if (admittedByHandoff)
                    {
                        EndWithoutHandoffIdentity();
                        return;
                    }
                }
            }

            // Use runtime auth mechanism for the device authentication request (e.g. test-injected type=none so backend gets auth_mechanism and does not require PIN).
            _authMechanism = _runtimeAuth.authMechanism != null ? CopyAuthMechanism(_runtimeAuth.authMechanism) : new AuthMechanism();

            _isAuthStarted = true;
            _runner.StartCoroutine(AuthenticateCoroutine());
        }

        /// <summary>
        /// Puts this attempt in the launch's identity mode (SDK-59 RFC §03). An org credential from the sources above wins,
        /// then a stored pairing, then nothing, which is quiet (D2). Settled on the launch's first attempt and held after
        /// that, so a late ArborXR client or SetOrgId takes effect next launch and one launch never sends as two identities.
        /// An auth handoff stands in for nothing: the app stays unpaired and adopts the launcher's session (SDK-80).
        /// False when the attempt ends here, already reported.
        /// </summary>
        private bool ApplyPairingIdentity()
        {
            _pairedInstanceId = null;
            _payload.appInstanceToken = null;
            _payload.priorAppInstanceId = null;
            if (_pairing == null) return true;

            _pairing.SettleIdentity(otherIdentityWins: _runtimeAuth.HasOrgCredential());
            switch (_pairing.State)
            {
                case Abxr.PairingState.Managed:
                    // A migration later can link this install's paired data to the MDM device (decision 7).
                    if (_pairing.TryGetStored(out _, out string priorInstanceId))
                        _payload.priorAppInstanceId = priorInstanceId;
                    return true;
                case Abxr.PairingState.Paired:
                    if (_pairing.IsSuspendedForSession)
                    {
                        // Still this identity, so GetOrgId() keeps answering from its cache (SDK-106). The key a sign-in would use.
                        if (_runtimeAuth.useAppTokens && _pairing.TryGetStored(out string heldToken, out string heldInstanceId))
                            _identityKey = OfflineSettingsCache.KeyOf(new AuthPayload
                                { appToken = _runtimeAuth.appToken, appInstanceToken = heldToken, deviceId = heldInstanceId });
                        return EndQuietly(AccessSuspendedMessage);
                    }
                    if (!_runtimeAuth.useAppTokens || !_pairing.TryGetStored(out string token, out string instanceId))
                        return EndQuietly(NoIdentityMessage);
                    // The instance is the identity, and its id is the device id. An org token a late ArborXR client
                    // supplied doesn't ride along.
                    _runtimeAuth.orgToken = null;
                    _runtimeAuth.deviceId = instanceId;
                    _payload.appInstanceToken = token;
                    _pairedInstanceId = instanceId;
                    return true;
                default:
                    // Unpaired, or pairing right now. A missing or malformed App Token, or a production_custom build
                    // without its org credential, is a misconfiguration rather than a store install, so it keeps the
                    // validation error.
                    if (_runtimeAuth.buildType == "production_custom" || _runtimeAuth.IsValid() != null) return true;
                    if (!_authHandoffPending) return EndQuietly(NoIdentityMessage);
                    // The launcher's session is the identity. An org token that arrived after the launch settled still
                    // doesn't ride along, since a SetUserData re-auth or an onward handoff would send it.
                    _runtimeAuth.orgToken = null;
                    return true;
            }
        }

        private bool EndQuietly(string message)
        {
            _attemptActive = false;
            OnFailedQuietly?.Invoke(message);
            return false;
        }

        /// <summary>
        /// Ends an attempt let through on a handed-over session alone once that session can't be applied: there is nothing to
        /// run device authentication with.
        /// </summary>
        private void EndWithoutHandoffIdentity()
        {
            if (_pairing != null)
            {
                EndQuietly(NoIdentityMessage);
                return;
            }
            _attemptActive = false;
            OnFailed?.Invoke(_runtimeAuth.IsValidToSend() ?? NoIdentityMessage);
        }

        public void SetSessionId(string sessionId) => _payload.sessionId = sessionId;

        /// <summary>The session records are filed under. Null between a cleared session and the next sign-in attempt.</summary>
        internal string SessionId => _payload.sessionId;

        // ── Offline queue (offline RFC) ──────────────────────────────

        /// <summary>True once this session finished signing in online, so the backend already knows its user.</summary>
        private bool _signedInOnline;

        /// <summary>
        /// True from when the org's PIN, email or text sign-in waits for an answer (its prompt opened, or offline with a
        /// cached PIN policy) until the session signs in. A session that ends first with no user the app named isn't
        /// replayed (offline RFC D7), as 3.0 sent nothing before sign-in.
        /// </summary>
        private bool _userAuthPending;

        /// <summary>
        /// True once a PIN, email or text answer went out for this session. If the session ends before the answer comes back,
        /// the backend may have taken it, so the replay signs in device-only first and keeps the session only if it has a user.
        /// </summary>
        private bool _userAuthSubmitted;

        /// <summary>An email or text answer that's out and hasn't come back yet, saved as the session's login meanwhile.</summary>
        private string _submittedAnswer;

        /// <summary>The backend refused the last single-attempt request (IsCredentialRejection), not a lost connection or a server error.</summary>
        private bool _lastSingleRequestRefused;

        private void MarkUserAuthPending()
        {
            if (_userAuthPending) return;
            _userAuthPending = true;
            SaveSignIn();
        }

        /// <summary>
        /// Offline with a cached PIN policy. Online, an MDM SSO identity would skip the PIN and name the session's user, so its
        /// claims are saved with the session for the replay to name the same user. Otherwise the session waits on a PIN.
        /// </summary>
        private void WaitForThePinOffline()
        {
            if (!SsoIdentitySkipsTheSignIn())
            {
                MarkUserAuthPending();
                return;
            }
            _userData ??= new Dictionary<string, string>();
            if (MergeSsoAccessTokenIntoUserData(_userData)) SaveSignIn();
        }

        /// <summary>
        /// Saves the live session's sign-in without credentials, so the session can be signed in again if it ends before
        /// its records are sent: at session start, on a login answer, on SetUserData, when the sign-in waits on an answer,
        /// after device auth, and in AuthSucceeded.
        /// </summary>
        private void SaveSignIn()
        {
            if (string.IsNullOrEmpty(_payload.sessionId)) return;
            // A session a launcher handed over uploads under the launcher's token, and this app can't sign that session in
            // again. With no sign-in saved, what it hasn't sent when it ends is dropped, as in 3.0, instead of replaying
            // under this app's session ID as a session of its own.
            if (_sessionUsedAuthHandoff) return;
            var transport = _getTransport?.Invoke();
            if (transport == null || transport.IsServiceTransport) return;
            string login = !string.IsNullOrEmpty(_enteredAuthValue) ? _enteredAuthValue : _submittedAnswer;
            bool hasLogin = !string.IsNullOrEmpty(login) && (_authMechanism?.type == "email" || _authMechanism?.type == "text");
            // A sign-in answer replaces _userData with the backend's, so user data set offline that AuthSucceeded hasn't
            // synced yet is kept from _offlineUserData.
            var userData = _userData != null ? new Dictionary<string, string>(_userData) : null;
            if (_offlineUserData != null)
            {
                userData ??= new Dictionary<string, string>();
                foreach (var kvp in _offlineUserData) userData[kvp.Key] = kvp.Value;
            }
            transport.SaveSignIn(new SavedSignIn
            {
                payload = SavedSignIn.WithoutCredentials(_payload),
                loginType = hasLogin ? _authMechanism.type : null,
                loginValue = hasLogin ? login : null,
                userData = userData,
                signedInOnline = _signedInOnline,
                userAuthPending = _userAuthPending,
                userAuthSubmitted = _userAuthSubmitted,
                userNamedByApp = SavedSignIn.NamesAUser(_offlineUserData),
                appKey = SavedSignIn.AppKeyOf(_payload),
                orgKey = SavedSignIn.OrgKeyOf(_payload),
                instanceKey = SavedSignIn.InstanceKeyOf(_payload)
            });
        }

        /// <summary>The live session's credentials, for signing an earlier session in again. Null before anything was sent.</summary>
        internal AuthPayload CredentialsForReplay()
        {
            if (string.IsNullOrEmpty(_payload.appToken) && string.IsNullOrEmpty(_payload.appId)) return null;
            return new AuthPayload
            {
                appId = _payload.appId,
                orgId = _payload.orgId,
                authSecret = _payload.authSecret,
                appToken = _payload.appToken,
                orgToken = _payload.orgToken,
                appInstanceToken = _payload.appInstanceToken,
                buildType = _payload.buildType,
                deviceId = _payload.deviceId
            };
        }

        /// <summary>lib-backend's revoked-instance 401, while paired. A replayed sign-in can find a revoke first.</summary>
        internal bool IsPairedInstanceRevoked(AuthTransportResult result) =>
            _pairedInstanceId != null && result.StatusCode == 401 && IsInstanceTokenRejection(result.Body);

        /// <summary>A replayed sign-in found the instance revoked: the same as device auth finding it (the pairing service drops the queue).</summary>
        internal void RevokePairingFromReplay()
        {
            if (_pairedInstanceId == null) return;
            Logcat.Warning("A replayed offline session found this app instance revoked.");
            _pairing?.Revoke(_pairedInstanceId);
        }

        /// <summary>
        /// True while a handed-over session still runs on the launcher's token. Once this app has signed in itself (SetUserData's
        /// sign-in), the token and the backend session are its own.
        /// </summary>
        private bool TokenIsTheLaunchers =>
            _sessionUsedAuthHandoff && !string.IsNullOrEmpty(_handoffToken) && ResponseData?.Token == _handoffToken;

        /// <summary>
        /// The live token stopped working mid-session (a 401 on upload). Signs the same session in again from this device,
        /// without reporting to the app. A launcher's token can't be renewed from here, so that session signs in as this app.
        /// </summary>
        internal void RefreshSessionToken()
        {
            if (!Authenticated || _stopping || _attemptActive) return;
            if (TokenIsTheLaunchers)
            {
                // Signing the session ID this app holds in from the device would start a session of its own with no user.
                // Sign in as this app instead, as when the launcher's token nears expiry (ReAuthPollCoroutine).
                Logcat.Info("The session handed over by the launcher got a 401, and this app can't renew it. Re-authenticating.");
                Authenticate();
                return;
            }
            _attemptActive = true;
            _runner.StartCoroutine(CoRefreshSessionToken());
        }

        private IEnumerator CoRefreshSessionToken()
        {
            // No sign-in type and no user data: lib-backend keeps the session's user on a re-sign-in from the same device
            // (INS-527). A custom sign-in would name the user again from the user data, which hashes a PIN session's LMS user
            // ID and drops the user when the org keeps no PII.
            yield return AuthRequestCoroutine((success, errorMsg) =>
            {
                _attemptActive = false;
                if (!success) Logcat.Warning($"Couldn't refresh the session's token: {errorMsg}");
            }, withRetry: false, deviceOnly: true);
        }

        /// <summary>
        /// Submit user input when there is an outstanding OnInputRequested. Called by subsystem (Abxr.OnInputSubmitted).
        /// If no input was requested, this is a no-op. Empty input isn't checked here: it goes to the backend like any other value,
        /// and a rejected entry re-invokes OnInputRequested with an error.
        /// </summary>
        public void SubmitInput(string input)
        {
            if (!_inputRequestPending)
            {
                Logcat.Warning("OnInputSubmitted was ignored: no input request is pending. Call OnInputSubmitted only once, after OnInputRequested has been invoked.");
                return;
            }

            if (input == "**skip**")
            {
                _inputRequestPending = false;
                Logcat.Warning("Skipping user authentication.");
                AbxrUi.AuthUi?.Hide();
                if (_offlinePromptPending) CompleteOfflineSignIn(null);
                else AuthSucceeded();
                return;
            }
            
            _inputRequestPending = false;
            if (_offlinePromptPending) CompleteOfflineSignIn(input);
            else KeyboardAuthenticate(input);
        }
        
        private void RequestKeyboardInput(bool firstAttempt = true, bool online = false)
        {
            if (online) _offlinePromptPending = false;
            _inputRequestPending = true;
            MarkUserAuthPending();
            OnInputRequested?.Invoke(_authMechanism.type, _authMechanism.prompt, _authMechanism.domain, firstAttempt ? "" : "Authentication Failed");
        }
        
        /// <summary>
        /// <see cref="IAbxrAuthBridge"/>: what the world-space UI calls when the user submits a value. Named for the
        /// caller's world rather than the keyboard's, since the UI is optional and may not be a keyboard at all.
        /// </summary>
        public void SubmitAuthInput(string input)
        {
            // Like SubmitInput: only an outstanding request takes input, so a scan finishing after the session moved on
            // (or during a submit already in flight) doesn't start a second request.
            if (!_inputRequestPending)
            {
                Logcat.Warning("A scanned code was ignored: no sign-in input request is pending.");
                SetInputSource("user"); // the scanner set QRlms for this submit
                return;
            }
            _inputRequestPending = false;
            if (_offlinePromptPending) CompleteOfflineSignIn(input);
            else KeyboardAuthenticate(input);
        }

        /// <summary>
        /// Offline RFC D7: device auth can't reach the backend, and the org's last config asked for an email or text sign-in.
        /// The person signs in now; the answer is saved with the session and sent once online. A cached PIN policy can't
        /// work this way, since a PIN is checked by the backend and never saved.
        /// </summary>
        private bool TryStartOfflineSignIn()
        {
            // WebGL stays online-only, as in 3.0: nothing it records offline outlives the page.
            if (_offlineSettings == null || !_offlineSettings.IsPersistent) return false;
            var mechanism = _offlineSettings?.Get(_identityKey)?.authMechanism;
            string type = mechanism?.type ?? "";
            if (type != "email" && type != "text") return false;
            _authMechanism = CopyAuthMechanism(mechanism);
            _offlinePromptPending = true;
            Logcat.Info($"Offline: signing in with the {type} sign-in this organization used last. It's sent when the device is online.");
            RequestKeyboardInput();
            return true;
        }

        /// <summary>The cached policy is a PIN, which needs a connection.</summary>
        private bool CachedPolicyIsPin()
        {
            if (_offlineSettings == null || !_offlineSettings.IsPersistent) return false;
            string type = _offlineSettings?.Get(_identityKey)?.authMechanism?.type ?? "";
            return string.Equals(type, "assessmentPin", StringComparison.OrdinalIgnoreCase) || string.Equals(type, "pin", StringComparison.OrdinalIgnoreCase);
        }

        private void CloseOfflinePrompt()
        {
            if (!_offlinePromptPending) return;
            _offlinePromptPending = false;
            _inputRequestPending = false;
            AbxrUi.AuthUi?.Hide();
        }

        /// <summary>Saves the offline answer (null when skipped) and reports the session signed in, without a token yet.</summary>
        private void CompleteOfflineSignIn(string input)
        {
            _offlinePromptPending = false;
            if (input == null) _offlineSignInSkipped = true;
            else
            {
                _enteredAuthValue = input;
                if (_authMechanism.type == "email" && !string.IsNullOrEmpty(_authMechanism.domain) && !input.Contains("@"))
                    _enteredAuthValue += "@" + _authMechanism.domain;
            }
            _offlineSignInReported = true;
            _userAuthPending = false;
            SaveSignIn();
            AbxrUi.AuthUi?.Hide();
            Logcat.Info("Signed in offline. The session records now and uploads once the device is online.");
            OnSucceeded?.Invoke();
        }

        public void KeyboardAuthenticate(string input)
        {
            string originalPrompt = _authMechanism.prompt;
            // For email type: put full email (userInput + "@" + domain) into prompt for the auth request; server does not use domain from payload. Domain is client-only for prompting and building this value.
            if (_authMechanism.type == "email" && !string.IsNullOrEmpty(_authMechanism.domain) && input != null && !input.Contains("@"))
                _authMechanism.prompt = input + "@" + _authMechanism.domain;
            else
                _authMechanism.prompt = input;

            IsUserAuthSubmitInFlight = true;
            // The answer is out: a session that ends before it comes back may still have a user on the backend. An email or text
            // answer is saved to send again; a PIN is never saved, so the mark has the replay sign in device-only instead.
            _submittedAnswer = _authMechanism.type == "email" || _authMechanism.type == "text" ? _authMechanism.prompt : null;
            _userAuthSubmitted = true;
            SaveSignIn();
            _runner.StartCoroutine(AuthRequestCoroutine((success, errorMessage) =>
            {
                _submittedAnswer = null;
                // IsUserAuthSubmitInFlight stays set until the outcome is reported, so an app that ends the session from its
                // OnAuthCompleted handler still gets the prompt closed (ClearAuthSession reads it).
                if (!success && _lastSingleRequestRefused)
                {
                    // A refused answer names nobody. It isn't kept as the session's login, which a replay would send only to be
                    // refused again, and the session waits on a new answer.
                    _enteredAuthValue = null;
                    _userAuthSubmitted = false;
                    _userAuthPending = true;
                    SaveSignIn();
                }
                // Store the entered value only for email and text so we can add it to UserData. PIN is never stored in UserData—only used as auth prompt.
                else if (_authMechanism.type == "email" || _authMechanism.type == "text")
                {
                    _enteredAuthValue = input;
                    if (_authMechanism.type == "email" && !string.IsNullOrEmpty(_authMechanism.domain) && input != null && !input.Contains("@"))
                        _enteredAuthValue += "@" + _authMechanism.domain;
                    SaveSignIn();
                }

                _authMechanism.prompt = originalPrompt;
                if (success)
                {
#if UNITY_WEBGL && !UNITY_EDITOR
                    _webglQueryAssessmentPin = null;
#endif
                    IsUserAuthSubmitInFlight = false;
                    AbxrUi.AuthUi?.Hide();
                    AuthSucceeded();
                }
                else
                {
                    AbxrUi.AuthUi?.StopProcessing();
                    // No Show here: this failure path runs for every mechanism, and showing a PIN pad would
                    // create one even when the user was typing an email. The OnInputRequested re-invoke below
                    // re-presents the correct surface, and Show's reveal-if-hidden contract covers a pad the
                    // QR scanner hid.
                    SetInputSource("user");  // In case it was changed by QR Scanner

                    // Signal auth completed (failed) so the app gets OnAuthCompleted(false, message). Then re-invoke OnInputRequested so the UI can show the error and let the user try again.
                    int generation = _sessionGeneration;
                    // The app hears false now, so a later success must report true again, even after an offline sign-in.
                    _offlineSignInReported = false;
                    _offlineSignInSkipped = false;
                    OnFailed?.Invoke("Authentication failed");
                    // The app's OnAuthCompleted handler ended or restarted the session: don't ask again in it. Clearing it
                    // closed the prompt and reset IsUserAuthSubmitInFlight.
                    if (generation != _sessionGeneration) return;
                    IsUserAuthSubmitInFlight = false;
                    _inputRequestPending = true;
                    OnInputRequested?.Invoke(_authMechanism.type, originalPrompt, _authMechanism.domain, "Authentication Failed");
                }
            }, withRetry: false));
        }
        
        public void SetAuthHeaders(UnityWebRequest request, string json = null)
        {
            // When using ArborInsightsClient for data, Token/Secret are not set; only REST path should call this.
            if (ResponseData == null || string.IsNullOrEmpty(ResponseData.Token) || string.IsNullOrEmpty(ResponseData.Secret))
            {
                Logcat.Error("Cannot set auth headers - authentication tokens are missing");
                return;
            }
            SignRequest(request, ResponseData.Token, ResponseData.Secret, json);
        }

        /// <summary>
        /// The server's clock minus this device's, from the Date header of the last sign-in answer. The backend refuses a
        /// request whose timestamp is far from its own clock, and a headset that was offline for weeks can drift.
        /// </summary>
        internal static TimeSpan ClockOffset { get; private set; }

        internal static void RecordServerDate(DateTime serverUtc) => ClockOffset = serverUtc - DateTime.UtcNow;

        internal static void ResetClockOffsetForTesting() => ClockOffset = TimeSpan.Zero;

        /// <summary>Signs a request with a session's token and secret. A replayed session signs with its own, not the live session's.</summary>
        internal static void SignRequest(UnityWebRequest request, string token, string secret, string json = null)
        {
            request.SetRequestHeader("Authorization", "Bearer " + token);

            string unixTimeSeconds = (DateTimeOffset.UtcNow + ClockOffset).ToUnixTimeSeconds().ToString();
            request.SetRequestHeader("x-abxrlib-timestamp", unixTimeSeconds);

            string hashString = token + secret + unixTimeSeconds;
            if (!string.IsNullOrEmpty(json))
            {
                uint crc = Utils.ComputeCRC(json);
                hashString += crc;
            }

            request.SetRequestHeader("x-abxrlib-hash", Utils.ComputeSha256Hash(hashString));
        }
        
        public void StopReAuthPolling()
        {
            if (_reAuthCoroutine != null && _runner != null)
            {
                _runner.StopCoroutine(_reAuthCoroutine);
                _reAuthCoroutine = null;
            }
        }

        public void Shutdown()
        {
            _stopping = true;
            StopReAuthPolling();
            if (_retryCoroutine != null && _runner != null)
                _runner.StopCoroutine(_retryCoroutine);
            _retryCoroutine = null;
            _attemptActive = false;
        }
        
        // ── Core auth flow (coroutine) ───────────────────────────────

        private IEnumerator AuthenticateCoroutine()
        {
            int generation = _sessionGeneration;
            bool authOk = false;
            string authError = null;
            // Set once device auth has reported its first transient failure as OnAuthCompleted(false) and kept retrying.
            // The app already has a failure for this attempt then, so only a later success is reported.
            bool reportedRetrying = false;
            bool deviceAuth = true;
            if (_deviceAuthDeferredByHandoff)
            {
                _deviceAuthDeferredByHandoff = false;
                // The ArborInsightsClient service has no session for a handoff until it is given one, and a handoff adopted
                // while the app runs follows EndSession, which unbound it: the transport binds again and waits first.
                var transport = _getTransport?.Invoke();
                bool applied = true;
                string applyFailure = null;
                if (transport != null)
                    yield return transport.ApplyAuthHandoffCoroutine(_handoffSessionJson, () => generation == _sessionGeneration,
                        (ok, reason) => { applied = ok; applyFailure = reason; });
                if (generation != _sessionGeneration) yield break;
                _handoffSessionJson = null;
                if (applied)
                {
                    // Re-auth polling is skipped on the service, which manages token refresh.
                    if (transport?.IsServiceTransport == true)
                        _usedArborInsightsClientForSession = true;
                    deviceAuth = false;
                    authOk = true;
                }
                else
                {
                    // Info, not Warning: release builds drop warnings.
                    Logcat.Info($"The handed-over session couldn't be given to the ArborInsightsClient service ({applyFailure}); continuing with device authentication.");
                    DropHandoffSession();
                    if (_attemptAdmittedByHandoff)
                    {
                        EndWithoutHandoffIdentity();
                        yield break;
                    }
                }
            }
            if (deviceAuth)
            {
                _deviceAuthPending = true;
                yield return _runner.StartCoroutine(AuthRequestCoroutine((ok, err) =>
                {
                    authOk = ok;
                    authError = err;
                }, withRetry: true, onRetrying: message =>
                {
                    // Runs inside the retry loop: an exception from an app's handler would end the loop and leave the
                    // attempt marked active, so every later StartAuthentication() would be ignored for the session.
                    try
                    {
                        // Offline with a cached email or text policy: sign in now and report success once answered. Nothing
                        // was reported false, so a refusal later still reports it.
                        if (TryStartOfflineSignIn()) return;
                        reportedRetrying = true;
                        bool pin = CachedPolicyIsPin();
                        if (pin) WaitForThePinOffline();
                        OnFailed?.Invoke(pin ? PinNeedsConnectionMessage : message);
                    }
                    catch (Exception ex) { Logcat.Error($"An OnAuthCompleted handler threw while device authentication was retrying: {ex}"); }
                }));
                // EndSession or StartNewSession cleared the session this attempt belonged to (possibly while it was retrying).
                if (generation != _sessionGeneration) yield break;
                _deviceAuthPending = false;
                if (!authOk)
                {
                    _attemptActive = false;
                    string message = !string.IsNullOrEmpty(authError)
                        ? authError
                        : "Initial authentication request failed";
                    // An offline sign-in can't finish now: close its prompt, and report false even after its true, since the
                    // session will never upload.
                    CloseOfflinePrompt();
                    _offlineSignInReported = false;
                    if (!reportedRetrying)
                        OnFailed?.Invoke(message);
                    else if (_credentialsRejectedByApi)
                        // A refusal after the retrying report latches without a second report. Release builds keep this error,
                        // which stands in for the failure log the subsystem writes when it receives a report.
                        Logcat.Error($"Authentication failure: {message} (device authentication stopped retrying; OnAuthCompleted already reported false)");
                    yield break;
                }
            }

            // Start re-auth polling
            StartReAuthPolling();

            // Fetch config (non-auth fields + optional authMechanism). Handoff and config-failure paths treat user auth as not required.
            bool configOk = false;
            string configFailureDetail = null;
            yield return _runner.StartCoroutine(GetConfigurationCoroutine((ok, detail) => { configOk = ok; configFailureDetail = detail; }));
            if (generation != _sessionGeneration) yield break;
            if (!configOk)
            {
                Logcat.Warning(string.IsNullOrEmpty(configFailureDetail)
                    ? "GET config failed; continuing with Configuration defaults and no user auth prompt (auth_mechanism treated as none)."
                    : $"GET config failed ({configFailureDetail}); continuing with Configuration defaults and no user auth prompt (auth_mechanism treated as none).");
                ApplyNoneUserAuthMechanismForSession();
            }
            else if (_sessionUsedAuthHandoff)
            {
                // Session identity came from the launcher; do not require a second PIN/email step from GET config.
                ApplyNoneUserAuthMechanismForSession();
            }
#if UNITY_WEBGL && !UNITY_EDITOR
            else
            {
                ApplyAssessmentPinFromUrlQueryIfPresent();
            }
#endif

            if (_stopping || !_attemptActive)
            {
                _attemptActive = false;
                if (!reportedRetrying)
                    OnFailed?.Invoke("Auth stopped or attempt inactive");
                yield break;
            }
            
            if (!string.IsNullOrEmpty(_authMechanism?.type) &&
                !string.Equals(_authMechanism.type, "none", StringComparison.OrdinalIgnoreCase))  // Need user input
            {
#if UNITY_WEBGL && !UNITY_EDITOR
                if (!_webglUrlPinAutoSubmitAttempted && !string.IsNullOrEmpty(_webglQueryAssessmentPin))
                {
                    _webglUrlPinAutoSubmitAttempted = true;
                    Logcat.Info("User authentication: submitting pre-filled assessment PIN (org token JWT or URL query, first attempt).");
                    KeyboardAuthenticate(_webglQueryAssessmentPin);
                }
                else
#endif
                {
                    if (TryCompleteUserAuthUsingMdmSsoIdentity())
                        AuthSucceeded();
                    else if (_offlineSignInSkipped)
                        AuthSucceeded();
                    else if (_offlineSignInReported && !string.IsNullOrEmpty(_enteredAuthValue)
                             && (_authMechanism.type == "email" || _authMechanism.type == "text"))
                        // The person answered while offline: send that answer instead of asking again.
                        KeyboardAuthenticate(_enteredAuthValue);
                    else
                        RequestKeyboardInput(online: true);
                }
            }
            else
            {
                AuthSucceeded();
            }
        }

        /// <summary>Extract a user-facing error string from auth failure JSON, falling back to the raw (truncated) body. Same keys for REST and service so behavior is identical.</summary>
        private static string ExtractAuthErrorMessage(string responseJson)
        {
            if (string.IsNullOrEmpty(responseJson)) return null;
            return ExtractExplicitApiError(responseJson)
                ?? (responseJson.Length <= 200 ? responseJson : responseJson.Substring(0, 200) + "...");
        }

        /// <summary>
        /// lib-backend's answer for a missing or revoked instance. Its exception handler sends the error as "message"; "detail"
        /// is FastAPI's default, kept in case that handler goes. The key alone isn't enough, since gateways send
        /// {"message":"Unauthorized"} too.
        /// </summary>
        private static bool IsInstanceTokenRejection(string responseJson)
        {
            if (string.IsNullOrEmpty(responseJson)) return false;
            try
            {
                var obj = JsonConvert.DeserializeObject<Dictionary<string, object>>(responseJson);
                if (obj == null) return false;
                return (obj.TryGetValue("message", out var message) && message?.ToString() == InvalidInstanceTokenError)
                    || (obj.TryGetValue("detail", out var detail) && detail?.ToString() == InvalidInstanceTokenError);
            }
            catch (JsonException)
            {
                return false;
            }
        }

        /// <summary>The API's own error string from a JSON failure body, or null when the body is not a JSON error (plain text, HTML, or JSON without an error key).</summary>
        private static string ExtractExplicitApiError(string responseJson)
        {
            if (string.IsNullOrEmpty(responseJson)) return null;
            try
            {
                var obj = JsonConvert.DeserializeObject<Dictionary<string, object>>(responseJson);
                if (obj == null) return null;
                // Backend (e.g. FastAPI) uses "detail" (string or array); other APIs use "message" or "error". Check all so REST and service behave the same.
                string FromValue(object v)
                {
                    if (v == null) return null;
                    if (v is string s) return s;
                    // Newtonsoft deserializes to JValue/JArray; JArray.ToString() is not useful; try first element.
                    var jarr = v as Newtonsoft.Json.Linq.JArray;
                    if (jarr != null && jarr.Count > 0 && jarr[0] != null)
                        return jarr[0].ToString();
                    return v.ToString();
                }
                if (obj.TryGetValue("detail", out var detail)) { var s = FromValue(detail); if (!string.IsNullOrEmpty(s)) return s; }
                if (obj.TryGetValue("message", out var msg)) { var s = FromValue(msg); if (!string.IsNullOrEmpty(s)) return s; }
                if (obj.TryGetValue("error", out var err)) { var s = FromValue(err); if (!string.IsNullOrEmpty(s)) return s; }
            }
            catch { /* not JSON */ }
            return null;
        }

        /// <summary>
        /// Device auth: true when the API refused these credentials, so retrying cannot help and the session latches.
        /// A refusal is the transport's own verdict (REST 401/403, ArborInsightsClient getLastAuthRejected()) or an explicit
        /// JSON error on a 4xx (or from ArborInsightsClient, which has no status). Offline, timeouts, 408, 429, 5xx, and
        /// failures without an explicit error are transient.
        /// </summary>
        internal static bool IsCredentialRejection(AuthTransportResult result)
        {
            if (result.IsAuthRejectedByApi) return true;
            if (result.NetworkError) return false;
            long status = result.StatusCode;
            if (status == 408 || status == 429 || status >= 500) return false;
            // No HTTP status (ArborInsightsClient): an explicit JSON error is the only refusal signal besides
            // getLastAuthRejected(), and it latches as before. The service's other failures (bind or readiness
            // failures, {"result":0}) used to latch as well; they now retry.
            bool refusalStatus = status == 0 || (status >= 400 && status < 500);
            return refusalStatus && ExtractExplicitApiError(result.Body) != null;
        }

        /// <summary>Attempts auth via current transport. Invokes onComplete(success, errorMessage). When withRetry is true, retries until success or terminal failure, and invokes onRetrying(message) once, at the first transient failure, while it keeps retrying; when false (e.g. keyboard submit), one attempt only. deviceOnly sends no auth_mechanism on a single attempt (the token refresh).</summary>
        private IEnumerator AuthRequestCoroutine(Action<bool, string> onComplete, bool withRetry = true, Action<string> onRetrying = null, bool deviceOnly = false)
        {
            int generation = _sessionGeneration;
            string pairedInstanceId = _pairedInstanceId;
            _lastSingleRequestRefused = false;
            if (_stopping || !_attemptActive) { onComplete(false, null); yield break; }
            if (_getTransport == null) { onComplete(false, "Transport not set"); yield break; }

            if (string.IsNullOrEmpty(_payload.sessionId)) _payload.sessionId = Guid.NewGuid().ToString();
            var authMech = CreateAuthMechanismDict();
            // Device authentication (withRetry) and the token refresh (deviceOnly): never send auth_mechanism; backend returns token or user authentication required. Otherwise (keyboard submit or SetUserData re-auth), send authMech so we send type=custom + userData for SetUserData or type+prompt for user authentication.
            if (withRetry || deviceOnly)
                _payload.authMechanism = null;
            else
                _payload.authMechanism = IsAuthMechanismMeaningful(authMech) ? authMech : null;

            string savedBuildType = _payload.buildType;
            if (_payload.buildType == "production_custom")
                _payload.buildType = "production";

            if (Abxr.GetIsAuthenticated())
                _payload.SSOAccessToken = Abxr.GetAccessToken();

            int retryIntervalSeconds = Math.Max(1, Configuration.Instance.sendRetryIntervalSeconds);
            int maxRetryIntervalSeconds = Math.Max(MaxAuthRetryIntervalSeconds, retryIntervalSeconds);
            bool announcedRetrying = false;
            var transport = _getTransport();
            // The session starts here: what it recorded can be signed in again later, even if this request never gets through.
            if (withRetry) SaveSignIn();

            while (true)
            {
                // The session was cleared while this attempt waited to retry. Stop without reporting: a newer attempt may own the state now.
                if (generation != _sessionGeneration) yield break;
                if (_stopping || !_attemptActive) { onComplete(false, null); yield break; }

                // Send one mode only to REST/backend: app tokens OR legacy (app_id/org_id/auth_secret). Use _runtimeAuth so injected test config and runtime overrides are respected.
                if (_runtimeAuth.useAppTokens)
                {
                    _payload.appId = null;
                    _payload.orgId = null;
                    _payload.authSecret = null;
                }
                else
                {
                    _payload.appToken = null;
                    _payload.orgToken = null;
                }

                // Log what we send (same for REST and ArborInsightsClient) so both transports show the request. Tag with auth kind so response logs pair clearly.
                bool isDeviceAuth = _payload.authMechanism == null;
                string stageLabel = isDeviceAuth ? "device-auth" : "user-auth";
                if (_payload.authMechanism != null)
                {
                    var authMechLog = string.Join(", ", _payload.authMechanism.Select(kvp => kvp.Key + "=" + (string.IsNullOrEmpty(kvp.Value) ? "(empty)" : kvp.Value)));
                    Logcat.Debug($"Auth request ({stageLabel}): authMechanism=[{authMechLog}], _authMechanism.prompt={(_authMechanism?.prompt ?? "(null)")} (length={_authMechanism?.prompt?.Length ?? 0})");
                }
                else
                    Logcat.Debug($"Auth request ({stageLabel}): no auth_mechanism");

                AuthTransportResult result = default;
                yield return transport.AuthRequestCoroutine(_payload, () => generation == _sessionGeneration, r => result = r);
                if (result.ServerDate.HasValue) RecordServerDate(result.ServerDate.Value);

                // The session was cleared while the request was in flight: drop the response instead of applying it to the new session.
                if (generation != _sessionGeneration) yield break;

                // Parse only what the transport accepted (same IsValidSuccess rule). A failure body such as an empty body
                // or an HTML page would log a parse error on every retry.
                if (result.Success && ApplyAuthResponse(result.Body, stageLabel))
                {
                    if (transport.IsServiceTransport)
                        _usedArborInsightsClientForSession = true;
                    // A rename in the Portal reaches the SDK here (INS-511), but only when the backend sent the key at all.
                    if (pairedInstanceId != null && ResponseData.DeviceNameSpecified)
                        _pairing.UpdateDeviceName(pairedInstanceId, ResponseData.DeviceName);
                    // What GetOrgId() answers until the next online sign-in, re-auths included, whether or not this one fetches
                    // the org's config (SDK-106). A handed-over session's org is the launcher's, not this identity's.
                    if (!_sessionUsedAuthHandoff)
                        _offlineSettings?.SaveOrgId(_identityKey, ResponseData.OrgId);
                    _payload.buildType = savedBuildType;
                    onComplete(true, null);
                    yield break;
                }

                if (!withRetry)
                {
                    _payload.buildType = savedBuildType;
                    _lastSingleRequestRefused = IsCredentialRejection(result);
                    onComplete(false, ExtractAuthErrorMessage(result.Body) ?? "No response body.");
                    yield break;
                }

                // Paired mode (SDK-60 decision 6): a refusal never latches the session, so a re-pair in the same session
                // still authenticates. A 401 means the instance is gone. Anything else (403, suspended) keeps the pairing
                // and stops sending with it until the next launch.
                if (pairedInstanceId != null && IsCredentialRejection(result))
                {
                    _payload.buildType = savedBuildType;
                    // Only lib-backend's revoked-instance 401 removes the pairing: a revoke can't be undone without a new passcode,
                    // so any other 401 (a proxy, a gateway, a wrong restUrl) only suspends it for the launch.
                    bool revoked = result.StatusCode == 401 && IsInstanceTokenRejection(result.Body);
                    if (result.StatusCode == 401 && !revoked)
                        Logcat.Warning("Device authentication got a 401 that isn't lib-backend's revoked-instance error, so the pairing is kept. Check restUrl.");
                    string message = revoked ? PairingRevokedMessage
                        : result.StatusCode == 403 || result.StatusCode == 401 ? AccessSuspendedMessage
                        : ExtractExplicitApiError(result.Body) ?? AccessSuspendedMessage;
                    if (revoked) _pairing.Revoke(pairedInstanceId);
                    else _pairing.SuspendForSession(pairedInstanceId);
                    // After the retrying report the app hears nothing more, so the reason stays in release logs.
                    if (announcedRetrying)
                        Logcat.Error($"Authentication failure: {message} (device authentication stopped retrying; OnAuthCompleted already reported false)");
                    onComplete(false, message);
                    yield break;
                }

                // Device authentication (withRetry): do not retry when the API refused these credentials.
                // Retrying would keep hitting the same rejection; treat as permanent failure and no-op for the rest of the session.
                if (IsCredentialRejection(result))
                {
                    _credentialsRejectedByApi = true;
                    _payload.buildType = savedBuildType;
                    // The API's own error when it sent one. Otherwise a fixed message, since an empty body says nothing
                    // and a raw HTML page would not read as a refusal either.
                    string message = ExtractExplicitApiError(result.Body) ?? "Authentication was rejected by the API (credentials invalid or denied).";
                    Logcat.Warning($"AuthRequest failed: {message} No further auth attempts will be made this session.");
                    onComplete(false, message);
                    yield break;
                }

                // Transient (offline, timeout, 408/429, 5xx): retry, doubling the wait so a fleet backs off during an outage.
                string logDetail = ExtractAuthErrorMessage(result.Body) ?? "No response body.";
                int waitSeconds = result.StatusCode == 429 && result.RetryAfterSeconds > 0 ? result.RetryAfterSeconds : retryIntervalSeconds;
                Logcat.Warning($"AuthRequest failed: {logDetail} Retrying in {waitSeconds} seconds...");
                if (!announcedRetrying)
                {
                    // Report the first failure of the attempt (OnAuthCompleted(false)) so the app can start without auth, as it
                    // did when every failure latched; the retries carry on, and a later success reports true. The subsystem logs
                    // the report as an error, which release builds keep, unlike the warning above. The body stays out of the
                    // message: it can be an HTML page, or a token-bearing response the SDK failed to apply.
                    announcedRetrying = true;
                    string reason = result.NetworkError ? "no connection" : result.StatusCode > 0 ? $"HTTP {result.StatusCode}" : "no usable response";
                    onRetrying?.Invoke($"Device authentication failed ({reason}); the SDK is retrying in the background.");
                }
                // Real time, so an app that sets Time.timeScale to 0 while it waits for auth still gets its retries. A 429
                // waits as long as the backend asked instead of doubling, which a rate limit would only refuse again.
                if (result.StatusCode == 429 && result.RetryAfterSeconds > 0)
                {
                    yield return new WaitForSecondsRealtime(result.RetryAfterSeconds);
                    continue;
                }
                yield return new WaitForSecondsRealtime(retryIntervalSeconds);
                retryIntervalSeconds = Math.Min(retryIntervalSeconds * 2, maxRetryIntervalSeconds);
            }
        }

        /// <summary>JWT claim names that may carry an email (OIDC, Azure AD, Google-style). First match wins when copying into <c>email</c>.</summary>
        private static readonly string[] SsoJwtEmailClaimKeys =
        {
            "email",                // OIDC / Google ID token
            "email_address",
            "user_email",
            "mail",                 // AD / Graph
            "preferred_username",   // Azure AD (often UPN / email)
            "upn",
            "unique_name",
        };

        /// <summary>Returns true when the JWT payload has at least one identity-oriented claim (subject, OID, email, UPN, etc.) suitable for skipping the configured auth mechanism.</summary>
        private static bool JwtPayloadHasUsableIdentity(Dictionary<string, object> payload)
        {
            if (payload == null || payload.Count == 0) return false;
            string[] identityKeys = { "sub", "oid", "preferred_username", "upn", "unique_name" };
            foreach (var k in identityKeys)
            {
                if (!payload.TryGetValue(k, out var v) || v == null) continue;
                string s = Utils.JwtPayloadValueToString(v);
                if (!string.IsNullOrWhiteSpace(s)) return true;
            }
            foreach (var claimKey in SsoJwtEmailClaimKeys)
            {
                if (!payload.TryGetValue(claimKey, out var raw) || raw == null) continue;
                string s = Utils.JwtPayloadValueToString(raw);
                if (!string.IsNullOrWhiteSpace(s)) return true;
            }
            return false;
        }

        /// <summary>
        /// When <see cref="Abxr.GetIsAuthenticated"/> is true and <see cref="Abxr.GetAccessToken"/> is a JWT with usable identity claims,
        /// merges SSO claims into <see cref="ResponseData"/>, treats auth mechanism as none for this step, and returns true so the caller can call <see cref="AuthSucceeded"/> without prompting.
        /// Skipped when <see cref="Configuration.enableLearnerLauncherMode"/> is on so assessment PIN / <see cref="Abxr.OnInputSubmitted"/> is not bypassed.
        /// </summary>
        private bool TryCompleteUserAuthUsingMdmSsoIdentity()
        {
            if (!SsoIdentitySkipsTheSignIn()) return false;
            if (ResponseData == null) return false;
            ResponseData.UserData ??= new Dictionary<string, string>();
            if (!MergeSsoAccessTokenIntoUserData(ResponseData.UserData))
            {
                Logcat.Warning("MDM SSO: access token did not merge into userData; continuing with auth mechanism prompt.");
                return false;
            }

            ApplyNoneUserAuthMechanismForSession();
            _ssoUserDataMergedBeforeAuthSucceeded = true;
            Logcat.Info("MDM SSO user identity applied; skipping auth mechanism prompt (GET config authMechanism ignored for this session).");
            return true;
        }

        /// <summary>
        /// An MDM SSO identity that <see cref="TryCompleteUserAuthUsingMdmSsoIdentity"/> would sign the session in with instead of
        /// asking: learner launcher mode off, and an SSO access token with usable identity claims.
        /// </summary>
        private static bool SsoIdentitySkipsTheSignIn()
        {
            if (Configuration.Instance != null && Configuration.Instance.enableLearnerLauncherMode)
                return false;
            if (!Abxr.GetIsAuthenticated()) return false;
            string token = Abxr.GetAccessToken();
            if (string.IsNullOrWhiteSpace(token)) return false;
            var payload = Utils.TryDecodeJwtPayload(token);
            return payload != null && payload.Count > 0 && JwtPayloadHasUsableIdentity(payload);
        }

        /// <summary>
        /// When XRDM MDM reports SSO authenticated and the access token is a decodable JWT, merges payload claims into <paramref name="userData"/>.
        /// Normally called from <see cref="AuthSucceeded"/> after optional keyboard/email step. When MDM SSO supplies identity, <see cref="TryCompleteUserAuthUsingMdmSsoIdentity"/> merges first and <see cref="AuthSucceeded"/> skips a second merge.
        /// Conflicting claim keys are stored as <c>sso_</c>… (with numeric suffix if needed).
        /// If <c>email</c> is still empty, copies from the first non-empty value among <see cref="SsoJwtEmailClaimKeys"/> in the JWT payload.
        /// </summary>
        /// <returns>True if any key was added or updated in <paramref name="userData"/>.</returns>
        private static bool MergeSsoAccessTokenIntoUserData(Dictionary<string, string> userData)
        {
            if (userData == null || !Abxr.GetIsAuthenticated()) return false;
            string token = Abxr.GetAccessToken();
            if (string.IsNullOrWhiteSpace(token)) return false;
            var payload = Utils.TryDecodeJwtPayload(token);
            if (payload == null || payload.Count == 0) return false;
            bool changed = false;
            foreach (var kvp in payload)
            {
                string valueStr = Utils.JwtPayloadValueToString(kvp.Value);
                if (string.IsNullOrEmpty(valueStr)) continue;
                string key = kvp.Key;
                if (!userData.ContainsKey(key))
                {
                    userData[key] = valueStr;
                    changed = true;
                }
                else
                {
                    string prefixed = "sso_" + key;
                    int suffix = 0;
                    while (userData.ContainsKey(prefixed))
                    {
                        suffix++;
                        prefixed = "sso_" + key + "_" + suffix;
                    }
                    userData[prefixed] = valueStr;
                    changed = true;
                }
            }
            if (EnsureEmailFromSsoJwtClaims(userData, payload))
                changed = true;
            return changed;
        }

        /// <summary>Sets <c>userData["email"]</c> from JWT when missing/blank, using <see cref="SsoJwtEmailClaimKeys"/> order; only when the claim value parses as an email.</summary>
        /// <returns>True if <c>email</c> was set.</returns>
        private static bool EnsureEmailFromSsoJwtClaims(Dictionary<string, string> userData, Dictionary<string, object> payload)
        {
            if (userData == null || payload == null) return false;
            if (userData.TryGetValue("email", out var existing) && !string.IsNullOrWhiteSpace(existing))
                return false;
            foreach (var claimKey in SsoJwtEmailClaimKeys)
            {
                if (!payload.TryGetValue(claimKey, out var raw) || raw == null) continue;
                string s = Utils.JwtPayloadValueToString(raw);
                if (string.IsNullOrWhiteSpace(s)) continue;
                if (!Utils.TryNormalizePlausibleEmail(s, out var normalized)) continue;
                userData["email"] = normalized;
                return true;
            }
            return false;
        }

        /// <summary>Parses auth response and applies it. Uses the same success rule as both transports (AuthResponse.IsValidSuccess): token or modules or appId-only (user authentication required). When token is present (REST), validates JWT and sets expiry; service responses have token stripped so we skip that. Single place for ResponseData, UserData, Modules.</summary>
        /// <param name="stageLabel">Optional label for logging, e.g. "device-auth" or "user-auth", so logs clearly pair request and response.</param>
        private bool ApplyAuthResponse(string responseText, string stageLabel = null)
        {
            if (string.IsNullOrEmpty(responseText)) return false;
            try
            {
                var postResponse = JsonConvert.DeserializeObject<AuthResponse>(responseText);
                if (postResponse == null) return false;

                if (!AuthResponse.IsValidSuccess(postResponse))
                    return false;

                // When we have a token (REST path), validate JWT and set expiry. Service strips token from response so this only runs for REST.
                if (!string.IsNullOrEmpty(postResponse.Token))
                {
                    Dictionary<string, object> decodedJwt = Utils.DecodeJwt(postResponse.Token);
                    if (decodedJwt == null)
                    {
                        Logcat.Error("Failed to decode JWT token");
                        return false;
                    }
                    if (!decodedJwt.ContainsKey("exp"))
                    {
                        Logcat.Error("JWT token missing expiration field");
                        return false;
                    }
                    try
                    {
                        _tokenExpiry = DateTimeOffset.FromUnixTimeSeconds((long)decodedJwt["exp"]).UtcDateTime;
                    }
                    catch (Exception ex)
                    {
                        Logcat.Error($"Invalid JWT token expiration: {ex.Message}");
                        return false;
                    }
                }

                ResponseData = postResponse;
                if (ResponseData.Modules?.Count > 1)
                    ResponseData.Modules = ResponseData.Modules.OrderBy(m => m.Order).ToList();
                // Keep ResponseData.UserId for read-only use (GetAnonymizedUserId). Sync UserData into _userData.
                ResponseData.UserData ??= new Dictionary<string, string>();
                if (!string.IsNullOrEmpty(_enteredAuthValue))
                {
                    ResponseData.UserData ??= new Dictionary<string, string>();
                    var keyName = _authMechanism?.type == "email" ? "email" : "text";
                    ResponseData.UserData[keyName] = _enteredAuthValue;
                }
                _userData = new Dictionary<string, string>(ResponseData.UserData);
                // Debug: server userData and keyboard merge only; MDM SSO JWT merge runs in AuthSucceeded when the session auth sequence is complete.
                var userDataLog = ResponseData.UserData == null ? "(null)" : string.Join(", ", ResponseData.UserData.Select(kvp => kvp.Key + "=" + kvp.Value));
                string stagePrefix = !string.IsNullOrEmpty(stageLabel) ? $" ({stageLabel})" : "";
                Logcat.Debug($"Auth response{stagePrefix}: userId={ResponseData.UserId ?? "(null)"}, userData=[{userDataLog}], token={(!string.IsNullOrEmpty(ResponseData.Token) ? "present" : "(null)")}, appId={ResponseData.AppId ?? "(null)"}, modules={ResponseData.Modules?.Count ?? 0}");
                return true;
            }
            catch (Exception ex)
            {
                Logcat.Error($"Authentication response handling failed: {ex.Message}");
                return false;
            }
        }

        // ── GET /v1/storage/config (or from service when auth was via ArborInsightsClient) ───

        private IEnumerator GetConfigurationCoroutine(Action<bool, string> onComplete)
        {
            if (_stopping || !_attemptActive) { onComplete(false, null); yield break; }
            if (_getTransport == null) { onComplete(false, "Transport not set"); yield break; }

            int generation = _sessionGeneration;
            string configJson = null;
            string failureDetail = null;
            yield return _getTransport().GetConfigCoroutine((ok, json) =>
            {
                if (ok) configJson = json; else failureDetail = json;
            });
            // Session cleared mid-request: do not apply the old session's config (AuthenticateCoroutine stops too).
            if (generation != _sessionGeneration) yield break;

            if (!string.IsNullOrEmpty(configJson))
            {
                try
                {
                    var config = JsonConvert.DeserializeObject<ConfigPayload>(configJson);
                    if (config != null)
                    {
                        Configuration.Instance.ApplyConfigPayload(config);
                        OnConfigReceived?.Invoke(config);
                        // Use GET config only when _runtimeAuth.authMechanism not already set (e.g. by tests). Apply learner launcher only when we just filled from config.
                        bool filledFromConfig = _runtimeAuth.authMechanism == null || string.IsNullOrEmpty(_runtimeAuth.authMechanism.type);
                        if (filledFromConfig)
                        {
                            _runtimeAuth.authMechanism = config.authMechanism ?? new AuthMechanism();
                            if (string.IsNullOrEmpty(_runtimeAuth.authMechanism.inputSource))
                                _runtimeAuth.authMechanism.inputSource = "user";
                            if (Configuration.Instance.enableLearnerLauncherMode && !string.Equals(_runtimeAuth.authMechanism.type ?? "", "assessmentPin", StringComparison.OrdinalIgnoreCase))
                            {
                                _runtimeAuth.authMechanism.type = "assessmentPin";
                            }
                        }
                        
                        _authMechanism = CopyAuthMechanism(_runtimeAuth.authMechanism);
                        // What an offline launch uses (offline RFC D4, D7). Only the org's own config, not one a test injected.
                        if (filledFromConfig)
                            _offlineSettings?.Save(_identityKey, new CachedOrgSettings
                            {
                                authMechanism = new AuthMechanism { type = _authMechanism.type, prompt = _authMechanism.prompt, domain = _authMechanism.domain },
                                automaticTelemetry = config.enableAutomaticTelemetry,
                                // Saved at sign-in, and never from a handed-over session.
                                orgId = _offlineSettings.Get(_identityKey)?.orgId
                            });
                        string authType = _authMechanism?.type ?? "";
                        if (!string.IsNullOrEmpty(authType) && !string.Equals(authType, "none", StringComparison.OrdinalIgnoreCase))
                        {
                            Logcat.Info("User Authentication Required.");
                            Logcat.Debug($" - Type: {authType} & Prompt: {(_authMechanism?.prompt ?? "")}");
                        }
                        else
                            Logcat.Info("User authentication not required. Using anonymous session.");
                        onComplete(true, null);
                        yield break;
                    }
                }
                catch (Exception ex)
                {
                    failureDetail = ex.Message;
                    Logcat.Error($"GetConfiguration response handling failed: {ex.Message}");
                }
            }

            onComplete(false, failureDetail ?? "no config returned");
        }

        private void StartReAuthPolling()
        {
            StopReAuthPolling();
            _reAuthCoroutine = _runner.StartCoroutine(ReAuthPollCoroutine());
        }

        private IEnumerator ReAuthPollCoroutine()
        {
            // When using ArborInsightsClient for data, re-auth is the service's responsibility; exit the loop.
            while (!_stopping && !UsingArborInsightsClientForData())
            {
                yield return ReAuthWait;

                if (_tokenExpiry == DateTime.MinValue || _attemptActive) continue;
                if (_tokenExpiry - DateTime.UtcNow <= TimeSpan.FromSeconds(ReAuthThresholdSeconds))
                {
                    if (_sessionUsedAuthHandoff)
                        Logcat.Info($"The session handed over by the launcher expires at {_tokenExpiry:u}, and this app can't renew it. Re-authenticating.");
                    Authenticate();
                }
            }
        }

        /// <summary>Load auth-related values from Configuration into _runtimeAuth. GetArborData/GetQueryData/intent will update _runtimeAuth next.</summary>
        private void LoadRuntimeAuthFromConfig()
        {
            var s = Configuration.Instance;
            _runtimeAuth.useAppTokens = s.useAppTokens;
            _runtimeAuth.buildType = !string.IsNullOrEmpty(s.buildType) ? s.buildType : "production";
            if (s.useAppTokens)
            {
                _runtimeAuth.appToken = s.appToken;
                _runtimeAuth.orgToken = string.Equals(s.buildType, "production", StringComparison.OrdinalIgnoreCase) ? null : s.orgToken;
            }
            else
            {
                _runtimeAuth.appId = s.appID;
                if (string.Equals(s.buildType, "production", StringComparison.OrdinalIgnoreCase))
                {
                    _runtimeAuth.orgId = null;
                    _runtimeAuth.authSecret = null;
                }
                else
                {
                    _runtimeAuth.orgId = s.orgID;
                    _runtimeAuth.authSecret = s.authSecret;
                }
            }
            // Establish subsystem defaults for device/partner/tags whenever we load runtime auth (e.g. each Authenticate call).
            string deviceIdFromSubsystem = Abxr.GetDeviceId();
            _runtimeAuth.deviceId = !string.IsNullOrEmpty(deviceIdFromSubsystem) ? deviceIdFromSubsystem : _payload.deviceId;
            _runtimeAuth.partner = "none";
            _runtimeAuth.tags = null;
        }

        /// <summary>Returns a mutable copy of the given auth mechanism so we can set prompt to user input without mutating _runtimeAuth.</summary>
        private static AuthMechanism CopyAuthMechanism(AuthMechanism source)
        {
            if (source == null) return new AuthMechanism();
            return new AuthMechanism
            {
                type = source.type ?? "",
                prompt = source.prompt ?? "",
                domain = source.domain ?? "",
                inputSource = !string.IsNullOrEmpty(source.inputSource) ? source.inputSource : "user"
            };
        }

        private void AuthSucceeded()
        {
            _attemptActive = false;
            Authenticated = true;
            // Signed in online (config failed, the policy is now none, SSO, handoff) before the person answered offline.
            CloseOfflinePrompt();
            bool ssoUserDataChanged = false;
            if (ResponseData != null)
            {
                ResponseData.UserData ??= new Dictionary<string, string>();
                if (_ssoUserDataMergedBeforeAuthSucceeded)
                {
                    _ssoUserDataMergedBeforeAuthSucceeded = false;
                    ssoUserDataChanged = true;
                }
                else
                    ssoUserDataChanged = MergeSsoAccessTokenIntoUserData(ResponseData.UserData);
                _userData = new Dictionary<string, string>(ResponseData.UserData);
            }
            _signedInOnline = !string.IsNullOrEmpty(ResponseData?.Token);
            _userAuthPending = false;
            _userAuthSubmitted = false;
            _submittedAnswer = null;
            SaveSignIn();
            var offlineUserData = _offlineUserData;
            _offlineUserData = null;
            bool syncUserData = ssoUserDataChanged || offlineUserData != null;
            // User-scope storage the app writes in its OnAuthCompleted(true) handler waits for the sync below, which may name
            // the user.
            _userDataSyncStarting = syncUserData;
            try
            {
                if (_offlineSignInReported)
                {
                    // The app heard OnAuthCompleted(true) when the person signed in offline.
                    _offlineSignInReported = false;
                    _offlineSignInSkipped = false;
                    OnSucceededAfterOfflineSignIn?.Invoke();
                }
                else
                    OnSucceeded?.Invoke();
            }
            finally { _userDataSyncStarting = false; }
            Logcat.Info("Authenticated successfully");
            // Push merged MDM SSO claims, and user data set while offline, to the API via the same transport as SetUserData
            // (custom re-auth); completion is OnUserDataSyncCompleted only.
            if (syncUserData)
                SetUserData(null, offlineUserData);
        }

        /// <summary>For handoff receivers and GET-config failure: no keyboard/PIN; keep Configuration asset defaults for other fields.</summary>
        private void ApplyNoneUserAuthMechanismForSession()
        {
            _authMechanism = new AuthMechanism { type = "none", prompt = "", domain = "", inputSource = "user" };
            if (!_useInjectedRuntimeAuthForTesting)
                _runtimeAuth.authMechanism = new AuthMechanism { type = "none", prompt = "", domain = "", inputSource = "user" };
        }

#if UNITY_WEBGL && !UNITY_EDITOR
        /// <summary>
        /// WebGL: when a pre-filled PIN was resolved (org token JWT <c>pin</c> claim, or <c>assessment_pin</c>/<c>assessmentPin</c> in the page URL), force user authentication to type <c>assessmentPin</c> after GET config succeeds (non-handoff).
        /// Matches <see cref="GetQueryData"/> for org_token (skipped for production_custom).</summary>
        private void ApplyAssessmentPinFromUrlQueryIfPresent()
        {
            if (string.IsNullOrEmpty(_webglQueryAssessmentPin))
                return;

            if (_runtimeAuth.authMechanism == null)
                _runtimeAuth.authMechanism = new AuthMechanism();
            _runtimeAuth.authMechanism.type = "assessmentPin";
            if (string.IsNullOrEmpty(_runtimeAuth.authMechanism.inputSource))
                _runtimeAuth.authMechanism.inputSource = "user";

            _authMechanism = CopyAuthMechanism(_runtimeAuth.authMechanism);

            _webglUrlPinAutoSubmitAttempted = false;
            Logcat.Debug("User authentication: pre-filled assessment PIN available; mechanism set to assessmentPin (auto-submit on first attempt).");
        }

        /// <summary>Returns the <c>pin</c> string from a JWT org token payload, or null if missing or not a JWT.</summary>
        private static string TryGetAssessmentPinFromOrgTokenPayload(string orgToken)
        {
            if (string.IsNullOrEmpty(orgToken)) return null;
            var payload = Utils.TryDecodeJwtPayload(orgToken);
            if (payload == null || !payload.TryGetValue("pin", out var pinObj) || pinObj == null)
                return null;
            string s = Utils.JwtPayloadValueToString(pinObj);
            if (string.IsNullOrWhiteSpace(s)) return null;
            return s.Trim();
        }
#endif

        /// <summary>For testing only. Applies the given auth response and invokes OnSucceeded so subsystem and Abxr.OnAuthCompleted behave as after a real auth.</summary>
        internal void SimulateAuthSuccess(AuthResponse response)
        {
            if (response == null) return;
            Authenticated = true;
            ResponseData = response;
            if (ResponseData.Modules?.Count > 1)
                ResponseData.Modules = ResponseData.Modules.OrderBy(m => m.Order).ToList();
            // Keep ResponseData.UserId for read-only use (GetAnonymizedUserId). Sync UserData into _userData.
            ResponseData.UserData ??= new Dictionary<string, string>();
            bool ssoUserDataChanged = MergeSsoAccessTokenIntoUserData(ResponseData.UserData);
            if (ResponseData.UserData != null)
                _userData = new Dictionary<string, string>(ResponseData.UserData);
            _signedInOnline = !string.IsNullOrEmpty(ResponseData.Token);
            SaveSignIn();
            OnSucceeded?.Invoke();
            if (ssoUserDataChanged)
                SetUserData(null, null);
        }

        private void ClearAuthenticationState()
        {
            Authenticated = false;
            ResponseData = new AuthResponse();
            _tokenExpiry = DateTime.MinValue;
            _payload.sessionId = null;
            _authMechanism = new AuthMechanism();
            // Preserve test-injected authMechanism so GetConfigurationCoroutine does not overwrite with server config.
            if (!_useInjectedRuntimeAuthForTesting)
                _runtimeAuth.authMechanism = null;
            _enteredAuthValue = null;
            _sessionUsedAuthHandoff = false;
            _returnToPackage = null;
            _usedArborInsightsClientForSession = false;
            _inputRequestPending = false;
            IsUserAuthSubmitInFlight = false;
            _userData = null;
            _credentialsRejectedByApi = false;
            _signedInOnline = false;
            _userAuthPending = false;
            _userAuthSubmitted = false;
            _submittedAnswer = null;
            _offlinePromptPending = false;
            _offlineSignInReported = false;
            _offlineSignInSkipped = false;
            _offlineUserData = null;
            _deviceAuthPending = false;
            _signInScheduled = false;
            _deviceAuthDeferredByHandoff = false;
            _handoffSessionJson = null;
            _handoffSessionId = null;
            _handoffToken = null;
            _ssoUserDataMergedBeforeAuthSucceeded = false;
#if UNITY_WEBGL && !UNITY_EDITOR
            _webglUrlPinAutoSubmitAttempted = false;
#endif
        }

        /// <summary>Undoes what applying a handoff set (ParseAuthResponse), for a session the transport couldn't take.</summary>
        private void DropHandoffSession()
        {
            ResponseData = new AuthResponse();
            _tokenExpiry = DateTime.MinValue;
            _sessionUsedAuthHandoff = false;
            _returnToPackage = null;
            _userData = null;
            _handoffSessionJson = null;
            _handoffSessionId = null;
            _handoffToken = null;
        }

        /// <summary>
        /// Clears all auth/session state and assigns a new session ID. Used by StartNewSession before re-authenticating.
        /// Call Authenticate(clearStateFirst: false) after this so the new session ID is preserved.
        /// Also ends the auth attempt in progress, if any (for example a device auth retrying while offline): its coroutines stop
        /// at their next step without applying a result, and the next Authenticate() starts fresh instead of being ignored.
        /// </summary>
        internal void ClearSessionAndPrepareForNew()
        {
            _sessionGeneration++;
            _attemptActive = false;
            _setUserDataReAuthActive = false;
            ClearAuthenticationState();
            _payload.sessionId = Guid.NewGuid().ToString();
        }

        /// <summary>
        /// StartNewSession waits a frame or more before Authenticate while pairing resolves. SetUserData in between keeps
        /// what it's given, as it does once device auth is out, instead of refusing it for a session not signed in yet.
        /// </summary>
        internal void MarkSignInScheduled() => _signInScheduled = true;
        
        /// <summary>
        /// Takes the authentication handoff from external launcher apps and returns its session JSON, or null when there is none.
        /// Looks for auth_handoff parameter in command line args, Android intents, or WebGL query params, and takes each delivery once (<see cref="ReadAuthHandoff(bool)"/>).
        /// For TestRunner: tests can inject payload via SetAuthHandoffForTesting so the flow can be asserted without a real intent.
        /// Invalid payload: logs and returns null (same as if no handoff); normal device authentication runs in AuthenticateCoroutine.
        /// </summary>
        /// <param name="hasToken">True when the session carries a token, which is what lets it stand in for an identity.</param>
        private static string TakeAuthHandoffSession(out bool hasToken)
        {
            hasToken = false;
            string handoffPayload = ReadAuthHandoff(consume: true);
            if (string.IsNullOrEmpty(handoffPayload)) return null;
            string json = ApplicableHandoffJson(handoffPayload, out AuthResponse session);
            hasToken = session != null && !string.IsNullOrEmpty(session.Token);
            return json;
        }

        /// <summary>
        /// The session JSON in a delivered auth_handoff when it can be applied, with what it deserialised to. Otherwise null,
        /// with the reason logged: not JSON, or a session that has already expired (<see cref="HandoffTokenExpiry"/>).
        /// Checked before anything acts on the handoff (the pairing gate, ending a running session), so applying it can't fail.
        /// </summary>
        private static string ApplicableHandoffJson(string payload, out AuthResponse session)
        {
            session = null;
            string normalized = NormalizeHandoffPayload(payload);
            if (string.IsNullOrEmpty(normalized))
            {
                Logcat.Warning("auth_handoff was present but could not be normalized to JSON; continuing with device authentication.");
                return null;
            }
            AuthResponse parsed = null;
            try
            {
                parsed = JsonConvert.DeserializeObject<AuthResponse>(normalized);
            }
            catch (Exception e)
            {
                Logcat.Error($"Failed to parse auth response: {e.Message}");
            }
            if (parsed == null)
            {
                Logcat.Warning("auth_handoff was present but the session could not be applied; continuing with device authentication.");
                return null;
            }
            DateTime expiry = HandoffTokenExpiry(parsed);
            if (expiry <= DateTime.UtcNow)
            {
                // Info, not Warning: release builds drop warnings.
                Logcat.Info($"The session handed over by the launcher expired at {expiry:u}.");
                return null;
            }
            session = parsed;
            return normalized;
        }

        private const string AuthHandoffKey = "auth_handoff";

        /// <summary>
        /// The command-line or WebGL URL handoff already applied. Those can't be cleared and don't change while the process
        /// runs, so each is applied once. Static because those sources belong to the process: a recreated subsystem mustn't
        /// apply them again.
        /// </summary>
        private static string _appliedFixedAuthHandoff;

        /// <summary>
        /// The auth_handoff waiting to be applied, or null. With consume, nothing returns it again, so a later Authenticate()
        /// (StartNewSession, re-auth near expiry) doesn't replay it: the intent extra is removed, and a command-line or WebGL URL
        /// value is remembered. An intent extra present after that is a new delivery to the running app.
        /// </summary>
        private static string ReadAuthHandoff(bool consume)
        {
            if (!string.IsNullOrEmpty(_authHandoffForTesting))
            {
                string injected = _authHandoffForTesting;
                if (consume) _authHandoffForTesting = null;
                return injected;
            }
            string intentPayload = Utils.GetAndroidIntentParam(AuthHandoffKey);
            if (!string.IsNullOrEmpty(intentPayload))
            {
                if (consume) Utils.RemoveAndroidIntentParam(AuthHandoffKey);
                return intentPayload;
            }
            string fixedPayload = _fixedAuthHandoffForTesting ?? Utils.GetCommandLineArg(AuthHandoffKey);
#if UNITY_WEBGL && !UNITY_EDITOR
            if (string.IsNullOrEmpty(fixedPayload))
                fixedPayload = Utils.GetQueryParam(AuthHandoffKey, Application.absoluteURL);
#endif
            if (string.IsNullOrEmpty(fixedPayload) || fixedPayload == _appliedFixedAuthHandoff) return null;
            if (consume) _appliedFixedAuthHandoff = fixedPayload;
            return fixedPayload;
        }

        /// <summary>
        /// True when a handoff is waiting that would replace this session: one a launcher delivered to the running app (a new
        /// intent). The caller starts a new session, whose Authenticate() applies it. A handoff carrying this session is
        /// App 2 returning the launcher's own session, and one that can't be applied (unreadable, expired, or without a token
        /// this transport can use) would only cost the session it replaced: both are consumed here instead, so the session
        /// carries on and a later StartNewSession() doesn't adopt them.
        /// </summary>
        internal bool HasNewAuthHandoff()
        {
            string payload = ReadAuthHandoff(consume: false);
            if (string.IsNullOrEmpty(payload)) return false;
            ApplicableHandoffJson(payload, out AuthResponse session);
            bool currentSession = session != null && CarriesCurrentSession(session);
            // A session without a token comes from a launcher on the ArborInsightsClient transport, and only that transport
            // can use it.
            bool usable = session != null
                && (!string.IsNullOrEmpty(session.Token) || _getTransport?.Invoke()?.IsServiceTransport == true);
            if (usable && !currentSession) return true;
            ReadAuthHandoff(consume: true);
            Logcat.Info(currentSession
                ? "Ignored an auth_handoff carrying the current session; the session continues."
                : "Ignored an auth_handoff that can't be applied; the current session continues.");
            return false;
        }

        /// <summary>
        /// True when a handoff carries this app's own session, which App 2 is returning. Matched on SessionId, which App 2 sends
        /// back unchanged even when its transport strips the token or it re-authenticated, and on UserData: a launcher that set
        /// new user data keeps its SessionId, so a handoff with other user data is the launcher handing over the next learner.
        /// An SDK before 3.0 sends no SessionId, so the token is compared then.
        /// </summary>
        private bool CarriesCurrentSession(AuthResponse handoff)
        {
            if (!string.IsNullOrEmpty(handoff.SessionId))
                return handoff.SessionId == HandoffSessionId && SameUserData(handoff.UserData, ResponseData?.UserData);
            return !string.IsNullOrEmpty(handoff.Token) && handoff.Token == ResponseData?.Token;
        }

        private static bool SameUserData(Dictionary<string, string> a, Dictionary<string, string> b)
        {
            if ((a?.Count ?? 0) != (b?.Count ?? 0)) return false;
            if (a == null || b == null) return true;
            foreach (var kvp in a)
                if (!b.TryGetValue(kvp.Key, out var value) || value != kvp.Value) return false;
            return true;
        }

        /// <summary>
        /// This session's id in the handoffs it sends: the launcher's, for a session adopted from a handoff, so it survives every
        /// app it passes through; otherwise the session id device authentication sent. A new session gets a new one.
        /// </summary>
        private string HandoffSessionId => !string.IsNullOrEmpty(_handoffSessionId) ? _handoffSessionId : _payload?.sessionId;

        /// <summary>
        /// Returns the JSON string to use for handoff: if the value is raw JSON (starts with '{') use as-is;
        /// if it is base64-encoded JSON, decode and return the decoded string. Returns null if decoding fails or result is not JSON.
        /// </summary>
        private static string NormalizeHandoffPayload(string value)
        {
            if (string.IsNullOrEmpty(value)) return null;
            string s = value.Trim();
            if (s.StartsWith("{")) return s;
            try
            {
                byte[] bytes = Convert.FromBase64String(s);
                string decoded = Encoding.UTF8.GetString(bytes);
                if (string.IsNullOrEmpty(decoded)) return null;
                decoded = decoded.Trim();
                Logcat.Info("Normalized handoff payload from base64");
                if (decoded.StartsWith("{")) return decoded;
            }
            catch
            {
                // Not valid base64; treat as raw and let ParseAuthResponse validate
                return s;
            }
            return null;
        }

        /// <summary>Testing only. Injects the next auth_handoff payload so the next Authenticate() sees it (e.g. to simulate App 2 receiving handoff from App 1). Cleared after one use.</summary>
        internal static void SetAuthHandoffForTesting(string handoffJson)
        {
            _authHandoffForTesting = handoffJson;
        }

        /// <summary>
        /// Testing only. Stands in for a command-line or WebGL URL auth_handoff, which stays for the life of the process,
        /// unlike the one-shot <see cref="SetAuthHandoffForTesting"/> (an intent extra, removed once read).
        /// </summary>
        internal static void SetFixedAuthHandoffForTesting(string handoffJson)
        {
            _fixedAuthHandoffForTesting = handoffJson;
        }

        /// <summary>Testing only. Clears any injected auth_handoff payload.</summary>
        internal static void ClearAuthHandoffForTesting()
        {
            _authHandoffForTesting = null;
            _fixedAuthHandoffForTesting = null;
        }

        /// <summary>Testing only. Forgets the fixed handoff already applied, as a new process would.</summary>
        internal static void ResetAppliedAuthHandoffForTesting()
        {
            _appliedFixedAuthHandoff = null;
        }

        private static string _authHandoffForTesting;
        private static string _fixedAuthHandoffForTesting;

        public bool SessionUsedAuthHandoff() => _sessionUsedAuthHandoff;

        /// <summary>
        /// Builds the JSON payload passed via the auth_handoff Android intent extra.
        /// Includes all session credentials plus re-auth fields (AppToken, OrgToken, OrgId, DeviceId)
        /// so the receiving app and its ArborInsightsClient service can fully adopt the session, and SessionId, which the receiving
        /// app sends back unchanged so a launcher still running keeps its session (<see cref="HasNewAuthHandoff"/>) while the
        /// user data is unchanged too.
        /// When includeReturnToPackage is true, adds ReturnToPackage (current app's identifier) so the receiving app can return the session when assessment completes.
        /// </summary>
        internal string GetHandoffJson(bool includeReturnToPackage = false)
        {
            if (ResponseData == null || !Authenticated) return null;

            // Use real token expiry from JWT decode; fall back to 24h if not set
            long expiryMs = _tokenExpiry > DateTime.UtcNow
                ? ((DateTimeOffset)_tokenExpiry).ToUnixTimeMilliseconds()
                : ((DateTimeOffset)DateTime.UtcNow.AddHours(24)).ToUnixTimeMilliseconds();

            var handoff = new Dictionary<string, object>
            {
                ["Token"]             = ResponseData.Token ?? "",
                ["Secret"]            = ResponseData.Secret ?? "",
                ["AppId"]             = ResponseData.AppId ?? _payload?.appId ?? "",
                ["UserId"]            = ResponseData.UserId?.ToString() ?? "",
                ["UserData"]          = ResponseData.UserData != null ? new Dictionary<string, string>(ResponseData.UserData) : new Dictionary<string, string>(),
                ["DeviceId"]          = _payload?.deviceId ?? "",
                ["AppToken"]          = _payload?.appToken ?? "",
                ["OrgToken"]          = _payload?.orgToken ?? "",
                // The org this session signed in to (SDK-106); a backend from before SDK-100 leaves the legacy credential's.
                ["OrgId"]             = !string.IsNullOrEmpty(ResponseData.OrgId) ? ResponseData.OrgId : _payload?.orgId ?? "",
                ["TokenExpirationMs"] = expiryMs,
                ["SessionId"]         = HandoffSessionId ?? "",
            };
            if (includeReturnToPackage)
                handoff["ReturnToPackage"] = Application.identifier ?? "";
            return JsonConvert.SerializeObject(handoff);
        }

        /// <summary>Returns the stored returnToPackage from the handoff (so the assessment app can launch back to the launcher), then clears it so it is only used once.</summary>
        internal string GetAndClearReturnToPackage()
        {
            var value = _returnToPackage;
            _returnToPackage = null;
            return value;
        }
        
        /// <summary>
        /// Update user data (userData only) and reauthenticate to sync with server.
        /// Session userId is read-only and set only by the backend. Merges existing UserData with the optional id (userData.id) and additionalUserData, then sends via re-auth.
        /// </summary>
        /// <param name="id">Optional primary user identifier (maps to userData.id); can be null to clear or when only updating additional fields.</param>
        /// <param name="additionalUserData">Optional key-value pairs to merge with existing UserData (overwrites existing keys). May be empty to clear all userData.</param>
        public void SetUserData(string id = null, Dictionary<string, string> additionalUserData = null)
        {
            if (!Authenticated && (_offlineSignInReported || _deviceAuthPending || _signInScheduled || _attemptActive))
            {
                // The session's sign-in hasn't finished: scheduled by StartNewSession, device auth out or retrying offline (an
                // app with no login records anyway), GET config out, the PIN or email prompt up, or signed in offline. Keep it
                // with the session (a replay sends it) and sync it once it signs in.
                _offlineUserData ??= new Dictionary<string, string>();
                if (!string.IsNullOrEmpty(id)) _offlineUserData["id"] = id;
                if (additionalUserData != null)
                    foreach (var kvp in additionalUserData) _offlineUserData[kvp.Key] = kvp.Value;
                _userData ??= new Dictionary<string, string>();
                foreach (var kvp in _offlineUserData) _userData[kvp.Key] = kvp.Value;
                SaveSignIn();
                Logcat.Info("Not signed in yet: the user data is saved with the session and synced once it signs in.");
                return;
            }
            if (!Authenticated)
            {
                Logcat.Warning("Cannot set user data - not authenticated. Call Authenticate() first.");
                return;
            }

            if (_stopping || _attemptActive)
            {
                Logcat.Warning("Authentication in progress. Unable to sync user data.");
                return;
            }

            // Build merged user data: start from current response, then apply id (userData.id) and additionalUserData. Do not set session userId (read-only, set by backend).
            var merged = ResponseData?.UserData != null
                ? new Dictionary<string, string>(ResponseData.UserData)
                : new Dictionary<string, string>();

            // Do not send id when it equals the session userId (anonymizedUserId); that would cause the server to hash an already-hashed value.
            string anonymizedUserId = ResponseData?.UserId?.ToString();
            if (!string.IsNullOrEmpty(id) && id != anonymizedUserId)
                merged["id"] = id;

            if (additionalUserData != null)
            {
                foreach (var kvp in additionalUserData)
                    merged[kvp.Key] = kvp.Value;
            }

            _userData = merged;
            SaveSignIn();

            // Reauthenticate to sync with server. Do not fire OnSucceeded/OnAuthCompleted (users think they are just updating user reference).
            // Completion is reported via OnUserDataSyncCompleted only; tests and optional app code can subscribe there.
            _attemptActive = true;
            _runner.StartCoroutine(CoSetUserDataReAuth());
        }

        /// <summary>Runs the re-auth for SetUserData; on completion invokes OnUserDataSyncCompleted only (not AuthSucceeded/OnAuthCompleted).</summary>
        private IEnumerator CoSetUserDataReAuth()
        {
            _setUserDataReAuthActive = true;
            bool reported = false;
            yield return AuthRequestCoroutine((success, errorMsg) =>
            {
                reported = true;
                _setUserDataReAuthActive = false;
                _attemptActive = false;
                OnUserDataSyncCompleted?.Invoke(success, errorMsg ?? "");
            }, withRetry: false);
            // The session was cleared mid-request, so the request stopped without reporting (ClearSessionAndPrepareForNew reset the flags).
            if (!reported)
                OnUserDataSyncCompleted?.Invoke(false, "The session ended before user data was synced.");
        }
        
        /// <summary>
        /// The id lib-backend names an email or text answer's user by: an email lowercased and trimmed, as its email sign-in
        /// reads it; a text answer as typed. It sends this id back in userData only when the org keeps PII.
        /// </summary>
        internal static string AnswerUserId(string loginType, string loginValue) =>
            loginType == "email" ? loginValue.Trim().ToLowerInvariant() : loginValue;

        /// <summary>True when the dict has a non-empty "type" (user authentication or custom). Without type, we omit authMechanism so device authentication sends no auth_mechanism (prompt/inputSource alone are not meaningful).</summary>
        private static bool IsAuthMechanismMeaningful(Dictionary<string, string> dict)
        {
            if (dict == null || dict.Count == 0) return false;
            return dict.TryGetValue("type", out var type) && !string.IsNullOrEmpty(type);
        }

        private Dictionary<string, string> CreateAuthMechanismDict()
        {
            var dict = new Dictionary<string, string>();

            // SetUserData re-auth must send type=custom with userData; do not use current _authMechanism (e.g. email).
            if (_setUserDataReAuthActive && _userData != null)
            {
                dict["type"] = "custom";
                dict["inputSource"] = "user";
                foreach (var item in _userData)
                {
                    if (item.Key != "type" && item.Key != "prompt" && item.Key != "inputSource")
                        dict[item.Key] = item.Value;
                }
                // lib-backend names a custom sign-in's user from its id (else email, name or username) and drops the user it had
                // when there's none. When the org keeps no PII it sends back no id, so keep the user the answer named.
                bool answered = !string.IsNullOrEmpty(_enteredAuthValue) && (_authMechanism?.type == "email" || _authMechanism?.type == "text");
                if (answered && !dict.Keys.Any(k => string.Equals(k, "id", StringComparison.OrdinalIgnoreCase)))
                    dict["id"] = AnswerUserId(_authMechanism.type, _enteredAuthValue);
                return dict;
            }

            // When we have an explicit auth mechanism (assessmentPin, email, text), use it so second-stage auth sends the correct type and prompt. Exclude "none" so that after anonymous session we still send type=custom when _userData is set (SetUserData re-auth).
            bool useExplicitMechanism = _authMechanism != null && !string.IsNullOrEmpty(_authMechanism.type) && _authMechanism.type != "custom" && !string.Equals(_authMechanism.type, "none", StringComparison.OrdinalIgnoreCase);
            if (useExplicitMechanism)
            {
                if (!string.IsNullOrEmpty(_authMechanism.type)) dict["type"] = _authMechanism.type;
                dict["prompt"] = _authMechanism.prompt ?? "";
                // Domain is client-only (prompting and building full email for prompt); server does not use it in the request.
                if (!string.IsNullOrEmpty(_authMechanism.inputSource)) dict["inputSource"] = _authMechanism.inputSource;
                return dict;
            }

            // Custom auth when we have a userData dictionary to send (may be empty so developers can clear all userData). Session userId is not set by client. Only when _userData is non-null (set from response or SetUserData); when null we skip so first request does not send type=custom.
            if (_userData != null)
            {
                dict["type"] = "custom";
                dict["inputSource"] = "user";
                foreach (var item in _userData)
                {
                    if (item.Key != "type" && item.Key != "prompt" && item.Key != "inputSource")
                        dict[item.Key] = item.Value;
                }
                return dict;
            }

            if (_authMechanism == null) return dict;
            if (!string.IsNullOrEmpty(_authMechanism.type)) dict["type"] = _authMechanism.type;
            if (!string.IsNullOrEmpty(_authMechanism.prompt)) dict["prompt"] = _authMechanism.prompt;
            if (!string.IsNullOrEmpty(_authMechanism.inputSource)) dict["inputSource"] = _authMechanism.inputSource;
            return dict;
        }

        /// <summary>
        /// Set the input source for authentication (e.g., "user", "QRlms")
        /// This indicates how the authentication value was provided
        /// </summary>
        /// <param name="inputSource">The input source value (defaults to "user" if not set)</param>
        public void SetInputSource(string inputSource)
        {
            if (_authMechanism != null) _authMechanism.inputSource = inputSource;
        }

        private void GetConfigData()
        {
            var config = Configuration.Instance;
            _runtimeAuth.enableAutoStartAuthentication = config != null ? config.enableAutoStartAuthentication : true;
            _runtimeAuth.enableReturnTo = config != null ? config.enableReturnTo : true;
            _runtimeAuth.enableAutoStartModules = config != null ? config.enableAutoStartModules : true;
            _runtimeAuth.enableAutoAdvanceModules = config != null ? config.enableAutoAdvanceModules : true;

            var configData = Utils.ExtractConfigData(config);
            if (!configData.isValid)
                return;

            // Establish subsystem defaults for device/partner/tags when runtime auth is first loaded (e.g. constructor / Awake sequence).
            string deviceIdFromSubsystem = Abxr.GetDeviceId();
            _runtimeAuth.deviceId = !string.IsNullOrEmpty(deviceIdFromSubsystem) ? deviceIdFromSubsystem : _payload.deviceId;
            _runtimeAuth.partner = "none";
            _runtimeAuth.tags = null;

            _runtimeAuth.useAppTokens = configData.useAppTokens;
            _runtimeAuth.buildType = configData.buildType ?? "production";
            if (configData.useAppTokens)
            {
                _runtimeAuth.appToken = configData.appToken;
                _runtimeAuth.orgToken = configData.orgToken;
            }
            else
            {
                _runtimeAuth.appId = configData.appId;
                _runtimeAuth.orgId = configData.orgId;
                _runtimeAuth.authSecret = configData.authSecret;
            }
            _runtimeAuth.CopyAuthFieldsTo(_payload);
        }

        /// <summary>
        /// When ArborMdmClient is available and connected: updates deviceId, partner, tags from MDM; for production_custom that is all we accept (org credentials stay from config). For other build types, updates orgToken (app tokens) or orgId/authSecret (legacy) from MDM.
        /// When MDM is not available, returns immediately (runtime auth is updated by Abxr.SetOrgId/SetAuthSecret/SetDeviceId directly).
        /// </summary>
        private void GetArborData()
        {
            if (_ArborMdmClient == null || !_ArborMdmClient.IsConnected())
                return;

            // MDM available: always accept deviceId, partner, tags from Arbor.
            _runtimeAuth.partner = "arborxr";
            _runtimeAuth.deviceId = Abxr.GetDeviceId();
            _runtimeAuth.tags = Abxr.GetDeviceTags();

            // production_custom: only deviceId/partner/tags from MDM; org credentials stay from config.
            if (_runtimeAuth.buildType == "production_custom")
            {
                _runtimeAuth.CopyAuthFieldsTo(_payload);
                return;
            }

            // Non-production_custom: update auth from MDM (dynamic org token or orgId/authSecret).
            if (_runtimeAuth.useAppTokens)
            {
                try
                {
                    string fingerprint = Abxr.GetFingerprint();
                    string orgId = Abxr.GetCredentialOrgId();
                    string dynamicToken = Utils.BuildOrgTokenDynamic(orgId, fingerprint);
                    if (!string.IsNullOrEmpty(dynamicToken))
                        _runtimeAuth.orgToken = dynamicToken;
                }
                catch (Exception ex)
                {
                    Logcat.Error($"BuildOrgTokenDynamic failed: {ex.Message}\n" +
                                  $"Exception Type: {ex.GetType().Name}\n" +
                                  $"Stack Trace: {ex.StackTrace ?? "No stack trace available"}");
                }
            }
            else
            {
                _runtimeAuth.orgId = Abxr.GetCredentialOrgId();
                try
                {
                    _runtimeAuth.authSecret = Abxr.GetFingerprint();
                }
                catch (Exception ex)
                {
                    Logcat.Error($"Authentication initialization failed: {ex.Message}\n" +
                                  $"Exception Type: {ex.GetType().Name}\n" +
                                  $"Stack Trace: {ex.StackTrace ?? "No stack trace available"}");
                }
            }

            _runtimeAuth.CopyAuthFieldsTo(_payload);
        }

#if UNITY_WEBGL && !UNITY_EDITOR
        private void GetQueryData()
        {
            if (_runtimeAuth.buildType == "production_custom")
                return;
            string orgTokenQuery = Utils.GetQueryParam("org_token", Application.absoluteURL);
            if (!string.IsNullOrEmpty(orgTokenQuery))
            {
                _runtimeAuth.orgToken = orgTokenQuery;
                _runtimeAuth.CopyAuthFieldsTo(_payload);
            }

            _webglQueryAssessmentPin = null;
            string pinFromOrgJwt = TryGetAssessmentPinFromOrgTokenPayload(_runtimeAuth.orgToken);
            if (!string.IsNullOrEmpty(pinFromOrgJwt))
            {
                _webglQueryAssessmentPin = pinFromOrgJwt;
                return;
            }

            string pinQuery = Utils.GetQueryParam("assessment_pin", Application.absoluteURL);
            if (string.IsNullOrEmpty(pinQuery))
                pinQuery = Utils.GetQueryParam("assessmentPin", Application.absoluteURL);
            if (!string.IsNullOrWhiteSpace(pinQuery))
                _webglQueryAssessmentPin = pinQuery.Trim();
        }

        private static string GetOrCreateDeviceId()
        {
            if (PlayerPrefs.HasKey(DeviceIdKey))
                return PlayerPrefs.GetString(DeviceIdKey);
            string newGuid = Guid.NewGuid().ToString();
            PlayerPrefs.SetString(DeviceIdKey, newGuid);
            PlayerPrefs.Save();
            return newGuid;
        }
#elif (UNITY_STANDALONE_WIN || UNITY_STANDALONE_OSX) && !UNITY_EDITOR
        private void GetQueryData()
        {
            if (_runtimeAuth.buildType == "production_custom")
                return;
            string orgToken = Utils.GetOrgTokenFromDesktopSources();
            if (!string.IsNullOrEmpty(orgToken))
            {
                _runtimeAuth.orgToken = orgToken;
                _runtimeAuth.CopyAuthFieldsTo(_payload);
            }
        }
#endif

        private static bool LooksLikeJwt(string value)
        {
            if (string.IsNullOrEmpty(value)) return false;
            var parts = value.Split('.');
            return parts.Length == 3;
        }

        private void SetSessionData()
        {
            _payload.deviceModel = DeviceModel.deviceModel;
#if UNITY_ANDROID && !UNITY_EDITOR
            if (Configuration.Instance.recordIpAddress) _payload.ipAddress = Utils.GetIPAddress();
            
            // Read build_fingerprint from Android manifest
            _payload.buildFingerprint = Utils.GetAndroidManifestMetadata("com.arborxr.abxrlib.build_fingerprint");
            
            var currentAssembly = Assembly.GetExecutingAssembly();
            AssemblyName[] referencedAssemblies = currentAssembly.GetReferencedAssemblies();
            foreach (AssemblyName assemblyName in referencedAssemblies)
            {
                if (assemblyName.Name == "XRDM.SDK.External.Unity")
                {
                    _payload.xrdmVersion = assemblyName.Version.ToString();
                    break;
                }
            }
#endif
            //TODO Geolocation
        }
        
        private bool ParseAuthResponse(string responseText, bool handoff = false)
        {
            try
            {
                ResponseData = JsonConvert.DeserializeObject<AuthResponse>(responseText);
                // For non-handoff paths, Token is required. For handoff, it may be absent when App A used the
                // ArborInsightsClient transport (which doesn't require Token in its auth response).
                if (!handoff && string.IsNullOrEmpty(ResponseData.Token))
                {
                    throw new Exception("Invalid authentication response - missing token");
                }
            }
            catch (Exception e)
            {
                Logcat.Error($"Failed to parse auth response: {e.Message}");
                return false;
            }
            
            if (!string.IsNullOrEmpty(_enteredAuthValue))
            {
                // Initialize UserData if it's null
                ResponseData.UserData ??= new Dictionary<string, string>();
                string keyName = _authMechanism?.type == "email" ? "email" : "text";
                ResponseData.UserData[keyName] = _enteredAuthValue;
            }

            if (ResponseData.Modules?.Count > 1)
            {
                ResponseData.Modules = ResponseData.Modules.OrderBy(m => m.Order).ToList();
            }
            
            if (handoff)
            {
                DateTime expiry = HandoffTokenExpiry(ResponseData);
                if (expiry <= DateTime.UtcNow)
                {
                    // Info, not Warning: release builds drop warnings.
                    Logcat.Info($"The session handed over by the launcher expired at {expiry:u}.");
                    ResponseData = new AuthResponse();
                    return false;
                }
                _tokenExpiry = expiry;
                Logcat.Info($"Auth handoff applied. Modules: {ResponseData.Modules?.Count ?? 0}. Token expires at {expiry:u}.");
                _sessionUsedAuthHandoff = true;
                _returnToPackage = ResponseData?.ReturnToPackage;
                // A launcher on an SDK before 3.0 sends none; the session still needs one to come back to this app.
                _handoffSessionId = !string.IsNullOrEmpty(ResponseData.SessionId) ? ResponseData.SessionId : Guid.NewGuid().ToString();
                _handoffToken = ResponseData.Token;
                ResponseData.UserData ??= new Dictionary<string, string>();
                _userData = new Dictionary<string, string>(ResponseData.UserData);

                // AuthenticateCoroutine gives the session to the transport (the ArborInsightsClient service has no session
                // otherwise, since the handoff skips AuthRequestCoroutine), runs GET config, then AuthSucceeded (user auth not
                // re-required after handoff).
                _handoffSessionJson = responseText;
                _deviceAuthDeferredByHandoff = true;
                return true;
            }
            
            // Decode JWT with error handling
            Dictionary<string, object> decodedJwt = Utils.DecodeJwt(ResponseData.Token);
            if (decodedJwt == null)
            {
                Logcat.Error("Failed to decode JWT token");
                return false;
            }
                    
            if (!decodedJwt.ContainsKey("exp"))
            {
                Logcat.Error("JWT token missing expiration field");
                return false;
            }
                    
            try
            {
                _tokenExpiry = DateTimeOffset.FromUnixTimeSeconds((long)decodedJwt["exp"]).UtcDateTime;
            }
            catch (Exception e)
            {
                Logcat.Error($"Invalid JWT token expiration {e.Message}");
                return false;
            }
            
            return true;
        }

        /// <summary>
        /// When a handed-over token expires: its exp claim, then the launcher's TokenExpirationMs, then 24 hours from now
        /// (a launcher on the ArborInsightsClient transport sends no token). The claim comes first because launchers write
        /// now + 24 hours as TokenExpirationMs when their own expiry is unknown or already past.
        /// </summary>
        private static DateTime HandoffTokenExpiry(AuthResponse handoff)
        {
            var jwt = Utils.TryDecodeJwtPayload(handoff.Token);
            if (jwt != null && jwt.TryGetValue("exp", out var exp))
            {
                try { return DateTimeOffset.FromUnixTimeSeconds(Convert.ToInt64(exp)).UtcDateTime; }
                catch (Exception) { /* not a Unix time; fall through */ }
            }
            // Smaller values aren't milliseconds after 2001 (seconds, or a placeholder such as 0), so they count as absent.
            if (handoff.TokenExpirationMs >= 1_000_000_000_000L)
            {
                try { return DateTimeOffset.FromUnixTimeMilliseconds(handoff.TokenExpirationMs.Value).UtcDateTime; }
                catch (ArgumentOutOfRangeException) { /* past year 9999; fall through */ }
            }
            return DateTime.UtcNow.AddHours(24);
        }

        // ── Testing only (For TestRunner) ───────────────────────────────

        /// <summary>Testing only. Overwrites runtime auth with the given config so Authenticate() uses it instead of loading from Configuration. ApplyAbxrOverridesToRuntimeAuth still runs and applies Abxr.SetOrgId/SetAuthSecret/SetDeviceId. Only overwrites enableAutoStartAuthentication when config has it set (HasValue). Mirrors ExtractConfigData: when buildType is "production" (not production_custom), orgToken/orgId/authSecret are not accepted and are cleared.</summary>
        internal void SetRuntimeAuthForTesting(RuntimeAuthConfig config)
        {
            if (config == null) return;
            _runtimeAuth.useAppTokens = config.useAppTokens;
            _runtimeAuth.appToken = config.appToken;
            _runtimeAuth.orgToken = config.orgToken;
            _runtimeAuth.appId = config.appId;
            _runtimeAuth.orgId = config.orgId;
            _runtimeAuth.authSecret = config.authSecret;
            _runtimeAuth.buildType = config.buildType ?? "production";
            if (config.enableAutoStartAuthentication.HasValue)
                _runtimeAuth.enableAutoStartAuthentication = config.enableAutoStartAuthentication;
            if (config.enableReturnTo.HasValue)
                _runtimeAuth.enableReturnTo = config.enableReturnTo;
            if (config.enableAutoStartModules.HasValue)
                _runtimeAuth.enableAutoStartModules = config.enableAutoStartModules;
            if (config.enableAutoAdvanceModules.HasValue)
                _runtimeAuth.enableAutoAdvanceModules = config.enableAutoAdvanceModules;
            _runtimeAuth.authMechanism = config.authMechanism;
            // Production (non-custom) does not accept org credentials from config; they must come from device/MDM at runtime (same as ExtractConfigData).
            if (_runtimeAuth.buildType == "production")
            {
                _runtimeAuth.orgToken = null;
                _runtimeAuth.orgId = null;
                _runtimeAuth.authSecret = null;
            }
            _runtimeAuth.CopyAuthFieldsTo(_payload);
            _useInjectedRuntimeAuthForTesting = true;
        }

        /// <summary>Testing only. Applies only the fields set on overrides (e.g. enableAutoStartAuthentication) without replacing auth credentials. Used when a pending config is applied at subsystem creation so the Configuration asset is not modified.</summary>
        internal void ApplyRuntimeAuthOverridesForTesting(RuntimeAuthConfig overrides)
        {
            if (overrides == null) return;
            if (overrides.enableAutoStartAuthentication.HasValue)
                _runtimeAuth.enableAutoStartAuthentication = overrides.enableAutoStartAuthentication;
            if (overrides.enableReturnTo.HasValue)
                _runtimeAuth.enableReturnTo = overrides.enableReturnTo;
            if (overrides.enableAutoStartModules.HasValue)
                _runtimeAuth.enableAutoStartModules = overrides.enableAutoStartModules;
            if (overrides.enableAutoAdvanceModules.HasValue)
                _runtimeAuth.enableAutoAdvanceModules = overrides.enableAutoAdvanceModules;
            if (overrides.authMechanism != null)
                _runtimeAuth.authMechanism = overrides.authMechanism;
        }

        /// <summary>Returns enableAutoStartModules from runtime auth (loaded from Configuration in GetConfigData, or set via SetRuntimeAuthForTesting/ApplyRuntimeAuthOverridesForTesting).</summary>
        internal bool GetEffectiveEnableAutoStartModules()
        {
            return _runtimeAuth.enableAutoStartModules ?? Configuration.Instance?.enableAutoStartModules ?? true;
        }

        /// <summary>Returns enableAutoAdvanceModules from runtime auth (loaded from Configuration in GetConfigData, or set via SetRuntimeAuthForTesting/ApplyRuntimeAuthOverridesForTesting).</summary>
        internal bool GetEffectiveEnableAutoAdvanceModules()
        {
            return _runtimeAuth.enableAutoAdvanceModules ?? Configuration.Instance?.enableAutoAdvanceModules ?? true;
        }

        /// <summary>Returns enableReturnTo from runtime auth (loaded from Configuration in GetConfigData, or set via SetRuntimeAuthForTesting/ApplyRuntimeAuthOverridesForTesting).</summary>
        internal bool GetEffectiveEnableReturnTo()
        {
            return _runtimeAuth.enableReturnTo ?? Configuration.Instance?.enableReturnTo ?? true;
        }

        /// <summary>Returns enableAutoStartAuthentication from the runtime auth config (loaded from Configuration in GetConfigData, or set via SetRuntimeAuthForTesting).</summary>
        internal bool GetEnableAutoStartAuthentication()
        {
            return _runtimeAuth.enableAutoStartAuthentication ?? true;
        }

        /// <summary>Testing only. Clears the injected runtime auth flag so the next Authenticate() loads from Configuration again.</summary>
        internal void ClearRuntimeAuthInjectionForTesting()
        {
            _useInjectedRuntimeAuthForTesting = false;
        }

        // ── Runtime auth overrides (Abxr.SetOrgId / SetAuthSecret / SetDeviceId) ─────

        /// <summary>Updates runtime auth orgId. Called by subsystem when Abxr.SetOrgId() is used.</summary>
        internal void SetRuntimeAuthOrgId(string value)
        {
            if (_runtimeAuth != null)
                _runtimeAuth.orgId = value ?? "";
        }

        /// <summary>Updates runtime auth authSecret. Called by subsystem when Abxr.SetAuthSecret() is used.</summary>
        internal void SetRuntimeAuthAuthSecret(string value)
        {
            if (_runtimeAuth != null)
                _runtimeAuth.authSecret = value ?? "";
        }

        /// <summary>Updates runtime auth deviceId. Called by subsystem when Abxr.SetDeviceId() is used.</summary>
        internal void SetRuntimeAuthDeviceId(string value)
        {
            if (_runtimeAuth != null)
                _runtimeAuth.deviceId = value ?? "";
        }

        /// <summary>Applies current Abxr getters (GetCredentialOrgId, GetFingerprint, GetDeviceId, GetDeviceTags) to _runtimeAuth so values set via Abxr setters (or from MDM via GetDeviceTags) are used. Only overwrites when the getter returns a non-empty value so we do not wipe config/injected credentials with empty (e.g. Editor with no MDM). The org ID leaves out what a sign-in returned (SDK-106), so it never becomes what the next sign-in sends.</summary>
        private void ApplyAbxrOverridesToRuntimeAuth()
        {
            if (_runtimeAuth == null) return;
            string orgId = Abxr.GetCredentialOrgId();
            if (!string.IsNullOrEmpty(orgId))
                _runtimeAuth.orgId = orgId;
            string authSecret = Abxr.GetFingerprint();
            if (!string.IsNullOrEmpty(authSecret))
                _runtimeAuth.authSecret = authSecret;
            string deviceId = Abxr.GetDeviceId();
            if (!string.IsNullOrEmpty(deviceId))
                _runtimeAuth.deviceId = deviceId;
            string[] tags = Abxr.GetDeviceTags();
            if (tags != null && tags.Length > 0)
                _runtimeAuth.tags = tags;
        }
    }
}