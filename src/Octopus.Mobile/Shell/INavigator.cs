using Octopus.Mobile.Bots;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Shell;

/// <summary>
/// Where the view models send the person next. The layout is a plain hierarchy (design/ui/移动端布局方案.html, A):
/// hosts, then one host's projects and sessions, then one session's terminal. Before there are hosts to show, the
/// first page is the welcome page, with the pages that sign in or add a computer on top of it
/// (~/code/Octopus/design/mobile/01-登录与连接方式.md).
/// </summary>
public interface INavigator
{
    void ShowHost(RemoteHost host);
    /// <summary>Opens the dedicated workspace for a Bot (Chats/Sessions, Home, Connectors, Settings).</summary>
    void ShowBot(RemoteBot bot, BotDetailTab initialTab = BotDetailTab.Sessions) { }
    /// <summary>Opens a multi-bot Group Room (optionally focused on a specific thread).</summary>
    void ShowBotGroup(RemoteBotGroup group, string? threadId = null) { }
    /// <summary>A session's terminal, or its GUI conversation when the host supports it (its details otherwise).</summary>
    void ShowSession(RemoteSession session);
    /// <summary>Switches from the current session page directly to another session without stacking session pages.</summary>
    void ReplaceSession(RemoteSession session)
    {
        Back();
        ShowSession(session);
    }
    /// <summary>A session's GUI conversation.</summary>
    void ShowConversation(RemoteSession session);
    /// <summary>Everything about a session and what can be done to it.</summary>
    void ShowSessionDetails(RemoteSession session);
    /// <summary>Picks a folder of a host and makes it a project there; <paramref name="created"/> runs after the page left.</summary>
    void ShowFolderPicker(RemoteHost host, Action<RemoteProject>? created = null);
    // Files, changes and diffs (Files/).
    /// <summary>Lists the files and folders inside <paramref name="folder"/> (or <paramref name="project"/>'s own folder when null).</summary>
    void ShowFiles(RemoteProject project, string? folder = null);
    /// <summary>Shows one file of <paramref name="project"/> read-only; <paramref name="location"/> is shown under its name.</summary>
    void ShowFile(RemoteProject project, string path, string? location = null);
    /// <summary>Lists the uncommitted git changes of <paramref name="workspacePath"/> (or <paramref name="project"/>'s own folder when null).</summary>
    void ShowChanges(RemoteProject project, string? workspacePath = null);
    /// <summary>Shows the diff of one change listed by <see cref="ShowChanges"/>.</summary>
    void ShowDiff(RemoteProject project, string? workspacePath, RemoteChange change);
    void ShowPairing(RemoteHost host);
    /// <summary>Getting into a computer of the account with its access password; once in, its page replaces this one.</summary>
    void ShowAccessPassword(RemoteHost host);
    /// <summary>The number of a pairing that is already under way: a computer the person named by its address.</summary>
    void ShowPairing(string hostName, PairingAttempt attempt);
    /// <summary>The page that takes a computer's address or a pairing link.</summary>
    void ShowAddHost();
    /// <summary>Opens the add-host page pre-filled with a scanned/deep-linked target, optionally starting pairing right away.</summary>
    void ShowAddHost(string? initialTarget, bool autoConnect = false) => ShowAddHost();
    /// <summary>Signing in from the host list of a phone used without an account.</summary>
    void ShowSignIn();
    /// <summary>The page that takes the address of a service of the person's own.</summary>
    void ShowCustomServer();
    /// <summary>Opens the custom-server page pre-filled with a scanned/deep-linked <c>octopus://relay?…</c> setup link.</summary>
    void ShowCustomServer(string? initialLink) => ShowCustomServer();
    /// <summary>Me › Voice input: which engine turns speech into text, and its keys.</summary>
    void ShowVoiceSettings() { }
    /// <summary>Me › Settings: unified mobile Settings Center (appearance, anti-freeze recovery, voice, terminal, account &amp; updates).</summary>
    void ShowSettings() { }
    /// <summary>Settings › Diagnostics &amp; Logs: inspect sanitized crash/runtime logs and share bundles with developers.</summary>
    void ShowDiagnostics() { }
    /// <summary>Opens the unified Project Hub (Sessions, Files, Git Changes, Branch Workspaces &amp; SSH Tunnels) for a project.</summary>
    void ShowProjectHub(RemoteProject project, int initialTab = 0) { }
    /// <summary>Me › Usage &amp; Quota: multi-agent quota windows and accounts across paired Desktop hosts.</summary>
    void ShowUsage(RemoteHost? host = null) { }
    /// <summary>Me › SSH Tunnels: manage SSH port-forwarding tunnels and test SSH hosts on paired Desktop hosts.</summary>
    void ShowTunnels(RemoteHost? host = null) { }
    /// <summary>Me › Desktop Settings: configure remote Desktop agents, providers, terminal, workspace cleanup, and plugins.</summary>
    void ShowDesktopSettings(RemoteHost? host = null) { }
    /// <summary>Back to the first page, whatever is on top of it.</summary>
    void ShowFirst();
    /// <summary>Leaves the page on top.</summary>
    void Back();
}

/// <summary>A page that holds something to let go of when it leaves the stack for good (not when another page covers it).</summary>
public interface IClosablePage
{
    void OnClosed();
}
