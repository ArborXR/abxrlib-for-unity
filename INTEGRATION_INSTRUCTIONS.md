# ABXRLib for Unity – Integration Instructions

This document helps developers (and AI assistants) integrate **abxrlib-for-unity** into a Unity XR project. Use it as a step-by-step guide and as a **skill-style reference** so any AI agent can implement or correct an integration consistently.

---

## 1. Purpose and audience

- **Developers:** Share this document with your AI assistant when asking it to integrate or fix AbxrLib in your project. The instructions describe the goals and rules; the AI will review *your* codebase to see how you structure scenes, modules, navigation, and user identity, then apply these rules.
- **AI agents:** Use this document as the source of truth. You have not seen the customer’s code before. Your task is to (1) understand the goals and requirements below, (2) review the customer’s project to find where training/modules start and end, where users are identified, and how navigation to modules or scenarios works, and (3) implement or correct the integration using only the APIs and patterns described here. Prefer existing SDK APIs; do not propose changes to the abxrlib-for-unity package unless the customer explicitly needs a new feature.

**Documentation (all on the ArborXR Developer Portal):**

- **Quickstart:** [https://developers.arborxr.com/docs/insights/quickstart/](https://developers.arborxr.com/docs/insights/quickstart/)
- **Full documentation:** [https://developers.arborxr.com/docs/insights/full-documentation/](https://developers.arborxr.com/docs/insights/full-documentation/)

Do not reference or rely on files outside this package or the Developer Portal. The customer typically only has this repo and the docs at [developers.arborxr.com](https://developers.arborxr.com). A minimal demo app exists at [https://github.com/ArborXR/abxrlib-for-unity-demo-app](https://github.com/ArborXR/abxrlib-for-unity-demo-app) for reference only—the customer does not need it downloaded, and the AI should not download it for them; this document and the Developer Portal are sufficient for integration.

---

## 2. Installation and configuration

### 2.1 Install the package

1. In Unity: **Window → Package Manager → Add package from git URL**
2. URL: `https://github.com/ArborXR/abxrlib-for-unity.git#v3.1.0`
3. After import, **Analytics for XR** appears in the menu; configuration is under **Analytics for XR → Configuration**.
4. The **AbxrLib Setup** wizard opens automatically once the package finishes installing (credentials → project setup → first events). It writes to the same config asset as **Analytics for XR → Configuration**, so the steps below can be done in either place. Reopen it with **Analytics for XR → Setup Wizard**.

### 2.1a Sign-in UI: import only if you need it

The package ships **no UI**. AbxrLib's world-space keyboard, PIN pad, exit polls, and QR scanning are a separate import, which is what keeps TextMeshPro, uGUI, and XR Interaction Toolkit out of projects that do not draw them.

- **Want AbxrLib to collect PIN / email?** Import it: wizard → **Import world-space UI**, or **Window → Package Manager → AbxrLib for Unity → Samples → World-Space UI → Import**. TextMeshPro is added automatically if missing. It lands in `Assets/Samples/AbxrLib for Unity/<version>/World-Space UI/`.
- **Collecting input in your own app?** Skip it. Assign `Abxr.OnInputRequested` and submit with `Abxr.OnInputSubmitted` (§ auth input below). Everything else — events, telemetry, logs, storage, auth — works without it.

Because the UI is imported into `Assets/`, **updating AbxrLib does not update it**. The wizard detects a version mismatch and offers a re-import (it overwrites the imported copy).

> **AI agents:** if a task involves the keyboard, PIN pad, exit poll, QR scanning, or their prefabs, first check whether `Assets/Samples/**/World-Space UI/` exists. If it does not, the project is core-only and those types are not in the compilation — do not add `using AbxrLib.Runtime.UI...` or reference `KeyboardHandler` / `ExitPollHandler`; use `Abxr.OnInputRequested` instead.

### 2.2 Configure credentials (app token / org token)

Use **app token** and **org token** for authentication. In **Analytics for XR → Configuration**:

- **Use App Tokens:** On in every new project, where the checkbox doesn't show. It shows only in a project that is on the legacy scheme or still has legacy values saved; tick it to switch to App Tokens, untick it to switch back.
- **App Token:** Required. JWT for your app (from your distribution channel or ArborXR portal).
- **Org Token:** Not set in a new project: the SDK uses the **dynamic org token** (derived from device/org context when available) or passcode pairing, and in `Development` the App Token. The field shows only when the project already has one saved, or is already on **Build Type** `Production (Custom APK)` (single-customer builds), where it is required.

**Development / testing:** Set **Build Type** to `Development` and set App Token. The App Token is used as the org token, so the app signs in as the organization that owns it, unless the project already has an Org Token saved, which is used instead. On ArborXR-managed devices, org context is supplied at runtime (dynamic org token).

**Production (customer builds):** Set App Token. Use dynamic org token (no org token saved in config; the Org Token field shows when one is) where the device or runtime provides org context. A project already on `Production (Custom APK)` keeps that build type and its required org token; other projects are not offered it, and a customer's org token is not self-serve (contact ArborXR).

**Security:** Do not compile org tokens or long-lived secrets into builds distributed to third parties unless required for a single-customer deployment. Prefer dynamic org token where possible.

**Legacy (app ID / org ID / auth secret):** A project that already uses the legacy scheme keeps working: Configuration still shows App ID, Org ID, and Auth Secret, with the **Use App Tokens** checkbox for switching. New projects use an App Token and are not shown the legacy fields.

### 2.3 Optional: Android + ArborInsightsClient

The **Enable ArborInsightsClient** setting (Analytics for XR → Configuration → Advanced, on by default) routes authentication and data through the device-side ArborInsightsClient service where that service is present, and falls back to REST everywhere else — so the setting is safe to leave on. The setting is **deprecated**: the ArborInsightsClient service was never released and is being removed in a later release, after which the setting does nothing. It still works in 3.1. There is nothing to install; leave it as it is.

---

## 3. Required: Assessment events (LMS compatibility)

**Assessment events are required** for grading dashboards and LMS integration. Every training “unit” or “module” that should be reported to the LMS must have a matching start and complete pair.

### 3.1 Minimum pattern

```csharp
// When the training/module starts (e.g. scene load, scenario start)
Abxr.EventAssessmentStart("your_assessment_name");

// When the training/module ends (with score and status)
Abxr.EventAssessmentComplete("your_assessment_name", score, EventStatus.Pass);  // or Fail, Incomplete, etc.
```

- **Score:** Integer, typically 0–100. Use metadata (e.g. `max_score`) if your scale differs.
- **EventStatus:** `Pass`, `Fail`, `Complete`, `Incomplete`, `Browsed`, `NotAttempted`.

### 3.2 Where to call them

- **Single-scenario app:** Call `EventAssessmentStart` in `Start()` (or when the experience begins) and `EventAssessmentComplete` when the experience ends (success, fail, or exit).
- **Multi-module app:** Call `EventAssessmentStart(moduleName)` when each module/scenario starts and `EventAssessmentComplete(moduleName, score, status)` when that module completes. The SDK uses the assessment name as the effective “module” for LMS and reporting; do **not** put `"module"` in event metadata (see reserved keys below).

### 3.3 Optional: objectives and interactions

For finer-grained analytics and LMS objectives:

- **Objectives:** Call `EventObjectiveStart("objective_id")` when the objective begins and `EventObjectiveComplete("objective_id", score, status)` when it ends. Start/complete pairs let the backend compute duration and align with LMS objective tracking.
- **Interactions:** `EventInteractionStart("interaction_id")` / `EventInteractionComplete("interaction_id", type, result, response, meta)`.

See the [full documentation](https://developers.arborxr.com/docs/insights/full-documentation/) for parameters and enums.

### 3.4 Score and status: avoid parsing pass/fail strings as numbers

When the app has a pass/fail or similar outcome as a **string** (e.g. `"Pass"`, `"Fail"`), do **not** pass that string into a numeric parameter (e.g. `int.Parse("Pass")` will throw). Derive both score and `EventStatus`:

- `"Pass"` → score 100, `EventStatus.Pass`
- `"Fail"` → score 0, `EventStatus.Fail`
- Other (e.g. `"N/A"`, skipped) → score 0, `EventStatus.Incomplete` (or `NotAttempted` as appropriate)

---

## 4. Reserved keys and metadata

### 4.1 Do not use these in event metadata

The SDK reserves these for module/deep-link support. Do **not** pass them in event `meta` or as custom keys:

- `"module"`
- `"moduleName"`
- `"moduleId"`
- `"moduleOrder"`

The library sets module context from the **assessment name** when you call `EventAssessmentStart(assessmentName)`. Putting `"module"` in metadata can break LMS and reporting.

### 4.2 Use `Abxr.Register()` for global context

For data that should be included on **all** subsequent events (e.g. scenario name, lesson id, language), use **super metadata** instead of repeating the same keys on every event:

```csharp
// When scenario/module starts – set once, then all events carry it
Abxr.Register("scenario_name", currentScenarioName);
Abxr.Register("lesson", lessonId);
Abxr.Register("language_code", languageCode);
```

- `Abxr.Register(key, value)` – set or overwrite.
- `Abxr.RegisterOnce(key, value)` – set only if not already set.
- `Abxr.Unregister(key)` – remove.
- `Abxr.Reset()` – clear all super metadata (e.g. when starting a new session or scenario).

Use `Register` at scenario/module start rather than stuffing the same keys into every `Event(...)` or `EventAssessmentComplete(...)` call.

---

## 5. User identity: userData vs metadata

### 5.1 Prefer userData for identity

Store **user/learner identity** in **userData**, not in event metadata:

- **Primary id:** `Abxr.SetUserId(id)` – sets the primary user id and syncs to the API.
- **Full user payload:** `Abxr.SetUserData(id, additionalFields)` – e.g. `Abxr.SetUserData(employeeId, new Abxr.Dict { {"employee_name", name}, {"site_id", siteId} })`.

Use the same logical id (e.g. employee id) as the primary id when it clearly identifies the user. Then use `Abxr.GetUserId()` or `Abxr.GetUserData()` in your app when you need to display or reference the user.

### 5.2 Login + StartNewSession order

**StartNewSession()** clears all auth state (including user data) and then runs fresh authentication. So:

- **Wrong:** `SetUserData(...)` then `StartNewSession()` – the user data is cleared before the new session uses it.
- **Right (new session on login):** Call `StartNewSession()` first; in your **OnAuthCompleted** handler, when auth succeeds, call `SetUserData(...)` and `Register(...)` so the new session is tied to the logged-in user. Offline, the handler usually gets `false` while the SDK retries (an email or text sign-in can get `true`; see below): call `SetUserData(...)` on `false` too, and the user data is saved with the session and sent when it uploads.
- **Right (same session, only identify):** Call only `SetUserData(...)` and `Register(...)`; do **not** call `StartNewSession()`.

---

## 6. Authentication and flow control

### 6.1 Wait for auth when needed

If your app must know whether auth succeeded before continuing (e.g. loading user-specific content or navigating to a module), subscribe to **OnAuthCompleted** and gate that logic there:

```csharp
Abxr.OnAuthCompleted += (success, errorMessage) => {
    if (success) {
        // Safe to use GetUserId(), GetUserData(), GetModuleList(), etc.
        StartAppFlow();
    } else {
        // Auth failed: show an error or a fallback flow. Offline, the SDK keeps retrying in the background,
        // so this can be followed by a call with success == true (see below).
    }
};
```

Subscribe **before** auth runs (e.g. in `Start()` or earlier; with auto-start auth, that means as early as your scene allows).

If the headset is offline or can't reach the ArborXR backend, **OnAuthCompleted** fires `false` right away, with a message saying the SDK is retrying in the background, so your app can go ahead without the user's identity as it would after any failed auth. On headsets and desktop from 3.1, once the app has signed in online on that device, two cases differ (see [Offline Capture](README.md#offline-capture)): an org that asks for an email or text sign-in gets the prompt offline instead, and **OnAuthCompleted** fires `true` once it's answered, with no second call when the backend accepts the answer (if it refuses it, **OnAuthCompleted** fires `false` and the prompt comes back); a PIN org's message is "A connection is needed to sign in with a PIN." The SDK keeps retrying, waiting longer between attempts, and fires **OnAuthCompleted** again with `true` once a retry succeeds. If the backend refuses the credentials instead, the SDK stops retrying and does not fire again. One sign-in can therefore report `false` and then `true`, so make your handler safe to run twice: keep anything that must happen once, such as starting a level, behind a flag. You don't need to call `Abxr.StartAuthentication()` again; while the SDK is retrying, that call does nothing. At the PIN or email step, each failed submission also fires **OnAuthCompleted** with `false`, even one that failed because the headset went offline, and the SDK asks for the input again.

A delayed authentication finishes wherever the user is at that moment. The SDK may then ask for the PIN or email (**OnInputRequested**, or the built-in sign-in UI) and send the first module to **OnModuleTarget**. Make both safe to arrive mid-content, for example by holding the navigation until the user reaches a natural break.

### 6.2 Module target (LMS deep link)

When the LMS (or backend) assigns specific modules, the SDK invokes **OnModuleTarget** with a target string (e.g. module or scenario id). Your app must **subscribe** and **navigate** the user to that module.

- Subscribe: `Abxr.OnModuleTarget += YourHandler;`
- In the handler: map the target string to your app’s notion of “module” or “scenario” (e.g. scene load, scenario id lookup) and perform the navigation.
- Unsubscribe in `OnDestroy`: `Abxr.OnModuleTarget -= YourHandler;`

**Pattern (recommended):** Implement a **single navigation entry point** in the app (e.g. a method that takes a module or scenario id and loads the right scene or content). Call it from (1) the **OnModuleTarget** handler when the LMS sends a target, and (2) any other place the app already navigates to a module (e.g. menu choice, external message, deep link). That way all paths use one pipeline and stay consistent with LMS behavior.

---

## 7. When the last module completes: OnAllModulesCompleted

If your app has multiple modules and the LMS sends a **sequence** of modules, the SDK fires **OnAllModulesCompleted** when the user completes the **last** module in that sequence. Use it to:

- Navigate the user back to a home screen or main menu.
- Call **Abxr.StartNewSession()** so the next run is a fresh session (recommended).

Example:

```csharp
Abxr.OnAllModulesCompleted += () => {
    // Your app: e.g. show main menu, home screen, or launcher
    ShowHomeScreen();  // or whatever the app uses to return the user to a neutral state
    Abxr.StartNewSession();
};
```

Subscribe/unsubscribe in the same component that handles **OnModuleTarget** (e.g. your navigation or bootstrap component) and unsubscribe in `OnDisable`/`OnDestroy`.

**LMS configuration:** In the LMS (or backend), configure the module target for this app to be the identifier your app expects (e.g. scenario id, module id) so that when the LMS sends a target, your **OnModuleTarget** handler can resolve it and navigate correctly.

---

## 8. Deep link and module target handling (summary)

| Source              | Purpose                         | Recommended implementation                                      |
|---------------------|---------------------------------|------------------------------------------------------------------|
| **Abxr.OnModuleTarget** | LMS/module assignment           | Subscribe in a persistent component; call your app’s single navigation entry point (e.g. load scene or scenario by id). |
| **External deep link** (e.g. Android intent, WebGL URL) | Open app to a specific module  | Parse in your own deep-link handler; then call the **same** navigation entry point so one code path handles both. |
| **OnAllModulesCompleted** | After last module in sequence   | Show home/main menu (or equivalent) + `Abxr.StartNewSession()`.                       |

Keep all handler logic in the customer’s app (e.g. their navigation component, deep-link handler); the SDK only provides the events and APIs.

**Other analytics or graph systems:** If the app also uses another analytics SDK or a visual/graph scripting system that fires events, ensure every reportable action (e.g. lesson exit, restart, unit complete) is also sent to Abxr. Mirror events or add hooks where that system runs so Abxr receives the same semantics (e.g. assessment complete, objective complete) for LMS and reporting.

---

## 9. Integration checklist (for you and for AI agents)

Use this to implement or audit an integration.

### Installation and config

- [ ] Package added via the git URL pinned to a release tag (`#v3.1.0`), or a local path.
- [ ] **Analytics for XR → Configuration** has **App Token** set; no **Org Token** saved, so the dynamic org token is used, unless the project is already on production_custom (or legacy credentials if still using app ID/org ID/auth secret).
- [ ] Production builds do not embed org token or long-lived secrets unless required for a single-customer deployment.
- [ ] Sign-in UI decided: **World-Space UI** sample imported, **or** `Abxr.OnInputRequested` handled by the app (§2.1a). One of the two is required for PIN or email auth to complete.
- [ ] On ArborXR-managed devices: **Build Type = Production**, no **Org Token** saved, **Enable ArborMdmClient** on. `Production (Custom APK)` is not for managed fleets — it ignores the MDM and pins every device to the configured org.

### Required events

- [ ] Every reportable training unit has `EventAssessmentStart(name)` at start.
- [ ] Every such unit has `EventAssessmentComplete(name, score, status)` at end (and optionally `meta`).
- [ ] Score and status are correct (e.g. no `int.Parse("Pass")`; use numeric score and `EventStatus`).

### Metadata and identity

- [ ] No reserved keys (`module`, `moduleName`, `moduleId`, `moduleOrder`) in event metadata.
- [ ] Repeating context (scenario, lesson, language) uses `Abxr.Register()` at start of scenario/module, not duplicated in every event.
- [ ] User identity is in userData (`SetUserId` / `SetUserData`), not only in event metadata.
- [ ] If login calls `StartNewSession()`, user data is set **after** auth completes (e.g. in OnAuthCompleted), not before.

### Auth and navigation

- [ ] If the app needs auth before proceeding, it subscribes to **OnAuthCompleted** and continues only when `success` is true. The handler is safe to run twice: offline, it usually gets `false` first and `true` once a retry succeeds, and an offline email or text sign-in can get `true` and later `false` if the backend refuses the answer.
- [ ] **OnModuleTarget** is subscribed (and unsubscribed in OnDisable/OnDestroy); the handler navigates to the requested module/scenario.
- [ ] If the app has multi-module sequences, **OnAllModulesCompleted** is subscribed and used to e.g. go home and call **Abxr.StartNewSession()**.

### Code quality

- [ ] Public API used is the global **Abxr** class (e.g. `Abxr.Event`, `Abxr.EventAssessmentStart`); no references to non-existent types (e.g. `Abxr.Runtime.Core.Abxr`).
- [ ] No changes to abxrlib-for-unity package code unless there is a stated need for a new feature (prefer using existing APIs).

---

## 10. Common mistakes and fixes

| Mistake | Fix |
|--------|-----|
| Putting `"module"` (or reserved keys) in event metadata | Remove from metadata; rely on assessment name and `EventAssessmentStart` for module context. |
| Repeating the same keys (scenario, lesson, etc.) in every event | Use `Abxr.Register("scenario_name", value)` (and similar) when the scenario/module starts. |
| Storing employee/user id only in event metadata | Use `Abxr.SetUserData(employeeId, { "employee_name", "site_id", ... })` and use the same id as primary id when appropriate. |
| Calling `SetUserData` then `StartNewSession` on login | Call `StartNewSession()` first; in **OnAuthCompleted**, call `SetUserData` and `Register` for the new session. |
| Not subscribing to **OnModuleTarget** | Add a handler that maps the target string to your navigation (e.g. scenario id → load scenario); subscribe before auth. |
| Ignoring **OnAllModulesCompleted** in multi-module flows | Subscribe and call the app’s “go home” (or equivalent) and **Abxr.StartNewSession()** when the last module completes. |
| Using wrong API for completion (e.g. `int.Parse("Pass")` for score) | Use numeric score and `EventStatus.Pass` / `EventStatus.Fail` (or other status) in `EventObjectiveComplete` / `EventAssessmentComplete`. |
| Referencing non-existent API (e.g. `Abxr.Runtime.Core.Abxr`) | Use the global **Abxr** class only (e.g. `Abxr.Event`, `Abxr.Register`). |

---

## 11. References (this package and Developer Portal only)

- **This package** – [README](README.md), [AGENTS.md](AGENTS.md) (architecture and key files; both live in the abxrlib-for-unity folder).
- **ArborXR Developer Portal** – [Quickstart](https://developers.arborxr.com/docs/insights/quickstart/), [Full documentation](https://developers.arborxr.com/docs/insights/full-documentation/). All further docs (events, LMS, troubleshooting) are at [https://developers.arborxr.com](https://developers.arborxr.com).
