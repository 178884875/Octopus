using TKCode.Terminal.Core;

namespace Octopus.Terminal.Avalonia;

/// <summary>What an application shortcut asks the terminal to do.</summary>
public enum TerminalShortcut
{
    None,
    Copy,
    Paste,
    Clear,
    SelectAll,
    Find,
    FocusRecovery,
    PreviousPrompt,
    NextPrompt,
    PreviousFailedCommand
}

/// <summary>Maps key presses to application shortcuts. Everything not matched goes to the running program.</summary>
public interface ITerminalKeymap
{
    /// <summary>The shortcut <paramref name="key"/> triggers, or <see cref="TerminalShortcut.None"/>.</summary>
    TerminalShortcut Match(in KeyInput key);

    /// <summary>The modifier that must be held to follow a link with the mouse (Command on macOS, Ctrl elsewhere).</summary>
    KeyMods LinkModifier { get; }

    /// <summary>
    /// True where a bare Ctrl+C copies when text is selected (and interrupts the program otherwise), and a right click
    /// copies the selection or, with nothing selected, pastes: the habits of Windows Terminal and PuTTY.
    /// </summary>
    bool CopyWithoutShift => false;

    /// <summary>Human-readable label for <paramref name="shortcut"/> (such as "⌘R" or "Ctrl+Shift+R"), or null.</summary>
    string? FormatShortcut(TerminalShortcut shortcut) => null;
}
