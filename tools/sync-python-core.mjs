// The Python plugs' shared core (plugs/python/akermcp_core) is copied into each plug as its `core` subpackage, so each
// installs as one folder (a Blender addon, an Unreal project's Content/Python). This writes the copies; with --check it
// only compares them, and fails when one differs or is missing: CI runs that, so a fix made in one copy is not lost.
//
//   node tools/sync-python-core.mjs [--check]
import { existsSync, mkdirSync, readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const repo = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const source = join(repo, 'plugs', 'python', 'akermcp_core');
const copies = [
  join(repo, 'plugs', 'blender', 'akermcp_blender', 'core'),
  join(repo, 'plugs', 'unreal', 'akermcp_unreal', 'core'),
];
const check = process.argv.includes('--check');
const text = (path) => readFileSync(path, 'utf8').replace(/\r\n/g, '\n');
const files = readdirSync(source).filter((f) => f.endsWith('.py')).sort();

let differences = 0;
let checked = 0;
for (const copy of copies) {
  if (!existsSync(dirname(copy))) {
    // A plug renamed or gone would otherwise shrink what --check checks, silently.
    differences++;
    console.log(`no plug at ${dirname(copy)}: the list in tools/sync-python-core.mjs is out of date`);
    continue;
  }
  checked++;
  const present = existsSync(copy) ? readdirSync(copy).filter((f) => f.endsWith('.py')).sort() : [];
  for (const file of files) {
    const target = join(copy, file);
    const same = existsSync(target) && text(target) === text(join(source, file));
    if (same) continue;
    differences++;
    if (check) console.log(`differs from the core: ${target}`);
    else { mkdirSync(copy, { recursive: true }); writeFileSync(target, text(join(source, file))); console.log(`wrote ${target}`); }
  }
  for (const extra of present.filter((f) => !files.includes(f))) {
    differences++;
    if (check) console.log(`not in the core: ${join(copy, extra)}`);
    else { rmSync(join(copy, extra)); console.log(`removed ${join(copy, extra)}`); }
  }
}
if (check && differences > 0) {
  console.log(`\n${differences} file(s) differ: change plugs/python/akermcp_core, then run node tools/sync-python-core.mjs`);
  process.exit(1);
}
console.log(check ? `the Python core's ${checked} copies match it (${files.length} files each)` : 'the copies are in step');
