// Copyright (c) 2026 ArborXR. All rights reserved.
// EditMode tests for the durable queue over its file store (SDK-72, offline RFC D13), the store on every platform with
// a disk: relaunches, paging a large backlog, kills mid-write, the byte cap on a read and the record size cap.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AbxrLib.Runtime.Services.Transport;
using AbxrLib.Runtime.Services.Transport.Offline;
using AbxrLib.Runtime.Types;
using NUnit.Framework;

[TestFixture]
public class FileQueueStoreTests
{
    private string _root;
    private DateTime _now;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "abxrlib-store-tests", Guid.NewGuid().ToString("N"));
        _now = new DateTime(2026, 11, 5, 12, 0, 0, DateTimeKind.Utc);
        AbxrObserver.ResetForTesting();
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_root, true); } catch (DirectoryNotFoundException) { }
    }

    /// <summary>A fresh queue over the same folder, as a relaunch would find it.</summary>
    private DurableRecordQueue NewQueue()
    {
        var q = new DurableRecordQueue(new FileQueueStore(_root), () => _now, () => 30, () => 500L * 1024 * 1024);
        q.Load();
        return q;
    }

    private static QueuedRecord Event(string name) =>
        new QueuedRecord(QueuedKind.Event, new EventPayload { name = name, timestamp = "2026-11-05T12:00:00.000Z", meta = new Dictionary<string, string>(), recordId = Guid.NewGuid().ToString() });

    private static QueuedRecord Telemetry(string name) =>
        new QueuedRecord(QueuedKind.Telemetry, new TelemetryPayload { name = name, timestamp = "2026-11-05T12:00:00.000Z", meta = new Dictionary<string, string>(), recordId = Guid.NewGuid().ToString() });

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
        _ => null
    };

    /// <summary>Sends a session's data stream chunk by chunk, as replay does, and returns the names in the order sent.</summary>
    private static List<string> DrainData(DurableRecordQueue q, StoredSession session, int chunkSize, int maxChunks = int.MaxValue)
    {
        var sent = new List<string>();
        for (int i = 0; i < maxChunks; i++)
        {
            var chunk = q.Peek(session, RecordStream.Data, chunkSize);
            if (chunk == null) break;
            sent.AddRange(chunk.Records.Select(NameOf));
            q.Ack(chunk);
        }
        return sent;
    }

    [Test]
    public void ASessionSurvivesARelaunch_WithItsRecordsInOrder()
    {
        var q = NewQueue();
        q.SaveSignIn(SignIn("s"));
        foreach (var n in new[] { "a", "b", "c" }) q.Add("s", Event(n));
        q.Flush();

        var reloaded = NewQueue();
        var session = reloaded.SealedSessions().Single();

        Assert.AreEqual("s", session.SessionId);
        Assert.AreEqual(3, reloaded.PendingRecords);
        CollectionAssert.AreEqual(new[] { "a", "b", "c" }, DrainData(reloaded, session, 10));
        Assert.AreEqual(0, reloaded.PendingSessions, "Every record acknowledged: the session is deleted.");
        Assert.AreEqual(0, NewQueue().PendingSessions, "And it stays deleted.");
    }

    [Test]
    public void PagingALargeBacklog_SendsEveryRecordOnce_InOrder_AcrossARelaunch()
    {
        var q = NewQueue();
        q.SaveSignIn(SignIn("big"));
        var events = Enumerable.Range(0, 3000).Select(i => "e" + i).ToList();
        var telemetry = Enumerable.Range(0, 500).Select(i => "t" + i).ToList();
        // Written over many ticks, as a long offline session would be.
        for (int i = 0; i < events.Count; i++)
        {
            q.Add("big", Event(events[i]));
            if (i < telemetry.Count) q.Add("big", Telemetry(telemetry[i]));
            if (i % 50 == 0) q.Flush();
        }
        q.SealLive();

        // Half of it uploads, then the app is closed and opened again.
        var first = DrainData(q, q.SealedSessions().Single(), 32, maxChunks: 50);
        var reloaded = NewQueue();
        var rest = DrainData(reloaded, reloaded.SealedSessions().Single(), 32);

        var sent = first.Concat(rest).ToList();
        Assert.AreEqual(events.Count + telemetry.Count, sent.Count, "Nothing lost, nothing sent twice.");
        CollectionAssert.AreEqual(events, sent.Where(n => n.StartsWith("e")).ToList());
        CollectionAssert.AreEqual(telemetry, sent.Where(n => n.StartsWith("t")).ToList());
        Assert.AreEqual(0, reloaded.PendingRecords);
        Assert.AreEqual(0, reloaded.PendingSessions);
    }

    [Test]
    public void AKill_KeepsWhatWasWritten_AndSealsTheSession()
    {
        var q = NewQueue();
        q.SaveSignIn(SignIn("killed"));
        q.Add("killed", Event("written"));
        q.Flush();
        q.Add("killed", Event("still in memory"));
        // The app is killed here: nothing flushes or seals.

        var reloaded = NewQueue();
        var session = reloaded.SealedSessions().Single();

        Assert.IsTrue(session.IsSealed);
        CollectionAssert.AreEqual(new[] { "written" }, DrainData(reloaded, session, 10));
    }

    [Test]
    public void AKillMidLine_LosesOnlyThatLine()
    {
        var q = NewQueue();
        q.SaveSignIn(SignIn("torn"));
        q.Add("torn", Event("a"));
        q.Add("torn", Event("b"));
        q.Flush();
        // Killed while appending: half a line, no newline.
        string line = DurableRecordQueue.ToLine(Event("c"));
        File.AppendAllText(Directory.GetFiles(_root, "*.records.jsonl").Single(), line.Substring(0, line.Length / 2));

        var reloaded = NewQueue();

        Assert.AreEqual(2, reloaded.PendingRecords);
        CollectionAssert.AreEqual(new[] { "a", "b" }, DrainData(reloaded, reloaded.SealedSessions().Single(), 10));
    }

    [Test]
    public void ReadLines_StopsAtTheByteCap_ButAlwaysReturnsOneLine()
    {
        Directory.CreateDirectory(_root);
        string path = Path.Combine(_root, "capped.jsonl");
        string line = new string('x', 99); // 100 bytes with its newline
        File.WriteAllText(path, string.Concat(Enumerable.Repeat(line + "\n", 5)), new UTF8Encoding(false));

        var capped = FileQueueStore.ReadLines(path, 0, 10, maxBytes: 250);
        Assert.AreEqual(2, capped.Count, "A third line would take the read past 250 bytes.");
        Assert.AreEqual(200, capped[1].end);
        Assert.AreEqual(2, FileQueueStore.ReadLines(path, 0, 10, maxBytes: 200).Count, "Lines that fill the cap exactly fit.");

        var next = FileQueueStore.ReadLines(path, capped[1].end, 10, maxBytes: 250);
        CollectionAssert.AreEqual(new long[] { 300, 400 }, next.Select(l => l.end), "The next read starts where the capped one stopped.");

        var oversized = FileQueueStore.ReadLines(path, 0, 10, maxBytes: 50);
        Assert.AreEqual(1, oversized.Count, "A line over the cap is still read on its own, so the queue never stalls.");
        Assert.AreEqual(100, oversized[0].end);
    }

    [Test]
    public void ALargeChunkSize_IsCappedByBytes_AndStillSendsEveryRecordInOrder()
    {
        var q = NewQueue();
        q.SaveSignIn(SignIn("s"));
        var names = Enumerable.Range(0, 12).Select(i => "e" + i).ToList();
        foreach (var n in names)
            q.Add("s", new QueuedRecord(QueuedKind.Event, new EventPayload
            {
                name = n,
                meta = new Dictionary<string, string> { ["blob"] = new string('x', 200 * 1024) },
                recordId = Guid.NewGuid().ToString()
            }));
        q.SealLive();
        var session = q.SealedSessions().Single();

        var chunk = q.Peek(session, RecordStream.Data, 500);

        Assert.AreEqual(5, chunk.Records.Count, "Five 200 KB records fit in the 1 MB read; a sixth would not.");
        CollectionAssert.AreEqual(names, DrainData(q, session, 500));
        Assert.AreEqual(0, q.PendingSessions);
    }

    [Test]
    public void ARecordOverTheSizeCap_IsRefused()
    {
        var q = NewQueue();
        q.SaveSignIn(SignIn("s"));
        var big = new QueuedRecord(QueuedKind.Event, new EventPayload
        {
            name = "big",
            meta = new Dictionary<string, string> { ["blob"] = new string('x', DurableRecordQueue.MaxRecordChars) },
            recordId = Guid.NewGuid().ToString()
        });

        Assert.IsFalse(q.Add("s", big));
        Assert.IsTrue(q.Add("s", Event("small")));
        Assert.AreEqual(1, q.PendingRecords);
    }

    [Test]
    public void DeleteSession_RemovesASummaryTempFile_SoARelaunchDoesNotBringTheSessionBack()
    {
        var store = new FileQueueStore(_root);
        store.WriteSummary("abc", "{\"sessionId\":\"s\"}", durable: false);
        // What a summary write leaves when its rename fails after the summary was moved aside.
        File.WriteAllText(Path.Combine(_root, "s-abc.json.tmp"), "{\"sessionId\":\"s\"}");

        store.DeleteSession("abc");

        Assert.IsEmpty(new FileQueueStore(_root).ReadSummaries(), "Load promotes a temp file with no summary, so the delete takes it too.");
    }
}
