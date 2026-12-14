// Copyright (c) 2026 ArborXR. All rights reserved.
// PlayMode: the device-auth loop retries transient failures with backoff, latches refusals for the session, and stops
// when EndSession or StartNewSession clears the session it belonged to. It reports its first transient failure as
// OnAuthCompleted(false), then only a later success. SetUserData while the sign-in is under way (device auth out or
// retrying, GET config out, the sign-in prompt up) is saved with the session and synced once it signs in.
// Drives the real AbxrAuthService with a scripted transport, so no network is involved.
// AuthFailureClassificationTests (EditMode) pins the classification table itself.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using AbxrLib.Runtime;
using AbxrLib.Runtime.Core;
using AbxrLib.Runtime.Services.Transport;
using AbxrLib.Runtime.Types;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.TestTools;

[TestFixture]
public class AuthRetryTests : AbxrPlayModeTestBase
{
    private static readonly AuthTransportResult Offline =
        new AuthTransportResult(false, null, false, 0, networkError: true);
    private static readonly AuthTransportResult Unauthorized =
        new AuthTransportResult(false, "{\"detail\":\"Invalid app token\"}", true, 401);
    /// <summary>A valid success without a token: the backend wants user authentication next (AuthResponse.IsValidSuccess).</summary>
    private static readonly AuthTransportResult UserAuthRequired =
        new AuthTransportResult(true, "{\"appId\":\"12345678-1234-1234-1234-123456789012\"}", false, 200);
    /// <summary>A full success: a token (a JWT that expires in 2100) and a secret, so the REST data path can sign its requests.</summary>
    private static readonly AuthTransportResult Authorized = new AuthTransportResult(true,
        "{\"token\":\"eyJhbGciOiJub25lIn0.eyJleHAiOjQxMDI0NDQ4MDB9.sig\",\"secret\":\"test-secret\",\"appId\":\"12345678-1234-1234-1234-123456789012\"}",
        false, 200);
    private static readonly AuthTransportResult ServiceUnavailable =
        new AuthTransportResult(false, "<html>Service Unavailable</html>", false, 503);

    /// <summary>What OnAuthCompleted(false) carries when device auth fails offline and keeps retrying.</summary>
    private const string RetryingReport = "Device authentication failed (no connection); the SDK is retrying in the background.";

    [UnityTest]
    public IEnumerator DeviceAuth_Offline_RetriesWithBackoff()
    {
        var transport = UseScriptedTransport(Offline);
        // LogAssert matches expected logs in order: the first retry warning comes just before the report.
        LogAssert.Expect(LogType.Warning, new Regex(Regex.Escape("Retrying in 1 seconds")));
        ExpectRetryingReport();
        LogAssert.Expect(LogType.Warning, new Regex(Regex.Escape("Retrying in 2 seconds")));

        Abxr.StartAuthentication();
        yield return WaitFor(() => transport.AuthCalls >= 3, 15f);

        Assert.GreaterOrEqual(transport.AuthCalls, 3, "An offline launch must keep retrying, not latch as rejected.");
        Assert.IsTrue(AbxrSubsystem.Instance.AuthServiceForTesting.IsAuthenticationAttemptActive);
    }

    [UnityTest]
    public IEnumerator DeviceAuth_FirstTransientFailure_ReportsFalseOnce()
    {
        // Apps start without auth on OnAuthCompleted(false), as they did when every failure latched, while the SDK retries.
        var transport = UseScriptedTransport(Offline);
        var results = new List<bool>();
        var errors = new List<string>();
        Abxr.OnAuthCompleted += (success, error) => { results.Add(success); errors.Add(error); };
        ExpectRetryingReport();

        Abxr.StartAuthentication();
        yield return WaitFor(() => results.Count >= 1, 5f);

        CollectionAssert.AreEqual(new[] { false }, results);
        Assert.AreEqual(RetryingReport, errors[0], "The message must say that the SDK keeps retrying.");
        Assert.AreEqual(1, transport.AuthCalls, "The report comes with the first failure, not after a retry.");
        Assert.IsTrue(AbxrSubsystem.Instance.AuthServiceForTesting.IsAuthenticationAttemptActive, "Reporting false must not end the attempt.");
    }

    [UnityTest]
    public IEnumerator DeviceAuth_FurtherTransientFailures_DoNotReportAgain()
    {
        var transport = UseScriptedTransport(Offline);
        transport.AnswerNextWith(Offline);
        transport.AnswerNextWith(ServiceUnavailable);
        var results = new List<bool>();
        Abxr.OnAuthCompleted += (success, error) => results.Add(success);
        ExpectRetryingReport();

        Abxr.StartAuthentication();
        yield return WaitFor(() => transport.AuthCalls >= 3, 15f);

        Assert.GreaterOrEqual(transport.AuthCalls, 3);
        CollectionAssert.AreEqual(new[] { false }, results, "Later transient failures of the same attempt, of any kind, must not report again.");
        Assert.IsTrue(AbxrSubsystem.Instance.AuthServiceForTesting.IsAuthenticationAttemptActive);
    }

    [UnityTest]
    public IEnumerator DeviceAuth_RetrySucceeds_ReportsTrueAfterTheFalse()
    {
        var transport = UseScriptedTransport(Authorized);
        transport.AnswerNextWith(Offline);
        transport.AnswerNextWith(Offline);
        var results = new List<bool>();
        Abxr.OnAuthCompleted += (success, error) => results.Add(success);
        ExpectRetryingReport();
        var auth = AbxrSubsystem.Instance.AuthServiceForTesting;

        Abxr.StartAuthentication();
        yield return WaitFor(() => results.Count >= 2, 10f);

        CollectionAssert.AreEqual(new[] { false, true }, results, "A retry that succeeds must report true after the false.");
        Assert.AreEqual(3, transport.AuthCalls);
        Assert.IsTrue(auth.Authenticated);
        Assert.IsFalse(auth.IsAuthenticationAttemptActive);
    }

    [UnityTest]
    public IEnumerator DeviceAuth_RefusalAfterRetrying_LatchesWithoutReportingAgain()
    {
        var transport = UseScriptedTransport(Unauthorized);
        transport.AnswerNextWith(Offline);
        var results = new List<bool>();
        Abxr.OnAuthCompleted += (success, error) => results.Add(success);
        ExpectRetryingReport();
        LogAssert.Expect(LogType.Error, new Regex(Regex.Escape("Authentication failure: Invalid app token (device authentication stopped retrying")));
        var auth = AbxrSubsystem.Instance.AuthServiceForTesting;

        Abxr.StartAuthentication();
        yield return WaitFor(() => transport.AuthCalls >= 2 && !auth.IsAuthenticationAttemptActive, 5f);

        Assert.AreEqual(2, transport.AuthCalls);
        Assert.IsFalse(auth.IsAuthenticationAttemptActive, "A refusal ends the attempt.");
        CollectionAssert.AreEqual(new[] { false }, results, "The app already has this attempt's failure; the refusal must not report another.");

        // The refusal latched: a new call reports the latch without reaching the API.
        LogAssert.Expect(LogType.Error, new Regex(Regex.Escape("Authentication failure: Authentication was rejected by the API")));
        Abxr.StartAuthentication();
        yield return WaitFor(() => results.Count >= 2, 5f);

        CollectionAssert.AreEqual(new[] { false, false }, results);
        Assert.AreEqual(2, transport.AuthCalls, "A refusal must not reach the API again this session.");
    }

    [UnityTest]
    public IEnumerator DeviceAuth_HandlerThatThrowsOnTheReport_DoesNotStopTheRetries()
    {
        // The report runs app code inside the retry loop. Uncaught, an exception there would end the loop and leave the
        // attempt active, so the SDK would never authenticate or accept StartAuthentication() again this session.
        var transport = UseScriptedTransport(Authorized);
        transport.AnswerNextWith(Offline);
        var results = new List<bool>();
        Abxr.OnAuthCompleted += (success, error) =>
        {
            results.Add(success);
            if (!success) throw new InvalidOperationException("app handler failed");
        };
        ExpectRetryingReport();
        LogAssert.Expect(LogType.Error, new Regex(Regex.Escape("An OnAuthCompleted handler threw while device authentication was retrying")));

        Abxr.StartAuthentication();
        yield return WaitFor(() => results.Count >= 2, 5f);

        CollectionAssert.AreEqual(new[] { false, true }, results, "A handler that throws on the report must not stop the retries.");
        Assert.IsTrue(AbxrSubsystem.Instance.AuthServiceForTesting.Authenticated);
    }

    [UnityTest]
    public IEnumerator DeviceAuth_Offline_SaysOncePerAttemptThatItIsRetrying()
    {
        // Release builds drop warnings, so the retry warning alone would leave a stuck headset's log silent. The report's
        // failure log is an error, which release builds keep.
        var transport = UseScriptedTransport(Offline);
        var errorLines = new List<string>();
        Application.LogCallback onLog = (message, stackTrace, type) =>
        {
            if (type == LogType.Error && message.Contains("retrying in the background")) errorLines.Add(message);
        };
        Application.logMessageReceived += onLog;
        ExpectRetryingReport();
        try
        {
            Abxr.StartAuthentication();
            yield return WaitFor(() => transport.AuthCalls >= 3, 15f);

            Assert.GreaterOrEqual(transport.AuthCalls, 3);
            Assert.AreEqual(1, errorLines.Count, "The retry is announced once per attempt, not on every retry.");
            StringAssert.Contains("(no connection)", errorLines[0]);
        }
        finally
        {
            Application.logMessageReceived -= onLog;
        }
    }

    [UnityTest]
    public IEnumerator DeviceAuth_RetriesWhileTimeScaleIsZero()
    {
        var transport = UseScriptedTransport(Offline);
        ExpectRetryingReport();
        float savedTimeScale = Time.timeScale;
        Time.timeScale = 0f;
        try
        {
            Abxr.StartAuthentication();
            yield return WaitFor(() => transport.AuthCalls >= 2, 5f);

            Assert.GreaterOrEqual(transport.AuthCalls, 2, "An app paused with timeScale 0 while it waits for auth must still get retries.");
        }
        finally
        {
            Time.timeScale = savedTimeScale;
        }
    }

    [UnityTest]
    public IEnumerator DeviceAuth_Unauthorized_LatchesForTheSession()
    {
        var transport = UseScriptedTransport(Unauthorized);
        var results = new List<bool>();
        Abxr.OnAuthCompleted += (success, error) => results.Add(success);
        LogAssert.Expect(LogType.Error, new Regex(Regex.Escape("Authentication failure: Invalid app token")));
        LogAssert.Expect(LogType.Error, new Regex(Regex.Escape("Authentication failure: Authentication was rejected by the API")));

        Abxr.StartAuthentication();
        yield return WaitFor(() => results.Count == 1, 5f);
        Abxr.StartAuthentication();
        yield return WaitFor(() => results.Count == 2, 5f);

        CollectionAssert.AreEqual(new[] { false, false }, results);
        Assert.AreEqual(1, transport.AuthCalls, "A refusal must not reach the API again this session, even when the app asks.");
    }

    [UnityTest]
    public IEnumerator DeviceAuth_UnauthorizedWithoutErrorBody_ReportsARefusal()
    {
        // What the REST transport produces for a bare 401: the empty body passes through as is.
        var transport = UseScriptedTransport(AbxrTransportRest.ToAuthResult(UnityWebRequest.Result.ProtocolError, 401, ""));
        string reported = null;
        Abxr.OnAuthCompleted += (success, error) => reported = error;
        const string refusal = "Authentication was rejected by the API (credentials invalid or denied).";
        LogAssert.Expect(LogType.Error, new Regex(Regex.Escape("Authentication failure: " + refusal)));

        Abxr.StartAuthentication();
        yield return WaitFor(() => reported != null, 5f);

        Assert.AreEqual(refusal, reported);
        Assert.AreEqual(1, transport.AuthCalls);
    }

    [UnityTest]
    public IEnumerator DeviceAuth_EndSessionWhileRetrying_StopsRetrying()
    {
        var transport = UseScriptedTransport(Offline);
        var results = new List<bool>();
        Abxr.OnAuthCompleted += (success, error) => results.Add(success);
        ExpectRetryingReport();

        Abxr.StartAuthentication();
        yield return WaitFor(() => results.Count >= 1, 5f);
        Abxr.EndSession();
        // The first retry was due one second after the first failure.
        yield return new WaitForSeconds(2.5f);

        Assert.AreEqual(1, transport.AuthCalls, "EndSession must stop the retries of the session it ended.");
        CollectionAssert.AreEqual(new[] { false }, results, "An ended session must report nothing after its first failure.");
        Assert.IsFalse(AbxrSubsystem.Instance.AuthServiceForTesting.IsAuthenticationAttemptActive);

        // A new attempt reports its own first failure.
        ExpectRetryingReport();
        Abxr.StartAuthentication();
        yield return WaitFor(() => results.Count >= 2, 5f);
        Assert.AreEqual(2, transport.AuthCalls, "StartAuthentication after EndSession must send a request, not be ignored as already in progress.");
        CollectionAssert.AreEqual(new[] { false, false }, results);
    }

    [UnityTest]
    public IEnumerator DeviceAuth_EndSessionWhileRetrying_ReportsNothingLate()
    {
        // The retry in flight when the session ends would succeed. The ended attempt must neither report it nor apply it.
        var transport = UseScriptedTransport(Offline);
        transport.AnswerNextWith(Offline);
        transport.AnswerNextWith(UserAuthRequired);
        bool releaseRetry = false;
        transport.HoldCall = call => call == 2 && !releaseRetry;
        var results = new List<bool>();
        Abxr.OnAuthCompleted += (success, error) => results.Add(success);
        ExpectRetryingReport();
        var auth = AbxrSubsystem.Instance.AuthServiceForTesting;

        Abxr.StartAuthentication();
        yield return WaitFor(() => results.Count >= 1 && transport.AuthCalls >= 2, 5f);
        Assert.AreEqual(2, transport.AuthCalls, "The retry must be in flight before the session ends.");
        Abxr.EndSession();
        releaseRetry = true;
        // Long enough for the late success to be applied, and for a further retry, had the attempt carried on.
        yield return new WaitForSecondsRealtime(2.5f);

        CollectionAssert.AreEqual(new[] { false }, results, "After EndSession the ended attempt must report nothing, not even its late success.");
        Assert.IsFalse(auth.Authenticated);
        Assert.IsNull(auth.ResponseData.AppId, "The late success must not be applied after EndSession.");
        Assert.AreEqual(2, transport.AuthCalls, "The ended attempt must not retry.");
        Assert.AreEqual(0, transport.ConfigCalls, "The ended attempt must not go on to fetch config.");
    }

    [UnityTest]
    public IEnumerator DeviceAuth_EndSessionWhileTheServiceBinds_SendsNoRequest()
    {
        // After an EndSession the service is unbound, so the next attempt binds it again and waits up to 10 seconds first.
        var transport = UseScriptedTransport(Authorized);
        transport.IsServiceTransport = true;
        transport.HoldBind = true;
        var results = new List<bool>();
        Abxr.OnAuthCompleted += (success, error) => results.Add(success);

        Abxr.StartAuthentication();
        yield return WaitFor(() => transport.AuthCalls >= 1, 5f);
        Abxr.EndSession();
        transport.HoldBind = false;
        yield return null;
        yield return null;

        Assert.AreEqual(0, transport.RequestsSent, "The service must not be asked to authenticate a session EndSession cleared.");
        CollectionAssert.IsEmpty(results);
        Assert.IsFalse(AbxrSubsystem.Instance.AuthServiceForTesting.Authenticated);
    }

    [UnityTest]
    public IEnumerator DeviceAuth_StartNewSessionDuringRequest_DropsTheOldAttempt()
    {
        var transport = UseScriptedTransport(Offline);
        transport.Hold = true;
        var results = new List<bool>();
        Abxr.OnAuthCompleted += (success, error) => results.Add(success);
        // Only the new session's attempt reports its failure.
        ExpectRetryingReport();
        var retryWarnings = new List<string>();
        Application.LogCallback onLog = (message, stackTrace, type) =>
        {
            if (type == LogType.Warning && message.Contains("Retrying in")) retryWarnings.Add(message);
        };
        Application.logMessageReceived += onLog;
        try
        {
            Abxr.StartAuthentication();
            yield return WaitFor(() => transport.AuthCalls >= 1, 5f);
            Abxr.StartNewSession();
            yield return WaitFor(() => transport.AuthCalls >= 2, 1f);
            Assert.AreEqual(2, transport.AuthCalls, "StartNewSession must start its own device auth, not wait on the old attempt.");

            // Both requests now fail as offline. The new session's attempt waits at least a second before its next retry.
            transport.Hold = false;
            yield return new WaitForSeconds(0.5f);

            Assert.AreEqual(1, retryWarnings.Count, "Only the new session's attempt may retry; the old attempt's late response must be dropped.");
            CollectionAssert.AreEqual(new[] { false }, results, "Only the new session's attempt may report its failure.");
            Assert.IsTrue(AbxrSubsystem.Instance.AuthServiceForTesting.IsAuthenticationAttemptActive);
        }
        finally
        {
            Application.logMessageReceived -= onLog;
        }
    }

    [UnityTest]
    public IEnumerator DeviceAuth_StartNewSessionDuringRequest_DropsALateSuccess()
    {
        var transport = UseScriptedTransport(Offline);
        transport.AnswerNextWith(UserAuthRequired);
        bool releaseOldRequest = false;
        // The old session's request succeeds only after StartNewSession; the new session's request stays in flight.
        transport.HoldCall = call => call == 1 ? !releaseOldRequest : true;
        bool completed = false;
        Abxr.OnAuthCompleted += (success, error) => completed = true;
        var auth = AbxrSubsystem.Instance.AuthServiceForTesting;

        Abxr.StartAuthentication();
        yield return WaitFor(() => transport.AuthCalls >= 1, 5f);
        Abxr.StartNewSession();
        yield return WaitFor(() => transport.AuthCalls >= 2, 1f);
        releaseOldRequest = true;
        yield return new WaitForSecondsRealtime(0.25f);

        Assert.IsNull(auth.ResponseData.AppId, "The old session's late success must not be applied to the new session.");
        Assert.IsFalse(auth.Authenticated);
        Assert.AreEqual(0, transport.ConfigCalls, "The old attempt must not go on to fetch config.");
        Assert.IsFalse(completed);
    }

    [UnityTest]
    public IEnumerator DeviceAuth_StartNewSessionDuringConfigFetch_DropsTheOldConfig()
    {
        var transport = UseScriptedTransport(Offline);
        transport.AnswerNextWith(UserAuthRequired);
        transport.HoldCall = call => call >= 2;
        transport.HoldConfig = true;
        transport.ConfigJson = "{\"launcherAppID\":\"old-session-launcher\"}";
        bool completed = false;
        Abxr.OnAuthCompleted += (success, error) => completed = true;

        Abxr.StartAuthentication();
        yield return WaitFor(() => transport.ConfigCalls >= 1, 5f);
        Abxr.StartNewSession();
        yield return WaitFor(() => transport.AuthCalls >= 2, 1f);
        transport.HoldConfig = false;
        yield return new WaitForSecondsRealtime(0.25f);

        Assert.AreEqual(1, transport.ConfigCalls);
        Assert.AreNotEqual("old-session-launcher", Configuration.Instance.launcherAppID, "The old session's config must not be applied after StartNewSession.");
        Assert.IsFalse(completed);
    }

    [UnityTest]
    public IEnumerator SetUserData_EndSessionDuringSync_ReportsTheSyncAsFailed()
    {
        var transport = UseScriptedTransport(Offline);
        transport.Hold = true;
        SimulateAuth();
        bool? synced = null;
        string syncError = null;
        Abxr.OnUserDataSyncCompleted = (success, error) => { synced = success; syncError = error; };

        Abxr.SetUserId("user-1");
        yield return WaitFor(() => transport.AuthCalls >= 1, 5f);
        Abxr.EndSession();
        transport.Hold = false;
        yield return WaitFor(() => synced.HasValue, 2f);

        Assert.AreEqual(false, synced, "A sync cut off by EndSession must still be reported.");
        Assert.AreEqual("The session ended before user data was synced.", syncError);
    }

    [UnityTest]
    public IEnumerator SetUserData_WhileTheFirstRequestIsOut_IsSavedWithTheSession()
    {
        // An app names each learner right after StartNewSession, before device auth has answered.
        var transport = UseScriptedTransport(Offline);
        transport.Hold = true;
        Abxr.StartAuthentication();
        yield return WaitFor(() => transport.AuthCalls >= 1, 5f);

        Abxr.SetUserId("learner-1");

        Assert.AreEqual("learner-1", transport.LastSignIn?.userData?["id"],
            "User data set while device auth is out must be saved with the session, so a replay sends it.");
        Abxr.EndSession();
        transport.Hold = false;
    }

    [UnityTest]
    public IEnumerator SetUserData_WhileDeviceAuthRetriesOffline_IsSavedWithTheSession()
    {
        // An app with no login records offline: OnAuthCompleted(false) says the SDK is retrying, and the app goes on.
        var transport = UseScriptedTransport(Offline);
        ExpectRetryingReport();
        bool reported = false;
        Abxr.OnAuthCompleted += (success, error) => reported = true;
        Abxr.StartAuthentication();
        yield return WaitFor(() => reported, 5f);

        Abxr.SetUserData("learner-2", new Dictionary<string, string> { ["cohort"] = "a" });

        var saved = transport.LastSignIn?.userData;
        Assert.IsNotNull(saved, "User data set while device auth retries offline must be saved with the session.");
        Assert.AreEqual("learner-2", saved["id"]);
        Assert.AreEqual("a", saved["cohort"]);
    }

    [UnityTest]
    public IEnumerator SetUserData_WhileOffline_SyncsOnceTheSessionSignsIn()
    {
        var transport = UseScriptedTransport(Authorized);
        transport.AnswerNextWith(Offline);
        ExpectRetryingReport();
        bool reported = false;
        bool? synced = null;
        Abxr.OnAuthCompleted += (success, error) => reported = true;
        Abxr.OnUserDataSyncCompleted = (success, error) => synced = success;
        Abxr.StartAuthentication();
        yield return WaitFor(() => reported, 5f);

        Abxr.SetUserId("learner-3");
        yield return WaitFor(() => synced.HasValue, 10f);

        Assert.AreEqual(true, synced, "Once the session signs in, the user data set offline must be synced.");
        Assert.AreEqual("custom", transport.LastPayload.authMechanism?["type"]);
        Assert.AreEqual("learner-3", transport.LastPayload.authMechanism?["id"]);
    }

    [UnityTest]
    public IEnumerator SetUserData_WhileGetConfigIsOut_SyncsOnceTheSessionSignsIn()
    {
        // Device auth has answered, and OnAuthCompleted waits on GET config (about 0.3 s online).
        var transport = UseScriptedTransport(Authorized);
        transport.HoldConfig = true;
        bool reported = false;
        bool? synced = null;
        Abxr.OnAuthCompleted += (success, error) => reported = success;
        Abxr.OnUserDataSyncCompleted = (success, error) => synced = success;
        Abxr.StartAuthentication();
        yield return WaitFor(() => transport.ConfigCalls >= 1, 5f);

        Abxr.SetUserData("learner-4", new Dictionary<string, string> { ["cohort"] = "c" });
        Assert.AreEqual("learner-4", transport.LastSignIn?.userData?["id"], "User data set while GET config is out must be saved with the session.");
        transport.HoldConfig = false;
        yield return WaitFor(() => synced.HasValue, 10f);

        Assert.IsTrue(reported);
        Assert.AreEqual(true, synced, "Once the session signs in, the user data set during GET config must be synced.");
        Assert.AreEqual("custom", transport.LastPayload.authMechanism?["type"]);
        Assert.AreEqual("learner-4", transport.LastPayload.authMechanism?["id"]);
        Assert.AreEqual("c", transport.LastPayload.authMechanism?["cohort"]);
    }

    [UnityTest]
    public IEnumerator SetUserData_WhileTheSignInPromptIsUp_SyncsAfterTheAnswer()
    {
        var transport = UseScriptedTransport(Authorized, new AuthMechanism { type = "text", prompt = "Employee ID", domain = "" });
        transport.ConfigJson = "{}";
        bool prompted = false;
        bool reported = false;
        bool? synced = null;
        Abxr.OnInputRequested = (type, prompt, domain, error) => prompted = true;
        Abxr.OnAuthCompleted += (success, error) => reported = success;
        Abxr.OnUserDataSyncCompleted = (success, error) => synced = success;
        Abxr.StartAuthentication();
        yield return WaitFor(() => prompted, 10f);
        Assert.IsTrue(prompted, "The sign-in asks for an answer.");

        Abxr.SetUserData(null, new Dictionary<string, string> { ["cohort"] = "D" });
        Abxr.OnInputSubmitted("Sam");
        yield return WaitFor(() => synced.HasValue, 10f);

        Assert.IsTrue(reported, "The answer signs in.");
        Assert.AreEqual(true, synced, "The user data set while the prompt was up must be synced after the answer.");
        Assert.AreEqual("custom", transport.LastPayload.authMechanism?["type"]);
        Assert.AreEqual("Sam", transport.LastPayload.authMechanism?["id"], "With no id of its own, the sync keeps the user the answer named.");
        Assert.AreEqual("D", transport.LastPayload.authMechanism?["cohort"]);
    }

    [UnityTest]
    public IEnumerator SetUserData_AfterATextAnswer_WhenTheOrgKeepsNoPii_KeepsTheUserTheAnswerNamed()
    {
        var transport = UseScriptedTransport(Authorized, new AuthMechanism { type = "text", prompt = "Employee ID", domain = "" });
        yield return AnswerThenSetUserData(transport, "Sam");

        // lib-backend names a text answer's user by the answer as typed, and a custom sign-in's by its id (else email, name or
        // username), dropping the user when there's none. With PII off it sends back no id for the SDK to resend.
        Assert.AreEqual("custom", transport.LastPayload.authMechanism?["type"]);
        Assert.AreEqual("Sam", transport.LastPayload.authMechanism?["id"]);
        Assert.AreEqual("B", transport.LastPayload.authMechanism?["cohort"]);
    }

    [UnityTest]
    public IEnumerator SetUserData_AfterAnEmailAnswer_WhenTheOrgKeepsNoPii_KeepsTheUserTheAnswerNamed()
    {
        var transport = UseScriptedTransport(Authorized, new AuthMechanism { type = "email", prompt = "Email", domain = "" });
        yield return AnswerThenSetUserData(transport, " Sam@Example.com");

        // lib-backend lowercases and trims an email answer before naming its user, but takes a custom sign-in's email as sent.
        Assert.AreEqual("custom", transport.LastPayload.authMechanism?["type"]);
        Assert.AreEqual("sam@example.com", transport.LastPayload.authMechanism?["id"]);
        Assert.AreEqual("B", transport.LastPayload.authMechanism?["cohort"]);
    }

    [UnityTest]
    public IEnumerator SetUserData_WithAnIdAfterAnAnswer_SendsTheAppsId()
    {
        var transport = UseScriptedTransport(Authorized, new AuthMechanism { type = "text", prompt = "Employee ID", domain = "" });
        yield return AnswerThenSetUserData(transport, "Sam", id: "learner-7");

        Assert.AreEqual("learner-7", transport.LastPayload.authMechanism?["id"]);
    }

    /// <summary>Signs in with the answer (the scripted success carries no userData, as lib-backend's does when the org keeps no PII), then sets a cohort and waits for the sync.</summary>
    private IEnumerator AnswerThenSetUserData(ScriptedAuthTransport transport, string answer, string id = null)
    {
        bool reported = false;
        bool? synced = null;
        Abxr.OnInputRequested = (type, prompt, domain, error) => Abxr.OnInputSubmitted(answer);
        Abxr.OnAuthCompleted += (success, error) => reported = success;
        Abxr.OnUserDataSyncCompleted = (success, error) => synced = success;
        transport.ConfigJson = "{}"; // a failed GET config treats the sign-in as none
        Abxr.StartAuthentication();
        yield return WaitFor(() => reported, 10f);
        Assert.IsTrue(reported, "The answer signs in.");
        Assert.AreEqual(answer, transport.LastPayload.authMechanism?["prompt"]);

        Abxr.SetUserData(id, new Dictionary<string, string> { ["cohort"] = "B" });
        yield return WaitFor(() => synced.HasValue, 10f);
        Assert.AreEqual(true, synced);
    }

    /// <summary>Routes device auth through a transport that always answers with the given result, with valid-looking legacy credentials and a 1s base retry interval.</summary>
    private ScriptedAuthTransport UseScriptedTransport(AuthTransportResult response, AuthMechanism signIn = null)
    {
        var transport = new ScriptedAuthTransport(response);
        AbxrSubsystem.Instance.AuthServiceForTesting.SetTransportGetter(() => transport);
        SetRuntimeAuth(new RuntimeAuthConfig
        {
            authMechanism = signIn ?? new AuthMechanism { type = "none", prompt = "", domain = "" },
            useAppTokens = false,
            buildType = "development",
            appId = "12345678-1234-1234-1234-123456789012",
            // Must be a UUID: validation rejects any other orgId before the request reaches the transport.
            orgId = "87654321-4321-4321-4321-210987654321",
            authSecret = "test-secret"
        });
        ModifyConfig("sendRetryIntervalSeconds", 1);
        // A host whose AbxrLib asset sets unit-test SSO would otherwise make every success start a SetUserData re-auth
        // (an extra transport call), and make SimulateAuth start one too. BaseSetUp turns this back on for the next test.
        AbxrSubsystem.UnitTestSsoSimulationFromConfigAllowed = false;
        return transport;
    }

    /// <summary>The subsystem logs every reported failure as an error, and LogAssert fails a test on an error it did not expect.</summary>
    private static void ExpectRetryingReport()
        => LogAssert.Expect(LogType.Error, new Regex(Regex.Escape("Authentication failure: " + RetryingReport)));

    private static IEnumerator WaitFor(Func<bool> condition, float timeoutSeconds)
    {
        float deadline = Time.realtimeSinceStartup + timeoutSeconds;
        while (!condition() && Time.realtimeSinceStartup < deadline)
            yield return null;
    }

    /// <summary>Also used by PairingIdentityTests, which checks the identity each request carried.</summary>
    internal sealed class ScriptedAuthTransport : IAbxrTransport
    {
        private readonly AuthTransportResult _response;
        private readonly Queue<AuthTransportResult> _nextResponses = new Queue<AuthTransportResult>();
        public int AuthCalls { get; private set; }
        /// <summary>The identity fields of the latest request, copied: the SDK reuses one payload object.</summary>
        public AuthPayload LastPayload { get; private set; }
        public int ConfigCalls { get; private set; }
        /// <summary>While true, requests stay in flight: the transport was called but has not answered yet.</summary>
        public bool Hold { get; set; }
        /// <summary>Holds individual requests by their 1-based call number, on top of <see cref="Hold"/>.</summary>
        public Func<int, bool> HoldCall { get; set; } = call => false;
        /// <summary>While true, requests wait before going out, as the service's bind and wait after EndSession do.</summary>
        public bool HoldBind { get; set; }
        /// <summary>Requests that went out: called while the session was still current once <see cref="HoldBind"/> let them go.</summary>
        public int RequestsSent { get; private set; }
        /// <summary>While true, GET config stays in flight.</summary>
        public bool HoldConfig { get; set; }
        /// <summary>The GET config answer; null answers with a failure.</summary>
        public string ConfigJson { get; set; }

        public ScriptedAuthTransport(AuthTransportResult response) => _response = response;

        /// <summary>Answers the next request with this result instead of the default one.</summary>
        public void AnswerNextWith(AuthTransportResult response) => _nextResponses.Enqueue(response);

        /// <summary>True stands in for the ArborInsightsClient transport, which a handed-over session has to be given to.</summary>
        public bool IsServiceTransport { get; set; }
        public int HandoffCalls { get; private set; }
        /// <summary>The session given to the transport by the latest <see cref="ApplyAuthHandoffCoroutine"/>.</summary>
        public string LastHandoffJson { get; private set; }
        /// <summary>While true, giving a handed-over session to the transport stays in flight, as the service's bind and wait do.</summary>
        public bool HoldHandoff { get; set; }
        /// <summary>The answer to giving the transport a handed-over session; null means it takes it.</summary>
        public string HandoffFailure { get; set; }
        /// <summary>Handed-over sessions the transport took: given while still current, without a failure.</summary>
        public int HandoffsApplied { get; private set; }

        public IEnumerator AuthRequestCoroutine(AuthPayload payload, Func<bool> stillCurrent, Action<AuthTransportResult> onComplete)
        {
            int call = ++AuthCalls;
            while (HoldBind)
                yield return null;
            if (stillCurrent != null && !stillCurrent())
            {
                onComplete?.Invoke(new AuthTransportResult(false, "The session ended before the service was ready", false));
                yield break;
            }
            RequestsSent++;
            LastPayload = new AuthPayload
            {
                appToken = payload.appToken,
                orgToken = payload.orgToken,
                appId = payload.appId,
                orgId = payload.orgId,
                authSecret = payload.authSecret,
                appInstanceToken = payload.appInstanceToken,
                priorAppInstanceId = payload.priorAppInstanceId,
                deviceId = payload.deviceId,
                authMechanism = payload.authMechanism != null ? new Dictionary<string, string>(payload.authMechanism) : null
            };
            var response = _nextResponses.Count > 0 ? _nextResponses.Dequeue() : _response;
            while (Hold || HoldCall(call))
                yield return null;
            onComplete?.Invoke(response);
        }

        public IEnumerator ApplyAuthHandoffCoroutine(string sessionJson, Func<bool> stillCurrent, Action<bool, string> onComplete)
        {
            HandoffCalls++;
            LastHandoffJson = sessionJson;
            while (HoldHandoff)
                yield return null;
            if (stillCurrent != null && !stillCurrent())
            {
                onComplete?.Invoke(false, "The session ended before the service was ready");
                yield break;
            }
            if (HandoffFailure == null) HandoffsApplied++;
            onComplete?.Invoke(HandoffFailure == null, HandoffFailure);
        }

        public IEnumerator GetConfigCoroutine(Action<bool, string> onComplete)
        {
            ConfigCalls++;
            while (HoldConfig)
                yield return null;
            if (ConfigJson != null)
                onComplete?.Invoke(true, ConfigJson);
            else
                onComplete?.Invoke(false, "not scripted");
        }

        /// <summary>Events added while this is also the data transport (SetTransportForTesting).</summary>
        public readonly List<(string name, Dictionary<string, string> meta)> Events = new List<(string, Dictionary<string, string>)>();
        public int QuitCalls { get; private set; }
        /// <summary>Runs inside OnQuit, while the flush would send.</summary>
        public Action OnQuitCalled { get; set; }

        public bool AddEvent(string name, Dictionary<string, string> meta, long recordId = 0) { Events.Add((name, meta)); return true; }
        public bool AddTelemetry(string name, Dictionary<string, string> meta, long recordId = 0) => true;
        public bool AddLog(string logLevel, string text, Dictionary<string, string> meta, long recordId = 0) => true;
        public void ForceSend() { }
        public bool StorageAdd(string name, Dictionary<string, string> entry, Abxr.StorageScope scope, Abxr.StoragePolicy policy, long recordId = 0) => true;

        public IEnumerator StorageGetCoroutine(string name, Abxr.StorageScope scope, Action<List<Dictionary<string, string>>> onComplete)
        {
            onComplete?.Invoke(null);
            yield break;
        }

        public IEnumerator StorageDeleteCoroutine(Abxr.StorageScope scope, string name, Action<bool> onComplete)
        {
            onComplete?.Invoke(false);
            yield break;
        }

        public void OnQuit()
        {
            QuitCalls++;
            OnQuitCalled?.Invoke();
        }

        public void SealSession() { }
        public void ClearAllPending(AbxrObserver.DropReason reason) { }
        /// <summary>The latest sign-in the SDK saved with the session.</summary>
        public SavedSignIn LastSignIn { get; private set; }
        public void SaveSignIn(SavedSignIn signIn) => LastSignIn = signIn;
        public Abxr.UploadStatus GetUploadStatus() => default;
        public List<EventPayload> GetPendingEventsForTesting() => new List<EventPayload>();
        public List<LogPayload> GetPendingLogsForTesting() => new List<LogPayload>();
        public List<TelemetryPayload> GetPendingTelemetryForTesting() => new List<TelemetryPayload>();
    }
}
