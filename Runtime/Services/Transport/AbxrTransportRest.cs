using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using AbxrLib.Runtime.Core;
using AbxrLib.Runtime.Services.Auth;
using AbxrLib.Runtime.Types;
using Newtonsoft.Json;
using UnityEngine;
using UnityEngine.Networking;
#if !(UNITY_WEBGL && !UNITY_EDITOR)
using AbxrLib.Runtime.Services.Transport.Offline;
#endif

namespace AbxrLib.Runtime.Services.Transport
{
    /// <summary>How one upload of a chunk ended.</summary>
    internal enum ChunkOutcome
    {
        /// <summary>The backend answered for every record: accepted, or refused one by one. Acknowledge the chunk.</summary>
        Done,
        /// <summary>The backend failed after the retries (timeout, 408, 5xx), or refused the request itself (403, 404, ...). Leave it queued for later.</summary>
        Retry,
        /// <summary>No answer at all after the retries: the device is offline. Leave it queued for later.</summary>
        NoConnection,
        /// <summary>429: wait RetryAfterSeconds.</summary>
        RateLimited,
        /// <summary>401: the token no longer works.</summary>
        Unauthorized,
        /// <summary>The queue was cleared while the chunk was out, so nothing is reported for it.</summary>
        Cancelled
    }

    internal readonly struct ChunkResult
    {
        public readonly ChunkOutcome Outcome;
        public readonly int RetryAfterSeconds;

        public ChunkResult(ChunkOutcome outcome, int retryAfterSeconds = 0)
        {
            Outcome = outcome;
            RetryAfterSeconds = retryAfterSeconds;
        }
    }

    /// <summary>
    /// REST (UnityWebRequest) implementation of IAbxrTransport. Records go into a queue grouped by session (on disk, or in
    /// memory on WebGL) and are sent in chunks with the live session's token. On disk, a session that ends before it's
    /// all sent is kept, and the session replayer signs it in again and uploads it once the device is online (offline RFC).
    /// </summary>
    internal class AbxrTransportRest : IAbxrTransport
    {
        private const string AuthPath = "/v1/auth/token";
        private const string ConfigPath = "/v1/storage/config";
        private const string DataPath = "/v1/collect/data";
        private const string StoragePath = "/v1/storage";
        /// <summary>
        /// After this long, quit (or EndSession) starts no more chunks of the live session, and the rest is left for replay.
        /// A chunk already sent still waits for its answer, up to requestTimeoutSeconds.
        /// </summary>
        private const float QuitFlushBudgetSeconds = 3f;
        // One per coroutine: a WaitForSecondsRealtime keeps its deadline, so two coroutines sharing one cut each other's waits short.
        private readonly WaitForSecondsRealtime TickWait = new WaitForSecondsRealtime(0.25f);
        private readonly WaitForSecondsRealtime WaitQuarterSecondRealtime = new WaitForSecondsRealtime(0.25f);

        private readonly AbxrAuthService _authService;
        private readonly MonoBehaviour _runner;
        private readonly IRecordQueue _queue;
#if !(UNITY_WEBGL && !UNITY_EDITOR)
        private readonly SessionReplayer _replayer;
        private Coroutine _replayCoroutine;
#endif
        private readonly object _lock = new();

        private float _nextDataSendAt;
        private float _nextStorageSendAt;
        /// <summary>Per stream, when a 429's Retry-After ends. Nothing sends that stream before it, ForceSend included.</summary>
        private readonly float[] _rateLimitedUntil = new float[2];
        /// <summary>Per stream, true after a live send failed until one gets through, so a full queue doesn't resend at once.</summary>
        private readonly bool[] _backingOff = new bool[2];
        private float _lastDataCallTime;
        private float _lastStorageCallTime;
        private Coroutine _tickCoroutine;
        /// <summary>Writes records to disk every tick, apart from the send loop, which a retrying send can hold for minutes.</summary>
        private Coroutine _flushCoroutine;
        private bool _stopped;
        /// <summary>Bumped when queued records are dropped (a clear, or sealing the in-memory queue), so a send still out for them stops and reports nothing more.</summary>
        private int _clearGeneration;
        /// <summary>The session a live chunk is out for, so a replay doesn't send the same records at the same time.</summary>
        private string _inFlightSessionId;
        /// <summary>The live chunk out for each stream, so the quit/EndSession flush doesn't send those records a second time.</summary>
        private readonly RecordChunk[] _liveInFlight = new RecordChunk[2];
        /// <summary>When a live 401 last asked auth for a fresh token. Another 401 asks again only after <see cref="LiveReSignIntervalSeconds"/>.</summary>
        private float _liveReSignAskedAt = float.NegativeInfinity;
        private const float LiveReSignIntervalSeconds = 60f;
        private int _uploadedThisRun;
        private global::Abxr.UploadStatus _lastStatus = new global::Abxr.UploadStatus(0, 0, 0);
        private float _lastStatusRaisedAt = float.MinValue;

        /// <summary>Testing only. Where the on-disk queue lives instead of persistentDataPath, for the transports created after it's set.</summary>
        internal static string QueueRootForTesting;

        public bool IsServiceTransport => false;

        private static Uri RestUri(string path) => new Uri(new Uri(Configuration.Instance.restUrl), path);

        /// <summary>Stops the tick coroutine so this transport can be released when replaced (e.g. by ArborInsights transport). Prevents leak and ongoing CPU use.</summary>
        internal void Stop()
        {
            _stopped = true;
            if (_tickCoroutine != null && _runner != null)
            {
                _runner.StopCoroutine(_tickCoroutine);
                _tickCoroutine = null;
            }
            if (_flushCoroutine != null && _runner != null)
            {
                _runner.StopCoroutine(_flushCoroutine);
                _flushCoroutine = null;
            }
#if !(UNITY_WEBGL && !UNITY_EDITOR)
            if (_replayCoroutine != null && _runner != null) _runner.StopCoroutine(_replayCoroutine);
            _replayCoroutine = null;
            _replayer?.Cancel();
#endif
            // What's on disk stays for the next transport; nothing buffered is lost.
            lock (_lock) { _queue.Flush(); _queue.SyncToDevice(); }
        }

        public AbxrTransportRest(AbxrAuthService authService, MonoBehaviour runner, IRecordQueue queue = null)
        {
            _authService = authService ?? throw new ArgumentNullException(nameof(authService));
            _runner = runner ?? throw new ArgumentNullException(nameof(runner));
            _queue = queue ?? CreateQueue();
#if !(UNITY_WEBGL && !UNITY_EDITOR)
            if (_queue is DurableRecordQueue durable)
            {
                durable.OnDropped = OnDurableDropped;
                _replayer = new SessionReplayer(durable, new ReplayHost(this));
            }
#endif
            _nextDataSendAt = Time.realtimeSinceStartup + Configuration.Instance.sendNextBatchWaitSeconds;
            _nextStorageSendAt = Time.realtimeSinceStartup + Configuration.Instance.sendNextBatchWaitSeconds;
            _tickCoroutine = _runner.StartCoroutine(TickCoroutine());
            _flushCoroutine = _runner.StartCoroutine(FlushCoroutine());
        }

        private static IRecordQueue CreateQueue()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            return new MemoryRecordQueue();
#else
            // Append-only files on every platform with a disk (offline RFC D13).
            var queue = new DurableRecordQueue(QueueRootForTesting ?? DurableRecordQueue.DefaultRoot);
            queue.Load();
            return queue;
#endif
        }

        internal IRecordQueue QueueForTesting => _queue;

        private static readonly JsonSerializerSettings AuthPayloadSerializeSettings = new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore };

        public IEnumerator AuthRequestCoroutine(AuthPayload payload, Func<bool> stillCurrent, Action<AuthTransportResult> onComplete)
        {
            string url = RestUri(AuthPath).ToString();
            string json = JsonConvert.SerializeObject(payload, AuthPayloadSerializeSettings);
            using var request = new UnityWebRequest(url, "POST");
            byte[] body = Encoding.UTF8.GetBytes(json);
            request.uploadHandler = new UploadHandlerRaw(body);
            request.downloadHandler = new DownloadHandlerBuffer();
            request.SetRequestHeader("Content-Type", "application/json");
            request.timeout = Configuration.Instance.requestTimeoutSeconds;
            yield return request.SendWebRequest();

            // Always pass response body when present so auth service gets the same error payload as service transport (ExtractAuthErrorMessage, OnFailed message).
            var result = ToAuthResult(request.result, request.responseCode, request.downloadHandler?.text,
                request.GetResponseHeader("Retry-After"), request.GetResponseHeader("Date"));
            if (!result.Success)
                Logcat.Warning($"AuthRequest failed: {(string.IsNullOrEmpty(result.Body) ? $"(empty, HTTP {result.StatusCode})" : result.Body)}");
            onComplete?.Invoke(result);
        }

        /// <summary>Maps a finished auth request to the result the auth service classifies. Takes the request's parts, not the request, so tests can pin the mapping.</summary>
        internal static AuthTransportResult ToAuthResult(UnityWebRequest.Result requestResult, long responseCode, string response,
            string retryAfterHeader = null, string dateHeader = null)
        {
            // Same success rule as service transport (AuthResponse.IsValidSuccess) so auth service sees consistent behavior.
            bool success = false;
            if (!string.IsNullOrEmpty(response))
            {
                try
                {
                    var parsed = JsonConvert.DeserializeObject<AuthResponse>(response);
                    success = AuthResponse.IsValidSuccess(parsed);
                }
                catch { /* treat as failure */ }
            }
            // Transport decides: API rejected credentials (do not retry) when HTTP 401 or 403.
            bool isAuthRejectedByApi = !success && (responseCode == 401 || responseCode == 403);
            bool networkError = requestResult == UnityWebRequest.Result.ConnectionError;
            int retryAfter = responseCode == 429 ? Utils.ParseRetryAfter(retryAfterHeader, DateTime.UtcNow) : 0;
            return new AuthTransportResult(success, response, isAuthRejectedByApi, responseCode, networkError, retryAfter,
                networkError ? null : Utils.ParseHttpDate(dateHeader));
        }

        /// <summary>REST sends the handed-over token with each request, so there is nothing to set up.</summary>
        public IEnumerator ApplyAuthHandoffCoroutine(string sessionJson, Func<bool> stillCurrent, Action<bool, string> onComplete)
        {
            onComplete?.Invoke(true, null);
            yield break;
        }

        public IEnumerator GetConfigCoroutine(Action<bool, string> onComplete)
        {
            string url = RestUri(ConfigPath).ToString();
            UnityWebRequest request = null;
            try
            {
                request = UnityWebRequest.Get(url);
                request.SetRequestHeader("Accept", "application/json");
                request.timeout = Configuration.Instance.requestTimeoutSeconds;
                _authService.SetAuthHeaders(request);
            }
            catch (Exception ex)
            {
                Logcat.Error($"GetConfig request creation failed: {ex.Message}");
                request?.Dispose();
                onComplete?.Invoke(false, ex.Message);
                yield break;
            }

            yield return request.SendWebRequest();

            try
            {
                if (request.result != UnityWebRequest.Result.Success)
                {
                    string err = request.result switch
                    {
                        UnityWebRequest.Result.ConnectionError => $"Connection error: {request.error}",
                        UnityWebRequest.Result.DataProcessingError => $"Data processing error: {request.error}",
                        UnityWebRequest.Result.ProtocolError => $"Protocol error ({request.responseCode}): {request.error}",
                        _ => $"Unknown error: {request.error}"
                    };
                    onComplete?.Invoke(false, err);
                    yield break;
                }
                onComplete?.Invoke(true, request.downloadHandler?.text);
            }
            finally
            {
                request?.Dispose();
            }
        }

        // ── Recording ────────────────────────────────────────────

        /// <summary>Capture time from the device's clock (not Unity's), so a record replayed days later keeps when it happened.</summary>
        private static (string iso, long ms) Now()
        {
            var now = DateTimeOffset.UtcNow;
            return (now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture), now.ToUnixTimeMilliseconds());
        }

        private static string NewRecordId() => Guid.NewGuid().ToString();

        public bool AddEvent(string name, Dictionary<string, string> meta, long observerId = 0)
        {
            var (iso, ms) = Now();
            var p = new EventPayload { timestamp = iso, preciseTimestamp = ms, name = name, meta = meta != null ? new Dictionary<string, string>(meta) : new Dictionary<string, string>(), recordId = NewRecordId(), ObserverId = observerId };
            return Enqueue(new QueuedRecord(QueuedKind.Event, p));
        }

        public bool AddTelemetry(string name, Dictionary<string, string> meta, long observerId = 0)
        {
            var (iso, ms) = Now();
            var p = new TelemetryPayload { timestamp = iso, preciseTimestamp = ms, name = name, meta = meta != null ? new Dictionary<string, string>(meta) : new Dictionary<string, string>(), recordId = NewRecordId(), ObserverId = observerId };
            return Enqueue(new QueuedRecord(QueuedKind.Telemetry, p));
        }

        public bool AddLog(string logLevel, string text, Dictionary<string, string> meta, long observerId = 0)
        {
            var (iso, ms) = Now();
            var p = new LogPayload { timestamp = iso, preciseTimestamp = ms, logLevel = logLevel, text = text, meta = meta != null ? new Dictionary<string, string>(meta) : new Dictionary<string, string>(), recordId = NewRecordId(), ObserverId = observerId };
            return Enqueue(new QueuedRecord(QueuedKind.Log, p));
        }

        public bool StorageAdd(string name, Dictionary<string, string> entry, global::Abxr.StorageScope scope, global::Abxr.StoragePolicy policy, long observerId = 0)
        {
            var (iso, _) = Now();
            var p = new StoragePayload
            {
                timestamp = iso,
                keepPolicy = Utils.PascalToCamelCase(policy.ToString()),
                name = name,
                data = new List<Dictionary<string, string>> { entry ?? new Dictionary<string, string>() },
                scope = Utils.PascalToCamelCase(scope.ToString()),
                recordId = NewRecordId(),
                ObserverId = observerId
            };
            return Enqueue(new QueuedRecord(QueuedKind.Storage, p));
        }

        private bool Enqueue(QueuedRecord record)
        {
            lock (_lock)
            {
                if (!_queue.Add(_authService.SessionId, record)) return false;
                if (!_backingOff[(int)record.Stream] && _queue.PendingLive(record.Stream) >= ChunkSize(record.Stream))
                    SetNextSend(record.Stream, 0);
            }
            return true;
        }

        private static int ChunkSize(RecordStream stream) => Math.Max(1, stream == RecordStream.Storage
            ? Configuration.Instance.storageEntriesPerSendAttempt
            : Configuration.Instance.dataEntriesPerSendAttempt);

        /// <summary>
        /// Records per request when a session recorded earlier is replayed. lib-backend allows each session 30 data requests a
        /// minute, so at the live size an hour of headset tracking (about 22,000 records) takes over 20 minutes to upload.
        /// A request the backend finds too large (413) is split in halves, so a big chunk can't hold anything up.
        /// </summary>
        internal const int ReplayDataChunkSize = 256;

        private static int ReplayChunkSize(RecordStream stream) =>
            stream == RecordStream.Storage ? ChunkSize(stream) : Math.Max(ChunkSize(stream), ReplayDataChunkSize);

        /// <summary>
        /// Sends at the next tick, and writes buffered records to disk and forces them onto the device now (the app may be
        /// losing focus or going to sleep, and a headset can run out of power before it wakes).
        /// </summary>
        public void ForceSend()
        {
            _nextDataSendAt = 0;
            _nextStorageSendAt = 0;
            lock (_lock) { _queue.Flush(); _queue.SyncToDevice(); }
        }

        // ── Storage reads ────────────────────────────────────────

        public IEnumerator StorageGetCoroutine(string name, global::Abxr.StorageScope scope, Action<List<Dictionary<string, string>>> onComplete)
        {
            if (!_authService.Authenticated) { onComplete?.Invoke(null); yield break; }
            var queryParams = new Dictionary<string, string> { { "name", name }, { "scope", Utils.PascalToCamelCase(scope.ToString()) } };
            string url = Utils.BuildUrlWithParams(RestUri(StoragePath).ToString(), queryParams);
            using var request = UnityWebRequest.Get(url);
            request.SetRequestHeader("Accept", "application/json");
            request.timeout = Configuration.Instance.requestTimeoutSeconds;
            _authService.SetAuthHeaders(request);
            yield return request.SendWebRequest();
            if (request.result == UnityWebRequest.Result.Success)
            {
                try { onComplete?.Invoke(StorageEntryFrom(request.downloadHandler?.text)); }
                catch { onComplete?.Invoke(null); }
            }
            else
            {
                Logcat.Warning($"Storage GET failed: {request.error}");
                onComplete?.Invoke(null);
            }
        }

        /// <summary>Timestamps stay as sent, so a row's milliseconds survive to the comparison below.</summary>
        private static readonly JsonSerializerSettings StorageReadSettings = new JsonSerializerSettings { DateParseHandling = DateParseHandling.None };

        /// <summary>
        /// The entry a storage GET answered with. lib-backend keeps a user's entry per device, so a user who saved on more
        /// than one headset gets a row from each: the newest one is the user's latest. A row whose time doesn't parse
        /// counts as oldest, and of rows with the same time the first wins.
        /// </summary>
        internal static List<Dictionary<string, string>> StorageEntryFrom(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            var wrapper = JsonConvert.DeserializeObject<StoragePayloadWrapper>(text, StorageReadSettings);
            StoragePayload newest = null;
            DateTimeOffset newestAt = DateTimeOffset.MinValue;
            foreach (var row in wrapper?.data ?? new List<StoragePayload>())
            {
                if (row == null) continue;
                var at = DateTimeOffset.TryParse(row.timestamp, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
                    ? parsed : DateTimeOffset.MinValue;
                if (newest == null || at > newestAt) { newest = row; newestAt = at; }
            }
            if (newest?.data != null) return newest.data;
            return JsonConvert.DeserializeObject<List<Dictionary<string, string>>>(text, StorageReadSettings);
        }

        public IEnumerator StorageDeleteCoroutine(global::Abxr.StorageScope scope, string name, Action<bool> onComplete)
        {
            if (!_authService.Authenticated) { onComplete?.Invoke(false); yield break; }
            var queryParams = new Dictionary<string, string> { { "scope", Utils.PascalToCamelCase(scope.ToString()) } };
            if (!string.IsNullOrEmpty(name)) queryParams.Add("name", name);
            string url = Utils.BuildUrlWithParams(RestUri(StoragePath).ToString(), queryParams);
            using var request = UnityWebRequest.Delete(url);
            request.SetRequestHeader("Accept", "application/json");
            request.timeout = Configuration.Instance.requestTimeoutSeconds;
            _authService.SetAuthHeaders(request);
            yield return request.SendWebRequest();
            onComplete?.Invoke(request.result == UnityWebRequest.Result.Success);
        }

        // ── Session lifecycle ────────────────────────────────────

        /// <summary>Sends what the live session can before the app exits. The caller seals the session right after, so on disk the rest is replayed next launch.</summary>
        public void OnQuit()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            // WebGL is single-threaded: a UnityWebRequest only completes through browser callbacks on the main thread, so the
            // sync flush's Thread.Sleep spin never ends and freezes the tab. Send the tail without waiting instead. Leaving it to
            // ForceSend and the next tick would lose it: the caller clears the queues and auth state as soon as this returns.
            SendPendingWithoutWaiting();
#else
            FlushLiveSync();
#endif
        }

        public void SealSession()
        {
            List<long> dropped;
            lock (_lock)
            {
                dropped = _queue.SealLive();
                // The next session signs in with its own token.
                _liveReSignAskedAt = float.NegativeInfinity;
                // In memory a sealed session is gone, so a send still out for it stops.
                if (!_queue.IsDurable) _clearGeneration++;
            }
            AbxrObserver.Sent(dropped, AbxrObserver.SendStatus.Dropped, dropReason: AbxrObserver.DropReason.SessionEnded);
            RaiseUploadStatus(force: true);
        }

        public void ClearAllPending(AbxrObserver.DropReason reason)
        {
            List<long> dropped;
            int pending;
            lock (_lock)
            {
                _clearGeneration++;
                pending = _queue.PendingRecords;
                dropped = _queue.ClearAll();
            }
#if !(UNITY_WEBGL && !UNITY_EDITOR)
            _replayer?.Cancel();
#endif
            if (pending > 0 && _queue.IsDurable)
                Logcat.Info($"Dropped {pending} queued records ({reason}).");
            AbxrObserver.Sent(dropped, AbxrObserver.SendStatus.Dropped, dropReason: reason);
            RaiseUploadStatus(force: true);
        }

        public void SaveSignIn(SavedSignIn signIn)
        {
            lock (_lock) { _queue.SaveSignIn(signIn); }
        }

        public global::Abxr.UploadStatus GetUploadStatus()
        {
            lock (_lock) { return new global::Abxr.UploadStatus(_queue.PendingSessions, _queue.PendingRecords, _uploadedThisRun); }
        }

        /// <summary>Raises Abxr.OnUploadStatusChanged when the counts changed, at most once a second unless forced or everything just finished.</summary>
        private void RaiseUploadStatus(bool force = false)
        {
            var status = GetUploadStatus();
            if (status.Equals(_lastStatus)) return;
            bool finished = status.AllUploaded != _lastStatus.AllUploaded;
            if (!force && !finished && Time.realtimeSinceStartup - _lastStatusRaisedAt < 1f) return;
            _lastStatus = status;
            _lastStatusRaisedAt = Time.realtimeSinceStartup;
            global::Abxr.RaiseUploadStatusChanged(status);
        }

#if !(UNITY_WEBGL && !UNITY_EDITOR)
        private void OnDurableDropped(string sessionId, int count, AbxrObserver.DropReason reason, List<long> observerIds)
        {
            AbxrObserver.Sent(observerIds, AbxrObserver.SendStatus.Dropped, dropReason: reason);
        }
#endif

        /// <summary>WebGL quit flush (see <see cref="OnQuit"/>). Signs each chunk with the still-valid session token and lets the browser finish the request. One attempt, no re-queue: a retry or a re-queued chunk would go out after this session's auth is cleared.</summary>
        internal void SendPendingWithoutWaiting()
        {
            if (!TryGetLiveToken(out string token, out string secret)) return;
            bool hasUser = LiveSessionHasUser;
            foreach (var stream in new[] { RecordStream.Data, RecordStream.Storage })
            {
                var inFlight = _liveInFlight[(int)stream];
                if (inFlight != null)
                {
                    // A chunk already out holds the oldest records. In memory, the session's records are dropped as soon as
                    // this returns, so send everything else now; on disk, the rest is sealed and replayed.
                    if (_queue.IsDurable) continue;
                    SendAllButInFlight(stream, inFlight, token, secret, hasUser);
                    continue;
                }
                while (true)
                {
                    RecordChunk chunk;
                    lock (_lock)
                    {
                        chunk = _queue.PeekLive(stream, ChunkSize(stream));
                        if (chunk == null) break;
                        _queue.Ack(chunk);
                    }
                    PostWithoutWaiting(chunk, token, secret, hasUser);
                }
            }
        }

        private void SendAllButInFlight(RecordStream stream, RecordChunk inFlight, string token, string secret, bool hasUser)
        {
            var rest = new List<QueuedRecord>();
            lock (_lock)
            {
                var all = _queue.PeekLive(stream, int.MaxValue);
                if (all == null) return;
                var sending = new HashSet<QueuedRecord>(inFlight.Records);
                rest.AddRange(all.Records.Where(r => !sending.Contains(r)));
            }
            int size = ChunkSize(stream);
            for (int i = 0; i < rest.Count; i += size)
            {
                var chunk = new RecordChunk { SessionId = inFlight.SessionId, Stream = stream };
                chunk.Records.AddRange(rest.GetRange(i, Math.Min(size, rest.Count - i)));
                lock (_lock) { _queue.Ack(chunk); }
                PostWithoutWaiting(chunk, token, secret, hasUser);
            }
        }

        private void PostWithoutWaiting(RecordChunk chunk, string token, string secret, bool hasUser)
        {
            var records = Sendable(chunk.Stream, chunk.Records, hasUser, out var noUser);
            ReportNoUser(noUser);
            if (records.Count == 0) return;
            string json = QueuedRecord.ToJson(chunk.Stream, records);
            var ids = QueuedRecord.ObserverIds(records);
            string kind = chunk.Stream == RecordStream.Storage ? "storage" : "data";
            var request = new UnityWebRequest(RestUri(PathFor(chunk.Stream)), "POST");
            Utils.BuildRequest(request, json);
            AbxrAuthService.SignRequest(request, token, secret, json);
            request.timeout = Configuration.Instance.requestTimeoutSeconds;
            request.SendWebRequest().completed += _ =>
            {
                bool sent = request.result == UnityWebRequest.Result.Success;
                if (!sent)
                    Logcat.Warning($"Quit flush ({kind}) failed ({request.responseCode}): {request.error}");
                ReportSent(ids, sent, request.responseCode, request.error);
                request.Dispose();
            };
        }

        /// <summary>
        /// Sends the live session synchronously, chunk by chunk, on quit and EndSession, while its token still works: the
        /// tick may never run again. Stops at the first failure, or starts no more chunks after QuitFlushBudgetSeconds (a
        /// chunk already sent can block until requestTimeoutSeconds); what's left is sealed with the session and replayed
        /// once online.
        /// </summary>
        private void FlushLiveSync()
        {
            if (!TryGetLiveToken(out string token, out string secret)) return;
            bool hasUser = LiveSessionHasUser;
            float deadline = Time.realtimeSinceStartup + QuitFlushBudgetSeconds;
            foreach (var stream in new[] { RecordStream.Data, RecordStream.Storage })
            {
                // Its user isn't known yet: the storage is sealed with the session, and the replay signs it in with its user.
                if (stream == RecordStream.Storage && UserMayStillBeNamed(hasUser)) continue;
                // A chunk already out holds the oldest records: sending from the acked offset would send them again. The
                // rest of that stream is sealed with the session and replayed once the chunk has its answer.
                if (IsLiveInFlight(stream)) continue;
                while (Time.realtimeSinceStartup < deadline)
                {
                    RecordChunk chunk;
                    lock (_lock) { chunk = _queue.PeekLive(stream, ChunkSize(stream)); }
                    if (chunk == null) break;
                    if (!SendChunkSync(chunk, token, secret, hasUser)) return;
                }
            }
        }

        private bool SendChunkSync(RecordChunk chunk, string token, string secret, bool hasUser)
        {
            var records = Sendable(chunk.Stream, chunk.Records, hasUser, out var noUser);
            if (records.Count == 0) { Acknowledge(chunk); ReportNoUser(noUser); return true; }
            UnityWebRequest request = null;
            string kind = chunk.Stream == RecordStream.Storage ? "storage" : "data";
            try
            {
                string json = QueuedRecord.ToJson(chunk.Stream, records);
                request = new UnityWebRequest(RestUri(PathFor(chunk.Stream)), "POST");
                Utils.BuildRequest(request, json);
                AbxrAuthService.SignRequest(request, token, secret, json);
                request.timeout = Configuration.Instance.requestTimeoutSeconds;
                var op = request.SendWebRequest();
                while (!op.isDone) { Thread.Sleep(1); }
                bool sent = request.result == UnityWebRequest.Result.Success;
                if (!sent)
                    Logcat.Warning($"Sync flush ({kind}) failed ({request.responseCode}): {request.error}");
                ReportSent(QueuedRecord.ObserverIds(records), sent, request.responseCode, request.error);
                if (sent) { Acknowledge(chunk); ReportNoUser(noUser); }
                return sent;
            }
            catch (Exception ex)
            {
                Logcat.Warning($"Sync flush ({kind}) failed: {ex.Message}");
                return false;
            }
            finally
            {
                request?.Dispose();
            }
        }

        private bool TryGetLiveToken(out string token, out string secret)
        {
            token = _authService.ResponseData?.Token;
            secret = _authService.ResponseData?.Secret;
            return _authService.Authenticated && !string.IsNullOrEmpty(token) && !string.IsNullOrEmpty(secret);
        }

        /// <summary>Whether the live session's token has a user, so it can send user-scope storage.</summary>
        private bool LiveSessionHasUser => AuthResponse.HasUser(_authService.ResponseData);

        /// <summary>
        /// The live session has no user yet, but a sign-in is out (or starting) that may give it one: the user data set before
        /// it signed in (SetUserData's sign-in, right after AuthSucceeded), or a token refresh. Storage waits for its answer.
        /// </summary>
        private bool UserMayStillBeNamed(bool hasUser) => !hasUser && _authService.UserMayStillBeNamed;

        private void Acknowledge(RecordChunk chunk)
        {
            lock (_lock)
            {
                _queue.Ack(chunk);
                _uploadedThisRun += chunk.Records.Count;
            }
        }

        // ── Testing ──────────────────────────────────────────────

        /// <summary>For testing only. The live session's unsent events.</summary>
        public List<EventPayload> GetPendingEventsForTesting() => PendingOfKind<EventPayload>(QueuedKind.Event);

        /// <summary>For testing only. The live session's unsent logs.</summary>
        public List<LogPayload> GetPendingLogsForTesting() => PendingOfKind<LogPayload>(QueuedKind.Log);

        /// <summary>For testing only. The live session's unsent telemetry.</summary>
        public List<TelemetryPayload> GetPendingTelemetryForTesting() => PendingOfKind<TelemetryPayload>(QueuedKind.Telemetry);

        private List<T> PendingOfKind<T>(QueuedKind kind)
        {
            lock (_lock) { return _queue.PendingLiveForTesting().Where(r => r.Kind == kind).Select(r => (T)r.Payload).ToList(); }
        }

        // ── Sending ──────────────────────────────────────────────

        // The tick and every send timer run on real time: a pause menu that sets Time.timeScale to 0 mustn't stop uploads.
        private IEnumerator TickCoroutine()
        {
            while (!_stopped)
            {
                yield return TickWait;
                if (_stopped) yield break;
                if (Time.realtimeSinceStartup >= _nextDataSendAt)
                    yield return SendLive(RecordStream.Data);
                if (_stopped) yield break;
                if (Time.realtimeSinceStartup >= _nextStorageSendAt)
                    yield return SendLive(RecordStream.Storage);
                if (_stopped) yield break;
                MaybeStartReplay();
            }
        }

        private IEnumerator FlushCoroutine()
        {
            while (!_stopped)
            {
                // Real time: a pause menu that sets Time.timeScale to 0 mustn't keep records off disk.
                yield return WaitQuarterSecondRealtime;
                if (_stopped) yield break;
                lock (_lock) { _queue.Flush(); }
                RaiseUploadStatus();
            }
        }

        /// <summary>Chunks one live send may send back to back while the backend accepts them, so a backlog drains as fast as 3.0's single request did.</summary>
        private const int MaxChunksPerSend = 32;

        private IEnumerator SendLive(RecordStream stream)
        {
            if (Time.realtimeSinceStartup < _rateLimitedUntil[(int)stream]) yield break;
            bool storage = stream == RecordStream.Storage;
            float lastCall = storage ? _lastStorageCallTime : _lastDataCallTime;
            if (Time.realtimeSinceStartup - lastCall < Configuration.Instance.maxCallFrequencySeconds) yield break;
            if (storage) _lastStorageCallTime = Time.realtimeSinceStartup; else _lastDataCallTime = Time.realtimeSinceStartup;
            SetNextSend(stream, Time.realtimeSinceStartup + Configuration.Instance.sendNextBatchWaitSeconds);
            if (!TryGetLiveToken(out string token, out string secret)) yield break;
            bool hasUser = LiveSessionHasUser;
            if (storage && UserMayStillBeNamed(hasUser))
            {
                // Sending now would drop user entries the answer may yet have a user for. Try again shortly.
                SetNextSend(stream, Time.realtimeSinceStartup + 1f);
                yield break;
            }

            // The token belongs to the session that's live now. If the session ends between chunks, the next live session's
            // records wait for its own token. In memory, ending a session clears the queue, which counts here too.
            string sessionId = null;
            int generation = _clearGeneration;
            for (int sent = 0; sent < MaxChunksPerSend && !_stopped; sent++)
            {
                bool more = false;
                yield return SendLiveChunk(stream, token, secret, hasUser, sessionId, id => sessionId = id, m => more = m);
                if (!more || generation != _clearGeneration) yield break;
            }
            SetNextSend(stream, 0);
        }

        /// <summary>Sends the live session's next chunk. more is true when it was accepted and more is waiting.</summary>
        private IEnumerator SendLiveChunk(RecordStream stream, string token, string secret, bool hasUser, string expectedSessionId, Action<string> sessionId, Action<bool> more)
        {
            more(false);
            RecordChunk chunk;
            lock (_lock) { chunk = _queue.PeekLive(stream, ChunkSize(stream)); }
            if (chunk == null) yield break;
            // The in-memory queue (WebGL) keeps no session IDs. What it holds is the live session's, since sealing empties it.
            chunk.SessionId ??= _authService.SessionId;
            if (expectedSessionId != null && chunk.SessionId != expectedSessionId) yield break;
            sessionId(chunk.SessionId);
            // Nothing readable in it (lines a kill left torn): acknowledge without sending.
            if (chunk.Records.Count == 0) { Acknowledge(chunk); more(true); yield break; }

            int generation = _clearGeneration;
            _inFlightSessionId = chunk.SessionId;
            _liveInFlight[(int)stream] = chunk;
            ChunkResult result = default;
            // The token is the one the chunk's session signed in with. It stays valid after the session ends, so a chunk
            // that was out when the session was sealed still finishes as that session.
            try
            {
                yield return Upload(chunk.Stream, chunk.Records, token, secret, hasUser, () => generation == _clearGeneration && !_stopped, r => result = r);
            }
            finally
            {
                _inFlightSessionId = null;
                _liveInFlight[(int)stream] = null;
            }

            switch (result.Outcome)
            {
                case ChunkOutcome.Done:
                    Acknowledge(chunk);
                    _liveReSignAskedAt = float.NegativeInfinity;
                    _backingOff[(int)stream] = false;
                    // The device is online: send the rest without waiting, and let a replay start.
                    bool pending;
                    lock (_lock) { pending = _queue.PendingLive(stream) > 0; }
                    more(pending);
#if !(UNITY_WEBGL && !UNITY_EDITOR)
                    _replayer?.ResumeNow();
#endif
                    RaiseUploadStatus();
                    break;
                case ChunkOutcome.RateLimited:
                    _rateLimitedUntil[(int)stream] = Time.realtimeSinceStartup + result.RetryAfterSeconds;
                    _backingOff[(int)stream] = true;
                    SetNextSend(stream, Time.realtimeSinceStartup + result.RetryAfterSeconds);
                    break;
                case ChunkOutcome.Retry:
                case ChunkOutcome.NoConnection:
                    // Waits sendNextBatchWaitSeconds (set when this send started) instead of resending as records arrive.
                    _backingOff[(int)stream] = true;
                    break;
                case ChunkOutcome.Unauthorized:
                    // The token stopped working before re-auth polling replaced it. Ask auth for a new one at most once a
                    // minute, and otherwise wait sendNextBatchWaitSeconds (set when this send started) instead of resending
                    // as records arrive. A 401 for a token that's no longer the live one (the session ended while its
                    // chunk was out, or a refresh has landed since) says nothing about the live session's token. Compared
                    // by token, not session ID: a session a launcher handed over at launch has no ID of its own.
                    _backingOff[(int)stream] = true;
                    if (token == _authService.ResponseData?.Token && Time.realtimeSinceStartup - _liveReSignAskedAt >= LiveReSignIntervalSeconds)
                    {
                        _liveReSignAskedAt = Time.realtimeSinceStartup;
                        _authService.RefreshSessionToken();
                        SetNextSend(stream, Time.realtimeSinceStartup + 2f);
                    }
                    break;
            }
        }

        private bool IsLiveInFlight(RecordStream stream) => _liveInFlight[(int)stream] != null;

        private void SetNextSend(RecordStream stream, float at)
        {
            if (stream == RecordStream.Storage) _nextStorageSendAt = at;
            else _nextDataSendAt = at;
        }

        private static string PathFor(RecordStream stream) => stream == RecordStream.Storage ? StoragePath : DataPath;

        /// <summary>
        /// Uploads records signed with token and secret, and reports each record's result to the observer. Offline, a
        /// timeout, 408 or 5xx retries a few times and then gives up (Retry). 429 and 401 return at once. 400, 413 and 422
        /// split the records in halves until the backend's refusal is down to single records, which are dropped as
        /// Rejected, so one bad record can't hold up the others or come back forever. Any other 4xx refuses the request,
        /// not a record, so it returns Retry and the records stay queued. hasUser says whether the token's session has a
        /// user: without one, user-scope storage is left out (see <see cref="Sendable"/>).
        /// </summary>
        internal IEnumerator Upload(RecordStream stream, List<QueuedRecord> records, string token, string secret, bool hasUser, Func<bool> stillValid, Action<ChunkResult> done)
        {
            var sendable = Sendable(stream, records, hasUser, out var noUser);
            ChunkResult result = default;
            yield return UploadPart(stream, sendable, token, secret, stillValid, r => result = r, new List<string>());
            if (result.Outcome == ChunkOutcome.Done && stillValid()) ReportNoUser(noUser);
            done(result);
        }

        /// <summary>
        /// The records a session's token can send. lib-backend refuses a whole request (403) with user-scope storage in it
        /// when the session has no user, which would keep it and everything queued behind it from ever sending. A write
        /// made before the session signed in can only find that out now, so it's left out, in noUser, and the chunk is
        /// acknowledged without it once the rest is sent.
        /// </summary>
        internal static List<QueuedRecord> Sendable(RecordStream stream, List<QueuedRecord> records, bool hasUser, out List<QueuedRecord> noUser)
        {
            noUser = null;
            if (stream != RecordStream.Storage || hasUser) return records;
            var sendable = new List<QueuedRecord>(records.Count);
            foreach (var record in records)
            {
                if (record.Payload is StoragePayload storage && storage.scope == UserScope) (noUser ??= new List<QueuedRecord>()).Add(record);
                else sendable.Add(record);
            }
            return noUser == null ? records : sendable;
        }

        private static readonly string UserScope = Utils.PascalToCamelCase(nameof(global::Abxr.StorageScope.User));

        private static void ReportNoUser(List<QueuedRecord> noUser)
        {
            if (noUser == null) return;
            Logcat.Info($"Dropped {noUser.Count} user storage entries: their session signed in without a user.");
            AbxrObserver.Sent(QueuedRecord.ObserverIds(noUser), AbxrObserver.SendStatus.Dropped, dropReason: AbxrObserver.DropReason.NoUser);
        }

        private IEnumerator UploadPart(RecordStream stream, List<QueuedRecord> records, string token, string secret, Func<bool> stillValid, Action<ChunkResult> done, List<string> rejected)
        {
            string kind = stream == RecordStream.Storage ? "Storage" : "Data";
            if (records.Count == 0) { done(new ChunkResult(ChunkOutcome.Done)); yield break; }
            string json;
            try { json = QueuedRecord.ToJson(stream, records); }
            catch (Exception ex)
            {
                Logcat.Error($"{kind} serialization failed, so {records.Count} records were dropped: {ex.Message}");
                AbxrObserver.Sent(QueuedRecord.ObserverIds(records), AbxrObserver.SendStatus.Dropped, 0, ex.Message, AbxrObserver.DropReason.Rejected);
                done(new ChunkResult(ChunkOutcome.Done));
                yield break;
            }

            int retries = 0;
            int maxRetries = Configuration.Instance.sendRetriesOnFailure;
            while (true)
            {
                if (!stillValid()) { done(new ChunkResult(ChunkOutcome.Cancelled)); yield break; }
                UnityWebRequest request = null;
                try
                {
                    request = new UnityWebRequest(RestUri(PathFor(stream)), "POST");
                    Utils.BuildRequest(request, json);
                    AbxrAuthService.SignRequest(request, token, secret, json);
                    request.timeout = Configuration.Instance.requestTimeoutSeconds;
                }
                catch (Exception ex)
                {
                    request?.Dispose();
                    Logcat.Error($"{kind} POST could not be built: {ex.Message}");
                    done(new ChunkResult(ChunkOutcome.Retry));
                    yield break;
                }

                yield return request.SendWebRequest();
                long status = request.responseCode;
                string error = request.error;
                var result = request.result;
                string retryAfterHeader = request.GetResponseHeader("Retry-After");
                request.Dispose();
                bool valid = stillValid();

                if (result == UnityWebRequest.Result.Success)
                {
                    if (valid) ReportSent(QueuedRecord.ObserverIds(records), true, status, null);
                    done(new ChunkResult(ChunkOutcome.Done));
                    yield break;
                }
                if (status == 429)
                {
                    int wait = Utils.ParseRetryAfter(retryAfterHeader, DateTime.UtcNow);
                    Logcat.Warning($"{kind} POST was rate limited. Trying again in {wait} seconds.");
                    done(new ChunkResult(ChunkOutcome.RateLimited, wait));
                    yield break;
                }
                if (status == 401)
                {
                    Logcat.Warning($"{kind} POST was refused (401): the session's token no longer works.");
                    done(new ChunkResult(ChunkOutcome.Unauthorized));
                    yield break;
                }
                // Only 400, 413 and 422 say something in the body is wrong. Any other refusal (403 suspended, 404 wrong URL,
                // ...) refuses the request itself: splitting would drop every record, so the chunk stays queued instead.
                bool bodyRefused = status == 400 || status == 413 || status == 422;
                bool transient = result == UnityWebRequest.Result.ConnectionError || status == 0 || status == 408 || status >= 500;
                if (!bodyRefused && !transient)
                {
                    if (valid)
                    {
                        Logcat.Warning($"{kind} POST was refused ({status}: {error}). The records stay queued.");
                        ReportSent(QueuedRecord.ObserverIds(records), false, status, error);
                    }
                    done(new ChunkResult(valid ? ChunkOutcome.Retry : ChunkOutcome.Cancelled));
                    yield break;
                }
                if (transient)
                {
                    if (retries < maxRetries && valid)
                    {
                        retries++;
                        yield return new WaitForSecondsRealtime(Configuration.Instance.sendRetryIntervalSeconds);
                        continue;
                    }
                    if (valid)
                    {
                        Logcat.Warning($"{kind} POST failed after {retries + 1} attempts ({(status > 0 ? $"HTTP {status}" : error)}). The records stay queued.");
                        ReportSent(QueuedRecord.ObserverIds(records), false, status, error);
                    }
                    bool noConnection = result == UnityWebRequest.Result.ConnectionError || status == 0;
                    done(new ChunkResult(!valid ? ChunkOutcome.Cancelled : noConnection ? ChunkOutcome.NoConnection : ChunkOutcome.Retry));
                    yield break;
                }

                // Body refused (400, 413, 422): retrying the same body gets the same answer.
                if (records.Count == 1)
                {
                    // One error per chunk, which release builds keep; the chunk's other refusals go to debug.
                    string message = $"{kind} POST failed: the backend refused a record ({status}: {error}), so it was dropped.";
                    if (rejected.Count == 0) Logcat.Error(message);
                    else Logcat.Debug(message);
                    rejected.Add(message);
                    if (valid)
                        AbxrObserver.Sent(QueuedRecord.ObserverIds(records), AbxrObserver.SendStatus.Dropped, (int)status, error, AbxrObserver.DropReason.Rejected);
                    done(new ChunkResult(ChunkOutcome.Done));
                    yield break;
                }
                Logcat.Debug($"{kind} POST was refused ({status}). Splitting the {records.Count} records to find the ones it refuses.");
                int half = records.Count / 2;
                foreach (var part in new[] { records.GetRange(0, half), records.GetRange(half, records.Count - half) })
                {
                    ChunkResult partResult = default;
                    yield return UploadPart(stream, part, token, secret, stillValid, r => partResult = r, rejected);
                    if (partResult.Outcome != ChunkOutcome.Done) { done(partResult); yield break; }
                }
                done(new ChunkResult(ChunkOutcome.Done));
                yield break;
            }
        }

        private static void ReportSent(List<long> recordIds, bool sent, long responseCode, string error)
        {
            AbxrObserver.Sent(recordIds, sent ? AbxrObserver.SendStatus.Sent : AbxrObserver.SendStatus.Failed, (int)responseCode, sent ? null : error);
        }

        // ── Replay ───────────────────────────────────────────────

        private void MaybeStartReplay()
        {
#if !(UNITY_WEBGL && !UNITY_EDITOR)
            // A token for the live session is the proof of connection: replay never runs before the live device auth succeeds.
            // It doesn't wait for the PIN or email step, which a learner may not be able to finish: each replayed session
            // signs in as itself, so a session that ended offline uploads (and reaches its LMS) as soon as the app is online.
            if (_replayer == null || _replayer.IsRunning || !_authService.DeviceSignedIn) return;
            if (!_replayer.ShouldRun(Time.realtimeSinceStartup)) return;
            _replayCoroutine = _runner.StartCoroutine(RunReplay());
#endif
        }

#if !(UNITY_WEBGL && !UNITY_EDITOR)
        private IEnumerator RunReplay()
        {
            yield return _replayer.Run();
            _replayCoroutine = null;
            RaiseUploadStatus(force: true);
        }

        /// <summary>What the session replayer needs from the transport and the auth service.</summary>
        private sealed class ReplayHost : IReplayHost
        {
            private readonly AbxrTransportRest _transport;

            internal ReplayHost(AbxrTransportRest transport) => _transport = transport;

            // stillCurrent only matters to the service transport's rebind wait. The replayer checks its own run after sign-in.
            public IEnumerator SignIn(AuthPayload payload, Action<AuthTransportResult> done) => _transport.AuthRequestCoroutine(payload, () => true, done);

            public IEnumerator Upload(RecordChunk chunk, string token, string secret, bool hasUser, Action<ChunkResult> done)
            {
                int generation = _transport._clearGeneration;
                return _transport.Upload(chunk.Stream, chunk.Records, token, secret, hasUser, () => generation == _transport._clearGeneration && !_transport._stopped, done);
            }

            public AuthPayload CurrentCredentials() => _transport._authService.CredentialsForReplay();

            public bool IsBusy(string sessionId) => sessionId != null && sessionId == _transport._inFlightSessionId;

            public bool IsRevokedInstance(AuthTransportResult result) => _transport._authService.IsPairedInstanceRevoked(result);

            public void RevokePairing() => _transport._authService.RevokePairingFromReplay();

            public int ChunkSize(RecordStream stream) => AbxrTransportRest.ReplayChunkSize(stream);

            public float Now => Time.realtimeSinceStartup;

            public IEnumerator Wait(float seconds) { yield return new WaitForSecondsRealtime(seconds); }

            public void Acknowledge(RecordChunk chunk)
            {
                _transport.Acknowledge(chunk);
                _transport.RaiseUploadStatus();
            }
        }
#endif
    }
}
