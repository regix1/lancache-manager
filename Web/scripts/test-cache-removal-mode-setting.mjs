import assert from 'node:assert/strict';
import test from 'node:test';
import { server, settle, withBrowser } from './transpile-module.mjs';
import { answers, openStorage, removalModeBlock } from './tab-page.mjs';

const baseAnswers = (theme = 'dark-default', mode = 'thorough') => {
  const stub = answers();
  stub['/api/user-preferences'] = {
    ...stub['/api/user-preferences'],
    selectedTheme: theme,
    disableFocusOutlines: false
  };
  stub['/api/system/cache-slice-size'] = { sliceSizeBytes: 1048576 };
  stub['/api/system/cache-removal-mode'] = { mode };
  return stub;
};

const makeRoute = ({
  theme = 'dark-default',
  initialMode = 'thorough',
  getControl = null,
  patchControl = null
} = {}) => {
  const state = {
    mode: initialMode,
    getCount: 0,
    patches: []
  };
  const stub = baseAnswers(theme, initialMode);
  const fallback = server(stub);

  const handler = async (route) => {
    const request = route.request();
    const { pathname } = new URL(request.url());
    if (pathname === '/api/system/cache-removal-mode') {
      if (request.method() === 'GET') {
        state.getCount += 1;
        if (getControl) {
          return getControl(route, state);
        }
        return route.fulfill({ json: { mode: state.mode } });
      }
      if (request.method() === 'PATCH') {
        const body = request.postDataJSON();
        state.patches.push(body);
        if (patchControl) {
          return patchControl(route, body, state);
        }
        state.mode = body.mode;
        return route.fulfill({ status: 204, body: '' });
      }
    }
    return fallback(route);
  };

  return { handler, state };
};

test(
  'removal mode setting: Thorough default, Fast confirm/cancel/save, SignalR refetch, box stability, focus ring, and responsive geometry',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      // 1. Desktop (1440 dark): full interactive workflow + box equality while saving + SignalR refetch + focus-visible
      {
        let releaseThoroughPatch;
        const thoroughPatchWaiting = new Promise((resolve) => {
          releaseThoroughPatch = resolve;
        });
        let patchInFlight;
        const thoroughPatchStarted = new Promise((resolve) => {
          patchInFlight = resolve;
        });

        const { handler, state } = makeRoute({
          theme: 'dark-default',
          initialMode: 'thorough',
          patchControl: async (route, body, current) => {
            if (body.mode === 'thorough') {
              patchInFlight();
              await thoroughPatchWaiting;
            }
            current.mode = body.mode;
            return route.fulfill({ status: 204, body: '' });
          }
        });

        const { context, page, hub } = await openStorage(browser, {
          width: 1440,
          route: handler,
          shown: '[aria-label="Cache slice size"]'
        });

        const block = removalModeBlock(page);
        const group = block.locator('[role="radiogroup"]').first();
        await group.waitFor({ state: 'visible', timeout: 5000 });
        const thorough = group.getByRole('radio', { name: 'Thorough', exact: true });
        const fast = group.getByRole('radio', { name: 'Fast', exact: true });

        // Default selected is Thorough
        assert.equal(await thorough.getAttribute('aria-checked'), 'true');
        assert.equal(await fast.getAttribute('aria-checked'), 'false');

        // Equal segment widths at 1440
        const widths1440 = await group
          .locator('[role="radio"]')
          .evaluateAll((els) => els.map((el) => Math.round(el.getBoundingClientRect().width)));
        assert.equal(new Set(widths1440).size, 1, `unequal segment widths at 1440: ${widths1440}`);

        // Clicking Fast opens confirmation modal and sends no PATCH
        await fast.click();
        const dialog = page.locator('[role="dialog"]').first();
        await dialog.waitFor({ state: 'visible', timeout: 5000 });
        await page.evaluate(settle);
        assert.equal(state.patches.length, 0, 'opening Fast dialog must not PATCH');
        const bulletCount = await dialog.locator('ul li').count();
        assert.equal(bulletCount, 3, `expected 3 warning bullets, found ${bulletCount}`);

        // Desktop dialog footer buttons are trailing-aligned
        const footerCheck = await dialog.evaluate((el) => {
          const actions = el.querySelector('.confirmation-modal__actions');
          const dialogRect = el.getBoundingClientRect();
          const actionsRect = actions.getBoundingClientRect();
          const buttons = [...actions.querySelectorAll('button')].map((b) =>
            b.getBoundingClientRect()
          );
          const rightmost = Math.max(...buttons.map((b) => b.right));
          const leftmost = Math.min(...buttons.map((b) => b.left));
          return {
            rightmost,
            leftmost,
            actionsRight: actionsRect.right,
            actionsLeft: actionsRect.left,
            dialogRight: dialogRect.right,
            overflow: el.scrollWidth > el.clientWidth + 1
          };
        });
        assert.equal(
          footerCheck.overflow,
          false,
          'desktop Fast dialog must not overflow horizontally'
        );
        assert.ok(
          footerCheck.leftmost - footerCheck.actionsLeft >
            footerCheck.actionsRight - footerCheck.rightmost,
          'desktop dialog footer should be trailing-aligned'
        );

        // Cancel leaves Thorough selected and sends no PATCH
        await dialog.getByRole('button', { name: 'Cancel', exact: true }).click();
        await page.evaluate(settle);
        assert.equal(state.patches.length, 0, 'canceling Fast dialog must not PATCH');
        assert.equal(await thorough.getAttribute('aria-checked'), 'true');

        // Confirm sends one PATCH with Fast and switches to Fast
        await fast.click();
        await dialog.waitFor({ state: 'visible', timeout: 5000 });
        await dialog.getByRole('button', { name: 'Confirm', exact: true }).click();
        await dialog.waitFor({ state: 'hidden', timeout: 5000 });
        assert.deepEqual(state.patches, [{ mode: 'fast' }]);
        assert.equal(await fast.getAttribute('aria-checked'), 'true');

        // Measure control box at rest, then click Thorough and hold PATCH to verify equal box + LoadingSpinner
        const boxAtRest = await group.evaluate((el) => {
          const r = el.getBoundingClientRect();
          return {
            width: Math.round(r.width),
            height: Math.round(r.height),
            top: Math.round(r.top),
            left: Math.round(r.left)
          };
        });
        await thorough.click();
        await thoroughPatchStarted;
        await page.evaluate(settle);

        const boxWhileSaving = await group.evaluate((el) => {
          const r = el.getBoundingClientRect();
          return {
            width: Math.round(r.width),
            height: Math.round(r.height),
            top: Math.round(r.top),
            left: Math.round(r.left)
          };
        });
        assert.deepEqual(
          boxWhileSaving,
          boxAtRest,
          'control box must be identical at rest and while saving'
        );
        const spinnerCount = await group.locator('svg.animate-spin').count();
        assert.ok(
          spinnerCount >= 1,
          'LoadingSpinner must render inside the control while saving Thorough'
        );

        releaseThoroughPatch();
        await page.evaluate(settle);
        await page.waitForFunction(
          () =>
            globalThis.document
              .querySelector('[role="radiogroup"] [role="radio"]')
              ?.getAttribute('aria-checked') === 'true'
        );
        assert.equal(state.patches.length, 2);
        assert.deepEqual(state.patches[1], { mode: 'thorough' });

        // SignalR CacheRemovalModeChanged push triggers refetch and updates UI without reload
        state.mode = 'fast';
        const getsBeforePush = state.getCount;
        await hub.send('CacheRemovalModeChanged');
        await page.waitForFunction(
          () => {
            const radios = [
              ...globalThis.document.querySelectorAll('[role="radiogroup"] [role="radio"]')
            ];
            return radios[1]?.getAttribute('aria-checked') === 'true';
          },
          null,
          { timeout: 5000 }
        );
        assert.ok(
          state.getCount > getsBeforePush,
          'CacheRemovalModeChanged must trigger a GET refetch'
        );

        // Focus-visible ring check via keyboard Tab
        await block.locator('button.help-popover-trigger').focus();
        await page.keyboard.press('Tab');
        const focusRing = await page.evaluate(() => {
          const active = globalThis.document.activeElement;
          if (!active) return null;
          const style = globalThis.getComputedStyle(active);
          return {
            role: active.getAttribute('role'),
            matchesFocusVisible: active.matches(':focus-visible'),
            outlineStyle: style.outlineStyle,
            outlineWidth: style.outlineWidth,
            boxShadow: style.boxShadow
          };
        });
        assert.equal(
          focusRing?.role,
          'radio',
          'Tab from HelpPopover should reach the segmented control radio'
        );
        assert.equal(
          focusRing?.matchesFocusVisible,
          true,
          'keyboard focus must trigger :focus-visible'
        );
        assert.ok(
          (focusRing.outlineStyle !== 'none' && focusRing.outlineWidth !== '0px') ||
            (focusRing.boxShadow && focusRing.boxShadow !== 'none'),
          `control must show a focus-visible ring, got ${JSON.stringify(focusRing)}`
        );

        await context.close();
      }

      // 2. Loading spinner while GET is held + ErrorBlock with Retry on 500
      {
        let releaseHeldGet;
        const heldGet = new Promise((resolve) => {
          releaseHeldGet = resolve;
        });
        let attempt = 0;

        const { handler } = makeRoute({
          getControl: async (route, current) => {
            attempt += 1;
            if (attempt === 1) {
              await heldGet;
              return route.fulfill({ status: 500, json: { error: 'Server error' } });
            }
            return route.fulfill({ json: { mode: current.mode } });
          }
        });

        const { context, page } = await openStorage(browser, {
          width: 1440,
          route: handler
        });

        const block = removalModeBlock(page);
        // Loading spinner placeholder shown while GET is held
        await block
          .locator('svg.animate-spin')
          .first()
          .waitFor({ state: 'visible', timeout: 5000 });
        const loadingSpinnerVisible = await block.locator('svg.animate-spin').first().isVisible();
        assert.equal(
          loadingSpinnerVisible,
          true,
          'LoadingSpinner must show while removal mode GET is held'
        );

        // Release GET as 500 -> ErrorBlock with Retry appears
        releaseHeldGet();
        const retry = block.getByRole('button', { name: 'Retry', exact: true });
        await retry.waitFor({ state: 'visible', timeout: 5000 });

        // Click Retry -> GET succeeds and segmented control appears
        await retry.click();
        await block.locator('[role="radiogroup"]').waitFor({ state: 'visible', timeout: 5000 });
        assert.equal(attempt, 2, 'Retry must issue a second GET');

        await context.close();
      }

      // 3. Light-default at-rest contrast (rule 29) + phone widths (390 and 320) + dialog overflow check at 320
      for (const width of [390, 320]) {
        const { handler } = makeRoute({ theme: 'light-default', initialMode: 'thorough' });
        const { context, page } = await openStorage(browser, {
          width,
          route: handler,
          shown: '[aria-label="Cache slice size"]'
        });

        const block = removalModeBlock(page);
        const group = block.locator('[role="radiogroup"]').first();
        await group.waitFor({ state: 'visible', timeout: 5000 });

        // Equal segment widths at 390 and 320
        const widths = await group
          .locator('[role="radio"]')
          .evaluateAll((els) => els.map((el) => Math.round(el.getBoundingClientRect().width)));
        assert.equal(new Set(widths).size, 1, `unequal segment widths at ${width}: ${widths}`);

        // Control shows at rest against card background in light-default
        const contrast = await group.evaluate((el) => {
          const card = el.closest('.themed-card') ?? el.parentElement;
          const elStyle = globalThis.getComputedStyle(el);
          const cardStyle = globalThis.getComputedStyle(card);
          return {
            bg: elStyle.backgroundColor,
            border: elStyle.borderTopColor,
            cardBg: cardStyle.backgroundColor
          };
        });
        assert.ok(
          contrast.bg !== contrast.cardBg || contrast.border !== contrast.cardBg,
          `control must differ from card background at rest in light-default (${JSON.stringify(contrast)})`
        );

        // No horizontal page overflow at width. The body clips sideways overflow (`overflow-x: clip`),
        // so the page never scrolls sideways and only the body's own scroll width shows content wider
        // than the screen. Text spilling past its own box on this page is checked by
        // test-cache-removal-mode-sits-below-slice-size.mjs at the same widths.
        const docOverflow = await page.evaluate(
          () => globalThis.document.body.scrollWidth > globalThis.window.innerWidth + 1
        );
        assert.equal(docOverflow, false, `horizontal page overflow at ${width}px`);

        // Open Fast dialog at 320/390 and verify no horizontal overflow and footer fits inside dialog
        await group.getByRole('radio', { name: 'Fast', exact: true }).click();
        const dialog = page.locator('[role="dialog"]').first();
        await dialog.waitFor({ state: 'visible', timeout: 5000 });
        await page.evaluate(settle);
        const dialogMetrics = await dialog.evaluate((el) => {
          const dialogRect = el.getBoundingClientRect();
          const actions = el.querySelector('.confirmation-modal__actions');
          const buttons = [...actions.querySelectorAll('button')].map((b) => {
            const r = b.getBoundingClientRect();
            return {
              text: b.textContent?.trim(),
              left: r.left,
              right: r.right,
              width: r.width,
              height: r.height,
              scrollWidth: b.scrollWidth,
              clientWidth: b.clientWidth
            };
          });
          return {
            viewportOverflow:
              globalThis.document.body.scrollWidth > globalThis.window.innerWidth + 1,
            dialogOverflow: el.scrollWidth > el.clientWidth + 1,
            dialogLeft: dialogRect.left,
            dialogRight: dialogRect.right,
            buttons
          };
        });
        assert.equal(
          dialogMetrics.viewportOverflow,
          false,
          `dialog causes horizontal page overflow at ${width}px`
        );
        assert.equal(
          dialogMetrics.dialogOverflow,
          false,
          `dialog overflows horizontally at ${width}px`
        );
        for (const btn of dialogMetrics.buttons) {
          assert.ok(
            btn.left >= dialogMetrics.dialogLeft - 1,
            `button ${btn.text} overflows left at ${width}px`
          );
          assert.ok(
            btn.right <= dialogMetrics.dialogRight + 1,
            `button ${btn.text} overflows right at ${width}px`
          );
          assert.ok(
            btn.scrollWidth <= btn.clientWidth + 2,
            `button ${btn.text} text overflows at ${width}px`
          );
        }

        await context.close();
      }
    });
  }
);
