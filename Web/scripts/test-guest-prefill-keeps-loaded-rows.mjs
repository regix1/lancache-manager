import assert from 'node:assert/strict';
import test from 'node:test';
import { eventHub, hookStore, quietConsole, turn } from './component-hooks.mjs';
import { elementsIn, errorBlockOn, inert, saveBar } from './component-tree.mjs';
import { guestPane, guestProps } from './guest-pane.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { reply } from './sign-out-auth-service.mjs';

/**
 * Guest prefill permission rows stay visible when a later refresh fails after rows have loaded,
 * including unsaved edits waiting for Save. When a first load fails for only some services, the
 * error box sits above the rows that loaded and leaves out unread rows; when none loaded, the box
 * keeps its place inside HeldHeight. A row delivered by a broadcast counts as loaded.
 */

const SERVICES = ['prefill', 'epic-prefill', 'battlenet-prefill', 'riot-prefill', 'xbox-prefill'];
const SERVICE_PATHS = Object.fromEntries(
  SERVICES.map((name) => [`/api/auth/guest/${name}/config`, name])
);
const DEFAULT_PREFS_BODY = {
  useLocalTimezone: false,
  useUtcTimezone: false,
  use24HourFormat: true,
  sharpCorners: false,
  disableTooltips: false,
  showDatasourceLabels: true,
  showClientNicknames: false,
  allowedTimeFormats: ['server-24h']
};
const PREFILL_LOAD_ERROR = 'user.guest.prefill.errors.loadConfig';
const DEFAULT_PREFS_LOAD_ERROR = 'user.guest.errors.loadPreferences';

const mountGuestConfig = (handleFetch) => {
  const store = hookStore();
  const blockStore = hookStore();
  const signalR = eventHub();
  let reconnect = () => undefined;
  const HeldHeight = inert('HeldHeight');
  const PaneSection = inert('PaneSection');
  const PaneSettingRow = inert('PaneSettingRow');
  const ToggleSwitch = inert('ToggleSwitch');
  const SaveBar = inert('SaveBar');
  const Button = inert('Button');
  const ErrorBlock = errorBlockOn(blockStore.hooks, { Button });
  const Pane = guestPane(store.hooks, (key) => key, {
    HeldHeight,
    PaneSection,
    PaneSettingRow,
    ToggleSwitch,
    SaveBar,
    Button,
    ErrorBlock,
    useReconnectRefetch: (_connected, callback) => {
      reconnect = callback;
    },
    useSignalR: () => signalR,
    fetch: handleFetch
  });
  const props = guestProps({ durationHours: 6, source: 'ui', envVarValue: 6 });
  const draw = () => store.draw(() => Pane(props));
  const settle = async () => {
    for (let step = 0; step < 8; step += 1) {
      await turn();
      draw();
    }
  };
  const prefillSection = (tree) =>
    elementsIn(tree).find(
      (element) =>
        element.type === PaneSection && element.props.title === 'user.panes.sections.guestPrefill'
    );
  const serviceRowsIn = (node) =>
    elementsIn(node).filter(
      (element) =>
        typeof element.props?.className === 'string' &&
        element.props.className.startsWith('users-svc ')
    );
  const errorBlocksIn = (node) =>
    elementsIn(node).filter(
      (element) => element.type === ErrorBlock && element.props.title === PREFILL_LOAD_ERROR
    );
  const heldHeightsIn = (node) => elementsIn(node).filter((element) => element.type === HeldHeight);
  return {
    draw,
    settle,
    reconnect: () => reconnect(),
    deliver: (event, change) => signalR.deliver(event, change),
    prefillSection,
    serviceRowsIn,
    errorBlocksIn,
    heldHeightsIn,
    blockStore,
    ErrorBlock,
    ToggleSwitch,
    SaveBar,
    Button,
    unmount: () => {
      blockStore.unmount();
      store.unmount();
    }
  };
};

test('after all five guest prefill rows load, a failed reconnect read keeps rows, edit, and Save with no error box', async () => {
  await quietConsole(async () => {
    let failSteam = false;
    const mounted = mountGuestConfig(async (url) => {
      if (url === '/api/system/default-guest-preferences') return reply(200, DEFAULT_PREFS_BODY);
      if (failSteam && url === '/api/auth/guest/prefill/config') return reply(500, {});
      return reply(200, { enabledByDefault: false, durationHours: 2, maxThreadCount: null });
    });

    await mounted.settle();
    let section = mounted.prefillSection(mounted.draw());
    assert.equal(mounted.serviceRowsIn(section).length, 5, 'all five rows load first');
    assert.equal(mounted.errorBlocksIn(section).length, 0);

    // Edit the first service row so an unsaved change waits for Save.
    const firstSwitch = elementsIn(mounted.serviceRowsIn(section)[0]).find(
      (element) => element.type === mounted.ToggleSwitch
    );
    assert.ok(firstSwitch, 'first row draws a toggle switch');
    firstSwitch.props.onChange('on');
    await mounted.settle();
    assert.equal(saveBar(mounted.SaveBar, mounted.draw())?.dirty, true, 'edit lights up Save');

    // Reconnect and fail Steam's reload.
    failSteam = true;
    mounted.reconnect();
    await mounted.settle();

    section = mounted.prefillSection(mounted.draw());
    assert.equal(
      mounted.errorBlocksIn(section).length,
      0,
      'a failed reload of an already loaded row replaced all rows with an error box'
    );
    const rows = mounted.serviceRowsIn(section);
    assert.equal(rows.length, 5, 'all five rows stay visible after a failed reload');
    const steamSwitchAfter = elementsIn(rows[0]).find(
      (element) => element.type === mounted.ToggleSwitch
    );
    assert.equal(steamSwitchAfter?.props.value, 'on', 'the unsaved edit stays visible');
    assert.equal(
      saveBar(mounted.SaveBar, mounted.draw())?.dirty,
      true,
      'Save stays lit for the edit'
    );

    mounted.unmount();
  });
});
test('a first read that fails for one of five services shows the error box above the four loaded rows and omits the unread one', async () => {
  await quietConsole(async () => {
    let failXbox = true;
    const mounted = mountGuestConfig(async (url) => {
      if (url === '/api/system/default-guest-preferences') return reply(200, DEFAULT_PREFS_BODY);
      if (failXbox && url === '/api/auth/guest/xbox-prefill/config') return reply(500, {});
      return reply(200, { enabledByDefault: false, durationHours: 2, maxThreadCount: null });
    });

    await mounted.settle();
    let section = mounted.prefillSection(mounted.draw());
    assert.equal(
      mounted.heldHeightsIn(section).length,
      0,
      'partial load failure should not hide loaded rows inside HeldHeight'
    );
    const [box] = mounted.errorBlocksIn(section);
    assert.ok(box, 'the failed service shows the error box');
    const rows = mounted.serviceRowsIn(section);
    assert.equal(rows.length, 4, 'only the four loaded rows are drawn');
    assert.ok(
      rows.every((row) => !elementsIn(row).some((el) => el.props.children === 'Xbox')),
      'the unread Xbox row is left out'
    );

    // Retry succeeds for Xbox: box clears and all five rows show.
    failXbox = false;
    box.props.onRetry();
    await mounted.settle();
    section = mounted.prefillSection(mounted.draw());
    assert.equal(mounted.errorBlocksIn(section).length, 0, 'Retry clears the box');
    assert.equal(mounted.serviceRowsIn(section).length, 5, 'all five rows now show');

    mounted.unmount();
  });
});
test('when no prefill row loaded, the error box stays inside HeldHeight with no rows', async () => {
  await quietConsole(async () => {
    const mounted = mountGuestConfig(async (url) => {
      if (url === '/api/system/default-guest-preferences') return reply(200, DEFAULT_PREFS_BODY);
      return reply(500, {});
    });

    await mounted.settle();
    const section = mounted.prefillSection(mounted.draw());
    assert.equal(mounted.heldHeightsIn(section).length, 1, 'all-failed keeps HeldHeight');
    assert.equal(mounted.errorBlocksIn(section).length, 1, 'error box sits inside HeldHeight');
    assert.equal(mounted.serviceRowsIn(section).length, 0, 'no unread rows are shown');

    mounted.unmount();
  });
});
test('a service brought by a push before its first read fails counts as read', async () => {
  await quietConsole(async () => {
    const reads = new Map();
    const mounted = mountGuestConfig((url) => {
      if (url === '/api/system/default-guest-preferences') {
        return Promise.resolve(reply(200, DEFAULT_PREFS_BODY));
      }
      if (url in SERVICE_PATHS) {
        const gate = deferred();
        reads.set(url, gate);
        return gate.promise;
      }
      return Promise.resolve(reply(404, {}));
    });

    await mounted.settle();
    assert.equal(reads.size, 5, 'all five first reads are out');

    // Deliver a push for Steam before Steam's first read fails.
    mounted.deliver('GuestPrefillConfigChanged', {
      enabledByDefault: true,
      durationHours: 3,
      maxThreadCount: 4
    });
    for (const [url, gate] of reads) {
      if (url === '/api/auth/guest/prefill/config') gate.resolve(reply(500, {}));
      else
        gate.resolve(
          reply(200, { enabledByDefault: false, durationHours: 2, maxThreadCount: null })
        );
    }
    await mounted.settle();

    const section = mounted.prefillSection(mounted.draw());
    assert.equal(
      mounted.errorBlocksIn(section).length,
      0,
      'a pushed service counts as read, so its failed first GET does not show the error box'
    );
    const rows = mounted.serviceRowsIn(section);
    assert.equal(rows.length, 5, 'all five rows render including the pushed one');
    const steamSwitch = elementsIn(rows[0]).find(
      (element) => element.type === mounted.ToggleSwitch
    );
    assert.equal(steamSwitch?.props.value, 'on', 'the pushed value stays on screen');

    mounted.unmount();
  });
});
test('default guest preferences Retry error box stays busy while a newer reconnect read runs', async () => {
  await quietConsole(async () => {
    const prefsReads = [];
    const mounted = mountGuestConfig((url) => {
      if (url === '/api/system/default-guest-preferences') {
        const gate = deferred();
        prefsReads.push(gate);
        return gate.promise;
      }
      return Promise.resolve(
        reply(200, { enabledByDefault: false, durationHours: 2, maxThreadCount: null })
      );
    });

    await mounted.settle();
    prefsReads.shift().resolve(reply(500, {}));
    await mounted.settle();

    const defaultBox = () =>
      elementsIn(mounted.draw()).find(
        (element) =>
          element.type === mounted.ErrorBlock && element.props.title === DEFAULT_PREFS_LOAD_ERROR
      );
    const retryButton = () => {
      const box = defaultBox();
      if (!box) return null;
      const drawn = mounted.blockStore.draw(() => mounted.ErrorBlock(box.props));
      return elementsIn(drawn).find(
        (element) => element.type === mounted.Button && element.props.children === 'common.retry'
      )?.props;
    };

    assert.ok(retryButton(), 'failed default prefs read draws Retry');
    retryButton().onClick();
    await mounted.settle();
    assert.equal(prefsReads.length, 1, 'Retry started a read');

    // Reconnect starts a newer read while Retry's read is still out.
    mounted.reconnect();
    await mounted.settle();
    assert.equal(prefsReads.length, 2, 'reconnect started a newer read');
    const [retryRead, reconnectRead] = prefsReads.splice(0, 2);

    retryRead.resolve(reply(500, {}));
    await mounted.settle();
    assert.equal(
      retryButton()?.loading,
      true,
      'Retry must stay busy until the newer reconnect read finishes'
    );

    reconnectRead.resolve(reply(200, DEFAULT_PREFS_BODY));
    await mounted.settle();
    assert.equal(defaultBox(), undefined, 'the error box clears once the newer read succeeds');

    mounted.unmount();
  });
});

test('the error box waits for every first read to finish and clears when a push brings the last row', async () => {
  await quietConsole(async () => {
    const reads = new Map();
    const mounted = mountGuestConfig((url) => {
      if (url === '/api/system/default-guest-preferences') {
        return Promise.resolve(reply(200, DEFAULT_PREFS_BODY));
      }
      if (url in SERVICE_PATHS) {
        const gate = deferred();
        reads.set(url, gate);
        return gate.promise;
      }
      return Promise.resolve(reply(404, {}));
    });

    await mounted.settle();
    assert.equal(reads.size, 5, 'all five first reads are out');

    // Steam fails first and Epic answers while the other three reads are still out.
    reads.get('/api/auth/guest/prefill/config').resolve(reply(500, {}));
    reads
      .get('/api/auth/guest/epic-prefill/config')
      .resolve(reply(200, { enabledByDefault: true, durationHours: 2, maxThreadCount: null }));
    await mounted.settle();
    let section = mounted.prefillSection(mounted.draw());
    assert.equal(mounted.errorBlocksIn(section).length, 0, 'the box came while rows are read');
    assert.equal(mounted.serviceRowsIn(section).length, 5, 'all five rows keep their room');

    // Answer the remaining three reads: now the box stands above four loaded rows.
    for (const [url, gate] of reads) {
      if (
        url === '/api/auth/guest/prefill/config' ||
        url === '/api/auth/guest/epic-prefill/config'
      ) {
        continue;
      }
      gate.resolve(reply(200, { enabledByDefault: false, durationHours: 2, maxThreadCount: null }));
    }
    await mounted.settle();
    section = mounted.prefillSection(mounted.draw());
    assert.equal(mounted.errorBlocksIn(section).length, 1, 'the box appears once every read ended');
    assert.equal(mounted.serviceRowsIn(section).length, 4, 'four loaded rows are drawn');

    // Another admin saves Steam and the push delivers it: all five rows exist, so the box clears.
    mounted.deliver('GuestPrefillConfigChanged', {
      enabledByDefault: true,
      durationHours: 3,
      maxThreadCount: 4
    });
    await mounted.settle();
    section = mounted.prefillSection(mounted.draw());
    assert.equal(
      mounted.errorBlocksIn(section).length,
      0,
      'the box stayed after a push brought the last row'
    );
    assert.equal(mounted.serviceRowsIn(section).length, 5, 'all five rows are drawn');

    mounted.unmount();
  });
});

test('a Retry holds the card until every read of it ended', async () => {
  await quietConsole(async () => {
    const okBody = { enabledByDefault: false, durationHours: 2, maxThreadCount: null };
    let mode = 'fail-all';
    let batchReads = new Map();
    const mounted = mountGuestConfig((url) => {
      if (url === '/api/system/default-guest-preferences') {
        return Promise.resolve(reply(200, DEFAULT_PREFS_BODY));
      }
      if (url in SERVICE_PATHS) {
        if (mode === 'fail-all') return Promise.resolve(reply(500, {}));
        if (mode === 'fail-two') {
          if (
            url === '/api/auth/guest/prefill/config' ||
            url === '/api/auth/guest/epic-prefill/config'
          ) {
            return Promise.resolve(reply(500, {}));
          }
          return Promise.resolve(reply(200, okBody));
        }
        const gate = deferred();
        batchReads.set(url, gate);
        return gate.promise;
      }
      return Promise.resolve(reply(404, {}));
    });

    // 1. Fail all five first reads, click Retry, hold all five reads, answer Epic.
    await mounted.settle();
    let section = mounted.prefillSection(mounted.draw());
    assert.equal(mounted.heldHeightsIn(section).length, 1, 'all-failed keeps HeldHeight');
    const [box] = mounted.errorBlocksIn(section);
    assert.ok(box, 'all-failed draws the error box');
    assert.equal(mounted.serviceRowsIn(section).length, 0);

    mode = 'hold';
    batchReads = new Map();
    box.props.onRetry();
    await mounted.settle();
    assert.equal(batchReads.size, 5, 'Retry sent all five reads');
    batchReads.get('/api/auth/guest/epic-prefill/config').resolve(reply(200, okBody));
    await mounted.settle();
    section = mounted.prefillSection(mounted.draw());
    assert.equal(
      mounted.heldHeightsIn(section).length,
      1,
      'Retry answering Epic early must keep HeldHeight'
    );
    assert.equal(mounted.errorBlocksIn(section).length, 1, 'Retry keeps the error box');
    assert.equal(
      mounted.serviceRowsIn(section).length,
      0,
      'Retry must not show Epic before the batch ends'
    );

    // 2. Reconnect starts an overlapping batch; answering Epic again still holds the card.
    const reconnectReads = new Map();
    batchReads = reconnectReads;
    mounted.reconnect();
    await mounted.settle();
    assert.equal(reconnectReads.size, 5, 'reconnect sent all five reads');
    reconnectReads.get('/api/auth/guest/epic-prefill/config').resolve(reply(200, okBody));
    await mounted.settle();
    section = mounted.prefillSection(mounted.draw());
    assert.equal(
      mounted.heldHeightsIn(section).length,
      1,
      'reconnect during Retry must keep HeldHeight'
    );
    assert.equal(mounted.errorBlocksIn(section).length, 1, 'error box stays up');
    assert.equal(mounted.serviceRowsIn(section).length, 0, 'no row appears early');

    // 3. Answer the other four reads: box clears and all five rows show.
    for (const [url, gate] of reconnectReads) {
      if (url !== '/api/auth/guest/epic-prefill/config') gate.resolve(reply(200, okBody));
    }
    await mounted.settle();
    section = mounted.prefillSection(mounted.draw());
    assert.equal(mounted.errorBlocksIn(section).length, 0, 'all answered clears the box');
    assert.equal(mounted.serviceRowsIn(section).length, 5, 'all five rows show');
    mounted.unmount();

    // 4. Second mount: fail only Steam and Epic, Retry, answer Epic, expect box and 3 rows.
    mode = 'fail-two';
    batchReads = new Map();
    const partial = mountGuestConfig((url) => {
      if (url === '/api/system/default-guest-preferences') {
        return Promise.resolve(reply(200, DEFAULT_PREFS_BODY));
      }
      if (url in SERVICE_PATHS) {
        if (mode === 'fail-two') {
          if (
            url === '/api/auth/guest/prefill/config' ||
            url === '/api/auth/guest/epic-prefill/config'
          ) {
            return Promise.resolve(reply(500, {}));
          }
          return Promise.resolve(reply(200, okBody));
        }
        const gate = deferred();
        batchReads.set(url, gate);
        return gate.promise;
      }
      return Promise.resolve(reply(404, {}));
    });

    await partial.settle();
    let partialSection = partial.prefillSection(partial.draw());
    const [partialBox] = partial.errorBlocksIn(partialSection);
    assert.ok(partialBox, 'partial failure draws the error box');
    assert.equal(partial.serviceRowsIn(partialSection).length, 3, 'three loaded rows are drawn');

    mode = 'hold';
    batchReads = new Map();
    partialBox.props.onRetry();
    await partial.settle();
    assert.equal(batchReads.size, 5, 'partial Retry sent all five reads');
    batchReads.get('/api/auth/guest/epic-prefill/config').resolve(reply(200, okBody));
    await partial.settle();
    partialSection = partial.prefillSection(partial.draw());
    assert.equal(partial.errorBlocksIn(partialSection).length, 1, 'box stays during partial Retry');
    assert.equal(
      partial.serviceRowsIn(partialSection).length,
      3,
      'partial Retry must keep three rows until the batch ends'
    );

    for (const [url, gate] of batchReads) {
      if (url !== '/api/auth/guest/epic-prefill/config') gate.resolve(reply(200, okBody));
    }
    await partial.settle();
    partialSection = partial.prefillSection(partial.draw());
    assert.equal(partial.errorBlocksIn(partialSection).length, 0, 'partial Retry clears the box');
    assert.equal(partial.serviceRowsIn(partialSection).length, 5, 'all five rows show');
    partial.unmount();
  });
});
