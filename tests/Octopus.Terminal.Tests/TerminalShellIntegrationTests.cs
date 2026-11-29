using System.Text;
using Octopus.Core.Terminals;
using Octopus.Platform;
using Octopus.Terminal.Avalonia.CommandBlocks;
using Octopus.Terminal.ShellIntegration;
using TKCode.Terminal.Core;
using Xunit;

namespace Octopus.Terminal.Tests;

/// <summary>Regression tests for Issue #67 (OSC 133/633 shell integration scripts, command block store, folding &amp; failed-command jump).</summary>
public sealed class TerminalShellIntegrationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("octopus-shell-int-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Fact]
    public void Issue67_ShellIntegrationPlanner_EnrichesZshBashFishAndPowerShell()
    {
        var baseSpec = new LaunchSpec("/bin/zsh", ["-l"], _root, new Dictionary<string, string>());

        var zsh = ShellIntegrationPlanner.Enrich(new ShellInfo("/bin/zsh", "zsh", ShellKind.Posix), baseSpec, _root);
        Assert.True(zsh.Environment.TryGetValue("ZDOTDIR", out var zdotdir));
        Assert.True(File.Exists(Path.Combine(zdotdir!, ".zshrc")));
        Assert.True(File.Exists(Path.Combine(zdotdir!, "octopus-integration.zsh")));

        var bash = ShellIntegrationPlanner.Enrich(new ShellInfo("/bin/bash", "bash", ShellKind.Posix), baseSpec, _root);
        Assert.Equal("--init-file", bash.Arguments[0]);
        Assert.True(File.Exists(bash.Arguments[1]));

        var fish = ShellIntegrationPlanner.Enrich(new ShellInfo("/usr/bin/fish", "fish", ShellKind.Fish), baseSpec, _root);
        Assert.Contains("-C", fish.Arguments);

        var pwsh = ShellIntegrationPlanner.Enrich(new ShellInfo("pwsh", "pwsh", ShellKind.PowerShell), baseSpec, _root);
        Assert.Contains("-NoExit", pwsh.Arguments);
    }

    [Fact]
    public void Issue67_CommandBlockStore_TracksOsc133AndOsc633BlocksFoldingAndFailedJump()
    {
        var store = new TerminalCommandBlockStore();
        Assert.False(store.HasBlocks);

        // Command 1: succeeds (exit 0) via OSC 133
        store.OnSemanticPrompt(new SemanticPromptEvent(SemanticPromptKind.PromptStart, true, null, null, null), 10);
        store.OnUnknownOsc(Encoding.UTF8.GetBytes("133;E;echo ok"), 10);
        store.OnSemanticPrompt(new SemanticPromptEvent(SemanticPromptKind.OutputStart, true, null, null, null), 11);
        store.UpdateActiveEndRow(14);
        store.OnSemanticPrompt(new SemanticPromptEvent(SemanticPromptKind.CommandEnd, true, 0, null, null), 15);

        // Command 2: fails (exit 2) via OSC 633
        store.OnUnknownOsc(Encoding.UTF8.GetBytes("633;A"), 15);
        store.OnUnknownOsc(Encoding.UTF8.GetBytes("633;E;npm test;nonce123"), 15);
        store.OnUnknownOsc(Encoding.UTF8.GetBytes("633;C"), 16);
        store.UpdateActiveEndRow(22);
        store.OnUnknownOsc(Encoding.UTF8.GetBytes("633;D;2"), 23);

        var blocks = store.SnapshotAll();
        Assert.Equal(2, blocks.Count);
        Assert.True(blocks[0].IsSucceeded);
        Assert.Equal("echo ok", blocks[0].CommandLine);

        Assert.True(blocks[1].IsFailed);
        Assert.Equal(2, blocks[1].ExitCode);
        Assert.Equal("npm test", blocks[1].CommandLine);

        // Toggle collapse on block 2
        Assert.True(store.ToggleCollapse(blocks[1].Id));
        Assert.True(store.FindById(blocks[1].Id)!.IsCollapsed);

        // Find previous failed command from row 30 jumps to block 2 (prompt row 15)
        var prevFailed = store.FindPreviousFailedBlock(30);
        Assert.NotNull(prevFailed);
        Assert.Equal(blocks[1].Id, prevFailed!.Id);
        Assert.Equal(15, prevFailed.PromptRow);

        // Full reset clears all blocks
        store.Clear();
        Assert.False(store.HasBlocks);
    }
}
