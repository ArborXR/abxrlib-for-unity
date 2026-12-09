// Copyright (c) 2026 ArborXR. All rights reserved.
// EditMode tests for the durable queue across a power cut (SDK-72, offline e2e pass P): appends forced to the device at
// the seal, on pause and every SyncInterval, and a relaunch that says what a cut took instead of dropping it silently.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using AbxrLib.Runtime.Services.Transport;
using AbxrLib.Runtime.Services.Transport.Offline;
using AbxrLib.Runtime.Types;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

[TestFixture]
public class PowerCutTests
{
    private string _root;
    private DateTime _now;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "abxrlib-power-cut-tests", Guid.NewGuid().ToString("N"));
        _now = new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);
        AbxrObserver.ResetForTesting();
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_root, true); } catch (DirectoryNotFoundException) { }
    }

    private DurableRecordQueue NewQueue(IQueueStore store = null)
    {
        var q = new DurableRecordQueue(store ?? new FileQueueStore(_root), () => _now, () => 30, () => 50L * 1024 * 1024);
        q.Load();
        return q;
    }

    private static QueuedRecord Event(string name) =>
        new QueuedRecord(QueuedKind.Event, new EventPayload { name = name, timestamp = "2026-12-09T12:00:00.000Z", meta = new Dictionary<string, string>(), recordId = Guid.NewGuid().ToString() });

    private static QueuedRecord Telemetry(string name) =>
        new QueuedRecord(QueuedKind.Telemetry, new TelemetryPayload { name = name, timestamp = "2026-12-09T12:00:00.000Z", meta = new Dictionary<string, string>(), recordId = Guid.NewGuid().ToString() });

    private static QueuedRecord Storage(string name) =>
        new QueuedRecord(QueuedKind.Storage, new StoragePayload { name = name, timestamp = "2026-12-09T12:00:00.000Z", data = new List<Dictionary<string, string>>(), recordId = Guid.NewGuid().ToString() });

    private static SavedSignIn SignIn(string sessionId) => new SavedSignIn
    {
        payload = new AuthPayload { sessionId = sessionId, deviceId = "device-1" },
        appKey = "app-1",
        orgKey = "org-1",
        instanceKey = ""
    };

    private static string NameOf(QueuedRecord r) => r.Payload switch
    {
        EventPayload e => e.name,
        TelemetryPayload t => t.name,
        StoragePayload s => s.name,
        _ => null
    };

    private static List<string> Pending(DurableRecordQueue q, StoredSession session) =>
        new[] { RecordStream.Data, RecordStream.Storage }.SelectMany(s => q.Peek(session, s, 100)?.Records ?? new List<QueuedRecord>()).Select(NameOf).ToList();

    /// <summary>Waits for a worker thread, giving up after a few seconds (the assertions after it then fail).</summary>
    private static void WaitUntil(Func<bool> done)
    {
        var watch = Stopwatch.StartNew();
        while (!done() && watch.ElapsedMilliseconds < 3000) Thread.Sleep(5);
    }

    [Test]
    public void APowerCut_RightAfterTheSeal_KeepsTheSession()
    {
        var store = new PowerCutStore(_root);
        var q = NewQueue(store);
        q.SaveSignIn(SignIn("s"));
        q.Add("s", Event("e"));
        q.Add("s", Telemetry("t"));
        q.Add("s", Storage("k"));
        q.SealLive();

        store.CutPower();

        var relaunched = NewQueue();
        CollectionAssert.AreEquivalent(new[] { "e", "t", "k" }, Pending(relaunched, relaunched.SealedSessions().Single()));
    }

    [Test]
    public void APowerCut_KeepsWhatThePeriodicSyncForced()
    {
        var store = new PowerCutStore(_root);
        var q = NewQueue(store);
        q.SaveSignIn(SignIn("s"));
        q.Add("s", Event("a"));
        q.Add("s", Telemetry("t"));
        q.Flush();
        _now = _now.AddMinutes(1);
        q.Flush(); // the sync is due: a worker forces both files to the device
        WaitUntil(() => store.Syncs >= 2);
        q.Add("s", Event("b"));
        q.Flush(); // b's sync isn't due yet

        store.CutPower();

        LogAssert.Expect(LogType.Warning, new Regex("Offline session s lost 1 of its records"));
        var relaunched = NewQueue();
        CollectionAssert.AreEqual(new[] { "a", "t" }, Pending(relaunched, relaunched.SealedSessions().Single()));
    }

    [Test]
    public void APowerCut_BeforeAnySync_DropsTheSession_WithAWarning()
    {
        var store = new PowerCutStore(_root);
        var q = NewQueue(store);
        q.SaveSignIn(SignIn("s"));
        q.Add("s", Event("a"));
        q.Add("s", Telemetry("t"));
        q.Flush();

        store.CutPower();

        LogAssert.Expect(LogType.Warning, new Regex("Dropped offline session s: the device lost the 2 records it had written"));
        var relaunched = NewQueue();
        Assert.AreEqual(0, relaunched.PendingSessions);
    }

    [Test]
    public void ThePeriodicSync_WaitsForTheInterval_AndForcesOnlyTheStreamsAppendedTo()
    {
        var store = new PowerCutStore(_root);
        var q = NewQueue(store);
        q.SaveSignIn(SignIn("s"));
        q.Add("s", Event("a"));
        q.Flush();

        _now += DurableRecordQueue.SyncInterval - TimeSpan.FromSeconds(1);
        q.Flush();
        Thread.Sleep(100);
        Assert.AreEqual(0, store.Syncs, "Not on every tick.");

        _now += TimeSpan.FromSeconds(1);
        q.Flush();
        WaitUntil(() => store.Syncs > 0);
        Thread.Sleep(50);
        Assert.AreEqual(1, store.Syncs, "Only the events file had appends.");
    }

    [Test]
    public void SyncToDevice_ForcesWhatsWritten_WithoutWaitingForTheInterval()
    {
        var store = new PowerCutStore(_root);
        var q = NewQueue(store);
        q.SaveSignIn(SignIn("s"));
        q.Add("s", Event("a"));
        q.Flush();

        q.SyncToDevice(); // the app is pausing
        store.CutPower();

        var relaunched = NewQueue();
        CollectionAssert.AreEqual(new[] { "a" }, Pending(relaunched, relaunched.SealedSessions().Single()));
    }

    [Test]
    public void ASyncThatFails_IsTriedAgainAtTheNextInterval()
    {
        var store = new PowerCutStore(_root) { FailSyncs = true };
        var q = new DurableRecordQueue(store, () => _now, () => 30, () => 50L * 1024 * 1024, runInBackground: work => work());
        q.Load();
        q.SaveSignIn(SignIn("s"));
        q.Add("s", Event("a"));
        q.Flush();
        _now = _now.AddMinutes(1);
        q.Flush(); // fails
        LogAssert.Expect(LogType.Warning, new Regex("Couldn't force the offline queue to storage"));
        q.Flush(); // takes in the failure

        store.FailSyncs = false;
        q.Flush();
        Assert.AreEqual(0, store.Syncs, "Not before the next interval.");
        _now = _now.AddMinutes(1);
        q.Flush();
        Assert.AreEqual(1, store.Syncs);

        store.CutPower();
        var relaunched = NewQueue();
        CollectionAssert.AreEqual(new[] { "a" }, Pending(relaunched, relaunched.SealedSessions().Single()));
    }

    [Test]
    public void FileStore_Sync_SkipsAFileThatsGone()
    {
        var store = new FileQueueStore(_root);
        Assert.DoesNotThrow(() => store.Sync("gone", QueueFile.Records, 0), "No folder yet.");
        Directory.CreateDirectory(_root);
        Assert.DoesNotThrow(() => store.Sync("gone", QueueFile.Records, 0), "No file: a worker's sync can race a delete.");
    }
}

/// <summary>
/// The file store with a power cut a test can make. Each record file keeps only what was forced to the device (a sync, or a
/// compaction's copy); the rest is lost, as pass P saw on the emulator. Summaries keep what they hold, as they did there.
/// Syncs may come from a worker thread.
/// </summary>
internal sealed class PowerCutStore : IQueueStore
{
    private readonly FileQueueStore _files;
    /// <summary>Bytes of each record file forced to the device, by path.</summary>
    private readonly Dictionary<string, long> _onDevice = new Dictionary<string, long>();
    private int _syncs;

    public volatile bool FailSyncs;

    public PowerCutStore(string root) => _files = new FileQueueStore(root);

    /// <summary>Syncs that forced a file to the device.</summary>
    public int Syncs => Volatile.Read(ref _syncs);

    public void CutPower()
    {
        if (!Directory.Exists(_files.Root)) return;
        foreach (var path in Directory.GetFiles(_files.Root, "s-*.jsonl"))
        {
            long kept;
            lock (_onDevice) _onDevice.TryGetValue(path, out kept);
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Write))
                if (fs.Length > kept) fs.SetLength(kept);
        }
    }

    private void OnDevice(string path)
    {
        long length = File.Exists(path) ? new FileInfo(path).Length : 0;
        lock (_onDevice) _onDevice[path] = length;
    }

    public void Sync(string key, QueueFile file, int generation)
    {
        if (FailSyncs) throw new IOException("I/O error (simulated).");
        string path = _files.StreamPath(key, file, generation);
        if (!File.Exists(path)) return;
        OnDevice(path);
        _files.Sync(key, file, generation);
        Interlocked.Increment(ref _syncs);
    }

    public long CopyTail(string key, QueueFile file, int fromGeneration, long after, int toGeneration)
    {
        long copied = _files.CopyTail(key, file, fromGeneration, after, toGeneration);
        OnDevice(_files.StreamPath(key, file, toGeneration));
        return copied;
    }

    public List<(string key, string json)> ReadSummaries() => _files.ReadSummaries();
    public string ReadBackupSummary(string key) => _files.ReadBackupSummary(key);
    public void DeleteOrphans() => _files.DeleteOrphans();
    public int CountAfter(string key, QueueFile file, int generation, long after) => _files.CountAfter(key, file, generation, after);
    public void Append(string key, int[] generations, IReadOnlyList<string>[] lines, Action<QueueFile, long> committed) => _files.Append(key, generations, lines, committed);
    public List<(string line, long position)> Read(string key, QueueFile file, int generation, long after, int max) => _files.Read(key, file, generation, after, max);
    public List<int> Generations(string key, QueueFile file) => _files.Generations(key, file);
    public long WriteSummary(string key, string json, bool durable) => _files.WriteSummary(key, json, durable);
    public long DeleteStream(string key, QueueFile file, int generation) => _files.DeleteStream(key, file, generation);
    public long DeleteSession(string key) => _files.DeleteSession(key);
    public long StreamSize(string key, QueueFile file, int generation) => _files.StreamSize(key, file, generation);
    public long SummarySize(string key) => _files.SummarySize(key);
    public long SessionSize(string key) => _files.SessionSize(key);
    public DateTime? SummaryWrittenAt(string key) => _files.SummaryWrittenAt(key);
}
