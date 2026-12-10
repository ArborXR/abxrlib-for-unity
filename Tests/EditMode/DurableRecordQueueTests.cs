// Copyright (c) 2026 ArborXR. All rights reserved.
// EditMode tests for the on-disk queue (SDK-72, offline RFC): the file format, start-up, acknowledgements, sessions,
// live compaction, retention and the disk budget. Pure C# against a temp folder and an injected clock.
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
public class DurableRecordQueueTests
{
    private string _root;
    private DateTime _now;
    private int _retentionDays;
    private long _budget;
    private List<(string session, int count, AbxrObserver.DropReason reason)> _dropped;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "abxrlib-queue-tests", Guid.NewGuid().ToString("N"));
        _now = new DateTime(2026, 10, 29, 12, 0, 0, DateTimeKind.Utc);
        _retentionDays = 30;
        _budget = 50L * 1024 * 1024;
        _dropped = new List<(string, int, AbxrObserver.DropReason)>();
        AbxrObserver.ResetForTesting();
    }

    [TearDown]
    public void TearDown()
    {
        AbxrObserver.ResetForTesting();
        try { Directory.Delete(_root, true); } catch (DirectoryNotFoundException) { }
    }

    private DurableRecordQueue NewQueue(IQueueStore store = null)
    {
        var q = new DurableRecordQueue(store ?? new FileQueueStore(_root), () => _now, () => _retentionDays, () => _budget);
        q.OnDropped = (s, n, r, _) => _dropped.Add((s, n, r));
        q.Load();
        return q;
    }

    private static QueuedRecord Event(string name) =>
        new QueuedRecord(QueuedKind.Event, new EventPayload { name = name, timestamp = "2026-10-29T12:00:00.000Z", meta = new Dictionary<string, string>(), recordId = Guid.NewGuid().ToString() });

    private static QueuedRecord Telemetry(string name) =>
        new QueuedRecord(QueuedKind.Telemetry, new TelemetryPayload { name = name, timestamp = "2026-10-29T12:00:00.000Z", meta = new Dictionary<string, string>(), recordId = Guid.NewGuid().ToString() });

    private static QueuedRecord Storage(string name) =>
        new QueuedRecord(QueuedKind.Storage, new StoragePayload { name = name, timestamp = "2026-10-29T12:00:00.000Z", data = new List<Dictionary<string, string>>(), recordId = Guid.NewGuid().ToString() });

    private static QueuedRecord BigEvent(string name) =>
        new QueuedRecord(QueuedKind.Event, new EventPayload { name = name, timestamp = "2026-10-29T12:00:00.000Z", meta = new Dictionary<string, string> { ["blob"] = new string('x', 30 * 1024) }, recordId = Guid.NewGuid().ToString() });

    private static SavedSignIn SignIn(string sessionId, string app = "app-1", string org = "org-1") => new SavedSignIn
    {
        payload = new AuthPayload { sessionId = sessionId, deviceId = "device-1" },
        appKey = app,
        orgKey = org,
        instanceKey = ""
    };

    private static string NameOf(QueuedRecord r) => r.Payload switch
    {
        EventPayload e => e.name,
        TelemetryPayload t => t.name,
        StoragePayload s => s.name,
        LogPayload l => l.text,
        _ => null
    };

    /// <summary>Sends a session's data stream chunk by chunk, as replay does, and returns the names in the order sent.</summary>
    private static List<string> DrainData(DurableRecordQueue q, StoredSession session, int chunkSize)
    {
        var sent = new List<string>();
        for (var chunk = q.Peek(session, RecordStream.Data, chunkSize); chunk != null; chunk = q.Peek(session, RecordStream.Data, chunkSize))
        {
            sent.AddRange(chunk.Records.Select(NameOf));
            q.Ack(chunk);
        }
        return sent;
    }

    // ── Line format ──────────────────────────────────────────

    [Test]
    public void Line_RoundTrips_EachKind_WithItsRecordId()
    {
        foreach (var record in new[] { Event("e"), Telemetry("t"), Storage("s"),
                     new QueuedRecord(QueuedKind.Log, new LogPayload { text = "l", logLevel = "info", recordId = "id-l" }) })
        {
            string line = DurableRecordQueue.ToLine(record);
            Assert.IsTrue(DurableRecordQueue.TryParseLine(line, out var back), line);
            Assert.AreEqual(record.Kind, back.Kind);
            Assert.AreEqual(record.RecordId, back.RecordId);
            Assert.AreEqual(NameOf(record), NameOf(back));
            StringAssert.DoesNotContain("ObserverId", line, "The observer id is per run and never written.");
        }
    }

    [Test]
    public void Line_StaysOnOneLine_WhenTheAppIndentsJsonByDefault()
    {
        var restore = IndentJsonByDefault();
        try
        {
            var q = NewQueue();
            q.SaveSignIn(SignIn("s"));
            q.Add("s", Event("a"));
            q.SealLive();
            CollectionAssert.AreEqual(new[] { "a" }, DrainData(q, q.SealedSessions().Single(), 10));
        }
        finally
        {
            restore();
        }
    }

    /// <summary>
    /// Sets JsonConvert.DefaultSettings to indent, as an app might, and returns what puts it back. By reflection, since
    /// this assembly has no Newtonsoft.
    /// </summary>
    private static Action IndentJsonByDefault()
    {
        Type Json(string name) => Type.GetType("Newtonsoft.Json." + name + ", Newtonsoft.Json", true);
        var settingsType = Json("JsonSerializerSettings");
        var settings = Activator.CreateInstance(settingsType);
        settingsType.GetProperty("Formatting").SetValue(settings, Enum.Parse(Json("Formatting"), "Indented"));
        var factory = System.Linq.Expressions.Expression.Lambda(typeof(Func<>).MakeGenericType(settingsType),
            System.Linq.Expressions.Expression.Constant(settings, settingsType)).Compile();
        var property = Json("JsonConvert").GetProperty("DefaultSettings");
        var before = property.GetValue(null);
        property.SetValue(null, factory);
        return () => property.SetValue(null, before);
    }

    [Test]
    public void Line_KeepsDateLikeStringsAsWritten()
    {
        var evt = new QueuedRecord(QueuedKind.Event, new EventPayload
        {
            name = "e", timestamp = "2026-12-03T10:15:30.123Z",
            meta = new Dictionary<string, string> { ["started"] = "2026-12-01T08:00:00Z" }, recordId = "id-e"
        });
        var storage = new QueuedRecord(QueuedKind.Storage, new StoragePayload
        {
            name = "s", timestamp = "2026-12-03T10:15:30.123Z",
            data = new List<Dictionary<string, string>> { new Dictionary<string, string> { ["due"] = "2026-12-10T00:00:00+02:00" } }, recordId = "id-s"
        });

        Assert.IsTrue(DurableRecordQueue.TryParseLine(DurableRecordQueue.ToLine(evt), out var evtBack));
        Assert.IsTrue(DurableRecordQueue.TryParseLine(DurableRecordQueue.ToLine(storage), out var storageBack));

        var e = (EventPayload)evtBack.Payload;
        Assert.AreEqual("2026-12-03T10:15:30.123Z", e.timestamp);
        Assert.AreEqual("2026-12-01T08:00:00Z", e.meta["started"]);
        var s = (StoragePayload)storageBack.Payload;
        Assert.AreEqual("2026-12-03T10:15:30.123Z", s.timestamp);
        Assert.AreEqual("2026-12-10T00:00:00+02:00", s.data[0]["due"]);
    }

    [Test]
    public void ReadLines_SkipsATornLastLine()
    {
        Directory.CreateDirectory(_root);
        string path = Path.Combine(_root, "torn.jsonl");
        string good = DurableRecordQueue.ToLine(Event("kept"));
        File.WriteAllText(path, good + "\n" + good.Substring(0, good.Length / 2), new UTF8Encoding(false));

        var lines = FileQueueStore.ReadLines(path, 0, 10);

        Assert.AreEqual(1, lines.Count, "The half-written line has no newline, so it isn't read.");
        Assert.AreEqual(Encoding.UTF8.GetByteCount(good) + 1, lines[0].end);
    }

    // ── Sessions ─────────────────────────────────────────────

    [Test]
    public void RecordsBeforeTheFirstSignIn_BelongToTheSessionItStarts()
    {
        var q = NewQueue();
        q.Add("provisional", Event("early"));
        q.SaveSignIn(SignIn("signed-in"));
        q.Add("signed-in", Event("later"));

        var chunk = q.PeekLive(RecordStream.Data, 10);

        Assert.AreEqual("signed-in", chunk.SessionId);
        CollectionAssert.AreEqual(new[] { "early", "later" }, chunk.Records.Select(NameOf));
        Assert.AreEqual(1, q.PendingSessions);
    }

    [Test]
    public void ANewSessionId_AfterASignIn_SealsTheLiveSession()
    {
        var q = NewQueue();
        q.SaveSignIn(SignIn("first"));
        q.Add("first", Event("a"));
        q.Add("second", Event("b"));
        q.Flush();

        Assert.AreEqual(new[] { "first" }, q.SealedSessions().Select(s => s.SessionId).ToArray());
        Assert.AreEqual("second", q.LiveSession.SessionId);
    }

    [Test]
    public void Seal_KeepsAPendingSession_AndDeletesAnEmptyOne()
    {
        var q = NewQueue();
        q.SaveSignIn(SignIn("empty"));
        q.SealLive();
        Assert.AreEqual(0, q.SealedSessions().Count, "Nothing to replay.");

        q.SaveSignIn(SignIn("full"));
        q.Add("full", Event("a"));
        q.SealLive();
        Assert.AreEqual(1, q.SealedSessions().Count);
        Assert.AreEqual(1, q.PendingRecords);
    }

    [Test]
    public void ASessionThatNeverSignedIn_IsDroppedWhenSealed_NotLeftWaiting()
    {
        var q = NewQueue();
        q.Add("unpaired", Event("a"));

        q.SealLive();

        Assert.AreEqual(0, q.PendingSessions, "It can never be signed in again, so it isn't counted as waiting to upload.");
        Assert.AreEqual(("unpaired", 1, AbxrObserver.DropReason.IdentityChanged), _dropped.Single());
    }

    [Test]
    public void Load_DropsAKilledSessionThatNeverSignedIn()
    {
        var q = NewQueue();
        q.Add("killed-early", Event("a"));
        q.Flush();

        var reloaded = NewQueue();

        Assert.AreEqual(0, reloaded.PendingSessions);
        Assert.AreEqual(AbxrObserver.DropReason.IdentityChanged, _dropped.Single().reason);
    }

    /// <summary>A sign-in saved while the org's PIN, email or text prompt waited for an answer.</summary>
    private static SavedSignIn AtItsPrompt(string sessionId)
    {
        var signIn = SignIn(sessionId);
        signIn.userAuthPending = true;
        return signIn;
    }

    [Test]
    public void ASessionEndedAtItsSignInPrompt_WithNoUser_IsDroppedWhenSealed()
    {
        var q = NewQueue();
        q.SaveSignIn(AtItsPrompt("at-the-pin"));
        q.Add("at-the-pin", Event("a"));

        q.SealLive();

        Assert.AreEqual(0, q.PendingSessions, "Replayed, it would upload with no learner (offline RFC D7).");
        Assert.AreEqual(("at-the-pin", 1, AbxrObserver.DropReason.IdentityChanged), _dropped.Single());
    }

    [Test]
    public void Load_DropsASessionKilledAtItsSignInPrompt_WithNoUser()
    {
        var q = NewQueue();
        q.SaveSignIn(AtItsPrompt("killed-at-the-pin"));
        q.Add("killed-at-the-pin", Event("a"));
        q.Flush();

        var reloaded = NewQueue();

        Assert.AreEqual(0, reloaded.PendingSessions);
        Assert.AreEqual(AbxrObserver.DropReason.IdentityChanged, _dropped.Single().reason);
    }

    [Test]
    public void Load_DropsASessionKilledAtItsSignInPrompt_WhoseUserDataNamesNobody()
    {
        var q = NewQueue();
        var signIn = AtItsPrompt("cohort-only");
        signIn.userData = new Dictionary<string, string> { ["cohort"] = "D" };
        q.SaveSignIn(signIn);
        q.Add("cohort-only", Event("a"));
        q.Flush();

        var reloaded = NewQueue();

        Assert.AreEqual(0, reloaded.PendingSessions, "lib-backend names no user from a cohort, so it would upload with no learner.");
        Assert.AreEqual(AbxrObserver.DropReason.IdentityChanged, _dropped.Single().reason);
    }

    [TestCase("answered offline", TestName = "Load_KeepsASessionKilledAtItsSignInPrompt_AfterAnOfflineAnswer")]
    [TestCase("named by the app", TestName = "Load_KeepsASessionKilledAtItsSignInPrompt_WhenTheAppNamedTheLearner")]
    [TestCase("signed in online", TestName = "Load_KeepsASessionThatSignedInOnline")]
    [TestCase("signed in", TestName = "Load_KeepsASessionWhoseSignInFinished")]
    [TestCase("answer out", TestName = "Load_KeepsASessionKilledWhileItsPinWasOut_ForTheReplayToCheck")]
    public void Load_KeepsASessionWithAUser(string how)
    {
        var signIn = AtItsPrompt("s");
        switch (how)
        {
            case "answered offline": signIn.loginType = "email"; signIn.loginValue = "sam@example.com"; break;
            case "named by the app": signIn.userData = new Dictionary<string, string> { ["id"] = "learner-9" }; signIn.userNamedByApp = true; break;
            case "signed in online": signIn.signedInOnline = true; break;
            case "signed in": signIn.userAuthPending = false; break;
            case "answer out": signIn.userAuthSubmitted = true; break;
        }
        var q = NewQueue();
        q.SaveSignIn(signIn);
        q.Add("s", Event("a"));
        q.Flush();

        var reloaded = NewQueue();

        Assert.AreEqual(1, reloaded.PendingSessions, "It has a user to upload under.");
        Assert.IsEmpty(_dropped);
    }

    [Test]
    public void Load_SealsASessionTheAppWasKilledIn_AndKeepsItsRecords()
    {
        var q = NewQueue();
        q.SaveSignIn(SignIn("killed"));
        q.Add("killed", Event("a"));
        q.Add("killed", Telemetry("t"));
        q.Flush();

        var reloaded = NewQueue();

        var session = reloaded.SealedSessions().Single();
        Assert.AreEqual("killed", session.SessionId);
        Assert.IsTrue(session.IsSealed);
        Assert.AreEqual(2, reloaded.PendingRecords);
        Assert.AreEqual("device-1", session.SignIn.payload.deviceId);
        CollectionAssert.AreEqual(new[] { "a", "t" }, reloaded.Peek(session, RecordStream.Data, 10).Records.Select(NameOf));
    }

    [Test]
    public void Load_LeavesANewerFormatAlone()
    {
        Directory.CreateDirectory(_root);
        string summary = Path.Combine(_root, "s-future.json");
        string records = Path.Combine(_root, "s-future.records.jsonl");
        File.WriteAllText(summary, "{\"formatVersion\":99,\"sessionId\":\"x\"}");
        File.WriteAllText(records, "{}\n");

        var q = NewQueue();

        Assert.AreEqual(0, q.PendingSessions, "A newer SDK's session isn't counted or sent.");
        Assert.IsTrue(File.Exists(summary) && File.Exists(records), "Nor deleted: a downgrade must not lose it.");
    }

    [Test]
    public void Load_MigratesAnOlderFormat()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "s-old.json"),
            "{\"sessionId\":\"old\",\"created\":\"2026-10-28T12:00:00Z\",\"records\":{\"acked\":0,\"count\":1,\"ackedCount\":0}," +
            "\"signIn\":{\"payload\":{\"sessionId\":\"old\"},\"appKey\":\"app-1\",\"orgKey\":\"org-1\",\"instanceKey\":\"\"}}");
        File.WriteAllText(Path.Combine(_root, "s-old.records.jsonl"), DurableRecordQueue.ToLine(Event("a")) + "\n");

        var q = NewQueue();

        Assert.AreEqual("old", q.SealedSessions().Single().SessionId);
        StringAssert.Contains("\"formatVersion\":1", File.ReadAllText(Path.Combine(_root, "s-old.json")));
    }

    [Test]
    public void Load_DeletesASummaryWriteThatNeverFinished()
    {
        Directory.CreateDirectory(_root);
        string tmp = Path.Combine(_root, "s-killed.json.tmp");
        File.WriteAllText(tmp, "{\"sessionId\":");

        NewQueue();

        Assert.IsFalse(File.Exists(tmp));
    }

    [Test]
    public void WhileWritesFail_RecordsHeldInMemoryAreCapped()
    {
        var q = new DurableRecordQueue(_root, () => _now, () => _retentionDays, () => _budget, maxBufferedWhileWriteFails: () => 3);
        q.Load();
        q.SaveSignIn(SignIn("s"));
        // A full disk: nothing under the root can be written.
        Directory.Delete(_root, true);
        File.WriteAllText(_root, "not a folder");
        try
        {
            Assert.IsTrue(q.Add("s", Event("a")));
            q.Flush();
            Assert.IsTrue(q.Add("s", Event("b")));
            Assert.IsTrue(q.Add("s", Event("c")));

            Assert.IsFalse(q.Add("s", Event("d")), "Over the cap the record is refused (QueueFull) instead of growing memory.");
            Assert.AreEqual(3, q.PendingRecords);
        }
        finally { File.Delete(_root); }
    }

    [Test]
    public void Load_RecoversASummaryKilledMidRename()
    {
        var q = NewQueue();
        q.SaveSignIn(SignIn("s"));
        q.Add("s", Event("a"));
        q.SealLive();
        string summary = Directory.GetFiles(_root, "s-*.json").Single();
        File.Move(summary, summary + ".tmp"); // the old summary deleted, the new one not yet renamed

        var reloaded = NewQueue();

        Assert.AreEqual("s", reloaded.SealedSessions().Single().SessionId);
        Assert.AreEqual(1, reloaded.PendingRecords);
    }

    [Test]
    public void Load_CountsLinesWrittenAfterTheLastSummaryWrite()
    {
        var q = NewQueue();
        q.SaveSignIn(SignIn("s"));
        q.Add("s", Event("a"));
        q.Flush();
        // Killed after an append, before its summary write.
        File.AppendAllText(Directory.GetFiles(_root, "*.records.jsonl").Single(), DurableRecordQueue.ToLine(Event("b")) + "\n");

        var reloaded = NewQueue();
        var session = reloaded.SealedSessions().Single();
        reloaded.Ack(reloaded.Peek(session, RecordStream.Data, 1));

        Assert.AreEqual(1, reloaded.PendingRecords, "b is still waiting once a is acknowledged.");
        CollectionAssert.AreEqual(new[] { "b" }, reloaded.Peek(session, RecordStream.Data, 10).Records.Select(NameOf));
    }

    [Test]
    public void Summary_IsRewrittenInPlace_AsRecordsAreAcknowledged()
    {
        var q = NewQueue();
        q.SaveSignIn(SignIn("s"));
        q.Add("s", Event("a"));
        q.Add("s", Event("b"));
        q.SealLive();
        var session = q.SealedSessions().Single();
        var chunk = q.Peek(session, RecordStream.Data, 1);

        q.Ack(chunk);

        Assert.AreEqual(1, NewQueue().PendingRecords, "The replaced summary carries the new acknowledged offset.");
        Assert.IsEmpty(Directory.GetFiles(_root, "*.tmp"));
    }

    [Test]
    public void Load_ASessionWhoseRecordsCantBeCounted_DoesntStopTheOthers()
    {
        var q = NewQueue();
        foreach (var id in new[] { "a", "b", "c" })
        {
            q.SaveSignIn(SignIn(id));
            q.Add(id, Event(id + "1"));
            _now = _now.AddMinutes(1);
            q.SealLive();
        }
        // The first session the store lists, so a load that stops there would miss the rest.
        string first = new FileQueueStore(_root).ReadSummaries().First().key;
        string firstId = q.SealedSessions().Single(s => s.Summary.fileKey == first).SessionId;

        var next = NewQueue(new FaultyQueueStore(_root) { FailCountFor = first });

        CollectionAssert.AreEquivalent(new[] { "a", "b", "c" }.Where(id => id != firstId), next.SealedSessions().Select(s => s.SessionId));
        Assert.AreEqual(3, NewQueue().SealedSessions().Count, "It loads on a later launch.");
    }

    [Test]
    public void Load_KeepsASessionWhoseSummaryCantBeRead_ForALaterLaunch()
    {
        var q = NewQueue();
        q.SaveSignIn(SignIn("s"));
        q.Add("s", Event("a"));
        q.SealLive();

        // Another process holds the summary at this launch.
        var locked = NewQueue(new FaultyQueueStore(_root) { FailSummaryReads = true });
        Assert.AreEqual(0, locked.PendingSessions);

        var later = NewQueue();
        Assert.AreEqual("s", later.SealedSessions().Single().SessionId);
        Assert.AreEqual(1, later.PendingRecords);
        Assert.IsEmpty(_dropped);
    }

    [Test]
    public void Load_ASessionWhoseSummaryCantBeRead_StillCountsTowardTheBudget()
    {
        var q = NewQueue();
        q.SaveSignIn(SignIn("s"));
        for (int i = 0; i < 20; i++) q.Add("s", Event("e" + i));
        q.SealLive();
        long onDisk = Directory.GetFiles(_root).Sum(f => new FileInfo(f).Length);

        _budget = onDisk + 64; // room for one more small record, not twenty
        var locked = NewQueue(new FaultyQueueStore(_root) { FailSummaryReads = true });
        Assert.AreEqual(onDisk, locked.DiskBytesForTesting);
        locked.SaveSignIn(SignIn("live"));
        int accepted = 0;
        for (int i = 0; i < 20; i++)
        {
            if (locked.Add("live", Event("n" + i))) accepted++;
            locked.Flush();
        }

        Assert.Less(accepted, 20, "The unread session's files fill the budget, so new records are refused.");
        Assert.IsTrue(File.Exists(SummaryFile("s")), "Nothing it can't read is deleted to make room.");
    }

    [Test]
    public void Load_DeletesASessionWhoseSummaryCantBeRead_OnceItsOlderThanTheRetentionPeriod()
    {
        var q = NewQueue();
        q.SaveSignIn(SignIn("s"));
        q.Add("s", Event("a"));
        q.SealLive();
        string summary = SummaryFile();

        File.SetLastWriteTimeUtc(summary, _now.AddDays(-_retentionDays).AddHours(1));
        NewQueue(new FaultyQueueStore(_root) { FailSummaryReads = true });
        Assert.IsTrue(File.Exists(summary), "Still inside the retention period.");

        File.SetLastWriteTimeUtc(summary, _now.AddDays(-_retentionDays).AddHours(-1));
        var locked = NewQueue(new FaultyQueueStore(_root) { FailSummaryReads = true });
        Assert.IsEmpty(Directory.GetFiles(_root), "Its summary, backup and records are deleted unread.");
        Assert.AreEqual(0, locked.DiskBytesForTesting);
    }

    private string SummaryFile() => Directory.GetFiles(_root, "s-*.json").Single();

    private string SummaryFile(string sessionId) =>
        Directory.GetFiles(_root, "s-*.json").Single(f => File.ReadAllText(f).Contains("\"sessionId\":\"" + sessionId + "\""));

    [TestCase("", TestName = "Load_FallsBackToTheBackupSummary_WhenAPowerCutLeftTheSummaryEmpty")]
    [TestCase("{\"sessionId\":", TestName = "Load_FallsBackToTheBackupSummary_WhenTheSummaryIsTorn")]
    [TestCase(null, TestName = "Load_FallsBackToTheBackupSummary_WhenOnlyTheBackupIsLeft")]
    public void Load_FallsBackToTheBackupSummary(string lostSummary)
    {
        var q = NewQueue();
        q.SaveSignIn(SignIn("s"));
        foreach (var n in new[] { "a", "b", "c" }) q.Add("s", Event(n));
        q.SealLive();
        q.Ack(q.Peek(q.SealedSessions().Single(), RecordStream.Data, 1)); // a is sent, and the sealed summary becomes the backup
        string summary = SummaryFile();
        Assert.IsTrue(File.Exists(summary + ".bak"), "The summary it replaced is kept.");
        if (lostSummary == null) File.Delete(summary);
        else File.WriteAllText(summary, lostSummary);

        var reloaded = NewQueue();

        var recovered = reloaded.SealedSessions().Single();
        Assert.AreEqual("s", recovered.SessionId);
        CollectionAssert.AreEqual(new[] { "a", "b", "c" }, DrainData(reloaded, recovered, 10),
            "The backup is from before a was answered for, so a goes again; the backend drops the duplicate.");
        Assert.IsEmpty(_dropped);
        Assert.IsEmpty(Directory.GetFiles(_root), "Once sent, the session goes with its backup.");
    }

    [Test]
    public void Load_ABackupPointingPastTheEndOfItsFile_SendsTheWholeFile()
    {
        var q = NewQueue();
        q.SaveSignIn(SignIn("s"));
        foreach (var n in new[] { "a", "b" }) q.Add("s", Event(n));
        q.SealLive();
        string summary = SummaryFile();
        // A backup counting records a power cut lost (appends aren't forced to the device either): its offset is past the end.
        string stale = System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(summary), "(\"records\":\\{\"acked\":)\\d+", "${1}1000000");
        StringAssert.Contains("1000000", stale);
        File.WriteAllText(summary + ".bak", stale);
        File.WriteAllText(summary, "");

        var reloaded = NewQueue();

        CollectionAssert.AreEqual(new[] { "a", "b" }, DrainData(reloaded, reloaded.SealedSessions().Single(), 10));
    }

    [Test]
    public void Load_DropsASessionWhoseSummaryAndBackupDontParse()
    {
        var q = NewQueue();
        q.SaveSignIn(SignIn("s"));
        q.Add("s", Event("a"));
        q.SealLive();
        string summary = SummaryFile();
        File.WriteAllText(summary, "");
        File.WriteAllText(summary + ".bak", "");

        Assert.AreEqual(0, NewQueue().PendingSessions);
        Assert.IsEmpty(Directory.GetFiles(_root), "Nothing could sign its records in.");
    }

    [Test]
    public void DeleteOrphans_RemovesABackupWithNothingLeftToRecover()
    {
        Directory.CreateDirectory(_root);
        string gone = Path.Combine(_root, "s-gone.json.bak");
        string kept = Path.Combine(_root, "s-kept.json.bak");
        string keptRecords = Path.Combine(_root, "s-kept.records.jsonl");
        File.WriteAllText(gone, "{}");
        File.WriteAllText(kept, "{}");
        File.WriteAllText(keptRecords, DurableRecordQueue.ToLine(Event("a")) + "\n");

        new FileQueueStore(_root).DeleteOrphans();

        Assert.IsFalse(File.Exists(gone), "No summary and no records.");
        Assert.IsTrue(File.Exists(kept), "Its records can still be signed in from it.");
        Assert.IsTrue(File.Exists(keptRecords));
    }

    [Test]
    public void Load_DeletesRecordFilesWithNoSummary()
    {
        Directory.CreateDirectory(_root);
        string orphan = Path.Combine(_root, "s-orphan.records.jsonl");
        File.WriteAllText(orphan, DurableRecordQueue.ToLine(Event("a")) + "\n");

        NewQueue();

        Assert.IsFalse(File.Exists(orphan), "Without a summary nothing could sign these records in.");
    }

    // ── Acknowledgements ─────────────────────────────────────

    [Test]
    public void Ack_AdvancesPastTheChunk_AndTheNextPeekStartsAfterIt()
    {
        var q = NewQueue();
        q.SaveSignIn(SignIn("s"));
        foreach (var n in new[] { "a", "b", "c" }) q.Add("s", Event(n));

        var first = q.PeekLive(RecordStream.Data, 2);
        q.Ack(first);
        var second = q.PeekLive(RecordStream.Data, 2);

        CollectionAssert.AreEqual(new[] { "a", "b" }, first.Records.Select(NameOf));
        CollectionAssert.AreEqual(new[] { "c" }, second.Records.Select(NameOf));
        Assert.AreEqual(1, q.PendingLive(RecordStream.Data));
    }

    [Test]
    public void Ack_PersistsAcrossALaunch()
    {
        var q = NewQueue();
        q.SaveSignIn(SignIn("s"));
        foreach (var n in new[] { "a", "b", "c" }) q.Add("s", Event(n));
        q.Ack(q.PeekLive(RecordStream.Data, 2));

        var reloaded = NewQueue();

        var session = reloaded.SealedSessions().Single();
        CollectionAssert.AreEqual(new[] { "c" }, reloaded.Peek(session, RecordStream.Data, 10).Records.Select(NameOf));
        Assert.AreEqual(1, reloaded.PendingRecords);
    }

    [Test]
    public void Ack_OfOverlappingChunks_CountsEachRecordOnce()
    {
        var q = NewQueue();
        q.SaveSignIn(SignIn("s"));
        foreach (var n in new[] { "a", "b", "c" }) q.Add("s", Event(n));
        var outFirst = q.PeekLive(RecordStream.Data, 2); // a send still out...
        var quitFlush = q.PeekLive(RecordStream.Data, 3); // ...when quit sends from the same place

        q.Ack(quitFlush);
        q.Ack(outFirst);

        Assert.AreEqual(0, q.PendingRecords);
        Assert.IsNull(q.PeekLive(RecordStream.Data, 10));
    }

    [Test]
    public void Ack_OfAChunkReadBeforeTheFileWasEmptied_DoesNotSkipNewRecords()
    {
        var q = NewQueue();
        q.SaveSignIn(SignIn("s"));
        for (int i = 0; i < 20; i++) q.Add("s", Telemetry("old" + i));
        var outBeforeTheBudget = q.PeekLive(RecordStream.Data, 20);

        // The budget empties the live telemetry file while that chunk is out, and new telemetry follows.
        _budget = 1;
        q.Flush();
        _budget = 50L * 1024 * 1024;
        q.Flush(); // back under the budget, so records are taken again
        q.Add("s", Telemetry("new"));
        q.Flush();
        q.Ack(outBeforeTheBudget);

        CollectionAssert.AreEqual(new[] { "new" }, q.PeekLive(RecordStream.Data, 10).Records.Select(NameOf));
    }

    [Test]
    public void ASummaryAheadOfItsData_IsDiscarded()
    {
        var q = NewQueue();
        q.SaveSignIn(SignIn("torn"));
        q.Add("torn", Event("a"));
        q.SealLive();
        var session = q.SealedSessions().Single();
        File.WriteAllText(Directory.GetFiles(_root, "s-*.records.jsonl").Single(), ""); // power lost before the data hit disk

        Assert.AreEqual(Sendable.Gone, q.CheckSendable(session));
        Assert.AreEqual(0, q.PendingSessions);
    }

    [Test]
    public void ARecordFileThatCantBeRead_SendsNothingForNow_AndKeepsTheSession()
    {
        var store = new FaultyQueueStore(_root);
        var q = NewQueue(store);
        q.SaveSignIn(SignIn("s"));
        q.Add("s", Event("a"));
        store.FailReads = true; // another process holds the file

        Assert.IsNull(q.PeekLive(RecordStream.Data, 10), "The live send waits instead of throwing out of the send loop.");
        q.SealLive();
        var session = q.SealedSessions().Single();
        Assert.IsNull(q.Peek(session, RecordStream.Data, 10));
        Assert.AreEqual(Sendable.NotYet, q.CheckSendable(session), "A read error says nothing about what's left to send.");

        store.FailReads = false;
        CollectionAssert.AreEqual(new[] { "a" }, DrainData(q, session, 10));
    }

    [Test]
    public void ASealedSessionWithRecordsStillInMemory_IsntDiscarded()
    {
        var store = new FaultyQueueStore(_root);
        var q = NewQueue(store);
        q.SaveSignIn(SignIn("s"));
        store.FailAppends = true; // a full disk
        q.Add("s", Event("a"));
        q.SealLive();
        var session = q.SealedSessions().Single();

        Assert.AreEqual(Sendable.NotYet, q.CheckSendable(session), "Its records are waiting to be written.");

        store.FailAppends = false;
        q.Flush();
        CollectionAssert.AreEqual(new[] { "a" }, DrainData(q, session, 10));
    }

    [Test]
    public void Ack_OfTheLastRecords_DeletesASealedSession()
    {
        var q = NewQueue();
        q.SaveSignIn(SignIn("s"));
        q.Add("s", Event("a"));
        q.Add("s", Storage("st"));
        q.SealLive();
        var session = q.SealedSessions().Single();

        q.Ack(q.Peek(session, RecordStream.Data, 10));
        Assert.AreEqual(1, q.SealedSessions().Count, "Storage is still waiting.");
        q.Ack(q.Peek(session, RecordStream.Storage, 10));

        Assert.AreEqual(0, q.SealedSessions().Count);
        Assert.IsEmpty(Directory.GetFiles(_root, "s-*"));
    }

    [Test]
    public void Peek_ReadsRecordsBeforeTelemetry_AndStorageSeparately()
    {
        var q = NewQueue();
        q.SaveSignIn(SignIn("s"));
        q.Add("s", Telemetry("t1"));
        q.Add("s", Event("e1"));
        q.Add("s", Storage("s1"));

        CollectionAssert.AreEqual(new[] { "e1", "t1" }, q.PeekLive(RecordStream.Data, 10).Records.Select(NameOf));
        CollectionAssert.AreEqual(new[] { "s1" }, q.PeekLive(RecordStream.Storage, 10).Records.Select(NameOf));
    }

    [Test]
    public void ObserverIds_FollowTheRecords_ThroughTheDisk()
    {
        AbxrObserver.OnRecordsSent += _ => { };
        var q = NewQueue();
        var record = Event("observed");
        record.ObserverId = 42;
        q.Add(null, record);

        var chunk = q.PeekLive(RecordStream.Data, 10);

        Assert.AreEqual(42, chunk.Records.Single().ObserverId);
        CollectionAssert.AreEqual(new[] { 42L }, q.ClearAll());
    }

    [Test]
    public void ClearAll_DeletesEverySession_ButTheLiveOneKeepsItsSignIn()
    {
        var q = NewQueue();
        q.SaveSignIn(SignIn("ended"));
        q.Add("ended", Event("a"));
        q.SealLive();
        q.SaveSignIn(SignIn("live"));
        q.Add("live", Event("b"));

        q.ClearAll();
        q.Add("live", Event("after"));
        q.SealLive();

        var kept = q.SealedSessions().Single();
        Assert.AreEqual("live", kept.SessionId, "ClearQueuedData doesn't end the session; what it records next still uploads.");
        Assert.IsNotNull(kept.SignIn);
        Assert.AreEqual(1, q.PendingRecords);
    }

    // ── Live compaction ──────────────────────────────────────

    /// <summary>
    /// A live session with ten 30 KB events, the first five answered for: the file is past CompactAtBytes, so answering
    /// for the rest compacts it.
    /// </summary>
    private DurableRecordQueue LiveSessionReadyToCompact(FaultyQueueStore store)
    {
        var q = NewQueue(store);
        q.SaveSignIn(SignIn("s"));
        for (int i = 0; i < 10; i++) q.Add("s", BigEvent("e" + i));
        q.Ack(q.PeekLive(RecordStream.Data, 5));
        Assert.Greater(new FileInfo(Directory.GetFiles(_root, "*.records.jsonl").Single()).Length, DurableRecordQueue.CompactAtBytes);
        return q;
    }

    /// <summary>
    /// Steady logging: ten 30 KB events, a chunk of the first nine out, and two more records written while it's out. Once
    /// the backend answers for the chunk, nine events are answered for and what's left is smaller, so the stream compacts.
    /// </summary>
    private DurableRecordQueue LiveSessionUnderSteadyLogging(FaultyQueueStore store, out RecordChunk chunk)
    {
        var q = NewQueue(store);
        q.SaveSignIn(SignIn("s"));
        for (int i = 0; i < 10; i++) q.Add("s", BigEvent("e" + i));
        chunk = q.PeekLive(RecordStream.Data, 9);
        q.Add("s", Event("late-1"));
        q.Add("s", Event("late-2"));
        q.Flush();
        return q;
    }

    private string[] RecordFiles() => Directory.GetFiles(_root, "*.records*.jsonl");

    [Test]
    public void Compaction_EmptiesALargeAnsweredStream_AndLaterRecordsStillSend()
    {
        var q = LiveSessionReadyToCompact(new FaultyQueueStore(_root));

        q.Ack(q.PeekLive(RecordStream.Data, 5));
        Assert.AreEqual(0, new FileInfo(RecordFiles().Single()).Length);
        q.Add("s", Event("after"));
        q.Flush();

        var reloaded = NewQueue();
        CollectionAssert.AreEqual(new[] { "after" }, DrainData(reloaded, reloaded.SealedSessions().Single(), 10));
    }

    [Test]
    public void Compaction_WhoseSummaryWriteFails_KeepsTheFile_SoLaterRecordsSurviveAKill()
    {
        var store = new FaultyQueueStore(_root);
        var q = LiveSessionReadyToCompact(store);
        store.FailSummaryWrites = true;

        q.Ack(q.PeekLive(RecordStream.Data, 5)); // every record answered for: compaction starts here
        q.Add("s", Event("after-1"));
        q.Add("s", Event("after-2"));
        q.Flush();
        // Killed before any summary write gets through.

        var reloaded = NewQueue();
        CollectionAssert.AreEqual(new[] { "e5", "e6", "e7", "e8", "e9", "after-1", "after-2" }, DrainData(reloaded, reloaded.SealedSessions().Single(), 10),
            "The summary on disk is from before e5-e9 were answered for, so they're sent again. Emptying the file first lost after-1 and after-2.");
    }

    [Test]
    public void Compaction_UnderSteadyLogging_KeepsTheUnsentRecords_InASmallFile()
    {
        var q = LiveSessionUnderSteadyLogging(new FaultyQueueStore(_root), out var chunk);

        q.Ack(chunk);

        Assert.Less(new FileInfo(RecordFiles().Single()).Length, DurableRecordQueue.CompactAtBytes);
        Assert.AreEqual(Directory.GetFiles(_root).Sum(f => new FileInfo(f).Length), q.DiskBytesForTesting, "The disk budget counts the new file, not the old one.");
        CollectionAssert.AreEqual(new[] { "e9", "late-1", "late-2" }, q.PendingLiveForTesting().Select(NameOf));
        q.Add("s", Event("after"));
        q.Flush();

        var reloaded = NewQueue();
        CollectionAssert.AreEqual(new[] { "e9", "late-1", "late-2", "after" }, DrainData(reloaded, reloaded.SealedSessions().Single(), 10));
    }

    [Test]
    public void Compaction_AChunkReadFromTheOldFile_CantAcknowledgeTheNewOne()
    {
        var q = LiveSessionUnderSteadyLogging(new FaultyQueueStore(_root), out var nine);
        var ten = q.PeekLive(RecordStream.Data, 10); // e0-e9, out at the same time

        q.Ack(nine); // compacts: e9, late-1 and late-2 move to the start of a new file
        q.Ack(ten);  // its positions are the old file's, past the end of the new one

        CollectionAssert.AreEqual(new[] { "e9", "late-1", "late-2" }, q.PendingLiveForTesting().Select(NameOf),
            "e9 goes again, and late-1 and late-2 aren't taken for sent.");
    }

    [TestCase("copy")]
    [TestCase("afterCopy")]
    [TestCase("deleteOld")]
    public void Compaction_KilledAtAnyPoint_LosesNothing(string killedAt)
    {
        var store = new FaultyQueueStore(_root);
        var q = LiveSessionUnderSteadyLogging(store, out var chunk);
        store.KillAtCopy = killedAt == "copy";
        store.KillAfterCopy = killedAt == "afterCopy";
        store.KillAtDeleteStream = killedAt == "deleteOld";

        q.Ack(chunk);

        var reloaded = NewQueue();
        var expected = killedAt == "deleteOld"
            ? new[] { "e9", "late-1", "late-2" } // the summary names the new file
            : Enumerable.Range(0, 10).Select(i => "e" + i).Concat(new[] { "late-1", "late-2" }).ToArray(); // the old one, nothing answered for
        Assert.AreEqual(1, RecordFiles().Length, "Load deletes the file the summary doesn't name.");
        CollectionAssert.AreEqual(expected, DrainData(reloaded, reloaded.SealedSessions().Single(), 20));
    }

    [Test]
    public void Compaction_WhoseCopyFails_KeepsTheStreamAnsweredFor()
    {
        var store = new FaultyQueueStore(_root);
        var q = LiveSessionReadyToCompact(store);
        store.FailCopies = true;

        q.Ack(q.PeekLive(RecordStream.Data, 5));
        q.Add("s", Event("after-1"));
        q.Add("s", Event("after-2"));
        q.SealLive();

        Assert.AreEqual(2, q.PendingRecords, "e0-e9 are still answered for.");
        Assert.AreEqual(1, RecordFiles().Length);
        CollectionAssert.AreEqual(new[] { "after-1", "after-2" }, DrainData(q, q.SealedSessions().Single(), 10));
        Assert.AreEqual(0, NewQueue().PendingSessions);
    }

    [Test]
    public void Load_ABackupFromBeforeACompaction_SendsTheNewFileWhole()
    {
        var store = new FaultyQueueStore(_root);
        var q = NewQueue(store);
        q.SaveSignIn(SignIn("s"));
        for (int i = 0; i < 10; i++) q.Add("s", BigEvent("e" + i));
        q.Ack(q.PeekLive(RecordStream.Data, 2)); // a summary with an offset into the first file
        var chunk = q.PeekLive(RecordStream.Data, 7);
        q.Add("s", Event("late-1"));
        q.Add("s", Event("late-2"));
        q.Flush();
        q.Ack(chunk); // compacts; the backup still names the first file, 60 KB in

        File.WriteAllText(SummaryFile(), ""); // a power cut empties the summary

        var reloaded = NewQueue();
        CollectionAssert.AreEqual(new[] { "e9", "late-1", "late-2" }, DrainData(reloaded, reloaded.SealedSessions().Single(), 10),
            "The first file is gone, so the backup's offset means nothing in the new one.");
    }

    // ── Retention and budget ─────────────────────────────────

    [Test]
    public void Retention_DropsSessionsOlderThanTheLimit()
    {
        var q = NewQueue();
        q.SaveSignIn(SignIn("old"));
        q.Add("old", Event("a"));
        q.SealLive();

        _now = _now.AddDays(31);
        NewQueue();

        Assert.AreEqual(1, _dropped.Count);
        Assert.AreEqual(("old", 1, AbxrObserver.DropReason.Retention), _dropped[0]);
    }

    [Test]
    public void Budget_DropsTelemetryFirst_ThenTheOldestSession()
    {
        var q = NewQueue();
        foreach (var id in new[] { "oldest", "newer" })
        {
            q.SaveSignIn(SignIn(id));
            for (int i = 0; i < 50; i++) { q.Add(id, Event("e" + i)); q.Add(id, Telemetry("t" + i)); }
            _now = _now.AddMinutes(1);
            q.SealLive();
        }
        long total = Directory.GetFiles(_root).Sum(f => new FileInfo(f).Length);
        long oneTelemetryFile = new FileInfo(Directory.GetFiles(_root, "s-*.telemetry.jsonl").First()).Length;

        // Room for everything except one telemetry file.
        _budget = total - oneTelemetryFile / 2;
        var reloaded = NewQueue();

        Assert.AreEqual(1, _dropped.Count);
        Assert.AreEqual("oldest", _dropped[0].session, "The oldest session's telemetry goes first.");
        Assert.AreEqual(50, _dropped[0].count);
        Assert.AreEqual(2, reloaded.PendingSessions, "Both sessions keep their events.");

        // Room for barely one session: the oldest goes whole.
        _dropped.Clear();
        _budget = total / 3;
        reloaded = NewQueue();
        Assert.IsTrue(_dropped.Any(d => d.session == "oldest" && d.reason == AbxrObserver.DropReason.Retention));
        Assert.AreEqual("newer", reloaded.SealedSessions().Single().SessionId);
    }

    [Test]
    public void Budget_DroppingLiveTelemetry_WritesTheResetSummaryFirst()
    {
        var store = new FaultyQueueStore(_root);
        var q = NewQueue(store);
        q.SaveSignIn(SignIn("s"));
        foreach (var n in new[] { "t1", "t2", "t3" }) q.Add("s", Telemetry(n));
        q.Ack(q.PeekLive(RecordStream.Data, 2)); // t1 and t2 are sent
        store.FailSummaryWrites = true; // a full disk
        _budget = 1;
        q.Flush();

        _budget = 50L * 1024 * 1024;
        q.Flush();
        q.Add("s", Telemetry("t4"));
        q.Flush();

        // The app is killed here. The next launch still sends t4.
        var next = NewQueue();
        CollectionAssert.Contains(next.SealedSessions().SelectMany(s => DrainData(next, s, 10)).ToList(), "t4");
    }

    [Test]
    public void Budget_WithOnlyTheLiveSessionLeft_RefusesNewRecords()
    {
        _budget = 2048;
        var q = NewQueue();
        q.SaveSignIn(SignIn("live"));
        int accepted = 0;
        for (int i = 0; i < 100; i++)
        {
            if (q.Add("live", Event("e" + i))) accepted++;
            q.Flush();
        }

        Assert.Less(accepted, 100, "Over the budget with nothing older to drop, new records are refused.");
        Assert.Greater(accepted, 0);
    }

    // ── Saved sign-in ────────────────────────────────────────

    [Test]
    public void SavedSignIn_HoldsNoCredentials()
    {
        var payload = new AuthPayload
        {
            appToken = "APP-TOKEN", orgToken = "ORG-TOKEN", appInstanceToken = "INSTANCE-TOKEN", authSecret = "SECRET",
            appId = "app", orgId = "org", SSOAccessToken = "SSO-TOKEN", sessionId = "s", deviceId = "d", deviceTitle = "Headset 7",
            authMechanism = new Dictionary<string, string> { ["type"] = "assessmentPin", ["prompt"] = "123456" }
        };

        var saved = SavedSignIn.WithoutCredentials(payload);
        // Every string the saved payload holds, as it's written to disk. (This assembly has no Newtonsoft.)
        var values = typeof(AuthPayload).GetFields().Select(f => f.GetValue(saved)).OfType<string>().ToList();

        foreach (var secret in new[] { "APP-TOKEN", "ORG-TOKEN", "INSTANCE-TOKEN", "SECRET", "SSO-TOKEN" })
            CollectionAssert.DoesNotContain(values, secret);
        Assert.IsNull(saved.authMechanism, "The PIN in the auth mechanism isn't saved.");
        Assert.IsNull(saved.appId);
        Assert.IsNull(saved.orgId);
        Assert.AreEqual("s", saved.sessionId);
        Assert.AreEqual("Headset 7", saved.deviceTitle);
        Assert.AreEqual("APP-TOKEN", payload.appToken, "The live payload is untouched.");
    }

    [Test]
    public void IdentityKeys_ComeFromTheTokensClaims_NotTheTokens()
    {
        string Jwt(string claims) => "eyJhbGciOiJIUzI1NiJ9." + Convert.ToBase64String(Encoding.UTF8.GetBytes(claims)).TrimEnd('=') + ".sig";
        var managed = new AuthPayload { appToken = Jwt("{\"appId\":\"app-9\"}"), orgToken = Jwt("{\"orgId\":\"org-3\"}"), deviceId = "d" };
        var paired = new AuthPayload { appToken = managed.appToken, appInstanceToken = "secret", deviceId = "instance-5" };

        Assert.AreEqual("app-9", SavedSignIn.AppKeyOf(managed));
        Assert.AreEqual("org-3", SavedSignIn.OrgKeyOf(managed));
        Assert.AreEqual("", SavedSignIn.InstanceKeyOf(managed));
        Assert.AreEqual("instance-5", SavedSignIn.InstanceKeyOf(paired));
        Assert.AreEqual("", SavedSignIn.OrgKeyOf(paired));
    }
}

/// <summary>
/// The file store with failures a test switches on: summaries or record files that can't be read, appends, summary
/// writes or compaction copies that fail, or a kill partway through a compaction, after which every later write fails,
/// since nothing more reaches the disk.
/// </summary>
internal sealed class FaultyQueueStore : IQueueStore
{
    private readonly FileQueueStore _files;
    private bool _killed;

    public bool FailSummaryReads;
    public bool FailReads;
    public bool FailAppends;
    /// <summary>The session key whose record files can't be counted.</summary>
    public string FailCountFor;
    public bool FailSummaryWrites;
    public bool FailCopies;
    /// <summary>Killed halfway through writing a compaction's new file.</summary>
    public bool KillAtCopy;
    /// <summary>Killed once a compaction's new file is written, before a summary names it.</summary>
    public bool KillAfterCopy;
    /// <summary>Killed at the next stream delete (once a summary names a compaction's new file, the old one's).</summary>
    public bool KillAtDeleteStream;

    public FaultyQueueStore(string root) => _files = new FileQueueStore(root);

    private void ThrowIfKilled()
    {
        if (_killed) throw new IOException("The app was killed (simulated).");
    }

    public List<(string key, string json)> ReadSummaries() =>
        FailSummaryReads ? _files.ReadSummaries().Select(s => (s.key, (string)null)).ToList() : _files.ReadSummaries();

    public string ReadBackupSummary(string key) => _files.ReadBackupSummary(key);

    public void DeleteOrphans()
    {
        ThrowIfKilled();
        _files.DeleteOrphans();
    }

    public int CountAfter(string key, QueueFile file, int generation, long after) =>
        key == FailCountFor ? throw new IOException("Sharing violation (simulated).") : _files.CountAfter(key, file, generation, after);

    public void Append(string key, int[] generations, IReadOnlyList<string>[] lines, Action<QueueFile, long> committed)
    {
        ThrowIfKilled();
        if (FailAppends) throw new IOException("No space left on device (simulated).");
        _files.Append(key, generations, lines, committed);
    }

    public void Sync(string key, QueueFile file, int generation)
    {
        ThrowIfKilled();
        _files.Sync(key, file, generation);
    }

    public List<(string line, long position)> Read(string key, QueueFile file, int generation, long after, int max) =>
        FailReads ? throw new IOException("Sharing violation (simulated).") : _files.Read(key, file, generation, after, max);

    public List<int> Generations(string key, QueueFile file) => _files.Generations(key, file);

    public long CopyTail(string key, QueueFile file, int fromGeneration, long after, int toGeneration)
    {
        ThrowIfKilled();
        if (FailCopies) throw new IOException("Copy failed (simulated).");
        if (KillAtCopy)
        {
            _killed = true;
            byte[] tail = File.ReadAllBytes(_files.StreamPath(key, file, fromGeneration)).Skip((int)after).ToArray();
            File.WriteAllBytes(_files.StreamPath(key, file, toGeneration), tail.Take(tail.Length / 2).ToArray());
            ThrowIfKilled();
        }
        long copied = _files.CopyTail(key, file, fromGeneration, after, toGeneration);
        _killed |= KillAfterCopy;
        return copied;
    }

    public long WriteSummary(string key, string json, bool durable)
    {
        ThrowIfKilled();
        if (FailSummaryWrites) throw new IOException("Disk full (simulated).");
        return _files.WriteSummary(key, json, durable);
    }

    public long DeleteStream(string key, QueueFile file, int generation)
    {
        _killed |= KillAtDeleteStream;
        ThrowIfKilled();
        return _files.DeleteStream(key, file, generation);
    }

    public long DeleteSession(string key)
    {
        ThrowIfKilled();
        return _files.DeleteSession(key);
    }

    public long StreamSize(string key, QueueFile file, int generation) => _files.StreamSize(key, file, generation);

    public long SummarySize(string key) => _files.SummarySize(key);

    public long SessionSize(string key) => _files.SessionSize(key);

    public DateTime? SummaryWrittenAt(string key) => _files.SummaryWrittenAt(key);
}
