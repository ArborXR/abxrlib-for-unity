/*
 * Copyright (c) 2024 ArborXR. All rights reserved.
 * 
 * AbxrLib for Unity - Utility Functions
 * 
 * This file contains utility functions and helper methods used throughout AbxrLib
 * - Cryptographic functions (SHA256, CRC32)
 * - JWT token decoding and validation
 * - Network utilities (IP address detection, URL building)
 * - Command line and Android intent parameter parsing
 * - Data conversion and formatting utilities
 * 
 * These utilities provide low-level functionality that supports the main AbxrLib API.
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Mail;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using AbxrLib.Runtime.Types;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;

namespace AbxrLib.Runtime.Core
{
    /// <summary>
    /// Extension methods for string serialization and deserialization
    /// </summary>
    public static class StringExtensions
    {
        /// <summary>
        /// Extension method for escaping strings in StringList and AbxrDictStrings for serializing into comma-separated single string.
        /// </summary>
        public static string EscapeForSerialization(this string str)
        {
            StringBuilder sOut = new StringBuilder();
            foreach (char c in str)
            {
                switch (c)
                {
                    case '\\':
                        sOut.Append("\\\\");
                        break;
                    case '\"':
                        sOut.Append("\\\"");
                        break;
                    case ',':
                    case '=':
                        sOut.Append(c);
                        break;
                    default:
                        sOut.Append(c);
                        break;
                }
            }
            return sOut.ToString();
        }

        /// <summary>
        /// Extension method for de-escaping strings into StringList from serialized comma-separated single string.
        /// </summary>
        public static void UnescapeAndDeserialize(this string str, Action<string> addStringAction)
        {
            StringBuilder sOut = new StringBuilder();
            bool bEscapedState = false;
            foreach (char c in str)
            {
                switch (c)
                {
                    case '\\':
                        if (bEscapedState) { sOut.Append(c); bEscapedState = false; }
                        else bEscapedState = true;
                        break;
                    case ',':
                        if (bEscapedState) sOut.Append(c);
                        else { addStringAction(sOut.ToString()); sOut.Clear(); }
                        bEscapedState = false;
                        break;
                    default:
                        sOut.Append(c);
                        bEscapedState = false;
                        break;
                }
            }
            if (sOut.Length > 0) addStringAction(sOut.ToString());
        }

        /// <summary>
        /// Extension method for de-escaping strings into AbxrDictStrings from serialized comma-separated single string.
        /// </summary>
        public static void UnescapeAndDeserialize(this string str, Action<string, string> addKeyValueAction)
        {
            StringBuilder sFirst = new StringBuilder();
            StringBuilder sSecond = new StringBuilder();
            bool bEscapedState = false;
            bool bOnFirst = true;
            foreach (char c in str)
            {
                switch (c)
                {
                    case '\\':
                        if (bEscapedState) { if (bOnFirst) sFirst.Append(c); else sSecond.Append(c); bEscapedState = false; }
                        else bEscapedState = true;
                        break;
                    case '=':
                        if (bEscapedState) { if (bOnFirst) sFirst.Append(c); else sSecond.Append(c); }
                        else bOnFirst = false;
                        bEscapedState = false;
                        break;
                    case ',':
                        if (bEscapedState) { if (bOnFirst) sFirst.Append(c); else sSecond.Append(c); }
                        else
                        {
                            addKeyValueAction(sFirst.ToString(), sSecond.ToString());
                            sFirst.Clear();
                            sSecond.Clear();
                            bOnFirst = true;
                        }
                        bEscapedState = false;
                        break;
                    default:
                        if (bOnFirst) sFirst.Append(c); else sSecond.Append(c);
                        bEscapedState = false;
                        break;
                }
            }
            if (sFirst.Length > 0 && sSecond.Length > 0 && !bOnFirst)
                addKeyValueAction(sFirst.ToString(), sSecond.ToString());
        }

        /// <summary>
        /// Extension method for converting Dictionary to useful-for-debug-output form.
        /// </summary>
        public static string Stringify(this Dictionary<string, string> dict)
        {
            StringBuilder sb = new StringBuilder();
            bool bFirst = true;
            sb.Append("{");
            foreach (KeyValuePair<string, string> kvp in dict)
            {
                if (!bFirst) sb.Append(",");
                else bFirst = false;
                sb.Append($"{kvp.Key}={kvp.Value}");
            }
            sb.Append("}");
            return sb.ToString();
        }

        public static List<string> ToList(this string[] asz)
        {
            var lszRet = new List<string>();
            if (asz != null) foreach (string s in asz) lszRet.Add(s);
            return lszRet;
        }
    }

    /// <summary>
    /// Utility functions and helper methods for AbxrLib
    /// 
    /// This class provides low-level utility functions used throughout the AbxrLib system,
    /// including cryptographic operations, network utilities, data parsing, and formatting.
    /// All methods are static and designed for internal use within the AbxrLib framework.
    /// </summary>
    public static class Utils
    {
        public static string StringListToString(List<string> lsz)
        {
            string result = "";
            if (lsz != null)
            {
                foreach (string sz in lsz)
                {
                    if (!string.IsNullOrEmpty(result)) result += ",";
                    result += sz.EscapeForSerialization();
                }
            }
            return result;
        }

        public static List<string> StringToStringList(string szList)
        {
            var lszRet = new List<string>();
            if (szList != null) szList.UnescapeAndDeserialize(s => lszRet.Add(s));
            return lszRet;
        }

        public static string StringArrayToString(string[] asz)
        {
            string result = "";
            if (asz != null)
            {
                foreach (string sz in asz)
                {
                    if (!string.IsNullOrEmpty(result)) result += ",";
                    result += sz.EscapeForSerialization();
                }
            }
            return result;
        }

        public static string[] StringToStringArray(string szList) => StringToStringList(szList).ToArray();

        public static string DictToString(Dictionary<string, string> dict)
        {
            string result = "";
            if (dict != null)
            {
                foreach (KeyValuePair<string, string> kvp in dict)
                {
                    if (!string.IsNullOrEmpty(result)) result += ",";
                    result += $"{kvp.Key.EscapeForSerialization()}={kvp.Value.EscapeForSerialization()}";
                }
            }
            return result;
        }

        public static Dictionary<string, string> StringToDict(string szDict)
        {
            var dictRet = new Dictionary<string, string>();
            if (szDict != null) szDict.UnescapeAndDeserialize((k, v) => dictRet.Add(k, v));
            return dictRet;
        }

        /// <summary>Converts PascalCase to camelCase (first character lower, rest unchanged). Use for API strings that expect camelCase (e.g. storage scope, policy).</summary>
        public static string PascalToCamelCase(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            return char.ToLowerInvariant(s[0]) + s.Substring(1);
        }

        public static long filetime_to_timet(long ft) => ft / 10000000L - 11644473600L;
        public static long timet_to_filetime(long tt) => (tt + 11644473600L) * 10000000L;

        public static string ComputeSha256Hash(string rawData)
        {
            using var sha256 = SHA256.Create();
            byte[] bytes = Encoding.UTF8.GetBytes(rawData);
            byte[] hash = sha256.ComputeHash(bytes);
            return Convert.ToBase64String(hash);
        }
	
        static readonly uint[] _table = GenerateTable();

        public static uint ComputeCRC(string input)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(input);
            uint crc = 0xFFFFFFFF;

            foreach (byte b in bytes)
            {
                byte index = (byte)((crc ^ b) & 0xFF);
                crc = (crc >> 8) ^ _table[index];
            }

            return ~crc;
        }

        private static uint[] GenerateTable()
        {
            uint[] retTable = new uint[256];
            const uint polynomial = 0xEDB88320;

            for (uint i = 0; i < retTable.Length; i++)
            {
                uint c = i;
                for (int j = 0; j < 8; j++)
                    c = (c & 1) != 0 ? (polynomial ^ (c >> 1)) : (c >> 1);
                retTable[i] = c;
            }

            return retTable;
        }
    
        public static Dictionary<string, object> DecodeJwt(string token)
        {
            try
            {
                if (string.IsNullOrEmpty(token))
                {
                    Logcat.Error("JWT token is null or empty");
                    return null;
                }

                string[] parts = token.Split('.');
                if (parts.Length != 3)
                {
                    Logcat.Error($"Invalid JWT token format - expected 3 parts, got {parts.Length}");
                    return null;
                }

                string payload = parts[1];
                if (string.IsNullOrEmpty(payload))
                {
                    Logcat.Error("JWT payload is empty");
                    return null;
                }

                payload = PadBase64(payload); // Ensure padding is correct
                byte[] bytes = Convert.FromBase64String(Base64UrlDecode(payload));
                string json = Encoding.UTF8.GetString(bytes);

                if (string.IsNullOrEmpty(json))
                {
                    Logcat.Error("JWT payload decoded to empty JSON");
                    return null;
                }

                var result = JsonConvert.DeserializeObject<Dictionary<string, object>>(json);
                if (result == null)
                {
                    Logcat.Error("Failed to deserialize JWT payload JSON");
                    return null;
                }

                return result;
            }
            catch (FormatException ex)
            {
                Logcat.Error($"JWT token format error: {ex.Message}");
                return null;
            }
            catch (JsonException ex)
            {
                Logcat.Error($"JWT JSON parsing error: {ex.Message}");
                return null;
            }
            catch (Exception ex)
            {
                Logcat.Error($"JWT decoding error: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Decodes a JWT payload without logging. Use when the string may not be a JWT (e.g. MDM SSO access token probe).
        /// </summary>
        public static Dictionary<string, object> TryDecodeJwtPayload(string token)
        {
            try
            {
                if (string.IsNullOrEmpty(token)) return null;
                string[] parts = token.Split('.');
                if (parts.Length != 3) return null;
                string payload = parts[1];
                if (string.IsNullOrEmpty(payload)) return null;
                payload = PadBase64(payload);
                byte[] bytes = Convert.FromBase64String(Base64UrlDecode(payload));
                string json = Encoding.UTF8.GetString(bytes);
                if (string.IsNullOrEmpty(json)) return null;
                return JsonConvert.DeserializeObject<Dictionary<string, object>>(json);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Stringifies a JWT payload claim for storage in UserData (nested objects/arrays as JSON).</summary>
        public static string JwtPayloadValueToString(object value)
        {
            if (value == null) return "";
            if (value is string s) return s;
            if (value is JToken jt)
                return jt.Type == JTokenType.String ? jt.Value<string>() ?? "" : jt.ToString(Formatting.None);
            return JsonConvert.SerializeObject(value);
        }

        /// <summary>
        /// Returns true when <paramref name="address"/> parses as a well-formed email (via <see cref="MailAddress"/>); outputs normalized address (e.g. casing per parser).
        /// </summary>
        public static bool TryNormalizePlausibleEmail(string address, out string normalizedEmail)
        {
            normalizedEmail = null;
            if (string.IsNullOrWhiteSpace(address)) return false;
            try
            {
                var m = new MailAddress(address.Trim());
                if (string.IsNullOrEmpty(m.Address) || m.Address.IndexOf('@') < 0) return false;
                normalizedEmail = m.Address;
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Extracts authentication data from an App Token (JWT) payload. Used only for legacy or optional appId/orgId extraction.
        /// </summary>
        /// <param name="appToken">The App Token JWT string</param>
        /// <returns>Dictionary containing extracted fields (appId, orgId if present), or null if token is invalid</returns>
        public static Dictionary<string, string> ExtractAppTokenData(string appToken)
        {
            if (string.IsNullOrEmpty(appToken))
            {
                return null;
            }

            Dictionary<string, object> jwtPayload = DecodeJwt(appToken);
            if (jwtPayload == null)
            {
                return null;
            }

            var result = new Dictionary<string, string>();

            // Extract appId (App token payload may contain appId or app_id; used for manifest insights_id when useAppTokens)
            if (jwtPayload.ContainsKey("appId") && jwtPayload["appId"] != null)
                result["appId"] = jwtPayload["appId"].ToString();
            else if (jwtPayload.ContainsKey("app_id") && jwtPayload["app_id"] != null)
                result["appId"] = jwtPayload["app_id"].ToString();

            // Extract orgId (optional in token payload)
            if (jwtPayload.ContainsKey("orgId") && jwtPayload["orgId"] != null)
                result["orgId"] = jwtPayload["orgId"].ToString();
            else if (jwtPayload.ContainsKey("org_id") && jwtPayload["org_id"] != null)
                result["orgId"] = jwtPayload["org_id"].ToString();
            return result;
        }

        /// <summary>
        /// Result structure containing all authentication configuration data extracted from config or tokens.
        /// Internal API - not intended for external use.
        /// </summary>
        internal struct AuthConfigData
        {
            public string appId; // legacy only
            public string orgId; // legacy only
            public string authSecret; // legacy only
            public string appToken;
            public string orgToken;
            public string buildType;
            public bool useAppTokens;
            public bool isValid;
            public string errorMessage;
        }

        /// <summary>
        /// Extracts all authentication configuration data from Configuration, handling both App Tokens and traditional config.
        /// Internal API - not intended for external use.
        /// </summary>
        /// <param name="config">The Configuration instance</param>
        /// <returns>AuthConfigData containing extracted values and validation status</returns>
        internal static AuthConfigData ExtractConfigData(Configuration config)
        {
            if (config == null)
            {
                return new AuthConfigData { isValid = false, errorMessage = "Configuration instance is null" };
            }

            return ExtractAuthConfigData(
                config.useAppTokens,
                config.buildType,
                config.appID,
                config.orgID,
                config.authSecret,
                config.appToken,
                config.orgToken);
        }

        /// <summary>
        /// Same as <see cref="ExtractConfigData(Configuration)"/> but reads the serialized asset (e.g. when Editor must load AbxrLib without going through <see cref="Configuration.Instance"/>).
        /// </summary>
        internal static AuthConfigData ExtractConfigData(AppConfig config)
        {
            if (config == null)
            {
                return new AuthConfigData { isValid = false, errorMessage = "AppConfig asset is null" };
            }

            return ExtractAuthConfigData(
                config.useAppTokens,
                config.buildType,
                config.appID,
                config.orgID,
                config.authSecret,
                config.appToken,
                config.orgToken);
        }

        private static AuthConfigData ExtractAuthConfigData(
            bool useAppTokens,
            string buildType,
            string appID,
            string orgID,
            string authSecret,
            string appToken,
            string orgToken)
        {
            var result = new AuthConfigData { isValid = false };

            result.buildType = !string.IsNullOrEmpty(buildType) ? buildType : "production";
            result.useAppTokens = useAppTokens;
            if (useAppTokens)
            {
                if (string.IsNullOrEmpty(appToken))
                {
                    result.errorMessage = "App identification not set.";
                    return result;
                }

                result.appToken = appToken;
                if (result.buildType == "production")
                    result.orgToken = null;
                else
                    result.orgToken = orgToken;
            }
            else
            {
                if (string.IsNullOrEmpty(appID))
                {
                    result.errorMessage = "App identification not set.";
                    return result;
                }

                result.appId = appID;

                if (result.buildType == "development" || result.buildType == "production_custom")
                {
                    result.orgId = orgID;
                    result.authSecret = authSecret;
                }
                else
                {
                    result.orgId = null;
                    result.authSecret = null;
                }
            }

            result.isValid = true;
            return result;
        }

        private static string Base64UrlDecode(string input)
        {
            return input.Replace('-', '+').Replace('_', '/');
        }

        /// <summary>
        /// Base64url-encodes bytes (no padding). Used for JWT compact serialization.
        /// </summary>
        private static string Base64UrlEncode(byte[] input)
        {
            if (input == null || input.Length == 0) return string.Empty;
            string base64 = Convert.ToBase64String(input);
            return base64.TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        /// <summary>
        /// Builds an OrgToken (dynamic) JWT for XRDM: payload { "orgId": orgId }, signed with HMAC-SHA256 using fingerprint as secret.
        /// </summary>
        /// <param name="orgId">Organization ID (e.g. from GetOrgId())</param>
        /// <param name="fingerprint">Secret used to sign the JWT (e.g. GetFingerprint())</param>
        /// <returns>JWT string in compact form, or null if inputs are invalid</returns>
        internal static string BuildOrgTokenDynamic(string orgId, string fingerprint)
        {
            if (string.IsNullOrEmpty(orgId) || string.IsNullOrEmpty(fingerprint))
                return null;
            try
            {
                const string headerJson = "{\"alg\":\"HS256\",\"typ\":\"JWT\"}";
                string payloadJson = JsonConvert.SerializeObject(new Dictionary<string, object> { { "orgId", orgId } });
                byte[] headerBytes = Encoding.UTF8.GetBytes(headerJson);
                byte[] payloadBytes = Encoding.UTF8.GetBytes(payloadJson);
                string headerB64 = Base64UrlEncode(headerBytes);
                string payloadB64 = Base64UrlEncode(payloadBytes);
                string message = headerB64 + "." + payloadB64;
                byte[] messageBytes = Encoding.UTF8.GetBytes(message);
                byte[] secretKey = Encoding.UTF8.GetBytes(fingerprint);
                using (var hmac = new HMACSHA256(secretKey))
                {
                    byte[] signature = hmac.ComputeHash(messageBytes);
                    return message + "." + Base64UrlEncode(signature);
                }
            }
            catch (Exception ex)
            {
                Logcat.Error($"BuildOrgTokenDynamic failed: {ex.Message}");
                return null;
            }
        }

        private static string PadBase64(string input)
        {
            switch (input.Length % 4)
            {
                case 2: return input + "==";
                case 3: return input + "=";
                default: return input;
            }
        }
    
        public static string GetIPAddress()
        {
            try
            {
                string hostName = Dns.GetHostName();
                IPHostEntry hostEntry = Dns.GetHostEntry(hostName);

                foreach (IPAddress ip in hostEntry.AddressList)
                {
                    if (ip.AddressFamily == AddressFamily.InterNetwork) // Check for IPv4 addresses
                    {
                        return ip.ToString();
                    }
                }
            }
            catch (Exception ex)
            {
                // Log error with consistent format and include network context
                Logcat.Error($"Failed to get local IP address: {ex.Message}\n" +
                              $"Exception Type: {ex.GetType().Name}\n" +
                              $"Stack Trace: {ex.StackTrace ?? "No stack trace available"}");
            }

            return "0.0.0.0";
        }
    
        /// <summary>Retry-After as delta-seconds or an HTTP date, clamped to [1, 3600]. defaultSeconds when missing or unreadable.</summary>
        internal static int ParseRetryAfter(string header, DateTime nowUtc, int defaultSeconds = 60)
        {
            if (!string.IsNullOrWhiteSpace(header))
            {
                string value = header.Trim();
                if (int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int seconds))
                    return ClampRetryAfter(seconds);
                DateTime? retryAt = ParseHttpDate(value);
                // Clamped before the cast: a date decades away doesn't fit an int.
                if (retryAt.HasValue)
                    return (int)Math.Min(Math.Max(Math.Ceiling((retryAt.Value - nowUtc).TotalSeconds), 1), 3600);
            }
            return defaultSeconds;
        }

        /// <summary>An HTTP date (RFC 1123, as in Date and Retry-After) in UTC, or null.</summary>
        internal static DateTime? ParseHttpDate(string header)
        {
            if (string.IsNullOrWhiteSpace(header)) return null;
            return DateTime.TryParseExact(header.Trim(), "r", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out DateTime value)
                ? value : (DateTime?)null;
        }

        private static int ClampRetryAfter(int seconds) => Math.Min(Math.Max(seconds, 1), 3600);

        public static void BuildRequest(UnityWebRequest request, string json)
        {
            byte[] bodyRaw = Encoding.UTF8.GetBytes(json);
            request.uploadHandler = new UploadHandlerRaw(bodyRaw);
            request.downloadHandler = new DownloadHandlerBuffer();
            request.SetRequestHeader("Content-Type", "application/json");
        }
    
        public static string BuildUrlWithParams(string baseUrl, Dictionary<string, string> queryParams)
        {
            var builder = new StringBuilder(baseUrl);
            if (queryParams != null && queryParams.Count > 0)
            {
                builder.Append("?");
                foreach (var queryParam in queryParams)
                {
                    builder.AppendFormat("{0}={1}&",
                        UnityWebRequest.EscapeURL(queryParam.Key),
                        UnityWebRequest.EscapeURL(queryParam.Value));
                }

                // Remove trailing '&'
                builder.Length -= 1;
            }
            return builder.ToString();
        }
    
        public static string GetQueryParam(string key, string url)
        {
            var questionMarkIndex = url.IndexOf('?');
            if (questionMarkIndex < 0) return "";
            var queryString = url.Substring(questionMarkIndex + 1);
            foreach (var keyValuePair in queryString.Split('&'))
            {
                var keyValueArray = keyValuePair.Split('=');
                if (keyValueArray.Length == 2 && Uri.UnescapeDataString(keyValueArray[0]) == key)
                {
                    return Uri.UnescapeDataString(keyValueArray[1]);
                }
            }
            return "";
        }

        /// <summary>
        /// Get command line argument value by key
        /// Searches through Unity's command line arguments for key=value pairs
        /// </summary>
        /// <param name="key">The argument key to search for</param>
        /// <returns>The argument value if found, empty string otherwise</returns>
        public static string GetCommandLineArg(string key)
        {
            string[] args = Environment.GetCommandLineArgs();
            
            // Pre-build the search strings to avoid repeated concatenation
            string keyEquals = key + "=";
            string doubleDashKey = "--" + key;
            string singleDashKey = "-" + key;
            int keyLength = key.Length;
            
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i].StartsWith(keyEquals))
                {
                    return args[i].Substring(keyLength + 1);
                }
                // Also check for space-separated arguments (--key value or -key value)
                if ((args[i] == doubleDashKey || args[i] == singleDashKey) && i + 1 < args.Length)
                {
                    return args[i + 1];
                }
            }
            return "";
        }

#if (UNITY_STANDALONE_WIN || UNITY_STANDALONE_OSX) && !UNITY_EDITOR
        private const string OrgTokenFileName = "arborxr_org_token.key";

        /// <summary>
        /// Returns the directory that contains the game executable on standalone desktop builds.
        /// </summary>
        public static string GetStandaloneExecutableDirectory()
        {
#if UNITY_STANDALONE_WIN
            var dataPath = Application.dataPath;
            var parent = Directory.GetParent(dataPath);
            return parent != null ? parent.FullName : "";
#elif UNITY_STANDALONE_OSX
            return Path.Combine(Application.dataPath, "MacOS");
#else
            return "";
#endif
        }

        /// <summary>
        /// Gets org_token for standalone desktop builds: first from command line (--org_token value or org_token=value),
        /// then from a file named arborxr_org_token.key in the same directory as the executable.
        /// </summary>
        public static string GetOrgTokenFromDesktopSources()
        {
            string token = GetCommandLineArg("org_token");
            if (!string.IsNullOrWhiteSpace(token))
                return token.Trim();

            string exeDir = GetStandaloneExecutableDirectory();
            if (string.IsNullOrEmpty(exeDir)) return "";

            string filePath = Path.Combine(exeDir, OrgTokenFileName);
            try
            {
                if (File.Exists(filePath))
                {
                    string content = File.ReadAllText(filePath);
                    if (!string.IsNullOrWhiteSpace(content))
                        return content.Trim();
                }
            }
            catch (Exception ex)
            {
                Logcat.Warning($"Could not read org token from {OrgTokenFileName}: {ex.Message}");
            }

            return "";
        }
#endif

        /// <summary>
        /// Get Android intent parameter value by key
        /// Uses Unity's Android activity to retrieve intent extras
        /// </summary>
        /// <param name="key">The intent parameter key to search for</param>
        /// <returns>The intent parameter value if found, empty string otherwise</returns>
        public static string GetAndroidIntentParam(string key)
        {
    #if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
                using var intent = activity.Call<AndroidJavaObject>("getIntent");
                
                // Check if the intent has the specified extra
                bool hasExtra = intent.Call<bool>("hasExtra", key);
                if (hasExtra)
                {
                    return intent.Call<string>("getStringExtra", key);
                }
            }
            catch (System.Exception ex)
            {
                // Log warning with consistent format and include Android context
                Logcat.Warning($"Failed to get Android intent parameter '{key}': {ex.Message}\n" +
                                $"Exception Type: {ex.GetType().Name}\n" +
                                $"Stack Trace: {ex.StackTrace ?? "No stack trace available"}");
            }
    #endif
            return "";
        }

        /// <summary>
        /// Removes an extra from the current activity's intent, so a later <see cref="GetAndroidIntentParam"/> doesn't
        /// return it again. Unity replaces that intent with each new one it's launched with (onNewIntent).
        /// </summary>
        public static void RemoveAndroidIntentParam(string key)
        {
    #if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
                using var intent = activity.Call<AndroidJavaObject>("getIntent");
                intent.Call("removeExtra", key);
            }
            catch (System.Exception ex)
            {
                Logcat.Warning($"Failed to remove Android intent parameter '{key}': {ex.Message}");
            }
    #endif
        }

        /// <summary>
        /// Get Android manifest metadata value by key
        /// Reads metadata from AndroidManifest.xml using ApplicationInfo
        /// </summary>
        /// <param name="key">The metadata key to search for</param>
        /// <returns>The metadata value if found, empty string otherwise</returns>
        public static string GetAndroidManifestMetadata(string key)
        {
    #if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
                using var packageManager = activity.Call<AndroidJavaObject>("getPackageManager");
                var packageName = activity.Call<string>("getPackageName");
                
                // Get ApplicationInfo with GET_META_DATA flag (0x00000080)
                using var appInfo = packageManager.Call<AndroidJavaObject>("getApplicationInfo", packageName, 0x00000080);
                using var metaData = appInfo.Get<AndroidJavaObject>("metaData");
                
                if (metaData != null)
                {
                    // Try to get as string first (most common case)
                    string stringValue = metaData.Call<string>("getString", key);
                    if (!string.IsNullOrEmpty(stringValue))
                    {
                        return stringValue;
                    }
                    
                    // Fallback: get as object and convert to string
                    object value = metaData.Call<object>("get", key);
                    if (value != null)
                    {
                        return value.ToString();
                    }
                }
            }
            catch (System.Exception ex)
            {
                // Log warning with consistent format and include Android context
                Logcat.Warning($"Failed to get Android manifest metadata '{key}': {ex.Message}\n" +
                                $"Exception Type: {ex.GetType().Name}\n" +
                                $"Stack Trace: {ex.StackTrace ?? "No stack trace available"}");
            }
    #endif
            return "";
        }
    
        /// <summary>
        /// The time a record is stamped with: the device's UTC clock, in Unix milliseconds.
        /// Despite the name it is not Unity's game clock (<c>Time.time</c>), which stops while the app is paused
        /// or <c>Time.timeScale</c> is 0, so records made after a headset slept were stamped in the past (SDK-97).
        /// </summary>
        public static long GetUnityTime() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        /// <summary>
        /// Convert raw module dictionaries to typed ModuleData objects.
        /// Internal helper for processing authentication response modules. Modules are sorted by order.
        /// </summary>
        public static List<ModuleData> ConvertToModuleDataList(List<Dictionary<string, object>> rawModules)
        {
            var moduleDataList = new List<ModuleData>();
            if (rawModules == null) return moduleDataList;
            try
            {
                var tempList = new List<ModuleData>();
                foreach (var rawModule in rawModules)
                {
                    var moduleId = rawModule.ContainsKey("id") ? rawModule["id"]?.ToString() : "";
                    var moduleName = rawModule.ContainsKey("name") ? rawModule["name"]?.ToString() : "";
                    var moduleTarget = rawModule.ContainsKey("target") ? rawModule["target"]?.ToString() : "";
                    var moduleOrder = 0;
                    if (rawModule.ContainsKey("order") && rawModule["order"] != null)
                        int.TryParse(rawModule["order"].ToString(), out moduleOrder);
                    tempList.Add(new ModuleData { Id = moduleId, Name = moduleName, Target = moduleTarget, Order = moduleOrder });
                }
                moduleDataList = tempList.OrderBy(m => m.Order).ToList();
            }
            catch (Exception ex)
            {
                Logcat.Error($"Failed to convert module data: {ex.Message}\nException Type: {ex.GetType().Name}\nStack Trace: {ex.StackTrace ?? "No stack trace available"}");
            }
            return moduleDataList;
        }

        /// <summary>
        /// Validates that a string is a valid HTTP/HTTPS URL
        /// </summary>
        /// <param name="url">The URL string to validate</param>
        /// <returns>True if the URL is valid, false otherwise</returns>
        public static bool IsValidUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return false;
                
            try
            {
                var uri = new Uri(url);
                return uri.Scheme == "http" || uri.Scheme == "https";
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// All active loaded objects of type <typeparamref name="T"/>.
        ///
        /// Object.FindObjectsOfType is deprecated from Unity 2022.2 in favour of FindObjectsByType, which makes
        /// sorting optional; FindObjectsByType does not exist before then, so the call is chosen per Editor version
        /// here rather than at each call site, and consumer projects see no deprecation warnings on either.
        /// </summary>
        /// <param name="sorted">
        /// Leave false when the caller looks at every result, which skips the sort. Pass true when it takes the first
        /// match and so needs the stable InstanceID ordering the old API always applied.
        /// </param>
        internal static T[] FindObjects<T>(bool sorted = false) where T : UnityEngine.Object
        {
#if UNITY_2022_2_OR_NEWER
            return UnityEngine.Object.FindObjectsByType<T>(
                sorted ? FindObjectsSortMode.InstanceID : FindObjectsSortMode.None);
#else
            return UnityEngine.Object.FindObjectsOfType<T>();
#endif
        }

        /// <summary>
        /// Finds the best available camera for gaze tracking and telemetry.
        /// Tries Camera.main, then XR HMD camera, then any active enabled camera.
        /// </summary>
        /// <returns>Camera transform if found, null otherwise</returns>
        public static Transform FindCameraTransform()
        {
            Camera mainCamera = Camera.main;
            if (mainCamera != null && mainCamera.enabled && mainCamera.gameObject.activeInHierarchy)
                return mainCamera.transform;

            try
            {
                var hmd = UnityEngine.XR.InputDevices.GetDeviceAtXRNode(UnityEngine.XR.XRNode.Head);
                if (hmd.isValid)
                {
                    // Sorted: the first acceptable camera wins, so the choice must not vary between runs.
                    Camera[] cameras = FindObjects<Camera>(sorted: true);
                    foreach (var cam in cameras)
                    {
                        if (cam != null && cam.enabled && cam.gameObject.activeInHierarchy)
                            return cam.transform;
                    }
                }
            }
            catch (System.Exception) { }

            Camera[] allCameras = FindObjects<Camera>(sorted: true);
            foreach (var cam in allCameras)
            {
                if (cam != null && cam.enabled && cam.gameObject.activeInHierarchy)
                    return cam.transform;
            }
            return null;
        }
    }
}