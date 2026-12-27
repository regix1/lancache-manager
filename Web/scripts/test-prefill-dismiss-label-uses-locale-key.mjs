import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { fragmentPassThrough, inert } from './component-tree.mjs';
import { prefillRun } from './prefill-page.mjs';
import { runCard } from './prefill-panel.mjs';
import { appTranslator, compileToUrl, locales, make } from './transpile-module.mjs';

const { VARIANT_BY_STATUS } = await import(await compileToUrl('../src/utils/statusVariant.ts'));

const Card = make('src/components/ui/Card.tsx', 'Card', { React });
const Button = make('src/components/ui/Button.tsx', 'Button', {
  React,
  LoadingSpinner: inert('LoadingSpinner'),
  useOptionalDirectoryPermissionsContext: () => null
});
const PrefillContext = React.createContext({
  recordRunCompletion: () => undefined,
  isRunCompletionDismissed: () => false,
  dismissRunCompletion: () => undefined
});
const finishedOverrides = {
  runId: 'run-done',
  scheduleName: 'Daily',
  options: {
    selection: 'selected',
    appIds: ['10'],
    operatingSystems: ['windows'],
    maxConcurrency: 4
  },
  autoConcurrencyCap: null,
  currentMaxConcurrency: 4
};
const finishedSnapshot = {
  startedAt: '2026-12-27T00:00:00Z',
  state: 'completed',
  totalApps: 1,
  completedApps: 1,
  bytesTransferred: 1024
};

test('finished card dismiss button uses the localized key with no colon join', () => {
  for (const language of ['en', 'zh']) {
    const t = appTranslator.getFixedT(language);
    const dismissTemplate = locales[language].prefill?.runs?.dismiss;
    const labelText = t('common.dismiss');
    const ProgressBar = make('src/components/ui/ProgressBar.tsx', 'ProgressBar', {
      React,
      useTranslation: () => ({ t })
    });
    const bindings = {
      useTranslation: () => ({ t }),
      PrefillContext,
      Card,
      Button,
      ChevronDown: () => null,
      Alert: fragmentPassThrough,
      ProgressBar,
      Badge: ({ children }) => React.createElement('span', null, children),
      VARIANT_BY_STATUS,
      FormattedTimestamp: () => null
    };

    for (const entry of [
      {
        caseName: 'named schedule',
        run: prefillRun(finishedSnapshot, undefined, finishedOverrides),
        name: 'Daily'
      },
      {
        caseName: 'platform title fallback',
        run: prefillRun(finishedSnapshot, undefined, {
          ...finishedOverrides,
          scheduleName: undefined
        }),
        name: t('prefill.title')
      }
    ]) {
      const html = runCard(entry.run, {}, bindings);
      const buttons = [...html.matchAll(/<button([^>]*)>([\s\S]*?)<\/button>/g)].filter(
        ([, , inner]) => inner.includes(labelText)
      );
      assert.equal(
        buttons.length,
        1,
        `${entry.caseName} (${language}): expected one dismiss button`
      );
      const labelMatch = buttons[0][1].match(/aria-label="([^"]*)"/);
      assert.ok(labelMatch, `${entry.caseName} (${language}): dismiss button missing aria-label`);
      const ariaLabel = labelMatch[1];
      assert.ok(
        !ariaLabel.includes(': '),
        `${entry.caseName} (${language}): "${ariaLabel}" contains ": "`
      );
      assert.equal(
        ariaLabel,
        t('prefill.runs.dismiss', { name: entry.name }),
        `${entry.caseName} (${language}): aria-label must match prefill.runs.dismiss`
      );
    }

    assert.equal(
      typeof dismissTemplate,
      'string',
      `${language}.json is missing prefill.runs.dismiss`
    );
    assert.ok(
      dismissTemplate.includes('{{name}}'),
      `${language}.json prefill.runs.dismiss must interpolate {{name}}`
    );
    assert.ok(
      !dismissTemplate.includes(': '),
      `${language}.json prefill.runs.dismiss must not contain ": "`
    );

    const historyHtml = runCard(
      prefillRun(finishedSnapshot, undefined, finishedOverrides),
      { history: true },
      bindings
    );
    assert.ok(
      !historyHtml.includes(`>${labelText}<`),
      `${language}: history card must not render a dismiss button`
    );
  }
});
