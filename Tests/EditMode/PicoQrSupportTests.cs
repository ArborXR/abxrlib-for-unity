// Copyright (c) 2026 ArborXR. All rights reserved.
// Pins when the World-Space UI sample offers QR sign-in on PICO (SDK-51). Its reader uses PXR_CameraImage, which PICO
// supports only on the PICO 4 Ultra; the sample offers it from system version 5.13.0. The version strings are shaped
// like android.os.Build.DISPLAY on PICO and parse the way the client's PicoOsVersion does; the product strings are
// PXR_System's name plus the android.os.Build fields.
using System;
using AbxrLib.Runtime.Core;
using NUnit.Framework;

[TestFixture]
public class PicoQrSupportTests
{
    private const string Pico4UltraEnterprise = "PICO 4 Ultra Enterprise PICO A9210 A9210 A9210";

    [TestCase("5.15.0", 5, 15, 0, false)]
    [TestCase("5.15.5", 5, 15, 5, false)]
    [TestCase("6.0.0", 6, 0, 0, false)]
    [TestCase("5.9.9.0", 5, 9, 9, false)]
    [TestCase("4.6.13.5", 4, 6, 13, true)]
    [TestCase("5.13.4.0.1", 5, 13, 4, true)]
    public void TryParseSystemVersion_ReadsMajorMinorPatch(string raw, int major, int minor, int patch, bool isPreRelease)
    {
        Assert.IsTrue(PicoQrSupport.TryParseSystemVersion(raw, out Version version, out bool preRelease), raw);
        Assert.AreEqual(new Version(major, minor, patch), version);
        Assert.AreEqual(isPreRelease, preRelease);
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("Unknown")]
    [TestCase("5")]
    [TestCase("5.14")]
    [TestCase(" 5.15.5 ")]
    [TestCase("PUI 5.15.5 release")]
    [TestCase("5.15.5\n")]
    [TestCase("5.15.5-beta")]
    [TestCase("99999999999.1.0")]
    public void TryParseSystemVersion_RejectsWhatIsNotAVersion(string raw)
    {
        Assert.IsFalse(PicoQrSupport.TryParseSystemVersion(raw, out Version version, out _), raw);
        Assert.IsNull(version);
    }

    [TestCase("PICO 4 Ultra Enterprise")]
    [TestCase("PICO 4 Ultra")]
    [TestCase("Pico A9210 A9210 A9210")]
    [TestCase("A9210")]
    public void IsPico4Ultra_MatchesTheUltraByNameOrModelNumber(string product)
    {
        Assert.IsTrue(PicoQrSupport.IsPico4Ultra(product), product);
    }

    [TestCase("PICO 4 Enterprise")]
    [TestCase("Pico A8E50 A8E50 A8E50")]
    [TestCase("PICO 4")]
    [TestCase("PICO Neo3 Pro")]
    [TestCase("PICO 5 Ultra")]
    [TestCase("DPVR P1 Pro 4K Ultra")]
    [TestCase("")]
    [TestCase(null)]
    public void IsPico4Ultra_RejectsOtherHeadsets(string product)
    {
        Assert.IsFalse(PicoQrSupport.IsPico4Ultra(product), product ?? "null");
    }

    [TestCase("5.13.0")]
    [TestCase("5.13.0.0")]
    [TestCase("5.13.2")]
    [TestCase("5.13.4")]
    [TestCase("5.13.4.1")]
    [TestCase("5.14.0")]
    [TestCase("5.15.5")]
    [TestCase("6.0.0")]
    public void IsQrScanSupported_OnTheUltraFrom5_13(string systemVersion)
    {
        Assert.IsTrue(PicoQrSupport.IsQrScanSupported(Pico4UltraEnterprise, systemVersion, out string reason), systemVersion);
        Assert.IsNull(reason);
    }

    [TestCase("5.13.0.5")]
    [TestCase("5.12.6")]
    [TestCase("5.12.0")]
    [TestCase("5.10.1")]
    [TestCase("5.9.9.0")]
    public void IsQrScanSupported_HidesOnTheUltraBelow5_13(string systemVersion)
    {
        Assert.IsFalse(PicoQrSupport.IsQrScanSupported(Pico4UltraEnterprise, systemVersion, out string reason), systemVersion);
        StringAssert.Contains("below 5.13.0", reason);
    }

    [TestCase("5.11.0")]
    [TestCase("5.20.0")]
    public void IsQrScanSupported_HidesOnThePico4Enterprise_AtAnyVersion(string systemVersion)
    {
        Assert.IsFalse(PicoQrSupport.IsQrScanSupported("PICO 4 Enterprise Pico A8E50", systemVersion, out string reason));
        StringAssert.Contains("isn't a PICO 4 Ultra", reason);
    }

    [TestCase(null)]
    [TestCase("Unknown")]
    public void IsQrScanSupported_HidesWhenTheVersionCannotBeRead(string systemVersion)
    {
        Assert.IsFalse(PicoQrSupport.IsQrScanSupported(Pico4UltraEnterprise, systemVersion, out string reason));
        StringAssert.Contains("couldn't be read", reason);
    }

    // The reader logs these after "QR code scanning isn't offered: ", so they all read "the <what> <why> (<seen>)."
    [TestCase("PICO 4 Enterprise Pico A8E50", "5.20.0")]
    [TestCase(Pico4UltraEnterprise, "Unknown")]
    [TestCase(Pico4UltraEnterprise, "5.12.6")]
    public void IsQrScanSupported_ReasonsReadTheSameWay(string product, string systemVersion)
    {
        Assert.IsFalse(PicoQrSupport.IsQrScanSupported(product, systemVersion, out string reason));
        StringAssert.IsMatch(@"^the [^()]+ \(.+\)\.$", reason);
    }
}
