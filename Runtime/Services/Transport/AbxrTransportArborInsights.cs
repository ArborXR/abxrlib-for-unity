using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using AbxrLib.Runtime.Core;
using AbxrLib.Runtime.Services.Platform;
using AbxrLib.Runtime.Types;
using Newtonsoft.Json;
using UnityEngine;

namespace AbxrLib.Runtime.Services.Transport
{
#if UNITY_ANDROID && !UNITY_EDITOR
    /// <summary>ArborInsightsClient (device service) implementation of IAbxrTransport. Forwards all calls to the service.</summary>
    internal class AbxrTransportArborInsights : IAbxrTransport
    {
        public bool IsServiceTransport => true;

        /// <summary>
        /// Binds again when the service is unbound (EndSession's OnQuit unbinds it), and waits until it is ready. The AAR doesn't
        /// rebind on its own: after Unbind() it sends calls to the old connection. onFailure(reason) when it can't bind in time.
        /// </summary>
        private static IEnumerator BindIfUnboundCoroutine(Action<string> onFailure)
        {
            if (ArborInsightsClient.IsServiceBound()) yield break;
            if (!ArborInsightsClient.Bind(null))
            {
                onFailure("ArborInsightsClient.Bind failed");
                yield break;
            }
            const int maxAttempts = 40;
            const float intervalSeconds = 0.25f;
            for (int i = 0; i < maxAttempts && !ArborInsightsClient.ServiceIsFullyInitialized(); i++)
                yield return new WaitForSecondsRealtime(intervalSeconds);
            if (!ArborInsightsClient.ServiceIsFullyInitialized())
                onFailure("ArborInsightsClient service not ready after bind");
        }

        public IEnumerator AuthRequestCoroutine(AuthPayload payload, Func<bool> stillCurrent, Action<AuthTransportResult> onComplete)
        {
            // If unbound (e.g. after EndSession), re-establish bind so StartAuthentication() works without StartNewSession.
            // Yields must be outside any try-catch block in C# iterators.
            string bindFailure = null;
            yield return BindIfUnboundCoroutine(reason => bindFailure = reason);
            if (bindFailure != null)
            {
                onComplete?.Invoke(new AuthTransportResult(false, bindFailure, false));
                yield break;
            }
            // EndSession or StartNewSession cleared the session during the wait, and the payload already carries the next one's id.
            if (stillCurrent != null && !stillCurrent())
            {
                onComplete?.Invoke(new AuthTransportResult(false, "The session ended before the service was ready", false));
                yield break;
            }

            try
            {
                string restUrl = Configuration.Instance.restUrl ?? "https://lib-backend.xrdm.app/";
                ArborInsightsClient.SetAuthPayloadForRequest(restUrl, payload);
                string responseJson = ArborInsightsClient.AuthRequest(payload.userId ?? "", Utils.DictToString(payload.authMechanism));
                // Device client (AAR/service) decides if the API rejected auth (e.g. 401/403); we only pass the flag.
                // It exposes no HTTP status, so the result's StatusCode stays 0.
                bool isAuthRejectedByApi = ArborInsightsClient.GetLastAuthRejected();
                // Use same success rule as auth service (AuthResponse.IsValidSuccess): full success or second-stage required.
                bool success = !string.IsNullOrEmpty(responseJson) && ParseAndCheckValidSuccess(responseJson);
                if (!success)
                    Logcat.Warning($"AuthRequest failed: {(string.IsNullOrEmpty(responseJson) ? "(empty)" : responseJson)}");
                onComplete?.Invoke(new AuthTransportResult(success, responseJson, isAuthRejectedByApi));
            }
            catch (Exception ex)
            {
                Logcat.Error($"ArborInsights auth failed: {ex.Message}");
                onComplete?.Invoke(new AuthTransportResult(false, ex.Message, false));
            }
            yield return null;
        }

        /// <summary>
        /// The service has no session for a handoff otherwise, since a handoff skips AuthRequestCoroutine. A handoff adopted
        /// while the app runs follows EndSession, which unbound the service, so this binds again and waits first.
        /// </summary>
        public IEnumerator ApplyAuthHandoffCoroutine(string sessionJson, Func<bool> stillCurrent, Action<bool, string> onComplete)
        {
            string bindFailure = null;
            yield return BindIfUnboundCoroutine(reason => bindFailure = reason);
            if (bindFailure != null)
            {
                onComplete?.Invoke(false, bindFailure);
                yield break;
            }
            // EndSession or a newer handoff replaced this session during the wait, and the service must not end up holding it.
            if (stillCurrent != null && !stillCurrent())
            {
                onComplete?.Invoke(false, "The session ended before the service was ready");
                yield break;
            }
            int result;
            try
            {
                // The full auth response JSON, so the service sets apiToken/apiSecret/restUrl together and accepts events at once.
                result = ArborInsightsClient.SetAuthFromHandoff(sessionJson, Configuration.Instance?.restUrl ?? "");
            }
            catch (Exception ex)
            {
                Logcat.Error($"ArborInsights SetAuthFromHandoff failed: {ex.Message}");
                result = (int)AbxrResult.NOT_INITIALIZED;
            }
            if (result == (int)AbxrResult.OK)
                onComplete?.Invoke(true, null);
            else
                onComplete?.Invoke(false, $"SetAuthFromHandoff returned {(AbxrResult)result}");
        }

        public IEnumerator GetConfigCoroutine(Action<bool, string> onComplete)
        {
            try
            {
                string configJson = ArborInsightsClient.GetAppConfig();
                onComplete?.Invoke(!string.IsNullOrEmpty(configJson), configJson);
            }
            catch (Exception ex)
            {
                Logcat.Error($"ArborInsights GetAppConfig failed: {ex.Message}");
                onComplete?.Invoke(false, ex.Message);
            }
            yield return null;
        }

        // The client app queues and sends, so these always accept the record. Its records get no send result.
        public bool AddEvent(string name, Dictionary<string, string> meta, long observerId = 0)
        {
            ArborInsightsClient.Event(name ?? "", meta ?? new Dictionary<string, string>());
            return true;
        }

        public bool AddTelemetry(string name, Dictionary<string, string> meta, long observerId = 0)
        {
            ArborInsightsClient.AddTelemetryEntry(name ?? "", meta ?? new Dictionary<string, string>());
            return true;
        }

        public bool AddLog(string logLevel, string text, Dictionary<string, string> meta, long observerId = 0)
        {
            var dict = meta ?? new Dictionary<string, string>();
            string level = (logLevel ?? "").ToUpperInvariant();
            if (level == "DEBUG") ArborInsightsClient.LogDebug(text ?? "", dict);
            else if (level == "INFO") ArborInsightsClient.LogInfo(text ?? "", dict);
            else if (level == "WARN") ArborInsightsClient.LogWarn(text ?? "", dict);
            else if (level == "ERROR") ArborInsightsClient.LogError(text ?? "", dict);
            else if (level == "CRITICAL") ArborInsightsClient.LogCritical(text ?? "", dict);
            else ArborInsightsClient.LogInfo(text ?? "", dict);
            return true;
        }

        public void ForceSend()
        {
            try { ArborInsightsClient.ForceSendUnsent(); } catch { /* ignore */ }
        }

        public bool StorageAdd(string name, Dictionary<string, string> entry, global::Abxr.StorageScope scope, global::Abxr.StoragePolicy policy, long observerId = 0)
        {
            long t = Utils.GetUnityTime();
            string iso = DateTimeOffset.FromUnixTimeMilliseconds(t).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
            var p = new StoragePayload
            {
                timestamp = iso,
                keepPolicy = Utils.PascalToCamelCase(policy.ToString()),
                name = name,
                data = new List<Dictionary<string, string>> { entry ?? new Dictionary<string, string>() },
                scope = Utils.PascalToCamelCase(scope.ToString())
            };
            string json = JsonConvert.SerializeObject(p);
            bool keepLatest = policy == global::Abxr.StoragePolicy.KeepLatest;
            bool sessionData = scope == global::Abxr.StorageScope.User;
            if (name == "state")
                ArborInsightsClient.StorageSetDefaultEntryFromString(json, keepLatest, "unity", sessionData);
            else
                ArborInsightsClient.StorageSetEntryFromString(name, json, keepLatest, "unity", sessionData);
            return true;
        }

        public IEnumerator StorageGetCoroutine(string name, global::Abxr.StorageScope scope, Action<List<Dictionary<string, string>>> onComplete)
        {
            string scopeParam = Utils.PascalToCamelCase(scope.ToString());
            string raw = ArborInsightsClient.StorageGetEntryAsString(name ?? "state", scopeParam);
            List<Dictionary<string, string>> result = null;
            if (!string.IsNullOrEmpty(raw))
            {
                string json = raw;
                // Device service can return a JSON-encoded string (leading "); unwrap one level so we parse the inner content.
                if (raw.Length >= 2 && raw[0] == '"' && raw[raw.Length - 1] == '"')
                {
                    try { json = JsonConvert.DeserializeObject<string>(raw); } catch { /* use raw as-is */ }
                }
                try
                {
                    var payload = JsonConvert.DeserializeObject<StoragePayload>(json);
                    if (payload?.data != null && payload.data.Count > 0)
                        result = payload.data;
                    else
                    {
                        var list = JsonConvert.DeserializeObject<List<Dictionary<string, string>>>(json);
                        if (list != null && list.Count > 0)
                            result = list;
                        else
                        {
                            var single = JsonConvert.DeserializeObject<Dictionary<string, string>>(json);
                            if (single != null && single.Count > 0)
                                result = new List<Dictionary<string, string>> { single };
                        }
                    }
                }
                catch
                {
                    // Device service returns AbxrDictStrings.toString(): comma-separated key=value (e.g. "device_progress=75%,device_last_checkpoint=mid").
                    result = ParseKeyValueCommaSeparated(json);
                }
                if (result == null || result.Count == 0)
                    Logcat.Warning("Storage GET parse failed: could not parse response as JSON or key=value format.");
            }
            onComplete?.Invoke(result);
            yield return null;
        }

        /// <summary>Parses device service format: key=value,key=value (AbxrDictStrings.toString()). Escapes: \\ and \".</summary>
        private static List<Dictionary<string, string>> ParseKeyValueCommaSeparated(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var dict = new Dictionary<string, string>();
            int i = 0;
            while (i < text.Length)
            {
                int eq = text.IndexOf('=', i);
                if (eq < 0) break;
                string key = UnescapeKeyValue(text.Substring(i, eq - i));
                i = eq + 1;
                int nextComma = text.IndexOf(',', i);
                string value = nextComma < 0 ? UnescapeKeyValue(text.Substring(i)) : UnescapeKeyValue(text.Substring(i, nextComma - i));
                i = nextComma < 0 ? text.Length : nextComma + 1;
                dict[key ?? ""] = value ?? "";
            }
            if (dict.Count == 0) return null;
            return new List<Dictionary<string, string>> { dict };
        }

        private static string UnescapeKeyValue(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            var sb = new System.Text.StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == '\\' && i + 1 < s.Length)
                {
                    char n = s[i + 1];
                    if (n == '\\') { sb.Append('\\'); i++; }
                    else if (n == '"') { sb.Append('"'); i++; }
                    else sb.Append(s[i]);
                }
                else
                    sb.Append(s[i]);
            }
            return sb.ToString();
        }

        public IEnumerator StorageDeleteCoroutine(global::Abxr.StorageScope scope, string name, Action<bool> onComplete)
        {
            if (string.IsNullOrEmpty(name))
                ArborInsightsClient.StorageRemoveMultipleEntries(scope == global::Abxr.StorageScope.User);
            else if (name == "state")
                ArborInsightsClient.StorageRemoveDefaultEntry();
            else
                ArborInsightsClient.StorageRemoveEntry(name);
            onComplete?.Invoke(true);
            yield return null;
        }

        public void OnQuit()
        {
            ArborInsightsClient.Unbind();
        }

        public void SealSession()
        {
            // No-op; the service owns its session.
        }

        public void ClearAllPending(AbxrObserver.DropReason reason)
        {
            // No-op; service session is cleared on Unbind.
        }

        public void SaveSignIn(SavedSignIn signIn) { }

        public global::Abxr.UploadStatus GetUploadStatus() => default;

        public List<EventPayload> GetPendingEventsForTesting() => new List<EventPayload>();
        public List<LogPayload> GetPendingLogsForTesting() => new List<LogPayload>();
        public List<TelemetryPayload> GetPendingTelemetryForTesting() => new List<TelemetryPayload>();

        /// <summary>Parses auth response and returns true if valid success (same rule as auth service: token/modules or appId-only for second-stage).</summary>
        private static bool ParseAndCheckValidSuccess(string responseJson)
        {
            if (string.IsNullOrWhiteSpace(responseJson)) return false;
            try
            {
                var parsed = JsonConvert.DeserializeObject<AuthResponse>(responseJson);
                return AuthResponse.IsValidSuccess(parsed);
            }
            catch
            {
                return false;
            }
        }
    }
#endif
}
