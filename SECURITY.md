# Security

Agent Switcher uses Windows DPAPI for credentials in the local vault. Account names, addresses, settings and usage history are stored separately. Editor integration writes a readable summary to `%USERPROFILE%\.agentswitcher\state.json`.

The desktop app contacts providers and GitHub Releases. Configured gateways, Telegram and Discord receive requests for the features you enable.

The current `.agpack` format uses AES-256-GCM and derives the key from the password with PBKDF2-SHA256 (600,000 iterations by default). Full exports can include sessions and API keys. Keep archives, database files, local state and crash logs out of public issues.

## Reporting a vulnerability

Please don't open a public issue. Use [private vulnerability reporting](https://github.com/smilekritik/ai_switcher/security/advisories/new) instead, with steps to reproduce and the app version.

Only the latest release gets fixes.
