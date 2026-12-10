#!/usr/bin/env node
/**
 * validate-status-words.mjs
 *
 * Lint check enforcing the shared status vocabulary:
 *   1. Every checked list in Web/scripts/status-words.json stays within the allowed words.
 *   2. No status label group in en.json outside status.words defines its own text for a shared
 *      meaning or an old word for one.
 *   3. No two TypeScript status unions under Web/src repeat the same set of status values.
 *
 * Usage:
 *   node scripts/validate-status-words.mjs
 */

import { readFileSync } from 'fs';
import path, { dirname, resolve } from 'path';
import { fileURLToPath } from 'url';
import ts from 'typescript';
import {
  collectNodes,
  normalizePath,
  parseSource,
  repository,
  sourceFiles
} from './source-contracts.mjs';
import { locales } from './transpile-module.mjs';

const __dirname = dirname(fileURLToPath(import.meta.url));
const WEB_DIR = resolve(__dirname, '..');
const LIST_PATH = resolve(__dirname, 'status-words.json');
const EN_LOCALE_REL = 'src/i18n/locales/en.json';

const ALLOWED_LABEL_GROUPS = new Map([
  [
    'management.sections.statusCheck.segmentStatus',
    'Status Check segment labels use Status Check vocabulary'
  ]
]);

const WATCHED_MIXED_LABEL_GROUPS = new Set([
  'prefill.runs',
  'management.schedules.services.scheduledPrefill.config.activity',
  'management.schedules.services.scheduledPrefill.config.serviceStatus'
]);

const LEVEL_UNION_TYPES = new Set(['StatusLevel', 'BadgeVariant', 'NotificationVariant']);

const statusList = JSON.parse(readFileSync(LIST_PATH, 'utf8'));
const allowedPascal = new Set([...statusList.words, ...statusList.ownWords]);
const allowedCamel = new Set(
  [...allowedPascal].map((word) => word[0].toLowerCase() + word.slice(1))
);
const sharedWordsLower = new Set(statusList.words.map((word) => word.toLowerCase()));
const ownWordsLower = new Set(statusList.ownWords.map((word) => word.toLowerCase()));
const sharedOrOldKeys = new Set([
  ...sharedWordsLower,
  ...statusList.oldWords.map((word) => word.toLowerCase())
]);
const sharedOrOldValues = new Set([...sharedOrOldKeys, 'in progress']);
const ownWordValues = new Set([...ownWordsLower, 'needs sign-in', 'needs sign in']);
const unionStatusWords = new Set([...sharedOrOldKeys, ...ownWordsLower, 'ended']);

const violations = [];

if (statusList.checkedLists.length === 0) {
  violations.push({
    source: 'checkedLists',
    file: 'scripts/status-words.json',
    detail: 'checkedLists yielded no sources to check'
  });
}

for (const source of statusList.checkedLists) {
  const fullPath = resolve(WEB_DIR, source.file);
  const content = readFileSync(fullPath, 'utf8');
  let foundWords = [];

  if (source.kind === 'ts-union') {
    const unionMatch = new RegExp(`export\\s+type\\s+${source.symbol}\\s*=([\\s\\S]*?);`).exec(
      content
    );
    if (unionMatch) {
      const cleaned = unionMatch[1].replace(/\/\*[\s\S]*?\*\/|\/\/.*$/gm, '');
      foundWords = [...cleaned.matchAll(/['"]([^'"]+)['"]/g)].map((match) => match[1]);
    }
  } else if (source.kind === 'json-keys') {
    let current = JSON.parse(content);
    for (const segment of source.path.split('.')) {
      if (current && typeof current === 'object' && !Array.isArray(current) && segment in current) {
        current = current[segment];
      } else {
        current = null;
        break;
      }
    }
    if (current && typeof current === 'object' && !Array.isArray(current)) {
      foundWords = Object.keys(current);
    }
  } else {
    violations.push({
      source: source.name,
      file: source.file,
      detail: `unsupported checkedLists kind "${source.kind}"`
    });
    continue;
  }

  if (foundWords.length === 0) {
    violations.push({
      source: source.name,
      file: source.file,
      detail: `source "${source.name}" yielded no words`
    });
    continue;
  }

  const allowed = source.casing === 'camel' ? allowedCamel : allowedPascal;
  for (const word of foundWords) {
    if (!allowed.has(word)) {
      violations.push({
        source: source.name,
        file: source.file,
        detail: `word "${word}" is outside the allowed status words`
      });
    }
  }
}

// Check (a): en.json status label groups outside status.words must not define shared meanings.
const isLabelString = (value) =>
  typeof value === 'string' &&
  !value.includes('{{') &&
  !/[.…]$/.test(value.trim()) &&
  value.trim().length > 0 &&
  value.trim().split(/\s+/).length <= 3;

const normalizeLabel = (value) => value.trim().toLowerCase().replace(/\s+/g, ' ');

const checkedLabelPaths = new Set(
  statusList.checkedLists
    .filter((entry) => entry.kind === 'json-keys' && entry.file === EN_LOCALE_REL)
    .map((entry) => entry.path)
    .filter((dotPath) => {
      const node = dotPath.split('.').reduce((acc, part) => acc?.[part], locales.en);
      return (
        node &&
        typeof node === 'object' &&
        !Array.isArray(node) &&
        Object.values(node).every((value) => isLabelString(value))
      );
    })
);

const foundLabelGroups = [];
const walkLocale = (node, dotPath) => {
  if (!node || typeof node !== 'object' || Array.isArray(node)) return;
  const entries = Object.entries(node);
  const allLabels = entries.length > 0 && entries.every(([, value]) => isLabelString(value));
  const isPureStatusGroup =
    allLabels &&
    entries.some(([key, value]) => {
      const lowerKey = key.toLowerCase();
      const lowerValue = normalizeLabel(value);
      return (
        (ownWordsLower.has(lowerKey) && ownWordValues.has(lowerValue)) ||
        (lowerKey !== 'unknown' &&
          sharedOrOldKeys.has(lowerKey) &&
          sharedOrOldValues.has(lowerValue))
      );
    });
  const isCheckedLabelGroup = checkedLabelPaths.has(dotPath);
  const isWatchedMixed = WATCHED_MIXED_LABEL_GROUPS.has(dotPath);

  if (dotPath === 'status.words' || isCheckedLabelGroup || isPureStatusGroup || isWatchedMixed) {
    foundLabelGroups.push(dotPath);
    if (dotPath !== 'status.words' && !ALLOWED_LABEL_GROUPS.has(dotPath)) {
      for (const [key, value] of entries) {
        if (!isLabelString(value)) continue;
        const lowerKey = key.toLowerCase();
        if (!sharedOrOldKeys.has(lowerKey)) continue;
        if (isCheckedLabelGroup || sharedOrOldValues.has(normalizeLabel(value))) {
          violations.push({
            source: `label-group:${dotPath}`,
            file: EN_LOCALE_REL,
            detail: `label group "${dotPath}" defines shared/old status key "${key}" ("${value}"); read status.words.* instead`
          });
        }
      }
    }
  }

  for (const [key, value] of entries) {
    if (value && typeof value === 'object' && !Array.isArray(value)) {
      walkLocale(value, dotPath ? `${dotPath}.${key}` : key);
    }
  }
};
walkLocale(locales.en, '');

// Check (b): no two TypeScript status unions under Web/src repeat the same set of status values.
const UTILITY_TYPES = new Set(['Exclude', 'Extract']);

const isLevelUtilityUnion = (node) => {
  const parent = node.parent;
  if (!parent || !ts.isTypeReferenceNode(parent) || !parent.typeArguments?.length) return false;
  if (!UTILITY_TYPES.has(parent.typeName.getText())) return false;
  const targetType = parent.typeArguments[0];
  return ts.isTypeReferenceNode(targetType) && LEVEL_UNION_TYPES.has(targetType.typeName.getText());
};

const unionsByMemberSet = new Map();
let checkedUnionCount = 0;

for (const { file, text } of sourceFiles()) {
  if (!file.endsWith('.ts') && !file.endsWith('.tsx')) continue;
  const rel = normalizePath(path.relative(repository, file));
  const sourceFile = parseSource(rel, text);

  for (const node of collectNodes(sourceFile, ts.isUnionTypeNode)) {
    if (node.types.length < 2 || isLevelUtilityUnion(node)) continue;

    const members = [];
    let allStringLiterals = true;
    for (const branch of node.types) {
      if (ts.isLiteralTypeNode(branch) && ts.isStringLiteral(branch.literal)) {
        members.push(branch.literal.text);
      } else {
        allStringLiterals = false;
        break;
      }
    }
    if (!allStringLiterals) continue;

    const canonical = [...new Set(members.map((member) => member.toLowerCase()))].sort();
    if (canonical.length < 2) continue;
    if (!canonical.every((member) => unionStatusWords.has(member))) continue;

    checkedUnionCount++;
    const line = sourceFile.getLineAndCharacterOfPosition(node.getStart(sourceFile)).line + 1;
    const key = canonical.join('|');
    if (!unionsByMemberSet.has(key)) unionsByMemberSet.set(key, []);
    unionsByMemberSet.get(key).push({ file: rel, line, members });
  }
}

for (const [memberSet, occurrences] of unionsByMemberSet) {
  if (occurrences.length < 2) continue;
  const locations = occurrences.map((entry) => `${entry.file}:${entry.line}`).join(', ');
  violations.push({
    source: 'duplicate-status-union',
    file: occurrences[0].file,
    detail: `duplicate status union (${memberSet}) declared at ${locations}; import the shared type instead`
  });
}

console.log(
  `Status label groups found (${foundLabelGroups.length}): ${foundLabelGroups.join(', ')}`
);

if (violations.length > 0) {
  console.error(
    `\nSTATUS WORD LINT: Found ${violations.length} violation(s) against scripts/status-words.json:\n`
  );
  for (const violation of violations) {
    console.error(`  ${violation.file} (${violation.source})`);
    console.error(`    ${violation.detail}\n`);
  }
  console.error(
    'Fix: Use one of the allowed status words in Web/scripts/status-words.json, share status.words.* labels, and reuse named status union types.\n'
  );
  process.exit(1);
}

console.log(
  `Status word lint: PASS (${statusList.checkedLists.length} checked list(s), ${foundLabelGroups.length} label group(s), ${checkedUnionCount} status union(s))`
);
process.exit(0);
