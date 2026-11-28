using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.Activity;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Remote.Client;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Octopus.Storage;
using Octopus.Terminal;
using Octopus.Terminal.Avalonia;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// End-to-end ACP 2.0 protocol and 1.x backwards/forwards compatibility tests:
/// verifies simultaneous 2.0 + 1.x peers attached to the same 2.0 host, incremental BlockDeltas streaming,
/// transparent v1 downgrade without leaking v2-only fields, 1.x host -> 2.0 client fallback, and unknown future blocks.
/// </summary>
public sealed class AcpV2CompatibilityTests
{
    private static readonly HelloMessage HostV2Hello = new()
    {
        AppVersion = "2.0-test",
        Capabilities = [RemoteMethods.CapabilityWorkspace, RemoteMethods.CapabilityAcpGui, RemoteMethods.CapabilityAcpV2],
        TerminalBuild = "build-1",
    };

    private static readonly HelloMessage ClientV2Hello = new()
    {
        AppVersion = "2.0-client",
        Capabilities = [RemoteMethods.CapabilityWorkspace, RemoteMethods.CapabilityAcpGui, RemoteMethods.CapabilityAcpV2],
        TerminalBuild = "build-1",
    };

    private static readonly HelloMessage ClientV1Hello = new()
    {
        AppVersion = "1.0-legacy-client",
        Capabilities = [RemoteMethods.CapabilityWorkspace, RemoteMethods.CapabilityAcpGui],
        TerminalBuild = "build-1",
    };

    private sealed class HostSide : IAsyncDisposable
    {
        public DeviceIdentity Identity { get; } = DeviceIdentity.Create();
        public PairedPeerStore Devices { get; } = new(null);
        public HostWorkspace Workspace { get; }
        public RemoteHostService Service { get; }
        public IProjectService Projects { get; } = AppHost.Get<IProjectService>();
        public ITabContentRegistry Tabs { get; } = AppHost.Get<ITabContentRegistry>();

        public HostSide()
        {
            Workspace = new HostWorkspace(Projects, AppHost.Get<IItemLaunchService>(), AppHost.Get<ITerminalConnectionFactory>(), AppHost.Get<TerminalSessionRegistry>(), Tabs,
                AppHost.Get<IItemActivityService>(), AppHost.Get<IAgentCatalog>(), AppHost.Get<IAgentScanner>(), AppHost.Get<ISettingsStore>(), AppHost.Get<IShellResolver>(),
                AppHost.Get<Octopus.FileSystem.IFileTreeService>(), AppHost.Get<Octopus.Git.IGitService>(), AppHost.Get<Octopus.App.Common.PathComparer>());
            Service = new RemoteHostService(Identity, () => new DeviceDescription("Studio", DeviceKind.Desktop), Devices, Workspace, HostV2Hello);
        }

        public async ValueTask DisposeAsync()
        {
            await Service.DisposeAsync();
            Workspace.Dispose();
            Identity.Dispose();
        }
    }

    private static async Task<T> Wait<T>(Task<T> task, int milliseconds = 8000)
    {
        var end = Environment.TickCount64 + milliseconds;
        while (!task.IsCompleted && Environment.TickCount64 < end)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        Assert.True(task.IsCompleted, "The operation did not finish in time.");
        return await task;
    }

    private static Task Wait(Task task, int milliseconds = 8000) =>
        Wait(task.ContinueWith(t => { t.GetAwaiter().GetResult(); return true; }), milliseconds);

    private static async Task Until(Func<bool> done, string what, int milliseconds = 8000)
    {
        var end = Environment.TickCount64 + milliseconds;
        while (!done() && Environment.TickCount64 < end)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        Assert.True(done(), what);
    }

    private static async Task<RemoteHostClient> Connect(HostSide host, DeviceIdentity device, string name, HelloMessage hello)
    {
        var (a, b) = InMemoryTransport.CreatePair();
        _ = host.Service.ServeAsync(b);
        return await Wait(RemoteHostClient.ConnectAsync(a, device, new DeviceDescription(name, DeviceKind.Phone), PeerExpectation.Paired(host.Identity.PublicKey), hello));
    }

    [AvaloniaFact]
    public async Task Host_v2_serves_blocks_and_incremental_deltas_to_v2_peer_while_downgrading_simultaneously_for_v1_peer()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-acpv2-").FullName;
        var streamGate1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var streamGate2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        fakeFactory.ConfigureNext = session =>
        {
            session.PromptHandler = async (s, _, _, _) =>
            {
                s.Emit(new AcpTextDeltaEvent("reasoning", "Checking layout...", "th-1"));
                s.Emit(new AcpTextDeltaEvent("assistant", "Step 1 prose.", "md-1"));
                s.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                {
                    ToolCallId = "read-1",
                    Kind = "read",
                    Title = "Read App.cs",
                    Status = "completed",
                }));
                s.Emit(new AcpTextDeltaEvent("assistant", "Hello ", "md-2"));
                await streamGate1.Task;
                s.Emit(new AcpTextDeltaEvent("assistant", "world from v2!", "md-2"));
                await streamGate2.Task;
                return new AcpPromptResult { StopReason = "end_turn" };
            };
        };

        await using var host = new HostSide();
        var project = host.Projects.AddProject(tempDir, "acpv2-proj");
        var item = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "opencode", Title = "ACP2", Surface = AgentSurface.Gui };
        host.Projects.AddItem(project, item, activate: false);

        using var v2Device = DeviceIdentity.Create();
        using var v1Device = DeviceIdentity.Create();
        host.Devices.Add(v2Device.PublicKey, new DeviceDescription("iPad-v2", DeviceKind.Phone));
        host.Devices.Add(v1Device.PublicKey, new DeviceDescription("iPhone-v1", DeviceKind.Phone));

        await using var v2Client = await Connect(host, v2Device, "iPad-v2", ClientV2Hello);
        await using var v1Client = await Connect(host, v1Device, "iPhone-v1", ClientV1Hello);

        Assert.True(v2Client.SupportsAcpGui);
        Assert.True(v2Client.SupportsAcpV2);
        Assert.True(v1Client.SupportsAcpGui);
        Assert.False(v1Client.SupportsAcpV2);

        var v2Updates = new List<AcpUpdateMessage>();
        var v1Updates = new List<AcpUpdateMessage>();
        v2Client.AcpUpdated += u => { lock (v2Updates) v2Updates.Add(u); };
        v1Client.AcpUpdated += u => { lock (v1Updates) v1Updates.Add(u); };

        var v2Snap = await Wait(v2Client.AttachConversationAsync(item.Id));
        var v1Snap = await Wait(v1Client.AttachConversationAsync(item.Id));

        Assert.Equal(AcpProtocolVersions.V2, v2Snap.ProtocolVersion);
        Assert.Equal(AcpProtocolVersions.V1, v1Snap.ProtocolVersion);

        // Wait until the host's ACP session finishes connecting and reports Ready.
        await Until(() =>
        {
            if (v2Snap.State == AcpStates.Ready) return true;
            lock (v2Updates) return v2Updates.Any(u => u.State == AcpStates.Ready);
        }, "host conversation becomes ready");

        // Clear connection-phase updates so subsequent assertions strictly observe the prompt turn.
        lock (v2Updates) v2Updates.Clear();
        lock (v1Updates) v1Updates.Clear();

        // Start a prompt from the v2 client.
        await Wait(v2Client.SendPromptAsync(item.Id, "Run v2 test"));

        // Wait until first streaming chunk ("Hello ") arrives at both peers.
        await Until(() =>
        {
            lock (v2Updates)
            {
                return v2Updates.Any(u => u.Upserts.Any(e => e.Kind == AcpEntryKinds.Assistant && e.Blocks is { Count: >= 4 }))
                    || v2Updates.Any(u => u.BlockDeltas is { Count: > 0 });
            }
        }, "v2 peer receives initial chronological blocks");

        // Release second streaming chunk ("world from v2!") -> pure monotonic append on md-2!
        streamGate1.TrySetResult();

        await Until(() =>
        {
            lock (v2Updates)
            {
                return v2Updates.Any(u => u.BlockDeltas is { Count: > 0 } deltas
                    && deltas.Any(d => d.AppendText?.Contains("world from v2!") == true));
            }
        }, "v2 peer receives incremental BlockDelta for pure text append");

        await Until(() =>
        {
            lock (v1Updates)
            {
                return v1Updates.Any(u => u.Upserts.Any(e => e.Kind == AcpEntryKinds.Assistant && e.Text?.Contains("Hello world from v2!") == true));
            }
        }, "v1 peer still receives full v1 Upsert with updated text via transparent downgrade");

        // Release completion and wait until the assistant turn finishes streaming and returns to Ready.
        streamGate2.TrySetResult();
        await Until(() =>
        {
            lock (v2Updates)
            {
                return v2Updates.Any(u => u.State == AcpStates.Ready)
                    && v2Updates.Any(u => u.Upserts.Any(e => e.Kind == AcpEntryKinds.Assistant && !e.IsStreaming));
            }
        }, "turn completes on v2");
        await Until(() =>
        {
            lock (v1Updates)
            {
                return v1Updates.Any(u => u.State == AcpStates.Ready)
                    && v1Updates.Any(u => u.Upserts.Any(e => e.Kind == AcpEntryKinds.Assistant && !e.IsStreaming));
            }
        }, "turn completes on v1");

        // Verify strict wire guarantees for BOTH peers:
        lock (v1Updates)
        {
            // Legacy 1.x peer must NEVER see BlockDeltas or Blocks on any update!
            Assert.All(v1Updates, u =>
            {
                Assert.Null(u.BlockDeltas);
                Assert.All(u.Upserts, e => Assert.Null(e.Blocks));
            });
            var finalV1Assistant = v1Updates
                .SelectMany(u => u.Upserts)
                .Last(e => e.Kind == AcpEntryKinds.Assistant);
            Assert.Equal("Hello world from v2!", finalV1Assistant.Text);
            Assert.Single(finalV1Assistant.Tools!);
            Assert.Single(finalV1Assistant.Notes!);
            Assert.Equal("Step 1 prose.", finalV1Assistant.Notes![0].Text);
        }

        lock (v2Updates)
        {
            // 2.0 peer received at least one pure-delta update (BlockDeltas non-empty, Upserts empty!)
            Assert.Contains(v2Updates, u => u.BlockDeltas is { Count: > 0 } && u.Upserts.Count == 0);
            var finalV2Assistant = v2Updates
                .SelectMany(u => u.Upserts)
                .Last(e => e.Kind == AcpEntryKinds.Assistant);
            Assert.NotNull(finalV2Assistant.Blocks);
            Assert.Equal(
                [AcpBlockKinds.Thought, AcpBlockKinds.Markdown, AcpBlockKinds.Tool, AcpBlockKinds.Markdown],
                finalV2Assistant.Blocks!.Select(b => b.Kind));
            Assert.Equal("Step 1 prose.", finalV2Assistant.Blocks[1].Text);
            Assert.Equal("read-1", finalV2Assistant.Blocks[2].ToolId);
            Assert.Equal("Hello world from v2!", finalV2Assistant.Blocks[3].Text);
        }

        try { Directory.Delete(tempDir, true); } catch (IOException) { }
    }

    [AvaloniaFact]
    public void Remote_desktop_assistant_turn_handles_v2_blocks_deltas_v1_fallback_and_unknown_future_blocks()
    {
        using var turn = new AssistantTurnItem("opencode", "OpenCode", isReplay: false);

        // 1. ACP 2.0 snapshot with interleaved blocks + notice + unknown future block kinds.
        turn.SyncFromRemote(new AcpEntryMessage
        {
            Id = "a-v2",
            Kind = AcpEntryKinds.Assistant,
            IsStreaming = true,
            Tools =
            [
                new AcpToolMessage { Id = "t1", Kind = "read", Title = "Read Foo.cs", Status = "completed" },
            ],
            Blocks =
            [
                new AcpBlockMessage { Id = "th-1", Kind = AcpBlockKinds.Thought, Text = "First thought", IsStreaming = false },
                new AcpBlockMessage { Id = "md-1", Kind = AcpBlockKinds.Markdown, Text = "Pre-tool prose", IsStreaming = false },
                new AcpBlockMessage { Id = "tl-1", Kind = AcpBlockKinds.Tool, ToolId = "t1", IsStreaming = false },
                new AcpBlockMessage { Id = "md-2", Kind = AcpBlockKinds.Markdown, Text = "Streaming ", IsStreaming = true },
                new AcpBlockMessage { Id = "nt-1", Kind = AcpBlockKinds.Notice, NoticeKind = AcpNoticeKinds.Compaction, Text = "Compacted context" },
                new AcpBlockMessage { Id = "future-1", Kind = "future_widget_v3", Text = null }, // ignored gracefully
                new AcpBlockMessage { Id = "future-2", Kind = "future_text_v3", Text = "Fallback text" },
            ],
        });

        Assert.Equal(5, turn.Segments.Count);
        Assert.IsType<WorkClusterSegment>(turn.Segments[0]);
        Assert.Equal("Pre-tool prose", Assert.IsType<MarkdownSegment>(turn.Segments[1]).Block.Text);
        Assert.IsType<WorkClusterSegment>(turn.Segments[2]);
        var streamingMd = Assert.IsType<MarkdownSegment>(turn.Segments[3]);
        Assert.Equal("Streaming ", streamingMd.Block.Text);
        Assert.Equal("Fallback text", Assert.IsType<MarkdownSegment>(turn.Segments[4]).Block.Text);
        Assert.True(turn.HasCompactionNotice);

        // 2. Incremental BlockDelta appends in-place to the existing MarkdownSegment without recreating it.
        var applied = turn.ApplyRemoteBlockDelta(new AcpBlockDeltaMessage
        {
            EntryId = "a-v2",
            BlockId = "md-2",
            Kind = AcpBlockKinds.Markdown,
            AppendText = "delta!",
            IsStreaming = false,
        });
        Assert.True(applied);
        Assert.Same(streamingMd, turn.Segments[3]);
        Assert.Equal("Streaming delta!", streamingMd.Block.Text);

        // 3. Legacy 1.x fallback (Blocks == null) still works cleanly.
        using var legacyTurn = new AssistantTurnItem("opencode", "OpenCode", isReplay: true);
        legacyTurn.SyncFromRemote(new AcpEntryMessage
        {
            Id = "a-v1",
            Kind = AcpEntryKinds.Assistant,
            IsStreaming = false,
            Thought = "Legacy thought",
            Text = "Legacy final answer",
            Tools = [new AcpToolMessage { Id = "t-old", Kind = "execute", Title = "dotnet test", Status = "completed" }],
            Blocks = null,
        });
        Assert.Equal("Legacy thought", legacyTurn.ThoughtText);
        Assert.Equal("Legacy final answer", legacyTurn.MarkdownText);
        Assert.Equal(2, legacyTurn.WorkStepCount);
    }
}
