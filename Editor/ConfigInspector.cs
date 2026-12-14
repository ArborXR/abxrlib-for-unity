using AbxrLib.Runtime.Core;
using UnityEditor;
using UnityEngine;

namespace AbxrLib.Editor
{
    [CustomEditor(typeof(AppConfig))]
    public class ConfigInspector : UnityEditor.Editor
    {
        // Keeps the Organization Token field up while this inspector is open, once it has held a value.
        private readonly SetupWizardChecks.OrgTokenFieldLatch _orgTokenField = new SetupWizardChecks.OrgTokenFieldLatch();
        // Keeps the Use App Tokens checkbox up while this inspector is open, so a legacy project with nothing saved yet
        // can untick it again. With legacy values saved, the checkbox shows without this.
        private readonly SetupWizardChecks.ShownLatch _useAppTokensToggle =
            new SetupWizardChecks.ShownLatch(resetsWhenLeftoversAreCleared: true);
        // Keeps Production (Custom APK) in the Build Type choice while this inspector is open, so switching away can be undone.
        private readonly SetupWizardChecks.ShownLatch _customApkOption = new SetupWizardChecks.ShownLatch();
        // Keep a legacy Organization ID or Authorization Secret field editable in Production once it has held a value.
        private readonly SetupWizardChecks.ShownLatch _legacyOrgIdField = new SetupWizardChecks.ShownLatch();
        private readonly SetupWizardChecks.ShownLatch _legacyAuthSecretField = new SetupWizardChecks.ShownLatch();

        private void OnEnable()
        {
            _orgTokenField.Reset();
            _useAppTokensToggle.Reset();
            _customApkOption.Reset();
            _legacyOrgIdField.Reset();
            _legacyAuthSecretField.Reset();
        }

        public override void OnInspectorGUI()
        {
            var config = (AppConfig)target;
            EditorGUILayout.LabelField("Application Identity", EditorStyles.boldLabel);
            
            // Unknown stored values display as Production - the same normalization the runtime and the setup
            // wizard apply - and the write-back only happens on an actual change. Anything else lets merely
            // selecting the asset rewrite buildType, and the old fallback rewrote it to production_custom, the
            // one type that ships single-customer org credentials.
            int currentSelection = SetupWizardChecks.BuildTypeIndex(config.buildType);
            // Production (Custom APK) is offered only to a project already saved on it (SDK-90).
            bool offersCustomApk = _customApkOption.Holds(SetupWizardChecks.UsesCustomApk(config));
            string buildTypeTooltip = SetupWizardChecks.BuildTypeTooltip(config, offersCustomApk);
            int newSelection = EditorGUILayout.Popup(new GUIContent("Build Type", buildTypeTooltip),
                currentSelection, SetupWizardChecks.BuildTypeLabels(offersCustomApk));

            string pickedBuildType = SetupWizardChecks.BuildTypePicked(config.buildType, offersCustomApk, newSelection);
            if (pickedBuildType != null) config.buildType = pickedBuildType;

            string customApkNote = SetupWizardChecks.CustomApkOptionNote(offersCustomApk);
            if (customApkNote != null) EditorGUILayout.HelpBox(customApkNote, MessageType.Info);
                        
            EditorGUILayout.Space();
            
            // One rule decides which scheme's fields show, here and in the wizard (SDK-89).
            if (!SetupWizardChecks.ShowsLegacyScheme(config))
            {
                config.appToken = EditorGUILayout.TextField(new GUIContent(
                    "App Token", "App Token (JWT) from ArborXR Portal – identifies app and publisher. Required."), config.appToken);
                
                bool isProductionCustom = config.buildType == "production_custom";
                // Only a Custom APK build needs an Organization Token (SDK-87): Production takes the organization from the
                // device, and Development uses the App Token. A token the project already has saved always shows.
                bool showsOrgToken = _orgTokenField.Shows(config);
                if (showsOrgToken)
                {
                    string orgTokenLabel = isProductionCustom ? "Organization Token (required)" : "Organization Token";
                    string orgTokenTooltip = isProductionCustom
                        ? "Required for Production (Custom APK). A customer's Organization Token is not self-serve in the portal: contact ArborXR."
                        : "An Organization Token saved in this project. Clear it if it isn't needed.";
                    config.orgToken = EditorGUILayout.TextField(new GUIContent(orgTokenLabel, orgTokenTooltip), config.orgToken);
                }

                bool orgTokenWarn = false;
                string orgTokenHint = showsOrgToken ? SetupWizardChecks.OrgTokenFieldHint(config, out orgTokenWarn) : null;
                MessageType orgTokenHintType = orgTokenWarn ? MessageType.Warning : MessageType.Info;
                if (isProductionCustom)
                    EditorGUILayout.HelpBox(
                        "Production (Custom APK): For custom APKs per customer. Organization Token is required. The API receives buildType Production.",
                        MessageType.Info);
                else if (config.buildType == "development")
                    EditorGUILayout.HelpBox(
                        (orgTokenHint ?? "Development: the App Token is used as the Organization Token, so builds report to the organization that owns the app. An ArborXR-managed device reports to its own organization.") + "\n" +
                        "A Development build never shows passcode pairing. To test pairing, use Build Type Production.",
                        orgTokenHintType);
                else
                    EditorGUILayout.HelpBox(
                        orgTokenHint ?? "Production: each device reports to its own organization, which comes from ArborXR MDM or passcode pairing at runtime.",
                        orgTokenHintType);
            }
            else
            {
                config.appID = EditorGUILayout.TextField(new GUIContent(
                    "Application ID (required)", "xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx"), config.appID);
                
                bool isProductionCustomLegacy = config.buildType == "production_custom";
                string orgIdLabel = isProductionCustomLegacy ? "Organization ID (required)" : "Organization ID (*)";
                string orgIdTooltip = isProductionCustomLegacy
                    ? "Required for Production (Custom APK). Set the customer's organization ID from ArborXR Portal."
                    : "xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx. " + SetupWizardChecks.LegacyOrgFieldTooltip(offersCustomApk);
                // Production takes neither, so empty fields are locked there. One that has held a value stays editable.
                EditorGUI.BeginDisabledGroup(SetupWizardChecks.LegacyOrgFieldIsLocked(config, config.orgID, _legacyOrgIdField));
                config.orgID = EditorGUILayout.TextField(new GUIContent(orgIdLabel, orgIdTooltip), config.orgID);
                EditorGUI.EndDisabledGroup();
                string authSecretLabel = isProductionCustomLegacy ? "Authorization Secret (required)" : "Authorization Secret (*)";
                EditorGUI.BeginDisabledGroup(SetupWizardChecks.LegacyOrgFieldIsLocked(config, config.authSecret, _legacyAuthSecretField));
                string authSecretTooltip = isProductionCustomLegacy
                    ? "Required for Production (Custom APK)."
                    : SetupWizardChecks.LegacyOrgFieldTooltip(offersCustomApk);
                config.authSecret = EditorGUILayout.TextField(new GUIContent(authSecretLabel, authSecretTooltip), config.authSecret);
                EditorGUI.EndDisabledGroup();
                
                string legacyOrgHint = SetupWizardChecks.LegacyOrgFieldsHint(config, out bool legacyOrgWarn);
                if (legacyOrgHint != null)
                    EditorGUILayout.HelpBox(legacyOrgHint, legacyOrgWarn ? MessageType.Warning : MessageType.Info);

                EditorGUILayout.HelpBox(SetupWizardChecks.LegacySchemeNote, MessageType.Info);
            }

            // Values saved for the scheme the project isn't on have no field, and they still ship inside the build
            // (SDK-89), so this always says so. Clear is offered only once the project can sign in without them.
            string leftoverNotice = SetupWizardChecks.LeftoverValuesNotice(config, out bool offersClear);
            if (leftoverNotice != null)
            {
                EditorGUILayout.HelpBox(leftoverNotice, MessageType.Warning);
                if (offersClear && GUILayout.Button(SetupWizardChecks.ClearLeftoverValuesLabel(config), GUILayout.Width(160f)))
                    SetupWizardChecks.ClearLeftoverValues(config);
            }

            // Offered on the legacy scheme, and for as long as legacy values are saved (SDK-89). New projects use App Tokens.
            if (SetupWizardChecks.ShowsUseAppTokensToggle(config, _useAppTokensToggle))
            {
                EditorGUILayout.Space(5);
                config.useAppTokens = EditorGUILayout.Toggle(new GUIContent(
                    "Use App Tokens", "When enabled, use App Tokens (JWT) instead of appID/orgID/authSecret combination"), config.useAppTokens);
            }

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Service Provider", EditorStyles.boldLabel);
            string newRestUrl = EditorGUILayout.TextField(new GUIContent(
                "REST URL", "The Insights backend the SDK sends data to.\nhttps://lib-backend.xrdm.app/ unless ArborXR gave you another."), config.restUrl);
            
            // Validate URL format
            if (!string.IsNullOrEmpty(newRestUrl))
            {
                try
                {
                    var uri = new System.Uri(newRestUrl);
                    if (uri.Scheme == "http" || uri.Scheme == "https")
                    {
                        config.restUrl = newRestUrl;
                    }
                    else
                    {
                        EditorGUILayout.HelpBox("URL must start with http:// or https://", MessageType.Warning);
                    }
                }
                catch
                {
                    EditorGUILayout.HelpBox("Invalid URL format", MessageType.Warning);
                }
            }
            else
            {
                config.restUrl = newRestUrl;
            }
            //if (config.restUrl == "https://lib-backend.xrdm.dev/") config.restUrl = "https://lib-backend.xrdm.app/"; //TODO remove

            string newPairingUrl = EditorGUILayout.TextField(new GUIContent(
                "Pairing URL", "Portal API origin for redeeming passcode pairing codes (MDM-less). https://api.xrdm.app/, or https://api.xrdm.dev/ for development."), config.pairingUrl);
            if (newPairingUrl != config.pairingUrl) config.pairingUrl = newPairingUrl;
            if (!Utils.IsValidUrl(config.pairingUrl))
                EditorGUILayout.HelpBox("Pairing URL must be an http:// or https:// URL, or passcode pairing can't redeem.", MessageType.Warning);
            EditorGUILayout.Space();
        
            // Warning about production usage. It is about the legacy fields, so it shows where they do (SDK-89).
            if (SetupWizardChecks.ShowsProductionBuildWarning(config))
            {
                EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                EditorGUILayout.LabelField("⚠️ PRODUCTION BUILD WARNING", EditorStyles.boldLabel);
                EditorGUILayout.LabelField("* Fields marked with asterisk should NOT be set when building for 3rd parties.", EditorStyles.wordWrappedLabel);
                EditorGUILayout.Space(2);
                EditorGUILayout.LabelField("• Application ID should ALWAYS be set", EditorStyles.wordWrappedLabel);
                foreach (string rule in SetupWizardChecks.LegacyOrgValuesRules(offersCustomApk))
                    EditorGUILayout.LabelField(rule, EditorStyles.wordWrappedLabel);
                EditorGUILayout.LabelField("• Setting these values inappropriately may violate Terms of Service with ArborXR or Meta", EditorStyles.wordWrappedLabel);
                EditorGUILayout.EndVertical();

                EditorGUILayout.Space();
            }

            EditorGUILayout.LabelField("UI Behavior Control", EditorStyles.boldLabel);
            config.authUIFollowCamera = EditorGUILayout.Toggle(new GUIContent(
                "Auth UI Follow Camera", "When enabled, UI panels will follow the camera. When disabled, panels will remain in fixed positions."), config.authUIFollowCamera);
            
            config.enableDirectTouchInteraction = EditorGUILayout.Toggle(new GUIContent(
                "Enable Direct Touch Interaction", "When enabled, direct touch interaction will be used for UI elements instead of ray casting."), config.enableDirectTouchInteraction);
            
            config.authUIDistanceFromCamera = Mathf.Clamp(EditorGUILayout.FloatField(new GUIContent(
                "Auth UI Distance From Camera (meters)", "How far in front of the camera the UI panel should float."), config.authUIDistanceFromCamera), 0.1f, 10f);

            EditorGUILayout.Space();

            EditorGUILayout.LabelField("Player Tracking", EditorStyles.boldLabel);
        
            // Disable headset tracking UI when automatic telemetry is off
            config.enableAutomaticTelemetry = EditorGUILayout.Toggle("Enable Automatic Telemetry", config.enableAutomaticTelemetry);
            EditorGUI.BeginDisabledGroup(!config.enableAutomaticTelemetry);
                config.headsetTracking = EditorGUILayout.Toggle(new GUIContent(
                    "Headset/Controller Tracking", "Track the Headset and Controllers"), config.headsetTracking);
                config.positionTrackingPeriodSeconds = Mathf.Clamp(EditorGUILayout.FloatField(
                    "Position Capture Period (seconds)", config.positionTrackingPeriodSeconds), 0.1f, 60f);
                config.enableSceneEvents = EditorGUILayout.Toggle("Enable Scene Events", config.enableSceneEvents);
            EditorGUI.EndDisabledGroup();
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Target Gaze Tracking", EditorStyles.boldLabel);
            config.defaultMaxDistanceLimit = Mathf.Clamp(EditorGUILayout.FloatField(new GUIContent(
                "Default Max Distance (meters)", "Global default maximum distance for AbxrTarget occlusion checks. 0 = unlimited. Individual AbxrTarget components can override."), config.defaultMaxDistanceLimit), 0f, 10000f);
            config.defaultAutoCreateTriggerCollider = EditorGUILayout.Toggle(new GUIContent(
                "Default Auto Create Trigger Collider", "Global default for auto-creating trigger colliders on AbxrTarget. Individual AbxrTarget components can override."), config.defaultAutoCreateTriggerCollider);
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Authentication Control", EditorStyles.boldLabel);
            config.enableAutoStartAuthentication = EditorGUILayout.Toggle(new GUIContent(
                "Enable Auto Start Authentication", "When enabled, authentication will start automatically on app launch. When disabled, you must manually call Abxr.StartAuthentication()"), config.enableAutoStartAuthentication);

            EditorGUI.BeginDisabledGroup(!config.enableAutoStartAuthentication);
                config.authenticationStartDelay = Mathf.Clamp(EditorGUILayout.FloatField(new GUIContent(
                    "Authentication Start Delay (seconds)", "Delay in seconds before starting authentication (only applies when auto-start is enabled)"), config.authenticationStartDelay), 0f, 60f);
            EditorGUI.EndDisabledGroup();
            config.enableReturnTo = EditorGUILayout.Toggle(new GUIContent(
                "Allow returnTo Launcher", "When enabled, an app that got its session through Auth Handoff exits once the assessment is fully complete (after EventAssessmentComplete(), or the last module's), first returning the session to the app that launched it if the handoff asked for that."), config.enableReturnTo);

            config.enablePinPadGuestAccess = EditorGUILayout.Toggle(new GUIContent(
                "Enable PIN Pad Guest Access", "When enabled, the PIN pad shows Guest Access (skip user identification). When disabled, that button is hidden at runtime. Requires KeyboardManager.skipButton on the PIN prefab (default AbxrPinPad does)."), config.enablePinPadGuestAccess);
            
            config.enablePairingDismiss = EditorGUILayout.Toggle(new GUIContent(
                "Enable Pairing Dismiss", "When enabled, the default pairing prompt shows Not now, so someone without a passcode can close it. Custom pairing UIs ignore this. When disabled, a prompt the app opens at launch can't be closed."), config.enablePairingDismiss);

            config.recordIpAddress = EditorGUILayout.Toggle(new GUIContent(
                "Record IP Address", "When enabled, the user's IP Address will be sent during authentication."), config.recordIpAddress);

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Authentication Prefabs", EditorStyles.boldLabel);
            
            // Help box explaining how prefab references work
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("ℹ️ Prefab Reference Usage", EditorStyles.boldLabel);
            EditorGUILayout.LabelField("• Leave empty to use default prefabs from Resources/Prefabs/", EditorStyles.wordWrappedLabel);
            EditorGUILayout.LabelField("• Assign custom prefabs to override the default behavior", EditorStyles.wordWrappedLabel);
            EditorGUILayout.LabelField("• Custom prefabs must have the same components as the default ones", EditorStyles.wordWrappedLabel);
            EditorGUILayout.EndVertical();
            
            // allowSceneObjects is false because this is a ScriptableObject asset: a scene object assigned here could
            // not be serialized and would come back null. Only prefabs are valid.
            config.KeyboardPrefab = (GameObject)EditorGUILayout.ObjectField(new GUIContent(
                "Keyboard Prefab", "Custom keyboard prefab. Leave empty to use default AbxrKeyboard prefab."),
                config.KeyboardPrefab, typeof(GameObject), allowSceneObjects: false);
            config.PinPrefab = (GameObject)EditorGUILayout.ObjectField(new GUIContent(
                "Pin Prefab", "Custom PIN pad prefab. Leave empty to use default AbxrPinPad prefab."),
                config.PinPrefab, typeof(GameObject), allowSceneObjects: false);

            EditorGUILayout.Space();

            EditorGUILayout.LabelField("Network Configuration", EditorStyles.boldLabel);
            config.telemetryTrackingPeriodSeconds = Mathf.Clamp(EditorGUILayout.FloatField(
                "Telemetry Tracking Period (seconds)", config.telemetryTrackingPeriodSeconds), 1f, 300f);
            config.frameRateTrackingPeriodSeconds = Mathf.Clamp(EditorGUILayout.FloatField(
                "Frame Rate Tracking Period (seconds)", config.frameRateTrackingPeriodSeconds), 0.1f, 60f);
            config.sendRetriesOnFailure = Mathf.Clamp(EditorGUILayout.IntField("Send Retries On Failure", config.sendRetriesOnFailure), 0, 10);
            config.sendRetryIntervalSeconds = Mathf.Clamp(EditorGUILayout.IntField("Send Retry Interval (seconds)", config.sendRetryIntervalSeconds), 1, 300);
            config.sendNextBatchWaitSeconds = Mathf.Clamp(EditorGUILayout.IntField("Send Next Batch Wait (seconds)", config.sendNextBatchWaitSeconds), 1, 3600);
            config.requestTimeoutSeconds = Mathf.Clamp(EditorGUILayout.IntField(new GUIContent(
                "Request Timeout (seconds)", "How long to wait before giving up on network requests"), config.requestTimeoutSeconds), 5, 300);
            config.stragglerTimeoutSeconds = Mathf.Clamp(EditorGUILayout.IntField(new GUIContent(
                "Straggler Timeout (seconds)", "0 = Infinite, i.e. Never send remainders = Always send exactly DataEntriesPerSendAttempt"), config.stragglerTimeoutSeconds), 0, 3600);
            config.maxCallFrequencySeconds = Mathf.Clamp(EditorGUILayout.FloatField(
                "Maximum Data Send Frequency (seconds)", config.maxCallFrequencySeconds), 0.1f, 60f);
            config.dataEntriesPerSendAttempt = Mathf.Clamp(EditorGUILayout.IntField(new GUIContent(
                "Data Entries Per Send Attempt", "Total count of events, logs, and telemetry entries to batch before sending (0 = Send all not already sent)"), config.dataEntriesPerSendAttempt), 1, 1000);
        
            config.storageEntriesPerSendAttempt = Mathf.Clamp(EditorGUILayout.IntField("Storage Entries Per Send Attempt", config.storageEntriesPerSendAttempt), 1, 1000);
            config.pruneSentItemsOlderThanHours = Mathf.Clamp(EditorGUILayout.IntField(new GUIContent(
                "Prune Sent Items Older Than (hours)", "0 = Infinite, i.e. Never Prune"), config.pruneSentItemsOlderThanHours), 0, 8760);
            config.maximumCachedItems = Mathf.Clamp(EditorGUILayout.IntField("Maximum Cached Items", config.maximumCachedItems), 10, 10000);
            config.offlineRetentionDays = Mathf.Clamp(EditorGUILayout.IntField(new GUIContent(
                "Offline Retention Days", "Days a session recorded offline is kept on the device waiting to upload (1 to 90). Older sessions are deleted."), config.offlineRetentionDays), 1, 90);
            config.offlineDiskBudgetMB = Mathf.Clamp(EditorGUILayout.IntField(new GUIContent(
                "Offline Disk Budget MB", "Disk space the offline queue may use, in MB. Over it, the oldest telemetry is deleted first, then the oldest sessions."), config.offlineDiskBudgetMB), 5, 2048);

            const string AdvancedArborXRKey = "AbxrLib.ConfigInspector.AdvancedArborXRSettings";
            bool showAdvanced = EditorPrefs.GetBool(AdvancedArborXRKey, false);
            showAdvanced = EditorGUILayout.Toggle("Advanced ArborXR Settings", showAdvanced);
            EditorPrefs.SetBool(AdvancedArborXRKey, showAdvanced);

            if (showAdvanced)
            {
                EditorGUI.indentLevel++;
#pragma warning disable CS0618 // Obsolete, but still editable until a later release makes it a no-op (SDK-69).
                config.enableArborInsightsClient = EditorGUILayout.Toggle(new GUIContent(
                    "Enable ArborInsightsClient", "When enabled, the app will use the ArborInsightsClient device APK for auth and data on Android when installed. When disabled, only REST/cloud is used."), config.enableArborInsightsClient);
#pragma warning restore CS0618

                config.enableArborMdmClient = EditorGUILayout.Toggle(new GUIContent(
                    "Enable ArborMdmClient", "When enabled on Android, ArborMdmClient is created and used (GetOrgId, GetFingerprint, deviceId, etc.). When disabled, ArborMdmClient is not created; auth uses Configuration or Abxr.SetOrgId/SetAuthSecret only."), config.enableArborMdmClient);

                config.enableLearnerLauncherMode = EditorGUILayout.Toggle(new GUIContent(
                    "Enable Auth Learner Launcher Mode", "When enabled, the auth mechanism type from the API is overridden to assessmentPin unless it already is. The prompt from the API is kept. Use when a launcher collects PIN before StartAuthentication and submits via OnInputSubmitted. Default false."), config.enableLearnerLauncherMode);
                EditorGUI.indentLevel--;
            }

            const string UnitTestCredentialsKey = "AbxrLib.ConfigInspector.unitTestConfigEnabled";
            bool unitTestConfigEnabled = EditorPrefs.GetBool(UnitTestCredentialsKey, config.unitTestConfigEnabled);
            unitTestConfigEnabled = EditorGUILayout.Toggle("Unit Test Credentials (Editor & development builds)", unitTestConfigEnabled);
            EditorPrefs.SetBool(UnitTestCredentialsKey, unitTestConfigEnabled);
            if (config.unitTestConfigEnabled != unitTestConfigEnabled)
            {
                config.unitTestConfigEnabled = unitTestConfigEnabled;
                EditorUtility.SetDirty(config);
            }

            if (unitTestConfigEnabled)
            {
                EditorGUI.indentLevel++;
                EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                EditorGUILayout.LabelField("When enabled, PlayMode tests that trigger auth input (e.g. PIN or email) will auto-respond using the values below so tests don't block waiting for user input.", EditorStyles.wordWrappedLabel);
                EditorGUILayout.EndVertical();
                config.unitTestAuthPin = EditorGUILayout.TextField(new GUIContent(
                    "PIN / assessment PIN", "Used when auth requests type \"assessmentPin\"."), config.unitTestAuthPin);
                config.unitTestAuthBadPin = EditorGUILayout.TextField(new GUIContent(
                    "Bad PIN (always fail)", "PIN that backend must always reject. Set when running invalid-PIN tests; empty = those tests will ignore."), config.unitTestAuthBadPin);
                config.unitTestAuthText = EditorGUILayout.TextField(new GUIContent(
                    "Text / default", "Used when auth type is text or unknown."), config.unitTestAuthText);
                config.unitTestAuthEmail = EditorGUILayout.TextField(new GUIContent(
                    "Email", "Used when auth requests type \"email\"."), config.unitTestAuthEmail);
                config.unitTestAuthEmailDomain = EditorGUILayout.TextField(new GUIContent(
                    "Email domain", "Reserved test domain for email auth (from lib-backend when available). Set when running email auth tests; empty = those tests may ignore or use app config."), config.unitTestAuthEmailDomain);
                EditorGUILayout.LabelField("These fields are used to test alternate device ID and fingerprint values.", EditorStyles.wordWrappedLabel);
                config.unitTestDeviceId = EditorGUILayout.TextField(new GUIContent(
                    "Device ID", "Used by unit tests via Abxr.SetDeviceId when a known device ID is needed (e.g. dynamic org token / device-scoped auth)."), config.unitTestDeviceId);
                config.unitTestFingerprint = EditorGUILayout.TextField(new GUIContent(
                    "Device fingerprint", "Used by unit tests as auth secret (e.g. Abxr.SetAuthSecret) to sign the dynamic org token when a known fingerprint is needed."), config.unitTestFingerprint);
                config.unitTestSsoAccessToken = EditorGUILayout.TextField(new GUIContent(
                    "SSO access token (JWT)", "When set with Unit Test Credentials enabled, simulates ArborXR MDM SSO: GetIsAuthenticated() is true and GetAccessToken() returns this JWT so PlayMode tests can exercise the MDM user-identity path without a device."), config.unitTestSsoAccessToken);
                EditorGUI.indentLevel--;
            }

            if (unitTestConfigEnabled)
            {
                EditorGUILayout.Space(4);
                EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                EditorGUILayout.LabelField("Test Runner", EditorStyles.boldLabel);
                EditorGUILayout.LabelField("To see AbxrLib package tests in Window > General > Test Runner, add this project's manifest testables.", EditorStyles.wordWrappedLabel);
                bool alreadyInTestables = TestRunnerTestablesHelper.IsPackageInTestables();
                EditorGUI.BeginDisabledGroup(alreadyInTestables);
                if (GUILayout.Button(alreadyInTestables ? "AbxrLib already in Test Runner testables" : "Add AbxrLib to Test Runner testables"))
                {
                    bool ok = TestRunnerTestablesHelper.EnsurePackageInTestables(out string msg);
                    EditorUtility.DisplayDialog(ok ? "AbxrLib Test Runner" : "AbxrLib Test Runner – Error", msg, "OK");
                    if (ok)
                        UnityEditor.PackageManager.Client.Resolve();
                }
                EditorGUI.EndDisabledGroup();
                EditorGUILayout.EndVertical();
            }

            if (GUILayout.Button("Reset To Sending Rule Defaults"))
            {
                // Create a temporary instance to get the default values
                var defaultConfig = CreateInstance<AppConfig>();

                // Does not modify: build type, app/org identity (appID, orgID, authSecret, appToken, orgToken, useAppTokens),
                // launcherAppID, or Unit Test Credentials — same as credentials / environment-specific values.
                
                // Service Provider
                config.restUrl = defaultConfig.restUrl;
                config.pairingUrl = defaultConfig.pairingUrl;
                
                // UI Behavior Control
                config.authUIFollowCamera = defaultConfig.authUIFollowCamera;
                config.enableDirectTouchInteraction = defaultConfig.enableDirectTouchInteraction;
                config.authUIDistanceFromCamera = defaultConfig.authUIDistanceFromCamera;
                
                // Player Tracking
                config.headsetTracking = defaultConfig.headsetTracking;
                config.positionTrackingPeriodSeconds = defaultConfig.positionTrackingPeriodSeconds;
                
                // Target Gaze Tracking
                config.defaultMaxDistanceLimit = defaultConfig.defaultMaxDistanceLimit;
                config.defaultAutoCreateTriggerCollider = defaultConfig.defaultAutoCreateTriggerCollider;
                
                // Authentication Control
                config.enableAutoStartAuthentication = defaultConfig.enableAutoStartAuthentication;
                config.authenticationStartDelay = defaultConfig.authenticationStartDelay;
                config.enableReturnTo = defaultConfig.enableReturnTo;
                config.enablePinPadGuestAccess = defaultConfig.enablePinPadGuestAccess;
                config.enablePairingDismiss = defaultConfig.enablePairingDismiss;
                config.recordIpAddress = defaultConfig.recordIpAddress;
                config.enableAutoStartModules = defaultConfig.enableAutoStartModules;
                config.enableAutoAdvanceModules = defaultConfig.enableAutoAdvanceModules;
                
                // Authentication Prefabs
                config.KeyboardPrefab = defaultConfig.KeyboardPrefab;
                config.PinPrefab = defaultConfig.PinPrefab;
                
                // Data Sending Rules
                config.telemetryTrackingPeriodSeconds = defaultConfig.telemetryTrackingPeriodSeconds;
                config.frameRateTrackingPeriodSeconds = defaultConfig.frameRateTrackingPeriodSeconds;
                config.sendRetriesOnFailure = defaultConfig.sendRetriesOnFailure;
                config.sendRetryIntervalSeconds = defaultConfig.sendRetryIntervalSeconds;
                config.sendNextBatchWaitSeconds = defaultConfig.sendNextBatchWaitSeconds;
                config.requestTimeoutSeconds = defaultConfig.requestTimeoutSeconds;
                config.stragglerTimeoutSeconds = defaultConfig.stragglerTimeoutSeconds;
                config.maxCallFrequencySeconds = defaultConfig.maxCallFrequencySeconds;
                config.dataEntriesPerSendAttempt = defaultConfig.dataEntriesPerSendAttempt;
                config.storageEntriesPerSendAttempt = defaultConfig.storageEntriesPerSendAttempt;
                config.pruneSentItemsOlderThanHours = defaultConfig.pruneSentItemsOlderThanHours;
                config.maximumCachedItems = defaultConfig.maximumCachedItems;
                config.retainLocalAfterSent = defaultConfig.retainLocalAfterSent;
                config.offlineRetentionDays = defaultConfig.offlineRetentionDays;
                config.offlineDiskBudgetMB = defaultConfig.offlineDiskBudgetMB;
                config.maxDictionarySize = defaultConfig.maxDictionarySize;
#pragma warning disable CS0618
                config.enableArborInsightsClient = defaultConfig.enableArborInsightsClient;
#pragma warning restore CS0618
                config.enableArborMdmClient = defaultConfig.enableArborMdmClient;
                config.enableLearnerLauncherMode = defaultConfig.enableLearnerLauncherMode;
                config.enableAutomaticTelemetry = defaultConfig.enableAutomaticTelemetry;
                config.enableSceneEvents = defaultConfig.enableSceneEvents;
                
                // Clean up the temporary instance
                DestroyImmediate(defaultConfig);
            }

            if (GUI.changed) EditorUtility.SetDirty(config);
        }
    
    }
}