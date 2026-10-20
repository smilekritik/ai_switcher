# Security

Agent Switcher keeps account sessions and API keys on your machine, encrypted with Windows DPAPI (current user). `.agpack` exports use AES-256-GCM with a key derived from your password (PBKDF2-SHA256, 600k iterations). The app only talks to the providers' own endpoints and to Telegram/Discord if you set them up.

## Reporting a vulnerability

Please don't open a public issue. Use [private vulnerability reporting](https://github.com/smilekritik/ai_switcher/security/advisories/new) instead, with steps to reproduce and the app version.

Only the latest release gets fixes.
