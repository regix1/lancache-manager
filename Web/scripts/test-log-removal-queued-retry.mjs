import assert from 'node:assert/strict';
import test from 'node:test';
import { elementsIn, inert } from './component-tree.mjs';
import { mountSection } from './log-sources-section.mjs';
import { countsRow, heldTimers, mountLogRemoval } from './removal-managers.mjs';

const DatasourceListItem = inert('DatasourceListItem');
const LoadingState = inert('LoadingState');
const Badge = inert('Badge');

test('a single queued Log Removal read shows the Queued row, chains one retry, and stops on counts or unmount', async () => {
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
  const inspect = () => {
    const elements = elementsIn(card.drawOnce());
    const item = elements.find((element) => element.type === DatasourceListItem);
    const queuedBadge = item?.props.statusIcons
      ? elementsIn(item.props.statusIcons).some(
          (element) => element.type === Badge && element.props.children === 'status.words.queued'
        )
      : false;
    return {
      loading: elements.some((element) => element.type === LoadingState),
      queuedBadge,
      statusBadge: item?.props.statusBadge
    };
  };
  try {
    await card.settle();
    assert.equal(card.reads.length, 1);

    await card.answer([card.reads[0]], [countsRow(true)]);
    const afterFirstQueued = inspect();
    assert.equal(afterFirstQueued.loading, false);
    assert.equal(afterFirstQueued.queuedBadge, true);
    assert.equal(afterFirstQueued.statusBadge, undefined);
    assert.equal(scheduled, 1);

    // Firing the retry starts one new read and does not arm another timer while that read is out.
    timers.fireAll();
    await card.settle();
    assert.equal(card.reads.length, 1);
    assert.equal(scheduled, 1);

    // A second queued answer arms one more chained retry after the answer arrives.
    await card.answer([card.reads[0]], [countsRow(true)]);
    assert.equal(scheduled, 2);

    // A counted answer replaces the Queued row and stops scheduling retries.
    timers.fireAll();
    await card.settle();
    assert.equal(card.reads.length, 1);
    await card.answer([card.reads[0]], [countsRow(false, 42)]);
    const afterCounted = inspect();
    assert.equal(afterCounted.loading, false);
    assert.equal(afterCounted.queuedBadge, false);
    assert.equal(afterCounted.statusBadge, '42 management.logRemoval.labels.entries');
    assert.equal(scheduled, 2);
  } finally {
    card.unmount();
  }

  // Unmounting while a queued retry timer is armed clears it cleanly.
  const unmountTimers = heldTimers();
  let unmountScheduled = 0;
  let unmountCleared = 0;
  const unmountTrackedTimers = {
    setTimeout: (callback, delay) => {
      unmountScheduled += 1;
      return unmountTimers.setTimeout(callback, delay);
    },
    clearTimeout: (id) => {
      unmountCleared += 1;
      return unmountTimers.clearTimeout(id);
    }
  };
  const unmountedCard = mountLogRemoval({
    DatasourceListItem,
    LoadingState,
    Badge,
    ...unmountTrackedTimers,
    window: unmountTrackedTimers
  });
  await unmountedCard.settle();
  await unmountedCard.answer([unmountedCard.reads[0]], [countsRow(true)]);
  assert.equal(unmountScheduled, 1);
  const clearedBeforeUnmount = unmountCleared;
  unmountedCard.unmount();
  assert.ok(unmountCleared > clearedBeforeUnmount);
  unmountTimers.fireAll();
  assert.equal(unmountedCard.reads.length, 0);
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
