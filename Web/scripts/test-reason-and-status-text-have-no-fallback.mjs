import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import ts from 'typescript';
import {
  collectNodes,
  isTranslationCall,
  location,
  parseSource,
  repository,
  unwrap
} from './source-contracts.mjs';

/**
 * A reason or status message the server sends (why disk actions are off, how far a download or log
 * pass has gone, what a cache clear or a Steam session reported, which datasource a download came
 * from) is shown as sent. It is never wrapped in a stand-in sentence (`reason ?? t('...')`,
 * `status || t('...')`): a required field is checked where it enters the app, and the label is
 * picked from what that check found. Every read of each field below, in the file that shows it, is
 * checked.
 */

// Each row is a file and the names its field goes by there, the current one first, then the name it
// had while it was wrapped in a stand-in, so putting that form back is caught too.
const FIELDS = [
  [
    'Web/src/components/features/management/cache/CorruptionManager.tsx',
    'diskObjectReason',
    'diskObjectDenialReason'
  ],
  [
    'Web/src/components/features/management/game-detection/ExpandableItemCard.tsx',
    'diskObjectDenialMessage',
    'diskObjectDenialReason'
  ],
  [
    'Web/src/components/features/management/game-detection/GameCacheDetector.tsx',
    'diskObjectDenialMessage',
    'diskObjectDenialReason'
  ],
  ['Web/src/components/initialization/steps/DepotInitStep.tsx', 'downloadStatus'],
  ['Web/src/components/initialization/steps/LogProcessingStep.tsx', 'status'],
  ['Web/src/components/features/management/theme/ThemeSlider.tsx', 'description'],
  ['Web/src/contexts/notifications/handlers.ts', 'message'],
  ['Web/src/contexts/notifications/handlers.ts', 'getErrorMessage'],
  ['Web/src/contexts/notifications/notificationRegistry.ts', 'statusMessage'],
  ['Web/src/contexts/notifications/runStore.ts', 'parkedMessage'],
  ['Web/src/components/features/downloads/RetroRow.tsx', 'datasource'],
  ['Web/src/components/features/downloads/RetroView.tsx', 'datasource']
];
const FALLBACKS = new Set([ts.SyntaxKind.BarBarToken, ts.SyntaxKind.QuestionQuestionToken]);

/** Whether `node` is the field itself: `field`, `x.field`, `x?.field`, or a call of one of those. */
function readsField(node, fields) {
  const read = unwrap(node);
  if (ts.isCallExpression(read)) return readsField(read.expression, fields);
  if (ts.isIdentifier(read)) return fields.has(read.text);
  if (ts.isPropertyAccessExpression(read)) return fields.has(read.name.text);
  // `(shown && x.field) || t(...)` and `a ?? x.field ?? t(...)`: the value that reaches the
  // fallback is the last operand.
  if (
    ts.isBinaryExpression(read) &&
    (read.operatorToken.kind === ts.SyntaxKind.AmpersandAmpersandToken ||
      FALLBACKS.has(read.operatorToken.kind))
  )
    return readsField(read.right, fields);
  return false;
}

test('no reason or status message falls back to a stand-in sentence', () => {
  const silent = [];
  const wrong = [];
  for (const [shown, ...names] of FIELDS) {
    const fields = new Set(names);
    const text = readFileSync(path.join(repository, shown), 'utf8');
    const source = parseSource(shown, text);
    const reads = collectNodes(
      source,
      (node) =>
        (ts.isIdentifier(node) && fields.has(node.text)) ||
        (ts.isPropertyAccessExpression(node) && fields.has(node.name.text))
    );
    if (!reads.length) silent.push(`${shown}: ${names.join(', ')}`);
    for (const fallback of collectNodes(
      source,
      (node) =>
        ts.isBinaryExpression(node) &&
        FALLBACKS.has(node.operatorToken.kind) &&
        readsField(node.left, fields) &&
        ts.isCallExpression(unwrap(node.right)) &&
        isTranslationCall(unwrap(node.right))
    )) {
      const line =
        text.split('\n')[source.getLineAndCharacterOfPosition(fallback.getStart(source)).line];
      wrong.push(`${location(source, fallback)}: ${line.trim()}`);
    }
  }
  assert.deepEqual(
    silent,
    [],
    `these fields are no longer read in their file, so their entries check nothing:\n${silent.join('\n')}`
  );
  assert.deepEqual(
    wrong,
    [],
    `a reason or status message falls back to a stand-in sentence where it is shown:\n${wrong.join('\n')}`
  );
});
