#if !(UNITY_WEBGL && !UNITY_EDITOR)
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using AbxrLib.Runtime.Core;
using AbxrLib.Runtime.Services.Auth;
using AbxrLib.Runtime.Types;
using Newtonsoft.Json;

namespace AbxrLib.Runtime.Services.Transport.Offline
{
    /// <summary>What the replayer needs from the transport and auth, so it can be driven without a backend in tests.</summary>
    internal interface IReplayHost
    {
        IEnumerator SignIn(AuthPayload payload, Action<AuthTransportResult> done);
        /// <summary>Uploads a chunk under the replayed session's token. hasUser: whether that session signed in with a user.</summary>
        IEnumerator Upload(RecordChunk chunk, string token, string secret, bool hasUser, Action<ChunkResult> done);
        /// <summary>The live session's credentials (tokens, build type, instance id), or null when there are none to replay with.</summary>
        AuthPayload CurrentCredentials();
        /// <summary>True while a live send is out for this session's records.</summary>
        bool IsBusy(string sessionId);
        bool IsRevokedInstance(AuthTransportResult result);
        void RevokePairing();
        int ChunkSize(RecordStream stream);
        float Now { get; }
        IEnumerator Wait(float seconds);
        void Acknowledge(RecordChunk chunk);
    }

    /// <summary>
    /// Signs each sealed session in again and uploads its records under the token it gets back (offline RFC D1), oldest
    /// first. It runs once the live session's device auth has succeeded, which proves the connection, and never touches
    /// the live session. Outcomes: 429 waits for Retry-After and carries on; a revoked instance revokes the pairing, which
    /// drops everything; 403 (suspended) stops and keeps everything; any other refusal skips the session this launch and
    /// drops it after three launches; offline or 5xx stops until the next try, and after three 5xx tries a launch moves
    /// on to the next session.
    /// </summary>
    internal sealed class SessionReplayer
    {
        /// <summary>How long to wait after a replay stopped because the device went offline.</summary>
        internal const float RetryAfterOfflineSeconds = 60f;
        /// <summary>Tries a launch gives one session the backend fails on (5xx, timeout) before moving past it. Having no connection doesn't count.</summary>
        internal const int MaxFailedTriesPerLaunch = 3;
        /// <summary>
        /// The least time between two replayed sign-ins. lib-backend allows a device 60 sign-ins a minute, and replay runs
        /// while the person may still be typing a PIN, so it leaves half of them for that sign-in.
        /// </summary>
        internal const float MinSecondsBetweenSignIns = 2f;

        private readonly DurableRecordQueue _queue;
        private readonly IReplayHost _host;
        /// <summary>Sessions whose sign-in was refused this launch. They're tried again next launch.</summary>
        private readonly HashSet<string> _skippedThisLaunch = new HashSet<string>();
        /// <summary>Tries this launch that ended offline or with a server error, per session.</summary>
        private readonly Dictionary<string, int> _failedTries = new Dictionary<string, int>();
        private float _nextAttemptAt;
        private float _lastSignInAt = float.NegativeInfinity;
        private int _runGeneration;

        internal SessionReplayer(DurableRecordQueue queue, IReplayHost host)
        {
            _queue = queue ?? throw new ArgumentNullException(nameof(queue));
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }

        internal bool IsRunning { get; private set; }

        /// <summary>True when there's a sealed session to replay and the last attempt's wait is over.</summary>
        internal bool ShouldRun(float now)
        {
            if (IsRunning || now < _nextAttemptAt) return false;
            foreach (var s in _queue.SealedSessions())
                if (!_skippedThisLaunch.Contains(s.SessionId)) return true;
            return false;
        }

        /// <summary>A live upload just succeeded: the device is back online, so try again without waiting.</summary>
        internal void ResumeNow() => _nextAttemptAt = 0;

        /// <summary>Stops a running replay at its next step (the queue was cleared, or the transport stopped).</summary>
        internal void Cancel() => _runGeneration++;

        internal IEnumerator Run()
        {
            if (IsRunning) yield break;
            IsRunning = true;
            int generation = _runGeneration;
            try
            {
                foreach (var session in _queue.SealedSessions())
                {
                    if (generation != _runGeneration) yield break;
                    if (_skippedThisLaunch.Contains(session.SessionId) || _host.IsBusy(session.SessionId)) continue;
                    bool keepGoing = true;
                    yield return ReplaySession(session, generation, go => keepGoing = go);
                    if (!keepGoing) yield break;
                }
            }
            finally
            {
                IsRunning = false;
            }
        }

        private IEnumerator ReplaySession(StoredSession session, int generation, Action<bool> keepGoing)
        {
            var credentials = _host.CurrentCredentials();
            if (credentials == null) { keepGoing(false); yield break; }
            switch (_queue.CheckSendable(session))
            {
                case Sendable.Gone:
                    keepGoing(true);
                    yield break;
                case Sendable.NotYet:
                    // Signing in would find nothing to send. Wait instead of signing it in again every tick.
                    WaitBeforeNextRun();
                    keepGoing(true);
                    yield break;
            }
            var signIn = session.SignIn;
            string unreplayable = DurableRecordQueue.WhyItCantBeReplayed(signIn);
            if (unreplayable != null)
            {
                // Records from a launch where nothing ever signed in (killed in its first frames, or auth never started), from
                // a session a launcher handed over, or from one that ended at its org's sign-in prompt with no user.
                Logcat.Info($"Dropped offline session {session.SessionId}: {unreplayable}");
                _queue.Drop(session, AbxrObserver.DropReason.IdentityChanged);
                keepGoing(true);
                yield break;
            }

            // Offline RFC D6: only the app, org and app instance that recorded a session may send it.
            string app = SavedSignIn.AppKeyOf(credentials), org = SavedSignIn.OrgKeyOf(credentials), instance = SavedSignIn.InstanceKeyOf(credentials);
            if (!signIn.SameIdentity(app, org, instance))
            {
                Logcat.Info($"Dropped offline session {session.SessionId}: it was recorded as a different app, organization or paired instance.");
                _queue.Drop(session, AbxrObserver.DropReason.IdentityChanged);
                keepGoing(true);
                yield break;
            }

            string token = null, secret = null;
            bool hasUser = false;
            bool signedInAgain = false;
            while (true)
            {
                if (generation != _runGeneration) { keepGoing(false); yield break; }
                if (token == null)
                {
                    SignInOutcome outcome = default;
                    yield return SignInSession(session, credentials, generation, o => outcome = o);
                    if (generation != _runGeneration) { keepGoing(false); yield break; }
                    switch (outcome.Kind)
                    {
                        case SignInKind.Success:
                            if (signIn.AwaitedItsUser && !outcome.HasUser)
                            {
                                // Its PIN went out before it ended, but the backend has no user for it: the answer never got
                                // there, or was refused. Uploaded now, it would have no learner (offline RFC D7).
                                Logcat.Info($"Dropped offline session {session.SessionId}: {DurableRecordQueue.EndedBeforeItsUserSignedIn}");
                                _queue.Drop(session, AbxrObserver.DropReason.IdentityChanged);
                                keepGoing(true);
                                yield break;
                            }
                            token = outcome.Token;
                            secret = outcome.Secret;
                            hasUser = outcome.HasUser;
                            break;
                        case SignInKind.RateLimited:
                            yield return _host.Wait(outcome.RetryAfterSeconds);
                            continue;
                        case SignInKind.Revoked:
                            _host.RevokePairing();
                            keepGoing(false);
                            yield break;
                        case SignInKind.Suspended:
                            _nextAttemptAt = _host.Now + RetryAfterOfflineSeconds;
                            keepGoing(false);
                            yield break;
                        case SignInKind.NoConnection:
                            // Losing the connection says nothing about this session, so it isn't a failed try.
                            _nextAttemptAt = _host.Now + RetryAfterOfflineSeconds;
                            keepGoing(false);
                            yield break;
                        case SignInKind.Offline:
                            keepGoing(FailedTry(session));
                            yield break;
                        default: // Refused
                            _queue.MarkReplayFailed(session);
                            if (session.Summary.failedReplays >= DurableRecordQueue.MaxFailedReplays)
                            {
                                Logcat.Info($"Dropped offline session {session.SessionId}: the backend refused its sign-in on {session.Summary.failedReplays} launches.");
                                _queue.Drop(session, AbxrObserver.DropReason.Rejected);
                            }
                            else
                            {
                                Logcat.Warning($"The backend refused the sign-in for offline session {session.SessionId}. It's tried again next launch.");
                                _skippedThisLaunch.Add(session.SessionId);
                            }
                            keepGoing(true);
                            yield break;
                    }
                }

                // Records first, then storage. A file that can't be read now waits, so storage doesn't go out ahead of it.
                if (!_queue.TryPeek(session, RecordStream.Data, _host.ChunkSize(RecordStream.Data), out var chunk)
                    || chunk == null && !_queue.TryPeek(session, RecordStream.Storage, _host.ChunkSize(RecordStream.Storage), out chunk))
                {
                    WaitBeforeNextRun();
                    keepGoing(true);
                    yield break;
                }
                if (chunk == null)
                {
                    // All sent, and the queue deleted it; or it had nothing left to read.
                    if (_queue.CheckSendable(session) == Sendable.NotYet) WaitBeforeNextRun();
                    keepGoing(true);
                    yield break;
                }
                ChunkResult result = default;
                yield return _host.Upload(chunk, token, secret, hasUser, r => result = r);
                switch (result.Outcome)
                {
                    case ChunkOutcome.Done:
                        _host.Acknowledge(chunk);
                        break;
                    case ChunkOutcome.RateLimited:
                        yield return _host.Wait(result.RetryAfterSeconds);
                        break;
                    case ChunkOutcome.Unauthorized when !signedInAgain:
                        // The replay token expired mid-upload: sign the session in once more.
                        signedInAgain = true;
                        token = null;
                        break;
                    case ChunkOutcome.Cancelled:
                        keepGoing(false);
                        yield break;
                    case ChunkOutcome.NoConnection:
                        _nextAttemptAt = _host.Now + RetryAfterOfflineSeconds;
                        keepGoing(false);
                        yield break;
                    default:
                        keepGoing(FailedTry(session));
                        yield break;
                }
            }
        }

        /// <summary>A session that can't send yet: the next run waits, and this one moves on to the next session.</summary>
        private void WaitBeforeNextRun() => _nextAttemptAt = _host.Now + RetryAfterOfflineSeconds;

        /// <summary>
        /// A try that ended with a server error. Waits before the next run, and after a few tries this launch
        /// moves past the session (it's tried again next launch), so one session the backend keeps failing on doesn't hold
        /// up the ones behind it. True when the run goes on to the next session.
        /// </summary>
        private bool FailedTry(StoredSession session)
        {
            _failedTries.TryGetValue(session.SessionId, out int tries);
            _failedTries[session.SessionId] = ++tries;
            if (tries < MaxFailedTriesPerLaunch)
            {
                _nextAttemptAt = _host.Now + RetryAfterOfflineSeconds;
                return false;
            }
            Logcat.Warning($"Offline session {session.SessionId} failed to upload {tries} times. It's tried again next launch.");
            _skippedThisLaunch.Add(session.SessionId);
            return true;
        }

        /// <summary>Offline: the backend failed (408, 5xx). NoConnection: no answer at all.</summary>
        private enum SignInKind { Success, RateLimited, Offline, NoConnection, Revoked, Suspended, Refused }

        private struct SignInOutcome
        {
            public SignInKind Kind;
            public string Token;
            public string Secret;
            /// <summary>The sign-in named a user, so the session can send user-scope storage.</summary>
            public bool HasUser;
            public int RetryAfterSeconds;
        }

        /// <summary>
        /// A session that signed in online replays without its login (INS-527 keeps its user; today's backend asks for the
        /// user again, and then the saved answer or user data goes too). If that keeps no user but the session saved one
        /// (user data set before it signed in, whose sign-in never got through), it signs in once more with it, so its user
        /// storage has a user. A session that never signed in online replays with its saved answer, or its user data, as the
        /// auth mechanism. User data the backend doesn't have yet follows as a custom sign-in (SignInUserData): after an email
        /// or text answer, or after a device-only sign-in that kept the session's user.
        /// </summary>
        private IEnumerator SignInSession(StoredSession session, AuthPayload credentials, int generation, Action<SignInOutcome> done)
        {
            var signIn = session.SignIn;
            var userMechanism = UserMechanism(signIn);
            // An answer that went out before the session ended may already have named its user: a device-only sign-in keeps it.
            bool deviceOnlyFirst = signIn.signedInOnline || signIn.userAuthSubmitted || userMechanism == null;
            SignInOutcome? withoutUser = null;
            var failure = new SignInOutcome { Kind = SignInKind.Refused };
            for (int attempt = 0; attempt < 2; attempt++)
            {
                // Cancelled (the queue or pairing was cleared): send nothing more for this session. The caller stops.
                if (generation != _runGeneration) break;
                bool withUser = !deviceOnlyFirst || attempt == 1;
                if (withUser && userMechanism == null) break;
                var payload = BuildPayload(signIn, credentials, withUser ? userMechanism : null);
                yield return WaitForSignInSlot();
                AuthTransportResult result = default;
                yield return _host.SignIn(payload, r => result = r);
                if (result.ServerDate.HasValue) AbxrAuthService.RecordServerDate(result.ServerDate.Value);

                if (result.Success)
                {
                    var response = SignedInResponse(result);
                    if (response != null)
                    {
                        var success = Succeeded(response);
                        if (!withUser && !success.HasUser && userMechanism != null) { withoutUser = success; continue; }
                        // A custom sign-in already carried the user data. A device-only one that comes back without user data
                        // (the org keeps no PII) can't say whether the backend has it, and a custom sign-in could only change
                        // the user there.
                        bool userDataMayBeMissing = withUser ? HasAnswer(signIn) : response.UserData != null;
                        var userData = userDataMayBeMissing ? UserDataMechanism(signIn, response.UserData) : null;
                        if (userData != null && generation == _runGeneration)
                            yield return SignInUserData(session, credentials, userData, success, o => success = o);
                        done(success);
                        yield break;
                    }
                    // The backend wants the user before it gives a token. Try again with the saved login, if there is one.
                    continue;
                }
                failure = Classify(result, credentials);
                break;
            }
            // The backend refused the saved user: the session still goes, under the token it got without one.
            done(withoutUser.HasValue && failure.Kind == SignInKind.Refused ? withoutUser.Value : failure);
        }

        /// <summary>Waits until <see cref="MinSecondsBetweenSignIns"/> after the last replayed sign-in.</summary>
        private IEnumerator WaitForSignInSlot()
        {
            float wait = _lastSignInAt + MinSecondsBetweenSignIns - _host.Now;
            if (wait > 0) yield return _host.Wait(wait);
            _lastSignInAt = _host.Now;
        }

        /// <summary>
        /// Sends the user data the app set that the session's sign-in didn't carry: lib-backend takes only the answer from an
        /// email or text sign-in, and a device-only one sends none. It goes as a custom sign-in, as the live session's
        /// SetUserData re-auth sends it. Each sign-in replaces the session's last token, so the records go under this one. A
        /// refusal changes nothing on the backend, so the earlier sign-in stands; anything else is tried again later, earlier
        /// sign-in and all, so the session doesn't upload without its user data.
        /// </summary>
        private IEnumerator SignInUserData(StoredSession session, AuthPayload credentials, Dictionary<string, string> userData,
            SignInOutcome answered, Action<SignInOutcome> done)
        {
            yield return WaitForSignInSlot();
            AuthTransportResult result = default;
            yield return _host.SignIn(BuildPayload(session.SignIn, credentials, userData), r => result = r);
            if (result.ServerDate.HasValue) AbxrAuthService.RecordServerDate(result.ServerDate.Value);
            if (result.Success)
            {
                var response = SignedInResponse(result);
                done(response != null ? Succeeded(response) : answered);
                yield break;
            }
            var failure = Classify(result, credentials);
            if (failure.Kind == SignInKind.Refused)
            {
                Logcat.Warning($"The backend refused the user data for offline session {session.SessionId}. Its records upload without it.");
                failure = answered;
            }
            done(failure);
        }

        /// <summary>A sign-in answer with a token and secret. Null when the backend wants the user first.</summary>
        private static AuthResponse SignedInResponse(AuthTransportResult result)
        {
            AuthResponse response = null;
            try { response = JsonConvert.DeserializeObject<AuthResponse>(result.Body); }
            catch (JsonException) { /* no token */ }
            return !string.IsNullOrEmpty(response?.Token) && !string.IsNullOrEmpty(response.Secret) ? response : null;
        }

        private static SignInOutcome Succeeded(AuthResponse response) =>
            new SignInOutcome { Kind = SignInKind.Success, Token = response.Token, Secret = response.Secret, HasUser = AuthResponse.HasUser(response) };

        private SignInOutcome Classify(AuthTransportResult result, AuthPayload credentials)
        {
            if (result.StatusCode == 429)
                return new SignInOutcome { Kind = SignInKind.RateLimited, RetryAfterSeconds = result.RetryAfterSeconds > 0 ? result.RetryAfterSeconds : 60 };
            if (result.NetworkError || result.StatusCode == 0) return new SignInOutcome { Kind = SignInKind.NoConnection };
            if (result.StatusCode == 408 || result.StatusCode >= 500) return new SignInOutcome { Kind = SignInKind.Offline };
            if (_host.IsRevokedInstance(result)) return new SignInOutcome { Kind = SignInKind.Revoked };
            // Offline RFC D5: a suspended instance (403) keeps its sessions on disk.
            if (result.StatusCode == 403 && !string.IsNullOrEmpty(credentials.appInstanceToken)) return new SignInOutcome { Kind = SignInKind.Suspended };
            return new SignInOutcome { Kind = SignInKind.Refused };
        }

        /// <summary>The saved login as an auth mechanism: the email or text answer, else the user data. Null when there's neither.</summary>
        internal static Dictionary<string, string> UserMechanism(SavedSignIn signIn)
        {
            if (!string.IsNullOrEmpty(signIn.loginType) && !string.IsNullOrEmpty(signIn.loginValue))
                return new Dictionary<string, string> { ["type"] = signIn.loginType, ["prompt"] = signIn.loginValue, ["inputSource"] = "user" };
            if (signIn.userData != null && signIn.userData.Count > 0)
            {
                var dict = new Dictionary<string, string> { ["type"] = "custom", ["inputSource"] = "user" };
                foreach (var kv in signIn.userData)
                    if (!IsMechanismKey(kv.Key)) dict[kv.Key] = kv.Value;
                return dict;
            }
            return null;
        }

        internal static bool HasAnswer(SavedSignIn signIn) => !string.IsNullOrEmpty(signIn.loginType) && !string.IsNullOrEmpty(signIn.loginValue);

        /// <summary>
        /// The custom sign-in that sends the user data the app set: the backend's user data, the email or text answer if
        /// there was one, then the app's, merged as the live session's AuthSucceeded does before it syncs user data set
        /// offline. Null when the backend already has everything the app set.
        /// </summary>
        internal static Dictionary<string, string> UserDataMechanism(SavedSignIn signIn, Dictionary<string, string> backendUserData)
        {
            if (signIn.userData == null) return null;
            var known = backendUserData != null ? new Dictionary<string, string>(backendUserData) : new Dictionary<string, string>();
            // The live session adds the answer to the backend's user data when it signs in.
            if (HasAnswer(signIn)) known[signIn.loginType == "email" ? "email" : "text"] = signIn.loginValue;
            bool addsAnything = false;
            foreach (var kv in signIn.userData)
                if (!IsMechanismKey(kv.Key) && (!known.TryGetValue(kv.Key, out var value) || value != kv.Value)) addsAnything = true;
            if (!addsAnything) return null;
            var dict = new Dictionary<string, string> { ["type"] = "custom", ["inputSource"] = "user" };
            foreach (var kv in known)
                if (!IsMechanismKey(kv.Key)) dict[kv.Key] = kv.Value;
            foreach (var kv in signIn.userData)
                if (!IsMechanismKey(kv.Key)) dict[kv.Key] = kv.Value;
            // lib-backend names a custom sign-in's user from its id (else email, name or username) and drops the user it had
            // when there's none. When the org keeps no PII it sends back no id, so keep the user the answer named.
            if (HasAnswer(signIn) && !dict.Keys.Any(k => string.Equals(k, "id", StringComparison.OrdinalIgnoreCase)))
                dict["id"] = AbxrAuthService.AnswerUserId(signIn.loginType, signIn.loginValue);
            return dict;
        }

        /// <summary>The auth mechanism's own keys, which user data can't overwrite.</summary>
        private static bool IsMechanismKey(string key) => key == "type" || key == "prompt" || key == "inputSource";

        /// <summary>The saved sign-in with today's credentials. The live session's payload and auth state are untouched.</summary>
        internal static AuthPayload BuildPayload(SavedSignIn signIn, AuthPayload credentials, Dictionary<string, string> authMechanism)
        {
            var payload = JsonConvert.DeserializeObject<AuthPayload>(JsonConvert.SerializeObject(signIn.payload));
            payload.appId = credentials.appId;
            payload.orgId = credentials.orgId;
            payload.authSecret = credentials.authSecret;
            payload.appToken = credentials.appToken;
            payload.orgToken = credentials.orgToken;
            payload.appInstanceToken = credentials.appInstanceToken;
            payload.SSOAccessToken = null;
            payload.buildType = credentials.buildType == "production_custom" ? "production" : credentials.buildType;
            payload.authMechanism = authMechanism;
            return payload;
        }
    }
}
#endif
