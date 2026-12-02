import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { sourceFiles, tokens } from './source-contracts.mjs';
import { answers } from './tab-page.mjs';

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

/** Splits `text` on commas that sit outside every bracket, string and comment. */
const topLevelParts = (text) => {
  const found = tokens(text);
  const parts = [];
  let start = 0;
  for (let index = 0; index < found.length; index += 1) {
    const token = found[index];
    if (token.pair > index) index = token.pair;
    else if (token.text === ',') {
      parts.push(text.slice(start, token.offset).trim());
      start = token.offset + 1;
    }
  }
  const last = text.slice(start).trim();
  if (last) parts.push(last);
  return parts;
};

/** The body of the method `name` declared in `source`, braces excluded. */
const methodBody = (source, name) => {
  const declaration = new RegExp(
    `(?:public|private|internal|protected)[^;{=()]*\\b${name}\\s*\\(`
  ).exec(source);
  assert.ok(declaration, `no method ${name} in the server source`);
  const parametersEnd = closingIndex(source, declaration.index + declaration[0].length - 1);
  const open = source.indexOf('{', parametersEnd);
  return source.slice(open + 1, closingIndex(source, open));
};

const signalREvents = readApi('Hubs/SignalREvents.cs');
const eventNameOf = (expression) => {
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

/** An empty Downloads page answer for the request at `url`. */
export const emptyRows = (url) => ({
  items: [],
  totalItems: 0,
  totalDownloads: 0,
  totalPages: 0,
  currentPage: 1,
  pageSize: Number(new URL(url).searchParams.get('pageSize')) || 50
});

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
