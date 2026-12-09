using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using AbxrLib.Runtime.Core;
using AbxrLib.Runtime.Types;
using AbxrLib.Runtime.Services.Data;
using AbxrLib.Runtime.Services.Auth;
using AbxrLib.Runtime.Services.Pairing;
using AbxrLib.Runtime.Services.Telemetry;
using AbxrLib.Runtime.Services.Platform;
using AbxrLib.Runtime.Services.Transport;
#if !(UNITY_WEBGL && !UNITY_EDITOR)
using AbxrLib.Runtime.Services.Transport.Offline;
#endif
using AbxrLib.Runtime.Core.UI;
using Newtonsoft.Json;
using UnityEngine;

namespace AbxrLib.Runtime
{
    [DefaultExecutionOrder(-100)]
    internal class AbxrSubsystem : MonoBehaviour
    {
        // ── Singleton ────────────────────────────────────────────────
        internal static AbxrSubsystem Instance { get; private set; }

        /// <summary>For testing only. Resets static state that survives MonoBehaviour destruction.</summary>
        internal static void ResetStaticStateForTesting()
        {
            _assessmentStarted = false;
            _nextRuntimeAuthConfigForTesting = null;
            _simulateQuitInExitAfterAssessmentComplete = false;
            _unitTestSsoSimulationFromConfigAllowed = false;
            _nextPairingStoreForTesting = null;
            _nextPairingRedeemClientForTesting = null;
            _pairingPlatformSupportedForTesting = false;
            AbxrAuthService.ResetAppliedAuthHandoffForTesting();
            if (Instance != null) Instance._authService.ResetAuthStartedForTesting();
            Abxr.ResetQuitClosingEventDefaultsForTesting();
        }

        /// <summary>For testing only. When set before CreateSubsystem(), the pairing service keeps its pairing here instead of in PlayerPrefs.</summary>
        internal static IPairingStore NextPairingStoreForTesting
        {
            get => _nextPairingStoreForTesting;
            set => _nextPairingStoreForTesting = value;
        }
        private static IPairingStore _nextPairingStoreForTesting;

        /// <summary>For testing only. When set before CreateSubsystem(), the pairing service redeems through this instead of the network.</summary>
        internal static IPairingRedeemClient NextPairingRedeemClientForTesting
        {
            get => _nextPairingRedeemClientForTesting;
            set => _nextPairingRedeemClientForTesting = value;
        }
        private static IPairingRedeemClient _nextPairingRedeemClientForTesting;

        /// <summary>For testing only. Pairing runs only in Android and WebGL players; this lets a PlayMode test pair in the Editor. Read by the subsystem created afterwards.</summary>
        internal static bool PairingPlatformSupportedForTesting
        {
            get => _pairingPlatformSupportedForTesting;
            set => _pairingPlatformSupportedForTesting = value;
        }
        private static bool _pairingPlatformSupportedForTesting;

        /// <summary>For testing only. When true, ExitAfterAssessmentComplete() does not call EditorApplication.isPlaying = false / Application.Quit(); it logs and ends the coroutine so PlayMode tests can complete.</summary>
        internal static bool SimulateQuitInExitAfterAssessmentComplete
        {
            get => _simulateQuitInExitAfterAssessmentComplete;
            set => _simulateQuitInExitAfterAssessmentComplete = value;
        }
        private static bool _simulateQuitInExitAfterAssessmentComplete;

        /// <summary>For testing only. When true (set by PlayMode test base), <see cref="Configuration.unitTestSsoAccessToken"/> may simulate MDM <see cref="GetIsAuthenticated"/>/<see cref="GetAccessToken"/> in Editor/Development builds. Remains false during normal Editor Play Mode and dev players so AbxrLib test-only fields on the config asset do not affect apps.</summary>
        internal static bool UnitTestSsoSimulationFromConfigAllowed
        {
            get => _unitTestSsoSimulationFromConfigAllowed;
            set => _unitTestSsoSimulationFromConfigAllowed = value;
        }
        private static bool _unitTestSsoSimulationFromConfigAllowed;

        /// <summary>For testing only. When set before CreateSubsystem(), applied as overrides when the auth service is created (e.g. enableAutoStartAuthentication = false) so the Configuration asset is not modified.</summary>
        internal static RuntimeAuthConfig NextRuntimeAuthConfigForTesting
        {
            get => _nextRuntimeAuthConfigForTesting;
            set => _nextRuntimeAuthConfigForTesting = value;
        }
        private static RuntimeAuthConfig _nextRuntimeAuthConfigForTesting;

        /// <summary>For testing only. Exposes the auth service so tests can simulate auth success.</summary>
        internal AbxrAuthService AuthServiceForTesting => _authService;

        /// <summary>For testing only. The pairing service, for its state and stored pairing.</summary>
        internal AbxrPairingService PairingServiceForTesting => _pairingService;
        internal OfflineSettingsCache OfflineSettingsForTesting => _offlineSettings;
        internal bool AutomaticTelemetryRunningForTesting => _automaticTelemetryRunning;
        internal AbxrPairingService Pairing => _pairingService;

        /// <summary>For testing only. True when ArborMdmClient is available and connected (e.g. on Android device with MDM). Used to decide expected auth outcome in environment-dependent tests.</summary>
        internal bool IsArborMdmClientAvailableAndConnected => _arborMdmClient != null && _arborMdmClient.IsConnected();

        /// <summary>For testing only. True when transport selection has finished (REST or ArborInsights). Use before reading DeviceCanSupplyOrgCredentialForAuth so device/ArborInsights state is stable.</summary>
        internal bool TransportSelectionComplete => _transportSelectionComplete;

        /// <summary>For testing only. True when the device can supply org credentials for auth: MDM connected or ArborInsightsClient transport active (service supplies org). Read after transport selection is complete.</summary>
        internal bool DeviceCanSupplyOrgCredentialForAuth => IsArborMdmClientAvailableAndConnected || IsUsingArborInsightsTransport();

        /// <summary>For testing only. Exposes the data service so tests can inspect pending events/logs/telemetry.</summary>
        internal AbxrDataService DataServiceForTesting => _dataService;

        /// <summary>For testing only. REST transport when active; null when using ArborInsightsClient. Use for GetPending*ForTesting in PlayMode.</summary>
        internal AbxrTransportRest RestTransportForTesting => _transport as AbxrTransportRest;

        /// <summary>For testing only. Current transport (REST or ArborInsights). Use to check IsServiceTransport and call GetPending*ForTesting on any transport.</summary>
        internal IAbxrTransport GetTransportForTesting() => _transport;

        /// <summary>For testing only. Replaces the data transport, so a test can see what a flush sends.</summary>
        internal void SetTransportForTesting(IAbxrTransport transport) => _transport = transport;

        /// <summary>For testing only. True when the exit-or-return flow after an assessment has been started and not stopped.</summary>
        internal bool IsExitAfterAssessmentScheduledForTesting => _exitAfterAssessmentCoroutine != null;

        /// <summary>For testing only. Pending events from current transport; empty list when transport is null or service (device).</summary>
        internal List<EventPayload> GetPendingEventsForTesting() => _transport?.GetPendingEventsForTesting() ?? new List<EventPayload>();
        /// <summary>For testing only. Pending logs from current transport; empty when null or service.</summary>
        internal List<LogPayload> GetPendingLogsForTesting() => _transport?.GetPendingLogsForTesting() ?? new List<LogPayload>();
        /// <summary>For testing only. Pending telemetry from current transport; empty when null or service.</summary>
        internal List<TelemetryPayload> GetPendingTelemetryForTesting() => _transport?.GetPendingTelemetryForTesting() ?? new List<TelemetryPayload>();

        // ── Services ─────────────────────────────────────────────────
        private AbxrAuthService _authService;
        private AbxrPairingService _pairingService;
        private PairingHost _pairingHost;
        private AbxrDataService _dataService;
        private AbxrTelemetryService _telemetryService;
        /// <summary>The org settings an offline launch needs (offline RFC D4, D7).</summary>
        private OfflineSettingsCache _offlineSettings;
        /// <summary>The app's own enableAutomaticTelemetry, before a config overwrote it.</summary>
        private bool _authoredAutomaticTelemetry;
        /// <summary>The org's automatic telemetry setting: from the last config, then this launch's. Null when nothing was ever cached.</summary>
        private bool? _orgAutomaticTelemetry;
        private bool _loggedTelemetryOff;
        private bool _automaticTelemetryRunning;
        /// <summary>The app called Abxr.TrackAutoTelemetry, which runs the collector whatever its own setting says.</summary>
        private bool _automaticTelemetryRequestedByApp;

        /// <summary>Where the offline queue and its settings live. WebGL keeps nothing between launches.</summary>
        private static string OfflineRoot =>
#if UNITY_WEBGL && !UNITY_EDITOR
            null;
#else
            AbxrTransportRest.QueueRootForTesting ?? DurableRecordQueue.DefaultRoot;
#endif
        private ArborMdmClient _arborMdmClient;
#if UNITY_ANDROID && !UNITY_EDITOR
	    private ArborInsightsClient _arborInsightsClient;
#endif
        private AbxrStorageService _storageService;
        private volatile IAbxrTransport _transport;
        private bool _transportSelectionComplete;
        private Coroutine _transportSelectionCoroutine;
        private SceneChangeDetector _sceneChangeDetector;
        private HeadsetDetector _headsetDetector;

        // ── Module state ─────────────────────────────────────────────
        private int _currentModuleIndex;
        private Action<string, string, string, string> _appOnInputRequested;
        /// <summary>
        /// The SDK's UI showed the latest sign-in request. Set when it's dispatched, not read from the handler later: an
        /// app that assigns OnInputRequested while the SDK's prompt is up leaves the request with that prompt.
        /// </summary>
        private bool _signInShownBySdkUi;

        // Developer-supplied overrides (bypass ArborMdmClient); null = not set.
        private string _overrideOrgId;
        private string _overrideAuthSecret;
        private string _overrideDeviceId;

        // ── Super metadata ───────────────────────────────────────────
        private const string SuperMetaDataPrefsKey = "AbxrSuperMetaData";
        private readonly Dictionary<string, string> _superMetaData = new();
        private static readonly HashSet<string> ReservedKeys = new()
            { "module", "moduleName", "moduleId", "moduleOrder" };

        // ── Duration tracking ────────────────────────────────────────
        private readonly Dictionary<string, DateTime> _assessmentStartTimes = new();
        private readonly Dictionary<string, DateTime> _objectiveStartTimes = new();
        private readonly Dictionary<string, DateTime> _interactionStartTimes = new();
        private readonly Dictionary<string, DateTime> _levelStartTimes = new();
        
        // Event start times for duration tracking
        private readonly Dictionary<string, DateTime> _timedEventStartTimes = new();
	
        // Lock for thread-safe access to assessment start times
        private readonly object _assessmentStartTimesLock = new();
	
        // Track whether any assessment has been started (either DEFAULT or user-initiated)
        private static bool _assessmentStarted;

        public static readonly long StartTimeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        private static readonly WaitForSecondsRealtime TransportPollWait = new WaitForSecondsRealtime(0.25f);
        private static readonly WaitForSecondsRealtime AuthStartPollWait = new WaitForSecondsRealtime(0.1f);
        /// <summary>How long identity waits for the ArborXR client after startup: the client's own initialization limit (SDK-60 decision 2).</summary>
        private const float ArborMdmClientWaitSeconds = 16f;
        private float _startRealtime;
        private bool _arborMdmClientInstalled;

        private Coroutine _delayedStartCoroutine;
        private Coroutine _exitAfterAssessmentCoroutine;
        private Coroutine _rateLimitCountdown;
        private bool _endSessionInProgress;

        internal bool HasAuthenticationStarted => _authService.HasAuthenticationStarted;

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }

            Instance = this;
            DontDestroyOnLoad(gameObject);

            if (GetComponent<TrackTargetGaze>() == null)
                gameObject.AddComponent<TrackTargetGaze>();

            var jsonVersion = typeof(JsonConvert).Assembly.GetName().Version;

            if (jsonVersion < new Version(13, 0, 0))
            {
	            Logcat.Error("Incompatible Newtonsoft.Json version loaded.");
            }

            // Create services
            _startRealtime = Time.realtimeSinceStartup;
#if UNITY_ANDROID && !UNITY_EDITOR
            if (Configuration.Instance.enableArborMdmClient)
            {
                _arborMdmClient = new ArborMdmClient();
                // Start bind early so it can complete while the scene loads; identity waits for it in a coroutine.
                _arborMdmClient.Initialize();
                _arborMdmClientInstalled = ArborMdmClient.IsClientPackageInstalled();
            }
#pragma warning disable CS0618 // Obsolete, but still honored until a later release removes the service path (SDK-69).
            if (Configuration.Instance.enableArborInsightsClient)
                _arborInsightsClient = new ArborInsightsClient();
#pragma warning restore CS0618
            if (_arborInsightsClient != null)
                _arborInsightsClient.Start();
#endif
            _authService = new AbxrAuthService(this, _arborMdmClient);
            if (_nextRuntimeAuthConfigForTesting != null)
            {
                _authService.ApplyRuntimeAuthOverridesForTesting(_nextRuntimeAuthConfigForTesting);
                _nextRuntimeAuthConfigForTesting = null;
            }
            _pairingHost = new PairingHost(this);
            _pairingService = new AbxrPairingService(_nextPairingStoreForTesting ?? new PlayerPrefsPairingStore(),
                _nextPairingRedeemClientForTesting ?? new UnityWebRequestPairingClient(this), _pairingHost);
            _nextPairingStoreForTesting = null;
            _nextPairingRedeemClientForTesting = null;
            _pairingService.OnStateChanged = OnPairingStateChanged;
            _pairingService.OnInputRequested = OnInputRequestedDispatch;
            _authService.SetPairedCredential(_pairingService);
            _offlineSettings = new OfflineSettingsCache(OfflineRoot);
            _authService.SetOfflineSettings(_offlineSettings);
            _authService.OnConfigReceived = OnConfigReceived;
            _transport = new AbxrTransportRest(_authService, this);
            _authService.SetTransportGetter(() => _transport);
            _dataService = new AbxrDataService(this, () => _transport, () => IsRecording);
            _telemetryService = new AbxrTelemetryService(this);
            _storageService = new AbxrStorageService(_authService, this, () => _transport, () => IsRecording);

            _transportSelectionComplete = false;
#if UNITY_ANDROID && !UNITY_EDITOR
#pragma warning disable CS0618 // Obsolete, but still honored until a later release removes the service path (SDK-69).
            if (Configuration.Instance.enableArborInsightsClient && _arborInsightsClient != null)
#pragma warning restore CS0618
                _transportSelectionCoroutine = StartCoroutine(WaitForTransportSelectionCoroutine());
            else
#endif
                _transportSelectionComplete = true;
            
            // Subscribe to OnAuthCompleted to start delayed DEFAULT assessment timer
            Abxr.OnAuthCompleted += OnAuthCompletedHandler;

            // Wire auth callbacks. Auth always invokes our dispatcher; we never call PresentKeyboard when the app has set OnInputRequested.
            // Records who showed each sign-in request, so a cleared session closes only the SDK's own prompt.
            _authService.OnInputRequested = (type, prompt, domain, error) =>
                _signInShownBySdkUi = DispatchInputRequest(type, prompt, domain, error);
            _authService.OnSucceeded = () => HandleAuthCompleted(true);
            _authService.OnSucceededAfterOfflineSignIn = () => HandleAuthCompleted(true, reportToApp: false);
            _authService.OnFailed = error =>
            {
                Logcat.Error($"Authentication failure: {error}");
                HandleAuthCompleted(false, error);
            };
            // No organization identity, or a suspended pairing: states a store install is expected to be in, not faults.
            _authService.OnFailedQuietly = reason =>
            {
                Logcat.Info($"Not authenticating: {reason}. The app runs without sending data.");
                HandleAuthCompleted(false, reason);
            };
            _authService.OnUserDataSyncCompleted = (success, errorMsg) => Abxr.OnUserDataSyncCompleted?.Invoke(success, errorMsg);

            // Super metadata is per-session; clear any persisted value so we start fresh each run.
            PlayerPrefs.DeleteKey(SuperMetaDataPrefsKey);
            PlayerPrefs.Save();
            LoadSuperMetaData();
            
            _sceneChangeDetector = new SceneChangeDetector();
            _sceneChangeDetector.Start();
            
            _headsetDetector = new HeadsetDetector(_authService, this);
            _headsetDetector.Start();
            
            // Publish authentication for the world-space UI to read. The UI is optional, so this is a one-way
            // hand-off through the registry rather than core assigning fields on UI types.
            AbxrUi.AuthBridge = _authService;

            // Log version/init result first so it always appears before any auth failure from the coroutine.
            var settings = Configuration.Instance;
            var configInvalid = !string.IsNullOrEmpty(Configuration.LastValidationErrorMessage);
            if (configInvalid)
            {
                var reason = Configuration.LastValidationErrorMessage ?? "required configuration missing or invalid";
                if (reason.StartsWith("Authentication error: ", StringComparison.Ordinal))
                    reason = reason.Substring("Authentication error: ".Length);
                Logcat.Error($"Version {AbxrLibVersion.Version} Initialization Failed: {reason} | {EnvironmentSummary.Describe(settings)}");
            }
            else
                Logcat.Info($"Version {AbxrLibVersion.Version} Initialized. {EnvironmentSummary.Describe(settings)}");

            // Auto-start auth (gated on transport selection so first auth uses correct backend).
            //
            // Invalid AbxrLib asset (missing/invalid credentials or rest URL): always use this coroutine path — do not
            // call HandleAuthCompleted from Awake. AbxrSubsystem.Awake runs during BeforeSceneLoad, before the scene
            // exists, so synchronous OnAuthCompleted would run with no subscribers; the coroutine waits a frame first.
            //
            // With no org credential from any source and no stored pairing, Authenticate() stops quietly: one Info line
            // and OnAuthCompleted(false, "No organization identity") through OnFailedQuietly, since a store install is
            // expected to be in that state (SDK-59 RFC D2). When credentials are present but can't be sent (malformed, a
            // missing App Token, a production_custom build without its org token), it fails at validation (before
            // AuthenticateCoroutine / device auth / HTTP). That invokes OnFailed → HandleAuthCompleted(false, …) →
            // Abxr.OnAuthCompleted(false, error). Same pipeline as the API refusing the credentials: Authenticated stays false,
            // no session; apps that continue without analytics should handle success == false (as for any failed auth).
            // This is not success == true (unlike a completed session with authMechanism none from the backend).
            // Network failures are not terminal: device auth reports the first one as OnAuthCompleted(false, "...; the SDK is
            // retrying in the background."), keeps retrying, and reports true if a retry succeeds.
            //
            // Edge case: restUrl invalid but auth fields valid — IsValidToSend() may still pass and the request fails in the
            // transport (an unreachable host is retried like an offline one). MDM/query overrides after LoadRuntimeAuthFromConfig
            // may fix credentials; do not gate on Configuration.LastValidationErrorMessage alone inside Authenticate() (it can
            // be stale after overrides).
            bool enableAutoStart = _authService.GetEnableAutoStartAuthentication();
            if (enableAutoStart)
                StartCoroutine(AuthStartAfterTransportSelectionCoroutine(settings.authenticationStartDelay));
            else
                Logcat.Info("Auto-start auth is disabled. Call Abxr.StartAuthentication() manually when ready.");

            // Telemetry collector: the app's setting and the org's (offline RFC D4), the org's from the last config until this
            // launch's arrives.
            _authoredAutomaticTelemetry = settings.enableAutomaticTelemetry;
            var cached = _offlineSettings.GetLast();
            _orgAutomaticTelemetry = cached == null ? (bool?)null : cached.automaticTelemetry ?? true;
            ApplyAutomaticTelemetry();
        }

        /// <summary>
        /// The org's telemetry setting allows automatic telemetry and per-event snapshots. With nothing cached on a headset
        /// (its first launch, or offline since a re-pair) they wait for the config; WebGL caches nothing and starts as before.
        /// </summary>
        private bool OrgAllowsAutomaticTelemetry => _orgAutomaticTelemetry ?? !_offlineSettings.IsPersistent;

        private void ApplyAutomaticTelemetry()
        {
            // TrackAutoTelemetry needs only the org not to have turned it off, as it did before the org setting was cached.
            bool on = (_authoredAutomaticTelemetry && OrgAllowsAutomaticTelemetry)
                      || (_automaticTelemetryRequestedByApp && _orgAutomaticTelemetry != false);
            if (on == _automaticTelemetryRunning) return;
            if (on) _telemetryService.Start();
            else _telemetryService.Stop();
            _automaticTelemetryRunning = on;
        }

        private void OnConfigReceived(ConfigPayload config)
        {
            _orgAutomaticTelemetry = config.enableAutomaticTelemetry ?? true;
            ApplyAutomaticTelemetry();
        }

        private void OnDestroy()
        {
            Abxr.OnAuthCompleted -= OnAuthCompletedHandler;
            if (_transportSelectionCoroutine != null)
            {
                StopCoroutine(_transportSelectionCoroutine);
                _transportSelectionCoroutine = null;
            }
            _authService?.Shutdown();
            _telemetryService?.Stop();
            _sceneChangeDetector?.Stop();
            _headsetDetector?.Stop();
            if (_transport is AbxrTransportRest rest)
                rest.Stop();
#if UNITY_ANDROID && !UNITY_EDITOR
            _arborMdmClient?.Shutdown();
            _arborInsightsClient?.Stop();
#endif
            
            if (_delayedStartCoroutine != null)
            {
	            StopCoroutine(_delayedStartCoroutine);
	            _delayedStartCoroutine = null;
            }
            
            if (_exitAfterAssessmentCoroutine != null)
            {
	            StopCoroutine(_exitAfterAssessmentCoroutine);
	            _exitAfterAssessmentCoroutine = null;
            }
            _superMetaData.Clear();
            PlayerPrefs.DeleteKey(SuperMetaDataPrefsKey);
            PlayerPrefs.Save();

            if (Instance == this) Instance = null;
            Configuration.ClearRuntimeConfig();
        }
        
        private void OnApplicationFocus(bool hasFocus)
        {
	        if (!hasFocus)
	        {
		        SendAll();
		        return;
	        }
	        AdoptAuthHandoffDeliveredWhileRunning();
        }

        /// <summary>
        /// A launcher can hand a session to this app while it runs: a new intent, read when focus returns. Before the first
        /// authentication attempt there is nothing to replace, and that attempt applies it. After it, the handoff is adopted
        /// whatever became of the session, since nothing else would authenticate again: an app that ended quietly as unpaired,
        /// failed, or called EndSession starts a session for it. A running one ends the way EndSession does first, so what it
        /// recorded is sent with its own token.
        /// </summary>
        private void AdoptAuthHandoffDeliveredWhileRunning()
        {
	        if (_authService == null) return;
	        bool sessionRunning = _authService.Authenticated || _authService.IsAuthenticationAttemptActive;
	        if (!sessionRunning && !_authService.HasAttemptedAuthentication) return;
	        if (!_authService.HasNewAuthHandoff()) return;
	        Logcat.Info("Received a new auth_handoff while running; starting the session it carries.");
	        if (_authService.Authenticated) EndSession();
	        StartNewSession();
        }

        /// <summary>A headset going to sleep may never come back to this process, so buffered records go to disk now.</summary>
        private void OnApplicationPause(bool paused)
        {
	        if (paused) SendAll();
        }
        
        private void OnApplicationQuit()
        {
            OnApplicationQuitHandler();
        }

        /// <summary>
        /// Ends the current session: closes running events, flushes data, calls transport OnQuit (REST: ForceSend; service: Unbind),
        /// clears pending batches, storage, super metadata, and auth state. Used by OnApplicationQuit and by Abxr.EndSession().
        /// Does not start a new session; call Abxr.StartAuthentication() when ready.
        /// </summary>
        internal void OnApplicationQuitHandler()
        {
	        Logcat.Info("Ending session: closing running events and flushing");
	        if (_delayedStartCoroutine != null) { StopCoroutine(_delayedStartCoroutine); _delayedStartCoroutine = null; }
	        if (_exitAfterAssessmentCoroutine != null) { StopCoroutine(_exitAfterAssessmentCoroutine); _exitAfterAssessmentCoroutine = null; }
	        CloseRunningEvents();
	        // Service transport: ForceSend (ForceSendUnsent) before Unbind. REST: no-op here; actual flush is in OnQuit() (sync, except on WebGL, where it sends without waiting).
	        SendAll();
            _transport?.OnQuit();
	        // Close and keep (offline RFC D2): what the session didn't send uploads as this session once the device is online.
	        _transport?.SealSession();
	        _superMetaData.Clear();
	        PlayerPrefs.DeleteKey(SuperMetaDataPrefsKey);
	        PlayerPrefs.Save();
	        _assessmentStarted = false;
	        _currentModuleIndex = 0;
	        // At app quit everything is going away; closing the UI then would only let a poll queued behind it open.
	        ClearAuthSession(closeSignInUi: _endSessionInProgress);
        }

        /// <summary>
        /// Clears the auth session, and closes the SDK's sign-in prompt if it was open for it: waiting for input, or
        /// showing Processing after a submit. Clearing doesn't hide it, and the World-Space UI prompt outlives scene
        /// loads, so it would stay on screen. An open pairing prompt stays open.
        /// </summary>
        private void ClearAuthSession(bool closeSignInUi = true)
        {
            bool signInUiOpen = closeSignInUi
                && (_authService.IsInputRequestPending || _authService.IsUserAuthSubmitInFlight)
                // Not when the app's own OnInputRequested handler showed the request.
                && _signInShownBySdkUi
                // When pairing waits too, the prompt on screen is pairing's (SubmitInput routes to it), so it stays.
                && !(_pairingService?.IsInputRequestPending ?? false);
            _authService.ClearSessionAndPrepareForNew();
            _signInShownBySdkUi = false;
            if (!signInUiOpen) return;
            // A sign-in QR scan, even one still starting the camera, would otherwise submit its result into the next session.
            var scanner = AbxrUi.QrScanner;
            if (scanner != null && (scanner.IsScanning || scanner.IsInitializing)) scanner.CancelScan();
            AbxrUi.AuthUi?.Hide();
        }
        

        private IEnumerator WaitForTransportSelectionCoroutine()
        {
            const int waitAttempts = 40;
            if (!ArborInsightsClient.IsServicePackageInstalled())
            {
                _transportSelectionComplete = true;
                yield break;
            }
            for (int i = 0; i < waitAttempts && !ArborInsightsClient.ServiceIsFullyInitialized(); i++)
                yield return TransportPollWait;
            if (ArborInsightsClient.ServiceIsFullyInitialized())
                SwitchToArborInsightsTransport();
            _transportSelectionComplete = true;
        }

        private void SwitchToArborInsightsTransport()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            if (_transport is AbxrTransportRest rest)
                rest.Stop();
            _transport = new AbxrTransportArborInsights();
            Logcat.Info("Switched to ArborInsightsClient transport.");
#endif
        }

        /// <summary>For testing only. True when current transport is ArborInsightsClient (Android only).</summary>
        private bool IsUsingArborInsightsTransport()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            return _transport is AbxrTransportArborInsights;
#else
            return false;
#endif
        }

        private IEnumerator AuthStartAfterTransportSelectionCoroutine(float delaySeconds, bool clearStateFirst = true)
        {
            // Never from inside Awake, which runs before the first scene loads: OnAuthCompleted and the pairing Startup
            // event would fire with no subscribers. One frame in, the scene's objects have run Awake and Start.
            yield return null;
            while (!_transportSelectionComplete) yield return AuthStartPollWait;
            // A slow ArborXR client would otherwise look like a headset with no identity, and the app would pair it.
            while (_pairingService.State == Abxr.PairingState.Resolving && IsWaitingForArborMdmClient())
                yield return AuthStartPollWait;
            if (delaySeconds > 0) yield return new WaitForSeconds(delaySeconds);
            _authService.Authenticate(clearStateFirst);
        }

        /// <summary>
        /// True while the ArborXR client is installed but not connected yet, for up to 16s after startup (SDK-60 decision 2).
        /// Nothing reports when it connects, so the caller polls.
        /// </summary>
        private bool IsWaitingForArborMdmClient()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            if (_arborMdmClient == null || !_arborMdmClientInstalled || _arborMdmClient.IsConnected()) return false;
            return Time.realtimeSinceStartup - _startRealtime < ArborMdmClientWaitSeconds;
#else
            return false;
#endif
        }

        private void OnPairingStateChanged(Abxr.PairingState state, Abxr.PairingChangeReason reason)
        {
            // A cleared or replaced pairing takes its session with it, including an attempt still retrying: otherwise that
            // attempt finishes later as the old instance. A revoke needs none of this, since it ends the attempt that
            // found it, and that attempt still has to report.
            if (reason == Abxr.PairingChangeReason.Cleared || reason == Abxr.PairingChangeReason.Paired)
            {
                EndSessionOfPreviousPairing();
                // Offline RFC D6: the old pairing's unsent records don't go to the next one, and neither do its cached settings.
                // A new pairing keeps what was recorded while its prompt was open (SDK-60 decision 1); nothing had signed in for
                // it, so it becomes the new pairing's first session. A session an earlier identity recorded is dropped when
                // the replay checks its identity.
                if (reason == Abxr.PairingChangeReason.Cleared) _transport?.ClearAllPending(AbxrObserver.DropReason.Cleared);
                _offlineSettings?.Clear();
            }
            // Offline RFC D5: a revoke deletes what the instance queued. A 403 suspension keeps it. The instance can't sign in
            // again, so its cached settings go too, before the app hears of it, and so does the org a session signed in as it
            // returned: that org ID is no longer GetOrgId()'s (SDK-106).
            if (reason == Abxr.PairingChangeReason.Revoked)
            {
                _transport?.ClearAllPending(AbxrObserver.DropReason.Revoked);
                _offlineSettings?.Clear();
                _authService?.DropRevokedSignInOrgId();
            }

            if (state == Abxr.PairingState.Unpaired) StopRecordingWhileUnpaired();
            if (state == Abxr.PairingState.Paired)
            {
                UseRestTransportForPairing();
                // At startup auth is already bootstrapping as the instance. A new pairing has nothing running yet.
                if (reason == Abxr.PairingChangeReason.Paired) StartAuthentication();
            }
            Abxr.RaisePairingStateChanged(state, reason);
        }

        private void EndSessionOfPreviousPairing()
        {
            if (!_authService.Authenticated && !_authService.IsAuthenticationAttemptActive) return;
            // A session that signed in ends the way EndSession does, while its token still works: open assessments
            // close, and what it recorded goes to the org it belongs to instead of being dropped with the queue.
            // Either way an open sign-in prompt closes (ClearAuthSession).
            if (_authService.Authenticated) EndSession();
            else ClearAuthSession();
        }

        /// <summary>
        /// False while the app is unpaired and no pairing prompt is open (SDK-60 decision 1): a never-paired install
        /// would otherwise fill the queues, and a later pairing would send data recorded before anyone opted in.
        /// Recording resumes when the prompt opens. A session a launcher handed over records too (SDK-80).
        /// </summary>
        private bool IsRecording => _endSessionInProgress || _authService.HasAuthHandoff ||
            !(_pairingService != null && _pairingService.State == Abxr.PairingState.Unpaired && _pairingService.CanPair);

        private void StopRecordingWhileUnpaired()
        {
            if (!_pairingService.CanPair || _authService.HasAuthHandoff) return;
            // Ends what was recorded while identity was resolving or the prompt was open. Earlier sessions stay: a managed
            // headset whose ArborXR client was slow this launch still uploads them next launch.
            _transport?.SealSession();
            Logcat.Info("Not recording: this app isn't paired with an organization. Recording starts when the pairing prompt opens.");
        }

        /// <summary>Paired mode runs over REST: the ArborInsightsClient bridge has no field for an app instance token.</summary>
        private void UseRestTransportForPairing()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            if (!(_transport is AbxrTransportArborInsights)) return;
            _transport = new AbxrTransportRest(_authService, this);
            Logcat.Info("Paired with an app instance, so the SDK sends over REST instead of the ArborInsightsClient service.");
#endif
        }

        /// <summary>What the pairing service reads from the SDK around it.</summary>
        private sealed class PairingHost : IPairingHost
        {
            private readonly AbxrSubsystem _subsystem;

            internal PairingHost(AbxrSubsystem subsystem) => _subsystem = subsystem;

            public bool IsPlatformSupported =>
#if (UNITY_ANDROID || UNITY_WEBGL) && !UNITY_EDITOR
                true;
#else
                _pairingPlatformSupportedForTesting;
#endif

            public bool CanPresentPrompt => _subsystem._appOnInputRequested != null || AbxrUi.AuthUi != null;
            public string AppToken => _subsystem._authService?.AppTokenForPairing ?? "";
            public string PairingUrl => Configuration.Instance.pairingUrl;
            public double Now => Time.realtimeSinceStartupAsDouble;
            public double RequestTimeoutSeconds => Configuration.Instance.requestTimeoutSeconds;
            public PairingDeviceMetadata DeviceMetadata => PairingDeviceMetadata.Current();
        }

        /// <summary>
        /// OnInputSubmitted goes to whichever service asked for input. They can't both be waiting: the pairing prompt
        /// only opens while Unpaired, and auth asks for input only once identity is settled. Pairing keeps its prompt's
        /// input while the passcode it sent is redeemed, so "Not now" there cancels instead of reaching auth.
        /// </summary>
        internal void SubmitInput(string input)
        {
            bool pairingPending = _pairingService != null && _pairingService.IsInputRequestPending;
            if (pairingPending && _authService.IsInputRequestPending)
                Logcat.Warning("Both pairing and sign-in are waiting for input. The input went to pairing.");

            bool pairingRedeeming = _pairingService != null && _pairingService.IsPromptRedeemInFlight && !_authService.IsInputRequestPending;
            if (pairingPending || pairingRedeeming) _pairingService.SubmitInput(input);
            else _authService.SubmitInput(input);
        }

        private bool IsAnyInputRequestPending =>
            (_authService != null && _authService.IsInputRequestPending) || (_pairingService != null && _pairingService.IsInputRequestPending);

        internal bool IsQRScanForAuthAvailable()
        {
	        if (_authService == null || !_authService.IsInputRequestPending) return false;
	        return AbxrUi.QrScanner != null;
        }
        
        internal void StartQRScanForAuthInput(Action<string> onResult)
        {
	        if (onResult == null) return;
	        
		    IAbxrQrScanner scanner = AbxrUi.QrScanner;
		    if (scanner != null)
		    {
		        scanner.SetScanResultCallback(onResult);
		        scanner.ScanQRCode();
		        return;
		    }

	        onResult(null);
        }
        
        internal void CancelQRScanForAuthInput() => AbxrUi.QrScanner?.CancelScan();

        /// True when a QR reader is available on this device, so the app can choose where to display its camera feed:
        /// use GetQRScanCameraTexture() and assign it to your own RawImage.
        internal bool IsQRScanCameraTexturePlaceable() => AbxrUi.QrScanner != null;

        internal Texture GetQRScanCameraTexture() => AbxrUi.QrScanner?.GetCameraTexture();

        /// <param name="reportToApp">False when a session that reported success offline finishes signing in online: the app already heard true.</param>
        private void HandleAuthCompleted(bool success, string errorMessage = null, bool reportToApp = true)
        {
	        // Start default assessment tracking if no assessments are currently running
	        // This ensures duration tracking starts immediately after authentication
	        // But delay sending the event to server for 1 minute to allow developers to start their own assessment
	        // Failures run this too. When 'false' comes before 'true' (a device auth that retried, a wrong PIN), 'true' restarts
	        // the DEFAULT start, so its duration covers only the time after auth succeeded; only 'true' starts the timer.
	        // Use lock to prevent race condition with concurrent EventAssessmentStart calls
	        // The online completion of an offline sign-in keeps the DEFAULT start from when the person signed in.
	        if (reportToApp)
	        {
	        lock (_assessmentStartTimesLock)
	        {
		        if (_assessmentStartTimes.Count == 0)
		        {
			        // Set start time for duration tracking, but don't send event yet
			        // The OnAuthCompleted event handler will start the delayed timer
			        _assessmentStartTimes["DEFAULT"] = DateTime.UtcNow;
		        }
		        else if (success && !_assessmentStarted && _assessmentStartTimes.Count == 1 && _assessmentStartTimes.ContainsKey("DEFAULT"))
		        {
			        _assessmentStartTimes["DEFAULT"] = DateTime.UtcNow;
		        }
	        }
	        Abxr.OnAuthCompleted?.Invoke(success, errorMessage);
	        }
	        if (!success) return;

	        var modules = _authService.ResponseData.Modules;
	        if (modules == null || modules.Count == 0) return;

	        if (Abxr.OnModuleTarget == null)
	        {
		        Logcat.Error("Subscribe to OnModuleTarget before running modules");
		        return;
	        }

	        if (_authService.GetEffectiveEnableAutoStartModules() && _currentModuleIndex < modules.Count)
	        {
		        Abxr.OnModuleTarget.Invoke(modules[_currentModuleIndex].Target);
	        }
        }

		/// <summary>Returns the session userId (read-only, set by backend). Do not document for now.</summary>
		internal string GetAnonymizedUserId() => _authService?.ResponseData?.UserId?.ToString();

		/// <summary>Returns userData.id when present, otherwise GetAnonymizedUserId(), or null when neither is set.</summary>
		internal string GetUserId()
		{
			var userData = GetUserData();
			if (userData != null && userData.TryGetValue("id", out var id) && !string.IsNullOrEmpty(id))
				return id;
			return GetAnonymizedUserId();
		}

		/// <summary>Updates the primary user id (userData.id) and syncs to the API via SetUserData.</summary>
		internal void SetUserId(string id) => SetUserData(id, null);

		internal Dictionary<string, string> GetUserData()
		{
			if (!_authService.Authenticated) return null;
			var authResponse = _authService.ResponseData;
			if (authResponse == null) return null;
			return authResponse.UserData != null
				? new Dictionary<string, string>(authResponse.UserData)
				: new Dictionary<string, string>();
		}

		internal void SetUserData(string userId = null, Dictionary<string, string> additionalUserData = null) =>
			_authService.SetUserData(userId, additionalUserData);

		/// <summary>Returns the full auth response from the last successful authentication (Token, UserData, AppId, Modules, PackageName, etc.). Null if not authenticated.</summary>
		internal AuthResponse GetAuthResponse() => _authService?.ResponseData;

		/// <summary>Launches another Android app and passes the current auth session via the auth_handoff intent extra.
		/// The target app must also use AbxrLib; it will adopt the session without re-authenticating.
		/// Call this in your OnAuthCompleted handler using PackageName from GetAuthResponse().
		/// When includeReturnToPackage is true, the handoff includes ReturnToPackage (this app's identifier) so the receiving app can return the session when assessment completes.
		/// Launches the target's launcher activity explicitly. On Android 11 and later that needs the target to be visible to this app
		/// (a &lt;queries&gt; entry in the manifest); without it the launch falls back to an implicit MAIN intent, which doesn't resolve for a stock Unity app.</summary>
		internal bool LaunchAppWithAuthHandoff(string packageName, bool includeReturnToPackage = false)
		{
			if (string.IsNullOrEmpty(packageName))
			{
				Logcat.Warning("LaunchAppWithAuthHandoff: packageName is empty");
				return false;
			}
			if (!(_authService?.Authenticated ?? false))
			{
				Logcat.Warning("LaunchAppWithAuthHandoff: not authenticated");
				return false;
			}
#if UNITY_ANDROID && !UNITY_EDITOR
			bool implicitFallback = false;
			try
			{
				string handoffJson = _authService.GetHandoffJson(includeReturnToPackage);
				if (handoffJson == null)
				{
					Logcat.Warning("LaunchAppWithAuthHandoff: failed to build handoff payload");
					return false;
				}
				using var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
				using var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
				using var intentClass = new AndroidJavaClass("android.content.Intent");
				using var packageManager = activity.Call<AndroidJavaObject>("getPackageManager");
				// Null when the package isn't installed, has no launcher activity, or (Android 11+) isn't visible to this app.
				using var launchIntent = packageManager.Call<AndroidJavaObject>("getLaunchIntentForPackage", packageName);
				implicitFallback = launchIntent == null;
				// startActivity resolves this implicit intent only if the target's MAIN filter has CATEGORY_DEFAULT,
				// which a stock Unity launcher activity (MAIN + LAUNCHER) doesn't.
				using var implicitIntent = implicitFallback ? new AndroidJavaObject("android.content.Intent", intentClass.GetStatic<string>("ACTION_MAIN")) : null;
				var intent = launchIntent ?? implicitIntent;
				if (implicitFallback) intent.Call<AndroidJavaObject>("setPackage", packageName);
				intent.Call<AndroidJavaObject>("putExtra", "auth_handoff", handoffJson);
				intent.Call<AndroidJavaObject>("addFlags", intentClass.GetStatic<int>("FLAG_ACTIVITY_NEW_TASK"));
				activity.Call("startActivity", intent);
				Logcat.Info($"Launched '{packageName}' with auth handoff");
				return true;
			}
			catch (Exception ex)
			{
				string hint = !implicitFallback ? "" :
					$" This app found no launcher activity for '{packageName}'. Check that it is installed and, on Android 11 and later, " +
					$"that this app's AndroidManifest.xml has a <queries> entry that makes it visible: <package android:name=\"{packageName}\" />, " +
					"or an <intent> with action android.intent.action.MAIN and category android.intent.category.LAUNCHER.";
				Logcat.Error($"LaunchAppWithAuthHandoff failed for '{packageName}': {ex.Message}{hint}");
				return false;
			}
#else
			Logcat.Warning("LaunchAppWithAuthHandoff is only supported on Android");
			return false;
#endif
		}

		/// <summary>
		/// For testing only. Same validation and handoff payload as LaunchAppWithAuthHandoff but does not start an app;
		/// injects the handoff via SetAuthHandoffForTesting so the test can emulate "App 2" receiving it.
		/// Use when testing flows that would call LaunchAppWithAuthHandoff in production.
		/// </summary>
		/// <param name="packageName">Target package name (validated like production; used only for consistency).</param>
		/// <param name="includeReturnToPackage">If true, handoff includes ReturnToPackage so the receiving app can return the session.</param>
		/// <param name="useBase64Encoding">If true, inject the handoff as base64-encoded JSON so NormalizeHandoffPayload is exercised.</param>
		/// <returns>True if authenticated and handoff was injected, false otherwise.</returns>
		internal bool LaunchAppWithAuthHandoffForTest(string packageName, bool includeReturnToPackage = false, bool useBase64Encoding = false)
		{
			if (string.IsNullOrEmpty(packageName))
			{
				Logcat.Warning("LaunchAppWithAuthHandoffForTest: packageName is empty");
				return false;
			}
			if (!(_authService?.Authenticated ?? false))
			{
				Logcat.Warning("LaunchAppWithAuthHandoffForTest: not authenticated");
				return false;
			}
			string handoffJson = _authService.GetHandoffJson(includeReturnToPackage);
			if (handoffJson == null)
			{
				Logcat.Warning("LaunchAppWithAuthHandoffForTest: failed to build handoff payload");
				return false;
			}
			string payload = useBase64Encoding
				? Convert.ToBase64String(Encoding.UTF8.GetBytes(handoffJson))
				: handoffJson;
			AbxrAuthService.SetAuthHandoffForTesting(payload);
			Logcat.Info($"LaunchAppWithAuthHandoffForTest: injected handoff for '{packageName}'" + (useBase64Encoding ? " (base64)" : ""));
			return true;
		}

		/// <summary>For testing only. Returns the handoff JSON that would be sent by LaunchAppWithAuthHandoff (e.g. so tests can simulate App 2 returning the session to App 1).</summary>
		internal string GetHandoffJsonForTesting(bool includeReturnToPackage = false) => _authService?.GetHandoffJson(includeReturnToPackage);

		/// <summary>Returns the first non-empty value for any of the given keys (case-sensitive).</summary>
		private static string GetFirstNonEmpty(Dictionary<string, string> dict, params string[] keys)
		{
			if (dict == null) return null;
			foreach (var key in keys)
			{
				if (dict.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v))
					return v.Trim();
			}
			return null;
		}
		
		/// <summary>Starts authentication. Waits for transport selection to complete first so the first auth uses the correct backend (service if available, else REST).</summary>
		internal void StartAuthentication() => StartCoroutine(AuthStartAfterTransportSelectionCoroutine(0f));

		/// <summary>True when the SDK is waiting for auth input (OnInputRequested was invoked). To show "Scan QR" only when it will be accepted, use IsQRScanForAuthAvailable(), which also checks for a QR reader on this device.</summary>
		internal bool IsAuthInputRequestPending() => _authService != null && _authService.IsInputRequestPending;

		/// <summary>
		/// The last input request that reached neither an app handler nor a UI, kept so a handler assigned
		/// after the request can still receive it. Cleared whenever a request is actually delivered.
		/// </summary>
		private (string type, string prompt, string domain, string error)? _droppedInputRequest;

		/// <summary>
		/// Get or set the single OnInputRequested handler. When set, auth input requests go to this handler; when null, PresentKeyboard is used.
		/// Auth service always invokes OnInputRequestedDispatch, which never calls PresentKeyboard if the app handler is set.
		/// </summary>
		internal Action<string, string, string, string> OnInputRequested
		{
			get => _appOnInputRequested;
			set
			{
				_appOnInputRequested = value;

				// Replay a request that previously went nowhere: the backend asked for input before the app
				// assigned its handler (a login hosted in a later scene, say), and with no UI either, the
				// request was dropped with a warning - previously ending in a stuck sign-in. Only a
				// still-pending request replays, and never one a UI presented, so assigning a handler while
				// the built-in keyboard is up stays a no-op, as it was before the UI became optional.
				if (value == null || _droppedInputRequest == null) return;
				if (!IsAnyInputRequestPending) return;

				var request = _droppedInputRequest.Value;
				_droppedInputRequest = null;
				value(request.type, request.prompt, request.domain, request.error);
			}
		}

		private void OnInputRequestedDispatch(string type, string prompt, string domain, string error) =>
			DispatchInputRequest(type, prompt, domain, error);

		/// <summary>Sends an input request to the app's handler or the SDK's UI. True when the SDK's UI shows it.</summary>
		private bool DispatchInputRequest(string type, string prompt, string domain, string error)
		{
			if (_appOnInputRequested != null)
			{
				_droppedInputRequest = null;
				_appOnInputRequested(type, prompt, domain, error);
				return false;
			}
			if (PresentKeyboard(type, prompt, domain, error))
			{
				_droppedInputRequest = null;
				return true;
			}
			_droppedInputRequest = (type, prompt, domain, error);
			return false;
		}
		
		/// <summary>
		/// Starts an entirely fresh session: clears all API tokens, auth state, and pending data; then re-authenticates.
		/// When using ArborInsightsClient (Android), unbinds and rebinds a bound service so the connection is fresh. After
		/// EndSession the service is unbound, and the new attempt binds it and waits for it, for device auth and a handoff alike.
		/// Equivalent to the user closing the app and starting it again from a session perspective.
		/// </summary>
internal void StartNewSession()
        {
			Configuration.ClearRuntimeConfig();
			// End the previous session's queue so none of its records are sent with the new session. They're kept and upload
			// as the previous session (offline RFC D2); on WebGL they're dropped.
			_transport?.SealSession();

			// Super metadata is per-session; clear in-memory and persisted value.
			_superMetaData.Clear();
			PlayerPrefs.DeleteKey(SuperMetaDataPrefsKey);
			PlayerPrefs.Save();

			if (_delayedStartCoroutine != null) { StopCoroutine(_delayedStartCoroutine); _delayedStartCoroutine = null; }
			if (_exitAfterAssessmentCoroutine != null) { StopCoroutine(_exitAfterAssessmentCoroutine); _exitAfterAssessmentCoroutine = null; }
			_assessmentStarted = false;
			_currentModuleIndex = 0;

#if UNITY_ANDROID && !UNITY_EDITOR
			// When using ArborInsightsClient, unbind then bind to clear session-related connection state and get a fresh connection.
			if (_arborInsightsClient != null && ArborInsightsClient.IsServiceBound())
			{
				ArborInsightsClient.Unbind();
				ArborInsightsClient.Bind(null);
			}
#endif
			ClearAuthSession();
			// The first attempt of a launch decides identity, so it waits like auto-start does: for the ArborXR client,
			// and for the first frame. Otherwise a login that calls StartNewSession early settles a managed headset as Unpaired.
			if (_pairingService.State == Abxr.PairingState.Resolving)
			{
				_authService.MarkSignInScheduled();
				StartCoroutine(AuthStartAfterTransportSelectionCoroutine(0f, clearStateFirst: false));
			}
			else
				_authService.Authenticate(clearStateFirst: false);
		}

		/// <summary>
		/// Ends the current session (same as quit-time logic): closes running events, flushes, unbinds/flushes transport, clears pending data and auth state.
		/// Does not start a new session. Call Abxr.StartAuthentication() when ready to begin a fresh session.
		/// </summary>
		internal void EndSession()
		{
			// The app keeps running, so an assessment this auto-closes must not start the exit-or-return flow, which would
			// launch the return app and quit two seconds later.
			_endSessionInProgress = true;
			try { OnApplicationQuitHandler(); }
			finally { _endSessionInProgress = false; }
		}
		
		internal bool StartModuleAtIndex(int moduleIndex)
		{
			var response = _authService.ResponseData;
			if (response?.Modules == null || response.Modules.Count == 0)
			{
				Logcat.Error("No modules available");
				return false;
			}
		
			if (moduleIndex >= response.Modules.Count || moduleIndex < 0)
			{
				Logcat.Error($"Invalid module index - {moduleIndex}");
				return false;
			}

			if (Abxr.OnModuleTarget == null)
			{
				Logcat.Error("Need to subscribe to OnModuleTarget before running modules");
				return false;
			}
		
			_currentModuleIndex = moduleIndex;
			Abxr.OnModuleTarget.Invoke(response.Modules[_currentModuleIndex].Target);
			return true;
		}

        /// <summary>
        /// Advance to the next module in the sequence after current module completion.
        /// Called automatically from EventAssessmentComplete() when in a module sequence.
        /// Advances the module index and triggers the next module, or exits if all modules are complete.
        /// </summary>
        private void AdvanceToNextModule()
        {
            var modules = _authService.ResponseData?.Modules;
            if (modules == null || modules.Count == 0) return;
            _currentModuleIndex++;
            if (_currentModuleIndex < modules.Count)
            {
                Logcat.Info($"Module '{modules[_currentModuleIndex - 1].Name}' complete. " +
                             $"Advancing to next module - '{modules[_currentModuleIndex].Name}'");
                // Runs inside the app's EventAssessmentComplete; what the handler records is the app's own call.
                using var appCode = AbxrObserver.AppCodeScope();
                Abxr.OnModuleTarget?.Invoke(modules[_currentModuleIndex].Target);
            }
            else
            {
                using var appCode = AbxrObserver.AppCodeScope();
                Abxr.OnAllModulesCompleted?.Invoke();
                Logcat.Info("All modules complete");
            }
        }
		
		/// <summary>
		/// Set module metadata when no modules are provided in authentication.
		/// This method allows developers to track module information even when the LMS doesn't provide a module list.
		/// Only works when NOT using auth-provided module targets - returns safely if auth modules exist.
		/// Sets moduleName, moduleId, and moduleOrder in super metadata for automatic inclusion in all events.
		/// </summary>
		/// <param name="module">The target name of the module</param>
		/// <param name="moduleName">Optional user friendly name of the module</param>
		private void SetModule(string module, string moduleName = null)
		{
			// Check if we're using auth-provided module targets
			var response = _authService.ResponseData;
			if (response?.Modules != null && response.Modules.Count > 0)
			{
				// Auth-provided modules exist - don't allow manual setting to prevent breaking module sequence
				return;
			}
			
			if (string.IsNullOrEmpty(module)) return;
			
			// Directly set module metadata in super metadata, bypassing Register() check
			_superMetaData["module"] = module;
				
			if (!string.IsNullOrEmpty(moduleName))
			{
				_superMetaData["moduleName"] = moduleName;
			}
			else
			{
				_superMetaData["moduleName"] = FormatModuleNameForDisplay(module);
			}
					
			// When using SetModule, we should not use moduleOrder - unset it if it was set elsewhere
			_superMetaData.Remove("moduleOrder");
			
			SaveSuperMetaData();
		}
		
		internal List<ModuleData> GetModuleList() => _authService.ResponseData?.Modules;
		
		internal void Log(string logMessage, Abxr.LogLevel logLevel, Dictionary<string, string> metadata)
		{
			metadata ??= new Dictionary<string, string>();
			if (Configuration.Instance.enableSceneEvents)
				metadata["sceneName"] = SceneChangeDetector.CurrentSceneName;

			// Add super metadata to all logs
			metadata = MergeSuperMetaData(metadata);
		
			string logLevelString = logLevel switch
			{
				Abxr.LogLevel.Debug => "debug",
				Abxr.LogLevel.Info => "info",
				Abxr.LogLevel.Warn => "warn",
				Abxr.LogLevel.Error => "error",
				Abxr.LogLevel.Critical => "critical",
				_ => "info" // Default case
			};
		
			_dataService.AddLog(logLevelString, logMessage, metadata);
		}
        
        internal void TrackAutoTelemetry()
        {
            if (_orgAutomaticTelemetry == false)
            {
                Logcat.Info("Automatic telemetry is off for this organization, so TrackAutoTelemetry was ignored.");
                return;
            }
            _automaticTelemetryRequestedByApp = true;
            ApplyAutomaticTelemetry();
        }
        
        internal void Telemetry(string telemetryName, Dictionary<string, string> telemetryData)
        {
            // The org turned telemetry off (offline RFC D4).
            if (_orgAutomaticTelemetry == false)
            {
                if (!_loggedTelemetryOff)
                {
                    _loggedTelemetryOff = true;
                    Logcat.Info("Telemetry is off for this organization, so Abxr.Telemetry records aren't kept.");
                }
                _dataService.DropTelemetry(telemetryName, telemetryData, AbxrObserver.DropReason.TelemetryOff);
                return;
            }
            telemetryData ??= new Dictionary<string, string>();
            if (Configuration.Instance.enableSceneEvents)
                telemetryData["sceneName"] = SceneChangeDetector.CurrentSceneName;

            // Add super metadata to all telemetry entries
            telemetryData = MergeSuperMetaData(telemetryData);
		
            _dataService.AddTelemetry(telemetryName, telemetryData);
        }
        
        internal void Event(string eventName, Dictionary<string, string> metadata, bool sendTelemetry = true)
        {
            metadata ??= new Dictionary<string, string>();
            // Add gaze scores to event metadata when AbxrTargets exist (and send gaze telemetry)
            TrackTargetGaze.SendTargetGazeData(metadata);
            if (Configuration.Instance.enableSceneEvents)
                metadata["sceneName"] = SceneChangeDetector.CurrentSceneName;

            // Add super metadata to all events
            metadata = MergeSuperMetaData(metadata);
		
            // Add duration if this was a timed event (StartTimedEvent functionality)
            if (_timedEventStartTimes.ContainsKey(eventName) && !metadata.ContainsKey("duration"))
            {
                AddDuration(_timedEventStartTimes, eventName, metadata);
            }
		
            _dataService.AddEvent(eventName, metadata);
            if (sendTelemetry && OrgAllowsAutomaticTelemetry)
            {
	            _telemetryService.RecordLocationData();
	            _telemetryService.RecordSystemInfo();
            }
        }
        
        internal void Event(string eventName, Vector3 position, Dictionary<string, string> metadata)
        {
            metadata ??= new Dictionary<string, string>();
            metadata["position_x"] = position.x.ToString(System.Globalization.CultureInfo.InvariantCulture);
            metadata["position_y"] = position.y.ToString(System.Globalization.CultureInfo.InvariantCulture);
            metadata["position_z"] = position.z.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Event(eventName, metadata);
        }
        
        internal void StartTimedEvent(string eventName) => _timedEventStartTimes[eventName] = DateTime.UtcNow;

        /// <summary>
		/// Private method to send the DEFAULT assessment start event
		/// Called automatically if no assessment is started within 1 minute of authentication
		/// or before any other event is sent
		/// </summary>
		private void DefaultEventAssessmentStart()
		{
			lock (_assessmentStartTimesLock)
			{
				// Only send if assessment hasn't been started yet
				if (_assessmentStarted) return;
				
				// Ensure start time exists for duration tracking (should already be set in NotifyAuthCompleted)
				// Only set if it doesn't exist (defensive programming)
				if (!_assessmentStartTimes.ContainsKey("DEFAULT"))
				{
					_assessmentStartTimes["DEFAULT"] = DateTime.UtcNow;
				}
				
				var defaultMeta = new Dictionary<string, string>
				{
					["type"] = "assessment",
					["verb"] = "started"
				};
				Event("DEFAULT", defaultMeta);
				SetModule("DEFAULT");
				_assessmentStarted = true;
			}
		}
        
		internal void EventAssessmentStart(string assessmentName, Dictionary<string, string> meta)
		{
			// Use lock to prevent race conditions with concurrent calls and NotifyAuthCompleted
			lock (_assessmentStartTimesLock)
			{
				// Skip if this assessment already exists
				if (_assessmentStartTimes.ContainsKey(assessmentName)) return;
				
				// Mark that an assessment has been started (either DEFAULT or user-initiated)
				_assessmentStarted = true;
				
				// If user is starting their own assessment (not the default), silently remove the default assessment
				// This removes it as if it never existed - no completion event will be sent
				if (assessmentName != "DEFAULT" && _assessmentStartTimes.ContainsKey("DEFAULT"))
				{
					_assessmentStartTimes.Remove("DEFAULT");
				}
				
				// Set module metadata using the assessment name (only if no auth-provided modules exist)
				SetModule(assessmentName);
				
				meta ??= new Dictionary<string, string>();
				meta["type"] = "assessment";
				meta["verb"] = "started";
				_assessmentStartTimes[assessmentName] = DateTime.UtcNow;
				Event(assessmentName, meta);
			}
		}

		/// <summary>Reads an integer from meta by trying each key in order; returns defaultValue if none found or unparseable. Supports backwards compatibility with multiple key names (e.g. score_min, scoreMin, min_score, minScore).</summary>
		private static int GetMetaInt(Dictionary<string, string> meta, int defaultValue, params string[] keys)
		{
			if (keys == null) return defaultValue;
			foreach (var key in keys)
			{
				if (string.IsNullOrEmpty(key)) continue;
				if (meta.TryGetValue(key, out var s) && int.TryParse(s, out var n)) return n;
			}
			return defaultValue;
		}
		
		internal void EventAssessmentComplete(string assessmentName, int score, Abxr.EventStatus status, Dictionary<string, string> meta)
		{
			meta ??= new Dictionary<string, string>();
			int minScore = GetMetaInt(meta, 0, "score_min", "scoreMin", "min_score", "minScore");
			int maxScore = GetMetaInt(meta, 100, "score_max", "scoreMax", "max_score", "maxScore");
			int clampedScore = score;
			if (score > maxScore)
			{
				clampedScore = maxScore;
				Logcat.Warning($"EventAssessmentComplete: score of {score} exceeded the score_max limit of {maxScore} for assessment '{assessmentName}'; score was set to {maxScore}. Provide score_min and score_max in meta when your scoring range is not 0-100.");
			}
			else if (score < minScore)
			{
				clampedScore = minScore;
				Logcat.Warning($"EventAssessmentComplete: score of {score} was below the score_min limit of {minScore} for assessment '{assessmentName}'; score was set to {minScore}. Provide score_min and score_max in meta when your scoring range is not 0-100.");
			}
			meta["type"] = "assessment";
			meta["verb"] = "completed";
			meta["score"] = clampedScore.ToString();
			meta["score_min"] = minScore.ToString();
			meta["score_max"] = maxScore.ToString();
			meta["status"] = status.ToString().ToLowerInvariant();
			lock (_assessmentStartTimesLock)
			{
				// If user is completing their own assessment (not the default), silently remove the default assessment
				// This removes it as if it never existed - no completion event will be sent
				// This handles the case where user completes an assessment without starting it
				if (assessmentName != "DEFAULT" && _assessmentStartTimes.ContainsKey("DEFAULT"))
				{
					_assessmentStartTimes.Remove("DEFAULT");
				}
				
				AddDuration(_assessmentStartTimes, assessmentName, meta);
			}
			Event(assessmentName, meta);
			
			// Module sequence: advance to next, or treat as "all modules complete"
			var modules = _authService.ResponseData?.Modules;
			bool inModuleSequence = modules != null && modules.Count > 0 && _authService.GetEffectiveEnableAutoAdvanceModules();
			if (inModuleSequence)
			{
				AdvanceToNextModule();
			}

			// enableReturnTo: exit or return handoff only when "assessment is fully complete" —
			// i.e. no module sequence, or we just completed the last module (same rule as original exit behavior).
			bool shouldExitOrReturn = _authService.SessionUsedAuthHandoff() && _authService.GetEffectiveEnableReturnTo();
			bool assessmentFullyComplete = !inModuleSequence || _currentModuleIndex >= (modules?.Count ?? 0);
			if (shouldExitOrReturn && assessmentFullyComplete && !_endSessionInProgress)
			{
				_exitAfterAssessmentCoroutine = StartCoroutine(ExitAfterAssessmentComplete());
			}
		}
		
		internal void EventExperienceStart(string experienceName, Dictionary<string, string> meta) =>
			EventAssessmentStart(experienceName, meta);
		
		internal void EventExperienceComplete(string experienceName, Dictionary<string, string> meta) =>
			EventAssessmentComplete(experienceName, 100, Abxr.EventStatus.Complete, meta);

		/// <summary>
		/// Coroutine to exit the application after a 2-second delay when assessment is complete
		/// and the session used auth handoff with return to launcher enabled.
		/// If the handoff included ReturnToPackage, launch that app with the current session first (then clear it so no loop).
		/// </summary>
		private IEnumerator ExitAfterAssessmentComplete()
		{
			string returnToPackage = _authService?.GetAndClearReturnToPackage();
			if (!string.IsNullOrEmpty(returnToPackage))
			{
				// In tests (Editor or Test Runner Player), "return to launcher" is simulated: inject handoff so the next subsystem can adopt the session. Do not start an Activity (e.g. com.UnityTestRunner.UnityTestRunner has no launchable Activity on device).
				bool useInject = _simulateQuitInExitAfterAssessmentComplete;
#if !(UNITY_ANDROID && !UNITY_EDITOR)
				useInject = true; // Editor: always inject
#endif
				if (useInject)
				{
					if (LaunchAppWithAuthHandoffForTest(returnToPackage, includeReturnToPackage: false))
						Logcat.Info($"Injected handoff for return-to launcher '{returnToPackage}' (Editor/test).");
					else
						Logcat.Warning($"Failed to inject handoff for return target '{returnToPackage}'.");
				}
#if UNITY_ANDROID && !UNITY_EDITOR
				else
				{
					if (LaunchAppWithAuthHandoff(returnToPackage, includeReturnToPackage: false))
						Logcat.Info($"Launched '{returnToPackage}' with auth handoff (return to launcher)");
					else
						Logcat.Warning($"Failed to launch return target '{returnToPackage}' with auth handoff");
				}
#endif
			}
			SendAll();
			Logcat.Info("Assessment complete with auth handoff - returning to launcher in 2 seconds");
			yield return new WaitForSeconds(2f);
			if (_simulateQuitInExitAfterAssessmentComplete)
			{
				Logcat.Info("(Test) Simulated app quit - ExitAfterAssessmentComplete would have exited.");
				yield break;
			}
	#if UNITY_EDITOR
			UnityEditor.EditorApplication.isPlaying = false;
	#else
			Application.Quit();
	#endif
		}
		
		internal void EventObjectiveStart(string objectiveName, Dictionary<string, string> meta)
		{
			meta ??= new Dictionary<string, string>();
			meta["type"] = "objective";
			meta["verb"] = "started";
			_objectiveStartTimes[objectiveName] = DateTime.UtcNow;
			Event(objectiveName, meta);
		}
		
		internal void EventObjectiveComplete(string objectiveName, int score, Abxr.EventStatus status, Dictionary<string, string> meta)
		{
			meta ??= new Dictionary<string, string>();
			int minScore = GetMetaInt(meta, 0, "score_min", "scoreMin", "min_score", "minScore");
			int maxScore = GetMetaInt(meta, 100, "score_max", "scoreMax", "max_score", "maxScore");
			int clampedScore = score;
			if (score > maxScore)
			{
				clampedScore = maxScore;
				Logcat.Warning($"EventObjectiveComplete: score of {score} exceeded the score_max limit of {maxScore} for objective '{objectiveName}'; score was set to {maxScore}. Provide score_min and score_max in meta when your scoring range is not 0-100.");
			}
			else if (score < minScore)
			{
				clampedScore = minScore;
				Logcat.Warning($"EventObjectiveComplete: score of {score} was below the score_min limit of {minScore} for objective '{objectiveName}'; score was set to {minScore}. Provide score_min and score_max in meta when your scoring range is not 0-100.");
			}
			meta["type"] = "objective";
			meta["verb"] = "completed";
			meta["score"] = clampedScore.ToString();
			meta["score_min"] = minScore.ToString();
			meta["score_max"] = maxScore.ToString();
			meta["status"] = status.ToString().ToLowerInvariant();
			AddDuration(_objectiveStartTimes, objectiveName, meta);
			Event(objectiveName, meta);
		}
		
		internal void EventInteractionStart(string interactionName, Dictionary<string, string> meta)
		{
			meta ??= new Dictionary<string, string>();
			meta["type"] = "interaction";
			meta["verb"] = "started";
			_interactionStartTimes[interactionName] = DateTime.UtcNow;
			Event(interactionName, meta);
		}
		
		internal void EventInteractionComplete(string interactionName, Abxr.InteractionType type, Abxr.InteractionResult result, string response, Dictionary<string, string> meta)
		{
			meta ??= new Dictionary<string, string>();
			meta["type"] = "interaction";
			meta["verb"] = "completed";
			meta["interaction"] = type.ToString().ToLowerInvariant();
			meta["result"] = result.ToString().ToLowerInvariant();
			if (!string.IsNullOrEmpty(response)) meta["response"] = response;
			AddDuration(_interactionStartTimes, interactionName, meta);
			Event(interactionName, meta);
		}
		
		internal void EventLevelStart(string levelName, Dictionary<string, string> meta = null)
		{
			meta ??= new Dictionary<string, string>();
			meta["verb"] = "started";
			meta["id"] = levelName;
			_levelStartTimes[levelName] = DateTime.UtcNow;
			Event("level_start", meta);
		}
		
		internal void EventLevelComplete(string levelName, int score, Dictionary<string, string> meta = null)
		{
			meta ??= new Dictionary<string, string>();
			meta["verb"] = "completed";
			meta["id"] = levelName;
			meta["score"] = score.ToString();
			AddDuration(_levelStartTimes, levelName, meta);
			Event("level_complete", meta);
		}
		
		internal void EventCritical(string label, Dictionary<string, string> meta)
		{
			string taggedName = $"CRITICAL_ABXR_{label}";
			Event(taggedName, meta);
		}
        
        internal string GetDeviceId() =>
			_overrideDeviceId != null ? _overrideDeviceId : (_arborMdmClient != null && _arborMdmClient.IsConnected() ? _arborMdmClient.ServiceWrapper?.GetDeviceId() : "");
        
		internal string GetDeviceSerial() =>
			_arborMdmClient != null && _arborMdmClient.IsConnected() ? _arborMdmClient.ServiceWrapper?.GetDeviceSerial() : "";
		
		internal string GetDeviceTitle() =>
			_arborMdmClient != null && _arborMdmClient.IsConnected() ? _arborMdmClient.ServiceWrapper?.GetDeviceTitle() : "";
		
		internal string[] GetDeviceTags() =>
			_arborMdmClient != null && _arborMdmClient.IsConnected() ? _arborMdmClient.ServiceWrapper?.GetDeviceTags() : null;
		
		internal void SetOrgId(string orgId)
		{
			_overrideOrgId = orgId;
			_authService?.SetRuntimeAuthOrgId(orgId);
		}
		internal void SetAuthSecret(string authSecret)
		{
			_overrideAuthSecret = authSecret;
			_authService?.SetRuntimeAuthAuthSecret(authSecret);
		}

		/// <summary>After <see cref="Configuration.Instance"/>.restUrl changes: sync the device client JNI session when bound. The REST transport reads <c>restUrl</c> when building each request.</summary>
		internal void NotifyRestUrlChanged()
		{
#if UNITY_ANDROID && !UNITY_EDITOR
			if (ArborInsightsClient.IsInitialized())
			{
				try
				{
					ArborInsightsClient.set_RestUrl(Configuration.Instance.restUrl ?? "");
				}
				catch (Exception ex)
				{
					Logcat.Warning($"Could not sync restUrl to ArborInsightsClient: {ex.Message}");
				}
			}
#endif
		}

		internal void SetDeviceId(string deviceId)
		{
			_overrideDeviceId = deviceId;
			_authService?.SetRuntimeAuthDeviceId(deviceId);
		}

		internal string GetOrgId() => ResolveOrgId(includeSignIn: true);

		/// <summary>
		/// The org ID auth builds credentials from: GetOrgId() without the sign-in value, so what one sign-in returns never
		/// becomes what the next one sends.
		/// </summary>
		internal string GetCredentialOrgId() => ResolveOrgId(includeSignIn: false);

		private string ResolveOrgId(bool includeSignIn)
		{
			bool clientConnected = _arborMdmClient != null && _arborMdmClient.IsConnected();
			return ResolveOrgId(_overrideOrgId, clientConnected, clientConnected ? _arborMdmClient.ServiceWrapper?.GetOrgId() : null,
				includeSignIn ? _authService?.SignInOrgId : null, Configuration.Instance?.orgID);
		}

		/// <summary>
		/// Abxr.GetOrgId()'s order: the app's SetOrgId() value, then the ArborXR client's when it's connected and has one, then
		/// the org ID the backend returned at sign-in (SDK-106), then the configured one. A connected client without an org
		/// answers as before when there's no sign-in value, which is always the case for credentials.
		/// </summary>
		internal static string ResolveOrgId(string overrideOrgId, bool clientConnected, string clientOrgId, string signInOrgId, string configuredOrgId)
		{
			if (overrideOrgId != null) return overrideOrgId;
			if (clientConnected && !string.IsNullOrEmpty(clientOrgId)) return clientOrgId;
			if (!string.IsNullOrEmpty(signInOrgId)) return signInOrgId;
			if (clientConnected) return clientOrgId;
			return configuredOrgId ?? "";
		}

		internal string GetOrgTitle() =>
			_arborMdmClient != null && _arborMdmClient.IsConnected() ? _arborMdmClient.ServiceWrapper?.GetOrgTitle() : "";
		
		internal string GetOrgSlug() =>
			_arborMdmClient != null && _arborMdmClient.IsConnected() ? _arborMdmClient.ServiceWrapper?.GetOrgSlug() : "";
		
		internal string GetMacAddressFixed() =>
			_arborMdmClient != null && _arborMdmClient.IsConnected() ? _arborMdmClient.ServiceWrapper?.GetMacAddressFixed() : "";
		
		internal string GetMacAddressRandom() =>
			_arborMdmClient != null && _arborMdmClient.IsConnected() ? _arborMdmClient.ServiceWrapper?.GetMacAddressRandom() : "";
		
		internal bool GetIsAuthenticated()
		{
#if UNITY_EDITOR || DEVELOPMENT_BUILD
			var cfg = Configuration.Instance;
			if (cfg != null && cfg.unitTestConfigEnabled && !string.IsNullOrWhiteSpace(cfg.unitTestSsoAccessToken) && _unitTestSsoSimulationFromConfigAllowed)
				return true;
#endif
			return _arborMdmClient != null && _arborMdmClient.IsConnected() && _arborMdmClient.ServiceWrapper != null && _arborMdmClient.ServiceWrapper.GetIsAuthenticated();
		}

		internal string GetAccessToken()
		{
#if UNITY_EDITOR || DEVELOPMENT_BUILD
			var cfg = Configuration.Instance;
			if (cfg != null && cfg.unitTestConfigEnabled && !string.IsNullOrWhiteSpace(cfg.unitTestSsoAccessToken) && _unitTestSsoSimulationFromConfigAllowed)
				return cfg.unitTestSsoAccessToken;
#endif
			return _arborMdmClient != null && _arborMdmClient.IsConnected() ? _arborMdmClient.ServiceWrapper?.GetAccessToken() : "";
		}
		
		internal string GetRefreshToken() =>
			_arborMdmClient != null && _arborMdmClient.IsConnected() ? _arborMdmClient.ServiceWrapper?.GetRefreshToken() : "";
		
		internal DateTime? GetExpiresDateUtc() =>
			_arborMdmClient != null && _arborMdmClient.IsConnected() ? _arborMdmClient.ServiceWrapper?.GetExpiresDateUtc() : DateTime.MinValue;
		
		internal string GetFingerprint() =>
			_overrideAuthSecret != null ? _overrideAuthSecret : (_arborMdmClient != null && _arborMdmClient.IsConnected() ? _arborMdmClient.ServiceWrapper?.GetFingerprint() : "");
		
		internal IEnumerator StorageGetDefaultEntry(Abxr.StorageScope scope, Action<List<Dictionary<string, string>>> callback)
		{
			yield return _storageService.Get("state", scope, callback);
		}
		
		internal IEnumerator StorageGetEntry(string entryName, Abxr.StorageScope scope, Action<List<Dictionary<string, string>>> callback)
		{
			yield return _storageService.Get(entryName, scope, callback);
		}
		
		// The storage service checks authentication and the signed-in user, so it can report the drop to AbxrObserver.
		internal void StorageSetDefaultEntry(Dictionary<string, string> entry, Abxr.StorageScope scope, Abxr.StoragePolicy policy) =>
			_storageService.Add("state", entry, scope, policy);
		
		internal void StorageSetEntry(string entryName, Dictionary<string, string> entryData, Abxr.StorageScope scope, Abxr.StoragePolicy policy) =>
			_storageService.Add(entryName, entryData, scope, policy);

		internal void StorageRemoveDefaultEntry(Abxr.StorageScope scope)
		{
			StartCoroutine(_storageService.Delete(scope, "state"));
		}

		internal void StorageRemoveEntry(string entryName, Abxr.StorageScope scope)
		{
			StartCoroutine(_storageService.Delete(scope, entryName ?? ""));
		}

		internal void StorageRemoveMultipleEntries(Abxr.StorageScope scope)
		{
			StartCoroutine(_storageService.Delete(scope, ""));
		}

		internal void PollUser(string prompt, PollType pollType, List<string> responses, Action<string> callback)
		{
			// Validate prompt
			if (string.IsNullOrWhiteSpace(prompt))
			{
				Logcat.Error("Poll prompt cannot be null or empty");
				return;
			}

			if (pollType == PollType.MultipleChoice)
			{
				if (responses == null)
				{
					Logcat.Error("List of responses required for multiple choice poll");
					return;
				}

				if (responses.Count is < 2 or > 8)
				{
					Logcat.Error("Multiple choice poll must have at least two and no more than 8 responses");
					return;
				}

				// Validate that all responses are not null or empty
				for (int i = 0; i < responses.Count; i++)
				{
					if (string.IsNullOrWhiteSpace(responses[i]))
					{
						Logcat.Error($"Response at index {i} cannot be null or empty");
						return;
					}
				}
			}

			IAbxrPollUi pollUi = AbxrUi.PollUi;
			if (pollUi == null)
			{
				// A valid poll with nowhere to go. Every invalid poll above logs an error, so without this the
				// one silent case would be the valid call - dropped, with a callback that never fires.
				AbxrUi.WarnNoPollUi();
				return;
			}

			pollUi.AddPoll(prompt, pollType, responses, callback);
		}
		
		/// <summary>
		/// Handler for OnAuthCompleted event that starts the delayed DEFAULT assessment timer
		/// Only starts the timer if a DEFAULT assessment was set up during authentication
		/// </summary>
		/// <param name="success">Whether authentication succeeded</param>
		/// <param name="error">Error message if authentication failed</param>
		private void OnAuthCompletedHandler(bool success, string error)
		{
			// Only proceed if authentication succeeded
			if (!success) return;
		
			// Check if we need to start the delayed DEFAULT assessment timer
			lock (_assessmentStartTimesLock)
			{
				if (_assessmentStartTimes.ContainsKey("DEFAULT") && !_assessmentStarted)
				{
					_delayedStartCoroutine = StartCoroutine(DelayedDefaultAssessmentStart());
				}
			}
		}
		
		/// <summary>
		/// Coroutine to send DEFAULT assessment start event after 1 minute if no assessment has been started
		/// This gives developers time to start their own assessment before the DEFAULT one is sent
		/// </summary>
		private IEnumerator DelayedDefaultAssessmentStart()
		{
			yield return new WaitForSeconds(60f);
		
			lock (_assessmentStartTimesLock)
			{
				if (!_assessmentStarted)
				{
					DefaultEventAssessmentStart();
				}
			}
		}
		
		internal void Register(string key, string value, bool overwrite = true)
		{
			if (IsReservedSuperMetaDataKey(key))
			{
				string errorMessage = $"Cannot register super metadata with reserved key '{key}'. Reserved keys are: module, moduleName, moduleId, moduleOrder";
				Logcat.Warning(errorMessage);
				using var automatic = AbxrObserver.AutomaticScope();
				Abxr.LogInfo(errorMessage, new Dictionary<string, string> { 
					{ "attempted_key", key }, 
					{ "attempted_value", value },
					{ "error_type", "reserved_super_metadata_key" }
				});
				return;
			}

			if (overwrite || !_superMetaData.ContainsKey(key))
			{
				_superMetaData[key] = value;
				SaveSuperMetaData();
			}
		}
		
		internal void RegisterOnce(string key, string value) => Register(key, value, false);
		
		internal void Unregister(string key)
		{
			_superMetaData.Remove(key);
			SaveSuperMetaData();
		}
		
		internal void Reset()
		{
			_superMetaData.Clear();
			SaveSuperMetaData();
		}
		
		internal Dictionary<string, string> GetSuperMetaData() => new(_superMetaData);

		/// <summary>
		/// Private helper function to merge super metadata and module info into metadata
		/// Ensures data-specific metadata take precedence over super metadata and module info
		/// </summary>
		/// <param name="meta">The metadata dictionary to merge super metadata into</param>
		/// <returns>The metadata dictionary with super metadata and module info merged</returns>
		private Dictionary<string, string> MergeSuperMetaData(Dictionary<string, string> meta)
		{
			meta ??= new Dictionary<string, string>();
			
			// If LMS modules exist, inject current module metadata unless the event already specifies it.
			// (Data-specific metadata takes precedence.)
			var modules = _authService.ResponseData?.Modules;
			if (modules?.Count > 0 && _currentModuleIndex >= 0 && _currentModuleIndex < modules.Count)
			{
				ModuleData moduleData = modules[_currentModuleIndex];
				// these are potentially sharing developer private information. Disabling for now
				if (!meta.ContainsKey("module")) meta["module"] = moduleData.Target;
				if (!meta.ContainsKey("moduleId")) meta["moduleId"] = moduleData.Id;
				if (!meta.ContainsKey("moduleName")) meta["moduleName"] = moduleData.Name;
				if (!meta.ContainsKey("moduleOrder")) meta["moduleOrder"] = moduleData.Order.ToString();
			}
			
			// Add super metadata to metadata (includes manually-set moduleName/moduleId/moduleOrder when no LMS modules)
			// Auth-provided module metadata takes precedence, so manually-set values only appear when no LMS modules exist
			foreach (var superMetaDataKeyValue in _superMetaData)
			{
				// super metadata don't overwrite data-specific metadata or auth-provided module info
				if (!meta.ContainsKey(superMetaDataKeyValue.Key))
				{
					meta[superMetaDataKeyValue.Key] = superMetaDataKeyValue.Value;
				}
			}
			
			return meta;
		}

		/// <summary>
		/// Private helper to check if a super metadata key is reserved for module data
		/// Reserved keys: module, moduleName, moduleId, moduleOrder
		/// </summary>
		/// <param name="key">The key to validate</param>
		/// <returns>True if the key is reserved, false otherwise</returns>
		private static bool IsReservedSuperMetaDataKey(string key) => ReservedKeys.Contains(key);

		private void LoadSuperMetaData()
		{
			string json = PlayerPrefs.GetString(SuperMetaDataPrefsKey, "{}");
			try
			{
				var serializableDictionary = JsonUtility.FromJson<SerializableDictionary>(json);
				if (serializableDictionary?.items != null)
				{
					_superMetaData.Clear();
					foreach (var keyValueItem in serializableDictionary.items)
					{
						_superMetaData[keyValueItem.key] = keyValueItem.value;
					}
				}
			}
			catch (Exception ex)
			{
				// Log error with consistent format and include stack trace for debugging
				Logcat.Error($"Failed to load super metadata: {ex.Message}\n" +
				               $"Exception Type: {ex.GetType().Name}\n" +
				               $"Stack Trace: {ex.StackTrace ?? "No stack trace available"}");
			}
		}

		private void SaveSuperMetaData()
		{
			try
			{
				var serializableDictionary = new SerializableDictionary
				{
					items = _superMetaData.Select(keyValuePair => new SerializableKeyValuePair
					{
						key = keyValuePair.Key,
						value = keyValuePair.Value
					}).ToArray()
				};
				string json = JsonUtility.ToJson(serializableDictionary);
				PlayerPrefs.SetString(SuperMetaDataPrefsKey, json);
				PlayerPrefs.Save();
			}
			catch (Exception ex)
			{
				// Log error with consistent format and include stack trace for debugging
				Logcat.Error($"Failed to save super metadata: {ex.Message}\n" +
				               $"Exception Type: {ex.GetType().Name}\n" +
				               $"Stack Trace: {ex.StackTrace ?? "No stack trace available"}");
			}
		}
		
		/// <summary>
		/// Formats a module name to be more human-readable by adding spaces between words.
		/// Converts camelCase and PascalCase to space-separated format.
		/// Example: "ModuleName" -> "Module Name", "myModule" -> "my Module"
		/// </summary>
		/// <param name="moduleName">The module name to format</param>
		/// <returns>The formatted module name with spaces between words</returns>
		private static string FormatModuleNameForDisplay(string moduleName)
		{
			if (string.IsNullOrEmpty(moduleName)) return moduleName;

			// Replace underscores with spaces
			string withSpaces = moduleName.Replace('_', ' ');
		
			// Split by spaces to get individual words
			string[] words = withSpaces.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
		
			// Capitalize first letter of each word, lowercase the rest
			var result = new System.Text.StringBuilder();
			for (int i = 0; i < words.Length; i++)
			{
				if (i > 0) result.Append(' ');
			
				if (words[i].Length > 0)
				{
					result.Append(char.ToUpper(words[i][0]));
					if (words[i].Length > 1)
					{
						result.Append(words[i].Substring(1).ToLower());
					}
				}
			}

			return result.ToString();
		}

		/// <summary>False when there was no UI to present on, so the dispatcher can keep the request for replay.</summary>
		private bool PresentKeyboard(string type, string prompt, string domain, string error)
		{
			// No world-space UI in this project and no app handler either: say so once, actionably, instead of
			// leaving authentication waiting for input that can never arrive.
			IAbxrAuthUi authUi = AbxrUi.AuthUi;
			if (authUi == null)
			{
				AbxrUi.WarnNoAuthUi(type);
				return false;
			}

			// When showing an error (e.g. invalid PIN), stop the Processing animation so the message is visible. Each
			// pairing step is a new question even without an error, so the animation stops for those too.
			bool pairingStep = type is AbxrPairingService.PasscodeInputType or AbxrPairingService.DeviceNameInputType
				or AbxrPairingService.RequiredDeviceNameInputType or AbxrPairingService.JoinDeviceInputType;
			if (!string.IsNullOrEmpty(error) || pairingStep) authUi.StopProcessing();

			string displayPrompt = "";
			if (type is "text" or null or "")
			{
				authUi.Show(AuthUiKind.FullKeyboard);
				displayPrompt = string.IsNullOrEmpty(prompt) ? "Enter Your Login" : $"Enter Your {prompt}";
			}
			else if (type == "assessmentPin")
			{
				authUi.Show(AuthUiKind.PinPad);
				displayPrompt = string.IsNullOrEmpty(prompt) ? "Enter Your 6-digit PIN" : $"Enter Your {prompt} PIN";
			}
			else if (type == "email")
			{
				authUi.Show(AuthUiKind.FullKeyboard);
				displayPrompt = $"Enter your email username\n(<u>username</u>@{domain})";
			}
			else if (type == AbxrPairingService.PasscodeInputType)
			{
				authUi.Show(AuthUiKind.PairingPasscode);
				displayPrompt = $"Enter {prompt}";
			}
			else if (type == AbxrPairingService.DeviceNameInputType)
			{
				authUi.Show(AuthUiKind.PairingDeviceName);
				displayPrompt = prompt;
			}
			else if (type == AbxrPairingService.RequiredDeviceNameInputType)
			{
				authUi.Show(AuthUiKind.PairingDeviceNameRequired);
				displayPrompt = prompt;
			}
			else if (type == AbxrPairingService.JoinDeviceInputType)
			{
				authUi.Show(AuthUiKind.PairingDeviceJoin);
				displayPrompt = prompt;
			}

			StopRateLimitCountdown();
			Abxr.PairingRedeemResult last = _pairingService?.LastRedeemResult ?? default;
			if (type == AbxrPairingService.PasscodeInputType && !string.IsNullOrEmpty(error)
			    && last.Error == Abxr.PairingRedeemError.RateLimited && last.RetryAfterSeconds > 0)
			{
				_rateLimitCountdown = StartCoroutine(RateLimitCountdown(authUi, displayPrompt, last.RetryAfterSeconds));
				return true;
			}

			if (!string.IsNullOrEmpty(error)) displayPrompt = $"{error}\n{displayPrompt}";
			authUi.SetPrompt(displayPrompt);
			return true;
		}

		/// <summary>
		/// Counts the rate limit's wait down in the prompt, so it doesn't read "51 seconds" until the next attempt. Stops
		/// when the prompt moves on, and drops the line once the wait is over.
		/// </summary>
		private IEnumerator RateLimitCountdown(IAbxrAuthUi authUi, string prompt, int seconds)
		{
			float until = Time.realtimeSinceStartup + seconds;
			while (true)
			{
				int left = Mathf.CeilToInt(until - Time.realtimeSinceStartup);
				if (left <= 0) break;
				authUi.SetPrompt($"{PairingOutcomes.RateLimited(left).Message}\n{prompt}");
				// Wakes when the shown number goes stale, not a second after it was drawn.
				yield return new WaitForSecondsRealtime(until - Time.realtimeSinceStartup - (left - 1));
				if (_pairingService.State != Abxr.PairingState.Prompting || AbxrUi.AuthUi != authUi)
				{
					_rateLimitCountdown = null;
					yield break;
				}
			}
			authUi.SetPrompt(prompt);
			_rateLimitCountdown = null;
		}

		private void StopRateLimitCountdown()
		{
			if (_rateLimitCountdown == null) return;
			StopCoroutine(_rateLimitCountdown);
			_rateLimitCountdown = null;
		}
		
		/// <summary>
		/// Gets a copy of the current assessment start times for application quit handling.
		/// This method provides safe access to private timing data without using reflection.
		/// </summary>
		/// <returns>Copy of the assessment start times dictionary</returns>
		private Dictionary<string, DateTime> GetAssessmentStartTimes()
		{
			lock (_assessmentStartTimesLock)
			{
				return new Dictionary<string, DateTime>(_assessmentStartTimes);
			}
		}
		
		/// <summary>
		/// Clears all timing dictionaries. Used by application quit handler to clean up after processing.
		/// This method provides safe access to private timing data without using reflection.
		/// </summary>
		private void ClearAllStartTimes()
		{
			lock (_assessmentStartTimesLock)
			{
				_assessmentStartTimes.Clear();
			}
			_objectiveStartTimes.Clear();
			_interactionStartTimes.Clear();
			_levelStartTimes.Clear();
			_timedEventStartTimes.Clear();
		}

		private static void AddDuration(Dictionary<string, DateTime> startTimes, string name, Dictionary<string, string> meta)
		{
			meta ??= new Dictionary<string, string>();
			if (startTimes.ContainsKey(name))
			{
				double duration = (DateTime.UtcNow - startTimes[name]).TotalSeconds; //TODO do we want seconds?
				meta["duration"] = duration.ToString(System.Globalization.CultureInfo.InvariantCulture);
				startTimes.Remove(name);
			}
			else
			{
				meta["duration"] = "0";
			}
		}
		
		/// <summary>
        /// Automatically complete all running Assessments, Objectives, and Interactions.
        /// Score/status come from <see cref="Abxr.OnQuitAssessmentStatus"/> (and related Abxr.OnQuit* statics).
        /// Processing order: Interactions → Objectives → Assessments (hierarchical order)
        /// </summary>
        private void CloseRunningEvents()
        {
            // The SDK closes these through the public API; AbxrObserver must report them as its own.
            using var automatic = AbxrObserver.AutomaticScope();
            // Get references to the static dictionaries using safe public methods
            var runningAssessmentTimes = GetAssessmentStartTimes();
            var runningObjectiveTimes = new Dictionary<string, DateTime>(_objectiveStartTimes);
            var runningInteractionTimes = new Dictionary<string, DateTime>(_interactionStartTimes);

            int totalClosed = 0;

            // Close running Interactions first (lowest level)
            if (runningInteractionTimes.Count > 0)
            {
                var interactionNames = new List<string>(runningInteractionTimes.Keys);
                foreach (string interactionName in interactionNames)
                {
                    var interactionMeta = new Dictionary<string, string>
                    {
                        ["quit_reason"] = "application_quit",
                        ["auto_closed"] = "true"
                    };
                    if (Abxr.OnQuitInteractionScore.HasValue)
                        interactionMeta["score"] = Abxr.OnQuitInteractionScore.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    Abxr.EventInteractionComplete(interactionName, Abxr.OnQuitInteractionType, Abxr.OnQuitInteractionResult,
                        Abxr.OnQuitInteractionResponse ?? "", interactionMeta);
                    totalClosed++;
                }
            }

            // Close running Objectives second (middle level)
            if (runningObjectiveTimes.Count > 0)
            {
                var objectiveNames = new List<string>(runningObjectiveTimes.Keys);
                foreach (string objectiveName in objectiveNames)
                {
                    Abxr.EventObjectiveComplete(objectiveName, Abxr.OnQuitObjectiveScore, Abxr.OnQuitObjectiveStatus,
                        new Dictionary<string, string> 
                        { 
                            ["quit_reason"] = "application_quit",
                            ["auto_closed"] = "true"
                        });
                    totalClosed++;
                }
            }

            // Close running Assessments last (highest level)
            if (runningAssessmentTimes != null && runningAssessmentTimes.Count > 0)
            {
                var assessmentNames = new List<string>(runningAssessmentTimes.Keys);
                foreach (string assessmentName in assessmentNames)
                {
                    Abxr.EventAssessmentComplete(assessmentName, Abxr.OnQuitAssessmentScore, Abxr.OnQuitAssessmentStatus, 
                        new Dictionary<string, string> 
                        { 
                            ["quit_reason"] = "application_quit",
                            ["auto_closed"] = "true"
                        });
                    totalClosed++;
                }
            }

            if (totalClosed > 0)
            {
                // Clear all start times since we've processed them
                ClearAllStartTimes();
                
                // Force immediate send of all events with maximum redundancy for VR reliability
                SendAll();
                
                // Log the cleanup activity
                Abxr.Log($"Application quit handler closed {totalClosed} running events", Abxr.LogLevel.Info, 
                    new Dictionary<string, string> 
                    { 
                        ["events_closed"] = totalClosed.ToString(),
                        ["quit_handler"] = "automatic"
                    });
            }
        }
		
        internal Abxr.UploadStatus GetUploadStatus() => _transport?.GetUploadStatus() ?? default;

        /// <summary>Abxr.ClearQueuedData (offline RFC D9): deletes every queued record without unpairing or ending the session.</summary>
        internal void ClearQueuedData() => _transport?.ClearAllPending(AbxrObserver.DropReason.Cleared);

        private void SendAll()
        {
	        _dataService?.ForceSend();
	        _storageService?.ForceSend();
        }
		
		[Serializable]
		private class SerializableDictionary
		{
			public SerializableKeyValuePair[] items;
		}

		[Serializable]
		private class SerializableKeyValuePair
		{
			public string key;
			public string value;
		}
	}
}