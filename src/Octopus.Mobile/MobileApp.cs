using System.Globalization;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Octopus.Mobile.Common;
using Octopus.Mobile.Demo;
using Octopus.Mobile.Diagnostics;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;
using TKCode.Arc.Fonts;
using TKCode.Arc.Localization;
using TKCode.Arc.Mobile;
using TKCode.Arc.Themes.Corners;

namespace Octopus.Mobile;

/// <summary>
/// What the app runs on: the hosts it shows and the account it is signed in with. A platform head sets these before
/// Avalonia starts, from a <see cref="Remote.MobileRemote"/> on its own keystore (design/12-远程操作.md §9.6); left
/// alone, the app shows made-up data (<see cref="DemoWorkspace"/>), which the layout tests and "--demo" use.
/// </summary>
public static class MobileHost
{
    public static IRemoteWorkspace Workspace { get; set; } = new DemoWorkspace();
    public static IAccountSession Account { get; set; } = new DemoAccount();
    /// <summary>Opens the sign-in page in the system browser; the head knows how.</summary>
    public static Action<Uri> OpenBrowser { get; set; } = _ => { };
    /// <summary>The app's updater; only a head that can install a package sets one (Android). Elsewhere: no update row.</summary>
    public static Updates.MobileUpdater Updater { get; set; } = Updates.MobileUpdater.Unsupported;

    /// <summary>
    /// Lets the person choose one picture (<see cref="Terminals.ImagePicking"/>: the photo library on iOS, the system's
    /// picker on Android); tests put their own picture here. Null when nothing was chosen.
    /// </summary>
    public static Func<Avalonia.Controls.TopLevel?, Task<Terminals.PickedImage?>> PickImage { get; set; } = Terminals.ImagePicking.PickWithStorageAsync;

    /// <summary>
    /// Lets the person choose any file (<see cref="Terminals.ImagePicking.PickFileWithStorageAsync"/>) for GUI
    /// conversation attachments; tests put their own file here. Null when nothing was chosen.
    /// </summary>
    public static Func<Avalonia.Controls.TopLevel?, Task<Terminals.PickedImage?>> PickFile { get; set; } = Terminals.ImagePicking.PickFileWithStorageAsync;

    /// <summary>
    /// Saves or exports a downloaded remote file (given its local temporary path, original file name, and MIME type)
    /// to a user-visible destination. Platform heads override this (Android MediaStore Downloads, iOS Share Sheet,
    /// Desktop Save picker); tests substitute their own sink.
    /// </summary>
    public static Func<Avalonia.Controls.TopLevel?, string, string, string, CancellationToken, Task<Files.SavedFileResult>> SaveDownloadedFile { get; set; }
        = Files.FileDownloading.SaveWithStorageAsync;

    /// <summary>
    /// Opens the platform's native QR code scanner and returns the decoded text, or null when cancelled.
    /// Set by the iOS and Android platform heads (and by tests); null on heads without a camera (desktop preview).
    /// </summary>
    public static Func<Task<string?>>? ScanQrCode { get; set; }

    /// <summary>
    /// Voice input (design/ui/移动端输入框重写与语音输入方案.html): a head makes one with the phone's own recognizer and
    /// microphone. The default has neither, so the microphone button stays hidden (tests, the desktop preview).
    /// </summary>
    public static Voice.VoiceService Voice { get; set; } = new();

    /// <summary>A tap the phone can feel; the heads with haptics set it.</summary>
    public static Action<Voice.HapticKind> Haptic { get; set; } = _ => { };

    private static readonly object DeepLinkGate = new();
    private static Uri? s_pendingDeepLink;

    /// <summary>Raised when an actionable <c>octopus://pair</c> or <c>octopus://relay</c> deep link arrives.</summary>
    public static event Action<Uri>? DeepLinkReceived;

    /// <summary>True while the mobile app is backgrounded by the OS.</summary>
    public static bool IsBackgrounded => Volatile.Read(ref s_backgrounded) != 0;
    private static int s_backgrounded;

    /// <summary>Raised when the mobile app moves to the background (timers can pause).</summary>
    public static event Action? Backgrounded;

    /// <summary>Raised when the mobile app returns to the foreground (timers resume and connections are probed).</summary>
    public static event Action? Foregrounded;

    /// <summary>Signals that the OS moved the app to the background; idempotent when already backgrounded.</summary>
    public static void NotifyBackgrounded()
    {
        if (Interlocked.Exchange(ref s_backgrounded, 1) != 0) return;
        MobileDiagnostics.NoteBackgrounded();
        Workspace.OnAppBackgrounded();
        Backgrounded?.Invoke();
    }

    /// <summary>Signals that the app returned to the foreground; probes stale connections and resumes timers.</summary>
    public static void NotifyForegrounded()
    {
        if (Interlocked.Exchange(ref s_backgrounded, 0) == 0) return;
        MobileDiagnostics.NoteForegrounded();
        Workspace.OnAppForegrounded();
        Foregrounded?.Invoke();
    }

    /// <summary>
    /// Handles an incoming <c>octopus://</c> deep link: <c>octopus://auth-done</c> after browser sign-in,
    /// <c>octopus://pair?…</c> for direct LAN/relay pairing (for example scanned by the system camera), or
    /// <c>octopus://relay?…</c> for self-hosted relay setup.
    /// </summary>
    public static void HandleDeepLink(Uri uri)
    {
        if (!string.Equals(uri.Scheme, "octopus", StringComparison.OrdinalIgnoreCase)) return;
        MobileDiagnostics.Info("LINK", $"Deep link received: {uri}");
        if (string.Equals(uri.Host, "auth-done", StringComparison.OrdinalIgnoreCase))
        {
            if (Account.IsSignedIn) Workspace.RefreshAsync().SafeFireAndForget("AUTH");
            return;
        }
        if (string.Equals(uri.Host, "pair", StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Host, "relay", StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Host, "bot", StringComparison.OrdinalIgnoreCase))
        {
            Action<Uri>? handlers;
            lock (DeepLinkGate)
            {
                handlers = DeepLinkReceived;
                if (handlers is null) s_pendingDeepLink = uri;
            }
            handlers?.Invoke(uri);
        }
    }

    internal static Uri? TakePendingDeepLink()
    {
        lock (DeepLinkGate)
        {
            var pending = s_pendingDeepLink;
            s_pendingDeepLink = null;
            return pending;
        }
    }
}

/// <summary>
/// The phone application. On a phone the shell is the single view; started on a desktop (the preview head) it sits in a
/// window the size of a phone.
/// </summary>
public class MobileApp : Application
{
    /// <summary>The preview window: a current phone's size in points.</summary>
    public const double PreviewWidth = 390;
    public const double PreviewHeight = 844;

    public MobileApp() => Name = "Octopus";

    public override void OnFrameworkInitializationCompleted()
    {
        // Created through its class, not loaded by URI: a trimmed (NativeAOT) build does not keep the URI lookup.
        Styles.Add(new MobileStyles());
        Common.MobilePreferences.Current.ApplyTheme();
        switch (ApplicationLifetime)
        {
            case ISingleViewApplicationLifetime single:
                single.MainView = CreateShell();
                break;
            case IClassicDesktopStyleApplicationLifetime desktop:
                desktop.MainWindow = new Window
                {
                    Title = "Octopus",
                    Width = PreviewWidth,
                    Height = PreviewHeight,
                    CanResize = true,
                    Content = CreateShell(),
                };
                break;
        }
        if (TryGetFeature(typeof(IActivatableLifetime)) is IActivatableLifetime activatable)
        {
            activatable.Activated += (_, e) =>
            {
                if (e is ProtocolActivatedEventArgs { Uri: { } uri }) MobileHost.HandleDeepLink(uri);
                else if (e.Kind == ActivationKind.Background) MobileHost.NotifyForegrounded();
            };
            activatable.Deactivated += (_, e) =>
            {
                if (e.Kind == ActivationKind.Background) MobileHost.NotifyBackgrounded();
            };
        }
        // Once per start and quietly: a newer version shows in the "Me" tab; nothing downloads without a tap.
        MobileHost.Updater.CheckQuietlyAsync().SafeFireAndForget("UPDATE");
        base.OnFrameworkInitializationCompleted();
    }

    public static MobileShell CreateShell() => new(MobileHost.Workspace, MobileHost.Account, MobileHost.OpenBrowser, MobileHost.Updater);
}

/// <summary>How every head (a phone, the desktop preview, a test host) sets up Avalonia and Arc for the phone app.</summary>
public static class MobileSetup
{
    // Selective registration of mobile-friendly TKCode.Arc controls (Alert, Badge, EmptyState, CopyButton) via .NET 10
    // UnsafeAccessorType keeps R8 / iOS NativeAOT trimming able to drop the other ~174 unused Arc controls.
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "AlertTheme")]
    private static extern ArcThemeAsset CreateAlertThemeAsset(
        [UnsafeAccessorType("TKCode.Arc.Generated.TKCodeArc.ArcGeneratedThemeAssets, TKCode.Arc")] object? target);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "BadgeTheme")]
    private static extern ArcThemeAsset CreateBadgeThemeAsset(
        [UnsafeAccessorType("TKCode.Arc.Generated.TKCodeArc.ArcGeneratedThemeAssets, TKCode.Arc")] object? target);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "EmptyStateTheme")]
    private static extern ArcThemeAsset CreateEmptyStateThemeAsset(
        [UnsafeAccessorType("TKCode.Arc.Generated.TKCodeArc.ArcGeneratedThemeAssets, TKCode.Arc")] object? target);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "CopyButtonTheme")]
    private static extern ArcThemeAsset CreateCopyButtonThemeAsset(
        [UnsafeAccessorType("TKCode.Arc.Generated.TKCodeArc.ArcGeneratedThemeAssets, TKCode.Arc")] object? target);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "SkeletonTheme")]
    private static extern ArcThemeAsset CreateSkeletonThemeAsset(
        [UnsafeAccessorType("TKCode.Arc.Generated.TKCodeArc.ArcGeneratedThemeAssets, TKCode.Arc")] object? target);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "ElasticSliderTheme")]
    private static extern ArcThemeAsset CreateElasticSliderThemeAsset(
        [UnsafeAccessorType("TKCode.Arc.Generated.TKCodeArc.ArcGeneratedThemeAssets, TKCode.Arc")] object? target);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "UsageMeterTheme")]
    private static extern ArcThemeAsset CreateUsageMeterThemeAsset(
        [UnsafeAccessorType("TKCode.Arc.Generated.TKCodeArc.ArcGeneratedThemeAssets, TKCode.Arc")] object? target);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "GlassPaneTheme")]
    private static extern ArcThemeAsset CreateGlassPaneThemeAsset(
        [UnsafeAccessorType("TKCode.Arc.Generated.TKCodeArcSpecial.ArcGeneratedThemeAssets, TKCode.Arc.Special")] object? target);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "GlassTabBarTheme")]
    private static extern ArcThemeAsset CreateGlassTabBarThemeAsset(
        [UnsafeAccessorType("TKCode.Arc.Generated.TKCodeArcSpecial.ArcGeneratedThemeAssets, TKCode.Arc.Special")] object? target);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "LiquidTabBarTheme")]
    private static extern ArcThemeAsset CreateLiquidTabBarThemeAsset(
        [UnsafeAccessorType("TKCode.Arc.Generated.TKCodeArcSpecial.ArcGeneratedThemeAssets, TKCode.Arc.Special")] object? target);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "GlassCardTheme")]
    private static extern ArcThemeAsset CreateGlassCardThemeAsset(
        [UnsafeAccessorType("TKCode.Arc.Generated.TKCodeArcSpecial.ArcGeneratedThemeAssets, TKCode.Arc.Special")] object? target);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "GlassSegmentedTheme")]
    private static extern ArcThemeAsset CreateGlassSegmentedThemeAsset(
        [UnsafeAccessorType("TKCode.Arc.Generated.TKCodeArcSpecial.ArcGeneratedThemeAssets, TKCode.Arc.Special")] object? target);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "MarkdownTheme")]
    private static extern ArcThemeAsset CreateMarkdownThemeAsset(
        [UnsafeAccessorType("TKCode.Arc.Generated.TKCodeArcMarkdown.ArcGeneratedThemeAssets, TKCode.Arc.Markdown")] object? target);

    /// <summary>Fonts, Arc's touch controls, selectively registered Arc components, saved theme, and the app's own text.</summary>
    public static AppBuilder UseOctopusMobile(this AppBuilder builder) =>
        builder.WithInterFont()
               .WithArcFonts()
               .UseArc(arc => arc
                   .UseLanguages(InitialLanguage, [LanguageTags.ZhCN, LanguageTags.EnUS])
                   .UseArcMobile()
                   .UseArcCorners()
                   .UsePackage("TKCode.Arc.Mobile.SharedControls", static p => p
                       .AddTokens([
                           AlertTokens.Descriptor,
                           BadgeTokens.Descriptor,
                           EmptyStateTokens.Descriptor,
                           CopyButtonTokens.Descriptor,
                           ButtonTokens.Descriptor,
                           SkeletonTokens.Descriptor,
                           ElasticSliderTokens.Descriptor,
                           UsageMeterTokens.Descriptor,
                           GlassPaneTokens.Descriptor,
                           GlassTabBarTokens.Descriptor,
                           GlassTabTokens.Descriptor,
                           LiquidTabBarTokens.Descriptor,
                           GlassCardTokens.Descriptor,
                           GlassSegmentedTokens.Descriptor,
                           GlassSegmentTokens.Descriptor,
                           MarkdownTokens.Descriptor,
                       ])
                       .AddThemes([
                           CreateAlertThemeAsset(null),
                           CreateBadgeThemeAsset(null),
                           CreateEmptyStateThemeAsset(null),
                           CreateCopyButtonThemeAsset(null),
                           CreateSkeletonThemeAsset(null),
                           CreateElasticSliderThemeAsset(null),
                           CreateUsageMeterThemeAsset(null),
                           CreateGlassPaneThemeAsset(null),
                           CreateGlassTabBarThemeAsset(null),
                           CreateLiquidTabBarThemeAsset(null),
                           CreateGlassCardThemeAsset(null),
                           CreateGlassSegmentedThemeAsset(null),
                           CreateMarkdownThemeAsset(null),
                       ]))
                   // The app's own package: its text (Localization/).
                   .UsePackage("Octopus.Mobile", static p => TKCode.Arc.Generated.OctopusMobile.ArcGeneratedAssets.AddTo(p))
                   .WithTheme(MobilePreferences.Current.ApplyStartupTheme));

    /// <summary>Simplified Chinese on a Chinese system, English anywhere else.</summary>
    private static LanguageTag InitialLanguage =>
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh" ? LanguageTags.ZhCN : LanguageTags.EnUS;
}
