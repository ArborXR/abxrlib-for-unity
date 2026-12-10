// Copyright (c) 2026 ArborXR. All rights reserved.
// EditMode tests for SessionReplayer (SDK-72, offline RFC D1, D5, D6): which sessions are signed in again, in what
// order, with what, and what each backend answer does. A fake host stands in for the transport.
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AbxrLib.Runtime.Services.Transport;
using AbxrLib.Runtime.Services.Transport.Offline;
using AbxrLib.Runtime.Types;
using NUnit.Framework;

[TestFixture]
public class SessionReplayerTests
{
    private string _root;
    private FaultyQueueStore _store;
    private DurableRecordQueue _queue;
    private FakeHost _host;
    private SessionReplayer _replayer;
    private DateTime _now;
    private List<(string session, AbxrObserver.DropReason reason)> _dropped;

    private static string Jwt(string claims) =>
        "eyJhbGciOiJIUzI1NiJ9." + Convert.ToBase64String(Encoding.UTF8.GetBytes(claims)).TrimEnd('=') + ".sig";

    private static readonly string AppToken = Jwt("{\"appId\":\"app-1\"}");
    private static readonly string OrgToken = Jwt("{\"orgId\":\"org-1\"}");

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "abxrlib-replay-tests", Guid.NewGuid().ToString("N"));
        _now = new DateTime(2026, 10, 29, 12, 0, 0, DateTimeKind.Utc);
        _dropped = new List<(string, AbxrObserver.DropReason)>();
        _store = new FaultyQueueStore(_root);
        _queue = new DurableRecordQueue(_store, () => _now, () => 30, () => 50L * 1024 * 1024);
        _queue.OnDropped = (s, n, r, _) => _dropped.Add((s, r));
        _queue.Load();
        _host = new FakeHost(_queue);
        _replayer = new SessionReplayer(_queue, _host);
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_root, true); } catch (DirectoryNotFoundException) { }
    }

    /// <summary>Records a sealed session, as an earlier launch would have.</summary>
    private void Sealed(string sessionId, bool signedInOnline = true, string loginType = null, string loginValue = null,
        string appKey = "app-1", string orgKey = "org-1", Dictionary<string, string> userData = null, params string[] events)
    {
        _queue.SaveSignIn(new SavedSignIn
        {
            payload = new AuthPayload { sessionId = sessionId, deviceId = "device-1", deviceTitle = "Headset " + sessionId, buildType = "production" },
            signedInOnline = signedInOnline,
            loginType = loginType,
            loginValue = loginValue,
            userData = userData,
            appKey = appKey,
            orgKey = orgKey,
            instanceKey = ""
        });
        foreach (var e in events.Length > 0 ? events : new[] { sessionId + "-event" })
            _queue.Add(sessionId, new QueuedRecord(QueuedKind.Event, new EventPayload { name = e, meta = new Dictionary<string, string>(), recordId = Guid.NewGuid().ToString() }));
        _now = _now.AddMinutes(1);
        _queue.SealLive();
    }

    private void Run() => Drive(_replayer.Run());

    /// <summary>Steps a coroutine and the ones it yields to the end, as Unity would without waiting.</summary>
    private static void Drive(IEnumerator routine)
    {
        var stack = new Stack<IEnumerator>();
        stack.Push(routine);
        for (int guard = 0; stack.Count > 0; guard++)
        {
            Assert.Less(guard, 100000, "The replay never finished.");
            var top = stack.Peek();
            if (!top.MoveNext()) { stack.Pop(); continue; }
            if (top.Current is IEnumerator inner) stack.Push(inner);
        }
    }

    private static AuthTransportResult Token(string token, string userId = null, string userDataJson = null) =>
        new AuthTransportResult(true, "{\"token\":\"" + token + "\",\"secret\":\"secret-" + token + "\",\"appId\":\"a\""
            + (userId != null ? ",\"userId\":\"" + userId + "\"" : "")
            + (userDataJson != null ? ",\"userData\":" + userDataJson : "") + "}", false, 200);

    /// <summary>Records a sealed session with storage writes only, from a launch that never signed in online.</summary>
    private void SealedWithStorage(string sessionId, string email, params QueuedRecord[] storage)
    {
        _queue.SaveSignIn(new SavedSignIn
        {
            payload = new AuthPayload { sessionId = sessionId, deviceId = "device-1", buildType = "production" },
            signedInOnline = false,
            loginType = email != null ? "email" : null,
            loginValue = email,
            appKey = "app-1",
            orgKey = "org-1",
            instanceKey = ""
        });
        foreach (var record in storage) _queue.Add(sessionId, record);
        _now = _now.AddMinutes(1);
        _queue.SealLive();
    }

    private static QueuedRecord Storage(string name, string scope) =>
        new QueuedRecord(QueuedKind.Storage, new StoragePayload
        {
            timestamp = "2026-10-29T12:00:00.000Z",
            keepPolicy = "keepLatest",
            name = name,
            scope = scope,
            data = new List<Dictionary<string, string>> { new Dictionary<string, string> { ["level"] = "3" } },
            recordId = Guid.NewGuid().ToString()
        });

    private static string NameOf(QueuedRecord record) => ((StoragePayload)record.Payload).name;

    private static AuthTransportResult Status(long status, string body = "{\"detail\":\"no\"}", int retryAfter = 0) =>
        new AuthTransportResult(false, body, status == 401 || status == 403, status, false, retryAfter);

    /// <summary>A sealed session whose PIN went out before it ended. A PIN is never saved, so there's no answer to send again.</summary>
    private void SealedWithAPinOut(string sessionId)
    {
        _queue.SaveSignIn(new SavedSignIn
        {
            payload = new AuthPayload { sessionId = sessionId, deviceId = "device-1", buildType = "production" },
            userAuthPending = true,
            userAuthSubmitted = true,
            appKey = "app-1",
            orgKey = "org-1",
            instanceKey = ""
        });
        _queue.Add(sessionId, new QueuedRecord(QueuedKind.Event, new EventPayload { name = sessionId + "-event", meta = new Dictionary<string, string>(), recordId = Guid.NewGuid().ToString() }));
        _now = _now.AddMinutes(1);
        _queue.SealLive();
    }

    // ── Order and scope ──────────────────────────────────────

    [Test]
    public void ReplaysOldestFirst_EachUnderItsOwnToken_AndDeletesThemWhenSent()
    {
        Sealed("first");
        Sealed("second");
        _host.SignInResults.Enqueue(Token("t1"));
        _host.SignInResults.Enqueue(Token("t2"));

        Run();

        CollectionAssert.AreEqual(new[] { "first", "second" }, _host.SignIns.Select(p => p.sessionId));
        CollectionAssert.AreEqual(new[] { ("first-event", "t1"), ("second-event", "t2") },
            _host.Uploads.Select(u => (((EventPayload)u.chunk.Records[0].Payload).name, u.token)));
        Assert.AreEqual(0, _queue.PendingSessions);
    }

    [Test]
    public void APinThatWentOutBeforeTheSessionEnded_UploadsUnderTheUserTheBackendKept()
    {
        SealedWithAPinOut("pin-out");
        _host.SignInResults.Enqueue(Token("t1", userId: "lms-13"));

        Run();

        Assert.IsNull(_host.SignIns.Single().authMechanism, "Device-only: the PIN isn't saved, and the backend keeps the user it took.");
        Assert.AreEqual("t1", _host.Uploads.Single().token);
        Assert.IsEmpty(_dropped);
    }

    [Test]
    public void APinThatWentOutBeforeTheSessionEnded_IsDropped_WhenTheBackendHasNoUserForIt()
    {
        SealedWithAPinOut("pin-out");
        _host.SignInResults.Enqueue(Token("t1"));

        Run();

        Assert.IsEmpty(_host.Uploads, "Uploaded now, it would have no learner (offline RFC D7).");
        Assert.AreEqual(("pin-out", AbxrObserver.DropReason.IdentityChanged), _dropped.Single());
    }

    [Test]
    public void TheLiveSession_IsNeverReplayed()
    {
        Sealed("ended");
        _queue.SaveSignIn(new SavedSignIn { payload = new AuthPayload { sessionId = "live" }, appKey = "app-1", orgKey = "org-1", instanceKey = "" });
        _queue.Add("live", new QueuedRecord(QueuedKind.Event, new EventPayload { name = "now", recordId = "r" }));
        _host.SignInResults.Enqueue(Token("t1"));

        Run();

        CollectionAssert.AreEqual(new[] { "ended" }, _host.SignIns.Select(p => p.sessionId));
        Assert.AreEqual(1, _queue.PendingLive(RecordStream.Data), "The live session sends with the live token, not by replay.");
    }

    [Test]
    public void ASessionWithALiveSendOut_WaitsForIt()
    {
        Sealed("busy");
        _host.Busy = "busy";

        Run();

        Assert.IsEmpty(_host.SignIns);
    }

    // ── What the sign-in carries ─────────────────────────────

    [Test]
    public void SignIn_UsesTheSavedSessionWithTodaysCredentials()
    {
        Sealed("s1");
        _host.SignInResults.Enqueue(Token("t1"));

        Run();

        var sent = _host.SignIns.Single();
        Assert.AreEqual("s1", sent.sessionId);
        Assert.AreEqual("Headset s1", sent.deviceTitle, "The title the session started with (D8).");
        Assert.AreEqual(AppToken, sent.appToken);
        Assert.AreEqual(OrgToken, sent.orgToken);
        Assert.IsNull(sent.SSOAccessToken);
        Assert.IsNull(sent.authMechanism, "A session that signed in online replays device-only.");
    }

    [Test]
    public void AnOfflineSession_SignsInWithItsSavedAnswer()
    {
        Sealed("offline", signedInOnline: false, loginType: "email", loginValue: "sam@example.com");
        _host.SignInResults.Enqueue(Token("t1"));

        Run();

        var mechanism = _host.SignIns.Single().authMechanism;
        Assert.AreEqual("email", mechanism["type"]);
        Assert.AreEqual("sam@example.com", mechanism["prompt"]);
    }

    // lib-backend takes only the answer from an email or text sign-in, so the user data the app set offline follows it
    // as a custom sign-in, as the live session's SetUserData re-auth would have sent it.
    [Test]
    public void AnOfflineEmailSignIn_SendsTheAppsUserDataAfterItsAnswer()
    {
        Sealed("offline", signedInOnline: false, loginType: "email", loginValue: "sam@example.com",
            userData: new Dictionary<string, string> { ["id"] = "learner-7", ["cohort"] = "B" });
        _host.SignInResults.Enqueue(Token("t1", userId: "user-sam", userDataJson: "{\"email\":\"sam@example.com\",\"id\":\"sam@example.com\"}"));
        _host.SignInResults.Enqueue(Token("t2", userId: "user-learner-7"));

        Run();

        Assert.AreEqual(2, _host.SignIns.Count);
        Assert.AreEqual("email", _host.SignIns[0].authMechanism["type"]);
        var sync = _host.SignIns[1].authMechanism;
        Assert.AreEqual("custom", sync["type"]);
        Assert.AreEqual("user", sync["inputSource"]);
        Assert.AreEqual("sam@example.com", sync["email"]);
        Assert.AreEqual("learner-7", sync["id"], "The app's id wins over the one the backend made from the answer.");
        Assert.AreEqual("B", sync["cohort"]);
        Assert.IsFalse(sync.ContainsKey("prompt"));
        Assert.AreEqual("offline", _host.SignIns[1].sessionId);
        Assert.AreEqual(AppToken, _host.SignIns[1].appToken);
        var upload = _host.Uploads.Single();
        Assert.AreEqual("t2", upload.token, "The last sign-in's token, since each one replaces the one before.");
        Assert.IsTrue(upload.hasUser);
        Assert.AreEqual(0, _queue.PendingSessions);
    }

    [Test]
    public void AnOfflineTextSignIn_SendsTheAppsUserDataWithItsAnswer()
    {
        // No userData in the answer: the org doesn't keep PII, or the backend left it out.
        Sealed("offline", signedInOnline: false, loginType: "text", loginValue: "Sam",
            userData: new Dictionary<string, string> { ["cohort"] = "B" });
        _host.SignInResults.Enqueue(Token("t1"));
        _host.SignInResults.Enqueue(Token("t2"));

        Run();

        Assert.AreEqual(2, _host.SignIns.Count);
        var sync = _host.SignIns[1].authMechanism;
        Assert.AreEqual("custom", sync["type"]);
        Assert.AreEqual("Sam", sync["text"], "The answer, as the live session's user data holds it.");
        Assert.AreEqual("B", sync["cohort"]);
        Assert.AreEqual("Sam", sync["id"], "Without an id, lib-backend would drop the user the answer named.");
        Assert.AreEqual("t2", _host.Uploads.Single().token);
    }

    [Test]
    public void WithoutUserDataBack_AnEmailAnswersUserData_KeepsTheUserTheBackendNamed()
    {
        // lib-backend names an email sign-in's user from the email lowercased; a custom sign-in uses its id as sent.
        Sealed("offline", signedInOnline: false, loginType: "email", loginValue: "Sam@Example.com",
            userData: new Dictionary<string, string> { ["cohort"] = "B" });
        _host.SignInResults.Enqueue(Token("t1", userId: "user-sam"));
        _host.SignInResults.Enqueue(Token("t2", userId: "user-sam"));

        Run();

        var sync = _host.SignIns[1].authMechanism;
        Assert.AreEqual("sam@example.com", sync["id"]);
        Assert.AreEqual("Sam@Example.com", sync["email"], "The answer as typed, as the live session's user data holds it.");
    }

    [Test]
    public void AnIdTheAppSet_InAnyCase_IsNotReplacedByTheAnswer()
    {
        var signIn = new SavedSignIn { loginType = "email", loginValue = "sam@example.com", userData = new Dictionary<string, string> { ["ID"] = "learner-7" } };

        var sync = SessionReplayer.UserDataMechanism(signIn, null);

        Assert.AreEqual("learner-7", sync["ID"]);
        Assert.IsFalse(sync.ContainsKey("id"), "lib-backend reads ID as id.");
    }

    [Test]
    public void AnOfflineSignIn_WhoseUserDataTheBackendAlreadyHas_SignsInOnce()
    {
        Sealed("offline", signedInOnline: false, loginType: "email", loginValue: "sam@example.com",
            userData: new Dictionary<string, string> { ["email"] = "sam@example.com" });
        _host.SignInResults.Enqueue(Token("t1", userDataJson: "{\"email\":\"sam@example.com\",\"id\":\"sam@example.com\"}"));

        Run();

        Assert.AreEqual(1, _host.SignIns.Count);
        Assert.AreEqual("t1", _host.Uploads.Single().token);
    }

    [Test]
    public void RefusedUserData_StillUploadsTheSessionUnderItsSignIn()
    {
        Sealed("offline", signedInOnline: false, loginType: "email", loginValue: "sam@example.com",
            userData: new Dictionary<string, string> { ["cohort"] = "B" });
        _host.SignInResults.Enqueue(Token("t1", userId: "user-sam"));
        _host.SignInResults.Enqueue(Status(422));

        Run();

        Assert.AreEqual(2, _host.SignIns.Count);
        var upload = _host.Uploads.Single();
        Assert.AreEqual("t1", upload.token, "The records aren't held back over the user data.");
        Assert.IsTrue(upload.hasUser, "The answer named the user.");
        Assert.AreEqual(0, _queue.PendingSessions);
        Assert.IsEmpty(_dropped);
    }

    [Test]
    public void UserDataThatCantBeSentYet_KeepsTheSessionForTheNextTry()
    {
        Sealed("offline", signedInOnline: false, loginType: "email", loginValue: "sam@example.com",
            userData: new Dictionary<string, string> { ["cohort"] = "B" });
        _host.SignInResults.Enqueue(Token("t1"));
        _host.SignInResults.Enqueue(new AuthTransportResult(false, null, false, 0, networkError: true));

        Run();

        Assert.IsEmpty(_host.Uploads, "Uploading without it would leave the session without its user data for good.");
        Assert.AreEqual(1, _queue.PendingSessions);

        _replayer.ResumeNow();
        _host.SignInResults.Enqueue(Token("t2"));
        _host.SignInResults.Enqueue(Token("t3"));
        Run();

        Assert.AreEqual("custom", _host.SignIns.Last().authMechanism["type"]);
        Assert.AreEqual("t3", _host.Uploads.Single().token);
        Assert.AreEqual(0, _queue.PendingSessions);
    }

    [Test]
    public void UserDataRateLimited_WaitsThenSignsInAgain_AnswerAndAll()
    {
        Sealed("offline", signedInOnline: false, loginType: "email", loginValue: "sam@example.com",
            userData: new Dictionary<string, string> { ["cohort"] = "B" });
        _host.SignInResults.Enqueue(Token("t1"));
        _host.SignInResults.Enqueue(Status(429, retryAfter: 9));
        _host.SignInResults.Enqueue(Token("t2"));
        _host.SignInResults.Enqueue(Token("t3"));

        Run();

        CollectionAssert.AreEqual(new[] { SessionReplayer.MinSecondsBetweenSignIns, 9f, SessionReplayer.MinSecondsBetweenSignIns }, _host.Waits,
            "Retry-After, and the spacing before each user-data sign-in that comes straight after its answer.");
        CollectionAssert.AreEqual(new[] { "email", "custom", "email", "custom" }, _host.SignIns.Select(p => p.authMechanism["type"]));
        Assert.AreEqual("t3", _host.Uploads.Single().token);
    }

    [Test]
    public void UserDataTheBackendFailsOn_KeepsTheSessionForTheNextTry()
    {
        Sealed("offline", signedInOnline: false, loginType: "email", loginValue: "sam@example.com",
            userData: new Dictionary<string, string> { ["cohort"] = "B" });
        _host.SignInResults.Enqueue(Token("t1"));
        _host.SignInResults.Enqueue(Status(503));

        Run();

        Assert.IsEmpty(_host.Uploads);
        Assert.AreEqual(1, _queue.PendingSessions);
        Assert.AreEqual(0, _queue.SealedSessions().Single().Summary.failedReplays, "A server error isn't a refusal.");
        Assert.IsFalse(_replayer.ShouldRun(_host.Now + 1));
    }

    [Test]
    public void UserDataSignInFindingTheInstanceRevoked_RevokesThePairing()
    {
        Sealed("offline", signedInOnline: false, loginType: "email", loginValue: "sam@example.com",
            userData: new Dictionary<string, string> { ["cohort"] = "B" });
        _host.SignInResults.Enqueue(Token("t1"));
        _host.SignInResults.Enqueue(Status(401, "{\"message\":\"Invalid app instance token\"}"));
        _host.Revoked = r => r.StatusCode == 401;

        Run();

        Assert.IsTrue(_host.RevokeCalled);
        Assert.IsEmpty(_host.Uploads);
    }

    [Test]
    public void AnExpiredReplayToken_SignsInAgainWithTheAnswerAndTheUserData()
    {
        Sealed("offline", signedInOnline: false, loginType: "email", loginValue: "sam@example.com",
            userData: new Dictionary<string, string> { ["cohort"] = "B" }, events: new[] { "e1", "e2" });
        _host.SignInResults.Enqueue(Token("t1"));
        _host.SignInResults.Enqueue(Token("t2"));
        _host.SignInResults.Enqueue(Token("t3"));
        _host.SignInResults.Enqueue(Token("t4"));
        _host.UploadResults.Enqueue(new ChunkResult(ChunkOutcome.Unauthorized));

        Run();

        CollectionAssert.AreEqual(new[] { "email", "custom", "email", "custom" }, _host.SignIns.Select(p => p.authMechanism["type"]));
        CollectionAssert.AreEqual(new[] { "t2", "t4" }, _host.Uploads.Select(u => u.token));
        Assert.AreEqual(0, _queue.PendingSessions);
    }

    [Test]
    public void ACancelWhileTheAnswerIsOut_SendsNoUserData()
    {
        Sealed("offline", signedInOnline: false, loginType: "email", loginValue: "sam@example.com",
            userData: new Dictionary<string, string> { ["cohort"] = "B" });
        _host.SignInResults.Enqueue(Token("t1"));
        _host.SignInResults.Enqueue(Token("t2"));
        _host.OnSignIn = _ => _replayer.Cancel(); // ClearQueuedData or ClearPairing

        Run();

        Assert.AreEqual(1, _host.SignIns.Count);
        Assert.IsEmpty(_host.Uploads);
    }

    // A session that signed in online whose user data never reached the backend (SetUserData's re-auth failed offline,
    // or the session ended before it answered). INS-527 keeps its user on a device-only sign-in.
    [Test]
    public void ADeviceOnlySignInThatKeepsTheUser_SendsTheUserDataTheBackendDoesntHave()
    {
        Sealed("online", signedInOnline: true, loginType: "email", loginValue: "sam@example.com",
            userData: new Dictionary<string, string> { ["email"] = "sam@example.com", ["id"] = "learner-7", ["cohort"] = "B" });
        _host.SignInResults.Enqueue(Token("t1", userId: "user-sam", userDataJson: "{\"email\":\"sam@example.com\",\"id\":\"sam@example.com\"}"));
        _host.SignInResults.Enqueue(Token("t2", userId: "user-learner-7"));

        Run();

        Assert.AreEqual(2, _host.SignIns.Count);
        Assert.IsNull(_host.SignIns[0].authMechanism);
        var sync = _host.SignIns[1].authMechanism;
        Assert.AreEqual("custom", sync["type"]);
        Assert.AreEqual("learner-7", sync["id"]);
        Assert.AreEqual("B", sync["cohort"]);
        var upload = _host.Uploads.Single();
        Assert.AreEqual("t2", upload.token);
        Assert.IsTrue(upload.hasUser);
    }

    [Test]
    public void ADeviceOnlySignInThatKeepsTheUser_WithTheUserDataAlreadyThere_SignsInOnce()
    {
        Sealed("online", signedInOnline: true, loginType: "email", loginValue: "sam@example.com",
            userData: new Dictionary<string, string> { ["email"] = "sam@example.com", ["id"] = "learner-7" });
        _host.SignInResults.Enqueue(Token("t1", userId: "user-learner-7", userDataJson: "{\"email\":\"sam@example.com\",\"id\":\"learner-7\"}"));

        Run();

        Assert.AreEqual(1, _host.SignIns.Count);
        Assert.AreEqual("t1", _host.Uploads.Single().token);
    }

    [Test]
    public void ADeviceOnlySignInThatKeepsTheUser_WithoutUserDataBack_SignsInOnce()
    {
        // The org keeps no PII: the backend can't store user data, and a custom sign-in could only change the user.
        Sealed("online", signedInOnline: true, userData: new Dictionary<string, string> { ["cohort"] = "B" });
        _host.SignInResults.Enqueue(Token("t1", userId: "user-sam"));

        Run();

        Assert.AreEqual(1, _host.SignIns.Count);
        Assert.IsTrue(_host.Uploads.Single().hasUser);
    }

    [Test]
    public void ASessionWithUserDataButNoAnswer_SendsItInOneSignIn()
    {
        Sealed("offline", signedInOnline: false, userData: new Dictionary<string, string> { ["id"] = "learner-7" });
        _host.SignInResults.Enqueue(Token("t1", userId: "user-learner-7"));

        Run();

        var mechanism = _host.SignIns.Single().authMechanism;
        Assert.AreEqual("custom", mechanism["type"]);
        Assert.AreEqual("learner-7", mechanism["id"]);
    }

    [Test]
    public void ADeviceOnlyAnswerWithoutAToken_TriesAgainWithTheSavedAnswer()
    {
        // Today's backend asks for the user again on a session it already knows; INS-527 won't.
        Sealed("online", signedInOnline: true, loginType: "text", loginValue: "Sam");
        _host.SignInResults.Enqueue(new AuthTransportResult(true, "{\"appId\":\"a\"}", false, 200));
        _host.SignInResults.Enqueue(Token("t1"));

        Run();

        Assert.AreEqual(2, _host.SignIns.Count);
        Assert.IsNull(_host.SignIns[0].authMechanism);
        Assert.AreEqual("Sam", _host.SignIns[1].authMechanism["prompt"]);
        Assert.AreEqual(0, _queue.PendingSessions);
    }

    [Test]
    public void ASignInThatKeepsNoUser_SignsInAgainWithTheSavedUser()
    {
        // The user data set before the session signed in never reached the backend (the session ended first).
        Sealed("online", signedInOnline: true, loginType: "text", loginValue: "Sam");
        _host.SignInResults.Enqueue(Token("t1"));
        _host.SignInResults.Enqueue(Token("t2", userId: "user-sam"));

        Run();

        Assert.AreEqual(2, _host.SignIns.Count);
        Assert.IsNull(_host.SignIns[0].authMechanism);
        Assert.AreEqual("Sam", _host.SignIns[1].authMechanism["prompt"]);
        var upload = _host.Uploads.Single();
        Assert.AreEqual("t2", upload.token);
        Assert.IsTrue(upload.hasUser);
    }

    [Test]
    public void ASignInThatKeepsNoUser_ThenTheSavedAnswer_SendsTheAppsUserDataOnce()
    {
        Sealed("online", signedInOnline: true, loginType: "email", loginValue: "sam@example.com",
            userData: new Dictionary<string, string> { ["id"] = "learner-7", ["cohort"] = "B" });
        _host.SignInResults.Enqueue(Token("t1"));
        _host.SignInResults.Enqueue(Token("t2", userId: "user-sam", userDataJson: "{\"email\":\"sam@example.com\",\"id\":\"sam@example.com\"}"));
        _host.SignInResults.Enqueue(Token("t3", userId: "user-learner-7"));

        Run();

        Assert.AreEqual(3, _host.SignIns.Count);
        Assert.IsNull(_host.SignIns[0].authMechanism);
        Assert.AreEqual("email", _host.SignIns[1].authMechanism["type"]);
        var userData = _host.SignIns.Where(p => p.authMechanism?["type"] == "custom").ToList();
        Assert.AreEqual(1, userData.Count, "The user data goes once, after the answer.");
        Assert.AreEqual("learner-7", userData[0].authMechanism["id"]);
        Assert.AreEqual("B", userData[0].authMechanism["cohort"]);
        var upload = _host.Uploads.Single();
        Assert.AreEqual("t3", upload.token, "The last sign-in's token.");
        Assert.IsTrue(upload.hasUser);
        Assert.AreEqual(0, _queue.PendingSessions);
    }

    [Test]
    public void ASignInThatKeepsNoUser_ThenTheSavedAnswer_WhoseUserDataIsRefused_GoesUnderTheAnswer()
    {
        Sealed("online", signedInOnline: true, loginType: "email", loginValue: "sam@example.com",
            userData: new Dictionary<string, string> { ["cohort"] = "B" });
        _host.SignInResults.Enqueue(Token("t1"));
        _host.SignInResults.Enqueue(Token("t2", userId: "user-sam"));
        _host.SignInResults.Enqueue(Status(422));

        Run();

        Assert.AreEqual(3, _host.SignIns.Count);
        var upload = _host.Uploads.Single();
        Assert.AreEqual("t2", upload.token, "Not the token from before the answer, which the answer replaced.");
        Assert.IsTrue(upload.hasUser);
    }

    [Test]
    public void IfTheBackendRefusesTheSavedUser_TheSessionGoesWithoutOne()
    {
        Sealed("online", signedInOnline: true, loginType: "text", loginValue: "Sam");
        _host.SignInResults.Enqueue(Token("t1"));
        _host.SignInResults.Enqueue(Status(422));

        Run();

        var upload = _host.Uploads.Single();
        Assert.AreEqual("t1", upload.token);
        Assert.IsFalse(upload.hasUser);
        Assert.AreEqual(0, _queue.PendingSessions);
    }

    [Test]
    public void IfTheSignInWithTheSavedUserFailsForNow_TheSessionWaits()
    {
        Sealed("online", signedInOnline: true, loginType: "text", loginValue: "Sam");
        _host.SignInResults.Enqueue(Token("t1"));
        _host.SignInResults.Enqueue(Status(503));

        Run();

        Assert.IsEmpty(_host.Uploads, "Tried again later instead of sent without its user.");
        Assert.AreEqual(1, _queue.PendingSessions);
    }

    // ── Answers ──────────────────────────────────────────────

    [Test]
    public void RateLimited_WaitsForRetryAfter_ThenCarriesOn()
    {
        Sealed("s1");
        _host.SignInResults.Enqueue(Status(429, retryAfter: 17));
        _host.SignInResults.Enqueue(Token("t1"));

        Run();

        CollectionAssert.AreEqual(new[] { 17f }, _host.Waits);
        Assert.AreEqual(0, _queue.PendingSessions);
    }

    [Test]
    public void SignIns_AreSpacedOut_SoTheLiveSignInHasRoom()
    {
        Sealed("s1");
        Sealed("s2");
        Sealed("s3");
        _host.SignInResults.Enqueue(Token("t1"));
        _host.SignInResults.Enqueue(Token("t2"));
        _host.SignInResults.Enqueue(Token("t3"));
        // The second session's upload takes longer than the spacing, so the third sign-in needn't wait.
        _host.OnSignIn = p => { if (p.sessionId == "s2") _host.Now += 5; };

        Run();

        Assert.AreEqual(3, _host.SignIns.Count);
        Assert.AreEqual(0, _queue.PendingSessions);
        CollectionAssert.AreEqual(new[] { SessionReplayer.MinSecondsBetweenSignIns }, _host.Waits,
            "Only the sign-in that came straight after another waited.");
    }

    [Test]
    public void RefusedSignIn_SkipsTheSessionThisLaunch_AndDropsItAfterThree()
    {
        Sealed("refused");
        Sealed("fine");
        _host.SignInResults.Enqueue(Status(400));
        _host.SignInResults.Enqueue(Token("t2"));

        Run();

        Assert.AreEqual(1, _queue.SealedSessions().Single().Summary.failedReplays);
        Assert.AreEqual(0, _host.Uploads.Count(u => u.chunk.SessionId == "refused"));
        Assert.AreEqual(1, _host.Uploads.Count(u => u.chunk.SessionId == "fine"), "One refused session doesn't hold up the others.");
        Assert.IsFalse(_replayer.ShouldRun(float.MaxValue), "Skipped until the next launch.");

        for (int launch = 2; launch <= 3; launch++)
        {
            _replayer = new SessionReplayer(_queue, _host);
            _host.SignInResults.Enqueue(Status(400));
            Run();
        }

        Assert.AreEqual(0, _queue.PendingSessions);
        CollectionAssert.Contains(_dropped, ("refused", AbxrObserver.DropReason.Rejected));
    }

    [Test]
    public void Offline_StopsAndWaits()
    {
        Sealed("s1");
        Sealed("s2");
        _host.SignInResults.Enqueue(new AuthTransportResult(false, null, false, 0, networkError: true));

        Run();

        Assert.AreEqual(1, _host.SignIns.Count, "No point trying the next session.");
        Assert.AreEqual(2, _queue.PendingSessions);
        Assert.IsFalse(_replayer.ShouldRun(_host.Now + 1));
        Assert.IsTrue(_replayer.ShouldRun(_host.Now + SessionReplayer.RetryAfterOfflineSeconds));
        _replayer.ResumeNow();
        Assert.IsTrue(_replayer.ShouldRun(_host.Now), "A live upload that gets through proves the connection.");
    }

    [Test]
    public void ASessionTheBackendKeepsFailing_IsPassedAfterThreeTries_SoTheNextOneUploads()
    {
        Sealed("s1", events: "first");
        Sealed("s2", events: "second");

        for (int run = 1; run < SessionReplayer.MaxFailedTriesPerLaunch; run++)
        {
            _host.SignInResults.Enqueue(Status(500));
            Run();
            _replayer.ResumeNow();
        }
        Assert.AreEqual(SessionReplayer.MaxFailedTriesPerLaunch - 1, _host.SignIns.Count, "Each try stops at the failing session.");

        _host.SignInResults.Enqueue(Status(500));
        _host.SignInResults.Enqueue(Token("t2"));
        Run();

        Assert.AreEqual("s2", _host.SignIns.Last().sessionId, "The last failed try moves on to the next session.");
        Assert.AreEqual(1, _queue.PendingSessions, "s2 uploaded; s1 waits for the next launch.");
        Assert.IsFalse(_replayer.ShouldRun(_host.Now + SessionReplayer.RetryAfterOfflineSeconds), "s1 isn't tried again this launch.");
    }

    [Test]
    public void NoConnection_IsNotAFailedTry_SoTheSessionUploadsOnceOnline()
    {
        Sealed("s1");
        for (int run = 0; run < SessionReplayer.MaxFailedTriesPerLaunch + 2; run++)
        {
            _host.SignInResults.Enqueue(new AuthTransportResult(false, null, false, 0, networkError: true));
            Run();
            _replayer.ResumeNow();
        }

        _host.SignInResults.Enqueue(Token("t1"));
        Run();

        Assert.AreEqual(0, _queue.PendingSessions, "A wifi drop doesn't park the session until the next launch.");
    }

    [Test]
    public void RevokedInstance_RevokesThePairing()
    {
        Sealed("s1");
        _host.SignInResults.Enqueue(Status(401, "{\"message\":\"Invalid app instance token\"}"));
        _host.Revoked = r => r.StatusCode == 401;

        Run();

        Assert.IsTrue(_host.RevokeCalled);
    }

    [Test]
    public void ADifferentIdentity_IsDroppedWithoutSigningIn()
    {
        Sealed("other-org", orgKey: "org-2");

        Run();

        Assert.IsEmpty(_host.SignIns);
        CollectionAssert.Contains(_dropped, ("other-org", AbxrObserver.DropReason.IdentityChanged));
    }

    [Test]
    public void AnExpiredReplayToken_SignsInOnceMore()
    {
        Sealed("s1");
        _host.SignInResults.Enqueue(Token("t1"));
        _host.SignInResults.Enqueue(Token("t2"));
        _host.UploadResults.Enqueue(new ChunkResult(ChunkOutcome.Unauthorized));

        Run();

        Assert.AreEqual(2, _host.SignIns.Count);
        Assert.AreEqual("t2", _host.Uploads.Last().token);
        Assert.AreEqual(0, _queue.PendingSessions);
    }

    // ── Sessions that can't send yet ─────────────────────────

    [Test]
    public void ASessionWhoseRecordsCantBeReadYet_WaitsWithoutSigningIn()
    {
        Sealed("s1");
        _store.FailReads = true; // another process holds the file

        Run();

        Assert.IsEmpty(_host.SignIns, "Signing in would find nothing to send.");
        Assert.IsFalse(_replayer.ShouldRun(_host.Now), "The next run waits instead of coming round every tick.");
        Assert.AreEqual(1, _queue.PendingSessions);

        _store.FailReads = false;
        _host.SignInResults.Enqueue(Token("t1"));
        Assert.IsTrue(_replayer.ShouldRun(_host.Now + SessionReplayer.RetryAfterOfflineSeconds));
        Run();
        Assert.AreEqual(0, _queue.PendingSessions);
    }

    [Test]
    public void ASessionWithRecordsStillInMemory_WaitsWithoutSigningIn()
    {
        _store.FailAppends = true; // a full disk when the session was sealed
        Sealed("s1");

        Run();

        Assert.IsEmpty(_host.SignIns, "Signing in would find nothing to send.");
        Assert.IsFalse(_replayer.ShouldRun(_host.Now), "The next run waits instead of coming round every tick.");
        Assert.AreEqual(1, _queue.PendingSessions, "Kept until its records are written.");

        _store.FailAppends = false;
        _queue.Flush();
        _host.SignInResults.Enqueue(Token("t1"));
        Run();
        Assert.AreEqual("s1-event", ((EventPayload)_host.Uploads.Single().chunk.Records[0].Payload).name);
        Assert.AreEqual(0, _queue.PendingSessions);
    }

    [Test]
    public void ARecordFileThatStopsBeingReadable_AfterTheSignIn_WaitsInsteadOfSigningInAgain()
    {
        Sealed("s1");
        _host.SignInResults.Enqueue(Token("t1"));
        _host.OnSignIn = _ => _store.FailReads = true;

        Run();

        Assert.AreEqual(1, _host.SignIns.Count);
        Assert.IsEmpty(_host.Uploads);
        Assert.IsFalse(_replayer.ShouldRun(_host.Now), "The next run waits instead of signing in again next tick.");
        Assert.AreEqual(1, _queue.PendingSessions, "Kept for the next run.");
    }

    // ── Storage ──────────────────────────────────────────────

    [Test]
    public void StorageWrittenBeforeTheSignIn_UploadsUnderTheUserTheReplayNames()
    {
        SealedWithStorage("s1", "sam@example.com", Storage("progress", "user"), Storage("calibration", "device"));
        _host.SignInResults.Enqueue(Token("t1", userId: "user-sam"));

        Run();

        Assert.AreEqual("sam@example.com", _host.SignIns.Single().authMechanism["prompt"]);
        var upload = _host.Uploads.Single();
        Assert.AreEqual(RecordStream.Storage, upload.chunk.Stream);
        CollectionAssert.AreEqual(new[] { "progress", "calibration" }, upload.chunk.Records.Select(NameOf));
        Assert.AreEqual("t1", upload.token);
        Assert.IsTrue(upload.hasUser);
        Assert.AreEqual(0, _queue.PendingSessions);
    }

    [Test]
    public void AReplayThatSignsInWithoutAUser_SaysSo_AndTheSessionIsStillDone()
    {
        SealedWithStorage("s1", null, Storage("progress", "user"), Storage("calibration", "device"));
        _host.SignInResults.Enqueue(Token("t1"));

        Run();

        Assert.IsFalse(_host.Uploads.Single().hasUser);
        Assert.AreEqual(0, _queue.PendingSessions, "Not kept for another launch.");
    }

    [Test]
    public void ASignInWithAnEmptyUserId_HasNoUser()
    {
        SealedWithStorage("s1", null, Storage("progress", "user"));
        _host.SignInResults.Enqueue(Token("t1", userId: ""));

        Run();

        Assert.IsFalse(_host.Uploads.Single().hasUser);
    }

    [Test]
    public void WithoutAUser_UserStorageIsLeftOut_AndEverythingElseSends()
    {
        var records = new List<QueuedRecord> { Storage("progress", "user"), Storage("calibration", "device"), Storage("score", "user") };

        var sendable = AbxrTransportRest.Sendable(RecordStream.Storage, records, hasUser: false, out var noUser);

        CollectionAssert.AreEqual(new[] { "calibration" }, sendable.Select(NameOf));
        CollectionAssert.AreEqual(new[] { "progress", "score" }, noUser.Select(NameOf));
    }

    [Test]
    public void WithAUser_OrForRecords_EverythingSends()
    {
        var storage = new List<QueuedRecord> { Storage("progress", "user"), Storage("calibration", "device") };
        var events = new List<QueuedRecord> { new QueuedRecord(QueuedKind.Event, new EventPayload { name = "e", recordId = "r" }) };

        Assert.AreSame(storage, AbxrTransportRest.Sendable(RecordStream.Storage, storage, hasUser: true, out var noUser));
        Assert.IsNull(noUser);
        Assert.AreSame(events, AbxrTransportRest.Sendable(RecordStream.Data, events, hasUser: false, out noUser));
        Assert.IsNull(noUser);
    }

    [Test]
    public void BuildPayload_MapsProductionCustomToProduction()
    {
        var signIn = new SavedSignIn { payload = new AuthPayload { sessionId = "s" } };
        var payload = SessionReplayer.BuildPayload(signIn, new AuthPayload { appToken = "a", buildType = "production_custom" }, null);
        Assert.AreEqual("production", payload.buildType);
    }

    private sealed class FakeHost : IReplayHost
    {
        private readonly DurableRecordQueue _queue;
        public readonly Queue<AuthTransportResult> SignInResults = new Queue<AuthTransportResult>();
        public readonly Queue<ChunkResult> UploadResults = new Queue<ChunkResult>();
        public readonly List<AuthPayload> SignIns = new List<AuthPayload>();
        public readonly List<(RecordChunk chunk, string token, bool hasUser)> Uploads = new List<(RecordChunk, string, bool)>();
        public readonly List<float> Waits = new List<float>();
        public string Busy;
        public bool RevokeCalled;
        public Action<AuthPayload> OnSignIn;
        public Func<AuthTransportResult, bool> Revoked = _ => false;

        public FakeHost(DurableRecordQueue queue) => _queue = queue;

        public IEnumerator SignIn(AuthPayload payload, Action<AuthTransportResult> done)
        {
            SignIns.Add(payload);
            OnSignIn?.Invoke(payload);
            done(SignInResults.Count > 0 ? SignInResults.Dequeue() : Status(500));
            yield break;
        }

        public IEnumerator Upload(RecordChunk chunk, string token, string secret, bool hasUser, Action<ChunkResult> done)
        {
            Uploads.Add((chunk, token, hasUser));
            done(UploadResults.Count > 0 ? UploadResults.Dequeue() : new ChunkResult(ChunkOutcome.Done));
            yield break;
        }

        public AuthPayload CurrentCredentials() => new AuthPayload { appToken = AppToken, orgToken = OrgToken, buildType = "production", deviceId = "device-1" };
        public bool IsBusy(string sessionId) => sessionId == Busy;
        public bool IsRevokedInstance(AuthTransportResult result) => Revoked(result);
        public void RevokePairing() => RevokeCalled = true;
        public int ChunkSize(RecordStream stream) => 10;
        public float Now { get; set; } = 1000f;

        public IEnumerator Wait(float seconds)
        {
            Waits.Add(seconds);
            Now += seconds;
            yield break;
        }

        public void Acknowledge(RecordChunk chunk) => _queue.Ack(chunk);
    }
}
