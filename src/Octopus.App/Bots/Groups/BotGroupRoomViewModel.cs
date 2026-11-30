using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Agents;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Plugins;
using Octopus.App.Services;
using Octopus.Core.Bots;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;
using TKCode.Arc.Localization;

namespace Octopus.App.Bots.Groups;

/// <summary>Room or thread pill in the Bot Group top bar.</summary>
public sealed partial class BotGroupRoomTabViewModel(
    string groupId,
    string? threadId,
    string title,
    bool isMainRoom,
    bool isSelected,
    int pendingApprovalCount,
    Action<string, string?> select) : ObservableObject
{
    public string GroupId { get; } = groupId;
    public string? ThreadId { get; } = threadId;
    public string Title { get; } = title;
    public bool IsMainRoom { get; } = isMainRoom;
    public LucideIconKind Icon { get; } = isMainRoom ? LucideIconKind.MessagesSquare : LucideIconKind.Hash;
    public int PendingApprovalCount { get; } = pendingApprovalCount;
    public bool HasPendingApproval => PendingApprovalCount > 0;
    public string PendingBadgeText => PendingApprovalCount > 99 ? "99+" : PendingApprovalCount.ToString();

    [ObservableProperty] public partial bool IsSelected { get; set; } = isSelected;

    [RelayCommand]
    private void Select() => select(GroupId, ThreadId);
}

/// <summary>Choice inside the composer's Reply Picker popover.</summary>
public sealed partial class BotGroupReplyModeChoiceViewModel(
    string label,
    BotGroupReplyMode mode,
    BotGroupAvatarTile? avatar,
    LucideIconKind icon,
    bool isSelected,
    Func<BotGroupReplyMode, Task> pick) : ObservableObject
{
    public string Label { get; } = label;
    public BotGroupReplyMode Mode { get; } = mode;
    public BotGroupAvatarTile? Avatar { get; } = avatar;
    public bool HasAvatar => Avatar is not null;
    public LucideIconKind Icon { get; } = icon;
    public bool IsSelected { get; } = isSelected;

    [RelayCommand]
    private Task SelectAsync() => pick(Mode);
}

/// <summary>Choice inside the composer's quick '@' mention popover.</summary>
public sealed partial class BotGroupMentionChoiceViewModel(
    string label,
    string insertToken,
    BotGroupAvatarTile? avatar,
    Action<string> insert) : ObservableObject
{
    public string Label { get; } = label;
    public string InsertToken { get; } = insertToken;
    public BotGroupAvatarTile? Avatar { get; } = avatar;
    public bool HasAvatar => Avatar is not null;

    [RelayCommand]
    private void Insert() => insert(InsertToken);
}

/// <summary>Choice inside the composer's Work / Permission Mode popover.</summary>
public sealed partial class BotGroupPermissionModeChoiceViewModel(
    string? mode,
    string label,
    string description,
    LucideIconKind icon,
    bool isSelected,
    Func<string?, Task> pick) : ObservableObject
{
    public string? Mode { get; } = mode;
    public string Label { get; } = label;
    public string Description { get; } = description;
    public LucideIconKind Icon { get; } = icon;
    public bool IsSelected { get; } = isSelected;

    [RelayCommand]
    private Task SelectAsync() => pick(Mode);
}

/// <summary>One modified / created file aggregated across member bots in the active Bot Group room.</summary>
public sealed partial class BotGroupImpactedFileItemViewModel : ObservableObject
{
    private readonly Action<string, string, string> _inspectFile;

    public BotGroupImpactedFileItemViewModel(
        BotGroupImpactedFile file,
        Action<string, string, string> inspectFile)
    {
        Path = file.Path;
        var normalized = file.Path.Replace('\\', '/');
        var slashIdx = normalized.LastIndexOf('/');
        FileName = slashIdx >= 0 && slashIdx < normalized.Length - 1
            ? normalized[(slashIdx + 1)..]
            : normalized;
        DirectoryHint = slashIdx > 0 ? normalized[..slashIdx] : "";
        HasDirectoryHint = !string.IsNullOrEmpty(DirectoryHint);
        Kind = file.Kind;
        KindBadge = file.Kind switch
        {
            "create" => PluginText.Get("新建", "New"),
            "delete" => PluginText.Get("删除", "Deleted"),
            "move" => PluginText.Get("移动", "Moved"),
            _ => PluginText.Get("修改", "Modified"),
        };
        KindIcon = file.Kind switch
        {
            "create" => LucideIconKind.FileCode,
            "delete" => LucideIconKind.CircleAlert,
            "move" => LucideIconKind.CornerDownRight,
            _ => LucideIconKind.FilePen,
        };
        BotId = file.BotId;
        BotName = file.BotName;
        BotBrush = BotGroupUiHelpers.ParseBrush(file.BotColor);
        ChatId = file.ChatId;
        AddedLines = file.AddedLines;
        RemovedLines = file.RemovedLines;
        CanInspect = !string.IsNullOrWhiteSpace(file.ChatId) || !string.IsNullOrWhiteSpace(file.Path);
        _inspectFile = inspectFile;
    }

    public string Path { get; }
    public string FileName { get; }
    public string DirectoryHint { get; }
    public bool HasDirectoryHint { get; }
    public string Kind { get; }
    public string KindBadge { get; }
    public LucideIconKind KindIcon { get; }
    public string BotId { get; }
    public string BotName { get; }
    public IBrush BotBrush { get; }
    public string ChatId { get; }
    public int AddedLines { get; }
    public int RemovedLines { get; }
    public bool HasAddedLines => AddedLines > 0;
    public bool HasRemovedLines => RemovedLines > 0;
    public bool HasLineStats => AddedLines > 0 || RemovedLines > 0;
    public string AddedText => $"+{AddedLines}";
    public string RemovedText => $"-{RemovedLines}";
    public bool CanInspect { get; }

    [RelayCommand]
    private void Inspect()
    {
        if (CanInspect)
        {
            _inspectFile(BotId, ChatId, Path);
        }
    }
}

/// <summary>One clickable permission option button inside <see cref="BotGroupApprovalItemViewModel"/>.</summary>
public sealed partial class BotGroupApprovalOptionViewModel(
    string optionId,
    string label,
    ButtonVariant variant,
    Action<string> choose) : ObservableObject
{
    public string OptionId { get; } = optionId;
    public string Label { get; } = label;
    public ButtonVariant Variant { get; } = variant;

    [RelayCommand]
    private void Choose() => choose(OptionId);
}

/// <summary>One pending member approval rendered in the unified Approval Dock above the composer.</summary>
public sealed class BotGroupApprovalItemViewModel
{
    public BotGroupApprovalItemViewModel(
        BotGroupPendingApproval approval,
        BotGroupAvatarTile avatar,
        Action<string, string?> respond)
    {
        ApprovalId = approval.ApprovalId;
        BotId = approval.BotId;
        BotName = approval.BotName;
        Avatar = avatar;
        HeaderLabel = AppLangResources.Format(AppLangResourceKind.BotGroupApprovalNeedsYou, approval.BotName);
        Title = approval.Title;
        Detail = approval.Detail;
        HasDetail = !string.IsNullOrWhiteSpace(approval.Detail);
        WarningMessage = approval.WarningMessage;
        HasWarning = !string.IsNullOrWhiteSpace(approval.WarningMessage);

        var options = new List<BotGroupApprovalOptionViewModel>(approval.Options.Count);
        var hasPrimaryAllow = false;
        foreach (var opt in approval.Options)
        {
            var isReject = opt.Kind.StartsWith("reject", StringComparison.OrdinalIgnoreCase);
            var isAllow = opt.Kind.StartsWith("allow", StringComparison.OrdinalIgnoreCase);
            ButtonVariant variant;
            if (isAllow && !hasPrimaryAllow)
            {
                variant = ButtonVariant.Primary;
                hasPrimaryAllow = true;
            }
            else if (isReject)
            {
                variant = ButtonVariant.Danger;
            }
            else
            {
                variant = ButtonVariant.Secondary;
            }
            var label = string.IsNullOrWhiteSpace(opt.Name) ? opt.OptionId : opt.Name;
            options.Add(new BotGroupApprovalOptionViewModel(opt.OptionId, label, variant, id => respond(approval.ApprovalId, id)));
        }
        Options = options;
    }

    public string ApprovalId { get; }
    public string BotId { get; }
    public string BotName { get; }
    public BotGroupAvatarTile Avatar { get; }
    public string HeaderLabel { get; }
    public string Title { get; }
    public string? Detail { get; }
    public bool HasDetail { get; }
    public string? WarningMessage { get; }
    public bool HasWarning { get; }
    public IReadOnlyList<BotGroupApprovalOptionViewModel> Options { get; }
}

/// <summary>One Bot Turn card nested under a <see cref="BotGroupMessageItemViewModel"/>.</summary>
public sealed partial class BotGroupTurnItemViewModel : ObservableObject
{
    /// <summary>
    /// While a turn is actively streaming beyond this length, render plain selectable text instead of
    /// repeatedly re-parsing the entire Markdown tree on every flush; switches to full Markdown on completion.
    /// </summary>
    public const int PlainStreamingThresholdChars = 2048;

    private readonly Func<string, Task> _stopBot;
    private readonly Action<string> _replyBot;
    private readonly Action<string, string> _inspectSession;

    private BotGroupTurnStatus _status;
    private string _statusLabel = "";
    private string? _errorText;
    private bool _lastHasBody;
    private bool _lastCanCopy;
    private bool _lastUsePlain;
    private bool _lastUseMarkdown;
    private string _lastRenderedMarkdown = "";
    private string _lastStreamingPlain = "";
    private string _lastCopyableText = "";

    public BotGroupTurnItemViewModel(
        BotGroupTurn turn,
        BotGroupAvatarTile avatar,
        string agentName,
        string? streamingPreview,
        Func<string, Task> stopBot,
        Action<string> replyBot,
        Action<string, string> inspectSession)
    {
        OperationId = turn.OperationId;
        BotId = turn.BotId;
        ChatId = turn.ChatId;
        BotName = turn.BotName;
        Avatar = avatar;
        AgentName = agentName;
        AgentAccent = NewBotDialogViewModel.AgentAccent(turn.AgentId);
        CanInspect = !string.IsNullOrWhiteSpace(turn.ChatId);
        _stopBot = stopBot;
        _replyBot = replyBot;
        _inspectSession = inspectSession;

        _status = turn.Status;
        _statusLabel = FormatStatusLabel(turn.Status);
        _errorText = turn.Error;
        BodyMarkdown = IsRunning && !string.IsNullOrWhiteSpace(streamingPreview)
            ? streamingPreview!
            : (turn.Reply ?? "");
        SyncBodyProjection(forceNotify: false);
    }

    public string OperationId { get; }
    public string BotId { get; }
    public string ChatId { get; }
    public string BotName { get; }
    public BotGroupAvatarTile Avatar { get; }
    public string AgentName { get; }
    public IBrush AgentAccent { get; }
    public bool CanInspect { get; }

    public BotGroupTurnStatus Status => _status;
    public bool IsQueued => _status == BotGroupTurnStatus.Queued;
    public bool IsRunning => _status == BotGroupTurnStatus.Running;
    public bool IsCompleted => _status == BotGroupTurnStatus.Completed;
    public bool IsStopped => _status == BotGroupTurnStatus.Stopped;
    public bool IsFailed => _status == BotGroupTurnStatus.Failed;
    public bool IsActive => IsQueued || IsRunning;
    public string StatusLabel => _statusLabel;
    public string? ErrorText => _errorText;
    public bool HasError => !string.IsNullOrWhiteSpace(_errorText);

    [ObservableProperty] public partial string BodyMarkdown { get; set; } = "";

    public bool HasBody => !string.IsNullOrWhiteSpace(BodyMarkdown);
    public bool CanCopy => HasBody || HasError;
    public string CopyableText => !string.IsNullOrWhiteSpace(BodyMarkdown) ? BodyMarkdown : (_errorText ?? "");
    public bool UsePlainStreamingBody => IsRunning && HasBody && BodyMarkdown.Length > PlainStreamingThresholdChars;
    public bool UseMarkdownBody => HasBody && !UsePlainStreamingBody;
    public string RenderedMarkdown => UseMarkdownBody ? BodyMarkdown : "";
    public string StreamingPlainText => UsePlainStreamingBody ? BodyMarkdown : "";

    partial void OnBodyMarkdownChanged(string value) => SyncBodyProjection(forceNotify: true);

    /// <summary>Applies a throttled streaming preview in-place while the turn is running.</summary>
    public void ApplyStreamingPreview(string previewText)
    {
        if (!IsRunning)
        {
            return;
        }
        if (!string.Equals(BodyMarkdown, previewText, StringComparison.Ordinal))
        {
            BodyMarkdown = previewText;
        }
    }

    /// <summary>Updates status, reply, and error fields in-place without destroying the card's visual tree.</summary>
    public void UpdateFrom(BotGroupTurn turn, string? streamingPreview)
    {
        var statusChanged = _status != turn.Status;
        var nextStatusLabel = FormatStatusLabel(turn.Status);
        var labelChanged = !string.Equals(_statusLabel, nextStatusLabel, StringComparison.Ordinal);
        if (statusChanged || labelChanged)
        {
            _status = turn.Status;
            _statusLabel = nextStatusLabel;
            if (statusChanged)
            {
                OnPropertyChanged(nameof(Status));
                OnPropertyChanged(nameof(IsQueued));
                OnPropertyChanged(nameof(IsRunning));
                OnPropertyChanged(nameof(IsCompleted));
                OnPropertyChanged(nameof(IsStopped));
                OnPropertyChanged(nameof(IsFailed));
                OnPropertyChanged(nameof(IsActive));
            }
            if (labelChanged)
            {
                OnPropertyChanged(nameof(StatusLabel));
            }
        }

        if (!string.Equals(_errorText, turn.Error, StringComparison.Ordinal))
        {
            var hadError = HasError;
            _errorText = turn.Error;
            OnPropertyChanged(nameof(ErrorText));
            if (hadError != HasError)
            {
                OnPropertyChanged(nameof(HasError));
            }
        }

        string nextBody;
        if (turn.Status == BotGroupTurnStatus.Running)
        {
            nextBody = !string.IsNullOrWhiteSpace(streamingPreview)
                ? streamingPreview!
                : (!string.IsNullOrWhiteSpace(BodyMarkdown) ? BodyMarkdown : (turn.Reply ?? ""));
        }
        else
        {
            nextBody = turn.Reply ?? "";
        }

        if (!string.Equals(BodyMarkdown, nextBody, StringComparison.Ordinal))
        {
            BodyMarkdown = nextBody;
        }
        else
        {
            SyncBodyProjection(forceNotify: true);
        }
    }

    private void SyncBodyProjection(bool forceNotify)
    {
        var hasBody = HasBody;
        var canCopy = CanCopy;
        var usePlain = UsePlainStreamingBody;
        var useMarkdown = UseMarkdownBody;
        var renderedMd = RenderedMarkdown;
        var streamingPlain = StreamingPlainText;
        var copyable = CopyableText;

        if (!forceNotify)
        {
            _lastHasBody = hasBody;
            _lastCanCopy = canCopy;
            _lastUsePlain = usePlain;
            _lastUseMarkdown = useMarkdown;
            _lastRenderedMarkdown = renderedMd;
            _lastStreamingPlain = streamingPlain;
            _lastCopyableText = copyable;
            return;
        }

        if (_lastHasBody != hasBody)
        {
            _lastHasBody = hasBody;
            OnPropertyChanged(nameof(HasBody));
        }
        if (_lastCanCopy != canCopy)
        {
            _lastCanCopy = canCopy;
            OnPropertyChanged(nameof(CanCopy));
        }
        if (_lastUsePlain != usePlain)
        {
            _lastUsePlain = usePlain;
            OnPropertyChanged(nameof(UsePlainStreamingBody));
        }
        if (_lastUseMarkdown != useMarkdown)
        {
            _lastUseMarkdown = useMarkdown;
            OnPropertyChanged(nameof(UseMarkdownBody));
        }
        if (!string.Equals(_lastRenderedMarkdown, renderedMd, StringComparison.Ordinal))
        {
            _lastRenderedMarkdown = renderedMd;
            OnPropertyChanged(nameof(RenderedMarkdown));
        }
        if (!string.Equals(_lastStreamingPlain, streamingPlain, StringComparison.Ordinal))
        {
            _lastStreamingPlain = streamingPlain;
            OnPropertyChanged(nameof(StreamingPlainText));
        }
        if (!string.Equals(_lastCopyableText, copyable, StringComparison.Ordinal))
        {
            _lastCopyableText = copyable;
            OnPropertyChanged(nameof(CopyableText));
        }
    }

    private static string FormatStatusLabel(BotGroupTurnStatus status) => status switch
    {
        BotGroupTurnStatus.Queued => AppLangResources.Get(AppLangResourceKind.BotGroupTurnQueued),
        BotGroupTurnStatus.Running => AppLangResources.Get(AppLangResourceKind.BotGroupTurnRunning),
        BotGroupTurnStatus.Completed => AppLangResources.Get(AppLangResourceKind.BotGroupTurnCompleted),
        BotGroupTurnStatus.Stopped => AppLangResources.Get(AppLangResourceKind.BotGroupTurnStopped),
        _ => AppLangResources.Get(AppLangResourceKind.BotGroupTurnFailed),
    };

    [RelayCommand]
    private Task StopAsync() => _stopBot(BotId);

    [RelayCommand]
    private void Reply() => _replyBot(BotId);

    [RelayCommand]
    private void Inspect()
    {
        if (CanInspect)
        {
            _inspectSession(BotId, ChatId);
        }
    }
}

/// <summary>One transcript entry: an owner post, a bot handoff line, or a hop-limit pause notice, plus its Bot Turn cards.</summary>
public sealed partial class BotGroupMessageItemViewModel : ObservableObject
{
    private readonly Func<string, Task> _continueHandoff;
    private bool _isHopLimitPaused;
    private string? _pausedTargetsText;

    public BotGroupMessageItemViewModel(
        BotGroupMessage message,
        IReadOnlyList<BotGroupMentionSegment> mentionSegments,
        string? handoffText,
        string? handoffContent,
        IReadOnlyList<BotGroupMentionSegment> handoffContentSegments,
        string? pausedTargetsText,
        IReadOnlyList<BotGroupTurnItemViewModel> turns,
        Func<string, Task> continueHandoff)
    {
        MessageId = message.Id;
        Sequence = message.Sequence;
        IsOwner = message.IsOwner;
        _isHopLimitPaused = !message.IsOwner && message.PausedByHopLimit;
        IsHandoffLine = !message.IsOwner && !message.PausedByHopLimit && message.IsMentionHandoff;
        Text = message.Text;
        MentionSegments = mentionSegments;
        HandoffText = handoffText ?? message.Text;
        HandoffContent = string.IsNullOrWhiteSpace(handoffContent) ? null : handoffContent.Trim();
        HandoffContentSegments = handoffContentSegments;
        var requesterName = string.IsNullOrWhiteSpace(message.RequesterBotName) ? "Bot" : message.RequesterBotName!;
        HandoffRequesterLabel = PluginText.Get($"来自 @{requesterName}", $"From @{requesterName}");
        HandoffToggleTooltip = HasHandoffContent
            ? PluginText.Get("点击查看 @ 的具体内容", "Click to view @mention content")
            : HandoffText;
        _pausedTargetsText = pausedTargetsText;
        TimeText = message.CreatedAt.ToLocalTime().ToString("HH:mm");
        Turns = new ObservableCollection<BotGroupTurnItemViewModel>(turns);
        _continueHandoff = continueHandoff;
    }

    public string MessageId { get; }
    public long Sequence { get; }
    public bool IsOwner { get; }
    public bool IsHandoffLine { get; }
    public bool IsHopLimitPaused => _isHopLimitPaused;
    public string Text { get; }
    public string CopyableText => Text;
    public bool CanCopy => !string.IsNullOrWhiteSpace(Text);
    public IReadOnlyList<BotGroupMentionSegment> MentionSegments { get; }
    public string HandoffText { get; }
    public string? HandoffContent { get; }
    public bool HasHandoffContent => !string.IsNullOrWhiteSpace(HandoffContent);
    public IReadOnlyList<BotGroupMentionSegment> HandoffContentSegments { get; }
    public string HandoffRequesterLabel { get; }
    public string HandoffToggleTooltip { get; }
    public string? PausedTargetsText => _pausedTargetsText;
    public bool HasPausedTargets => !string.IsNullOrWhiteSpace(_pausedTargetsText);
    public string TimeText { get; }
    public ObservableCollection<BotGroupTurnItemViewModel> Turns { get; }
    public bool HasTurns => Turns.Count > 0;

    [ObservableProperty] public partial bool IsResuming { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HandoffChevronIcon))]
    public partial bool IsHandoffExpanded { get; set; }

    public LucideIconKind HandoffChevronIcon => IsHandoffExpanded ? LucideIconKind.ChevronDown : LucideIconKind.ChevronRight;

    [RelayCommand]
    private void ToggleHandoffExpanded()
    {
        if (HasHandoffContent)
        {
            IsHandoffExpanded = !IsHandoffExpanded;
        }
    }

    public void UpdateFrom(BotGroupMessage message, string? pausedTargetsText)
    {
        var nextPaused = !message.IsOwner && message.PausedByHopLimit;
        if (_isHopLimitPaused != nextPaused)
        {
            _isHopLimitPaused = nextPaused;
            OnPropertyChanged(nameof(IsHopLimitPaused));
        }
        if (!string.Equals(_pausedTargetsText, pausedTargetsText, StringComparison.Ordinal))
        {
            var hadTargets = HasPausedTargets;
            _pausedTargetsText = pausedTargetsText;
            OnPropertyChanged(nameof(PausedTargetsText));
            if (hadTargets != HasPausedTargets)
            {
                OnPropertyChanged(nameof(HasPausedTargets));
            }
        }
    }

    public void AppendTurn(BotGroupTurnItemViewModel turn)
    {
        var hadTurns = HasTurns;
        Turns.Add(turn);
        if (!hadTurns)
        {
            OnPropertyChanged(nameof(HasTurns));
        }
    }

    [RelayCommand]
    private async Task ContinueHandoffAsync()
    {
        if (IsResuming)
        {
            return;
        }
        IsResuming = true;
        try
        {
            await _continueHandoff(MessageId);
        }
        finally
        {
            IsResuming = false;
        }
    }
}

/// <summary>Center workspace ViewModel for an active multi-bot Group Room (or thread).</summary>
public sealed partial class BotGroupRoomViewModel : ObservableObject, IDisposable
{
    private const int PageStep = 60;

    private readonly IBotGroupService _groups;
    private readonly IBotService _bots;
    private readonly IDialogService _dialogs;
    private readonly IAgentCatalog _catalog;
    private readonly IProjectIconStore? _icons;
    private readonly Dictionary<string, BotGroupTurnItemViewModel> _turnsByOp = new(StringComparer.Ordinal);
    private readonly EventHandler<BotChangedEventArgs> _onBotsChanged;

    private readonly object _streamGate = new();
    private readonly Dictionary<string, string> _pendingStreamPreviews = new(StringComparer.Ordinal);
    private Timer? _streamFlushTimer;
    private bool _streamFlushScheduled;
    private bool _disposed;

    private volatile string? _activeGroupId;
    private volatile string? _activeThreadId;
    private int _loadedLimit = PageStep;
    private long _lastMessageSequence;
    private int _lastGroupRevision = -1;
    private int _lastThreadCount = -1;

    public BotGroupRoomViewModel(
        IBotGroupService groups,
        IBotService bots,
        IDialogService dialogs,
        IAgentCatalog catalog,
        IProjectIconStore? icons = null)
    {
        _groups = groups;
        _bots = bots;
        _dialogs = dialogs;
        _catalog = catalog;
        _icons = icons;
        _onBotsChanged = (_, _) => UiContext.Run(() =>
        {
            if (!_disposed && _activeGroupId is not null)
            {
                Refresh(scrollToBottomIfNew: false);
            }
        });

        _groups.Changed += OnGroupsChanged;
        _groups.StreamingUpdated += OnStreamingUpdated;
        _bots.Changed += _onBotsChanged;
        ArcLanguage.Changed += OnLanguageChanged;

        Refresh(scrollToBottomIfNew: true);
    }

    /// <summary>Coalescing window for live streaming deltas to keep Markdown/text layout smooth at 60fps.</summary>
    internal TimeSpan StreamingThrottleInterval { get; set; } = TimeSpan.FromMilliseconds(100);

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e) =>
        UiContext.Run(() =>
        {
            if (_disposed)
            {
                return;
            }
            Refresh(scrollToBottomIfNew: false);
            OnPropertyChanged(nameof(ImpactedFilesSummaryText));
            OnPropertyChanged(nameof(ImpactedFilesHeading));
            OnPropertyChanged(nameof(ImpactedFilesSubheading));
        });

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _groups.Changed -= OnGroupsChanged;
        _groups.StreamingUpdated -= OnStreamingUpdated;
        _bots.Changed -= _onBotsChanged;
        ArcLanguage.Changed -= OnLanguageChanged;

        lock (_streamGate)
        {
            _pendingStreamPreviews.Clear();
            _streamFlushScheduled = false;
            _streamFlushTimer?.Dispose();
            _streamFlushTimer = null;
        }
    }

    public ObservableCollection<BotGroupAvatarTile> GroupAvatars { get; } = [];
    public ObservableCollection<BotGroupRoomTabViewModel> RoomTabs { get; } = [];
    public ObservableCollection<BotGroupMessageItemViewModel> Messages { get; } = [];
    public ObservableCollection<BotGroupApprovalItemViewModel> Approvals { get; } = [];
    public ObservableCollection<SelectOption> ApprovalSelectorOptions { get; } = [];
    public ObservableCollection<BotGroupReplyModeChoiceViewModel> ReplyModeChoices { get; } = [];
    public ObservableCollection<BotGroupMentionChoiceViewModel> MentionChoices { get; } = [];
    public ObservableCollection<BotGroupPermissionModeChoiceViewModel> PermissionModeChoices { get; } = [];
    public ObservableCollection<BotGroupImpactedFileItemViewModel> ImpactedFiles { get; } = [];

    public event EventHandler<bool>? ScrollToBottomRequested;
    public event EventHandler? FocusComposerRequested;

    [ObservableProperty] public partial bool HasGroup { get; private set; }
    [ObservableProperty] public partial string GroupName { get; private set; } = "";
    [ObservableProperty] public partial string MemberCountText { get; private set; } = "";
    [ObservableProperty] public partial bool HasSingleAvatar { get; private set; }
    [ObservableProperty] public partial bool HasMultiAvatar { get; private set; }
    [ObservableProperty] public partial BotGroupAvatarTile? SingleAvatar { get; private set; }
    [ObservableProperty] public partial bool IsWorking { get; private set; }
    [ObservableProperty] public partial bool HasEarlier { get; private set; }
    [ObservableProperty] public partial bool IsTranscriptEmpty { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasImpactedFiles), nameof(ImpactedFilesSummaryText))]
    public partial int ImpactedFileCount { get; private set; }

    [ObservableProperty] public partial bool IsImpactedFilesOpen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMultipleApprovals), nameof(ApprovalCountText))]
    public partial bool HasApprovals { get; private set; }

    [ObservableProperty] public partial int ApprovalCount { get; private set; }
    [ObservableProperty] public partial string? SelectedApprovalId { get; set; }
    [ObservableProperty] public partial BotGroupApprovalItemViewModel? SelectedApproval { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSend))]
    public partial string ComposerText { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSend))]
    public partial bool IsSending { get; private set; }

    [ObservableProperty] public partial string AudiencePreviewText { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSend))]
    public partial bool HasAudienceError { get; private set; }

    [ObservableProperty] public partial string AudienceErrorText { get; private set; } = "";
    [ObservableProperty] public partial string? SendErrorText { get; private set; }
    [ObservableProperty] public partial bool HasSendError { get; private set; }
    [ObservableProperty] public partial bool IsReplyPickerOpen { get; set; }
    [ObservableProperty] public partial bool IsMentionPickerOpen { get; set; }
    [ObservableProperty] public partial bool IsPermissionPickerOpen { get; set; }
    [ObservableProperty] public partial string PermissionModePrefix { get; private set; } = "";
    [ObservableProperty] public partial string PermissionModeHeading { get; private set; } = "";
    [ObservableProperty] public partial string PermissionModeLabel { get; private set; } = "";
    [ObservableProperty] public partial LucideIconKind PermissionModeIcon { get; private set; } = LucideIconKind.Shield;
    [ObservableProperty] public partial bool IsAutoApproveMode { get; private set; }
    [ObservableProperty] public partial bool IsReadOnlyMode { get; private set; }

    public bool HasMultipleApprovals => ApprovalCount > 1;
    public string ApprovalCountText => AppLangResources.Format(AppLangResourceKind.BotGroupApprovalCount, ApprovalCount);
    public bool CanSend => HasGroup && !IsSending && !HasAudienceError && !string.IsNullOrWhiteSpace(ComposerText);
    public bool HasImpactedFiles => ImpactedFileCount > 0;
    public string ImpactedFilesSummaryText => PluginText.Get(
        $"{ImpactedFileCount} 个文件变更",
        ImpactedFileCount == 1 ? "1 file changed" : $"{ImpactedFileCount} files changed");
    public string ImpactedFilesHeading => PluginText.Get("团队变更文件", "Team impacted files");
    public string ImpactedFilesSubheading => PluginText.Get("点击查看对应 Bot 会话", "Click to inspect bot session");

    partial void OnIsReplyPickerOpenChanged(bool value)
    {
        if (value)
        {
            IsMentionPickerOpen = false;
            IsPermissionPickerOpen = false;
        }
    }

    partial void OnIsMentionPickerOpenChanged(bool value)
    {
        if (value)
        {
            IsReplyPickerOpen = false;
            IsPermissionPickerOpen = false;
        }
    }

    partial void OnIsPermissionPickerOpenChanged(bool value)
    {
        if (value)
        {
            IsReplyPickerOpen = false;
            IsMentionPickerOpen = false;
        }
    }

    partial void OnComposerTextChanged(string value)
    {
        if (HasSendError)
        {
            SendErrorText = null;
            HasSendError = false;
        }
        UpdateDraftAudiencePreview();
    }

    partial void OnSelectedApprovalIdChanged(string? value)
    {
        SelectedApproval = Approvals.FirstOrDefault(a => string.Equals(a.ApprovalId, value, StringComparison.Ordinal))
            ?? Approvals.FirstOrDefault();
    }

    private void OnGroupsChanged(object? sender, BotGroupChangedEventArgs e)
    {
        UiContext.Run(() =>
        {
            if (_disposed)
            {
                return;
            }
            var group = _groups.CurrentGroup;
            var switchedRoom = group is not null
                && (!string.Equals(_activeGroupId, group.Id, StringComparison.Ordinal)
                    || !string.Equals(_activeThreadId, _groups.CurrentThreadId, StringComparison.Ordinal));
            if (switchedRoom)
            {
                _loadedLimit = PageStep;
                _lastMessageSequence = 0;
            }
            else if (e.GroupId is not null
                && !string.Equals(e.GroupId, _activeGroupId, StringComparison.Ordinal))
            {
                // Change belongs to a background group that is not currently displayed.
                return;
            }
            else if (e.Kind == BotGroupChangeKind.Approvals && group is not null)
            {
                RebuildRoomTabs(group, _activeThreadId);
                RebuildApprovals(_groups.GetPendingApprovals(group.Id, _activeThreadId));
                return;
            }
            else if (e.Kind == BotGroupChangeKind.Messages && group is not null)
            {
                // Messages-only update in the currently visible room: skip rebuilding header avatars,
                // tabs, composer pickers, permission picker, and approvals.
                RefreshMessagesOnly(group, _activeThreadId, scrollToBottomIfNew: true);
                return;
            }
            else if (e.Kind == BotGroupChangeKind.Groups
                && group is not null
                && group.Revision == _lastGroupRevision
                && group.Threads.Count == _lastThreadCount)
            {
                // Groups event only updated Latest/IsUnread (sidebar preview); room chrome and messages are already current.
                return;
            }

            Refresh(scrollToBottomIfNew: switchedRoom || e.Kind == BotGroupChangeKind.Messages);
        });
    }

    private void OnStreamingUpdated(object? sender, BotGroupStreamingEventArgs e)
    {
        if (_disposed)
        {
            return;
        }
        if (!string.Equals(e.GroupId, _activeGroupId, StringComparison.Ordinal)
            || !string.Equals(e.ThreadId, _activeThreadId, StringComparison.Ordinal))
        {
            return;
        }

        var immediate = false;
        lock (_streamGate)
        {
            if (_disposed)
            {
                return;
            }
            _pendingStreamPreviews[e.OperationId] = e.PreviewText;
            if (!_streamFlushScheduled)
            {
                _streamFlushScheduled = true;
                if (StreamingThrottleInterval <= TimeSpan.Zero)
                {
                    immediate = true;
                }
                else
                {
                    _streamFlushTimer ??= new Timer(OnStreamFlushTimerTick, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                    _streamFlushTimer.Change(StreamingThrottleInterval, Timeout.InfiniteTimeSpan);
                }
            }
        }

        if (immediate)
        {
            UiContext.Run(FlushPendingStreamingUpdates);
        }
    }

    private void OnStreamFlushTimerTick(object? state)
    {
        if (_disposed)
        {
            return;
        }
        UiContext.Run(FlushPendingStreamingUpdates);
    }

    /// <summary>Applies all coalesced streaming previews in-place without rebuilding <see cref="Messages"/>.</summary>
    internal void FlushPendingStreamingUpdates()
    {
        List<KeyValuePair<string, string>>? batch = null;
        lock (_streamGate)
        {
            _streamFlushScheduled = false;
            if (_pendingStreamPreviews.Count > 0)
            {
                batch = [.. _pendingStreamPreviews];
                _pendingStreamPreviews.Clear();
            }
        }

        if (_disposed || batch is null)
        {
            return;
        }

        for (var i = 0; i < batch.Count; i++)
        {
            var (opId, preview) = batch[i];
            if (_turnsByOp.TryGetValue(opId, out var turnVm))
            {
                turnVm.ApplyStreamingPreview(preview);
            }
        }
    }

    private void ClearPendingStreamingUpdates(string? operationId = null)
    {
        lock (_streamGate)
        {
            if (operationId is null)
            {
                _pendingStreamPreviews.Clear();
                _streamFlushScheduled = false;
            }
            else
            {
                _pendingStreamPreviews.Remove(operationId);
            }
        }
    }

    public void Refresh(bool scrollToBottomIfNew = false)
    {
        var group = _groups.CurrentGroup;
        if (group is null)
        {
            ClearPendingStreamingUpdates();
            HasGroup = false;
            _activeGroupId = null;
            _activeThreadId = null;
            _lastGroupRevision = -1;
            _lastThreadCount = -1;
            GroupName = "";
            MemberCountText = "";
            GroupAvatars.Clear();
            RoomTabs.Clear();
            Messages.Clear();
            _turnsByOp.Clear();
            Approvals.Clear();
            ApprovalSelectorOptions.Clear();
            PermissionModeChoices.Clear();
            ImpactedFiles.Clear();
            ImpactedFileCount = 0;
            IsImpactedFilesOpen = false;
            SelectedApproval = null;
            SelectedApprovalId = null;
            HasApprovals = false;
            ApprovalCount = 0;
            IsWorking = false;
            HasEarlier = false;
            IsTranscriptEmpty = true;
            return;
        }

        var threadId = _groups.CurrentThreadId;
        var switchedRoom = !string.Equals(_activeGroupId, group.Id, StringComparison.Ordinal)
            || !string.Equals(_activeThreadId, threadId, StringComparison.Ordinal);
        if (switchedRoom)
        {
            ClearPendingStreamingUpdates();
            IsImpactedFilesOpen = false;
        }
        _activeGroupId = group.Id;
        _activeThreadId = threadId;
        _lastGroupRevision = group.Revision;
        _lastThreadCount = group.Threads.Count;

        HasGroup = true;
        GroupName = group.Name;
        MemberCountText = AppLangResources.Format(AppLangResourceKind.BotGroupMemberCount, group.Members.Count);

        var avatars = BotGroupUiHelpers.BuildAvatarCluster(group, _bots, _icons, 4);
        GroupAvatars.Clear();
        foreach (var tile in avatars)
        {
            GroupAvatars.Add(tile);
        }
        HasSingleAvatar = avatars.Count == 1;
        HasMultiAvatar = avatars.Count > 1;
        SingleAvatar = avatars.Count > 0 ? avatars[0] : null;

        RebuildRoomTabs(group, threadId);
        RebuildComposerPickers(group, threadId);
        RebuildPermissionModePicker(group);

        var page = _groups.ReadRoom(group.Id, threadId, beforeSequence: null, limit: _loadedLimit);
        HasEarlier = page.HasEarlier;

        var roomMembers = group.GetRoomMembers(threadId);
        var memberNames = roomMembers
            .Select(m => _bots.Bots.FirstOrDefault(b => b.Id == m.BotId)?.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Cast<string>()
            .ToList();

        var (anyActiveTurn, maxSeq) = SyncMessages(page.Messages, memberNames, forceRebuild: switchedRoom);

        IsTranscriptEmpty = Messages.Count == 0;
        IsWorking = anyActiveTurn || _groups.IsGroupWorking(group.Id);

        RebuildApprovals(page.Approvals);
        RebuildImpactedFiles(group.Id, threadId);
        UpdateDraftAudiencePreview();

        var hasNewMessage = maxSeq > _lastMessageSequence;
        _lastMessageSequence = maxSeq;
        if (switchedRoom || (scrollToBottomIfNew && hasNewMessage))
        {
            ScrollToBottomRequested?.Invoke(this, switchedRoom);
        }
    }

    private void RefreshMessagesOnly(BotGroupDefinition group, string? threadId, bool scrollToBottomIfNew)
    {
        var page = _groups.ReadRoom(group.Id, threadId, beforeSequence: null, limit: _loadedLimit);
        HasEarlier = page.HasEarlier;

        var roomMembers = group.GetRoomMembers(threadId);
        var memberNames = new List<string>(roomMembers.Count);
        for (var i = 0; i < roomMembers.Count; i++)
        {
            var bot = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, roomMembers[i].BotId, StringComparison.Ordinal));
            if (!string.IsNullOrWhiteSpace(bot?.Name))
            {
                memberNames.Add(bot!.Name);
            }
        }

        var (anyActiveTurn, maxSeq) = SyncMessages(page.Messages, memberNames, forceRebuild: false);

        IsTranscriptEmpty = Messages.Count == 0;
        IsWorking = anyActiveTurn || _groups.IsGroupWorking(group.Id);
        RebuildImpactedFiles(group.Id, threadId);

        var hasNewMessage = maxSeq > _lastMessageSequence;
        _lastMessageSequence = maxSeq;
        if (scrollToBottomIfNew && hasNewMessage)
        {
            ScrollToBottomRequested?.Invoke(this, false);
        }
    }

    private (bool AnyActiveTurn, long MaxSeq) SyncMessages(
        IReadOnlyList<BotGroupMessage> incoming,
        IReadOnlyList<string> memberNames,
        bool forceRebuild)
    {
        // Support both append-only growth (offset == 0) and sliding-window eviction past _loadedLimit
        // (offset > 0 when older messages slide off the front of the page) without clearing Messages.
        var alignOffset = -1;
        if (!forceRebuild && Messages.Count > 0 && incoming.Count > 0)
        {
            var firstIncomingId = incoming[0].Id;
            for (var start = 0; start < Messages.Count; start++)
            {
                if (!string.Equals(Messages[start].MessageId, firstIncomingId, StringComparison.Ordinal))
                {
                    continue;
                }
                var remaining = Messages.Count - start;
                if (remaining > incoming.Count)
                {
                    break;
                }
                var allMatch = true;
                for (var k = 1; k < remaining; k++)
                {
                    if (!string.Equals(Messages[start + k].MessageId, incoming[k].Id, StringComparison.Ordinal))
                    {
                        allMatch = false;
                        break;
                    }
                }
                if (allMatch)
                {
                    alignOffset = start;
                }
                break;
            }
        }

        var anyActiveTurn = false;
        long maxSeq = 0;

        if (alignOffset < 0)
        {
            _turnsByOp.Clear();
            Messages.Clear();
            foreach (var msg in incoming)
            {
                if (msg.Sequence > maxSeq) maxSeq = msg.Sequence;
                var msgVm = CreateMessageViewModel(msg, memberNames, ref anyActiveTurn);
                Messages.Add(msgVm);
            }
            return (anyActiveTurn, maxSeq);
        }

        for (var r = 0; r < alignOffset; r++)
        {
            var evicted = Messages[0];
            foreach (var turnVm in evicted.Turns)
            {
                _turnsByOp.Remove(turnVm.OperationId);
            }
            Messages.RemoveAt(0);
        }

        for (var i = 0; i < incoming.Count; i++)
        {
            var msg = incoming[i];
            if (msg.Sequence > maxSeq) maxSeq = msg.Sequence;

            if (i < Messages.Count)
            {
                var existingMsg = Messages[i];
                existingMsg.UpdateFrom(msg, FormatPausedTargets(msg));
                foreach (var turn in msg.Turns)
                {
                    if (turn.Status is BotGroupTurnStatus.Queued or BotGroupTurnStatus.Running)
                    {
                        anyActiveTurn = true;
                    }
                    else
                    {
                        ClearPendingStreamingUpdates(turn.OperationId);
                    }

                    var preview = turn.Status == BotGroupTurnStatus.Running
                        ? _groups.GetStreamingPreview(turn.OperationId)
                        : null;

                    if (_turnsByOp.TryGetValue(turn.OperationId, out var existingTurn))
                    {
                        existingTurn.UpdateFrom(turn, preview);
                    }
                    else
                    {
                        var createdTurn = CreateTurnViewModel(turn, preview);
                        _turnsByOp[turn.OperationId] = createdTurn;
                        existingMsg.AppendTurn(createdTurn);
                    }
                }
            }
            else
            {
                var msgVm = CreateMessageViewModel(msg, memberNames, ref anyActiveTurn);
                Messages.Add(msgVm);
            }
        }

        return (anyActiveTurn, maxSeq);
    }

    private BotGroupMessageItemViewModel CreateMessageViewModel(
        BotGroupMessage msg,
        IReadOnlyList<string> memberNames,
        ref bool anyActiveTurn)
    {
        var turnVms = new List<BotGroupTurnItemViewModel>(msg.Turns.Count);
        foreach (var turn in msg.Turns)
        {
            if (turn.Status is BotGroupTurnStatus.Queued or BotGroupTurnStatus.Running)
            {
                anyActiveTurn = true;
            }
            else
            {
                ClearPendingStreamingUpdates(turn.OperationId);
            }

            var preview = turn.Status == BotGroupTurnStatus.Running
                ? _groups.GetStreamingPreview(turn.OperationId)
                : null;
            var turnVm = CreateTurnViewModel(turn, preview);
            _turnsByOp[turn.OperationId] = turnVm;
            turnVms.Add(turnVm);
        }

        var segments = msg.IsOwner
            ? BotGroupMentionParser.SplitDisplaySegments(msg.Text, memberNames, includeEveryone: true)
            : [];

        string? handoffText = null;
        string? handoffContent = null;
        IReadOnlyList<BotGroupMentionSegment> handoffContentSegments = [];
        if (!msg.IsOwner && msg.IsMentionHandoff && !msg.PausedByHopLimit)
        {
            var fromName = string.IsNullOrWhiteSpace(msg.RequesterBotName) ? "Bot" : msg.RequesterBotName!;
            var toNames = msg.Turns.Count > 0
                ? string.Join(", ", msg.Turns.Select(t => t.BotName).Distinct(StringComparer.Ordinal))
                : msg.Text;
            handoffText = AppLangResources.Format(AppLangResourceKind.BotGroupHandoffLine, fromName, toNames);
            if (_activeGroupId is not null)
            {
                handoffContent = _groups.ResolveHandoffContent(_activeGroupId, msg);
                if (!string.IsNullOrWhiteSpace(handoffContent))
                {
                    handoffContentSegments = BotGroupMentionParser.SplitDisplaySegments(handoffContent, memberNames, includeEveryone: true);
                }
            }
        }

        return new BotGroupMessageItemViewModel(
            msg,
            segments,
            handoffText,
            handoffContent,
            handoffContentSegments,
            FormatPausedTargets(msg),
            turnVms,
            ContinueHandoffAsync);
    }

    private BotGroupTurnItemViewModel CreateTurnViewModel(BotGroupTurn turn, string? preview)
    {
        var botDef = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, turn.BotId, StringComparison.Ordinal));
        var avatar = BotGroupUiHelpers.BuildBotAvatar(
            turn.BotId,
            turn.BotName,
            botDef?.Color ?? turn.BotColor,
            botDef?.Icon ?? turn.BotIcon,
            botDef?.Image,
            _icons);
        var agentName = _catalog.Find(turn.AgentId)?.Name ?? turn.AgentId;
        return new BotGroupTurnItemViewModel(
            turn,
            avatar,
            agentName,
            preview,
            StopSingleBotAsync,
            ReplyToBot,
            InspectMemberSession);
    }

    private string? FormatPausedTargets(BotGroupMessage msg)
    {
        if (!msg.PausedByHopLimit || msg.PausedTargetBotIds is not { Count: > 0 })
        {
            return null;
        }
        var targetNames = msg.PausedTargetBotIds
            .Select(id => _bots.Bots.FirstOrDefault(b => b.Id == id)?.Name ?? id)
            .ToList();
        return string.Join(", ", targetNames.Select(n => "@" + n));
    }

    private void RebuildRoomTabs(BotGroupDefinition group, string? activeThreadId)
    {
        RoomTabs.Clear();
        var mainPending = _groups.GetPendingApprovals(group.Id).Count(a => string.IsNullOrWhiteSpace(a.ThreadId));
        RoomTabs.Add(new BotGroupRoomTabViewModel(
            group.Id,
            threadId: null,
            title: AppLangResources.Get(AppLangResourceKind.BotGroupMainRoom),
            isMainRoom: true,
            isSelected: string.IsNullOrWhiteSpace(activeThreadId),
            pendingApprovalCount: mainPending,
            select: (gid, tid) => _groups.SelectGroup(gid, tid)));

        foreach (var thread in group.Threads)
        {
            var title = string.IsNullOrWhiteSpace(thread.Title)
                ? AppLangResources.Get(AppLangResourceKind.BotGroupUntitledThread)
                : thread.Title!;
            var pending = _groups.GetPendingApprovals(group.Id, thread.Id).Count;
            RoomTabs.Add(new BotGroupRoomTabViewModel(
                group.Id,
                thread.Id,
                title,
                isMainRoom: false,
                isSelected: string.Equals(activeThreadId, thread.Id, StringComparison.Ordinal),
                pendingApprovalCount: pending,
                select: (gid, tid) => _groups.SelectGroup(gid, tid)));
        }
    }

    private void RebuildComposerPickers(BotGroupDefinition group, string? threadId)
    {
        ReplyModeChoices.Clear();
        ReplyModeChoices.Add(new BotGroupReplyModeChoiceViewModel(
            AppLangResources.Get(AppLangResourceKind.BotGroupReplyModeMentions),
            new BotGroupReplyMode { Kind = BotGroupReplyModeKind.Mentions },
            avatar: null,
            icon: LucideIconKind.AtSign,
            isSelected: group.ReplyMode.Kind == BotGroupReplyModeKind.Mentions,
            pick: SetReplyModeAsync));
        ReplyModeChoices.Add(new BotGroupReplyModeChoiceViewModel(
            AppLangResources.Get(AppLangResourceKind.BotGroupReplyModeAll),
            new BotGroupReplyMode { Kind = BotGroupReplyModeKind.All },
            avatar: null,
            icon: LucideIconKind.Users,
            isSelected: group.ReplyMode.Kind == BotGroupReplyModeKind.All,
            pick: SetReplyModeAsync));

        MentionChoices.Clear();
        MentionChoices.Add(new BotGroupMentionChoiceViewModel(
            AppLangResources.Get(AppLangResourceKind.BotGroupComposerEveryone),
            "@everyone ",
            avatar: null,
            insert: InsertMentionToken));

        var roomMembers = group.GetRoomMembers(threadId);
        foreach (var member in roomMembers)
        {
            var bot = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, member.BotId, StringComparison.Ordinal));
            if (bot is null)
            {
                continue;
            }
            var avatar = BotGroupUiHelpers.BuildBotAvatar(bot.Id, bot.Name, bot.Color, bot.Icon, bot.Image, _icons);
            ReplyModeChoices.Add(new BotGroupReplyModeChoiceViewModel(
                bot.Name,
                new BotGroupReplyMode { Kind = BotGroupReplyModeKind.Bot, BotId = bot.Id },
                avatar: avatar,
                icon: LucideIconKind.Bot,
                isSelected: group.ReplyMode.Kind == BotGroupReplyModeKind.Bot
                    && string.Equals(group.ReplyMode.BotId, bot.Id, StringComparison.Ordinal),
                pick: SetReplyModeAsync));
            MentionChoices.Add(new BotGroupMentionChoiceViewModel(
                "@" + bot.Name,
                $"@{bot.Name} ",
                avatar: avatar,
                insert: InsertMentionToken));
        }
    }

    private void RebuildPermissionModePicker(BotGroupDefinition group)
    {
        var current = BotGroupPermissionModes.Normalize(group.PermissionMode);
        PermissionModePrefix = PluginText.Get("模式:", "Mode:");
        PermissionModeHeading = PluginText.Get("群组工作 / 权限模式", "Group work / permission mode");
        PermissionModeLabel = current switch
        {
            BotGroupPermissionModes.Auto => PluginText.Get("自动批准", "Auto-approve"),
            BotGroupPermissionModes.AcceptEdits => PluginText.Get("自动接受编辑", "Accept edits"),
            BotGroupPermissionModes.Ask => PluginText.Get("每次询问", "Ask every time"),
            BotGroupPermissionModes.ReadOnly => PluginText.Get("只读规划", "Read-only / Plan"),
            _ => PluginText.Get("默认", "Default"),
        };
        PermissionModeIcon = current switch
        {
            BotGroupPermissionModes.Auto => LucideIconKind.ShieldCheck,
            BotGroupPermissionModes.AcceptEdits => LucideIconKind.FilePen,
            BotGroupPermissionModes.Ask => LucideIconKind.ShieldAlert,
            BotGroupPermissionModes.ReadOnly => LucideIconKind.Eye,
            _ => LucideIconKind.Shield,
        };
        IsAutoApproveMode = string.Equals(current, BotGroupPermissionModes.Auto, StringComparison.Ordinal);
        IsReadOnlyMode = string.Equals(current, BotGroupPermissionModes.ReadOnly, StringComparison.Ordinal);

        PermissionModeChoices.Clear();
        PermissionModeChoices.Add(new BotGroupPermissionModeChoiceViewModel(
            mode: null,
            label: PluginText.Get("默认（跟随各 Bot）", "Default (per bot)"),
            description: PluginText.Get("使用每个 Bot 各自的权限设置", "Follow each bot's own permission setting"),
            icon: LucideIconKind.Shield,
            isSelected: current is null,
            pick: SetPermissionModeAsync));
        PermissionModeChoices.Add(new BotGroupPermissionModeChoiceViewModel(
            mode: BotGroupPermissionModes.Auto,
            label: PluginText.Get("自动批准", "Auto-approve"),
            description: PluginText.Get("自动放行工具与编辑，无需反复点击允许", "Auto-approve tools and edits without repeated prompts"),
            icon: LucideIconKind.ShieldCheck,
            isSelected: string.Equals(current, BotGroupPermissionModes.Auto, StringComparison.Ordinal),
            pick: SetPermissionModeAsync));
        PermissionModeChoices.Add(new BotGroupPermissionModeChoiceViewModel(
            mode: BotGroupPermissionModes.AcceptEdits,
            label: PluginText.Get("自动接受编辑", "Accept edits"),
            description: PluginText.Get("自动放行读写与代码编辑，命令仍询问", "Auto-approve file edits; ask before shell commands"),
            icon: LucideIconKind.FilePen,
            isSelected: string.Equals(current, BotGroupPermissionModes.AcceptEdits, StringComparison.Ordinal),
            pick: SetPermissionModeAsync));
        PermissionModeChoices.Add(new BotGroupPermissionModeChoiceViewModel(
            mode: BotGroupPermissionModes.Ask,
            label: PluginText.Get("每次询问", "Ask every time"),
            description: PluginText.Get("执行工具操作前都请求你的确认", "Ask before every tool action"),
            icon: LucideIconKind.ShieldAlert,
            isSelected: string.Equals(current, BotGroupPermissionModes.Ask, StringComparison.Ordinal),
            pick: SetPermissionModeAsync));
        PermissionModeChoices.Add(new BotGroupPermissionModeChoiceViewModel(
            mode: BotGroupPermissionModes.ReadOnly,
            label: PluginText.Get("只读规划", "Read-only / Plan"),
            description: PluginText.Get("仅分析和规划方案，不修改文件", "Analyze and plan without editing files"),
            icon: LucideIconKind.Eye,
            isSelected: string.Equals(current, BotGroupPermissionModes.ReadOnly, StringComparison.Ordinal),
            pick: SetPermissionModeAsync));
    }

    private void RebuildImpactedFiles(string groupId, string? threadId)
    {
        var files = _groups.GetImpactedFiles(groupId, threadId);
        if (ImpactedFilesMatch(files))
        {
            if (ImpactedFileCount == 0 && IsImpactedFilesOpen)
            {
                IsImpactedFilesOpen = false;
            }
            return;
        }
        ImpactedFiles.Clear();
        foreach (var file in files)
        {
            ImpactedFiles.Add(new BotGroupImpactedFileItemViewModel(file, OpenMemberImpactedFile));
        }
        ImpactedFileCount = ImpactedFiles.Count;
        if (ImpactedFileCount == 0 && IsImpactedFilesOpen)
        {
            IsImpactedFilesOpen = false;
        }
    }

    private bool ImpactedFilesMatch(IReadOnlyList<BotGroupImpactedFile> files)
    {
        if (files.Count != ImpactedFiles.Count) return false;
        for (var i = 0; i < files.Count; i++)
        {
            var incoming = files[i];
            var existing = ImpactedFiles[i];
            if (!string.Equals(incoming.Path, existing.Path, StringComparison.Ordinal)
                || !string.Equals(incoming.Kind, existing.Kind, StringComparison.Ordinal)
                || incoming.AddedLines != existing.AddedLines
                || incoming.RemovedLines != existing.RemovedLines
                || !string.Equals(incoming.BotId, existing.BotId, StringComparison.Ordinal)
                || !string.Equals(incoming.ChatId, existing.ChatId, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    private async Task SetPermissionModeAsync(string? mode)
    {
        IsPermissionPickerOpen = false;
        var group = _groups.CurrentGroup;
        if (group is null)
        {
            return;
        }
        await _groups.SetPermissionModeAsync(group.Id, mode);
    }

    private void RebuildApprovals(IReadOnlyList<BotGroupPendingApproval> pending)
    {
        var previousId = SelectedApprovalId;
        Approvals.Clear();
        ApprovalSelectorOptions.Clear();

        foreach (var approval in pending)
        {
            var bot = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, approval.BotId, StringComparison.Ordinal));
            var avatar = BotGroupUiHelpers.BuildBotAvatar(
                approval.BotId,
                approval.BotName,
                bot?.Color ?? approval.BotColor,
                bot?.Icon,
                bot?.Image,
                _icons);
            var item = new BotGroupApprovalItemViewModel(approval, avatar, RespondApproval);
            Approvals.Add(item);
            ApprovalSelectorOptions.Add(new SelectOption(approval.ApprovalId, item.HeaderLabel));
        }

        ApprovalCount = Approvals.Count;
        HasApprovals = Approvals.Count > 0;
        if (Approvals.Count == 0)
        {
            SelectedApprovalId = null;
            SelectedApproval = null;
        }
        else
        {
            var chosen = Approvals.FirstOrDefault(a => string.Equals(a.ApprovalId, previousId, StringComparison.Ordinal))
                ?? Approvals[0];
            SelectedApprovalId = chosen.ApprovalId;
            SelectedApproval = chosen;
        }
        OnPropertyChanged(nameof(HasMultipleApprovals));
        OnPropertyChanged(nameof(ApprovalCountText));
    }

    private void UpdateDraftAudiencePreview()
    {
        var group = _groups.CurrentGroup;
        if (group is null)
        {
            AudiencePreviewText = "";
            HasAudienceError = false;
            AudienceErrorText = "";
            return;
        }

        var members = ResolveNamedMembers(group, _activeThreadId);
        var audience = BotGroupMentionParser.ResolveDraftAudience(ComposerText, group.ReplyMode, members);

        if (!audience.IsValid)
        {
            HasAudienceError = true;
            AudienceErrorText = audience.Error switch
            {
                BotGroupAudienceError.AmbiguousMention => AppLangResources.Get(AppLangResourceKind.BotGroupComposerErrorAmbiguous),
                BotGroupAudienceError.UnknownLeadingMention => AppLangResources.Get(AppLangResourceKind.BotGroupComposerErrorUnknown),
                BotGroupAudienceError.DefaultReplierNotMember => AppLangResources.Get(AppLangResourceKind.BotGroupComposerErrorDefaultMissing),
                _ => AppLangResources.Get(AppLangResourceKind.BotGroupComposerErrorUnknown),
            };
            AudiencePreviewText = AudienceErrorText;
            return;
        }

        HasAudienceError = false;
        AudienceErrorText = "";

        if (audience.BotIds.Count == 0)
        {
            AudiencePreviewText = AppLangResources.Get(AppLangResourceKind.BotGroupComposerRepliesNone);
            return;
        }

        if (!audience.AddressedByMention && group.ReplyMode.Kind == BotGroupReplyModeKind.All)
        {
            AudiencePreviewText = AppLangResources.Format(AppLangResourceKind.BotGroupComposerRepliesAll, audience.BotIds.Count);
            return;
        }

        var names = audience.BotIds
            .Select(id => members.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.Ordinal))?.Name ?? id)
            .ToList();

        if (audience.AddressedByMention)
        {
            AudiencePreviewText = names.Count == members.Count && members.Count > 1
                ? AppLangResources.Format(AppLangResourceKind.BotGroupComposerRepliesAll, names.Count)
                : AppLangResources.Format(AppLangResourceKind.BotGroupComposerRepliesMentions, string.Join(", ", names));
        }
        else
        {
            AudiencePreviewText = string.Join(", ", names);
        }
    }

    private IReadOnlyList<BotGroupNamedMember> ResolveNamedMembers(BotGroupDefinition group, string? threadId)
    {
        var roomMembers = group.GetRoomMembers(threadId);
        var result = new List<BotGroupNamedMember>(roomMembers.Count);
        foreach (var member in roomMembers)
        {
            var bot = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, member.BotId, StringComparison.Ordinal));
            if (bot is not null)
            {
                result.Add(new BotGroupNamedMember(bot.Id, bot.Name));
            }
        }
        return result;
    }

    [RelayCommand]
    public async Task SendAsync()
    {
        var group = _groups.CurrentGroup;
        if (group is null || !CanSend)
        {
            return;
        }

        var text = ComposerText.Trim();
        if (text.Length == 0)
        {
            return;
        }

        IsSending = true;
        SendErrorText = null;
        HasSendError = false;
        try
        {
            await _groups.SendMessageAsync(group.Id, group.Revision, text, _activeThreadId);
            ComposerText = "";
            ScrollToBottomRequested?.Invoke(this, true);
        }
        catch (Exception ex)
        {
            SendErrorText = ex.Message;
            HasSendError = true;
        }
        finally
        {
            IsSending = false;
        }
    }

    [RelayCommand]
    private async Task StopAllAsync()
    {
        if (_activeGroupId is null)
        {
            return;
        }
        await _groups.StopAllRoomsAsync(_activeGroupId);
    }

    [RelayCommand]
    private async Task CreateThreadAsync()
    {
        if (_activeGroupId is null)
        {
            return;
        }
        await _groups.CreateThreadAsync(_activeGroupId);
    }

    [RelayCommand]
    private async Task ManageMembersAsync()
    {
        var group = _groups.CurrentGroup;
        if (group is null)
        {
            return;
        }
        var result = await _dialogs.AskEditBotGroupAsync(group, _bots.Bots);
        if (result is null)
        {
            return;
        }
        await _groups.UpdateGroupAsync(new UpdateBotGroupRequest(
            group.Id,
            group.Revision,
            result.Name,
            result.BotIds,
            result.ReplyMode,
            result.MaxHops));
    }

    [RelayCommand]
    private void LoadEarlier()
    {
        _loadedLimit += PageStep;
        Refresh(scrollToBottomIfNew: false);
    }

    private async Task SetReplyModeAsync(BotGroupReplyMode mode)
    {
        IsReplyPickerOpen = false;
        var group = _groups.CurrentGroup;
        if (group is null)
        {
            return;
        }
        await _groups.UpdateGroupAsync(new UpdateBotGroupRequest(
            group.Id,
            group.Revision,
            ReplyMode: mode));
    }

    private void InsertMentionToken(string token)
    {
        IsMentionPickerOpen = false;
        var current = ComposerText ?? "";
        if (current.Length == 0 || char.IsWhiteSpace(current[^1]))
        {
            ComposerText = current + token;
        }
        else
        {
            ComposerText = current + " " + token;
        }
        FocusComposerRequested?.Invoke(this, EventArgs.Empty);
    }

    private async Task StopSingleBotAsync(string botId)
    {
        if (_activeGroupId is null)
        {
            return;
        }
        await _groups.StopAsync(_activeGroupId, _activeThreadId, botId);
    }

    private void ReplyToBot(string botId)
    {
        var group = _groups.CurrentGroup;
        if (group is null)
        {
            return;
        }
        var members = ResolveNamedMembers(group, _activeThreadId);
        ComposerText = BotGroupMentionParser.PrependReplyMention(botId, ComposerText ?? "", members);
        FocusComposerRequested?.Invoke(this, EventArgs.Empty);
    }

    private void InspectMemberSession(string botId, string chatId) =>
        _groups.OpenMemberSessionInspector(botId, chatId);

    private void OpenMemberImpactedFile(string botId, string chatId, string filePath)
    {
        IsImpactedFilesOpen = false;
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            var candidate = filePath.Trim();
            string? fullPath = null;
            if (Path.IsPathRooted(candidate))
            {
                fullPath = candidate;
            }
            else if (_bots.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal)) is { } bot)
            {
                var backing = _bots.GetBackingProject(bot);
                if (!string.IsNullOrWhiteSpace(backing.Path))
                {
                    fullPath = Path.Combine(backing.Path, candidate);
                }
            }

            if (!string.IsNullOrWhiteSpace(fullPath) && File.Exists(fullPath) && _bots.OpenFile(botId, fullPath) is not null)
            {
                return;
            }
        }

        if (!string.IsNullOrWhiteSpace(chatId))
        {
            InspectMemberSession(botId, chatId);
        }
    }

    private async Task ContinueHandoffAsync(string pausedMessageId)
    {
        if (_activeGroupId is null)
        {
            return;
        }
        await _groups.ContinueHandoffAsync(_activeGroupId, pausedMessageId, extraHops: 3);
    }

    private void RespondApproval(string approvalId, string? optionId) =>
        _groups.RespondApproval(approvalId, optionId);
}
