// Self-test of site/assets/windows.js, the download on the Windows page, with a made-up page and GitHub. Runs in CI (ci.yml, "Site") and locally:
//
//   node scripts/test-windows-download.js
//
// It asks no server.
'use strict';

const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const file = path.join(__dirname, '../site/assets/windows.js');
const script = new vm.Script(fs.readFileSync(file, 'utf8'), { filename: file });
const RELEASES = 'https://github.com/PassTunnel/passtunnel/releases';

function release(version, { files = [`PassTunnel-${version}-Windows-x64.exe`], beta = version.includes('-'), draft = false } = {}) {
  return { tag_name: `v${version}`, prerelease: beta, draft, assets: files.map((name) => ({ name, browser_download_url: 'https://example.com/other.exe' })) };
}
const mac = (version) => release(version, { files: [`PassTunnel-${version}.dmg`, 'appcast.xml'] });

// Clicks the button. `pages` is what GitHub answers: a list, a status, or an error.
async function click(pages, event = {}) {
  const asked = [];
  const went = [];
  const listeners = {};
  let prevented = false;
  const node = () => ({ text: '', links: [], set textContent(t) { this.text = t; this.links = []; }, get textContent() { return this.text; },
    appendChild(child) { this.text += child.text; if (child.href) this.links.push(child.href); } });
  const status = node();
  const button = { addEventListener: (name, listener) => { listeners[name] = listener; } };
  const document = {
    querySelector: (what) => ({ '[data-windows-download]': button, '[data-windows-status]': status })[what],
    createElement: node,
    createTextNode: (text) => ({ text }),
  };
  const window = {
    AbortController, setTimeout, clearTimeout,
    location: { assign: (url) => went.push(url) },
    fetch: async (url, options) => {
      asked.push(url);
      assert.equal(options.credentials, 'omit');
      assert.equal(options.referrerPolicy, 'no-referrer');
      const answer = pages[asked.length - 1];
      if (answer instanceof Error) throw answer;
      return typeof answer === 'number' ? { ok: false, status: answer } : { ok: true, json: async () => answer };
    },
  };
  script.runInNewContext({ window, document, Array, Infinity });
  assert.deepEqual(asked, [], 'it asked GitHub before the click');
  listeners.click({ preventDefault: () => { prevented = true; }, ...event });
  await new Promise((resolve) => setTimeout(resolve, 20));
  return { asked, went, prevented, text: status.text, links: status.links };
}

const page = (n) => `https://api.github.com/repos/PassTunnel/passtunnel/releases?per_page=100&page=${n}`;
const full = Array.from({ length: 100 }, (_, i) => mac(`1.0.${i}`));

async function finds(what, version, pages) {
  const result = await click(pages);
  assert.deepEqual(result.went, [`${RELEASES}/download/v${version}/PassTunnel-${version}-Windows-x64.exe`], what);
  assert.ok(result.text.includes(`PassTunnel ${version}.`), what);
  assert.deepEqual(result.links, [`${RELEASES}/tag/v${version}`], what);
  assert.deepEqual(result.asked, pages.map((_, i) => page(i + 1)), what);
  console.log(`ok: ${what}`);
}
async function findsNothing(what, words, pages) {
  const result = await click(pages);
  assert.deepEqual(result.went, [], what);
  assert.ok(result.text.includes(words), `${what}: ${result.text}`);
  assert.deepEqual(result.links, [RELEASES], what);
  console.log(`ok: ${what}`);
}

(async () => {
  await finds('the only beta, below newer releases for the Mac', '1.9.1-beta.1', [[mac('1.10.0'), release('1.9.1-beta.1'), mac('1.9.0')]]);
  await finds('the highest number, not the first', '1.9.1-beta.10', [[release('1.9.1-beta.9'), release('1.9.1-beta.10'), release('1.9.1-beta.2')]]);
  await finds('a stable version above its betas', '1.9.1', [[release('1.9.1-beta.3'), release('1.9.1'), release('1.9.1-beta.4')]]);
  await finds('a beta of the next version above a stable one', '1.10.0-beta.1', [[release('1.9.1'), release('1.10.0-beta.1')]]);
  await finds('1.10 above 1.9', '1.10.0', [[release('1.9.9'), release('1.10.0')]]);
  await finds('one on the second page', '1.9.1-beta.1', [full, [release('1.9.1-beta.1')]]);
  await finds('a higher one on the second page', '1.9.1', [[release('1.9.1-beta.1'), ...full.slice(1)], [release('1.9.1'), release('1.9.0')]]);
  await finds('a higher one on the first page', '1.9.1', [[release('1.9.1'), ...full.slice(1)], [release('1.9.1-beta.1')]]);
  await finds('a higher one on the fifth page, which is the last', '1.9.1', [[release('1.9.1-beta.1'), ...full.slice(1)], full, full, full, [release('1.9.1'), ...full.slice(1)]]);
  await finds('no draft, no other kind of tag, no pre-release without a beta number, nothing broken', '1.0.0', [[
    release('3.0.0', { draft: true }), release('3.0.0-rc.1'), release('2.0.0', { beta: true }), release('4.0.0', { files: ['PassTunnel-3.0.0-Windows-x64.exe'] }),
    { ...release('5.0.0'), tag_name: 'v5.0.0/../../../x' }, null, {}, { tag_name: 'v6.0.0' }, { tag_name: 7 }, release('1.0.0')]]);
  await findsNothing('no beta yet', 'no version for Windows to download yet', [[mac('1.9.0'), mac('1.8.11')]]);
  await findsNothing('no releases', 'no version for Windows to download yet', [[]]);
  await findsNothing('never more than five pages', 'no version for Windows to download yet', [full, full, full, full, full]);
  await findsNothing('too many requests', 'GitHub did not answer', [403]);
  await findsNothing('no network', 'GitHub did not answer', [new Error('offline')]);
  await findsNothing('an answer that is no list', 'GitHub did not answer', [{ message: 'x' }]);
  const tab = await click([[]], { metaKey: true });
  assert.deepEqual([tab.asked, tab.prevented], [[], false]);
  console.log('ok: a new tab gets the list of releases');
  console.log('all ok');
})().catch((error) => { console.error(`FAIL: ${error.message}`); process.exit(1); });
