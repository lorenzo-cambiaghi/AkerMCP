// End to end against a real Game Studio with the AkerMcp plugin deployed (setup-stride.ps1 or install-stride-wrapper.ps1):
// enter_play builds the solution's Windows project and runs the game, get_play_state reports its process and window,
// the window tools find it, exit_play closes it. The project is copied into a temporary folder first (sources and
// build folders included), so the build and Game Studio's own files never touch the original.
//
//   dotnet build AkerMcp.sln -c Release
//   node tests/stride-play/e2e.mjs --gamestudio <Stride.GameStudio.exe> --project <folder of a Stride game's .sln>
//
// Game Studio opens a window for the length of the run.
import { spawn, spawnSync } from 'node:child_process';
import { createInterface } from 'node:readline';
import { cpSync, existsSync, mkdtempSync, readdirSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { basename, dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const repo = resolve(dirname(fileURLToPath(import.meta.url)), '../..');
const serverDll = join(repo, 'Server', 'bin', 'Release', 'net8.0', 'AkerMcp.Server.dll');
const arg = (name) => { const i = process.argv.indexOf(name); return i > 0 ? process.argv[i + 1] : null; };
const gameStudio = arg('--gamestudio');
const source = arg('--project') ? resolve(arg('--project')) : null;
if (!gameStudio || !existsSync(gameStudio) || !source || !existsSync(source)) {
  console.log('usage: node tests/stride-play/e2e.mjs --gamestudio <Stride.GameStudio.exe> --project <folder with a .sln>');
  process.exit(2);
}
if (!existsSync(serverDll)) { console.log(`build the server first: ${serverDll}`); process.exit(2); }

const kids = [];
let failures = 0, passes = 0;
const check = (label, ok, detail) => {
  if (ok) passes++; else failures++;
  console.log(`  [${ok ? 'PASS' : 'FAIL'}] ${label}${ok || detail === undefined ? '' : `  -- ${String(detail).slice(0, 1500)}`}`);
};
const alive = (pid) => { try { process.kill(pid, 0); return true; } catch { return false; } };
let project = null;
let gamePid = 0;
const finish = () => {
  if (gamePid && alive(gamePid)) spawnSync('taskkill', ['/PID', String(gamePid), '/T', '/F'], { stdio: 'ignore' });
  for (const k of kids.reverse()) if (k.pid) spawnSync('taskkill', ['/PID', String(k.pid), '/T', '/F'], { stdio: 'ignore' });
  const until = Date.now() + 15_000;
  while (kids.some((k) => k.pid && alive(k.pid)) && Date.now() < until) spawnSync(process.execPath, ['-e', 'setTimeout(() => {}, 200)']);
  if (project) {
    try { rmSync(project, { recursive: true, force: true, maxRetries: 10, retryDelay: 500 }); }
    catch (e) { console.log(`could not remove ${project}: ${e.message}`); }
  }
  console.log(`\n${passes} passed, ${failures} failed`);
  process.exit(failures === 0 ? 0 : 1);
};
setTimeout(() => { console.log('TIMEOUT'); failures++; finish(); }, 600_000);
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const json = (t) => { try { return JSON.parse(t); } catch { return null; } };
const stateIn = (t) => json(t.slice(t.indexOf('{')));

project = mkdtempSync(join(tmpdir(), 'aker-stride-play-'));
// Its build folders too: enter_play then builds incrementally, as on a project Game Studio has built before.
cpSync(source, project, { recursive: true, filter: (src) => !/[\\/]\.vs$/.test(src) });
const sln = readdirSync(project).find((f) => f.endsWith('.sln'));
if (!sln) { console.log(`no .sln in ${source}`); finish(); }

const server = spawn('dotnet', [serverDll], { stdio: ['pipe', 'pipe', 'pipe'], env: { ...process.env, AKER_MCP_ENGINE: 'Stride', AKER_MCP_PROFILE: 'full' } });
kids.push(server);
const waiting = new Map();
createInterface({ input: server.stdout }).on('line', (l) => { const m = json(l); if (m) waiting.get(m.id)?.(m); });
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
await rpc('initialize', { protocolVersion: '2025-03-26', capabilities: {}, clientInfo: { name: 'stride-play-e2e', version: '0' } });
server.stdin.write(JSON.stringify({ jsonrpc: '2.0', method: 'notifications/initialized' }) + '\n');

const studio = spawn(gameStudio, [join(project, sln)], { stdio: 'ignore', cwd: dirname(gameStudio) });
kids.push(studio);

let status = '';
for (let i = 0; i < 360 && !/"connected":\{"engine":"Stride"/.test(status); i++) { await sleep(500); status = (await call('engine_status')).text; }
check('Game Studio\'s plugin is an engine, once the project is open', /"connected":\{"engine":"Stride"/.test(status), status);
if (!/"connected":\{"engine":"Stride"/.test(status)) finish();

const before = json((await call('get_play_state')).text);
const entered = await call('enter_play');
const state = stateIn(entered.text);
gamePid = state?.processId ?? 0;
check('enter_play builds the Windows project and runs the game: a process and its window',
  !entered.error && state?.isPlaying === true && gamePid > 0 && alive(gamePid) && !!state.windowTitle, `${JSON.stringify(before)} -> ${entered.text}`);

const windows = await call('list_windows');
check('list_windows sees the game\'s window by the title play reported', !!state?.windowTitle && windows.text.includes(state.windowTitle), windows.text.slice(0, 600));
const shot = await call('capture_window', { title: state?.windowTitle ?? '' });
check('capture_window takes the game\'s window', !shot.error && shot.images.length === 1, shot.text);

const pause = await call('set_play_pause', { paused: true });
check('pause says it cannot reach the running game, and why', /no channel/.test(pause.text), pause.text);

const exited = stateIn((await call('exit_play')).text);
await sleep(500);
check('exit_play closes the game', exited?.isPlaying === false && !alive(gamePid), `${JSON.stringify(exited)} alive ${alive(gamePid)}`);
const after = json((await call('get_play_state')).text);
check('and get_play_state says no game runs', after?.isPlaying === false, JSON.stringify(after));

finish();
