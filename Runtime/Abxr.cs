/*
 * Copyright (c) 2026 ArborXR. All rights reserved.
 * 
 * AbxrLib for Unity - Main API Class
 * 
 * This file contains the primary public API for AbxrLib, providing methods for:
 * - Event tracking and analytics
 * - User authentication and session management
 * - Data storage and retrieval
 * - Telemetry collection
 * - Exit polling and user feedback
 * 
 * The Abxr class serves as the main entry point for all AbxrLib functionality,
 * offering a comprehensive analytics and data collection system for Unity applications.
 */
using System;
using System.Collections;
using System.Collections.Generic;
using AbxrLib.Runtime;
using UnityEngine;
using AbxrLib.Runtime.Core;
using AbxrLib.Runtime.Services.Pairing;
using AbxrLib.Runtime.Types;

public static partial class Abxr
{
	// ── Events ────────────────────────────────────────────────
	
	/// <summary>
	/// Event triggered when authentication completes
	/// 'true' for success and 'false' for failure (string argument will contain the error message on failure)
	/// Subscribe to this event to handle authentication results
	/// It can fire 'false' and later 'true' for the same sign-in, so make the handler safe to run more than once.
	/// When device authentication can't reach the backend (offline, captive portal, outage), it fires 'false' once, with a
	/// message saying the SDK is retrying in the background, and 'true' when a retry succeeds. If the backend refuses the
	/// credentials during those retries, the SDK stops retrying without firing again.
	/// At the PIN or email step, each failed submission fires 'false', even one that failed for lack of a connection,
	/// and the SDK asks for the input again.
	/// Offline on a headset or desktop, when the organization's last config asked for an email or text sign-in, the SDK
	/// asks for it anyway and fires 'true' once it's answered; the session records, and signs in online later without
	/// firing again. With a PIN sign-in it fires 'false' with "A connection is needed to sign in with a PIN." and shows
	/// the PIN pad once the device is online.
	/// </summary>
	public static Action<bool, string> OnAuthCompleted;

	/// <summary>
	/// Fired when the re-auth triggered by SetUserData completes (authMechanism type=custom). (success, errorMessage). Subscribe only if you need to know when the user-data sync with the server has finished. Do not add to public documentation.
	/// </summary>
	public static Action<bool, string> OnUserDataSyncCompleted;

	/// <summary>
	/// Event triggered when a headset is put on, starting a new session
	/// Subscribe to this event to handle new session initialization
	/// </summary>
	public static Action OnHeadsetPutOnNewSession;
	
	/// <summary>
	/// Event that gets triggered when a moduleTarget should be handled.
	/// Subscribe to this event to handle moduleTargets with your own logic (e.g., deep link handling, scene navigation, etc.).
	/// </summary>
	public static Action<string> OnModuleTarget;
		
	public static Action OnAllModulesCompleted;
	
	
	// ── Types ────────────────────────────────────────────────
	
	public enum LogLevel
	{
		Debug,
		Info,
		Warn,
		Error,
		Critical
	}
	
	public enum EventStatus
	{
		Pass,
		Fail,
		Complete,
		Incomplete,
		Browsed,
		NotAttempted
	}

	public enum ResultOptions // Only here for backwards compatibility
	{
		Null,
		Pass,
		Fail,
		Complete,
		Incomplete,
		Browsed
	}

	public enum InteractionType
	{
		Null,
		Bool,
		Select,
		Text,
		Rating,
		Number,
		Matching,
		Performance,
		Sequencing
	}


	public enum InteractionResult
	{
		Correct,
		Incorrect,
		Neutral
	}
	
	public enum StoragePolicy
	{
		KeepLatest,
		AppendHistory
	}

	public enum StorageScope
	{
		Device,
		User
	}

	/// <summary>Where this app stands on passcode pairing. Read it with GetPairingState().</summary>
	public enum PairingState
	{
		/// <summary>
		/// Startup. The SDK hasn't decided this app's organization identity yet, for example while it waits for the ArborXR
		/// client. With Enable Auto Start Authentication off, it decides when the app calls StartAuthentication().
		/// </summary>
		Resolving,
		/// <summary>The ArborXR client or an org token identifies the organization, so pairing doesn't apply.</summary>
		Managed,
		/// <summary>No organization identity and no stored pairing. The app runs without sending data until it pairs.</summary>
		Unpaired,
		/// <summary>The pairing prompt is open, waiting for a passcode.</summary>
		Prompting,
		/// <summary>A passcode is being redeemed.</summary>
		Redeeming,
		/// <summary>A stored pairing identifies this app's organization.</summary>
		Paired
	}

	/// <summary>Why the pairing state changed. OnPairingStateChanged carries it.</summary>
	public enum PairingChangeReason
	{
		/// <summary>
		/// The SDK decided this app's identity at startup. In an app that can't pair (no App Token, or a platform without
		/// pairing), also when an org credential set after a startup with none replaces Unpaired with Managed.
		/// </summary>
		Startup,
		/// <summary>A passcode was redeemed.</summary>
		Paired,
		/// <summary>The prompt closed without pairing. Nothing was stored.</summary>
		Dismissed,
		/// <summary>ClearPairing removed the stored pairing.</summary>
		Cleared,
		/// <summary>The backend no longer accepts the stored pairing, so the SDK removed it.</summary>
		Revoked
	}

	/// <summary>Why a passcode redemption failed.</summary>
	public enum PairingRedeemError
	{
		/// <summary>The redeem succeeded, or none has been attempted.</summary>
		None,
		/// <summary>The passcode is wrong, expired, or revoked. These can't be told apart, on purpose.</summary>
		InvalidPasscode,
		/// <summary>
		/// The passcode is valid and allows a name for the device. Ask for one with the option to skip, then redeem
		/// again with the name, or with a null name to skip. Nothing was created yet.
		/// </summary>
		DeviceNameRequested,
		/// <summary>The passcode requires a name for the device, and none was given. Ask for one, without the option to skip.</summary>
		DeviceNameRequired,
		/// <summary>The name can't be used, for example because it's longer than 64 characters.</summary>
		DeviceNameInvalid,
		/// <summary>
		/// A paired device in the organization already has this name, for example from another app.
		/// DeviceName holds its name. Confirm with the person, then redeem again with joinExistingDevice to add this app to it.
		/// </summary>
		DeviceNameExists,
		/// <summary>The pairing service didn't accept this build, for example its App Token. A problem for the app's developer, not the person pairing.</summary>
		BuildRejected,
		/// <summary>Too many failed attempts for this app. Wait RetryAfterSeconds before trying again.</summary>
		RateLimited,
		/// <summary>The pairing service couldn't be reached, or had a problem.</summary>
		Unavailable,
		/// <summary>The call isn't valid in the current pairing state, or on this platform. Nothing was sent.</summary>
		InvalidState
	}

	/// <summary>
	/// How a passcode redemption ended. Message is English display text; branch on Error, and localize from it.
	/// A default value, with Error None and Success false, means no attempt has been made.
	/// </summary>
	public readonly struct PairingRedeemResult
	{
		public bool Success { get; }
		public PairingRedeemError Error { get; }
		/// <summary>For RateLimited, the seconds to wait before the next attempt. Zero otherwise.</summary>
		public int RetryAfterSeconds { get; }
		public string Message { get; }
		/// <summary>
		/// On success, the name of the paired device this app joined, or null when it has none. For
		/// DeviceNameExists, the existing device's name, for the confirm. Null otherwise.
		/// </summary>
		public string DeviceName { get; }

		internal PairingRedeemResult(bool success, PairingRedeemError error, int retryAfterSeconds, string message, string deviceName = null)
		{
			Success = success;
			Error = error;
			RetryAfterSeconds = retryAfterSeconds;
			Message = message;
			DeviceName = deviceName;
		}
	}

	// ── Application quit / EndSession: auto-complete open assessment tree ─────────────────────────
	/// <summary>
	/// When the app quits or <see cref="EndSession"/> runs, the SDK completes any assessment, objective, or interaction
	/// that was started but not finished. These statics control the score/status (and interaction fields) used for that flush.
	/// Events still include meta <c>quit_reason</c>=<c>application_quit</c> and <c>auto_closed</c>=<c>true</c>.
	/// </summary>
	public static EventStatus OnQuitAssessmentStatus = EventStatus.Fail;
	public static int OnQuitAssessmentScore = 0;
	public static EventStatus OnQuitObjectiveStatus = EventStatus.Incomplete;
	public static int OnQuitObjectiveScore = 0;
	public static InteractionType OnQuitInteractionType = InteractionType.Null;
	public static InteractionResult OnQuitInteractionResult = InteractionResult.Neutral;
	public static string OnQuitInteractionResponse = "";
	/// <summary>If non-null, added as <c>score</c> in interaction metadata on quit (interactions have no first-class score field).</summary>
	public static int? OnQuitInteractionScore = null;
	
	// Data structures for result options and event status
	public static EventStatus ToEventStatus(this ResultOptions options) => options switch // Only here for backwards compatibility
	{
		ResultOptions.Null => EventStatus.Complete,
		ResultOptions.Pass => EventStatus.Pass,
		ResultOptions.Fail => EventStatus.Fail,
		ResultOptions.Complete => EventStatus.Complete,
		ResultOptions.Incomplete => EventStatus.Incomplete,
		ResultOptions.Browsed => EventStatus.Browsed,
		_ => EventStatus.Complete // Default case for any undefined enum values
	};

	/// <summary>
	/// Simple dictionary wrapper for AbxrLib metadata
	/// Provides easy way to create Dictionary<string, string> without requiring using statements
	/// Usage: new Abxr.Dict { ["key"] = "value" } or new Abxr.Dict().Add("key", "value")
	/// Automatically works with all AbxrLib methods that accept Dictionary<string, string>
	/// </summary>
	public class Dict : Dictionary<string, string>
	{
		public Dict() : base() { }
		
		public Dict(Dictionary<string, string> dictionary) : base(dictionary) { }
		
		/// <summary>
		/// Fluent API for adding key-value pairs
		/// </summary>
		/// <param name="key">The key to add</param>
		/// <param name="value">The value to add</param>
		/// <returns>This Dict instance for method chaining</returns>
		public Dict With(string key, string value)
		{
			this[key] = value;
			return this;
		}
	}

	
	// ── Public API ──────────────────────────────────────────────────────────────────────────────────────────────────
	
	/// <summary>
	/// Get feedback from the user with a Poll
	/// </summary>
	/// <param name="prompt">The question being asked</param>
	/// <param name="pollType">What kind of poll would you like</param>
	/// <param name="responses">If a multiple choice poll, you need to provide between 2 and 8 possible responses</param>
	/// <param name="callback">Optional callback that will be called with the selected string value (Multiple-choice poll only)</param>
	public static void PollUser(string prompt, PollType pollType, List<string> responses = null, Action<string> callback = null) =>
		X?.PollUser(prompt, pollType, responses, callback);
	
	/// <summary>
	/// Allow the user to toggle whether the authentication UI follows them or stay
	/// in place
	/// </summary>
	/// <summary>
	/// Gets the AuthUIFollowCamera setting from configuration
	/// </summary>
	public static bool AuthUIFollowCamera => Configuration.Instance.authUIFollowCamera;

	/// <summary>
	/// Get the full auth response from the last successful authentication.
	/// Includes Token, UserData, AppId, Modules, PackageName, etc. Use this in OnAuthCompleted handlers (e.g. launcher apps that need to pass auth to another app).
	/// Returns null if not authenticated yet.
	/// </summary>
	/// <returns>The auth response, or null if not authenticated</returns>
	/// Note: Do not add this to public API documentation, it should only be used by developers who understand the purpose for it.
	public static AuthResponse GetAuthResponse() => X?.GetAuthResponse();

	/// <summary>
	/// Launch another Android app and pass the current auth session to it via intent.
	/// The target app must also use AbxrLib; it will adopt the active session without re-authenticating.
	/// Call this in your OnAuthCompleted handler. The PackageName from GetAuthResponse() is the typical target.
	/// When includeReturnToPackage is true, the handoff includes ReturnToPackage (this app's package) so the receiving app can return the session when assessment completes (return-to-launcher flow).
	/// On Android 11 and later this app must be able to see the target: add a &lt;queries&gt; entry to its AndroidManifest.xml,
	/// either &lt;package android:name="..." /&gt; for each target or an &lt;intent&gt; with action android.intent.action.MAIN and category android.intent.category.LAUNCHER.
	/// With includeReturnToPackage, the receiving app needs an entry for this app too.
	/// No-op on non-Android platforms.
	/// </summary>
	/// <param name="packageName">Android package name of the app to launch (e.g. "com.example.myapp")</param>
	/// <param name="includeReturnToPackage">If true, add ReturnToPackage to the handoff so the receiving app can call LaunchAppWithAuthHandoff(returnToPackage) when done.</param>
	/// <returns>True if the launch was initiated, false if not authenticated or launch failed</returns>
	public static bool LaunchAppWithAuthHandoff(string packageName, bool includeReturnToPackage = false) => X?.LaunchAppWithAuthHandoff(packageName, includeReturnToPackage) ?? false;

	/// <summary>Returns the session userId (read-only, set by backend). Not for public documentation.</summary>
	public static string GetAnonymizedUserId() => X?.GetAnonymizedUserId();

	/// <summary>
	/// Returns the primary user identifier: userData.id when the backend returned it, otherwise the session userId (GetAnonymizedUserId()), or null when neither is set.
	/// Use this when you need a single display or reference id regardless of PII/echo settings.
	/// </summary>
	public static string GetUserId() => X?.GetUserId();

	/// <summary>
	/// Updates the primary user id (userData.id) and reauthenticates to sync with the API.
	/// Equivalent to SetUserData(id, null).
	/// </summary>
	public static void SetUserId(string id) => X?.SetUserId(id);

	/// <summary>
	/// Get the learner/user data from the most recent authentication completion.
	/// Returns the userData from the auth response only (no session userId key). Use GetAnonymizedUserId() for the session userId.
	/// Returns null if authentication has not completed or UserData is not available.
	/// </summary>
	/// <returns>Dictionary containing learner/user data, or null if not authenticated or UserData is not available</returns>
	public static Dictionary<string, string> GetUserData() => X?.GetUserData();

	/// <summary>
	/// Update user data (userData only) and reauthenticate to sync with server.
	/// Session userId is read-only and set only by the backend. Provide the primary user identifier as id (userData.id); the backend will set session userId from it.
	/// </summary>
	/// <param name="id">Optional primary user identifier (userData.id); can be null when only updating additional fields or clearing.</param>
	/// <param name="additionalUserData">Optional key-value pairs to merge with existing UserData (overwrites existing keys). May be empty to clear all userData.</param>
	public static void SetUserData(string id = null, Dictionary<string, string> additionalUserData = null) =>
		X?.SetUserData(id, additionalUserData);

	/// <summary>
	/// Update user data (userData only) and reauthenticate to sync with server. Overload that takes id plus variable key-value pairs, e.g. SetUserData("user@example.com", ("first_name", "Chad"), ("last_name", "Tester")).
	/// </summary>
	/// <param name="id">Optional primary user identifier (userData.id); can be null.</param>
	/// <param name="keyValuePairs">Variable key-value pairs to merge with existing UserData (overwrites existing keys).</param>
	public static void SetUserData(string id, params (string key, string value)[] keyValuePairs)
	{
		Dictionary<string, string> additionalUserData = null;
		if (keyValuePairs != null && keyValuePairs.Length > 0)
		{
			additionalUserData = new Dictionary<string, string>();
			foreach (var (key, value) in keyValuePairs)
			{
				if (key == null) continue;
				additionalUserData[key] = value ?? "";
			}
		}
		X?.SetUserData(id, additionalUserData);
	}
	
	/// <summary>
	/// Manually start the authentication process
	/// Use this when Enable Auto Start Authentication is off in configuration
	/// or when you want to trigger authentication at a specific time in your app
	/// Does nothing while an authentication attempt is in progress, including while device authentication keeps retrying
	/// in the background after OnAuthCompleted(false): the SDK retries on its own and fires OnAuthCompleted(true) when a
	/// retry succeeds.
	/// </summary>
	public static void StartAuthentication() => X?.StartAuthentication();
	/// <summary>
	/// Same as <see cref="StartAuthentication"/>, so it also does nothing while an authentication attempt is in progress,
	/// including while device authentication keeps retrying in the background.
	/// </summary>
	public static void ReAuthenticate() => X?.StartAuthentication();

	/// <summary>
	/// Assign your handler to collect auth input (e.g. PIN, email) instead of the default keyboard/PIN UI.
	/// Only one handler is allowed; use assignment (=), not subscribe (+=). Your handler receives (type, prompt, domain, error).
	/// Show your UI; when the user submits, call Abxr.OnInputSubmitted(enteredValue). Set to null in OnDestroy when your component is no longer responsible.
	/// type is the backend's auth mechanism type, passed through as-is: "assessmentPin" for a PIN ("pin" in 2.0.10 and earlier), "email" or "text".
	/// error is empty on the first request; on a retry after a wrong entry it says what failed ("Authentication Failed" for sign-in).
	/// The pairing prompt (StartPairing) uses the same handler, with type "pairingPasscode", then "pairingDeviceName"
	/// (Skip allowed) or "pairingDeviceNameRequired" when the passcode allows naming, and "pairingDeviceJoin" when the name
	/// is taken: domain carries that name, and submitting it adds this app to that device.
	/// </summary>
	public static Action<string, string, string, string> OnInputRequested //(type, prompt, domain, error)
	{
		get => X?.OnInputRequested;
		set { if (X != null) X.OnInputRequested = value; }
	}

	/// <summary>
	/// Submit user input when auth has requested it (e.g. after OnInputRequested). Call this when the user has entered the requested value.
	/// If no input was requested, the call is ignored.
	/// </summary>
	public static void OnInputSubmitted(string input) => X?.SubmitInput(input);

	// ── Passcode pairing (MDM-less) ──────────────────────────────────────────────────────────────

	/// <summary>
	/// Fired when pairing settles: once at startup, when the SDK has decided this app's identity (Startup), and later
	/// when a passcode pairs, the prompt closes without pairing, ClearPairing runs, or the backend revokes the pairing.
	/// Never fired for Prompting or Redeeming, or for a failed attempt the prompt asks again for.
	/// The usual place to offer pairing is (Unpaired, Startup). Startup can fire before a late subscriber exists, so
	/// subscribe, then check GetPairingState().
	/// </summary>
	public static event Action<PairingState, PairingChangeReason> OnPairingStateChanged;

	internal static void RaisePairingStateChanged(PairingState state, PairingChangeReason reason)
	{
		try
		{
			OnPairingStateChanged?.Invoke(state, reason);
		}
		catch (Exception ex)
		{
			Logcat.Error($"An OnPairingStateChanged handler threw: {ex}");
		}
	}

	/// <summary>Where this app stands on passcode pairing. Resolving until the SDK decides this app's identity.</summary>
	public static PairingState GetPairingState() => X?.Pairing?.State ?? PairingState.Resolving;

	/// <summary>
	/// Opens the pairing prompt, through OnInputRequested or the world-space UI. The SDK never prompts on its own.
	/// Returns false, with a warning that says why, unless the app is Unpaired and something can show the prompt.
	/// Pairing runs in Android and WebGL builds only.
	/// </summary>
	public static bool StartPairing() => X?.Pairing?.StartPairing() ?? false;

	/// <summary>Closes the pairing prompt without pairing. Replaces submitting "**skip**" from a custom UI.</summary>
	public static void CancelPairing() => X?.Pairing?.CancelPairing();

	/// <summary>
	/// Redeems a passcode from the app's own UI, with no prompt. Valid while Unpaired or while the prompt is open.
	/// onComplete always fires, refused calls included. When the passcode allows naming the device, the result is
	/// DeviceNameRequested (offer a Skip) or DeviceNameRequired (no Skip): ask for a name, then call the overload that takes one.
	/// </summary>
	public static void RedeemPairingPasscode(string passcode, Action<PairingRedeemResult> onComplete)
	{
		AbxrPairingService pairing = X?.Pairing;
		if (pairing == null) onComplete?.Invoke(PairingOutcomes.Refused("the SDK isn't initialized yet."));
		else pairing.RedeemPairingPasscode(passcode, onComplete);
	}

	/// <summary>
	/// Redeems a passcode with the person's answer to the name step. A null or blank deviceName skips naming. After
	/// DeviceNameExists, confirm with the person, then call again with joinExistingDevice true to add this app to that device.
	/// </summary>
	public static void RedeemPairingPasscode(string passcode, string deviceName, bool joinExistingDevice, Action<PairingRedeemResult> onComplete)
	{
		AbxrPairingService pairing = X?.Pairing;
		if (pairing == null) onComplete?.Invoke(PairingOutcomes.Refused("the SDK isn't initialized yet."));
		else pairing.RedeemPairingPasscode(passcode, deviceName, joinExistingDevice, onComplete);
	}

	/// <summary>The last redeem's outcome, refused calls included, for a custom UI answering OnInputRequested. Default when none has run.</summary>
	public static PairingRedeemResult GetLastPairingRedeemResult() => X?.Pairing?.LastRedeemResult ?? default;

	/// <summary>The name of the device this app is paired on, or null when it has none or the app isn't paired. Renames in the Portal arrive at the next session.</summary>
	public static string GetPairedDeviceName() => X?.Pairing?.DeviceName;

	/// <summary>
	/// Deletes the stored pairing. A paired app becomes Unpaired and stops sending; whether to offer pairing again is the
	/// app's call. A signed-in session ends the way EndSession() does: open assessments close, queued data is flushed to
	/// the organization it belongs to (blocking, like EndSession), and super metadata is cleared. Then whatever wasn't
	/// sent, earlier offline sessions included, is deleted (DropReason.Cleared). On a managed headset or with an org token
	/// it changes nothing; to delete queued data there, or without unpairing, call ClearQueuedData().
	/// </summary>
	public static void ClearPairing() => X?.Pairing?.ClearPairing();

	/// <summary>
	/// Returns true if QR scanning for auth input is available. Use to show/hide a "Scan QR" option in custom auth UI.
	/// True only while an auth input request is pending and a QR scanner is registered through AbxrUi.RegisterQrScanner.
	/// The World-Space UI sample registers one on the headsets it supports: QRCodeReaderMeta (Meta Quest) or QRCodeReaderPico
	/// (PICO, PICO SDK 3.4+), both in AbxrLib.Runtime.Core.QRScanner. A scanner your app registers counts too.
	/// You can embed the camera feed via GetQRScanCameraTexture().
	/// </summary>
	public static bool IsQRScanForAuthAvailable() => X != null && X.IsQRScanForAuthAvailable();

	/// <summary>
	/// True when the SDK is waiting for auth input (OnInputRequested was invoked). To show "Scan QR" only when it will be accepted, use IsQRScanForAuthAvailable(), which also checks for a QR reader on this device.
	/// </summary>
	public static bool IsAuthInputRequestPending() => X != null && X.IsAuthInputRequestPending();

	/// <summary>
	/// Start a QR scan for auth input. When a code is scanned or the user cancels, the callback is invoked once with the extracted PIN or null.
	/// Close your auth UI and, if value != null, call Abxr.OnInputSubmitted(value).
	/// </summary>
	public static void StartQRScanForAuthInput(System.Action<string> onResult) => X?.StartQRScanForAuthInput(onResult);

	/// <summary>
	/// Stop an in-progress QR scan started via StartQRScanForAuthInput and invoke the pending callback with null so the handler can close UI without submitting.
	/// </summary>
	public static void CancelQRScanForAuthInput() => X?.CancelQRScanForAuthInput();

	/// <summary>
	/// True when a QR reader is available on this device, so you can choose where to display its camera feed: show your own panel/RawImage and assign GetQRScanCameraTexture() to it.
	/// </summary>
	public static bool IsQRScanCameraTexturePlaceable() => X != null && X.IsQRScanCameraTexturePlaceable();

	/// <summary>
	/// Returns the camera texture used by the QR reader so you can choose where to display the scan view. Assign to a RawImage in your own UI; position and size the RawImage as desired. Null when no QR reader is available or its camera hasn't started. Call after StartQRScanForAuthInput so the reader is active; poll or assign in Update if the texture becomes available asynchronously.
	/// </summary>
	public static UnityEngine.Texture GetQRScanCameraTexture() => X?.GetQRScanCameraTexture();

	/// <summary>
	/// Start a new session with a fresh session identifier
	/// Generates a new session ID and performs fresh authentication
	/// Useful for starting new training experiences or resetting user context
	/// What the ended session recorded is kept: on headsets and desktop, anything not yet sent stays on disk and uploads
	/// as that session once the device is online. On WebGL it's dropped.
	/// </summary>
	public static void StartNewSession() => X?.StartNewSession();

	/// <summary>
	/// Ends the current session: sends all data (including closing any running assessment/objective/interaction),
	/// then clears session state. Does not start a new session. Call StartAuthentication() when ready for a fresh session.
	/// What it can't send right away is kept: on headsets and desktop it stays on disk and uploads as this session once the
	/// device is online. On WebGL it's dropped.
	/// </summary>
	public static void EndSession() => X?.EndSession();

	// ── Offline upload ────────────────────────────────────────────────────────────────────────────

	/// <summary>What the SDK still has to upload. Records recorded offline wait on disk, grouped by session, until the device is online.</summary>
	public readonly struct UploadStatus : IEquatable<UploadStatus>
	{
		/// <summary>Sessions with records waiting, the current one included.</summary>
		public int PendingSessions { get; }
		/// <summary>Records waiting, across every session.</summary>
		public int PendingRecords { get; }
		/// <summary>Records the backend accepted (or refused for good) since the app started.</summary>
		public int UploadedRecords { get; }
		/// <summary>True when nothing is waiting.</summary>
		public bool AllUploaded => PendingRecords == 0;

		public UploadStatus(int pendingSessions, int pendingRecords, int uploadedRecords)
		{
			PendingSessions = pendingSessions;
			PendingRecords = pendingRecords;
			UploadedRecords = uploadedRecords;
		}

		public bool Equals(UploadStatus other) =>
			PendingSessions == other.PendingSessions && PendingRecords == other.PendingRecords && UploadedRecords == other.UploadedRecords;

		public override bool Equals(object obj) => obj is UploadStatus other && Equals(other);

		public override int GetHashCode() => (PendingSessions * 397 ^ PendingRecords) * 397 ^ UploadedRecords;
	}

	/// <summary>
	/// Raised on the main thread when what's waiting to upload changes: about once a second while records are recorded or
	/// sent, and at once when everything has uploaded. Use it to show upload progress, or to tell someone it's safe to
	/// turn the headset off.
	/// </summary>
	public static event Action<UploadStatus> OnUploadStatusChanged;

	internal static void RaiseUploadStatusChanged(UploadStatus status)
	{
		try
		{
			OnUploadStatusChanged?.Invoke(status);
		}
		catch (Exception ex)
		{
			Logcat.Error($"An OnUploadStatusChanged handler threw: {ex}");
		}
	}

	/// <summary>Records waiting to upload, across every session. 0 when everything has uploaded.</summary>
	public static int GetPendingUploadCount() => X?.GetUploadStatus().PendingRecords ?? 0;

	/// <summary>What's waiting to upload. See <see cref="UploadStatus"/>.</summary>
	public static UploadStatus GetUploadStatus() => X?.GetUploadStatus() ?? default;

	/// <summary>
	/// Deletes every record the SDK hasn't uploaded yet, from every session, the current one included, without unpairing
	/// or ending the session (offline RFC D9). Use it when a headset's queued data must not reach the organization, for
	/// example after a test run. Not undoable.
	/// </summary>
	public static void ClearQueuedData() => X?.ClearQueuedData();
	
	
	// ── Custom Events ───────────────────────────────────────────────────────────────────────────────────────────────
	
	/// <summary>
	/// Add event information
	/// </summary>
	/// <param name="eventName">Name of the event</param>
	/// <param name="metadata">Any additional information (optional)</param>
	/// <param name="sendTelemetry">Send telemetry with the event (optional)</param>
	public static void Event(string eventName, Dictionary<string, string> metadata = null, bool sendTelemetry = true)
	{
		using var observed = AbxrObserver.AppScope(AbxrObserver.RecordKind.Event, metadata);
		X?.Event(eventName, metadata, sendTelemetry);
	}

	/// <summary>
	/// Add event information
	/// </summary>
	/// <param name="eventName">Name of the event</param>
	/// <param name="position">Adds position tracking of the object</param>
	/// <param name="metadata">Any additional information (optional)</param>
	public static void Event(string eventName, Vector3 position, Dictionary<string, string> metadata = null)
	{
		using var observed = AbxrObserver.AppScope(AbxrObserver.RecordKind.Event, metadata);
		X?.Event(eventName, position, metadata);
	}

	/// <summary>
	/// Start timing an event
	/// Call Event() later with the same event name to automatically include duration
	/// Works with all event methods since they use Event() internally
	/// </summary>
	/// <param name="eventName">Name of the event to start timing</param>
	public static void StartTimedEvent(string eventName) => X?.StartTimedEvent(eventName);
	
	/// <summary>
	/// Start tracking an assessment - essential for LMS integration and analytics
	/// Assessments track overall learner performance across multiple objectives and interactions
	/// Think of this as the learner's score for a specific course or curriculum
	/// This method will wait for authentication to complete before processing the event
	/// </summary>
	/// <param name="assessmentName">Name of the assessment to start</param>
	/// <param name="meta">Optional metadata with assessment details</param>
	public static void EventAssessmentStart(string assessmentName, Dictionary<string, string> meta = null)
	{
		using var observed = AbxrObserver.AppScope(AbxrObserver.RecordKind.Event, meta);
		X?.EventAssessmentStart(assessmentName, meta);
	}

	/// <summary>
	/// Complete an assessment with score and status - triggers LMS grade recording
	/// When complete, automatically records and closes the assessment in supported LMS platforms.
	/// Score is clamped to [score_min, score_max]; defaults are 0 and 100. If your scale differs, pass score_min and score_max in meta to avoid clamping and a warning in logs.
	/// </summary>
	/// <param name="assessmentName">Name of the assessment (must match the start event)</param>
	/// <param name="score">Numerical score achieved (typically 0-100; if your range differs, set score_min and score_max in meta)</param>
	/// <param name="status">Result status of the assessment (Pass, Fail, Complete, etc.)</param>
	/// <param name="meta">Optional metadata; include score_min and score_max when your scoring range is not 0-100</param>
	public static void EventAssessmentComplete(string assessmentName, int score, EventStatus status = EventStatus.Complete, Dictionary<string, string> meta = null)
	{
		using var observed = AbxrObserver.AppScope(AbxrObserver.RecordKind.Event, meta);
		X?.EventAssessmentComplete(assessmentName, score, status, meta);
	}
	public static void EventAssessmentComplete(string assessmentName, string score) =>
		EventAssessmentComplete(assessmentName, int.Parse(score), EventStatus.Complete);  // disambiguating 2-arg overload
	public static void EventAssessmentComplete(string assessmentName, string score, EventStatus result = EventStatus.Complete, Dictionary<string, string> meta = null) =>
		EventAssessmentComplete(assessmentName, int.Parse(score), result, meta);  // just here for backwards compatibility
	public static void EventAssessmentComplete(string assessmentName, string score, ResultOptions result = ResultOptions.Complete, Dictionary<string, string> meta = null) =>
		EventAssessmentComplete(assessmentName, int.Parse(score), ToEventStatus(result), meta);  // just here for backwards compatibility
	
	/// <summary>
	/// Start tracking an experience - developer-friendly wrapper for EventAssessmentStart
	/// This method provides a more intuitive API for VR experiences that don't feel like traditional assessments
	/// but still need assessment tracking behind the scenes for LMS integration
	/// </summary>
	/// <param name="experienceName">Name of the experience to start</param>
	/// <param name="meta">Optional metadata with experience details</param>
	public static void EventExperienceStart(string experienceName, Dictionary<string, string> meta = null)
	{
		using var observed = AbxrObserver.AppScope(AbxrObserver.RecordKind.Event, meta);
		X?.EventExperienceStart(experienceName, meta);
	}
	
	/// <summary>
	/// Complete an experience - developer-friendly wrapper for EventAssessmentComplete
	/// This method automatically uses score=100 and status=Complete, making it perfect for VR experiences
	/// where completion itself is the goal rather than a graded assessment
	/// </summary>
	/// <param name="experienceName">Name of the experience (must match the start event)</param>
	/// <param name="meta">Optional metadata with completion details</param>
	public static void EventExperienceComplete(string experienceName, Dictionary<string, string> meta = null)
	{
		using var observed = AbxrObserver.AppScope(AbxrObserver.RecordKind.Event, meta);
		X?.EventExperienceComplete(experienceName, meta);
	}
	
	/// <summary>
	/// Start tracking an objective - individual learning goals within assessments
	/// Objectives represent specific tasks or skills that contribute to overall assessment scores
	/// </summary>
	/// <param name="objectiveName">Name of the objective to start</param>
	/// <param name="meta">Optional metadata with objective details</param>
	public static void EventObjectiveStart(string objectiveName, Dictionary<string, string> meta = null)
	{
		using var observed = AbxrObserver.AppScope(AbxrObserver.RecordKind.Event, meta);
		X?.EventObjectiveStart(objectiveName, meta);
	}

	/// <summary>
	/// Complete an objective with score and status - contributes to overall assessment
	/// Objectives automatically calculate duration if corresponding start event was logged.
	/// Score is clamped to [score_min, score_max]; defaults are 0 and 100. If your scale differs, pass score_min and score_max in meta to avoid clamping and a warning in logs.
	/// </summary>
	/// <param name="objectiveName">Name of the objective (must match the start event)</param>
	/// <param name="score">Numerical score achieved (typically 0-100; if your range differs, set score_min and score_max in meta)</param>
	/// <param name="status">Result status (Complete, Pass, Fail, etc.)</param>
	/// <param name="meta">Optional metadata; include score_min and score_max when your scoring range is not 0-100</param>
	public static void EventObjectiveComplete(string objectiveName, int score, EventStatus status = EventStatus.Complete, Dictionary<string, string> meta = null)
	{
		using var observed = AbxrObserver.AppScope(AbxrObserver.RecordKind.Event, meta);
		X?.EventObjectiveComplete(objectiveName, score, status, meta);
	}
	public static void EventObjectiveComplete(string objectiveName, string score, EventStatus result = EventStatus.Complete, Dictionary<string, string> meta = null) =>
		EventObjectiveComplete(objectiveName, int.Parse(score), result, meta);  // just here for backwards compatibility
	
	/// <summary>
	/// Start tracking a user interaction - granular user actions within objectives
	/// Interactions capture specific user behaviors like clicks, selections, or inputs
	/// </summary>
	/// <param name="interactionName">Name of the interaction to start</param>
	/// <param name="meta">Optional metadata with interaction context</param>
	public static void EventInteractionStart(string interactionName, Dictionary<string, string> meta = null)
	{
		using var observed = AbxrObserver.AppScope(AbxrObserver.RecordKind.Event, meta);
		X?.EventInteractionStart(interactionName, meta);
	}

	/// <summary>
	/// Complete an interaction with type, response, and optional metadata
	/// Interactions automatically calculate duration if corresponding start event was logged
	/// </summary>
	/// <param name="interactionName">Name of the interaction (must match the start event)</param>
	/// <param name="type">Type of interaction (Select, Text, Bool, Rating, etc.)</param>
	/// <param name="result">User's response (e.g., Correct, Incorrect, Neutral)</param>
	/// <param name="response">User's response (e.g., "A", "red_pill", "blue_pill")</param>
	/// <param name="meta">Optional metadata with interaction details</param>
	public static void EventInteractionComplete(string interactionName, InteractionType type) =>
		EventInteractionComplete(interactionName, type, InteractionResult.Neutral, null);  // disambiguating 2-arg overload
	public static void EventInteractionComplete(string interactionName, InteractionType type, InteractionResult result = InteractionResult.Neutral, string response = null, Dictionary<string, string> meta = null)
	{
		using var observed = AbxrObserver.AppScope(AbxrObserver.RecordKind.Event, meta);
		X?.EventInteractionComplete(interactionName, type, result, response, meta);
	}
	public static void EventInteractionComplete(string interactionName, InteractionType type, string response = "", Dictionary<string, string> meta = null) =>
		EventInteractionComplete(interactionName, type, InteractionResult.Neutral, response, meta); // Just here for backwards compatability
	// backwards compatibility for very old method signature (string, string, string, InteractionType, meta)
	public static void EventInteractionComplete(string interactionName, string result, string response, InteractionType interactionType, Dictionary<string, string> meta = null)
	{
		// Convert string result to InteractionResult enum
		InteractionResult interactionResult = result?.ToLowerInvariant() switch
		{
			"true" or "correct" or "pass" => InteractionResult.Correct,
			"false" or "incorrect" or "fail" => InteractionResult.Incorrect,
			_ => InteractionResult.Neutral
		};
			
		EventInteractionComplete(interactionName, interactionType, interactionResult, response, meta);
	}
	
	/// <summary>
	/// Start tracking a level or stage in your application
	/// Levels represent discrete sections or progressions in games, training, or experiences
	/// </summary>
	/// <param name="levelName">Name of the level to start</param>
	/// <param name="meta">Optional metadata with level details</param>
	public static void EventLevelStart(string levelName, Dictionary<string, string> meta = null)
	{
		using var observed = AbxrObserver.AppScope(AbxrObserver.RecordKind.Event, meta);
		X?.EventLevelStart(levelName, meta);
	}
	
	/// <summary>
	/// Complete a level with score and optional metadata
	/// Levels automatically calculate duration if corresponding start event was logged
	/// </summary>
	/// <param name="levelName">Name of the level (must match the start event)</param>
	/// <param name="score">Numerical score achieved for this level</param>
	/// <param name="meta">Optional metadata with completion details</param>
	public static void EventLevelComplete(string levelName, int score, Dictionary<string, string> meta = null)
	{
		using var observed = AbxrObserver.AppScope(AbxrObserver.RecordKind.Event, meta);
		X?.EventLevelComplete(levelName, score, meta);
	}
	public static void EventLevelComplete(string levelName, string score, Dictionary<string, string> meta = null) =>
		EventLevelComplete(levelName, int.Parse(score), meta); // backwards compatibility
	
	/// <summary>
	/// Flag critical training events for auto-inclusion in the Critical Choices Chart
	/// Use this to mark important safety checks, high-risk errors, or critical decision points
	/// These events receive special treatment in analytics dashboards and reports
	/// </summary>
	/// <param name="label">Label for the critical event (will be prefixed with CRITICAL_ABXR_)</param>
	/// <param name="meta">Optional metadata with critical event details</param>
	public static void EventCritical(string label, Dictionary<string, string> meta = null)
	{
		using var observed = AbxrObserver.AppScope(AbxrObserver.RecordKind.Event, meta);
		X?.EventCritical(label, meta);
	}
	
	
	// ── Logging ─────────────────────────────────────────────────────────────────────────────────────────────────────
	
	/// <summary>
	/// General logging method with configurable level - main logging function
	/// </summary>
	/// <param name="logMessage">The log message</param>
	/// <param name="logLevel">Log level (defaults to LogLevel.Info)</param>
	/// <param name="metadata">Any additional information (optional)</param>
	public static void Log(string logMessage, LogLevel logLevel = LogLevel.Info, Dictionary<string, string> metadata = null)
	{
		using var observed = AbxrObserver.AppScope(AbxrObserver.RecordKind.Log, metadata);
		X?.Log(logMessage, logLevel, metadata);
	}

	/// <summary>
	/// Add log information at the 'Debug' level
	/// </summary>
	/// <param name="logText">The log text</param>
	/// <param name="metadata">Any additional information (optional)</param>
	public static void LogDebug(string logText, Dictionary<string, string> metadata = null)
	{
		using var observed = AbxrObserver.AppScope(AbxrObserver.RecordKind.Log, metadata);
		Log(logText, LogLevel.Debug, metadata);
	}

	/// <summary>
	/// Add log information at the 'Informational' level
	/// </summary>
	/// <param name="logText">The log text</param>
	/// <param name="metadata">Any additional information (optional)</param>
	public static void LogInfo(string logText, Dictionary<string, string> metadata = null)
	{
		using var observed = AbxrObserver.AppScope(AbxrObserver.RecordKind.Log, metadata);
		Log(logText, LogLevel.Info, metadata);
	}

	/// <summary>
	/// Add log information at the 'Warning' level
	/// </summary>
	/// <param name="logText">The log text</param>
	/// <param name="metadata">Any additional information (optional)</param>
	public static void LogWarn(string logText, Dictionary<string, string> metadata = null)
	{
		using var observed = AbxrObserver.AppScope(AbxrObserver.RecordKind.Log, metadata);
		Log(logText, LogLevel.Warn, metadata);
	}

	/// <summary>
	/// Add log information at the 'Error' level
	/// </summary>
	/// <param name="logText">The log text</param>
	/// <param name="metadata">Any additional information (optional)</param>
	public static void LogError(string logText, Dictionary<string, string> metadata = null)
	{
		using var observed = AbxrObserver.AppScope(AbxrObserver.RecordKind.Log, metadata);
		Log(logText, LogLevel.Error, metadata);
	}

	/// <summary>
	/// Add log information at the 'Critical' level
	/// </summary>
	/// <param name="logText">The log text</param>
	/// <param name="metadata">Any additional information (optional)</param>
	public static void LogCritical(string logText, Dictionary<string, string> metadata = null)
	{
		using var observed = AbxrObserver.AppScope(AbxrObserver.RecordKind.Log, metadata);
		Log(logText, LogLevel.Critical, metadata);
	}

	
	// ── Telemetry ───────────────────────────────────────────────────────────────────────────────────────────────────
	
	/// <summary>
	/// Manual telemetry activation when automatic telemetry is off.
	/// If Enable Automatic Telemetry is unchecked in the AbxrLib configuration,
	/// you can manually start tracking system telemetry with this function call.
	/// This captures headset/controller movements, performance metrics, and environmental data.
	/// </summary>
	public static void TrackAutoTelemetry() => X?.TrackAutoTelemetry();
	
	/// <summary>
	/// Send spatial, hardware, or system telemetry data for XR analytics
	/// Captures headset/controller movements, performance metrics, and environmental data
	/// </summary>
	/// <param name="telemetryName">Type of telemetry data (e.g., "headset_position", "frame_rate", "battery_level")</param>
	/// <param name="telemetryData">Key-value pairs of telemetry measurements</param>
	public static void Telemetry(string telemetryName, Dictionary<string, string> telemetryData)
	{
		using var observed = AbxrObserver.AppScope(AbxrObserver.RecordKind.Telemetry, telemetryData);
		X?.Telemetry(telemetryName, telemetryData);
	}
	
	// BACKWARD COMPATIBILITY ONLY - DO NOT DOCUMENT
	public static void TelemetryEntry(string telemetryName, Dictionary<string, string> telemetryData)
	{
		using var observed = AbxrObserver.AppScope(AbxrObserver.RecordKind.Telemetry, telemetryData);
		X?.Telemetry(telemetryName, telemetryData);
	}
	
	
	// ── Storage ─────────────────────────────────────────────────────────────────────────────────────────────────────
	
	/// <summary>
	/// Get the session data with the default name 'state'
	/// Offline the callback gets null, which doesn't mean nothing is saved: don't write a default over it.
	/// Call this as follows:
	/// StartCoroutine(StorageGetDefaultEntry(scope, result => {
	///	    Logcat.Info("Result: " + result);
	/// }));
	/// </summary>
	/// <param name="scope">Get from 'device' or 'user'</param>
	/// <param name="callback">Return value when finished</param>
	/// <returns>All the session data stored under the default name 'state'</returns>
	public static IEnumerator StorageGetDefaultEntry(StorageScope scope, Action<List<Dictionary<string, string>>> callback) =>
		X?.StorageGetDefaultEntry(scope, callback);
	
	/// <summary>
	/// Get the session data with the given name
	/// Offline the callback gets null, which doesn't mean nothing is saved: don't write a default over it.
	/// Call this as follows:
	/// StartCoroutine(StorageGetDefaultEntry(scope, result => {
	///	    Logcat.Info("Result: " + result);
	/// }));
	/// </summary>
	/// <param name="entryName">The name of the entry to retrieve</param>
	/// <param name="scope">Get from 'device' or 'user'</param>
	/// <param name="callback">Return value when finished</param>
	/// <returns>All the session data stored under the given name</returns>
	public static IEnumerator StorageGetEntry(string entryName, StorageScope scope, Action<List<Dictionary<string, string>>> callback) =>
		X?.StorageGetEntry(entryName, scope, callback);
	
	/// <summary>
	/// Set the session data with the default name 'state'
	/// </summary>
	/// <param name="entry">The data to store</param>
	/// <param name="scope">Store under 'device' or 'user'</param>
	/// <param name="policy">How should this be stored, 'keep latest' or 'append history' (defaults to 'keep latest')</param>
	public static void StorageSetDefaultEntry(Dictionary<string, string> entry, StorageScope scope, StoragePolicy policy = StoragePolicy.KeepLatest)
	{
		using var observed = AbxrObserver.AppScope(AbxrObserver.RecordKind.Storage, entry);
		X?.StorageSetDefaultEntry(entry, scope, policy);
	}
	
	/// <summary>
	/// Set the session data with the given name
	/// </summary>
	/// <param name="entryName">The name of the entry to store</param>
	/// <param name="entryData">The data to store</param>
	/// <param name="scope">Store under 'device' or 'user'</param>
	/// <param name="policy">How should this be stored, 'keep latest' or 'append history' (defaults to 'keep latest')</param>
	public static void StorageSetEntry(string entryName, Dictionary<string, string> entryData, StorageScope scope, StoragePolicy policy = StoragePolicy.KeepLatest)
	{
		using var observed = AbxrObserver.AppScope(AbxrObserver.RecordKind.Storage, entryData);
		X?.StorageSetEntry(entryName, entryData, scope, policy);
	}
	
	/// <summary>
	/// Remove the session data stored under the default name 'state'
	/// </summary>
	/// <param name="scope">Remove from 'device' or 'user' (defaults to 'user')</param>
	public static void StorageRemoveDefaultEntry(StorageScope scope = StorageScope.User) =>
		X?.StorageRemoveDefaultEntry(scope);
	
	/// <summary>
	/// Remove the session data stored under the given name
	/// </summary>
	/// <param name="entryName">The name of the entry to remove</param>
	/// <param name="scope">Remove from 'device' or 'user' (defaults to 'user')</param>
	public static void StorageRemoveEntry(string entryName, StorageScope scope = StorageScope.User) =>
		X?.StorageRemoveEntry(entryName, scope);
	
	/// <summary>
	/// Remove all the session data stored on the device or for the current user
	/// </summary>
	/// <param name="scope">Remove all from 'device' or 'user' (defaults to 'user')</param>
	public static void StorageRemoveMultipleEntries(StorageScope scope = StorageScope.User) =>
		X?.StorageRemoveMultipleEntries(scope);
	
	
	/// <summary>
	/// Register a super metadata that will be automatically included in all events
	/// super metadata persist across app sessions and are stored locally
	/// </summary>
	/// <param name="key">Metadata name</param>
	/// <param name="value">Metadata value</param>
	/// <param name="overwrite">Overwrite existing super metadata (optional)</param>
	public static void Register(string key, string value, bool overwrite = true) => X?.Register(key, value, overwrite);
	
	
	// ── Super Metadata ──────────────────────────────────────────────────────────────────────────────────────────────
	
	/// <summary>
	/// Register a super metadata only if it doesn't already exist
	/// Will not overwrite existing super metadata with the same key
	/// </summary>
	/// <param name="key">Metadata name</param>
	/// <param name="value">Metadata value</param>
	public static void RegisterOnce(string key, string value) => X?.RegisterOnce(key, value);
	
	/// <summary>
	/// Remove a super metadata entry
	/// </summary>
	/// <param name="key">Metadata name to remove</param>
	public static void Unregister(string key) => X?.Unregister(key);

	/// <summary>
	/// Clear all super metadata
	/// Clears all super metadata from persistent storage (matches Mixpanel.Reset())
	/// </summary>
	public static void Reset() => X?.Reset();

	/// <summary>
	/// Get a copy of all current super metadata. Returns null when there is no subsystem or when the subsystem has no super metadata set.
	/// </summary>
	/// <returns>Dictionary containing all super metadata, or null when none</returns>
	public static Dictionary<string, string> GetSuperMetaData()
	{
		var d = X?.GetSuperMetaData();
		return (d != null && d.Count == 0) ? null : d;
	}
	
	
	// ── Modules ─────────────────────────────────────────────────────────────────────────────────────────────────────
	
	public static bool StartModuleAtIndex(int moduleIndex) => X?.StartModuleAtIndex(moduleIndex) ?? false;
	
	/// <summary>
	/// Get all available modules from the authentication response
	/// Provides complete module information including id, name, target, and order
	/// Returns empty list if no authentication has completed yet
	/// </summary>
	/// <returns>List of ModuleData objects with complete module information</returns>
	public static List<ModuleData> GetModuleList() => X?.GetModuleList();
	
	
	// ── Arbor MDM API ───────────────────────────────────────────────────────────────────────────────────────────────
	
	/// <summary>Gets the UUID assigned to device by ArborXR.</summary>
	/// <returns>UUID is provided as a string.</returns>
	public static string GetDeviceId() => X?.GetDeviceId();

	/// <summary>
	///   Sets the device ID to use for auth and elsewhere. When set, this value is used instead of ArborMdmClient.
	///   Call before StartAuthentication() when using config/setter credentials. Pass null to clear the override.
	/// </summary>
	public static void SetDeviceId(string deviceId) => X?.SetDeviceId(deviceId);

	/// <summary>Gets the serial number assigned to device by OEM.</summary>
	/// <returns>Serial number is provided as a string.</returns>
	public static string GetDeviceSerial() => X?.GetDeviceSerial();

	/// <summary>Gets the title given to device by admin through the ArborXR Web Portal.</summary>
	public static string GetDeviceTitle() => X?.GetDeviceTitle();

	/// <summary>Gets the tags added to device by admin through the ArborXR Web Portal.</summary>
	/// <returns>Tags are represented as a string array. Array will be empty if no tags are assigned to device.</returns>
	public static string[] GetDeviceTags() => X?.GetDeviceTags();

	/// <summary>
	///   Gets the UUID of the organization where the device is assigned. Organizations are created in the
	///   ArborXR Web Portal. A value set with SetOrgId() comes first, then the ArborXR client's. Without an org from the
	///   client, as on a headset paired with a passcode, it's the organization the app signed in to. Until it signs in
	///   online, that's the one its last online sign-in returned, so an offline sign-in has it too. Otherwise the Org ID in
	///   the configuration, if any.
	/// </summary>
	/// <returns>UUID is provided as a string. Empty or null when nothing supplies one.</returns>
	public static string GetOrgId() => X?.GetOrgId();

	/// <summary>The org ID auth builds credentials from: GetOrgId() without the sign-in value.</summary>
	internal static string GetCredentialOrgId() => X?.GetCredentialOrgId();

	/// <summary>
	///   Sets the organization ID to use for auth. When set, this value is used instead of ArborMdmClient or Configuration,
	///   and GetOrgId() returns it, even after a sign-in returns another. Call before StartAuthentication(). Pass null to
	///   clear the override. On an Android or WebGL build that can pair, the first authentication decides the launch's
	///   identity, so a value set after a launch settled with no organization is ignored for that launch. An app that gets
	///   it after an async step should turn off auto-start and call StartAuthentication() once it's set.
	/// </summary>
	public static void SetOrgId(string orgId) => X?.SetOrgId(orgId);

	/// <summary>
	///   Sets the auth secret (fingerprint) to use for auth. When set, this value is used instead of ArborMdmClient.
	///   Call before StartAuthentication(). Pass null to clear the override. Like SetOrgId, a value set after a launch
	///   settled with no organization is ignored for that launch where the app can pair.
	/// </summary>
	public static void SetAuthSecret(string authSecret) => X?.SetAuthSecret(authSecret);

	/// <summary>
	///   Gets the name assigned to organization by admin through the ArborXR Web Portal. Only the ArborXR client supplies
	///   it, so it's empty without the client, even where GetOrgId() returns the organization the app signed in to.
	/// </summary>
	public static string GetOrgTitle() => X?.GetOrgTitle();

	/// <summary>
	///   Gets the identifier generated by ArborXR when admin assigns title to organization. Like GetOrgTitle(), only the
	///   ArborXR client supplies it.
	/// </summary>
	public static string GetOrgSlug() => X?.GetOrgSlug();

	/// <summary>Gets the physical MAC address assigned to device by OEM.</summary>
	/// <returns>MAC address is provided as a string.</returns>
	public static string GetMacAddressFixed() => X?.GetMacAddressFixed();

	/// <summary>Gets the randomized MAC address for the current WiFi connection.</summary>
	/// <returns>MAC address is provided as a string.</returns>
	public static string GetMacAddressRandom() => X?.GetMacAddressRandom();

	/// <summary>Gets whether the device is SSO authenticated.</summary>
	/// <returns>Whether the device is SSO authenticated.</returns>
	public static bool GetIsAuthenticated() => X?.GetIsAuthenticated() ?? false;

	/// <summary>Gets SSO access token.</summary>
	/// <returns>SSO access token.</returns>
	public static string GetAccessToken() => X?.GetAccessToken();

	/// <summary>Gets SSO refresh token.</summary>
	/// <returns>SSO refresh token.</returns>
	public static string GetRefreshToken() => X?.GetRefreshToken();

	/// <summary>Gets SSO token remaining lifetime.</summary>
	/// <returns>The remaining lifetime of the access token in seconds.</returns>
	public static DateTime? GetExpiresDateUtc() => X?.GetExpiresDateUtc();

	// <summary>Gets the device fingerprint.</summary>
	/// <returns>The device fingerprint.</returns>
	public static string GetFingerprint() => X?.GetFingerprint();
	
	// ────────────────────────────────────────────────────────────────────────────────────────────────────────────────

	/// <summary>
	/// Sets the Insights REST base URL at runtime (e.g. staging vs production). Allowed only before authentication has been started for the first time this run
	/// (call before <see cref="StartAuthentication"/> or any path that calls into auth). After the first auth flow starts, the URL cannot be changed until the app restarts.
	/// Updates <see cref="Configuration.Instance"/>; also syncs ArborInsightsClient when the JNI bridge is initialized (Android).
	/// </summary>
	/// <returns>True if the URL was applied; false if validation failed or authentication has already started (<paramref name="errorMessage"/> explains why).</returns>
	public static bool TrySetRestUrl(string restUrl, out string errorMessage)
	{
		if (!Configuration.TryValidateRestUrl(restUrl, out errorMessage))
			return false;
		if (AbxrSubsystem.Instance != null && AbxrSubsystem.Instance.HasAuthenticationStarted)
		{
			errorMessage = "restUrl cannot be changed after authentication has started. Call before the first StartAuthentication() (or equivalent) in this app run.";
			return false;
		}
		Configuration.Instance.restUrl = restUrl;
		AbxrSubsystem.Instance?.NotifyRestUrlChanged();
		return true;
	}

	/// <summary>For testing only. Restores <see cref="OnQuitAssessmentStatus"/> and related quit-closing defaults.</summary>
	internal static void ResetQuitClosingEventDefaultsForTesting()
	{
		OnQuitAssessmentStatus = EventStatus.Fail;
		OnQuitAssessmentScore = 0;
		OnQuitObjectiveStatus = EventStatus.Incomplete;
		OnQuitObjectiveScore = 0;
		OnQuitInteractionType = InteractionType.Null;
		OnQuitInteractionResult = InteractionResult.Neutral;
		OnQuitInteractionResponse = "";
		OnQuitInteractionScore = null;
	}
	
	private static AbxrSubsystem X
	{
		get
		{
			if (AbxrSubsystem.Instance == null)
			{
				Logcat.Warn("Not initialized yet.");
				return null;
			}
			return AbxrSubsystem.Instance;
		}
	}
}