import assert from 'node:assert/strict';
import test from 'node:test';
import { textsIn } from './component-tree.mjs';
import { datasource, drawLogStep } from './log-processing-step.mjs';

/**
 * The setup wizard's log step lists each datasource with the state of its cache and logs folders.
 * A person reads that state on the row itself, not only by hovering an icon: two datasources whose
 * folders differ only in state (which folder is full, which is read-only, which can be written)
 * draw different words. The tooltips are left out, since they show only on hover.
 */

const STATES = {
  'cache full, logs read-only': { cacheDiskFull: true },
  'cache read-only, logs full': { logsDiskFull: true },
  'cache writable, logs read-only': { cacheWritable: true },
  'cache read-only, logs writable': { logsWritable: true }
};

test('the log step names each folder state in words on its row', () => {
  const drawn = Object.entries(STATES).map(([state, overrides]) => [
    state,
    textsIn(drawLogStep([datasource(overrides)])).join(' | ')
  ]);
  const same = drawn.flatMap(([state, words], index) =>
    drawn
      .slice(index + 1)
      .filter(([, other]) => other === words)
      .map(([otherState]) => `${state} and ${otherState}`)
  );
  assert.deepEqual(same, [], `these rows draw the same words: ${same.join('; ')}`);
});
