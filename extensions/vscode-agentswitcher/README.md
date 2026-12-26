# Agent Switcher for VS Code / Cursor

Shows the active Codex / Claude / Antigravity IDE account and its remaining quota in the status bar, and lets you switch accounts from the command palette (`AgentSwitcher: Switch Active Account`).

It reads `~/.agentswitcher/state.json`, which the Agent Switcher app keeps up to date, and switches accounts through `as.exe` (the Agent Switcher CLI), which needs to be on your PATH.

## Install

Copy this folder into your extensions directory and reload the window:

```powershell
Copy-Item -Recurse -Force .\extensions\vscode-agentswitcher "$HOME\.vscode\extensions\"   # VS Code
Copy-Item -Recurse -Force .\extensions\vscode-agentswitcher "$HOME\.cursor\extensions\"   # Cursor
```
