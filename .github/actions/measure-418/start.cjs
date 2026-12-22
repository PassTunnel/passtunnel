// Only an action gets the token for artifacts. It hands it to a process that stays, and to a task that runs after a restart.
const { spawn, execFileSync } = require('child_process');
const fs = require('fs');
const path = require('path');
const root = 'C:\\measure418';
const env = { LABEL: process.env.INPUT_LABEL };
for (const name of ['ACTIONS_RUNTIME_TOKEN', 'ACTIONS_RESULTS_URL', 'GITHUB_SERVER_URL', 'GITHUB_WORKSPACE', 'RUNNER_TEMP']) env[name] = process.env[name];
fs.writeFileSync(path.join(root, 'env.json'), JSON.stringify(env));
fs.copyFileSync(path.join(__dirname, 'beat.mjs'), path.join(root, 'beat.mjs'));
const node = path.join(root, 'node.exe');
fs.copyFileSync(process.execPath, node);
execFileSync('schtasks.exe', ['/create', '/f', '/tn', 'measure418', '/sc', 'onstart', '/ru', 'SYSTEM', '/rl', 'HIGHEST', '/tr', `${node} ${root}\\beat.mjs restarted`]);
spawn(node, [path.join(root, 'beat.mjs')], { cwd: root, detached: true, stdio: 'ignore' }).unref();
