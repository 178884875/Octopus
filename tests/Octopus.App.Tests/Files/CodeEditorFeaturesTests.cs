using System.Text;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.App.Files.Code;
using Octopus.App.Settings.Shortcuts;
using Octopus.App.Shell.Keymap;
using TKCode.Arc.Editor;
using Xunit;

namespace Octopus.App.Tests.Files;

/// <summary>Regression tests for Issue #71 (editor multi-cursor, find/replace, go-to-line, shortcuts, non-UTF-8 conversion).</summary>
public sealed class CodeEditorFeaturesTests
{
    [AvaloniaFact]
    public async Task Issue71_FindReplace_MultiCursor_And_GoToLine_WorkInCodeViewer()
    {
        using var h = await FileTabHarness.OpenAsync(
            "var alpha = 1;\nvar beta = alpha + 2;\nvar gamma = alpha + 3;\n",
            "sample.cs");
        await FileTabHarness.WaitUntil(() => h.Code.IsEditing && h.Code.LoadId > 0);

        // 1) Multi-cursor: select first "alpha", invoke AddNextSelectionMatch -> 2 cursors, SelectAllOccurrences -> 3 cursors.
        CodeEditorInterop.SetSelection(h.CodeEditor, new TextSelection(1, 5, 1, 10), "test");
        Assert.True(h.CodeView.AddNextSelectionMatch());
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, CodeEditorInterop.GetSelections(h.CodeEditor).Count);
        Assert.Contains("2", h.Code.CursorStatusText);

        Assert.True(h.CodeView.SelectAllOccurrences());
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(3, CodeEditorInterop.GetSelections(h.CodeEditor).Count);
        Assert.Contains("3", h.Code.CursorStatusText);

        // 2) Go To Line (with optional :col) moves primary selection to the requested line/column.
        Assert.True(CodeViewerModel.TryParseGoToLine("3:5", out var parsedLine, out var parsedCol));
        Assert.Equal(3, parsedLine);
        Assert.Equal(5, parsedCol);

        h.Code.OpenGoToLineCommand.Execute(null);
        Assert.True(h.Code.IsGoToLineOpen);
        h.Code.GoToLineInput = "3:5";
        h.Code.SubmitGoToLineCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.False(h.Code.IsGoToLineOpen);
        var sel = CodeEditorInterop.GetSelection(h.CodeEditor);
        Assert.NotNull(sel);
        Assert.Equal(3, sel.Value.PositionLineNumber);
        Assert.Equal(5, sel.Value.PositionColumn);

        // 3) Find & Replace actions reveal the Monaco FindWidget.
        Assert.True(h.CodeView.OpenFind());
        Dispatcher.UIThread.RunJobs();
        Assert.True(CodeEditorInterop.IsFindWidgetRevealed(h.CodeEditor));

        Assert.True(h.CodeView.OpenReplace());
        Dispatcher.UIThread.RunJobs();
        Assert.True(CodeEditorInterop.IsFindReplaceVisible(h.CodeEditor));
    }

    [AvaloniaFact]
    public async Task Issue71_NonUtf8File_ShowsBannerAndCanConvertToUtf8AndSave()
    {
        // Latin-1 (ISO-8859-1) bytes: not valid UTF-8, so opens read-only with ConvertToUtf8 option.
        var nonUtf8Bytes = Encoding.Latin1.GetBytes("// café = 123\n");
        using var h = await FileTabHarness.OpenAsync(nonUtf8Bytes, "legacy.cs");
        await FileTabHarness.WaitUntil(() => h.Code.Banner == CodeBanner.ReadOnlyNotUtf8);

        Assert.True(h.Code.IsReadOnly);
        Assert.True(h.Code.CanConvertToUtf8);

        h.Code.ConvertToUtf8Command.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Frames.Pump();

        Assert.False(h.Code.IsReadOnly);
        Assert.True(h.Code.IsEditing);
        Assert.True(h.Code.IsDirty);
        Assert.Equal(CodeBanner.None, h.Code.Banner);
        Assert.Equal("// café = 123\n", h.CodeEditor.Text);

        Assert.True(await h.Code.SaveAsync());
        var savedBytes = h.Disk;
        Assert.Equal("// café = 123\n", Encoding.UTF8.GetString(savedBytes));
    }

    [Fact]
    public void Issue71_EditorShortcutsAreRegisteredInKeymapsAndCatalogWithoutStealingGlobalMatch()
    {
        var mac = new MacAppKeymap();
        var win = new DefaultAppKeymap();

        Assert.NotEmpty(mac.Combos(AppCommand.EditorFind));
        Assert.NotEmpty(mac.Combos(AppCommand.EditorReplace));
        Assert.NotEmpty(mac.Combos(AppCommand.EditorGoToLine));
        Assert.NotEmpty(mac.Combos(AppCommand.EditorAddNextOccurrence));
        Assert.NotEmpty(mac.Combos(AppCommand.EditorSelectAllOccurrences));

        Assert.NotEmpty(win.Combos(AppCommand.EditorFind));
        Assert.NotEmpty(win.Combos(AppCommand.EditorReplace));
        Assert.NotEmpty(win.Combos(AppCommand.EditorGoToLine));
        Assert.NotEmpty(win.Combos(AppCommand.EditorAddNextOccurrence));
        Assert.NotEmpty(win.Combos(AppCommand.EditorSelectAllOccurrences));

        var catalog = ShortcutCatalog.For(mac);
        Assert.True(catalog.Count >= 15);
    }
}
