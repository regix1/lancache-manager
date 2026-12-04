import assert from 'node:assert/strict';
import React from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import { withStubs } from './component-tree.mjs';
import { failedAttempt, slot } from './failure-attempt.mjs';
import { LoadingSpinner } from './markup-shape.mjs';
import { dialogAttributes, shippedProps } from './source-contracts.mjs';
import {
  bindLifted,
  compileToUrl,
  liftConstArrow,
  liftHookCallback,
  make,
  moduleUrl,
  parseSource
} from './transpile-module.mjs';

/**
 * The shipped count effect, background handler and remove dialog of one game or service removal,
 * bound to controlled mocks, for tests of a dialog's cache-file count.
 */

const DETECTOR = 'src/components/features/management/game-detection/GameCacheDetector.tsx';
const CACHE_DIALOG = 'src/components/modals/cache/CacheRemovalModal.tsx';
const CONFIRM_DIALOG = 'src/components/common/ConfirmationModal.tsx';

export const noop = () => undefined;
const countEffect = liftHookCallback(DETECTOR, 'useEffect', 'Could not start the cache file count');
const detector = parseSource(DETECTOR);

const i18nUrl = moduleUrl('export default { t: (key) => key };');
const apiErrorUrl = await compileToUrl('../src/services/apiError.ts', {
  '@utils/constants': moduleUrl('export const APP_EVENTS = { AUTH_STATE_CHANGED: "auth" };'),
  '@/i18n': i18nUrl
});
export const { ApiError } = await import(apiErrorUrl);
const { getErrorMessage } = await import(
  await compileToUrl('../src/utils/error.ts', {
    '@/i18n': i18nUrl,
    '../services/apiError': apiErrorUrl
  })
);

export const namedGame = {
  game_name: 'Valorant',
  service: 'riot',
  cache_files_found: 5,
  total_size_bytes: 500,
  depot_ids: []
};

/** The service row a service removal dialog opens on. */
const riotService = {
  service_name: 'riot',
  cache_files_found: 5,
  total_size_bytes: 500
};

const icon = ({ className }) =>
  React.createElement('svg', { className, width: 16, height: 16, 'aria-hidden': true });

const Button = make('src/components/ui/Button.tsx', 'Button', {
  React,
  LoadingSpinner,
  useOptionalDirectoryPermissionsContext: () => null
});

const Modal = ({ opened, children }) =>
  opened ? React.createElement('div', { role: 'dialog' }, children) : null;

const ConfirmationModal = make(CONFIRM_DIALOG, 'ConfirmationModal', {
  React,
  useTranslation: () => ({ t: (key) => key }),
  Modal,
  Button,
  LoadingSpinner,
  AlertTriangle: icon
});

const CacheRemovalModal = make(
  CACHE_DIALOG,
  'CacheRemovalModal',
  withStubs(CACHE_DIALOG, {
    React,
    useMemo: React.useMemo,
    useTranslation: () => ({ t: (key) => key }),
    useHeldValue: (value) => value,
    ConfirmationModal,
    Alert: ({ action, children }) => React.createElement('div', null, action, children),
    Button,
    formatBytes: String,
    formatCount: String,
    detectionGameKey: () => null
  })
);

/**
 * Builds the shipped count effect + background handler harness for one named game dialog, or for
 * the service dialog when `dialog` is `'service'`.
 */
export const createDialogHarness = (api, { dialog = 'game' } = {}) => {
  const countBackgroundBusy = slot(null);
  const state = {
    game: slot(dialog === 'service' ? null : namedGame),
    service: slot(dialog === 'service' ? riotService : null),
    files: slot(null),
    bytes: slot(null),
    stage: slot(null),
    failed: slot(false),
    failures: slot(0),
    starting: slot(false),
    backgroundableId: slot(null),
    backgroundBusy: {
      get value() {
        return modalProps().backgroundBusy;
      }
    },
    removalError: slot(null)
  };
  const backgroundedCountRef = { current: null };
  const pollCountRef = { current: null };
  const countBackgroundBusyRef = { current: null };
  const attrs = dialogAttributes(
    detector,
    'CacheRemovalModal',
    dialog === 'service' ? 'serviceToRemove' : 'gameToRemove'
  );

  const applyUpdate = (targetSlot) => (next) => {
    targetSlot.set(typeof next === 'function' ? next(targetSlot.value) : next);
  };

  const open = () =>
    bindLifted(countEffect, {
      gameToRemove: state.game.value,
      serviceToRemove: state.service.value,
      unmappedRemovalOpen: false,
      ApiService: api,
      classifyGameFromCacheInfo: () => ({
        kind: 'namedGame',
        service: 'riot',
        gameName: 'Valorant',
        gameKey: null
      }),
      FAILED_TO_REMOVE_GAME_I18N_KEY: 'management.gameDetection.failedToRemoveGame',
      setCacheFileCount: applyUpdate(state.files),
      setCacheFileBytes: applyUpdate(state.bytes),
      setCountStage: applyUpdate(state.stage),
      setCountFailed: applyUpdate(state.failed),
      setCountFailures: applyUpdate(state.failures),
      setCountStarting: applyUpdate(state.starting),
      setCountedUnmappedServices: noop,
      setUnmappedRemovalError: noop,
      setBackgroundableCountId: applyUpdate(state.backgroundableId),
      backgroundedCountRef,
      pollCountRef,
      COUNT_POLL_INTERVAL_MS: 60_000,
      COUNT_CANCEL_RETRY_MS: 60_000
    })();

  const clickBackground = () => {
    const handler = bindLifted(liftConstArrow(DETECTOR, 'keepCountInBackground'), {
      backgroundableCountId: state.backgroundableId.value,
      countBackgroundBusyRef,
      gameToRemove: state.game.value,
      serviceToRemove: state.service.value,
      setCountBackgroundBusy: applyUpdate(countBackgroundBusy),
      ApiService: api,
      backgroundedCountRef,
      setGameToRemove: applyUpdate(state.game),
      setServiceToRemove: applyUpdate(state.service),
      ApiError,
      pollCountRef,
      setRemovalError: applyUpdate(state.removalError),
      failedAttempt,
      getErrorMessage
    });
    return handler();
  };

  const modalProps = () =>
    shippedProps(attrs, {
      gameToRemove: state.game.value,
      setGameToRemove: applyUpdate(state.game),
      serviceToRemove: state.service.value,
      setServiceToRemove: applyUpdate(state.service),
      confirmRemoval: noop,
      confirmServiceRemoval: noop,
      countFailed: state.failed.value,
      countAttempt: 0,
      setCountAttempt: noop,
      countStarting: state.starting.value,
      cacheFileCount: state.files.value,
      cacheFileBytes: state.bytes.value,
      countStatusMessage: 'modals.cacheRemoval.counting',
      removalConfirming: false,
      removalError: state.removalError.value,
      backgroundableCountId: state.backgroundableId.value,
      countBackgroundBusy: countBackgroundBusy.value,
      keepCountInBackground: clickBackground
    });

  const renderFooterButtons = () => {
    const markup = renderToStaticMarkup(React.createElement(CacheRemovalModal, modalProps()));
    const actionsMatch = markup.match(
      /<div class="confirmation-modal__actions">([\s\S]*)<\/div><\/div><\/div>$/
    );
    assert.ok(actionsMatch, `expected confirmation-modal__actions in ${markup}`);
    return [...actionsMatch[1].matchAll(/<button\b[^>]*>(?:(?!<\/button>).)*<\/button>/gs)].map(
      ([button]) => button
    );
  };

  return { state, open, clickBackground, modalProps, renderFooterButtons, backgroundedCountRef };
};
