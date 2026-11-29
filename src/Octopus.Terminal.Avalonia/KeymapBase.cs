using TKCode.Terminal.Core;

namespace Octopus.Terminal.Avalonia;

/// <summary>Shared matching: one modifier combination plus the C/V/K/A/F/R keys.</summary>
public abstract class KeymapBase : ITerminalKeymap
{
    private const KeyMods Relevant = KeyMods.Shift | KeyMods.Ctrl | KeyMods.Alt | KeyMods.Super;

    /// <summary>The exact modifiers that turn C, V, K, A, F and R into shortcuts.</summary>
    protected abstract KeyMods Modifier { get; }

    /// <inheritdoc />
    public abstract KeyMods LinkModifier { get; }

    /// <inheritdoc />
    public virtual bool CopyWithoutShift => false;

    /// <summary>Formats a key paired with <see cref="Modifier"/> for UI hints.</summary>
    protected abstract string FormatModifierKey(string key);

    /// <inheritdoc />
    public virtual string? FormatShortcut(TerminalShortcut shortcut) => shortcut switch
    {
        TerminalShortcut.Copy => FormatModifierKey("C"),
        TerminalShortcut.Paste => FormatModifierKey("V"),
        TerminalShortcut.Clear => FormatModifierKey("K"),
        TerminalShortcut.SelectAll => FormatModifierKey("A"),
        TerminalShortcut.Find => FormatModifierKey("F"),
        TerminalShortcut.FocusRecovery => FormatModifierKey("R"),
        TerminalShortcut.PreviousPrompt => FormatModifierKey("↑"),
        TerminalShortcut.NextPrompt => FormatModifierKey("↓"),
        TerminalShortcut.PreviousFailedCommand => FormatModifierKey("⇧↑"),
        _ => null,
    };

    /// <inheritdoc />
    public virtual TerminalShortcut Match(in KeyInput key)
    {
        if (key.Action == KeyAction.Release) return TerminalShortcut.None;
        var mods = key.Mods & Relevant;
        if (mods == (Modifier | KeyMods.Shift) && key.Key == TerminalKey.ArrowUp)
        {
            return TerminalShortcut.PreviousFailedCommand;
        }
        if (mods == (KeyMods.Ctrl | KeyMods.Alt) && key.Key == TerminalKey.ArrowUp)
        {
            return TerminalShortcut.PreviousFailedCommand;
        }
        if (mods != Modifier) return TerminalShortcut.None;
        return key.Key switch
        {
            TerminalKey.C => TerminalShortcut.Copy,
            TerminalKey.V => TerminalShortcut.Paste,
            TerminalKey.K => TerminalShortcut.Clear,
            TerminalKey.A => TerminalShortcut.SelectAll,
            TerminalKey.F => TerminalShortcut.Find,
            TerminalKey.R => TerminalShortcut.FocusRecovery,
            TerminalKey.ArrowUp => TerminalShortcut.PreviousPrompt,
            TerminalKey.ArrowDown => TerminalShortcut.NextPrompt,
            _ => TerminalShortcut.None,
        };
    }
}
