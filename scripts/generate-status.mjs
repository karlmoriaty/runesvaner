#!/usr/bin/env node
// Keeps version, package count, and test-case count in one place across README.md and docs/README.md.
// The numbers were hand-copied before and drifted (100 vs 203 vs the real source count).
//
// Usage:
//   node scripts/generate-status.mjs --write   regenerate the marked blocks
//   node scripts/generate-status.mjs --check   fail when a marked block is stale (CI)
//
// Counts come from the repository itself:
//   version      Directory.Build.props <Version>
//   packages     src/*/*.csproj with <IsPackable>true</IsPackable>
//   test cases   [Fact] attributes plus [InlineData] rows under test/ (bin/obj excluded)

import fs from 'node:fs';
import path from 'node:path';

const root = path.resolve(import.meta.dirname, '..');
const mode = process.argv[2] ?? '--check';

if (mode !== '--write' && mode !== '--check') {
  console.error('Usage: node scripts/generate-status.mjs [--write|--check]');
  process.exit(2);
}

const version = readVersion();
const packages = countPackages();
const testCases = countTestCases();

function readVersion() {
  const props = fs.readFileSync(path.join(root, 'Directory.Build.props'), 'utf8');
  const match = /<Version>([^<]+)<\/Version>/.exec(props);
  if (!match) throw new Error('Directory.Build.props has no <Version>');
  return match[1].trim();
}

function countPackages() {
  const src = path.join(root, 'src');
  let count = 0;
  for (const project of fs.readdirSync(src)) {
    const csproj = path.join(src, project, `${project}.csproj`);
    if (!fs.existsSync(csproj)) continue;
    const text = fs.readFileSync(csproj, 'utf8');
    if (/<IsPackable>\s*true\s*<\/IsPackable>/i.test(text)) count += 1;
  }
  return count;
}

function countTestCases() {
  const files = [];
  const walk = (directory) => {
    for (const entry of fs.readdirSync(directory, { withFileTypes: true })) {
      if (entry.name === 'bin' || entry.name === 'obj') continue;
      const full = path.join(directory, entry.name);
      if (entry.isDirectory()) walk(full);
      else if (entry.name.endsWith('.cs')) files.push(full);
    }
  };
  walk(path.join(root, 'test'));

  let facts = 0;
  let inlineRows = 0;
  for (const file of files) {
    const text = fs.readFileSync(file, 'utf8');
    facts += (text.match(/\[Fact(\s*\(|\])/g) ?? []).length;
    inlineRows += (text.match(/\[InlineData\(/g) ?? []).length;
  }
  return facts + inlineRows;
}

const shieldVersion = version.replaceAll('-', '--');
const shortVersion = version;

function replaceBlock(text, name, body, file) {
  const pattern = new RegExp(`(<!-- ${name}:start -->)[\\s\\S]*?(<!-- ${name}:end -->)`);
  if (!pattern.test(text)) {
    throw new Error(`${file}: missing ${name} markers`);
  }
  return text.replace(pattern, `$1\n${body}\n$2`);
}

const files = new Map();

const readme = path.join(root, 'README.md');
let readmeText = fs.readFileSync(readme, 'utf8');
readmeText = replaceBlock(
  readmeText,
  'status-badges',
  `[![Version](https://img.shields.io/badge/version-${shieldVersion}-222a33?style=flat)](#status-and-roadmap)`,
  'README.md');
readmeText = replaceBlock(
  readmeText,
  'status',
  `> **Preview** — version \`${shortVersion}\`, ${packages} packages, ${testCases} test cases. M1–M2 are complete and the M3 code scope is implemented. NuGet preview publication is deferred by the owner, so build from source for now.`,
  'README.md');
readmeText = replaceBlock(
  readmeText,
  'packages',
  `${packages} packable libraries, all targeting \`net10.0\`. The CLI and Studio are applications in this repository, not packages.`,
  'README.md');
files.set(readme, readmeText);

const docsReadme = path.join(root, 'docs', 'README.md');
let docsText = fs.readFileSync(docsReadme, 'utf8');
docsText = replaceBlock(
  docsText,
  'status',
  `> Current stage: **M1/M2 complete; M3 code scope implemented.** ${packages} NuGet packages at \`${shortVersion}\`, ${testCases} test cases, docs search, five end-to-end examples, and a compatibility matrix.`,
  'docs/README.md');
docsText = replaceBlock(
  docsText,
  'status-detail',
  `M1, M2, and the M3 code scope are implemented. The repository has ${packages} NuGet packages at\n\`${shortVersion}\`, ${testCases} test cases, Windows/Linux CI, and Windows/Linux Native AOT smoke.`,
  'docs/README.md');
files.set(docsReadme, docsText);

const summary = `version=${shortVersion} packages=${packages} testCases=${testCases}`;

if (mode === '--write') {
  for (const [file, text] of files) {
    fs.writeFileSync(file, text);
  }
  console.log(`Updated status blocks (${summary}).`);
  process.exit(0);
}

const stale = [];
for (const [file, text] of files) {
  if (fs.readFileSync(file, 'utf8') !== text) {
    stale.push(path.relative(root, file));
  }
}

if (stale.length > 0) {
  console.error(`Status blocks are stale: ${stale.join(', ')}`);
  console.error('Run: node scripts/generate-status.mjs --write');
  process.exit(1);
}

console.log(`Status blocks are current (${summary}).`);
