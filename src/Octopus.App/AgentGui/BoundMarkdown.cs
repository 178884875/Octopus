using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using TKCode.Arc;

namespace Octopus.App.AgentGui;

/// <summary>
/// Single-control host for <see cref="MarkdownBlockViewModel"/> that feeds <see cref="Markdown.Stream"/>
/// natively during live token streaming (incremental worker-thread parsing &amp; syntax highlighting with
/// VSync pacing) and switches to <see cref="Markdown.Text"/> for static / replayed blocks without ever
/// allocating a second <see cref="Markdown"/> control.
/// </summary>
public sealed class BoundMarkdown : Decorator
{
    public static readonly StyledProperty<MarkdownBlockViewModel?> BlockProperty =
        AvaloniaProperty.Register<BoundMarkdown, MarkdownBlockViewModel?>(nameof(Block));

    private readonly Markdown _markdown = new();
    private MarkdownBlockViewModel? _subscribed;
    private bool _attached;

    public BoundMarkdown()
    {
        Child = _markdown;
    }

    public MarkdownBlockViewModel? Block
    {
        get => GetValue(BlockProperty);
        set => SetValue(BlockProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BlockProperty)
        {
            UpdateSubscription(change.GetNewValue<MarkdownBlockViewModel?>());
            SyncSource();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        UpdateSubscription(Block);
        SyncSource();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _attached = false;
        UpdateSubscription(null);
    }

    private void UpdateSubscription(MarkdownBlockViewModel? target)
    {
        var next = _attached ? target : null;
        if (ReferenceEquals(_subscribed, next)) return;
        _subscribed?.PropertyChanged -= OnBlockPropertyChanged;
        _subscribed = next;
        _subscribed?.PropertyChanged += OnBlockPropertyChanged;
    }

    private void OnBlockPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MarkdownBlockViewModel.Stream) or nameof(MarkdownBlockViewModel.StaticText) or null)
        {
            SyncSource();
        }
    }

    private void SyncSource()
    {
        var block = Block;
        if (block is null)
        {
            if (_markdown.Stream is not null) _markdown.Stream = null;
            if (!string.IsNullOrEmpty(_markdown.Text)) _markdown.Text = "";
            return;
        }

        if (block.Stream is { } stream)
        {
            if (!ReferenceEquals(_markdown.Stream, stream))
            {
                _markdown.Stream = stream;
            }
            return;
        }

        var clearedStream = false;
        if (_markdown.Stream is not null)
        {
            _markdown.Stream = null;
            clearedStream = true;
        }
        var text = block.StaticText ?? "";
        if (clearedStream || !string.Equals(_markdown.Text, text, StringComparison.Ordinal))
        {
            if (clearedStream && string.Equals(_markdown.Text, text, StringComparison.Ordinal))
            {
                _markdown.Text = "";
            }
            _markdown.Text = text;
        }
    }
}
