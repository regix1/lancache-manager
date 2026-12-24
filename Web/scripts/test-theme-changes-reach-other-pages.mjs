import assert from 'node:assert/strict';
import test from 'node:test';
import { quietConsole } from './component-hooks.mjs';
import { eventNameOf, methodBody, readApi } from './live-refetch-harness.mjs';
import { rereadsAfter, signalRTypes } from './reset-readers.mjs';

/**
 * When another admin adds, edits, or deletes a theme, ThemeController broadcasts a theme-list
 * event and open ThemeManager and UserTab pages reload their theme lists without a manual reload
 * or reconnect.
 */
const IGNORED_THEME_EVENTS = new Set(['UserPreferencesUpdated', 'DefaultGuestThemeChanged']);

const eventsReachedBy = (source, method, seen = new Set()) => {
  if (seen.has(method)) return [];
  seen.add(method);

  let body;
  try {
    body = methodBody(source, method);
  } catch {
    const arrow = new RegExp(
      `(?:public|private|internal|protected)[^;{=()]*\\b${method}\\s*\\([^)]*\\)\\s*=>\\s*([^;]+);`
    ).exec(source);
    if (!arrow) return [];
    body = arrow[1];
  }

  const events = [...body.matchAll(/\b(?:Notify\w*|SendAsync)\s*\(\s*(SignalREvents\.\w+)/g)]
    .map((found) => eventNameOf(found[1]))
    .filter((name) => !IGNORED_THEME_EVENTS.has(name));

  for (const call of body.matchAll(/\b([A-Z]\w+)\s*\(/g)) {
    if (seen.has(call[1])) continue;
    events.push(...eventsReachedBy(source, call[1], seen));
  }
  return [...new Set(events)];
};

test('adding, editing, or deleting a theme announces a list event that refreshes ThemeManager and UserTab', async () => {
  const controller = readApi('Controllers/Preferences/ThemeController.cs');
  const uploadEvents = eventsReachedBy(controller, 'UploadThemeAsync');
  const deleteEvents = eventsReachedBy(controller, 'DeleteTheme');
  const cleanupEvents = eventsReachedBy(controller, 'CleanupThemes');
  const listEvents = [...new Set([...uploadEvents, ...deleteEvents, ...cleanupEvents])];

  assert.ok(
    listEvents.length > 0,
    'ThemeController sends no theme-list SignalR event beyond UserPreferencesUpdated and DefaultGuestThemeChanged'
  );

  for (const [route, events] of [
    ['UploadThemeAsync', uploadEvents],
    ['DeleteTheme', deleteEvents],
    ['CleanupThemes', cleanupEvents]
  ]) {
    assert.ok(
      events.length > 0,
      `${route} sends no theme-list SignalR event (expected one of ${JSON.stringify(listEvents)})`
    );
  }

  const event = listEvents[0];
  assert.ok(signalRTypes.SIGNALR_EVENTS.includes(event), `SIGNALR_EVENTS does not list '${event}'`);

  const themeManagerSeen = await quietConsole(() =>
    rereadsAfter(
      {
        file: 'src/components/features/management/theme/ThemeManager.tsx',
        values: { isConnected: true },
        rereads: ['loadThemes']
      },
      (socket) => socket.deliver(event)
    )
  );
  assert.deepEqual(themeManagerSeen.threw, [], `ThemeManager handler threw on '${event}'`);
  assert.ok(
    themeManagerSeen.asked.includes('loadThemes'),
    `ThemeManager did not call loadThemes when '${event}' arrived`
  );

  const userTabSeen = await quietConsole(() =>
    rereadsAfter(
      {
        file: 'src/components/features/user/UserTab.tsx',
        values: {
          isConnected: true,
          guestDefaultPushesRef: {
            current: { duration: 0, guestLock: 0, theme: 0, refreshRate: 0, refreshRateLock: 0 }
          }
        },
        rereads: ['loadGuestDefaults']
      },
      (socket) => socket.deliver(event)
    )
  );
  assert.deepEqual(userTabSeen.threw, [], `UserTab handler threw on '${event}'`);
  assert.ok(
    userTabSeen.asked.includes('loadGuestDefaults'),
    `UserTab did not call loadGuestDefaults when '${event}' arrived`
  );
});
