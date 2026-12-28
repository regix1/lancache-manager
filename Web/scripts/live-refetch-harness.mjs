import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { sourceFiles, tokens } from './source-contracts.mjs';
import { answerGet, answers, GUEST, openTab, pickOption, resize } from './tab-page.mjs';
import {
  builtAppOrigin,
  operationRunRow,
  server,
  settle,
  translator
} from './transpile-module.mjs';

/**
 * Shared by the browser tests that check what an open page does when the server tells it, over the
 * live connection, that rows or settings changed. `serverSends` reads what a server method sends
 * from the server's own C# source, so a test sends exactly that and follows any change to the event
 * name or its argument. The rest is the faked app those tests open: a signed-in admin, an empty
 * dashboard batch, an empty Downloads page, and a log of the requests the page makes.
 */

/** The text of the file at `relativePath` under Api/LancacheManager. */
export const readApi = (relativePath) =>
  readFileSync(new URL(`../../Api/LancacheManager/${relativePath}`, import.meta.url), 'utf8');

/** OperationType member -> the camelCase wire string `ToWireString` sends. */
export const wireStrings = new Map(
  [
    ...readApi('Models/Operations/OperationType.cs').matchAll(
      /OperationType\.(\w+)\s*=>\s*"(\w+)"/g
    )
  ].map(([, member, wire]) => [member, wire])
);

export const wireOf = (member) => {
  const wire = wireStrings.get(member);
  assert.ok(wire, `OperationType.${member} has no wire string in ToWireString`);
  return wire;
};

let apiSourceTexts;
/** The text of every shipped C# source file, read on first use. */
const apiSources = () => {
  apiSourceTexts ??= sourceFiles()
    .filter(({ file }) => file.endsWith('.cs'))
    .map(({ text }) => text);
  return apiSourceTexts;
};

/** Index of the bracket that closes the one at `open`, skipping strings, characters and comments. */
const closingIndex = (text, open) => {
  const found = tokens(text);
  const bracket = found.find((token) => token.offset === open);
  assert.ok(bracket?.pair !== undefined, `no closing bracket for ${text.slice(open, open + 60)}`);
  return found[bracket.pair].offset;
};

/** Splits `text` on commas that sit outside every bracket, generic type list, string and comment. */
const topLevelParts = (text) => {
  const found = tokens(text);
  const parts = [];
  let start = 0;
  let angles = 0;
  for (let index = 0; index < found.length; index += 1) {
    const token = found[index];
    if (token.pair > index) index = token.pair;
    else if (token.text === '<') angles += 1;
    else if (token.text === '>' && angles > 0) angles -= 1;
    else if (token.text === ',' && angles === 0) {
      parts.push(text.slice(start, token.offset).trim());
      start = token.offset + 1;
    }
  }
  const last = text.slice(start).trim();
  if (last) parts.push(last);
  return parts;
};

/** The body of the method `name` declared in `source`, braces excluded. */
export const methodBody = (source, name) => {
  const declaration = new RegExp(
    `(?:public|private|internal|protected)[^;{=()]*\\b${name}\\s*\\(`
  ).exec(source);
  assert.ok(declaration, `no method ${name} in the server source`);
  const parametersEnd = closingIndex(source, declaration.index + declaration[0].length - 1);
  const open = source.indexOf('{', parametersEnd);
  return source.slice(open + 1, closingIndex(source, open));
};

const signalREvents = readApi('Hubs/SignalREvents.cs');
export const eventNameOf = (expression) => {
  const constant = /^SignalREvents\.(\w+)$/.exec(expression.trim());
  assert.ok(constant, `cannot read the event name ${expression}`);
  const declared = new RegExp(`const\\s+string\\s+${constant[1]}\\s*=\\s*"([^"]+)"`).exec(
    signalREvents
  );
  assert.ok(declared, `SignalREvents declares no ${constant[1]}`);
  return declared[1];
};

/** The wire name System.Text.Json's camelCase policy gives a C# member name. */
const camelCase = (name) => {
  const upper = /^[A-Z]+/.exec(name)?.[0] ?? '';
  if (upper.length <= 1 || upper.length === name.length) {
    return name.slice(0, upper.length).toLowerCase() + name.slice(upper.length);
  }
  return upper.slice(0, -1).toLowerCase() + name.slice(upper.length - 1);
};

const enumValue = (typeName, member) => {
  const source = apiSources().find((text) => new RegExp(`\\benum\\s+${typeName}\\b`).test(text));
  if (!source) return undefined;
  const declaration = new RegExp(
    `(\\[[^\\]]*\\]\\s*)*[^;{}]*\\benum\\s+${typeName}\\b[^{]*\\{`
  ).exec(source);
  const open = declaration.index + declaration[0].length - 1;
  const members = topLevelParts(source.slice(open + 1, closingIndex(source, open)))
    .map((part) => part.replace(/\[[^\]]*\]/g, '').trim())
    .filter(Boolean);
  if (/JsonStringEnumConverter/.test(declaration[0])) return member;
  let next = 0;
  for (const part of members) {
    const [name, explicit] = part.split('=').map((piece) => piece.trim());
    const value = explicit === undefined ? next : Number(explicit);
    if (name === member) return value;
    next = value + 1;
  }
  return undefined;
};

/**
 * A C# expression as the JSON value the server writes. A literal is read as written; any other
 * expression is answered by `valueOf` (the test's stand-in for a value only known at run time) and
 * otherwise by `stand`.
 */
const literalValue = (expression, stand, valueOf) => {
  const text = expression.trim();
  if (/^".*"$/s.test(text)) return JSON.parse(text);
  if (text === 'true' || text === 'false') return text === 'true';
  if (text === 'null') return null;
  if (/^-?\d+(\.\d+)?[mMdDfFlL]?$/.test(text)) return Number(text.replace(/[mMdDfFlL]$/, ''));
  const chosen = valueOf?.(text);
  if (chosen !== undefined) return chosen;
  const nameOf = /^nameof\(\s*([\w.]+)\s*\)$/.exec(text);
  if (nameOf) return nameOf[1].split('.').at(-1);
  const member = /^(\w+)\.(\w+)$/.exec(text);
  if (member) {
    const value = enumValue(member[1], member[2]);
    if (value !== undefined) return value;
  }
  return stand;
};

/** The JSON object the server writes for `new TypeName(args) { inits }`, from the type's declaration. */
const recordJson = (typeName, argumentText, initializerText, valueOf) => {
  const source = apiSources().find((text) =>
    new RegExp(`\\b(?:record|class)\\s+${typeName}\\b`).test(text)
  );
  assert.ok(source, `no declaration of ${typeName} in the server source`);
  const declaration = new RegExp(`\\b(?:record|class)\\s+${typeName}\\b\\s*`).exec(source);
  let cursor = declaration.index + declaration[0].length;
  const json = {};
  const positional = [];
  if (source[cursor] === '(') {
    const end = closingIndex(source, cursor);
    for (const parameter of topLevelParts(source.slice(cursor + 1, end))) {
      const [head, fallback] = parameter.replace(/\[[^\]]*\]/g, '').split('=');
      const name = head.trim().split(/\s+/).at(-1);
      positional.push(name);
      json[camelCase(name)] = fallback === undefined ? null : literalValue(fallback, null);
    }
    cursor = end + 1;
  }
  const bodyStart = source.slice(cursor).search(/[{;]/) + cursor;
  if (source[bodyStart] === '{') {
    const body = source.slice(bodyStart + 1, closingIndex(source, bodyStart));
    const property =
      /public\s+[\w<>?,.[\]\s]+?\s+(\w+)\s*(?:\{[^}]*\}\s*(?:=\s*([^;]+))?;|=>\s*([^;]+);)/g;
    for (const found of body.matchAll(property)) {
      const value = found[2] ?? found[3];
      json[camelCase(found[1])] = value === undefined ? null : literalValue(value, null);
    }
  }
  topLevelParts(argumentText ?? '').forEach((argument, index) => {
    const named = /^(\w+)\s*:\s*([^]*)$/.exec(argument);
    const name = named ? named[1] : positional[index];
    if (name) json[camelCase(name)] = literalValue(named ? named[2] : argument, 1, valueOf);
  });
  for (const assignment of topLevelParts(initializerText ?? '')) {
    const [name, value] = assignment.split(/=(.*)/s).map((piece) => piece.trim());
    json[camelCase(name)] = literalValue(value, 1, valueOf);
  }
  return json;
};

/** The JSON the server writes on the wire for the C# argument `expression`. */
const wireJsonOf = (expression, valueOf) => {
  if (expression === undefined || expression.trim() === 'null') return null;
  const text = expression.trim();
  if (/^new\s*\{/.test(text)) {
    const open = text.indexOf('{');
    return Object.fromEntries(
      topLevelParts(text.slice(open + 1, closingIndex(text, open))).map((member) => {
        const [name, value] = member.split(/=(.*)/s).map((piece) => piece?.trim());
        return value === undefined
          ? [camelCase(name.split('.').at(-1)), literalValue(name, 1, valueOf)]
          : [camelCase(name), literalValue(value, 1, valueOf)];
      })
    );
  }
  const created = /^new\s+([\w.]+)\s*/.exec(text);
  if (!created) return literalValue(text, {}, valueOf);
  let cursor = created[0].length;
  let argumentText;
  let initializerText;
  if (text[cursor] === '(') {
    const end = closingIndex(text, cursor);
    argumentText = text.slice(cursor + 1, end);
    cursor = end + 1;
  }
  const initializer = text.indexOf('{', cursor);
  if (initializer !== -1) {
    initializerText = text.slice(initializer + 1, closingIndex(text, initializer));
  }
  return recordJson(created[1].split('.').at(-1), argumentText, initializerText, valueOf);
};

const notifier = readApi('Infrastructure/Services/SignalRNotificationService.cs');

/** The events the notifier itself adds to a send whose argument is the history refresh. */
const notifierAddsForHistory = (() => {
  const marker = notifier.indexOf('data is SignalRNotifications.HistoryRefresh');
  if (marker === -1) return [];
  const open = notifier.indexOf('{', marker);
  const block = notifier.slice(open, closingIndex(notifier, open));
  return [...block.matchAll(/(?:SendAsync|NotifyAllAsync)\(\s*(SignalREvents\.\w+)/g)].map(
    (found) => eventNameOf(found[1])
  );
})();

/** Every message `body` sends over the live connection, in order, as [event name, json]. */
const messagesSentBy = (body, valueOf) => {
  const messages = [];
  const calls =
    /\b(?:_notifications|notifications|_signalR|signalR)\s*\.\s*(\w+)\s*\(|\b(NotifyAllAsync|NotifyAllFireAndForget)\s*\(/g;
  for (const call of body.matchAll(calls)) {
    const method = call[1] ?? call[2];
    const open = call.index + call[0].length - 1;
    const parts = topLevelParts(body.slice(open + 1, closingIndex(body, open)));
    if (method === 'NotifyAllAsync' || method === 'NotifyAllFireAndForget') {
      if (call[1] === undefined && !/SignalREvents\./.test(parts[0] ?? '')) continue;
      const json = wireJsonOf(parts[1], valueOf);
      messages.push([eventNameOf(parts[0]), json]);
      if (parts[1] && /\bHistoryRefresh\b/.test(parts[1])) {
        for (const added of notifierAddsForHistory) messages.push([added, json]);
      }
    } else if (new RegExp(`\\b${method}\\s*\\(`).test(notifier)) {
      messages.push(...messagesSentBy(methodBody(notifier, method), valueOf));
    }
  }
  return messages;
};

/**
 * What the server method `method` in `relativeFile` (under Api/LancacheManager) sends over the live
 * connection, as [event name, json] pairs. `valueOf(expression)` gives the value of a C# expression
 * that is not a literal, or undefined to leave a stand-in.
 */
export const serverSends = (relativeFile, method, valueOf) =>
  messagesSentBy(methodBody(readApi(relativeFile), method), valueOf);

/**
 * The signed-in main admin of `answers` on a finished install, on the Live refresh rate so no
 * interval holds a fetch.
 */
export const adminAnswers = { ...answers(), '/api/system/refresh-rate': { refreshRate: 'LIVE' } };

/** A dashboard batch whose Downloads card lists `groups`. */
export const dashboardBatch = (groups = []) => ({
  cache: null,
  clients: [],
  services: [],
  dashboard: null,
  downloadTotals: null,
  filteredDownloadTotals: null,
  serviceOptions: [],
  clientOptions: [],
  recentDownloads: { groups, rows: [] },
  detection: { hasCachedResults: false },
  sparklines: null,
  hourlyActivity: null,
  cacheSnapshot: null
});

/** Signed-in admin answers of a filled Dashboard: a scanned cache, 7 days of Steam traffic and no download now. */
export const dashboardAnswers = () => ({
  ...adminAnswers,
  '/api/dashboard/batch': {
    ...dashboardBatch(),
    cache: {
      totalCacheSize: 2000 * GB,
      configuredCacheSize: 2000 * GB,
      driveCapacity: 4000 * GB,
      usedCacheSize: 850 * GB,
      freeCacheSize: 1150 * GB,
      usagePercent: 42.5,
      totalFiles: 1234567,
      serviceSizes: { steam: 700 * GB },
      hasCacheScan: true,
      cacheScanTimestampUtc: '2026-12-20T10:00:00Z',
      cacheScanTotalBytes: 850 * GB
    },
    dashboard: {
      totalBandwidthSaved: 500 * GB,
      totalAddedToCache: 200 * GB,
      totalServed: 700 * GB,
      cacheHitRatio: 0.714,
      activeDownloads: 0,
      uniqueClients: 3,
      topService: 'steam',
      prefillSeparated: false,
      period: {
        duration: '7d',
        since: null,
        bandwidthSaved: 500 * GB,
        addedToCache: 200 * GB,
        totalServed: 700 * GB,
        hitRatio: 0.714,
        downloads: 42
      },
      serviceBreakdown: [{ service: 'steam', bytes: 700 * GB, percentage: 100 }],
      lastUpdated: '2026-12-24T12:00:00Z'
    }
  },
  '/api/speeds/current': idleSpeeds,
  '/api/speeds/history': { totalBytes: 0 },
  '/api/events': [],
  '/api/game-images/available': { images: [] }
});

/** Signed-in admin answers pinned to `theme`, with an empty dashboard and optional route overrides. */
export const themeAnswers = (theme, overrides = {}) => ({
  ...adminAnswers,
  '/api/dashboard/batch': dashboardBatch(),
  '/api/prefill-admin/sessions/active': [],
  '/api/user-preferences': {
    ...adminAnswers['/api/user-preferences'],
    selectedTheme: theme
  },
  ...overrides
});

export const iso = (offsetSec) => new Date(Date.now() + offsetSec * 1000).toISOString();

/** An event row from its id, name, start and end times (ISO UTC strings). */
export const eventRow = (id, name, startTimeUtc, endTimeUtc) => ({
  id,
  name,
  description: '',
  startTimeUtc,
  endTimeUtc,
  colorIndex: 1,
  createdAtUtc: startTimeUtc
});

/** An event that began an hour ago and ends in an hour. */
export const runningEvent = eventRow(1, 'Harbor LAN', iso(-3600), iso(3600));

/** The answers of the three Grafana settings, public by default; `security` changes the access one. */
export const grafanaAnswers = (security = {}) => ({
  '/api/metrics/security': {
    requiresAuthentication: false,
    source: 'default',
    canToggle: true,
    envVarValue: false,
    ...security
  },
  '/api/metrics/interval': { interval: 10 },
  '/api/metrics/game-limit': { gameLimit: 100 }
});

/**
 * `themeAnswers` with the schedule cards and the scheduled prefill table filled: a running Steam
 * container, a stopped Xbox container, a Battle.net container downloading one run, and no Epic or
 * Riot container.
 */
export const schedulesAnswers = (theme) => {
  const sched = (key, extra = {}) => ({
    key,
    intervalHours: 24,
    customSchedule: null,
    runOnStartup: false,
    isRunning: false,
    lastRunUtc: iso(-7200),
    nextRunUtc: iso(3600 * 20),
    notificationMode: 'all',
    notificationDisplayMode: 'full',
    notificationDisplayModeOverridden: false,
    supportsNotifications: true,
    ...extra
  });
  const svcConfig = (serviceId) => ({
    serviceId,
    persistenceMode: null,
    schedules: [
      {
        id: `${serviceId}-1`,
        name: `${serviceId} nightly`,
        enabled: true,
        intervalHours: 24,
        customSchedule: null,
        preset: 'Recent',
        selectedAppIds: [],
        topCount: null,
        operatingSystems: ['Windows'],
        force: false,
        maxConcurrency: { mode: 'Auto', value: null }
      }
    ]
  });
  const container = (service, extra) => ({
    sessionId: `pc-${service}`,
    service,
    isRunning: true,
    isAuthenticated: true,
    daemonAuthExpiresAtUtc: null,
    authExpiresAtUtc: iso(86400 * 20),
    needsRelogin: false,
    activeRunCount: 0,
    runs: [],
    ...extra
  });
  return themeAnswers(theme, {
    '/api/system/schedules': [
      sched('gameDetection', { isRunning: true, scanMode: 'full', runNowScanType: 'full' }),
      sched('cacheReconciliation'),
      sched('scheduledPrefill')
    ],
    '/api/system/schedules/scheduledPrefill/config': {
      version: 7,
      maxServiceRuntime: '04:00:00',
      stallTimeout: '00:30:00',
      persistenceMode: 'keepAcrossRestart',
      steam: svcConfig('Steam'),
      epic: svcConfig('Epic'),
      xbox: svcConfig('Xbox'),
      battleNet: svcConfig('BattleNet'),
      riot: svcConfig('Riot')
    },
    '/api/system/schedules/scheduledPrefill/schedule': [
      'Steam',
      'Epic',
      'Xbox',
      'BattleNet',
      'Riot'
    ].map((serviceId) => ({
      serviceId,
      scheduleId: `${serviceId}-1`,
      name: `${serviceId} nightly`,
      intervalHours: 24,
      customSchedule: null,
      enabled: true,
      isRunning: false,
      operationId: null,
      lastRunUtc: iso(-7200),
      nextRunUtc: iso(3600 * 20)
    })),
    '/api/system/prefill/persistent/list': [
      container('Steam', {}),
      container('Xbox', { isRunning: false, isAuthenticated: false }),
      container('BattleNet', { activeRunCount: 1 })
    ],
    '/api/system/schedules/history': {
      items: [],
      page: 1,
      pageSize: 20,
      totalCount: 0,
      totalPages: 0
    },
    '/api/operations/runs': { runs: [], revision: 1 }
  });
};

/** Opens the custom minutes box from a `ScheduleIntervalPicker` trigger without scrolling the page. */
export const openMinutesBox = async (page, trigger, t) => {
  await trigger.evaluate((element) => element.click());
  await page.evaluate(settle);
  const label = t('management.schedules.intervals.custom');
  await page.locator('.ed-dropdown [role="option"]', { hasText: label }).first().click();
  await page.locator('.schedule-interval-popover').waitFor({ state: 'visible' });
  await page.evaluate(settle);
};

/** Opens Management > Schedules, every request answered by `route`. */
export const openSchedules = (browser, { route, width = 1440 }) =>
  openTab(browser, {
    width,
    language: 'en',
    stored: { selectedTheme: 'dark-default', 'management-active-section': 'schedules' },
    route,
    tab: 'management',
    shown: '.scheduled-prefill-schedule-table__cell--interval'
  });

/** Opens the "Edit schedule" dialog of the "Steam nightly" row. */
export const openPrefillDialog = async (page, t) => {
  const row = page
    .locator('.scheduled-prefill-schedule-table__row')
    .filter({ hasText: 'Steam nightly' })
    .first();
  await row.locator('.scheduled-prefill-schedule-table__cell--action button').first().click();
  await page.evaluate(settle);
  await page
    .getByText(t('management.schedules.services.scheduledPrefill.config.records.edit'), {
      exact: true
    })
    .last()
    .click();
  const dialog = page.locator('.scheduled-prefill-focused-dialog');
  await dialog.waitFor();
  await page.evaluate(settle);
  return dialog;
};

/** Picks `optionLabel` in a `ScheduleIntervalPicker` and returns the custom schedule dialog it opens. */
export const openCustomDialog = async (page, trigger, optionLabel) => {
  await pickOption(page, trigger, optionLabel);
  const dialog = page.locator('[role="dialog"]').last();
  await dialog.waitFor();
  await page.evaluate(settle);
  return dialog;
};

/** Opens Management > Schedules > "Steam nightly" > Edit schedule dialog. */
export const openScheduleEditor = async (browser, { width, height, t }) => {
  const { context, page } = await openSchedules(browser, {
    route: server(schedulesAnswers('dark-default')),
    width
  });
  if (height !== undefined) {
    await page.setViewportSize({ width, height });
    await page.evaluate(settle);
  }
  const dialog = await openPrefillDialog(page, t);
  const trigger = dialog.locator('.schedule-interval-picker .ed-trigger');
  return { context, page, dialog, trigger };
};

/** Opens Management > Preferences, where the themes are, every request answered by `route`. */
export const openThemes = (browser, route, t) =>
  openTab(browser, {
    width: 1440,
    language: 'en',
    stored: { 'management-active-section': 'preferences' },
    route,
    tab: 'management',
    shown: `button[aria-label="${t('management.actions.menuLabel')}"]`
  });

/** Opens the "Create new theme" dialog of that page. */
export const openCreateTheme = async (page, t) => {
  await page
    .locator(`button[aria-label="${t('management.actions.menuLabel')}"]`)
    .first()
    .click();
  await page.evaluate(settle);
  await page.getByText(t('management.themes.createNewTheme'), { exact: true }).first().click();
  const dialog = page.locator('[role="dialog"]').last();
  await dialog.waitFor({ state: 'visible' });
  await page.evaluate(settle);
  return dialog;
};

/** The card of theme `name` of that page. */
export const themeCard = (page, name) =>
  page.locator('.grid > *', { has: page.getByText(name, { exact: true }) }).first();

/** Opens the menu on the card of theme `name` of that page. */
export const openThemeMenu = async (page, name) => {
  await themeCard(page, name).locator('button').last().click();
  await page.evaluate(settle);
};

/** Opens the edit dialog of theme `name` of that page. */
export const openEditTheme = async (page, t, name) => {
  await openThemeMenu(page, name);
  await page.getByText(t('management.themes.actions.editTheme'), { exact: true }).click();
  const dialog = page.locator('[role="dialog"]').last();
  await dialog.waitFor({ state: 'visible' });
  await page.evaluate(settle);
  return dialog;
};

/** The signed-in admin's answers with full schedule cards, an empty dashboard and `runs` listed. */
export const makeBaseStub = (runs) => ({
  ...adminAnswers,
  '/api/system/schedules/notification-display-mode': { mode: 'full' },
  '/api/system/schedules': [],
  '/api/dashboard/batch': dashboardBatch(),
  '/api/operations/runs': { runs, revision: 999 }
});

/** Twelve game removals that wait their turn, more notification cards than a window holds. */
export const TWELVE_RUNS = Array.from({ length: 12 }, (_, index) =>
  operationRunRow(`op-many-${index}`, {
    operationType: 'gameRemoval',
    name: `Game Cache Removal (Game ${index})`,
    target: `Game ${index}`,
    status: 'queued'
  })
);

/**
 * How often the page `tab` of the built app reads `path` while it opens (until `shown`), and after
 * `act` ran on the open page. An account is given `answer`; with `guest` the reader is a guest, whom
 * the server refuses.
 */
export const countReads = async (browser, { tab, shown, path, answer, guest = false, act }) => {
  const stub = makeBaseStub([]);
  if (guest) stub['/api/auth/status'] = { ...stub['/api/auth/status'], ...GUEST };
  let reads = 0;
  const { context, page, hub } = await openTab(browser, {
    width: 1440,
    language: 'en',
    tab,
    shown,
    route: answerGet(
      path,
      (route) => {
        reads += 1;
        return route.fulfill(guest ? { status: 403, json: {} } : { json: answer });
      },
      stub
    )
  });
  try {
    await hub.handshakesReach(1);
    await page.evaluate(settle);
    const opened = reads;
    await act(hub);
    await page.waitForTimeout(1000);
    return { opened, after: reads - opened };
  } finally {
    await context.close();
  }
};

/** The stored answer of one finished repeated-miss corruption scan that flagged `chunks` Steam chunks. */
export const cachedCorruptionScan = (chunks, scanId = '11111111-1111-4111-8111-111111111111') => ({
  hasCachedResults: true,
  scanId,
  contractVersion: 4,
  detectionMethod: 'repeated_miss',
  settings: {
    threshold: 3,
    lookbackDays: 30,
    minStableAgeSeconds: null,
    maxPrefixBytes: null
  },
  corruptionCounts: { steam: chunks },
  detectionCounts: { repeated_miss: chunks },
  coverage: null,
  totalServicesWithCorruption: 1,
  totalCorruptedChunks: chunks,
  lastDetectionTime: '2026-12-07T08:00:00Z'
});

/**
 * Opens the Dashboard at `width` on the Live range with no downloads to show. With `held`, the
 * dashboard batch read is never answered, so the cards stay in their loading state.
 */
export const openEmptyDashboard = async (browser, width, { held = false } = {}) => {
  const answer = server(adminAnswers);
  const route = async (route) => {
    if (route.request().url().startsWith(`${builtAppOrigin}/api/dashboard/batch`)) {
      if (!held) await route.fulfill({ json: dashboardBatch() });
    } else {
      await answer(route);
    }
  };
  const opened = await openTab(browser, {
    width,
    language: 'en',
    stored: { lancache_time_range: 'live' },
    route,
    tab: 'dashboard',
    shown: `.recent-downloads-panel ${held ? '.recent-downloads-skeleton' : '.empty-state'}`
  });
  await resize(opened.page, width);
  await opened.page.evaluate(settle);
  return opened;
};

/**
 * The height in px each card of the Dashboard analytics row drew with nothing to show, by window
 * width, while the cards had a set height: [Service Analytics, Downloads]. Measured on the built app
 * opened by `openEmptyDashboard`, with `getBoundingClientRect()`.
 */
export const EMPTY_HEIGHTS = {
  320: [818, 608],
  390: [818, 608],
  1024: [814, 814],
  1440: [602, 602]
};

// The height in px each card draws, by width, while loading: [Service Analytics, Downloads]. Service
// Analytics is as high as with five services loaded, and from 1024 px the two cards are level.
// The empty heights are `EMPTY_HEIGHTS`.
export const LOADING_HEIGHTS = {
  320: [768, 672],
  390: [838, 608],
  1024: [798, 798],
  1440: [589, 589]
};

/** How far under its earlier height a card may draw, in px. */
export const SLACK_PX = 2;

const BATCH_GB = 1024 ** 3;
const BATCH_SERVICES = [
  'steam',
  'epicgames',
  'blizzard',
  'riot',
  'wsus',
  'xbox',
  'origin',
  'ubisoft',
  'sony',
  'nintendo',
  'gog',
  'rockstar',
  'warframe',
  'wargaming',
  'arenanet',
  'bsg',
  'cod',
  'daybreak',
  'frontier',
  'nexusmods'
];
const BATCH_GAMES = [
  'Counter-Strike 2',
  'Fortnite',
  'World of Warcraft',
  'Valorant',
  'Halo Infinite',
  "Baldur's Gate 3",
  'Elden Ring',
  'Cyberpunk 2077',
  'Dota 2',
  'Apex Legends',
  'Path of Exile 2',
  'Helldivers 2',
  'Starfield',
  'Monster Hunter Wilds',
  'Destiny 2',
  'Diablo IV',
  'Overwatch 2',
  'Rocket League',
  'Rust',
  'Terraria'
];

/** A populated dashboard batch with `servicesCount` services, `downloadsCount` groups and `gamesCount` games. */
export const buildBatch = ({ servicesCount = 7, downloadsCount = 5, gamesCount = 6 } = {}) => {
  const services = Array.from({ length: servicesCount }, (_, index) => {
    const service = BATCH_SERVICES[index % BATCH_SERVICES.length];
    const totalBytes = Math.round((200 - index * 8) * BATCH_GB);
    const hitBytes = Math.round(totalBytes * 0.65);
    return {
      service,
      totalBytes,
      totalCacheHitBytes: hitBytes,
      totalCacheMissBytes: totalBytes - hitBytes,
      cacheHitPercent: 65,
      totalDownloads: 20 + index
    };
  });

  const groups = Array.from({ length: downloadsCount }, (_, index) => {
    const service = BATCH_SERVICES[index % BATCH_SERVICES.length];
    const totalBytes = Math.round((40 - (index % 20)) * BATCH_GB);
    const cacheHitBytes = Math.round(totalBytes * 0.6);
    return {
      id: `grp-${index}`,
      name: BATCH_GAMES[index % BATCH_GAMES.length],
      type: 'game',
      service,
      totalBytes,
      cacheHitBytes,
      cacheMissBytes: totalBytes - cacheHitBytes,
      count: 10 + index,
      firstSeen: '2026-12-01T10:00:00Z',
      lastSeen: `2026-12-07T08:${String(59 - (index % 50)).padStart(2, '0')}:00Z`,
      isEvicted: false,
      isPartiallyEvicted: false,
      hasRealGameName: true,
      clientIps: ['10.0.0.1'],
      downloadIds: [100 + index]
    };
  });

  const games = Array.from({ length: gamesCount }, (_, index) => ({
    game_name: BATCH_GAMES[index % BATCH_GAMES.length],
    service: BATCH_SERVICES[index % Math.min(servicesCount || 1, 6)],
    cache_files_found: 50,
    total_size_bytes: Math.round((45 - index * 1.5) * BATCH_GB),
    sample_urls: [],
    datasources: ['default']
  }));
  const gamesBytes = games.reduce((sum, item) => sum + item.total_size_bytes, 0);

  const totalBytes = services.reduce((sum, item) => sum + item.totalBytes, 0);
  const hitBytes = services.reduce((sum, item) => sum + item.totalCacheHitBytes, 0);

  return {
    ...dashboardBatch(groups),
    services,
    dashboard: {
      totalBandwidthSaved: hitBytes,
      totalAddedToCache: totalBytes - hitBytes,
      totalServed: totalBytes,
      cacheHitRatio: totalBytes > 0 ? (hitBytes / totalBytes) * 100 : 0,
      activeDownloads: 0,
      activeClients: 0
    },
    filteredDownloadTotals: {
      totalBytes,
      cacheHitBytes: hitBytes,
      cacheMissBytes: totalBytes - hitBytes
    },
    serviceOptions: services.map((item) => ({
      service: item.service,
      count: item.totalDownloads
    })),
    clientOptions: downloadsCount > 0 ? ['10.0.0.1'] : [],
    detection: {
      hasCachedResults: gamesCount > 0,
      games,
      services: [],
      games_on_disk_bytes: gamesBytes,
      totalGamesDetected: gamesCount,
      totalServicesDetected: 0,
      lastDetectionTime: '2026-12-07T08:00:00Z'
    }
  };
};

export const ROW = '.dashboard-analytics-row';
export const BELOW_SECTION = '.dashboard-widget-grid';
export const HELD_PROP = '--dashboard-analytics-held-height';

/**
 * Opens the dashboard on the live range at `width`, answering the batch with `batch` and the
 * speeds with `speeds`; `routeHook` may answer a request first by returning true.
 */
export const openWithBatch = async (
  browser,
  { width = 1440, batch, speeds = idleSpeeds, routeHook }
) => {
  const answer = server({
    ...adminAnswers,
    '/api/dashboard/batch': batch,
    '/api/speeds/current': speeds,
    '/api/games/detect/cached': batch.detection
  });
  const route = routeHook
    ? async (reqRoute) => {
        if (await routeHook(reqRoute, answer)) return;
        await answer(reqRoute);
      }
    : answer;
  return openTab(browser, {
    width,
    language: 'en',
    stored: { lancache_time_range: 'live' },
    route,
    tab: 'dashboard',
    shown: ROW
  });
};

/**
 * Runs in the page: the dashboard analytics row's geometry, its held height, both cards' lists,
 * scroll boxes, footers and overflow, and the top of the section below.
 */
export const readGeometry = ({ rowSel, serviceSel, downloadsSel, belowSel, heldProp }) => {
  const doc = globalThis.document;
  const row = doc.querySelector(rowSel);
  const service = doc.querySelector(serviceSel);
  const downloads = doc.querySelector(downloadsSel);
  const below = doc.querySelector(belowSel);
  const y = globalThis.scrollY;
  const rect = (el) => {
    if (!el) return null;
    const r = el.getBoundingClientRect();
    return {
      top: r.top + y,
      bottom: r.bottom + y,
      left: r.left,
      right: r.right,
      width: r.width,
      height: r.height
    };
  };
  const listMetrics = (card, viewportSel, rowItemSel) => {
    const vp = card?.querySelector(viewportSel);
    const items = vp ? [...vp.querySelectorAll(rowItemSel)] : [];
    const vpRect = rect(vp);
    const lastItem = items.length > 0 ? rect(items.at(-1)) : null;
    const scrolls = vp ? vp.scrollHeight > vp.clientHeight + 1 : false;
    const underLastRow =
      vpRect && lastItem && !scrolls ? Math.round((vpRect.bottom - lastItem.bottom) * 10) / 10 : 0;
    return {
      hasViewport: vp !== null,
      itemCount: items.length,
      clientHeight: vp?.clientHeight ?? 0,
      scrollHeight: vp?.scrollHeight ?? 0,
      scrolls,
      underLastRow,
      vpBottom: vpRect?.bottom ?? null
    };
  };
  const footerLine = (card) => {
    const f = card?.querySelector('.dash-range-footer');
    return f ? Math.round((f.getBoundingClientRect().bottom + y) * 10) / 10 : null;
  };
  const scrollBoxes = (card) =>
    [...(card?.querySelectorAll('.csb-viewport') ?? [])]
      .filter((el) => el.getBoundingClientRect().height > 0)
      .map((el) => ({
        clientHeight: el.clientHeight,
        scrollHeight: el.scrollHeight,
        scrolls: el.scrollHeight > el.clientHeight + 1,
        overflowY: globalThis.getComputedStyle(el).overflowY
      }));
  const cardGapAboveFooter = (card) => {
    if (!card) return 0;
    const footer = card.querySelector('.dash-range-footer');
    if (!footer) return 0;
    const footerRect = footer.getBoundingClientRect();
    const children = [...card.children].filter((child) => {
      if (child === footer) return false;
      const r = child.getBoundingClientRect();
      return r.height > 0 && r.bottom <= footerRect.top + 1;
    });
    if (children.length === 0) return 0;
    const prevBottom = Math.max(...children.map((child) => child.getBoundingClientRect().bottom));
    return Math.round((footerRect.top - prevBottom) * 10) / 10;
  };
  const rdlOverflowingChildren = [...(downloads?.querySelectorAll('.rdl-row') ?? [])].reduce(
    (count, rowEl) => {
      const rb = rowEl.getBoundingClientRect();
      const spilled = [...rowEl.querySelectorAll('*')].some((child) => {
        const cb = child.getBoundingClientRect();
        return cb.width > 0 && cb.height > 0 && cb.right > rb.right + 1;
      });
      return count + (spilled ? 1 : 0);
    },
    0
  );
  const visibleFullRdlRows = (() => {
    const vp = downloads?.querySelector('.rdl-scroll > .csb-viewport');
    const cardBox = downloads?.getBoundingClientRect();
    if (!vp || !cardBox) return 0;
    const vpBox = vp.getBoundingClientRect();
    const top = Math.max(cardBox.top, vpBox.top);
    const bottom = Math.min(cardBox.bottom, vpBox.bottom);
    return [...vp.querySelectorAll('.rdl-row')].filter((rowEl) => {
      const b = rowEl.getBoundingClientRect();
      return b.top >= top - 1 && b.bottom <= bottom + 1;
    }).length;
  })();

  return {
    innerWidth: globalThis.innerWidth,
    pageOverflow: doc.documentElement.scrollWidth > doc.documentElement.clientWidth + 1,
    heldValue: row?.style.getPropertyValue(heldProp).trim() ?? '',
    row: rect(row),
    service: rect(service),
    downloads: rect(downloads),
    belowTop: below ? Math.round((below.getBoundingClientRect().top + y) * 10) / 10 : null,
    serviceFooter: footerLine(service),
    downloadsFooter: footerLine(downloads),
    serviceList: listMetrics(service, '.legend-scroll > .csb-viewport', '.legend-item'),
    downloadsList: listMetrics(downloads, '.rdl-scroll > .csb-viewport', '.rdl-row'),
    serviceScrollBoxes: scrollBoxes(service),
    downloadsScrollBoxes: scrollBoxes(downloads),
    serviceGapAboveFooter: cardGapAboveFooter(service),
    downloadsGapAboveFooter: cardGapAboveFooter(downloads),
    serviceOverflowX: service ? service.scrollWidth > service.clientWidth + 1 : false,
    downloadsOverflowX: downloads ? downloads.scrollWidth > downloads.clientWidth + 1 : false,
    rdlOverflowingChildren,
    visibleFullRdlRows
  };
};

/**
 * Runs in the page: the room between each dashboard well's edges and its first and last rows'
 * content (Service Analytics legend or compare rows in `analyticsCard`, Recent Downloads rows in
 * `downloadsCard`), in tenths of a px; a part is `null` when its well or rows are not drawn. The
 * legend part also lists each row's gaps above its label and below its share bar.
 */
export const measureWellEdges = ({ analyticsCard, downloadsCard }) => {
  const doc = globalThis.document;
  const tenths = (value) => Math.round(value * 10) / 10;
  const innerBox = (element) => {
    const rect = element.getBoundingClientRect();
    const style = globalThis.getComputedStyle(element);
    return {
      top: rect.top + parseFloat(style.borderTopWidth),
      bottom: rect.bottom - parseFloat(style.borderBottomWidth),
      left: rect.left + parseFloat(style.borderLeftWidth),
      right: rect.right - parseFloat(style.borderRightWidth)
    };
  };

  const result = {
    innerWidth: globalThis.innerWidth,
    pageOverflow: doc.documentElement.scrollWidth > doc.documentElement.clientWidth + 1,
    legend: null,
    compare: null,
    downloads: null
  };

  const saCard = doc.querySelector(analyticsCard);
  const saWell = saCard?.querySelector('.analytics-list-container');
  if (saWell) {
    const well = innerBox(saWell);
    const header = saWell.querySelector('.analytics-list-header');
    const contentTop = header ? header.getBoundingClientRect().bottom : well.top;
    const viewport = saWell.querySelector('.csb-viewport');
    const scrolls = viewport ? viewport.scrollHeight > viewport.clientHeight + 1 : false;
    const legendItems = [...saWell.querySelectorAll('.legend-item')];
    if (legendItems.length > 0) {
      // A scrolling list shows its first row at the top and its last row at the end of the scroll.
      if (scrolls) viewport.scrollTop = 0;
      const firstLabel = legendItems[0].querySelector('.legend-label')?.getBoundingClientRect();
      if (scrolls) viewport.scrollTop = viewport.scrollHeight;
      const lastMeter = legendItems.at(-1)?.querySelector('.legend-meter')?.getBoundingClientRect();
      if (scrolls) viewport.scrollTop = 0;
      result.legend = {
        count: legendItems.length,
        scrolls,
        topGap: firstLabel ? tenths(firstLabel.top - contentTop) : null,
        bottomGap: lastMeter ? tenths(well.bottom - lastMeter.bottom) : null,
        leftGap: firstLabel ? tenths(firstLabel.left - well.left) : null,
        // Each row's own room above its label and below its share bar, read inside the row.
        rows: legendItems.map((item, index) => {
          const row = innerBox(item);
          const label = item.querySelector('.legend-label')?.getBoundingClientRect();
          const meter = item.querySelector('.legend-meter')?.getBoundingClientRect();
          return {
            index,
            topToLabel: label ? tenths(label.top - row.top) : null,
            barToBottom: meter ? tenths(item.getBoundingClientRect().bottom - meter.bottom) : null
          };
        })
      };
    }
    const compareRows = [...saWell.querySelectorAll('.analytics-compare-row')];
    if (compareRows.length > 0) {
      const firstLabel = compareRows[0]
        .querySelector('.analytics-compare-label')
        ?.getBoundingClientRect();
      const lastPlotChild = saWell
        .querySelector('.analytics-compare-plot > :last-child')
        ?.getBoundingClientRect();
      result.compare = {
        count: compareRows.length,
        scrolls,
        topGap: firstLabel ? tenths(firstLabel.top - contentTop) : null,
        bottomGap: lastPlotChild ? tenths(well.bottom - lastPlotChild.bottom) : null,
        leftGap: firstLabel ? tenths(firstLabel.left - well.left) : null
      };
    }
  }

  const rdlCard = doc.querySelector(downloadsCard);
  const rdlWell = rdlCard?.querySelector('.rdl-well');
  if (rdlWell) {
    const well = innerBox(rdlWell);
    const viewport = rdlWell.querySelector('.csb-viewport');
    const scrolls = viewport ? viewport.scrollHeight > viewport.clientHeight + 1 : false;
    const rows = [...rdlWell.querySelectorAll('.rdl-row')];
    if (rows.length > 0) {
      const firstChild = rows[0].firstElementChild?.getBoundingClientRect();
      const lastChild = rows.at(-1)?.lastElementChild?.getBoundingClientRect();
      const cardStyle = globalThis.getComputedStyle(rdlCard);
      const cardInnerWidth =
        rdlCard.clientWidth -
        parseFloat(cardStyle.paddingLeft) -
        parseFloat(cardStyle.paddingRight);
      result.downloads = {
        count: rows.length,
        scrolls,
        cardWidth: tenths(cardInnerWidth),
        topGap: firstChild ? tenths(firstChild.top - well.top) : null,
        bottomGap: lastChild ? tenths(well.bottom - lastChild.bottom) : null,
        leftGap: firstChild ? tenths(firstChild.left - well.left) : null
      };
    }
  }

  return result;
};

// A version 2 live speed answer and its parts: one Counter-Strike 2 download from one client, each
// part taking `overrides` for the fields a test changes.
const FIRST_SEEN = '2026-09-30T12:00:00.000Z';
const LAST_SEEN = '2026-09-30T12:00:05.000Z';
export const ACTIVE_UNTIL = '2026-09-30T12:00:20.000Z';
const MEASURED_UNTIL = '2026-09-30T12:00:07.000Z';

export const source = (overrides = {}) => ({
  datasources: ['primary'],
  depotIds: [731],
  firstSeenUtc: FIRST_SEEN,
  lastSeenUtc: LAST_SEEN,
  activeUntilUtc: ACTIVE_UNTIL,
  measuredUntilUtc: MEASURED_UNTIL,
  bytesPerSecond: 100,
  totalBytes: 200,
  requestCount: 2,
  cacheHitBytes: 150,
  cacheMissBytes: 50,
  ...overrides
});

export const game = (overrides = {}) => ({
  key: 'steam|10.0.0.1|app:730',
  depotId: 731,
  gameName: 'Counter-Strike 2',
  steamAppId: 730,
  service: 'steam',
  clientIp: '10.0.0.1',
  bytesPerSecond: 100,
  totalBytes: 200,
  requestCount: 2,
  cacheHitBytes: 150,
  cacheMissBytes: 50,
  cacheHitPercent: 75,
  isEvicted: false,
  firstSeenUtc: FIRST_SEEN,
  lastSeenUtc: LAST_SEEN,
  activeUntilUtc: ACTIVE_UNTIL,
  sources: [source()],
  ...overrides
});

export const client = (overrides = {}) => ({
  clientIp: '10.0.0.1',
  bytesPerSecond: 100,
  totalBytes: 200,
  activeGames: 1,
  cacheHitBytes: 150,
  cacheMissBytes: 50,
  activeUntilUtc: ACTIVE_UNTIL,
  ...overrides
});

export const snapshot = (overrides = {}) => ({
  version: 2,
  streamId: 'manager-a',
  revision: 1,
  timestampUtc: LAST_SEEN,
  isAvailable: true,
  totalBytesPerSecond: 100,
  gameSpeeds: [game()],
  clientSpeeds: [client()],
  windowSeconds: 2,
  entriesInWindow: 2,
  hasActiveDownloads: true,
  ...overrides
});

export const idleSpeeds = snapshot({
  hasActiveDownloads: false,
  totalBytesPerSecond: 0,
  gameSpeeds: [],
  clientSpeeds: [],
  entriesInWindow: 0
});

/** An empty Downloads page answer for the request at `url`. */
export const emptyRows = (url) => ({
  items: [],
  totalItems: 0,
  totalDownloads: 0,
  totalPages: 0,
  currentPage: 1,
  pageSize: Number(new URL(url).searchParams.get('pageSize')) || 50
});

// The Downloads page's whole list for `downloadsRoute`: `TOTAL` finished groups over six services,
// half an hour apart, newest first.
export const TOTAL = 250;
const RETRO_PAGE_SIZE = 150;
const GB = 1024 ** 3;
const SERVICES = ['steam', 'epicgames', 'wsus', 'blizzard', 'riot', 'xboxlive'];

/** One finished Steam download of `/api/downloads/retro`, with `overrides` laid over it. */
export const downloadRow = (index, overrides = {}) => ({
  id: `grp-page-${index}`,
  startTimeUtc: '2026-12-07T11:30:00Z',
  endTimeUtc: '2026-12-07T12:00:00Z',
  lastStartTimeUtc: '2026-12-07T11:30:00Z',
  depotId: 1000 + index,
  depotIds: [1000 + index],
  appName: `Paged Game ${index}`,
  hasRealGameName: true,
  steamAppId: 200000 + index,
  epicAppId: null,
  battleNetAppId: null,
  riotAppId: null,
  xboxAppId: null,
  service: 'steam',
  datasource: 'default',
  clientIp: '192.168.1.30',
  clientIps: ['192.168.1.30'],
  averageBytesPerSecond: 20_000_000,
  cacheHitBytes: 700,
  cacheMissBytes: 300,
  cacheHitPercent: 70,
  totalBytes: 1000,
  requestCount: 1,
  downloadIds: [index],
  isEvicted: false,
  isPartiallyEvicted: false,
  ...overrides
});

const DOWNLOAD_GROUPS = Array.from({ length: TOTAL }, (_, index) => {
  const service = SERVICES[index % SERVICES.length];
  const end = new Date(Date.UTC(2026, 11, 7, 12, 0) - index * 1800000).toISOString();
  const start = new Date(Date.UTC(2026, 11, 7, 11, 30) - index * 1800000).toISOString();
  const total = Math.round((5 + (index % 40)) * GB);
  const hit = Math.round(total * 0.7);
  const ip = `10.0.0.${(index % 20) + 2}`;
  return {
    id: `grp-${index}`,
    startTimeUtc: start,
    endTimeUtc: end,
    lastStartTimeUtc: start,
    depotId: service === 'steam' ? 1000 + index : null,
    depotIds: service === 'steam' ? [1000 + index] : [],
    appName: `Game Title ${index + 1}`,
    hasRealGameName: true,
    steamAppId: service === 'steam' ? 100000 + index : null,
    epicAppId: null,
    battleNetAppId: null,
    riotAppId: null,
    xboxAppId: null,
    service,
    datasource: 'default',
    clientIp: ip,
    clientIps: [ip],
    averageBytesPerSecond: 20_000_000,
    cacheHitBytes: hit,
    cacheMissBytes: total - hit,
    cacheHitPercent: 70,
    totalBytes: total,
    requestCount: 100 + index,
    downloadIds: [index + 1],
    isEvicted: false,
    isPartiallyEvicted: false
  };
});

/**
 * The signed-in admin's Downloads page with the first `total` rows of `groups` served page by
 * page from `/api/downloads/retro`, nothing downloading now, and `overrides` laid over the other
 * answers.
 */
export const downloadsRoute = (overrides = {}, total = TOTAL, groups = DOWNLOAD_GROUPS) => {
  const base = {
    ...adminAnswers,
    '/api/dashboard/batch': dashboardBatch(),
    '/api/speeds/history': { totalBytes: 0 },
    '/api/speeds/current': idleSpeeds,
    '/api/state/get-evicted-data-mode': { mode: 'hide' },
    '/api/game-images/available': { images: [] },
    '/api/events': [],
    '/api/downloads/latest': [],
    '/api/downloads/active': [],
    ...overrides
  };
  const fallback = server(base);
  return async (route) => {
    const request = route.request();
    const url = new URL(request.url());
    if (url.pathname === '/api/downloads/retro') {
      const page = Number(url.searchParams.get('page')) || 1;
      const asked = Number(url.searchParams.get('pageSize')) || 100;
      const isRetro = url.searchParams.get('groupByGame') !== 'true';
      const size = isRetro ? RETRO_PAGE_SIZE : Math.min(asked, 200);
      const items = groups.slice(0, total).slice((page - 1) * size, page * size);
      return route.fulfill({
        json: {
          items,
          totalItems: total,
          totalDownloads: total,
          totalPages: Math.ceil(total / size),
          currentPage: page,
          pageSize: size
        }
      });
    }
    if (url.pathname === '/api/downloads/associations/batch' && request.method() === 'POST') {
      return route.fulfill({ json: {} });
    }
    return fallback(route);
  };
};

/** Opens Downloads > Active with the live speeds `speeds`, while `events` run. */
export const openActiveDownloads = async (browser, { width, language, speeds, events }) => {
  const opened = await openTab(browser, {
    width,
    language,
    route: downloadsRoute({
      '/api/speeds/current': speeds,
      '/api/events': events,
      '/api/events/active': events
    }),
    tab: 'downloads',
    shown: '.downloads-header'
  });
  const name = new RegExp(`^${translator(language)('downloads.header.activeTab')}`);
  await opened.page.getByRole('radio', { name }).click();
  return opened;
};

/**
 * A log of the page's requests by kind. `arrived` records one; `askedBeyond` resolves true once a
 * kind has more than `count` requests, or false after `ms`; `untilQuiet` returns once a second and
 * a half passes with no new request of any kind.
 */
export const requestLog = (kinds) => {
  const asked = Object.fromEntries(kinds.map((kind) => [kind, []]));
  const waiters = [];
  const arrived = (kind, url) => {
    asked[kind].push(url);
    for (const waiter of waiters.splice(0)) waiter();
  };
  const askedBeyond = (kind, count, ms) =>
    new Promise((resolve) => {
      const deadline = setTimeout(() => resolve(false), ms);
      const check = () => {
        if (asked[kind].length > count) {
          clearTimeout(deadline);
          resolve(true);
        } else waiters.push(check);
      };
      check();
    });
  const untilQuiet = async () => {
    for (;;) {
      const more = await Promise.all(
        kinds.map((kind) => askedBeyond(kind, asked[kind].length, 1500))
      );
      if (!more.includes(true)) return;
    }
  };
  return { asked, arrived, askedBeyond, untilQuiet };
};
