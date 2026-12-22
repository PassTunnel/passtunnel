// Every 5 seconds a line, every 30 seconds an artifact with all lines so far and what the test wrote.
import { execFileSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
const root = 'C:\\measure418';
Object.assign(process.env, JSON.parse(fs.readFileSync(path.join(root, 'env.json'), 'utf8')));
const { DefaultArtifactClient } = await import('@actions/artifact');
const client = new DefaultArtifactClient();
const restarted = process.argv[2] === 'restarted';
const label = process.env.LABEL + (restarted ? '-restarted' : '');
const out = path.join(root, restarted ? 'out-restarted' : 'out');
fs.mkdirSync(out, { recursive: true });
const beats = path.join(out, 'beats.log');
const say = text => fs.appendFileSync(beats, `${new Date().toISOString()} ${text}\n`);
let last = Date.now();
say(`start, ${os.cpus()[0].model.trim()}, ${os.cpus().length} processors, up ${Math.round(os.uptime())} s`);
try {
  const answer = await fetch('http://169.254.169.254/metadata/instance/compute/vmSize?api-version=2021-02-01&format=text', { headers: { Metadata: 'true' }, signal: AbortSignal.timeout(5000) });
  say(`size ${await answer.text()}`);
} catch (error) { say(`size unknown: ${error.message}`); }
if (restarted) {
  try {
    const command = "Get-WinEvent -FilterHashtable @{LogName='System'; Id=41,1001,1074,6008} -MaxEvents 6 | ForEach-Object { \"$($_.TimeCreated.ToUniversalTime().ToString('o')) $($_.Id) $($_.Message)\" }; Get-ChildItem C:\\Windows\\Minidump, C:\\Windows\\MEMORY.DMP -ErrorAction SilentlyContinue | ForEach-Object { \"$($_.FullName) $($_.Length)\" }";
    say(execFileSync('powershell.exe', ['-NoProfile', '-Command', command], { encoding: 'utf8', timeout: 60000 }));
  } catch (error) { say(`no events: ${error.message}`); }
}
setInterval(() => {
  const now = Date.now();
  say(`late ${now - last - 5000} ms, free ${Math.round(os.freemem() / 1048576)} MB`);
  last = now;
}, 5000);
const sources = ['C:\\measure418\\test.log', path.join(process.env.RUNNER_TEMP, 'passtunnel-installer-proof\\results\\evidence.log'), path.join(process.env.RUNNER_TEMP, 'passtunnel-openvpn-proof\\evidence.log')];
let count = 0;
async function send() {
  const number = ++count;
  for (const source of sources) try { fs.copyFileSync(source, path.join(out, path.basename(source))); } catch { }
  const files = fs.readdirSync(out).map(name => path.join(out, name));
  try {
    await client.uploadArtifact(`beat-${label}-${String(number).padStart(3, '0')}`, files, out, { retentionDays: 3 });
  } catch (error) { say(`upload ${number} failed: ${error.message.slice(0, 200)}`); }
}
void send();
setInterval(() => void send(), 30000);
