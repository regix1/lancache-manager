import assert from 'node:assert/strict';
import { existsSync } from 'node:fs';
import test from 'node:test';
import { mount, turns } from './component-hooks.mjs';
import { resolveTokens } from './contrast.mjs';
import {
  answerGet,
  answers,
  isFocused,
  openTab,
  rectsOverlap,
  waitFor,
  waitForDialogClosed
} from './tab-page.mjs';
import {
  declaredValue,
  loadApi,
  server,
  settle,
  translator,
  withBrowser
} from './transpile-module.mjs';

/**
 * Checks every footer display row and License dialog in English and Chinese at 390 and 1440 px,
 * confirms `ApiService.getVersion()` keeps returning the version string, and verifies reconnect
 * updates, failed reconnect reads keeping the old line, and remounting after sign-out starting
 * from the newer answer without waiting for another read.
 */

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const REPO_URL = declaredValue('src/utils/constants.ts', 'MANAGER_REPO_URL');
const STEAMKIT_COPYRIGHT = 'Copyright (C) 2018 Ryan Stecker & SteamRE Team';
const DEV_COMMIT = 'a05e93b1234567890abcdef1234567890abcdef1';
const DEV_NEXT_COMMIT = 'b16f04c9876543210fedcba9876543210fedcba9';
const DEV_THIRD_COMMIT = 'deadbeef1234567890abcdef1234567890abcdef';

const stripTags = (text) => text.replace(/<\/?nowrap>/g, '');

const footerCases = [
  {
    name: 'release current',
    build: 'v1.10.7',
    response: {
      version: '1.10.7',
      channel: 'latest',
      commit: null,
      newerVersion: null,
      newerCommit: null
    },
    text: (t) =>
      `${t('footer.name')} ${t('footer.versionNumber', { version: '1.10.7' })} · ${t('footer.license')}`,
    links: (t) => [
      {
        text: t('footer.versionNumber', { version: '1.10.7' }),
        href: `${REPO_URL}/releases/tag/v1.10.7`,
        isUpdate: false
      }
    ]
  },
  {
    name: 'release outdated',
    build: 'v1.10.7',
    response: {
      version: '1.10.7',
      channel: 'latest',
      commit: null,
      newerVersion: '1.10.8',
      newerCommit: null
    },
    text: (t) =>
      `${t('footer.name')} ${t('footer.versionNumber', { version: '1.10.7' })} · ${t('footer.updateAvailableVersion', { version: '1.10.8' })} · ${t('footer.license')}`,
    links: (t) => [
      {
        text: t('footer.versionNumber', { version: '1.10.7' }),
        href: `${REPO_URL}/releases/tag/v1.10.7`,
        isUpdate: false
      },
      {
        text: t('footer.updateAvailableVersion', { version: '1.10.8' }),
        href: `${REPO_URL}/releases/tag/v1.10.8`,
        isUpdate: true
      }
    ]
  },
  {
    name: 'dev current',
    build: DEV_COMMIT,
    response: {
      version: '1.10.7',
      channel: 'dev',
      commit: DEV_COMMIT,
      newerVersion: null,
      newerCommit: null
    },
    text: (t) =>
      `${t('footer.name')} ${t('footer.dev')} · ${DEV_COMMIT.slice(0, 7)} · ${t('footer.license')}`,
    links: () => [
      {
        text: DEV_COMMIT.slice(0, 7),
        href: `${REPO_URL}/commit/${DEV_COMMIT}`,
        isUpdate: false
      }
    ]
  },
  {
    name: 'dev outdated',
    build: DEV_COMMIT,
    response: {
      version: '1.10.7',
      channel: 'dev',
      commit: DEV_COMMIT,
      newerVersion: null,
      newerCommit: DEV_THIRD_COMMIT
    },
    text: (t) =>
      `${t('footer.name')} ${t('footer.dev')} · ${DEV_COMMIT.slice(0, 7)} · ${t('footer.updateAvailable')} · ${t('footer.license')}`,
    links: (t) => [
      {
        text: DEV_COMMIT.slice(0, 7),
        href: `${REPO_URL}/commit/${DEV_COMMIT}`,
        isUpdate: false
      },
      {
        text: t('footer.updateAvailable'),
        href: `${REPO_URL}/compare/${DEV_COMMIT}...main`,
        isUpdate: true
      }
    ]
  },
  {
    name: 'no channel',
    build: null,
    response: {
      version: '1.10.7',
      channel: null,
      commit: null,
      newerVersion: null,
      newerCommit: null
    },
    text: (t) =>
      `${t('footer.name')} ${t('footer.versionNumber', { version: '1.10.7' })} · ${t('footer.license')}`,
    links: () => []
  },
  {
    name: 'request failed',
    build: null,
    response: null,
    text: (t) => `${t('footer.name')} · ${t('footer.license')}`,
    links: () => []
  }
];

const dialogCases = [
  { name: 'release', build: 'v1.10.7', response: footerCases[0].response },
  { name: 'dev', build: DEV_COMMIT, response: footerCases[2].response },
  { name: 'request failed', build: null, response: null }
];

const routeWithThemeAndVersion = (theme, response) => {
  const base = answers();
  const stub = {
    ...base,
    '/api/user-preferences': {
      ...base['/api/user-preferences'],
      selectedTheme: theme
    }
  };
  const serve = server(stub);
  return async (route) => {
    const request = route.request();
    if (request.method() === 'GET' && new URL(request.url()).pathname === '/api/version') {
      return response === null
        ? route.fulfill({ status: 503, json: {} })
        : route.fulfill({ json: response });
    }
    return serve(route);
  };
};

const readFooter = async (page) => {
  const details = await page.evaluate(() => {
    const footer = globalThis.document.querySelector('footer');
    if (!footer) return null;
    const footerRect = footer.getBoundingClientRect();
    const readBoxStyle = (el) => {
      const style = globalThis.getComputedStyle(el);
      return {
        color: style.color,
        fontSize: style.fontSize,
        fontWeight: style.fontWeight
      };
    };
    const anchors = [...footer.querySelectorAll('a')].map((anchor) => {
      const rects = [...anchor.getClientRects()].map((r) => ({
        left: r.left,
        right: r.right,
        top: r.top,
        bottom: r.bottom
      }));
      return {
        text: (anchor.textContent ?? '').trim(),
        href: anchor.getAttribute('href'),
        rel: anchor.getAttribute('rel'),
        target: anchor.getAttribute('target'),
        ...readBoxStyle(anchor),
        rects
      };
    });
    const buttons = [...footer.querySelectorAll('button')].map((button) => ({
      text: (button.textContent ?? '').trim(),
      type: button.getAttribute('type'),
      ...readBoxStyle(button),
      rects: [...button.getClientRects()].map((r) => ({
        left: r.left,
        right: r.right,
        top: r.top,
        bottom: r.bottom
      }))
    }));
    const paragraph = footer.querySelector('p');
    const rows = [];
    if (paragraph) {
      const lineHeight = parseFloat(globalThis.getComputedStyle(paragraph).lineHeight);
      const walker = globalThis.document.createTreeWalker(
        paragraph,
        globalThis.NodeFilter.SHOW_TEXT
      );
      let node = walker.nextNode();
      while (node) {
        const value = node.textContent ?? '';
        for (let i = 0; i < value.length; i += 1) {
          if (/\s/.test(value[i])) continue;
          const range = globalThis.document.createRange();
          range.setStart(node, i);
          range.setEnd(node, i + 1);
          const rect = range.getBoundingClientRect();
          if (rect.width === 0 || rect.height === 0) continue;
          const center = (rect.top + rect.bottom) / 2;
          let row = rows.find((existing) => Math.abs(existing.center - center) < lineHeight * 0.5);
          if (!row) {
            row = { center, text: '' };
            rows.push(row);
          }
          row.text += value[i];
        }
        node = walker.nextNode();
      }
      rows.sort((a, b) => a.center - b.center);
    }
    const text = (footer.textContent ?? '').replace(/\s+/g, ' ').trim();
    return {
      text,
      scrollWidth: footer.scrollWidth,
      clientWidth: footer.clientWidth,
      footerRight: footerRect.right,
      footerLeft: footerRect.left,
      anchors,
      buttons,
      rows: rows.map((row) => row.text.trim())
    };
  });
  if (!details) return null;
  const tokens = await page.evaluate(resolveTokens, ['--theme-error-text', '--theme-warning-text']);
  return {
    ...details,
    errorColor: tokens['--theme-error-text'],
    warningColor: tokens['--theme-warning-text']
  };
};

const readDialog = (page) =>
  page.evaluate(() => {
    const dialog = globalThis.document.querySelector('[role="dialog"]');
    if (!dialog) return null;
    const rect = dialog.getBoundingClientRect();
    const titleId = dialog.getAttribute('aria-labelledby');
    const titleEl = titleId ? globalThis.document.getElementById(titleId) : null;
    const paragraphs = [...dialog.querySelectorAll('.modal-body__content p')].map((p) =>
      (p.textContent ?? '').replace(/\s+/g, ' ').trim()
    );
    const anchors = [...dialog.querySelectorAll('a')].map((anchor) => ({
      text: (anchor.textContent ?? '').trim(),
      href: anchor.getAttribute('href'),
      target: anchor.getAttribute('target'),
      rel: anchor.getAttribute('rel')
    }));
    const tokenRows = (token) => {
      const walker = globalThis.document.createTreeWalker(dialog, globalThis.NodeFilter.SHOW_TEXT);
      let node = walker.nextNode();
      while (node) {
        const value = node.textContent ?? '';
        const at = value.indexOf(token);
        if (at >= 0) {
          const range = globalThis.document.createRange();
          range.setStart(node, at);
          range.setEnd(node, at + token.length);
          const lineHeight = parseFloat(globalThis.getComputedStyle(node.parentElement).lineHeight);
          const centers = [];
          for (const part of range.getClientRects()) {
            if (part.width === 0 || part.height === 0) continue;
            const center = (part.top + part.bottom) / 2;
            if (!centers.some((existing) => Math.abs(existing - center) < lineHeight * 0.5)) {
              centers.push(center);
            }
          }
          return centers.length;
        }
        node = walker.nextNode();
      }
      return 0;
    };
    return {
      title: (titleEl?.textContent ?? '').trim(),
      paragraphs,
      anchors,
      rect: { left: rect.left, right: rect.right, top: rect.top, bottom: rect.bottom },
      vw: globalThis.innerWidth,
      vh: globalThis.innerHeight,
      agplRows: tokenRows('AGPL-3.0'),
      lgplRows: tokenRows('LGPL-2.1')
    };
  });

test('repo root license files exist and both locales carry the exact SteamKit2 copyright line', () => {
  assert.ok(existsSync(new URL('../../LICENSE', import.meta.url)), 'LICENSE missing at repo root');
  assert.ok(
    existsSync(new URL('../../THIRD-PARTY-NOTICES.txt', import.meta.url)),
    'THIRD-PARTY-NOTICES.txt missing at repo root'
  );
  for (const language of ['en', 'zh']) {
    const t = translator(language);
    assert.ok(
      t('footer.licenseSteamKit').includes(STEAMKIT_COPYRIGHT),
      `${language}: footer.licenseSteamKit missing exact SteamKit2 copyright line`
    );
  }
});

for (const item of footerCases) {
  test(
    `footer draws ${item.name} with right links, License button, colors, and no 390 px clipping in en and zh`,
    runsIfPlaywright,
    async () => {
      await withBrowser(async (browser) => {
        for (const language of ['en', 'zh']) {
          const t = translator(language);
          for (const width of [390, 1440]) {
            const { context, page } = await openTab(browser, {
              width,
              language,
              route: answerGet('/api/version', (route) =>
                item.response === null
                  ? route.fulfill({ status: 503, json: {} })
                  : route.fulfill({ json: item.response })
              ),
              tab: 'users',
              shown: 'footer'
            });
            try {
              await page.evaluate(settle);
              const label = `${language} ${width} ${item.name}`;
              const shown = await readFooter(page);
              assert.ok(shown, `${label}: footer missing`);
              assert.ok(
                !shown.text.toLowerCase().includes('unknown'),
                `${label}: footer showed unknown: "${shown.text}"`
              );
              assert.equal(shown.text, item.text(t), `${label}: wrong footer text`);

              const expectedLinks = item.links(t);
              assert.equal(
                shown.anchors.length,
                expectedLinks.length,
                `${label}: wrong link count`
              );

              for (let i = 0; i < expectedLinks.length; i += 1) {
                const actual = shown.anchors[i];
                const expected = expectedLinks[i];
                assert.equal(actual.text, expected.text, `${label}: link text`);
                assert.equal(actual.href, expected.href, `${label}: link href`);
                assert.equal(actual.target, '_blank');
                assert.equal(actual.rel, 'noopener noreferrer');
                if (expected.isUpdate) {
                  assert.equal(
                    actual.color,
                    shown.warningColor,
                    `${label}: update link should use warning amber`
                  );
                  assert.notEqual(
                    actual.color,
                    shown.errorColor,
                    `${label}: update link must not be red`
                  );
                }
                for (const rect of actual.rects) {
                  assert.ok(
                    rect.left >= shown.footerLeft - 0.5 && rect.right <= shown.footerRight + 0.5,
                    `${label}: link "${actual.text}" clipped outside footer`
                  );
                }
              }

              assert.equal(shown.buttons.length, 1, `${label}: expected 1 footer button`);
              const licenseButton = shown.buttons[0];
              assert.equal(licenseButton.text, t('footer.license'), `${label}: button label`);
              assert.equal(licenseButton.type, 'button', `${label}: button type`);
              for (const rect of licenseButton.rects) {
                assert.ok(
                  rect.left >= shown.footerLeft - 0.5 && rect.right <= shown.footerRight + 0.5,
                  `${label}: License button clipped outside footer`
                );
              }
              if (item.name === 'release current') {
                assert.equal(
                  licenseButton.color,
                  shown.anchors[0].color,
                  `${label}: License button color must match version link`
                );
                assert.equal(
                  licenseButton.fontSize,
                  shown.anchors[0].fontSize,
                  `${label}: License button font size must match version link`
                );
                assert.equal(
                  licenseButton.fontWeight,
                  shown.anchors[0].fontWeight,
                  `${label}: License button font weight must match version link`
                );
              }

              for (const rowText of shown.rows) {
                assert.ok(
                  !rowText.startsWith('·') && !rowText.endsWith('·'),
                  `${label}: row starts or ends with a dot: "${rowText}"`
                );
              }

              assert.ok(
                shown.scrollWidth <= shown.clientWidth + 1,
                `${label}: horizontal overflow ${shown.scrollWidth} > ${shown.clientWidth}`
              );

              const boxes = [...shown.anchors, licenseButton];
              for (let i = 0; i < boxes.length; i += 1) {
                for (let j = i + 1; j < boxes.length; j += 1) {
                  for (const rectA of boxes[i].rects) {
                    for (const rectB of boxes[j].rects) {
                      assert.ok(!rectsOverlap(rectA, rectB), `${label}: footer controls overlap`);
                    }
                  }
                }
              }
            } finally {
              await context.close();
            }
          }
        }
      });
    }
  );
}

for (const item of dialogCases) {
  test(
    `License dialog draws ${item.name} copy and links in en and zh at 390 and 1440 px`,
    runsIfPlaywright,
    async () => {
      const themes = item.name === 'release' ? ['dark-default', 'light-default'] : ['dark-default'];
      await withBrowser(async (browser) => {
        for (const theme of themes) {
          for (const language of ['en', 'zh']) {
            const t = translator(language);
            for (const width of [390, 1440]) {
              const { context, page } = await openTab(browser, {
                width,
                language,
                stored: { selectedTheme: theme },
                route: routeWithThemeAndVersion(theme, item.response),
                tab: 'users',
                shown: 'footer'
              });
              try {
                await page.evaluate(settle);
                const licenseButton = page.locator('footer button');
                await licenseButton.click();
                await page.locator('[role="dialog"]').waitFor({ state: 'visible', timeout: 5000 });
                await page.evaluate(settle);

                const label = `${item.name} ${theme} ${language} ${width}`;
                const dialog = await readDialog(page);
                assert.ok(dialog, `${label}: dialog missing`);
                assert.equal(dialog.title, t('footer.license'), `${label}: dialog title`);
                assert.equal(dialog.paragraphs.length, 4, `${label}: expected 4 paragraphs`);
                assert.equal(dialog.paragraphs[0], t('footer.licenseCopyright'), `${label}: copy`);
                assert.equal(
                  dialog.paragraphs[1],
                  stripTags(t('footer.licenseTerms')),
                  `${label}: terms`
                );
                assert.equal(
                  dialog.paragraphs[2],
                  stripTags(t('footer.licenseSteamKit')),
                  `${label}: SteamKit`
                );
                assert.ok(
                  dialog.paragraphs[2].includes(STEAMKIT_COPYRIGHT),
                  `${label}: SteamKit copyright missing`
                );
                assert.deepEqual(dialog.anchors, [
                  {
                    text: t('footer.license'),
                    href: `${REPO_URL}/blob/${item.build ?? 'HEAD'}/LICENSE`,
                    target: '_blank',
                    rel: 'noopener noreferrer'
                  },
                  {
                    text: t('footer.sourceCode'),
                    href: item.build ? `${REPO_URL}/tree/${item.build}` : REPO_URL,
                    target: '_blank',
                    rel: 'noopener noreferrer'
                  },
                  {
                    text: t('footer.thirdPartyNotices'),
                    href: `${REPO_URL}/blob/${item.build ?? 'HEAD'}/THIRD-PARTY-NOTICES.txt`,
                    target: '_blank',
                    rel: 'noopener noreferrer'
                  }
                ]);
                assert.ok(
                  dialog.rect.left >= -0.5 &&
                    dialog.rect.right <= dialog.vw + 0.5 &&
                    dialog.rect.top >= -0.5 &&
                    dialog.rect.bottom <= dialog.vh + 0.5,
                  `${label}: dialog outside viewport`
                );
                assert.equal(dialog.agplRows, 1, `${label}: AGPL-3.0 broke across lines`);
                assert.equal(dialog.lgplRows, 1, `${label}: LGPL-2.1 broke across lines`);

                await page.keyboard.press('Escape');
                await waitForDialogClosed(page);
                assert.equal(
                  await isFocused(licenseButton),
                  true,
                  `${label}: focus did not return to License button`
                );
              } finally {
                await context.close();
              }
            }
          }
        }
      });
    }
  );
}

test(
  'License dialog opens via click, Enter and Space and closes via Escape and X returning focus',
  runsIfPlaywright,
  async () => {
    const t = translator('en');
    await withBrowser(async (browser) => {
      const { context, page } = await openTab(browser, {
        width: 1440,
        language: 'en',
        route: answerGet('/api/version', (route) =>
          route.fulfill({ json: footerCases[0].response })
        ),
        tab: 'users',
        shown: 'footer'
      });
      try {
        await page.evaluate(settle);
        const licenseButton = page.locator('footer button');
        const closeButton = page.locator('[role="dialog"]').getByRole('button', {
          name: t('common.close'),
          exact: true
        });

        await licenseButton.click();
        await page.locator('[role="dialog"]').waitFor({ state: 'visible', timeout: 5000 });
        await page.keyboard.press('Escape');
        await waitForDialogClosed(page);
        assert.equal(await isFocused(licenseButton), true, 'Escape must return focus to License');

        await licenseButton.focus();
        await page.keyboard.press('Enter');
        await page.locator('[role="dialog"]').waitFor({ state: 'visible', timeout: 5000 });
        await closeButton.click();
        await waitForDialogClosed(page);
        assert.equal(await isFocused(licenseButton), true, 'X must return focus to License');

        await licenseButton.focus();
        await page.keyboard.press('Space');
        await page.locator('[role="dialog"]').waitFor({ state: 'visible', timeout: 5000 });
        await page.keyboard.press('Escape');
        await waitForDialogClosed(page);
        assert.equal(await isFocused(licenseButton), true, 'Escape after Space must return focus');
      } finally {
        await context.close();
      }
    });
  }
);

test('ApiService.getVersion keeps returning the version string', async () => {
  const originalFetch = globalThis.fetch;
  try {
    const api = await loadApi('footer-version-string');
    globalThis.fetch = async () =>
      new Response(
        JSON.stringify({
          version: '1.10.7',
          channel: 'latest',
          commit: null,
          newerVersion: '1.10.8',
          newerCommit: null
        }),
        { status: 200, headers: { 'content-type': 'application/json' } }
      );
    assert.equal(await api.getVersion(), '1.10.7');

    globalThis.fetch = async () => new Response(null, { status: 204 });
    assert.equal(await api.getVersion(), '');
  } finally {
    globalThis.fetch = originalFetch;
  }
});

test(
  'footer updates on reconnect without reload, keeps line on failed reread, and seeds remount after sign-out',
  runsIfPlaywright,
  async () => {
    const t = translator('en');
    await withBrowser(async (browser) => {
      const baseAnswers = answers();
      let signedIn = true;
      let sessionNumber = 1;
      let versionCalls = 0;
      let versionMode = {
        kind: 'ok',
        body: {
          version: '1.10.7',
          channel: 'dev',
          commit: DEV_COMMIT,
          newerVersion: null,
          newerCommit: DEV_THIRD_COMMIT
        }
      };

      const base = server(baseAnswers);
      const route = async (requestRoute) => {
        const req = requestRoute.request();
        const pathname = new URL(req.url()).pathname;
        if (pathname === '/api/version' && req.method() === 'GET') {
          versionCalls += 1;
          if (versionMode.kind === 'fail') {
            return requestRoute.fulfill({ status: 503, json: {} });
          }
          return requestRoute.fulfill({ json: versionMode.body });
        }
        if (pathname === '/api/auth/logout' && req.method() === 'POST') {
          signedIn = false;
          return requestRoute.fulfill({ json: { success: true } });
        }
        if (pathname === '/api/auth/status' && req.method() === 'GET') {
          if (!signedIn) {
            return requestRoute.fulfill({
              json: {
                ...baseAnswers['/api/auth/status'],
                isAuthenticated: false,
                sessionType: null,
                sessionId: null,
                accountId: null,
                isMainAdmin: false
              }
            });
          }
          return requestRoute.fulfill({
            json: {
              ...baseAnswers['/api/auth/status'],
              sessionId:
                sessionNumber === 1
                  ? baseAnswers['/api/auth/status'].sessionId
                  : `session-${sessionNumber}`
            }
          });
        }
        return base(requestRoute);
      };

      const { context, page, hub } = await openTab(browser, {
        width: 1440,
        language: 'en',
        route,
        tab: 'users',
        shown: '.split-view ul.list-rows--items > li'
      });
      try {
        await page.locator('footer').waitFor({ state: 'attached', timeout: 5000 });
        await page.evaluate(settle);
        await page.evaluate(() => {
          globalThis.__samePageDocument = 'alive';
        });
        const initial = await readFooter(page);
        assert.equal(
          initial.text,
          `${t('footer.name')} ${t('footer.dev')} · ${DEV_COMMIT.slice(0, 7)} · ${t('footer.updateAvailable')} · ${t('footer.license')}`
        );

        // Reconnect onto a newer dev commit with no update available.
        versionMode = {
          kind: 'ok',
          body: {
            version: '1.10.7',
            channel: 'dev',
            commit: DEV_NEXT_COMMIT,
            newerVersion: null,
            newerCommit: null
          }
        };
        const callsBeforeReconnect = versionCalls;
        hub.drop();
        await page.waitForFunction(
          (expected) =>
            (globalThis.document.querySelector('footer')?.textContent ?? '')
              .replace(/\s+/g, ' ')
              .trim() === expected,
          `${t('footer.name')} ${t('footer.dev')} · ${DEV_NEXT_COMMIT.slice(0, 7)} · ${t('footer.license')}`,
          { timeout: 10000 }
        );
        assert.ok(versionCalls > callsBeforeReconnect, 'reconnect should fetch /api/version again');
        assert.equal(
          await page.evaluate(() => globalThis.__samePageDocument),
          'alive',
          'page must not reload'
        );
        const updated = await readFooter(page);
        assert.equal(updated.anchors.length, 1);
        assert.equal(updated.anchors[0].href, `${REPO_URL}/commit/${DEV_NEXT_COMMIT}`);

        // A failed reread on reconnect must keep the new line.
        versionMode = { kind: 'fail' };
        const callsBeforeFail = versionCalls;
        hub.drop();
        await waitFor(
          () => versionCalls > callsBeforeFail,
          'reconnect never sent another /api/version request'
        );
        await page.evaluate(settle);
        const kept = await readFooter(page);
        assert.equal(
          kept.text,
          `${t('footer.name')} ${t('footer.dev')} · ${DEV_NEXT_COMMIT.slice(0, 7)} · ${t('footer.license')}`,
          'failed reconnect read must keep the previous footer line'
        );

        // Record the very first footer text drawn when the footer remounts after sign-out and sign-in.
        await page.evaluate(() => {
          globalThis.__firstRemountFooter = null;
          globalThis.__sawFooterRemoved = false;
          const observer = new globalThis.MutationObserver(() => {
            const footer = globalThis.document.querySelector('footer');
            if (!footer) {
              globalThis.__sawFooterRemoved = true;
            } else if (globalThis.__sawFooterRemoved && globalThis.__firstRemountFooter === null) {
              globalThis.__firstRemountFooter = (footer.textContent ?? '')
                .replace(/\s+/g, ' ')
                .trim();
              observer.disconnect();
            }
          });
          observer.observe(globalThis.document.body, { childList: true, subtree: true });
        });

        await page.getByRole('button', { name: 'Log out', exact: true }).click();
        await page.locator('footer').waitFor({ state: 'detached', timeout: 5000 });

        // Sign back in with a new session ID while /api/version stays failing so only cachedVersion can supply the new commit.
        sessionNumber += 1;
        signedIn = true;
        await page.evaluate(() => {
          globalThis.dispatchEvent(new Event('auth-state-changed'));
        });
        await page.locator('footer').waitFor({ state: 'attached', timeout: 5000 });
        await page.evaluate(settle);

        const firstRemountText = await page.evaluate(() => globalThis.__firstRemountFooter);
        assert.equal(
          firstRemountText,
          `${t('footer.name')} ${t('footer.dev')} · ${DEV_NEXT_COMMIT.slice(0, 7)} · ${t('footer.license')}`,
          'remounted footer must show the newer build from its first draw'
        );
      } finally {
        await context.close();
      }
    });
  }
);

test('an open page shows the update link once the server finds a newer version', async (t) => {
  t.mock.timers.enable({ apis: ['setInterval'] });
  const build = (newerVersion) => ({
    version: '1.10.7',
    channel: 'latest',
    commit: null,
    newerVersion,
    newerCommit: null
  });
  let answer = build(null);
  let reads = 0;
  const footer = mount('src/components/layout/Footer.tsx', 'Footer', {
    use: () => build(null),
    useSignalR: () => ({ isConnected: true }),
    useTranslation: () => ({ t: (key, values) => [key, values?.version].join(' ') }),
    Modal: () => null,
    Trans: ({ i18nKey }) => i18nKey,
    ApiService: {
      getVersionResponse: async () => {
        reads += 1;
        return answer;
      }
    }
  });
  footer.draw();
  answer = build('1.10.8');
  t.mock.timers.tick(6 * 60 * 60 * 1000);
  await turns(3);
  assert.match(JSON.stringify(footer.draw()), /footer\.updateAvailableVersion 1\.10\.8/);

  footer.unmount();
  const readsAtUnmount = reads;
  t.mock.timers.tick(6 * 60 * 60 * 1000);
  assert.equal(reads, readsAtUnmount, 'a footer that left the page reads nothing more');
});
