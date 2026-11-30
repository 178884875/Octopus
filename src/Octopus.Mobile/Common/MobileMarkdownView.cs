using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using StreamMark.Avalonia.Extensions;
using StreamMark.Avalonia.Rendering;

namespace Octopus.Mobile.Common;

/// <summary>
/// Mobile Markdown host backed by Arc's native <see cref="TKCode.Arc.Markdown"/> (StreamMark): renders headings,
/// paragraphs, GFM tables, lists, task lists, blockquotes, fenced code blocks, Mermaid diagrams (vector Skia
/// rendering with diagram/source toggle and fullscreen zoom), links, inline &amp; block images
/// (with two-tier memory + disk caching and full-screen tap-to-zoom preview), and HTML comments natively.
/// Coalesces rapid updates while <see cref="IsStreaming"/> is true, suspends off-screen streaming work while the mobile
/// app is backgrounded, and streams monotonic deltas incrementally into <see cref="TKCode.Arc.Markdown.Append(string)"/>.
/// </summary>
public sealed class MobileMarkdownView : ContentControl
{
    private const long StreamingThrottleMs = 120;

    public static readonly StyledProperty<string?> MarkdownProperty =
        AvaloniaProperty.Register<MobileMarkdownView, string?>(nameof(Markdown));

    /// <summary>True while the underlying agent turn is actively streaming tokens; coalesces rapid updates to avoid UI freezes.</summary>
    public static readonly StyledProperty<bool> IsStreamingProperty =
        AvaloniaProperty.Register<MobileMarkdownView, bool>(nameof(IsStreaming));

    /// <summary>Opens an HTTP(S) <see cref="Uri"/> (e.g. release notes links).</summary>
    public static readonly StyledProperty<ICommand?> LinkCommandProperty =
        AvaloniaProperty.Register<MobileMarkdownView, ICommand?>(nameof(LinkCommand));

    /// <summary>Opens any raw link target <see cref="string"/> (web URL, <c>file://</c>, absolute or relative project path).</summary>
    public static readonly StyledProperty<ICommand?> LinkTargetCommandProperty =
        AvaloniaProperty.Register<MobileMarkdownView, ICommand?>(nameof(LinkTargetCommand));

    /// <summary>Optional remote project/folder context used to fetch and cache host-side images referenced from Markdown.</summary>
    public static readonly StyledProperty<MobileMarkdownImageContext?> ImageContextProperty =
        AvaloniaProperty.Register<MobileMarkdownView, MobileMarkdownImageContext?>(nameof(ImageContext));

    private readonly TKCode.Arc.Markdown _markdown;
    private DispatcherTimer? _throttleTimer;
    private string? _lastRawMarkdown;
    private string _appliedSource = "";
    private string _previousRawApplied = "";
    private bool _streamOpen;
    private long _lastApplyTick;
    private IReadOnlyList<MarkdownBlock>? _cachedBlocks;
    private string? _cachedBlocksSource;
    private string? _lastReusePrevRaw;
    private string? _lastReuseCurrRaw;
    private bool _lastUpdateWasIncremental;

    static MobileMarkdownView()
    {
        MarkdownProperty.Changed.AddClassHandler<MobileMarkdownView>((view, _) => view.OnMarkdownChanged());
        IsStreamingProperty.Changed.AddClassHandler<MobileMarkdownView>((view, _) => view.OnStreamingChanged());
        ImageContextProperty.Changed.AddClassHandler<MobileMarkdownView>((view, _) => view.OnImageContextChanged());
    }

    public MobileMarkdownView()
    {
        _markdown = new TKCode.Arc.Markdown
        {
            OpensLinks = false,
            IsPaced = false,
            RevealFadeInReducedMotion = false,
            FontSize = 13.5,
            LineHeight = 21,
            BlockSpacing = 8,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        _markdown.LinkClicked += OnMarkdownLinkClicked;
        ApplyServicesAndBaseUri();
        Content = _markdown;
    }

    protected override Type StyleKeyOverride => typeof(ContentControl);

    public string? Markdown
    {
        get => GetValue(MarkdownProperty);
        set => SetValue(MarkdownProperty, value);
    }

    public bool IsStreaming
    {
        get => GetValue(IsStreamingProperty);
        set => SetValue(IsStreamingProperty, value);
    }

    public ICommand? LinkCommand
    {
        get => GetValue(LinkCommandProperty);
        set => SetValue(LinkCommandProperty, value);
    }

    public ICommand? LinkTargetCommand
    {
        get => GetValue(LinkTargetCommandProperty);
        set => SetValue(LinkTargetCommandProperty, value);
    }

    public MobileMarkdownImageContext? ImageContext
    {
        get => GetValue(ImageContextProperty);
        set => SetValue(ImageContextProperty, value);
    }

    /// <summary>The underlying Arc Markdown control, exposed for tests and diagnostics.</summary>
    public TKCode.Arc.Markdown ArcMarkdown => _markdown;

    /// <summary>Parsed Markdown blocks (computed lazily on demand for tests and callers inspecting structure).</summary>
    public IReadOnlyList<MarkdownBlock> Blocks
    {
        get
        {
            var source = _lastRawMarkdown ?? "";
            if (_cachedBlocks is not null && string.Equals(_cachedBlocksSource, source, StringComparison.Ordinal))
            {
                return _cachedBlocks;
            }
            _cachedBlocksSource = source;
            _cachedBlocks = MobileMarkdownParser.Parse(source);
            return _cachedBlocks;
        }
    }

    /// <summary>Number of throttled updates applied to the underlying Markdown control, exposed for anti-freeze tests.</summary>
    internal int RebuildCount { get; private set; }

    /// <summary>Number of unchanged leading blocks preserved across the latest incremental update, exposed for tests.</summary>
    internal int LastReusedBlockCount =>
        _lastUpdateWasIncremental && !string.IsNullOrEmpty(_lastReusePrevRaw) && _lastReuseCurrRaw is not null
            ? CountSharedPrefixBlocks(_lastReusePrevRaw, _lastReuseCurrRaw)
            : 0;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ApplyServicesAndBaseUri();
        if (!string.Equals(_lastRawMarkdown, Markdown, StringComparison.Ordinal))
        {
            StopThrottleTimer();
            ApplyMarkdown(forceStatic: !IsStreaming);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        StopThrottleTimer();
    }

    private void OnImageContextChanged()
    {
        ApplyServicesAndBaseUri();
        if (_lastRawMarkdown is not null)
        {
            var rewritten = PrepareMarkdown(_lastRawMarkdown);
            if (!string.Equals(rewritten, _appliedSource, StringComparison.Ordinal))
            {
                StopThrottleTimer();
                ApplyMarkdown(forceStatic: true);
            }
        }
    }

    private void ApplyServicesAndBaseUri()
    {
        var context = ImageContext;
        var pipeline = MobileMarkdownImagePipeline.Resolve(context?.Workspace);
        if (!ReferenceEquals(_markdown.Services, pipeline.Services))
        {
            _markdown.Services = pipeline.Services;
        }

        if (context?.Project is { } project)
        {
            pipeline.RegisterProject(project);
            var baseUri = MobileMarkdownImageUri.BuildBaseUri(project, context.BaseDirectory);
            if (!string.Equals(MarkdownServices.GetImageBaseUri(_markdown), baseUri, StringComparison.Ordinal))
            {
                MarkdownServices.SetImageBaseUri(_markdown, baseUri);
            }
        }
        else if (MarkdownServices.GetImageBaseUri(_markdown) is not null)
        {
            MarkdownServices.SetImageBaseUri(_markdown, null);
        }
    }

    private void OnMarkdownChanged()
    {
        if (string.Equals(_lastRawMarkdown, Markdown, StringComparison.Ordinal)) return;

        // While the mobile app is backgrounded, avoid spinning up UI timers or laying out off-screen Markdown;
        // foreground resume flushes the latest snapshot cleanly.
        if (IsStreaming && MobileHost.IsBackgrounded && MobilePreferences.Current.SuspendStreamInBackground)
        {
            StopThrottleTimer();
            return;
        }

        var now = Environment.TickCount64;
        if (!IsStreaming || _lastApplyTick == 0 || now - _lastApplyTick >= StreamingThrottleMs)
        {
            StopThrottleTimer();
            ApplyMarkdown(forceStatic: !IsStreaming);
            return;
        }

        ScheduleThrottledApply();
    }

    private void OnStreamingChanged()
    {
        if (!IsStreaming)
        {
            StopThrottleTimer();
            if (!string.Equals(_lastRawMarkdown, Markdown, StringComparison.Ordinal))
            {
                ApplyMarkdown(forceStatic: true);
            }
            else if (_streamOpen)
            {
                _markdown.Complete();
                _streamOpen = false;
            }
        }
    }

    private void ScheduleThrottledApply()
    {
        if (_throttleTimer is null)
        {
            _throttleTimer = new DispatcherTimer(
                TimeSpan.FromMilliseconds(StreamingThrottleMs),
                DispatcherPriority.Background,
                OnThrottleTick);
            _throttleTimer.Start();
        }
        else if (!_throttleTimer.IsEnabled)
        {
            _throttleTimer.Start();
        }
    }

    private void OnThrottleTick(object? sender, EventArgs e)
    {
        StopThrottleTimer();
        if (!string.Equals(_lastRawMarkdown, Markdown, StringComparison.Ordinal))
        {
            ApplyMarkdown(forceStatic: !IsStreaming);
        }
    }

    private void StopThrottleTimer()
    {
        if (_throttleTimer is null) return;
        _throttleTimer.Stop();
        _throttleTimer.Tick -= OnThrottleTick;
        _throttleTimer = null;
    }

    private void ApplyMarkdown(bool forceStatic)
    {
        var raw = Markdown ?? "";
        var previousRaw = _previousRawApplied;
        _lastRawMarkdown = Markdown;
        _previousRawApplied = raw;
        _lastApplyTick = Environment.TickCount64;
        RebuildCount++;

        var processed = PrepareMarkdown(raw);

        // Remember snapshot pair lazily for anti-freeze diagnostics (zero parser overhead during normal streaming).
        _lastReusePrevRaw = previousRaw;
        _lastReuseCurrRaw = raw;
        _lastUpdateWasIncremental = !string.IsNullOrEmpty(previousRaw);

        if (IsStreaming && !forceStatic)
        {
            if (!_streamOpen && _appliedSource.Length == 0 && processed.Length > 0)
            {
                _markdown.Append(processed);
                _streamOpen = true;
            }
            else if (_streamOpen && processed.StartsWith(_appliedSource, StringComparison.Ordinal))
            {
                var delta = processed[_appliedSource.Length..];
                if (delta.Length > 0)
                {
                    _markdown.Append(delta);
                }
            }
            else
            {
                _markdown.Text = processed;
                _streamOpen = false;
            }
            _appliedSource = processed;
            return;
        }

        // Streaming finished on a monotonic delta: append the final chunk and complete the stream seamlessly.
        if (_streamOpen && processed.StartsWith(_appliedSource, StringComparison.Ordinal))
        {
            var delta = processed[_appliedSource.Length..];
            if (delta.Length > 0)
            {
                _markdown.Append(delta);
            }
            _markdown.Complete();
            _streamOpen = false;
            _appliedSource = processed;
            return;
        }

        _streamOpen = false;
        if (!string.Equals(_appliedSource, processed, StringComparison.Ordinal) || !string.Equals(_markdown.Text, processed, StringComparison.Ordinal))
        {
            _markdown.Text = processed;
        }
        _appliedSource = processed;
    }

    private string PrepareMarkdown(string markdown)
    {
        if (ImageContext?.Project is not { } project) return markdown;
        return MobileMarkdownImageUri.RewriteHostImageTargets(markdown, project, ImageContext.BaseDirectory);
    }

    private static int CountSharedPrefixBlocks(string previous, string current)
    {
        var prevBlocks = MobileMarkdownParser.Parse(previous);
        var nextBlocks = MobileMarkdownParser.Parse(current);
        var limit = Math.Min(prevBlocks.Count, nextBlocks.Count);
        var shared = 0;
        while (shared < limit && BlocksEqual(prevBlocks[shared], nextBlocks[shared]))
        {
            shared++;
        }
        return shared;
    }

    private static bool BlocksEqual(MarkdownBlock a, MarkdownBlock b)
    {
        if (a.Kind != b.Kind
            || a.Level != b.Level
            || !string.Equals(a.Marker, b.Marker, StringComparison.Ordinal)
            || !string.Equals(a.RawText, b.RawText, StringComparison.Ordinal))
        {
            return false;
        }
        if (a.Inlines.Count != b.Inlines.Count) return false;
        for (var i = 0; i < a.Inlines.Count; i++)
        {
            if (a.Inlines[i] != b.Inlines[i]) return false;
        }
        return a.Table is null && b.Table is null;
    }

    private void OnMarkdownLinkClicked(object? sender, LinkClickedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(e.Url)) return;
        var target = e.Url;
        if (Uri.TryCreate(target, UriKind.Absolute, out var parsed)
            && MobileMarkdownImageUri.TryParseHostPath(parsed, out _, out var hostPath))
        {
            target = hostPath;
        }
        if (ExecuteLink(target))
        {
            e.Handled = true;
        }
    }

    private bool ExecuteLink(string target)
    {
        if (LinkTargetCommand is { } targetCmd && targetCmd.CanExecute(target))
        {
            targetCmd.Execute(target);
            return true;
        }
        if (LinkCommand is { } uriCmd && Uri.TryCreate(target, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && uriCmd.CanExecute(uri))
        {
            uriCmd.Execute(uri);
            return true;
        }
        return false;
    }
}
