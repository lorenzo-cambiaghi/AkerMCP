// End to end against a real Godot editor (4.5 or later, .NET build): the AkerMcp addon, a small probe game, and the MCP
// server over stdio, driven through its tools as an AI client would. It checks what goes through the editor's debugger:
// the running game's console, pause and step of the game process, and a frame the game takes of itself; the editor's
// own console through OS.AddLogger; and the AkerMCP dock's Connect and Disconnect, pressed for Codex with CODEX_HOME and
// AKER_MCP_HOME pointed at temporary folders (no real AI client's config is written).
//
//   dotnet build AkerMcp.sln -c Release
//   node tests/godot-runtime/e2e.mjs --godot <Godot_v4.x-stable_mono_win64.exe> [--shots <folder>] [--keep]
//
// The editor opens a window for the length of the run. The project is built in a temporary folder: game/ here, a .csproj
// for the editor's own Godot.NET.Sdk (taken from its GodotSharp/Tools/nupkgs), and addons/aker_mcp linked to plugins/godot.
import { spawn, spawnSync } from 'node:child_process';
import { createInterface } from 'node:readline';
import { cpSync, existsSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, symlinkSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const repo = resolve(here, '../..');
const serverDll = join(repo, 'Server', 'bin', 'Release', 'net8.0', 'AkerMcp.Server.dll');
const arg = (name) => { const i = process.argv.indexOf(name); return i > 0 ? process.argv[i + 1] : null; };
const godot = arg('--godot') || process.env.GODOT_EXE;
const shots = arg('--shots') ? resolve(arg('--shots')) : null;
const keep = process.argv.includes('--keep');

if (!godot || !existsSync(godot)) { console.log('usage: node tests/godot-runtime/e2e.mjs --godot <path to the Godot .NET editor>'); process.exit(2); }
if (!existsSync(serverDll)) { console.log(`build the server first: ${serverDll}`); process.exit(2); }

// The editor's version names the Sdk the project builds with, and its packages ship next to it.
const versionText = spawnSync(godot, ['--version'], { encoding: 'utf8' }).stdout.trim();
const v = /^(\d+)\.(\d+)(?:\.(\d+))?/.exec(versionText);
if (!v || !versionText.includes('mono')) { console.log(`not a Godot .NET editor: "${versionText}"`); process.exit(2); }
const sdk = `${v[1]}.${v[2]}.${v[3] ?? 0}`;
const nupkgs = join(dirname(godot), 'GodotSharp', 'Tools', 'nupkgs');
console.log(`Godot ${versionText} (Godot.NET.Sdk ${sdk})`);

const kids = [];
let failures = 0, passes = 0;
let project = null;
const check = (label, ok, detail) => {
  if (ok) passes++; else failures++;
  console.log(`  [${ok ? 'PASS' : 'FAIL'}] ${label}${ok || detail === undefined ? '' : `  -- ${String(detail).slice(0, 1500)}`}`);
};
const killTree = (p) => {
  if (!p?.pid) return;
  if (process.platform === 'win32') spawnSync('taskkill', ['/PID', String(p.pid), '/T', '/F'], { stdio: 'ignore' });
  else try { p.kill('SIGKILL'); } catch { /* gone */ }
};
const alive = (pid) => { try { process.kill(pid, 0); return true; } catch { return false; } };
const finish = (code) => {
  for (const k of kids.reverse()) killTree(k);
  // A killed editor lets go of the project's files only once it is gone: up to ten seconds for it and its game.
  const until = Date.now() + 10_000;
  while (kids.some((k) => k.pid && alive(k.pid)) && Date.now() < until) spawnSync(process.execPath, ['-e', 'setTimeout(() => {}, 200)']);
  if (project && !keep) {
    // The link first, so the folder's removal never walks into plugins/godot.
    try { rmSync(join(project, 'addons', 'aker_mcp'), { force: true, recursive: false }); } catch { /* already gone */ }
    try { rmSync(project, { recursive: true, force: true, maxRetries: 10, retryDelay: 500 }); }
    catch (e) { console.log(`could not remove ${project}: ${e.message}`); }
  }
  console.log(`\n${passes} passed, ${failures} failed`);
  process.exit(code ?? (failures === 0 ? 0 : 1));
};
setTimeout(() => { console.log('TIMEOUT'); failures++; finish(); }, 360_000);
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const json = (t) => { try { return JSON.parse(t); } catch { return null; } };
// enter_play and exit_play put a line before the state ("enter play mode completed.", then the state's JSON).
const stateIn = (t) => json(t.slice(t.indexOf('{')));

// ---- the project -------------------------------------------------------------------------------------------------
project = mkdtempSync(join(tmpdir(), 'aker-godot-runtime-'));
// Codex's config and the per-user server folder, both temporary: the dock's Connect writes there and nowhere else. The
// server of the plugin's version is "installed" there (a placeholder file), so Connect has nothing to download.
const homes = join(project, '.homes');
const codexHome = join(homes, 'codex');
const akerHome = join(homes, 'aker');
const pluginVersion = /version="([^"]+)"/.exec(readFileSync(join(repo, 'plugins', 'godot', 'plugin.cfg'), 'utf8'))[1];
const installed = join(akerHome, 'v' + pluginVersion, 'win-x64', 'AkerMcp.Server.exe');
mkdirSync(codexHome, { recursive: true });
mkdirSync(dirname(installed), { recursive: true });
writeFileSync(installed, 'placeholder');
cpSync(join(here, 'game'), project, { recursive: true });
writeFileSync(join(project, 'AkerRuntimeProbe.csproj'), `<Project Sdk="Godot.NET.Sdk/${sdk}">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
    <EnableDynamicLoading>true</EnableDynamicLoading>
    <Nullable>enable</Nullable>
    <LangVersion>latest</LangVersion>
  </PropertyGroup>
  <ItemGroup Condition="'$(Configuration)' == 'Debug'">
    <ProjectReference Include="${join(repo, 'Shared', 'AkerMcp.Shared.csproj')}" />
    <ProjectReference Include="${join(repo, 'Client', 'AkerMcp.Client.csproj')}" />
    <PackageReference Include="Microsoft.CodeAnalysis.CSharp" Version="4.8.0" />
  </ItemGroup>
</Project>
`);
writeFileSync(join(project, 'nuget.config'), `<?xml version="1.0" encoding="utf-8"?>
<configuration><packageSources><add key="godot-editor" value="${nupkgs}" /></packageSources></configuration>
`);
mkdirSync(join(project, 'addons'));
symlinkSync(join(repo, 'plugins', 'godot'), join(project, 'addons', 'aker_mcp'), 'junction');

const build = spawnSync('dotnet', ['build', '-c', 'Debug'], { cwd: project, encoding: 'utf8' });
if (build.status !== 0) { console.log(build.stdout.split('\n').filter((l) => / error /.test(l)).slice(0, 10).join('\n')); check('the probe project builds', false); finish(); }
const imported = spawnSync(godot, ['--headless', '--path', project, '--import'], { encoding: 'utf8', timeout: 180_000 });
check('the project imports headless', existsSync(join(project, '.godot')), imported.stderr?.slice(-800));

// ---- server and editor -----------------------------------------------------------------------------------------------
const server = spawn('dotnet', [serverDll], { stdio: ['pipe', 'pipe', 'pipe'], env: { ...process.env, AKER_MCP_ENGINE: 'Godot', AKER_MCP_PROFILE: 'full' } });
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
await rpc('initialize', { protocolVersion: '2025-03-26', capabilities: {}, clientInfo: { name: 'godot-runtime-e2e', version: '0' } });
server.stdin.write(JSON.stringify({ jsonrpc: '2.0', method: 'notifications/initialized' }) + '\n');

const editor = spawn(godot, ['--editor', '--path', project], { stdio: 'ignore', env: { ...process.env, CODEX_HOME: codexHome, AKER_MCP_HOME: akerHome } });
kids.push(editor);

let status = '';
for (let i = 0; i < 180 && !/"connected":\{"engine":"Godot"/.test(status); i++) { await sleep(500); status = (await call('engine_status')).text; }
check('the editor\'s plugin is an engine on a pipe', /"connected":\{"engine":"Godot"/.test(status), status);
if (!/"connected":\{"engine":"Godot"/.test(status)) finish();

const frameNumbers = async () => {
  const logs = await call('get_console_logs', { search: 'probe frame', count: 200 });
  return [...logs.text.matchAll(/\[game\] probe frame (\d+)/g)].map((m) => Number(m[1]));
};
const last = (xs) => (xs.length ? Math.max(...xs) : -1);

// ---- the editor's own console (4.5+: OS.AddLogger) --------------------------------------------------------------
const marker = `editor-print-${Date.now()}`;
// Log() is execute's own: it prints and, before 4.5, appends; with the logger it must not do both.
const exec = await call('execute', { code: `GD.Print("${marker}"); Log("${marker}-log"); GD.PushError("${marker}-error"); return 1;` });
const editorLogs = (await call('get_console_logs', { search: marker, count: 50 })).text;
const printed = editorLogs.split('\n').filter((l) => l.includes(marker) && !l.includes(`${marker}-error`) && !l.includes(`${marker}-log`)).length;
const logged = editorLogs.split('\n').filter((l) => l.includes(`${marker}-log`)).length;
check('the editor\'s console: a bare GD.Print, execute\'s Log() and GD.PushError reach get_console_logs, each once',
  !exec.error && printed === 1 && logged === 1 && /error[^\n]*editor-print-\d+-error/i.test(editorLogs), `printed ${printed}x, logged ${logged}x | ${editorLogs}`);

// ---- the game ------------------------------------------------------------------------------------------------------
const scrFiles = () => readdirSync(tmpdir()).filter((f) => /^scr-\d+\.png$/.test(f)).length;
const scrBefore = scrFiles();
await call('open_scene', { path: 'res://main.tscn' });
const play = stateIn((await call('enter_play')).text);
let frames = [];
for (let i = 0; i < 40 && frames.length < 10; i++) { await sleep(250); frames = await frameNumbers(); }
check('enter_play runs the game, and its console reaches get_console_logs', play?.isPlaying === true && frames.length >= 10, JSON.stringify(play) + ' frames ' + frames.length);
const warning = (await call('get_console_logs', { search: 'warning from the game', count: 10 })).text;
check('a warning the game pushes comes through as the game\'s', /\[game\] probe: a warning from the game/.test(warning), warning);

const paused = json((await call('set_play_pause', { paused: true })).text);
const atPause = last(await frameNumbers());
await sleep(800);
const afterWait = last(await frameNumbers());
check('set_play_pause freezes the game process: no frame runs while it is suspended',
  paused?.isPaused === true && atPause > 0 && afterWait === atPause, `${JSON.stringify(paused)} frame at pause ${atPause}, 800 ms later ${afterWait}`);

const stepped = json((await call('play_step', { frames: 5 })).text);
const afterStep = await frameNumbers();
const newOnes = afterStep.filter((n) => n > atPause).sort((a, b) => a - b);
check('play_step 5 runs exactly five frames of the game, and returns once they have run',
  stepped?.isPaused === true && newOnes.join(',') === [1, 2, 3, 4, 5].map((k) => atPause + k).join(','), `${JSON.stringify(stepped)} new frames ${newOnes.join(',')}`);
const stepped1 = json((await call('play_step', { frames: 1 })).text);
check('and one more frame, exactly', last(await frameNumbers()) === atPause + 6 && stepped1?.isPaused === true, `${last(await frameNumbers())} vs ${atPause + 6}`);

// The size from a JPEG's start-of-frame marker: the game's frame is its viewport, 640x360 (project.godot); the editor's
// window, or an OS capture of anything else, is not.
const jpegSize = (b) => {
  for (let i = 2; i + 9 < b.length;) {
    if (b[i] !== 0xff) return null;
    const marker = b[i + 1], length = b.readUInt16BE(i + 2);
    if (marker >= 0xc0 && marker <= 0xc3) return { width: b.readUInt16BE(i + 7), height: b.readUInt16BE(i + 5) };
    i += 2 + length;
  }
  return null;
};
const logBefore = serverLog.length;
const shot = await call('take_screenshot', { view: 'game' });
const fellBack = serverLog.slice(logBefore).filter((l) => l.includes('OS-level fallback'));
const size = shot.images[0] ? jpegSize(Buffer.from(shot.images[0].data, 'base64')) : null;
check('take_screenshot view "game": the frame the game took of itself, at its viewport size',
  !shot.error && shot.images.length === 1 && size?.width === 640 && size?.height === 360 && fellBack.length === 0,
  `${shot.text} ${JSON.stringify(size)} ${fellBack.join(' ')}`);
if (shots && shot.images[0]) { mkdirSync(shots, { recursive: true }); writeFileSync(join(shots, 'godot-game.jpg'), Buffer.from(shot.images[0].data, 'base64')); }
const tempShots = scrFiles() - scrBefore;
check('no frame file left in the temp folder by the steps and the capture', tempShots <= 0, `${tempShots} more scr-*.png in ${tmpdir()}`);

await call('set_play_pause', { paused: false });
await sleep(600);
check('set_play_pause false resumes it', last(await frameNumbers()) > atPause + 6 + 5, `${last(await frameNumbers())}`);

const stopped = stateIn((await call('exit_play')).text);
await sleep(500);
const after = json((await call('get_play_state')).text);
check('exit_play stops the game', stopped?.isPlaying === false && after?.isPlaying === false, JSON.stringify(after));
const notRunning = await call('set_play_pause', { paused: true });
check('pause with no game running says so', /No game is running/.test(notRunning.text), notRunning.text);

// ---- the dock ----------------------------------------------------------------------------------------------------
// Its Codex row's button, pressed as a click would: the row and the button are found by name, as the dock builds them.
const press = async (expected) => {
  const r = await call('execute', { code: `
var dock = EditorInterface.Singleton.GetBaseControl().FindChild("AkerMcpDock", true, false);
if (dock == null) return "no dock";
var row = dock.FindChild("codex", true, false);
if (row == null) return "no codex row";
var button = row.FindChild("Action", true, false) as Button;
if (button == null) return "no button";
var label = button.Text;
if (label != "${expected}") return "button says " + label;
button.EmitSignal(BaseButton.SignalName.Pressed);
var path = System.IO.Path.Combine(System.Environment.GetEnvironmentVariable("CODEX_HOME"), "config.toml");
return label + "|" + (System.IO.File.Exists(path) ? System.IO.File.ReadAllText(path) : "(no file)");` });
  // execute answers {success, returnValue, ...}: the value is the string returned.
  return json(r.text)?.returnValue ?? r.text;
};
const connected = await press('Connect');
const exeInToml = installed.replace(/\\/g, '\\\\');
check('the dock\'s Connect writes Codex\'s config, pointed at the server of the plugin\'s version',
  /^"?Connect\|/.test(connected) && connected.includes('game-engine') && (connected.includes(exeInToml) || connected.includes(installed)),
  connected);
// Another tool profile in the dock: the connected row offers Apply at once, and Disconnect again when it is put back. The
// rows were redrawn from what was read before the change, and followed it only at the next second's check. The editor
// setting is left as it was found (taken out if it was not there): it is the user's own.
const profiled = json((await call('execute', { code: `using System.Linq;
var dock = EditorInterface.Singleton.GetBaseControl().FindChild("AkerMcpDock", true, false);
if (dock == null) return "no dock";
var option = dock.FindChildren("*", "OptionButton", true, false).OfType<OptionButton>().FirstOrDefault();
if (option == null) return "no profile list";
string Label()
{
    var row = dock.FindChild("codex", true, false);
    return row == null ? "no codex row" : (row.FindChild("Action", true, false) as Button)?.Text ?? "no button";
}
var settings = EditorInterface.Singleton.GetEditorSettings();
const string setting = "aker_mcp/tool_profile";
var had = settings.HasSetting(setting);
var saved = had ? settings.GetSetting(setting) : default;
var start = option.Selected;
var other = (start + 1) % option.ItemCount;
option.Select(other);
option.EmitSignal(OptionButton.SignalName.ItemSelected, (long)other);
var changed = Label();
option.Select(start);
option.EmitSignal(OptionButton.SignalName.ItemSelected, (long)start);
var back = Label();
if (had) settings.SetSetting(setting, saved); else settings.Erase(setting);
return changed + "|" + back;` })).text)?.returnValue;
check('another tool profile turns the connected row\'s button into Apply at once, and Disconnect when put back', profiled === 'Apply|Disconnect', String(profiled));
const disconnected = await press('Disconnect');
check('and Disconnect, on the row as it is redrawn, takes the entry out', /^"?Disconnect\|/.test(disconnected) && !disconnected.includes('game-engine'),
  disconnected);

finish();
