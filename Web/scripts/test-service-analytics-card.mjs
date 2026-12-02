import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore } from './component-hooks.mjs';
import { elementsIn, withStubs } from './component-tree.mjs';
import { compileToUrl, make } from './transpile-module.mjs';

/**
 * The Dashboard's Service Analytics card, drawn from its shipped source with every import a stand-in.
 *
 * 1. On every range the card keeps its range chip in the plain range footer and draws no status dot.
 * 2. The Games view carries no note under its body and no heading over its list.
 * 3. No view ends on a strip of facts, and the donut's middle names which total it shows.
 * 4. Compare draws one split bar per service that moved data.
 */

const CHART = 'src/components/features/dashboard/ServiceAnalyticsChart/ServiceAnalyticsChart.tsx';
const chartConstants = await import(
  await compileToUrl('../src/components/features/dashboard/ServiceAnalyticsChart/constants.ts')
);

/** A service's stats for the range, as the dashboard batch sends them. */
const stat = (service, hitBytes, missBytes, cacheHitPercent) => ({
  service,
  totalBytes: hitBytes + missBytes,
  totalCacheHitBytes: hitBytes,
  totalCacheMissBytes: missBytes,
  cacheHitPercent
});
const SERVICES = [stat('steam', 80, 20, 80), stat('epic', 30, 270, 10), stat('riot', 0, 0, 0)];
const RANGE_CHIP = React.createElement('span', null, 'range chip');
/** What `useChartData` returns for the donut views: two service slices. */
const DONUT = {
  isEmpty: false,
  labels: ['epic', 'steam'],
  datasets: [
    {
      id: 'service-distribution',
      data: [300, 100],
      backgroundColor: [],
      borderColor: '',
      borderWidth: 0
    }
  ],
  total: 400
};

/** The card in the time range `timeRange`, drawn on its own hook store. */
const mountCard = (timeRange) => {
  const store = hookStore({ effects: false });
  const ServiceAnalyticsChart = make(CHART, 'ServiceAnalyticsChart', {
    ...withStubs(CHART, {}),
    React: { ...React, ...store.hooks },
    ...store.hooks,
    useTranslation: () => ({ t: (key) => key }),
    useTimeFilter: () => ({ timeRange }),
    useStats: () => ({
      failedSections: {},
      batchFailed: false,
      error: null,
      refreshStats: () => undefined
    }),
    useGameDetection: () => ({ gameDetectionData: null, failed: false }),
    getChartGames: () => [],
    isActiveGame: () => true,
    formatServiceLabel: (key) => key,
    useChartData: () => DONUT,
    getLegendColorClass: () => '',
    formatBytes: (bytes) => `${bytes} B`,
    formatPercent: (value) => `${value}%`,
    ...chartConstants
  });
  const draw = () =>
    store.draw(() =>
      ServiceAnalyticsChart.type({ serviceStats: SERVICES, badge: RANGE_CHIP, loading: false })
    );
  /** Picks `tab` on the card's tab strip and returns the card drawn on it. */
  const drawTab = (tab) => {
    const strip = elementsIn(draw()).find((element) => element.type?.name === 'SegmentedControl');
    strip.props.onChange(tab);
    return draw();
  };
  return { drawTab };
};

const TABS = ['service', 'hit-ratio', 'bandwidth', 'misses', 'games'];

const hasClass = (element, name) =>
  typeof element.props?.className === 'string' && element.props.className.split(' ').includes(name);
const withClass = (tree, name) => elementsIn(tree).filter((element) => hasClass(element, name));
const ofType = (tree, name) => elementsIn(tree).filter((element) => element.type?.name === name);

for (const tab of TABS) {
  test(`in the live range the ${tab} view draws no dot and keeps its range chip in the footer`, () => {
    const card = mountCard('live').drawTab(tab);
    assert.equal(ofType(card, 'StatusDot').length, 0, 'the live range draws a status dot');
    const footers = withClass(card, 'dash-range-footer');
    assert.equal(footers.length, 1, `the card draws ${footers.length} range footers, expected one`);
    assert.ok(
      elementsIn(footers[0]).includes(RANGE_CHIP),
      'the footer does not hold the range chip'
    );
  });

  test(`on 24h the ${tab} view keeps its range chip in the plain footer and shows no dot`, () => {
    const card = mountCard('24h').drawTab(tab);
    const footers = withClass(card, 'dash-range-footer');
    assert.equal(footers.length, 1, `the card draws ${footers.length} range footers, expected one`);
    assert.equal(footers[0].props.className, 'dash-range-footer');
    assert.ok(
      elementsIn(footers[0]).includes(RANGE_CHIP),
      'the footer does not hold the range chip'
    );
    assert.equal(ofType(card, 'StatusDot').length, 0, 'the 24h range draws the live dot');
  });

  test(`the ${tab} view ends on its content, with no strip of facts`, () => {
    const card = mountCard('24h').drawTab(tab);
    assert.equal(withClass(card, 'dash-readout').length, 0);
  });
}

test('the Games view has no note under its body and no heading over its list', () => {
  const card = mountCard('24h').drawTab('games');
  assert.equal(
    withClass(card, 'analytics-scope-note').length,
    0,
    'the Games view draws a scope note'
  );
  assert.deepEqual(
    withClass(card, 'analytics-list-header').map((heading) => heading.props.children),
    ['dashboard.serviceAnalytics.tabs.gamesFull'],
    "the Games list heading does not read the view's long name"
  );
});

test("the donut's middle names the total each view shows", () => {
  const expected = {
    service: 'dashboard.analytics.center.served',
    bandwidth: 'dashboard.analytics.center.saved',
    misses: 'dashboard.analytics.center.fromInternet',
    games: 'dashboard.analytics.center.onDisk'
  };
  for (const [tab, key] of Object.entries(expected)) {
    const [donut] = ofType(mountCard('24h').drawTab(tab), 'DoughnutChart');
    assert.equal(
      donut?.props.centerLabel,
      key,
      `the ${tab} view labels its donut ${donut?.props.centerLabel}`
    );
  }
});

test('Compare draws one split bar per service that moved data, largest first', () => {
  const card = mountCard('24h').drawTab('hit-ratio');
  assert.equal(ofType(card, 'DoughnutChart').length, 0, 'Compare draws a donut');
  const bars = withClass(card, 'analytics-compare-bar');
  assert.deepEqual(
    bars.map((bar) => bar.props.style['--compare-share']),
    ['100%', `${(100 / 300) * 100}%`],
    'each bar is its bytes against the largest service'
  );
  assert.deepEqual(
    bars.map(
      (bar) => withClass(bar, 'analytics-compare-bar-hit')[0]?.props.style['--progress-width']
    ),
    ['10%', '80%'],
    'each bar is split at its hit share'
  );
});
