# Agent Switcher

A Windows tray app for juggling several accounts in AI coding tools — OpenAI Codex, Claude (Code and Desktop) and Google Antigravity IDE. It saves each account's session, switches between them in one click, shows how much of the 5-hour and weekly limits is left, and can switch to another account by itself when the current one runs out.

Everything stays on your machine. Sessions are encrypted with Windows DPAPI; there is no server and no telemetry.

Russian and English UI.

## What it does

- **Accounts.** Save the session you're signed in with, add more, switch from the window or the tray. Before switching, the current account's latest tokens are saved, and the tool (Codex, Claude, the IDE) is closed so it can't write old tokens back.
- **Limits.** 5-hour and weekly usage for every saved account, with reset times and a rough "how long will this last" estimate based on how fast you've been burning through it.
- **Auto-Failover.** When the active account hits 0% on the 5-hour window, it counts down for 10 seconds and switches to the account with the most quota left. Paused, excluded and free-tier accounts are never picked.
- **Resets.** Tells a regular reset apart from an early one, so you notice when a provider hands out a free reset. For Codex it also shows saved ("banked") resets and lets you redeem them from the account card.
- **Notifications.** Telegram and/or Discord for low or empty quota, sign-in problems, Auto-Failover and resets, plus an optional periodic status report. Quiet hours supported. Reset pop-ups also work locally, without any messenger.
- **Per-provider tracking.** Don't use Claude? Turn it off in Settings → General and the app stops touching it entirely.
- **API gateways.** Point Codex/Claude at an OpenAI- or Anthropic-compatible proxy and track its balance.
- **Export.** Move accounts between machines with an encrypted `.agpack` file (AES-256-GCM, password-based). Usage history and the activity log can be exported to CSV/JSON.

| | Codex | Claude | Antigravity IDE |
| --- | :---: | :---: | :---: |
| Save / switch accounts | ✓ | ✓ | ✓ |
| Usage limits | 5h + weekly | 5h + weekly | while the IDE is running |
| Auto-Failover | ✓ | ✓ | ✓ |
| Saved resets | ✓ | — | — |
| Resume conversation after failover | experimental | experimental | — |

## Install

Grab `AgentSwitcher.exe` from [Releases](https://github.com/smilekritik/ai_switcher/releases) and run it. Release builds are self-contained, so no .NET install is needed. Windows 10 (19041+) or 11, x64.

Then sign in to Codex / Claude / Antigravity as usual and click **Add account** — the current session is saved. To add another account, click **Add account** again; the app saves the current one first and opens the sign-in.

## Where things are stored

`%LOCALAPPDATA%\AgentSwitcher\`

- `app.db` — accounts and settings
- `usage.db` — usage history and activity log
- `vault\` — encrypted sessions and keys
- `backups\` — encrypted snapshots taken before each switch
- `*.log` — crash logs, if something went wrong

Back up this folder (or export an `.agpack`) before reinstalling Windows. DPAPI data can only be decrypted by the same Windows user.

## Command line

`as.exe` ships alongside the app:

```
as status
as list --provider Claude --json
as switch "Work"
as refresh
```

There's also a small VS Code / Cursor extension in [`extensions/vscode-agentswitcher`](extensions/vscode-agentswitcher) that shows the active account and quota in the status bar.

## Building

Needs Windows and the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```powershell
git clone https://github.com/smilekritik/ai_switcher.git
cd ai_switcher
dotnet test
.\Build-App.ps1 -NoPause          # single-file build in publish\agent-switcher
.\scripts\package-release.ps1 -Version 1.0.0   # release zip
```

## Known limitations

- Windows only (WPF, DPAPI).
- Antigravity limits are read from the IDE's local language server, so they only update while the IDE is open; otherwise the last known values are shown.
- The usage endpoints for Codex and Claude aren't public APIs and may change.
- One account signed in on two machines at once will eventually log one of them out — providers rotate refresh tokens. Keep each account active in one place.

## License

[MIT](LICENSE)
