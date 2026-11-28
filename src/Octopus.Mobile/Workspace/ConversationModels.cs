using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Mobile.Localization;
using Octopus.Ticker;

namespace Octopus.Mobile.Workspace;

/// <summary>How a GUI conversation is doing (the host's <c>AcpStates</c>).</summary>
public enum ConversationState
{
    /// <summary>The agent is starting on the host, or this phone is attaching to it.</summary>
    Connecting,
    /// <summary>Waiting for the next prompt.</summary>
    Ready,
    /// <summary>A turn runs.</summary>
    Working,
    /// <summary>A permission or question card waits for an answer.</summary>
    Waiting,
    /// <summary>The agent could not be started, or the connection to it broke.</summary>
    Error,
}

/// <summary>What can be chosen above the input of a conversation (the host's <c>AcpOptionKinds</c>).</summary>
public enum ConversationOptionKind
{
    Model,
    /// <summary>The permission mode.</summary>
    Mode,
    Effort,
}

/// <summary>A choice the host offers: a model, a mode, an effort, an answer to a question.</summary>
/// <param name="Detail">Permission options: ACP's kind (<c>allow_once</c>…). Answers: a description.</param>
public sealed record ConversationOption(string Id, string Label, string? Detail = null);

/// <summary>
/// One entry of a conversation's timeline. The subclass says what it is; an entry keeps its object for as long as the
/// host keeps its id, so a page showing it keeps what was expanded or typed into it.
/// </summary>
public abstract partial class ConversationEntry(string id) : ObservableObject
{
    /// <summary>Stable for the life of the entry on the host.</summary>
    public string Id { get; } = id;
}

/// <summary>What the person sent.</summary>
public sealed partial class ConversationUserEntry(string id) : ConversationEntry(id)
{
    private Octopus.Remote.Protocol.CollabEnvelope? _collab;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCollabMessage), nameof(IsPersonMessage), nameof(CollabHeader), nameof(CollabFromDevice), nameof(HasCollabFromDevice), nameof(CollabFromDeviceText), nameof(DisplayText))]
    public partial string Text { get; set; } = "";

    partial void OnTextChanged(string value) => _collab = Octopus.Remote.Protocol.CollabEnvelope.TryParse(value);

    /// <summary>Injected by the multi-agent collaboration bus (a delegated task, a peer's reply), not typed by the person.</summary>
    public bool IsCollabMessage => _collab is not null;
    public bool IsPersonMessage => _collab is null && !string.IsNullOrEmpty(Text);
    /// <summary>The envelope's kind and sender without ids (<c>Collab Task · Delegated by @Claude Code · Lead</c>).</summary>
    public string CollabHeader => _collab?.Header ?? "";
    /// <summary>The computer the delegated work came from, when another computer's agent sent it.</summary>
    public string? CollabFromDevice => _collab?.FromDevice;
    public bool HasCollabFromDevice => !string.IsNullOrEmpty(_collab?.FromDevice);
    public string? CollabFromDeviceText => _collab?.FromDevice is { Length: > 0 } device
        ? Octopus.Mobile.Localization.MobileLangResources.Format(Octopus.Mobile.Localization.MobileLangResourceKind.SessionOriginFromDevice, device)
        : null;
    /// <summary>What to show: the message without the bus's envelope and instructions to the agent.</summary>
    public string DisplayText => _collab is { } envelope ? (envelope.Body.Length > 0 ? envelope.Body : envelope.Header) : Text;
    /// <summary>The names of the attached files and images.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAttachments), nameof(AttachmentsText))]
    public partial IReadOnlyList<string> Attachments { get; set; } = [];

    public bool HasAttachments => Attachments.Count > 0;
    public string AttachmentsText => string.Join("  ", Attachments);
}

/// <summary>One intermediate assistant text segment folded into the mobile work area.</summary>
public sealed record ConversationWorkNote(string Text, int BeforeToolIndex);

/// <summary>Base class for one chronological segment inside a mobile <see cref="ConversationAssistantEntry"/> (ACP 2.0).</summary>
public abstract class ConversationAssistantSegment : ObservableObject;

/// <summary>
/// A contiguous cluster of work steps (thinking, tools, plan) rendered in-place at its exact chronological
/// position in an ACP 2.0 assistant turn on Mobile.
/// </summary>
public sealed partial class ConversationWorkClusterSegment : ConversationAssistantSegment
{
    private readonly List<ConversationWorkStep> _steps = [];
    private ObservableCollection<ConversationWorkStep>? _expandedSteps;
    private ConversationWorkTicker? _ticker;
    private bool _isActive;
    private string _headerTitle = "";
    private string _headerCounts = "";
    private string _headerFailedText = "";
    private string? _duration;

    public IReadOnlyList<ConversationWorkStep> Steps => _steps;
    public int StepCount => _steps.Count;
    public bool CanExpand => _steps.Count > 0;

    [ObservableProperty] public partial bool IsExpanded { get; set; }

    public ObservableCollection<ConversationWorkStep>? ExpandedSteps => _expandedSteps;
    public bool ShowLiveTicker => _isActive && !IsExpanded;
    public ConversationWorkTicker? LiveTicker => ShowLiveTicker ? _ticker : null;

    public string HeaderTitle => _headerTitle;
    public string HeaderCounts => _headerCounts;
    public bool HasHeaderCounts => !string.IsNullOrEmpty(_headerCounts);
    public string HeaderFailedText => _headerFailedText;
    public bool HasFailures => !string.IsNullOrEmpty(_headerFailedText);
    public string? Duration => _duration;
    public bool HasDuration => !string.IsNullOrEmpty(_duration);

    partial void OnIsExpandedChanged(bool value)
    {
        if (value && _steps.Count > 0)
        {
            _expandedSteps = new ObservableCollection<ConversationWorkStep>(_steps);
        }
        else if (_expandedSteps is not null)
        {
            for (var i = 0; i < _steps.Count; i++)
            {
                if (_steps[i].IsExpanded) _steps[i].IsExpanded = false;
            }
            _expandedSteps = null;
        }
        OnPropertyChanged(nameof(ExpandedSteps));
        SyncLiveTicker();
    }

    [RelayCommand]
    private void ToggleExpanded()
    {
        if (CanExpand) IsExpanded = !IsExpanded;
    }

    internal void Sync(List<ConversationWorkStep> steps, bool isActive, string? duration, bool collapseIfJustSealed)
    {
        var hadExpandable = CanExpand;
        var prevCount = _steps.Count;
        _steps.Clear();
        _steps.AddRange(steps);
        if (_expandedSteps is not null)
        {
            if (_steps.Count == 0) IsExpanded = false;
            else ConversationTimeline.Sync(_expandedSteps, _steps);
        }
        if (collapseIfJustSealed && IsExpanded) IsExpanded = false;
        _isActive = isActive;
        if (!string.Equals(_duration, duration, StringComparison.Ordinal))
        {
            _duration = duration;
            OnPropertyChanged(nameof(Duration));
            OnPropertyChanged(nameof(HasDuration));
        }

        var (title, counts, failed) = ConversationAssistantEntry.FormatWorkSummary(_steps, _isActive);
        if (_headerTitle != title) { _headerTitle = title; OnPropertyChanged(nameof(HeaderTitle)); }
        if (_headerCounts != counts) { _headerCounts = counts; OnPropertyChanged(nameof(HeaderCounts)); OnPropertyChanged(nameof(HasHeaderCounts)); }
        if (_headerFailedText != failed) { _headerFailedText = failed; OnPropertyChanged(nameof(HeaderFailedText)); OnPropertyChanged(nameof(HasFailures)); }
        if (prevCount != _steps.Count) OnPropertyChanged(nameof(StepCount));
        if (hadExpandable != CanExpand) OnPropertyChanged(nameof(CanExpand));
        SyncLiveTicker();
    }

    internal void Refresh()
    {
        var (title, counts, failed) = ConversationAssistantEntry.FormatWorkSummary(_steps, _isActive);
        if (_headerTitle != title) { _headerTitle = title; OnPropertyChanged(nameof(HeaderTitle)); }
        if (_headerCounts != counts) { _headerCounts = counts; OnPropertyChanged(nameof(HeaderCounts)); OnPropertyChanged(nameof(HasHeaderCounts)); }
        if (_headerFailedText != failed) { _headerFailedText = failed; OnPropertyChanged(nameof(HeaderFailedText)); OnPropertyChanged(nameof(HasFailures)); }
        SyncLiveTicker();
    }

    internal bool HasAnyRunningTool()
    {
        for (var i = 0; i < _steps.Count; i++)
        {
            if (_steps[i].StepKind == ConversationWorkStepKind.Tool && _steps[i].IsRunning) return true;
        }
        return false;
    }

    private void SyncLiveTicker()
    {
        if (ShowLiveTicker)
        {
            var created = _ticker is null;
            _ticker ??= new ConversationWorkTicker();
            _ticker.Sync(_steps);
            OnPropertyChanged(nameof(ShowLiveTicker));
            if (created) OnPropertyChanged(nameof(LiveTicker));
        }
        else if (_ticker is not null)
        {
            _ticker = null;
            OnPropertyChanged(nameof(ShowLiveTicker));
            OnPropertyChanged(nameof(LiveTicker));
        }
    }
}

/// <summary>An interleaved Markdown prose segment in an ACP 2.0 mobile assistant turn.</summary>
public sealed partial class ConversationMarkdownSegment(string blockId) : ConversationAssistantSegment
{
    public string BlockId { get; } = blockId;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasText))]
    public partial string Text { get; set; } = "";

    [ObservableProperty]
    public partial bool IsStreaming { get; set; }

    public bool HasText => Text.Length > 0;
}

/// <summary>An inline generated image status/link chip in an ACP 2.0 mobile assistant turn.</summary>
public sealed partial class ConversationImageSegment(string imageId) : ConversationAssistantSegment
{
    public string ImageId { get; } = imageId;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayLabel))]
    public partial string? Prompt { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFilePath), nameof(DisplayLabel))]
    public partial string? FilePath { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWorking), nameof(HasError), nameof(DisplayLabel))]
    public partial string Status { get; set; } = "done";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? ErrorMessage { get; set; }

    public bool HasFilePath => !string.IsNullOrEmpty(FilePath);
    public bool IsWorking => Status is "queued" or "generating";
    public bool HasError => Status == "error" || !string.IsNullOrEmpty(ErrorMessage);
    public string DisplayLabel => !string.IsNullOrEmpty(FilePath)
        ? Path.GetFileName(FilePath)
        : !string.IsNullOrEmpty(Prompt)
            ? Prompt!
            : Status;
}

/// <summary>A lightweight notice strip (compaction or stop reason) in an ACP 2.0 mobile assistant turn.</summary>
public sealed partial class ConversationNoticeSegment(string noticeKind) : ConversationAssistantSegment
{
    public string NoticeKind { get; } = noticeKind;

    [ObservableProperty]
    public partial string Text { get; set; } = "";

    public bool IsWarning => string.Equals(NoticeKind, Octopus.Remote.Protocol.AcpNoticeKinds.StopReason, StringComparison.Ordinal);
}

/// <summary>One turn of the agent: supports both ACP 2.0 chronological interleaved segments and v1 single-slot fallback.</summary>
public sealed partial class ConversationAssistantEntry(string id) : ConversationEntry(id)
{
    private readonly List<ConversationWorkStep> _workSteps = [];
    private readonly Dictionary<string, ConversationWorkStep> _toolStepsById = new(StringComparer.Ordinal);
    private readonly List<ConversationWorkStep> _noteSteps = [];
    private Dictionary<string, ConversationMarkdownSegment>? _v2MarkdownById;
    private Dictionary<string, ConversationWorkStep>? _v2ThoughtById;
    private Dictionary<string, ConversationWorkClusterSegment>? _v2ClustersByKey;
    private Dictionary<string, ConversationImageSegment>? _v2ImagesById;
    private Dictionary<string, ConversationNoticeSegment>? _v2NoticesById;
    private ConversationWorkClusterSegment? _lastV2Cluster;
    private bool _usesV2Blocks;
    private ConversationWorkStep? _thoughtStep;
    private ConversationWorkStep? _planStep;
    private ObservableCollection<ConversationWorkStep>? _expandedWorkSteps;
    private ConversationWorkTicker? _ticker;
    private bool _wasStreaming;
    private string _workHeaderTitle = "";
    private string _workHeaderCounts = "";
    private static readonly MobileLangResourceKind[] WorkingPhrases =
    [
        MobileLangResourceKind.ConversationWorkingPhrase01,
        MobileLangResourceKind.ConversationWorkingPhrase02,
        MobileLangResourceKind.ConversationWorkingPhrase03,
        MobileLangResourceKind.ConversationWorkingPhrase04,
        MobileLangResourceKind.ConversationWorkingPhrase05,
        MobileLangResourceKind.ConversationWorkingPhrase06,
        MobileLangResourceKind.ConversationWorkingPhrase07,
        MobileLangResourceKind.ConversationWorkingPhrase08,
        MobileLangResourceKind.ConversationWorkingPhrase09,
        MobileLangResourceKind.ConversationWorkingPhrase10,
        MobileLangResourceKind.ConversationWorkingPhrase11,
        MobileLangResourceKind.ConversationWorkingPhrase12,
    ];

    private int _phraseIndex = Random.Shared.Next(WorkingPhrases.Length);
    private string _workHeaderFailedText = "";

    private string? _blocksSourceText;
    private IReadOnlyList<ConversationTextBlock> _blocks = [];

    /// <summary>The answer as Markdown, as the host has it so far.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasText))]
    public partial string Text { get; set; } = "";
    /// <summary>
    /// Legacy parsed blocks computed lazily on demand so high-frequency streaming updates do not
    /// burn CPU/GC parsing unused blocks while <c>MobileMarkdownView</c> renders <see cref="Text"/> directly.
    /// </summary>
    public IReadOnlyList<ConversationTextBlock> Blocks
    {
        get
        {
            if (!string.Equals(_blocksSourceText, Text, StringComparison.Ordinal))
            {
                _blocksSourceText = Text;
                _blocks = ConversationMarkdown.Parse(Text);
            }
            return _blocks;
        }
    }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasThought))]
    public partial string? Thought { get; set; }
    /// <summary>The thought is shown in full; folded otherwise.</summary>
    [ObservableProperty] public partial bool IsThoughtExpanded { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMeta), nameof(HasWorkArea), nameof(ShowStandaloneDuration), nameof(ShowLiveStatus))]
    public partial bool IsStreaming { get; set; }
    /// <summary>True when the user manually tapped the unified work area header to inspect individual pure-text steps.</summary>
    [ObservableProperty] public partial bool IsWorkExpanded { get; set; }
    /// <summary>Why the turn failed.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? ErrorText { get; set; }
    /// <summary>How long the turn took, as the host words it ("12s").</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDuration), nameof(HasMeta), nameof(ShowStandaloneDuration))]
    public partial string? Duration { get; set; }
    public ObservableCollection<ConversationTool> Tools { get; } = [];
    public IReadOnlyList<ConversationWorkNote> Notes { get; set; } = [];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPlan), nameof(PlanText))]
    public partial IReadOnlyList<ConversationPlanItem> Plan { get; set; } = [];

    public bool HasText => Text.Length > 0;
    public bool HasThought => !string.IsNullOrEmpty(Thought);
    public bool HasError => !string.IsNullOrEmpty(ErrorText);
    public bool HasDuration => !string.IsNullOrEmpty(Duration);
    public bool HasMeta => IsStreaming || HasDuration;
    public bool HasPlan => Plan.Count > 0;

    /// <summary>ACP 2.0 chronological interleaved segments (empty for 1.x hosts).</summary>
    public ObservableCollection<ConversationAssistantSegment> Segments { get; } = [];
    /// <summary>True when backed by ACP 2.0 chronological <see cref="Segments"/>.</summary>
    public bool UsesInterleavedSegments => _usesV2Blocks;
    /// <summary>True when showing the legacy 1.x single-slot work area + Markdown body.</summary>
    public bool ShowLegacyWorkArea => !_usesV2Blocks && HasWorkArea;
    public bool ShowLegacyText => !_usesV2Blocks && HasText;

    /// <summary>All unified work steps (thought, tools, plan) for this turn.</summary>
    public IReadOnlyList<ConversationWorkStep> WorkSteps => _workSteps;
    public int WorkStepCount => _workSteps.Count;
    public bool HasWorkArea => IsStreaming || _workSteps.Count > 0;
    public bool CanExpandWork => _workSteps.Count > 0;
    public bool ShowStandaloneDuration => !HasWorkArea && HasDuration;

    /// <summary>Lazy UI collection: null when collapsed so zero step controls exist until tapped.</summary>
    public ObservableCollection<ConversationWorkStep>? ExpandedWorkSteps => _expandedWorkSteps;

    /// <summary>Fixed 5-line sliding live ticker (Scheme C): non-null ONLY while streaming and collapsed.</summary>
    public bool ShowLiveTicker => IsStreaming && !IsWorkExpanded && (!HasText || HasAnyRunningTool());
    public ConversationWorkTicker? LiveTicker => ShowLiveTicker ? _ticker : null;
    public bool ShowLiveStatus => IsStreaming;
    public string LiveStatusText => MobileLangResources.Get(WorkingPhrases[_phraseIndex]);

    public void AdvanceLiveStatus()
    {
        if (!IsStreaming) return;
        _phraseIndex = (_phraseIndex + 1) % WorkingPhrases.Length;
        OnPropertyChanged(nameof(LiveStatusText));
    }

    public string WorkHeaderTitle => _workHeaderTitle;
    public string WorkHeaderCounts => _workHeaderCounts;
    public bool HasWorkHeaderCounts => !string.IsNullOrEmpty(_workHeaderCounts);
    public string WorkHeaderFailedText => _workHeaderFailedText;
    public bool HasWorkFailures => !string.IsNullOrEmpty(_workHeaderFailedText);

    /// <summary>"Plan 2/3 · the step under way" (the first that is not done when none is under way).</summary>
    public string PlanText
    {
        get
        {
            if (Plan.Count == 0) return "";
            var done = Plan.Count(item => item.IsCompleted);
            var current = Plan.FirstOrDefault(item => item.IsInProgress) ?? Plan.FirstOrDefault(item => !item.IsCompleted);
            var head = string.Format(MobileLangResources.Get(MobileLangResourceKind.ConversationPlan), done, Plan.Count);
            return current is null ? head : head + " · " + current.Content;
        }
    }

    partial void OnTextChanged(string value)
    {
        if (_blocksSourceText is not null && !string.Equals(_blocksSourceText, value, StringComparison.Ordinal))
        {
            _blocksSourceText = null;
            _blocks = [];
        }
        OnPropertyChanged(nameof(ShowLegacyText));
    }

    partial void OnIsWorkExpandedChanged(bool value)
    {
        if (value && _workSteps.Count > 0)
        {
            _expandedWorkSteps = new ObservableCollection<ConversationWorkStep>(_workSteps);
        }
        else if (_expandedWorkSteps is not null)
        {
            for (var i = 0; i < _workSteps.Count; i++)
            {
                if (_workSteps[i].IsExpanded) _workSteps[i].IsExpanded = false;
            }
            _expandedWorkSteps = null;
        }
        OnPropertyChanged(nameof(ExpandedWorkSteps));
        SyncLiveTicker();
    }

    /// <summary>
    /// Synchronizes an ACP 2.0 assistant entry directly from its chronological <paramref name="blocks"/> stream
    /// (Scheme A interleaved clusters, Markdown prose, images, and notices).
    /// </summary>
    public void SyncFromV2Blocks(IReadOnlyList<Octopus.Remote.Protocol.AcpBlockMessage> blocks)
    {
        var hadV2 = _usesV2Blocks;
        var hadWork = HasWorkArea;
        var hadExpandable = CanExpandWork;
        var prevCount = _workSteps.Count;
        var justFinished = _wasStreaming && !IsStreaming;
        if (justFinished && IsWorkExpanded) IsWorkExpanded = false;
        _wasStreaming = IsStreaming;
        _usesV2Blocks = true;

        _v2MarkdownById ??= new Dictionary<string, ConversationMarkdownSegment>(StringComparer.Ordinal);
        _v2ThoughtById ??= new Dictionary<string, ConversationWorkStep>(StringComparer.Ordinal);
        _v2ClustersByKey ??= new Dictionary<string, ConversationWorkClusterSegment>(StringComparer.Ordinal);
        _v2ImagesById ??= new Dictionary<string, ConversationImageSegment>(StringComparer.Ordinal);
        _v2NoticesById ??= new Dictionary<string, ConversationNoticeSegment>(StringComparer.Ordinal);

        // Keep tool step wrappers synchronized by tool id.
        var toolsById = new Dictionary<string, ConversationTool>(Tools.Count, StringComparer.Ordinal);
        for (var i = 0; i < Tools.Count; i++) toolsById[Tools[i].Id] = Tools[i];
        foreach (var stale in _toolStepsById.Keys.Where(k => !toolsById.ContainsKey(k)).ToList())
        {
            _toolStepsById.Remove(stale);
        }

        var nextSegments = new List<ConversationAssistantSegment>(blocks.Count);
        var nextWorkSteps = new List<ConversationWorkStep>(blocks.Count);
        var seenMarkdownIds = new HashSet<string>(StringComparer.Ordinal);
        var seenThoughtIds = new HashSet<string>(StringComparer.Ordinal);
        var seenClusterKeys = new HashSet<string>(StringComparer.Ordinal);
        var seenImageIds = new HashSet<string>(StringComparer.Ordinal);
        var seenNoticeIds = new HashSet<string>(StringComparer.Ordinal);

        List<ConversationWorkStep>? pendingSteps = null;
        string? pendingKey = null;
        ConversationWorkClusterSegment? lastCluster = null;

        void FlushCluster()
        {
            if (pendingSteps is not { Count: > 0 } || pendingKey is null) return;
            seenClusterKeys.Add(pendingKey);
            if (!_v2ClustersByKey.TryGetValue(pendingKey, out var cluster))
            {
                cluster = new ConversationWorkClusterSegment();
                _v2ClustersByKey[pendingKey] = cluster;
            }
            nextSegments.Add(cluster);
            lastCluster = cluster;
            // Cluster active/duration flags are finalized after the loop once we know if it sits at the tail.
            cluster.Sync(pendingSteps, isActive: false, duration: null, collapseIfJustSealed: justFinished);
            pendingSteps = null;
            pendingKey = null;
        }

        for (var i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            var blockId = string.IsNullOrEmpty(block.Id) ? $"blk-{i}" : block.Id;
            switch (block.Kind)
            {
                case Octopus.Remote.Protocol.AcpBlockKinds.Thought:
                {
                    var text = block.Text ?? "";
                    if (string.IsNullOrWhiteSpace(text)) break;
                    seenThoughtIds.Add(blockId);
                    var active = IsStreaming && block.IsStreaming;
                    if (!_v2ThoughtById.TryGetValue(blockId, out var step))
                    {
                        step = ConversationWorkStep.CreateThought(text, active);
                        _v2ThoughtById[blockId] = step;
                    }
                    else
                    {
                        step.UpdateThought(text, active);
                    }
                    pendingKey ??= blockId;
                    pendingSteps ??= [];
                    pendingSteps.Add(step);
                    nextWorkSteps.Add(step);
                    break;
                }

                case Octopus.Remote.Protocol.AcpBlockKinds.Tool:
                {
                    if (string.IsNullOrEmpty(block.ToolId) || !toolsById.TryGetValue(block.ToolId, out var tool)) break;
                    if (!_toolStepsById.TryGetValue(tool.Id, out var step))
                    {
                        step = ConversationWorkStep.CreateTool(tool);
                        _toolStepsById[tool.Id] = step;
                    }
                    else
                    {
                        step.NotifyToolUpdated();
                    }
                    pendingKey ??= blockId;
                    pendingSteps ??= [];
                    pendingSteps.Add(step);
                    nextWorkSteps.Add(step);
                    break;
                }

                case Octopus.Remote.Protocol.AcpBlockKinds.Plan:
                {
                    if (!HasPlan) break;
                    _planStep ??= ConversationWorkStep.CreatePlan(Plan, PlanText);
                    _planStep.UpdatePlan(Plan, PlanText);
                    pendingKey ??= blockId;
                    pendingSteps ??= [];
                    pendingSteps.Add(_planStep);
                    nextWorkSteps.Add(_planStep);
                    break;
                }

                case Octopus.Remote.Protocol.AcpBlockKinds.Markdown:
                {
                    FlushCluster();
                    var text = block.Text ?? "";
                    if (string.IsNullOrWhiteSpace(text)) break;
                    seenMarkdownIds.Add(blockId);
                    if (!_v2MarkdownById.TryGetValue(blockId, out var md))
                    {
                        md = new ConversationMarkdownSegment(blockId);
                        _v2MarkdownById[blockId] = md;
                    }
                    if (!string.Equals(md.Text, text, StringComparison.Ordinal)) md.Text = text;
                    md.IsStreaming = IsStreaming && block.IsStreaming;
                    nextSegments.Add(md);
                    break;
                }

                case Octopus.Remote.Protocol.AcpBlockKinds.Image when block.Image is { } img:
                {
                    FlushCluster();
                    var imgId = string.IsNullOrWhiteSpace(img.Id) ? blockId : img.Id;
                    seenImageIds.Add(imgId);
                    if (!_v2ImagesById.TryGetValue(imgId, out var seg))
                    {
                        seg = new ConversationImageSegment(imgId);
                        _v2ImagesById[imgId] = seg;
                    }
                    seg.Prompt = string.IsNullOrWhiteSpace(img.Prompt) ? img.AltText : img.Prompt;
                    seg.FilePath = string.IsNullOrWhiteSpace(img.FilePath) ? null : img.FilePath;
                    seg.Status = string.IsNullOrWhiteSpace(img.Status) ? "done" : img.Status;
                    seg.ErrorMessage = string.IsNullOrWhiteSpace(img.ErrorMessage) ? null : img.ErrorMessage;
                    nextSegments.Add(seg);
                    break;
                }

                case Octopus.Remote.Protocol.AcpBlockKinds.Notice when !string.IsNullOrWhiteSpace(block.Text):
                {
                    FlushCluster();
                    seenNoticeIds.Add(blockId);
                    if (!_v2NoticesById.TryGetValue(blockId, out var notice))
                    {
                        notice = new ConversationNoticeSegment(block.NoticeKind ?? "");
                        _v2NoticesById[blockId] = notice;
                    }
                    notice.Text = block.Text!;
                    nextSegments.Add(notice);
                    break;
                }

                default:
                    if (!string.IsNullOrWhiteSpace(block.Text))
                    {
                        FlushCluster();
                        seenMarkdownIds.Add(blockId);
                        if (!_v2MarkdownById.TryGetValue(blockId, out var fallbackMd))
                        {
                            fallbackMd = new ConversationMarkdownSegment(blockId);
                            _v2MarkdownById[blockId] = fallbackMd;
                        }
                        fallbackMd.Text = block.Text!;
                        fallbackMd.IsStreaming = false;
                        nextSegments.Add(fallbackMd);
                    }
                    break;
            }
        }

        FlushCluster();

        foreach (var stale in _v2MarkdownById.Keys.Where(k => !seenMarkdownIds.Contains(k)).ToList()) _v2MarkdownById.Remove(stale);
        foreach (var stale in _v2ThoughtById.Keys.Where(k => !seenThoughtIds.Contains(k)).ToList()) _v2ThoughtById.Remove(stale);
        foreach (var stale in _v2ClustersByKey.Keys.Where(k => !seenClusterKeys.Contains(k)).ToList()) _v2ClustersByKey.Remove(stale);
        foreach (var stale in _v2ImagesById.Keys.Where(k => !seenImageIds.Contains(k)).ToList()) _v2ImagesById.Remove(stale);
        foreach (var stale in _v2NoticesById.Keys.Where(k => !seenNoticeIds.Contains(k)).ToList()) _v2NoticesById.Remove(stale);

        var tailIsCluster = nextSegments.Count > 0 && ReferenceEquals(nextSegments[^1], lastCluster);
        if (lastCluster is not null)
        {
            var clusterActive = IsStreaming && (tailIsCluster || lastCluster.HasAnyRunningTool());
            lastCluster.Sync([.. lastCluster.Steps], clusterActive, Duration, collapseIfJustSealed: justFinished);
        }
        _lastV2Cluster = lastCluster;

        ConversationTimeline.Sync(Segments, nextSegments);

        _workSteps.Clear();
        _workSteps.AddRange(nextWorkSteps);
        if (_expandedWorkSteps is not null)
        {
            if (_workSteps.Count == 0) IsWorkExpanded = false;
            else ConversationTimeline.Sync(_expandedWorkSteps, _workSteps);
        }

        RefreshWorkSummary();
        SyncLiveTicker();

        if (!hadV2)
        {
            OnPropertyChanged(nameof(UsesInterleavedSegments));
            OnPropertyChanged(nameof(ShowLegacyWorkArea));
            OnPropertyChanged(nameof(ShowLegacyText));
        }
        if (prevCount != _workSteps.Count) OnPropertyChanged(nameof(WorkStepCount));
        if (hadWork != HasWorkArea)
        {
            OnPropertyChanged(nameof(HasWorkArea));
            OnPropertyChanged(nameof(ShowLegacyWorkArea));
            OnPropertyChanged(nameof(ShowStandaloneDuration));
        }
        if (hadExpandable != CanExpandWork) OnPropertyChanged(nameof(CanExpandWork));
    }

    /// <summary>Applies an ACP 2.0 incremental append delta directly to the target segment in O(1).</summary>
    public void ApplyBlockDelta(Octopus.Remote.Protocol.AcpBlockDeltaMessage delta)
    {
        if (string.IsNullOrEmpty(delta.BlockId)) return;

        switch (delta.Kind)
        {
            case Octopus.Remote.Protocol.AcpBlockKinds.Markdown:
            {
                _v2MarkdownById ??= new Dictionary<string, ConversationMarkdownSegment>(StringComparer.Ordinal);
                var hadV2 = _usesV2Blocks;
                _usesV2Blocks = true;

                if (!_v2MarkdownById.TryGetValue(delta.BlockId, out var md))
                {
                    md = new ConversationMarkdownSegment(delta.BlockId)
                    {
                        Text = delta.AppendText ?? "",
                        IsStreaming = delta.IsStreaming ?? IsStreaming,
                    };
                    _v2MarkdownById[delta.BlockId] = md;
                    if (_lastV2Cluster is not null && !_lastV2Cluster.HasAnyRunningTool())
                    {
                        _lastV2Cluster.Sync([.. _lastV2Cluster.Steps], isActive: false, Duration, collapseIfJustSealed: false);
                    }
                    Segments.Add(md);
                }
                else
                {
                    if (!string.IsNullOrEmpty(delta.AppendText))
                    {
                        md.Text += delta.AppendText;
                    }
                    if (delta.IsStreaming is { } streaming)
                    {
                        md.IsStreaming = streaming;
                    }
                }

                // Keep flat Text synced for copy / fallback consumers.
                if (!string.IsNullOrEmpty(delta.AppendText))
                {
                    Text = string.IsNullOrEmpty(Text) ? md.Text : Text + delta.AppendText;
                }
                if (!hadV2)
                {
                    OnPropertyChanged(nameof(UsesInterleavedSegments));
                    OnPropertyChanged(nameof(ShowLegacyWorkArea));
                    OnPropertyChanged(nameof(ShowLegacyText));
                }
                SyncLiveTicker();
                break;
            }

            case Octopus.Remote.Protocol.AcpBlockKinds.Thought:
            {
                _v2ThoughtById ??= new Dictionary<string, ConversationWorkStep>(StringComparer.Ordinal);
                _v2ClustersByKey ??= new Dictionary<string, ConversationWorkClusterSegment>(StringComparer.Ordinal);
                var hadV2 = _usesV2Blocks;
                var hadWork = HasWorkArea;
                var hadExpandable = CanExpandWork;
                _usesV2Blocks = true;

                if (!_v2ThoughtById.TryGetValue(delta.BlockId, out var step))
                {
                    step = ConversationWorkStep.CreateThought(delta.AppendText ?? "", delta.IsStreaming ?? IsStreaming);
                    _v2ThoughtById[delta.BlockId] = step;
                    _workSteps.Add(step);
                    _expandedWorkSteps?.Add(step);

                    if (_lastV2Cluster is not null && Segments.Count > 0 && ReferenceEquals(Segments[^1], _lastV2Cluster))
                    {
                        _lastV2Cluster.Sync([.. _lastV2Cluster.Steps, step], isActive: IsStreaming, Duration, collapseIfJustSealed: false);
                    }
                    else
                    {
                        var cluster = new ConversationWorkClusterSegment();
                        _v2ClustersByKey[delta.BlockId] = cluster;
                        cluster.Sync([step], isActive: IsStreaming, Duration, collapseIfJustSealed: false);
                        Segments.Add(cluster);
                        _lastV2Cluster = cluster;
                    }
                    OnPropertyChanged(nameof(WorkStepCount));
                }
                else
                {
                    var nextText = string.IsNullOrEmpty(delta.AppendText) ? step.ThoughtText : step.ThoughtText + delta.AppendText;
                    step.UpdateThought(nextText, delta.IsStreaming ?? step.IsRunning);
                    _lastV2Cluster?.Refresh();
                }

                if (!string.IsNullOrEmpty(delta.AppendText))
                {
                    Thought = string.IsNullOrEmpty(Thought) ? delta.AppendText : Thought + delta.AppendText;
                }
                RefreshWorkSummary();
                SyncLiveTicker();
                if (!hadV2)
                {
                    OnPropertyChanged(nameof(UsesInterleavedSegments));
                    OnPropertyChanged(nameof(ShowLegacyWorkArea));
                    OnPropertyChanged(nameof(ShowLegacyText));
                }
                if (hadWork != HasWorkArea)
                {
                    OnPropertyChanged(nameof(HasWorkArea));
                    OnPropertyChanged(nameof(ShowLegacyWorkArea));
                    OnPropertyChanged(nameof(ShowStandaloneDuration));
                }
                if (hadExpandable != CanExpandWork) OnPropertyChanged(nameof(CanExpandWork));
                break;
            }
        }
    }

    /// <summary>
    /// Synchronizes the unified work steps, summary counts, and 3-line sliding ticker in one pass after a remote update.
    /// Automatically collapses the work area when streaming finishes.
    /// </summary>
    public void SyncWorkArea()
    {
        if (_usesV2Blocks)
        {
            _usesV2Blocks = false;
            Segments.Clear();
            OnPropertyChanged(nameof(UsesInterleavedSegments));
            OnPropertyChanged(nameof(ShowLegacyWorkArea));
            OnPropertyChanged(nameof(ShowLegacyText));
        }
        var hadWork = HasWorkArea;
        var hadExpandable = CanExpandWork;
        var prevCount = _workSteps.Count;

        // Auto-collapse once a streaming turn finishes so only 1 summary line + clean reply text remain.
        if (_wasStreaming && !IsStreaming && IsWorkExpanded)
        {
            IsWorkExpanded = false;
        }
        _wasStreaming = IsStreaming;

        _workSteps.Clear();

        // 1. Thought step (reused in place across updates so expansion state stays intact while open).
        if (HasThought)
        {
            var thoughtActive = IsStreaming && !HasText && Tools.Count == 0;
            _thoughtStep ??= ConversationWorkStep.CreateThought(Thought!, thoughtActive);
            _thoughtStep.UpdateThought(Thought!, thoughtActive);
            _workSteps.Add(_thoughtStep);
        }
        else
        {
            _thoughtStep = null;
        }

        // 2. Tool steps and folded intermediate text notes in chronological host order.
        var noteCursor = 0;
        var noteStepIdx = 0;
        void AppendNotesUpTo(int toolIndex)
        {
            while (noteCursor < Notes.Count && Notes[noteCursor].BeforeToolIndex <= toolIndex)
            {
                var note = Notes[noteCursor];
                if (!string.IsNullOrWhiteSpace(note.Text))
                {
                    ConversationWorkStep noteStep;
                    if (noteStepIdx < _noteSteps.Count)
                    {
                        noteStep = _noteSteps[noteStepIdx];
                        noteStep.UpdateText(note.Text);
                    }
                    else
                    {
                        noteStep = ConversationWorkStep.CreateText(note.Text);
                        _noteSteps.Add(noteStep);
                    }
                    noteStepIdx++;
                    _workSteps.Add(noteStep);
                }
                noteCursor++;
            }
        }

        if (Tools.Count > 0)
        {
            var liveIds = _toolStepsById.Count > 0 ? new HashSet<string>(StringComparer.Ordinal) : null;
            for (var i = 0; i < Tools.Count; i++)
            {
                AppendNotesUpTo(i);
                var tool = Tools[i];
                liveIds?.Add(tool.Id);
                if (!_toolStepsById.TryGetValue(tool.Id, out var step))
                {
                    step = ConversationWorkStep.CreateTool(tool);
                    _toolStepsById[tool.Id] = step;
                }
                else
                {
                    step.NotifyToolUpdated();
                }
                _workSteps.Add(step);
            }
            if (liveIds is not null && _toolStepsById.Count > liveIds.Count)
            {
                foreach (var stale in _toolStepsById.Keys.Where(k => !liveIds.Contains(k)).ToList())
                {
                    _toolStepsById.Remove(stale);
                }
            }
        }
        else if (_toolStepsById.Count > 0)
        {
            _toolStepsById.Clear();
        }
        AppendNotesUpTo(int.MaxValue);
        if (noteStepIdx < _noteSteps.Count)
        {
            _noteSteps.RemoveRange(noteStepIdx, _noteSteps.Count - noteStepIdx);
        }

        // 3. Plan step.
        if (HasPlan)
        {
            _planStep ??= ConversationWorkStep.CreatePlan(Plan, PlanText);
            _planStep.UpdatePlan(Plan, PlanText);
            _workSteps.Add(_planStep);
        }
        else
        {
            _planStep = null;
        }

        if (_expandedWorkSteps is not null)
        {
            if (_workSteps.Count == 0)
            {
                IsWorkExpanded = false;
            }
            else
            {
                ConversationTimeline.Sync(_expandedWorkSteps, _workSteps);
            }
        }

        RefreshWorkSummary();
        SyncLiveTicker();

        if (prevCount != _workSteps.Count) OnPropertyChanged(nameof(WorkStepCount));
        if (hadWork != HasWorkArea)
        {
            OnPropertyChanged(nameof(HasWorkArea));
            OnPropertyChanged(nameof(ShowLegacyWorkArea));
            OnPropertyChanged(nameof(ShowStandaloneDuration));
        }
        if (hadExpandable != CanExpandWork) OnPropertyChanged(nameof(CanExpandWork));
    }

    private bool HasAnyRunningTool()
    {
        for (var i = 0; i < Tools.Count; i++)
        {
            if (Tools[i].IsRunning) return true;
        }
        return false;
    }

    private void SyncLiveTicker()
    {
        if (ShowLiveTicker)
        {
            var created = _ticker is null;
            _ticker ??= new ConversationWorkTicker();
            _ticker.Sync(_workSteps);
            OnPropertyChanged(nameof(ShowLiveTicker));
            if (created) OnPropertyChanged(nameof(LiveTicker));
        }
        else
        {
            var had = _ticker is not null;
            _ticker = null;
            OnPropertyChanged(nameof(ShowLiveTicker));
            if (had) OnPropertyChanged(nameof(LiveTicker));
        }
    }

    internal static (string Title, string Counts, string Failed) FormatWorkSummary(IReadOnlyList<ConversationWorkStep> steps, bool isStreaming)
    {
        int exec = 0, search = 0, read = 0, edit = 0, fetch = 0, think = 0, plan = 0, other = 0, failed = 0;
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            if (step.IsFailed) failed++;
            switch (step.StepKind)
            {
                case ConversationWorkStepKind.Thought:
                    think++;
                    break;
                case ConversationWorkStepKind.Plan:
                    plan++;
                    break;
                case ConversationWorkStepKind.Tool:
                    switch (step.Tool?.Kind)
                    {
                        case "execute": exec++; break;
                        case "search": search++; break;
                        case "read": read++; break;
                        case "edit" or "delete" or "move": edit++; break;
                        case "fetch": fetch++; break;
                        case "think": think++; break;
                        default: other++; break;
                    }
                    break;
                case ConversationWorkStepKind.Text:
                    break;
            }
        }

        var countedSteps = exec + search + read + edit + fetch + think + plan + other;

        string nextTitle;
        string nextCounts;
        if (isStreaming)
        {
            nextTitle = MobileLangResources.Get(MobileLangResourceKind.ConversationWorkArea);
            var parts = new List<string>(6);
            if (exec > 0) parts.Add(string.Format(MobileLangResources.Get(MobileLangResourceKind.ConversationWorkCountExec), exec));
            if (search > 0) parts.Add(string.Format(MobileLangResources.Get(MobileLangResourceKind.ConversationWorkCountSearch), search));
            if (read > 0) parts.Add(string.Format(MobileLangResources.Get(MobileLangResourceKind.ConversationWorkCountRead), read));
            if (edit > 0) parts.Add(string.Format(MobileLangResources.Get(MobileLangResourceKind.ConversationWorkCountEdit), edit));
            if (fetch > 0) parts.Add(string.Format(MobileLangResources.Get(MobileLangResourceKind.ConversationWorkCountFetch), fetch));
            if (think > 0) parts.Add(string.Format(MobileLangResources.Get(MobileLangResourceKind.ConversationWorkCountThink), think));
            if (plan > 0) parts.Add(string.Format(MobileLangResources.Get(MobileLangResourceKind.ConversationWorkCountPlan), plan));
            if (other > 0) parts.Add(string.Format(MobileLangResources.Get(MobileLangResourceKind.ConversationWorkCountOther), other));
            nextCounts = parts.Count > 0
                ? string.Join(" · ", parts)
                : MobileLangResources.Get(MobileLangResourceKind.ConversationWorkPreparing);
        }
        else
        {
            nextTitle = countedSteps switch
            {
                0 => MobileLangResources.Get(MobileLangResourceKind.ConversationWorkArea),
                1 => MobileLangResources.Get(MobileLangResourceKind.ConversationWorkCompletedSingleStep),
                _ => string.Format(MobileLangResources.Get(MobileLangResourceKind.ConversationWorkCompletedSteps), countedSteps),
            };
            var parts = new List<string>(6);
            if (exec > 0) parts.Add(string.Format(MobileLangResources.Get(MobileLangResourceKind.ConversationWorkShortExec), exec));
            if (search > 0) parts.Add(string.Format(MobileLangResources.Get(MobileLangResourceKind.ConversationWorkShortSearch), search));
            if (read > 0) parts.Add(string.Format(MobileLangResources.Get(MobileLangResourceKind.ConversationWorkShortRead), read));
            if (edit > 0) parts.Add(string.Format(MobileLangResources.Get(MobileLangResourceKind.ConversationWorkShortEdit), edit));
            if (fetch > 0) parts.Add(string.Format(MobileLangResources.Get(MobileLangResourceKind.ConversationWorkShortFetch), fetch));
            if (think > 0) parts.Add(string.Format(MobileLangResources.Get(MobileLangResourceKind.ConversationWorkShortThink), think));
            if (plan > 0) parts.Add(string.Format(MobileLangResources.Get(MobileLangResourceKind.ConversationWorkShortPlan), plan));
            if (other > 0) parts.Add(string.Format(MobileLangResources.Get(MobileLangResourceKind.ConversationWorkShortOther), other));
            nextCounts = parts.Count > 0 ? $"· {string.Join(" · ", parts)}" : "";
        }

        var nextFailed = failed > 0
            ? $"· {string.Format(MobileLangResources.Get(MobileLangResourceKind.ConversationWorkFailedCount), failed)}"
            : "";

        return (nextTitle, nextCounts, nextFailed);
    }

    private void RefreshWorkSummary()
    {
        var (nextTitle, nextCounts, nextFailed) = FormatWorkSummary(_workSteps, IsStreaming);

        if (_workHeaderTitle != nextTitle)
        {
            _workHeaderTitle = nextTitle;
            OnPropertyChanged(nameof(WorkHeaderTitle));
        }
        if (_workHeaderCounts != nextCounts)
        {
            _workHeaderCounts = nextCounts;
            OnPropertyChanged(nameof(WorkHeaderCounts));
            OnPropertyChanged(nameof(HasWorkHeaderCounts));
        }
        if (_workHeaderFailedText != nextFailed)
        {
            _workHeaderFailedText = nextFailed;
            OnPropertyChanged(nameof(WorkHeaderFailedText));
            OnPropertyChanged(nameof(HasWorkFailures));
        }
    }
}

/// <summary>Category of a step inside <see cref="ConversationAssistantEntry"/>'s unified work area.</summary>
public enum ConversationWorkStepKind
{
    Thought,
    Tool,
    Plan,
    Text,
}

/// <summary>
/// One pure-text step inside a mobile assistant turn's single unified work area.
/// Details are lazy-mounted via <see cref="ExpandedDetail"/> only when tapped.
/// </summary>
public sealed partial class ConversationWorkStep : ObservableObject
{
    private const int ThoughtPreviewMaxChars = 90;

    private string _thoughtText = "";
    private string _thoughtPreview = "";
    private string _noteText = "";
    private string _notePreview = "";
    private bool _isThoughtActive;
    private IReadOnlyList<ConversationPlanItem> _planItems = [];
    private string _planPreview = "";
    private bool _lastRunning;
    private bool _lastFailed;
    private string _lastVerb = "";
    private string _lastTarget = "";
    private bool _lastHasAdded;
    private bool _lastHasRemoved;
    private string _lastAddedText = "";
    private string _lastRemovedText = "";
    private bool _lastHasCommand;
    private string _lastCommandText = "";
    private bool _lastHasPath;
    private string _lastFilePath = "";
    private string _lastMeta = "";
    private bool _lastCanExpand;

    private ConversationWorkStep(ConversationWorkStepKind stepKind) => StepKind = stepKind;

    public static ConversationWorkStep CreateThought(string text, bool isActive)
    {
        var step = new ConversationWorkStep(ConversationWorkStepKind.Thought);
        step.UpdateThought(text, isActive);
        return step;
    }

    public static ConversationWorkStep CreateText(string text)
    {
        var step = new ConversationWorkStep(ConversationWorkStepKind.Text);
        step.UpdateText(text);
        return step;
    }

    public static ConversationWorkStep CreateTool(ConversationTool tool)
    {
        var step = new ConversationWorkStep(ConversationWorkStepKind.Tool) { Tool = tool };
        step.CaptureToolSnapshot();
        return step;
    }

    public static ConversationWorkStep CreatePlan(IReadOnlyList<ConversationPlanItem> items, string preview)
    {
        var step = new ConversationWorkStep(ConversationWorkStepKind.Plan);
        step.UpdatePlan(items, preview);
        return step;
    }

    public ConversationWorkStepKind StepKind { get; }
    public ConversationTool? Tool { get; private init; }
    public IReadOnlyList<ConversationPlanItem> PlanItems => _planItems;
    public string ThoughtText => _thoughtText;
    public string NoteText => _noteText;

    [ObservableProperty] public partial bool IsExpanded { get; set; }

    public bool IsThought => StepKind == ConversationWorkStepKind.Thought;
    public bool IsTool => StepKind == ConversationWorkStepKind.Tool;
    public bool IsPlan => StepKind == ConversationWorkStepKind.Plan;
    public bool IsText => StepKind == ConversationWorkStepKind.Text;
    public bool IsProse => StepKind is ConversationWorkStepKind.Thought or ConversationWorkStepKind.Text;

    public bool IsRunning => StepKind switch
    {
        ConversationWorkStepKind.Tool => Tool!.IsRunning,
        ConversationWorkStepKind.Thought => _isThoughtActive,
        _ => false,
    };

    public bool IsFailed => StepKind == ConversationWorkStepKind.Tool && (Tool!.IsFailed || Tool.HasExitCode);
    public bool IsCompleted => !IsRunning && !IsFailed;
    public string StatusMark => IsFailed ? "✕" : IsExpanded ? "▾" : "·";

    public string Verb => StepKind switch
    {
        ConversationWorkStepKind.Thought => MobileLangResources.Get(MobileLangResourceKind.ConversationStepVerbThink),
        ConversationWorkStepKind.Plan => MobileLangResources.Get(MobileLangResourceKind.ConversationStepVerbPlan),
        ConversationWorkStepKind.Text => "",
        _ => ResolveToolVerb(Tool?.Kind, active: false, done: false),
    };

    public bool HasVerb => !string.IsNullOrEmpty(Verb);

    public string ActiveVerb => StepKind switch
    {
        ConversationWorkStepKind.Thought => MobileLangResources.Get(MobileLangResourceKind.ConversationStepVerbThinkActive),
        ConversationWorkStepKind.Plan => MobileLangResources.Get(MobileLangResourceKind.ConversationStepVerbPlanActive),
        ConversationWorkStepKind.Text => "",
        _ => ResolveToolVerb(Tool?.Kind, active: true, done: false),
    };

    public string DoneVerb => StepKind switch
    {
        ConversationWorkStepKind.Thought => MobileLangResources.Get(MobileLangResourceKind.ConversationStepVerbThinkDone),
        ConversationWorkStepKind.Plan => MobileLangResources.Get(MobileLangResourceKind.ConversationStepVerbPlanDone),
        ConversationWorkStepKind.Text => "",
        _ => ResolveToolVerb(Tool?.Kind, active: false, done: true),
    };

    public string Target => StepKind switch
    {
        ConversationWorkStepKind.Thought => _thoughtPreview,
        ConversationWorkStepKind.Text => _notePreview,
        ConversationWorkStepKind.Plan => _planPreview,
        _ => ToSingleLine(Tool!.Title) ?? Tool.Kind,
    };

    public bool HasAdded => Tool is { HasAdded: true };
    public bool HasRemoved => Tool is { HasRemoved: true };
    public string AddedText => Tool?.AddedText ?? "";
    public string RemovedText => Tool?.RemovedText ?? "";
    public bool HasCommand => Tool is { Command.Length: > 0 };
    public string CommandText => Tool?.Command is { Length: > 0 } cmd ? $"$ {cmd}" : "";
    public bool HasPath => Tool is { Path.Length: > 0 };
    public string FilePath => Tool?.Path ?? "";

    public string TickerStatText
    {
        get
        {
            if (StepKind == ConversationWorkStepKind.Tool && Tool is not null)
            {
                if (Tool.HasCounts)
                {
                    if (Tool.HasAdded && Tool.HasRemoved) return $"{Tool.AddedText} {Tool.RemovedText}";
                    return Tool.HasAdded ? Tool.AddedText : Tool.RemovedText;
                }
                if (Tool.HasExitCode) return Tool.ExitCodeText;
            }
            return "";
        }
    }

    public string MetaText
    {
        get
        {
            if (IsRunning) return MobileLangResources.Get(MobileLangResourceKind.ConversationStepRunning);
            if (StepKind == ConversationWorkStepKind.Tool && Tool is { HasExitCode: true }) return Tool.ExitCodeText;
            return "";
        }
    }

    public bool HasMeta => !string.IsNullOrEmpty(MetaText);

    public bool CanExpand => StepKind switch
    {
        ConversationWorkStepKind.Thought => !string.IsNullOrWhiteSpace(_thoughtText),
        ConversationWorkStepKind.Text => !string.IsNullOrWhiteSpace(_noteText),
        ConversationWorkStepKind.Plan => _planItems.Count > 0,
        _ => Tool is not null && (Tool.HasDetails || !string.IsNullOrEmpty(Tool.Command) || !string.IsNullOrEmpty(Tool.Path)),
    };

    /// <summary>Lazy detail binding: null when collapsed so Avalonia creates zero detail controls.</summary>
    public ConversationWorkStep? ExpandedDetail => IsExpanded && CanExpand ? this : null;

    partial void OnIsExpandedChanged(bool value)
    {
        if (Tool is not null && Tool.IsExpanded != value)
        {
            Tool.IsExpanded = value;
        }
        OnPropertyChanged(nameof(StatusMark));
        OnPropertyChanged(nameof(ExpandedDetail));
    }

    internal void UpdateThought(string text, bool isActive)
    {
        var changed = _thoughtText != text;
        var activeChanged = _isThoughtActive != isActive;
        _thoughtText = text;
        _isThoughtActive = isActive;
        if (changed)
        {
            _thoughtPreview = BuildThoughtPreview(text);
            OnPropertyChanged(nameof(ThoughtText));
            OnPropertyChanged(nameof(Target));
            OnPropertyChanged(nameof(CanExpand));
        }
        if (activeChanged)
        {
            OnPropertyChanged(nameof(IsRunning));
            OnPropertyChanged(nameof(IsCompleted));
            OnPropertyChanged(nameof(MetaText));
            OnPropertyChanged(nameof(HasMeta));
        }
    }

    internal void UpdateText(string text)
    {
        var trimmed = text.Trim();
        if (_noteText == trimmed) return;
        _noteText = trimmed;
        _notePreview = BuildTextPreview(trimmed);
        OnPropertyChanged(nameof(NoteText));
        OnPropertyChanged(nameof(Target));
        OnPropertyChanged(nameof(CanExpand));
    }

    internal void UpdatePlan(IReadOnlyList<ConversationPlanItem> items, string preview)
    {
        _planItems = items;
        _planPreview = preview;
        OnPropertyChanged(nameof(PlanItems));
        OnPropertyChanged(nameof(Target));
        OnPropertyChanged(nameof(CanExpand));
    }

    private void CaptureToolSnapshot()
    {
        _lastRunning = IsRunning;
        _lastFailed = IsFailed;
        _lastVerb = Verb;
        _lastTarget = Target;
        _lastHasAdded = HasAdded;
        _lastHasRemoved = HasRemoved;
        _lastAddedText = AddedText;
        _lastRemovedText = RemovedText;
        _lastHasCommand = HasCommand;
        _lastCommandText = CommandText;
        _lastHasPath = HasPath;
        _lastFilePath = FilePath;
        _lastMeta = MetaText;
        _lastCanExpand = CanExpand;
    }

    internal void NotifyToolUpdated()
    {
        var running = IsRunning;
        var failed = IsFailed;
        var verb = Verb;
        var target = Target;
        var hasAdded = HasAdded;
        var hasRemoved = HasRemoved;
        var addedText = AddedText;
        var removedText = RemovedText;
        var hasCommand = HasCommand;
        var commandText = CommandText;
        var hasPath = HasPath;
        var filePath = FilePath;
        var meta = MetaText;
        var canExpand = CanExpand;

        if (_lastRunning != running)
        {
            _lastRunning = running;
            OnPropertyChanged(nameof(IsRunning));
            OnPropertyChanged(nameof(IsCompleted));
            OnPropertyChanged(nameof(StatusMark));
        }
        if (_lastFailed != failed)
        {
            _lastFailed = failed;
            OnPropertyChanged(nameof(IsFailed));
            OnPropertyChanged(nameof(IsCompleted));
            OnPropertyChanged(nameof(StatusMark));
        }
        if (!string.Equals(_lastVerb, verb, StringComparison.Ordinal))
        {
            _lastVerb = verb;
            OnPropertyChanged(nameof(Verb));
            OnPropertyChanged(nameof(ActiveVerb));
            OnPropertyChanged(nameof(DoneVerb));
        }
        if (!string.Equals(_lastTarget, target, StringComparison.Ordinal))
        {
            _lastTarget = target;
            OnPropertyChanged(nameof(Target));
        }
        if (_lastHasAdded != hasAdded)
        {
            _lastHasAdded = hasAdded;
            OnPropertyChanged(nameof(HasAdded));
        }
        if (_lastHasRemoved != hasRemoved)
        {
            _lastHasRemoved = hasRemoved;
            OnPropertyChanged(nameof(HasRemoved));
        }
        if (!string.Equals(_lastAddedText, addedText, StringComparison.Ordinal))
        {
            _lastAddedText = addedText;
            OnPropertyChanged(nameof(AddedText));
        }
        if (!string.Equals(_lastRemovedText, removedText, StringComparison.Ordinal))
        {
            _lastRemovedText = removedText;
            OnPropertyChanged(nameof(RemovedText));
        }
        if (_lastHasCommand != hasCommand)
        {
            _lastHasCommand = hasCommand;
            OnPropertyChanged(nameof(HasCommand));
        }
        if (!string.Equals(_lastCommandText, commandText, StringComparison.Ordinal))
        {
            _lastCommandText = commandText;
            OnPropertyChanged(nameof(CommandText));
        }
        if (_lastHasPath != hasPath)
        {
            _lastHasPath = hasPath;
            OnPropertyChanged(nameof(HasPath));
        }
        if (!string.Equals(_lastFilePath, filePath, StringComparison.Ordinal))
        {
            _lastFilePath = filePath;
            OnPropertyChanged(nameof(FilePath));
        }
        if (!string.Equals(_lastMeta, meta, StringComparison.Ordinal))
        {
            var had = _lastMeta.Length > 0;
            _lastMeta = meta;
            OnPropertyChanged(nameof(MetaText));
            if (had != (meta.Length > 0)) OnPropertyChanged(nameof(HasMeta));
        }
        if (_lastCanExpand != canExpand)
        {
            _lastCanExpand = canExpand;
            OnPropertyChanged(nameof(CanExpand));
            if (IsExpanded) OnPropertyChanged(nameof(ExpandedDetail));
        }
    }

    private static string BuildThoughtPreview(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var end = text.Length;
        while (end > 0 && char.IsWhiteSpace(text[end - 1])) end--;
        if (end == 0) return "";
        var lineStart = text.LastIndexOf('\n', end - 1) + 1;
        var slice = text.AsSpan(lineStart, end - lineStart).Trim();
        if (slice.IsEmpty) slice = text.AsSpan(0, end).Trim();
        return slice.Length <= ThoughtPreviewMaxChars ? slice.ToString() : string.Concat(slice[..ThoughtPreviewMaxChars], "…");
    }

    private static string BuildTextPreview(string text)
    {
        var single = ToSingleLine(text);
        if (string.IsNullOrEmpty(single)) return "";
        return single.Length <= ThoughtPreviewMaxChars
            ? single
            : string.Concat(single.AsSpan(0, ThoughtPreviewMaxChars), "…");
    }

    private static string? ToSingleLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0 ? null : string.Join(' ', parts);
    }

    private static string ResolveToolVerb(string? kind, bool active, bool done) => (kind, active, done) switch
    {
        ("read", true, _) => MobileLangResources.Get(MobileLangResourceKind.ConversationStepVerbReadActive),
        ("read", false, true) => MobileLangResources.Get(MobileLangResourceKind.ConversationStepVerbReadDone),
        ("read", _, _) => MobileLangResources.Get(MobileLangResourceKind.ConversationStepVerbRead),

        ("search", true, _) => MobileLangResources.Get(MobileLangResourceKind.ConversationStepVerbSearchActive),
        ("search", false, true) => MobileLangResources.Get(MobileLangResourceKind.ConversationStepVerbSearchDone),
        ("search", _, _) => MobileLangResources.Get(MobileLangResourceKind.ConversationStepVerbSearch),

        ("edit", true, _) => MobileLangResources.Get(MobileLangResourceKind.ConversationStepVerbEditActive),
        ("edit", false, true) => MobileLangResources.Get(MobileLangResourceKind.ConversationStepVerbEditDone),
        ("edit", _, _) => MobileLangResources.Get(MobileLangResourceKind.ConversationStepVerbEdit),

        ("delete", true, _) => MobileLangResources.Get(MobileLangResourceKind.ConversationStepVerbDeleteActive),
        ("delete", false, true) => MobileLangResources.Get(MobileLangResourceKind.ConversationStepVerbDeleteDone),
        ("delete", _, _) => MobileLangResources.Get(MobileLangResourceKind.ConversationStepVerbDelete),

        ("move", true, _) => MobileLangResources.Get(MobileLangResourceKind.ConversationStepVerbMoveActive),
        ("move", false, true) => MobileLangResources.Get(MobileLangResourceKind.ConversationStepVerbMoveDone),
        ("move", _, _) => MobileLangResources.Get(MobileLangResourceKind.ConversationStepVerbMove),

        ("execute", true, _) => MobileLangResources.Get(MobileLangResourceKind.ConversationStepVerbExecActive),
        ("execute", false, true) => MobileLangResources.Get(MobileLangResourceKind.ConversationStepVerbExecDone),
        ("execute", _, _) => MobileLangResources.Get(MobileLangResourceKind.ConversationStepVerbExec),

        ("fetch", true, _) => MobileLangResources.Get(MobileLangResourceKind.ConversationStepVerbFetchActive),
        ("fetch", false, true) => MobileLangResources.Get(MobileLangResourceKind.ConversationStepVerbFetchDone),
        ("fetch", _, _) => MobileLangResources.Get(MobileLangResourceKind.ConversationStepVerbFetch),

        ("think", true, _) => MobileLangResources.Get(MobileLangResourceKind.ConversationStepVerbThinkActive),
        ("think", false, true) => MobileLangResources.Get(MobileLangResourceKind.ConversationStepVerbThinkDone),
        ("think", _, _) => MobileLangResources.Get(MobileLangResourceKind.ConversationStepVerbThink),

        (_, true, _) => MobileLangResources.Get(MobileLangResourceKind.ConversationStepVerbOtherActive),
        (_, false, true) => MobileLangResources.Get(MobileLangResourceKind.ConversationStepVerbOtherDone),
        _ => MobileLangResources.Get(MobileLangResourceKind.ConversationStepVerbOther),
    };
}

/// <summary>One fixed slot inside the mobile Scheme C 5-line sliding live ticker (mutated in place).</summary>
public sealed partial class ConversationTickerLine : ObservableObject
{
    [ObservableProperty] public partial bool IsVisible { get; set; }
    [ObservableProperty] public partial double RowOpacity { get; set; } = 1.0;
    [ObservableProperty] public partial bool IsRunning { get; set; }
    [ObservableProperty] public partial bool IsFailed { get; set; }
    [ObservableProperty] public partial bool IsThought { get; set; }
    [ObservableProperty] public partial object? StepKey { get; set; }
    [ObservableProperty] public partial string Verb { get; set; } = "";
    [ObservableProperty] public partial string Target { get; set; } = "";
    [ObservableProperty] public partial string StatText { get; set; } = "";

    public bool IsCompleted => !IsRunning && !IsFailed;
    public bool IsActiveThought => IsThought && IsRunning;
    public bool HasStat => !string.IsNullOrEmpty(StatText);

    public void SetFrom(ConversationWorkStep step, double opacity)
    {
        var running = step.IsRunning;
        var failed = step.IsFailed;
        var thought = step.IsThought;
        var activeThoughtChanged = IsActiveThought != (thought && running);
        IsVisible = true;
        RowOpacity = opacity;
        if (IsRunning != running) { IsRunning = running; OnPropertyChanged(nameof(IsCompleted)); }
        if (IsFailed != failed) { IsFailed = failed; OnPropertyChanged(nameof(IsCompleted)); }
        if (IsThought != thought) IsThought = thought;
        if (activeThoughtChanged) OnPropertyChanged(nameof(IsActiveThought));
        StepKey = step;
        Verb = running ? step.ActiveVerb : step.DoneVerb;
        Target = step.Target;
        var stat = step.TickerStatText;
        if (StatText != stat) { StatText = stat; OnPropertyChanged(nameof(HasStat)); }
    }

    public void SetPreparing(object preparingKey)
    {
        var activeThoughtChanged = !IsActiveThought;
        IsVisible = true;
        RowOpacity = 1.0;
        if (!IsRunning) { IsRunning = true; OnPropertyChanged(nameof(IsCompleted)); }
        if (IsFailed) { IsFailed = false; OnPropertyChanged(nameof(IsCompleted)); }
        if (!IsThought) IsThought = true;
        if (activeThoughtChanged) OnPropertyChanged(nameof(IsActiveThought));
        StepKey = preparingKey;
        Verb = MobileLangResources.Get(MobileLangResourceKind.ConversationStepVerbThinkActive);
        Target = MobileLangResources.Get(MobileLangResourceKind.ConversationWorkPreparing);
        if (StatText.Length > 0) { StatText = ""; OnPropertyChanged(nameof(HasStat)); }
    }

    public void CopyFrom(ConversationTickerLine source)
    {
        var activeThoughtChanged = IsActiveThought != source.IsActiveThought;
        IsVisible = source.IsVisible;
        RowOpacity = source.RowOpacity;
        if (IsRunning != source.IsRunning) { IsRunning = source.IsRunning; OnPropertyChanged(nameof(IsCompleted)); }
        if (IsFailed != source.IsFailed) { IsFailed = source.IsFailed; OnPropertyChanged(nameof(IsCompleted)); }
        if (IsThought != source.IsThought) IsThought = source.IsThought;
        if (activeThoughtChanged) OnPropertyChanged(nameof(IsActiveThought));
        StepKey = source.StepKey;
        Verb = source.Verb;
        Target = source.Target;
        if (StatText != source.StatText) { StatText = source.StatText; OnPropertyChanged(nameof(HasStat)); }
    }

    public void Clear()
    {
        IsVisible = false;
        var activeThoughtChanged = IsActiveThought;
        if (IsRunning) { IsRunning = false; OnPropertyChanged(nameof(IsCompleted)); }
        if (activeThoughtChanged) OnPropertyChanged(nameof(IsActiveThought));
        StepKey = null;
    }
}

/// <summary>Fixed 5-slot sliding live ticker container for mobile (Scheme C), mounted only while streaming &amp; collapsed.</summary>
public sealed class ConversationWorkTicker : IWorkTickerSource
{
    public const int MaxLines = WorkTickerViewport.MaxVisibleRows;

    private static readonly object PreparingKey = new();

    private readonly ConversationTickerLine[] _lines = CreateSlots(MaxLines);
    private readonly ConversationTickerLine[] _exits = CreateSlots(MaxLines);
    private readonly object?[] _prevKeys = new object?[MaxLines];
    private readonly object?[] _nextKeys = new object?[MaxLines];
    private readonly ConversationWorkStep?[] _selected = new ConversationWorkStep?[MaxLines];

    private bool _hasSynced;
    private int _prevCount;

    private static ConversationTickerLine[] CreateSlots(int count)
    {
        var slots = new ConversationTickerLine[count];
        for (var i = 0; i < count; i++) slots[i] = new ConversationTickerLine();
        return slots;
    }

    public ConversationTickerLine Line0 => _lines[0];
    public ConversationTickerLine Line1 => _lines[1];
    public ConversationTickerLine Line2 => _lines[2];
    public ConversationTickerLine Line3 => _lines[3];
    public ConversationTickerLine Line4 => _lines[4];

    internal ConversationTickerLine Exit0 => _exits[0];
    internal ConversationTickerLine Exit1 => _exits[1];
    internal ConversationTickerLine Exit2 => _exits[2];
    internal ConversationTickerLine Exit3 => _exits[3];
    internal ConversationTickerLine Exit4 => _exits[4];

    public int VisibleCount => _prevCount;

    object IWorkTickerSource.GetLine(int index) => _lines[index];
    object IWorkTickerSource.GetExit(int index) => _exits[index];

    public event Action<int, int>? Updated;

    public void ClearExiting()
    {
        for (var i = 0; i < _exits.Length; i++) _exits[i].Clear();
    }

    public void Sync(IReadOnlyList<ConversationWorkStep> steps)
    {
        Array.Clear(_selected);
        Array.Clear(_nextKeys);
        var count = 0;

        var nonTextCount = 0;
        var runningCount = 0;
        for (var i = 0; i < steps.Count; i++)
        {
            if (steps[i].StepKind == ConversationWorkStepKind.Text) continue;
            nonTextCount++;
            if (steps[i].IsRunning) runningCount++;
        }

        var preparing = nonTextCount == 0;

        if (preparing)
        {
            count = 1;
            _nextKeys[0] = PreparingKey;
        }
        else
        {
            void Push(ConversationWorkStep item)
            {
                _selected[count] = item;
                _nextKeys[count] = item;
                count++;
            }

            if (runningCount >= MaxLines)
            {
                var skipped = runningCount - MaxLines;
                for (var i = 0; i < steps.Count && count < MaxLines; i++)
                {
                    if (steps[i].StepKind == ConversationWorkStepKind.Text || !steps[i].IsRunning) continue;
                    if (skipped > 0) { skipped--; continue; }
                    Push(steps[i]);
                }
            }
            else if (runningCount > 0)
            {
                var doneSlots = MaxLines - runningCount;
                var totalDone = nonTextCount - runningCount;
                var skipDone = Math.Max(0, totalDone - doneSlots);
                for (var i = 0; i < steps.Count && count < doneSlots; i++)
                {
                    if (steps[i].StepKind == ConversationWorkStepKind.Text || steps[i].IsRunning) continue;
                    if (skipDone > 0) { skipDone--; continue; }
                    Push(steps[i]);
                }
                for (var i = 0; i < steps.Count && count < MaxLines; i++)
                {
                    if (steps[i].StepKind != ConversationWorkStepKind.Text && steps[i].IsRunning) Push(steps[i]);
                }
            }
            else
            {
                var skip = Math.Max(0, nonTextCount - MaxLines);
                for (var i = 0; i < steps.Count && count < MaxLines; i++)
                {
                    if (steps[i].StepKind == ConversationWorkStepKind.Text) continue;
                    if (skip > 0) { skip--; continue; }
                    Push(steps[i]);
                }
            }
        }

        var shift = _hasSynced
            ? WorkTickerShift.Compute(_prevKeys, _prevCount, _nextKeys, count)
            : 0;
        var prevCount = _prevCount;

        if (shift > 0)
        {
            ShiftExiting(shift);
        }

        if (preparing)
        {
            _lines[0].SetPreparing(PreparingKey);
            for (var i = 1; i < MaxLines; i++) _lines[i].Clear();
        }
        else
        {
            for (var i = 0; i < count; i++)
            {
                _lines[i].SetFrom(_selected[i]!, WorkTickerViewport.ComputeRowOpacity(i, count));
            }
            for (var i = count; i < MaxLines; i++) _lines[i].Clear();
        }

        var wasSynced = _hasSynced;
        _hasSynced = true;
        _prevCount = count;
        Array.Copy(_nextKeys, _prevKeys, MaxLines);

        if (wasSynced && (shift > 0 || prevCount != count))
        {
            Updated?.Invoke(shift, count);
        }
    }

    private void ShiftExiting(int shift)
    {
        var clamped = Math.Clamp(shift, 1, MaxLines);
        for (var dst = MaxLines - 1; dst >= clamped; dst--)
        {
            _exits[dst].CopyFrom(_exits[dst - clamped]);
        }
        for (var i = 0; i < clamped; i++)
        {
            _exits[clamped - 1 - i].CopyFrom(_lines[i]);
        }
    }
}

/// <summary>One tool call of a turn.</summary>
public sealed partial class ConversationTool(string id) : ObservableObject
{
    public string Id { get; } = id;
    [ObservableProperty] public partial string Title { get; set; } = "";
    /// <summary>ACP's kind: <c>read</c>, <c>edit</c>, <c>delete</c>, <c>move</c>, <c>search</c>, <c>execute</c>, <c>think</c>, <c>fetch</c>, <c>other</c>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEdit), nameof(IsExecute), nameof(IsRead), nameof(IsSearch), nameof(IsOther))]
    public partial string Kind { get; set; } = "other";
    /// <summary><c>pending</c>, <c>in_progress</c>, <c>completed</c> or <c>failed</c>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRunning), nameof(IsFailed), nameof(IsCompleted))]
    public partial string Status { get; set; } = "in_progress";
    [ObservableProperty] public partial string? Command { get; set; }
    [ObservableProperty] public partial string? Path { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCounts), nameof(HasAdded), nameof(AddedText))]
    public partial int Added { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCounts), nameof(HasRemoved), nameof(RemovedText))]
    public partial int Removed { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasExitCode), nameof(ExitCodeText))]
    public partial int? ExitCode { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOutput), nameof(HasDetails))]
    public partial string? Output { get; set; }
    /// <summary>The diff of an edit, one line each.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDiff), nameof(HasDetails))]
    public partial IReadOnlyList<ConversationDiffLine> Diff { get; set; } = [];
    /// <summary>The diff or the output is shown.</summary>
    [ObservableProperty] public partial bool IsExpanded { get; set; }

    public bool IsRunning => Status is "pending" or "in_progress";
    public bool IsFailed => Status == "failed";
    public bool IsCompleted => Status == "completed";
    public bool IsEdit => Kind is "edit" or "delete" or "move";
    public bool IsExecute => Kind == "execute";
    public bool IsRead => Kind is "read" or "fetch";
    public bool IsSearch => Kind == "search";
    public bool IsOther => !IsEdit && !IsExecute && !IsRead && !IsSearch;
    public bool HasCounts => Added > 0 || Removed > 0;
    public bool HasAdded => Added > 0;
    public bool HasRemoved => Removed > 0;
    public string AddedText => "+" + Added;
    public string RemovedText => "−" + Removed;
    public bool HasExitCode => ExitCode is not null and not 0;
    public string ExitCodeText => ExitCode is { } code ? string.Format(MobileLangResources.Get(MobileLangResourceKind.ConversationExitCode), code) : "";
    public bool HasOutput => !string.IsNullOrEmpty(Output);
    public bool HasDiff => Diff.Count > 0;
    public bool HasDetails => HasOutput || HasDiff;
}

/// <summary>A line of an edit's diff: <c>+</c> added, <c>-</c> removed, anything else unchanged.</summary>
public sealed record ConversationDiffLine(string Text)
{
    public bool IsAdded => Text.StartsWith('+');
    public bool IsRemoved => Text.StartsWith('-');
}

/// <summary>One step of a turn's plan.</summary>
/// <param name="Status"><c>pending</c>, <c>in_progress</c> or <c>completed</c>.</param>
public sealed record ConversationPlanItem(string Content, string Status)
{
    public bool IsCompleted => Status == "completed";
    public bool IsInProgress => Status == "in_progress";
    public string StatusMark => Status switch
    {
        "completed" => "✓",
        "in_progress" => "◌",
        _ => "○",
    };
}

/// <summary>The agent asks to be allowed to do something; one button per option.</summary>
public sealed partial class ConversationPermissionEntry(string id) : ConversationEntry(id)
{
    [ObservableProperty] public partial string Title { get; set; } = "";
    /// <summary>What exactly it wants to do (a command, a path).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDetail))]
    public partial string? Detail { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWarning))]
    public partial string? Warning { get; set; }
    [ObservableProperty] public partial IReadOnlyList<ConversationPermissionOption> Options { get; set; } = [];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOpen), nameof(ResolvedText))]
    public partial bool IsResolved { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ResolvedText))]
    public partial string? ResolvedSummary { get; set; }
    /// <summary>An answer was sent and the host has not closed the card yet: the buttons wait.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOpen))]
    public partial bool IsAnswering { get; set; }

    public bool HasDetail => !string.IsNullOrEmpty(Detail);
    public bool HasWarning => !string.IsNullOrEmpty(Warning);
    /// <summary>The buttons are there to tap.</summary>
    public bool IsOpen => !IsResolved && !IsAnswering;
    public string ResolvedText => ResolvedSummary is { Length: > 0 } summary ? summary : MobileLangResources.Get(MobileLangResourceKind.ConversationResolved);
}

/// <summary>A button of a permission card.</summary>
public sealed record ConversationPermissionOption(ConversationPermissionEntry Card, string Id, string Label, string? Kind)
{
    /// <summary>Allowing: the filled button.</summary>
    public bool IsAllow => Kind is "allow_once";
    public bool IsReject => Kind is "reject_once" or "reject_always";
}

/// <summary>The agent asks the person one or more questions.</summary>
public sealed partial class ConversationQuestionEntry(string id) : ConversationEntry(id)
{
    [ObservableProperty] public partial string Title { get; set; } = "";
    [ObservableProperty] public partial IReadOnlyList<ConversationQuestionField> Fields { get; set; } = [];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOpen), nameof(ResolvedText))]
    public partial bool IsResolved { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ResolvedText))]
    public partial string? ResolvedSummary { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOpen))]
    public partial bool IsAnswering { get; set; }

    public bool IsOpen => !IsResolved && !IsAnswering;
    public string ResolvedText => ResolvedSummary is { Length: > 0 } summary ? summary : MobileLangResources.Get(MobileLangResourceKind.ConversationResolved);
}

/// <summary>One question of a question card, with what the person picked or typed so far.</summary>
public sealed partial class ConversationQuestionField : ObservableObject
{
    public ConversationQuestionField(string id, string prompt, bool multiSelect, bool allowFreeText, IEnumerable<ConversationOption> choices)
    {
        Id = id;
        Prompt = prompt;
        MultiSelect = multiSelect;
        AllowFreeText = allowFreeText;
        Choices = [.. choices.Select(choice => new ConversationChoice(choice.Id, choice.Label, choice.Detail))];
        foreach (var choice in Choices) choice.PropertyChanged += OnChoiceChanged;
    }

    public string Id { get; }
    public string Prompt { get; }
    public bool MultiSelect { get; }
    public bool SingleSelect => !MultiSelect;
    public bool AllowFreeText { get; }
    public IReadOnlyList<ConversationChoice> Choices { get; }
    [ObservableProperty] public partial string FreeText { get; set; } = "";

    public bool HasPrompt => Prompt.Length > 0;

    /// <summary>True when this is the same question as <paramref name="other"/> (same id, choices and kind): what was picked can stay.</summary>
    internal bool IsSameAs(ConversationQuestionField other) =>
        Id == other.Id && MultiSelect == other.MultiSelect && AllowFreeText == other.AllowFreeText &&
        Choices.Select(choice => (choice.Id, choice.Label)).SequenceEqual(other.Choices.Select(choice => (choice.Id, choice.Label)));

    // One answer only: picking one clears the others.
    private void OnChoiceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (MultiSelect || e.PropertyName != nameof(ConversationChoice.IsSelected) || sender is not ConversationChoice { IsSelected: true } picked) return;
        foreach (var choice in Choices)
        {
            if (!ReferenceEquals(choice, picked)) choice.IsSelected = false;
        }
    }
}

/// <summary>A choice of a question.</summary>
public sealed partial class ConversationChoice(string id, string label, string? detail) : ObservableObject
{
    public string Id { get; } = id;
    public string Label { get; } = label;
    public string? Detail { get; } = detail;
    public bool HasDetail => !string.IsNullOrEmpty(Detail);
    [ObservableProperty] public partial bool IsSelected { get; set; }
}

/// <summary>What can be chosen above the input: model, mode (permissions) and effort, each with the current value.</summary>
public sealed partial class ConversationComposer : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasModels), nameof(ModelLabel), nameof(HasChoices))]
    public partial IReadOnlyList<ConversationOption> Models { get; set; } = [];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModelLabel))]
    public partial string? Model { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasModes), nameof(ModeLabel), nameof(HasChoices))]
    public partial IReadOnlyList<ConversationOption> Modes { get; set; } = [];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModeLabel))]
    public partial string? Mode { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEfforts), nameof(EffortLabel), nameof(HasChoices))]
    public partial IReadOnlyList<ConversationOption> Efforts { get; set; } = [];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EffortLabel))]
    public partial string? Effort { get; set; }

    public bool HasModels => Models.Count > 0;
    public bool HasModes => Modes.Count > 0;
    public bool HasEfforts => Efforts.Count > 0;
    public bool HasChoices => HasModels || HasModes || HasEfforts;
    public string ModelLabel => LabelOf(Models, Model);
    public string ModeLabel => LabelOf(Modes, Mode);
    public string EffortLabel => LabelOf(Efforts, Effort);

    /// <summary>The choices of one kind and the chosen one.</summary>
    public (IReadOnlyList<ConversationOption> Options, string? Current) Of(ConversationOptionKind kind) => kind switch
    {
        ConversationOptionKind.Model => (Models, Model),
        ConversationOptionKind.Mode => (Modes, Mode),
        _ => (Efforts, Effort),
    };

    // The chosen one's label; the first one's when the host names none (it uses its default).
    private static string LabelOf(IReadOnlyList<ConversationOption> options, string? id) =>
        options.FirstOrDefault(option => option.Id == id)?.Label ?? id ?? options.FirstOrDefault()?.Label ?? "";
}

/// <summary>One task in the session-level workflow task list, mirrored from the host's <c>WorkflowTasks</c>.</summary>
public sealed partial class ConversationWorkflowTask(string id) : ObservableObject
{
    public string Id { get; } = id;
    public string DisplayId => Id.StartsWith('#') ? Id : $"#{Id}";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveForm))]
    public partial string Title { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCompleted), nameof(IsInProgress), nameof(IsFailed), nameof(IsPending), nameof(HasActiveForm))]
    public partial string Status { get; set; } = "pending";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveForm))]
    public partial string? ActiveForm { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOwner))]
    public partial string? Owner { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBlockedBy), nameof(BlockedByText))]
    public partial IReadOnlyList<string> BlockedBy { get; set; } = [];

    public bool IsCompleted => Status == "completed";
    public bool IsInProgress => Status == "in_progress";
    public bool IsFailed => Status == "failed";
    public bool IsPending => !IsCompleted && !IsInProgress && !IsFailed;
    public bool HasOwner => !string.IsNullOrWhiteSpace(Owner);
    public bool HasBlockedBy => BlockedBy.Count > 0;
    public string BlockedByText => BlockedBy.Count == 0
        ? ""
        : string.Format(
            MobileLangResources.Get(MobileLangResourceKind.ConversationTaskBlockedBy),
            string.Join(", ", BlockedBy.Select(b => b.StartsWith('#') ? b : $"#{b}")));
    public bool HasActiveForm => IsInProgress
        && !string.IsNullOrWhiteSpace(ActiveForm)
        && !string.Equals(ActiveForm.Trim(), Title.Trim(), StringComparison.Ordinal);
}

/// <summary>One queued follow-up prompt waiting on the host while a turn runs.</summary>
public sealed partial class ConversationQueuedPrompt(string id) : ObservableObject
{
    public string Id { get; } = id;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewText))]
    public partial string Text { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewText), nameof(HasAttachments), nameof(AttachmentCount))]
    public partial IReadOnlyList<string> Attachments { get; set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PositionText), nameof(IsNext))]
    public partial int Position { get; set; } = 1;

    [ObservableProperty] public partial bool CanMoveUp { get; set; }
    [ObservableProperty] public partial bool CanMoveDown { get; set; }

    public string PositionText => Position.ToString();
    public bool IsNext => Position == 1;
    public int AttachmentCount => Attachments.Count;
    public bool HasAttachments => Attachments.Count > 0;

    public string PreviewText
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Text))
            {
                var sb = new System.Text.StringBuilder(Math.Min(Text.Length, 160));
                var prevSpace = false;
                foreach (var ch in Text.Trim())
                {
                    if (char.IsWhiteSpace(ch))
                    {
                        if (!prevSpace)
                        {
                            sb.Append(' ');
                            prevSpace = true;
                        }
                    }
                    else
                    {
                        sb.Append(ch);
                        prevSpace = false;
                    }
                    if (sb.Length >= 160) break;
                }
                return sb.ToString();
            }
            return Attachments.Count > 0 ? string.Join(", ", Attachments) : "";
        }
    }
}
