import assert from 'node:assert/strict';
import test from 'node:test';
import { eventHub, heldPage, hookStore, quietConsole } from './component-hooks.mjs';
import { ofType } from './component-tree.mjs';
import { detectorOn } from './removal-managers.mjs';

/**
 * Management > Storage > Game Cache Detection, the shipped section with every read of its saved
 * results held until the test answers it.
 *
 *   - Until the page's first read answers, the section draws loading rows. "No games" and the advice
 *     to scan wait for an answer that is empty. A later refresh of an empty list draws nothing new.
 *   - A finished scan asks for the game pictures again. Another event may replace the timer of its
 *     read, so the wish stays until a read starts that takes it, and comes back when that read fails.
 */

const EMPTY = { hasCachedResults: false, games: [], services: [], unmappedServices: null };
const FOUND = {
  hasCachedResults: true,
  games: [{ game_name: 'Dota 2', total_size_bytes: 1, datasources: [] }],
  services: [],
  unmappedServices: null,
  lastDetectionTime: null,
  totalGamesDetected: 1,
  totalServicesDetected: 0
};

const mountDetector = () => {
  const { hooks, draw, unmount } = hookStore();
  const hub = eventHub();
  const counts = { pictures: 0 };
  const askForPictures = () => {
    counts.pictures += 1;
  };
  const props = { isAdmin: true, mockMode: false, refreshKey: 0 };
  let due = null;
  let page;
  const Detector = detectorOn(hooks, {
    loadCachedDetectionSnapshot: (...args) => page.held('results')(...args),
    buildLoadedResultsSummary: () => null,
    useSignalR: () => hub,
    useInvalidateImages: () => askForPictures,
    useOperationBusy: () => false,
    useCompletedRemovalPruning: () => undefined,
    useNotifications: () => ({ addNotification: () => 'n1', runs: [] }),
    // One timer, as shipped: a new schedule replaces the one that waits.
    useTimeoutCallback: () => (callback) => {
      due = callback;
    }
  });
  page = heldPage(() => draw(() => Detector(props)), unmount);
  const body = () => {
    const tree = page.drawOnce();
    const names = ['LoadingState', 'EmptyState', 'ErrorBlock', 'GamesList'];
    return names.filter((name) => ofType(tree, name).length > 0);
  };
  /** Runs the waiting timer and returns the read it sent. */
  const timerFires = () => {
    assert.ok(due, 'no read was scheduled');
    const before = page.reads.length;
    const callback = due;
    due = null;
    callback();
    assert.equal(page.reads.length, before + 1, 'the timer sent no read');
    return page.reads.at(-1);
  };
  return { ...page, hub, props, body, counts, timerFires };
};

/** A mounted section whose first read found a game. */
const loadedDetector = async () => {
  const section = mountDetector();
  await section.settle();
  await section.answer([section.reads[0]], FOUND);
  assert.equal(section.counts.pictures, 0);
  return section;
};

test('loading rows stand until the first read answers, then the empty text', async () => {
  const section = mountDetector();
  try {
    await section.settle();
    assert.deepEqual(section.body(), ['LoadingState']);
    await section.answer([section.reads[0]], EMPTY);
    assert.deepEqual(section.body(), ['EmptyState']);

    section.props.refreshKey = 1;
    await section.settle();
    assert.equal(section.reads.length, 1, 'the refresh sent no read');
    assert.deepEqual(section.body(), ['EmptyState'], 'a refresh took the empty text away');
  } finally {
    section.unmount();
  }
});

test('a first read that fails shows its error, without rows or advice to scan', async () => {
  await quietConsole(async () => {
    const section = mountDetector();
    try {
      await section.settle();
      section.reads[0].reject(new Error('disk full'));
      await section.settle();
      assert.deepEqual(section.body(), ['ErrorBlock']);
    } finally {
      section.unmount();
    }
  });
});

test('a removal right after a scan leaves one read, which asks for the pictures', async () => {
  const section = await loadedDetector();
  try {
    section.hub.deliver('GameDetectionComplete', {});
    section.hub.deliver('GameRemovalComplete', {});
    await section.answer([section.timerFires()], FOUND);
    assert.equal(section.counts.pictures, 1, 'the pictures of the scan were never asked for');

    section.hub.deliver('GameRemovalComplete', {});
    await section.answer([section.timerFires()], FOUND);
    assert.equal(section.counts.pictures, 1, 'a read without a scan asked for the pictures');
  } finally {
    section.unmount();
  }
});

test('a scan that ends while a read is out asks the next read for the pictures', async () => {
  const section = await loadedDetector();
  try {
    section.hub.deliver('GameDetectionComplete', {});
    const first = section.timerFires();
    section.hub.deliver('GameDetectionComplete', {});
    section.hub.deliver('GameRemovalComplete', {});
    await section.answer([first], FOUND);
    assert.equal(section.counts.pictures, 1);
    await section.answer([section.timerFires()], FOUND);
    assert.equal(section.counts.pictures, 2, 'the first answer took the wish of the second scan');
  } finally {
    section.unmount();
  }
});

test('a read that fails gives the wish for pictures back', async () => {
  await quietConsole(async () => {
    const section = await loadedDetector();
    try {
      section.hub.deliver('GameDetectionComplete', {});
      const failing = section.timerFires();
      section.reads.splice(section.reads.indexOf(failing), 1);
      failing.reject(new Error('disk full'));
      await section.settle();
      assert.equal(section.counts.pictures, 0);

      section.hub.deliver('GameRemovalComplete', {});
      await section.answer([section.timerFires()], FOUND);
      assert.equal(section.counts.pictures, 1, 'the failed read lost the wish');
    } finally {
      section.unmount();
    }
  });
});

for (const [name, change] of [
  ['answers', (read) => read.resolve(EMPTY)],
  ['fails', (read) => read.reject(new Error('disk full'))]
])
  test(`the rows stay while a newer read replaced the first one, until it ${name}`, async () => {
    await quietConsole(async () => {
      const section = mountDetector();
      try {
        await section.settle();
        section.hub.deliver('GameRemovalComplete', {});
        const newer = section.timerFires();
        await section.answer([section.reads[0]], FOUND);
        assert.deepEqual(section.body(), ['LoadingState'], 'the dropped answer ended the rows');
        change(newer);
        await section.settle();
        assert.deepEqual(section.body(), [name === 'answers' ? 'EmptyState' : 'ErrorBlock']);
      } finally {
        section.unmount();
      }
    });
  });

test('Retry after a failed read asks for the pictures that read owed', async () => {
  await quietConsole(async () => {
    const section = await loadedDetector();
    try {
      section.hub.deliver('GameDetectionComplete', {});
      const failing = section.timerFires();
      section.reads.splice(section.reads.indexOf(failing), 1);
      failing.reject(new Error('disk full'));
      await section.settle();

      const before = section.reads.length;
      ofType(section.drawOnce(), 'ErrorBlock')[0].props.onRetry();
      await section.settle();
      assert.equal(section.reads.length, before + 1, 'Retry sent no read');
      await section.answer([section.reads.at(-1)], FOUND);
      assert.equal(section.counts.pictures, 1, 'Retry brought the games without their pictures');
    } finally {
      section.unmount();
    }
  });
});

test('a database reset during the first read ends the rows with the empty text', async () => {
  const section = mountDetector();
  try {
    await section.settle();
    section.hub.deliver('DatabaseResetComplete', { success: true });
    await section.answer([section.reads[0]], FOUND);
    assert.deepEqual(section.body(), ['EmptyState']);
  } finally {
    section.unmount();
  }
});
