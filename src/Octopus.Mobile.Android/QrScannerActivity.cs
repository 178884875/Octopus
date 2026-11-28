using Android;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Hardware.Camera2;
using Android.Hardware.Camera2.Params;
using Android.Media;
using Android.OS;
using Android.Runtime;
using Android.Util;
using Android.Views;
using Java.Util.Concurrent;
using Xamarin.Google.MLKit.Vision.BarCode;
using Xamarin.Google.MLKit.Vision.Barcode.Common;
using Xamarin.Google.MLKit.Vision.Common;
using GmsTask = Android.Gms.Tasks.Task;
using IOnCompleteListener = Android.Gms.Tasks.IOnCompleteListener;
using IOnSuccessListener = Android.Gms.Tasks.IOnSuccessListener;

namespace Octopus.Mobile.Android;

/// <summary>
/// Launches <see cref="QrScannerActivity"/> and resolves with the decoded QR code text, or null when cancelled.
/// Uses Android Camera2 + bundled on-device Google ML Kit (<c>libbarhopper_v3</c>, offline, zero GMS dependency).
/// </summary>
internal static class AndroidQrScanner
{
    private static readonly object Gate = new();
    private static TaskCompletionSource<string?>? s_pending;
    private static int s_active;

    /// <summary>
    /// True while <see cref="QrScannerActivity"/> is launching or visible on top of <see cref="MainActivity"/>,
    /// used to suppress false background/foreground reconnect storms in <see cref="MainActivity.OnStop"/>.
    /// </summary>
    internal static bool IsActive => Volatile.Read(ref s_active) != 0;

    public static Task<string?> ScanAsync(Context fallbackContext)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<string?>? previous;
        lock (Gate)
        {
            previous = s_pending;
            s_pending = tcs;
        }
        previous?.TrySetResult(null);

        var host = MainActivity.Current is { } weak && weak.TryGetTarget(out var activity) && !activity.IsFinishing && !activity.IsDestroyed
            ? activity
            : fallbackContext;

        var intent = new Intent(host, typeof(QrScannerActivity));
        if (host is not Activity) intent.AddFlags(ActivityFlags.NewTask);
        Volatile.Write(ref s_active, 1);
        try
        {
            host.StartActivity(intent);
        }
        catch
        {
            Volatile.Write(ref s_active, 0);
            Complete(null);
        }
        return tcs.Task;
    }

    internal static void MarkClosed() => Volatile.Write(ref s_active, 0);

    internal static void Complete(string? value)
    {
        TaskCompletionSource<string?>? pending;
        lock (Gate)
        {
            pending = s_pending;
            s_pending = null;
        }
        pending?.TrySetResult(value);
    }
}

/// <summary>
/// Full-screen native Android Camera2 QR scanner engineered for iOS-class smoothness:
/// <list type="bullet">
/// <item><description>Preview repeating request targets ONLY <see cref="SurfaceView"/> (zero-copy HWC overlay, zero YUV backpressure).</description></item>
/// <item><description>Closed-loop single-frame <c>session.Capture</c> grabs an aspect-matched YUV frame on demand (~6–8 fps) without dropping preview frames.</description></item>
/// <item><description>Zero-copy native C++ decoding via bundled ML Kit (<c>InputImage.FromMediaImage</c> → <c>libbarhopper_v3</c>), eliminating managed pixel copies and Bridge GC pauses.</description></item>
/// <item><description>All Camera2 discovery, session configuration, tap-to-focus, torch, and teardown run off the UI thread.</description></item>
/// </list>
/// </summary>
[Activity(
    Label = "Scan QR Code",
    Theme = "@android:style/Theme.Black.NoTitleBar.Fullscreen",
    ScreenOrientation = ScreenOrientation.Portrait,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize)]
public sealed class QrScannerActivity : Activity, ISurfaceHolderCallback, ImageReader.IOnImageAvailableListener
{
    private const int RequestCameraCode = 47601;
    private const long AnalysisIntervalMs = 130;
    private const long AnalysisWatchdogMs = 1200;

    private sealed record CameraProfile(
        string CameraId,
        bool HasFlash,
        bool SupportsContinuousAf,
        bool SupportsAutoAf,
        int MaxAfRegions,
        int SensorOrientation,
        int SensorWidth,
        int SensorHeight,
        int PreviewWidth,
        int PreviewHeight,
        int AnalysisWidth,
        int AnalysisHeight,
        int FpsMin,
        int FpsMax);

    // Static caches: reuse camera hardware profile and native ML Kit QR scanner across invocations for instant reopen.
    private static CameraProfile? s_cachedProfile;
    private static readonly object ScannerLock = new();
    private static IBarcodeScanner? s_barcodeScanner;

    // Serializes asynchronous camera teardown with any immediate subsequent open so we never hit CAMERA_IN_USE.
    private static readonly SemaphoreSlim CameraHardwareGate = new(1, 1);

    private readonly object _cameraLock = new();
    private FrameLayout? _root;
    private SurfaceView? _surfaceView;
    private ViewfinderOverlayView? _overlay;
    private Button? _torchButton;
    private HandlerThread? _cameraThread;
    private Handler? _cameraHandler;
    private HandlerExecutor? _cameraExecutor;
    private CameraDevice? _cameraDevice;
    private CameraCaptureSession? _captureSession;
    private CaptureRequest.Builder? _previewBuilder;
    private CaptureRequest.Builder? _analysisBuilder;
    private ImageReader? _imageReader;
    private DeviceStateCallback? _deviceCallback;
    private SessionStateCallback? _sessionCallback;
    private CameraProfile? _activeProfile;
    private bool _surfaceReady;
    private bool _cameraOpening;
    private bool _permissionRequested;
    private int _previewWidth = 1280;
    private int _previewHeight = 720;
    private bool _hasFlash;
    private bool _torchOn;
    private int _analyzing;
    private int _analysisTicket;
    private long _analysisStartedMs;
    private int _finished;
    private int _openGeneration;

    private static bool IsChinese =>
        Java.Util.Locale.Default?.Language?.StartsWith("zh", StringComparison.OrdinalIgnoreCase) == true;

    private static IBarcodeScanner GetOrCreateBarcodeScanner()
    {
        var existing = Volatile.Read(ref s_barcodeScanner);
        if (existing is not null) return existing;

        lock (ScannerLock)
        {
            if (s_barcodeScanner is null)
            {
                using var builder = new BarcodeScannerOptions.Builder();
                builder.SetBarcodeFormats(Barcode.FormatQrCode);
                using var options = builder.Build();
                s_barcodeScanner = BarcodeScanning.GetClient(options);
            }
            return s_barcodeScanner;
        }
    }

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        var root = new FrameLayout(this)
        {
            LayoutParameters = new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent),
        };
        root.SetBackgroundColor(Color.Black);
        _root = root;

        var surfaceView = new SurfaceView(this)
        {
            LayoutParameters = new FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent,
                ViewGroup.LayoutParams.MatchParent,
                GravityFlags.Center),
        };
        surfaceView.Holder?.AddCallback(this);
        surfaceView.Touch += OnSurfaceTouch;
        root.AddView(surfaceView);
        _surfaceView = surfaceView;

        var overlay = new ViewfinderOverlayView(this, IsChinese
            ? "将电脑上的配对二维码放入框内"
            : "Align the computer's pairing QR code inside the frame")
        {
            LayoutParameters = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent),
        };
        root.AddView(overlay);
        _overlay = overlay;

        var density = Resources?.DisplayMetrics?.Density ?? 2f;
        int Dp(int v) => (int)(v * density + 0.5f);

        var close = CreateTopButton(IsChinese ? "取消" : "Cancel", Dp);
        var closeParams = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(40), GravityFlags.Top | GravityFlags.Start)
        {
            LeftMargin = Dp(16),
            TopMargin = Dp(44),
        };
        close.Click += (_, _) => FinishWithResult(null);
        root.AddView(close, closeParams);

        var torch = CreateTopButton(IsChinese ? "手电筒" : "Torch", Dp);
        var torchParams = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(40), GravityFlags.Top | GravityFlags.End)
        {
            RightMargin = Dp(16),
            TopMargin = Dp(44),
        };
        torch.Visibility = ViewStates.Gone;
        torch.Click += (_, _) => ToggleTorch();
        root.AddView(torch, torchParams);
        _torchButton = torch;

        root.LayoutChange += (_, _) => UpdateSurfaceAspectLayout();

        SetContentView(root);
    }

    private Button CreateTopButton(string text, Func<int, int> dp)
    {
        var button = new Button(this)
        {
            Text = text,
            TextSize = 14,
        };
        button.SetAllCaps(false);
        button.SetTextColor(Color.White);
        button.SetPadding(dp(16), 0, dp(16), 0);
        var bg = new global::Android.Graphics.Drawables.GradientDrawable();
        bg.SetColor(Color.Argb(140, 0, 0, 0));
        bg.SetCornerRadius(dp(20));
        button.Background = bg;
        return button;
    }

    protected override void OnResume()
    {
        base.OnResume();
        if (Volatile.Read(ref _finished) != 0) return;
        StartCameraThread();
        if (_surfaceReady)
        {
            EnsurePermissionAndOpenCamera();
        }
    }

    protected override void OnPause()
    {
        Interlocked.Increment(ref _openGeneration);
        Volatile.Write(ref _analyzing, 0);
        CloseCameraAndStopThreadAsync();
        base.OnPause();
    }

    protected override void OnStop()
    {
        base.OnStop();
        // If the user switched away from the app while the scanner was open (rather than finishing back to MainActivity),
        // propagate the true background event to MobileHost.
        if (!IsFinishing)
        {
            MobileHost.NotifyBackgrounded();
        }
    }

    protected override void OnDestroy()
    {
        if (Interlocked.Exchange(ref _finished, 1) == 0)
        {
            AndroidQrScanner.Complete(null);
        }
        AndroidQrScanner.MarkClosed();
        base.OnDestroy();
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode != RequestCameraCode) return;
        _permissionRequested = false;
        if (grantResults.Length > 0 && grantResults[0] == Permission.Granted)
        {
            StartCameraThread();
            if (_surfaceReady)
            {
                ScheduleOpenCamera();
            }
        }
        else
        {
            Toast.MakeText(
                this,
                IsChinese ? "需要相机权限才能扫描二维码" : "Camera permission is required to scan QR codes",
                ToastLength.Short)?.Show();
            FinishWithResult(null);
        }
    }

    public void SurfaceCreated(ISurfaceHolder holder)
    {
        _surfaceReady = true;
        UpdateSurfaceAspectLayout();
        EnsurePermissionAndOpenCamera();
    }

    public void SurfaceChanged(ISurfaceHolder holder, Format format, int width, int height)
    {
        _surfaceReady = true;
    }

    public void SurfaceDestroyed(ISurfaceHolder holder)
    {
        _surfaceReady = false;
        Interlocked.Increment(ref _openGeneration);
        Volatile.Write(ref _analyzing, 0);
        CloseCameraAsync();
    }

    private void EnsurePermissionAndOpenCamera()
    {
        if (Volatile.Read(ref _finished) != 0 || IsFinishing || IsDestroyed) return;
        if (CheckSelfPermission(Manifest.Permission.Camera) == Permission.Granted)
        {
            StartCameraThread();
            ScheduleOpenCamera();
        }
        else if (!_permissionRequested)
        {
            _permissionRequested = true;
            RequestPermissions([Manifest.Permission.Camera], RequestCameraCode);
        }
    }

    private void StartCameraThread()
    {
        lock (_cameraLock)
        {
            if (_cameraThread is { IsAlive: true } && _cameraHandler is not null) return;
            _cameraThread = new HandlerThread("octopus-qr-camera");
            _cameraThread.Start();
            if (_cameraThread.Looper is { } looper)
            {
                _cameraHandler = new Handler(looper);
                _cameraExecutor = new HandlerExecutor(_cameraHandler);
            }
        }
    }

    private void ScheduleOpenCamera()
    {
        Handler? cameraHandler;
        int generation;
        lock (_cameraLock)
        {
            if (_cameraDevice is not null || _cameraOpening || Volatile.Read(ref _finished) != 0 || IsFinishing || IsDestroyed) return;
            cameraHandler = _cameraHandler;
            if (cameraHandler is null) return;
            _cameraOpening = true;
            generation = Volatile.Read(ref _openGeneration);
        }

        if (!cameraHandler.Post(() => OpenCameraOnBackground(generation, cameraHandler)))
        {
            lock (_cameraLock) _cameraOpening = false;
        }
    }

    private void OpenCameraOnBackground(int generation, Handler cameraHandler)
    {
        var gateHeld = false;
        try
        {
            // Warm up the native ML Kit scanner in parallel with camera hardware teardown wait.
            _ = Task.Run(() =>
            {
                try { _ = GetOrCreateBarcodeScanner(); } catch { }
            });

            CameraHardwareGate.Wait();
            gateHeld = true;

            if (generation != Volatile.Read(ref _openGeneration) || Volatile.Read(ref _finished) != 0 || IsFinishing || IsDestroyed)
            {
                lock (_cameraLock) _cameraOpening = false;
                return;
            }
            if (GetSystemService(CameraService) is not CameraManager manager)
            {
                lock (_cameraLock) _cameraOpening = false;
                FinishWithResult(null);
                return;
            }

            var profile = s_cachedProfile ?? DiscoverCameraProfile(manager);
            if (profile is null)
            {
                lock (_cameraLock) _cameraOpening = false;
                FinishWithResult(null);
                return;
            }
            s_cachedProfile = profile;
            _activeProfile = profile;

            _hasFlash = profile.HasFlash;
            _previewWidth = profile.PreviewWidth;
            _previewHeight = profile.PreviewHeight;

            // Apply SetFixedSize on the UI thread BEFORE OpenCamera / CreateCaptureSession to avoid mid-session surface reconfiguration.
            using (var surfaceConfigured = new ManualResetEventSlim(false))
            {
                RunOnUiThread(() =>
                {
                    try
                    {
                        if (!IsFinishing && !IsDestroyed)
                        {
                            _torchButton?.Visibility = _hasFlash ? ViewStates.Visible : ViewStates.Gone;
                            _surfaceView?.Holder?.SetFixedSize(_previewWidth, _previewHeight);
                            UpdateSurfaceAspectLayout();
                        }
                    }
                    finally
                    {
                        surfaceConfigured.Set();
                    }
                });
                surfaceConfigured.Wait(TimeSpan.FromMilliseconds(150));
            }

            DeviceStateCallback callback;
            lock (_cameraLock)
            {
                if (generation != Volatile.Read(ref _openGeneration) || Volatile.Read(ref _finished) != 0 || _cameraHandler is null)
                {
                    _cameraOpening = false;
                    return;
                }
                try { _imageReader?.Close(); } catch { }
                try { _imageReader?.Dispose(); } catch { }
                // maxImages=3 gives comfortable headroom even though at most 1 single-shot frame is in flight at a time.
                _imageReader = ImageReader.NewInstance(profile.AnalysisWidth, profile.AnalysisHeight, ImageFormatType.Yuv420888, maxImages: 3);
                _imageReader.SetOnImageAvailableListener(this, cameraHandler);
                callback = _deviceCallback = new DeviceStateCallback(this, generation);
            }

            manager.OpenCamera(profile.CameraId, callback, cameraHandler);
        }
        catch
        {
            s_cachedProfile = null;
            lock (_cameraLock) _cameraOpening = false;
            FinishWithResult(null);
        }
        finally
        {
            if (gateHeld) CameraHardwareGate.Release();
        }
    }

    private static CameraProfile? DiscoverCameraProfile(CameraManager manager)
    {
        string? selectedId = null;
        CameraCharacteristics? selectedChars = null;
        foreach (var id in manager.GetCameraIdList())
        {
            var chars = manager.GetCameraCharacteristics(id);
            var facing = (Java.Lang.Integer?)chars.Get(CameraCharacteristics.LensFacing);
            if (facing?.IntValue() == (int)LensFacing.Back)
            {
                selectedId = id;
                selectedChars = chars;
                break;
            }
            if (selectedId is null)
            {
                selectedId = id;
                selectedChars = chars;
            }
        }

        if (selectedId is null || selectedChars is null) return null;

        var hasFlash = ((Java.Lang.Boolean?)selectedChars.Get(CameraCharacteristics.FlashInfoAvailable))?.BooleanValue() == true;
        var supportsContinuousAf = SupportsAfMode(selectedChars, (int)ControlAFMode.ContinuousPicture);
        var supportsAutoAf = SupportsAfMode(selectedChars, (int)ControlAFMode.Auto);
        var maxAfRegions = ((Java.Lang.Integer?)selectedChars.Get(CameraCharacteristics.ControlMaxRegionsAf))?.IntValue() ?? 0;
        var sensorOrientation = ((Java.Lang.Integer?)selectedChars.Get(CameraCharacteristics.SensorOrientation))?.IntValue() ?? 90;

        var sensorW = 0;
        var sensorH = 0;
        if (selectedChars.Get(CameraCharacteristics.SensorInfoActiveArraySize) is Rect activeRect)
        {
            sensorW = activeRect.Width();
            sensorH = activeRect.Height();
        }

        var (fpsMin, fpsMax) = ChooseTargetFpsRange(selectedChars);

        var previewSize = new Size(1280, 720);
        var analysisSize = new Size(640, 360);

        if (selectedChars.Get(CameraCharacteristics.ScalerStreamConfigurationMap) is StreamConfigurationMap map)
        {
            var yuvSizes = map.GetOutputSizes((int)ImageFormatType.Yuv420888);
            Size[]? surfaceSizes = null;
            try
            {
                var surfaceHolderClass = Java.Lang.Class.FromType(typeof(ISurfaceHolder));
                if (surfaceHolderClass is not null)
                {
                    surfaceSizes = map.GetOutputSizes(surfaceHolderClass);
                }
            }
            catch { }

            if (surfaceSizes is { Length: > 0 })
            {
                previewSize = ChooseTargetSize(surfaceSizes, targetW: 1280, targetH: 720, minW: 640, minH: 480, maxW: 1920, maxH: 1080);
            }
            else if (yuvSizes is { Length: > 0 })
            {
                previewSize = ChooseTargetSize(yuvSizes, targetW: 1280, targetH: 720, minW: 640, minH: 480, maxW: 1920, maxH: 1080);
            }

            if (yuvSizes is { Length: > 0 })
            {
                // Keep the YUV analysis stream on the SAME aspect ratio as the preview stream so OEM ISP pipelines
                // can reuse a single crop/scaler path instead of dropping to a slow 10-15fps dual-aspect fallback.
                var previewAspect = (double)previewSize.Width / Math.Max(1, previewSize.Height);
                var targetAnalysisW = 720;
                var targetAnalysisH = (int)Math.Round(targetAnalysisW / previewAspect);
                analysisSize = ChooseAspectMatchedSize(
                    yuvSizes,
                    previewAspect,
                    targetW: targetAnalysisW,
                    targetH: targetAnalysisH,
                    minW: 480,
                    minH: 320,
                    maxW: 1280,
                    maxH: 960);
            }
            else
            {
                analysisSize = previewSize;
            }
        }

        return new CameraProfile(
            selectedId,
            hasFlash,
            supportsContinuousAf,
            supportsAutoAf,
            maxAfRegions,
            sensorOrientation,
            sensorW,
            sensorH,
            previewSize.Width,
            previewSize.Height,
            analysisSize.Width,
            analysisSize.Height,
            fpsMin,
            fpsMax);
    }

    private static (int Min, int Max) ChooseTargetFpsRange(CameraCharacteristics chars)
    {
        try
        {
            if (chars.Get(CameraCharacteristics.ControlAeAvailableTargetFpsRanges)?.ToArray<global::Android.Util.Range>() is not { Length: > 0 } ranges)
            {
                return (0, 0);
            }
            var bestMin = 0;
            var bestMax = 0;
            var bestScore = int.MinValue;
            foreach (var r in ranges)
            {
                var lo = ((Java.Lang.Integer?)r.Lower)?.IntValue() ?? 0;
                var hi = ((Java.Lang.Integer?)r.Upper)?.IntValue() ?? 0;
                if (hi <= 0 || hi > 30) continue; // Keep <= 30fps for clean indoor exposure without motion blur.

                // Prefer dynamic ranges with upper bound 30fps (e.g. [15, 30] or [12, 30]) over hard-locked [30, 30]
                // so indoor low-light scenes stay bright and crisp without AF hunting or HAL frame drops.
                var dynamicBonus = lo < hi ? 20 : 0;
                var lowBoundPenalty = Math.Abs(lo - 15);
                var score = hi * 100 + dynamicBonus - lowBoundPenalty;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestMin = lo;
                    bestMax = hi;
                }
            }
            return (bestMin, bestMax);
        }
        catch
        {
            return (0, 0);
        }
    }

    private static bool SupportsAfMode(CameraCharacteristics chars, int desiredMode)
    {
        try
        {
            if (chars.Get(CameraCharacteristics.ControlAfAvailableModes)?.ToArray<int>() is { } modes)
            {
                return Array.IndexOf(modes, desiredMode) >= 0;
            }
        }
        catch { }
        return false;
    }

    private static Size ChooseAspectMatchedSize(
        Size[] candidates,
        double targetAspect,
        int targetW,
        int targetH,
        int minW,
        int minH,
        int maxW,
        int maxH)
    {
        Size? bestSameAspect = null;
        var bestSameAspectScore = double.MaxValue;
        foreach (var size in candidates)
        {
            if (size.Width < minW || size.Height < minH || size.Width > maxW || size.Height > maxH) continue;
            var aspect = (double)size.Width / Math.Max(1, size.Height);
            var aspectDiff = Math.Abs(aspect - targetAspect);
            if (aspectDiff > 0.06) continue;
            var score = Math.Abs(size.Width - targetW) + Math.Abs(size.Height - targetH) + aspectDiff * 1000.0;
            if (score < bestSameAspectScore)
            {
                bestSameAspectScore = score;
                bestSameAspect = size;
            }
        }
        if (bestSameAspect is not null) return bestSameAspect;

        return ChooseTargetSize(candidates, targetW, targetH, minW, minH, maxW, maxH);
    }

    private static Size ChooseTargetSize(Size[] candidates, int targetW, int targetH, int minW, int minH, int maxW, int maxH)
    {
        Size? best = null;
        var bestScore = int.MaxValue;
        foreach (var size in candidates)
        {
            if (size.Width < minW || size.Height < minH || size.Width > maxW || size.Height > maxH) continue;
            var score = Math.Abs(size.Width - targetW) + Math.Abs(size.Height - targetH);
            if (score < bestScore)
            {
                bestScore = score;
                best = size;
            }
        }
        if (best is not null) return best;

        Size? smallestUsable = null;
        foreach (var size in candidates)
        {
            if (size.Width < 320 || size.Height < 240) continue;
            if (smallestUsable is null || (long)size.Width * size.Height < (long)smallestUsable.Width * smallestUsable.Height)
            {
                smallestUsable = size;
            }
        }
        return smallestUsable ?? candidates[0];
    }

    /// <summary>
    /// Sizes the centered <see cref="SurfaceView"/> to center-crop fill the portrait display without stretching.
    /// </summary>
    private void UpdateSurfaceAspectLayout()
    {
        if (_root is null || _surfaceView is null) return;
        var containerW = _root.Width;
        var containerH = _root.Height;
        if (containerW <= 0 || containerH <= 0 || _previewWidth <= 0 || _previewHeight <= 0) return;

        var sensorOrientation = _activeProfile?.SensorOrientation ?? 90;
        var swapsAxes = sensorOrientation % 180 != 0;
        var bufferW = (float)(swapsAxes ? _previewHeight : _previewWidth);
        var bufferH = (float)(swapsAxes ? _previewWidth : _previewHeight);
        var scale = Math.Max(containerW / bufferW, containerH / bufferH);
        var targetW = (int)Math.Ceiling(bufferW * scale);
        var targetH = (int)Math.Ceiling(bufferH * scale);

        if (_surfaceView.LayoutParameters is FrameLayout.LayoutParams lp
            && (lp.Width != targetW || lp.Height != targetH))
        {
            lp.Width = targetW;
            lp.Height = targetH;
            lp.Gravity = GravityFlags.Center;
            _surfaceView.LayoutParameters = lp;
        }
    }

    private void ApplyCommonCaptureControls(CaptureRequest.Builder builder, CameraProfile? profile)
    {
        if (CaptureRequest.ControlMode is not null)
        {
            builder.Set(CaptureRequest.ControlMode, (int)ControlMode.Auto);
        }
        if (profile?.SupportsContinuousAf == true && CaptureRequest.ControlAfMode is not null)
        {
            builder.Set(CaptureRequest.ControlAfMode, (int)ControlAFMode.ContinuousPicture);
        }
        if (CaptureRequest.ControlAeMode is not null)
        {
            builder.Set(CaptureRequest.ControlAeMode, (int)ControlAEMode.On);
        }
        if (profile is { FpsMin: > 0, FpsMax: > 0 } && CaptureRequest.ControlAeTargetFpsRange is not null)
        {
            builder.Set(CaptureRequest.ControlAeTargetFpsRange, new global::Android.Util.Range(profile.FpsMin, profile.FpsMax));
        }
        if (_hasFlash && CaptureRequest.FlashMode is not null)
        {
            builder.Set(CaptureRequest.FlashMode, (int)(_torchOn ? FlashMode.Torch : FlashMode.Off));
        }
    }

    private void CreatePreviewSession(int generation)
    {
        CameraDevice? camera;
        ImageReader? reader;
        Handler? cameraHandler;
        HandlerExecutor? cameraExecutor;
        CameraProfile? profile;
        lock (_cameraLock)
        {
            camera = _cameraDevice;
            reader = _imageReader;
            cameraHandler = _cameraHandler;
            cameraExecutor = _cameraExecutor;
            profile = _activeProfile;
        }
        if (generation != Volatile.Read(ref _openGeneration) || camera is null || reader is null || Volatile.Read(ref _finished) != 0 || IsFinishing || IsDestroyed) return;
        var previewSurface = _surfaceView?.Holder?.Surface;
        if (previewSurface is not { IsValid: true } || reader.Surface is not { IsValid: true } readerSurface) return;

        try
        {
            // Repeating preview targets ONLY SurfaceView: zero per-frame YUV copies, zero JNI callbacks, zero backpressure.
            var previewBuilder = camera.CreateCaptureRequest(CameraTemplate.Preview);
            previewBuilder.AddTarget(previewSurface);
            ApplyCommonCaptureControls(previewBuilder, profile);

            // On-demand single-shot analysis targets previewSurface + readerSurface so grabbing a frame never drops a preview frame.
            var analysisBuilder = camera.CreateCaptureRequest(CameraTemplate.Preview);
            analysisBuilder.AddTarget(previewSurface);
            analysisBuilder.AddTarget(readerSurface);
            ApplyCommonCaptureControls(analysisBuilder, profile);

            var sessionCallback = new SessionStateCallback(this, generation);
            lock (_cameraLock)
            {
                if (generation != Volatile.Read(ref _openGeneration) || _cameraDevice != camera || Volatile.Read(ref _finished) != 0)
                {
                    return;
                }
                _previewBuilder = previewBuilder;
                _analysisBuilder = analysisBuilder;
                _sessionCallback = sessionCallback;
            }

            if (OperatingSystem.IsAndroidVersionAtLeast(28) && cameraExecutor is not null)
            {
                var outputs = new List<OutputConfiguration>
                {
                    new(previewSurface),
                    new(readerSurface),
                };
                using var config = new SessionConfiguration((int)SessionType.Regular, outputs, cameraExecutor, sessionCallback);
                camera.CreateCaptureSession(config);
            }
            else
            {
#pragma warning disable CA1422 // Fallback for Android 7–8 (API 24–27); API 28+ uses SessionConfiguration above.
                camera.CreateCaptureSession([previewSurface, readerSurface], sessionCallback, cameraHandler);
#pragma warning restore CA1422
            }
        }
        catch
        {
            FinishWithResult(null);
        }
    }

    private void ScheduleNextAnalysisCapture(int generation, long delayMs)
    {
        Handler? handler;
        lock (_cameraLock)
        {
            handler = _cameraHandler;
        }
        if (handler is null || generation != Volatile.Read(ref _openGeneration) || Volatile.Read(ref _finished) != 0) return;

        var ticket = Interlocked.Increment(ref _analysisTicket);
        if (delayMs <= 0)
        {
            handler.Post(() => RequestAnalysisFrameOnCameraThread(generation, ticket));
        }
        else
        {
            handler.PostDelayed(() => RequestAnalysisFrameOnCameraThread(generation, ticket), delayMs);
        }
    }

    private void RequestAnalysisFrameOnCameraThread(int generation, int ticket)
    {
        if (ticket != Volatile.Read(ref _analysisTicket)
            || generation != Volatile.Read(ref _openGeneration)
            || Volatile.Read(ref _finished) != 0)
        {
            return;
        }

        CameraCaptureSession? session;
        CaptureRequest.Builder? analysisBuilder;
        Handler? handler;
        lock (_cameraLock)
        {
            session = _captureSession;
            analysisBuilder = _analysisBuilder;
            handler = _cameraHandler;
        }
        if (session is null || analysisBuilder is null || handler is null) return;

        // Closed-loop gating: never queue a second YUV frame while one is still in flight or being decoded by ML Kit.
        if (Interlocked.CompareExchange(ref _analyzing, 1, 0) != 0)
        {
            var elapsed = SystemClock.ElapsedRealtime() - Volatile.Read(ref _analysisStartedMs);
            if (elapsed < AnalysisWatchdogMs)
            {
                ScheduleNextAnalysisCapture(generation, AnalysisIntervalMs);
                return;
            }
            // Watchdog recovery: if HAL dropped a single-shot capture during focus/session churn, resume probing.
        }

        Volatile.Write(ref _analysisStartedMs, SystemClock.ElapsedRealtime());
        try
        {
            using var request = analysisBuilder.Build();
            session.Capture(request, null, handler);
            // Schedule watchdog check in case the camera HAL drops the single-shot frame without invoking OnImageAvailable.
            ScheduleNextAnalysisCapture(generation, AnalysisWatchdogMs);
        }
        catch
        {
            Volatile.Write(ref _analyzing, 0);
            ScheduleNextAnalysisCapture(generation, AnalysisIntervalMs * 2);
        }
    }

    private void OnSurfaceTouch(object? sender, View.TouchEventArgs e)
    {
        if (e.Event is null || e.Event.ActionMasked != MotionEventActions.Down)
        {
            e.Handled = false;
            return;
        }
        e.Handled = true;
        var tapX = e.Event.RawX;
        var tapY = e.Event.RawY;
        _overlay?.ShowFocusRing(tapX, tapY);
        TriggerTapFocus(e.Event.GetX(), e.Event.GetY());
    }

    private void TriggerTapFocus(float viewX, float viewY)
    {
        CameraCaptureSession? session;
        CaptureRequest.Builder? builder;
        CaptureRequest.Builder? analysisBuilder;
        Handler? handler;
        CameraProfile? profile;
        lock (_cameraLock)
        {
            session = _captureSession;
            builder = _previewBuilder;
            analysisBuilder = _analysisBuilder;
            handler = _cameraHandler;
            profile = _activeProfile;
        }
        if (session is null || builder is null || handler is null || profile is null || _surfaceView is null) return;
        if (profile.MaxAfRegions <= 0 || profile.SensorWidth <= 0 || profile.SensorHeight <= 0) return;

        var svW = Math.Max(1, _surfaceView.Width);
        var svH = Math.Max(1, _surfaceView.Height);
        var nx = Math.Clamp(viewY / svH, 0f, 1f);
        var ny = Math.Clamp(1f - viewX / svW, 0f, 1f);
        var cx = (int)(nx * profile.SensorWidth);
        var cy = (int)(ny * profile.SensorHeight);
        var half = Math.Max(64, Math.Min(profile.SensorWidth, profile.SensorHeight) / 10);
        var rect = new Rect(
            Math.Max(0, cx - half),
            Math.Max(0, cy - half),
            Math.Min(profile.SensorWidth, cx + half),
            Math.Min(profile.SensorHeight, cy + half));

        handler.Post(() =>
        {
            try
            {
                if (Volatile.Read(ref _finished) != 0) return;
                var regions = new[] { new MeteringRectangle(rect, MeteringRectangle.MeteringWeightMax) };
                if (CaptureRequest.ControlAfRegions is not null)
                {
                    builder.Set(CaptureRequest.ControlAfRegions, regions);
                    analysisBuilder?.Set(CaptureRequest.ControlAfRegions, regions);
                }
                if (profile.SupportsAutoAf && CaptureRequest.ControlAfMode is not null)
                {
                    builder.Set(CaptureRequest.ControlAfMode, (int)ControlAFMode.Auto);
                }
                if (CaptureRequest.ControlAfTrigger is not null)
                {
                    builder.Set(CaptureRequest.ControlAfTrigger, (int)ControlAFTrigger.Start);
                    using (var triggerReq = builder.Build())
                    {
                        session.Capture(triggerReq, null, handler);
                    }
                    builder.Set(CaptureRequest.ControlAfTrigger, (int)ControlAFTrigger.Idle);
                }
                if (profile.SupportsContinuousAf && CaptureRequest.ControlAfMode is not null)
                {
                    builder.Set(CaptureRequest.ControlAfMode, (int)ControlAFMode.ContinuousPicture);
                }
                using var repeatingReq = builder.Build();
                session.SetRepeatingRequest(repeatingReq, null, handler);
            }
            catch { }
        });
    }

    private void ToggleTorch()
    {
        if (!_hasFlash) return;
        _torchOn = !_torchOn;
        var torchOn = _torchOn;
        _torchButton?.Text = torchOn
            ? (IsChinese ? "关闭照明" : "Torch On")
            : (IsChinese ? "手电筒" : "Torch");

        CameraCaptureSession? session;
        CaptureRequest.Builder? previewBuilder;
        CaptureRequest.Builder? analysisBuilder;
        Handler? handler;
        lock (_cameraLock)
        {
            session = _captureSession;
            previewBuilder = _previewBuilder;
            analysisBuilder = _analysisBuilder;
            handler = _cameraHandler;
        }
        if (session is null || previewBuilder is null || handler is null) return;

        handler.Post(() =>
        {
            try
            {
                if (Volatile.Read(ref _finished) != 0) return;
                if (CaptureRequest.FlashMode is not null)
                {
                    var mode = (int)(torchOn ? FlashMode.Torch : FlashMode.Off);
                    previewBuilder.Set(CaptureRequest.FlashMode, mode);
                    analysisBuilder?.Set(CaptureRequest.FlashMode, mode);
                }
                using var req = previewBuilder.Build();
                session.SetRepeatingRequest(req, null, handler);
            }
            catch { }
        });
    }

    public void OnImageAvailable(ImageReader? reader)
    {
        if (reader is null) return;

        Image? image = null;
        var handoffToMlKit = false;
        var generation = Volatile.Read(ref _openGeneration);

        try
        {
            image = reader.AcquireLatestImage();
            if (image is null) return;
            if (Volatile.Read(ref _finished) != 0) return;

            var rotation = _activeProfile?.SensorOrientation ?? 90;
            var inputImage = InputImage.FromMediaImage(image, rotation);
            var scanner = GetOrCreateBarcodeScanner();
            var listener = new BarcodeTaskListener(this, image, inputImage, generation);
            var task = scanner.Process(inputImage);
            task.AddOnSuccessListener(listener);
            task.AddOnCompleteListener(listener);
            handoffToMlKit = true;
        }
        catch
        {
            Volatile.Write(ref _analyzing, 0);
            ScheduleNextAnalysisCapture(generation, AnalysisIntervalMs);
        }
        finally
        {
            if (!handoffToMlKit && image is not null)
            {
                try { image.Close(); } catch { }
                try { image.Dispose(); } catch { }
            }
        }
    }

    private void OnBarcodeDecoded(string decoded)
    {
        if (Volatile.Read(ref _finished) != 0) return;
        RunOnUiThread(() =>
        {
            try
            {
                var haptic = OperatingSystem.IsAndroidVersionAtLeast(30) ? FeedbackConstants.Confirm : FeedbackConstants.VirtualKey;
                _surfaceView?.PerformHapticFeedback(haptic);
            }
            catch { }
            FinishWithResult(decoded);
        });
    }

    private void OnAnalysisFrameCompleted(int generation)
    {
        Volatile.Write(ref _analyzing, 0);
        if (Volatile.Read(ref _finished) == 0 && generation == Volatile.Read(ref _openGeneration))
        {
            ScheduleNextAnalysisCapture(generation, AnalysisIntervalMs);
        }
    }

    private void CloseCameraAsync()
    {
        var (session, device, reader) = DetachCameraResources();
        if (session is null && device is null && reader is null) return;
        _ = Task.Run(() => ReleaseCameraResourcesSerialized(session, device, reader, threadToStop: null));
    }

    private void CloseCameraAndStopThreadAsync()
    {
        var (session, device, reader) = DetachCameraResources();
        HandlerThread? thread;
        lock (_cameraLock)
        {
            thread = _cameraThread;
            _cameraThread = null;
            _cameraHandler = null;
            _cameraExecutor = null;
        }
        if (session is null && device is null && reader is null && thread is null) return;
        _ = Task.Run(() => ReleaseCameraResourcesSerialized(session, device, reader, thread));
    }

    private (CameraCaptureSession? Session, CameraDevice? Device, ImageReader? Reader) DetachCameraResources()
    {
        lock (_cameraLock)
        {
            _cameraOpening = false;
            var session = _captureSession;
            _captureSession = null;
            var device = _cameraDevice;
            _cameraDevice = null;
            var reader = _imageReader;
            _imageReader = null;
            _previewBuilder = null;
            _analysisBuilder = null;
            _deviceCallback = null;
            _sessionCallback = null;
            return (session, device, reader);
        }
    }

    private static void ReleaseCameraResourcesSerialized(
        CameraCaptureSession? session,
        CameraDevice? device,
        ImageReader? reader,
        HandlerThread? threadToStop)
    {
        CameraHardwareGate.Wait();
        try
        {
            try { session?.Close(); } catch { }
            try { device?.Close(); } catch { }
            try { reader?.Close(); } catch { }
            try { reader?.Dispose(); } catch { }
            if (threadToStop is not null)
            {
                try
                {
                    threadToStop.QuitSafely();
                    threadToStop.Join(150);
                }
                catch { }
            }
        }
        finally
        {
            CameraHardwareGate.Release();
        }
    }

    private void FinishWithResult(string? value)
    {
        if (Interlocked.Exchange(ref _finished, 1) != 0) return;
        Interlocked.Increment(ref _openGeneration);
        Volatile.Write(ref _analyzing, 0);
        AndroidQrScanner.Complete(value);
        CloseCameraAndStopThreadAsync();
        RunOnUiThread(() =>
        {
            if (!IsFinishing && !IsDestroyed) Finish();
        });
    }

    private sealed class HandlerExecutor(Handler handler) : Java.Lang.Object, IExecutor
    {
        public void Execute(Java.Lang.IRunnable? command)
        {
            if (command is not null)
            {
                handler.Post(command);
            }
        }
    }

    private sealed class BarcodeTaskListener(QrScannerActivity owner, Image image, InputImage inputImage, int generation)
        : Java.Lang.Object, IOnSuccessListener, IOnCompleteListener
    {
        public void OnSuccess(Java.Lang.Object? result)
        {
            if (Volatile.Read(ref owner._finished) != 0 || result is null) return;
            try
            {
                var list = result.JavaCast<Java.Util.IList>();
                if (list is null) return;
                var count = list.Size();
                for (var i = 0; i < count; i++)
                {
                    using var item = list.Get(i);
                    var barcode = item?.JavaCast<Barcode>();
                    var value = barcode?.RawValue;
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        owner.OnBarcodeDecoded(value);
                        return;
                    }
                }
            }
            catch { }
        }

        public void OnComplete(GmsTask task)
        {
            try { image.Close(); } catch { }
            try { image.Dispose(); } catch { }
            try { inputImage.Dispose(); } catch { }
            owner.OnAnalysisFrameCompleted(generation);
        }
    }

    private sealed class DeviceStateCallback(QrScannerActivity owner, int generation) : CameraDevice.StateCallback
    {
        public override void OnOpened(CameraDevice camera)
        {
            lock (owner._cameraLock)
            {
                owner._cameraOpening = false;
                if (generation != Volatile.Read(ref owner._openGeneration)
                    || Volatile.Read(ref owner._finished) != 0
                    || owner.IsFinishing
                    || owner.IsDestroyed)
                {
                    _ = Task.Run(() => ReleaseCameraResourcesSerialized(null, camera, null, null));
                    return;
                }
                owner._cameraDevice = camera;
            }
            owner.CreatePreviewSession(generation);
        }

        public override void OnDisconnected(CameraDevice camera)
        {
            lock (owner._cameraLock)
            {
                owner._cameraOpening = false;
                if (ReferenceEquals(owner._cameraDevice, camera)) owner._cameraDevice = null;
            }
            _ = Task.Run(() => ReleaseCameraResourcesSerialized(null, camera, null, null));
            owner.FinishWithResult(null);
        }

        public override void OnError(CameraDevice camera, CameraError error)
        {
            lock (owner._cameraLock)
            {
                owner._cameraOpening = false;
                if (ReferenceEquals(owner._cameraDevice, camera)) owner._cameraDevice = null;
            }
            _ = Task.Run(() => ReleaseCameraResourcesSerialized(null, camera, null, null));
            owner.FinishWithResult(null);
        }
    }

    private sealed class SessionStateCallback(QrScannerActivity owner, int generation) : CameraCaptureSession.StateCallback
    {
        public override void OnConfigured(CameraCaptureSession session)
        {
            CaptureRequest.Builder? builder;
            Handler? handler;
            lock (owner._cameraLock)
            {
                if (generation != Volatile.Read(ref owner._openGeneration)
                    || owner._cameraDevice is null
                    || owner._previewBuilder is null
                    || Volatile.Read(ref owner._finished) != 0)
                {
                    _ = Task.Run(() => ReleaseCameraResourcesSerialized(session, null, null, null));
                    return;
                }
                owner._captureSession = session;
                builder = owner._previewBuilder;
                handler = owner._cameraHandler;
            }
            try
            {
                using var req = builder.Build();
                session.SetRepeatingRequest(req, null, handler);
                // Let AE/AF settle briefly on the first frame, then start closed-loop on-demand QR analysis.
                owner.ScheduleNextAnalysisCapture(generation, delayMs: 80);
            }
            catch
            {
                owner.FinishWithResult(null);
            }
        }

        public override void OnConfigureFailed(CameraCaptureSession session) => owner.FinishWithResult(null);
    }

    private sealed class ViewfinderOverlayView : View
    {
        private readonly string _hint;
        private readonly Paint _scrimPaint;
        private readonly Paint _cornerPaint;
        private readonly Paint _focusPaint;
        private readonly Paint _textPaint;
        private readonly global::Android.Graphics.Path _scrimPath = new();
        private readonly RectF _cutoutRect = new();
        private readonly float _density;
        private float _left;
        private float _top;
        private float _right;
        private float _bottom;
        private float _focusX = -1f;
        private float _focusY = -1f;
        private long _focusUntilMs;

        public ViewfinderOverlayView(Context context, string hint) : base(context)
        {
            _hint = hint;
            _density = context.Resources?.DisplayMetrics?.Density ?? 2f;
            _scrimPaint = new Paint(PaintFlags.AntiAlias) { Color = Color.Argb(145, 0, 0, 0) };
            _scrimPaint.SetStyle(Paint.Style.Fill);
            _cornerPaint = new Paint(PaintFlags.AntiAlias)
            {
                Color = Color.White,
                StrokeWidth = 3.5f * _density,
                StrokeCap = Paint.Cap.Round,
                StrokeJoin = Paint.Join.Round,
            };
            _cornerPaint.SetStyle(Paint.Style.Stroke);
            _focusPaint = new Paint(PaintFlags.AntiAlias)
            {
                Color = Color.Argb(220, 255, 255, 255),
                StrokeWidth = 2f * _density,
            };
            _focusPaint.SetStyle(Paint.Style.Stroke);
            _textPaint = new Paint(PaintFlags.AntiAlias)
            {
                Color = Color.White,
                TextSize = 15f * _density,
                TextAlign = Paint.Align.Center,
            };
        }

        public void ShowFocusRing(float x, float y)
        {
            _focusX = x;
            _focusY = y;
            _focusUntilMs = SystemClock.ElapsedRealtime() + 650;
            Invalidate();
            PostDelayed(Invalidate, 680);
        }

        protected override void OnSizeChanged(int w, int h, int oldw, int oldh)
        {
            base.OnSizeChanged(w, h, oldw, oldh);
            if (w <= 0 || h <= 0) return;

            var side = Math.Min(w * 0.70f, 280f * _density);
            _left = (w - side) / 2f;
            _top = (h - side) / 2f - 24f * _density;
            _right = _left + side;
            _bottom = _top + side;
            var radius = 16f * _density;

            _cutoutRect.Set(_left, _top, _right, _bottom);
            _scrimPath.Reset();
            _scrimPath.SetFillType(global::Android.Graphics.Path.FillType.EvenOdd!);
            _scrimPath.AddRect(0, 0, w, h, global::Android.Graphics.Path.Direction.Cw!);
            _scrimPath.AddRoundRect(_cutoutRect, radius, radius, global::Android.Graphics.Path.Direction.Cw!);
        }

        protected override void OnDraw(Canvas canvas)
        {
            base.OnDraw(canvas);
            var w = Width;
            var h = Height;
            if (w <= 0 || h <= 0) return;

            canvas.DrawPath(_scrimPath, _scrimPaint);

            var arm = 24f * _density;
            // Top-left
            canvas.DrawLine(_left, _top + arm, _left, _top, _cornerPaint);
            canvas.DrawLine(_left, _top, _left + arm, _top, _cornerPaint);
            // Top-right
            canvas.DrawLine(_right - arm, _top, _right, _top, _cornerPaint);
            canvas.DrawLine(_right, _top, _right, _top + arm, _cornerPaint);
            // Bottom-left
            canvas.DrawLine(_left, _bottom - arm, _left, _bottom, _cornerPaint);
            canvas.DrawLine(_left, _bottom, _left + arm, _bottom, _cornerPaint);
            // Bottom-right
            canvas.DrawLine(_right - arm, _bottom, _right, _bottom, _cornerPaint);
            canvas.DrawLine(_right, _bottom, _right, _bottom - arm, _cornerPaint);

            if (_focusX >= 0 && SystemClock.ElapsedRealtime() < _focusUntilMs)
            {
                canvas.DrawCircle(_focusX, _focusY, 26f * _density, _focusPaint);
            }

            canvas.DrawText(_hint, w / 2f, _bottom + 36f * _density, _textPaint);
        }
    }
}
