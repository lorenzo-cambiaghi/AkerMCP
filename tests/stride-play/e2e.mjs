// End to end against a real Game Studio with the AkerMcp plugin deployed (setup-stride.ps1 or install-stride-wrapper.ps1):
// enter_play builds the solution's Windows project and runs the game, get_play_state reports its process and window,
// the window tools find it, exit_play closes it; and AkerMCP > AI clients in Game Studio's menu opens the Connect
// window, whose Connect and Disconnect are pressed for Codex with CODEX_HOME and AKER_MCP_HOME in temporary folders. The
// project is copied into a temporary folder first (build folders included), so the build and Game Studio's own files
// never touch the original, and no real AI client's config is written.
//
//   dotnet build AkerMcp.sln -c Release
//   node tests/stride-play/e2e.mjs --gamestudio <Stride.GameStudio.exe> --project <folder of a Stride game's .sln>
//
// Game Studio opens a window for the length of the run.
import { spawn, spawnSync } from 'node:child_process';
import { createInterface } from 'node:readline';
import { cpSync, existsSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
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
let homes = null;
let gamePid = 0;
const finish = () => {
  if (gamePid && alive(gamePid)) spawnSync('taskkill', ['/PID', String(gamePid), '/T', '/F'], { stdio: 'ignore' });
  for (const k of kids.reverse()) if (k.pid) spawnSync('taskkill', ['/PID', String(k.pid), '/T', '/F'], { stdio: 'ignore' });
  const until = Date.now() + 15_000;
  while (kids.some((k) => k.pid && alive(k.pid)) && Date.now() < until) spawnSync(process.execPath, ['-e', 'setTimeout(() => {}, 200)']);
  for (const dir of [project, typeof homes === 'string' ? homes : null]) {
    if (!dir) continue;
    try { rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 500 }); }
    catch (e) { console.log(`could not remove ${dir}: ${e.message}`); }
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
// Codex's config and the per-user server folder, both temporary: the window's Connect writes there and nowhere else.
// The server of the plugin's version is "installed" there (a placeholder file), so Connect has nothing to download.
homes = mkdtempSync(join(tmpdir(), 'aker-stride-homes-'));
const codexHome = join(homes, 'codex');
const akerHome = join(homes, 'aker', 'server');
const pluginVersion = /PluginVersion = "([^"]+)"/.exec(readFileSync(join(repo, 'plugins', 'stride', 'StrideConnectWindow.cs'), 'utf8'))[1];
const installed = join(akerHome, 'v' + pluginVersion, 'win-x64', 'AkerMcp.Server.exe');
mkdirSync(codexHome, { recursive: true });
mkdirSync(dirname(installed), { recursive: true });
writeFileSync(installed, 'placeholder');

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

const studio = spawn(gameStudio, [join(project, sln)], { stdio: 'ignore', cwd: dirname(gameStudio), env: { ...process.env, CODEX_HOME: codexHome, AKER_MCP_HOME: akerHome } });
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

// ---- the Connect window ------------------------------------------------------------------------------------------
// Opened from the menu entry, and its Codex row's button pressed, as clicks would: found by name and tag, as built.
const finder = `using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
DependencyObject Find(DependencyObject from, System.Func<DependencyObject, bool> match)
{
    // The logical and the visual tree overlap: each node once, or a search that finds nothing walks Game Studio for ever.
    var seen = new System.Collections.Generic.HashSet<DependencyObject>();
    var queue = new System.Collections.Generic.Queue<DependencyObject>();
    queue.Enqueue(from);
    while (queue.Count > 0)
    {
        var n = queue.Dequeue();
        if (!seen.Add(n)) continue;
        if (match(n)) return n;
        foreach (var c in LogicalTreeHelper.GetChildren(n).OfType<DependencyObject>()) queue.Enqueue(c);
        if (n is Visual) for (int i = 0; i < VisualTreeHelper.GetChildrenCount(n); i++) queue.Enqueue(VisualTreeHelper.GetChild(n, i));
    }
    return null;
}
`;
const press = async (expected) => {
  const r = await call('execute', { code: finder + `var window = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.GetType().Name == "StrideConnectWindow");
if (window == null)
{
    var entry = Find(Application.Current.MainWindow, n => n is MenuItem m && m.Name == "AkerMcpMenu") as MenuItem;
    if (entry == null) return "no AkerMCP menu entry";
    ((MenuItem)entry.Items[0]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    window = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.GetType().Name == "StrideConnectWindow");
    if (window == null) return "the menu entry opened no window";
}
var row = Find(window, n => n is Grid g && (g.Tag as string) == "codex");
if (row == null) return "no codex row";
var button = Find(row, n => n is Button b && b.Name == "Action") as Button;
if (button == null) return "no button";
var label = button.Content as string;
if (label != "${expected}") return "button says " + label;
button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
var path = System.IO.Path.Combine(System.Environment.GetEnvironmentVariable("CODEX_HOME"), "config.toml");
return label + "|" + (System.IO.File.Exists(path) ? System.IO.File.ReadAllText(path) : "(no file)");`, timeout_ms: 20000 });
  // execute answers {success, returnValue, ...}: the value is the string returned.
  return json(r.text)?.returnValue ?? r.text;
};
const connected = await press('Connect');
const exeInToml = installed.replace(/\\/g, '\\\\');
check('AkerMCP > AI clients opens the window; its Connect writes Codex\'s config, pointed at the server of the plugin\'s version',
  /^Connect\|/.test(connected) && connected.includes('game-engine') && (connected.includes(exeInToml) || connected.includes(installed)), connected);
// Another tool profile in Advanced: the connected row offers Apply at once, and Disconnect again when it is put back. The
// rows were redrawn from what was read before the change, and followed it only at the next second's check.
const profiled = json((await call('execute', { code: finder + `var window = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.GetType().Name == "StrideConnectWindow");
if (window == null) return "no window";
var combo = Find(window, n => n is ComboBox) as ComboBox;
if (combo == null) return "no profile list";
string Label()
{
    var row = Find(window, n => n is Grid g && (g.Tag as string) == "codex");
    return row == null ? "no codex row" : (Find(row, n => n is Button b && b.Name == "Action") as Button)?.Content as string ?? "no button";
}
var start = combo.SelectedIndex;
combo.SelectedIndex = (start + 1) % combo.Items.Count;
var other = Label();
combo.SelectedIndex = start;
return other + "|" + Label();`, timeout_ms: 20000 })).text)?.returnValue;
check('another tool profile turns the connected row\'s button into Apply at once, and Disconnect when put back', profiled === 'Apply|Disconnect', String(profiled));
const disconnected = await press('Disconnect');
check('and Disconnect, on the row as it is redrawn, takes the entry out', /^Disconnect\|/.test(disconnected) && !disconnected.includes('game-engine'), disconnected);

// ---- Stop, with a game running -------------------------------------------------------------------------------------
// The window keeps its plugin across a Stop: it must say Stopped (it read a pipe name that stayed set, and said Running),
// and the game enter_play started must close with it (nothing could end it after). Stop is pressed a second after this
// execute has answered, or it would close the pipe the answer goes back on; what the window says then goes to a file.
const replay = stateIn((await call('enter_play')).text);
const secondGame = replay?.processId ?? 0;
const stoppedFile = join(homes, 'stopped.txt');
const scheduled = json((await call('execute', { code: `using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
var window = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.GetType().Name == "StrideConnectWindow");
if (window == null) return "no window";
var flags = BindingFlags.NonPublic | BindingFlags.Instance;
var button = (Button)window.GetType().GetField("_startStop", flags).GetValue(window);
var status = (TextBlock)window.GetType().GetField("_status", flags).GetValue(window);
if ((button.Content as string) != "Stop") return "the button says " + button.Content;
var timer = new DispatcherTimer(DispatcherPriority.Normal, window.Dispatcher) { Interval = System.TimeSpan.FromSeconds(1) };
timer.Tick += (s, e) =>
{
    timer.Stop();
    button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    System.IO.File.WriteAllText(@"${stoppedFile}", status.Text + "|" + button.Content);
};
timer.Start();
return "scheduled";`, timeout_ms: 10000 })).text)?.returnValue;
let stoppedSays = null;
for (let i = 0; i < 60 && stoppedSays === null; i++) { await sleep(500); if (existsSync(stoppedFile)) stoppedSays = readFileSync(stoppedFile, 'utf8'); }
await sleep(500);
check('Stop in the window: it says Stopped, and the game enter_play started is closed with it',
  scheduled === 'scheduled' && secondGame > 0 && stoppedSays === 'Stopped|Start' && !alive(secondGame),
  `${scheduled} | game ${secondGame} alive ${secondGame > 0 && alive(secondGame)} | window: ${stoppedSays}`);
if (secondGame > 0 && alive(secondGame)) spawnSync('taskkill', ['/PID', String(secondGame), '/T', '/F'], { stdio: 'ignore' });

finish();
