import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import { fragmentPassThrough } from './component-tree.mjs';
import { prefillRun } from './prefill-page.mjs';
import { appTranslator, compileToUrl, compileTree, make } from './transpile-module.mjs';

const { VARIANT_BY_STATUS } = await import(await compileToUrl('../src/utils/statusVariant.ts'));
const { shownGameName } = await import(await compileToUrl('../src/utils/shownGameName.ts'));
const { getPrefillProgressStateKey, getPrefillRunProgress, isPrefillRunActive } = await import(
  await compileTree('../src/components/features/prefill/hooks/prefillTypes.ts')
);

const icon = () => null;

const MODAL_PATH =
  'src/components/features/management/schedules/scheduled-prefill/ScheduledPrefillActivityModal.tsx';
const BASE_KEY = 'management.schedules.services.scheduledPrefill.config';

const renderModal = (language, counts) => {
  const t = appTranslator.getFixedT(language);
  const Modal = make(MODAL_PATH, 'ScheduledPrefillActivityModal', {
    React,
    useEffect: () => undefined,
    useId: React.useId,
    useRef: React.useRef,
    useState: React.useState,
    useTranslation: () => ({ t }),
    useConnectionLost: () => false,
    useReaderClock: () => ({ timezone: 'UTC', use24Hour: true }),
    ChevronDown: icon,
    Modal: ({ opened, children }) => (opened ? fragmentPassThrough({ children }) : null),
    Button: ({ children, ...props }) => React.createElement('button', props, children),
    Alert: fragmentPassThrough,
    CollapsibleRegion: fragmentPassThrough,
    CustomScrollbar: fragmentPassThrough,
    EnhancedDropdown: () => null,
    ErrorBlock: () => null,
    ProgressBar: () => null,
    LoadingSpinner: () => null,
    StatusDot: () => null,
    FormattedTimestamp: () => null,
    getPrefillProgressStateKey,
    getPrefillRunProgress,
    getPrefillRunReasonKey: () => null,
    isPrefillRunActive,
    prefillRunKey: (run) => run.runId,
    formatDurationFromSeconds: () => '1s',
    formatEtaShort: () => '1s',
    ApiService: {},
    ApiError: Error,
    getErrorMessage: String,
    formatTimestamp: () => '00:00',
    formatBytes: (bytes) => `${bytes} B`,
    formatSpeed: () => '10 B/s',
    shownGameName,
    VARIANT_BY_STATUS,
    SCHEDULED_PREFILL_SERVICE_RUN_ORDER: ['steam'],
    SCHEDULED_PREFILL_PLATFORM_UI: {
      steam: { icon, rowClassName: 'row-steam' }
    },
    getPersistentServiceId: () => 'steam'
  });

  const run = prefillRun(
    { startedAt: '2026-12-27T00:00:00Z', totalApps: 4, bytesTransferred: 0, ...counts },
    {
      state: 'downloading',
      currentAppId: '40',
      currentAppName: 'Game 40',
      percentComplete: 0,
      bytesDownloaded: 0,
      totalBytes: 1000,
      bytesPerSecond: 100
    },
    {
      runId: 'run-activity-1',
      scheduleName: 'Nightly',
      options: {
        selection: 'selected',
        appIds: ['10', '20', '30', '40'],
        operatingSystems: ['windows'],
        maxConcurrency: 4
      },
      autoConcurrencyCap: null,
      currentMaxConcurrency: 4
    }
  );

  return {
    t,
    html: renderToStaticMarkup(
      React.createElement(Modal, {
        opened: true,
        disabled: false,
        onClose: () => undefined,
        containers: {
          persistentContainers: [],
          persistentError: null,
          containersByServiceKey: new Map([['steam', { maxConcurrentRuns: 1, runs: [run] }]]),
          cancelingRunIds: [],
          runErrors: {},
          loadPersistentContainers: async () => null
        }
      })
    )
  };
};

for (const language of ['en', 'zh']) {
  test(`ScheduledPrefillActivityModal counts skipped and canceled apps in game-of label (${language})`, () => {
    const { t, html } = renderModal(language, {
      totalApps: 4,
      completedApps: 1,
      skippedApps: 1,
      canceledApps: 1
    });
    const expected = t(`${BASE_KEY}.activity.gameOf`, { current: 4, total: 4 });
    const stale = t(`${BASE_KEY}.activity.gameOf`, { current: 2, total: 4 });
    assert.ok(!html.includes(stale), `expected not to find "${stale}" in modal output`);
    assert.ok(html.includes(expected), `expected "${expected}" in modal output`);
  });
}
