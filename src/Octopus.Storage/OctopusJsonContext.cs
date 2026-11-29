using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Plugins;
using Octopus.Core.Projects;
using Octopus.Core.Sandboxes;
using Octopus.Core.Settings;

namespace Octopus.Storage;

/// <summary>Source-generated JSON metadata for the files Octopus writes. Use <see cref="FileOptions"/> to (de)serialize.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
    Converters = [typeof(OctopusJsonContext.KindConverter), typeof(OctopusJsonContext.PluginSourceConverter), typeof(OctopusJsonContext.FileAccessConverter), typeof(OctopusJsonContext.TunnelKindConverter), typeof(OctopusJsonContext.AccountOriginConverter), typeof(OctopusJsonContext.ProviderProtocolConverter), typeof(OctopusJsonContext.ModelSlotTierConverter), typeof(OctopusJsonContext.WorkspaceTaskKindConverter), typeof(OctopusJsonContext.AgentSurfaceConverter), typeof(OctopusJsonContext.AcpAdapterPolicyConverter), typeof(OctopusJsonContext.CollabIsolationModeConverter), typeof(OctopusJsonContext.BotChatKindConverter), typeof(OctopusJsonContext.BotChatStatusConverter), typeof(OctopusJsonContext.BotWorkItemStatusConverter), typeof(OctopusJsonContext.BotGroupReplyModeKindConverter), typeof(OctopusJsonContext.BotGroupTurnStatusConverter), typeof(OctopusJsonContext.SandboxProviderKindConverter), typeof(OctopusJsonContext.SandboxNetworkPolicyConverter), typeof(OctopusJsonContext.SandboxLifecyclePolicyConverter), typeof(OctopusJsonContext.SandboxWorktreeModeConverter), typeof(OctopusJsonContext.SandboxGitMountModeConverter), typeof(OctopusJsonContext.SandboxInstanceStateConverter)])]
[JsonSerializable(typeof(ProjectsDocument))]
[JsonSerializable(typeof(AppSettingsModel))]
[JsonSerializable(typeof(PluginsDocument))]
[JsonSerializable(typeof(AccountsDocument))]
[JsonSerializable(typeof(ProvidersDocument))]
[JsonSerializable(typeof(SandboxesDocument))]
[JsonSerializable(typeof(BotsDocument))]
[JsonSerializable(typeof(BotGroupsDocument))]
[JsonSerializable(typeof(BotGroupRoomDocument))]
[JsonSerializable(typeof(BotHomeManifest))]
[JsonSerializable(typeof(BotSharePayload))]
[JsonSerializable(typeof(BotMcpFileDocument))]
public sealed partial class OctopusJsonContext : JsonSerializerContext
{
    /// <summary>Writes <see cref="ProjectItemKind"/> as a camelCase string.</summary>
    public sealed class KindConverter() : JsonStringEnumConverter<ProjectItemKind>(JsonNamingPolicy.CamelCase);

    public sealed class TunnelKindConverter() : JsonStringEnumConverter<TunnelKind>(JsonNamingPolicy.CamelCase);

    public sealed class PluginSourceConverter() : JsonStringEnumConverter<PluginSource>(JsonNamingPolicy.CamelCase);

    public sealed class FileAccessConverter() : JsonStringEnumConverter<FileAccessKind>(JsonNamingPolicy.CamelCase);

    public sealed class AccountOriginConverter() : JsonStringEnumConverter<AccountOrigin>(JsonNamingPolicy.CamelCase);

    public sealed class ProviderProtocolConverter() : JsonStringEnumConverter<ProviderProtocol>(JsonNamingPolicy.CamelCase);

    public sealed class ModelSlotTierConverter() : JsonStringEnumConverter<ModelSlotTier>(JsonNamingPolicy.CamelCase);

    public sealed class WorkspaceTaskKindConverter() : JsonStringEnumConverter<WorkspaceTaskKind>(JsonNamingPolicy.CamelCase);

    public sealed class AgentSurfaceConverter() : JsonStringEnumConverter<AgentSurface>(JsonNamingPolicy.CamelCase);

    public sealed class AcpAdapterPolicyConverter() : JsonStringEnumConverter<AcpAdapterPolicy>(JsonNamingPolicy.CamelCase);

    public sealed class CollabIsolationModeConverter() : JsonStringEnumConverter<CollabIsolationMode>(JsonNamingPolicy.CamelCase);

    public sealed class BotChatKindConverter() : JsonStringEnumConverter<BotChatKind>(JsonNamingPolicy.CamelCase);

    public sealed class BotChatStatusConverter() : JsonStringEnumConverter<BotChatStatus>(JsonNamingPolicy.CamelCase);

    public sealed class BotWorkItemStatusConverter() : JsonStringEnumConverter<BotWorkItemStatus>(JsonNamingPolicy.CamelCase);

    public sealed class BotGroupReplyModeKindConverter() : JsonStringEnumConverter<BotGroupReplyModeKind>(JsonNamingPolicy.CamelCase);

    public sealed class BotGroupTurnStatusConverter() : JsonStringEnumConverter<BotGroupTurnStatus>(JsonNamingPolicy.CamelCase);

    public sealed class SandboxProviderKindConverter() : JsonStringEnumConverter<SandboxProviderKind>(JsonNamingPolicy.CamelCase);

    public sealed class SandboxNetworkPolicyConverter() : JsonStringEnumConverter<SandboxNetworkPolicy>(JsonNamingPolicy.CamelCase);

    public sealed class SandboxLifecyclePolicyConverter() : JsonStringEnumConverter<SandboxLifecyclePolicy>(JsonNamingPolicy.CamelCase);

    public sealed class SandboxWorktreeModeConverter() : JsonStringEnumConverter<SandboxWorktreeMode>(JsonNamingPolicy.CamelCase);

    public sealed class SandboxGitMountModeConverter() : JsonStringEnumConverter<SandboxGitMountMode>(JsonNamingPolicy.CamelCase);

    public sealed class SandboxInstanceStateConverter() : JsonStringEnumConverter<SandboxInstanceState>(JsonNamingPolicy.CamelCase);

    /// <summary>The context's options with the computed <c>DisplayTitle</c> property removed from the contract.</summary>
    public static JsonSerializerOptions FileOptions => s_fileOptions ??= CreateOptions();

    /// <summary>Typed metadata for a file model. .NET 11 added the generic GetTypeInfo&lt;T&gt;() shortcut; net10.0 needs the cast.</summary>
    public static JsonTypeInfo<T> FileTypeInfo<T>() => (JsonTypeInfo<T>)FileOptions.GetTypeInfo(typeof(T));

    private static JsonSerializerOptions? s_fileOptions;

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(Default.Options)
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            TypeInfoResolver = Default.WithAddedModifier(info =>
            {
                if (info.Type == typeof(ProjectItem))
                {
                    for (var i = info.Properties.Count - 1; i >= 0; i--)
                    {
                        if (info.Properties[i].Name == "displayTitle") info.Properties.RemoveAt(i);
                    }
                }
                else if (info.Type == typeof(ProjectWorkspace))
                {
                    for (var i = info.Properties.Count - 1; i >= 0; i--)
                    {
                        if (info.Properties[i].Name == "displayName") info.Properties.RemoveAt(i);
                    }
                }
                else if (info.Type == typeof(BotChat))
                {
                    for (var i = info.Properties.Count - 1; i >= 0; i--)
                    {
                        if (info.Properties[i].Name == "displayTitle") info.Properties.RemoveAt(i);
                    }
                }
            })
        };
        options.MakeReadOnly();
        return options;
    }
}
