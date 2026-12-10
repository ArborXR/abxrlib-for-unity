// Copyright (c) 2026 ArborXR. All rights reserved.
// PlayMode tests for offline capture (SDK-72, offline RFC) through the real REST transport and a local HTTP listener:
// sessions kept across a relaunch and replayed, chunked sends when the connection returns, sealing on EndSession and
// StartNewSession, the offline sign-in from a cached policy, the cached telemetry setting, upload status, and storage
// written before the session signed in.
// The queue's file format and the replayer's decisions are covered in EditMode (DurableRecordQueueTests,
// SessionReplayerTests); revoke, suspend and clear in PairingIdentityTests.
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using AbxrLib.Runtime;
using AbxrLib.Runtime.Core;
using AbxrLib.Runtime.Services.Auth;
using AbxrLib.Runtime.Services.Transport;
using AbxrLib.Runtime.Services.Transport.Offline;
using AbxrLib.Runtime.Types;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

[TestFixture]
public class OfflineQueueTests : AbxrPlayModeTestBase
{
    private const string AuthPath = "/v1/auth/token";
    private const string ConfigPath = "/v1/storage/config";
    private const string DataPath = "/v1/collect/data";
    private const string StoragePath = "/v1/storage";

    private LocalRestServer _server;
    /// <summary>While true the backend answers data and sign-in with 503, as an outage would.</summary>
    private volatile bool _offline;
    private readonly List<(bool success, string reason)> _reports = new List<(bool, string)>();
    /// <summary>What GET config answers. Null for an empty config.</summary>
    private volatile string _configBody;
    /// <summary>What a sign-in answers. Null for LocalRestServer's default success.</summary>
    private volatile string _authBody;

    [SetUp]
    public void SetUpOffline()
    {
        if (AbxrSubsystem.Instance?.GetTransportForTesting()?.IsServiceTransport == true)
            Assert.Ignore("These tests drive the REST transport. Run them in the Editor.");
        _offline = false;
        _configBody = null;
        _authBody = null;
        _reports.Clear();
        _server = new LocalRestServer { Respond = Answer };
        PointAtServer();
    }

    [TearDown]
    public void TearDownOffline()
    {
        Abxr.OnAuthCompleted -= Report;
        _server?.Dispose();
    }

    private void PointAtServer()
    {
        PointConfigAtServer();
        // Keeps automatic telemetry out of the queue, so each test sees only its own records.
        AbxrSubsystem.Instance.AuthServiceForTesting.OnConfigReceived(new ConfigPayload { enableAutomaticTelemetry = false });
        Abxr.OnAuthCompleted += Report;
    }

    /// <summary>
    /// The runtime config's part of <see cref="PointAtServer"/>. StartNewSession resets the runtime config to the asset's, so a
    /// test that starts a new session calls this again (the new session's first device auth has already gone to the asset's URL).
    /// </summary>
    private void PointConfigAtServer()
    {
        ModifyConfig("restUrl", _server.Url);
        ModifyConfig("sendRetriesOnFailure", 0);
        ModifyConfig("sendRetryIntervalSeconds", 1);
    }

    private void Report(bool success, string reason) => _reports.Add((success, reason));

    private LocalRestServer.Answer? Answer(string path, string body)
    {
        if (_offline && path != ConfigPath) return new LocalRestServer.Answer(503);
        if (path == AuthPath) return new LocalRestServer.Answer(200, _authBody ?? LocalRestServer.AuthSuccessBody());
        if (path == ConfigPath) return new LocalRestServer.Answer(200, _configBody ?? "{}");
        return null;
    }


    private static DurableRecordQueue Queue => (DurableRecordQueue)AbxrSubsystem.Instance.RestTransportForTesting.QueueForTesting;

    private void Relaunch()
    {
        FullTeardownForAppSwitch();
        BaseSetUpForAppSwitch();
        CreateSubsystem();
        PointAtServer();
    }

    private static IEnumerator WaitFor(Func<bool> condition, float timeoutSeconds)
    {
        float deadline = Time.realtimeSinceStartup + timeoutSeconds;
        while (!condition() && Time.realtimeSinceStartup < deadline)
            yield return null;
    }

    // ── Close and keep, replay ───────────────────────────────

    [UnityTest]
    public IEnumerator EndedSession_UploadsAsItselfAfterARelaunch()
    {
        _offline = true;
        SimulateAuth();
        string endedSession = AbxrSubsystem.Instance.AuthServiceForTesting.SessionId;
        Abxr.Event("recorded offline", null, sendTelemetry: false);

        Abxr.EndSession();

        Assert.AreEqual(1, Queue.SealedSessions().Count, "EndSession keeps what it couldn't send (offline RFC D2).");

        Relaunch();
        Assert.AreEqual(endedSession, Queue.SealedSessions().Single(s => s.SignIn != null).SessionId, "It survived the relaunch.");
        _offline = false;
        SimulateAuth(); // the live session's sign-in proves the connection

        yield return WaitFor(() => Queue.SealedSessions().Count == 0, 10f);

        Assert.AreEqual(0, Queue.SealedSessions().Count, "Replayed and deleted.");
        Assert.IsTrue(_server.Bodies(AuthPath).Any(b => b.Contains("\"sessionId\":\"" + endedSession + "\"")),
            "The ended session signs in again as itself.");
        Assert.IsTrue(_server.Bodies(DataPath).Any(b => b.Contains("recorded offline")));
    }

    private const string HandoffToken = "eyJhbGciOiJub25lIn0.eyJleHAiOjQxMDI0NDQ4MDB9.sig";

    /// <summary>A launcher's session, as its auth_handoff carries it. The token never expires in a test's lifetime.</summary>
    private const string HandoffJson =
        "{\"Token\":\"" + HandoffToken + "\",\"Secret\":\"handoff-secret\"," +
        "\"AppId\":\"12345678-1234-1234-1234-123456789012\",\"SessionId\":\"launcher-session\"}";

    /// <summary>
    /// Signs in with a launcher's session. whileRunning: the handoff arrives while the app runs, where StartNewSession gives
    /// the session its ID before it adopts one; at launch the session has none.
    /// </summary>
    private IEnumerator AdoptHandoff(bool whileRunning)
    {
        UseOrgToken();
        var auth = AbxrSubsystem.Instance.AuthServiceForTesting;
        AbxrAuthService.SetAuthHandoffForTesting(HandoffJson);
        if (whileRunning)
        {
            auth.ClearSessionAndPrepareForNew();
            auth.Authenticate(clearStateFirst: false);
        }
        else
            Abxr.StartAuthentication();
        yield return WaitFor(() => _reports.Count > 0, 5f);
        Assert.AreEqual((true, (string)null), _reports.Single());
        Assert.IsTrue(auth.SessionUsedAuthHandoff(), "The launcher's session was adopted.");
    }

    [UnityTest]
    public IEnumerator HandedOverSession_DropsWhatItDidNotSendWhenItEnds_AndReplaysNothingAfterARelaunch()
    {
        // Its records upload under the launcher's token. This app can't sign the launcher's session in again, and a replay
        // under its own session ID would file them as a separate session.
        yield return AdoptHandoff(whileRunning: true);
        string ownSessionId = AbxrSubsystem.Instance.AuthServiceForTesting.SessionId;
        Assert.IsNotEmpty(ownSessionId);
        _offline = true;
        Abxr.Event("handed over", null, sendTelemetry: false);

        Abxr.EndSession();

        Assert.AreEqual(0, Queue.SealedSessions().Count, "Nothing is kept to replay.");

        Relaunch();
        int triedOffline = _server.Bodies(DataPath).Count; // the EndSession flush's refused attempt
        _offline = false;
        SimulateAuth(); // the live session's sign-in proves the connection
        yield return WaitFor(() => _server.Bodies(AuthPath).Count > 0 || _server.Bodies(DataPath).Count > triedOffline, 3f);

        Assert.IsFalse(_server.Bodies(AuthPath).Any(b => b.Contains("\"sessionId\":\"" + ownSessionId + "\"")), "No replay signs it in as a session of this app.");
        Assert.IsFalse(_server.Bodies(DataPath).Skip(triedOffline).Any(b => b.Contains("handed over")));
    }

    [UnityTest]
    public IEnumerator HandedOverSession_Unauthorized_SignsInAsThisApp_NotFromTheDeviceUnderItsOwnSessionId([Values(true, false)] bool whileRunning)
    {
        // This app can't renew the launcher's token. Signing the session ID it holds in from the device would start a
        // session of its own with no user, so it signs in as itself, as when the launcher's token nears expiry.
        ModifyConfig("maxCallFrequencySeconds", 0.1f);
        _configBody = "{\"authMechanism\":{\"type\":\"email\",\"prompt\":\"Sign in\",\"domain\":\"\"}}";
        int prompts = 0;
        Abxr.OnInputRequested = (type, prompt, domain, error) =>
        {
            prompts++;
            Abxr.OnInputSubmitted("sam@example.com");
        };
        yield return AdoptHandoff(whileRunning);
        Assert.AreEqual(0, prompts, "The launcher's session needs no sign-in of this app's.");
        var auth = AbxrSubsystem.Instance.AuthServiceForTesting;
        string heldSessionId = auth.SessionId;
        _authBody = LocalRestServer.AuthSuccessBody(userId: "user-1");
        bool refused = false;
        _server.Respond = (path, body) =>
        {
            if (path != DataPath || refused) return Answer(path, body);
            refused = true;
            return new LocalRestServer.Answer(401, "{\"detail\":\"Invalid token\"}");
        };

        Abxr.Event("before_401", null, sendTelemetry: false);
        AbxrSubsystem.Instance.RestTransportForTesting.ForceSend();
        yield return WaitFor(() => _reports.Count >= 2, 10f);

        CollectionAssert.AreEqual(new[] { (true, (string)null), (true, (string)null) }, _reports, "The app's own sign-in reports like any other.");
        Assert.IsFalse(auth.SessionUsedAuthHandoff(), "The session is this app's own now.");
        Assert.AreEqual(1, prompts, "It asks for the sign-in the org's config requires.");
        var signIns = _server.Bodies(AuthPath);
        if (!string.IsNullOrEmpty(heldSessionId))
            Assert.IsFalse(signIns.Any(b => b.Contains("\"sessionId\":\"" + heldSessionId + "\"")), "No sign-in from the device under the session ID it held.");
        Assert.IsNotEmpty(auth.SessionId);
        Assert.IsTrue(signIns.All(b => b.Contains("\"sessionId\":\"" + auth.SessionId + "\"")), "A new session of this app's own.");
        Assert.IsTrue(signIns.Any(b => b.Contains("\"type\":\"email\"") && b.Contains("sam@example.com")));
        Assert.AreEqual("user-1", auth.ResponseData.UserId?.ToString(), "The session has the user its own sign-in named.");

        AbxrSubsystem.Instance.RestTransportForTesting.ForceSend();
        yield return WaitFor(() => _server.SignedBodies(DataPath).Count(r => r.body.Contains("before_401")) >= 2, 5f);
        var sent = _server.SignedBodies(DataPath).Where(r => r.body.Contains("before_401")).ToList();
        Assert.AreEqual(2, sent.Count, "What the 401 refused goes up again.");
        Assert.AreEqual(HandoffToken, sent[0].token);
        Assert.AreNotEqual(HandoffToken, sent[1].token, "Under the token of this app's own session.");
    }

    [UnityTest]
    public IEnumerator HandedOverSession_AfterItsOwnSetUserData_Unauthorized_RefreshesFromTheDeviceOnly()
    {
        // SetUserData signs this app in under its own session ID, so the token and the backend session are its own. There
        // a sign-in from the device keeps the session's user, and signing in afresh would lose it.
        ModifyConfig("maxCallFrequencySeconds", 0.1f);
        yield return AdoptHandoff(whileRunning: true);
        var auth = AbxrSubsystem.Instance.AuthServiceForTesting;
        string ownSessionId = auth.SessionId;
        _authBody = LocalRestServer.AuthSuccessBody(userId: "user-1");
        Abxr.SetUserData("learner-7");
        yield return WaitFor(() => auth.ResponseData?.Token != HandoffToken && !auth.IsAuthenticationAttemptActive, 5f);
        Assert.AreNotEqual(HandoffToken, auth.ResponseData?.Token, "SetUserData's sign-in replaced the launcher's token.");
        bool refused = false;
        _server.Respond = (path, body) =>
        {
            if (path != DataPath || refused) return Answer(path, body);
            refused = true;
            return new LocalRestServer.Answer(401, "{\"detail\":\"Invalid token\"}");
        };

        Abxr.Event("after_set_user_data", null, sendTelemetry: false);
        AbxrSubsystem.Instance.RestTransportForTesting.ForceSend();
        yield return WaitFor(() => _server.Bodies(AuthPath).Count >= 2, 5f);

        Assert.AreEqual(2, _server.Bodies(AuthPath).Count, "SetUserData's sign-in, then the refresh.");
        string refresh = _server.Bodies(AuthPath)[1];
        StringAssert.Contains("\"sessionId\":\"" + ownSessionId + "\"", refresh, "The same session signs in again.");
        StringAssert.DoesNotContain("authMechanism", refresh, "No sign-in type, so lib-backend keeps the session's user.");
        Assert.AreEqual(1, _reports.Count, "A refresh reports nothing to the app.");
    }

    [UnityTest]
    public IEnumerator ReplayedSession_SendsItsBacklogInReplaySizedChunks()
    {
        _offline = true;
        SimulateAuth();
        int backlog = AbxrTransportRest.ReplayDataChunkSize + 10;
        for (int i = 0; i < backlog; i++) Abxr.Event("backlog_" + i, null, sendTelemetry: false);
        Abxr.EndSession();
        Assert.AreEqual(1, Queue.SealedSessions().Count);
        int triedOffline = _server.Bodies(DataPath).Count; // the EndSession flush's refused attempt

        _offline = false;
        SimulateAuth(); // the live session's sign-in proves the connection
        yield return WaitFor(() => Queue.SealedSessions().Count == 0, 20f);

        Assert.AreEqual(0, Queue.SealedSessions().Count, "Replayed and deleted.");
        var replayed = _server.Bodies(DataPath).Skip(triedOffline).Where(b => b.Contains("\"backlog_")).ToList();
        Assert.AreEqual(backlog, replayed.Sum(b => Regex.Matches(b, "\"backlog_").Count), "Every record went up.");
        Assert.AreEqual(2, replayed.Count, "Replay sends far more than the live chunk size per request.");
        Assert.AreEqual(AbxrTransportRest.ReplayDataChunkSize, replayed.Max(b => Regex.Matches(b, "\"recordId\"").Count));
    }

    [UnityTest]
    public IEnumerator EndSession_WhileAChunkIsOut_DoesNotSendItsRecordsAgain()
    {
        SimulateAuth();
        Abxr.Event("in_flight_1", null, sendTelemetry: false);
        Abxr.Event("in_flight_2", null, sendTelemetry: false);
        _server.HoldResponses = true;
        AbxrSubsystem.Instance.RestTransportForTesting.ForceSend();
        yield return WaitFor(() => _server.Bodies(DataPath).Count >= 1, 5f);
        Assert.AreEqual(1, _server.Bodies(DataPath).Count, "The live chunk is out.");

        Abxr.EndSession();

        Assert.AreEqual(1, _server.Bodies(DataPath).Count(b => b.Contains("\"in_flight_1\"")), "The EndSession flush leaves the chunk that's out alone.");
        _server.HoldResponses = false;
        yield return WaitFor(() => Queue.SealedSessions().Count == 0, 10f);
        foreach (var name in new[] { "in_flight_1", "in_flight_2" })
            Assert.AreEqual(1, _server.Bodies(DataPath).Count(b => b.Contains("\"" + name + "\"")), name + " reached the backend once.");
    }

    [UnityTest]
    public IEnumerator InMemory_QuitFlushWhileAChunkIsOut_SendsEverythingBehindIt_Once()
    {
        // WebGL's queue: the session's records are dropped as soon as the quit flush returns, so it can't leave the rest
        // of a stream for later the way the disk queue does.
        ModifyConfig("dataEntriesPerSendAttempt", 2);
        SimulateAuth();
        var transport = new AbxrTransportRest(AbxrSubsystem.Instance.AuthServiceForTesting, AbxrSubsystem.Instance, new MemoryRecordQueue());
        try
        {
            var names = new[] { "m1", "m2", "m3", "m4", "m5" };
            foreach (var name in names) transport.AddEvent(name, new Dictionary<string, string>());
            _server.HoldResponses = true;
            transport.ForceSend();
            yield return WaitFor(() => _server.Bodies(DataPath).Any(b => b.Contains("\"m1\"")), 5f);

            transport.SendPendingWithoutWaiting();
            transport.SealSession();
            _server.HoldResponses = false;
            yield return WaitFor(() => names.All(n => _server.Bodies(DataPath).Any(b => b.Contains("\"" + n + "\""))), 5f);

            foreach (var name in names)
                Assert.AreEqual(1, _server.Bodies(DataPath).Count(b => b.Contains("\"" + name + "\"")), name + " reached the backend once.");
        }
        finally
        {
            _server.HoldResponses = false;
            transport.Stop();
        }
    }

    [UnityTest]
    public IEnumerator InMemory_LiveUnauthorized_AsksForANewToken()
    {
        // WebGL's queue keeps no session IDs, so its chunks have none of their own to compare with the live session's.
        ModifyConfig("maxCallFrequencySeconds", 0.1f);
        _server.Respond = (path, body) => path == DataPath ? new LocalRestServer.Answer(401, "{\"detail\":\"Invalid token\"}") : Answer(path, body);
        SimulateAuth();
        var auth = AbxrSubsystem.Instance.AuthServiceForTesting;
        var transport = new AbxrTransportRest(auth, AbxrSubsystem.Instance, new MemoryRecordQueue());
        try
        {
            transport.AddEvent("m1", new Dictionary<string, string>());
            transport.ForceSend();
            yield return WaitFor(() => _server.Bodies(AuthPath).Count >= 1, 5f);

            Assert.AreEqual(1, _server.Bodies(AuthPath).Count, "The 401 asks auth for a new token.");
            StringAssert.Contains("\"sessionId\":\"" + auth.SessionId + "\"", _server.Bodies(AuthPath)[0], "The same session signs in again.");
        }
        finally
        {
            transport.Stop();
        }
    }

    [UnityTest]
    public IEnumerator InMemory_ChunkOutWhenTheSessionEnds_DoesNotSendTheNextSessionsRecordsWithItsToken()
    {
        ModifyConfig("dataEntriesPerSendAttempt", 1);
        SimulateAuth();
        var transport = new AbxrTransportRest(AbxrSubsystem.Instance.AuthServiceForTesting, AbxrSubsystem.Instance, new MemoryRecordQueue());
        try
        {
            transport.AddEvent("old_session", new Dictionary<string, string>());
            _server.HoldResponses = true;
            transport.ForceSend();
            yield return WaitFor(() => _server.Bodies(DataPath).Any(b => b.Contains("\"old_session\"")), 5f);
            Assert.AreEqual(1, _server.Bodies(DataPath).Count, "The live chunk is out.");

            // The session ends with its chunk out, and the app records into the next one before it has signed in.
            Abxr.EndSession();
            transport.SealSession();
            transport.AddEvent("new_session", new Dictionary<string, string>());
            _server.HoldResponses = false;
            yield return WaitFor(() => _server.Bodies(DataPath).Any(b => b.Contains("\"new_session\"")), 2f);

            Assert.IsFalse(_server.Bodies(DataPath).Any(b => b.Contains("\"new_session\"")),
                "The next session's records wait for its own token, not the one the chunk that was out went under.");
        }
        finally
        {
            _server.HoldResponses = false;
            transport.Stop();
        }
    }

    [UnityTest]
    public IEnumerator StartNewSession_SealsTheOldSession_AndTheNewOneStartsEmpty()
    {
        _offline = true;
        SimulateAuth();
        Abxr.Event("before", null, sendTelemetry: false);

        Abxr.StartNewSession();
        yield return null;

        Assert.IsEmpty(AbxrSubsystem.Instance.GetPendingEventsForTesting(), "None of the old session's records go with the new one.");
        var sealedSession = Queue.SealedSessions().Single();
        var chunk = Queue.Peek(sealedSession, RecordStream.Data, 100);
        CollectionAssert.Contains(chunk.Records.Select(r => (r.Payload as EventPayload)?.name).ToList(), "before");
    }

    [UnityTest]
    public IEnumerator ConnectionReturningMidSession_SendsTheBacklogInChunks()
    {
        ModifyConfig("dataEntriesPerSendAttempt", 2);
        ModifyConfig("maxCallFrequencySeconds", 0.1f);
        _offline = true;
        SimulateAuth();
        var names = new[] { "e1", "e2", "e3", "e4", "e5" };
        foreach (var n in names) Abxr.Event(n, null, sendTelemetry: false);
        AbxrSubsystem.Instance.RestTransportForTesting.ForceSend();
        yield return WaitFor(() => _server.Bodies(DataPath).Count > 0, 5f);
        Assert.AreEqual(5, AbxrSubsystem.Instance.GetPendingEventsForTesting().Count, "Nothing is lost while offline.");

        _offline = false;
        AbxrSubsystem.Instance.RestTransportForTesting.ForceSend();
        yield return WaitFor(() => AbxrSubsystem.Instance.GetPendingEventsForTesting().Count == 0, 10f);

        var sent = _server.Bodies(DataPath).Skip(1).ToList();
        foreach (var n in names) Assert.IsTrue(sent.Any(b => b.Contains("\"" + n + "\"")), n);
        Assert.IsTrue(sent.All(b => Regex.Matches(b, "\"recordId\"").Count <= 2), "Each request carries one chunk.");
    }

    [UnityTest]
    public IEnumerator LiveRecords_AreSent_WhileTimeScaleIsZero()
    {
        // SDK-101: the send loop waited on the game clock, which stops while a pause menu holds timeScale at 0.
        ModifyConfig("sendNextBatchWaitSeconds", 1);
        ModifyConfig("maxCallFrequencySeconds", 0.1f);
        SimulateAuth();
        float savedTimeScale = Time.timeScale;
        Time.timeScale = 0f;
        try
        {
            Abxr.Event("paused_1", null, sendTelemetry: false);
            AbxrSubsystem.Instance.RestTransportForTesting.ForceSend();
            yield return WaitFor(() => _server.Bodies(DataPath).Any(b => b.Contains("\"paused_1\"")), 5f);
            Assert.IsTrue(_server.Bodies(DataPath).Any(b => b.Contains("\"paused_1\"")), "A send asked for at timeScale 0 goes out.");

            Abxr.Event("paused_2", null, sendTelemetry: false);
            yield return WaitFor(() => _server.Bodies(DataPath).Any(b => b.Contains("\"paused_2\"")), 5f);
            Assert.IsTrue(_server.Bodies(DataPath).Any(b => b.Contains("\"paused_2\"")), "The next batch goes out on its timer at timeScale 0.");
        }
        finally
        {
            Time.timeScale = savedTimeScale;
        }
    }

    [UnityTest]
    public IEnumerator LiveUnauthorized_AsksForANewTokenOnce_AndWaitsInsteadOfResendingAsRecordsArrive()
    {
        ModifyConfig("dataEntriesPerSendAttempt", 1);
        ModifyConfig("maxCallFrequencySeconds", 0.1f);
        _server.Respond = (path, body) => path == DataPath ? new LocalRestServer.Answer(401, "{\"detail\":\"Invalid token\"}") : Answer(path, body);
        SimulateAuth();
        Abxr.Event("u0", null, sendTelemetry: false);
        AbxrSubsystem.Instance.RestTransportForTesting.ForceSend();
        // The first 401 asks auth for a new token and tries again 2 seconds later. The second waits sendNextBatchWaitSeconds.
        yield return WaitFor(() => _server.Bodies(DataPath).Count >= 2, 5f);
        Assert.AreEqual(2, _server.Bodies(DataPath).Count);

        float until = Time.realtimeSinceStartup + 1.5f;
        for (int i = 1; Time.realtimeSinceStartup < until; i++)
        {
            Abxr.Event("u" + i, null, sendTelemetry: false);
            yield return null;
        }

        Assert.AreEqual(2, _server.Bodies(DataPath).Count, "New records don't resend what the backend refused as unauthorized.");
        Assert.LessOrEqual(_server.Bodies(AuthPath).Count, 1, "One request for a new token.");
    }

    [UnityTest]
    public IEnumerator LiveUnauthorized_RefreshesTheTokenFromTheDeviceOnly_SoTheBackendKeepsTheUser()
    {
        // A custom sign-in with the session's user data makes lib-backend name the user again, which hashes a PIN session's
        // LMS user ID and drops the user when the org keeps no PII. A sign-in with no type from the same device keeps it.
        ModifyConfig("maxCallFrequencySeconds", 0.1f);
        bool refused = false;
        _server.Respond = (path, body) =>
        {
            if (path != DataPath || refused) return Answer(path, body);
            refused = true;
            return new LocalRestServer.Answer(401, "{\"detail\":\"Invalid token\"}");
        };
        SimulateAuth(BuildTestAuthResponse(userId: "lms-user-1", userData: new Dictionary<string, string> { ["id"] = "lms-user-1", ["name"] = "Sam" }));
        var auth = AbxrSubsystem.Instance.AuthServiceForTesting;
        Abxr.Event("before_refresh", null, sendTelemetry: false);
        AbxrSubsystem.Instance.RestTransportForTesting.ForceSend();
        yield return WaitFor(() => _server.Bodies(AuthPath).Count >= 1, 5f);

        string refresh = _server.Bodies(AuthPath).Single();
        StringAssert.Contains("\"sessionId\":\"" + auth.SessionId + "\"", refresh, "The same session signs in again.");
        StringAssert.DoesNotContain("authMechanism", refresh, "No sign-in type, so lib-backend keeps the session's user.");
        StringAssert.DoesNotContain("lms-user-1", refresh, "No user data or user ID.");

        yield return WaitFor(() => !auth.UserMayStillBeNamed, 5f);
        Abxr.SetUserData("learner-7");
        yield return WaitFor(() => _server.Bodies(AuthPath).Count >= 2, 5f);
        string sync = _server.Bodies(AuthPath)[1];
        StringAssert.Contains("\"type\":\"custom\"", sync, "SetUserData still sends its user data.");
        StringAssert.Contains("\"id\":\"learner-7\"", sync);
    }

    // ── Offline sign-in from the cached policy (D7) ──────────

    private static readonly string OrgToken = "eyJhbGciOiJIUzI1NiJ9." +
        Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"orgId\":\"org-offline-test\"}")).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".sig";

    /// <summary>A managed headset's credentials, with the sign-in policy left to the org's config.</summary>
    private void UseOrgToken()
    {
        SetRuntimeAuth(new RuntimeAuthConfig { useAppTokens = true, buildType = "development", appToken = Configuration.Instance.appToken, orgToken = OrgToken });
        AbxrSubsystem.UnitTestSsoSimulationFromConfigAllowed = false;
    }

    /// <summary>A managed headset's credentials, and the org's last sign-in policy cached for them.</summary>
    private void CachePolicy(string type)
    {
        UseOrgToken();
        string key = OfflineSettingsCache.KeyOf(new AuthPayload { appToken = Configuration.Instance.appToken, orgToken = OrgToken });
        AbxrSubsystem.Instance.OfflineSettingsForTesting.Save(key, new CachedOrgSettings
        {
            authMechanism = new AuthMechanism { type = type, prompt = "Sign in", domain = "" },
            automaticTelemetry = false
        });
    }

    [UnityTest]
    public IEnumerator CachedEmailPolicy_Offline_SignsInWithoutAConnection_AndSendsTheAnswerOnceOnline()
    {
        CachePolicy("email");
        _configBody = "{\"authMechanism\":{\"type\":\"email\",\"prompt\":\"Sign in\",\"domain\":\"\"}}";
        int prompts = 0;
        Abxr.OnInputRequested = (type, prompt, domain, error) =>
        {
            prompts++;
            Assert.AreEqual("email", type);
            Abxr.OnInputSubmitted("sam@example.com");
        };
        _offline = true;

        Abxr.StartAuthentication();
        yield return WaitFor(() => _reports.Count > 0, 10f);

        Assert.AreEqual((true, (string)null), _reports.Single(), "Offline RFC: a cached email sign-in reports success.");
        Assert.IsFalse(AbxrSubsystem.Instance.AuthServiceForTesting.Authenticated, "No token yet.");
        Abxr.Event("signed in offline", null, sendTelemetry: false);

        _offline = false;
        yield return WaitFor(() => AbxrSubsystem.Instance.AuthServiceForTesting.Authenticated, 15f);
        AbxrSubsystem.Instance.RestTransportForTesting.ForceSend();
        yield return WaitFor(() => _server.Bodies(DataPath).Any(b => b.Contains("signed in offline")), 5f);

        Assert.IsTrue(AbxrSubsystem.Instance.AuthServiceForTesting.Authenticated);
        Assert.AreEqual(1, _reports.Count, "The online sign-in finishes without a second OnAuthCompleted.");
        Assert.AreEqual(1, prompts, "The person isn't asked again.");
        Assert.IsTrue(_server.Bodies(AuthPath).Any(b => b.Contains("sam@example.com") && b.Contains("\"type\":\"email\"")));
        Assert.IsTrue(_server.Bodies(DataPath).Any(b => b.Contains("signed in offline")));
    }

    [UnityTest]
    public IEnumerator CachedEmailPolicy_EndedOffline_ReplaysTheAnswerThenTheUserDataTheAppSet()
    {
        yield return SignInOffline("sam@example.com");
        string endedSession = AbxrSubsystem.Instance.AuthServiceForTesting.SessionId;
        Abxr.SetUserData("learner-7", new Dictionary<string, string> { ["cohort"] = "B" });
        Abxr.Event("recorded offline", null, sendTelemetry: false);

        Abxr.EndSession();
        Assert.AreEqual(endedSession, Queue.SealedSessions().Single().SessionId);
        _offline = false;
        SimulateAuth(); // the live session's sign-in proves the connection
        yield return WaitFor(() => Queue.SealedSessions().Count == 0, 10f);

        var replayed = _server.Bodies(AuthPath).Where(b => b.Contains("\"sessionId\":\"" + endedSession + "\"")).ToList();
        var answer = replayed.FindIndex(b => b.Contains("\"type\":\"email\"") && b.Contains("sam@example.com"));
        var userData = replayed.FindIndex(b => b.Contains("\"type\":\"custom\""));
        Assert.GreaterOrEqual(answer, 0, "The ended session signs in with its answer.");
        Assert.Greater(userData, answer, "lib-backend takes only the answer from an email sign-in, so the user data follows it.");
        StringAssert.Contains("\"id\":\"learner-7\"", replayed[userData]);
        StringAssert.Contains("\"cohort\":\"B\"", replayed[userData]);
        StringAssert.Contains("\"email\":\"sam@example.com\"", replayed[userData]);
        Assert.AreEqual(1, replayed.Count(b => b.Contains("\"type\":\"custom\"")), "The user data goes once.");
        Assert.IsTrue(_server.Bodies(DataPath).Any(b => b.Contains("recorded offline")));
    }

    [UnityTest]
    public IEnumerator UserDataSetOffline_IsKeptWithTheSession_WhenDeviceAuthGetsThroughButTheAnswerDoesnt()
    {
        yield return SignInOffline("sam@example.com");
        Abxr.OnInputRequested = (type, prompt, domain, error) => { }; // nobody answers the prompt again
        Abxr.SetUserData("learner-7", new Dictionary<string, string> { ["cohort"] = "B" });
        _server.Respond = (path, body) => path == AuthPath && !_offline && body.Contains("\"type\":\"email\"")
            ? new LocalRestServer.Answer(503)
            : Answer(path, body);
        LogAssert.Expect(LogType.Error, new Regex(Regex.Escape("Authentication failure: Authentication failed")));
        _offline = false;
        yield return WaitFor(() => _reports.Count > 1, 15f);
        Assert.AreEqual(false, _reports.Last().success, "Device auth got through; the answer didn't.");

        Abxr.EndSession();

        var userData = Queue.SealedSessions().Single().SignIn.userData;
        Assert.AreEqual("learner-7", userData["id"], "Device auth's answer replaced the session's user data, but not what the app set offline.");
        Assert.AreEqual("B", userData["cohort"]);
    }

    [UnityTest]
    public IEnumerator NextLearner_AfterStartNewSessionOffline_IsAskedAgain_AndEachSessionUploadsUnderItsOwnSignIn([Values("email", "text")] string type)
    {
        string[] answers = type == "email" ? new[] { "ada@example.com", "ben@example.com" } : new[] { "learner-ada", "learner-ben" };
        // Each online sign-in gets its own token, so an upload's token says which session it went under.
        var signIns = new ConcurrentQueue<(string sessionId, string body, string token)>();
        _server.Respond = (path, body) =>
        {
            if (path != AuthPath || _offline) return Answer(path, body);
            string token = LocalRestServer.JwtWithExp(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds());
            signIns.Enqueue((Regex.Match(body, "\"sessionId\":\"([^\"]+)\"").Groups[1].Value, body, token));
            return new LocalRestServer.Answer(200, LocalRestServer.AuthSuccessBody(token));
        };
        CachePolicy(type);
        _configBody = "{\"authMechanism\":{\"type\":\"" + type + "\",\"prompt\":\"Sign in\",\"domain\":\"\"}}";
        var prompts = new List<string>();
        Abxr.OnInputRequested = (requested, prompt, domain, error) =>
        {
            prompts.Add(requested);
            if (prompts.Count <= answers.Length) Abxr.OnInputSubmitted(answers[prompts.Count - 1]);
        };
        _offline = true;

        Abxr.StartAuthentication();
        yield return WaitFor(() => _reports.Count > 0, 10f);
        Assert.AreEqual((true, (string)null), _reports.Single(), "The first learner signs in offline.");
        string first = AbxrSubsystem.Instance.AuthServiceForTesting.SessionId;
        Abxr.Event("first_learner_step", null, sendTelemetry: false);

        Abxr.StartNewSession();
        PointConfigAtServer();
        yield return WaitFor(() => _reports.Count > 1, 10f);

        CollectionAssert.AreEqual(new[] { type, type }, prompts, "The next learner is asked to sign in too.");
        Assert.AreEqual((true, (string)null), _reports.Last(), "The next learner signs in offline.");
        string second = AbxrSubsystem.Instance.AuthServiceForTesting.SessionId;
        Assert.AreNotEqual(first, second);
        Abxr.Event("second_learner_step", null, sendTelemetry: false);
        Abxr.EndSession();

        var sealedSessions = Queue.SealedSessions();
        CollectionAssert.AreEqual(new[] { first, second }, sealedSessions.Select(s => s.SessionId).ToList(), "Both sessions are kept.");
        CollectionAssert.AreEqual(answers, sealedSessions.Select(s => s.SignIn.loginValue).ToList(), "Each saved its own learner's answer.");
        var recordsOf = sealedSessions.ToDictionary(s => s.SessionId, s => Queue.Peek(s, RecordStream.Data, 1000).Records);
        CollectionAssert.Contains(recordsOf[first].Select(r => (r.Payload as EventPayload)?.name).ToList(), "first_learner_step");
        CollectionAssert.Contains(recordsOf[second].Select(r => (r.Payload as EventPayload)?.name).ToList(), "second_learner_step");

        _offline = false;
        SimulateAuth(); // the next session's sign-in proves the connection
        yield return WaitFor(() => Queue.SealedSessions().Count == 0, 20f);

        Assert.AreEqual(0, Queue.SealedSessions().Count, "Both sessions replayed and deleted.");
        var issued = signIns.ToList();
        var sessions = new[] { first, second };
        for (int i = 0; i < sessions.Length; i++)
        {
            var own = issued.Where(s => s.sessionId == sessions[i]).ToList();
            Assert.IsNotEmpty(own, $"Learner {i + 1}'s session signs in again.");
            Assert.IsTrue(own.All(s => s.body.Contains(answers[i]) && s.body.Contains("\"type\":\"" + type + "\"")),
                $"Learner {i + 1}'s session signs in with that learner's answer.");
            Assert.IsFalse(own.Any(s => s.body.Contains(answers[1 - i])), $"Learner {i + 1}'s session never signs in as the other learner.");
        }
        var uploads = _server.SignedBodies(DataPath)
            .SelectMany(r => Regex.Matches(r.body, "\"recordId\":\"([^\"]+)\"").Cast<Match>()
                .Select(m => (recordId: m.Groups[1].Value, sessionId: issued.FirstOrDefault(s => s.token == r.token).sessionId)))
            .ToList();
        foreach (var session in sessions)
            foreach (var record in recordsOf[session])
                CollectionAssert.AreEqual(new[] { session }, uploads.Where(u => u.recordId == record.RecordId).Select(u => u.sessionId).Distinct().ToList(),
                    $"{(record.Payload as EventPayload)?.name ?? record.Kind.ToString()} from session {session} uploads only under that session's sign-in.");
    }

    [UnityTest]
    public IEnumerator OfflinePromptStillOpen_WhenTheSessionSignsInOnline_ReportsOnceAndClosesIt()
    {
        CachePolicy("email");
        _configBody = "{\"authMechanism\":{\"type\":\"none\"}}"; // the org dropped the sign-in since
        int prompts = 0;
        Abxr.OnInputRequested = (type, prompt, domain, error) => prompts++; // nobody answers
        _offline = true;

        Abxr.StartAuthentication();
        yield return WaitFor(() => prompts > 0, 10f);
        Assert.AreEqual(0, _reports.Count, "Nothing is reported until the person answers.");
        _offline = false;
        yield return WaitFor(() => AbxrSubsystem.Instance.AuthServiceForTesting.Authenticated, 15f);

        Assert.AreEqual((true, (string)null), _reports.Single());
        Assert.IsFalse(AbxrSubsystem.Instance.AuthServiceForTesting.IsInputRequestPending, "The offline prompt closed.");
        LogAssert.Expect(LogType.Warning, new Regex(Regex.Escape("OnInputSubmitted was ignored")));
        Abxr.OnInputSubmitted("late@example.com");
        Assert.AreEqual(1, _reports.Count, "A late answer can't report success a second time.");
    }

    [UnityTest]
    public IEnumerator OfflinePromptOpen_WhenTheBackendRefusesTheDevice_ReportsFalse()
    {
        CachePolicy("email");
        Abxr.OnInputRequested = (type, prompt, domain, error) => { };
        _server.Respond = (path, body) => path == AuthPath
            ? (_offline ? new LocalRestServer.Answer(503) : new LocalRestServer.Answer(401, "{\"detail\":\"Invalid credentials\"}"))
            : (LocalRestServer.Answer?)null;
        LogAssert.Expect(LogType.Error, new Regex(Regex.Escape("Authentication failure: Invalid credentials")));
        _offline = true;

        Abxr.StartAuthentication();
        yield return new WaitForSecondsRealtime(0.5f);
        _offline = false;
        yield return WaitFor(() => _reports.Count > 0, 10f);

        Assert.AreEqual((false, "Invalid credentials"), _reports.Single(), "The app hears the refusal even though nothing reported false before.");
        Assert.IsFalse(AbxrSubsystem.Instance.AuthServiceForTesting.IsInputRequestPending);
    }

    [UnityTest]
    public IEnumerator CachedPinPolicy_Offline_SaysAConnectionIsNeeded()
    {
        CachePolicy("assessmentPin");
        bool prompted = false;
        Abxr.OnInputRequested = (type, prompt, domain, error) => prompted = true;
        LogAssert.Expect(LogType.Error, new Regex(Regex.Escape("Authentication failure: A connection is needed to sign in with a PIN.")));
        _offline = true;

        Abxr.StartAuthentication();
        yield return WaitFor(() => _reports.Count > 0, 10f);

        Assert.AreEqual((false, "A connection is needed to sign in with a PIN."), _reports.Single());
        Assert.IsFalse(prompted, "A PIN is checked by the backend, so there's nothing to ask offline.");
    }

    [UnityTest]
    public IEnumerator PinSessionEndedOffline_UploadsWhileTheNextLaunchWaitsForAPin()
    {
        CachePolicy("assessmentPin");
        _configBody = "{\"authMechanism\":{\"type\":\"assessmentPin\",\"prompt\":\"Enter your PIN\",\"domain\":\"\"}}";
        Abxr.OnInputRequested = (type, prompt, domain, error) => Abxr.OnInputSubmitted("123456");
        Abxr.StartAuthentication();
        yield return WaitFor(() => AbxrSubsystem.Instance.AuthServiceForTesting.Authenticated, 10f);
        Assert.IsTrue(AbxrSubsystem.Instance.AuthServiceForTesting.Authenticated, "The learner signs in with the PIN from the LMS.");
        string ended = AbxrSubsystem.Instance.AuthServiceForTesting.SessionId;
        _offline = true;
        Abxr.Event("scored_offline", null, sendTelemetry: false);
        Abxr.EndSession();
        Assert.AreEqual(1, Queue.SealedSessions().Count);

        // The learner opens the app again online, but has no new PIN: the LMS shows the activity as incomplete.
        Relaunch();
        CachePolicy("assessmentPin");
        _offline = false;
        bool prompted = false;
        Abxr.OnInputRequested = (type, prompt, domain, error) => prompted = true;
        Abxr.StartAuthentication();
        yield return WaitFor(() => prompted, 10f);
        Assert.IsTrue(prompted, "The PIN pad is up.");
        Abxr.Event("live_before_the_pin", null, sendTelemetry: false);

        yield return WaitFor(() => Queue.SealedSessions().Count == 0, 10f);

        Assert.AreEqual(0, Queue.SealedSessions().Count, "The ended session replayed without waiting for the PIN.");
        Assert.IsFalse(AbxrSubsystem.Instance.AuthServiceForTesting.Authenticated, "The PIN pad is still open.");
        Assert.IsTrue(_server.Bodies(AuthPath).Any(b => b.Contains("\"sessionId\":\"" + ended + "\"")), "It signs in again as itself.");
        Assert.IsTrue(_server.Bodies(DataPath).Any(b => b.Contains("scored_offline")));
        Assert.IsFalse(_server.Bodies(DataPath).Any(b => b.Contains("live_before_the_pin")), "The live session still waits for its sign-in.");
    }

    // ── A session that ends before its user signs in (offline RFC D7) ──

    private void AskFor(string type) =>
        _configBody = "{\"authMechanism\":{\"type\":\"" + type + "\",\"prompt\":\"Sign in\",\"domain\":\"\"}}";

    [UnityTest]
    public IEnumerator SessionEndedAtItsSignInPrompt_WithNoUser_IsNotUploaded(
        [Values("assessmentPin", "email")] string type, [Values("EndSession", "killed")] string how)
    {
        UseOrgToken();
        AskFor(type);
        bool prompted = false;
        Abxr.OnInputRequested = (t, prompt, domain, error) => prompted = true; // nobody answers
        Abxr.StartAuthentication();
        yield return WaitFor(() => prompted, 10f);
        Assert.IsTrue(prompted, "The prompt is up.");
        Abxr.Event("before_the_sign_in", null, sendTelemetry: false);

        if (how == "EndSession") Abxr.EndSession();
        Relaunch();

        Assert.AreEqual(0, Queue.SealedSessions().Count, "Dropped: replayed, it would upload with no learner, and 3.0 sent nothing before sign-in.");
        SimulateAuth(); // the next session's sign-in would start a replay
        yield return new WaitForSecondsRealtime(1f);
        Assert.IsFalse(_server.Bodies(DataPath).Any(b => b.Contains("before_the_sign_in")));
    }

    /// <summary>Opens the org's prompt and records one event; nobody answers until the test does.</summary>
    private IEnumerator UpToThePrompt(string type, string record)
    {
        UseOrgToken();
        AskFor(type);
        bool prompted = false;
        Abxr.OnInputRequested = (t, prompt, domain, error) => prompted = true;
        Abxr.StartAuthentication();
        yield return WaitFor(() => prompted, 10f);
        Assert.IsTrue(prompted, "The prompt is up.");
        Abxr.Event(record, null, sendTelemetry: false);
    }

    [UnityTest]
    public IEnumerator SessionEndedWhileItsEmailAnswerWasOut_ReplaysWithTheAnswer()
    {
        yield return UpToThePrompt("email", "answered_as_it_ended");
        string ended = AbxrSubsystem.Instance.AuthServiceForTesting.SessionId;

        Abxr.OnInputSubmitted("sam@example.com");
        Abxr.EndSession(); // before the answer comes back

        Assert.AreEqual(ended, Queue.SealedSessions().Single().SessionId, "The backend may have taken the answer, so the session is kept.");
        SimulateAuth(); // the next session's sign-in proves the connection
        yield return WaitFor(() => Queue.SealedSessions().Count == 0, 10f);
        Assert.IsTrue(_server.Bodies(AuthPath).Count(b => b.Contains("\"sessionId\":\"" + ended + "\"") && b.Contains("sam@example.com")) >= 2,
            "The replay sends the answer again.");
        Assert.IsTrue(_server.Bodies(DataPath).Any(b => b.Contains("answered_as_it_ended")));
    }

    [UnityTest]
    public IEnumerator SessionEndedWhileItsPinWasOut_UploadsUnderTheUserTheBackendKept()
    {
        yield return UpToThePrompt("assessmentPin", "pin_out_as_it_ended");
        string ended = AbxrSubsystem.Instance.AuthServiceForTesting.SessionId;
        // lib-backend took the PIN, so a device-only sign-in of the session comes back with its LMS user.
        _server.Respond = (path, body) => path == AuthPath && body.Contains("\"sessionId\":\"" + ended + "\"")
            ? new LocalRestServer.Answer(200, LocalRestServer.AuthSuccessBody(userId: "lms-13"))
            : Answer(path, body);

        Abxr.OnInputSubmitted("123456");
        Abxr.EndSession(); // before the answer comes back

        Assert.AreEqual(ended, Queue.SealedSessions().Single().SessionId, "The backend may have taken the PIN, so the session is kept.");
        SimulateAuth();
        yield return WaitFor(() => Queue.SealedSessions().Count == 0, 10f);
        Assert.IsTrue(_server.Bodies(DataPath).Any(b => b.Contains("pin_out_as_it_ended")));
        Assert.AreEqual(1, _server.Bodies(AuthPath).Count(b => b.Contains("123456")), "The PIN is never saved or sent again.");
    }

    [UnityTest]
    public IEnumerator SessionEndedWhileItsPinWasOut_IsDropped_WhenTheBackendHasNoUserForIt()
    {
        yield return UpToThePrompt("assessmentPin", "pin_never_arrived");
        _server.Respond = (path, body) => path == AuthPath && body.Contains("123456") ? new LocalRestServer.Answer(503) : Answer(path, body);

        Abxr.OnInputSubmitted("123456");
        Abxr.EndSession();
        SimulateAuth();
        yield return WaitFor(() => Queue.SealedSessions().Count == 0, 10f);

        Assert.AreEqual(0, Queue.SealedSessions().Count);
        Assert.IsFalse(_server.Bodies(DataPath).Any(b => b.Contains("pin_never_arrived")), "With no user on the backend, it isn't uploaded with no learner.");
    }

    [UnityTest]
    public IEnumerator SessionEndedAtItsPinPrompt_WithUserDataThatNamesNobody_IsNotUploaded()
    {
        yield return UpToThePrompt("assessmentPin", "cohort_only");

        Abxr.SetUserData(null, new Dictionary<string, string> { ["cohort"] = "D" });
        Abxr.EndSession();

        Assert.AreEqual(0, Queue.SealedSessions().Count, "A cohort names no learner, so the session isn't kept to upload with none.");
    }

    [UnityTest]
    public IEnumerator SessionEndedAtThePromptAfterARefusedAnswer_IsNotUploaded()
    {
        UseOrgToken();
        AskFor("email");
        _server.Respond = (path, body) => path == AuthPath && body.Contains("\"type\":\"email\"")
            ? new LocalRestServer.Answer(401, "{\"detail\":\"Invalid email\"}")
            : Answer(path, body);
        int prompts = 0;
        Abxr.OnInputRequested = (t, prompt, domain, error) => prompts++;
        Abxr.StartAuthentication();
        yield return WaitFor(() => prompts == 1, 10f);
        Abxr.Event("before_the_refusal", null, sendTelemetry: false);
        LogAssert.Expect(LogType.Error, new Regex(Regex.Escape("Authentication failure: Authentication failed")));

        Abxr.OnInputSubmitted("wrong@example.com");
        yield return WaitFor(() => prompts >= 2, 10f);
        Assert.AreEqual(2, prompts, "Refused, and asked again.");
        Abxr.EndSession();

        Assert.AreEqual(0, Queue.SealedSessions().Count, "A refused answer names nobody, so it isn't kept to be refused again on every replay.");
    }

    [UnityTest]
    public IEnumerator CachedPinPolicy_SessionEndedOfflineBeforeThePin_IsNotUploaded()
    {
        CachePolicy("assessmentPin");
        LogAssert.Expect(LogType.Error, new Regex(Regex.Escape("Authentication failure: A connection is needed to sign in with a PIN.")));
        _offline = true;
        Abxr.StartAuthentication();
        yield return WaitFor(() => _reports.Count > 0, 10f);
        Abxr.Event("offline_before_the_pin", null, sendTelemetry: false);

        Abxr.EndSession();

        Assert.AreEqual(0, Queue.SealedSessions().Count, "A PIN session that never got its PIN isn't kept to upload with no learner.");
    }

    [UnityTest]
    public IEnumerator CachedPinPolicy_SessionEndedOffline_OnAnSsoHeadset_UploadsAsTheSsoUser()
    {
        CachePolicy("assessmentPin");
        // MDM SSO, which skips the PIN online and names the session's user.
        AbxrSubsystem.UnitTestSsoSimulationFromConfigAllowed = true;
        ModifyConfig("unitTestConfigEnabled", true);
        ModifyConfig("unitTestSsoAccessToken", UnitTestSsoJwtBuilder.MinimalIdentityJwt());
        LogAssert.Expect(LogType.Error, new Regex(Regex.Escape("Authentication failure: A connection is needed to sign in with a PIN.")));
        _offline = true;
        Abxr.StartAuthentication();
        yield return WaitFor(() => _reports.Count > 0, 10f);
        string ended = AbxrSubsystem.Instance.AuthServiceForTesting.SessionId;
        Abxr.Event("sso_offline", null, sendTelemetry: false);

        Abxr.EndSession();

        Assert.AreEqual(ended, Queue.SealedSessions().Single().SessionId, "Online, SSO would have skipped the PIN, so the session has a user.");
        _offline = false;
        SimulateAuth();
        yield return WaitFor(() => Queue.SealedSessions().Count == 0, 10f);
        Assert.IsTrue(_server.Bodies(AuthPath).Any(b => b.Contains("\"sessionId\":\"" + ended + "\"") && b.Contains("abxr-sso-unit-test@example.com")),
            "The replay names the SSO user.");
        Assert.IsTrue(_server.Bodies(DataPath).Any(b => b.Contains("sso_offline")));
    }

    [UnityTest]
    public IEnumerator SessionEndedAtItsPinPrompt_AfterTheAppNamedTheLearner_UploadsAsThatLearner()
    {
        UseOrgToken();
        AskFor("assessmentPin");
        bool prompted = false;
        Abxr.OnInputRequested = (t, prompt, domain, error) => prompted = true; // nobody answers
        Abxr.StartAuthentication();
        yield return WaitFor(() => prompted, 10f);
        string ended = AbxrSubsystem.Instance.AuthServiceForTesting.SessionId;
        Abxr.SetUserData("learner-9");
        Abxr.Event("named_before_the_pin", null, sendTelemetry: false);

        Abxr.EndSession();
        Assert.AreEqual(ended, Queue.SealedSessions().Single().SessionId, "The app named the learner, so it's kept.");
        SimulateAuth(); // the next session's sign-in proves the connection
        yield return WaitFor(() => Queue.SealedSessions().Count == 0, 10f);

        Assert.AreEqual(0, Queue.SealedSessions().Count, "Replayed and deleted.");
        Assert.IsTrue(_server.Bodies(AuthPath).Any(b => b.Contains("\"sessionId\":\"" + ended + "\"") && b.Contains("\"type\":\"custom\"") && b.Contains("learner-9")),
            "It signs in again as the learner the app named.");
        Assert.IsTrue(_server.Bodies(DataPath).Any(b => b.Contains("named_before_the_pin")));
    }

    // ── The org ID offline (SDK-106) ─────────────────────────

    [UnityTest]
    public IEnumerator OfflineSignIn_GetOrgId_ReturnsTheOrgTheLastOnlineSignInReturned()
    {
        const string signedInOrgId = "5f0c2a4e-8d1b-4c7a-9e3f-6b2d1a0c9e8f";
        UseOrgToken();
        ModifyConfig("orgID", "");
        _configBody = "{\"authMechanism\":{\"type\":\"email\",\"prompt\":\"Sign in\",\"domain\":\"\"}}";
        _authBody = LocalRestServer.AuthSuccessBody().TrimEnd('}') + ",\"orgId\":\"" + signedInOrgId + "\"}";
        Abxr.OnInputRequested = (type, prompt, domain, error) => Abxr.OnInputSubmitted("sam@example.com");

        Abxr.StartAuthentication();
        yield return WaitFor(() => _reports.Count > 0, 10f);
        Assert.AreEqual((true, (string)null), _reports.Single());
        Assert.AreEqual(signedInOrgId, Abxr.GetOrgId(), "Online, from the sign-in.");

        Relaunch();
        UseOrgToken();
        ModifyConfig("orgID", "");
        _reports.Clear();
        Abxr.OnInputRequested = (type, prompt, domain, error) => Abxr.OnInputSubmitted("sam@example.com");
        _offline = true;

        Abxr.StartAuthentication();
        yield return WaitFor(() => _reports.Count > 0, 10f);

        Assert.AreEqual((true, (string)null), _reports.Single(), "Signed in offline.");
        Assert.IsFalse(AbxrSubsystem.Instance.AuthServiceForTesting.Authenticated, "Nothing reached the backend.");
        Assert.AreEqual(signedInOrgId, Abxr.GetOrgId(), "Offline, from the last online sign-in.");
    }

    // ── Cached telemetry setting (D4) ────────────────────────

    [UnityTest]
    public IEnumerator OrgTelemetryOff_FromTheLastConfig_StopsAutomaticTelemetry_AndDropsTelemetry()
    {
        var created = new List<AbxrObserver.Record>();
        FullTeardownForAppSwitch();
        File.WriteAllText(Path.Combine(QueueRoot, "settings.json"),
            "{\"last\":\"k\",\"entries\":{\"k\":{\"automaticTelemetry\":false}}}");
        BaseSetUpForAppSwitch();
        CreateSubsystem();
        AbxrObserver.ResetForTesting();
        AbxrObserver.OnRecordCreated += created.Add;
        try
        {
            Assert.IsFalse(AbxrSubsystem.Instance.AutomaticTelemetryRunningForTesting, "Off at Start(), before any config arrives.");

            Abxr.Telemetry("Heart Rate", new Dictionary<string, string> { ["bpm"] = "80" });
            Abxr.Event("with snapshot?");
            yield return null;

            var telemetry = created.Where(r => r.Kind == AbxrObserver.RecordKind.Telemetry).ToList();
            Assert.AreEqual("Heart Rate", telemetry.Single().Name, "The app's telemetry call is reported, and nothing automatic.");
            Assert.AreEqual(AbxrObserver.DropReason.TelemetryOff, telemetry.Single().DropReason, "Not kept while the org has telemetry off, and the observer says why.");
            Assert.IsTrue(created.Any(r => r.Name == "with snapshot?"), "Events still record.");

            AbxrSubsystem.Instance.AuthServiceForTesting.OnConfigReceived(new ConfigPayload { enableAutomaticTelemetry = true });
            Assert.IsTrue(AbxrSubsystem.Instance.AutomaticTelemetryRunningForTesting, "This launch's config turns it back on.");
        }
        finally { AbxrObserver.ResetForTesting(); }
    }

    [Test]
    public void TrackAutoTelemetry_SurvivesTheConfig()
    {
        FullTeardownForAppSwitch();
        BaseSetUpForAppSwitch();
        ModifyConfig("enableAutomaticTelemetry", false);
        CreateSubsystem();
        Abxr.TrackAutoTelemetry();
        Assert.IsTrue(AbxrSubsystem.Instance.AutomaticTelemetryRunningForTesting);

        AbxrSubsystem.Instance.AuthServiceForTesting.OnConfigReceived(new ConfigPayload { enableAutomaticTelemetry = true });

        Assert.IsTrue(AbxrSubsystem.Instance.AutomaticTelemetryRunningForTesting, "The app asked for it; only the org turning it off stops it.");
        AbxrSubsystem.Instance.AuthServiceForTesting.OnConfigReceived(new ConfigPayload { enableAutomaticTelemetry = false });
        Assert.IsFalse(AbxrSubsystem.Instance.AutomaticTelemetryRunningForTesting);
    }

    [Test]
    public void NothingCached_AutomaticTelemetryWaitsForTheConfig()
    {
        FullTeardownForAppSwitch();
        File.Delete(Path.Combine(QueueRoot, "settings.json"));
        BaseSetUpForAppSwitch();
        CreateSubsystem();

        Assert.IsFalse(AbxrSubsystem.Instance.AutomaticTelemetryRunningForTesting);
    }

    // ── Clear and upload status (D9, D11) ────────────────────

    [UnityTest]
    public IEnumerator ClearQueuedData_DeletesEverySession_WithoutEndingTheSession()
    {
        _offline = true;
        SimulateAuth();
        Abxr.Event("old", null, sendTelemetry: false);
        Abxr.StartNewSession();
        yield return null;
        SimulateAuth();
        Abxr.Event("new", null, sendTelemetry: false);
        Assert.AreEqual(2, Abxr.GetUploadStatus().PendingSessions);
        Assert.GreaterOrEqual(Abxr.GetPendingUploadCount(), 2);

        Abxr.ClearQueuedData();

        Assert.AreEqual(0, Abxr.GetPendingUploadCount());
        Assert.IsTrue(Abxr.GetUploadStatus().AllUploaded);
        Assert.IsTrue(AbxrSubsystem.Instance.AuthServiceForTesting.Authenticated, "The session goes on.");
    }

    [UnityTest]
    public IEnumerator UploadStatus_ReportsPending_ThenAllUploaded()
    {
        var statuses = new List<Abxr.UploadStatus>();
        Action<Abxr.UploadStatus> onStatus = statuses.Add;
        Abxr.OnUploadStatusChanged += onStatus;
        try
        {
            SimulateAuth();
            Abxr.Event("tracked", null, sendTelemetry: false);
            yield return WaitFor(() => statuses.Any(s => s.PendingRecords > 0), 3f);
            AbxrSubsystem.Instance.RestTransportForTesting.ForceSend();
            yield return WaitFor(() => statuses.Count > 0 && statuses.Last().AllUploaded && statuses.Last().UploadedRecords > 0, 5f);

            // The live session can hold a few records from startup (scene events) besides this one.
            Assert.IsTrue(statuses.Any(s => s.PendingRecords >= 1 && s.PendingSessions == 1 && !s.AllUploaded));
            Assert.IsTrue(statuses.Last().AllUploaded);
            Assert.GreaterOrEqual(statuses.Last().UploadedRecords, 1);
        }
        finally { Abxr.OnUploadStatusChanged -= onStatus; }
    }

    // ── Storage ──────────────────────────────────────────────

    /// <summary>Signs in offline with the cached email policy: answers the prompt with answer ("**skip**" for guest access).</summary>
    private IEnumerator SignInOffline(string answer)
    {
        CachePolicy("email");
        _configBody = "{\"authMechanism\":{\"type\":\"email\",\"prompt\":\"Sign in\",\"domain\":\"\"}}";
        Abxr.OnInputRequested = (type, prompt, domain, error) => Abxr.OnInputSubmitted(answer);
        _offline = true;
        Abxr.StartAuthentication();
        yield return WaitFor(() => _reports.Count > 0, 10f);
        Assert.AreEqual((true, (string)null), _reports.Single());
        Assert.IsFalse(AbxrSubsystem.Instance.AuthServiceForTesting.Authenticated, "Signed in offline, without a token.");
    }

    private static void WriteProgressAndCalibration()
    {
        Abxr.StorageSetEntry("progress", new Dictionary<string, string> { ["level"] = "3" }, Abxr.StorageScope.User);
        Abxr.StorageSetEntry("calibration", new Dictionary<string, string> { ["height"] = "1.7" }, Abxr.StorageScope.Device, Abxr.StoragePolicy.AppendHistory);
    }

    /// <summary>lib-backend: user-scope storage from a session with no user refuses the whole request.</summary>
    private LocalRestServer.Answer? RefuseUserStorage(string path, string body) =>
        path == StoragePath && body.Contains("\"scope\":\"user\"")
            ? new LocalRestServer.Answer(403, "{\"detail\":\"User not logged in. Cannot store data on behalf of user\"}")
            : Answer(path, body);

    [UnityTest]
    public IEnumerator StorageWrittenBeforeTheSessionSignedIn_UploadsWhenItsReplayed()
    {
        _server.Respond = (path, body) => path == AuthPath && !_offline
            ? new LocalRestServer.Answer(200, LocalRestServer.AuthSuccessBody(userId: body.Contains("sam@example.com") ? "user-sam" : null))
            : Answer(path, body);
        yield return SignInOffline("sam@example.com");
        string offlineSession = AbxrSubsystem.Instance.AuthServiceForTesting.SessionId;

        WriteProgressAndCalibration();

        Assert.AreEqual(2, Queue.PendingLive(RecordStream.Storage), "Kept with the session, not dropped as NotAuthenticated.");
        Abxr.EndSession();
        Assert.AreEqual(1, Queue.SealedSessions().Count);

        _offline = false;
        SimulateAuth(); // the next session's sign-in proves the connection
        yield return WaitFor(() => Queue.SealedSessions().Count == 0, 10f);

        Assert.AreEqual(0, Queue.SealedSessions().Count, "Replayed and deleted.");
        Assert.IsTrue(_server.Bodies(AuthPath).Any(b => b.Contains("\"sessionId\":\"" + offlineSession + "\"") && b.Contains("sam@example.com")),
            "Signed in again with the offline answer, which names the user.");
        string storage = string.Join("\n", _server.Bodies(StoragePath));
        StringAssert.Contains("\"level\":\"3\"", storage);
        StringAssert.Contains("\"scope\":\"user\"", storage);
        StringAssert.Contains("\"height\":\"1.7\"", storage);
        StringAssert.Contains("\"keepPolicy\":\"appendHistory\"", storage);
    }

    [UnityTest]
    public IEnumerator UserStorage_FromASessionThatSkippedTheSignIn_IsDroppedOnReplay_AndTheRestUploads()
    {
        _server.Respond = RefuseUserStorage;
        yield return SignInOffline("**skip**");
        WriteProgressAndCalibration();
        Abxr.EndSession();

        _offline = false;
        SimulateAuth();
        yield return WaitFor(() => Queue.SealedSessions().Count == 0, 10f);

        Assert.AreEqual(0, Queue.SealedSessions().Count, "Done, instead of retried on every launch.");
        string storage = string.Join("\n", _server.Bodies(StoragePath));
        StringAssert.Contains("\"height\":\"1.7\"", storage);
        StringAssert.DoesNotContain("\"scope\":\"user\"", storage);
    }

    [UnityTest]
    public IEnumerator UserStorage_WrittenBeforeTheUserIsSynced_WaitsForTheSync()
    {
        // No sign-in policy: device auth signs in without a user, then SetUserData's sign-in names the one set offline.
        CachePolicy("none");
        _server.Respond = (path, body) =>
        {
            if (path == AuthPath && !_offline && body.Contains("\"custom\"") && body.Contains("sam"))
            {
                System.Threading.Thread.Sleep(3000); // the sync's answer is slow
                return new LocalRestServer.Answer(200, LocalRestServer.AuthSuccessBody(userId: "user-sam"));
            }
            return Answer(path, body);
        };
        LogAssert.Expect(LogType.Error, new Regex(Regex.Escape("Authentication failure: Device authentication failed")));
        _offline = true;
        Abxr.StartAuthentication();
        yield return WaitFor(() => _reports.Count > 0, 10f);

        Abxr.SetUserId("sam");
        Abxr.StorageSetEntry("progress", new Dictionary<string, string> { ["level"] = "3" }, Abxr.StorageScope.User);
        _offline = false;
        yield return WaitFor(() => AbxrSubsystem.Instance.AuthServiceForTesting.Authenticated, 15f);
        AbxrSubsystem.Instance.RestTransportForTesting.ForceSend(); // while the sync is still out
        yield return WaitFor(() => Queue.PendingLive(RecordStream.Storage) == 0, 10f);

        Assert.AreEqual(0, Queue.PendingLive(RecordStream.Storage));
        Assert.IsTrue(_server.Bodies(StoragePath).Any(b => b.Contains("\"level\":\"3\"") && b.Contains("\"scope\":\"user\"")),
            "Sent once the sync named the user, not dropped as NoUser while it was out.");
    }

    [UnityTest]
    public IEnumerator UserStorage_WrittenAsTheSessionSignsIn_WaitsForTheUserSync()
    {
        // As above, but written once signed in without a user: in the OnAuthCompleted(true) handler, just before the sync
        // of the user data set offline starts, and while that sync is out.
        CachePolicy("none");
        _server.Respond = (path, body) =>
        {
            if (path == AuthPath && !_offline && body.Contains("\"custom\"") && body.Contains("sam"))
            {
                System.Threading.Thread.Sleep(3000); // the sync's answer is slow
                return new LocalRestServer.Answer(200, LocalRestServer.AuthSuccessBody(userId: "user-sam"));
            }
            return Answer(path, body);
        };
        Action<bool, string> writeOnSignIn = (success, _) =>
        {
            if (success) Abxr.StorageSetEntry("handler", new Dictionary<string, string> { ["step"] = "1" }, Abxr.StorageScope.User);
        };
        Abxr.OnAuthCompleted += writeOnSignIn;
        try
        {
            LogAssert.Expect(LogType.Error, new Regex(Regex.Escape("Authentication failure: Device authentication failed")));
            _offline = true;
            Abxr.StartAuthentication();
            yield return WaitFor(() => _reports.Count > 0, 10f);

            Abxr.SetUserId("sam");
            _offline = false;
            yield return WaitFor(() => AbxrSubsystem.Instance.AuthServiceForTesting.Authenticated, 15f);
            Assert.IsFalse(AuthResponse.HasUser(AbxrSubsystem.Instance.AuthServiceForTesting.ResponseData), "Signed in without a user.");
            Abxr.StorageSetEntry("progress", new Dictionary<string, string> { ["level"] = "3" }, Abxr.StorageScope.User);
            Assert.AreEqual(2, Queue.PendingLive(RecordStream.Storage), "Both kept with the session, not dropped as NoUser.");
            AbxrSubsystem.Instance.RestTransportForTesting.ForceSend(); // while the sync is still out
            yield return WaitFor(() => Queue.PendingLive(RecordStream.Storage) == 0, 10f);
        }
        finally { Abxr.OnAuthCompleted -= writeOnSignIn; }

        Assert.AreEqual(0, Queue.PendingLive(RecordStream.Storage));
        var userStorage = _server.Bodies(StoragePath).Where(b => b.Contains("\"scope\":\"user\"")).ToList();
        Assert.IsTrue(userStorage.Any(b => b.Contains("\"step\":\"1\"")), "The handler's write was sent once the sync named the user.");
        Assert.IsTrue(userStorage.Any(b => b.Contains("\"level\":\"3\"")), "The write made during the sync was sent once it named the user.");
    }

    [UnityTest]
    public IEnumerator UserStorage_WrittenBeforeASignInWithoutAUser_IsDropped_InsteadOfHoldingUpTheSession()
    {
        var sent = new List<AbxrObserver.SendResult>();
        AbxrObserver.ResetForTesting();
        AbxrObserver.OnRecordsSent += sent.Add;
        try
        {
            _server.Respond = RefuseUserStorage;
            yield return SignInOffline("**skip**");
            WriteProgressAndCalibration();

            _offline = false;
            yield return WaitFor(() => AbxrSubsystem.Instance.AuthServiceForTesting.Authenticated, 15f);
            AbxrSubsystem.Instance.RestTransportForTesting.ForceSend();
            yield return WaitFor(() => Queue.PendingLive(RecordStream.Storage) == 0, 5f);

            Assert.AreEqual(0, Queue.PendingLive(RecordStream.Storage), "Nothing is left holding up the session's storage.");
            string storage = string.Join("\n", _server.Bodies(StoragePath));
            StringAssert.Contains("\"height\":\"1.7\"", storage);
            StringAssert.DoesNotContain("\"scope\":\"user\"", storage);
            Assert.IsTrue(sent.Any(r => r.Status == AbxrObserver.SendStatus.Dropped && r.DropReason == AbxrObserver.DropReason.NoUser),
                "The observer hears why it was dropped.");
        }
        finally { AbxrObserver.ResetForTesting(); }
    }
}
