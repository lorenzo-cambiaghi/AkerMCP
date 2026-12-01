// End to end: `aker-mcp remote`, the C++ example engine (examples/minimal) with akermcp_plug.hpp, and the MCP server
// over stdio, driven through its tools as an AI client would.
//
//   dotnet build AkerMcp.sln -c Release
//   cmake -S plugs/cpp -B plugs/cpp/build && cmake --build plugs/cpp/build --config Release
//   node plugs/cpp/test/e2e.mjs --exe plugs/cpp/build/Release/minimal.exe [--shots <folder>]
import { spawn } from 'node:child_process';
import { createInterface } from 'node:readline';
import { existsSync, mkdirSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:net';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const repo = resolve(dirname(fileURLToPath(import.meta.url)), '../../..');
const serverDll = join(repo, 'Server', 'bin', 'Release', 'net8.0', 'AkerMcp.Server.dll');
const arg = (name) => { const i = process.argv.indexOf(name); return i > 0 ? process.argv[i + 1] : null; };
const exe = resolve(arg('--exe') || join(repo, 'plugs', 'cpp', 'build', 'Release', process.platform === 'win32' ? 'minimal.exe' : 'minimal'));
const shots = arg('--shots') ? resolve(arg('--shots')) : null;

const kids = [];
let failures = 0, passes = 0;
const check = (label, ok, detail) => {
  if (ok) passes++; else failures++;
  console.log(`  [${ok ? 'PASS' : 'FAIL'}] ${label}${ok || detail === undefined ? '' : `  -- ${String(detail).slice(0, 2000)}`}`);
};
const finish = () => {
  for (const k of kids.reverse()) { try { k.kill(); } catch { /* gone */ } }
  console.log(`\n${passes} passed, ${failures} failed`);
  process.exit(failures === 0 ? 0 : 1);
};
setTimeout(() => { console.log('TIMEOUT'); failures++; finish(); }, 120_000);
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const json = (t) => { try { return JSON.parse(t); } catch { return null; } };

for (const [what, path] of [['the server', serverDll], ['the C++ example', exe]])
  if (!existsSync(path)) { console.log(`build ${what} first: ${path}`); process.exit(2); }

const port = await new Promise((res) => { const s = createServer(); s.listen(0, '127.0.0.1', () => { const p = s.address().port; s.close(() => res(p)); }); });
const token = 'cpp-e2e-token-0123456789abcdef';
const startBridge = async () => {
  const b = spawn('dotnet', [serverDll, 'remote', '--port', String(port), '--token', token], { stdio: ['ignore', 'pipe', 'pipe'] });
  kids.push(b);
  await new Promise((res, rej) => {
    const t = setTimeout(() => rej(new Error('the bridge did not start')), 20_000);
    createInterface({ input: b.stdout }).on('line', (l) => { if (l.includes('ws://')) { clearTimeout(t); res(); } });
  });
  return b;
};
let bridge = await startBridge();

const engineOut = [];
const engine = spawn(exe, [`ws://127.0.0.1:${port}/?token=${token}`], { stdio: ['ignore', 'pipe', 'pipe'] });
kids.push(engine);
createInterface({ input: engine.stdout }).on('line', (l) => engineOut.push(l));

const server = spawn('dotnet', [serverDll], { stdio: ['pipe', 'pipe', 'pipe'], env: { ...process.env, AKER_MCP_ENGINE: 'MiniEngine', AKER_MCP_PROFILE: 'full' } });
kids.push(server);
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
  return { error: !!r.result?.isError, text: content.find((c) => c.type === 'text')?.text ?? JSON.stringify(r.error ?? ''), images: content.filter((c) => c.type === 'image') };
};
await rpc('initialize', { protocolVersion: '2025-03-26', capabilities: {}, clientInfo: { name: 'cpp-e2e', version: '0' } });
server.stdin.write(JSON.stringify({ jsonrpc: '2.0', method: 'notifications/initialized' }) + '\n');

const connectedTo = async (seconds) => {
  let s = '';
  for (let i = 0; i < seconds * 2 && !/"connected":\{"engine":"MiniEngine"/.test(s); i++) { await sleep(500); s = (await call('engine_status', {})).text; }
  return s;
};
const status = await connectedTo(30);
check('the C++ engine is an engine: its name, and probes in "path"', /"connected":\{"engine":"MiniEngine","version":"0.1"/.test(status) && status.includes('"executeLanguage":"path"'), status + '\n' + engineOut.join('\n'));
if (!status.includes('MiniEngine')) finish();

const coins = await call('query', { name_pattern: 'Co*' });
check('query: the coins told apart as Coin[i], found by the default tree walk', ['/Coins/Coin[0]', '/Coins/Coin[1]', '/Coins/Coin[2]'].every((p) => coins.text.includes(p)), coins.text);

const player = await call('inspect', { target: '/Player', include_methods: true });
check('inspect: the declared properties and the jump method', player.text.includes('"position"') && player.text.includes('"speed"') && player.text.includes('"jump"'), player.text);

await call('exit_play', {});
// position.x is not a name the engine knows: the plug reads "position", changes x, writes "position" back.
const setX = await call('set_property', { object_path: '/Player', property_path: 'position.x', value: -2 });
const getX = await call('get_property', { object_path: '/Player', property_path: 'position.x' });
check('a member of a property: read and written through the whole value by the plug', !setX.error && json(getX.text)?.value === -2, setX.text + ' | ' + getX.text);
// position.y is one the engine knows, with a rule: its refusal is the answer, not something to go round.
const setY = await call('set_property', { object_path: '/Player', property_path: 'position.y', value: 3 });
const under = await call('set_property', { object_path: '/Player', property_path: 'position.y', value: -5 });
const getY = await call('get_property', { object_path: '/Player', property_path: 'position.y' });
check('a member the engine refuses is refused, not written through the whole value', !setY.error && under.error && under.text.includes('inside the ground') && json(getY.text)?.value === 3,
  [setY.text, under.text, getY.text].join(' | '));
await call('set_property', { object_path: '/Player', property_path: 'color', value: '#3366ff' });
const bad = await call('set_property', { object_path: '/Player', property_path: 'color', value: 'blue' });
check('set_property: the engine\'s own refusal reaches the AI', bad.error && bad.text.includes('#rrggbb'), bad.text);

const shot = await call('take_screenshot', {});
check('take_screenshot: the engine\'s framebuffer as the plug\'s PNG', !shot.error && shot.images.length === 1, shot.text);
if (shots && shot.images[0]) { mkdirSync(shots, { recursive: true }); writeFileSync(join(shots, 'cpp.jpg'), Buffer.from(shot.images[0].data, 'base64')); }

const sample = await call('sample_state', { probes: { y: '/Player:position.y', x: '/Player:position.x', bad: '/Nope:position', odd: 'player.y' } });
const samples = json(sample.text)?.samples ?? [];
const byName = Object.fromEntries(samples.map((s) => [s.name, s]));
check('sample_state: path probes, each with its own error', byName.y?.value === 3 && byName.x?.value === -2 &&/No object/.test(byName.bad?.error) && /scene path and a property path/.test(byName.odd?.error), sample.text);

const exec = await call('execute', { code: '1 + 1' });
check('execute on an engine that runs no code: a failure that says what to use instead', json(exec.text)?.success === false && exec.text.includes('runs no code'), exec.text);

await call('set_property', { object_path: '/Player', property_path: 'position', value: { x: -6, y: 0.5 } });
const pt = await call('playtest', {
  steps: [
    { input: { events: [{ type: 'key', key: 'Space', hold_ms: 50 }] } },
    { wait_ms: 120 },
    { assert: [{ expression: '/Player:position.y', op: '>', value: 0.8 }], timeout_ms: 1000 },
    { capture: true },
    { wait_ms: 1200 },
  ],
  criteria: [{ expression: '/Player:position.y', op: 'approx', value: 0.5, tolerance: 0.01 }],
  criteria_timeout_ms: 2000,
});
check('playtest: a jump through the engine\'s input, asserted with path probes, with a frame', pt.text.includes('PASSED') && pt.images.length >= 1, pt.text);

const frozen = json((await call('get_play_state', {})).text);
const stepped = json((await call('play_step', { frames: 5 })).text);
check('exit_play freezes; play_step runs exactly the frames asked', frozen?.isPlaying === false && stepped?.frameCount === frozen.frameCount + 5, JSON.stringify({ frozen, stepped }));

const created = await call('create', { type: 'Box', name: 'Crate', parent_path: '/Coins' });
const found = await call('query', { name_pattern: 'Crate' });
const deleted = await call('delete', { object_path: '/Coins/Crate' });
const gone = await call('query', { name_pattern: 'Crate' });
check('create and delete', !created.error && found.text.includes('/Coins/Crate') && !deleted.error && !gone.text.includes('/Coins/Crate'), [created.text, found.text, deleted.text, gone.text].join(' | '));

await call('set_property', { object_path: '/Player', property_path: 'position', value: { x: -1, y: 1.6 } });
await call('play_step', { frames: 1 });
await sleep(300);
const logs = await call('get_console_logs', {});
check('the engine\'s log lines reach get_console_logs', logs.text.includes('coin picked, score 1'), logs.text);

// The bridge goes away and comes back on the same port: the plug finds it again by itself.
bridge.kill();
await sleep(1500);
bridge = await startBridge();
const back = await connectedTo(20);
const afterBack = await call('get_property', { object_path: '/Player', property_path: 'position.x' });
check('a bridge that restarts is found again by the plug', /"connected":\{"engine":"MiniEngine"/.test(back) && json(afterBack.text)?.value === -1, back + ' | ' + afterBack.text + '\n' + engineOut.join('\n'));

finish();
