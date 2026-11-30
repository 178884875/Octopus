# Agent logos

One JSON file per built-in agent, named after the agent id (`AgentIcon.AgentId`). Format:

```json
{
  "viewBox": [x, y, w, h],
  "paths": [
    {
      "d": "M…Z",
      "fill": "#D97757 | currentColor",
      "fillRule": "nonzero | evenodd",
      "gradient": { "userSpace": true, "points": [x1, y1, x2, y2], "stops": [{ "offset": 0, "color": "#...", "opacity": 1 }] },
      "stroke": "#... | currentColor",
      "strokeWidth": 1.5,
      "strokeLineCap": "flat | round | square",
      "strokeLineJoin": "miter | round | bevel",
      "opacity": 1.0
    }
  ]
}
```

`currentColor` follows the theme foreground (monochrome logos); a hex value or `gradient` preserves fixed brand colors.
The view box is trimmed to the artwork plus about 6% margin. Custom agents without a file here fall back to the letter tile.

| File | Agent | Source | License of the artwork file |
| --- | --- | --- | --- |
| agoragentic.json | Agoragentic | ACP Registry `agoragentic-acp.svg` (mono stroke) | Apache-2.0 (ACP Registry) |
| agy.json | Antigravity CLI | `@lobehub/icons-static-svg` 1.102.0, `icons/antigravity.svg` (mono) | MIT (package) |
| aider.json | Aider | Orca `agent/icons/agent-icon-glyphs.tsx` (`AiderIcon`), from aider.chat `assets/icons/safari-pinned-tab.svg` | Apache-2.0 (Aider repository) |
| amp.json | Amp | `@lobehub/icons-static-svg`, `icons/amp-color.svg` | MIT (package) |
| auggie.json | Augment Code (Auggie) | ACP Registry `auggie.svg` (mono) | Apache-2.0 (ACP Registry) |
| autohand.json | Autohand Code | ACP Registry `autohand.svg` (mono) | Apache-2.0 (ACP Registry) |
| bob.json | IBM Bob | ACP Registry `bob.svg` (mono) | Apache-2.0 (ACP Registry) |
| claude.json | Claude Code | `@lobehub/icons-static-svg` 1.102.0, `icons/claude-color.svg` | MIT (package) |
| cline.json | Cline | `@lobehub/icons-static-svg` 1.106.0, `icons/cline.svg` (mono) | MIT (package) |
| codebuddy.json | CodeBuddy Code | `@lobehub/icons-static-svg` 1.106.0, `icons/codebuddy-color.svg` | MIT (package) |
| codebuff.json | Codebuff | `CodebuffAI/codebuff` `freebuff-logo.svg` mark embedded in `assets/ads/freebuff-pro-hero.svg` (mono) | Apache-2.0 (Codebuff repository) |
| codex.json | Codex CLI | `@lobehub/icons-static-svg`, `icons/openai.svg` (mono) | MIT (package) |
| comate.json | Comate CLI | Baidu Comate official JetBrains plugin icon (`plugins.jetbrains.com/files/23475/.../default.svg`) | Trademark / product mark |
| continue.json | Continue CLI | `continuedev/continue` `extensions/intellij/src/main/resources/icons/continue.svg` (mono) | Apache-2.0 (Continue repository) |
| copilot.json | GitHub Copilot | `@lobehub/icons-static-svg`, `icons/githubcopilot.svg` (mono) | MIT (package) |
| cortex.json | Cortex Code | `@lobehub/icons-static-svg` 1.106.0, `icons/snowflake-color.svg` | MIT (package) |
| corust.json | Corust Agent | ACP Registry `corust-agent.svg` (mono, transform baked) | Apache-2.0 (ACP Registry) |
| crow.json | crow-cli | ACP Registry `crow-cli.svg` (mono) | Apache-2.0 (ACP Registry) |
| crush.json | Crush | `charmbracelet/crush` `internal/oauth/callback/heartbit.svg` | FSL-1.1-MIT (Crush repository) |
| cursor.json | Cursor | `@lobehub/icons-static-svg`, `icons/cursor.svg` (mono) | MIT (package) |
| deepagents.json | DeepAgents | ACP Registry `deepagents.svg` (mono) | Apache-2.0 (ACP Registry) |
| devin.json | Devin CLI | `@lobehub/icons-static-svg` 1.106.0, `icons/devin-color.svg` | MIT (package) |
| dimcode.json | DimCode | ACP Registry `dimcode.svg` (mono) | Apache-2.0 (ACP Registry) |
| dirac.json | Dirac | `dirac.run/static/images/dirac.svg` (δ glyph converted to path + amber impulse mark) | Product mark |
| droid.json | Droid (Factory) | Orca `src/renderer/src/components/status-bar/icons.tsx` (`DroidIcon`, mono) | MIT (Orca, github.com/stablyai/orca) |
| fast-agent.json | fast-agent | ACP Registry `fast-agent.svg` (mono, merged path) | Apache-2.0 (ACP Registry) |
| forge.json | ForgeCode | `forgecode.dev/shared/brand/favicon-dark.svg` (mono) | Product mark |
| gemini.json | Gemini CLI | `@lobehub/icons-static-svg`, `icons/gemini-color.svg` | MIT (package) |
| glm.json | GLM Agent | ACP Registry `glm-acp-agent.svg` (Z.ai mark, mono) | Apache-2.0 (ACP Registry) |
| goose.json | Goose | `@lobehub/icons-static-svg`, `icons/goose.svg` (mono) | MIT (package) |
| grok.json | Grok | `@lobehub/icons-static-svg`, `icons/grok.svg` (mono) | MIT (package) |
| harn.json | Harn | ACP Registry `harn.svg` (mono) | Apache-2.0 (ACP Registry) |
| hermes.json | Hermes Agent | `@lobehub/icons-static-svg` 1.106.0, `icons/hermesagent.svg` (mono) | MIT (package) |
| jules.json | Jules Tools | `simple-icons`, `icons/googlejules.svg` (#715DF2 brand violet) | CC0-1.0 (Simple Icons) |
| junie.json | Junie | `@lobehub/icons-static-svg` 1.106.0, `icons/junie-color.svg` | MIT (package) |
| kilo.json | Kilo Code | `@lobehub/icons-static-svg` 1.106.0, `icons/kilocode.svg` (mono) | MIT (package) |
| kimchi.json | Kimchi | ACP Registry `kimchi.svg` (mono) | Apache-2.0 (ACP Registry) |
| kimi.json | Kimi CLI | `@lobehub/icons-static-svg`, `icons/kimi-color.svg` | MIT (package) |
| kiro.json | Kiro | `@lobehub/icons-static-svg`, `icons/kiro-color.svg` | MIT (package) |
| letta.json | Letta Code | `docs.letta.com/favicon.svg` (mono) | Product mark |
| mimo.json | MiMo Code | `@lobehub/icons-static-svg` 1.106.0, `icons/xiaomimimo.svg` (mono) | MIT (package) |
| minimax.json | MiniMax Code | `@lobehub/icons-static-svg`, `icons/minimax-color.svg` | MIT (package) |
| minion.json | Minion Code | ACP Registry `minion-code.svg` (mono) | Apache-2.0 (ACP Registry) |
| muse.json | Muse | `@lobehub/icons-static-svg`, `icons/muse-color.svg` (gradient reduced to #0064E0) | MIT (package) |
| nanocoder.json | Nanocoder | `Nano-Collective/nanocoder` `plugins/vscode/media/icon.svg` (mono) | MIT (Nanocoder repository) |
| nova.json | Nova | ACP Registry `nova.svg` (mono) | Apache-2.0 (ACP Registry) |
| omp.json | omp | `omp.sh` homepage mark (also in Orca `agent-icon-glyphs.tsx`, linear gradient) | MIT (Orca / omp) |
| openclaw.json | OpenClaw | `@lobehub/icons-static-svg` 1.106.0, `icons/openclaw-color.svg` | MIT (package) |
| opencode.json | OpenCode | `@lobehub/icons-static-svg`, `icons/opencode.svg` (mono) | MIT (package) |
| openhands.json | OpenHands CLI | `@lobehub/icons-static-svg` 1.106.0, `icons/openhands-color.svg` (#000 outline mapped to currentColor) | MIT (package) |
| oz.json | Warp Oz CLI | `simple-icons`, `icons/warp.svg` (#01A4FF Warp blue) | CC0-1.0 (Simple Icons) |
| pi.json | Pi | ACP Registry `pi-acp.svg` (mono) | Apache-2.0 (ACP Registry) |
| poolside.json | Poolside | ACP Registry `poolside.svg` (mono) | Apache-2.0 (ACP Registry) |
| qoder.json | Qoder CLI | `@lobehub/icons-static-svg` 1.106.0, `icons/qoder-color.svg` | MIT (package) |
| qoder-cn.json | Qoder CLI CN | `@lobehub/icons-static-svg` 1.106.0, `icons/qoder-color.svg` | MIT (package) |
| qwen.json | Qwen Code | `@lobehub/icons-static-svg`, `icons/qwen-color.svg` (fill #082DFF replaced by #615CED for dark contrast) | MIT (package) |
| sigit.json | siGit Code | ACP Registry `sigit.svg` (mono, transform baked) | Apache-2.0 (ACP Registry) |
| stakpak.json | Stakpak | ACP Registry `stakpak.svg` (mono) | Apache-2.0 (ACP Registry) |
| trae.json | Trae Agent | `@lobehub/icons-static-svg` 1.106.0, `icons/trae-color.svg` | MIT (package) |
| vibe.json | Mistral Vibe | ACP Registry `mistral-vibe.svg` (#FA5310 Mistral orange) | Apache-2.0 (ACP Registry) |
| vtcode.json | VT Code | `vinhnx/VTCode` `resources/icons/vtcode-mark.svg` (mono) | MIT (VTCode repository) |

All logos are trademarks of their respective owners and are used here only to identify the corresponding product.
