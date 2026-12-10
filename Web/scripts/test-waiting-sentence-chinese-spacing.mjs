import assert from 'node:assert/strict';
import test from 'node:test';
import { appTranslator, declaredValue } from './transpile-module.mjs';

// A queued card in Chinese says which job it waits for: "正在等待缓存文件计数（Counter-Strike 2）完成...".
// Chinese sets no space between words, so the job's name sits flush against the words around it;
// the sentence drew "正在等待 缓存文件计数（Counter-Strike 2） 完成..." with a stray space on each
// side. Both waiting sentences that carry the blocking job are read, by their keys.

const KEYS = declaredValue(
  'src/contexts/notifications/constants.ts',
  'OPERATION_WAITING_I18N_KEYS'
);
// The blocking job's name as the Chinese page names a count of Counter-Strike 2's files.
const BLOCKER = '缓存文件计数（Counter-Strike 2）';

test('the Chinese waiting sentences set the blocking job flush against the words around it', () => {
  const zh = appTranslator.getFixedT('zh');
  const sentences = [KEYS.BLOCKED, KEYS.NAMED_BLOCKED].map((key) =>
    zh(key, { blocker: BLOCKER, name: '服务缓存移除（xboxlive）' })
  );
  assert.ok(
    sentences.every((sentence) => sentence.includes(BLOCKER)),
    `both sentences name the blocking job: ${sentences.join(' | ')}`
  );
  const spaced = sentences.filter((sentence) => {
    const at = sentence.indexOf(BLOCKER);
    return /\s/.test(sentence.charAt(at - 1)) || /\s/.test(sentence.charAt(at + BLOCKER.length));
  });
  assert.deepEqual(spaced, [], 'a space sits beside the blocking job in the Chinese sentence');
});
