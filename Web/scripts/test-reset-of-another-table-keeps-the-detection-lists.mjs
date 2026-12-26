import assert from 'node:assert/strict';
import test from 'node:test';
import { ofType } from './component-tree.mjs';
import { EMPTY, FOUND, mountDetector } from './removal-managers.mjs';
import { finishReset, signalRTypes } from './reset-readers.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * Management > Storage, open while a database reset finishes. The events of a finished reset name no
 * tables, so the page cannot tell from them that its own rows are gone. A reset of the events alone
 * leaves the games and services stored, and the page must go on listing them, whether it keeps the
 * lists or reads them again. After a reset of the detection results it must list nothing.
 */

const STORED = {
  ...FOUND,
  services: [{ service_name: 'wsus', total_size_bytes: 1, datasources: [] }],
  totalServicesDetected: 1
};
const READ = 'the first read answers';
const RESET = 'the reset finishes';

/** The names in the two lists of the drawn section. */
const listed = (section) => {
  const tree = section.drawOnce();
  return {
    games: ofType(tree, 'GamesList').flatMap(({ props }) => props.games.map((g) => g.game_name)),
    services: ofType(tree, 'ServicesList').flatMap(({ props }) =>
      props.services.map((service) => service.service_name)
    )
  };
};

test('the Storage page lists the games and services that are stored after a finished reset', async () => {
  const wrong = [];
  for (const { table, stored, expected } of [
    { table: 'Events', stored: STORED, expected: { games: ['Dota 2'], services: ['wsus'] } },
    { table: 'CachedGameDetections', stored: EMPTY, expected: { games: [], services: [] } }
  ]) {
    for (const order of ordersOf([READ, RESET])) {
      const section = mountDetector(signalRTypes);
      try {
        await section.settle();
        const [first] = section.reads;
        assert.ok(first, 'the page sent no first read');
        const steps = {
          // The server wrote this answer before the reset, also when it arrives after it.
          [READ]: () => section.answer([first], STORED),
          [RESET]: async () => {
            finishReset(section.hub);
            await section.settle();
          }
        };
        for (const step of order) await steps[step]();
        // A read the page sends for the reset, at once or from its timer, finds what is stored now.
        if (section.timerWaits()) section.timerFires();
        await section.answer([...section.reads], stored);

        const seen = JSON.stringify(listed(section));
        if (seen !== JSON.stringify(expected))
          wrong.push(`reset of ${table}, ${order.join(', then ')}: ${seen}`);
      } finally {
        section.unmount();
      }
    }
  }
  assert.deepEqual(
    wrong,
    [],
    `the page does not list what is stored after the reset:\n${wrong.join('\n')}`
  );
});
