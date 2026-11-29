namespace Octopus.App.Shell.Keymap;

public enum AppCommand
{
    ToggleSidebar,
    NewTerminal,
    NewDefaultAgent,
    CloseTab,
    PreviousTab,
    NextTab,
    SplitRight,
    OpenSettings,
    ToggleRightPanel,
    NewBot,
    /// <summary>Handled by the terminal itself; listed so the shortcuts page can show it.</summary>
    FindInTerminal,
    /// <summary>Handled by the focused code editor; listed so the shortcuts page can show them.</summary>
    EditorFind,
    EditorReplace,
    EditorGoToLine,
    EditorAddNextOccurrence,
    EditorSelectAllOccurrences,
    Tab1, Tab2, Tab3, Tab4, Tab5, Tab6, Tab7, Tab8, Tab9,
}
