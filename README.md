# Agent Switcher

[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011-0078D4?logo=windows)](https://www.microsoft.com/windows)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![Language](https://img.shields.io/badge/Language-English%20%7C%20Русский-green)](#localization)

**Agent Switcher** is a Windows desktop and system tray utility for saving and switching between accounts, monitoring quota limits, and executing automated failover across AI coding tools: **OpenAI Codex**, **Anthropic Claude** (Code & Desktop), **Google Antigravity IDE**, and **Custom API Gateways**.

All credentials and sessions remain strictly on your local machine, encrypted with Windows DPAPI. Agent Switcher operates with zero telemetry and requires no central server or cloud backend.

---

## Supported Capabilities

| Feature / Capability | OpenAI Codex | Anthropic Claude (Code & Desktop) | Google Antigravity IDE |
| :--- | :---: | :---: | :---: |
| **Profile & Session Management** | Supported | Supported | Supported |
| **Live Session Reconciliation** | Supported | Supported | Supported |
| **Safe Account Switching** | Supported | Supported | Supported |
| **Quota & Limit Monitoring** | Supported (5h & weekly) | Supported (5h & weekly) | Supported (IDE language server) |
| **Auto-Failover** | Supported (0% 5h threshold) | Supported (0% 5h threshold) | Supported (0% 5h threshold) |
| **Active Work Forecasting** | Supported | Supported | Supported (Gemini 7d canonical) |
| **Conversation Continuation** | Experimental (CLI resume) | Experimental (CLI resume) | Unsupported |
| **API Gateways & Proxies** | Supported (OpenAI format) | Supported (Anthropic format) | Supported |
| **System Tray Quick Switch** | Supported | Supported | Supported |

---

## Core Features

### Session Management & Safe Switching
- **Live Session Reconciliation**: Automatically detects when you sign in or sign out externally, preventing phantom session captures or desynchronized UI states.
- **Safety Interlock**: Re-saves and validates current active credentials before switching to prevent accidental session loss.
- **Empty / Logged-Out Rejection**: Refuses to capture corrupted or logged-out token stores.
- **Free Account Policy**: Free tier accounts can be saved and switched manually at any time, but are never selected as automatic recommendation or Auto-Failover targets.
- **Local Protection**: All session tokens and API keys are encrypted at rest using Windows DPAPI (`CurrentUser` scope) and stored in a protected local vault.

### Auto-Failover
- Automatically triggers a switch when the active account's primary 5-hour blocking quota reaches **0%** (or encounters persistent rate limits).
- **10-Second Interactive Countdown**: Displays a countdown banner showing the target account and selection rationale.
- **User Controls**:
  - `Switch now`: Immediately bypasses the remaining delay and switches accounts.
  - `Cancel`: Aborts the automatic switch and suppresses failover on that account for 15 minutes.
- **Manual Action Interlock**: Executing a manual account switch immediately cancels any pending failover countdown.
- **Exclusion Filters**: Paused accounts, accounts explicitly excluded from Auto-Failover, Free tier accounts, and accounts lacking verified vault credentials are automatically bypassed.

### Quota Monitoring & Analytics
- **Dual-Horizon Tracking**: Monitors short-term blocking quotas (5h) alongside canonical replenishment quotas (7d / weekly / monthly).
- **Active Work Remaining Forecast**: Calculates projected work time before quota exhaustion based on active consumption bursts. Displays honest confidence ratings (`High`, `Medium`, `Low`, or `Not enough data`).
- **Interactive Time-Series Charts**: Multi-window filtering, hover tooltips with snapshot details, and timeline event markers for switches (`⇄`), failovers (`⚡`), quota exhaustion (`⚠`), and plan updates (`★`).

### Encrypted Portability Packages (`.agpack`)
- **Portability Scope**: Export one account, selected accounts, or all accounts across providers.
- **Optional API Gateways**: Securely include custom API gateway definitions and proxy keys.
- **Data Isolation**: `.agpack` packages contain only account profiles, portable credentials, and optional API gateways. Quota telemetry history, activity logs, notification secrets, and UI settings are never included.
- **Encryption Standard**: AES-256-GCM authenticated encryption with PBKDF2-HMAC-SHA256 key derivation (600,000 iterations). Package headers contain zero user identity metadata.
- **Safe Import**: Importing a package populates the local profile database and vault only; it never overwrites live provider files on disk until an explicit switch is performed.

### Notifications
- **Event Alerts**: Instant notifications via Telegram or Discord for quota exhaustion (0%), warning thresholds, quota recovery, and re-authentication requirements.
- **Scheduled vs. Unscheduled Resets**: Every refill of a quota window is classified. A refill at the announced reset time is a *scheduled reset*; a refill while the announced reset is still in the future is an *unscheduled (free) reset* — a provider-wide reset or a redeemed saved reset. Free resets are also written to the activity log.
- **Codex Saved Resets**: Codex can grant "saved" rate-limit resets that you redeem on demand (the same credits as `/usage` in Codex). Agent Switcher reads how many are available, notifies you when a new one is granted, and shows a **Redeem reset** button on the account card. Claude does not expose an equivalent through its usage API.
- **Windows Notifications**: Tray pop-ups for free resets, newly granted saved resets and (optionally) regular scheduled resets — no Telegram/Discord required.
- **Quiet Hours**: Define daily quiet hours with an optional override for critical failover alerts.
- **Periodic Summaries**: Automated status summaries dispatched at configurable intervals (every 1h, 2h, 4h, 6h, 12h, or 24h).
- **Vaulted Secrets**: Bot tokens and webhook URLs are stored encrypted via DPAPI.

### Provider Tracking
- Tracking can be turned off per provider (Codex, Claude, Antigravity IDE) in **Settings → General → Provider tracking**. A disabled provider is ignored completely: no usage requests, no live-session checks, no Auto-Failover or notifications, and its tab and tray section are hidden. Saved accounts are kept.

### Data & History Export
- **Quota History CSV**: Timestamped quota measurement points.
- **Activity Log CSV**: Audit trail of manual switches, Auto-Failover events, plan changes, and errors.
- **Complete JSON Export**: Full structural export for custom data analysis.

### Custom API Gateways
- Configure custom OpenAI- and Anthropic-compatible reverse proxies and corporate gateways with custom base URLs, headers, and target tools.

---

## How Account Switching Works

```
[Agent Switcher UI / Tray]
         │
         ▼
[Live Session Check] ────────► (Valid Session Active?)
         │                              │ Yes
         │                              ▼
         ├────────────────────► [Preserve Active Session into Vault]
         │
         ▼
[Switch Execution]
   • Decrypt target credentials from DPAPI vault
   • Write target session to provider store (~/.codex, Claude state, Antigravity state)
   • Update local database status
         │
         ▼
[Switch Verification] ───────► (Confirm Session Live) ──► Complete
```

1. **Session Preservation**: Before writing any new tokens to disk, Agent Switcher inspects the active provider session and saves the latest state into your local encrypted vault.
2. **Write**: The selected target account credentials are decrypted from DPAPI storage and written into the tool's live session storage.
3. **Verification**: The session is verified to ensure the provider recognizes the credentials before marking the account active in the UI.

---

## Installation & First Run

### System Requirements
- **Operating System**: Windows 10 (Build 19041+) or Windows 11 (x64)
- **Runtime**: [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) (if using the framework-dependent build; self-contained releases include the runtime)

### Running Agent Switcher
1. Download the latest release binary from the **Releases** page.
2. Launch `AgentSwitcher.exe`.
3. Agent Switcher will appear in your system tray and open the main window.
4. Click **Add Account** to capture your currently active sign-in session for Codex, Claude, or Antigravity IDE.

---

## Local Data Storage & Paths

All application data is stored in your local Windows user profile:

| Component | Path | Description |
| :--- | :--- | :--- |
| **Main Database** | `%LOCALAPPDATA%\AgentSwitcher\app.db` | SQLite database storing accounts, display names, preferences, and API gateway profiles. |
| **Telemetry Database** | `%LOCALAPPDATA%\AgentSwitcher\usage.db` | SQLite database storing quota measurement points and activity switch logs. |
| **Credential Vault** | `%LOCALAPPDATA%\AgentSwitcher\vault\` | DPAPI-encrypted credential and session files (`.dpapi`). |
| **Rollback Backups** | `%LOCALAPPDATA%\AgentSwitcher\backups\` | Encrypted rollback snapshots created during account switches. |
| **Logs** | `%LOCALAPPDATA%\AgentSwitcher\logs\` | Local diagnostic logs. |

---

## Building from Source

### Prerequisites
- Windows 10 or 11 (x64)
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)

### Commands

```powershell
# Clone the repository
git clone https://github.com/your-username/AgentSwitcher.git
cd AgentSwitcher

# Run tests
dotnet test tests/AgentSwitcher.Tests/AgentSwitcher.Tests.csproj -c Release

# Publish self-contained single-file executable
dotnet publish src/AgentSwitcher.App/AgentSwitcher.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish/
```

You can also use the PowerShell build script:
```powershell
.\Build-App.ps1 -NoPause
```

---

## Known Limitations

- **Windows Only**: Built natively for Windows utilizing WPF, WinForms NotifyIcon interop, and Windows DPAPI.
- **Antigravity Live Monitoring**: Live quota retrieval for Google Antigravity requires the local Antigravity IDE to be running (queries the local language server process). When the IDE is closed, the latest cached snapshot with timestamp is displayed.
- **Conversation Continuation**: CLI continuation is experimental for Codex and Claude CLI, and unsupported for Antigravity IDE.
- **Free Accounts**: Free tier accounts are excluded from automatic recommendations and Auto-Failover targets.
- **Burn-Rate Forecasting**: Requires recorded active consumption intervals; newly added accounts display `Not enough data` until sufficient evidence is gathered.

---

## Localization

Agent Switcher includes English and Russian localization. Switch languages anytime in **Settings → General → Language** (Настройки → Общие → Язык интерфейса).

---

## Security & Privacy

1. **Local-Only Operation**: All data remains on your machine. There is no telemetry or external project server.
2. **DPAPI Encryption**: All tokens, session cookies, and API keys are encrypted at rest using Windows DPAPI (`CurrentUser` scope).
3. **Encrypted Portability**: Exported `.agpack` packages use AES-256-GCM authenticated encryption with PBKDF2-HMAC-SHA256 (600,000 iterations).
4. **Direct Communication**: Network calls occur solely between your local machine and official provider endpoints (OpenAI, Anthropic, Google) for quota verification, and user-configured notification endpoints (Telegram, Discord).

For vulnerability reporting or security policy details, see [SECURITY.md](SECURITY.md).

---

## Contributing

Contributions and bug reports are welcome. See [CONTRIBUTING.md](CONTRIBUTING.md) for contribution guidelines.

---

## License

This project is licensed under the [MIT License](LICENSE).
