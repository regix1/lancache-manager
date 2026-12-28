import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import { quietConsole } from './component-hooks.mjs';
import { passThrough, withStubs } from './component-tree.mjs';
import { slot } from './failure-attempt.mjs';
import { LoadingSpinner } from './markup-shape.mjs';
import { dialogAttributes, shippedProps } from './source-contracts.mjs';
import { waitFor } from './tab-page.mjs';
import { bindLifted, liftHookCallback, make, parseSource } from './transpile-module.mjs';

/**
 * The game, service and unmapped removal dialogs count what a removal would delete. When the count
 * fails, the dialog shows the failure with Retry. A Retry starts a new count, and until that start
 * answers the Retry button is drawn busy and refusing clicks, so a second click sends no second
 * start.
 *
 * Each case runs the detector's shipped count effect with the retried start held open, hands the
 * state it wrote to the shipped props of that dialog in the detector, and draws the shipped dialog
 * on the shipped Button. A busy Button is drawn `aria-disabled` and ignores its clicks while it
 * keeps keyboard focus, so the drawn `aria-disabled` is what keeps a second start from being sent.
 */

const DETECTOR = 'src/components/features/management/game-detection/GameCacheDetector.tsx';
const CACHE_DIALOG = 'src/components/modals/cache/CacheRemovalModal.tsx';
const UNMAPPED_DIALOG = 'src/components/modals/cache/UnmappedRemovalModal.tsx';

const noop = () => undefined;
const countEffect = liftHookCallback(DETECTOR, 'useEffect', 'Could not start the cache file count');
const detector = parseSource(DETECTOR);

const Button = make('src/components/ui/Button.tsx', 'Button', {
  React,
  LoadingSpinner,
  useOptionalDirectoryPermissionsContext: () => null
});

/** A shipped dialog drawn on the shipped Button, with the dialog frame and the alert passing through. */
const dialog = (file, name) =>
  make(
    file,
    name,
    withStubs(file, {
      React,
      useMemo: React.useMemo,
      useTranslation: () => ({ t: (key) => key }),
      useHeldValue: (value) => value,
      ConfirmationModal: passThrough,
      Alert: ({ action, children }) => React.createElement('div', null, action, children),
      Button,
      formatBytes: String,
      formatCount: String,
      formatPercent: (value) => `${value}%`,
      formatServiceLabel: String,
      detectionGameKey: () => null
    })
  );
const CacheRemovalModal = dialog(CACHE_DIALOG, 'CacheRemovalModal');
const UnmappedRemovalModal = dialog(UNMAPPED_DIALOG, 'UnmappedRemovalModal');

/** Every drawn `<button>` whose markup holds the Retry label. */
const retryButtons = (markup) =>
  [...markup.matchAll(/<button\b[^>]*>(?:(?!<\/button>).)*<\/button>/gs)]
    .map(([button]) => button)
    .filter((button) => button.includes('common.retry'));

/** Whether the dialog's one Retry button is drawn refusing clicks (`aria-disabled`, as busy). */
const retryDisabled = (markup) => {
  const buttons = retryButtons(markup);
  assert.equal(buttons.length, 1, `expected one Retry button in ${markup}`);
  return /^<button\b[^>]*\saria-disabled="true"/.test(buttons[0]);
};

const game = {
  game_name: 'Portal',
  cache_files_found: 4,
  total_size_bytes: 400,
  depot_ids: []
};
const service = { service_name: 'steam', cache_files_found: 4, total_size_bytes: 400 };

const dialogs = [
  {
    name: 'game',
    open: { gameToRemove: game, serviceToRemove: null, unmappedRemovalOpen: false },
    attributes: dialogAttributes(detector, 'CacheRemovalModal', 'gameToRemove'),
    Dialog: CacheRemovalModal,
    startName: 'startGameCacheFileCount'
  },
  {
    name: 'service',
    open: { gameToRemove: null, serviceToRemove: service, unmappedRemovalOpen: false },
    attributes: dialogAttributes(detector, 'CacheRemovalModal', 'serviceToRemove'),
    Dialog: CacheRemovalModal,
    startName: 'startServiceCacheFileCount'
  },
  {
    name: 'unmapped',
    open: { gameToRemove: null, serviceToRemove: null, unmappedRemovalOpen: true },
    attributes: dialogAttributes(detector, 'UnmappedRemovalModal'),
    Dialog: UnmappedRemovalModal,
    startName: 'startUnmappedCacheFileCount'
  }
];

for (const { name, open, attributes, Dialog, startName } of dialogs) {
  test(`the ${name} removal dialog draws its count Retry busy until the retried start answers`, async () => {
    // The dialog is open on a count that failed.
    const state = {
      failed: slot(true),
      stage: slot({ key: 'errors.cache.countFailed', context: {} }),
      starting: slot(false),
      files: slot(null),
      bytes: slot(null)
    };
    const drawn = () =>
      renderToStaticMarkup(
        React.createElement(
          Dialog,
          shippedProps(attributes, {
            ...open,
            setGameToRemove: noop,
            setServiceToRemove: noop,
            setUnmappedRemovalOpen: noop,
            confirmRemoval: noop,
            confirmServiceRemoval: noop,
            confirmUnmappedRemoval: noop,
            countAttempt: 1,
            setCountAttempt: noop,
            countFailed: state.failed.value,
            countFailures: 1,
            countStage: state.stage.value,
            countStarting: state.starting.value,
            cacheFileCount: state.files.value,
            cacheFileBytes: state.bytes.value,
            countedUnmappedServices: [],
            countStatusMessage: 'the count failed',
            countPercent: null,
            formattedCountExpiresAt: '',
            countResultExpired: false,
            formattedBulkCountExpiresAt: '',
            bulkCountExpired: false,
            removalConfirming: false,
            removalError: null,
            backgroundableCountId: null,
            countBackgroundBusy: false,
            keepCountInBackground: noop,
            unmappedRemoving: false,
            unmappedRemovalError: null
          })
        )
      );
    assert.equal(retryDisabled(drawn()), false, 'Retry is disabled before it was clicked');

    // Retry starts the count again; its start is held open.
    const starts = [];
    const start = Promise.withResolvers();
    const stop = bindLifted(countEffect, {
      ...open,
      bulkNeedsUnmappedCount: false,
      ApiService: {
        [startName]: (...args) => {
          starts.push(args);
          return start.promise;
        },
        getCacheFileCountStatus: () => new Promise(noop),
        stopCacheFileCount: () => Promise.resolve()
      },
      classifyGameFromCacheInfo: () => ({ kind: 'steamGame', steamAppId: 400 }),
      t: (key) => key,
      FAILED_TO_REMOVE_GAME_I18N_KEY: 'errors.removeGame',
      setCacheFileCount: state.files.set,
      setCountStage: state.stage.set,
      setCountPercent: noop,
      setCountFailed: state.failed.set,
      setCountFailures: noop,
      setCountStarting: state.starting.set,
      setCacheFileBytes: state.bytes.set,
      setCountRemovalPath: noop,
      setCountExpiryByTarget: noop,
      setBulkCountExpiresAt: noop,
      targetScopeOf: () => null,
      setCountedUnmappedServices: noop,
      setUnmappedRemovalError: noop,
      setBackgroundableCountId: noop,
      backgroundedCountRef: { current: null },
      pollCountRef: { current: null },
      COUNT_POLL_INTERVAL_MS: 5,
      COUNT_CANCEL_RETRY_MS: 60
    })();
    try {
      assert.equal(starts.length, 1);
      assert.equal(
        retryDisabled(drawn()),
        true,
        'Retry takes a second click while its start is out, which sends a second start'
      );
      assert.match(
        retryButtons(drawn())[0],
        /<svg\b/,
        'Retry shows no busy sign while its start is out'
      );

      start.reject(new Error('start refused'));
      await quietConsole(() =>
        waitFor(() => !retryDisabled(drawn()), 'Retry stays disabled after its start answered')
      );
      assert.equal(retryDisabled(drawn()), false, 'Retry stays disabled after its start answered');
    } finally {
      stop();
    }
  });
}
