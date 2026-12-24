import assert from 'node:assert/strict';
import test from 'node:test';
import { commandCard, confirmOpen } from './prefill-panel.mjs';

/**
 * When the daemon could read the size of none of the picked games, each game's row says so. The total
 * of the confirm dialog and the line on the command card then never read "0 B", which would say that
 * there is nothing to download.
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
