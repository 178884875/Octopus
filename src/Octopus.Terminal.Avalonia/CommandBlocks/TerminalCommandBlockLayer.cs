using System.Globalization;
using Avalonia;
using Avalonia.Media;
using TKCode.Terminal.Avalonia;
using TKCode.Terminal.Core;

namespace Octopus.Terminal.Avalonia.CommandBlocks;

/// <summary>
/// Renders OSC 133 / 633 command-block gutter bars (green = ok, red = failed, amber = running),
/// subtle prompt separators, exit-code pills, and collapsed-output masks inside <see cref="TerminalView.Layers"/>.
/// Renders nothing when shell integration is disabled or no command blocks exist.
/// </summary>
internal sealed class TerminalCommandBlockLayer : ITerminalRenderLayer
{
    private static readonly IBrush SuccessBrush = new SolidColorBrush(Color.FromArgb(220, 46, 184, 92));
    private static readonly IBrush FailedBrush = new SolidColorBrush(Color.FromArgb(230, 232, 72, 85));
    private static readonly IBrush RunningBrush = new SolidColorBrush(Color.FromArgb(225, 240, 173, 46));
    private static readonly IBrush NeutralBrush = new SolidColorBrush(Color.FromArgb(120, 148, 163, 184));
    private static readonly IPen SeparatorPen = new Pen(new SolidColorBrush(Color.FromArgb(36, 148, 163, 184)), 1);
    private static readonly IBrush FoldMaskBrush = new SolidColorBrush(Color.FromArgb(235, 26, 29, 36));
    private static readonly IBrush FoldPillBrush = new SolidColorBrush(Color.FromArgb(255, 42, 47, 58));
    private static readonly IPen FoldPillBorder = new Pen(new SolidColorBrush(Color.FromArgb(110, 148, 163, 184)), 1);
    private static readonly IBrush PillTextBrush = new SolidColorBrush(Color.FromArgb(245, 226, 232, 240));
    private static readonly Typeface BadgeTypeface = new(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold);

    private readonly Func<TerminalCommandBlockStore?> _storeProvider;
    private readonly Func<bool> _enabledProvider;
    private readonly List<TerminalCommandBlock> _visibleBlocks = [];
    private readonly Dictionary<(string Text, IBrush Brush), FormattedText> _badgeCache = [];
    private double _badgeCacheFontSize = -1;

    public TerminalCommandBlockLayer(Func<TerminalCommandBlockStore?> storeProvider, Func<bool> enabledProvider)
    {
        _storeProvider = storeProvider;
        _enabledProvider = enabledProvider;
    }

    public TerminalLayerPlacement Placement => TerminalLayerPlacement.Overlay;

    public void Render(DrawingContext drawingContext, TerminalRenderContext context)
    {
        if (!_enabledProvider()) return;
        var store = _storeProvider();
        if (store is null || !store.HasBlocks) return;

        var frame = context.Frame;
        if (frame is null || frame.Rows.Length == 0) return;

        var cell0 = context.CellBounds(0, 0, 1);
        var cellW = cell0.Width;
        var cellH = cell0.Height;
        if (cellW <= 0 || cellH <= 0) return;

        var originX = cell0.X;
        var originY = cell0.Y;
        var viewportRows = frame.Rows.Length;
        var viewportCols = frame.Rows[0].Cells.Length;
        var viewportWidth = viewportCols * cellW;
        var viewportHeight = viewportRows * cellH;
        var viewportRect = new Rect(0, originY, originX + viewportWidth, viewportHeight);
        var topRow = frame.Scrollbar.Offset;
        var bottomRow = topRow + viewportRows - 1;

        store.CopyVisibleSnapshots(topRow, bottomRow, _visibleBlocks);
        if (_visibleBlocks.Count == 0) return;

        var badgeFontSize = Math.Max(10.0, cellH * 0.62);
        if (Math.Abs(badgeFontSize - _badgeCacheFontSize) > 0.01)
        {
            _badgeCache.Clear();
            _badgeCacheFontSize = badgeFontSize;
        }

        using (drawingContext.PushClip(viewportRect))
        {
            for (var i = 0; i < _visibleBlocks.Count; i++)
            {
                var block = _visibleBlocks[i];
                var blockStart = block.PromptRow;
                var blockEnd = Math.Max(block.PromptRow, block.EndRow);
                if (blockEnd < topRow || blockStart > bottomRow) continue;

                var visStart = Math.Max(blockStart, topRow) - topRow;
                var visEnd = Math.Min(blockEnd, bottomRow) - topRow;
                var yTop = originY + (visStart * cellH);
                var barHeight = Math.Max(cellH, (visEnd - visStart + 1) * cellH);

                var brush = block.State switch
                {
                    CommandState.Running => RunningBrush,
                    CommandState.Finished when block.IsFailed => FailedBrush,
                    CommandState.Finished => SuccessBrush,
                    _ => NeutralBrush,
                };

                // 3px colored status bar in the left gutter.
                var gutterX = Math.Max(1.0, originX - 5.0);
                drawingContext.FillRectangle(brush, new Rect(gutterX, yTop + 1, 3.0, Math.Max(4.0, barHeight - 2)));

                // Subtle separator line at prompt start when visible.
                if (blockStart >= topRow && blockStart <= bottomRow)
                {
                    var promptY = originY + ((blockStart - topRow) * cellH);
                    drawingContext.DrawLine(SeparatorPen, new Point(originX, promptY), new Point(originX + viewportWidth, promptY));

                    // Compact status badge on right edge of prompt row.
                    if (block.State is CommandState.Finished or CommandState.Running)
                    {
                        var badgeText = block.State == CommandState.Running
                            ? "●"
                            : (block.IsFailed ? $"✗ {block.ExitCode}" : "✓");
                        var ft = GetCachedBadgeText(badgeText, brush, badgeFontSize);
                        var bx = Math.Max(originX, originX + viewportWidth - ft.Width - 8);
                        var by = promptY + Math.Max(0, (cellH - ft.Height) / 2);
                        drawingContext.DrawText(ft, new Point(bx, by));
                    }
                }

                // Collapsed block overlay: masks output rows with an expandable summary pill.
                if (block.IsCollapsed && block.OutputStartRow is { } outStart && blockEnd >= outStart)
                {
                    var foldVisStart = Math.Max(outStart, topRow) - topRow;
                    var foldVisEnd = Math.Min(blockEnd, bottomRow) - topRow;
                    if (foldVisEnd >= foldVisStart)
                    {
                        var fy = originY + (foldVisStart * cellH);
                        var fh = (foldVisEnd - foldVisStart + 1) * cellH;
                        drawingContext.FillRectangle(FoldMaskBrush, new Rect(originX, fy, viewportWidth, fh));

                        var cmdPreview = string.IsNullOrWhiteSpace(block.CommandLine)
                            ? ""
                            : (block.CommandLine!.Length > 48 ? block.CommandLine[..48] + "…" : block.CommandLine);
                        var label = string.IsNullOrWhiteSpace(cmdPreview)
                            ? $"▶ 已折叠 {block.OutputLineCount} 行输出（点击左侧标记展开）"
                            : $"▶ {cmdPreview} · 已折叠 {block.OutputLineCount} 行输出（点击展开）";
                        var ft = new FormattedText(
                            label,
                            CultureInfo.InvariantCulture,
                            FlowDirection.LeftToRight,
                            BadgeTypeface,
                            Math.Max(11.0, cellH * 0.68),
                            PillTextBrush);
                        var pillW = Math.Min(viewportWidth - 16, ft.Width + 18);
                        var pillH = Math.Min(fh, Math.Max(cellH, ft.Height + 6));
                        var pillRect = new Rect(originX + 6, fy + 1, Math.Max(80, pillW), pillH);
                        drawingContext.DrawRectangle(FoldPillBrush, FoldPillBorder, pillRect, 4, 4);
                        drawingContext.DrawText(ft, new Point(pillRect.X + 9, pillRect.Y + Math.Max(0, (pillRect.Height - ft.Height) / 2)));
                    }
                }
            }
        }
    }

    private FormattedText GetCachedBadgeText(string text, IBrush brush, double fontSize)
    {
        var key = (text, brush);
        if (_badgeCache.TryGetValue(key, out var cached))
        {
            return cached;
        }
        if (_badgeCache.Count >= 64)
        {
            _badgeCache.Clear();
        }
        var ft = new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            BadgeTypeface,
            fontSize,
            brush);
        _badgeCache[key] = ft;
        return ft;
    }
}
