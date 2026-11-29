using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using TKCode.Arc;

namespace Octopus.Mobile.Platform;

public sealed class UsageWindowRowViewModel(RemoteUsageWindow window)
{
    public string Label => string.IsNullOrWhiteSpace(window.Tag) ? window.Label : $"{window.Label} · {window.Tag}";
    public double Percent => window.Reset ? 0 : Math.Clamp(window.UsedPercent, 0, 100);
    public string PercentText => window.Reset ? "0%" : $"{Math.Round(Percent):0}%";
    public bool IsWarning => !window.Reset && Percent >= 70 && Percent < 90;
    public bool IsDanger => !window.Reset && Percent >= 90;
    public IReadOnlyList<UsageSegment> Segments { get; } =
    [
        new UsageSegment
        {
            Id = string.IsNullOrWhiteSpace(window.Tag) ? window.Label : $"{window.Label}:{window.Tag}",
            Label = string.IsNullOrWhiteSpace(window.Tag) ? window.Label : $"{window.Label} · {window.Tag}",
            Value = window.Reset ? 0 : Math.Max(0, window.UsedPercent),
        },
    ];
    public string ResetText => window.Reset
        ? MobileLangResources.Get(MobileLangResourceKind.UsageWindowReset)
        : window.ResetsAt is { } at
            ? MobileLangResources.Format(MobileLangResourceKind.UsageResetsAt, at.ToLocalTime().ToString("MM-dd HH:mm"))
            : "";
    public bool HasResetText => !string.IsNullOrWhiteSpace(ResetText);
}

public sealed class UsageAgentCardViewModel(RemoteAgentUsageCard card)
{
    public string AgentName => card.AgentName;
    public string Subtitle => string.Join(" · ", new[] { card.Account, card.Plan }.Where(s => !string.IsNullOrWhiteSpace(s)));
    public bool HasSubtitle => !string.IsNullOrWhiteSpace(Subtitle);
    public bool IsStale => card.IsStale;
    public bool HasUnavailable => !string.IsNullOrWhiteSpace(card.UnavailableReason);
    public string UnavailableText => string.IsNullOrWhiteSpace(card.UnavailableHint)
        ? card.UnavailableReason ?? ""
        : $"{card.UnavailableReason} · {card.UnavailableHint}";
    public string MetaLine
    {
        get
        {
            var parts = new List<string>();
            if (card.SessionModel is { Length: > 0 } model) parts.Add(model);
            if (card.SessionCostUsd is { } cost) parts.Add(MobileLangResources.Format(MobileLangResourceKind.UsageSessionCost, cost));
            if (card.ContextPercent is { } ctx) parts.Add(MobileLangResources.Format(MobileLangResourceKind.UsageContextUsed, ctx));
            if (card.CreditsUnlimited) parts.Add(MobileLangResources.Format(MobileLangResourceKind.UsageCreditsLabel, "∞"));
            else if (!string.IsNullOrWhiteSpace(card.CreditsBalance)) parts.Add(MobileLangResources.Format(MobileLangResourceKind.UsageCreditsLabel, card.CreditsBalance!));
            return string.Join(" · ", parts);
        }
    }
    public bool HasMetaLine => !string.IsNullOrWhiteSpace(MetaLine);
    public IReadOnlyList<UsageWindowRowViewModel> Windows { get; } = [.. card.Windows.Select(w => new UsageWindowRowViewModel(w))];
    public bool HasWindows => Windows.Count > 0;
}

public sealed class UsageAccountRowViewModel(RemoteAgentAccountSummary account)
{
    public string Title => account.Label;
    public string Subtitle => string.Join(" · ", new[] { account.AgentId, account.Identity, account.PlanTier }.Where(s => !string.IsNullOrWhiteSpace(s)));
    public bool IsActive => account.IsActive;
}

/// <summary>Multi-agent Usage &amp; Quota Dashboard synced from a paired Desktop host.</summary>
public sealed partial class UsageViewModel : ObservableObject, IDisposable
{
    private readonly IRemoteWorkspace _workspace;
    private readonly INavigator _navigator;
    private readonly List<RemoteHost> _hosts;
    private bool _disposed;

    public UsageViewModel(IRemoteWorkspace workspace, INavigator navigator, RemoteHost? initialHost = null)
    {
        _workspace = workspace;
        _navigator = navigator;
        _hosts = [.. workspace.Hosts.Where(h => h.IsOnline && h.IsPaired)];
        HostNames = [.. _hosts.Select(h => h.Name)];
        var idx = initialHost is not null ? _hosts.FindIndex(h => h.Id == initialHost.Id) : 0;
        SelectedHostIndex = idx >= 0 ? idx : 0;
        if (HasHosts) _ = LoadAsync(forceRefresh: false);
    }

    public IReadOnlyList<string> HostNames { get; }
    public bool HasHosts => _hosts.Count > 0;
    public bool HasNoHost => _hosts.Count == 0;
    public bool ShowHostPicker => _hosts.Count > 1;
    public RemoteHost? SelectedHost => SelectedHostIndex >= 0 && SelectedHostIndex < _hosts.Count ? _hosts[SelectedHostIndex] : null;

    [ObservableProperty] public partial int SelectedHostIndex { get; set; }
    [ObservableProperty] public partial bool IsLoading { get; private set; }
    [ObservableProperty] public partial string? ErrorMessage { get; private set; }
    [ObservableProperty] public partial string UpdatedAtText { get; private set; } = "";

    public ObservableCollection<UsageAgentCardViewModel> Agents { get; } = [];
    public ObservableCollection<UsageAccountRowViewModel> Accounts { get; } = [];

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);
    public bool HasAgents => Agents.Count > 0;
    public bool HasAccounts => Accounts.Count > 0;
    public bool IsEmpty => HasHosts && !IsLoading && !HasError && Agents.Count == 0 && Accounts.Count == 0;

    partial void OnSelectedHostIndexChanged(int value) => _ = LoadAsync(forceRefresh: false);

    [RelayCommand]
    private void Back() => _navigator.Back();

    [RelayCommand]
    private Task RefreshAsync() => LoadAsync(forceRefresh: true);

    public async Task LoadAsync(bool forceRefresh)
    {
        if (_disposed || SelectedHost is not { } host || IsLoading) return;
        IsLoading = true;
        ErrorMessage = null;
        NotifyEmptyState();
        try
        {
            var summary = await _workspace.GetUsageSummaryAsync(host, forceRefresh);
            if (_disposed) return;
            Agents.Clear();
            foreach (var card in summary.Agents) Agents.Add(new UsageAgentCardViewModel(card));
            Accounts.Clear();
            foreach (var acc in summary.Accounts) Accounts.Add(new UsageAccountRowViewModel(acc));
            UpdatedAtText = summary.UpdatedAt.ToLocalTime().ToString("HH:mm:ss");
        }
        catch (IOException e)
        {
            if (!_disposed) ErrorMessage = e.Message;
        }
        finally
        {
            IsLoading = false;
            NotifyEmptyState();
        }
    }

    private void NotifyEmptyState()
    {
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(HasAgents));
        OnPropertyChanged(nameof(HasAccounts));
        OnPropertyChanged(nameof(IsEmpty));
    }

    public void Dispose() => _disposed = true;
}
