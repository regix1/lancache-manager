import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import {
  builtStyles,
  compileToUrl,
  compileTree,
  make,
  translator,
  withBrowser
} from './transpile-module.mjs';

const { VARIANT_BY_STATUS } = await import(await compileToUrl('../src/utils/statusVariant.ts'));
const { shownGameName } = await import(await compileToUrl('../src/utils/shownGameName.ts'));

// A prefill run card says each count once. While a run downloads, "1 of 3 items processed" is not
// followed by a "1 completed" line that only says the same number again, and a finished card's
// Processed "3 / 3" is not followed by Results "3 completed". A result line that adds something the
// processed line does not, such as a failed count, still shows. Checked on the shipped card with the
// built stylesheet, at 1440 and 390 px, in English and Chinese. Run after `npm run build`, with
// PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.

const {
  getPrefillProgressStateKey,
  getPrefillRunProgress,
  getPrefillRunReasonKey,
  isPrefillRunActive
} = await import(await compileTree('../src/components/features/prefill/hooks/prefillTypes.ts'));

// i18next reads `key_one`/`key_other` (Chinese has only `key_other`) when a `count` is passed and the
// bare key is absent.
const translate = (language) => {
  const lookup = translator(language);
  const plural = new Intl.PluralRules(language);
  return (key, vars = {}) => {
    if (typeof vars.count !== 'number') return lookup(key, vars);
    try {
      return lookup(key, vars);
    } catch {
      return lookup(`${key}_${plural.select(vars.count)}`, vars);
    }
  };
};

const content = ({ children }) => React.createElement(React.Fragment, null, children);
const spinner = () => React.createElement('span', { className: 'test-spinner' });

const render = (language, run) => {
  const t = translate(language);
  const Button = make('src/components/ui/Button.tsx', 'Button', {
    React,
    LoadingSpinner: spinner,
    useOptionalDirectoryPermissionsContext: () => null
  });
  const Card = make('src/components/ui/Card.tsx', 'Card', { React });
  const PrefillProgressCard = make(
    'src/components/features/prefill/PrefillProgressCard.tsx',
    'PrefillProgressCard',
    {
      React,
      useTranslation: () => ({ t }),
      useContext: React.useContext,
      useEffect: React.useEffect,
      useId: React.useId,
      useState: React.useState,
      PrefillContext: React.createContext(null),
      Card,
      Button,
      Tooltip: content,
      Alert: content,
      // A closed details region draws nothing, as the shipped one does once its close has run.
      CollapsibleRegion: ({ open, children }) =>
        open ? React.createElement(React.Fragment, null, children) : null,
      ProgressBar: () => React.createElement('div', { className: 'progress-bar-fill h-1' }),
      Badge: ({ children }) => React.createElement('span', { className: 'themed-badge' }, children),
      VARIANT_BY_STATUS,
      FormattedTimestamp: () => null,
      ChevronDown: () => null,
      Download: () => null,
      LoadingSpinner: spinner,
      isPrefillRunActive,
      getPrefillProgressStateKey,
      getPrefillRunReasonKey,
      shownGameName,
      formatBytes: (bytes) => `${bytes} B`,
      formatSpeed: () => 'N/A',
      formatPercent: (value) => `${value}%`,
      formatCount: String,
      formatTimeRemaining: String,
      formatEtaShort: String
    }
  );
  return renderToStaticMarkup(
    React.createElement(PrefillProgressCard, {
      run,
      serviceId: 'steam',
      progress: getPrefillRunProgress(run),
      onCancel: () => undefined
    })
  );
};

const runOf = (state, counts) => ({
  runId: 'run-a',
  sessionId: 'session',
  daemonInstanceId: 'daemon',
  options: {
    selection: 'selected',
    appIds: ['10', '20', '30'],
    operatingSystems: ['windows'],
    maxConcurrency: 8
  },
  autoConcurrencyCap: null,
  currentMaxConcurrency: 8,
  snapshot: {
    startedAt: '2026-11-19T15:20:00Z',
    state,
    totalApps: 3,
    completedApps: 0,
    cachedApps: 0,
    failedApps: 0,
    skippedApps: 0,
    canceledApps: 0,
    bytesTransferred: 0,
    ...counts
  },
  recovering: false,
  cancelRequested: false,
  historyIncomplete: false
});

// The card states: the one the report shows and the same card finished, where a completed-only result
// line repeats the processed count, and states with a failed, skipped or canceled item, whose result
// line adds a count of a kind the processed line does not name and so must still show.
const states = [
  { name: 'running, 1 of 3 done, 1 completed', run: runOf('downloading', { completedApps: 1 }) },
  {
    name: 'running, 2 of 3 done, 1 completed and 1 failed',
    run: runOf('downloading', { completedApps: 1, failedApps: 1 })
  },
  {
    name: 'running, 1 of 3 done, 1 skipped',
    run: runOf('downloading', { skippedApps: 1 })
  },
  {
    name: 'running, 2 of 3 done, 1 completed and 1 canceled',
    run: runOf('downloading', { completedApps: 1, canceledApps: 1 })
  },
  { name: 'finished, 3 of 3 completed', run: runOf('completed', { completedApps: 3 }) },
  {
    name: 'finished, 2 completed and 1 failed',
    run: runOf('failed', { completedApps: 2, failedApps: 1 })
  },
  {
    name: 'finished, 2 completed and 1 skipped',
    run: runOf('completed', { completedApps: 2, skippedApps: 1 })
  },
  {
    name: 'canceled, 1 completed and 2 canceled',
    run: runOf('canceled', { completedApps: 1, canceledApps: 2 })
  }
];

// The failed, skipped and canceled counts a state's card must say, in the card's own words.
const addedCounts = (t, snapshot) =>
  [
    ['failed', snapshot.failedApps],
    ['skipped', snapshot.skippedApps],
    ['canceled', snapshot.canceledApps]
  ]
    .filter(([, count]) => count > 0)
    .map(([kind, count]) => t(`prefill.runs.${kind}Count`, { count }));

// Runs in the page: the text of every element under `selector` that draws digits of its own and can
// be seen, in page order.
const readCountLines = (selector) => {
  const document = globalThis.document;
  const root = document.querySelector(selector);
  const walker = document.createTreeWalker(root, globalThis.NodeFilter.SHOW_ELEMENT);
  const lines = [];
  for (let element = walker.nextNode(); element; element = walker.nextNode()) {
    const own = [...element.childNodes]
      .filter((node) => node.nodeType === globalThis.Node.TEXT_NODE)
      .map((node) => node.textContent)
      .join('');
    if (!/\d/.test(own) || element.closest('[inert]')) continue;
    const box = element.getBoundingClientRect();
    if (box.width === 0 || box.height === 0) continue;
    lines.push(element.innerText.replace(/\s+/g, ' ').trim());
  }
  return lines;
};

const numbersOf = (line) => line.match(/\d+(?:[.,]\d+)*/g) ?? [];

test(
  'a prefill run card never repeats on one line a count another line of it already shows',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const styles = builtStyles();
    const problems = [];
    await withBrowser(async (browser) => {
      const page = await browser.newPage();
      await page.route('**/*', (route) => route.abort());
      for (const width of [1440, 390]) {
        await page.setViewportSize({ width, height: 900 });
        for (const language of ['en', 'zh']) {
          const t = translate(language);
          for (const state of states) {
            const where = `${state.name}, ${language}, ${width} px`;
            await page.setContent(
              `<!doctype html><html><head><style>${styles}</style></head><body>` +
                `<div class="p-4">${render(language, state.run)}</div></body></html>`
            );
            assert.equal(await page.evaluate(() => globalThis.innerWidth), width, where);
            const lines = await page.evaluate(readCountLines, '[data-prefill-run]');
            assert.ok(lines.length > 0, `${where}: the card draws no count`);
            const added = addedCounts(t, state.run.snapshot);
            lines.forEach((line, index) => {
              // A line that names a failed, skipped or canceled count says something new.
              if (added.some((count) => line.includes(count))) return;
              const numbers = numbersOf(line);
              const said = lines.find(
                (other, otherIndex) =>
                  otherIndex !== index &&
                  numbers.every((number) => numbersOf(other).includes(number))
              );
              if (said !== undefined) {
                problems.push(`${where}: "${line}" repeats the count "${said}" already shows`);
              }
            });
            for (const count of added) {
              if (!lines.some((line) => line.includes(count))) {
                problems.push(`${where}: no line says "${count}" (lines: ${lines.join(' | ')})`);
              }
            }
          }
        }
      }
      await page.close();
    });
    assert.deepEqual(problems, [], problems.join('\n'));
  }
);

// The Schedules activity window's row for a finished run with failed games says the failed count once:
// not in its status ("Finished, 7 failed") and again in its games text ("3 downloaded · 7 failed").
const renderActivityRow = (language, run) => {
  const t = translate(language);
  const Button = make('src/components/ui/Button.tsx', 'Button', {
    React,
    LoadingSpinner: spinner,
    useOptionalDirectoryPermissionsContext: () => null
  });
  const ScheduledPrefillRecentRun = make(
    'src/components/features/management/schedules/scheduled-prefill/ScheduledPrefillActivityModal.tsx',
    'ScheduledPrefillRecentRun',
    {
      React,
      useTranslation: () => ({ t }),
      useEffect: React.useEffect,
      useId: React.useId,
      useRef: React.useRef,
      useState: React.useState,
      ChevronDown: () => null,
      StatusDot: ({ label }) =>
        React.createElement('span', { className: 'status-dot', role: 'img', 'aria-label': label }),
      VARIANT_BY_STATUS,
      Button,
      Alert: content,
      // A closed details region draws nothing, as the shipped one does once its close has run.
      CollapsibleRegion: ({ open, children }) =>
        open ? React.createElement(React.Fragment, null, children) : null,
      ErrorBlock: () => null,
      LoadingSpinner: spinner,
      // A start time with no digits, so the only numbers on the row are its counts and its size.
      FormattedTimestamp: () => React.createElement('span', null, 'yesterday'),
      getPrefillRunReasonKey,
      shownGameName,
      formatDurationFromSeconds: String,
      formatBytes: (bytes) => `${bytes} B`,
      ApiService: {},
      ApiError: Error,
      getErrorMessage: String,
      SCHEDULED_PREFILL_PLATFORM_UI: {
        steam: { icon: () => null, rowClassName: 'scheduled-prefill-platform--steam' }
      },
      getPersistentServiceId: String
    }
  );
  return renderToStaticMarkup(
    React.createElement(
      'ul',
      { className: 'scheduled-prefill-activity-runs' },
      React.createElement(ScheduledPrefillRecentRun, { run, serviceKey: 'steam' })
    )
  );
};

test(
  'the Schedules activity row of a run with failed games says the failed count on one line',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const styles = builtStyles();
    const problems = [];
    const run = {
      ...runOf('failed', { completedApps: 3, failedApps: 7, totalApps: 10 }),
      scheduleName: 'Nightly',
      completedAtUtc: null
    };
    await withBrowser(async (browser) => {
      const page = await browser.newPage();
      await page.route('**/*', (route) => route.abort());
      for (const width of [1440, 390]) {
        await page.setViewportSize({ width, height: 900 });
        for (const language of ['en', 'zh']) {
          const where = `${language}, ${width} px`;
          await page.setContent(
            `<!doctype html><html><head><style>${styles}</style></head><body>` +
              `<div class="p-4">${renderActivityRow(language, run)}</div></body></html>`
          );
          assert.equal(await page.evaluate(() => globalThis.innerWidth), width, where);
          const lines = await page.evaluate(readCountLines, '.scheduled-prefill-activity-runs');
          const saying = lines.filter((line) => numbersOf(line).includes('7'));
          if (saying.length !== 1) {
            problems.push(
              `${where}: the failed count 7 is on ${saying.length} lines: ${saying.join(' | ')}`
            );
          }
        }
      }
      await page.close();
    });
    assert.deepEqual(problems, [], problems.join('\n'));
  }
);
