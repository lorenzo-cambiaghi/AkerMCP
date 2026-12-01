#!/usr/bin/env node
// Checks the relative links of the README and docs/: every linked file exists, and every #anchor names a heading
// (or an explicit id) of the file it points into, slugged the way GitHub slugs them. External links are not fetched.
//
//   node tools/check-doc-links.mjs [file.md ...]     (default: README.md, todo.md, docs/*.md and plugs/*/README.md)
//
// Exit code 1 lists each broken link with its file and line.
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");

const files = process.argv.length > 2
  ? process.argv.slice(2).map((f) => path.resolve(f))
  : [path.join(root, "README.md"), path.join(root, "todo.md"), ...fs.readdirSync(path.join(root, "docs"))
      .filter((f) => f.endsWith(".md"))
      .map((f) => path.join(root, "docs", f)),
    // The plugs' own READMEs: npm and the repository's pages show them.
    ...fs.readdirSync(path.join(root, "plugs"))
      .map((p) => path.join(root, "plugs", p, "README.md"))
      .filter((f) => fs.existsSync(f))];

/** Text outside inline code spans gets `fn`; a code span is kept as it is, backticks included. */
function outsideCode(text, fn) {
  return text.split(/(`[^`]*`)/).map((part, i) => (i % 2 ? part : fn(part))).join("");
}

/** The text of a heading as GitHub renders it: code spans kept, links and emphasis reduced to their text. */
function headingText(raw) {
  return outsideCode(raw, (part) => part
    .replace(/!\[([^\]]*)\]\([^)]*\)/g, "$1")
    .replace(/\[([^\]]*)\]\([^)]*\)/g, "$1")
    .replace(/<[^>]+>/g, "")
    .replace(/[*_~]/g, (c, i, s) => (c === "_" && /\w/.test(s[i - 1] ?? "") && /\w/.test(s[i + 1] ?? "") ? c : "")))
    .trim();
}

/** GitHub's slug: lower case, punctuation dropped (letters, digits, '-', '_' and spaces kept), spaces to '-'. */
function slug(text) {
  return text
    .toLowerCase()
    .replace(/`/g, "")
    .replace(/[^\p{L}\p{N}\s_-]/gu, "")
    .replace(/\s/g, "-");
}

/** Lines outside fenced code blocks and HTML comments, with their 1-based numbers. */
function proseLines(text) {
  const out = [];
  let fence = null;
  let inComment = false;
  text.split(/\r?\n/).forEach((raw, i) => {
    let line = raw;
    if (!fence) {
      // Comments are blanked out, so a link inside one is neither checked nor counted.
      let kept = "";
      let rest = line;
      while (rest.length) {
        if (inComment) {
          const end = rest.indexOf("-->");
          if (end < 0) { rest = ""; break; }
          inComment = false;
          rest = rest.slice(end + 3);
        } else {
          const start = rest.indexOf("<!--");
          if (start < 0) { kept += rest; break; }
          kept += rest.slice(0, start);
          inComment = true;
          rest = rest.slice(start + 4);
        }
      }
      line = kept;
    }
    const m = line.match(/^\s*(`{3,}|~{3,})/);
    if (m) {
      if (!fence) fence = m[1][0];
      else if (m[1][0] === fence) fence = null;
      return;
    }
    if (!fence) out.push({ line, number: i + 1 });
  });
  return out;
}

const anchorCache = new Map();
function anchorsOf(file) {
  if (anchorCache.has(file)) return anchorCache.get(file);
  const anchors = new Set();
  const seen = new Map();
  const add = (text) => {
    const base = slug(headingText(text));
    const n = seen.get(base) ?? 0;
    seen.set(base, n + 1);
    anchors.add(n === 0 ? base : `${base}-${n}`);
  };
  let previous = "";
  for (const { line } of proseLines(fs.readFileSync(file, "utf8"))) {
    const atx = line.match(/^ {0,3}#{1,6}\s+(.*?)(?:\s+#+)?\s*$/);
    if (atx) add(atx[1]);
    // A setext heading: a line of text underlined with === or ---.
    else if (/^ {0,3}(=+|-+)\s*$/.test(line) && previous.trim() && !/^\s*([-*+]|\d+\.)\s|^\s*[|>]|^ {0,3}#/.test(previous)) add(previous.trim());
    for (const m of line.matchAll(/<a\s+(?:name|id)="([^"]+)"/g)) anchors.add(m[1]);
    for (const m of line.matchAll(/\sid="([^"]+)"/g)) anchors.add(m[1]);
    previous = line;
  }
  anchorCache.set(file, anchors);
  return anchors;
}

/**
 * Link targets on a line: every "](target)" — the outer link of a badge [![img](src)](target) as well as the image —
 * with a <bracketed path> or an optional "title" / 'title' / (title); reference definitions "[ref]: target"; and src/href
 * attributes of inline HTML.
 */
function targets(line) {
  const found = [];
  const code = line.replace(/`[^`]*`/g, (s) => " ".repeat(s.length));
  const title = String.raw`(?:\s+(?:"[^"]*"|'[^']*'|\([^)]*\)))?`;
  for (const m of code.matchAll(new RegExp(String.raw`\]\(\s*(?:<([^>]+)>|([^)\s]+))${title}\s*\)`, "g"))) found.push(m[1] ?? m[2]);
  const definition = code.match(new RegExp(String.raw`^ {0,3}\[[^\]]+\]:\s*(?:<([^>]+)>|(\S+))${title}\s*$`));
  if (definition) found.push(definition[1] ?? definition[2]);
  for (const m of code.matchAll(/\b(?:src|href)="([^"]+)"/g)) found.push(m[1]);
  return found;
}

const broken = [];
let checked = 0;
for (const file of files) {
  for (const { line, number } of proseLines(fs.readFileSync(file, "utf8"))) {
    for (const target of targets(line)) {
      if (/^[a-z][a-z0-9+.-]*:/i.test(target)) continue; // http:, https:, mailto: ...
      checked++;
      const where = `${path.relative(root, file)}:${number}`;
      const hash = target.indexOf("#");
      const rawPath = hash < 0 ? target : target.slice(0, hash);
      const anchor = hash < 0 ? "" : target.slice(hash + 1);
      let linkPath;
      try {
        linkPath = decodeURIComponent(rawPath.split("?")[0]);
      } catch {
        broken.push(`${where}  ${target}  (not a valid URL path)`);
        continue;
      }
      // "/docs/x.md" is relative to the repository on GitHub, not to the drive.
      const resolved = linkPath === "" ? file
        : linkPath.startsWith("/") ? path.join(root, linkPath)
        : path.resolve(path.dirname(file), linkPath);
      if (!fs.existsSync(resolved)) {
        broken.push(`${where}  ${target}  (no such file)`);
        continue;
      }
      if (anchor && resolved.endsWith(".md") && !anchorsOf(resolved).has(anchor.toLowerCase())) {
        broken.push(`${where}  ${target}  (no heading '#${anchor}' in ${path.relative(root, resolved)})`);
      }
    }
  }
}

if (broken.length) {
  console.error(`${broken.length} broken of ${checked} relative links:\n  ` + broken.join("\n  "));
  process.exit(1);
}
console.log(`${checked} relative links in ${files.length} files, none broken`);
