#!/usr/bin/env node
/**
 * validate-overscroll.mjs
 *
 * Lint check that restricts `overscroll-behavior: contain` (and its axis, inline-style, and
 * Tailwind forms) to overlay stylesheets and overlay components so page-flow lists always hand
 * touch scroll gestures back to the page.
 *
 * Usage:
 *   node scripts/validate-overscroll.mjs
 */

import { readFileSync, readdirSync, statSync } from 'fs';
import { basename, dirname, extname, join, resolve } from 'path';
import { fileURLToPath } from 'url';

const __dirname = dirname(fileURLToPath(import.meta.url));
const SRC_DIR = resolve(__dirname, '..', 'src');

// Overlay stylesheets and components that intentionally trap overscroll inside a dialog or popup.
const ALLOWED_FILES = new Set([
  'modals.css',
  'CustomScheduleModal.css',
  'GameSelectionModal.css',
  'SchedulesSection.css',
  'MultiSelectDropdown.tsx'
]);

const SKIP_DIRS = new Set(['node_modules', '.git']);
const CHECKED_EXTENSIONS = new Set(['.css', '.ts', '.tsx']);

const PATTERNS = [
  {
    type: 'CSS overscroll-behavior: contain',
    regex: /overscroll-behavior(?:-[xy])?\s*:\s*contain\b/
  },
  {
    type: 'inline overscrollBehavior: contain',
    regex: /overscrollBehavior(?:X|Y)?\s*:\s*['"]contain['"]/
  },
  {
    type: 'Tailwind overscroll-contain',
    regex: /\boverscroll-(?:[xy]-)?contain\b/
  }
];

function* walkDir(dir) {
  let entries;
  try {
    entries = readdirSync(dir);
  } catch {
    return;
  }
  for (const segment of entries) {
    const full = join(dir, segment);
    let stats;
    try {
      stats = statSync(full);
    } catch {
      continue;
    }
    if (stats.isDirectory()) {
      if (SKIP_DIRS.has(segment)) continue;
      yield* walkDir(full);
    } else if (stats.isFile() && CHECKED_EXTENSIONS.has(extname(full))) {
      yield full;
    }
  }
}

const violations = [];

for (const filePath of walkDir(SRC_DIR)) {
  if (ALLOWED_FILES.has(basename(filePath))) continue;

  let content;
  try {
    content = readFileSync(filePath, 'utf8');
  } catch {
    continue;
  }

  const lines = content.split('\n');
  const relPath = filePath.replace(SRC_DIR + '/', '').replace(SRC_DIR + '\\', '');

  for (let i = 0; i < lines.length; i++) {
    const line = lines[i];
    for (const pattern of PATTERNS) {
      if (pattern.regex.test(line)) {
        violations.push({
          file: relPath,
          line: i + 1,
          type: pattern.type,
          text: line.trim()
        });
      }
    }
  }
}

if (violations.length > 0) {
  console.error(
    `\nOVERSCROLL LINT: Found ${violations.length} overscroll containment rule(s) outside the overlay allow list:\n`
  );
  for (const violation of violations) {
    console.error(`  ${violation.file}:${violation.line}`);
    console.error(`    [${violation.type}]`);
    console.error(`    ${violation.text}\n`);
  }
  console.error(
    'Fix: Remove overscroll-behavior: contain from page-flow lists, or add an overlay file to ALLOWED_FILES in scripts/validate-overscroll.mjs.\n'
  );
  process.exit(1);
}

console.log(
  'Overscroll lint: PASS (overscroll containment is restricted to allowed overlay files)'
);
process.exit(0);
