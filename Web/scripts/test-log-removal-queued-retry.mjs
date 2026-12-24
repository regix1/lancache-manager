import assert from 'node:assert/strict';
import test from 'node:test';
import { readsSentBy } from './component-hooks.mjs';
import { inert } from './component-tree.mjs';
import { refuse } from './event-boundary.mjs';
import { mountSection } from './log-sources-section.mjs';
import { countsRow, heldTimers, inspectLogRemoval, mountLogRemoval } from './removal-managers.mjs';

const DatasourceListItem = inert('DatasourceListItem');
const LoadingState = inert('LoadingState');
const Badge = inert('Badge');

test('queued Log Removal starts no timer, keeps rows and selection, and coalesces events', async () => {
  const timers = heldTimers();
  let scheduled = 0;
  const trackedTimers = {
    setTimeout: (callback, delay) => {
      scheduled += 1;
      return timers.setTimeout(callback, delay);
    },
    clearTimeout: (id) => timers.clearTimeout(id)
  };
  const card = mountLogRemoval({
    DatasourceListItem,
    LoadingState,
    Badge,
    ...trackedTimers,
    window: trackedTimers
  });
  try {
    await card.settle();
    assert.equal(card.reads.length, 1);

    // Queued with no earlier answer schedules no timer and shows no service rows.
    await card.answer([card.reads[0]], [countsRow(true)]);
    const noPrior = inspectLogRemoval(card);
    assert.equal(noPrior.loading, false);
    assert.equal(noPrior.queuedBadge, true);
    assert.equal(noPrior.statusBadge, undefined);
    assert.equal(noPrior.serviceRows.length, 0);
    assert.equal(scheduled, 0);
    timers.fireAll();
    await card.settle();
    assert.equal(card.reads.length, 0);

    // ServiceCountsChanged starts one read that loads rows.
    const [firstCountRead] = await readsSentBy(card, () =>
      card.hub.deliver('ServiceCountsChanged', {})
    );
    assert.ok(firstCountRead);
    await card.answer([firstCountRead], [countsRow(false, 42)]);
    const loaded = inspectLogRemoval(card);
    assert.equal(loaded.queuedBadge, false);
    assert.equal(loaded.statusBadge, '42 management.logRemoval.labels.entries');
    assert.equal(loaded.serviceRows.length, 1);
    assert.equal(loaded.serviceRows[0].props.count, 42);

    // Select steam, then queue the datasource: rows and selection stay, Queued replaces the total.
    loaded.serviceRows[0].props.onSelectToggle();
    await card.settle();
    assert.equal(inspectLogRemoval(card).serviceRows[0].props.selected, true);

    const [queuedRead] = await readsSentBy(card, () =>
      card.hub.deliver('ServiceCountsChanged', {})
    );
    assert.ok(queuedRead);
    await card.answer([queuedRead], [countsRow(true)]);
    const queuedWithPrior = inspectLogRemoval(card);
    assert.equal(queuedWithPrior.loading, false);
    assert.equal(queuedWithPrior.queuedBadge, true);
    assert.equal(queuedWithPrior.statusBadge, undefined);
    assert.equal(queuedWithPrior.serviceRows.length, 1);
    assert.equal(queuedWithPrior.serviceRows[0].props.count, 42);
    assert.equal(queuedWithPrior.serviceRows[0].props.selected, true);
    assert.equal(scheduled, 0);
    timers.fireAll();
    await card.settle();
    assert.equal(card.reads.length, 0);

    // While the event's read is out, rows and selection stay visible without the scanning state.
    const [afterQueuedRead] = await readsSentBy(card, () =>
      card.hub.deliver('ServiceCountsChanged', {})
    );
    assert.ok(afterQueuedRead);
    const inFlight = inspectLogRemoval(card);
    assert.equal(inFlight.loading, false);
    assert.equal(inFlight.serviceRows.length, 1);
    assert.equal(inFlight.serviceRows[0].props.count, 42);
    assert.equal(inFlight.serviceRows[0].props.selected, true);

    // Three events arriving during that open read open no second request; one follows its answer.
    card.hub.deliver('ServiceCountsChanged', {});
    card.hub.deliver('LogRemovalComplete', {});
    card.hub.deliver('DirectoryPermissionsChanged', {});
    await card.settle();
    assert.equal(card.reads.length, 1);
    await card.answer([afterQueuedRead], [countsRow(false, 98)]);
    assert.equal(card.reads.length, 1);
    await card.answer([card.reads[0]], [countsRow(false, 99)]);
    assert.equal(card.reads.length, 0);
    const updated = inspectLogRemoval(card);
    assert.equal(updated.queuedBadge, false);
    assert.equal(updated.statusBadge, '99 management.logRemoval.labels.entries');
    assert.equal(updated.serviceRows[0].props.count, 99);
    assert.equal(updated.serviceRows[0].props.selected, true);
    assert.equal(scheduled, 0);

    // Event reaching the page before a Queued answer triggers one follow-up read.
    const [racedQueuedRead] = await readsSentBy(card, () =>
      card.hub.deliver('ServiceCountsChanged', {})
    );
    assert.ok(racedQueuedRead);
    card.hub.deliver('ServiceCountsChanged', {});
    await card.settle();
    assert.equal(card.reads.length, 1);
    await card.answer([racedQueuedRead], [countsRow(true)]);
    assert.equal(card.reads.length, 1);
    await card.answer([card.reads[0]], [countsRow(false, 123)]);
    assert.equal(card.reads.length, 0);
    assert.equal(inspectLogRemoval(card).statusBadge, '123 management.logRemoval.labels.entries');

    // Reconnect starts a new read even while one is already out, and the newer read wins.
    const [deadRead] = await readsSentBy(card, () => card.hub.deliver('ServiceCountsChanged', {}));
    assert.ok(deadRead);
    const [reconnectRead] = await readsSentBy(card, () => card.reconnect());
    assert.ok(reconnectRead);
    assert.equal(card.reads.length, 2);
    await card.answer([reconnectRead], [countsRow(false, 77)]);
    await card.answer([deadRead], [countsRow(false, 1)]);
    assert.equal(inspectLogRemoval(card).statusBadge, '77 management.logRemoval.labels.entries');

    // DirectoryPermissionsChanged during a read followed by countFailed triggers one follow-up read.
    const [failedCountRead] = await readsSentBy(card, () =>
      card.hub.deliver('ServiceCountsChanged', {})
    );
    assert.ok(failedCountRead);
    card.hub.deliver('DirectoryPermissionsChanged', {});
    await card.settle();
    assert.equal(card.reads.length, 1);
    await card.answer(
      [failedCountRead],
      [{ ...countsRow(false, 0), countFailed: true, serviceCounts: {} }]
    );
    assert.equal(card.reads.length, 1);
    await card.answer([card.reads[0]], [countsRow(false, 55)]);
    assert.equal(card.reads.length, 0);
    assert.equal(inspectLogRemoval(card).statusBadge, '55 management.logRemoval.labels.entries');

    // A counts event during a read whose count failed starts no further read.
    const [failedAloneRead] = await readsSentBy(card, () =>
      card.hub.deliver('ServiceCountsChanged', {})
    );
    assert.ok(failedAloneRead);
    card.hub.deliver('ServiceCountsChanged', {});
    await card.settle();
    await card.answer(
      [failedAloneRead],
      [{ ...countsRow(false, 0), countFailed: true, serviceCounts: {} }]
    );
    assert.equal(card.reads.length, 0);

    // DirectoryPermissionsChanged during a read followed by a rejected request triggers one follow-up read.
    const [rejectedRead] = await readsSentBy(card, () =>
      card.hub.deliver('ServiceCountsChanged', {})
    );
    assert.ok(rejectedRead);
    card.hub.deliver('DirectoryPermissionsChanged', {});
    await card.settle();
    assert.equal(card.reads.length, 1);
    await refuse(card, rejectedRead);
    assert.equal(card.reads.length, 1);
    await card.answer([card.reads[0]], [countsRow(false, 66)]);
    assert.equal(card.reads.length, 0);
    assert.equal(inspectLogRemoval(card).statusBadge, '66 management.logRemoval.labels.entries');
  } finally {
    card.unmount();
  }
});

const positionRow = (totalLinesUnknown) => [
  {
    datasource: 'default',
    position: totalLinesUnknown ? 0 : 10,
    totalLines: totalLinesUnknown ? 0 : 20,
    totalLinesUnknown,
    logPath: '/logs',
    enabled: true
  }
];

/** A later ServiceCountsChanged read that answers real positions replaces the Unknown row. */
const countsChangedShowsPositions = async (section) => {
  section.hub.deliver('ServiceCountsChanged', {});
  await section.settle();
  assert.equal(section.reads.length, 1);
  await section.answer([section.reads[0]], positionRow(false));
  assert.deepEqual(section.screen(), { skeleton: false, unknownRows: 0, positionRows: 1 });
};

test('DatasourcesInfo shows the newest positions answer, Unknown included, over an older real answer', async () => {
  // Sole request answering unknown lowers the skeleton and shows the Unknown row.
  const sole = mountSection(true);
  try {
    await sole.settle();
    await sole.answer([sole.reads[0]], positionRow(true));
    assert.deepEqual(sole.screen(), { skeleton: false, unknownRows: 1, positionRows: 0 });
  } finally {
    sole.unmount();
  }

  // Newer read answers unknown while the older real read is still in flight: the newer Unknown
  // answer is shown, and the older real answer that lands after it is dropped.
  const unknownFirst = mountSection(true);
  try {
    await unknownFirst.settle();
    unknownFirst.hub.deliver('ServiceCountsChanged', {});
    await unknownFirst.settle();
    assert.equal(unknownFirst.reads.length, 2);
    const [older, newer] = unknownFirst.reads;

    await unknownFirst.answer([newer], positionRow(true));
    assert.deepEqual(
      unknownFirst.screen(),
      { skeleton: false, unknownRows: 1, positionRows: 0 },
      'the newest read answered Unknown, but the section did not show it'
    );

    await unknownFirst.answer([older], positionRow(false));
    assert.deepEqual(
      unknownFirst.screen(),
      { skeleton: false, unknownRows: 1, positionRows: 0 },
      'an older real answer replaced the newest Unknown answer'
    );

    await countsChangedShowsPositions(unknownFirst);
  } finally {
    unknownFirst.unmount();
  }

  // Older counted read answers first while the newer read is still out: the skeleton stays up
  // until the newer read answers, and its Unknown answer is shown, not the older positions.
  const countedFirst = mountSection(true);
  try {
    await countedFirst.settle();
    countedFirst.hub.deliver('ServiceCountsChanged', {});
    await countedFirst.settle();
    assert.equal(countedFirst.reads.length, 2);
    const [older, newer] = countedFirst.reads;

    await countedFirst.answer([older], positionRow(false));
    assert.deepEqual(countedFirst.screen(), { skeleton: true, unknownRows: 0, positionRows: 0 });

    await countedFirst.answer([newer], positionRow(true));
    assert.deepEqual(
      countedFirst.screen(),
      { skeleton: false, unknownRows: 1, positionRows: 0 },
      'the newest read answered Unknown after an older real answer, but the older positions stayed'
    );

    await countsChangedShowsPositions(countedFirst);
  } finally {
    countedFirst.unmount();
  }
});

test('an Unknown Log sources row reads its positions again when a log folder answers again', async () => {
  const section = mountSection(true);
  try {
    await section.settle();
    await section.answer([section.reads[0]], positionRow(true));
    assert.deepEqual(section.screen(), { skeleton: false, unknownRows: 1, positionRows: 0 });

    // The permission monitor announces a stalled log mount answering again with this event.
    section.hub.deliver('DirectoryPermissionsChanged', {});
    await section.settle();
    assert.equal(
      section.reads.length,
      1,
      'DirectoryPermissionsChanged did not start one positions read'
    );

    await section.answer([section.reads[0]], positionRow(false));
    assert.deepEqual(section.screen(), { skeleton: false, unknownRows: 0, positionRows: 1 });
  } finally {
    section.unmount();
  }
});
