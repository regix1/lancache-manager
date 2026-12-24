import assert from 'node:assert/strict';
import test from 'node:test';
import { readsSentBy } from './component-hooks.mjs';
import { elementsIn } from './component-tree.mjs';
import { refuse } from './event-boundary.mjs';
import { mountSection } from './log-sources-section.mjs';
import {
  countsRow,
  mountLogRemoval,
  readSentOn,
  spinnerIn,
  twoCountReads
} from './removal-managers.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * Management > Logs & Cache. The Log sources section sends a new read when the server announces a
 * change; the Log Removal card keeps one event read open at a time and starts another open read on
 * reconnect, so two or three reads can be out at once and end in any order. A "totals unknown" or
 * "queued" answer stands in for numbers the server could not read yet: it never hides the failure
 * of a read sent after it, and the failure of a read sent before it never hides that answer. A
 * queued Log Removal row waits for ServiceCountsChanged instead of starting a timer. Once every
 * read has ended, the Log Removal card's scanning state is down.
 *
 * Each case runs every order of its reads' endings on the shipped component, with each read held
 * until the test ends it.
 */

const knownPositions = [
  {
    datasource: 'default',
    position: 400,
    totalLines: 1000,
    logPath: '/logs/access.log',
    enabled: true,
    sourceCount: 1
  }
];
const unknownPositions = [
  {
    datasource: 'default',
    position: 0,
    totalLines: 0,
    totalLinesUnknown: true,
    logPath: '/logs/access.log',
    enabled: true,
    sourceCount: 1
  }
];
const COUNTED = [countsRow(false, 1200)];
const QUEUED = [countsRow(true)];

/** Log sources: the first positions read is still out when `event` sends a refresh. */
const firstPositionsReadOut = (event) => async (section) => ({
  older: section.reads[0],
  newer: await readSentOn(section, event)
});

/** Log sources: the first positions read answered, then two `event`s send two refreshes. */
const twoPositionsRefreshes = (event) => async (section) => {
  await section.answer([section.reads[0]], knownPositions);
  const older = await readSentOn(section, event);
  return { older, newer: await readSentOn(section, event) };
};

/** What the Log Removal card shows: its scanning state and its error box. */
const logRemovalScreen = (card) => {
  const elements = elementsIn(card.drawOnce());
  return {
    scanning: spinnerIn(elements) !== undefined,
    errorBox: elements.some((element) => element.type?.name === 'ErrorBlock')
  };
};

/**
 * Runs `steps` in every order `allowed` keeps, each on a fresh page from `mount` whose reads
 * `start` sends, and returns one line for each order after which `wrongIn` names what the page
 * shows wrongly.
 */
const ordersEndingWrong = async ({ name, mount, start, steps, allowed = () => true, wrongIn }) => {
  const wrong = [];
  let runs = 0;
  for (const order of ordersOf(Object.keys(steps)).filter(allowed)) {
    const page = mount();
    try {
      await page.settle();
      assert.equal(page.reads.length, 1, `${name}: the first read was not sent`);
      const reads = await start(page);
      for (const step of order) {
        await steps[step](reads, page);
        await page.settle();
      }
      runs += 1;
      const shown = await wrongIn(page);
      if (shown !== null) wrong.push(`${name}; ${order.join(', then ')}: ${shown}`);
    } finally {
      page.unmount();
    }
  }
  assert.ok(runs > 0, `${name}: no order ran, so this case proves nothing`);
  return wrong;
};

test('an older totals-unknown positions answer never clears the error of a newer read that failed', async () => {
  const steps = {
    'the older read answers totals unknown': ({ older }) => older.resolve(unknownPositions),
    'the newer read fails': ({ newer }, section) => refuse(section, newer)
  };
  const wrongIn = (section) =>
    section.failure() === null ? 'no error box although the newest read failed' : null;
  const wrong = [
    ...(await ordersEndingWrong({
      name: 'Log sources, first read out when counts change',
      mount: () => mountSection(true),
      start: firstPositionsReadOut('ServiceCountsChanged'),
      steps,
      wrongIn
    })),
    ...(await ordersEndingWrong({
      name: 'Log sources, two refreshes after counts change twice',
      mount: () => mountSection(true),
      start: twoPositionsRefreshes('ServiceCountsChanged'),
      steps,
      wrongIn
    }))
  ];
  assert.deepEqual(
    wrong,
    [],
    'an older totals-unknown answer cleared the newest read failure in these orders:\n' +
      wrong.join('\n')
  );
});

test('an older read that fails never hides a newer totals-unknown or queued answer', async () => {
  const positionsSteps = {
    'the newer read answers totals unknown': ({ newer }) => newer.resolve(unknownPositions),
    'the older read fails': ({ older }, section) => refuse(section, older)
  };
  const positionsWrongIn = (section) =>
    section.failure() === null ? null : 'the error box shows although the newest read answered';
  const wrong = [
    ...(await ordersEndingWrong({
      name: 'Log sources, first read out when counts change',
      mount: () => mountSection(true),
      start: firstPositionsReadOut('ServiceCountsChanged'),
      steps: positionsSteps,
      wrongIn: positionsWrongIn
    })),
    ...(await ordersEndingWrong({
      name: 'Log sources, two refreshes after counts change twice',
      mount: () => mountSection(true),
      start: twoPositionsRefreshes('ServiceCountsChanged'),
      steps: positionsSteps,
      wrongIn: positionsWrongIn
    })),
    ...(await ordersEndingWrong({
      name: 'Log Removal, two reads after a removal',
      mount: mountLogRemoval,
      start: twoCountReads,
      steps: {
        'the newer read answers queued': ({ newer }) => newer.resolve(QUEUED),
        'the older read fails': ({ older }, card) => refuse(card, older)
      },
      wrongIn: async (card) => {
        if (logRemovalScreen(card).errorBox)
          return 'the error box shows although the newest read answered queued';
        const onTimer = await readsSentBy(card, () => card.timers.fireAll());
        if (onTimer.length !== 0) return 'the queued row started a read on a timer';
        const onEvent = await readsSentBy(card, () => card.hub.deliver('ServiceCountsChanged', {}));
        return onEvent.length !== 1
          ? 'ServiceCountsChanged did not send one read for the queued row'
          : null;
      }
    }))
  ];
  assert.deepEqual(
    wrong,
    [],
    'an older failed read hid the newest read answer in these orders:\n' + wrong.join('\n')
  );
});

test('Log sources shows no error when a newer refresh answers totals unknown and an older one fails', async () => {
  const wrong = await ordersEndingWrong({
    name: 'Log sources, two refreshes after two processing runs complete',
    mount: () => mountSection(true),
    start: twoPositionsRefreshes('LogProcessingComplete'),
    steps: {
      'the newer refresh answers totals unknown': ({ newer }) => newer.resolve(unknownPositions),
      'the older refresh fails': ({ older }, section) => refuse(section, older)
    },
    wrongIn: (section) =>
      section.failure() === null
        ? null
        : 'the error box shows with the old positions although the newest refresh answered'
  });
  assert.deepEqual(
    wrong,
    [],
    'the older refresh failure was shown over the newest answer in these orders:\n' +
      wrong.join('\n')
  );
});

test('the Log Removal scanning state is down once every counts read has ended', async () => {
  const thirdEndings = {
    'answers its counts': (read) => read.resolve(COUNTED),
    'answers queued': (read) => read.resolve(QUEUED),
    fails: (read, card) => refuse(card, read)
  };
  const wrong = [];
  for (const [ending, end] of Object.entries(thirdEndings)) {
    const thirdEnds = `the third read ${ending}`;
    wrong.push(
      ...(await ordersEndingWrong({
        name: `Log Removal, third read ${ending}`,
        mount: mountLogRemoval,
        start: twoCountReads,
        steps: {
          'the newer read answers its counts': ({ newer }) => newer.resolve(COUNTED),
          'counts change again and send a third read': async (reads, card) => {
            const [third] = await readsSentBy(card, () => card.reconnect());
            assert.ok(third, 'reconnect sent no third read, so this case proves nothing');
            reads.third = third;
          },
          [thirdEnds]: (reads, card) => end(reads.third, card),
          'the older read answers its counts': ({ older }) => older.resolve(COUNTED)
        },
        allowed: (order) =>
          order.indexOf('counts change again and send a third read') < order.indexOf(thirdEnds),
        wrongIn: (card) =>
          logRemovalScreen(card).scanning
            ? 'the card still shows "scanning, may take minutes" with every read ended'
            : null
      }))
    );
  }
  assert.deepEqual(
    wrong,
    [],
    'the scanning state stayed up after every read ended in these orders:\n' + wrong.join('\n')
  );
});

test('a newer Log Removal counts read that fails shows its error whichever read ends last', async () => {
  const olderEndings = {
    'answers its counts': COUNTED,
    'answers queued': QUEUED
  };
  const wrong = [];
  for (const [ending, rows] of Object.entries(olderEndings)) {
    wrong.push(
      ...(await ordersEndingWrong({
        name: `Log Removal, older read ${ending}`,
        mount: mountLogRemoval,
        start: twoCountReads,
        steps: {
          'the newer read fails': ({ newer }, card) => refuse(card, newer),
          [`the older read ${ending}`]: ({ older }) => older.resolve(rows)
        },
        wrongIn: (card) =>
          logRemovalScreen(card).errorBox ? null : 'no error box although the newest read failed'
      }))
    );
  }
  assert.deepEqual(
    wrong,
    [],
    'the newest read failure was dropped in these orders:\n' + wrong.join('\n')
  );
});
