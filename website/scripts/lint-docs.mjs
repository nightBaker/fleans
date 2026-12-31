// Catches Markdown that builds without an error but renders broken (#1289):
//   1. a table row after an empty line, with no header above it — renders as raw `|` text;
//   2. a table row wrapped onto a second line — the cells shift into the wrong columns;
//   3. a `\` line continuation followed by an empty line in a code fence — the command is cut in two.
// Run: npm run lint:docs
import { readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('../src/content/docs/', import.meta.url));
const isRow = (line) => /^\s*\|/.test(line);
const isDelimiter = (line) => /^\s*\|?\s*:?-+:?\s*(\|\s*:?-+:?\s*)*\|?\s*$/.test(line) && line.includes('|');

let problems = 0;
const files = readdirSync(root, { recursive: true }).filter((f) => /\.mdx?$/.test(f)).sort();
for (const file of files) {
  const lines = readFileSync(join(root, file), 'utf8').split(/\r?\n/);
  const report = (index, message) => {
    problems++;
    console.error(`${file}:${index + 1}: ${message}`);
  };
  let fence = null;
  lines.forEach((line, i) => {
    const marker = line.match(/^\s*(`{3,}|~{3,})/)?.[1];
    if (fence) {
      if (marker?.startsWith(fence)) fence = null;
      else if (/\\$/.test(line) && !lines[i + 1]?.trim()) report(i + 1, 'empty line after a `\\` continuation');
      return;
    }
    if (marker) {
      fence = marker;
      return;
    }
    const previous = lines[i - 1] ?? '';
    if (isRow(line) && !isRow(previous) && !isDelimiter(lines[i + 1] ?? '')) report(i, 'table row without a header');
    if (isRow(previous) && line.trim() && !isRow(line)) report(i, 'text directly after a table row');
  });
}

console.log(`${files.length} pages checked, ${problems} problem(s).`);
process.exitCode = problems ? 1 : 0;
