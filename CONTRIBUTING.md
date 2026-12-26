# Contributing

Bug reports and pull requests are welcome.

## Setup

Windows 10/11 and the .NET 8 SDK.

```powershell
git clone https://github.com/smilekritik/ai_switcher.git
cd ai_switcher
dotnet test
```

## A few rules

- Keep PRs focused on one thing.
- Tests must not touch real `~/.codex`, `~/.claude` or `%LOCALAPPDATA%` files — use a temp `AppPaths`, like the existing tests do.
- Never commit real tokens, cookies or e-mails, including in test fixtures.
- Anything that writes provider session files must save the current session first and be able to roll back. If you change switching, add a test for the "don't lose the account" case.
- UI text is in two languages: add it with `L10n.T("по-русски", "in English")` or to `L10n.cs`.

## Bug reports

Please include the Windows version, which tool is affected (Codex / Claude / Antigravity IDE) and its version, what you did and what happened. Crash logs are in `%LOCALAPPDATA%\AgentSwitcher\*.log` — check them for e-mails before attaching.

## Publishing a Windows release

1. Build on Windows with `.\scripts\package-release.ps1 -Version 1.2.3`. Use the version you intend to publish.
2. Extract `publish\AgentSwitcher-v1.2.3-win-x64.zip` and check the version in **About**.
3. Create a stable [GitHub Release](https://github.com/smilekritik/ai_switcher/releases) tagged `v1.2.3`, attach the ZIP and mark the release as latest. Publish the SHA-256 printed by the script with the download.

The desktop app checks the latest release without GitHub credentials. A draft, a prerelease or a tag alone won't trigger the update prompt. Fork maintainers can select their own public repository with `-UpdateRepository owner/repo` when packaging.
