#!/usr/bin/env node
/**
 * validate-status-colors.mjs
 *
 * Lint check enforcing that components do not pick a status color themselves via a conditional
 * on a status value. Every status-to-level decision lives in Web/src/utils/statusVariant.ts.
 *
 * Watches:
 *   - Badge `variant`, SectionHeaderChip `variant`
 *   - StatusDot `tone`
 *   - Alert `color`
 *   - `notification-status--*` classes
 *   - Status Check drawer classes (`status-check-glyph--*`, `status-check-tag--*`,
 *     `status-check-ribbon-segment--*`, check-icon theme colors)
 *
 * Usage:
 *   node scripts/validate-status-colors.mjs
 */

import { readFileSync } from 'node:fs';
import path from 'node:path';
import ts from 'typescript';
import {
  attributeOf,
  collectNodes,
  location,
  normalizePath,
  parseSource,
  repository,
  sourceFiles,
  tagNameOf,
  unwrap
} from './source-contracts.mjs';

const EXEMPT_FILES = new Set(['Web/src/utils/statusVariant.ts']);

const WATCHED_DRAWER_PROPS = new Map([
  ['Badge', 'variant'],
  ['SectionHeaderChip', 'variant'],
  ['StatusDot', 'tone'],
  ['Alert', 'color']
]);

const LEVEL_LITERALS = new Set([
  'error',
  'warning',
  'success',
  'info',
  'neutral',
  'waiting',
  'repairing',
  'idle',
  'running'
]);

const WATCHED_STATUS_WORDS = (() => {
  const { words, ownWords, oldWords } = JSON.parse(
    readFileSync(new URL('./status-words.json', import.meta.url), 'utf8')
  );
  const set = new Set([
    ...[...words, ...ownWords, ...oldWords].map((word) => word.toLowerCase()),
    'downloading',
    'outdated',
    'evicted',
    'loginrequired',
    'loginexpired',
    'loginfailed',
    'loggedin',
    'checking',
    'intercepted',
    'unreachable',
    'blocked',
    'resolved',
    'partial',
    'unresolved',
    'disabled',
    'unverified',
    'scanning',
    'scanned',
    'mismatched',
    'notrun',
    'bothusable',
    'httpusable',
    'httpsonlycandidate',
    'pass',
    'warn',
    'fail',
    'info',
    'neutral',
    'cantverify',
    'alldisabled',
    'all',
    'none'
  ]);
  // "active" is also used for UI tab and card view selectors (e.g. activeTab === 'active').
  set.delete('active');
  return set;
})();

const isWatchedStatusWord = (value) => WATCHED_STATUS_WORDS.has(value.toLowerCase());

const isEqualityOperator = (kind) =>
  kind === ts.SyntaxKind.EqualsEqualsEqualsToken ||
  kind === ts.SyntaxKind.EqualsEqualsToken ||
  kind === ts.SyntaxKind.ExclamationEqualsEqualsToken ||
  kind === ts.SyntaxKind.ExclamationEqualsToken;

/**
 * Returns the first matched status word literal compared directly inside `expr`, without
 * descending into nested arrow/function callbacks (such as `.some((s) => ...)`).
 */
const statusWordInCondition = (expr) => {
  let found = null;
  const visit = (node) => {
    if (found || !node) return;
    if (ts.isFunctionLike(node)) return;
    if (ts.isBinaryExpression(node) && isEqualityOperator(node.operatorToken.kind)) {
      const left = unwrap(node.left);
      const right = unwrap(node.right);
      if (ts.isStringLiteralLike(right) && isWatchedStatusWord(right.text)) {
        found = right.text;
        return;
      }
      if (ts.isStringLiteralLike(left) && isWatchedStatusWord(left.text)) {
        found = left.text;
        return;
      }
    }
    ts.forEachChild(node, visit);
  };
  visit(expr);
  return found;
};

const literalValue = (node) => node.text;

const isLevelLiteralNode = (node) => {
  const inner = unwrap(node);
  return Boolean(inner && ts.isStringLiteralLike(inner) && LEVEL_LITERALS.has(literalValue(inner)));
};

const hasLevelLiteral = (node) => {
  let found = null;
  const visit = (child) => {
    if (found || !child) return;
    if (ts.isFunctionLike(child)) return;
    if (ts.isStringLiteralLike(child)) {
      const value = literalValue(child);
      if (LEVEL_LITERALS.has(value)) {
        found = value;
        return;
      }
    }
    ts.forEachChild(child, visit);
  };
  visit(node);
  return found;
};

const WATCHED_STATUS_CLASS_RE =
  /(?:notification-status|status-check-glyph|status-check-tag)--[a-z]+|status-check-ribbon-segment--(?!pulsing\b)[a-z]+/;

const CHECK_ICON_THEME_COLOR_RE =
  /status-check-check-icon[^\n"'`]*text-\[var\(--theme-[a-z-]+\)\]|text-\[var\(--theme-[a-z-]+\)\][^\n"'`]*status-check-check-icon/;

const matchWatchedStatusClass = (value) => {
  const match = value.match(WATCHED_STATUS_CLASS_RE);
  if (match) return match[0];
  const iconColor = value.match(CHECK_ICON_THEME_COLOR_RE);
  return iconColor ? iconColor[0] : null;
};

const hasWatchedStatusClass = (node) => {
  let found = null;
  const visit = (child) => {
    if (found || !child) return;
    if (ts.isFunctionLike(child)) return;
    if (
      ts.isStringLiteralLike(child) ||
      ts.isTemplateHead(child) ||
      ts.isTemplateMiddle(child) ||
      ts.isTemplateTail(child)
    ) {
      const matched = matchWatchedStatusClass(literalValue(child));
      if (matched) {
        found = matched;
        return;
      }
    }
    ts.forEachChild(child, visit);
  };
  visit(node);
  return found;
};

const violations = [];
const record = (sourceFile, node, detail) => {
  violations.push({ at: location(sourceFile, node), detail });
};

const checkDrawerPropConditional = (sourceFile, propName, expr) => {
  const conditionals = collectNodes(expr, ts.isConditionalExpression);
  if (ts.isConditionalExpression(expr)) conditionals.unshift(expr);
  for (const conditional of conditionals) {
    const word = statusWordInCondition(conditional.condition);
    if (!word) continue;
    const picked =
      hasLevelLiteral(conditional.whenTrue) ??
      hasLevelLiteral(conditional.whenFalse) ??
      hasWatchedStatusClass(conditional.whenTrue) ??
      hasWatchedStatusClass(conditional.whenFalse);
    if (picked) {
      record(
        sourceFile,
        conditional,
        `${propName} picks "${picked}" in a conditional on status "${word}"; read Web/src/utils/statusVariant.ts instead`
      );
      return;
    }
  }
};

const checkEnclosingStatusConditional = (sourceFile, element, drawerLabel, picked) => {
  let current = element.parent;
  while (current && !ts.isFunctionLike(current)) {
    if (ts.isConditionalExpression(current) && current.condition !== element) {
      const word = statusWordInCondition(current.condition);
      if (word) {
        record(
          sourceFile,
          element,
          `${drawerLabel} picks "${picked}" inside a conditional on status "${word}"; read VARIANT_BY_STATUS instead`
        );
        return;
      }
    } else if (ts.isIfStatement(current) && current.expression !== element) {
      const word = statusWordInCondition(current.expression);
      if (word) {
        record(
          sourceFile,
          element,
          `${drawerLabel} picks "${picked}" inside an if branch on status "${word}"; read VARIANT_BY_STATUS instead`
        );
        return;
      }
    } else if (ts.isCaseClause(current)) {
      const expr = unwrap(current.expression);
      if (expr && ts.isStringLiteralLike(expr) && isWatchedStatusWord(expr.text)) {
        record(
          sourceFile,
          element,
          `${drawerLabel} picks "${picked}" inside switch case "${expr.text}"; read VARIANT_BY_STATUS instead`
        );
        return;
      }
    } else if (
      ts.isBinaryExpression(current) &&
      current.operatorToken.kind === ts.SyntaxKind.AmpersandAmpersandToken &&
      current.right === element
    ) {
      const word = statusWordInCondition(current.left);
      if (word) {
        record(
          sourceFile,
          element,
          `${drawerLabel} picks "${picked}" gated on status "${word}"; read VARIANT_BY_STATUS instead`
        );
        return;
      }
    }
    current = current.parent;
  }
};

const checkLocalStatusToneMaps = (file, sourceFile, dynamicDrawerProps) => {
  // Catch status conditionals/switches that return or build `{ tone: '<level>' }`,
  // `{ variant: '<level>' }`, `{ color: '<level>' }`, or a status-to-class map outside
  // statusVariant.ts. For `.tsx` files, check tone/variant/color keys only when a dynamic
  // watched drawer reads them in that file; for `.ts` helper files, check all three keys
  // and direct level returns inside status switches/branches.
  const isTsx = file.endsWith('.tsx');
  const activeKeys = isTsx ? dynamicDrawerProps : new Set(['tone', 'variant', 'color']);
  for (const prop of collectNodes(sourceFile, ts.isPropertyAssignment)) {
    const key = prop.name.getText(sourceFile).replace(/^['"]|['"]$/g, '');
    if (activeKeys.has(key) && isLevelLiteralNode(prop.initializer)) {
      const picked = unwrap(prop.initializer).text;
      checkEnclosingStatusConditional(sourceFile, prop, `property "${key}"`, picked);
    } else if (isWatchedStatusWord(key)) {
      const inner = unwrap(prop.initializer);
      if (inner && ts.isStringLiteralLike(inner)) {
        const clsMatch = matchWatchedStatusClass(literalValue(inner));
        if (clsMatch) {
          record(
            sourceFile,
            prop,
            `map entry "${key}" picks status class "${clsMatch}"; read Web/src/utils/statusVariant.ts instead`
          );
        }
      }
    }
  }
  if (!isTsx) {
    for (const ret of collectNodes(sourceFile, ts.isReturnStatement)) {
      if (ret.expression && isLevelLiteralNode(ret.expression)) {
        const picked = unwrap(ret.expression).text;
        checkEnclosingStatusConditional(sourceFile, ret, 'return', picked);
      }
    }
  }
};

const checkedFiles = [];

for (const { file, text } of sourceFiles()) {
  if (!file.endsWith('.ts') && !file.endsWith('.tsx')) continue;
  const rel = normalizePath(path.relative(repository, file));
  if (EXEMPT_FILES.has(rel)) continue;

  checkedFiles.push(rel);
  const sourceFile = parseSource(rel, text);
  const dynamicDrawerProps = new Set();

  // Check JSX drawers: Badge variant, StatusDot tone, Alert color, notification-status--*
  for (const element of collectNodes(
    sourceFile,
    (node) => ts.isJsxElement(node) || ts.isJsxSelfClosingElement(node)
  )) {
    const tag = tagNameOf(element);
    const propName = WATCHED_DRAWER_PROPS.get(tag);
    if (propName) {
      const attr = attributeOf(sourceFile, element, propName);
      if (attr?.initializer) {
        if (ts.isStringLiteral(attr.initializer) && LEVEL_LITERALS.has(attr.initializer.text)) {
          checkEnclosingStatusConditional(
            sourceFile,
            element,
            `<${tag} ${propName}="${attr.initializer.text}">`,
            attr.initializer.text
          );
        } else if (ts.isJsxExpression(attr.initializer) && attr.initializer.expression) {
          const expr = attr.initializer.expression;
          if (isLevelLiteralNode(expr)) {
            checkEnclosingStatusConditional(
              sourceFile,
              element,
              `<${tag} ${propName}>`,
              unwrap(expr).text
            );
          } else {
            dynamicDrawerProps.add(propName);
            checkDrawerPropConditional(sourceFile, `<${tag} ${propName}>`, expr);
          }
        }
      }
    }

    const classAttr = attributeOf(sourceFile, element, 'className');
    if (classAttr?.initializer) {
      const clsMatch = hasWatchedStatusClass(classAttr.initializer);
      if (clsMatch) {
        if (ts.isJsxExpression(classAttr.initializer) && classAttr.initializer.expression) {
          checkDrawerPropConditional(
            sourceFile,
            `${clsMatch} className`,
            classAttr.initializer.expression
          );
        }
        checkEnclosingStatusConditional(sourceFile, element, `class "${clsMatch}"`, clsMatch);
      }
    }
  }

  checkLocalStatusToneMaps(rel, sourceFile, dynamicDrawerProps);
}

if (violations.length > 0) {
  console.error(
    `\nSTATUS COLOR LINT: Found ${violations.length} violation(s) where a component picks a status color instead of reading Web/src/utils/statusVariant.ts:\n`
  );
  for (const violation of violations) {
    console.error(`  ${violation.at}`);
    console.error(`    ${violation.detail}\n`);
  }
  process.exit(1);
}

console.log(
  `Status color lint: PASS (${checkedFiles.length} file(s) checked against Web/src/utils/statusVariant.ts)`
);
process.exit(0);
