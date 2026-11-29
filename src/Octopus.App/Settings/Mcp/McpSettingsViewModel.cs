using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Agents;
using Octopus.Agents.Mcp;
using Octopus.App.Common;
using Octopus.App.Plugins;
using Octopus.Core.Mcp;
using Octopus.Storage;
using TKCode.Arc;
using TKCode.Arc.Localization;
using McpStatus = Octopus.Core.Mcp.McpServerStatus;

namespace Octopus.App.Settings.Mcp;

public sealed partial class McpServerRowViewModel : ObservableObject
{
    private readonly Action<McpServerRowViewModel> _onToggleEnabled;
    private readonly Func<McpServerRowViewModel, Task> _onTest;
    private readonly Action<McpServerRowViewModel> _onEdit;
    private readonly Action<McpServerRowViewModel> _onDelete;
    private readonly Func<McpServerRowViewModel, string, string, Task<McpToolCallResult>> _onCallTool;
    private readonly bool _ready;

    public McpServerRowViewModel(
        McpServerRecord record,
        Action<McpServerRowViewModel> onToggleEnabled,
        Func<McpServerRowViewModel, Task> onTest,
        Action<McpServerRowViewModel> onEdit,
        Action<McpServerRowViewModel> onDelete,
        Func<McpServerRowViewModel, string, string, Task<McpToolCallResult>> onCallTool)
    {
        Record = record;
        _onToggleEnabled = onToggleEnabled;
        _onTest = onTest;
        _onEdit = onEdit;
        _onDelete = onDelete;
        _onCallTool = onCallTool;
        Enabled = record.Enabled;
        Status = record.Enabled ? McpStatus.Unknown : McpStatus.Disabled;
        StatusMessage = record.Enabled ? PluginText.Get("未测试", "Not tested") : PluginText.Get("已禁用", "Disabled");
        _ready = true;
    }

    public McpServerRecord Record { get; }
    public string Id => Record.Id;
    public string Name => Record.Name;
    public string TransportBadge => McpTransportKinds.Normalize(Record.Transport).ToUpperInvariant();
    public string ScopeSummary => McpScopes.Normalize(Record.Scope) == McpScopes.Project
        ? PluginText.Get($"项目: {Record.ProjectPath}", $"Project: {Record.ProjectPath}")
        : PluginText.Get("全局", "Global");
    public string EndpointSummary => McpTransportKinds.Normalize(Record.Transport) == McpTransportKinds.Stdio
        ? $"{Record.Command} {string.Join(' ', Record.Args)}".Trim()
        : (Record.Url ?? "");
    public string AgentAssignmentSummary => McpAssignModes.Normalize(Record.AssignMode) == McpAssignModes.All
        ? PluginText.Get("所有智能体", "All agents")
        : PluginText.Get($"已指定 {Record.AssignedAgentIds.Count} 个智能体", $"{Record.AssignedAgentIds.Count} agent(s)");

    [ObservableProperty] public partial bool Enabled { get; set; }
    [ObservableProperty] public partial McpStatus Status { get; set; }
    [ObservableProperty] public partial string StatusMessage { get; set; } = "";
    [ObservableProperty] public partial bool IsProbing { get; set; }
    [ObservableProperty] public partial bool IsExpanded { get; set; }
    [ObservableProperty] public partial McpToolInfo? SelectedTool { get; set; }
    [ObservableProperty] public partial string ToolArgsJson { get; set; } = "{}";
    [ObservableProperty] public partial string DebugRequestJson { get; set; } = "";
    [ObservableProperty] public partial string DebugResponseJson { get; set; } = "";
    [ObservableProperty] public partial bool IsCallingTool { get; set; }

    public ObservableCollection<McpToolInfo> Tools { get; } = [];
    public bool HasTools => Tools.Count > 0;
    public bool HasDebugOutput => DebugRequestJson.Length > 0 || DebugResponseJson.Length > 0;

    public string StatusBadgeText => Status switch
    {
        McpStatus.Connected => PluginText.Get($"已连接 · {Tools.Count} 工具", $"Connected · {Tools.Count} tools"),
        McpStatus.Failed => PluginText.Get("连接失败", "Failed"),
        McpStatus.Disabled => PluginText.Get("未启用", "Disabled"),
        _ => PluginText.Get("待测试", "Untested"),
    };

    public BadgeTone StatusBadgeTone => Status switch
    {
        McpStatus.Connected => BadgeTone.Success,
        McpStatus.Failed => BadgeTone.Danger,
        _ => BadgeTone.Neutral,
    };

    public string TestButtonLabel => PluginText.Get("测试", "Test");
    public string EditButtonLabel => PluginText.Get("编辑", "Edit");
    public string DeleteButtonLabel => PluginText.Get("删除", "Delete");
    public string RunToolLabel => PluginText.Get("调用工具", "Call tool");
    public string ToolsHeading => PluginText.Get("暴露的工具与调试台", "Tools & Debugger");

    partial void OnEnabledChanged(bool value)
    {
        if (!_ready) return;
        Record.Enabled = value;
        if (!value)
        {
            Status = McpStatus.Disabled;
            StatusMessage = PluginText.Get("已禁用", "Disabled");
        }
        else if (Status == McpStatus.Disabled)
        {
            Status = McpStatus.Unknown;
            StatusMessage = PluginText.Get("待测试", "Untested");
        }
        NotifyStatus();
        _onToggleEnabled(this);
    }

    public void ApplyProbeResult(McpProbeResult result)
    {
        Status = result.Status;
        StatusMessage = result.Message;
        Tools.Clear();
        foreach (var t in result.Tools) Tools.Add(t);
        SelectedTool = Tools.FirstOrDefault();
        if (result.Tools.Count > 0) IsExpanded = true;
        OnPropertyChanged(nameof(HasTools));
        NotifyStatus();
    }

    private void NotifyStatus()
    {
        OnPropertyChanged(nameof(StatusBadgeText));
        OnPropertyChanged(nameof(StatusBadgeTone));
    }

    [RelayCommand]
    private async Task TestAsync()
    {
        if (IsProbing) return;
        IsProbing = true;
        try
        {
            await _onTest(this);
        }
        finally
        {
            IsProbing = false;
        }
    }

    [RelayCommand]
    private void ToggleExpand() => IsExpanded = !IsExpanded;

    [RelayCommand]
    private void Edit() => _onEdit(this);

    [RelayCommand]
    private void Delete() => _onDelete(this);

    [RelayCommand]
    private async Task CallSelectedToolAsync()
    {
        if (SelectedTool is null || IsCallingTool) return;
        IsCallingTool = true;
        try
        {
            var result = await _onCallTool(this, SelectedTool.Name, ToolArgsJson);
            DebugRequestJson = result.RequestJson;
            DebugResponseJson = string.IsNullOrWhiteSpace(result.ResponseJson)
                ? (result.Error ?? "")
                : result.ResponseJson;
            OnPropertyChanged(nameof(HasDebugOutput));
        }
        finally
        {
            IsCallingTool = false;
        }
    }
}

/// <summary>Settings → MCP Servers: unified registry, built-in templates, Collab bus toggle, connection probe &amp; tool debugger (Issue #77).</summary>
public sealed partial class McpSettingsViewModel : ObservableObject, IDisposable
{
    private readonly ISettingsStore _settings;
    private readonly IMcpClient _client;
    private readonly IAgentCatalog _catalog;
    private readonly UiContext _ui = new();

    public McpSettingsViewModel(ISettingsStore settings, IMcpClient client, IAgentCatalog catalog)
    {
        _settings = settings;
        _client = client;
        _catalog = catalog;

        Templates = McpTemplateCatalog.BuiltIn;
        ConnectorTemplates = McpTemplateCatalog.AllWithBotConnectors().Where(t => t.Id.StartsWith("connector:", StringComparison.Ordinal)).Take(10).ToList();
        TransportOptions =
        [
            new(McpTransportKinds.Stdio, "stdio (本地命令 / Local command)"),
            new(McpTransportKinds.Http, "http (Streamable HTTP)"),
            new(McpTransportKinds.Sse, "sse (Server-Sent Events)"),
        ];
        ScopeOptions =
        [
            new(McpScopes.Global, PluginText.Get("全局", "Global")),
            new(McpScopes.Project, PluginText.Get("指定项目路径", "Project path")),
        ];
        AssignModeOptions =
        [
            new(McpAssignModes.All, PluginText.Get("分配给所有智能体", "All agents")),
            new(McpAssignModes.Selected, PluginText.Get("仅指定智能体", "Selected agents only")),
        ];

        ReloadServers();
        ArcLanguage.Changed += OnLanguageChanged;
    }

    public ObservableCollection<McpServerRowViewModel> Servers { get; } = [];
    public IReadOnlyList<McpTemplateDefinition> Templates { get; }
    public IReadOnlyList<McpTemplateDefinition> ConnectorTemplates { get; }
    public IReadOnlyList<SelectOption> TransportOptions { get; }
    public IReadOnlyList<SelectOption> ScopeOptions { get; }
    public IReadOnlyList<SelectOption> AssignModeOptions { get; }

    public string PageTitle => PluginText.Get("MCP 服务管理", "MCP Servers");
    public string PageSubtitle => PluginText.Get(
        "统一注册 stdio / HTTP MCP 服务，测试连接与调试工具，并自动注入到已分配的 ACP 与终端智能体。",
        "Register stdio and HTTP MCP servers once, test & debug tools, and automatically inject them into assigned ACP and CLI agents.");
    public string SecurityTitle => PluginText.Get("本地 MCP 安全提示", "Local MCP execution notice");
    public string SecurityBody => PluginText.Get(
        "stdio 类型的 MCP 服务会在本机启动可执行程序，等同于本地代码执行；请仅添加你信任的命令或远程端点。",
        "Stdio MCP servers execute local binaries with your user permissions. Only register trusted commands and remote endpoints.");
    public string CollabTitle => PluginText.Get("内置：Octopus 协作总线 (octopus-collab)", "Built-in: Octopus Collab Bus (octopus-collab)");
    public string CollabHint => PluginText.Get(
        "允许不同智能体互相委派任务、读取进度与协商（工具：list_peers, delegate_task, send_message, reply_thread, read_session, await_events, cancel_task）。",
        "Lets agents delegate tasks, inspect peers, and coordinate (tools: list_peers, delegate_task, send_message, reply_thread, read_session, await_events, cancel_task).");
    public string TemplatesHeading => PluginText.Get("一键添加常用模板", "Quick-add templates");
    public string ConnectorsHeading => PluginText.Get("复用 Bots 远程连接器目录", "Remote connector presets");
    public string ServersHeading => PluginText.Get("已注册的 MCP 服务", "Registered MCP servers");
    public string EmptyServersText => PluginText.Get("尚未添加自定义 MCP 服务，可从上方模板一键添加或点击「新增服务」。", "No custom MCP servers yet. Add a template above or click Add Server.");
    public string AddServerLabel => PluginText.Get("新增 MCP 服务", "Add MCP server");
    public string SaveServerLabel => PluginText.Get("保存服务", "Save server");
    public string CancelEditLabel => PluginText.Get("取消", "Cancel");

    public bool HasServers => Servers.Count > 0;

    public bool CollabBusEnabled
    {
        get => _settings.Current.Agents.Collab.Enabled;
        set
        {
            if (value == _settings.Current.Agents.Collab.Enabled) return;
            _settings.Update(s => s.Agents.Collab.Enabled = value);
            OnPropertyChanged();
        }
    }

    // Add / Edit form state
    [ObservableProperty] public partial bool IsEditorOpen { get; set; }
    [ObservableProperty] public partial string? EditingId { get; set; }
    [ObservableProperty] public partial string EditName { get; set; } = "";
    [ObservableProperty] public partial string EditTransport { get; set; } = McpTransportKinds.Stdio;
    [ObservableProperty] public partial string EditScope { get; set; } = McpScopes.Global;
    [ObservableProperty] public partial string EditProjectPath { get; set; } = "";
    [ObservableProperty] public partial string EditCommand { get; set; } = "";
    [ObservableProperty] public partial string EditArgsText { get; set; } = "";
    [ObservableProperty] public partial string EditEnvText { get; set; } = "";
    [ObservableProperty] public partial string EditUrl { get; set; } = "";
    [ObservableProperty] public partial string EditHeadersText { get; set; } = "";
    [ObservableProperty] public partial string EditAssignMode { get; set; } = McpAssignModes.All;
    [ObservableProperty] public partial string EditAssignedAgentsText { get; set; } = "";
    [ObservableProperty] public partial string FormError { get; set; } = "";

    public bool IsEditStdio => McpTransportKinds.Normalize(EditTransport) == McpTransportKinds.Stdio;
    public bool IsEditHttp => !IsEditStdio;
    public bool IsEditProjectScope => McpScopes.Normalize(EditScope) == McpScopes.Project;
    public bool IsEditSelectedAgents => McpAssignModes.Normalize(EditAssignMode) == McpAssignModes.Selected;
    public bool HasFormError => FormError.Length > 0;

    partial void OnEditTransportChanged(string value)
    {
        OnPropertyChanged(nameof(IsEditStdio));
        OnPropertyChanged(nameof(IsEditHttp));
    }

    partial void OnEditScopeChanged(string value) => OnPropertyChanged(nameof(IsEditProjectScope));
    partial void OnEditAssignModeChanged(string value) => OnPropertyChanged(nameof(IsEditSelectedAgents));
    partial void OnFormErrorChanged(string value) => OnPropertyChanged(nameof(HasFormError));

    [RelayCommand]
    private void OpenAddForm()
    {
        EditingId = null;
        EditName = "";
        EditTransport = McpTransportKinds.Stdio;
        EditScope = McpScopes.Global;
        EditProjectPath = "";
        EditCommand = "";
        EditArgsText = "";
        EditEnvText = "";
        EditUrl = "";
        EditHeadersText = "";
        EditAssignMode = McpAssignModes.All;
        EditAssignedAgentsText = string.Join(", ", _catalog.Definitions.Take(4).Select(a => a.Id));
        FormError = "";
        IsEditorOpen = true;
    }

    [RelayCommand]
    private void AddFromTemplate(McpTemplateDefinition? template)
    {
        if (template is null) return;
        var record = McpTemplateCatalog.Instantiate(template);
        // Ensure unique name
        var existingNames = new HashSet<string>(_settings.Current.Agents.McpServers.Select(s => s.Name), StringComparer.OrdinalIgnoreCase);
        var baseName = record.Name;
        var suffix = 2;
        while (existingNames.Contains(record.Name))
        {
            record.Name = $"{baseName}-{suffix++}";
        }
        _settings.Update(s => s.Agents.McpServers.Add(record));
        ReloadServers();
    }

    [RelayCommand]
    private void SaveForm()
    {
        var name = EditName.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            FormError = PluginText.Get("请输入服务名称。", "Server name is required.");
            return;
        }

        var transport = McpTransportKinds.Normalize(EditTransport);
        if (transport == McpTransportKinds.Stdio && string.IsNullOrWhiteSpace(EditCommand))
        {
            FormError = PluginText.Get("stdio 传输必须填写命令（例如 npx 或 uvx）。", "Command is required for stdio transport.");
            return;
        }
        if (transport != McpTransportKinds.Stdio && !Uri.TryCreate(EditUrl.Trim(), UriKind.Absolute, out _))
        {
            FormError = PluginText.Get("请输入有效的 http(s) URL。", "A valid http(s) URL is required.");
            return;
        }

        var record = new McpServerRecord
        {
            Id = string.IsNullOrWhiteSpace(EditingId) ? Guid.NewGuid().ToString("N")[..12] : EditingId!,
            Name = name,
            Transport = transport,
            Scope = McpScopes.Normalize(EditScope),
            ProjectPath = McpScopes.Normalize(EditScope) == McpScopes.Project ? EditProjectPath.Trim() : null,
            Enabled = true,
            Command = transport == McpTransportKinds.Stdio ? EditCommand.Trim() : null,
            Args = transport == McpTransportKinds.Stdio ? ParseArgs(EditArgsText) : [],
            Env = transport == McpTransportKinds.Stdio ? ParseKeyValues(EditEnvText, '=') : new(StringComparer.Ordinal),
            Url = transport != McpTransportKinds.Stdio ? EditUrl.Trim() : null,
            Headers = transport != McpTransportKinds.Stdio ? ParseKeyValues(EditHeadersText, ':') : new(StringComparer.Ordinal),
            AssignMode = McpAssignModes.Normalize(EditAssignMode),
            AssignedAgentIds = McpAssignModes.Normalize(EditAssignMode) == McpAssignModes.Selected
                ? EditAssignedAgentsText.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                : [],
        };

        _settings.Update(s =>
        {
            var idx = s.Agents.McpServers.FindIndex(x => x.Id == record.Id);
            if (idx >= 0)
            {
                record.Enabled = s.Agents.McpServers[idx].Enabled;
                s.Agents.McpServers[idx] = record;
            }
            else
            {
                s.Agents.McpServers.Add(record);
            }
        });

        FormError = "";
        IsEditorOpen = false;
        ReloadServers();
    }

    [RelayCommand]
    private void CancelForm()
    {
        FormError = "";
        IsEditorOpen = false;
    }

    public void ReloadServers()
    {
        Servers.Clear();
        foreach (var rec in _settings.Current.Agents.McpServers)
        {
            Servers.Add(new McpServerRowViewModel(
                rec.Clone(),
                OnToggleServerEnabled,
                TestServerAsync,
                OpenEditForm,
                DeleteServer,
                CallToolAsync));
        }
        OnPropertyChanged(nameof(HasServers));
    }

    private void OnToggleServerEnabled(McpServerRowViewModel row)
    {
        _settings.Update(s =>
        {
            var item = s.Agents.McpServers.FirstOrDefault(x => x.Id == row.Id);
            item?.Enabled = row.Enabled;
        });
    }

    private async Task TestServerAsync(McpServerRowViewModel row)
    {
        var result = await _client.ProbeAsync(row.Record);
        _ui.Post(() => row.ApplyProbeResult(result));
    }

    private Task<McpToolCallResult> CallToolAsync(McpServerRowViewModel row, string toolName, string argsJson) =>
        _client.CallToolAsync(row.Record, toolName, argsJson);

    private void OpenEditForm(McpServerRowViewModel row)
    {
        var rec = row.Record;
        EditingId = rec.Id;
        EditName = rec.Name;
        EditTransport = McpTransportKinds.Normalize(rec.Transport);
        EditScope = McpScopes.Normalize(rec.Scope);
        EditProjectPath = rec.ProjectPath ?? "";
        EditCommand = rec.Command ?? "";
        EditArgsText = string.Join(' ', rec.Args);
        EditEnvText = string.Join('\n', rec.Env.Select(kv => $"{kv.Key}={kv.Value}"));
        EditUrl = rec.Url ?? "";
        EditHeadersText = string.Join('\n', rec.Headers.Select(kv => $"{kv.Key}: {kv.Value}"));
        EditAssignMode = McpAssignModes.Normalize(rec.AssignMode);
        EditAssignedAgentsText = string.Join(", ", rec.AssignedAgentIds);
        FormError = "";
        IsEditorOpen = true;
    }

    private void DeleteServer(McpServerRowViewModel row)
    {
        _settings.Update(s => s.Agents.McpServers.RemoveAll(x => x.Id == row.Id));
        ReloadServers();
    }

    private static List<string> ParseArgs(string raw) =>
        raw.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private static Dictionary<string, string> ParseKeyValues(string raw, char separator)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var idx = line.IndexOf(separator);
            if (idx <= 0) continue;
            var k = line[..idx].Trim();
            var v = line[(idx + 1)..].Trim();
            if (k.Length > 0) map[k] = v;
        }
        return map;
    }

    private void OnLanguageChanged(object? sender, EventArgs e) => OnPropertyChanged(string.Empty);

    public void Dispose() => ArcLanguage.Changed -= OnLanguageChanged;
}
