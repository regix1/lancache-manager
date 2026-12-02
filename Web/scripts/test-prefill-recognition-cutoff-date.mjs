import assert from 'node:assert/strict';
import { readdirSync } from 'node:fs';
import test from 'node:test';
import { appTranslator as translator } from './transpile-module.mjs';

/**
 * The Prefill traffic help says which runs cannot be recognized, starting with the runs recorded
 * before this server began recording prefill traffic. That moment differs on every server (it is
 * when that server was upgraded), so the sentence shows the server's own date and never one fixed
 * calendar day that every server would read alike.
 */

const LOCALES = new URL('../src/i18n/locales/', import.meta.url);
const KEY = 'management.sections.clients.prefill.unrecognized.beforeDate';

const names = readdirSync(LOCALES)
  .filter((file) => file.endsWith('.json'))
  .map((file) => file.slice(0, -'.json'.length));

test('every language names the date this server began recording prefill traffic', () => {
  assert.ok(names.length > 0, 'at least one locale file is read');
  // Two servers upgraded on different days.
  const servers = ['2026-11-15', '2026-12-02'];
  for (const name of names) {
    const say = translator.getFixedT(name);
    // Each language's own sentence: a key it lacks reads as the key, not as the English.
    const sentences = servers.map((date) => say(KEY, { date, fallbackLng: false }));
    for (const [index, sentence] of sentences.entries()) {
      assert.notEqual(sentence, KEY, `${name} has the sentence`);
      assert.ok(
        sentence.includes(servers[index]),
        `${name}: a server that began recording on ${servers[index]} reads "${sentence}"`
      );
      assert.equal(
        /\d{4}-\d{2}-\d{2}/.test(sentence.replace(servers[index], '')),
        false,
        `${name}: no other calendar day is typed into "${sentence}"`
      );
    }
    assert.notEqual(sentences[0], sentences[1], `${name}: two servers read different dates`);
  }
});
