// End to end: `aker-mcp remote`, Blender in the background with the plug (run_in_blender.py), and the MCP server over
// stdio, driven through its tools as an AI client would.
//
//   dotnet build AkerMcp.sln -c Release
//   node plugs/blender/test/e2e.mjs [--blender <blender.exe>] [--shots <folder>] [--gui]
//
// --gui opens Blender with its window, the addon registered and its timer running the plug, as a user has it; the
// screenshot is then the 3D viewport. Without it Blender runs in the background, run_in_blender.py's loop its frame.
import { spawn } from 'node:child_process';
import { createInterface } from 'node:readline';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:net';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const repo = resolve(here, '../../..');
const arg = (name) => { const i = process.argv.indexOf(name); return i > 0 ? process.argv[i + 1] : null; };
const serverDll = arg('--server') ? resolve(arg('--server')) : join(repo, 'Server', 'bin', 'Release', 'net8.0', 'AkerMcp.Server.dll');
const blender = arg('--blender') || process.env.BLENDER_EXE ||
  (process.platform === 'win32' ? 'C:/Program Files/Blender Foundation/Blender 4.5/blender.exe' : 'blender');
const shots = arg('--shots') ? resolve(arg('--shots')) : null;
const gui = process.argv.includes('--gui');

const kids = [];
let failures = 0, passes = 0;
const game = mkdtempSync(join(tmpdir(), 'aker-blender-game-'));
const check = (label, ok, detail) => {
  if (ok) passes++; else failures++;
  console.log(`  [${ok ? 'PASS' : 'FAIL'}] ${label}${ok || detail === undefined ? '' : `  -- ${String(detail).slice(0, 1500)}`}`);
};
const finish = () => {
  for (const k of kids.reverse()) { try { k.kill(); } catch { /* gone */ } }
  try { rmSync(game, { recursive: true, force: true }); } catch { /* left to the temp folder */ }
  console.log(`\n${passes} passed, ${failures} failed`);
  process.exit(failures === 0 ? 0 : 1);
};
setTimeout(() => { console.log('TIMEOUT'); failures++; finish(); }, 180_000);
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const json = (t) => { try { return JSON.parse(t); } catch { return null; } };
const stateIn = (t) => json(t.slice(t.indexOf('{')));

if (!existsSync(serverDll)) { console.log(`build the server first: ${serverDll}`); process.exit(2); }
if (process.platform === 'win32' && !existsSync(blender)) { console.log(`no Blender at ${blender}: pass --blender <path>`); process.exit(2); }

const port = await new Promise((res) => { const s = createServer(); s.listen(0, '127.0.0.1', () => { const p = s.address().port; s.close(() => res(p)); }); });
const token = 'blender-e2e-token-0123456789abcdef';
const bridge = spawn('dotnet', [serverDll, 'remote', '--port', String(port), '--token', token], { stdio: ['ignore', 'pipe', 'pipe'] });
kids.push(bridge);
await new Promise((res, rej) => {
  const t = setTimeout(() => rej(new Error('the bridge did not start')), 20_000);
  createInterface({ input: bridge.stdout }).on('line', (l) => { if (l.includes('ws://')) { clearTimeout(t); res(); } });
});

const blenderOut = [];
const engine = spawn(blender, [...(gui ? [] : ['-b']), '--factory-startup', '--python', join(here, 'run_in_blender.py'), '--', `ws://127.0.0.1:${port}/?token=${token}`],
  { stdio: ['ignore', 'pipe', 'pipe'] });
kids.push(engine);
createInterface({ input: engine.stdout }).on('line', (l) => blenderOut.push(l));
createInterface({ input: engine.stderr }).on('line', (l) => blenderOut.push('err: ' + l));

const server = spawn('dotnet', [serverDll], { stdio: ['pipe', 'pipe', 'pipe'], env: { ...process.env, AKER_MCP_ENGINE: 'Blender', AKER_MCP_PROFILE: 'full' } });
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
await rpc('initialize', { protocolVersion: '2025-03-26', capabilities: {}, clientInfo: { name: 'blender-e2e', version: '0' } });
server.stdin.write(JSON.stringify({ jsonrpc: '2.0', method: 'notifications/initialized' }) + '\n');

let status = '';
for (let i = 0; i < 90 && !/"connected":\{"engine":"Blender"/.test(status); i++) { await sleep(500); status = (await call('engine_status')).text; }
check('Blender is an engine, with probes in Python', /"connected":\{"engine":"Blender"/.test(status) && status.includes('"executeLanguage":"python"'), status + '\n' + blenderOut.slice(-20).join('\n'));
if (!status.includes('"engine":"Blender"')) finish();

const found = await call('query', { name_pattern: 'C*' });
check('query: the default scene\'s Cube and Camera, by path', found.text.includes('/Cube') && found.text.includes('/Camera'), found.text);

const cube = await call('inspect', { target: '/Cube', include_methods: true });
check('inspect: transform, the material\'s base colour and the methods (export_glb)',
  ['"location"', '"material.base_color"', '"export_glb"', '"data.vertices"'].every((s) => cube.text.includes(s)), cube.text);

await call('set_property', { object_path: '/Cube', property_path: 'location', value: { x: 1, y: 2, z: 3 } });
await call('set_property', { object_path: '/Cube', property_path: 'position.z', value: 4 });
const location = json((await call('get_property', { object_path: '/Cube', property_path: 'location' })).text)?.value;
check('set_property: a vector whole, then one component through the "position" alias', location?.x === 1 && location?.y === 2 && location?.z === 4, JSON.stringify(location));

await call('set_property', { object_path: '/Cube', property_path: 'material.base_color', value: { r: 0, g: 0.5, b: 1 } });
const color = json((await call('get_property', { object_path: '/Cube', property_path: 'material.base_color' })).text)?.value;
check('set_property: the material\'s base colour, alpha kept from before', Array.isArray(color) && color[0] === 0 && color[1] === 0.5 && color[2] === 1 && color[3] === 1, JSON.stringify(color));

const badEnum = await call('set_property', { object_path: '/Cube', property_path: 'rotation_mode', value: 'SIDEWAYS' });
check('set_property: Blender\'s own refusal reaches the AI', badEnum.error && /SIDEWAYS|enum/i.test(badEnum.text), badEnum.text);

const exec = json((await call('execute', { code: "cube = D.objects['Cube']\nm = cube.modifiers.new('Bevel', 'BEVEL')\nm.width = 0.1\nprint('bevel added')\nlen(cube.modifiers)" })).text);
check('execute: Python with bpy, its last expression returned and its print in the output', exec?.success === true && String(exec.returnValue) === '1' && /bevel added/.test(exec.output), JSON.stringify(exec));
const failing = json((await call('execute', { code: 'x = 1\n1 / 0' })).text);
check('execute: the script\'s error, with its line', failing?.success === false && /ZeroDivisionError.*line 2/.test(failing.error), JSON.stringify(failing));
const started = Date.now();
const runaway = json((await call('execute', { code: 'while True:\n    pass', timeout_ms: 300 })).text);
const alive = await call('query', { name_pattern: 'Cube' });
check('execute: a loop that never ends is stopped at its timeout, and Blender answers after it',
  runaway?.success === false && /timeout_ms|ran past/.test(runaway.error) && alive.text.includes('/Cube') && Date.now() - started < 10_000, JSON.stringify(runaway));

const shot = await call('take_screenshot', {});
// The plug's own picture: the server falling back to an OS capture of Blender's window would say so in its log.
const fellBack = serverLog.filter((l) => l.includes('OS-level fallback'));
check('take_screenshot: the game view is the scene\'s camera, rendered',
  !shot.error && shot.images.length === 1 && fellBack.length === 0, shot.text + '\n' + fellBack.join('\n') + '\n' + blenderOut.slice(-10).join('\n'));
const viewport = await call('take_screenshot', { view: 'scene' });
const viewportFellBack = serverLog.filter((l) => l.includes('OS-level fallback'));
check(gui ? 'take_screenshot view "scene": the 3D viewport, drawn by Blender' : 'take_screenshot view "scene" with no window: the camera instead',
  !viewport.error && viewport.images.length === 1 && viewportFellBack.length === 0, viewport.text + '\n' + viewportFellBack.join('\n'));
if (shots) {
  mkdirSync(shots, { recursive: true });
  const save = (r, name) => { if (r.images[0]) writeFileSync(join(shots, `${name}${gui ? '-gui' : ''}.jpg`), Buffer.from(r.images[0].data, 'base64')); };
  save(shot, 'blender-game');
  save(viewport, 'blender-scene');
}

const glb = join(game, 'Assets', 'Models', 'cube.glb');
const exported = await call('call_method', { target: '/Cube', method: 'export_glb', args: [glb] });
const magic = existsSync(glb) ? readFileSync(glb).subarray(0, 4).toString('latin1') : '';
check('call_method export_glb: a GLB in a game project\'s folder, its folders made', !exported.error && magic === 'glTF', exported.text);

const probes = json((await call('sample_state', { probes: { x: "D.objects['Cube'].location.x", n: 'len(D.objects)', bad: "D.objects['Nope'].location" } })).text);
const byName = Object.fromEntries((probes?.samples ?? []).map((s) => [s.name, s]));
check('sample_state: Python probes, each with its own error', byName.x?.value === 1 && byName.n?.value === 3 && /KeyError|not found/.test(byName.bad?.error ?? ''), JSON.stringify(probes));

const before = json((await call('get_play_state')).text);
const stepped = json((await call('play_step', { frames: 10 })).text);
const z = json((await call('get_property', { object_path: '/Cube', property_path: 'location.z' })).text)?.value;
check('play_step: the timeline advances by the frames asked, and the animation with it',
  stepped?.frameCount === before.frameCount + 10 && Math.abs(z - 1.0) < 1e-4, `${JSON.stringify(before)} -> ${JSON.stringify(stepped)}, z ${z}`);
const playing = stateIn((await call('enter_play')).text);
await sleep(600);
const during = json((await call('get_play_state')).text);
const exited = stateIn((await call('exit_play')).text);
check('enter_play runs the timeline; exit_play puts it back where it started',
  playing?.isPlaying === true && during?.frameCount > stepped.frameCount + 5 && exited?.isPlaying === false && exited?.frameCount === stepped.frameCount,
  JSON.stringify({ playing, during, exited }));

const created = await call('create', { type: 'Sphere', name: 'Ball', parent_path: '/Cube' });
const ball = await call('query', { name_pattern: 'Ball' });
const deleted = await call('delete', { object_path: '/Cube/Ball' });
const gone = await call('query', { name_pattern: 'Ball' });
check('create under a parent, and delete', !created.error && ball.text.includes('/Cube/Ball') && !deleted.error && !gone.text.includes('/Cube/Ball'),
  [created.text, ball.text, deleted.text, gone.text].join(' | '));

// 'visible' is the outliner's eye open, the opposite of 'hide'.
const visibleBefore = json((await call('get_property', { object_path: '/Camera', property_path: 'visible' })).text)?.value;
await call('set_property', { object_path: '/Camera', property_path: 'visible', value: false });
const hiddenNow = json((await call('get_property', { object_path: '/Camera', property_path: 'hide' })).text)?.value;
await call('set_property', { object_path: '/Camera', property_path: 'visible', value: true });
const visibleAgain = json((await call('get_property', { object_path: '/Camera', property_path: 'visible' })).text)?.value;
check('visible is the eye open: true on a visible object, false hides it, true shows it again',
  visibleBefore === true && hiddenNow === true && visibleAgain === true, JSON.stringify({ visibleBefore, hiddenNow, visibleAgain }));

// A boolean array takes booleans, not floats; a float where a boolean goes is refused, said.
const locked = await call('set_property', { object_path: '/Cube', property_path: 'lock_location', value: [true, false, true] });
const lock = json((await call('get_property', { object_path: '/Cube', property_path: 'lock_location' })).text)?.value;
const notBool = await call('set_property', { object_path: '/Cube', property_path: 'lock_location', value: [1.5, 0, 0] });
check('set_property: a boolean array (lock_location) written as booleans, a number in it refused',
  !locked.error && JSON.stringify(lock) === JSON.stringify([true, false, true]) && notBool.error && /true or false/.test(notBool.text),
  [locked.text, JSON.stringify(lock), notBool.text].join(' | '));

// The scene's output an EXR (which the server does not decode; a JPEG it would): the capture is still a PNG, and the
// scene's format is left as it was.
await call('execute', { code: "C.scene.render.image_settings.file_format = 'OPEN_EXR'" });
const jpegScene = await call('take_screenshot', {});
const formatAfter = json((await call('execute', { code: 'C.scene.render.image_settings.file_format' })).text)?.returnValue;
check("take_screenshot with the scene's output set to EXR: a picture, and the scene's format put back",
  !jpegScene.error && jpegScene.images.length === 1 && formatAfter === 'OPEN_EXR', jpegScene.text + ' | ' + formatAfter);

if (gui) {
  // create and delete are steps of Blender's undo, as by hand: one undo takes the sphere back away, and only it. (A
  // create that pushed no step would be undone with the set_property before it: x would go back too.)
  await call('set_property', { object_path: '/Cube', property_path: 'location.x', value: 7 });
  await call('create', { type: 'Sphere', name: 'Undone' });
  const there = (await call('query', { name_pattern: 'Undone' })).text;
  const undoCode = [
    'w = C.window_manager.windows[0]',
    'with C.temp_override(window=w, area=w.screen.areas[0]):',
    '    bpy.ops.ed.undo()',
    "f\"{'Undone' in D.objects} {D.objects['Cube'].location.x:.1f}\"",
  ].join('\n');
  const undo = json((await call('execute', { code: undoCode })).text);
  check("create is a step of Blender's undo: one undo removes what it made, and only that",
    there.includes('/Undone') && undo?.success === true && undo.returnValue === 'False 7.0', there + ' | ' + JSON.stringify(undo));
}

await call('select', { object_path: '/Camera' });
const selection = await call('get_selection');
check('select and get_selection', selection.text.includes('/Camera'), selection.text);

const logs = await call('get_console_logs', { search: 'probe:' });
check('a line Blender prints on stderr reaches get_console_logs as an error', /error[^\n]*probe: a line on Blender's stderr/i.test(logs.text), logs.text);

finish();
