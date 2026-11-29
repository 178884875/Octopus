using System.Runtime.CompilerServices;
using TKCode.Arc;
using TKCode.Arc.Editor;

namespace Octopus.App.Files.Code;

/// <summary>
/// NativeAOT-safe accessors for Arc's internal Monaco <see cref="CodeEditor"/> actions, cursor selections,
/// find widget state, and go-to-line helper (same .NET 10 <see cref="UnsafeAccessorTypeAttribute"/> pattern
/// used in <see cref="AppSetup"/>).
/// </summary>
internal static class CodeEditorInterop
{
    internal const string ActionStartFind = "actions.find";
    internal const string ActionStartFindReplace = "editor.action.startFindReplaceAction";
    internal const string ActionAddSelectionToNextFindMatch = "editor.action.addSelectionToNextFindMatch";
    internal const string ActionSelectAllOccurrences = "editor.action.selectHighlights";
    internal const string ActionInsertCursorAbove = "editor.action.insertCursorAbove";
    internal const string ActionInsertCursorBelow = "editor.action.insertCursorBelow";

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetAction")]
    [return: UnsafeAccessorType("TKCode.Arc.CodeEditorAction, TKCode.Arc.Editor.Controls")]
    private static extern object? GetActionCore(CodeEditor editor, string id);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Run")]
    private static extern Task RunActionCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorAction, TKCode.Arc.Editor.Controls")] object action,
        object? args);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetSelection")]
    internal static extern TextSelection? GetSelection(CodeEditor editor);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetSelections")]
    internal static extern IReadOnlyList<TextSelection> GetSelections(CodeEditor editor);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "SetSelection")]
    internal static extern void SetSelection(CodeEditor editor, TextSelection selection, string source);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "GoToLine")]
    private static extern void GoToLineCore(
        [UnsafeAccessorType("TKCode.Arc.FoldingActions, TKCode.Arc.Editor.Controls")] object? target,
        CodeEditor editor,
        int? lineNumber);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Get")]
    [return: UnsafeAccessorType("TKCode.Arc.FindController, TKCode.Arc.Editor.Controls")]
    private static extern object? GetFindControllerCore(
        [UnsafeAccessorType("TKCode.Arc.FindController, TKCode.Arc.Editor.Controls")] object? target,
        CodeEditor editor);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Widget")]
    [return: UnsafeAccessorType("TKCode.Arc.CodeEditorFindWidget, TKCode.Arc.Editor.Controls")]
    private static extern object? GetFindWidgetCore(
        [UnsafeAccessorType("TKCode.Arc.FindController, TKCode.Arc.Editor.Controls")] object controller);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_IsRevealed")]
    private static extern bool IsWidgetRevealedCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorFindWidget, TKCode.Arc.Editor.Controls")] object widget);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_IsReplaceVisible")]
    private static extern bool IsWidgetReplaceVisibleCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorFindWidget, TKCode.Arc.Editor.Controls")] object widget);

    internal static bool RunAction(CodeEditor editor, string actionId)
    {
        var action = GetActionCore(editor, actionId);
        if (action is null) return false;
        _ = RunActionCore(action, null);
        return true;
    }

    internal static void GoToLine(CodeEditor editor, int lineNumber) =>
        GoToLineCore(null, editor, lineNumber);

    internal static bool IsFindWidgetRevealed(CodeEditor editor)
    {
        var controller = GetFindControllerCore(null, editor);
        if (controller is null) return false;
        var widget = GetFindWidgetCore(controller);
        return widget is not null && IsWidgetRevealedCore(widget);
    }

    internal static bool IsFindReplaceVisible(CodeEditor editor)
    {
        var controller = GetFindControllerCore(null, editor);
        if (controller is null) return false;
        var widget = GetFindWidgetCore(controller);
        return widget is not null && IsWidgetReplaceVisibleCore(widget);
    }
}
