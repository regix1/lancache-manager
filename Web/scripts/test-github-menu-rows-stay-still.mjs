import assert from 'node:assert/strict';
import test from 'node:test';
import { themeAnswers } from './live-refetch-harness.mjs';
import { activeLabel, answers, isFocused, openTab, waitFor, waitGone } from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

// Checks that the GitHub projects menu rows hold a steady 62 px height in every state so the
// hovered row never shifts under a resting pointer, that every row shows its whole single-line
// description at rest as an external link with quiet hover/focus/active fills, and that the star
// link fits on screen and links to LANCache Manager with no GitHub network requests.
// Runs only with PLAYWRIGHT_PATH set, after `npm run build`.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const ROW_HEIGHT_PX = 62;
const HEIGHT_TOLERANCE_PX = 0.2;
const POINTER_OFFSET_FROM_BOTTOM_PX = 3;
const HOLD_MS = 1000;
const SAMPLE_MS = 40;
const HOLD_PAIRS = [
  [0, 1],
  [3, 4],
  [5, 6]
];
const MANAGER_REPO_URL = 'https://github.com/regix1/lancache-manager';
const EXPECTED_REPO_KEYS = [
  'nav.githubProjects.repos.lancacheManager',
  'nav.githubProjects.repos.monolithic',
  'nav.githubProjects.repos.lancachePics',
  'nav.githubProjects.repos.steamPrefillDaemon',
  'nav.githubProjects.repos.epicPrefillDaemon',
  'nav.githubProjects.repos.battlenetPrefillDaemon',
  'nav.githubProjects.repos.riotPrefillDaemon',
  'nav.githubProjects.repos.xboxPrefillDaemon'
];
const EXPECTED_REPO_URLS = [
  MANAGER_REPO_URL,
  'https://github.com/regix1/monolithic',
  'https://github.com/regix1/lancache-pics',
  'https://github.com/regix1/steam-prefill-daemon',
  'https://github.com/regix1/epic-prefill-daemon',
  'https://github.com/regix1/battlenet-prefill-daemon',
  'https://github.com/regix1/riot-prefill-daemon',
  'https://github.com/regix1/xbox-prefill-daemon'
];

const openMenu = async (page) => {
  const trigger = page.locator('.github-trigger').filter({ visible: true }).first();
  await trigger.click();
  await page.locator('.github-dropdown').waitFor();
  await page.evaluate(settle);
};

// Opens a focused target="_blank" link with Enter while fulfilling the repository URL locally so
// the popup commits without hitting the network or aborting before its URL is read.
const pressEnterAndCheckPopup = async (context, page) => {
  const routeHandler = (route) =>
    route.fulfill({ contentType: 'text/html', body: '<title>Repository</title>' });
  await context.route(MANAGER_REPO_URL, routeHandler);
  try {
    await page.evaluate(settle);
    const popupPromise = context.waitForEvent('page', { timeout: 10000 });
    await page.keyboard.press('Enter');
    const popup = await popupPromise.catch(() => null);
    if (!popup) return { opened: false, url: null };
    await popup.waitForLoadState('domcontentloaded', { timeout: 5000 }).catch(() => undefined);
    const url = popup.url();
    await popup.close();
    return { opened: true, url };
  } finally {
    await context.unroute(MANAGER_REPO_URL, routeHandler);
  }
};

const isGitHubHost = (rawUrl) => {
  try {
    const host = new URL(rawUrl).hostname.toLowerCase();
    return host === 'github.com' || host.endsWith('.github.com');
  } catch {
    return false;
  }
};

const readRowStates = async (page) =>
  page.evaluate(() =>
    [...globalThis.document.querySelectorAll('.github-repo-item')].map((row) => {
      const rect = row.getBoundingClientRect();
      return {
        height: rect.height,
        top: rect.top,
        bottom: rect.bottom,
        hovered: row.matches(':hover') || row.classList.contains('hovered')
      };
    })
  );

const readRowStyle = async (row) =>
  row.evaluate((el) => {
    const cs = globalThis.getComputedStyle(el);
    const before = globalThis.getComputedStyle(el, '::before');
    const icon = el.querySelector('.github-repo-icon');
    const iconCs = icon ? globalThis.getComputedStyle(icon) : null;
    const pill = el.querySelector('.github-fork-pill');
    const pillCs = pill ? globalThis.getComputedStyle(pill) : null;
    return {
      bg: cs.backgroundColor,
      transform: cs.transform,
      boxShadow: cs.boxShadow,
      borderTopColor: cs.borderTopColor,
      borderRightColor: cs.borderRightColor,
      borderBottomColor: cs.borderBottomColor,
      borderLeftColor: cs.borderLeftColor,
      outlineStyle: cs.outlineStyle,
      outlineWidth: parseFloat(cs.outlineWidth),
      beforeContent: before.content,
      beforeTransform: before.transform,
      iconTransform: iconCs?.transform ?? null,
      iconBg: iconCs?.backgroundColor ?? null,
      iconColor: iconCs?.color ?? null,
      pillBg: pillCs?.backgroundColor ?? null,
      pillColor: pillCs?.color ?? null,
      pillBorder: pillCs?.borderTopColor ?? null
    };
  });

const readSingleLine = async (locator) =>
  locator.evaluate((el) => {
    const cs = globalThis.getComputedStyle(el);
    const range = globalThis.document.createRange();
    const textNode = [...el.childNodes].find(
      (node) => node.nodeType === 3 && node.textContent.trim().length > 0
    );
    let lineCount = 0;
    if (textNode) {
      range.selectNodeContents(textNode);
      lineCount = range.getClientRects().length;
    }
    const rect = el.getBoundingClientRect();
    return {
      text: el.textContent.trim(),
      opacity: cs.opacity,
      visibility: cs.visibility,
      height: rect.height,
      scrollWidth: el.scrollWidth,
      clientWidth: el.clientWidth,
      lineCount
    };
  });

test(
  'GitHub menu rows stay 62 px high, keep the hovered row, show descriptions, and link cleanly',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const issues = [];

      for (const language of ['en', 'zh']) {
        const t = translator(language);
        for (const width of [390, 1440]) {
          const where = `${language} ${width}px`;
          const githubRequests = [];
          const { context, page } = await openTab(browser, {
            width,
            language,
            route: server(answers()),
            tab: 'dashboard',
            shown: '.github-trigger'
          });
          page.on('request', (request) => {
            if (isGitHubHost(request.url())) githubRequests.push(request.url());
          });

          try {
            await openMenu(page);
            const rows = page.locator('.github-repo-item');
            const count = await rows.count();
            if (count !== EXPECTED_REPO_KEYS.length) {
              issues.push(`${where}: expected ${EXPECTED_REPO_KEYS.length} rows, got ${count}`);
              continue;
            }

            if (githubRequests.length > 0) {
              issues.push(
                `${where}: opening menu sent GitHub requests: ${githubRequests.join(', ')}`
              );
            }

            // 1. Check resting rows: 62 px height, link attributes, single-line visible description.
            const restStates = await readRowStates(page);
            for (let i = 0; i < count; i += 1) {
              const row = rows.nth(i);
              if (Math.abs(restStates[i].height - ROW_HEIGHT_PX) > HEIGHT_TOLERANCE_PX) {
                issues.push(
                  `${where}: row ${i + 1} rest height ${restStates[i].height.toFixed(1)} px != ${ROW_HEIGHT_PX} px`
                );
              }
              const meta = await row.evaluate((el) => ({
                tag: el.tagName,
                href: el.getAttribute('href'),
                target: el.getAttribute('target'),
                rel: el.getAttribute('rel') ?? ''
              }));
              if (meta.tag !== 'A') {
                issues.push(`${where}: row ${i + 1} is <${meta.tag}>, expected <A>`);
              } else {
                if (meta.href !== EXPECTED_REPO_URLS[i]) {
                  issues.push(
                    `${where}: row ${i + 1} href ${meta.href} != ${EXPECTED_REPO_URLS[i]}`
                  );
                }
                if (meta.target !== '_blank') {
                  issues.push(`${where}: row ${i + 1} target ${meta.target} != _blank`);
                }
                const relTokens = meta.rel.split(/\s+/);
                if (!relTokens.includes('noopener') || !relTokens.includes('noreferrer')) {
                  issues.push(
                    `${where}: row ${i + 1} rel "${meta.rel}" missing noopener noreferrer`
                  );
                }
              }

              const descBox = row.locator('.github-repo-description');
              const descCount = await descBox.count();
              if (descCount === 0) {
                issues.push(`${where}: row ${i + 1} missing description element`);
              } else {
                const descTarget =
                  (await descBox.locator('p').count()) > 0
                    ? descBox.locator('p').first()
                    : descBox.first();
                const boxLook = await descBox.first().evaluate((el) => {
                  const cs = globalThis.getComputedStyle(el);
                  return {
                    opacity: cs.opacity,
                    visibility: cs.visibility,
                    height: el.getBoundingClientRect().height
                  };
                });
                const line = await readSingleLine(descTarget);
                const expectedText = t(EXPECTED_REPO_KEYS[i]);
                if (line.text !== expectedText) {
                  issues.push(
                    `${where}: row ${i + 1} description text "${line.text}" != "${expectedText}"`
                  );
                }
                if (
                  boxLook.opacity !== '1' ||
                  boxLook.visibility === 'hidden' ||
                  boxLook.height <= 0
                ) {
                  issues.push(
                    `${where}: row ${i + 1} description not visible at rest (opacity=${boxLook.opacity}, height=${boxLook.height.toFixed(1)})`
                  );
                }
                if (line.scrollWidth > line.clientWidth) {
                  issues.push(
                    `${where}: row ${i + 1} description clipped (${line.scrollWidth} > ${line.clientWidth})`
                  );
                }
                if (line.lineCount !== 1) {
                  issues.push(`${where}: row ${i + 1} description spans ${line.lineCount} lines`);
                }
              }
            }

            // 2. Check hover, focus-visible, and pressed heights + fills on representative rows.
            const restBg = (await readRowStyle(rows.nth(0))).bg;
            for (const rowIndex of [0, 1, 2]) {
              const row = rows.nth(rowIndex);
              await page.mouse.move(5, 5);
              await page.waitForTimeout(250);
              const restStyle = await readRowStyle(row);

              await row.scrollIntoViewIfNeeded();
              await page.evaluate(settle);
              const box = await row.boundingBox();
              assert.ok(box, `${where}: row ${rowIndex + 1} has no bounding box`);
              await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
              await waitFor(
                async () => (await readRowStyle(row)).bg !== restStyle.bg,
                `${where}: row ${rowIndex + 1} hover fill never changed`
              );
              await page.waitForTimeout(350);
              const hoverBox = await row.boundingBox();
              const hoverStyle = await readRowStyle(row);

              if (Math.abs(hoverBox.height - ROW_HEIGHT_PX) > HEIGHT_TOLERANCE_PX) {
                issues.push(
                  `${where}: row ${rowIndex + 1} hover height ${hoverBox.height.toFixed(1)} px != ${ROW_HEIGHT_PX} px`
                );
              }
              if (hoverStyle.bg === restStyle.bg) {
                issues.push(`${where}: row ${rowIndex + 1} hover fill did not change`);
              }
              for (const prop of [
                'transform',
                'boxShadow',
                'borderTopColor',
                'borderRightColor',
                'borderBottomColor',
                'borderLeftColor',
                'iconTransform',
                'iconBg',
                'iconColor',
                'pillBg',
                'pillColor',
                'pillBorder'
              ]) {
                if (hoverStyle[prop] !== restStyle[prop]) {
                  issues.push(
                    `${where}: row ${rowIndex + 1} hover changed ${prop} (${restStyle[prop]} -> ${hoverStyle[prop]})`
                  );
                }
              }
              if (
                hoverStyle.beforeContent !== 'none' &&
                hoverStyle.beforeTransform !== restStyle.beforeTransform
              ) {
                issues.push(
                  `${where}: row ${rowIndex + 1} hover animated ::before bar (${restStyle.beforeTransform} -> ${hoverStyle.beforeTransform})`
                );
              }

              // Pressed state (:active): move off before mouseup so no tab opens.
              await page.mouse.down();
              await waitFor(
                () => row.evaluate((el) => el.matches(':active')),
                `${where}: row ${rowIndex + 1} never read as pressed`
              );
              await page.waitForTimeout(100);
              const pressedBox = await row.boundingBox();
              const pressedStyle = await readRowStyle(row);
              await page.mouse.move(5, 5);
              await page.mouse.up();
              await waitFor(
                async () => (await readRowStyle(row)).bg === restStyle.bg,
                `${where}: row ${rowIndex + 1} kept its fill`
              );

              if (Math.abs(pressedBox.height - ROW_HEIGHT_PX) > HEIGHT_TOLERANCE_PX) {
                issues.push(
                  `${where}: row ${rowIndex + 1} pressed height ${pressedBox.height.toFixed(1)} px != ${ROW_HEIGHT_PX} px`
                );
              }
              if (pressedStyle.bg !== hoverStyle.bg) {
                issues.push(
                  `${where}: row ${rowIndex + 1} pressed fill ${pressedStyle.bg} != hover fill ${hoverStyle.bg}`
                );
              }
            }

            // 3. Keyboard focus via Tab: row 1 gets hover fill, 62 px height, visible outline.
            await page.mouse.move(5, 5);
            const hoverRefRow = rows.nth(0);
            await waitFor(
              async () => (await readRowStyle(hoverRefRow)).bg === restBg,
              `${where}: row 1 kept its fill`
            );
            const refBox = await hoverRefRow.boundingBox();
            await page.mouse.move(refBox.x + refBox.width / 2, refBox.y + refBox.height / 2);
            await waitFor(
              async () => (await readRowStyle(hoverRefRow)).bg !== restBg,
              `${where}: row 1 never took its hover fill`
            );
            await page.evaluate(settle);
            const expectedActiveBg = (await readRowStyle(hoverRefRow)).bg;
            await page.mouse.move(5, 5);
            await waitFor(
              async () => (await readRowStyle(hoverRefRow)).bg === restBg,
              `${where}: row 1 kept its hover fill`
            );

            await page.locator('.github-profile-link').focus();
            await page.keyboard.press('Tab');
            await waitFor(
              () => isFocused(rows.nth(0)),
              `${where}: Tab from profile link did not focus row 1`
            );
            await page.evaluate(settle);
            const focusedIsRow1 = await isFocused(rows.nth(0));
            if (!focusedIsRow1) {
              issues.push(`${where}: Tab from profile link did not focus row 1`);
            } else {
              const focusBox = await rows.nth(0).boundingBox();
              const focusStyle = await readRowStyle(rows.nth(0));
              if (Math.abs(focusBox.height - ROW_HEIGHT_PX) > HEIGHT_TOLERANCE_PX) {
                issues.push(
                  `${where}: row 1 focus height ${focusBox.height.toFixed(1)} px != ${ROW_HEIGHT_PX} px`
                );
              }
              if (focusStyle.bg !== expectedActiveBg) {
                issues.push(
                  `${where}: row 1 focus fill ${focusStyle.bg} != hover fill ${expectedActiveBg}`
                );
              }
              if (focusStyle.outlineStyle === 'none' || focusStyle.outlineWidth < 2) {
                issues.push(
                  `${where}: row 1 focus outline missing (${focusStyle.outlineStyle} ${focusStyle.outlineWidth}px)`
                );
              }
            }

            // 4. Pointer-still test: hover row A until settled, move 3 px above bottom edge of
            // row B, hold still for 1 second, verify hovered row never switches away from B.
            for (const [aboveIdx, nextIdx] of HOLD_PAIRS) {
              await page.mouse.move(5, 5);
              await page.waitForTimeout(350);
              const above = rows.nth(aboveIdx);
              await above.scrollIntoViewIfNeeded();
              await page.evaluate(settle);
              const aboveBox = await above.boundingBox();
              await page.mouse.move(aboveBox.x + aboveBox.width / 2, aboveBox.y + 20);
              await page.waitForTimeout(450);

              const openedStates = await readRowStates(page);
              const targetY = openedStates[nextIdx].bottom - POINTER_OFFSET_FROM_BOTTOM_PX;
              await page.mouse.move(aboveBox.x + aboveBox.width / 2, targetY);

              const samples = [];
              const started = Date.now();
              while (Date.now() - started < HOLD_MS) {
                const now = await readRowStates(page);
                samples.push(now.findIndex((state) => state.hovered));
                await page.waitForTimeout(SAMPLE_MS);
              }
              const drifted = samples.some((hovered) => hovered !== nextIdx);
              if (drifted) {
                issues.push(
                  `${where}: pointer held ${POINTER_OFFSET_FROM_BOTTOM_PX}px above bottom of row ${nextIdx + 1} after row ${aboveIdx + 1} drifted: [${samples.join(',')}]`
                );
              }
            }

            // 5. Enter on row 1 opens its repository in a new tab (only test when row 1 is a link).
            if (language === 'en' && width === 1440) {
              const row1Tag = await rows.nth(0).evaluate((el) => el.tagName);
              if (row1Tag === 'A') {
                await page.mouse.move(5, 5);
                await page.locator('.github-profile-link').focus();
                await page.keyboard.press('Tab');
                await page.evaluate(settle);
                if (!(await isFocused(rows.nth(0)))) {
                  issues.push(
                    `${where}: Tab before Enter landed on ${await activeLabel(page)}, not row 1`
                  );
                } else {
                  const result = await pressEnterAndCheckPopup(context, page);
                  if (!result.opened) {
                    issues.push(`${where}: pressing Enter on row 1 did not open a new tab`);
                  } else if (result.url !== MANAGER_REPO_URL) {
                    issues.push(
                      `${where}: row 1 opened ${result.url}, expected ${MANAGER_REPO_URL}`
                    );
                  }
                }
              }
            }
          } finally {
            await context.close();
          }
        }
      }

      assert.deepEqual(issues, [], `GitHub menu row checks failed:\n${issues.join('\n')}`);
    })
);

test(
  'star link sits on screen, looks like a button, fits one line, and opens the repo with no GitHub fetch',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const issues = [];

      for (const theme of ['dark-default', 'light-default']) {
        for (const language of ['en', 'zh']) {
          const t = translator(language);
          const starText = t('nav.githubProjects.star');
          for (const width of [390, 1440]) {
            const where = `${theme} ${language} ${width}px`;
            const githubRequests = [];
            const { context, page } = await openTab(browser, {
              width,
              language,
              stored: { lancache_selected_theme: theme },
              route: server({ ...answers(), ...themeAnswers(theme) }),
              tab: 'dashboard',
              shown: '.github-trigger'
            });
            page.on('request', (request) => {
              if (isGitHubHost(request.url())) githubRequests.push(request.url());
            });

            try {
              const activeTheme = await page.evaluate(() =>
                globalThis.document.documentElement.getAttribute('data-theme-id')
              );
              if (activeTheme !== theme) {
                issues.push(`${where}: expected active theme ${theme}, got ${activeTheme}`);
              }
              await openMenu(page);
              if (githubRequests.length > 0) {
                issues.push(
                  `${where}: opening menu sent GitHub requests: ${githubRequests.join(', ')}`
                );
              }

              const menu = page.locator('.github-dropdown');
              const starLink = menu.getByRole('link', { name: starText, exact: true });
              if ((await starLink.count()) === 0) {
                issues.push(`${where}: star link "${starText}" is missing`);
                continue;
              }

              const starLine = await readSingleLine(starLink.locator('span'));
              const star = await starLink.evaluate((el) => {
                const cs = globalThis.getComputedStyle(el);
                const rect = el.getBoundingClientRect();
                const menuRect = el.closest('.github-dropdown')?.getBoundingClientRect();
                const textEl = el.querySelector('span') ?? el;
                const textRect = textEl.getBoundingClientRect();
                const textCs = globalThis.getComputedStyle(textEl);
                const innerRight =
                  rect.right - parseFloat(cs.borderRightWidth) - parseFloat(cs.paddingRight);
                return {
                  href: el.getAttribute('href'),
                  target: el.getAttribute('target'),
                  rel: el.getAttribute('rel') ?? '',
                  text: el.textContent.trim(),
                  svgCount: el.querySelectorAll('svg').length,
                  height: rect.height,
                  top: rect.top,
                  bottom: rect.bottom,
                  left: rect.left,
                  right: rect.right,
                  menuRight: menuRect?.right ?? rect.right,
                  borderTopWidth: parseFloat(cs.borderTopWidth),
                  borderTopStyle: cs.borderTopStyle,
                  borderTopColor: cs.borderTopColor,
                  bg: cs.backgroundColor,
                  linkScrollWidth: el.scrollWidth,
                  linkClientWidth: el.clientWidth,
                  textRightOverflow: textRect.right - innerRight,
                  textScrollWidth: textEl.scrollWidth,
                  textClientWidth: textEl.clientWidth,
                  textWhiteSpace: textCs.whiteSpace,
                  viewportW: globalThis.innerWidth,
                  viewportH: globalThis.innerHeight
                };
              });

              if (star.href !== MANAGER_REPO_URL) {
                issues.push(`${where}: star link href ${star.href} != ${MANAGER_REPO_URL}`);
              }
              if (star.target !== '_blank') {
                issues.push(`${where}: star link target ${star.target} != _blank`);
              }
              const relTokens = star.rel.split(/\s+/);
              if (!relTokens.includes('noopener') || !relTokens.includes('noreferrer')) {
                issues.push(`${where}: star link rel "${star.rel}" missing noopener noreferrer`);
              }
              if (star.text !== starText) {
                issues.push(`${where}: star link text "${star.text}" != "${starText}"`);
              }
              if (/\d/.test(star.text)) {
                issues.push(`${where}: star link text contains a count: "${star.text}"`);
              }
              if (star.svgCount !== 1) {
                issues.push(`${where}: star link has ${star.svgCount} icons, expected 1`);
              }
              const minHeight = width < 640 ? 44 : 40;
              if (star.height < minHeight) {
                issues.push(
                  `${where}: star link height ${star.height.toFixed(1)} px < ${minHeight} px`
                );
              }
              if (
                star.borderTopWidth < 1 ||
                star.borderTopStyle === 'none' ||
                star.borderTopColor === star.bg
              ) {
                issues.push(
                  `${where}: star link border not distinct (width=${star.borderTopWidth}, style=${star.borderTopStyle}, border=${star.borderTopColor}, bg=${star.bg})`
                );
              }
              if (
                star.textScrollWidth > star.textClientWidth ||
                star.linkScrollWidth > star.linkClientWidth ||
                star.textRightOverflow > 0.5 ||
                star.right > star.menuRight + 0.5 ||
                starLine.lineCount !== 1
              ) {
                issues.push(
                  `${where}: star link text does not fit one line (scroll=${star.textScrollWidth}/${star.textClientWidth}, linkScroll=${star.linkScrollWidth}/${star.linkClientWidth}, overflow=${star.textRightOverflow.toFixed(1)}px, lines=${starLine.lineCount})`
                );
              }
              if (width === 390) {
                if (star.top < 0 || star.bottom > 844 || star.left < 0 || star.right > 390) {
                  issues.push(
                    `${where}: star link not whole on screen at 390x844 (top=${star.top.toFixed(1)}, bottom=${star.bottom.toFixed(1)}, left=${star.left.toFixed(1)}, right=${star.right.toFixed(1)})`
                  );
                }
              }

              // Check Tab reaches the star link and Enter opens the repository (once per theme/width subset).
              if (theme === 'dark-default' && language === 'en' && width === 1440) {
                await page.locator('.github-repo-item').last().focus();
                await page.keyboard.press('Tab');
                const focusedStar = await isFocused(starLink);
                if (!focusedStar) {
                  issues.push(`${where}: Tab from last repo row did not focus star link`);
                } else {
                  const result = await pressEnterAndCheckPopup(context, page);
                  if (!result.opened) {
                    issues.push(`${where}: pressing Enter on star link did not open a new tab`);
                  } else if (result.url !== MANAGER_REPO_URL) {
                    issues.push(
                      `${where}: star link opened ${result.url}, expected ${MANAGER_REPO_URL}`
                    );
                  }
                }
              }
            } finally {
              await context.close();
            }
          }
        }
      }

      assert.deepEqual(issues, [], `Star link checks failed:\n${issues.join('\n')}`);
    })
);

test(
  'Projects menu fits 320 px with 8 px margins, stays 320 px wide from 336 px up, and manages focus on select vs star',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const issues = [];

      for (const language of ['en', 'zh']) {
        const t = translator(language);
        for (const width of [320, 390]) {
          const where = `${language} ${width}px`;
          const { context, page } = await openTab(browser, {
            width,
            language,
            route: server(answers()),
            tab: 'dashboard',
            shown: '.github-trigger'
          });
          try {
            assert.equal(await page.evaluate(() => globalThis.innerWidth), width);
            await openMenu(page);
            const container = await page.locator('.github-dropdown-container').evaluate((el) => {
              const r = el.getBoundingClientRect();
              return { left: r.left, right: r.right, width: r.width };
            });
            if (width === 320) {
              if (container.left < 8 - 0.5 || container.right > 312 + 0.5) {
                issues.push(
                  `${where}: menu box ${container.left.toFixed(1)}..${container.right.toFixed(1)} violates 8 px margins`
                );
              }
              const clippedText = await page.evaluate(() =>
                [
                  ...globalThis.document.querySelectorAll(
                    '.github-repo-name, .github-repo-description'
                  )
                ]
                  .filter((el) => el.scrollWidth > el.clientWidth)
                  .map((el) => `${el.textContent.trim()} (${el.scrollWidth}>${el.clientWidth})`)
              );
              if (clippedText.length > 0) {
                issues.push(`${where}: clipped text at 320 px: ${clippedText.join(', ')}`);
              }
              const descriptions = page.locator('.github-repo-description');
              const descriptionCount = await descriptions.count();
              for (let i = 0; i < descriptionCount; i += 1) {
                const line = await readSingleLine(descriptions.nth(i));
                if (line.lineCount !== 1) {
                  issues.push(
                    `${where}: description ${i + 1} ("${line.text}") spans ${line.lineCount} lines at 320 px`
                  );
                }
              }
            } else if (Math.abs(container.width - 320) > 0.5) {
              issues.push(`${where}: menu width ${container.width.toFixed(1)} px != 320 px`);
            }

            if (language === 'en' && width === 390) {
              const trigger = page.locator('.github-trigger').filter({ visible: true }).first();
              const routeHandler = (route) =>
                route.fulfill({ contentType: 'text/html', body: '<title>Repository</title>' });
              await context.route(MANAGER_REPO_URL, routeHandler);
              try {
                // Star link leaves the menu open.
                const starPopupPromise = context.waitForEvent('page', { timeout: 10000 });
                await page
                  .getByRole('link', { name: t('nav.githubProjects.star'), exact: true })
                  .click();
                const starPopup = await starPopupPromise.catch(() => null);
                if (starPopup) await starPopup.close();
                await page.evaluate(settle);
                if ((await page.locator('.github-dropdown').count()) !== 1) {
                  issues.push(`${where}: clicking star link closed the menu`);
                }

                // Choosing a project closes the menu and returns focus to the trigger in the first tab.
                const repoPopupPromise = context.waitForEvent('page', { timeout: 10000 });
                await page.locator('.github-repo-item').first().click();
                const repoPopup = await repoPopupPromise.catch(() => null);
                if (repoPopup) await repoPopup.close();
                await waitGone(page, '.github-dropdown');
                if ((await page.locator('.github-dropdown').count()) !== 0) {
                  issues.push(`${where}: clicking project row did not close the menu`);
                }
                const triggerFocused = await isFocused(trigger);
                if (!triggerFocused) {
                  issues.push(`${where}: clicking project row did not return focus to trigger`);
                }
              } finally {
                await context.unroute(MANAGER_REPO_URL, routeHandler);
              }
            }
          } finally {
            await context.close();
          }
        }
      }

      assert.deepEqual(issues, [], `Projects menu fit/focus checks failed:\n${issues.join('\n')}`);
    })
);
