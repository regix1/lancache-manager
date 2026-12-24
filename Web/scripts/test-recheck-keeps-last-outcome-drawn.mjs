import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import typescript from 'typescript';
import { createComponent, hookStore, reactUrl, turn } from './component-hooks.mjs';
import { buttonLabeled, textsIn, withStubs } from './component-tree.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { attributeOf, shippedProps } from './source-contracts.mjs';
import { compileToUrl, findSoleNode, make, moduleUrl, parseSource } from './transpile-module.mjs';

/**
 * A re-check control keeps the outcome it drew last on screen while the re-check runs, and the
 * re-check's own answer replaces it. Clearing it at the click and drawing it again when the
 * re-check fails the same way makes the panel shrink and grow back. Each control is the shipped
 * one, run from every last outcome it can show into every way the re-check can end.
 */

const SCHEDULES = 'src/components/features/management/schedules/SchedulesSection.tsx';
const DEPOT = 'management.schedules.services.depotMapping';

/** The shipped Steam depot "Check incremental" row, its checks held until the test answers. */
const mountIncrementalCheck = (translateStageKeyMessage = (key) => key ?? '') => {
  const checks = [];
  const { hooks, draw, unmount } = hookStore();
  const Row = make(
    SCHEDULES,
    'DepotIncrementalCheck',
    withStubs(SCHEDULES, {
      React: { ...React, ...hooks },
      ...hooks,
      memo: React.memo,
      useTranslation: () => ({ t: (key) => key }),
      formatCount: String,
      translateStageKeyMessage,
      ApiService: {
        checkIncrementalViability: () => {
          const answer = deferred();
          checks.push(answer);
          return answer.promise;
        }
      }
    })
  );
  const view = () => draw(() => Row.type({ isDisabled: false, mode: 'incremental' }));
  return {
    unmount,
    lines: () => textsIn(view()),
    check: () => buttonLabeled(view(), `${DEPOT}.checkIncremental`).props.onClick(),
    end: async (ending) => {
      const answer = checks.at(-1);
      if (ending === 'answers')
        answer.resolve({ isViable: true, willTriggerFullScan: false, estimatedAppsToScan: 4 });
      else if (typeof ending === 'object' && ending !== null) answer.resolve(ending);
      else answer.reject(new Error('offline'));
      await turn();
      await turn();
    }
  };
};

const INCREMENTAL_OUTCOMES = {
  answers: `${DEPOT}.incrementalViable`,
  fails: `${DEPOT}.incrementalCheckFailed`
};

test('the Check incremental row keeps its last outcome drawn while a re-check runs', async () => {
  const wrong = [];
  for (const last of Object.keys(INCREMENTAL_OUTCOMES))
    for (const ending of Object.keys(INCREMENTAL_OUTCOMES)) {
      const row = mountIncrementalCheck();
      try {
        row.check();
        await row.end(last);
        const shown = INCREMENTAL_OUTCOMES[last];
        assert.ok(row.lines().includes(shown), `the first check draws ${shown}`);
        row.check();
        await turn();
        if (!row.lines().includes(shown))
          wrong.push(`last check ${last}, re-check ${ending}: ${shown} is gone while it runs`);
        await row.end(ending);
        assert.ok(row.lines().includes(INCREMENTAL_OUTCOMES[ending]), 'the re-check draws its own');
      } finally {
        row.unmount();
      }
    }
  assert.deepEqual(wrong, [], 'a Check incremental press removed the outcome it showed');
});

test('a failed Check incremental row draws one sentence based on the reason key and no figures', async () => {
  const formatStageKey = (key, context) =>
    context?.result ? `${key}:${context.result}` : String(key ?? '');
  const cases = [
    {
      name: 'host unreachable',
      response: {
        isViable: false,
        willTriggerFullScan: true,
        changeGap: 99,
        estimatedAppsToScan: 500,
        error: 'errors.http.hostUnreachable',
        stageKey: 'errors.http.hostUnreachable',
        context: { host: 'Steam' }
      },
      expected: `${DEPOT}.incrementalUnreachable`,
      absent: ['errors.http.hostUnreachable']
    },
    {
      name: 'connection failed',
      response: {
        isViable: false,
        willTriggerFullScan: true,
        changeGap: 99,
        estimatedAppsToScan: 500,
        error: 'errors.steam.connectionFailed',
        stageKey: 'errors.steam.connectionFailed',
        context: {}
      },
      expected: 'errors.steam.connectionFailed',
      absent: [`${DEPOT}.incrementalUnreachable`]
    },
    {
      name: 'refused login',
      response: {
        isViable: false,
        willTriggerFullScan: true,
        changeGap: 99,
        estimatedAppsToScan: 500,
        error: 'signalr.steamSession.loginFailed',
        stageKey: 'signalr.steamSession.loginFailed',
        context: { result: 'InvalidPassword' }
      },
      expected: 'signalr.steamSession.loginFailed:InvalidPassword',
      absent: [`${DEPOT}.incrementalUnreachable`]
    }
  ];

  for (const item of cases) {
    const row = mountIncrementalCheck(formatStageKey);
    try {
      row.check();
      await row.end(item.response);
      const shown = row.lines();
      assert.ok(
        shown.includes(item.expected),
        `${item.name}: expected ${item.expected} in ${JSON.stringify(shown)}`
      );
      for (const forbidden of item.absent)
        assert.ok(
          !shown.includes(forbidden),
          `${item.name}: unexpected ${forbidden} in ${JSON.stringify(shown)}`
        );
      for (const figure of [
        `${DEPOT}.steamWideChanges`,
        `${DEPOT}.appsWorthChecking`,
        '99',
        '~500'
      ])
        assert.ok(
          !shown.includes(figure),
          `${item.name}: unexpected figure ${figure} in ${JSON.stringify(shown)}`
        );
    } finally {
      row.unmount();
    }
  }
});

const STATUS_CHECK = 'src/components/features/management/status-check/StatusCheckSection.tsx';
const PROBE_CARD = 'src/components/features/management/status-check/ClientProbeCard.tsx';
const KEYS = 'management.sections.statusCheck';

/** The props `StatusCheckSection` hands the "From this device" card from `useClientProbe`. */
const cardProps = (() => {
  const section = parseSource(STATUS_CHECK);
  const probe = findSoleNode(
    section,
    'useClientProbe call',
    (node) =>
      typescript.isVariableDeclaration(node) &&
      node.initializer !== undefined &&
      typescript.isCallExpression(node.initializer) &&
      node.initializer.expression.getText(section) === 'useClientProbe'
  );
  const card = findSoleNode(
    section,
    'ClientProbeCard element',
    (node) =>
      (typescript.isJsxSelfClosingElement(node) || typescript.isJsxOpeningElement(node)) &&
      node.tagName.getText(section) === 'ClientProbeCard'
  );
  const attributes = Object.fromEntries(
    card.attributes.properties.map((property) => {
      const name = property.name.getText(section);
      assert.equal(attributeOf(section, card, name), property);
      return [name, property.initializer.getText(section)];
    })
  );
  // The names the section gives the hook's fields (`state: probeState`).
  const fields = probe.name.elements.map((element) => [
    element.name.getText(section),
    (element.propertyName ?? element.name).getText(section)
  ]);
  return (value) =>
    shippedProps(attributes, {
      ...Object.fromEntries(fields.map(([local, field]) => [local, value[field]])),
      hostHeartbeatVerified: false
    });
})();

const fetches = [];
globalThis.window = { location: { protocol: 'http:' } };
globalThis.fetch = () => {
  const answer = deferred();
  fetches.push(answer);
  return answer.promise;
};
const { useClientProbe } = await import(
  await compileToUrl('../src/components/features/management/status-check/useClientProbe.ts', {
    react: reactUrl,
    '@utils/error': moduleUrl(
      "export const isAbortError=error=>error?.name==='AbortError';export const getErrorMessage=error=>error.message;"
    ),
    './constants': await compileToUrl(
      '../src/components/features/management/status-check/constants.ts'
    )
  })
);
const forwarded = await import(reactUrl);

/** The shipped "From this device" card on the shipped probe hook, its fetches held. */
const mountProbeCard = () => {
  fetches.length = 0;
  const component = createComponent();
  const Card = make(
    PROBE_CARD,
    'ClientProbeCard',
    withStubs(PROBE_CARD, {
      React: { ...React, useState: forwarded.useState, useEffect: forwarded.useEffect },
      useTranslation: () => ({ t: (key) => key }),
      useCopyFeedback: () => [false, () => undefined]
    })
  );
  const view = () => component.render(() => Card(cardProps(useClientProbe())));
  return {
    unmount: component.unmount,
    lines: () => textsIn(view()),
    retry: () => buttonLabeled(view(), `${KEYS}.probeRetry`).props.onClick(),
    retryShown: () => buttonLabeled(view(), `${KEYS}.probeRetry`) !== undefined,
    end: async (ending) => {
      if (ending === 'answers')
        fetches.at(-1).resolve({ status: 204, headers: { get: () => 'cache-1' } });
      else {
        fetches.at(-1).reject(new TypeError('cors'));
        await turn();
        fetches.at(-1).reject(new TypeError('offline'));
      }
      await turn();
      await turn();
      view();
    }
  };
};

const PROBE_OUTCOMES = {
  answers: `${KEYS}.probeIntercepted`,
  fails: `${KEYS}.probeUnreachable`
};

test('the From this device card keeps its last outcome and its Retry drawn while a re-probe runs', async () => {
  const wrong = [];
  for (const last of Object.keys(PROBE_OUTCOMES))
    for (const ending of Object.keys(PROBE_OUTCOMES)) {
      const card = mountProbeCard();
      try {
        card.lines();
        await card.end(last);
        const shown = PROBE_OUTCOMES[last];
        assert.ok(card.lines().includes(shown), `the first probe draws ${shown}`);
        card.retry();
        card.lines();
        await turn();
        if (!card.lines().includes(shown))
          wrong.push(`last probe ${last}, re-probe ${ending}: ${shown} is gone while it runs`);
        if (!card.retryShown())
          wrong.push(`last probe ${last}, re-probe ${ending}: Retry is gone while it runs`);
        await card.end(ending);
        assert.ok(card.lines().includes(PROBE_OUTCOMES[ending]), 'the re-probe draws its own');
      } finally {
        card.unmount();
      }
    }
  assert.deepEqual(wrong, [], 'a Retry press removed the outcome the card showed');
});
