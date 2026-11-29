using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.Acp.Dialects;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Storage;
using Octopus.Ticker;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>Regression tests for AgentGui issues #38 (Plan zoom), #51 (Impacted files), #48/#49 (Model picker & popovers), and #45 (No runtime flicker).</summary>
public sealed class AgentGuiIssuesTests
{
    [AvaloniaFact]
    public async Task Plan_mode_expand_button_opens_full_height_reader_modal_from_approval_card_and_plan_step()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-plan-zoom-").FullName;
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);

        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(tempDir, "plan-zoom-test");
        var opener = AppHost.Get<IItemOpener>();
        var registry = AppHost.Get<ITabContentRegistry>();

        const string planMarkdown = """
            # Architecture Refactor Plan

            ## Phase 1: Data Layer
            - Consolidate file impact tracking
            - Preserve existing layout

            ## Phase 2: Verification
            - Add headless Avalonia tests
            """;

        fakeFactory.ConfigureNext = session =>
        {
            session.PromptHandler = async (s, _, _, ct) =>
            {
                s.Emit(new AcpPlanEvent(
                    [
                        new AcpPlanEntry { Id = "1", Content = "Consolidate file impact tracking", Status = "completed" },
                        new AcpPlanEntry { Id = "2", Content = "Add headless Avalonia tests", Status = "in_progress" },
                    ],
                    planMarkdown));

                await s.Callbacks.OnPermissionRequest!(new AcpPermissionRequest
                {
                    RequestId = "plan-zoom-1",
                    SessionId = s.SessionId!,
                    IsPlanApproval = true,
                    PlanMarkdown = planMarkdown,
                    Options =
                    [
                        new AcpPermissionOption { OptionId = "approve", Name = "Approve Plan", Kind = "allow_once" },
                    ],
                }, ct);

                s.Emit(new AcpTextDeltaEvent("assistant", "Plan approved and executed.", null));
                return new AcpPromptResult { StopReason = "end_turn" };
            };
        };

        var item = opener.OpenAgent("opencode")!;
        var view = Assert.IsType<AgentGuiTabView>(registry.GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1100, Height = 760, Content = view };
        window.Show();
        try
        {
            vm.EnsureStarted();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
            Assert.False(vm.PlanPreview.IsOpen);
            Assert.Null(vm.ActivePlanPreview);

            vm.InputText = "Draft a refactor plan";
            var sendTask = vm.SendPromptAsync();

            await WaitUntilAsync(() => vm.Timeline.OfType<PlanApprovalCardItem>().Any());
            PumpLayout(window);

            // 1) Click the Expand button directly on the PlanApprovalCardItem in the visual tree.
            var planCard = vm.Timeline.OfType<PlanApprovalCardItem>().Single();
            var expandBtn = view.GetVisualDescendants()
                .OfType<Button>()
                .FirstOrDefault(b => ReferenceEquals(b.DataContext, planCard)
                    && b.Classes.Contains("textLink")
                    && b.Classes.Contains("accent"));
            Assert.NotNull(expandBtn);

            expandBtn!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpLayout(window);

            Assert.True(vm.PlanPreview.IsOpen);
            Assert.Same(vm.PlanPreview, vm.ActivePlanPreview);
            Assert.Contains("Architecture Refactor Plan", vm.PlanPreview.Markdown);
            Assert.Contains("Phase 2: Verification", vm.PlanPreview.Markdown);
            Assert.True(vm.PlanPreview.HasMeta);

            var modal = view.FindControl<Border>("PlanPreviewModal");
            Assert.NotNull(modal);
            Assert.True(modal!.IsVisible);

            // 2) Escape closes the zoomed Plan Document Reader modal cleanly.
            view.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Escape,
            });
            PumpLayout(window);
            Assert.False(vm.PlanPreview.IsOpen);
            Assert.Null(vm.ActivePlanPreview);
            Assert.False(modal.IsVisible);

            // Approve plan and complete turn.
            planCard.Actions[0].ChooseCommand.Execute(null);
            await sendTask;
            PumpLayout(window);

            // 3) Expand the Work Area -> Plan WorkStepViewModel -> open Plan Reader from the plan step too.
            // Pre-approval plan sits in the turn strictly above PlanApprovalCardItem; post-approval reply sits below it.
            var assistantTurns = vm.Timeline.OfType<AssistantTurnItem>().ToList();
            Assert.True(assistantTurns.Count >= 1);
            var turn = assistantTurns.First(t => t.HasPlan);
            Assert.True(vm.Timeline.IndexOf(turn) < vm.Timeline.IndexOf(planCard));
            turn.ToggleWorkExpandedCommand.Execute(null);
            var planStep = Assert.Single(turn.ExpandedWorkSteps!, s => s.IsPlan);
            Assert.True(planStep.HasPlanContent);
            Assert.Contains("- [x] Consolidate file impact tracking", planStep.CopyablePlanMarkdown);
            Assert.Contains("Architecture Refactor Plan", planStep.CopyablePlanMarkdown);

            planStep.ToggleExpandedCommand.Execute(null);
            PumpLayout(window);

            var stepExpandBtn = view.GetVisualDescendants()
                .OfType<Button>()
                .FirstOrDefault(b => ReferenceEquals(b.DataContext, planStep)
                    && b.Classes.Contains("textLink")
                    && b.Classes.Contains("accent"));
            Assert.NotNull(stepExpandBtn);

            stepExpandBtn!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpLayout(window);

            Assert.True(vm.PlanPreview.IsOpen);
            Assert.Contains("Consolidate file impact tracking", vm.PlanPreview.Markdown);
            Assert.Contains("Architecture Refactor Plan", vm.PlanPreview.Markdown);

            vm.PlanPreview.CloseCommand.Execute(null);
            Assert.False(vm.PlanPreview.IsOpen);
        }
        finally
        {
            fakeFactory.ConfigureNext = null;
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Impacted_files_overview_aggregates_deduplicates_tracks_status_stats_agents_and_opens_file_or_diff()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-impacted-files-").FullName;
        var srcDir = Path.Combine(tempDir, "src");
        Directory.CreateDirectory(srcDir);
        var createdFile = Path.Combine(srcDir, "Created.cs");
        var modifiedFile = Path.Combine(srcDir, "Modified.cs");
        var childFile = Path.Combine(srcDir, "ChildEdited.cs");
        await File.WriteAllTextAsync(createdFile, "a\nb2\nc\nd");
        await File.WriteAllTextAsync(modifiedFile, "new1\nnew2\nnew3");
        await File.WriteAllTextAsync(childFile, "line1\nline2\nline3\nline4");

        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);

        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(tempDir, "impacted-files-test");
        var opener = AppHost.Get<IItemOpener>();
        var registry = AppHost.Get<ITabContentRegistry>();

        fakeFactory.ConfigureNext = session =>
        {
            session.PromptHandler = (s, prompt, _, _) =>
            {
                if (prompt == "Make changes")
                {
                    // 1) Create src/Created.cs (+3 -0)
                    s.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                    {
                        ToolCallId = "tc-create-1",
                        Name = "write_file",
                        Kind = "edit",
                        Title = "Create src/Created.cs",
                        Status = "in_progress",
                        Diffs = [new AcpToolDiff { Path = "src/Created.cs", OldText = null, NewText = "a\nb\nc" }],
                    }));
                    // Trailing status-only completion event (empty Diffs) must NOT erase previously tracked stats.
                    s.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                    {
                        ToolCallId = "tc-create-1",
                        Status = "completed",
                    }));

                    // 2) Subsequent edit to same src/Created.cs (+2 -1) -> deduplicated, stays "A", cumulative +5 -1.
                    s.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                    {
                        ToolCallId = "tc-edit-created-2",
                        Name = "edit_file",
                        Kind = "edit",
                        Title = "Edit src/Created.cs",
                        Status = "completed",
                        Diffs = [new AcpToolDiff { Path = createdFile, OldText = "a\nb\nc", NewText = "a\nb2\nd\nc" }],
                    }));

                    // 3) Modify src/Modified.cs (+2 -1)
                    s.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                    {
                        ToolCallId = "tc-mod-1",
                        Kind = "edit",
                        Title = "Edit src/Modified.cs",
                        Status = "completed",
                        Diffs = [new AcpToolDiff { Path = "src/Modified.cs", OldText = "old", NewText = "new1\nnew2" }],
                    }));

                    // 4) Delete src/Removed.cs (+0 -2)
                    s.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                    {
                        ToolCallId = "tc-del-1",
                        Kind = "delete",
                        Title = "Delete src/Removed.cs",
                        Status = "completed",
                        Diffs = [new AcpToolDiff { Path = "src/Removed.cs", OldText = "x\ny", NewText = "" }],
                    }));

                    // 5) SubAgent child tool call editing src/Modified.cs (+1 -0) -> merges agent attribution & stats (+3 -1).
                    s.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                    {
                        ToolCallId = "sub-worker-1",
                        IsSubagentLaunch = true,
                        SubagentType = "coder",
                        Description = "Refactor Helper",
                        Status = "in_progress",
                    }));
                    s.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                    {
                        ToolCallId = "sub-step-edit",
                        ParentToolCallId = "sub-worker-1",
                        Kind = "edit",
                        Title = "Edit src/Modified.cs",
                        Status = "completed",
                        Diffs = [new AcpToolDiff { Path = "src/Modified.cs", OldText = "new1\nnew2", NewText = "new1\nnew2\nnew3" }],
                    }));
                }
                else
                {
                    s.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                    {
                        ToolCallId = "child-tc-1",
                        Kind = "edit",
                        Title = "Edit src/ChildEdited.cs",
                        Status = "completed",
                        Diffs = [new AcpToolDiff { Path = "src/ChildEdited.cs", OldText = "old", NewText = "line1\nline2\nline3\nline4" }],
                    }));
                }
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
        };

        var parentItem = opener.OpenAgent("opencode")!;
        var parentView = Assert.IsType<AgentGuiTabView>(registry.GetOrCreate(project, parentItem));
        var parentVm = Assert.IsType<AgentGuiTabViewModel>(parentView.DataContext);

        // Spawn a child collab session linked to parentItem.
        var childItem = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "opencode",
            Title = "Child Worker",
            Surface = AgentSurface.Gui,
            ParentItemId = parentItem.Id,
            WorkingDirectory = tempDir,
        };
        projects.AddItem(project, childItem);
        var childView = Assert.IsType<AgentGuiTabView>(registry.GetOrCreate(project, childItem));
        var childVm = Assert.IsType<AgentGuiTabViewModel>(childView.DataContext);

        var host = new StackPanel { Children = { parentView, childView } };
        var window = new Window { Width = 1100, Height = 760, Content = host };
        window.Show();
        try
        {
            await WaitUntilAsync(() => parentVm.State == AgentGuiState.Ready && childVm.State == AgentGuiState.Ready);

            // Idle sessions stay clean: pill is hidden until files are touched.
            Assert.False(parentVm.HasImpactedFiles);
            Assert.Empty(parentVm.ImpactedFiles);

            parentVm.InputText = "Make changes";
            await parentVm.SendPromptAsync();
            childVm.InputText = "Child Worker task";
            await childVm.SendPromptAsync();
            PumpLayout(window);

            await WaitUntilAsync(() => parentVm.ImpactedFiles.Count == 4);

            Assert.True(parentVm.HasImpactedFiles);
            Assert.Equal(12, parentVm.ImpactedAddedTotal);
            Assert.Equal(5, parentVm.ImpactedRemovedTotal);
            Assert.Contains("+12 -5", parentVm.ImpactedFilesSummaryText);

            var created = Assert.Single(parentVm.ImpactedFiles, f => f.RelativePath == "src/Created.cs");
            Assert.Equal("A", created.Status);
            Assert.True(created.IsCreated);
            Assert.Equal(5, created.AddedLines);
            Assert.Equal(1, created.RemovedLines);
            Assert.True(created.CanOpenFile);

            var modified = Assert.Single(parentVm.ImpactedFiles, f => f.RelativePath == "src/Modified.cs");
            Assert.Equal("M", modified.Status);
            Assert.True(modified.IsModified);
            Assert.Equal(3, modified.AddedLines);
            Assert.Equal(1, modified.RemovedLines);
            Assert.Contains("Refactor Helper", modified.AgentLabel);

            var deleted = Assert.Single(parentVm.ImpactedFiles, f => f.RelativePath == "src/Removed.cs");
            Assert.Equal("D", deleted.Status);
            Assert.True(deleted.IsDeleted);
            Assert.Equal(0, deleted.AddedLines);
            Assert.Equal(2, deleted.RemovedLines);
            Assert.False(deleted.CanOpenFile);

            var fromChild = Assert.Single(parentVm.ImpactedFiles, f => f.RelativePath == "src/ChildEdited.cs");
            Assert.Equal("M", fromChild.Status);
            Assert.Equal(4, fromChild.AddedLines);
            Assert.Equal(1, fromChild.RemovedLines);
            Assert.Contains("Child Worker", fromChild.AgentLabel);

            // 1-click OpenFileCommand opens the file tab in the current project; OpenDiffCommand is wired.
            Assert.True(created.CanOpenDiff);
            var itemsBeforeOpen = project.Items.Count;
            created.OpenFileCommand.Execute(null);
            PumpLayout(window);
            Assert.True(project.Items.Count > itemsBeforeOpen);
            Assert.Contains(project.Items, i => i.FilePath == createdFile);
            created.OpenDiffCommand.Execute(null);

            // Opening the popover shows the impacted files list cleanly.
            var pill = parentView.FindControl<Button>("ImpactedFilesButton");
            Assert.NotNull(pill);
            Assert.True(pill!.IsVisible);
            parentVm.IsImpactedFilesOpen = true;
            PumpLayout(window);
            Assert.True(parentVm.IsImpactedFilesOpen);

            // Clearing timeline clears local session impacts while child impacts clear when child clears.
            parentVm.ClearTimelineCommand.Execute(null);
            childVm.ClearTimelineCommand.Execute(null);
            PumpLayout(window);
            Assert.Empty(parentVm.ImpactedFiles);
            Assert.False(parentVm.HasImpactedFiles);
        }
        finally
        {
            fakeFactory.ConfigureNext = null;
            await childVm.CloseAsync();
            childVm.Dispose();
            await parentVm.CloseAsync();
            parentVm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Issue64_BotMode_ClickingImpactedFileOpensDiffAndFileInBotDockEvenOutsideGitRepo()
    {
        var externalDir = Directory.CreateTempSubdirectory("octopus-issue64-external-").FullName;
        var externalFile = Path.Combine(externalDir, "http.go");
        await File.WriteAllTextAsync(externalFile, "package manuscript\n\nfunc Serve() string { return \"v2\" }\n");

        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);

        var bots = AppHost.Get<Octopus.App.Bots.IBotService>();
        var registry = AppHost.Get<ITabContentRegistry>();
        var workspace = AppHost.Get<WorkspaceViewModel>();

        fakeFactory.ConfigureNext = session =>
        {
            session.PromptHandler = (s, _, _, _) =>
            {
                s.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                {
                    ToolCallId = "tc-bot-edit-1",
                    Name = "edit_file",
                    Kind = "edit",
                    Title = "Edit http.go",
                    Status = "completed",
                    Diffs =
                    [
                        new AcpToolDiff
                        {
                            Path = externalFile,
                            OldText = "package manuscript\n\nfunc Serve() string { return \"v1\" }\n",
                            NewText = "package manuscript\n\nfunc Serve() string { return \"v2\" }\n",
                        },
                    ],
                }));
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
        };

        var bot = bots.CreateBot(new Octopus.App.Bots.NewBotRequest("Bot-16", "opencode", "#5b5bd6", "blank", null));
        bots.SelectBot(bot.Id);
        Dispatcher.UIThread.RunJobs();

        var backing = bots.GetBackingProject(bot);
        var homeItem = backing.Items.Single(i => i.Id == bot.HomeChatId);
        var view = Assert.IsType<AgentGuiTabView>(registry.GetOrCreate(backing, homeItem));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var layout = Assert.IsType<TKCode.Arc.DockLayout>(workspace.CurrentLayout);

        try
        {
            vm.EnsureStarted();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
            vm.InputText = "Update http.go";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.ImpactedFiles.Count == 1);

            var impacted = Assert.Single(vm.ImpactedFiles);
            Assert.True(impacted.CanOpenDiff);
            Assert.True(impacted.CanOpenFile);

            // 1) Primary click opens a DiffTabView inside the active Bot dock and renders the inline diff even outside a git repo.
            impacted.OpenPrimaryCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            var diffPane = Assert.Single(layout.Workspace.AllPanes(), p => p.Id.StartsWith("diff:worktree:", StringComparison.Ordinal));
            Assert.Same(diffPane, layout.ActivePane);
            var diffView = Assert.IsType<Octopus.App.Files.DiffTabView>(diffPane.Content);
            var diffVm = Assert.IsType<Octopus.App.Files.DiffTabViewModel>(diffView.DataContext);
            await WaitUntilAsync(() => diffVm.Rows.Count > 0);
            Assert.Null(diffVm.Notice);
            Assert.Equal(1, diffVm.Added);
            Assert.Equal(1, diffVm.Removed);

            // 2) OpenFileCommand opens the file tab inside the Bot's backing project & dock (not a hidden regular project).
            impacted.OpenFileCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            var openedFileItem = Assert.Single(backing.Items, i => i.Kind == ProjectItemKind.File && i.FilePath == externalFile);
            Assert.Equal(openedFileItem.Id, backing.ActiveItemId);
            Assert.NotNull(layout.Workspace.FindPane(openedFileItem.Id));

            // Closing the ephemeral diff pane leaves the Bot's backing items intact.
            layout.Close(diffPane);
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(backing.Items, i => i.Id == openedFileItem.Id);
        }
        finally
        {
            fakeFactory.ConfigureNext = null;
            await vm.CloseAsync();
            bots.DeleteBot(bot.Id);
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(externalDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public void Composer_model_picker_groups_by_provider_tag_filters_by_pill_and_uses_adaptive_popovers()
    {
        var catalog = AppHost.Get<IAgentCatalog>();
        var dialects = AppHost.Get<AcpDialectRegistry>();
        var composer = new AgentComposerCapabilities(
            catalog.Find("opencode")!,
            dialects.Resolve("opencode"),
            PermissionModes.Default,
            null,
            null,
            null);

        composer.UpdateFromSession(
            new AcpInitializeResult { AgentCapabilities = new() { PromptCapabilities = new() { Image = true } } },
            modes: null,
            models: null,
            configOptions:
            [
                new AcpSessionConfigOption
                {
                    Id = "model",
                    Category = "model",
                    CurrentValue = "openai/gpt-5.4",
                    Options =
                    [
                        new() { Value = "openai/gpt-5.4", Name = "GPT-5.4 Extended Reasoning Preview", GroupName = "OpenAI" },
                        new() { Value = "google/gemini-3-pro", Name = "Gemini 3 Pro", GroupName = "Google" },
                        new() { Value = "anthropic/claude-opus-4-6", Name = "Claude Opus 4.6", GroupName = "Anthropic" },
                        new() { Value = "deepseek-r2", Name = "DeepSeek R2 · DeepSeek" },
                        new() { Value = "custom-gw-model", Name = "Super Long Gateway Model Name · 4sapi" },
                    ],
                },
            ],
            commands: []);

        // Lowered threshold: search enabled at >= 4 models.
        Assert.True(composer.ShowModelSearch);

        // Default ordering groups and sorts models by provider tag alphabetically (#48).
        Assert.Equal<string?>(
            ["4sapi", "Anthropic", "DeepSeek", "Google", "OpenAI"],
            composer.ModelChoices.Select(c => c.ProviderTag));

        // Provider filter pills: All + 5 distinct providers.
        Assert.True(composer.ShowModelProviderTags);
        Assert.Equal(6, composer.ModelProviderTags.Count);
        Assert.Null(composer.ModelProviderTags[0].Tag);
        Assert.True(composer.ModelProviderTags[0].IsSelected);
        Assert.Equal(5, composer.ModelProviderTags[0].Count);

        // Selecting a provider pill filters FilteredModelChoices to that provider only.
        var anthropicPill = Assert.Single(composer.ModelProviderTags, p => p.Tag == "Anthropic");
        anthropicPill.SelectCommand.Execute(null);
        Assert.Equal("Anthropic", composer.SelectedModelProviderTag);
        Assert.True(anthropicPill.IsSelected);
        Assert.False(composer.ModelProviderTags[0].IsSelected);
        var onlyAnthropic = Assert.Single(composer.FilteredModelChoices);
        Assert.Equal("anthropic/claude-opus-4-6", onlyAnthropic.Id);

        // Combining provider filter + text query narrows cleanly; custom-model-capable agents offer the custom query option.
        composer.ModelSearchQuery = "gpt";
        Assert.Empty(composer.FilteredModelChoices);
        Assert.True(composer.CanUseCustomModelQuery);
        Assert.False(composer.ShowNoModelMatches);

        // Switching back to All pill finds the matching OpenAI model.
        composer.ModelProviderTags[0].SelectCommand.Execute(null);
        Assert.Null(composer.SelectedModelProviderTag);
        var matchedGpt = Assert.Single(composer.FilteredModelChoices);
        Assert.Equal("openai/gpt-5.4", matchedGpt.Id);

        // Closing the model picker resets both search query and active provider tag filter.
        composer.IsModelPickerOpen = true;
        anthropicPill.SelectCommand.Execute(null);
        composer.IsModelPickerOpen = false;
        Assert.Null(composer.SelectedModelProviderTag);
        Assert.Equal("", composer.ModelSearchQuery);
        Assert.Equal(5, composer.FilteredModelChoices.Count);

        // Verify adaptive popover container sizing in AgentGuiTabView (#49).
        var view = new AgentGuiTabView();
        var modelPopover = view.FindControl<TKCode.Arc.Popover>("ModelPickerPopover")!;
        var modePopover = view.FindControl<TKCode.Arc.Popover>("ModePickerPopover")!;
        var permPopover = view.FindControl<TKCode.Arc.Popover>("PermissionPickerPopover")!;
        var effortPopover = view.FindControl<TKCode.Arc.Popover>("EffortPickerPopover")!;

        var modelPanel = Assert.IsType<StackPanel>(modelPopover.Content);
        Assert.True(double.IsNaN(modelPanel.Width));
        Assert.True(modelPanel.MinWidth >= 320);
        Assert.True(modelPanel.MaxWidth >= 500);

        var modePanel = Assert.IsType<StackPanel>(modePopover.Content);
        Assert.True(double.IsNaN(modePanel.Width));
        Assert.True(modePanel.MaxWidth >= 400);

        var permPanel = Assert.IsType<StackPanel>(permPopover.Content);
        Assert.True(double.IsNaN(permPanel.Width));
        Assert.True(permPanel.MaxWidth >= 400);

        var effortPanel = Assert.IsType<StackPanel>(effortPopover.Content);
        Assert.True(double.IsNaN(effortPanel.Width));
        Assert.True(effortPanel.MaxWidth >= 400);
    }

    [AvaloniaFact]
    public async Task Streaming_updates_reconcile_collections_in_place_without_flicker_resets()
    {
        // 1) ToolCallItemViewModel identical Diffs updates must NOT reset DiffLines.
        var tool = new ToolCallItemViewModel("tc-stable");
        var diffEvents = new List<NotifyCollectionChangedAction>();
        tool.DiffLines.CollectionChanged += (_, e) => diffEvents.Add(e.Action);
        tool.Apply(new AcpToolCallUpdate
        {
            ToolCallId = "tc-stable",
            Kind = "edit",
            Status = "in_progress",
            Diffs = [new AcpToolDiff { Path = "Foo.cs", OldText = "int a = 1;", NewText = "int a = 2;" }],
        });
        diffEvents.Clear();
        tool.Apply(new AcpToolCallUpdate
        {
            ToolCallId = "tc-stable",
            Kind = "edit",
            Status = "completed",
            Diffs = [new AcpToolDiff { Path = "Foo.cs", OldText = "int a = 1;", NewText = "int a = 2;" }],
        });
        Assert.Empty(diffEvents);

        // 2) AssistantTurnItem.SetPlan reconciles PlanEntries in place without Reset.
        var turn = new AssistantTurnItem("claude", "Claude Code");
        var planEvents = new List<NotifyCollectionChangedAction>();
        var tickerPropChanges = 0;
        turn.PlanEntries.CollectionChanged += (_, e) => planEvents.Add(e.Action);
        turn.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AssistantTurnItem.ShowLiveTicker)) tickerPropChanges++;
        };

        turn.SetPlan(
            [
                new AcpPlanEntry { Id = "1", Content = "Step one", Status = "in_progress" },
                new AcpPlanEntry { Id = "2", Content = "Step two", Status = "pending" },
            ],
            null);
        var firstEntryRef = turn.PlanEntries[0];
        var secondEntryRef = turn.PlanEntries[1];
        planEvents.Clear();
        tickerPropChanges = 0;

        // Updating status of step 1 replaces only slot 0, preserves slot 1, and emits zero Reset events.
        turn.SetPlan(
            [
                new AcpPlanEntry { Id = "1", Content = "Step one", Status = "completed" },
                new AcpPlanEntry { Id = "2", Content = "Step two", Status = "pending" },
            ],
            null);
        Assert.DoesNotContain(NotifyCollectionChangedAction.Reset, planEvents);
        Assert.NotSame(firstEntryRef, turn.PlanEntries[0]);
        Assert.Same(secondEntryRef, turn.PlanEntries[1]);
        // ShowLiveTicker was already true -> must NOT spam redundant PropertyChanged notifications!
        Assert.Equal(0, tickerPropChanges);

        // 3) MarkdownBlockViewModel does not spam HasLiveText on every streamed chunk.
        var md = new MarkdownBlockViewModel("Hello");
        var hasLiveNotifications = 0;
        md.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MarkdownBlockViewModel.HasLiveText)) hasLiveNotifications++;
        };
        md.Append(" world");
        md.Append("!");
        Assert.Equal(0, hasLiveNotifications);

        // 4) AgentGuiTabViewModel WorkflowTasks reconcile in place across repeated TodoWrite updates (zero Reset!).
        var tempDir = Directory.CreateTempSubdirectory("octopus-flicker-").FullName;
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);

        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(tempDir, "flicker-test");
        var opener = AppHost.Get<IItemOpener>();
        var registry = AppHost.Get<ITabContentRegistry>();

        fakeFactory.ConfigureNext = session =>
        {
            session.PromptHandler = (s, _, _, _) =>
            {
                s.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                {
                    ToolCallId = "todo-a",
                    WorkflowAction = "todo_write",
                    WorkflowTasks =
                    [
                        new AcpPlanEntry { Id = "t1", Content = "Audit flicker", Status = "in_progress" },
                        new AcpPlanEntry { Id = "t2", Content = "Write tests", Status = "pending" },
                    ],
                }));
                s.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                {
                    ToolCallId = "todo-b",
                    WorkflowAction = "todo_write",
                    WorkflowTasks =
                    [
                        new AcpPlanEntry { Id = "t1", Content = "Audit flicker", Status = "completed" },
                        new AcpPlanEntry { Id = "t2", Content = "Write tests", Status = "in_progress" },
                    ],
                }));
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
        };

        var item = opener.OpenAgent("opencode")!;
        var view = Assert.IsType<AgentGuiTabView>(registry.GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 960, Height = 640, Content = view };
        window.Show();
        try
        {
            vm.EnsureStarted();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);

            var taskEvents = new List<NotifyCollectionChangedAction>();
            vm.WorkflowTasks.CollectionChanged += (_, e) => taskEvents.Add(e.Action);

            vm.InputText = "Run workflow";
            await vm.SendPromptAsync();
            PumpLayout(window);

            Assert.Equal(2, vm.WorkflowTasks.Count);
            Assert.True(vm.WorkflowTasks[0].IsCompleted);
            Assert.True(vm.WorkflowTasks[1].IsInProgress);
            Assert.DoesNotContain(NotifyCollectionChangedAction.Reset, taskEvents);
            Assert.Equal(2, taskEvents.Count);

            // 5) WorkTickerViewport row height stays monotonically non-shrinking across mixed thought/tool rows.
            var tickerHost = new ContentControl { Content = turn.LiveTicker };
            var container = new StackPanel();
            container.DataTemplates.AddRange(view.DataTemplates);
            container.Children.Add(tickerHost);
            var tickerWin = new Window { Width = 640, Height = 240, Content = container };
            tickerWin.Show();
            try
            {
                turn.AppendThought("Thinking about architecture and layout stability");
                PumpLayout(tickerWin);
                var viewport = tickerHost.GetVisualDescendants().OfType<WorkTickerViewport>().Single();
                var thoughtHeight = viewport.MeasuredRowHeight;
                Assert.True(thoughtHeight > 8);

                for (var i = 1; i <= 6; i++)
                {
                    turn.UpsertToolCall(new AcpToolCallUpdate
                    {
                        ToolCallId = $"mono-{i}",
                        Kind = "read",
                        Title = $"Read File{i}.cs",
                        Status = "completed",
                    });
                }
                PumpLayout(tickerWin);
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                PumpLayout(tickerWin);
                Assert.True(viewport.MeasuredRowHeight >= thoughtHeight - 0.01);
            }
            finally
            {
                tickerWin.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }
        finally
        {
            fakeFactory.ConfigureNext = null;
            turn.Complete();
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    private static void PumpLayout(Window window)
    {
        for (var i = 0; i < 4; i++)
        {
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Timed out waiting for headless UI condition.");
            }
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(15);
        }
    }
}
