import assert from 'node:assert/strict';
import { strongestPixel } from './contrast.mjs';
import { heldRoute, under } from './loading-pieces-harness.mjs';
import { prefillAnswers, steamHubRoute } from './prefill-page.mjs';
import { openTab, waitFor } from './tab-page.mjs';
import { browserTest, server, settle, translator } from './transpile-module.mjs';

// A tile on the Prefill page that is switched off is drawn weaker than one that works, also once
// the tiles have faded in. While the saved settings are not read no run can start, so its tiles are
// off beside the one that clears the temporary files. Needs a build and `PLAYWRIGHT_PATH`.

const t = translator('en');
/** The band around a name that shows only the ground of its tile. */
const RING_PX = 2;

browserTest('a switched-off start tile does not look like a working one', async (browser) => {
  const answer = server(prefillAnswers());
  const held = heldRoute(answer, { hold: under('/api/system/prefill-defaults') });
  const { context, page } = await openTab(browser, {
    width: 1440,
    deviceScaleFactor: 3,
    language: 'en',
    stored: { 'lancache-selected-service': 'steam' },
    route: steamHubRoute(held.route),
    tab: 'prefill',
    shown: '.prefill-log-card'
  });
  const tile = (command) => {
    const name = page.getByText(t(`prefill.commands.${command}.label`), { exact: true }).first();
    return { name, button: page.getByRole('button').filter({ has: name }) };
  };
  /** How far the name of a tile stands out from its ground, read from the pixels on the screen. */
  const strength = async ({ name }) => {
    await name.scrollIntoViewIfNeeded();
    await page.mouse.move(0, 0);
    await page.evaluate(settle);
    return (await strongestPixel(page, await name.boundingBox(), RING_PX)).ratio;
  };
  const [start, clear] = [tile('prefill-all'), tile('clear-temp')];
  try {
    await clear.name.waitFor();
    assert.equal(await start.button.isEnabled(), false, 'no run starts before the settings');
    assert.equal(await clear.button.isEnabled(), true, 'the temporary files can be cleared');
    const [off, working] = [await strength(start), await strength(clear)];
    await held.release(answer);
    await waitFor(() => start.button.isEnabled(), 'the start tile never switched on');
    const on = await strength(start);
    assert.ok(
      Math.abs(on - working) < 1,
      `two working tiles are drawn alike: ${on} to 1 and ${working} to 1`
    );
    assert.ok(
      off < working - 1,
      `the name of the switched-off tile stands out at ${off} to 1, of the working one at ${working} to 1`
    );
  } finally {
    await context.close();
  }
});
