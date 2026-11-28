using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// Regression tests verifying Mobile rendering optimizations: lazy legacy Markdown block parsing
/// and diffed PropertyChanged notifications in <see cref="ConversationWorkStep"/>.
/// </summary>
public sealed class MobileRenderingOptimizationTests
{
    [Fact]
    public void Assistant_entry_computes_legacy_blocks_lazily_without_firing_property_changed_on_stream_ticks()
    {
        var entry = new ConversationAssistantEntry("a-lazy");
        var blocksChangedCount = 0;
        entry.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ConversationAssistantEntry.Blocks)) blocksChangedCount++;
        };

        for (var i = 0; i < 40; i++)
        {
            entry.Text += $"Chunk {i}\n\n";
        }

        // MobileMarkdownView renders Text directly; streaming ticks must NOT trigger Blocks notifications.
        Assert.Equal(0, blocksChangedCount);

        // Accessing Blocks lazily parses the latest Text on demand.
        var blocks = entry.Blocks;
        Assert.NotEmpty(blocks);
    }

    [Fact]
    public void Conversation_work_step_suppresses_redundant_property_changed_storms_on_noop_tool_updates()
    {
        var tool = new ConversationTool("t1")
        {
            Title = "Read Program.cs",
            Kind = "read",
            Status = "in_progress",
            Path = "src/Program.cs",
        };
        var step = ConversationWorkStep.CreateTool(tool);

        var notifications = new List<string?>();
        step.PropertyChanged += (_, e) => notifications.Add(e.PropertyName);

        // Identical tool state -> zero PropertyChanged notifications (and never spurious ExpandedDetail).
        step.NotifyToolUpdated();
        Assert.Empty(notifications);

        // Completing the tool fires ONLY the actually changed properties.
        tool.Status = "completed";
        step.NotifyToolUpdated();
        Assert.Contains(nameof(ConversationWorkStep.IsRunning), notifications);
        Assert.Contains(nameof(ConversationWorkStep.IsCompleted), notifications);
        Assert.DoesNotContain(nameof(ConversationWorkStep.ExpandedDetail), notifications);
    }

    [Fact]
    public void Mobile_timeline_supports_acp_v2_interleaved_blocks_incremental_deltas_gap_resync_and_v1_fallback()
    {
        var host = new RemoteHost("h1", "Mac", HostLink.Lan, isPaired: true);
        var project = new RemoteProject(host, "p1", "Octopus", "~/code/Octopus");
        var session = new RemoteSession(project, "item-v2", SessionKind.Agent, "OpenCode") { IsGui = true };
        using var conv = new StubConversation(session);
        var timeline = conv.Timeline;

        // 1. ACP 2.0 snapshot renders chronological interleaved Segments (Thought, Markdown, Tool, Image, Markdown, Notice, Unknown).
        var snapResult = timeline.ApplySnapshot(new AcpSnapshotMessage
        {
            ItemId = "item-v2",
            ProtocolVersion = AcpProtocolVersions.V2,
            Sequence = 1,
            State = AcpStates.Working,
            Entries =
            [
                new AcpEntryMessage
                {
                    Id = "a1",
                    Kind = AcpEntryKinds.Assistant,
                    IsStreaming = true,
                    Text = "Initial ",
                    Tools = [new AcpToolMessage { Id = "t1", Kind = "read", Title = "Read Foo.cs", Status = "completed" }],
                    Blocks =
                    [
                        new AcpBlockMessage { Id = "th1", Kind = AcpBlockKinds.Thought, Text = "Inspecting...", IsStreaming = false },
                        new AcpBlockMessage { Id = "md1", Kind = AcpBlockKinds.Markdown, Text = "Checking Foo.cs first.", IsStreaming = false },
                        new AcpBlockMessage { Id = "tl1", Kind = AcpBlockKinds.Tool, ToolId = "t1", IsStreaming = false },
                        new AcpBlockMessage { Id = "img1", Kind = AcpBlockKinds.Image, Image = new AcpImageMessage { Id = "img-1", Status = "done", FilePath = "out.png", Prompt = "Diagram" } },
                        new AcpBlockMessage { Id = "md2", Kind = AcpBlockKinds.Markdown, Text = "Initial ", IsStreaming = true },
                        new AcpBlockMessage { Id = "nt1", Kind = AcpBlockKinds.Notice, NoticeKind = AcpNoticeKinds.Compaction, Text = "Context compacted" },
                        new AcpBlockMessage { Id = "future", Kind = "unknown_future_block_v3", Text = null },
                    ],
                },
            ],
        });

        Assert.Equal(ConversationUpdateResult.Applied, snapResult);
        Assert.Equal(AcpProtocolVersions.V2, timeline.ProtocolVersion);

        var entry = Assert.IsType<ConversationAssistantEntry>(Assert.Single(conv.Entries));
        Assert.True(entry.UsesInterleavedSegments);
        Assert.False(entry.ShowLegacyWorkArea);
        Assert.False(entry.ShowLegacyText);
        Assert.Equal(6, entry.Segments.Count);
        Assert.IsType<ConversationWorkClusterSegment>(entry.Segments[0]);
        Assert.Equal("Checking Foo.cs first.", Assert.IsType<ConversationMarkdownSegment>(entry.Segments[1]).Text);
        Assert.IsType<ConversationWorkClusterSegment>(entry.Segments[2]);
        Assert.Equal("out.png", Assert.IsType<ConversationImageSegment>(entry.Segments[3]).DisplayLabel);
        var tailMd = Assert.IsType<ConversationMarkdownSegment>(entry.Segments[4]);
        Assert.Equal("Initial ", tailMd.Text);
        Assert.Equal("Context compacted", Assert.IsType<ConversationNoticeSegment>(entry.Segments[5]).Text);

        // 2. Incremental BlockDelta appends directly into md2 in O(1) without touching earlier segments.
        var deltaResult = timeline.Apply(new AcpUpdateMessage
        {
            ItemId = "item-v2",
            Sequence = 2,
            BlockDeltas =
            [
                new AcpBlockDeltaMessage
                {
                    EntryId = "a1",
                    BlockId = "md2",
                    Kind = AcpBlockKinds.Markdown,
                    AppendText = "streamed suffix!",
                    IsStreaming = false,
                },
            ],
        });
        Assert.Equal(ConversationUpdateResult.Applied, deltaResult);
        Assert.Same(tailMd, entry.Segments[4]);
        Assert.Equal("Initial streamed suffix!", tailMd.Text);
        Assert.False(tailMd.IsStreaming);

        // 3. Delta referencing an unknown EntryId triggers Gap so the mobile app re-attaches for a fresh snapshot.
        var gapResult = timeline.Apply(new AcpUpdateMessage
        {
            ItemId = "item-v2",
            Sequence = 3,
            BlockDeltas =
            [
                new AcpBlockDeltaMessage { EntryId = "missing-entry", BlockId = "b9", Kind = AcpBlockKinds.Markdown, AppendText = "x" },
            ],
        });
        Assert.Equal(ConversationUpdateResult.Gap, gapResult);
        Assert.False(timeline.HasSnapshot);

        // 4. Legacy 1.x host snapshot (ProtocolVersion == 0, Blocks == null) falls back seamlessly to v1 layout.
        var v1Result = timeline.ApplySnapshot(new AcpSnapshotMessage
        {
            ItemId = "item-v2",
            ProtocolVersion = 0,
            Sequence = 10,
            State = AcpStates.Ready,
            Entries =
            [
                new AcpEntryMessage
                {
                    Id = "a1",
                    Kind = AcpEntryKinds.Assistant,
                    IsStreaming = false,
                    Thought = "Old host thought",
                    Text = "Old host reply",
                    Tools = [new AcpToolMessage { Id = "t1", Kind = "read", Title = "Read Foo.cs", Status = "completed" }],
                    Blocks = null,
                },
            ],
        });
        Assert.Equal(ConversationUpdateResult.Applied, v1Result);
        Assert.Equal(AcpProtocolVersions.V1, timeline.ProtocolVersion);
        Assert.False(entry.UsesInterleavedSegments);
        Assert.True(entry.ShowLegacyWorkArea);
        Assert.True(entry.ShowLegacyText);
        Assert.Equal("Old host reply", entry.Text);
    }

    private sealed class StubConversation(RemoteSession session) : RemoteConversation(session)
    {
        public override Task SendAsync(string text, IReadOnlyList<string>? attachments = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public override Task CancelAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public override Task RespondAsync(ConversationPermissionEntry card, string optionId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public override Task AnswerAsync(ConversationQuestionEntry card, IReadOnlyDictionary<string, IReadOnlyList<string>> answers, IReadOnlyDictionary<string, string> freeText, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public override Task SetOptionAsync(ConversationOptionKind kind, string value, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
