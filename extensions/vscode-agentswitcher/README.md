# Agent Switcher — VS Code & Cursor Extension

Status bar monitor and account switcher for **OpenAI Codex**, **Anthropic Claude**, and **Google Antigravity**.

## Features
- **Status Bar Display**: Shows current active profile and quota percentage in the bottom right corner.
- **Quick Switch**: Click on the status bar item or run `Ctrl+Shift+P` -> `AgentSwitcher: Switch Active Account` to switch active profiles.
- **Automatic Sync**: Updates when the Agent Switcher desktop app or CLI switches an account.

## Installation into VS Code or Cursor

### Quick Install:
Copy this extension folder to your VS Code / Cursor extensions directory:
- **VS Code**: `%USERPROFILE%\.vscode\extensions\vscode-agentswitcher`
- **Cursor**: `%USERPROFILE%\.cursor\extensions\vscode-agentswitcher`

```powershell
# In PowerShell:
Copy-Item -Recurse -Force "c:\2026\ai\extensions\vscode-agentswitcher" "$HOME\.vscode\extensions\"
```

Restart VS Code or run `Developer: Reload Window`.
