import assert from 'node:assert/strict';
import React from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import { ModalScrollLayout, withStubs } from './component-tree.mjs';
import { failedAttempt, slot } from './failure-attempt.mjs';
import { adminAnswers, makeBaseStub } from './live-refetch-harness.mjs';
import { LoadingSpinner } from './markup-shape.mjs';
import { dialogAttributes, shippedProps } from './source-contracts.mjs';
import { openTab } from './tab-page.mjs';
import {
  bindLifted,
  compileToUrl,
  declaredValue,
  liftConstArrow,
  liftHookCallback,
  make,
  moduleUrl,
  operationRunRow,
  parseSource,
  server,
  settle
} from './transpile-module.mjs';

/**
 * The shipped count effect, background handler and remove dialog of one game or service removal,
 * bound to controlled mocks, for tests of a dialog's cache-file count.
 */

const DETECTOR = 'src/components/features/management/game-detection/GameCacheDetector.tsx';
const CACHE_DIALOG = 'src/components/modals/cache/CacheRemovalModal.tsx';
const CONFIRM_DIALOG = 'src/components/common/ConfirmationModal.tsx';

export const noop = () => undefined;
export const REMOVE = 'Remove from Cache';
const countEffect = liftHookCallback(DETECTOR, 'useEffect', 'Could not start the cache file count');
const { classifyGameFromCacheInfo } = await import(
  await compileToUrl('../src/components/features/management/game-detection/gameRemovalEntity.ts', {
    '@utils/gameDetection': await compileToUrl('../src/utils/gameDetection.ts')
  })
);
const targetScopeOf = bindLifted(liftConstArrow(DETECTOR, 'targetScopeOf'), {
  classifyGameFromCacheInfo
});
const detector = parseSource(DETECTOR);

/** A finished retained cache-file count run row for browser jump and dialog tests. */
export const makeFinishedCountRow = (id, { target, targetKind, targetKey }) =>
  operationRunRow(id, {
    operationType: 'cacheFileCount',
    name: `Cache File Count (${target})`,
    target,
    status: 'completed',
    percentComplete: 100,
    message: 'signalr.cacheFileCount.ready',
    retained: true,
    targetKind,
    targetKey,
    resultExpiresAt: new Date(Date.now() + 3600_000).toISOString()
  });

/** A finished game detection: Counter-Strike 2, Fortnite and World of Warcraft, plus WSUS. */
export const cachedDetection = {
  hasCachedResults: true,
  lastDetectionTime: '2026-12-07T10:00:00Z',
  totalGamesDetected: 3,
  totalServicesDetected: 1,
  games: [
    {
      steam_app_id: 730,
      game_name: 'Counter-Strike 2',
      is_unresolved_depot: false,
      cache_files_found: 1200,
      total_size_bytes: 35 * 1024 * 1024 * 1024,
      depot_ids: [731],
      sample_urls: ['/depot/731/chunk/1'],
      datasources: ['default'],
      service: 'steam'
    },
    {
      steam_app_id: 0,
      game_name: 'Fortnite',
      is_unresolved_depot: false,
      cache_files_found: 900,
      total_size_bytes: 40 * 1024 * 1024 * 1024,
      depot_ids: [],
      sample_urls: [],
      datasources: ['default'],
      service: 'epicgames',
      epic_app_id: 'fn-epic-id'
    },
    {
      steam_app_id: 0,
      game_name: 'World of Warcraft',
      is_unresolved_depot: false,
      cache_files_found: 700,
      total_size_bytes: 45 * 1024 * 1024 * 1024,
      depot_ids: [],
      sample_urls: [],
      datasources: ['default'],
      service: 'blizzard',
      battle_net_app_id: 'wow'
    }
  ],
  services: [
    {
      service_name: 'wsus',
      cache_files_found: 300,
      total_size_bytes: 12 * 1024 * 1024 * 1024,
      sample_urls: [],
      datasources: ['default']
    }
  ]
};

/** The signed-in admin's answers for Management > Storage with `cachedDetection` listed. */
export const makeStub = ({
  canMapLogicalObjects = true,
  runs = [],
  use24HourFormat = true
} = {}) => {
  const base = {
    ...makeBaseStub(runs),
    '/api/system/config': {
      ...adminAnswers['/api/system/config'],
      dataSources: [
        {
          name: 'default',
          cachePath: '/cache',
          logsPath: '/logs',
          cacheWritable: true,
          logsWritable: true,
          enabled: true,
          canMapLogicalObjects,
          nginxReopenRequirement: 'notRequired'
        }
      ]
    },
    '/api/user-preferences': {
      ...adminAnswers['/api/user-preferences'],
      use24HourFormat
    },
    '/api/games/detect/cached': cachedDetection
  };
  for (const key of Object.keys(adminAnswers)) {
    if (key.startsWith('/api/user-preferences/session/')) {
      base[key] = { ...adminAnswers[key], use24HourFormat };
    }
  }
  return base;
};

/** The two answers that list the data sources, for `sources`, each with its own state and counts. */
export const datasourceAnswers = (sources) => ({
  '/api/system/config': {
    ...adminAnswers['/api/system/config'],
    dataSources: sources.map(({ name, layout, enabled, logsWritable, logsDiskFull }) => ({
      name,
      layout,
      cachePath: `/cache/${name}`,
      logsPath: `/logs/${name}`,
      cacheWritable: true,
      cacheDiskFull: false,
      logsWritable,
      logsDiskFull,
      enabled,
      canMapLogicalObjects: true,
      nginxReopenRequirement: 'notRequired'
    }))
  },
  '/api/logs/service-counts/by-datasource': sources.map(
    ({ name, enabled, logsWritable, logsDiskFull, countFailed, serviceCounts }) => ({
      datasource: name,
      logsPath: `/logs/${name}`,
      logsWritable,
      logsDiskFull,
      enabled,
      countFailed,
      countQueued: false,
      serviceCounts,
      unreadableLogs: []
    })
  )
});

/**
 * Management > Storage with the card `expanded` (its storage key) open, over `makeStub` and
 * `answers`; clicks the text `row` when it is not null.
 */
export const openCard = async (browser, expanded, row = null, answers = {}) => {
  const opened = await openTab(browser, {
    width: 1440,
    language: 'en',
    stored: { 'management-active-section': 'storage', [expanded]: 'true' },
    route: server({ ...makeStub(), ...answers }),
    tab: 'management',
    shown: '.management-nav-container'
  });
  if (row !== null) {
    await opened.page.getByText(row, { exact: true }).locator('visible=true').first().click();
    await opened.page.evaluate(settle);
  }
  return opened;
};

const i18nUrl = moduleUrl('export default { t: (key) => key };');
const apiErrorUrl = await compileToUrl('../src/services/apiError.ts', {
  '@utils/constants': moduleUrl('export const APP_EVENTS = { AUTH_STATE_CHANGED: "auth" };'),
  '@/i18n': i18nUrl
});
export const { ApiError } = await import(apiErrorUrl);
const { getChangeErrorMessage, getErrorMessage, isUnansweredError } = await import(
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
  ModalScrollLayout,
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
    formatPercent: (value) => `${value}%`,
    detectionGameKey: () => null
  })
);

/**
 * Builds the shipped count effect + background handler harness for one named game dialog, or for
 * the service dialog when `dialog` is `'service'`.
 */
export const createDialogHarness = (
  api,
  {
    dialog = 'game',
    runs = [],
    now = () => Date.now(),
    cancelRetryMs = 60_000,
    notifyError = noop,
    t = (key) => key
  } = {}
) => {
  const clock = { now: () => now(), parse: Date.parse };
  const useActiveExpiry = make('src/hooks/useActiveExpiry.ts', 'useActiveExpiry', {
    useState: (initial) => [initial, noop],
    useEffect: noop,
    Date: clock
  });
  const countBackgroundBusy = slot(null);
  const state = {
    game: slot(dialog === 'service' ? null : namedGame),
    service: slot(dialog === 'service' ? riotService : null),
    runs: slot(runs),
    files: slot(null),
    bytes: slot(null),
    removalPath: slot(null),
    expiryByTarget: slot({}),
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
      bulkNeedsUnmappedCount: false,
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
      setCountRemovalPath: applyUpdate(state.removalPath),
      setCountExpiryByTarget: applyUpdate(state.expiryByTarget),
      setBulkCountExpiresAt: noop,
      targetScopeOf,
      setCountStage: applyUpdate(state.stage),
      setCountPercent: noop,
      setCountFailed: applyUpdate(state.failed),
      setCountFailures: applyUpdate(state.failures),
      setCountStarting: applyUpdate(state.starting),
      setCountedUnmappedServices: noop,
      setUnmappedRemovalError: noop,
      setBackgroundableCountId: applyUpdate(state.backgroundableId),
      backgroundedCountRef,
      pollCountRef,
      COUNT_POLL_INTERVAL_MS: 60_000,
      COUNT_CANCEL_RETRY_MS: cancelRetryMs,
      isUnansweredError,
      notifyError,
      t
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
      getChangeErrorMessage,
      getErrorMessage,
      t
    });
    return handler();
  };

  const modalProps = () => {
    const expiryScope = {
      targetScopeOf,
      gameToRemove: state.game.value,
      serviceToRemove: state.service.value,
      countExpiryByTarget: state.expiryByTarget.value,
      runs: state.runs.value,
      cacheFileCount: state.files.value,
      countFailed: state.failed.value,
      useActiveExpiry,
      useFormattedDateTime: (value) => value ?? '',
      Date: clock
    };
    for (const identifier of [
      'openTargetScope',
      'openTargetKey',
      'dialogCountExpiresAt',
      'latestCardExpiresAt',
      'latestSeenExpiresAt',
      'currentCountExpiresAt',
      'formattedCountTime',
      'formattedCountExpiresAt',
      'activeEarlierCountExpiresAt',
      'lastExpiryMs',
      'countResultExpired'
    ]) {
      expiryScope[identifier] = declaredValue(DETECTOR, identifier, expiryScope);
    }
    return shippedProps(attrs, {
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
      countPercent: null,
      formattedCountExpiresAt: expiryScope.formattedCountExpiresAt,
      countResultExpired: expiryScope.countResultExpired,
      removalConfirming: false,
      removalError: state.removalError.value,
      backgroundableCountId: state.backgroundableId.value,
      countBackgroundBusy: countBackgroundBusy.value,
      keepCountInBackground: clickBackground
    });
  };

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
