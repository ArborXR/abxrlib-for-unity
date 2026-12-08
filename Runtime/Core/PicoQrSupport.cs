/*
 * Copyright (c) 2026 ArborXR. All rights reserved.
 *
 * Decides whether the World-Space UI sample offers QR sign-in on a PICO headset.
 *
 * The sample's PICO reader takes camera frames from PXR_CameraImage, which PICO supports only on the PICO 4 Ultra
 * (PICO Unity Integration SDK 3.4 docs, "Camera image data (user device)"). Anywhere else the camera never starts: the
 * scan panel flashes, the PIN pad comes back, and a few retries can leave the PIN pad unresponsive. So the "Scan QR
 * Code" button is hidden instead. The PICO 4 Enterprise isn't supported by that API at any version.
 *
 * PICO's docs give system version 5.15.0 as the minimum, but this reader has been in production use on PICO 4 Ultra
 * headsets at 5.13, and a headset on older firmware couldn't start the camera. So the floor is 5.13.0.
 */

using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace AbxrLib.Runtime.Core
{
    internal static class PicoQrSupport
    {
        /// <summary>The lowest PICO 4 Ultra system version the reader is offered on.</summary>
        internal static readonly Version MinimumSystemVersion = new Version(5, 13, 0);

        // The client's dotted-number rule (PicoOsVersion.tryParse): three or more dotted numbers and nothing else.
        private static readonly Regex SystemVersionPattern = new Regex(@"^[0-9]+(\.[0-9]+){2,}\z");

        /// <summary>
        /// True when this headset can scan. <paramref name="product"/> is everything known about the model (PXR_System's
        /// product name plus android.os.Build). <paramref name="systemVersion"/> is android.os.Build.DISPLAY, which holds the
        /// PICO system version. <paramref name="reason"/> says why not, for the log.
        /// </summary>
        internal static bool IsQrScanSupported(string product, string systemVersion, out string reason)
        {
            if (!IsPico4Ultra(product))
            {
                reason = $"the headset isn't a PICO 4 Ultra (it reports '{product}').";
                return false;
            }

            if (!TryParseSystemVersion(systemVersion, out Version version, out bool isPreRelease))
            {
                reason = $"the PICO system version couldn't be read (Build.DISPLAY is '{systemVersion}').";
                return false;
            }

            if (version < MinimumSystemVersion || (isPreRelease && version == MinimumSystemVersion))
            {
                reason = $"the PICO system version is below {MinimumSystemVersion} (it's {systemVersion}).";
                return false;
            }

            reason = null;
            return true;
        }

        /// <summary>
        /// The PICO 4 Ultra and PICO 4 Ultra Enterprise, by name or by their A9210 model number. Not a later PICO Ultra:
        /// PICO documents PXR_CameraImage for the PICO 4 Ultra, and <see cref="MinimumSystemVersion"/> is that headset's
        /// firmware.
        /// </summary>
        internal static bool IsPico4Ultra(string product)
        {
            if (string.IsNullOrEmpty(product)) return false;
            string p = product.ToLowerInvariant();
            return p.Contains("a9210") || p.Contains("pico 4 ultra");
        }

        /// <summary>
        /// Reads a PICO system version with the client's dotted-number rule (PicoOsVersion.tryParse): "5.13.4" or "5.9.9.0",
        /// and nothing else. Any numbers after the third, other than a lone trailing 0, mark a pre-release, which comes just
        /// before its major.minor.patch ("4.6.13.5" is below 4.6.13). <paramref name="version"/> is the major.minor.patch.
        /// The client also falls back to SemVer ("5.15.5-beta"), which PICO isn't known to report. Those aren't read here,
        /// so the button stays hidden.
        /// </summary>
        internal static bool TryParseSystemVersion(string systemVersion, out Version version, out bool isPreRelease)
        {
            version = null;
            isPreRelease = false;
            if (string.IsNullOrEmpty(systemVersion) || !SystemVersionPattern.IsMatch(systemVersion)) return false;

            string[] parts = systemVersion.Split('.');
            var numbers = new int[parts.Length];
            for (int i = 0; i < parts.Length; i++)
                if (!TryParsePart(parts[i], out numbers[i])) return false;

            version = new Version(numbers[0], numbers[1], numbers[2]);
            isPreRelease = parts.Length > 4 || (parts.Length == 4 && numbers[3] != 0);
            return true;
        }

        private static bool TryParsePart(string digits, out int value) =>
            int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }
}
