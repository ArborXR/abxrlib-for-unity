// The on-disk queue is for headsets and desktops. WebGL stays online-only and keeps the in-memory queue (MemoryRecordQueue).
#if !(UNITY_WEBGL && !UNITY_EDITOR)
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using AbxrLib.Runtime.Core;
using AbxrLib.Runtime.Types;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AbxrLib.Runtime.Services.Transport.Offline
{
    /// <summary>One of a session's three record streams.</summary>
    internal enum QueueFile
    {
        /// <summary>Events and logs.</summary>
        Records,
        Telemetry,
        Storage
    }

    /// <summary>How much of one record stream the backend has answered for.</summary>
    [Serializable]
    internal sealed class QueueFileState
    {
        /// <summary>Position (a byte offset in the stream's current file) up to which every record has been accepted or permanently refused.</summary>
        public long acked;
        /// <summary>Records written and records acknowledged, for upload status.</summary>
        public int count;
        public int ackedCount;

        [JsonIgnore] public int Pending => Math.Max(0, count - ackedCount);
        /// <summary>
        /// The stream's current file. Bumped when the stream moves to a new one (compaction, the disk budget), so a chunk
        /// read before can't acknowledge positions of the new contents, and a summary from before the move doesn't fit it.
        /// </summary>
        public int generation;

        /// <summary>Drops the stream's records and moves it to a new, empty file.</summary>
        internal void Reset()
        {
            acked = 0;
            count = 0;
            ackedCount = 0;
            generation++;
        }
    }

    /// <summary>A session's summary: everything needed to sign it in again and to find where its upload got to.</summary>
    [Serializable]
    internal sealed class SessionSummary
    {
        internal const int CurrentFormat = 1;

        public int formatVersion = CurrentFormat;
        public string sessionId;
        /// <summary>Names the session in the store. Random, so a session ID the app set can't make a bad file name.</summary>
        public string fileKey;
        public DateTime created;
        public DateTime? sealedAt;
        public SavedSignIn signIn;
        public QueueFileState records = new QueueFileState();
        public QueueFileState telemetry = new QueueFileState();
        public QueueFileState storage = new QueueFileState();
        /// <summary>Launches whose replay sign-in the backend refused. The session is dropped at three.</summary>
        public int failedReplays;

        internal QueueFileState State(QueueFile file) => file switch
        {
            QueueFile.Records => records,
            QueueFile.Telemetry => telemetry,
            _ => storage
        };
    }

    /// <summary>A session the queue knows about, with the records the live one hasn't written yet.</summary>
    internal sealed class StoredSession
    {
        public SessionSummary Summary;
        internal readonly List<string>[] Buffers = { new List<string>(), new List<string>(), new List<string>() };
        internal bool SummaryDirty;

        public string SessionId => Summary.sessionId;
        public bool IsSealed => Summary.sealedAt.HasValue;
        public SavedSignIn SignIn => Summary.signIn;
        public int Pending => Summary.records.Pending + Summary.telemetry.Pending + Summary.storage.Pending + Buffered(QueueFile.Records)
                              + Buffered(QueueFile.Telemetry) + Buffered(QueueFile.Storage);
        internal int Buffered(QueueFile file) => Buffers[(int)file].Count;
        internal bool HasBuffered => Buffers[0].Count + Buffers[1].Count + Buffers[2].Count > 0;
        /// <summary>Appends to each stream this run, and how many of them a sync has forced to the device.</summary>
        internal readonly int[] Appends = new int[3];
        internal readonly int[] SyncedAppends = new int[3];
        internal bool Unsynced(QueueFile file) => Appends[(int)file] > SyncedAppends[(int)file];
    }

    /// <summary>What <see cref="DurableRecordQueue.CheckSendable"/> found for a sealed session.</summary>
    internal enum Sendable
    {
        /// <summary>It has records to read and send.</summary>
        Ready,
        /// <summary>Nothing it can send yet: records still in memory (a write that failed), or a record file that can't be read now.</summary>
        NotYet,
        /// <summary>It had nothing left to read, so it was deleted (or it was already gone).</summary>
        Gone
    }

    /// <summary>
    /// The durable queue (offline RFC, SDK section). Each session has a summary and three record streams (events and logs,
    /// telemetry, storage) in an <see cref="IQueueStore"/>: append-only files on every platform with a disk (D13).
    /// Records are buffered in memory and written once per transport tick; the backend's answers move a
    /// position per stream, and a sealed session is deleted once every stream is acknowledged. Start-up reads only the
    /// summaries; records are read back a chunk at a time when sent. Main thread only.
    /// </summary>
    internal sealed class DurableRecordQueue : IRecordQueue
    {
        internal const int MaxFailedReplays = 3;
        /// <summary>
        /// Largest record the queue keeps, in UTF-16 characters (about the same in bytes for this JSON). It keeps one
        /// record well under a read's byte cap (<see cref="FileQueueStore.MaxReadBytes"/>), so a chunk holds more than one.
        /// </summary>
        internal const int MaxRecordChars = 512 * 1024;
        /// <summary>Once the backend has answered for this much of a live stream, its unsent records move to a new file, so a long online session doesn't grow on disk.</summary>
        internal const long CompactAtBytes = 256 * 1024;
        /// <summary>
        /// The longest an append waits to be forced to the device. Until then it's in the OS's cache, where a power cut
        /// loses it: on the emulator one emptied every file a session had appended to over 15 s. A sync costs about 2 ms a
        /// file there (three files 4.5 ms, 6.5 ms at the 99th percentile), too long for a VR frame, so the periodic one runs
        /// off the main thread. Five seconds is ext4's own journal interval: at most one extra commit per commit the device
        /// makes anyway, for at most 5 s of records lost.
        /// </summary>
        internal static readonly TimeSpan SyncInterval = TimeSpan.FromSeconds(5);

        private readonly IQueueStore _store;
        private readonly Func<DateTime> _utcNow;
        private readonly Func<int> _retentionDays;
        private readonly Func<long> _budgetBytes;
        /// <summary>Oldest first.</summary>
        private readonly List<StoredSession> _sessions = new List<StoredSession>();
        /// <summary>Observer ids of this run's records by record UUID. The ids aren't written to disk.</summary>
        private readonly Dictionary<string, long> _observerIds = new Dictionary<string, long>();
        private StoredSession _live;
        private long _diskBytes;
        private bool _overBudget;
        private bool _warnedWriteFailure;
        /// <summary>Per record file, so one file that can't be read doesn't warn again each time another one can.</summary>
        private readonly bool[] _warnedReadFailure = new bool[3];
        /// <summary>True while appends fail (a full disk), so records held in memory are capped like 3.0's lists.</summary>
        private bool _writeFailing;
        private readonly Func<int> _maxBufferedWhileWriteFails;
        private bool _warnedOverBudget;
        private bool _warnedTooLarge;
        private readonly Action<Action> _runInBackground;
        /// <summary>When the oldest append not yet forced to the device was made, or null when there's none.</summary>
        private DateTime? _unsyncedSince;
        /// <summary>The streams a worker is forcing to the device, while it runs.</summary>
        private List<SyncTarget> _syncing;
        private volatile bool _syncDone;
        private volatile string _syncError;
        private bool _warnedSyncFailure;

        /// <summary>Raised when records are dropped without being sent: (session, record count, reason, observer ids of this run's records).</summary>
        internal Action<string, int, AbxrObserver.DropReason, List<long>> OnDropped;

        /// <summary>Why a session with no saved sign-in is dropped, for the log.</summary>
        internal const string NoSignInOfItsOwn = "it has no sign-in of its own (it never signed in, or a launcher handed it over), so it can't be signed in again.";

        /// <summary>Why a session that ended before its user signed in is dropped (<see cref="SavedSignIn.EndedBeforeItsUserSignedIn"/>), for the log.</summary>
        internal const string EndedBeforeItsUserSignedIn = "it ended before the PIN, email or text sign-in its organization asks for, and the app named no user, so it would upload with no learner.";

        /// <summary>The log line for a session dropped because it can't be signed in again as the session it was, or null when it can.</summary>
        internal static string WhyItCantBeReplayed(SavedSignIn signIn) =>
            signIn?.payload == null ? NoSignInOfItsOwn
            : signIn.EndedBeforeItsUserSignedIn ? EndedBeforeItsUserSignedIn
            : null;

        public bool IsDurable => true;

        internal IQueueStore Store => _store;

        internal long DiskBytesForTesting => _diskBytes;

        internal DurableRecordQueue(string root, Func<DateTime> utcNow = null, Func<int> retentionDays = null, Func<long> budgetBytes = null,
            Func<int> maxBufferedWhileWriteFails = null)
            : this(new FileQueueStore(root), utcNow, retentionDays, budgetBytes, maxBufferedWhileWriteFails)
        {
        }

        /// <param name="runInBackground">Runs the periodic sync's work off the main thread. The thread pool by default.</param>
        internal DurableRecordQueue(IQueueStore store, Func<DateTime> utcNow = null, Func<int> retentionDays = null, Func<long> budgetBytes = null,
            Func<int> maxBufferedWhileWriteFails = null, Action<Action> runInBackground = null)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
            _retentionDays = retentionDays ?? (() => Configuration.Instance.offlineRetentionDays);
            _budgetBytes = budgetBytes ?? (() => Configuration.Instance.offlineDiskBudgetMB * 1024L * 1024L);
            _maxBufferedWhileWriteFails = maxBufferedWhileWriteFails ?? (() => Configuration.Instance.maximumCachedItems);
            _runInBackground = runInBackground ?? (work => ThreadPool.QueueUserWorkItem(_ => work()));
        }

        /// <summary>The default folder, persistentDataPath/abxrlib/queue: the file store's root, and where the offline settings cache lives.</summary>
        internal static string DefaultRoot => Path.Combine(UnityEngine.Application.persistentDataPath, "abxrlib", "queue");

        // ── Start-up ─────────────────────────────────────────────

        /// <summary>
        /// Reads every summary. A session left unsealed (the app was killed) is sealed now, and its counts are taken from
        /// the records actually stored. A summary of a newer format is left alone; an older one is migrated. A summary that
        /// doesn't parse (a power cut left it empty) gives way to its backup, and records with neither are deleted, since
        /// nothing could sign them in. Then retention and the disk budget are enforced.
        /// </summary>
        internal void Load()
        {
            _sessions.Clear();
            _live = null;
            _diskBytes = 0;
            try
            {
                var retentionCutoff = _utcNow().AddDays(-Math.Max(1, _retentionDays()));
                foreach (var (key, json) in _store.ReadSummaries())
                {
                    if (json == null)
                    {
                        SkipUnreadable(key, retentionCutoff);
                        continue;
                    }
                    try
                    {
                        // A newer SDK wrote it (a downgrade): leave it for that SDK, and don't count it here.
                        var summary = ParseSummary(json, out bool newer);
                        if (newer) continue;
                        bool fromBackup = false;
                        if (summary == null)
                        {
                            // Routine summary writes aren't forced to the device, so a power cut can leave one empty. The
                            // summary before it is older: records it doesn't count as sent go again, and the backend drops
                            // the duplicates.
                            summary = ParseSummary(_store.ReadBackupSummary(key), out newer);
                            if (newer) continue;
                            if (summary == null)
                            {
                                Logcat.Info("Dropped an offline session whose summary couldn't be read.");
                                _store.DeleteSession(key);
                                continue;
                            }
                            fromBackup = true;
                            Logcat.Warning($"Offline session {summary.sessionId}'s summary couldn't be read, so its backup was used. Records it doesn't count as sent go again.");
                        }
                        summary.fileKey = key;
                        var session = new StoredSession { Summary = summary, SummaryDirty = fromBackup };
                        if (summary.formatVersion < SessionSummary.CurrentFormat)
                        {
                            summary.formatVersion = SessionSummary.CurrentFormat;
                            session.SummaryDirty = true;
                        }
                        if (!summary.sealedAt.HasValue)
                        {
                            summary.sealedAt = _utcNow();
                            session.SummaryDirty = true;
                        }
                        // The store is the truth: a kill between an append and its summary write leaves the count behind,
                        // and a session whose count says it's done would be deleted with records still unsent. Fewer
                        // records than the summary counts means appends that never reached the device (a power cut).
                        int lost = 0;
                        foreach (QueueFile f in Enum.GetValues(typeof(QueueFile)))
                        {
                            var state = summary.State(f);
                            int unsent = state.count - state.ackedCount;
                            bool rewound = false;
                            var generations = _store.Generations(key, f);
                            int later = generations.FindIndex(g => g > state.generation);
                            if (!generations.Contains(state.generation) && later >= 0)
                            {
                                rewound = true;
                                // A summary from before the stream moved to a newer file (a backup, or a write a power cut
                                // lost). The oldest newer file is the stream: one newer still can only be a copy that never
                                // finished, since a copy's source is deleted only after a summary names the copy. Nothing in
                                // it counts as sent.
                                state.generation = generations[later];
                                state.acked = 0;
                                state.ackedCount = 0;
                                session.SummaryDirty = true;
                            }
                            else if (fromBackup && state.acked > _store.StreamSize(key, f, state.generation))
                            {
                                // A backup can point past the end of its file. Nothing in the file counts as sent then,
                                // rather than records written since.
                                rewound = true;
                                state.acked = 0;
                                state.ackedCount = 0;
                            }
                            // A file a compaction was killed in the middle of writing, or the one it was moving away from.
                            foreach (int g in generations)
                                if (g != state.generation) _store.DeleteStream(key, f, g);
                            int stored = _store.CountAfter(key, f, state.generation, state.acked);
                            if (!rewound) lost += Math.Max(0, unsent - stored);
                            int count = state.ackedCount + stored;
                            if (count != state.count) { state.count = count; session.SummaryDirty = true; }
                        }
                        // Deleted below with nothing to send, or kept with what's left. Either way not without a trace.
                        if (lost > 0 && session.Pending == 0)
                            Logcat.Info($"Dropped offline session {summary.sessionId}: the device lost the {lost} records it had written, most likely to a power cut before they reached storage.");
                        else if (lost > 0)
                            Logcat.Info($"Offline session {summary.sessionId} lost {lost} of its records, most likely to a power cut before they reached storage. The rest upload as usual.");
                        long bytes = _store.SummarySize(key);
                        foreach (QueueFile f in Enum.GetValues(typeof(QueueFile)))
                            bytes += _store.StreamSize(key, f, summary.State(f).generation);
                        _sessions.Add(session);
                        _diskBytes += bytes;
                        // Forced to the device, so the backup isn't the only copy again.
                        if (fromBackup) WriteSummaryIfDirty(session, durable: true);
                    }
                    catch (Exception ex)
                    {
                        // A record file couldn't be read this launch. The session waits for a later launch, and the
                        // sessions after it still load.
                        Logcat.Warning($"Couldn't load an offline session this launch: {ex.Message}");
                    }
                }
                _store.DeleteOrphans();
            }
            catch (Exception ex)
            {
                Logcat.Error($"Couldn't read the offline queue: {ex.Message}");
            }
            _sessions.Sort((a, b) => a.Summary.created.CompareTo(b.Summary.created));
            foreach (var s in _sessions) WriteSummaryIfDirty(s);
            DeleteFinished();
            foreach (var s in _sessions.ToList()) DropIfNeverSignedIn(s);
            EnforceRetention();
            EnforceBudget();
        }

        /// <summary>A summary from its JSON, or null when it doesn't parse or names no session. newer: a newer SDK wrote it.</summary>
        private static SessionSummary ParseSummary(string json, out bool newer)
        {
            newer = false;
            if (string.IsNullOrWhiteSpace(json)) return null;
            try
            {
                var version = JObject.Parse(json).Value<int?>("formatVersion") ?? 0;
                if (version > SessionSummary.CurrentFormat) { newer = true; return null; }
                var summary = JsonConvert.DeserializeObject<SessionSummary>(json);
                return string.IsNullOrEmpty(summary?.sessionId) ? null : summary;
            }
            catch (Exception ex)
            {
                Logcat.Debug($"An offline session summary didn't parse: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// A session whose summary couldn't be read this launch (another process holds it, an I/O error). That says nothing
        /// about its contents, so it waits for a later launch instead of being deleted, and its files count toward the disk
        /// budget meanwhile. Once its summary was last written before the retention period, it's deleted unread: a summary
        /// that can never be read would otherwise hold its share of the budget for good.
        /// </summary>
        private void SkipUnreadable(string key, DateTime retentionCutoff)
        {
            try
            {
                if (_store.SummaryWrittenAt(key) is DateTime writtenAt && writtenAt < retentionCutoff)
                {
                    Logcat.Warning("Deleted an offline session whose summary couldn't be read: it's older than the retention period.");
                    _store.DeleteSession(key);
                }
                else _diskBytes += _store.SessionSize(key);
            }
            catch (Exception ex)
            {
                Logcat.Debug($"Couldn't size an offline session whose summary couldn't be read: {ex.Message}");
            }
        }

        /// <summary>Drops sessions older than the retention period (offline RFC D3), as Dropped(Retention).</summary>
        internal void EnforceRetention()
        {
            int days = Math.Max(1, _retentionDays());
            var cutoff = _utcNow().AddDays(-days);
            foreach (var s in _sessions.ToList())
            {
                if (s == _live || s.Summary.created >= cutoff) continue;
                Logcat.Info($"Dropped offline session {s.SessionId}: it's older than {days} days.");
                Drop(s, AbxrObserver.DropReason.Retention);
            }
        }

        // ── IRecordQueue ─────────────────────────────────────────

        public bool Add(string sessionId, QueuedRecord record)
        {
            if (_overBudget)
            {
                if (!_warnedOverBudget)
                {
                    _warnedOverBudget = true;
                    Logcat.Info("The offline queue is at its disk budget (Offline Disk Budget MB). New records are dropped until it uploads.");
                }
                return false;
            }
            string line = ToLine(record);
            if (line.Length > MaxRecordChars)
            {
                if (!_warnedTooLarge)
                {
                    _warnedTooLarge = true;
                    Logcat.Info($"A record of {line.Length / 1024} KB is over the offline queue's {MaxRecordChars / 1024} KB limit per record, so it was dropped.");
                }
                return false;
            }
            var session = LiveFor(sessionId);
            var file = FileOf(record.Kind);
            // Records can't reach disk, so nothing reads them back to send either; hold no more than 3.0's queue did.
            int max = _writeFailing ? _maxBufferedWhileWriteFails() : 0;
            if (max > 0 && session.Buffered(file) >= max) return false;
            session.Buffers[(int)file].Add(line);
            long observerId = record.ObserverId;
            string recordId = record.RecordId;
            if (observerId != 0 && !string.IsNullOrEmpty(recordId)) _observerIds[recordId] = observerId;
            return true;
        }

        public int PendingLive(RecordStream stream)
        {
            if (_live == null) return 0;
            var s = _live.Summary;
            return stream == RecordStream.Storage
                ? s.storage.Pending + _live.Buffered(QueueFile.Storage)
                : s.records.Pending + s.telemetry.Pending + _live.Buffered(QueueFile.Records) + _live.Buffered(QueueFile.Telemetry);
        }

        public RecordChunk PeekLive(RecordStream stream, int max) => _live == null ? null : Peek(_live, stream, max);

        public void Ack(RecordChunk chunk)
        {
            if (!(chunk?.End is ChunkEnd end)) return;
            foreach (var r in chunk.Records)
            {
                string id = r.RecordId;
                if (id != null) _observerIds.Remove(id);
            }
            var session = _sessions.FirstOrDefault(s => s.Summary.fileKey == end.FileKey);
            if (session == null) return; // dropped or cleared while the chunk was out
            foreach (var part in end.Parts)
            {
                var state = session.Summary.State(part.File);
                if (part.Generation != state.generation) continue; // the stream moved to a new file since; those positions are the old file's
                int newlyAcked = part.Positions.Count(e => e > state.acked);
                if (newlyAcked == 0) continue;
                state.acked = Math.Max(state.acked, part.Positions[part.Positions.Count - 1]);
                state.ackedCount = Math.Min(state.count, state.ackedCount + newlyAcked);
                session.SummaryDirty = true;
            }
            if (session == _live) CompactLive();
            WriteSummaryIfDirty(session);
            if (session.IsSealed && session.Pending == 0) Delete(session);
            if (_overBudget && _diskBytes <= _budgetBytes()) { _overBudget = false; _warnedOverBudget = false; }
        }

        public void Flush()
        {
            foreach (var session in _sessions)
            {
                if (session.HasBuffered) FlushSession(session);
                WriteSummaryIfDirty(session);
            }
            SyncIfDue();
            EnforceBudget();
        }

        public void SyncToDevice()
        {
            foreach (var session in _sessions) SyncNow(session);
            _unsyncedSince = _sessions.Any(HasUnsynced) ? _unsyncedSince ?? _utcNow() : (DateTime?)null;
        }

        public List<long> SealLive()
        {
            if (_live == null) return null;
            var session = _live;
            _live = null;
            FlushSession(session);
            // On the device before the sealed summary is, so a power cut after the seal can't empty the session.
            SyncNow(session);
            session.Summary.sealedAt = _utcNow();
            session.SummaryDirty = true;
            WriteSummaryIfDirty(session, durable: true);
            // Nothing left to send: there's nothing to replay either.
            if (session.Pending == 0) Delete(session);
            else DropIfNeverSignedIn(session);
            return null;
        }

        /// <summary>
        /// A session nothing signed in for (auth never started: unpaired with no prompt, or ended or killed first) can't
        /// be signed in again, and neither can one a launcher handed over, which saves no sign-in. One that ended at its
        /// org's PIN, email or text prompt with no user the app named would upload with no learner. So each is dropped now
        /// rather than counted as waiting to upload. True when it was dropped.
        /// </summary>
        private bool DropIfNeverSignedIn(StoredSession session)
        {
            string why = WhyItCantBeReplayed(session.SignIn);
            if (why == null) return false;
            Logcat.Info($"Dropped offline session {session.SessionId}: {why}");
            Drop(session, AbxrObserver.DropReason.IdentityChanged);
            return true;
        }

        public List<long> ClearAll()
        {
            var ids = AbxrObserver.HasSendHandler ? _observerIds.Values.Where(id => id != 0).ToList() : null;
            _observerIds.Clear();
            // The live session can go on recording (ClearQueuedData doesn't end it), so its sign-in stays.
            var liveSignIn = _live?.SignIn;
            foreach (var s in _sessions.ToList()) Delete(s);
            _live = null;
            _overBudget = false;
            _warnedOverBudget = false;
            if (liveSignIn != null) SaveSignIn(liveSignIn);
            return ids;
        }

        public void SaveSignIn(SavedSignIn signIn)
        {
            if (signIn?.payload == null || string.IsNullOrEmpty(signIn.payload.sessionId)) return;
            var session = LiveFor(signIn.payload.sessionId);
            session.Summary.signIn = signIn;
            session.SummaryDirty = true;
            WriteSummaryIfDirty(session);
        }

        public int PendingRecords => _sessions.Sum(s => s.Pending);

        public int PendingSessions => _sessions.Count(s => s.Pending > 0);

        public List<QueuedRecord> PendingLiveForTesting()
        {
            if (_live == null) return new List<QueuedRecord>();
            FlushSession(_live);
            var all = new List<QueuedRecord>();
            foreach (QueueFile f in Enum.GetValues(typeof(QueueFile)))
                foreach (var (line, _) in _store.Read(_live.Summary.fileKey, f, _live.Summary.State(f).generation, _live.Summary.State(f).acked, int.MaxValue))
                    if (TryParseLine(line, out var r)) all.Add(r);
            return all;
        }

        // ── Replay support ───────────────────────────────────────

        /// <summary>Sealed sessions with something left to send, oldest first.</summary>
        internal List<StoredSession> SealedSessions() => _sessions.Where(s => s.IsSealed && s != _live).ToList();

        internal StoredSession LiveSession => _live;

        /// <summary>
        /// The oldest unacknowledged records of a session's stream, up to max. Null when there are none, or when a record
        /// file couldn't be read this time (callers try again on their next send).
        /// </summary>
        internal RecordChunk Peek(StoredSession session, RecordStream stream, int max) => TryPeek(session, stream, max, out var chunk) ? chunk : null;

        /// <summary>Peek, telling a file that couldn't be read (false) apart from nothing left to send (true, with a null chunk).</summary>
        internal bool TryPeek(StoredSession session, RecordStream stream, int max, out RecordChunk result)
        {
            result = null;
            if (max <= 0 || !_sessions.Contains(session)) return true;
            if (session == _live) FlushSession(session);
            var chunk = new RecordChunk { SessionId = session.SessionId, Stream = stream };
            var end = new ChunkEnd { FileKey = session.Summary.fileKey };
            var files = stream == RecordStream.Storage ? new[] { QueueFile.Storage } : new[] { QueueFile.Records, QueueFile.Telemetry };
            foreach (var file in files)
            {
                int room = max - chunk.Records.Count;
                if (room <= 0) break;
                List<(string line, long position)> lines;
                var state = session.Summary.State(file);
                try { lines = _store.Read(session.Summary.fileKey, file, state.generation, state.acked, room); }
                catch (Exception ex)
                {
                    // Another process holds the file, or an I/O error. Thrown from here it would end the transport's send
                    // loop, or EndSession before the session is sealed.
                    if (!_warnedReadFailure[(int)file])
                    {
                        _warnedReadFailure[(int)file] = true;
                        Logcat.Warning($"Couldn't read the offline queue ({ex.Message}). The SDK tries again on its next send.");
                    }
                    return false;
                }
                _warnedReadFailure[(int)file] = false;
                if (lines.Count == 0) continue;
                var part = new ChunkPart { File = file, Generation = state.generation };
                foreach (var (line, position) in lines)
                {
                    part.Positions.Add(position);
                    // An unreadable record (a write the app was killed in the middle of) is skipped, but still acknowledged.
                    if (!TryParseLine(line, out var record)) continue;
                    string id = record.RecordId;
                    if (id != null && _observerIds.TryGetValue(id, out long observerId)) record.ObserverId = observerId;
                    chunk.Records.Add(record);
                }
                end.Parts.Add(part);
            }
            if (end.Parts.Count == 0) return true;
            chunk.End = end;
            result = chunk;
            return true;
        }

        /// <summary>
        /// Whether a sealed session has records it can send now. One that says it has records but has none to read (a
        /// summary written ahead of its data when power was lost, or deleted records) is deleted, so a replay doesn't sign
        /// it in over and over. Records still in memory, or a file that can't be read, keep the session for later. The
        /// live session isn't replayed, so it's never Ready.
        /// </summary>
        internal Sendable CheckSendable(StoredSession session)
        {
            if (!_sessions.Contains(session)) return Sendable.Gone;
            if (session == _live || session.HasBuffered) return Sendable.NotYet;
            foreach (var stream in new[] { RecordStream.Data, RecordStream.Storage })
            {
                if (!TryPeek(session, stream, 1, out var chunk)) return Sendable.NotYet;
                if (chunk != null) return Sendable.Ready;
            }
            Logcat.Info($"Dropped offline session {session.SessionId}: it has no records left to read.");
            Delete(session);
            return Sendable.Gone;
        }

        internal void MarkReplayFailed(StoredSession session)
        {
            session.Summary.failedReplays++;
            session.SummaryDirty = true;
            WriteSummaryIfDirty(session);
        }

        /// <summary>Deletes a session and reports its unsent records dropped.</summary>
        internal void Drop(StoredSession session, AbxrObserver.DropReason reason)
        {
            int pending = session.Pending;
            Delete(session);
            if (session == _live) _live = null;
            if (pending > 0) OnDropped?.Invoke(session.SessionId, pending, reason, null);
        }

        // ── Internals ────────────────────────────────────────────

        private sealed class ChunkPart
        {
            public QueueFile File;
            public int Generation;
            /// <summary>Each record's position, so an acknowledgement that overlaps an earlier one counts each record once.</summary>
            public readonly List<long> Positions = new List<long>();
        }

        private sealed class ChunkEnd
        {
            public string FileKey;
            public readonly List<ChunkPart> Parts = new List<ChunkPart>();
        }

        private static QueueFile FileOf(QueuedKind kind) => kind switch
        {
            QueuedKind.Telemetry => QueueFile.Telemetry,
            QueuedKind.Storage => QueueFile.Storage,
            _ => QueueFile.Records
        };

        /// <summary>The live session for a record or sign-in under this session ID, opening or replacing it as needed.</summary>
        private StoredSession LiveFor(string sessionId)
        {
            if (_live != null)
            {
                if (string.IsNullOrEmpty(sessionId) || _live.SessionId == sessionId) return _live;
                // Records from before anything signed in (the first frames, waiting for the ArborXR client) belong to the
                // session the first sign-in starts, as they did when they waited in memory.
                if (_live.SignIn == null)
                {
                    _live.Summary.sessionId = sessionId;
                    _live.SummaryDirty = true;
                    return _live;
                }
                SealLive();
            }
            _live = new StoredSession
            {
                Summary = new SessionSummary
                {
                    sessionId = string.IsNullOrEmpty(sessionId) ? Guid.NewGuid().ToString() : sessionId,
                    fileKey = Guid.NewGuid().ToString("N"),
                    created = _utcNow()
                },
                SummaryDirty = true
            };
            _sessions.Add(_live);
            return _live;
        }

        private void FlushSession(StoredSession session)
        {
            if (!session.HasBuffered) return;
            var summary = session.Summary;
            try
            {
                var generations = new[] { summary.records.generation, summary.telemetry.generation, summary.storage.generation };
                _store.Append(summary.fileKey, generations, session.Buffers, (f, bytes) =>
                {
                    _diskBytes += bytes;
                    summary.State(f).count += session.Buffered(f);
                    session.Buffers[(int)f].Clear();
                    session.SummaryDirty = true;
                    session.Appends[(int)f]++;
                    _unsyncedSince ??= _utcNow();
                });
                _warnedWriteFailure = false;
                _writeFailing = false;
            }
            catch (Exception ex)
            {
                // Kept in memory; the next tick tries again.
                _writeFailing = true;
                if (!_warnedWriteFailure)
                {
                    _warnedWriteFailure = true;
                    Logcat.Warning($"Couldn't write the offline queue ({ex.Message}). Records stay in memory and the SDK tries again.");
                }
            }
            WriteSummaryIfDirty(session);
        }

        private sealed class SyncTarget
        {
            public StoredSession Session;
            public string Key;
            public QueueFile File;
            public int Generation;
            /// <summary>The stream's appends when the sync started: the ones it covers.</summary>
            public int Appends;
            /// <summary>Set by the worker, read once it's done.</summary>
            public bool Synced;
        }

        private static bool HasUnsynced(StoredSession session) =>
            session.Unsynced(QueueFile.Records) || session.Unsynced(QueueFile.Telemetry) || session.Unsynced(QueueFile.Storage);

        /// <summary>
        /// Once the oldest append not yet on the device is SyncInterval old, a worker forces every stream with such appends
        /// there. One sync runs at a time, and a stream it couldn't force goes in the next one.
        /// </summary>
        private void SyncIfDue()
        {
            if (_syncing != null)
            {
                if (!_syncDone) return;
                FinishSync();
            }
            if (!(_unsyncedSince is DateTime since)) return;
            var now = _utcNow();
            // A clock set back syncs now, rather than waiting out the gap.
            if (now >= since && now - since < SyncInterval) return;
            var targets = new List<SyncTarget>();
            foreach (var s in _sessions)
                foreach (QueueFile f in Enum.GetValues(typeof(QueueFile)))
                    if (s.Unsynced(f))
                        targets.Add(new SyncTarget { Session = s, Key = s.Summary.fileKey, File = f, Generation = s.Summary.State(f).generation, Appends = s.Appends[(int)f] });
            _unsyncedSince = null;
            if (targets.Count == 0) return;
            _syncing = targets;
            _syncDone = false;
            _syncError = null;
            var store = _store;
            _runInBackground(() =>
            {
                foreach (var t in targets)
                {
                    try
                    {
                        store.Sync(t.Key, t.File, t.Generation);
                        t.Synced = true;
                    }
                    catch (Exception ex) { _syncError ??= ex.Message; }
                }
                _syncDone = true;
            });
        }

        /// <summary>Records what the worker forced to the device. A stream it couldn't is left for the next interval.</summary>
        private void FinishSync()
        {
            foreach (var t in _syncing)
                if (t.Synced) t.Session.SyncedAppends[(int)t.File] = Math.Max(t.Session.SyncedAppends[(int)t.File], t.Appends);
            _syncing = null;
            if (_syncError == null)
            {
                _warnedSyncFailure = false;
                return;
            }
            WarnSyncFailure(_syncError);
            _unsyncedSince ??= _utcNow();
        }

        /// <summary>Forces a session's appends not yet on the device there, on this thread.</summary>
        private void SyncNow(StoredSession session)
        {
            foreach (QueueFile f in Enum.GetValues(typeof(QueueFile)))
            {
                if (!session.Unsynced(f)) continue;
                int appends = session.Appends[(int)f];
                try
                {
                    _store.Sync(session.Summary.fileKey, f, session.Summary.State(f).generation);
                    session.SyncedAppends[(int)f] = appends;
                }
                catch (Exception ex) { WarnSyncFailure(ex.Message); }
            }
        }

        private void WarnSyncFailure(string message)
        {
            if (_warnedSyncFailure) return;
            _warnedSyncFailure = true;
            Logcat.Warning($"Couldn't force the offline queue to storage ({message}). A power cut could lose its newest records; the SDK tries again.");
        }

        /// <summary>
        /// Moves a live stream's unsent records to a new file once the backend has answered for CompactAtBytes of it, so a
        /// long online session doesn't grow on disk, even while records keep arriving (steady logging never leaves the
        /// file answered for in full). Only when the unsent part is no bigger than the sent part, so the copy costs no more
        /// than it frees. The new file is forced to the device, then the summary naming it, then the old file is deleted.
        /// Killed before the summary, the old file is still the stream and Load deletes the new one; after it, Load deletes
        /// the old one. Either way nothing is lost, and nothing unsent is taken for sent. A chunk read from the old file
        /// can't acknowledge the new one, since the generation changed: its records go again.
        /// </summary>
        private void CompactLive()
        {
            string key = _live.Summary.fileKey;
            foreach (QueueFile f in Enum.GetValues(typeof(QueueFile)))
            {
                var state = _live.Summary.State(f);
                if (state.acked < CompactAtBytes) continue;
                var before = (state.acked, state.count, state.ackedCount, state.generation);
                if (_store.StreamSize(key, f, before.generation) - before.acked > before.acked) continue;
                int next = before.generation + 1;
                try { _diskBytes += _store.CopyTail(key, f, before.generation, before.acked, next); }
                catch (Exception ex)
                {
                    Logcat.Debug($"Couldn't compact an offline queue stream: {ex.Message}");
                    continue;
                }
                state.generation = next;
                state.acked = 0;
                state.count = before.count - before.ackedCount;
                state.ackedCount = 0;
                _live.SummaryDirty = true;
                if (!WriteSummaryIfDirty(_live, durable: true))
                {
                    // The summary on disk still names the old file, so the stream stays there.
                    (state.acked, state.count, state.ackedCount, state.generation) = before;
                    TryDeleteStream(key, f, next);
                    continue;
                }
                TryDeleteStream(key, f, before.generation);
            }
        }

        /// <summary>Deletes a stream file the summary doesn't name. One that can't be deleted now is deleted by Load.</summary>
        private void TryDeleteStream(string key, QueueFile file, int generation)
        {
            try { _diskBytes -= _store.DeleteStream(key, file, generation); }
            catch (Exception ex) { Logcat.Debug($"Couldn't delete an old offline queue file: {ex.Message}"); }
        }

        /// <summary>
        /// Keeps the queue within its disk budget (offline RFC D3): telemetry goes first, oldest session first, then
        /// whole sessions, oldest first. The live session's records are never deleted; when only they are left over the
        /// budget, new records are refused until uploads make room.
        /// </summary>
        private void EnforceBudget()
        {
            long budget = _budgetBytes();
            if (_diskBytes <= budget) { _overBudget = false; return; }
            foreach (var s in _sessions.Where(s => s != _live).Concat(_live != null ? new[] { _live } : Array.Empty<StoredSession>()).ToList())
            {
                if (_diskBytes <= budget) break;
                var state = s.Summary.telemetry;
                try
                {
                    if (_store.StreamSize(s.Summary.fileKey, QueueFile.Telemetry, state.generation) == 0) continue;
                    int dropped = state.Pending;
                    var before = (state.acked, state.count, state.ackedCount, state.generation);
                    state.Reset();
                    s.SummaryDirty = true;
                    // The live session goes on appending to the new file, so its summary names it before the old one goes,
                    // as in CompactLive. A sealed session gets no new records, so its order doesn't matter.
                    if (s == _live && !WriteSummaryIfDirty(s, durable: true))
                    {
                        (state.acked, state.count, state.ackedCount, state.generation) = before;
                        continue;
                    }
                    _diskBytes -= _store.DeleteStream(s.Summary.fileKey, QueueFile.Telemetry, before.generation);
                    WriteSummaryIfDirty(s);
                    Logcat.Info($"The offline queue is over its disk budget, so it dropped {dropped} telemetry records of session {s.SessionId}.");
                    if (dropped > 0) OnDropped?.Invoke(s.SessionId, dropped, AbxrObserver.DropReason.Retention, null);
                }
                catch (Exception ex) { Logcat.Debug($"Couldn't drop offline telemetry: {ex.Message}"); }
            }
            foreach (var s in _sessions.Where(s => s != _live).ToList())
            {
                if (_diskBytes <= budget) break;
                Logcat.Info($"The offline queue is over its disk budget, so it dropped session {s.SessionId}.");
                Drop(s, AbxrObserver.DropReason.Retention);
            }
            _overBudget = _diskBytes > budget;
        }

        /// <summary>Deletes sealed sessions with nothing left to send.</summary>
        private void DeleteFinished()
        {
            foreach (var s in _sessions.Where(s => s.IsSealed && s.Pending == 0).ToList()) Delete(s);
        }

        private void Delete(StoredSession session)
        {
            _sessions.Remove(session);
            try { _diskBytes -= _store.DeleteSession(session.Summary.fileKey); }
            catch (Exception ex) { Logcat.Debug($"Couldn't delete offline session {session.SessionId}: {ex.Message}"); }
            if (_diskBytes < 0) _diskBytes = 0;
        }

        /// <summary>
        /// Writes the summary when it changed. durable forces it to the device first (sealing, compaction), which costs
        /// milliseconds, so routine writes skip it: Load recounts the records. False when the write failed.
        /// </summary>
        private bool WriteSummaryIfDirty(StoredSession session, bool durable = false)
        {
            if (!session.SummaryDirty || !_sessions.Contains(session)) return true;
            try
            {
                _diskBytes += _store.WriteSummary(session.Summary.fileKey, JsonConvert.SerializeObject(session.Summary), durable);
                session.SummaryDirty = false;
                return true;
            }
            catch (Exception ex)
            {
                if (!_warnedWriteFailure)
                {
                    _warnedWriteFailure = true;
                    Logcat.Warning($"Couldn't write an offline session summary ({ex.Message}). The SDK tries again.");
                }
                return false;
            }
        }

        // ── Record format: {"k":"e|l|t|s","r":<payload>} ─────────

        internal static string ToLine(QueuedRecord record)
        {
            char k = record.Kind switch
            {
                QueuedKind.Event => 'e',
                QueuedKind.Log => 'l',
                QueuedKind.Telemetry => 't',
                _ => 's'
            };
            // Formatting.None overrides an app's JsonConvert.DefaultSettings: an indented record would span several lines,
            // and each would be skipped as unreadable.
            return "{\"k\":\"" + k + "\",\"r\":" + JsonConvert.SerializeObject(record.Payload, Formatting.None) + "}";
        }

        internal static bool TryParseLine(string line, out QueuedRecord record)
        {
            record = null;
            try
            {
                // Strings stay as written. JObject.Parse would turn ISO-8601 text (timestamps, and meta or storage values
                // that look like dates) into dates, and ToObject would write them back as "MM/dd/yyyy HH:mm:ss".
                JObject obj;
                using (var reader = new JsonTextReader(new StringReader(line)) { DateParseHandling = DateParseHandling.None })
                    obj = JObject.Load(reader);
                var r = obj["r"];
                if (r == null || r.Type != JTokenType.Object) return false;
                switch (obj.Value<string>("k"))
                {
                    case "e": record = new QueuedRecord(QueuedKind.Event, r.ToObject<EventPayload>()); break;
                    case "l": record = new QueuedRecord(QueuedKind.Log, r.ToObject<LogPayload>()); break;
                    case "t": record = new QueuedRecord(QueuedKind.Telemetry, r.ToObject<TelemetryPayload>()); break;
                    case "s": record = new QueuedRecord(QueuedKind.Storage, r.ToObject<StoragePayload>()); break;
                    default: return false;
                }
                return true;
            }
            catch (Exception) { return false; }
        }
    }
}
#endif
