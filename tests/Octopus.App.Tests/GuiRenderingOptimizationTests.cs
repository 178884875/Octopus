using System.Buffers.Binary;
using System.IO.Compression;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Regression tests for Scheme A chronological interleaved block ordering, single-queue event ordering,
/// TurnEpoch cancellation isolation, lazy memory optimizations, and non-reshuffling WorkTicker ordering.
/// </summary>
public sealed class GuiRenderingOptimizationTests
{
    private static readonly string TinyPngBase64 = Convert.ToBase64String(CreateSolidPngBytes(2, 2));

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 4000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            if (predicate()) return;
            await Task.Delay(15);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(predicate(), $"Condition did not become true within {timeoutMs} ms.");
    }

    private static (AgentGuiTabView View, AgentGuiTabViewModel Vm, Window Window, FakeAcpSessionFactory Factory, string TempDir)
        CreateMountedTab(Action<FakeAcpSession> configureSession)
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-gui-opt-").FullName;
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);
        fakeFactory.ConfigureNext = configureSession;

        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(tempDir, "gui-opt-test");
        var opener = AppHost.Get<IItemOpener>();
        var registry = AppHost.Get<ITabContentRegistry>();
        var item = opener.OpenAgent("opencode")!;
        var view = Assert.IsType<AgentGuiTabView>(registry.GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 720, Content = view };
        window.Show();
        return (view, vm, window, fakeFactory, tempDir);
    }

    [AvaloniaFact]
    public async Task SchemeA_preserves_exact_interleaved_chronological_order_across_decision_cards_tools_text_and_images()
    {
        var (view, vm, window, _, tempDir) = CreateMountedTab(session =>
        {
            session.PromptHandler = async (s, _, _, ct) =>
            {
                s.Emit(new AcpTextDeltaEvent("reasoning", "Analyzing architecture...", "th-1"));
                s.Emit(new AcpTextDeltaEvent("assistant", "First, I will inspect Program.cs.", "msg-1"));
                s.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                {
                    ToolCallId = "read-1",
                    Kind = "read",
                    Title = "Read Program.cs",
                    Status = "completed",
                }));

                await s.Callbacks.OnPermissionRequest!(new AcpPermissionRequest
                {
                    RequestId = "plan-1",
                    SessionId = s.SessionId!,
                    IsPlanApproval = true,
                    PlanMarkdown = "## Plan\n- Step 1",
                    ToolCall = new AcpToolCallUpdate { ToolCallId = "exit-plan", Title = "Approve plan" },
                    Options = [new AcpPermissionOption { OptionId = "approve", Name = "Approve", Kind = "allow_once" }],
                }, ct);

                s.Emit(new AcpTextDeltaEvent("reasoning", "Applying approved edits...", "th-2"));
                s.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                {
                    ToolCallId = "edit-1",
                    Kind = "edit",
                    Title = "Edit Program.cs",
                    Status = "completed",
                    Diffs = [new AcpToolDiff { Path = "Program.cs", OldText = "a", NewText = "b" }],
                }));
                s.Emit(new AcpImageEvent(new AcpImageContent { Base64Data = TinyPngBase64, MimeType = "image/png" }, "img-1"));
                s.Emit(new AcpTextDeltaEvent("assistant", "All edits applied cleanly.", "msg-2"));

                return new AcpPromptResult { StopReason = "end_turn" };
            };
        });

        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
            vm.InputText = "Plan and edit";
            var sendTask = vm.SendPromptAsync();

            await WaitUntilAsync(() => vm.Timeline.OfType<PlanApprovalCardItem>().Any());
            var planCard = vm.Timeline.OfType<PlanApprovalCardItem>().Single();
            planCard.Actions[0].ChooseCommand.Execute(null);
            await sendTask;

            // Timeline order: [UserTurn, AssistantTurn #1 (pre-plan), PlanApprovalCard, AssistantTurn #2 (post-plan)]
            Assert.Equal(4, vm.Timeline.Count);
            Assert.IsType<UserTurnItem>(vm.Timeline[0]);
            var preTurn = Assert.IsType<AssistantTurnItem>(vm.Timeline[1]);
            Assert.Same(planCard, vm.Timeline[2]);
            var postTurn = Assert.IsType<AssistantTurnItem>(vm.Timeline[3]);

            // Pre-plan segments stay strictly in arrival order: [WorkCluster(Thought1), Markdown(Text1), WorkCluster(Tool1)]
            Assert.Equal(3, preTurn.Segments.Count);
            var preCluster0 = Assert.IsType<WorkClusterSegment>(preTurn.Segments[0]);
            Assert.Single(preCluster0.Steps);
            Assert.True(preCluster0.Steps[0].IsThought);

            var preMd = Assert.IsType<MarkdownSegment>(preTurn.Segments[1]);
            Assert.Equal("First, I will inspect Program.cs.", preMd.Block.Text);

            var preCluster2 = Assert.IsType<WorkClusterSegment>(preTurn.Segments[2]);
            Assert.Single(preCluster2.Steps);
            Assert.Equal("read-1", preCluster2.Steps[0].Tool?.ToolCallId);

            // Post-plan segments stay strictly BELOW PlanApprovalCard: [WorkCluster(Thought2, Tool2), ImageSegment, Markdown(Text2)]
            Assert.Equal(3, postTurn.Segments.Count);
            var postCluster = Assert.IsType<WorkClusterSegment>(postTurn.Segments[0]);
            Assert.Equal(2, postCluster.Steps.Count);
            Assert.True(postCluster.Steps[0].IsThought);
            Assert.Equal("edit-1", postCluster.Steps[1].Tool?.ToolCallId);

            var postImg = Assert.IsType<ImageSegment>(postTurn.Segments[1]);
            Assert.Single(postImg.Images);

            var postMd = Assert.IsType<MarkdownSegment>(postTurn.Segments[2]);
            Assert.Equal("All edits applied cleanly.", postMd.Block.Text);

            // HostConversations projects pre-tool prose without duplicating text on Mobile / remote mirrors.
            var remotePre = HostConversations.ToEntry(preTurn);
            Assert.NotNull(remotePre);
            Assert.Equal("First, I will inspect Program.cs.", remotePre!.Text);
            Assert.Null(remotePre.Notes);
        }
        finally
        {
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Single_ordered_queue_prevents_text_after_tool_from_flushing_before_tool()
    {
        var (view, vm, window, _, tempDir) = CreateMountedTab(session =>
        {
            session.PromptHandler = async (s, _, _, _) =>
            {
                // Emit Text(1) -> Tool(A) -> Text(2) synchronously on a background thread BEFORE the UI dispatcher wakes up.
                await Task.Run(() =>
                {
                    s.Emit(new AcpTextDeltaEvent("assistant", "Before tool.", "m-before"));
                    s.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                    {
                        ToolCallId = "race-tool-1",
                        Kind = "read",
                        Title = "Read Target.cs",
                        Status = "completed",
                    }));
                    s.Emit(new AcpTextDeltaEvent("assistant", "After tool.", "m-after"));
                });
                return new AcpPromptResult { StopReason = "end_turn" };
            };
        });

        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
            vm.InputText = "Race test";
            await vm.SendPromptAsync();

            var turn = Assert.Single(vm.Timeline.OfType<AssistantTurnItem>());
            Assert.Equal(3, turn.Segments.Count);
            var mdBefore = Assert.IsType<MarkdownSegment>(turn.Segments[0]);
            var cluster = Assert.IsType<WorkClusterSegment>(turn.Segments[1]);
            var mdAfter = Assert.IsType<MarkdownSegment>(turn.Segments[2]);

            Assert.Equal("Before tool.", mdBefore.Block.Text);
            Assert.Equal("race-tool-1", Assert.Single(cluster.Steps).Tool?.ToolCallId);
            Assert.Equal("After tool.", mdAfter.Block.Text);
        }
        finally
        {
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Cancelled_turn_epoch_drops_late_zombie_events_and_isolates_next_turn()
    {
        var turnCount = 0;
        var turn1Started = new TaskCompletionSource();
        FakeAcpSession? capturedSession = null;

        var (view, vm, window, _, tempDir) = CreateMountedTab(session =>
        {
            capturedSession = session;
            session.PromptHandler = async (s, prompt, _, ct) =>
            {
                var n = Interlocked.Increment(ref turnCount);
                if (n == 1)
                {
                    s.Emit(new AcpTextDeltaEvent("assistant", "Turn 1 partial", "t1"));
                    turn1Started.TrySetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                }

                s.Emit(new AcpTextDeltaEvent("assistant", $"Clean reply for {prompt}", "t2"));
                return new AcpPromptResult { StopReason = "end_turn" };
            };
        });

        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);

            vm.InputText = "First cancelled turn";
            var turn1Task = vm.SendPromptAsync();
            await turn1Started.Task;
            await WaitUntilAsync(() => vm.Timeline.OfType<AssistantTurnItem>().Any(t => t.MarkdownText.Contains("Turn 1 partial")));

            // Double-click Stop forces immediate local cancellation of Turn 1.
            var cancel1 = vm.CancelTurnAsync();
            var cancel2 = vm.CancelTurnAsync();
            await Task.WhenAll(cancel1, cancel2, turn1Task);

            // Emit late zombie events from the cancelled Turn 1 after cancellation settled.
            capturedSession!.Emit(new AcpTextDeltaEvent("assistant", "ZOMBIE_TEXT", "t1-late"));
            capturedSession.Emit(new AcpToolCallEvent(new AcpToolCallUpdate { ToolCallId = "zombie-tool", Kind = "read", Title = "Zombie", Status = "in_progress" }));
            await Task.Delay(60);
            Dispatcher.UIThread.RunJobs();

            // Must NOT spawn an orphan streaming turn or pollute Turn 1.
            var turnsAfterCancel = vm.Timeline.OfType<AssistantTurnItem>().ToList();
            Assert.Single(turnsAfterCancel);
            Assert.False(turnsAfterCancel[0].IsStreaming);
            Assert.DoesNotContain("ZOMBIE_TEXT", turnsAfterCancel[0].MarkdownText);
            Assert.Empty(turnsAfterCancel[0].ToolCalls);

            // Next turn starts cleanly with fresh epoch.
            vm.InputText = "Second turn";
            await vm.SendPromptAsync();

            var turnsAfterSecond = vm.Timeline.OfType<AssistantTurnItem>().ToList();
            Assert.Equal(2, turnsAfterSecond.Count);
            Assert.False(turnsAfterSecond[1].IsStreaming);
            Assert.Equal("Clean reply for Second turn", turnsAfterSecond[1].MarkdownText);
        }
        finally
        {
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public void Memory_optimizations_lazy_diff_lines_thought_buffer_user_clamp_and_bounded_image_decode()
    {
        // 1. ToolCallItemViewModel: lazy DiffLines keeps 0 DiffLineViewModels allocated while collapsed.
        var tool = new ToolCallItemViewModel("tc-lazy-diff");
        tool.Apply(new AcpToolCallUpdate
        {
            ToolCallId = "tc-lazy-diff",
            Kind = "edit",
            Status = "completed",
            Diffs = [new AcpToolDiff { Path = "Foo.cs", OldText = "old1\nkeep", NewText = "new1\nnew2\nkeep" }],
        });
        Assert.True(tool.HasDiff);
        Assert.Equal("+2 -1", tool.DiffStatsText);
        Assert.Empty(tool.DiffLines); // Collapsed -> zero DiffLineViewModel allocations!

        tool.IsExpanded = true;
        Assert.NotEmpty(tool.DiffLines); // Expanded -> materialized on demand!

        tool.IsExpanded = false;
        Assert.Empty(tool.DiffLines); // Collapsed again -> released!

        // 2. WorkStepViewModel: streaming thought while collapsed updates live preview and materializes full text on demand.
        var thought = WorkStepViewModel.CreateThought("Line 1 reasoning\n", "th-mem", isActive: true);
        thought.AppendThought("Line 2 latest insight");
        Assert.True(thought.CanExpand);
        Assert.Equal("Line 2 latest insight", thought.Target);
        Assert.Equal("Line 1 reasoning\nLine 2 latest insight", thought.ThoughtText);

        // 3. UserTurnItem: huge pasted prompt bounds collapsed VisibleText while preserving full DisplayText on expand.
        var hugePrompt = string.Join("\n", Enumerable.Range(1, 120).Select(i => $"Log line {i}: " + new string('x', 40)));
        var userTurn = new UserTurnItem(hugePrompt);
        Assert.Equal(hugePrompt, userTurn.DisplayText);
        Assert.True(userTurn.VisibleText.Length < 1700);
        userTurn.IsExpanded = true;
        Assert.Equal(hugePrompt, userTurn.VisibleText);

        // 4. ImageGenerationItemViewModel: caps decoded width <= MaxDecodeWidthPx and replaces/disposes old preview cleanly.
        var largePngBytes = CreateSolidPngBytes(1200, 600);
        using var imgVm = new ImageGenerationItemViewModel("img-mem");
        imgVm.ApplyDirectImage(new AcpImageContent
        {
            Base64Data = Convert.ToBase64String(largePngBytes),
            MimeType = "image/png",
        });
        var firstBmp = Assert.IsType<Bitmap>(imgVm.Source);
        Assert.True(firstBmp.PixelSize.Width <= ImageGenerationItemViewModel.MaxDecodeWidthPx);

        // Replacing with a second preview updates Source without accumulating bitmaps.
        imgVm.ApplyDirectImage(new AcpImageContent
        {
            Base64Data = TinyPngBase64,
            MimeType = "image/png",
        });
        var secondBmp = Assert.IsType<Bitmap>(imgVm.Source);
        Assert.NotSame(firstBmp, secondBmp);
    }

    [AvaloniaFact]
    public void WorkTicker_keeps_strict_chronological_order_when_parallel_tools_complete_out_of_order()
    {
        var toolA = new ToolCallItemViewModel("a");
        toolA.Apply(new AcpToolCallUpdate { ToolCallId = "a", Kind = "execute", Title = "Task A", Status = "in_progress" });
        var toolB = new ToolCallItemViewModel("b");
        toolB.Apply(new AcpToolCallUpdate { ToolCallId = "b", Kind = "execute", Title = "Task B", Status = "in_progress" });

        var steps = new List<WorkStepViewModel>
        {
            WorkStepViewModel.CreateTool(toolA),
            WorkStepViewModel.CreateTool(toolB),
        };
        var ticker = new WorkTickerViewModel();
        ticker.Sync(steps);
        Assert.Equal("Task A", ticker.Line0.Target);
        Assert.Equal("Task B", ticker.Line1.Target);

        // Tool B finishes BEFORE Tool A -> must NOT reshuffle Task B above Task A!
        toolB.Apply(new AcpToolCallUpdate { ToolCallId = "b", Status = "completed", ExitCode = 0 });
        steps[1].NotifyToolUpdated();
        ticker.Sync(steps);
        Assert.Equal("Task A", ticker.Line0.Target);
        Assert.True(ticker.Line0.IsRunning);
        Assert.Equal("Task B", ticker.Line1.Target);
        Assert.False(ticker.Line1.IsRunning);
    }

    /// <summary>Creates a valid minimal uncompressed RGBA PNG of arbitrary dimensions for offline bitmap tests.</summary>
    private static byte[] CreateSolidPngBytes(int width, int height)
    {
        using var ms = new MemoryStream();
        ms.Write([137, 80, 78, 71, 13, 10, 26, 10]);

        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // RGBA
        WriteChunk(ms, "IHDR"u8, ihdr);

        using var rawScanlines = new MemoryStream();
        var row = new byte[1 + width * 4];
        for (var x = 0; x < width; x++)
        {
            row[1 + x * 4 + 0] = 64;
            row[1 + x * 4 + 1] = 140;
            row[1 + x * 4 + 2] = 255;
            row[1 + x * 4 + 3] = 255;
        }
        for (var y = 0; y < height; y++) rawScanlines.Write(row);

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            rawScanlines.Position = 0;
            rawScanlines.CopyTo(zlib);
        }
        WriteChunk(ms, "IDAT"u8, compressed.ToArray());
        WriteChunk(ms, "IEND"u8, []);
        return ms.ToArray();
    }

    private static void WriteChunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        stream.Write(len);
        stream.Write(type);
        stream.Write(data);

        var crc = Crc32(type, data);
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        stream.Write(crcBytes);
    }

    private static uint Crc32(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFF_FFFFu;
        for (var i = 0; i < type.Length; i++) crc = UpdateCrc(crc, type[i]);
        for (var i = 0; i < data.Length; i++) crc = UpdateCrc(crc, data[i]);
        return crc ^ 0xFFFF_FFFF;
    }

    private static uint UpdateCrc(uint crc, byte b)
    {
        crc ^= b;
        for (var k = 0; k < 8; k++)
        {
            crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB8_8320u : crc >> 1;
        }
        return crc;
    }
}
