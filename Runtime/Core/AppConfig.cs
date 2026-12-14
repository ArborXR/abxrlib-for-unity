/*
 * Copyright (c) 2024 ArborXR. All rights reserved.
 *
 * Serialized AbxrLib settings (Resources/AbxrLib.asset). This file keeps the original script GUID
 * (90064ff7e10a4fe4b6ccb224c9cf8250) so existing projects' assets deserialize as <see cref="AppConfig"/>.
 * The file name must stay in sync with the class name: Unity resolves an asset's m_Script reference via
 * the file/class association, and a mismatch leaves the reference unresolvable ("The referenced script on
 * this Behaviour is missing!" plus a serialization-layout error on load). Editor and custom inspectors
 * edit this type only. At runtime, values are copied into <see cref="Configuration"/> (see RuntimeConfiguration.cs).
 */

using UnityEngine;

namespace AbxrLib.Runtime.Core
{
    /// <summary>
    /// ScriptableObject authored in the Unity Editor (Inspector / config UI). Runtime code uses <see cref="Configuration.Instance"/> instead.
    /// </summary>
    public class AppConfig : ScriptableObject
    {
        [Header("Build Type")]
        [Tooltip("Production: the SDK doesn't sign in with a saved OrgID and AuthSecret, but they stay in this asset and ship inside the build. Development: the SDK signs in with them. Production (Custom APK): kept for projects already saved on it; like Production for the API but requires and includes Organization Token for single-customer builds.")]
        public string buildType = "production";

        [Header("Application Identity")]
        [Tooltip("Legacy scheme only: the Application ID, required there.")] public string appID;
        [Tooltip("On the legacy scheme, Development and Production (Custom APK) builds sign in with it; in Production the device's MDM supplies it. On either scheme, Abxr.GetOrgId() returns it when no ArborXR client supplies one, until the app signs in and the backend returns its organization.")] public string orgID;
        [Tooltip("Legacy scheme only. Development and Production (Custom APK) builds sign in with it; in Production the device's MDM supplies it.")] public string authSecret;
        [HideInInspector]
        [Tooltip("Optional")] public string launcherAppID;

        [Header("App Tokens")]
        [Tooltip("On: authenticate with an App Token (JWT). Off only in a project that already uses the legacy App ID, Org ID, and Auth Secret scheme; new projects use an App Token.")] public bool useAppTokens = true;
        [Tooltip("App Token (JWT) from ArborXR Portal – identifies app and publisher. Required.")] public string appToken;
        [Tooltip("Organization Token (JWT). Required for Production (Custom APK); a customer's token is not self-serve, so contact ArborXR. Not used in Production. Development uses the App Token unless a token is already saved here.")] public string orgToken;

        [Header("Service Provider")]
        public string restUrl = "https://lib-backend.xrdm.app/";

        [Tooltip("Portal API origin for redeeming passcode pairing codes (MDM-less). https://api.xrdm.dev/ for development.")]
        public string pairingUrl = "https://api.xrdm.app/";

        [Header("UI Behavior Control")]
        [Tooltip("When enabled, UI panels will follow the camera. When disabled, panels will remain in fixed positions.")]
        public bool authUIFollowCamera = true;

        [Tooltip("When enabled, direct touch interaction will be used for UI elements instead of ray casting.")]
        public bool enableDirectTouchInteraction = true;

        [Tooltip("How far in front of the camera the UI panel should float (in meters).")]
        public float authUIDistanceFromCamera = 1.0f;

        [Header("Player Tracking")]
        public bool headsetTracking = true;
        public float positionTrackingPeriodSeconds = 1f;

        [Header("Target Gaze Tracking")]
        [Tooltip("Global default maximum distance for AbxrTarget occlusion checks (meters). 0 = unlimited. Individual AbxrTarget components can override.")]
        public float defaultMaxDistanceLimit = 50f;
        [Tooltip("Global default for auto-creating trigger colliders on AbxrTarget. Individual AbxrTarget components can override.")]
        public bool defaultAutoCreateTriggerCollider = true;

        [Header("Authentication Control")]
        [Tooltip("When enabled, authentication will start automatically on app launch. When disabled, you must manually call Abxr.StartAuthentication()")]
        public bool enableAutoStartAuthentication = true;

        [Tooltip("Delay in seconds before starting authentication (only applies when auto-start is enabled)")]
        public float authenticationStartDelay = 0f;

        [Tooltip("When enabled, the first module will start automatically on successful authentication")]
        public bool enableAutoStartModules = true;

        [Tooltip("When enabled, the next module in the sequence will automatically start after completion of a module")]
        public bool enableAutoAdvanceModules = true;

        [Tooltip("Allow returnTo Launcher. When enabled, an app that got its session through Auth Handoff exits once the assessment is fully complete (after EventAssessmentComplete(), or the last module's), first returning the session to the app that launched it if the handoff asked for that.")]
        public bool enableReturnTo = true;

        [Tooltip("When enabled, the PIN pad shows Guest Access (skip user identification). When disabled, KeyboardManager.skipButton is hidden at runtime. Custom PIN prefabs should assign skipButton like the default.")]
        public bool enablePinPadGuestAccess = true;

        [Tooltip("When enabled, the default pairing prompt shows Not now, so someone without a passcode can close it. Custom pairing UIs ignore this. When disabled, a prompt the app opens at launch can't be closed.")]
        public bool enablePairingDismiss = true;
        
        [Tooltip("When enabled, the user's IP Address will be sent during authentication.")]
        public bool recordIpAddress = false;

        [Header("Authentication Prefabs")]
        public GameObject KeyboardPrefab;
        public GameObject PinPrefab;

        [Header("Data Sending Rules")]
        public float telemetryTrackingPeriodSeconds = 10f;
        public float frameRateTrackingPeriodSeconds = 0.5f;
        public int sendRetriesOnFailure = 3;
        public int sendRetryIntervalSeconds = 3;
        public int sendNextBatchWaitSeconds = 30;
        public int requestTimeoutSeconds = 30;
        public int stragglerTimeoutSeconds = 15;
        public float maxCallFrequencySeconds = 1f;
        public int dataEntriesPerSendAttempt = 32;
        public int storageEntriesPerSendAttempt = 16;
        public int pruneSentItemsOlderThanHours = 12;
        public int maximumCachedItems = 1024;
        public bool retainLocalAfterSent;

        [Header("Offline")]
        [Tooltip("Days a session recorded offline is kept on the device waiting to upload (1 to 90). Older sessions are deleted.")]
        public int offlineRetentionDays = 30;
        [Tooltip("Disk space the offline queue may use, in MB. Over it, the oldest telemetry is deleted first, then the oldest sessions.")]
        public int offlineDiskBudgetMB = 50;

        [Tooltip("When enabled, the app will use the ArborInsightsClient device APK for auth and data on Android when installed. When disabled, only REST/cloud is used. Set in the Unity asset only; not overridden by GET /v1/storage/config.")]
        [System.Obsolete("The Insights device service (app.xrdi.client) is being removed. In a later release this setting will do nothing.")]
        public bool enableArborInsightsClient = true;

        [Tooltip("When enabled on Android, ArborMdmClient is created and used (GetOrgId, GetFingerprint, deviceId, etc.). When disabled, ArborMdmClient is not created; auth uses Configuration or Abxr.SetOrgId/SetAuthSecret only. Set in the Unity asset only; not overridden by GET /v1/storage/config.")]
        public bool enableArborMdmClient = true;

        [Tooltip("When enabled (Learner Launcher Mode), the auth mechanism type from config is overridden to assessmentPin unless it already is; the prompt from config is kept. Use when a launcher collects PIN before StartAuthentication and submits via OnInputSubmitted. Default false.")]
        public bool enableLearnerLauncherMode = false;

        [Tooltip("When enabled, automatic telemetry collection runs. Defaults to true for new configs.")]
        public bool enableAutomaticTelemetry = true;

        [Tooltip("When enabled, scene change events are recorded. Defaults to true for new configs.")]
        public bool enableSceneEvents = true;

        [HideInInspector]
        public int maxDictionarySize = 50;

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        [HideInInspector] public bool unitTestConfigEnabled = false;
        [HideInInspector] public string unitTestAuthPin = "";
        [HideInInspector] public string unitTestAuthBadPin = "";
        [HideInInspector] public string unitTestAuthText = "";
        [HideInInspector] public string unitTestAuthEmail = "";
        [HideInInspector] public string unitTestAuthEmailDomain = "";
        [HideInInspector] public string unitTestDeviceId = "";
        [HideInInspector] public string unitTestFingerprint = "";
        /// <summary>Fake MDM SSO access token (JWT) for PlayMode tests of the MDM identity skip path. Requires <see cref="unitTestConfigEnabled"/>.</summary>
        [HideInInspector] public string unitTestSsoAccessToken = "";
#endif

        /// <summary>Edit-mode and unit tests: validates this asset in memory (Inspector / EditMode tests).</summary>
        public bool IsValid() => Configuration.ValidateAppConfig(this);

        /// <summary>Clamps numeric fields on this serialized asset (Editor authoring / EditMode tests).</summary>
        public void ClampNumericSettings()
        {
            ClampInt(nameof(sendRetriesOnFailure), ref sendRetriesOnFailure, 0, 10, 3);
            ClampInt(nameof(sendRetryIntervalSeconds), ref sendRetryIntervalSeconds, 1, 300, 3);
            ClampInt(nameof(sendNextBatchWaitSeconds), ref sendNextBatchWaitSeconds, 1, 3600, 30);
            ClampInt(nameof(requestTimeoutSeconds), ref requestTimeoutSeconds, 5, 300, 30);
            ClampInt(nameof(stragglerTimeoutSeconds), ref stragglerTimeoutSeconds, 0, 3600, 15);
            ClampFloat(nameof(maxCallFrequencySeconds), ref maxCallFrequencySeconds, 0.1f, 60f, 1f);
            ClampInt(nameof(dataEntriesPerSendAttempt), ref dataEntriesPerSendAttempt, 1, 1000, 32);
            ClampInt(nameof(storageEntriesPerSendAttempt), ref storageEntriesPerSendAttempt, 1, 1000, 16);
            ClampInt(nameof(pruneSentItemsOlderThanHours), ref pruneSentItemsOlderThanHours, 0, 8760, 12);
            ClampInt(nameof(maximumCachedItems), ref maximumCachedItems, 10, 10000, 1024);
            ClampInt(nameof(offlineRetentionDays), ref offlineRetentionDays, 1, 90, 30);
            ClampInt(nameof(offlineDiskBudgetMB), ref offlineDiskBudgetMB, 5, 2048, 50);
            ClampInt(nameof(maxDictionarySize), ref maxDictionarySize, 5, 1000, 50);
            ClampFloat(nameof(positionTrackingPeriodSeconds), ref positionTrackingPeriodSeconds, 0.1f, 60f, 1f);
            ClampFloat(nameof(frameRateTrackingPeriodSeconds), ref frameRateTrackingPeriodSeconds, 0.1f, 60f, 0.5f);
            ClampFloat(nameof(telemetryTrackingPeriodSeconds), ref telemetryTrackingPeriodSeconds, 1f, 300f, 10f);
            ClampFloat(nameof(authenticationStartDelay), ref authenticationStartDelay, 0f, 60f, 0f);
            ClampFloat(nameof(defaultMaxDistanceLimit), ref defaultMaxDistanceLimit, 0f, 10000f, 50f);
        }

        private static void ClampInt(string fieldName, ref int value, int min, int max, int defaultValue)
        {
            if (value < min) value = Mathf.Clamp(defaultValue, min, max);
            else if (value > max) value = max;
        }

        private static void ClampFloat(string fieldName, ref float value, float min, float max, float defaultValue)
        {
            if (value < min) value = Mathf.Clamp(defaultValue, min, max);
            else if (value > max) value = max;
        }
    }
}
