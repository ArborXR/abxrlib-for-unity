// Copyright (c) 2026 ArborXR. All rights reserved.
// EditMode tests for the order Abxr.GetOrgId() resolves in (SDK-106): SetOrgId, then the ArborXR client, then the org ID the
// backend returned at sign-in, then the configured one. The client is Android-only, so the managed-headset rows live here;
// the sign-in paths run in PairingIdentityTests and OfflineQueueTests.
using AbxrLib.Runtime;
using NUnit.Framework;

[TestFixture]
public class OrgIdResolutionTests
{
    private const string SetOrg = "11111111-1111-1111-1111-111111111111";
    private const string ClientOrg = "22222222-2222-2222-2222-222222222222";
    private const string SignInOrg = "33333333-3333-3333-3333-333333333333";
    private const string ConfiguredOrg = "44444444-4444-4444-4444-444444444444";

    // A managed headset: the ArborXR client answers whatever the sign-in returned, as before SDK-106.
    [TestCase(null, true, ClientOrg, SignInOrg, ConfiguredOrg, ExpectedResult = ClientOrg)]
    [TestCase(null, true, ClientOrg, null, ConfiguredOrg, ExpectedResult = ClientOrg)]
    // A connected client with no org (an unenrolled headset paired with a passcode): the sign-in's, else the client's as before.
    [TestCase(null, true, null, SignInOrg, ConfiguredOrg, ExpectedResult = SignInOrg)]
    [TestCase(null, true, "", SignInOrg, ConfiguredOrg, ExpectedResult = SignInOrg)]
    [TestCase(null, true, null, null, ConfiguredOrg, ExpectedResult = null)]
    [TestCase(null, true, "", null, ConfiguredOrg, ExpectedResult = "")]
    // No client, as on a headset paired with a passcode or signed in with an org token.
    [TestCase(null, false, null, SignInOrg, ConfiguredOrg, ExpectedResult = SignInOrg)]
    [TestCase(null, false, null, SignInOrg, null, ExpectedResult = SignInOrg)]
    [TestCase(null, false, ClientOrg, SignInOrg, null, ExpectedResult = SignInOrg)] // installed but not connected
    // A backend from before SDK-100, or not signed in yet: the configured one, as before SDK-106.
    [TestCase(null, false, null, null, ConfiguredOrg, ExpectedResult = ConfiguredOrg)]
    [TestCase(null, false, null, "", ConfiguredOrg, ExpectedResult = ConfiguredOrg)]
    [TestCase(null, false, null, null, null, ExpectedResult = "")]
    // The app's own value wins over every source.
    [TestCase(SetOrg, true, ClientOrg, SignInOrg, ConfiguredOrg, ExpectedResult = SetOrg)]
    [TestCase(SetOrg, false, null, SignInOrg, ConfiguredOrg, ExpectedResult = SetOrg)]
    [TestCase("", false, null, SignInOrg, ConfiguredOrg, ExpectedResult = "")]
    public string ResolveOrgId_SetOrgId_ThenTheClient_ThenTheSignIn_ThenTheConfiguration(
        string overrideOrgId, bool clientConnected, string clientOrgId, string signInOrgId, string configuredOrgId) =>
        AbxrSubsystem.ResolveOrgId(overrideOrgId, clientConnected, clientOrgId, signInOrgId, configuredOrgId);
}
