# Contributing to Agent Switcher

Thank you for your interest in contributing to **Agent Switcher**!

This project is built using C# / .NET 8 on Windows (WPF + WinForms Tray interop + Windows DPAPI).

---

## Development Workflow

### Prerequisites
- Windows 10 (Build 19041+) or Windows 11 (x64)
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- Git

### Getting Started

`powershell
# 1. Clone the repository
git clone https://github.com/your-username/AgentSwitcher.git
cd AgentSwitcher

# 2. Restore solution dependencies
dotnet restore AgentSwitcher.sln

# 3. Run the automated test suite
dotnet test tests/AgentSwitcher.Tests/AgentSwitcher.Tests.csproj -c Release
`

---

## Contribution Guidelines

1. **Focused Changes**:
   - Keep Pull Requests small, cohesive, and focused on a single issue or feature.
   - Avoid massive indiscriminate formatting or stylistic changes.

2. **Security & Session Safety First**:
   - **Never** commit plaintext API keys, tokens, session cookies, or personal email addresses to the repository or test fixtures.
   - All session credentials in tests must use synthetic mock tokens.
   - Never weaken DPAPI protection, AES-256-GCM authenticated encryption, or live session reconciliation safety checks.

3. **Hermetic & Fast Testing**:
   - All new features and bug fixes must include unit or integration tests in `AgentSwitcher.Tests`.
   - Tests must be hermetic and avoid touching real user configuration files (use isolated temporary directory fixtures via `AppPaths`).

4. **Bilingual Strings**:
   - Agent Switcher is localized in English and Russian.
   - When adding new user-facing strings, add entries to `src/AgentSwitcher.App/L10n.cs` or use `L10n.T("Текст на русском", "English text")`.

---

## Reporting Issues & Feature Requests

- **Bug Reports**: Please include your Windows version, provider tool version (Codex, Claude, or Antigravity), steps to reproduce, and expected vs. actual behavior.
- **Feature Proposals**: Open an Issue to discuss proposed architectural changes or new provider integrations before implementing them.

---

## Code of Conduct

Please treat fellow contributors with respect, courtesy, and constructive communication.
