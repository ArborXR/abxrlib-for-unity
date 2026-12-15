/*
 * Uses the PICO Unity SDK 3.4 PXR_CameraImage API to acquire RGBA frames in Unity.
 * Inherits shared state, permission flow, result handling, and stop logic
 * from QrScannerBase. Only Pico-specific device detection and the PXR camera
 * session live here.
 *
 * PXR_CameraImage only runs on a PICO 4 Ultra, so the scanner is offered only there, from system
 * version 5.13.0 (PicoQrSupport). Elsewhere the "Scan QR Code" button stays hidden.
 */
#if UNITY_ANDROID && !UNITY_EDITOR && PICO_SDK_3_4_OR_NEWER
using System;
using System.Collections;
using Unity.XR.PXR;
using AbxrLib.Runtime.Core.UI;
using AbxrLib.Runtime.UI.Keyboard;
using UnityEngine;

namespace AbxrLib.Runtime.Core.QRScanner
{
    public class QRCodeReaderPico : QrScannerBase
    {
        public static QRCodeReaderPico Instance;

        private const float DecodeIntervalSeconds = 0.5f;
        private const float StartupTimeoutSeconds = 8f;

        private PicoEnterpriseCameraFrameProvider _cameraProvider;
        private Texture2D _latestPreviewTexture;

        // ── IAbxrQrScanner / QrScannerBase overrides ─────────────────────────────────────

        public static bool IsAvailable => Instance != null && Instance.IsOfferedOnThisDevice;

        public override Texture GetCameraTexture() => _latestPreviewTexture;

        protected override void ShutdownCameraBackend()
        {
            _cameraProvider?.StopCamera();
            _latestPreviewTexture = null;
        }

        protected override IEnumerator ScanLoopCoroutine()
        {
            _latestPreviewTexture = null;

            Panel?.Show();
            Panel?.SetStatus("Starting camera...");
            Panel?.SetPreviewUvRect(new Rect(0f, 0f, 1f, 1f));

            _cameraProvider.StartCamera();

            float startupDeadline = Time.unscaledTime + StartupTimeoutSeconds;
            while (IsInitializing)
            {
                if (_cameraProvider.IsCapturing) break;

                if (!_cameraProvider.IsStarting)
                {
                    if (!string.IsNullOrEmpty(_cameraProvider.LastError))
                    {
                        Logcat.Warning("PICO QR camera failed to start: " + _cameraProvider.LastError);
                        StopScanningInternal(true);
                        yield break;
                    }

                    if (Time.unscaledTime > startupDeadline)
                    {
                        Logcat.Warning("PICO QR camera did not start before timeout.");
                        StopScanningInternal(true);
                        yield break;
                    }
                }

                yield return null;
            }

            if (!IsInitializing) yield break;

            IsInitializing = false;
            IsScanning = true;

            Panel?.SetStatus("Look at QR Code");

            float nextDecodeTime = 0f;
            while (IsScanning)
            {
                if (_cameraProvider.TryGetLatestFrame(out CameraFrame frame))
                {
                    _latestPreviewTexture = frame.Texture;
                    Panel?.SetPreviewTexture(frame.Texture);

                    if (Time.unscaledTime >= nextDecodeTime)
                    {
                        nextDecodeTime = Time.unscaledTime + DecodeIntervalSeconds;

                        string scanResult = QrCodeScanCommon.TryDecodeMatchingAbxrQr(
                            BarcodeReader, frame.Pixels, frame.Width, frame.Height);

                        if (!string.IsNullOrEmpty(scanResult))
                        {
                            StopScanningInternal(false);
                            ProcessQrScanResult(scanResult);
                            yield break;
                        }
                    }
                }

                yield return null;
            }
        }

        protected override void EnsureRuntimeObjects()
        {
            base.EnsureRuntimeObjects(); // panel + barcode reader

            if (_cameraProvider == null)
            {
                _cameraProvider = GetComponent<PicoEnterpriseCameraFrameProvider>();
                if (_cameraProvider == null) _cameraProvider = gameObject.AddComponent<PicoEnterpriseCameraFrameProvider>();
            }
        }

        // ── Unity lifecycle ───────────────────────────────────────────────────────────

        private void Awake() => StartCoroutine(InitWhenPxrReady());

        private void OnDestroy()
        {
            if (Instance == this) Instance = null;
            AbxrUi.UnregisterQrScanner(this);
            StopScanningInternal(false);
        }

        // ── PICO device detection ─────────────────────────────────────────────────────

        private IEnumerator InitWhenPxrReady()
        {
            const int maxAttempts = 120;
            string pxrName = null;

            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                try { pxrName = PXR_System.GetProductName(); }
                catch (Exception ex)
                {
                    if (attempt == 0)
                        Logcat.Warning("PICO QR: PXR_System.GetProductName() failed (attempt 0): " + ex.Message);
                    pxrName = null;
                }

                if (!string.IsNullOrEmpty(pxrName)) break;
                yield return null;
            }

            // Both sources, not either: PXR's name can be "PICO 4 Ultra" while Build.MODEL is only the A9210 model number.
            string productName = (pxrName + " " + TryGetAndroidBuildCompositeString()).Trim();
            if (string.IsNullOrEmpty(productName))
            {
                string sys = (SystemInfo.deviceModel + " " + SystemInfo.deviceName).Trim();
                if (!string.IsNullOrEmpty(sys)) productName = sys;
            }

            string systemVersion = TryGetAndroidBuildDisplay();
            if (!PicoQrSupport.IsQrScanSupported(productName, systemVersion, out string reason))
            {
                Logcat.Info("QR code scanning isn't offered: " + reason);
                yield break;
            }

            Logcat.Info($"PICO QR scanning is offered on '{productName}', system version '{systemVersion}'.");

            if (Instance != null)
            {
                Logcat.Warning("QRCodeReaderPico Instance already exists. Destroying duplicate.");
                Destroy(gameObject);
                yield break;
            }

            Instance = this;
            IsOfferedOnThisDevice = true;
            EnsureRuntimeObjects();
            KeyboardManager.RefreshQrButtonAvailability();
        }

        /// <summary>android.os.Build.DISPLAY, which holds the PICO system version (e.g. "5.15.5").</summary>
        private static string TryGetAndroidBuildDisplay()
        {
            try
            {
                using var build = new AndroidJavaClass("android.os.Build");
                return build.GetStatic<string>("DISPLAY");
            }
            catch (Exception ex)
            {
                Logcat.Warning("PICO QR: android.os.Build.DISPLAY lookup failed: " + ex.Message);
                return null;
            }
        }

        private static string TryGetAndroidBuildCompositeString()
        {
            try
            {
                using var build = new AndroidJavaClass("android.os.Build");
                string manufacturer = build.GetStatic<string>("MANUFACTURER") ?? "";
                string model        = build.GetStatic<string>("MODEL")        ?? "";
                string device       = build.GetStatic<string>("DEVICE")       ?? "";
                string product      = build.GetStatic<string>("PRODUCT")      ?? "";
                string combined     = (manufacturer + " " + model + " " + device + " " + product).Trim();
                return string.IsNullOrEmpty(combined) ? null : combined;
            }
            catch (Exception ex)
            {
                Logcat.Warning("PICO QR: android.os.Build lookup failed: " + ex.Message);
                return null;
            }
        }
    }
}
#endif
