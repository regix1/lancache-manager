import assert from 'node:assert/strict';
import test from 'node:test';
import { appTranslator as translator } from './transpile-module.mjs';

/**
 * The download history upgrade's failure names how many rows still wait to merge. The server sends
 * the bare key with `count`, so the sentence has to read right for one row as well as several.
 */

const KEY = 'signalr.downloadHistoryUpgrade.failedWithRemaining';

test('the English sentence reads right for one remaining row and for several', () => {
  const en = translator.getFixedT('en');
  for (const count of [1, 2]) {
    assert.equal(
      en(KEY, { errorDetail: 'timeout', count }),
      `Download history upgrade failed. Rows still waiting to merge: ${count}. It tries again at the next start. The server log has the details.`
    );
  }
});

test('the Chinese sentence carries the count for one row and for several', () => {
  const zh = translator.getFixedT('zh');
  for (const count of [1, 2]) {
    const sentence = zh(KEY, { errorDetail: 'timeout', count });
    assert.ok(sentence.includes(`仍有 ${count} 行等待合并`), sentence);
    assert.ok(!sentence.includes('timeout'), sentence);
    assert.ok(sentence.endsWith('详情请查看服务器日志。'), sentence);
  }
});
