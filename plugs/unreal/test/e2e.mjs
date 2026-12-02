// End to end: `aker-mcp remote`, Unreal Editor with the plug in a probe project's Content/Python, and the MCP server over
// stdio, driven through its tools as an AI client would.
//
//   dotnet build AkerMcp.sln -c Release
//   node tools/sync-python-core.mjs
//   node plugs/unreal/test/e2e.mjs --editor <UnrealEditor.exe> [--shots <folder>] [--startup-minutes <n>]
//
// The editor opens a window for the length of the run. The probe project is made in a temporary folder: a .uproject with
// the Python plugin, the basic template level as its map, and Content/Python holding akermcp_unreal and init_unreal.py,
// which connects to the bridge from AKER_MCP_REMOTE_URL. The first start of an engine compiles its shaders: minutes.
import { spawn, spawnSync } from 'node:child_process';
import { createInterface } from 'node:readline';
import { cpSync, existsSync, mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:net';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const repo = resolve(here, '../../..');
const serverDll = join(repo, 'Server', 'bin', 'Release', 'net8.0', 'AkerMcp.Server.dll');
const arg = (name) => { const i = process.argv.indexOf(name); return i > 0 ? process.argv[i + 1] : null; };
const editorExe = arg('--editor') || process.env.UNREAL_EDITOR;
const shots = arg('--shots') ? resolve(arg('--shots')) : null;
const startupMinutes = Number(arg('--startup-minutes') || 60);
if (!editorExe || !existsSync(editorExe)) { console.log('usage: node plugs/unreal/test/e2e.mjs --editor <UnrealEditor.exe>'); process.exit(2); }
if (!existsSync(serverDll)) { console.log(`build the server first: ${serverDll}`); process.exit(2); }
const sync = spawnSync(process.execPath, [join(repo, 'tools', 'sync-python-core.mjs'), '--check'], { encoding: 'utf8' });
if (sync.status !== 0) { console.log(sync.stdout); process.exit(2); }

const kids = [];
let failures = 0, passes = 0;
let root = null;
const check = (label, ok, detail) => {
  if (ok) passes++; else failures++;
  console.log(`  [${ok ? 'PASS' : 'FAIL'}] ${label}${ok || detail === undefined ? '' : `  -- ${String(detail).slice(0, 1500)}`}`);
};
const alive = (pid) => { try { process.kill(pid, 0); return true; } catch { return false; } };
const finish = () => {
  for (const k of kids.reverse()) if (k.pid) spawnSync('taskkill', ['/PID', String(k.pid), '/T', '/F'], { stdio: 'ignore' });
  const until = Date.now() + 20_000;
  while (kids.some((k) => k.pid && alive(k.pid)) && Date.now() < until) spawnSync(process.execPath, ['-e', 'setTimeout(() => {}, 250)']);
  if (root) {
    try { rmSync(root, { recursive: true, force: true, maxRetries: 10, retryDelay: 500 }); }
    catch (e) { console.log(`could not remove ${root}: ${e.message}`); }
  }
  console.log(`\n${passes} passed, ${failures} failed`);
  process.exit(failures === 0 ? 0 : 1);
};
setTimeout(() => { console.log('TIMEOUT'); failures++; finish(); }, (startupMinutes + 15) * 60_000);
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const json = (t) => { try { return JSON.parse(t); } catch { return null; } };
const stateIn = (t) => json(t.slice(t.indexOf('{')));

// ---- the probe project ------------------------------------------------------------------------------------------
root = mkdtempSync(join(tmpdir(), 'aker-unreal-'));
const project = join(root, 'AkerProbe');
mkdirSync(join(project, 'Config'), { recursive: true });
mkdirSync(join(project, 'Content', 'Python'), { recursive: true });
writeFileSync(join(project, 'AkerProbe.uproject'), JSON.stringify({
  FileVersion: 3, EngineAssociation: '', Category: '', Description: 'AkerMCP probe',
  Plugins: [{ Name: 'PythonScriptPlugin', Enabled: true }],
}, null, 2));
const template = '/Engine/Maps/Templates/Template_Default.Template_Default';
writeFileSync(join(project, 'Config', 'DefaultEngine.ini'),
  `[/Script/EngineSettings.GameMapsSettings]\nEditorStartupMap=${template}\nGameDefaultMap=${template}\n`);
cpSync(join(repo, 'plugs', 'unreal', 'akermcp_unreal'), join(project, 'Content', 'Python', 'akermcp_unreal'), { recursive: true });
cpSync(join(repo, 'plugs', 'unreal', 'init_unreal.py'), join(project, 'Content', 'Python', 'init_unreal.py'));

// ---- bridge, editor, server ---------------------------------------------------------------------------------------
const port = await new Promise((res) => { const s = createServer(); s.listen(0, '127.0.0.1', () => { const p = s.address().port; s.close(() => res(p)); }); });
const token = 'unreal-e2e-token-0123456789abcdef';
const bridge = spawn('dotnet', [serverDll, 'remote', '--port', String(port), '--token', token], { stdio: ['ignore', 'pipe', 'pipe'] });
kids.push(bridge);
await new Promise((res, rej) => {
  const t = setTimeout(() => rej(new Error('the bridge did not start')), 20_000);
  createInterface({ input: bridge.stdout }).on('line', (l) => { if (l.includes('ws://')) { clearTimeout(t); res(); } });
});

const editorLog = [];
const editor = spawn(editorExe, [join(project, 'AkerProbe.uproject'), '-nosplash', '-unattended', '-NoSound', '-stdout', '-FullStdOutLogOutput'],
  { stdio: ['ignore', 'pipe', 'pipe'], env: { ...process.env, AKER_MCP_REMOTE_URL: `ws://127.0.0.1:${port}/?token=${token}` } });
kids.push(editor);
createInterface({ input: editor.stdout }).on('line', (l) => { editorLog.push(l); if (editorLog.length > 400) editorLog.shift(); });

const server = spawn('dotnet', [serverDll], { stdio: ['pipe', 'pipe', 'pipe'], env: { ...process.env, AKER_MCP_ENGINE: 'Unreal', AKER_MCP_PROFILE: 'full' } });
kids.push(server);
const waiting = new Map();
createInterface({ input: server.stdout }).on('line', (l) => { const m = json(l); if (m) waiting.get(m.id)?.(m); });
const serverLog = [];
createInterface({ input: server.stderr }).on('line', (l) => serverLog.push(l));
let nextId = 1;
const rpc = (method, params) => new Promise((res) => {
  const id = nextId++;
  waiting.set(id, res);
  server.stdin.write(JSON.stringify({ jsonrpc: '2.0', id, method, params }) + '\n');
});
const call = async (name, args = {}) => {
  const r = await rpc('tools/call', { name, arguments: args });
  const content = r.result?.content ?? [];
  return { error: !!r.result?.isError, text: content.find((c) => c.type === 'text')?.text ?? JSON.stringify(r.error ?? ''), images: content.filter((c) => c.type === 'image') };
};
await rpc('initialize', { protocolVersion: '2025-03-26', capabilities: {}, clientInfo: { name: 'unreal-e2e', version: '0' } });
server.stdin.write(JSON.stringify({ jsonrpc: '2.0', method: 'notifications/initialized' }) + '\n');

let status = '';
const started = Date.now();
while (Date.now() - started < startupMinutes * 60_000 && !/"connected":\{"engine":"Unreal"/.test(status)) {
  await sleep(2000);
  if (!alive(editor.pid)) break;
  status = (await call('engine_status')).text;
}
console.log(`  (the editor connected after ${Math.round((Date.now() - started) / 1000)} s)`);
check('Unreal Editor is an engine, with probes in Python', /"connected":\{"engine":"Unreal"/.test(status) && status.includes('"executeLanguage":"python"'),
  status + '\n' + editorLog.filter((l) => /AkerMCP|Python|Error/i.test(l)).slice(-25).join('\n'));
if (!/"connected":\{"engine":"Unreal"/.test(status)) finish();

// ---- the level ------------------------------------------------------------------------------------------------------
const created = await call('create', { type: 'Cube', name: 'Probe' });
const found = await call('query', { name_pattern: 'Pro*' });
const byType = await call('query', { type: 'StaticMeshActor' });
check('create a Cube labelled Probe; query finds it by label and by class', !created.error && found.text.includes('/Probe') && byType.text.includes('/Probe'),
  [created.text, found.text, byType.text.slice(0, 300)].join(' | '));

const inspected = await call('inspect', { target: '/Probe', include_methods: true });
check('inspect: the transform, the mesh component\'s properties and the plug\'s methods',
  ['"location"', '"rotation"', 'StaticMeshComponent0.static_mesh', '"set_material"'].every((s) => inspected.text.includes(s)), inspected.text.slice(0, 2000));

await call('set_property', { object_path: '/Probe', property_path: 'location', value: { x: 100, y: 200, z: 300 } });
await call('set_property', { object_path: '/Probe', property_path: 'position.z', value: 400 });
const location = json((await call('get_property', { object_path: '/Probe', property_path: 'location' })).text)?.value;
check('set_property: the location whole, then z through the "position" alias', location?.x === 100 && location?.y === 200 && location?.z === 400, JSON.stringify(location));
await call('set_property', { object_path: '/Probe', property_path: 'rotation', value: { yaw: 90 } });
const rotation = json((await call('get_property', { object_path: '/Probe', property_path: 'rotation' })).text)?.value;
check('set_property: a rotator by one of its members, the others kept', Math.abs(rotation?.yaw - 90) < 1e-3 && Math.abs(rotation?.roll) < 1e-3, JSON.stringify(rotation));
const scaleSet = await call('set_property', { object_path: '/Probe', property_path: 'StaticMeshComponent0.relative_scale3d.z', value: 2 });
const scale = json((await call('get_property', { object_path: '/Probe', property_path: 'scale' })).text)?.value;
check('set_property: a member of a component\'s struct, written back through the component, and the actor\'s transform follows',
  !scaleSet.error && scale?.z === 2 && scale?.x === 1, scaleSet.text + ' ' + JSON.stringify(scale));
const badEnum = await call('set_property', { object_path: '/Probe', property_path: 'StaticMeshComponent0.mobility', value: 'SIDEWAYS' });
check('set_property: a value the property does not take is refused, saying so', badEnum.error && /SIDEWAYS/.test(badEnum.text), badEnum.text);

// Undo: the editor's own, through a probe (evaluate runs outside the plug's transactions).
await call('set_property', { object_path: '/Probe', property_path: 'label', value: 'Renamed' });
const renamed = await call('query', { name_pattern: 'Renamed' });
await call('sample_state', { probes: { undo: "unreal.SystemLibrary.execute_console_command(editor_world(), 'TRANSACTION UNDO')" } });
const restored = await call('query', { name_pattern: 'Probe' });
check('each change is one step of the editor\'s undo: a renamed actor is named back by one undo', renamed.text.includes('/Renamed') && restored.text.includes('/Probe'),
  [renamed.text, restored.text].join(' | '));

// A move too: the transform is the root component's, and the transaction must hold it, not only the actor.
const placed = json((await call('get_property', { object_path: '/Probe', property_path: 'location' })).text)?.value;
await call('set_property', { object_path: '/Probe', property_path: 'location.x', value: 900 });
const moved = json((await call('get_property', { object_path: '/Probe', property_path: 'location' })).text)?.value;
await call('sample_state', { probes: { undo: "unreal.SystemLibrary.execute_console_command(editor_world(), 'TRANSACTION UNDO')" } });
const unmoved = json((await call('get_property', { object_path: '/Probe', property_path: 'location' })).text)?.value;
check('a move is one step of the undo too: one undo puts the actor back where it was',
  moved?.x === 900 && unmoved?.x === placed?.x && placed?.x !== 900, JSON.stringify({ placed, moved, unmoved }));

// A Color given as a list: r, g, b, a in that order, whatever the order of the struct's own constructor (b, g, r, a).
const lamp = await call('create', { type: 'Light', name: 'Lamp' });
const colorSet = await call('set_property', { object_path: '/Lamp', property_path: 'PointLightComponent.light_color', value: [255, 0, 0, 255] });
const lampColor = json((await call('get_property', { object_path: '/Lamp', property_path: 'PointLightComponent.light_color' })).text)?.value;
const halfChannel = await call('set_property', { object_path: '/Lamp', property_path: 'PointLightComponent.light_color', value: [0.5, 0, 0, 255] });
check('set_property: a Color as a list is r, g, b, a; a channel that is not a whole number is refused',
  !lamp.error && !colorSet.error && lampColor?.r === 255 && lampColor?.b === 0 && halfChannel.error && /whole number/.test(halfChannel.text),
  [lamp.text, colorSet.text, JSON.stringify(lampColor), halfChannel.text].join(' | '));
await call('delete', { object_path: '/Lamp' });

// ---- execute and probes -------------------------------------------------------------------------------------------
const exec = json((await call('execute', { code: "a = find('/Probe')\nprint('found', a.get_actor_label())\nlen(actors())" })).text);
check('execute: Python with unreal, its last expression returned and its print in the output', exec?.success === true && Number(exec.returnValue) > 1 && /found Probe/.test(exec.output), JSON.stringify(exec));
const failing = json((await call('execute', { code: 'x = 1\n1 / 0' })).text);
check('execute: the script\'s error, with its line', failing?.success === false && /ZeroDivisionError.*line 2/.test(failing.error), JSON.stringify(failing));
const before = Date.now();
const runaway = json((await call('execute', { code: 'while True:\n    pass', timeout_ms: 300 })).text);
const answers = await call('query', { name_pattern: 'Probe' });
check('execute: a loop that never ends is stopped at its timeout, and the editor answers after it',
  runaway?.success === false && /ran past/.test(runaway.error) && answers.text.includes('/Probe') && Date.now() - before < 10_000, JSON.stringify(runaway));
const probes = json((await call('sample_state', { probes: { z: "find('/Probe').get_actor_location().z", bad: "find('/Nope').get_actor_location()" } })).text);
const byName = Object.fromEntries((probes?.samples ?? []).map((s) => [s.name, s]));
check('sample_state: Python probes, each with its own error', byName.z?.value === 400 && /AttributeError|NoneType/.test(byName.bad?.error ?? ''), JSON.stringify(probes));

// ---- methods ------------------------------------------------------------------------------------------------------
const material = await call('call_method', { target: '/Probe', method: 'set_material', args: ['/Engine/BasicShapes/BasicShapeMaterial.BasicShapeMaterial'] });
const label = await call('call_method', { target: '/Probe', method: 'get_actor_label', args: [] });
check('call_method: the plug\'s set_material, and a method of the actor\'s own Python class', !material.error && material.text.includes('BasicShapeMaterial') && label.text.includes('Probe'),
  [material.text, label.text].join(' | '));

// ---- screenshots --------------------------------------------------------------------------------------------------
const logBefore = serverLog.length;
const scene = await call('take_screenshot', { view: 'scene' });
const game = await call('take_screenshot', { view: 'game' });
const fellBack = serverLog.slice(logBefore).filter((l) => l.includes('OS-level fallback'));
check('take_screenshot: the level viewport, with and without the editor\'s gizmos, taken by the editor',
  !scene.error && scene.images.length === 1 && !game.error && game.images.length === 1 && fellBack.length === 0, [scene.text, game.text, ...fellBack].join(' | '));
if (shots) {
  mkdirSync(shots, { recursive: true });
  if (scene.images[0]) writeFileSync(join(shots, 'unreal-scene.jpg'), Buffer.from(scene.images[0].data, 'base64'));
  if (game.images[0]) writeFileSync(join(shots, 'unreal-game.jpg'), Buffer.from(game.images[0].data, 'base64'));
}

// ---- Play In Editor -----------------------------------------------------------------------------------------------
const entered = stateIn((await call('enter_play')).text);
await sleep(1500);
const paused = json((await call('set_play_pause', { paused: true })).text);
const frozen = json((await call('get_play_state')).text);
await sleep(700);
const stillFrozen = json((await call('get_play_state')).text);
const stepped = json((await call('play_step', { frames: 5 })).text);
check('enter_play runs Play In Editor; set_play_pause freezes the game: no game frame while paused',
  entered?.isPlaying === true && paused?.isPaused === true && frozen?.frameCount === stillFrozen?.frameCount, JSON.stringify({ entered, paused, frozen, stillFrozen }));
check('play_step 5 lets exactly five game frames through, and leaves it paused',
  stepped?.isPaused === true && stepped?.frameCount === stillFrozen.frameCount + 5, JSON.stringify({ stillFrozen, stepped }));
const pieShot = await call('take_screenshot', { view: 'game' });
check('take_screenshot during Play In Editor', !pieShot.error && pieShot.images.length === 1, pieShot.text);
if (shots && pieShot.images[0]) writeFileSync(join(shots, 'unreal-pie.jpg'), Buffer.from(pieShot.images[0].data, 'base64'));
const exited = stateIn((await call('exit_play')).text);
check('exit_play ends Play In Editor', exited?.isPlaying === false, JSON.stringify(exited));

// A Play In Editor started from the editor's own Play button (here, the same request a script makes) counts its frames
// from zero, not on from the last game's.
const counted = stepped?.frameCount ?? 0;
await call('sample_state', { probes: { play: 'unreal.get_editor_subsystem(unreal.LevelEditorSubsystem).editor_request_begin_play()' } });
let fromUi = null;
for (let i = 0; i < 60 && !fromUi?.isPlaying; i++) { await sleep(250); fromUi = json((await call('get_play_state')).text); }
const fromUiPaused = json((await call('set_play_pause', { paused: true })).text);
check('a Play In Editor started from the editor counts its frames from zero',
  fromUi?.isPlaying === true && fromUiPaused?.frameCount < counted, JSON.stringify({ counted, fromUi, fromUiPaused }));

// A step the game ends in the middle of (its Stop button, or the game quitting): answered when it ends, not at the step's
// timeout. The server sends the engine one request at a time, so the end comes from inside the editor: a post-tick
// callback ends Play In Editor 30 editor frames after it is registered.
const ender = '(lambda le, box: box.append(unreal.register_slate_post_tick_callback(lambda dt: (box.__setitem__(0, box[0] + 1), ' +
  'box[0] == 30 and (le.editor_request_end_play(), unreal.unregister_slate_post_tick_callback(box[1]))))))' +
  '(unreal.get_editor_subsystem(unreal.LevelEditorSubsystem), [0])';
const armed = json((await call('sample_state', { probes: { ender } })).text);
const stepStarted = Date.now();
const cut = await call('play_step', { frames: 600 });
const cutAfter = Date.now() - stepStarted;
if (armed?.samples?.[0]?.error) console.log(`  (the probe that ends the game: ${armed.samples[0].error})`);
check('play_step cut short by the end of Play In Editor says so at once',
  cut.error && /ended before/.test(cut.text) && cutAfter < 15_000, `${cutAfter} ms: ${cut.text}`);

// ---- hierarchy, selection, console ---------------------------------------------------------------------------------
const ball = await call('create', { type: 'Sphere', name: 'Ball', parent_path: '/Probe' });
const under = await call('query', { name_pattern: 'Ball' });
const deleted = await call('delete', { object_path: '/Probe/Ball' });
const gone = await call('query', { name_pattern: 'Ball' });
check('create under a parent (attached), and delete', !ball.error && under.text.includes('/Probe/Ball') && !deleted.error && !gone.text.includes('/Probe/Ball'),
  [ball.text, under.text, deleted.text, gone.text].join(' | '));
await call('select', { object_path: '/Probe' });
const selection = await call('get_selection');
check('select and get_selection', selection.text.includes('/Probe'), selection.text);
await call('sample_state', { probes: { say: "print('probe: a line on stderr', file=__import__('sys').stderr)" } });
const logs = await call('get_console_logs', { search: 'probe:' });
check('a line Python prints on stderr reaches get_console_logs as an error', /error[^\n]*probe: a line on stderr/i.test(logs.text), logs.text);

finish();
