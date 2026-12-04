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

        // The first dotted number that isn't part of a longer one: "5.15.5", "5.9.9.0".
        private static readonly Regex SystemVersionPattern = new Regex(@"(?<![\d.])(\d+)\.(\d+)(?:\.(\d+))?");

        /// <summary>
        /// True when this headset can scan. <paramref name="product"/> is everything known about the model (PXR_System's
        /// product name plus android.os.Build). <paramref name="systemVersion"/> is android.os.Build.DISPLAY, which holds the
        /// PICO system version. <paramref name="reason"/> says why not, for the log.
        /// </summary>
        internal static bool IsQrScanSupported(string product, string systemVersion, out string reason)
        {
            if (!IsPico4Ultra(product))
            {
                reason = $"PICO's camera API needs a PICO 4 Ultra (this headset reports '{product}').";
                return false;
            }

            if (!TryParseSystemVersion(systemVersion, out Version version))
            {
                reason = $"the PICO system version couldn't be read from '{systemVersion}'.";
                return false;
            }

            if (version < MinimumSystemVersion)
            {
                reason = $"QR scanning needs PICO system version {MinimumSystemVersion} or later (this headset has {version}).";
                return false;
            }

            reason = null;
            return true;
        }

        /// <summary>PICO 4 Ultra and PICO 4 Ultra Enterprise, by name or by their A9210 model number.</summary>
        internal static bool IsPico4Ultra(string product)
        {
            if (string.IsNullOrEmpty(product)) return false;
            string p = product.ToLowerInvariant();
            return p.Contains("a9210") || (p.Contains("pico") && p.Contains("ultra"));
        }

        /// <summary>Reads major.minor[.patch] from a PICO system version such as "5.15.5" or "5.9.9.0".</summary>
        internal static bool TryParseSystemVersion(string systemVersion, out Version version)
        {
            version = null;
            if (string.IsNullOrEmpty(systemVersion)) return false;

            Match match = SystemVersionPattern.Match(systemVersion);
            if (!match.Success) return false;

            if (!TryParsePart(match.Groups[1].Value, out int major) || !TryParsePart(match.Groups[2].Value, out int minor)) return false;
            int patch = 0;
            if (match.Groups[3].Success && !TryParsePart(match.Groups[3].Value, out patch)) return false;

            version = new Version(major, minor, patch);
            return true;
        }

        private static bool TryParsePart(string digits, out int value) =>
            int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }
}
