const vscode = require('vscode');
const fs = require('fs');
const path = require('path');
const os = require('os');
const { exec } = require('child_process');

let statusBarItem;
let stateWatcher;

const statePath = path.join(os.homedir(), '.agentswitcher', 'state.json');

function activate(context) {
    statusBarItem = vscode.window.createStatusBarItem(vscode.StatusBarAlignment.Right, 100);
    statusBarItem.command = 'agentswitcher.switch';
    context.subscriptions.push(statusBarItem);

    updateStatusBar();

    // Watch for state file changes
    try {
        const dir = path.dirname(statePath);
        if (!fs.existsSync(dir)) fs.mkdirSync(dir, { recursive: true });
        
        if (fs.existsSync(statePath)) {
            stateWatcher = fs.watch(statePath, () => updateStatusBar());
        } else {
            const interval = setInterval(() => {
                if (fs.existsSync(statePath)) {
                    stateWatcher = fs.watch(statePath, () => updateStatusBar());
                    clearInterval(interval);
                    updateStatusBar();
                }
            }, 3000);
            context.subscriptions.push({ dispose: () => clearInterval(interval) });
        }
    } catch (e) {
        console.error('AgentSwitcher watcher error:', e);
    }

    // Register commands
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
                `${prov.toUpperCase()}: ${p.Name} (${p.PercentLeft}% quota${p.Plan ? ` · ${p.Plan}` : ''})`
            );
            vscode.window.showInformationMessage(`AgentSwitcher Active Quotas:\n${items.join(' | ')}`);
        }),
        vscode.commands.registerCommand('agentswitcher.refresh', () => {
            exec('as refresh', (err, stdout, stderr) => {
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
        statusBarItem.tooltip = 'Click to switch accounts or start AgentSwitcher';
        statusBarItem.show();
        return;
    }

    const parts = [];
    if (state.Active.codex) {
        const c = state.Active.codex;
        parts.push(`⚙ ${c.Name} (${Math.round(c.PercentLeft)}%)`);
    }
    if (state.Active.claude) {
        const cl = state.Active.claude;
        parts.push(`✳ ${cl.Name} (${Math.round(cl.PercentLeft)}%)`);
    }
    if (state.Active.antigravity) {
        const ag = state.Active.antigravity;
        parts.push(`✦ ${ag.Name} (${Math.round(ag.PercentLeft)}%)`);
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
        const quotaText = `${Math.round(p.PercentLeft)}% left`;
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
                exec(`as switch "${selected.profile.Id}"`, (err, stdout, stderr) => {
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
