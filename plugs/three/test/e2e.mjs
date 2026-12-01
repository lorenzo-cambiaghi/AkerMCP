// End to end, as a user runs it: the Vite sample (samples/threejs, not a line of AkerMCP in it), `aker-mcp three` with
// a headless browser, and the MCP server over stdio, driven through its tools as an AI client would.
//
//   dotnet build AkerMcp.sln -c Release
//   (cd samples/threejs && npm install)
//   node plugs/three/test/e2e.mjs [--shots <folder>]
//
// Needs Chrome or Edge. Prints one line per check and exits 1 if any failed.
import { spawn, spawnSync } from 'node:child_process';
import { createInterface } from 'node:readline';
import { existsSync, mkdirSync, mkdtempSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const repo = resolve(dirname(fileURLToPath(import.meta.url)), '../../..');
const sample = join(repo, 'samples', 'threejs');
const serverDll = join(repo, 'Server', 'bin', 'Release', 'net8.0', 'AkerMcp.Server.dll');
const shotsArg = process.argv.indexOf('--shots');
const shots = shotsArg > 0 ? resolve(process.argv[shotsArg + 1]) : null;
const port = 5199;
const page = `http://localhost:${port}/`;

const kids = [];
const cleanups = [];
// The bridge killed outright below leaves its temporary browser profile behind: whatever this run adds, it removes.
const profilesBefore = new Set(readdirSync(tmpdir()).filter((n) => n.startsWith('aker-mcp-three-')));
cleanups.push(() => {
  for (const n of readdirSync(tmpdir()).filter((x) => x.startsWith('aker-mcp-three-') && !profilesBefore.has(x)))
    try { rmSync(join(tmpdir(), n), { recursive: true, force: true }); } catch { /* still in use */ }
});
let failures = 0;
let passes = 0;
const check = (label, ok, detail) => {
  if (ok) passes++; else failures++;
  console.log(`  [${ok ? 'PASS' : 'FAIL'}] ${label}${ok || detail === undefined ? '' : `  -- ${String(detail).slice(0, 4000)}`}`);
};
/** A process and everything it started: a browser outlives a plain kill of the one that launched it. */
const killTree = (child) => {
  if (!child || child.exitCode !== null) return;
  try {
    if (process.platform === 'win32') spawnSync('taskkill', ['/PID', String(child.pid), '/T', '/F'], { stdio: 'ignore' });
    else process.kill(-child.pid, 'SIGKILL');
  } catch { try { child.kill('SIGKILL'); } catch { /* gone */ } }
};
const spawnTracked = (cmd, args, options) => {
  const child = spawn(cmd, args, { ...options, detached: process.platform !== 'win32' });
  kids.push(child);
  return child;
};
let finished = false;
const finish = (code) => {
  if (finished) return;
  finished = true;
  for (const k of kids.reverse()) killTree(k);
  rmSync(join(sample, 'public', 'aker'), { recursive: true, force: true });
  spawnSync(process.execPath, ['-e', 'setTimeout(() => {}, 1500)']); // the browsers' files are let go a moment after they exit
  for (const c of cleanups) c();
  console.log(`\n${passes} passed, ${failures} failed`);
  process.exit(code ?? (failures === 0 ? 0 : 1));
};
// However the run ends (a check that throws, a step that never resolves, Ctrl+C), what it started goes with it.
process.on('uncaughtException', (e) => { console.log('ERROR', e && e.stack || e); failures++; finish(1); });
process.on('unhandledRejection', (e) => { console.log('ERROR', e && e.stack || e); failures++; finish(1); });
process.on('SIGINT', () => { failures++; finish(1); });
process.on('exit', () => { if (!finished) for (const k of kids) killTree(k); });
setTimeout(() => { console.log('TIMEOUT'); failures++; finish(1); }, 240_000);
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

/** The browser processes started with a given temporary profile (one aker-mcp three bridge's). */
const browsersWith = (profileFragment) => {
  if (process.platform === 'win32') {
    const r = spawnSync('powershell', ['-NoProfile', '-Command',
      `@(Get-CimInstance Win32_Process -Filter "Name='chrome.exe' OR Name='msedge.exe'" | Where-Object { $_.CommandLine -like '*${profileFragment}*' }).Count`], { encoding: 'utf8' });
    return Number(String(r.stdout).trim()) || 0;
  }
  const r = spawnSync('pgrep', ['-f', profileFragment], { encoding: 'utf8' });
  return String(r.stdout).split('\n').filter((l) => l.trim()).length;
};
const newProfiles = () => readdirSync(tmpdir()).filter((n) => n.startsWith('aker-mcp-three-') && !profilesBefore.has(n));

if (!existsSync(serverDll)) { console.log(`build the server first: ${serverDll}`); process.exit(2); }
if (!existsSync(join(sample, 'node_modules', 'vite'))) { console.log('run npm install in samples/threejs first'); process.exit(2); }

// 1. The app's dev server.
const vite = spawnTracked(process.execPath, [join(sample, 'node_modules', 'vite', 'bin', 'vite.js'), '--port', String(port), '--strictPort'], { cwd: sample, stdio: ['ignore', 'pipe', 'pipe'] });
await new Promise((res, rej) => {
  const t = setTimeout(() => rej(new Error('vite did not start')), 30_000);
  vite.stdout.on('data', (d) => { if (String(d).includes('Local')) { clearTimeout(t); res(); } });
});

// 2. The bridge, which opens the browser on the app.
const bridgeLog = [];
const bridge = spawnTracked('dotnet', [serverDll, 'three', page, '--headless', '--project', sample, '--size', '960x600'], { stdio: ['ignore', 'pipe', 'pipe'] });
createInterface({ input: bridge.stdout }).on('line', (l) => bridgeLog.push(l));
createInterface({ input: bridge.stderr }).on('line', (l) => bridgeLog.push('! ' + l));

// 3. The MCP server, pinned to the page's engine, as an AI client starts it.
const server = spawnTracked('dotnet', [serverDll], { stdio: ['pipe', 'pipe', 'pipe'], env: { ...process.env, AKER_MCP_ENGINE: 'three.js', AKER_MCP_PROFILE: 'full' } });
const waiting = new Map();
createInterface({ input: server.stdout }).on('line', (l) => { try { const m = JSON.parse(l); waiting.get(m.id)?.(m); } catch { /* not ours */ } });
let nextId = 1;
const rpc = (method, params) => new Promise((res) => {
  const id = nextId++;
  waiting.set(id, res);
  server.stdin.write(JSON.stringify({ jsonrpc: '2.0', id, method, params }) + '\n');
});
const call = async (name, args) => {
  const r = await rpc('tools/call', { name, arguments: args });
  const content = r.result?.content ?? [];
  return { error: !!r.result?.isError || !!r.error, text: content.find((c) => c.type === 'text')?.text ?? JSON.stringify(r.error ?? ''), images: content.filter((c) => c.type === 'image') };
};
const json = (t) => { try { return JSON.parse(t); } catch { return null; } };

await rpc('initialize', { protocolVersion: '2025-03-26', capabilities: {}, clientInfo: { name: 'three-e2e', version: '0' } });
server.stdin.write(JSON.stringify({ jsonrpc: '2.0', method: 'notifications/initialized' }) + '\n');

let status = '';
for (let i = 0; i < 60 && !status.includes('"executeLanguage":"javascript"'); i++) {
  await sleep(500);
  status = (await call('engine_status', {})).text;
}
check('the page is an engine: three.js, its revision, execute in JavaScript', /"engine":"three\.js","version":"r\d+"/.test(status) && status.includes('"executeLanguage":"javascript"'), status + '\n' + bridgeLog.join('\n'));
if (!status.includes('"executeLanguage":"javascript"')) finish(1);

const coins = await call('query', { name_pattern: 'Coin' });
check('query: the three coins, told apart as Coin[i]', ['/Coins/Coin[0]', '/Coins/Coin[1]', '/Coins/Coin[2]'].every((p) => coins.text.includes(p)), coins.text);

const player = await call('inspect', { target: '/Player', include_methods: true });
check('inspect: the player\'s transform, its material\'s colour, its methods', player.text.includes('"material.color"') && player.text.includes('#f28c28') && player.text.includes('lookAt'), player.text);

await call('set_property', { object_path: '/Player', property_path: 'material.color', value: '#3366ff' });
const color = await call('get_property', { object_path: '/Player', property_path: 'material.color' });
await call('set_property', { object_path: '/Sun', property_path: 'intensity', value: 1 });
const sun = await call('get_property', { object_path: '/Sun', property_path: 'intensity' });
check('set_property: a material colour and a light, read back', color.text.includes('#3366ff') && json(sun.text)?.value === 1, color.text + ' | ' + sun.text);

const exec = await call('execute', { code: "find('/Coins').children.length + ':' + THREE.REVISION" });
check('execute: JavaScript with the scene and THREE at hand', json(exec.text)?.success === true && /^3:\d+$/.test(json(exec.text)?.returnValue), exec.text);

const shot = await call('take_screenshot', {});
check('take_screenshot: the page through the browser', !shot.error && shot.images.length === 1, shot.text);
if (shots && shot.images[0]) { mkdirSync(shots, { recursive: true }); writeFileSync(join(shots, 'three-before.jpg'), Buffer.from(shot.images[0].data, 'base64')); }

const pt = await call('playtest', {
  steps: [
    { input: { events: [{ type: 'key', key: 'Space', hold_ms: 60 }] } },
    { wait_ms: 120 },
    { assert: [{ expression: "find('Player').position.y", op: '>', value: 0.8, label: 'in the air' }], timeout_ms: 1000 },
    { capture: true },
    { wait_ms: 1200 },
  ],
  criteria: [{ expression: "find('Player').position.y", op: 'approx', value: 0.5, tolerance: 0.01, label: 'landed' }],
  criteria_timeout_ms: 2000,
});
check('playtest: a jump with a real key event, asserted in JavaScript, with a frame', pt.text.includes('PASSED') && pt.images.length >= 1, pt.text);
if (shots && pt.images[0]) writeFileSync(join(shots, 'three-jump.jpg'), Buffer.from(pt.images[0].data, 'base64'));

const frozen = json((await call('get_play_state', {})).text);
const stepped = json((await call('play_step', { frames: 3 })).text);
check('exit_play freezes the frame loop; play_step runs exactly the frames asked', frozen?.isPlaying === false && stepped && stepped.frameCount === frozen.frameCount + 3, JSON.stringify({ frozen, stepped }));
await call('enter_play', {});

const sample1 = await call('sample_state', { probes: { x: "find('Player').position.x", bad: 'nope.x' } });
check('sample_state: probes in JavaScript, one error of its own', sample1.text.includes('"name":"x","value":-5') && sample1.text.includes('ReferenceError'), sample1.text);

const sprite = await call('create_sprite', { name: 'e2e coin', spec: { width: 16, height: 16, shapes: [{ type: 'ellipse', cx: 8, cy: 8, rx: 7, ry: 7, fill: 'gold' }] }, scene_path: '/', position: { x: 0, y: 3, z: 0 } });
check('create_sprite: written into the project\'s public/aker and placed in the scene', existsSync(join(sample, 'public', 'aker', 'e2e_coin.png')) && sprite.text.includes('public/aker/e2e_coin.png'), sprite.text);
const placed = await call('query', { name_pattern: 'e2e coin' });
check('create_sprite: the sprite is in the scene', placed.text.includes('/e2e coin'), placed.text);

await call('execute', { code: "console.error('e2e marker ' + 42)" });
await sleep(300);
const logs = await call('get_console_logs', {});
check('get_console_logs: the page\'s console errors', logs.text.includes('e2e marker 42'), logs.text);

// The plug is the page's only on its own origin: the same server under another name gets no plug and no token.
await call('execute', { code: `setTimeout(() => { location.href = 'http://127.0.0.1:${port}/'; }, 50); return 'going'` });
let after = '';
for (let i = 0; i < 20; i++) {
  await sleep(500);
  after = (await call('engine_status', {})).text;
  if (!after.includes('"engine":"three.js"')) break;
}
// Gone at one poll is not enough: the page on the other origin has loaded by now, and a plug there (127.0.0.1 is a
// local origin the bridge lets in) would have connected within a second.
const goneFirst = !after.includes('"engine":"three.js"');
await sleep(3000);
const stillGone = (await call('engine_status', {})).text;
check('another origin in the same tab: no plug there, and none after that page has loaded', goneFirst && !stillGone.includes('"engine":"three.js"'),
  `${after}\n${stillGone}\n` + bridgeLog.filter((l) => !/Client connected|Client disconnected|MCP server|Waiting for|TensorFlow/.test(l)).join('\n'));

// Closing the browser ends the bridge, which deletes the browser's temporary profile.
const [ownProfile] = newProfiles();
const exited = new Promise((res) => bridge.on('exit', (code) => res(code)));
if (process.platform === 'win32')
  spawnSync('powershell', ['-NoProfile', '-Command',
    `Get-CimInstance Win32_Process -Filter "Name='chrome.exe' OR Name='msedge.exe'" | Where-Object { $_.CommandLine -like '*${ownProfile}*' } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }`]);
else spawnSync('pkill', ['-f', ownProfile]);
const exitCode = await Promise.race([exited, sleep(15_000).then(() => 'still running')]);
await sleep(500);
check('a closed browser ends the bridge, which deletes the profile', exitCode === 0 && !existsSync(join(tmpdir(), ownProfile ?? 'none'))
  && bridgeLog.some((l) => l.includes('the browser was closed')), `exit ${exitCode}, profile ${ownProfile} ${existsSync(join(tmpdir(), ownProfile ?? 'none')) ? 'left' : 'gone'}`);

// Killed outright, a bridge takes its browser with it (Windows: the job it puts itself in): a headless one would
// otherwise run on, unseen, after each run. A second bridge, only for this.
if (process.platform === 'win32') {
  const doomed = spawnTracked('dotnet', [serverDll, 'three', page, '--headless'], { stdio: ['ignore', 'pipe', 'pipe'] });
  let profileOfDoomed = null;
  for (let i = 0; i < 60 && !profileOfDoomed; i++) {
    await sleep(250);
    profileOfDoomed = newProfiles().find((n) => n !== ownProfile && browsersWith(n) > 0) ?? null;
  }
  await sleep(1000);
  const before = profileOfDoomed ? browsersWith(profileOfDoomed) : 0;
  doomed.kill(); // TerminateProcess: no handler of the bridge runs
  let left = before;
  for (let i = 0; i < 20 && left > 0; i++) { await sleep(250); left = browsersWith(profileOfDoomed); }
  check('a bridge killed outright takes its browser with it', before > 0 && left === 0, `${before} browser processes before, ${left} after`);
}

// ---- Mode A: the app attaches the plug itself (samples/threejs/attach.html) to a bridge started by hand. Capture
// and input are the plug's own here: the canvas read at the end of a frame, and DOM key events.
console.log('\n  attach mode');
const token = 'e2e-attach-token-0123456789abcdef';
const remote = spawnTracked('dotnet', [serverDll, 'remote', '--token', token], { stdio: ['ignore', 'pipe', 'pipe'] });
const remoteUrl = await new Promise((res, rej) => {
  const t = setTimeout(() => rej(new Error('aker-mcp remote printed no url')), 20_000);
  createInterface({ input: remote.stdout }).on('line', (l) => { const m = /ws:\/\/\S+/.exec(l); if (m) { clearTimeout(t); res(m[0]); } });
});
const browser = findBrowser();
if (!browser) { check('a Chrome or Edge to open the attach page with', false, 'none found'); finish(1); }
const profile = mkdtempSync(join(tmpdir(), 'aker-three-e2e-'));
const chrome = spawnTracked(browser, ['--headless=new', '--remote-debugging-port=0', `--user-data-dir=${profile}`, '--no-first-run', '--no-default-browser-check',
  '--disable-background-timer-throttling', '--disable-renderer-backgrounding', '--window-size=960,600',
  `${page}attach.html?aker=${encodeURIComponent(remoteUrl)}`], { stdio: 'ignore' });
cleanups.push(() => { for (let i = 0; i < 10; i++) { try { rmSync(profile, { recursive: true, force: true }); return; } catch { /* still locked */ } } });

let attached = '';
for (let i = 0; i < 60 && !/"connected":\{"engine":"three\.js"/.test(attached); i++) {
  await sleep(500);
  attached = (await call('engine_status', {})).text;
}
check('attach(): the app\'s own call connects the page to aker-mcp remote', /"connected":\{"engine":"three\.js"/.test(attached), attached);

const execA = await call('execute', { code: "find('Player').position.x + ':' + THREE.REVISION" });
check('attach(): execute with the THREE the app passed', /^-5:\d+$/.test(json(execA.text)?.returnValue ?? ''), execA.text);

const shotA = await call('take_screenshot', {});
const shotBytes = shotA.images[0] ? Buffer.from(shotA.images[0].data, 'base64') : Buffer.alloc(0);
check('attach(): take_screenshot reads the canvas at the end of a frame', !shotA.error && shotBytes.length > 4000, `${shotBytes.length} bytes ${shotA.text}`);
if (shots && shotBytes.length) writeFileSync(join(shots, 'three-attach.jpg'), shotBytes);

const ptA = await call('playtest', {
  steps: [
    { input: { events: [{ type: 'key', key: 'Space', hold_ms: 60 }] } },
    { wait_ms: 120 },
    { assert: [{ expression: "find('Player').position.y", op: '>', value: 0.8 }], timeout_ms: 1000 },
    { wait_ms: 1200 },
  ],
  criteria: [{ expression: "find('Player').position.y", op: 'approx', value: 0.5, tolerance: 0.01 }],
  criteria_timeout_ms: 2000,
});
check('attach(): playtest with the plug\'s own key events', ptA.text.includes('PASSED'), ptA.text);

const frozenShot = await call('take_screenshot', {});
const frozenBytes = frozenShot.images[0] ? Buffer.from(frozenShot.images[0].data, 'base64') : Buffer.alloc(0);
const stateA = json((await call('get_play_state', {})).text);
check('attach(): a frozen game is drawn once for its screenshot', stateA?.isPlaying === false && frozenBytes.length > 4000, `${frozenBytes.length} bytes ${JSON.stringify(stateA)}`);
if (shots && frozenBytes.length) writeFileSync(join(shots, 'three-attach-frozen.jpg'), frozenBytes);

finish();

function findBrowser() {
  const candidates = process.platform === 'win32'
    ? [process.env.ProgramFiles, process.env['ProgramFiles(x86)'], process.env.LOCALAPPDATA].filter(Boolean).flatMap((r) => [
        join(r, 'Google', 'Chrome', 'Application', 'chrome.exe'), join(r, 'Microsoft', 'Edge', 'Application', 'msedge.exe')])
    : process.platform === 'darwin'
      ? ['/Applications/Google Chrome.app/Contents/MacOS/Google Chrome', '/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge']
      : (process.env.PATH || '').split(':').flatMap((d) => ['google-chrome', 'google-chrome-stable', 'chromium', 'microsoft-edge'].map((n) => join(d, n)));
  return candidates.find((c) => existsSync(c)) || null;
}
