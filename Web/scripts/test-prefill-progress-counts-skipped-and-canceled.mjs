import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { fragmentPassThrough, inert } from './component-tree.mjs';
import { prefillRun } from './prefill-page.mjs';
import { runCard } from './prefill-panel.mjs';
import { appTranslator, compileToUrl, make } from './transpile-module.mjs';

const { VARIANT_BY_STATUS } = await import(await compileToUrl('../src/utils/statusVariant.ts'));

const Card = make('src/components/ui/Card.tsx', 'Card', { React });
const Button = make('src/components/ui/Button.tsx', 'Button', {
  React,
  LoadingSpinner: inert('LoadingSpinner'),
  useOptionalDirectoryPermissionsContext: () => null
});
const progressRunOverrides = {
  runId: 'run-progress',
  scheduleName: 'Daily',
  options: {
    selection: 'selected',
    appIds: ['10', '20', '30', '40'],
    operatingSystems: ['windows'],
    maxConcurrency: 4
  },
  autoConcurrencyCap: null,
  currentMaxConcurrency: 4
};

test('overall progress bar counts skipped and canceled apps like the items text', () => {
  const cases = [
    {
      name: '1 completed, 1 skipped, 1 canceled of 4',
      counts: { completedApps: 1, skippedApps: 1, canceledApps: 1 },
      percentComplete: 0,
      expectedBar: 75,
      expectedFinished: 3
    },
    {
      name: '3 skipped of 4',
      counts: { skippedApps: 3 },
      percentComplete: 0,
      expectedBar: 75,
      expectedFinished: 3
    },
    {
      name: '4 finished of 4 with current app at 50%',
      counts: { completedApps: 1, cachedApps: 1, skippedApps: 1, canceledApps: 1 },
      percentComplete: 50,
      expectedBar: 100,
      expectedFinished: 4
    }
  ];

  for (const language of ['en', 'zh']) {
    const t = appTranslator.getFixedT(language);
    const ProgressBar = make('src/components/ui/ProgressBar.tsx', 'ProgressBar', {
      React,
      useTranslation: () => ({ t })
    });
    const bindings = {
      useTranslation: () => ({ t }),
      Card,
      Button,
      ChevronDown: () => null,
      formatSpeed: () => '10 B/s',
      Alert: fragmentPassThrough,
      ProgressBar,
      Badge: ({ children }) => React.createElement('span', null, children),
      VARIANT_BY_STATUS,
      FormattedTimestamp: () => null
    };
    for (const entry of cases) {
      const html = runCard(
        prefillRun(
          { startedAt: '2026-12-27T00:00:00Z', totalApps: 4, bytesTransferred: 0, ...entry.counts },
          {
            state: 'downloading',
            currentAppId: '40',
            currentAppName: 'Game 40',
            percentComplete: entry.percentComplete,
            bytesDownloaded: 0,
            totalBytes: 100,
            bytesPerSecond: 10,
            elapsedSeconds: 5
          },
          progressRunOverrides
        ),
        {},
        bindings
      );
      const barMatch = html.match(/role="progressbar"[^>]*aria-valuenow="(\d+)"/);
      assert.ok(barMatch, `${entry.name} (${language}): missing progressbar`);
      assert.equal(
        Number(barMatch[1]),
        entry.expectedBar,
        `${entry.name} (${language}): bar aria-valuenow should be ${entry.expectedBar}`
      );
      assert.ok(
        html.includes(`--progress-width:${entry.expectedBar}%`),
        `${entry.name} (${language}): expected --progress-width:${entry.expectedBar}%`
      );
      const expectedItems = t('prefill.runs.items', {
        count: entry.expectedFinished,
        total: 4
      });
      assert.ok(
        html.includes(expectedItems),
        `${entry.name} (${language}): expected items text "${expectedItems}"`
      );
    }
  }
});
