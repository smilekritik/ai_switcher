# Security Policy

## Supported Versions

Agent Switcher receives security updates on the latest release branch.

| Version | Supported          |
| ------- | ------------------ |
| 1.x     | :white_check_mark: |

---

## Security Architecture

Agent Switcher is engineered around strict local security principles:

1. **Local Credential Storage**: All sensitive credentials (session tokens, refresh tokens, gateway API keys, notification secrets) are encrypted with **Windows DPAPI** (`ProtectedData.Protect` in the `CurrentUser` scope). Credentials are never stored in plaintext SQLite databases, logs, or external configuration files.
2. **Encrypted Portability (`.agpack`)**: Exported packages use **AES-256-GCM** authenticated encryption with keys derived via **PBKDF2-HMAC-SHA256** (600,000 iterations). Plaintext package headers contain zero sensitive user identity information.
3. **Zero External Backend**: Agent Switcher does not transmit telemetry, analytics, or session material to any external server operated by the project. Network traffic occurs solely between your local machine and official provider endpoints (OpenAI, Anthropic, Google) or user-configured notification endpoints (Telegram, Discord).
4. **Destructive Overwrite Safeguards**: The application captures and verifies active session credentials before overwriting local provider files and rejects empty/logged-out states to prevent accidental account loss.

---

## Reporting a Vulnerability

If you discover a security vulnerability, credential exposure risk, session corruption flaw, or cryptographic weakness in Agent Switcher:

- **Please do NOT open a public issue.**
- Submit a report privately via **[GitHub Private Vulnerability Reporting](https://github.com/your-username/AgentSwitcher/security/advisories/new)** on the repository.

### What to Include in Your Report
- A description of the vulnerability and its potential impact.
- Clear step-by-step reproduction instructions or a minimal proof-of-concept.
- The version of Agent Switcher and Windows OS environment where the issue was observed.

We appreciate responsible disclosure and will investigate and respond to valid security reports promptly.
