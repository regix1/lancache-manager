import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import {
  declaredValue,
  loadNotificationModules,
  moduleUrl,
  translator
} from './transpile-module.mjs';

/**
 * A Data reset reports each table it cleared as `signalr.dbReset.clearedTable` with the table's id
 * in `tableName`. The id is a server key, not text a reader should see, so the browser names the
 * table in the reader's language - on the live progress line and on the line rebuilt from
 * `/api/database/reset-status` after a reload.
 */

const FORMATTERS = 'src/contexts/notifications/detailMessageFormatters.ts';
const zh = translator('zh');
const en = translator('en');

/** Every table id the server passes to `ReportClearedTableAsync`, read from the server source. */
const serverTableIds = [
  ...readFileSync(
    new URL(
      '../../Api/LancacheManager/Infrastructure/Services/System/DatabaseService.cs',
      import.meta.url
    ),
    'utf8'
  ).matchAll(/await ReportClearedTableAsync\([^"]*"(\w+)"/g)
].map((match) => match[1]);

const zhLocale = readFileSync(new URL('../src/i18n/locales/zh.json', import.meta.url), 'utf8');
const zhI18nUrl = moduleUrl(`
const locale = ${zhLocale};
const lookup = (key) => key.split('.').reduce((node, part) => node?.[part], locale);
export default {
  t: (key, vars = {}) => lookup(key).replace(/{{(\\w+)}}/g, (_, name) => String(vars[name])),
  exists: (key) => typeof lookup(key) === 'string'
};
`);
const modules = await loadNotificationModules(zhI18nUrl);

const clearedClientGroups = {
  stageKey: 'signalr.dbReset.clearedTable',
  context: { tableName: 'ClientGroups', count: 5 }
};
const clientGroupsLabel = zh('management.sections.data.tables.clientGroups.label');

test('every table the server reports has a label in both languages', () => {
  assert.equal(serverTableIds.length, 21);
  const labelKeys = declaredValue(FORMATTERS, 'DATABASE_RESET_TABLE_LABEL_KEYS');
  // The two the server clears without a per-table line are keyed too: pages name them to read
  // again after a failed reset.
  assert.deepEqual(
    Object.keys(labelKeys).sort(),
    [...serverTableIds, 'CachedGameDetections', 'UserPreferences'].sort()
  );
  for (const id of serverTableIds) {
    assert.ok(en(labelKeys[id]).trim(), `en label for ${id} is empty`);
    assert.ok(zh(labelKeys[id]).trim(), `zh label for ${id} is empty`);
  }
});

test('the live progress line names the table in the reader language', () => {
  const line = modules.formatDatabaseResetProgressMessage({
    ...clearedClientGroups,
    percentComplete: 40,
    status: 'running'
  });
  assert.ok(line.includes(clientGroupsLabel), line);
  assert.ok(!line.includes('ClientGroups'), line);
});

test('the progress line rebuilt from reset-status names the table in the reader language', () => {
  const entry = modules.NOTIFICATION_REGISTRY.find((item) => item.type === 'database_reset');
  assert.equal(entry?.recovery?.kind, 'simple');
  const { message } = entry.recovery.createNotification({
    isProcessing: true,
    percentComplete: 40,
    ...clearedClientGroups
  });
  assert.ok(message.includes(clientGroupsLabel), message);
  assert.ok(!message.includes('ClientGroups'), message);
});
