const vscode = require('vscode');
const fs = require('fs');
const path = require('path');
const os = require('os');
const { execFile } = require('child_process');

let statusBarItem;
let stateWatcher;

const statePath = path.join(os.homedir(), '.agentswitcher', 'state.json');

function quota(value) {
    return Number.isFinite(value) ? `${Math.round(value)}%` : 'unknown';
}

function activate(context) {
    statusBarItem = vscode.window.createStatusBarItem(vscode.StatusBarAlignment.Right, 100);
    statusBarItem.command = 'agentswitcher.switch';
    context.subscriptions.push(statusBarItem);

    updateStatusBar();

    // The app replaces state.json atomically. Watch the directory across replacements.
    try {
        const dir = path.dirname(statePath);
        if (!fs.existsSync(dir)) fs.mkdirSync(dir, { recursive: true });
        stateWatcher = fs.watch(dir, (_, name) => {
            if (!name || name === 'state.json') updateStatusBar();
        });
    } catch (e) {
        console.error('AgentSwitcher watcher error:', e);
    }

    context.subscriptions.push(
        vscode.commands.registerCommand('agentswitcher.switch', async () => {
            await showSwitchQuickPick();
        }),
        vscode.commands.registerCommand('agentswitcher.status', async () => {
            const state = readState();
            if (!state) {
                vscode.window.showInformationMessage('AgentSwitcher: No active state found. Make sure AgentSwitcher is running.');
                return;
            }
            const items = Object.entries(state.Active || {}).map(([prov, p]) =>
                `${prov.toUpperCase()}: ${p.Name} (${quota(p.PercentLeft)} quota${p.Plan ? ` · ${p.Plan}` : ''})`
            );
            vscode.window.showInformationMessage(`AgentSwitcher Active Quotas:\n${items.join(' | ')}`);
        }),
        vscode.commands.registerCommand('agentswitcher.refresh', () => {
            execFile('as.exe', ['refresh'], { windowsHide: true }, (err, stdout, stderr) => {
                if (err) vscode.window.showErrorMessage(`AgentSwitcher refresh failed: ${stderr || err.message}`);
                else vscode.window.showInformationMessage('AgentSwitcher: Quotas refreshed.');
            });
        })
    );
}

function readState() {
    try {
        if (!fs.existsSync(statePath)) return null;
        const text = fs.readFileSync(statePath, 'utf8');
        return JSON.parse(text);
    } catch {
        return null;
    }
}

function updateStatusBar() {
    const state = readState();
    if (!state || !state.Active || Object.keys(state.Active).length === 0) {
        statusBarItem.text = `$(gear) AgentSwitcher`;
        statusBarItem.tooltip = 'Click to select an account';
        statusBarItem.show();
        return;
    }

    const parts = [];
    for (const [key, provider] of [['codex', 'Codex'], ['claude', 'Claude'], ['antigravity', 'Antigravity']]) {
        const account = state.Active[key];
        if (account) parts.push(`${provider} · ${account.Name} (${quota(account.PercentLeft)})`);
    }

    statusBarItem.text = parts.join('  ');
    statusBarItem.tooltip = 'AgentSwitcher: Click to switch active account';
    statusBarItem.show();
}

async function showSwitchQuickPick() {
    const state = readState();
    const profiles = state?.Profiles || [];

    if (profiles.length === 0) {
        vscode.window.showInformationMessage('AgentSwitcher: No profiles found. Open AgentSwitcher app to add profiles.');
        return;
    }

    const items = profiles.map(p => {
        const activeMarker = p.IsActive ? '$(check) [ACTIVE] ' : '';
        const quotaText = Number.isFinite(p.PercentLeft) ? `${quota(p.PercentLeft)} left` : 'Quota unknown';
        return {
            label: `${activeMarker}${p.Name} (${p.Provider})`,
            description: `${quotaText} · Plan: ${p.Plan || 'Standard'}`,
            detail: `ID: ${p.Id} · Status: ${p.Status}`,
            profile: p
        };
    });

    const selected = await vscode.window.showQuickPick(items, {
        placeHolder: 'Select profile to activate in AgentSwitcher...'
    });

    if (selected) {
        vscode.window.withProgress({
            location: vscode.ProgressLocation.Notification,
            title: `Switching to ${selected.profile.Name} (${selected.profile.Provider})...`,
            cancellable: false
        }, async () => {
            return new Promise((resolve) => {
                execFile('as.exe', ['switch', selected.profile.Id], { windowsHide: true }, (err, stdout, stderr) => {
                    if (err) {
                        vscode.window.showErrorMessage(`Switch failed: ${stderr || err.message}`);
                    } else {
                        vscode.window.showInformationMessage(`Switched to ${selected.profile.Name}!`);
                        updateStatusBar();
                    }
                    resolve();
                });
            });
        });
    }
}

function deactivate() {
    if (stateWatcher) stateWatcher.close();
}

module.exports = {
    activate,
    deactivate
};
