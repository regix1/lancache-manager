import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore } from './component-hooks.mjs';
import { elementsIn, withStubs } from './component-tree.mjs';
import { make } from './transpile-module.mjs';

const TABLE_PATH = 'src/components/features/dashboard/TopClientsTable.tsx';

const mountTable = () => {
  const store = hookStore({ effects: false });
  let compare = null;
  let renders = 0;
  const stats = {
    failedSections: { clients: false },
    batchFailed: false,
    error: null,
    rangeFetching: false,
    batchRetrying: false,
    retryBatch: () => undefined
  };

  const Component = make(
    TABLE_PATH,
    'TopClientsTable',
    withStubs(TABLE_PATH, {
      React: {
        ...React,
        ...store.hooks,
        memo: (render, comparator) => {
          compare = comparator;
          return (props) => {
            renders += 1;
            return render(props);
          };
        }
      },
      ...store.hooks,
      memo: (render, comparator) => {
        compare = comparator;
        return (props) => {
          renders += 1;
          return render(props);
        };
      },
      useTranslation: () => ({ t: (key) => key }),
      useStats: () => stats,
      Card: ({ children }) => React.createElement('div', { className: 'card' }, children)
    })
  );

  let prevProps = null;
  let lastTree = null;
  const draw = (props) => {
    if (prevProps === null || !compare(prevProps, props)) {
      lastTree = store.draw(() => Component(props));
      prevProps = props;
    }
    return lastTree;
  };
  return { draw, getRenders: () => renders, getCompare: () => compare };
};

const footerBadgeClass = (tree) => {
  const footer = elementsIn(tree).find((el) => el.props?.className === 'dash-range-footer');
  assert.ok(footer, 'expected dash-range-footer');
  return footer.props.children?.props?.className;
};

test('TopClientsTable re-renders when badge changes on a same-range update and skips identical ticks', () => {
  const table = mountTable();
  const clientStats = [
    {
      clientIp: '10.0.0.10',
      totalBytes: 1000,
      totalCacheHitBytes: 800,
      totalCacheMissBytes: 200,
      cacheHitPercent: 80,
      lastActivityUtc: '2026-12-27T00:00:00Z'
    }
  ];
  const visibleBadge = React.createElement('span', { className: undefined }, '7d');
  const hiddenBadge = React.createElement('span', { className: 'invisible' }, '7d');

  const firstTree = table.draw({
    clientStats,
    badge: visibleBadge,
    timeRange: '7d',
    customStartDate: null,
    customEndDate: null,
    glassmorphism: false,
    loading: false
  });
  assert.equal(table.getRenders(), 1);
  assert.equal(footerBadgeClass(firstTree), undefined);

  const sameTickTree = table.draw({
    clientStats,
    badge: visibleBadge,
    timeRange: '7d',
    customStartDate: null,
    customEndDate: null,
    glassmorphism: false,
    loading: false
  });
  assert.equal(table.getRenders(), 1, 'identical badge and props should skip re-render');
  assert.equal(footerBadgeClass(sameTickTree), undefined);

  const hiddenTree = table.draw({
    clientStats,
    badge: hiddenBadge,
    timeRange: '7d',
    customStartDate: null,
    customEndDate: null,
    glassmorphism: false,
    loading: false
  });
  assert.equal(
    table.getRenders(),
    2,
    'changing badge on the same clientStats reference must re-render TopClientsTable'
  );
  assert.equal(footerBadgeClass(hiddenTree), 'invisible');
});
