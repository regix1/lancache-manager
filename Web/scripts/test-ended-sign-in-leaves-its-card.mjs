import assert from 'node:assert/strict';
import test from 'node:test';
import { FREE, openCodeStep, saysRunning } from './integration-sign-in-page.mjs';
import { waitFor, waitForDialogClosed } from './tab-page.mjs';
import { settle, translator, withBrowser } from './transpile-module.mjs';

/**
 * The card behind a sign-in dialog, and the setup step that starts one, say "A sign-in is already in progress" only
 * while one is. Once this page knows its attempt ended, by a refusal, a save or a confirmed cancel, the line is gone,
 * although the next status read is still out, and that read brings it back in no frame. A saved Epic sign-in still maps
 * its games on the server, which refuses another one until that ends, so there the line stays in every frame until then.
 * The Steam card also names the account of a saved sign-in at once.
 */

const t = translator('en');
const RUNNING = t('errors.integration.loginInProgress');

/** In the page: remembers whether the line is drawn, and whether it is missing, in any frame from now on. */
const watchLine = (running) => {
  const seen = { drawn: false, missing: false };
  globalThis.lineSeen = seen;
  const note = () => {
    seen[globalThis.document.body.textContent.includes(running) ? 'drawn' : 'missing'] = true;
    globalThis.requestAnimationFrame(note);
  };
  note();
};
const lineSeen = (page) => page.evaluate(() => globalThis.lineSeen);

const ENDINGS = {
  refused: async ({ server, sendCode, page }) => {
    await sendCode();
    server.attemptId = null;
    server.code.resolve('refused');
    await page.getByText(t('prefill.auth.signInRefused')).waitFor();
  },
  saved: async ({ server, sendCode }) => {
    await sendCode();
    server.saved = true;
    server.code.resolve('saved');
  },
  canceled: async ({ back }) => back.click()
};

for (const platform of ['Steam', 'Epic', 'Xbox']) {
  for (const place of ['integrations', 'wizard']) {
    test(`${platform}, ${place}: an ended sign-in is not called one in progress`, async () => {
      await withBrowser(async (browser) => {
        const broken = [];
        for (const width of [1440, 390]) {
          for (const [ending, end] of Object.entries(ENDINGS)) {
            // The Epic card has its own test below.
            if (platform === 'Epic' && place === 'integrations' && ending === 'saved') continue;
            // An Xbox sign-in takes no code here, so only the person's Cancel ends it from this page.
            if (platform === 'Xbox' && ending !== 'canceled') continue;
            const opened = await openCodeStep(browser, width, { platform, place });
            const { context, page, server } = opened;
            try {
              // The wizard's Epic and Xbox steps are the sign-in itself, so they draw no line at their own attempt.
              const drawsLine = platform === 'Steam' || place !== 'wizard';
              assert.equal(await saysRunning(page), drawsLine, 'the line at a running sign-in');
              server.holdReads = true;
              server.mapping = platform === 'Epic';
              await end(opened);
              await waitFor(() => server.reads.length > 0, 'the page asked for no status read');
              await page.evaluate(settle);
              if (await saysRunning(page)) broken.push(`${width} px, ${ending}: before the read`);
              await page.evaluate(watchLine, RUNNING);
              server.holdReads = false;
              for (const read of server.reads.splice(0)) read.resolve();
              await page.evaluate(settle);
              if ((await lineSeen(page)).drawn)
                broken.push(`${width} px, ${ending}: after the read`);
            } finally {
              await context.close();
            }
          }
        }
        assert.deepEqual(broken, [], broken.join('\n'));
      });
    });
  }
}

/** In the page: every name the Steam card gives its account, in the order it draws them. */
const watchAccount = () => {
  const seen = [];
  globalThis.accountsSeen = seen;
  const note = () => {
    // The card also holds both answers hidden, for their height.
    const title = [
      ...globalThis.document.querySelectorAll('.steam-integration .mgmt-row__title')
    ].find((line) => line.checkVisibility({ visibilityProperty: true }));
    const name = title?.textContent ?? 'no name';
    if (name !== seen.at(-1)) seen.push(name);
    globalThis.requestAnimationFrame(note);
  };
  note();
};

test('Steam, integrations: the card names the account of a saved sign-in before the next status read', async () => {
  const bob = {
    ...FREE,
    mode: 'authenticated',
    isAuthenticated: true,
    canLogout: true,
    username: 'bob'
  };
  await withBrowser(async (browser) => {
    const broken = [];
    for (const width of [1440, 390]) {
      for (const [before, free] of [
        [t('management.steamAuth.status.anonymous'), FREE],
        ['bob', bob]
      ]) {
        for (const answer of ['saved', 'lost']) {
          const opened = await openCodeStep(browser, width, { free });
          const { context, page, server, sendCode } = opened;
          try {
            server.holdReads = true;
            await page.evaluate(watchAccount);
            await sendCode();
            server.saved = true;
            server.code.resolve(answer);
            if (answer === 'lost') {
              // Only the read that asks how this sign-in ended is let go; the card's own read stays out.
              await waitFor(
                () => server.reads.some((read) => read.asksEnding),
                'the page never asked how the sign-in ended'
              );
              for (const read of server.reads) if (read.asksEnding) read.resolve();
            }
            await waitForDialogClosed(page);
            await page.evaluate(settle);
            const label = `${width} px, ${before}, answer ${answer}`;
            const held = await page.evaluate(() => globalThis.accountsSeen.at(-1));
            if (held !== 'alice') broken.push(`${label}: "${held}" before the read`);
            server.holdReads = false;
            for (const read of server.reads.splice(0)) read.resolve();
            await page.evaluate(settle);
            const seen = await page.evaluate(() => globalThis.accountsSeen);
            if (seen.join() !== `${before},alice`) broken.push(`${label}: ${seen.join(' > ')}`);
          } finally {
            await context.close();
          }
        }
      }
    }
    assert.deepEqual(broken, [], broken.join('\n'));
  });
});

test('Epic, integrations: a saved sign-in is called one in progress until its games are mapped', async () => {
  await withBrowser(async (browser) => {
    for (const width of [1440, 390]) {
      const opened = await openCodeStep(browser, width, { platform: 'Epic' });
      const { context, page, hub, server } = opened;
      try {
        await page.evaluate(watchLine, RUNNING);
        server.holdReads = true;
        server.mapping = true;
        await ENDINGS.saved(opened);
        await waitFor(() => server.reads.length > 0, 'the page asked for no status read');
        await page.evaluate(settle);
        server.holdReads = false;
        for (const read of server.reads.splice(0)) read.resolve();
        await page.evaluate(settle);
        assert.equal((await lineSeen(page)).missing, false, `${width} px: the line went and came`);
        server.mapping = false;
        hub.send('EpicAuthStatusChanged');
        await page.getByText(RUNNING).waitFor({ state: 'detached' });
      } finally {
        await context.close();
      }
    }
  });
});
