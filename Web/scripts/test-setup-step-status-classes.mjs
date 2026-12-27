import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import test from 'node:test';
import React from 'react';
import { eventHub, hookStore, turns } from './component-hooks.mjs';
import { newestReadOn, withStubs } from './component-tree.mjs';
import { compileToUrl, compileTree, make } from './transpile-module.mjs';

/**
 * Verifies setup wizard steps read their status circle, icon, and banner classes from the shared
 * status map rather than inline theme styles, and verifies event expiry helpers and EventProvider
 * parse UTC timestamps cleanly and re-arm for guests whose full event list is empty.
 */

const statusVariant = await import(await compileToUrl('../src/utils/statusVariant.ts'));
const eventUtils = await import(await compileTree('../src/utils/eventUtils.ts'));
const timezone = await import(await compileTree('../src/utils/timezone.ts'));

const SETUP_STEPS = [
  '../src/components/initialization/steps/LogProcessingStep.tsx',
  '../src/components/initialization/steps/DepotInitStep.tsx',
  '../src/components/initialization/steps/PicsProgressStep.tsx',
  '../src/components/initialization/steps/PermissionsCheckStep.tsx'
];

test('STATUS_SURFACE_CLASSES maps every setup status level from VARIANT_BY_STATUS to literal classes', () => {
  const { STATUS_SURFACE_CLASSES, VARIANT_BY_STATUS } = statusVariant;
  assert.ok(STATUS_SURFACE_CLASSES, 'STATUS_SURFACE_CLASSES is exported');
  for (const status of ['queued', 'running', 'completed', 'canceled', 'failed']) {
    const level = VARIANT_BY_STATUS[status];
    const surface = STATUS_SURFACE_CLASSES[level];
    assert.ok(surface, `surface entry exists for ${status} (${level})`);
    assert.match(surface.bg, /^bg-themed-/);
    assert.match(surface.icon, /^icon-/);
    assert.match(surface.text, /^text-themed-/);
  }
  assert.equal(STATUS_SURFACE_CLASSES[VARIANT_BY_STATUS.queued].bg, 'bg-themed-waiting');
  assert.equal(STATUS_SURFACE_CLASSES[VARIANT_BY_STATUS.running].bg, 'bg-themed-info');
  assert.equal(STATUS_SURFACE_CLASSES[VARIANT_BY_STATUS.completed].bg, 'bg-themed-success');
  assert.equal(STATUS_SURFACE_CLASSES[VARIANT_BY_STATUS.failed].bg, 'bg-themed-error');
  assert.equal(STATUS_SURFACE_CLASSES[VARIANT_BY_STATUS.canceled].bg, 'bg-themed-secondary');
  assert.equal(STATUS_SURFACE_CLASSES.warning.bg, 'bg-themed-warning');
});

test('all four setup wizard steps use STATUS_SURFACE_CLASSES with no inline status background styles', async () => {
  const colorsCss = await readFile(
    new URL('../src/styles/utilities/colors.css', import.meta.url),
    'utf8'
  );
  assert.match(colorsCss, /\.bg-themed-waiting\b/);
  assert.match(colorsCss, /\.text-themed-waiting\b/);
  assert.match(colorsCss, /\.icon-waiting\b/);

  for (const relativePath of SETUP_STEPS) {
    const content = await readFile(new URL(relativePath, import.meta.url), 'utf8');
    assert.ok(
      content.includes('STATUS_SURFACE_CLASSES'),
      `${relativePath} reads status classes from STATUS_SURFACE_CLASSES`
    );
    assert.ok(
      content.includes('VARIANT_BY_STATUS'),
      `${relativePath} resolves status levels through VARIANT_BY_STATUS`
    );
    assert.doesNotMatch(
      content,
      /var\(--theme-(status-)?(success|error|warning|info)(-(bg|text|subtle))?\)/,
      `${relativePath} must not hardcode inline status theme tokens`
    );
  }
});

test('nextFutureTimestamp and event status helpers use half-open UTC boundaries', () => {
  assert.equal(
    typeof eventUtils.nextFutureTimestamp,
    'function',
    'nextFutureTimestamp is exported'
  );
  const now = Date.now();
  const past = new Date(now - 60_000).toISOString();
  const soon = new Date(now + 10_000).toISOString().replace('Z', '');
  const later = new Date(now + 60_000).toISOString();

  assert.equal(
    eventUtils.nextFutureTimestamp([past, later, soon]),
    new Date(now + 10_000).toISOString()
  );
  assert.equal(eventUtils.nextFutureTimestamp([past, null, undefined]), null);

  const endedAtNow = {
    startTimeUtc: new Date(now - 60_000).toISOString(),
    endTimeUtc: new Date(now).toISOString()
  };
  assert.equal(eventUtils.getEventStatus(endedAtNow.startTimeUtc, endedAtNow.endTimeUtc), 'past');

  const active = {
    startTimeUtc: new Date(now - 10_000).toISOString(),
    endTimeUtc: new Date(now + 10_000).toISOString()
  };
  assert.equal(eventUtils.getEventStatus(active.startTimeUtc, active.endTimeUtc), 'active');

  const upcoming = {
    startTimeUtc: new Date(now + 10_000).toISOString(),
    endTimeUtc: new Date(now + 60_000).toISOString()
  };
  assert.equal(eventUtils.getEventStatus(upcoming.startTimeUtc, upcoming.endTimeUtc), 'upcoming');

  const sorted = eventUtils.sortEventsByStatus([endedAtNow, upcoming, active]);
  assert.deepEqual(
    sorted.map((item) => eventUtils.getEventStatus(item.startTimeUtc, item.endTimeUtc)),
    ['active', 'upcoming', 'past']
  );
});

test('EventProvider arms the expiry timer for guests whose full events list is empty', async (t) => {
  const startedMs = Date.UTC(2026, 11, 9, 12, 0, 0);
  t.mock.timers.enable({ apis: ['Date', 'setTimeout'], now: startedMs });

  const EVENT_CONTEXT = 'src/contexts/EventContext.tsx';
  const { hooks, draw, unmount } = hookStore();
  const hub = eventHub();
  const useActiveExpiry = make('src/hooks/useActiveExpiry.ts', 'useActiveExpiry', {
    useState: hooks.useState,
    useEffect: hooks.useEffect
  });

  const activeEvent = {
    id: 1,
    name: 'Guest LAN',
    description: '',
    startTimeUtc: new Date(startedMs - 60_000).toISOString(),
    endTimeUtc: new Date(startedMs + 60_000).toISOString(),
    colorIndex: 1,
    createdAtUtc: new Date(startedMs - 120_000).toISOString()
  };

  let activeFetches = 0;
  const EventsRoot = make(
    EVENT_CONTEXT,
    'EventProvider',
    withStubs(EVENT_CONTEXT, {
      React: { ...React, ...hooks },
      ...hooks,
      storage: { getItem: () => null, setItem: () => undefined, removeItem: () => undefined },
      getErrorMessage: (err) => String(err),
      ApiService: {
        getEvents: () => Promise.reject(new Error('Forbidden')),
        getActiveEvents: () => {
          activeFetches += 1;
          return Promise.resolve(activeFetches === 1 ? [activeEvent] : []);
        }
      },
      useAuth: () => ({
        hasSession: true,
        authMode: 'guest',
        sessionId: 'guest-1',
        isLoading: false
      }),
      useSignalR: () => ({ on: hub.on, off: hub.off, isConnected: true }),
      useTimeFilter: () => ({
        selectedEventIds: [],
        setSelectedEventIds: () => undefined,
        timeRange: 'live',
        setTimeRange: () => undefined
      }),
      useReconnectRefetch: () => undefined,
      useNewestRead: newestReadOn(hooks),
      useActiveExpiry,
      nextFutureTimestamp: eventUtils.nextFutureTimestamp,
      filterActiveEvents: eventUtils.filterActiveEvents,
      parseUtcDate: timezone.parseUtcDate,
      EventContext: { Provider: 'Provider' },
      pruneMissingEventIds: (ids) => ids,
      failedResetIncludes: () => false
    })
  );

  const render = () => draw(() => EventsRoot({ children: null, mockMode: false })).props.value;
  try {
    render();
    await turns(6);
    const before = render();
    assert.deepEqual(before.events, [], 'guest full events list is empty');
    assert.equal(before.activeEvents.length, 1, 'guest initially sees the active event');
    assert.equal(activeFetches, 1);

    t.mock.timers.tick(59_999);
    render();
    assert.equal(activeFetches, 1, 'expiry timer must not fire before the event ends');

    t.mock.timers.tick(1);
    render();
    await turns(6);
    const after = render();
    assert.ok(
      activeFetches >= 2,
      'guest EventProvider must refresh active events when the active event ends'
    );
    assert.deepEqual(after.activeEvents, [], 'guest activeEvents clears once the event ends');
  } finally {
    unmount();
  }
});
