import assert from 'node:assert/strict';
import test from 'node:test';
import { commandCard, confirmOpen, t } from './prefill-panel.mjs';
import { appTranslator } from './transpile-module.mjs';

/**
 * When the daemon could read the size of none of the picked games, each game's row says so. The total
 * of the confirm dialog and the line on the command card then never read "0 B", which would say that
 * there is nothing to download. When it could read some, the card, the dialog total and the Activity
 * Log give the size with the count of games it leaves out, beside the count of cached games.
 */

const UNREAD = {
  totalDownloadSize: 0,
  apps: ['10', '20'].map((appId) => ({
    appId,
    name: `Game ${appId}`,
    downloadSize: 0,
    isUpToDate: false,
    unavailableReason: 'The size could not be read.',
    unavailableReasonCode: 'size-failed'
  }))
};

test('a pick whose sizes could not be read shows no 0 B total in the confirm dialog or on the card', async () => {
  const shown = await confirmOpen(UNREAD);
  for (const app of UNREAD.apps)
    assert.ok(
      shown.rowTexts(app.appId).includes('prefill.confirm.sizeFailed'),
      `the ${app.name} row does not say that its size could not be read`
    );
  const card = commandCard({
    estimatedSize: { bytes: 0, loading: false, apps: UNREAD.apps },
    selectedAppIds: UNREAD.apps.map((app) => app.appId)
  });
  const zeroTotals = [
    ...(shown.texts.some((text) => text.includes('0 B')) ? ['the confirm dialog total'] : []),
    ...(card.includes('0 B') ? ['the command card'] : [])
  ];
  assert.deepEqual(zeroTotals, [], `"0 B" is shown by ${zeroTotals.join(' and ')}`);
});

const SIZED = { appId: '30', name: 'Game 30', downloadSize: 5000, isUpToDate: false };
const CACHED = { appId: '40', name: 'Game 40', downloadSize: 0, isUpToDate: true };

test('a size that leaves an unread game out says so on the card, in the confirm dialog and in the Activity Log', async () => {
  const withCached = t('prefill.commands.cachedSkipped', { size: '5000 B', count: 1 });
  const picks = [
    [[SIZED, UNREAD.apps[0]], t('prefill.commands.sizesUnread', { size: '5000 B', count: 1 })],
    [[SIZED, ...UNREAD.apps], t('prefill.commands.sizesUnread', { size: '5000 B', count: 2 })],
    [
      [SIZED, CACHED, UNREAD.apps[0]],
      t('prefill.commands.sizesUnread', { size: withCached, count: 1 })
    ]
  ];
  for (const [apps, line] of picks) {
    const shown = await confirmOpen({ totalDownloadSize: 5000, apps });
    assert.ok(shown.texts.includes(line), `the confirm total: ${JSON.stringify(shown.texts)}`);
    assert.ok(
      shown.logs.includes(t('prefill.log.estimatedSizeReady', { size: line })),
      `the Activity Log: ${JSON.stringify(shown.logs)}`
    );
    const card = commandCard({
      estimatedSize: { bytes: 5000, loading: false, apps },
      selectedAppIds: apps.map((app) => app.appId)
    }).replaceAll('&quot;', '"');
    assert.ok(card.includes(line), `the command card: ${card}`);
  }
});

test('the left-out games read in words in English and Chinese', () => {
  const line = (language, count) =>
    appTranslator.getFixedT(language)('prefill.commands.sizesUnread', { size: '5.00 GB', count });
  assert.equal(line('en', 1), '5.00 GB · 1 game left out, its size could not be read');
  assert.equal(line('en', 2), '5.00 GB · 2 games left out, their sizes could not be read');
  assert.equal(line('zh', 2), '5.00 GB · 未计入 2 个无法读取大小的游戏');
});
