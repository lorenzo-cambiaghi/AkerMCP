// End-to-end test for v1.9.0 Blender workflow:
//   - `aker-mcp blender --background --name ...` (two parallel instances, embedded plug, auto-detected Blender)
//   - Per-call `engine` routing + multi-engine ambiguity guard on one shared MCP server
//   - Mesh QA diagnostics in `inspect`
//   - Calibrated `take_screenshot` (Standard view_transform default, render_engine, width/height, focus_object)
//   - Game-ready `export_glb` (vertex_color ACTIVE vs NONE, materials NONE, texcoords false, linear color space)
//   - `create_lod`, `export_batch` (with center_origin + manifest), `bake_textures`
//   - `.blend` `save_scene` / `open_scene` / `new_scene`
//   - `export_script` -> re-executed in a fresh `blender --background --factory-startup --python <script>`!
//
// Usage:
//   node plugs/blender/test/launcher_e2e.mjs [--server <AkerMcp.Server.dll>] [--blender <exe|4.5>]
import { spawn } from 'node:child_process';
import { createInterface } from 'node:readline';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const repo = resolve(here, '../../..');
const arg = (name) => { const i = process.argv.indexOf(name); return i > 0 ? process.argv[i + 1] : null; };
const serverDll = arg('--server') ? resolve(arg('--server')) : join(repo, 'Server', 'bin', 'Release', 'net8.0', 'AkerMcp.Server.dll');
const blenderArg = arg('--blender') || process.env.BLENDER_EXE || null;

if (!existsSync(serverDll)) { console.log(`build the server first: ${serverDll}`); process.exit(2); }

const kids = [];
let passes = 0, failures = 0;
const work = mkdtempSync(join(tmpdir(), 'aker-blender-v190-'));
const isoTmp = join(work, 'discovery');
// Keep our test discovery folder isolated from any real running Unity/Godot/Blender instances on the machine.
const testEnv = { ...process.env, TMP: isoTmp, TEMP: isoTmp, NO_PROXY: '127.0.0.1,localhost', no_proxy: '127.0.0.1,localhost' };
delete testEnv.AKER_MCP_ENGINE;

const check = (label, ok, detail) => {
  if (ok) passes++; else failures++;
  console.log(`  [${ok ? 'PASS' : 'FAIL'}] ${label}${ok || detail === undefined ? '' : `  -- ${String(detail).slice(0, 1200)}`}`);
};
const finish = () => {
  for (const k of kids.reverse()) { try { k.kill(); } catch { /* gone */ } }
  setTimeout(() => {
    try { rmSync(work, { recursive: true, force: true }); } catch { /* best effort */ }
    console.log(`\n${passes} passed, ${failures} failed`);
    process.exit(failures === 0 ? 0 : 1);
  }, 400);
};
setTimeout(() => { console.log('TIMEOUT'); failures++; finish(); }, 240_000);

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const json = (t) => { try { return JSON.parse(t); } catch { return null; } };
const readGlbJson = (filePath) => {
  const buf = readFileSync(filePath);
  if (buf.subarray(0, 4).toString('latin1') !== 'glTF') return null;
  const jsonLen = buf.readUInt32LE(12);
  return JSON.parse(buf.subarray(20, 20 + jsonLen).toString('utf8'));
};
const readPngSize = (filePath) => {
  const buf = readFileSync(filePath);
  const sig = Buffer.from([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
  if (buf.length < 24 || !buf.subarray(0, 8).equals(sig)) return null;
  return { width: buf.readUInt32BE(16), height: buf.readUInt32BE(20), bytes: buf.length };
};

const readGlbPosBounds = (filePath) => {
  const gltf = readGlbJson(filePath);
  const posIdx = gltf?.meshes?.[0]?.primitives?.[0]?.attributes?.POSITION;
  const acc = typeof posIdx === 'number' ? gltf.accessors?.[posIdx] : null;
  return acc ? { min: acc.min, max: acc.max } : null;
};

let detectedBlenderExe = null;
const startBlender = (name) => {
  const args = [serverDll, 'blender', '--background', '--name', name, '--project', work];
  if (blenderArg) args.push('--blender', blenderArg);
  const proc = spawn('dotnet', args, { stdio: ['ignore', 'pipe', 'pipe'], env: testEnv });
  kids.push(proc);
  const out = [];
  let ready = false;
  createInterface({ input: proc.stdout }).on('line', (l) => {
    out.push(l);
    const m = /^Blender:\s+(.+)$/.exec(l);
    if (m && !detectedBlenderExe) detectedBlenderExe = m[1].trim();
    if (l.includes('connected (')) ready = true;
  });
  createInterface({ input: proc.stderr }).on('line', (l) => out.push('err: ' + l));
  return { proc, out, isReady: () => ready };
};

const instA = startBlender('kit-a');
const instB = startBlender('kit-b');

const server = spawn('dotnet', [serverDll], { stdio: ['pipe', 'pipe', 'pipe'], env: { ...testEnv, AKER_MCP_PROFILE: 'full' } });
kids.push(server);
const waiting = new Map();
createInterface({ input: server.stdout }).on('line', (l) => { const m = json(l); if (m) waiting.get(m.id)?.(m); });
createInterface({ input: server.stderr }).on('line', () => {});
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

await rpc('initialize', { protocolVersion: '2025-03-26', capabilities: {}, clientInfo: { name: 'blender-v190-e2e', version: '0' } });
server.stdin.write(JSON.stringify({ jsonrpc: '2.0', method: 'notifications/initialized' }) + '\n');

// 1. Wait for both isolated Blenders to appear in engine_status
let statusObj = null;
for (let i = 0; i < 90; i++) {
  statusObj = json((await call('engine_status')).text);
  const projects = (statusObj?.available ?? []).map((x) => x.project);
  if (projects.includes('kit-a') && projects.includes('kit-b')) break;
  await sleep(500);
}
check('aker-mcp blender starts two isolated headless instances (kit-a, kit-b) with serverVersion 1.9.0',
  statusObj?.serverVersion === '1.9.0'
  && Array.isArray(statusObj?.supportedEngines) && statusObj.supportedEngines.includes('Blender')
  && (statusObj?.available ?? []).some((x) => x.project === 'kit-a')
  && (statusObj?.available ?? []).some((x) => x.project === 'kit-b'),
  JSON.stringify(statusObj) + '\nA: ' + instA.out.slice(-8).join('\n') + '\nB: ' + instB.out.slice(-8).join('\n'));
if (!(statusObj?.available ?? []).some((x) => x.project === 'kit-a')) finish();

// 2. A call without `engine`, and concurrent per-call `engine` isolation. Without it the call goes to the session's
// Blender, the one the server connected to first; if both came up before it connected to either, it has none and the
// call fails instead of guessing. Which of the two happened depends on start-up timing, so the check follows the server.
const sessionBlender = json((await call('engine_status')).text)?.connected?.project ?? null;
const amb = await call('query', { name_pattern: '*' });
check('without engine, a call goes to the session\'s Blender, or fails instead of guessing when it has none',
  sessionBlender ? !amb.error : (amb.error && amb.text.includes('Multiple engines are running')),
  `session=${sessionBlender} | ${amb.text.slice(0, 300)}`);

const [cA, cB] = await Promise.all([
  call('create', { engine: 'kit-a', type: 'Cube', name: 'TileGrass' }),
  call('create', { engine: 'kit-b', type: 'IcoSphere', name: 'TreeCrown' }),
]);
const [qA, qB] = await Promise.all([
  call('query', { engine: 'kit-a', name_pattern: '*' }),
  call('query', { engine: 'kit-b', name_pattern: '*' }),
]);
check('concurrent per-call engine routing isolates kit-a and kit-b without colliding',
  !cA.error && !cB.error
  && qA.text.includes('/TileGrass') && !qA.text.includes('/TreeCrown')
  && qB.text.includes('/TreeCrown') && !qB.text.includes('/TileGrass'),
  `${qA.text} | ${qB.text}`);

// 3. Build a soft-toon cushion tile in kit-a with bevel + subsurf + vertex color attribute + mathutils.noise displacement
const buildTile = json((await call('execute', {
  engine: 'kit-a',
  code: [
    "obj = D.objects['TileGrass']",
    "obj.location = (3.0, 4.0, 0.0)",
    "for v in obj.data.vertices:",
    "    v.co += mathutils.noise.noise_vector(v.co * 0.73 + Vector((0.11, 0.23, 0.37))) * 0.15",
    "obj.data.update()",
    "bev = obj.modifiers.new('Bevel', 'BEVEL'); bev.width = 0.2; bev.segments = 3",
    "sub = obj.modifiers.new('Subsurf', 'SUBSURF'); sub.levels = 1; sub.render_levels = 1",
    "col = obj.data.color_attributes.new('Col', 'BYTE_COLOR', 'CORNER')",
    "for item in col.data: item.color = (0.35, 0.72, 0.22, 1.0)",
    "obj.data.color_attributes.active_color = col",
    "return obj.name",
  ].join('\n'),
})).text);
check('execute builds modified mesh with vertex color attribute (using return)', buildTile?.success === true && buildTile?.returnValue === 'TileGrass', JSON.stringify(buildTile));

// 3b. Importing a module inside execute leaves NO __pycache__ behind (sys.dont_write_bytecode = True)
const modDir = join(work, 'pymod');
mkdirSync(modDir, { recursive: true });
writeFileSync(join(modDir, 'kit_helper.py'), 'VALUE = 12345\n', 'utf8');
const modImport = json((await call('execute', {
  engine: 'kit-b',
  code: `import sys\nsys.path.insert(0, ${JSON.stringify(modDir)})\nimport kit_helper\nreturn kit_helper.VALUE`,
})).text);
check('execute importing a local module leaves no __pycache__ (sys.dont_write_bytecode)',
  modImport?.success === true && String(modImport?.returnValue) === '12345' && !existsSync(join(modDir, '__pycache__')),
  `${JSON.stringify(modImport)} | pycache=${existsSync(join(modDir, '__pycache__'))}`);

const qa = await call('inspect', { engine: 'kit-a', target: '/TileGrass', include_methods: true });
check('inspect exposes game mesh QA (triangles, uv_layers, color_attributes, bounds, export_batch, create_lod, bake_textures)',
  ['"data.triangles"', '"data.uv_layers"', '"data.color_attributes"', '"bounds_min"', '"bounds_max"', '"has_unapplied_scale"', '"export_batch"', '"create_lod"', '"bake_textures"'].every((k) => qa.text.includes(k)),
  qa.text);

// 4. Calibrated take_screenshot (Standard default, Workbench/Eevee, custom size, focus_object) and setting restoration
const vtBefore = json((await call('execute', { engine: 'kit-a', code: "C.scene.view_settings.view_transform" })).text)?.returnValue;
const shotFocus = await call('take_screenshot', {
  engine: 'kit-a',
  focus_object: '/TileGrass',
  view_transform: 'Standard',
  render_engine: 'WORKBENCH',
  width: 320,
  height: 320,
});
const vtAfter = json((await call('execute', { engine: 'kit-a', code: "(C.scene.view_settings.view_transform, C.scene.render.engine, C.scene.render.resolution_x)" })).text)?.returnValue;
check('take_screenshot supports focus_object, view_transform=Standard, render_engine=WORKBENCH, width/height and restores scene settings',
  !shotFocus.error && shotFocus.images.length === 1 && vtBefore === 'AgX' && String(vtAfter).includes('AgX') && String(vtAfter).includes('BLENDER_EEVEE'),
  `${shotFocus.text} | before=${vtBefore} after=${vtAfter}`);

// 4b. take_screenshot with save_path saves full-resolution lossless PNG (not capped to 1280px, not JPEG)
await call('execute', { engine: 'kit-a', code: 'C.scene.render.resolution_x = 1600; C.scene.render.resolution_y = 900; C.scene.render.resolution_percentage = 100' });
const savedPngPath = join(work, 'shots', 'compare-full.png');
const shotSaved = await call('take_screenshot', {
  engine: 'kit-a',
  focus_object: '/TileGrass',
  render_engine: 'WORKBENCH',
  save_path: savedPngPath,
});
const pngInfo = existsSync(savedPngPath) ? readPngSize(savedPngPath) : null;
check('take_screenshot save_path writes full-resolution lossless PNG (1600x900) and still returns inline preview',
  !shotSaved.error && shotSaved.images.length === 1 && shotSaved.text.includes('Saved full-resolution PNG')
  && pngInfo?.width === 1600 && pngInfo?.height === 900,
  `${shotSaved.text} | png=${JSON.stringify(pngInfo)}`);

// 5. Game-ready export_glb: vertex_color ACTIVE (linear) vs NONE (no COLOR_0 leak!)
const glbActive = join(work, 'out', 'tile-active.glb');
const expActive = json((await call('call_method', {
  engine: 'kit-a',
  target: '/TileGrass',
  method: 'export_glb',
  args: [glbActive, { apply_modifiers: true, yup: true, normals: true, vertex_color: 'ACTIVE', materials: 'NONE', texcoords: false, center_origin: true }],
})).text)?.result;
const gltfActive = existsSync(glbActive) ? readGlbJson(glbActive) : null;
const primActive = gltfActive?.meshes?.[0]?.primitives?.[0]?.attributes ?? {};
check('export_glb ACTIVE reports linear color space and writes COLOR_0, NORMAL, no TEXCOORD_0, no materials',
  expActive?.vertex_color_space === 'linear' && 'COLOR_0' in primActive && 'NORMAL' in primActive
  && !('TEXCOORD_0' in primActive) && !(gltfActive?.materials?.length),
  JSON.stringify({ expActive, primActive, mats: gltfActive?.materials }));

const glbNone = join(work, 'out', 'tile-none.glb');
const expNone = json((await call('call_method', {
  engine: 'kit-a',
  target: '/TileGrass',
  method: 'export_glb',
  args: [glbNone, { apply_modifiers: true, vertex_color: 'NONE', materials: 'NONE', texcoords: true }],
})).text)?.result;
const gltfNone = existsSync(glbNone) ? readGlbJson(glbNone) : null;
const primNone = gltfNone?.meshes?.[0]?.primitives?.[0]?.attributes ?? {};
check('export_glb NONE suppresses COLOR_0 completely (no Blender 4.x leak)',
  expNone?.vertex_color_space === 'none' && !('COLOR_0' in primNone),
  JSON.stringify({ expNone, primNone }));

// 6. create_lod + export_batch (one file per object + manifest)
const lod = json((await call('call_method', { engine: 'kit-a', target: '/TileGrass', method: 'create_lod', args: [0.35, 'TileGrass-lod1'] })).text)?.result;
check('create_lod creates decimated LOD mesh',
  lod?.name === 'TileGrass-lod1' && lod?.lod_triangles > 0 && lod?.lod_triangles < lod?.source_triangles,
  JSON.stringify(lod));

const batchDir = join(work, 'batch');
const batch = json((await call('call_method', {
  engine: 'kit-a',
  target: '/Scene',
  method: 'export_batch',
  args: [batchDir, { pattern: 'Tile*', format: 'glb', apply_modifiers: true, vertex_color: 'ACTIVE', materials: 'NONE', center_origin: true, manifest: true }],
})).text)?.result;
check('export_batch exports matching kit meshes (one file per object + manifest)',
  batch?.count === 2 && existsSync(join(batchDir, 'TileGrass.glb')) && existsSync(join(batchDir, 'TileGrass-lod1.glb')) && existsSync(join(batchDir, 'manifest.json')),
  JSON.stringify(batch));

// 7. bake_textures (albedo sRGB + tangent normal map)
const uvPrep = json((await call('execute', {
  engine: 'kit-a',
  code: [
    "obj = D.objects['TileGrass']",
    "if not obj.data.uv_layers: obj.data.uv_layers.new(name='UVMap')",
    "mat = D.materials.new('GrassMat'); mat.use_nodes = True",
    "bsdf = next(n for n in mat.node_tree.nodes if n.type == 'BSDF_PRINCIPLED')",
    "bsdf.inputs['Base Color'].default_value = (0.3, 0.7, 0.2, 1.0)",
    "obj.data.materials.append(mat)",
    "return len(obj.data.uv_layers)",
  ].join('\n'),
})).text);
const bakeDir = join(work, 'baked');
const baked = json((await call('call_method', {
  engine: 'kit-a',
  target: '/TileGrass',
  method: 'bake_textures',
  args: [bakeDir, { maps: ['DIFFUSE', 'NORMAL'], resolution: 64, samples: 4, margin: 2 }],
})).text)?.result;
check('bake_textures bakes sRGB albedo and Non-Color tangent normal PNGs',
  uvPrep?.success === true
  && baked?.maps?.diffuse?.color_space === 'sRGB' && existsSync(baked?.maps?.diffuse?.path ?? '')
  && baked?.maps?.normal?.color_space === 'Non-Color' && existsSync(baked?.maps?.normal?.path ?? ''),
  JSON.stringify(baked));

// 8. export_script -> execute standalone in fresh `blender --background --factory-startup --python <script>`!
const scriptPath = join(work, 'rebuild_kit.py');
const exportedScript = json((await call('call_method', {
  engine: 'kit-a',
  target: '/Scene',
  method: 'export_script',
  args: [scriptPath, { seed: 42, include_exports: true }],
})).text)?.result;
const scriptSource = existsSync(scriptPath) ? readFileSync(scriptPath, 'utf8') : '';

// Blender's mathutils.noise.seed_set(0) seeds from the clock: a script seeded with 0 would not rebuild the same twice.
const zeroSeedPath = join(work, 'zero_seed.py');
const zeroSeed = await call('call_method', { engine: 'kit-a', target: '/Scene', method: 'export_script', args: [zeroSeedPath, { seed: 0 }] });
check('export_script refuses seed 0, which Blender takes as "seed from the clock", and writes no script',
  zeroSeed.error && /clock/i.test(zeroSeed.text) && !existsSync(zeroSeedPath), zeroSeed.text);
check('export_script writes standalone deterministic rebuild script (including mathutils.noise.seed_set)',
  exportedScript?.self_contained === true && exportedScript?.seed === 42
  && scriptSource.includes('mathutils.noise.seed_set(SEED)') && scriptSource.includes('sys.dont_write_bytecode = True'),
  JSON.stringify(exportedScript));

const rebuildOut = join(work, 'rebuilt-headless');
const rebuildExit = await new Promise((res) => {
  const exe = detectedBlenderExe || blenderArg || 'blender';
  const p = spawn(exe, ['--background', '--factory-startup', '--python-exit-code', '1', '--python', scriptPath, '--', rebuildOut], { stdio: ['ignore', 'pipe', 'pipe'] });
  const logs = [];
  createInterface({ input: p.stdout }).on('line', (l) => logs.push(l));
  createInterface({ input: p.stderr }).on('line', (l) => logs.push('err: ' + l));
  p.on('close', (code) => res({ code, logs }));
});
const origBounds = existsSync(join(batchDir, 'TileGrass.glb')) ? readGlbPosBounds(join(batchDir, 'TileGrass.glb')) : null;
const rebuiltBounds = existsSync(join(rebuildOut, 'TileGrass.glb')) ? readGlbPosBounds(join(rebuildOut, 'TileGrass.glb')) : null;
check('exported script rebuilds the kit from --factory-startup headless with identical mathutils.noise geometry',
  rebuildExit.code === 0
  && existsSync(join(rebuildOut, 'TileGrass.glb')) && existsSync(join(rebuildOut, 'TileGrass-lod1.glb'))
  && origBounds != null && rebuiltBounds != null
  && JSON.stringify(origBounds) === JSON.stringify(rebuiltBounds),
  `exit=${rebuildExit.code} orig=${JSON.stringify(origBounds)} rebuilt=${JSON.stringify(rebuiltBounds)}\n${rebuildExit.logs.slice(-15).join('\n')}`);

// 9. .blend scene files (save_scene, open_scene refuses delta export_script, new_scene resets clean)
const blendPath = join(work, 'kit.blend');
const saved = await call('save_scene', { engine: 'kit-a', path: blendPath });
const opened = await call('open_scene', { engine: 'kit-a', path: blendPath });
const refusedDelta = await call('call_method', { engine: 'kit-a', target: '/Scene', method: 'export_script', args: [join(work, 'delta.py')] });
const fresh = await call('new_scene', { engine: 'kit-a' });
const freshHistory = json((await call('call_method', { engine: 'kit-a', target: '/Scene', method: 'get_history' })).text)?.result;
check('scene_files: save_scene/open_scene work, open_scene guards export_script against non-standalone deltas, new_scene resets clean',
  !saved.error && existsSync(blendPath) && !opened.error
  && refusedDelta.error && refusedDelta.text.includes('--factory-startup')
  && !fresh.error && freshHistory?.self_contained === true && freshHistory?.step_count === 0,
  [saved.text, opened.text, refusedDelta.text, fresh.text, JSON.stringify(freshHistory)].join(' | '));

finish();
