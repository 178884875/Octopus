using System.Text;

namespace Octopus.Terminal.ShellIntegration;

/// <summary>
/// Materializes idempotent OSC 133 / 633 shell integration scripts for zsh, bash, fish, and PowerShell,
/// and provides copyable manual setup snippets for SSH / remote shells.
/// </summary>
public static class ShellIntegrationScripts
{
    public const string ZshInitScript = """
# Octopus Shell Integration (OSC 133 + OSC 7) for Zsh
if [[ -z "$OCTOPUS_SHELL_INTEGRATION_LOADED" ]]; then
  export OCTOPUS_SHELL_INTEGRATION_LOADED=1
  __octopus_preexec_ran=0

  __octopus_osc7() {
    printf '\033]7;file://%s%s\007' "${HOST:-localhost}" "$PWD"
  }

  __octopus_precmd() {
    local __ec=$?
    if (( __octopus_preexec_ran )); then
      printf '\033]133;D;%d\007' "$__ec"
    else
      printf '\033]133;D\007'
    fi
    __octopus_preexec_ran=0
    __octopus_osc7
    printf '\033]133;A\007'
  }

  __octopus_preexec() {
    __octopus_preexec_ran=1
    local __cmd="${1//$'\n'/ }"
    __cmd="${__cmd//$'\r'/ }"
    printf '\033]133;E;%s\007' "$__cmd"
    printf '\033]133;C\007'
  }

  autoload -Uz add-zsh-hook
  add-zsh-hook precmd __octopus_precmd
  add-zsh-hook preexec __octopus_preexec

  PS1=$'%{\033]133;A\007%}'"${PS1}"$'%{\033]133;B\007%}'
fi
""";

    public const string BashInitScript = """
# Octopus Shell Integration (OSC 133 + OSC 7) for Bash
if [ -r /etc/profile ]; then . /etc/profile; fi
if [ -r "$HOME/.bash_profile" ]; then
  . "$HOME/.bash_profile"
elif [ -r "$HOME/.bash_login" ]; then
  . "$HOME/.bash_login"
elif [ -r "$HOME/.profile" ]; then
  . "$HOME/.profile"
fi
if [ -r "$HOME/.bashrc" ]; then . "$HOME/.bashrc"; fi

if [ -z "${OCTOPUS_SHELL_INTEGRATION_LOADED:-}" ]; then
  export OCTOPUS_SHELL_INTEGRATION_LOADED=1
  __octopus_in_cmd=0

  __octopus_debug_trap() {
    if [ "${BASH_COMMAND:-}" = "__octopus_prompt_cmd" ]; then return; fi
    if [ "$__octopus_in_cmd" -eq 0 ]; then
      __octopus_in_cmd=1
      local __cmd="${BASH_COMMAND//$'\n'/ }"
      printf '\033]133;E;%s\007' "$__cmd"
      printf '\033]133;C\007'
    fi
  }

  __octopus_prompt_cmd() {
    local __ec=$?
    if [ "$__octopus_in_cmd" -eq 1 ]; then
      printf '\033]133;D;%d\007' "$__ec"
      __octopus_in_cmd=0
    fi
    printf '\033]7;file://%s%s\007' "${HOSTNAME:-localhost}" "$PWD"
    printf '\033]133;A\007'
  }

  trap '__octopus_debug_trap' DEBUG
  if [ -n "${PROMPT_COMMAND:-}" ]; then
    PROMPT_COMMAND="__octopus_prompt_cmd; ${PROMPT_COMMAND}"
  else
    PROMPT_COMMAND="__octopus_prompt_cmd"
  fi
  PS1="\[\033]133;A\007\]${PS1}\[\033]133;B\007\]"
fi
""";

    public const string FishInitScript = """
# Octopus Shell Integration (OSC 133 + OSC 7) for Fish
if not set -q OCTOPUS_SHELL_INTEGRATION_LOADED
    set -gx OCTOPUS_SHELL_INTEGRATION_LOADED 1
    set -g __octopus_has_cmd 0

    function __octopus_preexec --on-event fish_preexec
        set -g __octopus_has_cmd 1
        set -l cmd (string replace -a \n ' ' -- "$argv[1]")
        printf '\033]133;E;%s\007' "$cmd"
        printf '\033]133;C\007'
    end

    function __octopus_postexec --on-event fish_postexec
        set -l ec $status
        if test "$__octopus_has_cmd" = "1"
            printf '\033]133;D;%d\007' "$ec"
            set -g __octopus_has_cmd 0
        end
    end

    function __octopus_prompt --on-event fish_prompt
        printf '\033]7;file://%s%s\007' (hostname) "$PWD"
        printf '\033]133;A\007'
    end
end
""";

    public const string PowerShellInitScript = """
# Octopus Shell Integration (OSC 133 + OSC 7) for PowerShell
if (-not $env:OCTOPUS_SHELL_INTEGRATION_LOADED) {
    $env:OCTOPUS_SHELL_INTEGRATION_LOADED = '1'
    $script:__OctopusOrigPrompt = $function:prompt
    $script:__OctopusHasRun = $false

    function global:prompt {
        $ec = if ($?) { 0 } elseif ($null -ne $LASTEXITCODE) { $LASTEXITCODE } else { 1 }
        $esc = [char]0x1b
        $bel = [char]0x07
        if ($script:__OctopusHasRun) {
            [Console]::Write("${esc}]133;D;${ec}${bel}")
        }
        $script:__OctopusHasRun = $true
        $cwd = (Get-Location).ProviderPath
        [Console]::Write("${esc}]7;file://${env:COMPUTERNAME}/${cwd}${bel}")
        [Console]::Write("${esc}]133;A${bel}")
        $inner = if ($script:__OctopusOrigPrompt) { & $script:__OctopusOrigPrompt } else { "PS $cwd> " }
        return "${inner}${esc}]133;B${bel}"
    }
}
""";

    private const string ZshProxyZshenv = """
if [[ -n "$OCTOPUS_ORIG_ZDOTDIR" ]]; then
  ZDOTDIR="$OCTOPUS_ORIG_ZDOTDIR"
  [[ -r "$ZDOTDIR/.zshenv" ]] && source "$ZDOTDIR/.zshenv"
else
  [[ -r "$HOME/.zshenv" ]] && source "$HOME/.zshenv"
fi
export ZDOTDIR="$OCTOPUS_ZDOTDIR"
""";

    private const string ZshProxyZprofile = """
local __orig="${OCTOPUS_ORIG_ZDOTDIR:-$HOME}"
[[ -r "$__orig/.zprofile" ]] && source "$__orig/.zprofile"
""";

    private const string ZshProxyZshrc = """
local __orig="${OCTOPUS_ORIG_ZDOTDIR:-$HOME}"
if [[ -n "$OCTOPUS_ORIG_ZDOTDIR" ]]; then
  export ZDOTDIR="$OCTOPUS_ORIG_ZDOTDIR"
else
  unset ZDOTDIR
fi
[[ -r "$__orig/.zshrc" ]] && source "$__orig/.zshrc"
[[ -r "$OCTOPUS_ZDOTDIR/octopus-integration.zsh" ]] && source "$OCTOPUS_ZDOTDIR/octopus-integration.zsh"
""";

    private const string ZshProxyZlogin = """
local __orig="${OCTOPUS_ORIG_ZDOTDIR:-$HOME}"
[[ -r "$__orig/.zlogin" ]] && source "$__orig/.zlogin"
""";

    public static string MaterializeZshDirectory(string rootDir)
    {
        var dir = Path.Combine(rootDir, "zsh");
        Directory.CreateDirectory(dir);
        WriteIfChanged(Path.Combine(dir, "octopus-integration.zsh"), ZshInitScript);
        WriteIfChanged(Path.Combine(dir, ".zshenv"), ZshProxyZshenv);
        WriteIfChanged(Path.Combine(dir, ".zprofile"), ZshProxyZprofile);
        WriteIfChanged(Path.Combine(dir, ".zshrc"), ZshProxyZshrc);
        WriteIfChanged(Path.Combine(dir, ".zlogin"), ZshProxyZlogin);
        return dir;
    }

    public static string MaterializeBashScript(string rootDir)
    {
        var dir = Path.Combine(rootDir, "bash");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "octopus-init.bash");
        WriteIfChanged(file, BashInitScript);
        return file;
    }

    public static string MaterializeFishScript(string rootDir)
    {
        var dir = Path.Combine(rootDir, "fish");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "octopus-init.fish");
        WriteIfChanged(file, FishInitScript);
        return file;
    }

    public static string MaterializePowerShellScript(string rootDir)
    {
        var dir = Path.Combine(rootDir, "pwsh");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "octopus-init.ps1");
        WriteIfChanged(file, PowerShellInitScript);
        return file;
    }

    /// <summary>Copyable rc snippet for SSH / remote hosts where local injection does not apply.</summary>
    public static string GetManualSetupSnippet(string shellName) => shellName.Trim().ToLowerInvariant() switch
    {
        "zsh" => "[[ \"$TERM_PROGRAM\" == \"Octopus\" ]] && precmd() { printf '\\033]133;D;%d\\007\\033]133;A\\007' $?; } && preexec() { printf '\\033]133;E;%s\\007\\033]133;C\\007' \"$1\"; }",
        "bash" => "[[ \"$TERM_PROGRAM\" == \"Octopus\" ]] && PROMPT_COMMAND='printf \"\\033]133;D;%d\\007\\033]133;A\\007\" $?'",
        "fish" => "if test \"$TERM_PROGRAM\" = Octopus; function __oct_pre --on-event fish_preexec; printf '\\033]133;E;%s\\007\\033]133;C\\007' \"$argv[1]\"; end; function __oct_post --on-event fish_postexec; printf '\\033]133;D;%d\\007\\033]133;A\\007' $status; end; end",
        "pwsh" or "powershell" => "if ($env:TERM_PROGRAM -eq 'Octopus') { function prompt { \"$([char]27)]133;D;$LASTEXITCODE$([char]7)$([char]27)]133;A$([char]7)PS $($executionContext.SessionState.Path.CurrentLocation)> $([char]27)]133;B$([char]7)\" } }",
        _ => GetManualSetupSnippet("zsh"),
    };

    private static void WriteIfChanged(string path, string content)
    {
        var normalized = content.Replace("\r\n", "\n");
        if (File.Exists(path) && string.Equals(File.ReadAllText(path, Encoding.UTF8), normalized, StringComparison.Ordinal))
        {
            return;
        }
        File.WriteAllText(path, normalized, new UTF8Encoding(false));
    }
}
