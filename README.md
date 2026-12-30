<div align="center">

# Agent Switcher

**Switch between Codex, Claude and Antigravity IDE accounts from the Windows tray and see how much quota each account has left.**

[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-0078D4)](#download)
[![Built with .NET 8 and WPF](https://img.shields.io/badge/.NET%208-WPF-512BD4)](#build-from-source)
[![License](https://img.shields.io/badge/license-MIT-2EA043)](LICENSE)

[Download](#download) · [Quick start](#quick-start) · [Features](#features) · [Notifications](#notifications) · [Move to another PC](#move-to-another-pc) · [Build from source](#build-from-source) · [Русский](README.ru.md)

</div>

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/accounts-dark.png">
  <img src="docs/images/accounts-light.png" alt="Three sample Codex accounts sorted by remaining five-hour quota. Work has 100% left, Personal has 21%, and Research has reached its limit.">
</picture>

## Download

1. Open [GitHub Releases](https://github.com/smilekritik/ai_switcher/releases) and look for `AgentSwitcher-v…-win-x64.zip` under **Assets**. If no build is available, [build from source](#build-from-source).
2. Extract the ZIP and run `AgentSwitcher.exe`. The app includes the .NET runtime. It runs on Windows 10 (build 19041 or newer) and Windows 11, x64.
3. In **Settings → General**, turn off providers you don't use. The interface supports English and Russian and follows the Windows theme by default.

## Quick start

1. Sign in to your coding tool as usual. Open its tab in Agent Switcher under the same Windows user.
2. On the **Signed in on this PC** card, click **Save account**. You can see the current account's limits before saving it. Saving lets you switch back later.
3. To add another account, choose **Add account** and review the prompt. After signing in, return to the same tab and save the new account. Use **⋮ → Edit account** to give it a recognizable name.
4. Click **Switch** or select an account from the tray. Check the active marker before starting work.

> [!IMPORTANT]
> Save your work before switching or starting another sign-in. Agent Switcher may close the provider app to save its current session. You can change whether it reopens after switching in **Settings → General**.

**Want two Codex windows?** Use **⋮ → Open Codex separately**. This experimental option starts the Windows desktop app with a separate data folder for that profile. Sign in the first time and check the account in the new window. Subsequent launches reuse its settings and history. The regular **Switch** button still changes the main session.

## Close to tray

The first time you click **×**, choose **Minimize to tray** to keep usage checks and notifications running, or **Quit Agent Switcher** to stop the app. Check **Remember my choice** to skip this question next time. Change it in **Settings → General → When closing the window (×)**.

Double-click the tray icon to reopen the window. **Quit** in the tray menu always exits immediately.

Right-click the tray icon to check quotas or switch accounts. A check mark identifies the active account. A red dot means a limit has been reached. The time after **reset** counts down to the next reset. A value such as **~1h 33m** estimates how much longer you can work at your recent pace.

![Windows tray menu with sample Codex accounts and the Add account submenu open for Codex, Claude and Antigravity IDE](docs/images/tray.png)

## Features

| Task | Where to find it |
| --- | --- |
| Pick an account | By default, accounts with quota left in both windows come first, sorted by five-hour quota and then weekly quota. **Settings → General → Account order in the app and tray** also offers weekly quota, active first, name and recent use. |
| Check limits | Cards show remaining percentages and reset times. Antigravity needs the IDE open to read fresh limits. Codex also shows saved resets when available. |
| Check Skydive limits | Enable **Settings → General → Show Skydive limits** to see remaining minutes on cards and in the tray. The app estimates minutes from the separate 60-minute allowance when Skydive reports it. [OpenAI’s trial](https://help.openai.com/en/articles/20001753-skydive-holiday-promo) ends January 2, 2027 at 18:00 UTC. |
| Start a five-hour window automatically | Enable **Start the 5h cooldown after a reset** under **Settings → General**. After a scheduled or bonus reset the app sends “1” to the selected Codex model. This consumes quota. Use **⋮** to exclude individual accounts. |
| Track a subscription | A paid plan can show **Subscription date unknown** if the provider only reports an earlier billing period. To set the current end date, use **⋮ → Edit account**. Clear it to return to automatic detection. |
| Control detection | Turn off **Automatically track new accounts on this PC** under **Settings → General**. Use **Save current session** to add an unsaved sign-in manually. |
| Review usage | **Analytics** charts quota over time. **Statistics** summarizes estimated active time and switches. Estimates depend on local usage history. |
| Automate switching | **Settings → Automation** controls background refresh and Auto-Failover. Auto-Failover is off by default. Keep automatic refresh enabled if you use it. |
| Connect a gateway | **API gateways** manages OpenAI- and Anthropic-compatible connections. Balance reporting depends on the configured endpoint. |

### Start five-hour windows in Codex

1. On the **Codex** page, select **Start 5h windows**. For a single account, use **⋮ → Start 5h window** on its card.
2. Choose a model. Uncheck any accounts you want to skip, or use **Clear all** and pick individual accounts.
3. Select **Send “1”** to send one message per selected account in a temporary Codex chat. Your active account stays selected. Each message uses quota. **Stop** cancels the remaining work.

The results show each account's reset time when available. An active window may keep its original reset time. A completed message alone does not confirm a new window. Agent Switcher skips paused profiles, duplicate sessions, accounts with exhausted quota and accounts without the chosen model.

Agent Switcher saves a shared model list from one enabled account for 24 hours, including across restarts. Other accounts may have different access. A model rejection triggers one list refresh after the batch. It never resends your message or switches models automatically.

This feature requires Codex Desktop or a compatible Codex CLI installed via npm on Windows. Under **Settings → General → Start 5-hour windows → Choose model**, select a fixed model or **Auto**. Auto prefers the lowest known standard [credit rate](https://help.openai.com/en/articles/12642688) and the older model in a tie. The ranking ships with the app. You can override it for one run.

## Notifications

Open **Settings → Notifications**. Leave Agent Switcher running in the tray and enable automatic refresh under **Settings → Automation**. The refresh interval determines how soon the app detects a quota change.

| Channel | What you can receive |
| --- | --- |
| Windows tray | Scheduled and unexpected five-hour or weekly resets, plus new saved resets for Codex |
| Telegram and Discord | Low, exhausted or restored quota, resets, sign-in issues, account switches, Auto-Failover, API budget changes and scheduled reports |

### Telegram

Here are two example alerts for the same account. The first shows how much quota is left and when it resets. The second arrives when quota is available again, if you enabled recovery alerts.

> ⚠️ **Quota running low**<br>
> Codex · **Personal**
>
> 5h: **21% → 9%**<br>
> Resets: **in 42m**

> ✅ **Quota restored**<br>
> Codex · **Personal**
>
> 5h: **0% → 100%**

#### Connect a bot

1. Create a bot with [@BotFather](https://t.me/BotFather). Paste the **Bot token** into the Telegram tab and click **Test**. You can leave **Chat ID** blank to connect by invitation.
2. Under **Access to this PC**, click **Create code**. Send the displayed `/join` command to your bot in a private chat. Each code works once and expires in 10 minutes.
3. Send `/limits` for the latest readings. Use `/settings` to choose which accounts to follow, which events to receive and how often to get a report.

Create a separate code for each person. Use **Revoke access** to disconnect someone. Only invite people who should see your account and quota information.

### Discord

1. Open **Settings → Notifications → Discord** and choose a delivery mode.
   - **Webhook (recommended)** — in the target channel, open **Edit Channel → Integrations → Webhooks**, create a webhook and paste its URL into **Webhook URL**.
   - **Bot (token + Channel ID)** — enter the bot token and destination channel ID. The bot needs **View Channel**, **Send Messages** and **Embed Links** in that channel.
2. Click **Test** and check the destination channel for a test message.
3. Check that **Enable message delivery** is on. Choose **Messages to send** and, if you want regular summaries, set **Status report interval**.

**Quiet hours** use your PC's local time. You can let critical alerts through, such as a sign-in request or a limit reaching 0%. Keep bot tokens and webhook URLs private.

## Move to another PC

1. On the source PC, open **Settings → Data & Recovery → Export accounts**. Choose all or selected accounts. Leave **Saved sessions and notes** checked. API gateways and keys are optional and off by default.
2. Set a strong, unique file password, choose **Save as…** and check the saved session count. Transfer the encrypted `.agpack` file privately. Anyone with the file and password can use the sessions.
3. On the other PC, open **Settings → Data & Recovery → Import from file**. Enter the password and review the accounts. The default selection adds new accounts and restores missing sessions for matching profiles. Existing sessions stay untouched unless you explicitly select their profiles.
4. Confirm the import, choose **Switch** on the account you want to use and refresh usage. Import leaves the current account active. A missing, expired or rejected session will require sign-in.

## Local data and updates

- `%LOCALAPPDATA%\AgentSwitcher\` contains account settings (`app.db`), activity and usage history (`usage.db`), the session vault, backups and separate Codex data folders. Windows DPAPI protects saved credentials for the current Windows user.
- `%USERPROFILE%\.agentswitcher\state.json` contains names, email addresses, account IDs and quota summaries for editor integration. Keep it private.
- Agent Switcher checks [GitHub Releases](https://github.com/smilekritik/ai_switcher/releases) at startup and every seven days. Select **Check for updates** below **About** in the sidebar or right-click the pinned Windows taskbar icon. When an update is available, the button shows the new version. Select **Update and restart** to install it. Agent Switcher verifies the archive against the release's SHA-256 digest and replaces the executable in place, keeping your shortcut and settings. If automatic installation is unavailable, the dialog links to GitHub.

## Build from source

Use Windows and the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```powershell
git clone https://github.com/smilekritik/ai_switcher.git
cd ai_switcher
dotnet build AgentSwitcher.sln
dotnet test AgentSwitcher.sln --no-build
dotnet run --project src/AgentSwitcher.App
```

To produce the self-contained Windows ZIP in `publish\`, run `.\scripts\package-release.ps1`. The script uses the project version and runs the tests before packaging. See [Contributing](CONTRIBUTING.md) for release tags and checks.

The CLI builds separately. Try `dotnet run --project src/AgentSwitcher.Cli -- --help` for commands. The [VS Code and Cursor extension](https://github.com/smilekritik/ai_switcher/tree/main/extensions/vscode-agentswitcher) uses `as.exe` on your PATH.

## Troubleshooting

- **No account appears.** Check provider tracking, confirm you're signed in under the same Windows user and click **Refresh usage**. For a custom Codex folder, check **Codex Home** in General settings.
- **Limits are missing.** Check the last refresh time and sign in again if prompted. Provider endpoints can change. Open Antigravity IDE to refresh its active account.
- **No update appears.** Check your installed version in **About**. Only a newer, publicly readable stable release triggers a prompt.

Agent Switcher is an independent project. [MIT license](LICENSE) · [Report a security issue](SECURITY.md)
