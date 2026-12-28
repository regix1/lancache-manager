import assert from 'node:assert/strict';
import { existsSync } from 'node:fs';
import test from 'node:test';
import { pathToFileURL } from 'node:url';
import { browserBundle } from './browser-bundle.mjs';
import { dashboardBatch, schedulesAnswers } from './live-refetch-harness.mjs';
import {
  loginButton,
  makeChallenge,
  prefillAnswers,
  prefillHubRoute,
  session,
  SESSION_ID,
  signInRoute,
  submitSteamPhoneStep
} from './prefill-page.mjs';
import {
  activeLabel,
  closeMenu,
  isFocused,
  openTab,
  waitFor,
  waitForDialogClosed,
  waitGone
} from './tab-page.mjs';
import { builtStyles, reactScript, server, settle } from './transpile-module.mjs';

const PLAYWRIGHT_PATH = process.env.PLAYWRIGHT_PATH;

const DIALOG_HARNESS_ENTRY = `
  import React, { useEffect, useRef, useState } from 'react';
  import { createRoot } from 'react-dom/client';
  import { Modal } from '@components/ui/Modal';
  import { SetupGate } from '@components/modals/SetupGate';
  import { ActionMenu, ActionMenuItem } from '@components/ui/ActionMenu';

  const LateFocusHeading = ({ mode }) => {
    const headingRef = useRef(null);
    useEffect(() => {
      if (mode === 'effect') {
        headingRef.current?.focus();
      } else {
        requestAnimationFrame(() => headingRef.current?.focus());
      }
    }, [mode]);
    return (
      <h3 id="late" tabIndex={-1} ref={headingRef}>
        Late heading
      </h3>
    );
  };

  const DialogShell = ({ kind, opened, title, onClose, children }) =>
    kind === 'gate' ? (
      <SetupGate maxWidth="xl" icon={null} opened={opened} title={title} onClose={onClose}>
        {children}
      </SetupGate>
    ) : (
      <Modal
        dismissOnBackdrop={false}
        stackPriority={kind === 'elevated' ? 'elevated' : 'normal'}
        opened={opened}
        title={title}
        onClose={onClose}
      >
        {children}
      </Modal>
    );

  const DialogBody = ({ id, menuToo, tall, children }) => {
    const [cause, setCause] = useState('none');
    const [menuOpen, setMenuOpen] = useState(false);
    const [showItem, setShowItem] = useState(true);
    globalThis['cause_' + id] = setCause;
    globalThis['item_' + id] = setShowItem;
    return (
      <>
        <button id={id + '-first'} type="button">
          First
        </button>
        {cause === 'autofocus' ? (
          <input id="fresh" autoFocus />
        ) : cause === 'effect' || cause === 'frame' ? (
          <LateFocusHeading mode={cause} />
        ) : cause === 'remove' ? null : (
          <button
            id={id + '-ctl'}
            type="button"
            disabled={cause === 'disabled'}
            hidden={cause === 'hidden'}
          >
            Control
          </button>
        )}
        {menuToo && (
          <ActionMenu
            isOpen={menuOpen}
            onClose={() => setMenuOpen(false)}
            trigger={
              <button id="menu" type="button" onClick={() => setMenuOpen((prev) => !prev)}>
                Menu
              </button>
            }
          >
            <span id="label">Group label</span>
            {showItem && <ActionMenuItem onClick={() => undefined}>Item</ActionMenuItem>}
          </ActionMenu>
        )}
        {tall && <div className="df-tall">Tall body</div>}
        <button id={id + '-last'} type="button">
          Last
        </button>
        {children}
      </>
    );
  };

  function DialogScenario({ lower, upper, nested, menu, tall }) {
    const [lowerOpen, setLowerOpen] = useState(false);
    const [upperOpen, setUpperOpen] = useState(false);
    globalThis.setLowerOpen = setLowerOpen;
    globalThis.setUpperOpen = setUpperOpen;
    globalThis.closedDialogs = globalThis.closedDialogs ?? [];
    const upperDialog = upper ? (
      <DialogShell
        kind={upper}
        opened={upperOpen}
        title="Upper"
        onClose={() => {
          globalThis.closedDialogs.push('upper');
          setUpperOpen(false);
        }}
      >
        <DialogBody id="b" menuToo={false} tall={false} />
      </DialogShell>
    ) : null;
    return (
      <div>
        <button id="opener" type="button" onClick={() => setLowerOpen(true)}>
          Open
        </button>
        <DialogShell
          kind={lower}
          opened={lowerOpen}
          title="Lower"
          onClose={() => {
            globalThis.closedDialogs.push('lower');
            setLowerOpen(false);
          }}
        >
          <DialogBody id="a" menuToo={menu} tall={tall}>
            {nested ? upperDialog : null}
          </DialogBody>
        </DialogShell>
        {nested ? null : upperDialog}
        <div className="df-page-tall" />
      </div>
    );
  }

  globalThis.mountDialogScenario = (props) => {
    createRoot(globalThis.document.getElementById('root')).render(<DialogScenario {...props} />);
  };
`;

const mountScenario = async (browser, harnessScript, styles, reactBundle, props) => {
  const context = await browser.newContext({ viewport: { width: 1280, height: 800 } });
  const page = await context.newPage();
  const pageErrors = [];
  page.on('pageerror', (error) => pageErrors.push(error.message));
  await page.setContent(
    '<!doctype html><html><head><style>.df-tall{height:1500px}.df-page-tall{height:2000px}</style></head><body><div id="root"></div></body></html>'
  );
  await page.addStyleTag({ content: styles });
  await page.addScriptTag({ content: reactBundle });
  await page.addScriptTag({ content: harnessScript });
  const width = await page.evaluate(() => globalThis.innerWidth);
  assert.equal(width, 1280);
  await page.evaluate((scenarioProps) => globalThis.mountDialogScenario(scenarioProps), props);
  return { context, page, pageErrors };
};

const recordFocusIn = (page) =>
  page.evaluate(() => {
    globalThis.focusHistory = [];
    if (globalThis.focusListener) {
      globalThis.document.removeEventListener('focusin', globalThis.focusListener, true);
    }
    globalThis.focusListener = (event) => {
      const target = event.target;
      if (!(target instanceof globalThis.Element)) return;
      const role = target.getAttribute('role');
      const label =
        role === 'dialog'
          ? `${target.textContent?.includes('Upper') ? 'upper' : 'lower'} BOX`
          : target.id || target.getAttribute('aria-label') || target.tagName;
      globalThis.focusHistory.push(label);
    };
    globalThis.document.addEventListener('focusin', globalThis.focusListener, true);
  });

// Runs in the page.
const focusTag = () => {
  const active = globalThis.document.activeElement;
  if (!(active instanceof globalThis.Element)) return 'NONE';
  const dialog = active.closest('[role="dialog"]');
  const owner = dialog ? (dialog.textContent?.includes('Upper') ? 'upper' : 'lower') : '';
  if (active.getAttribute('role') === 'dialog') return `${owner} BOX`;
  const id = active.id || active.getAttribute('aria-label') || active.tagName;
  return owner ? `${id} in ${owner}` : id;
};

const readFocusTag = (page) => page.evaluate(focusTag);

const waitForFocusTag = async (page, expected, message) => {
  try {
    await page.waitForFunction(`(${focusTag})() === ${JSON.stringify(expected)}`, undefined, {
      timeout: 1000
    });
  } catch {
    const actual = await readFocusTag(page);
    assert.equal(actual, expected, `${message} (got ${actual})`);
  }
};

/** Moves the keyboard focus to the item of the open menu. */
const focusMenuItem = async (page) => {
  await page.getByRole('button', { name: 'Item', exact: true }).focus();
  assert.equal(await readFocusTag(page), 'BUTTON', 'the menu item has the focus');
};

const openLower = async (page) => {
  await page.locator('#opener').focus();
  await page.keyboard.press('Enter');
  await page.locator('#a-ctl').waitFor();
  await page.evaluate(settle);
  await recordFocusIn(page);
};

const openUpper = async (page) => {
  await page.locator('#a-ctl').focus();
  await page.evaluate(() => globalThis.setUpperOpen(true));
  await page.locator('#b-ctl').waitFor();
  await page.evaluate(settle);
};

const triggerCause = (page, id, cause) =>
  page.evaluate(([targetId, nextCause]) => globalThis[`cause_${targetId}`](nextCause), [id, cause]);

const SERVICE_HUB = {
  steam: 'steam-daemon',
  xbox: 'xbox-prefill-daemon'
};

const openPrefillSignIn = async (browser, service) => {
  const sent = { cancels: 0 };
  const first =
    service === 'steam'
      ? {
          ...makeChallenge('device-confirmation'),
          operationId: 'op-1',
          sessionId: SESSION_ID,
          loginAttempt: 1
        }
      : {
          ...makeChallenge('device-code', {
            userCode: 'ABCD-1234',
            verificationUri: 'https://www.microsoft.com/link'
          }),
          operationId: 'op-1',
          sessionId: SESSION_ID,
          loginAttempt: 1
        };
  const results = {
    GetMySessions: [
      { ...session(), id: SESSION_ID, authState: 'NotAuthenticated', loginAttempt: 0 }
    ]
  };
  const base = prefillAnswers();
  const serve = server({
    ...base,
    '/api/dashboard/batch': dashboardBatch(),
    '/api/auth/status': { ...base['/api/auth/status'], xboxPrefillEnabled: true }
  });
  const route = signInRoute(
    service,
    first,
    prefillHubRoute(SERVICE_HUB[service], serve, results),
    sent
  );
  const opened = await openTab(browser, {
    width: 1440,
    language: 'en',
    stored: { lancache_time_range: 'live', 'lancache-selected-service': service },
    route,
    tab: 'prefill',
    shown: '.prefill-log-card'
  });
  const width = await opened.page.evaluate(() => globalThis.innerWidth);
  assert.equal(width, 1440);
  const opener = loginButton(opened.page, service);
  await opener.press('Enter');
  await opened.page.locator('[role="dialog"]').waitFor();
  await opened.page.evaluate(settle);
  return { ...opened, opener, sent };
};

const openScheduledSignIn = async (browser) => {
  const sent = { cancels: 0 };
  const stub = schedulesAnswers('dark-default');
  const [steam] = stub['/api/system/prefill/persistent/list'];
  stub['/api/system/prefill/persistent/list'] = [
    { ...steam, isAuthenticated: false, authExpiresAtUtc: null }
  ];
  stub['/api/system/prefill/persistent/integration-login'] = {
    available: false,
    reason: 'no-saved-login',
    account: null
  };
  const serve = server(stub);
  let downloadsHub = null;
  const queuedChallenges = [makeChallenge('password'), makeChallenge('device-confirmation')];
  const opened = await openTab(browser, {
    width: 1440,
    language: 'en',
    stored: { 'management-active-section': 'schedules' },
    route: async (route) => {
      const pathname = new URL(route.request().url()).pathname;
      const prefix = '/api/system/prefill/persistent/';
      if (pathname.startsWith(prefix)) {
        const endpoint = pathname.slice(prefix.length);
        if (endpoint === 'login') {
          return route.fulfill({ json: { ...makeChallenge('username'), sessionId: 'pc-Steam' } });
        }
        if (endpoint === 'credential') {
          await route.fulfill({ json: {} });
          const challenge = queuedChallenges.shift();
          if (challenge && downloadsHub) {
            setTimeout(() => {
              downloadsHub.send('CredentialChallenge', { sessionId: 'pc-Steam', challenge });
            }, 60);
          }
          return;
        }
        if (endpoint === 'cancel-login') {
          sent.cancels += 1;
          return route.fulfill({ json: {} });
        }
        if (endpoint === 'challenge') {
          return route.fulfill({ status: 204, body: '' });
        }
      }
      return serve(route);
    },
    tab: 'management',
    shown: '.scheduled-prefill-schedule-table__cell--container'
  });
  downloadsHub = opened.hub;
  const width = await opened.page.evaluate(() => globalThis.innerWidth);
  assert.equal(width, 1440);
  await opened.page
    .locator('.scheduled-prefill-schedule-table__row.scheduled-prefill-platform--steam button')
    .first()
    .press('Enter');
  await opened.page.locator('[role="dialog"]').waitFor();
  await opened.page.evaluate(settle);
  await opened.page
    .locator('[role="dialog"] button', { hasText: /log ?in to/i })
    .first()
    .press('Enter');
  await opened.page.locator('[role="dialog"] input[type="password"]').waitFor();
  await opened.page.evaluate(settle);
  return { ...opened, sent };
};

const activeDialogIndex = (page) =>
  page.evaluate(() => {
    const dialogs = [...globalThis.document.querySelectorAll('[role="dialog"]')];
    const active = globalThis.document.activeElement;
    const owner = active instanceof globalThis.Element ? active.closest('[role="dialog"]') : null;
    return {
      isBox: active instanceof globalThis.Element && active.getAttribute('role') === 'dialog',
      index: owner ? dialogs.indexOf(owner) : -1,
      count: dialogs.length
    };
  });

const DIALOG_PAIRS = [
  ['modal', 'modal', false],
  ['modal', 'elevated', false],
  ['gate', 'modal', false],
  ['gate', 'modal', true],
  ['modal', 'modal', true]
];

const pairName = (lower, upper, nested) =>
  `${upper} over ${lower}${nested ? ' (React child)' : ''}`;

if (!PLAYWRIGHT_PATH) {
  test(
    'dialog focus checks require PLAYWRIGHT_PATH',
    { skip: 'PLAYWRIGHT_PATH is not set' },
    () => undefined
  );
} else {
  assert.ok(
    existsSync(new URL('../dist/index.html', import.meta.url)),
    'run npm run build before this test'
  );
  const playwright = await import(pathToFileURL(PLAYWRIGHT_PATH).href);
  const harnessScript = await browserBundle(DIALOG_HARNESS_ENTRY);
  const styles = builtStyles();
  const reactBundle = reactScript();

  for (const browserName of ['chromium', 'webkit']) {
    test.describe(browserName, () => {
      let browser = null;

      test.before(async () => {
        browser = await playwright[browserName].launch({ headless: true });
      });

      test.after(async () => {
        if (browser) await browser.close();
      });

      // B1
      for (const action of ['Escape', 'Tab']) {
        test(`B1 Prefill Steam phone step: ${action}`, async () => {
          const { context, page, opener, sent } = await openPrefillSignIn(browser, 'steam');
          try {
            await submitSteamPhoneStep(page);
            await waitFor(
              async () => (await activeDialogIndex(page)).isBox,
              'expected focus on dialog box'
            );
            const before = await activeDialogIndex(page);
            assert.equal(
              before.isBox,
              true,
              `expected focus on dialog box, got ${await activeLabel(page)}`
            );
            if (action === 'Escape') {
              await closeMenu(page);
              await waitGone(page, '[role="dialog"]');
              await page.evaluate(settle);
              assert.equal(await page.locator('[role="dialog"]').count(), 0);
              assert.equal(sent.cancels, 0);
              assert.equal(
                await isFocused(opener),
                true,
                `expected opener focus, got ${await activeLabel(page)}`
              );
            } else {
              await page.keyboard.press('Tab');
              const after = await activeDialogIndex(page);
              assert.equal(
                after.index,
                0,
                `expected Tab inside dialog, got ${await activeLabel(page)}`
              );
              assert.equal(after.isBox, false);
            }
          } finally {
            await context.close();
          }
        });
      }

      // B2
      for (const action of ['Escape', 'Tab']) {
        test(`B2 Prefill Xbox device-code step: ${action}`, async () => {
          const { context, page, opener, sent } = await openPrefillSignIn(browser, 'xbox');
          try {
            await page
              .locator('[role="dialog"]')
              .getByRole('button', { name: 'Continue', exact: true })
              .press('Enter');
            await page.getByText('ABCD-1234').first().waitFor();
            await page.evaluate(settle);
            await waitFor(
              async () => (await activeDialogIndex(page)).isBox,
              'expected focus on dialog box'
            );
            const before = await activeDialogIndex(page);
            assert.equal(
              before.isBox,
              true,
              `expected focus on dialog box, got ${await activeLabel(page)}`
            );
            if (action === 'Escape') {
              await closeMenu(page);
              await waitGone(page, '[role="dialog"]');
              await page.evaluate(settle);
              assert.equal(await page.locator('[role="dialog"]').count(), 0);
              assert.equal(sent.cancels, 0);
              assert.equal(
                await isFocused(opener),
                true,
                `expected opener focus, got ${await activeLabel(page)}`
              );
            } else {
              await page.keyboard.press('Tab');
              const after = await activeDialogIndex(page);
              assert.equal(
                after.index,
                0,
                `expected Tab inside dialog, got ${await activeLabel(page)}`
              );
              assert.equal(after.isBox, false);
            }
          } finally {
            await context.close();
          }
        });
      }

      // B3
      for (const action of ['Escape', 'Tab']) {
        test(`B3 Scheduled Prefill Steam phone step: ${action}`, async () => {
          const { context, page, sent } = await openScheduledSignIn(browser);
          try {
            await submitSteamPhoneStep(page);
            await waitFor(async () => {
              const state = await activeDialogIndex(page);
              return state.count === 2 && state.isBox && state.index === 1;
            }, 'expected focus on upper dialog box');
            const before = await activeDialogIndex(page);
            assert.equal(before.count, 2);
            assert.equal(
              before.isBox,
              true,
              `expected focus on upper box, got ${await activeLabel(page)}`
            );
            assert.equal(before.index, 1, `expected upper dialog index 1, got ${before.index}`);
            if (action === 'Escape') {
              await closeMenu(page);
              await waitForDialogClosed(page, 1);
              await page.evaluate(settle);
              assert.equal(sent.cancels, 1);
              const mid = await activeDialogIndex(page);
              assert.equal(mid.count, 1);
              assert.equal(
                mid.index,
                0,
                `expected focus inside container dialog, got ${await activeLabel(page)}`
              );
              await closeMenu(page);
              await waitGone(page, '[role="dialog"]');
              await page.evaluate(settle);
              assert.equal(await page.locator('[role="dialog"]').count(), 0);
            } else {
              for (let step = 0; step < 2; step += 1) {
                await page.keyboard.press('Tab');
                const after = await activeDialogIndex(page);
                assert.equal(
                  after.index,
                  1,
                  `expected Tab ${step + 1} inside upper dialog, got ${await activeLabel(page)}`
                );
                assert.equal(after.isBox, false);
              }
            }
          } finally {
            await context.close();
          }
        });
      }

      // B4
      for (const action of ['Escape', 'Tab']) {
        test(`B4 Scheduled Prefill click beside sign-in dialog: ${action}`, async () => {
          const { context, page, sent } = await openScheduledSignIn(browser);
          try {
            await page.locator('[role="dialog"] input[type="password"]').last().focus();
            await page.mouse.click(12, 500);
            await waitFor(async () => {
              const state = await activeDialogIndex(page);
              return state.count === 2 && state.isBox && state.index === 1;
            }, 'expected focus on upper dialog box');
            const before = await activeDialogIndex(page);
            assert.equal(before.count, 2);
            assert.equal(
              before.isBox,
              true,
              `expected focus on upper box, got ${await activeLabel(page)}`
            );
            assert.equal(before.index, 1, `expected upper dialog index 1, got ${before.index}`);
            if (action === 'Escape') {
              await closeMenu(page);
              await waitForDialogClosed(page, 1);
              await page.evaluate(settle);
              assert.equal(sent.cancels, 1);
              const mid = await activeDialogIndex(page);
              assert.equal(mid.count, 1);
              assert.equal(
                mid.index,
                0,
                `expected focus inside container dialog, got ${await activeLabel(page)}`
              );
              await closeMenu(page);
              await waitGone(page, '[role="dialog"]');
              await page.evaluate(settle);
              assert.equal(await page.locator('[role="dialog"]').count(), 0);
            } else {
              await page.keyboard.press('Tab');
              const after = await activeDialogIndex(page);
              assert.equal(
                after.index,
                1,
                `expected Tab inside upper dialog, got ${await activeLabel(page)}`
              );
              assert.equal(after.isBox, false);
            }
          } finally {
            await context.close();
          }
        });
      }

      // C1
      for (const kind of ['modal', 'gate']) {
        for (const cause of ['remove', 'disabled', 'hidden']) {
          for (const action of ['Escape', 'Tab']) {
            test(`C1 ${kind} control ${cause}: ${action}`, async () => {
              const { context, page, pageErrors } = await mountScenario(
                browser,
                harnessScript,
                styles,
                reactBundle,
                {
                  lower: kind,
                  upper: null,
                  nested: false,
                  menu: false,
                  tall: false
                }
              );
              try {
                await openLower(page);
                await page.locator('#a-ctl').focus();
                await triggerCause(page, 'a', cause);
                await waitForFocusTag(
                  page,
                  'lower BOX',
                  `expected ${kind} box to receive focus after ${cause}`
                );
                if (action === 'Escape') {
                  await page.keyboard.press('Escape');
                  await waitGone(page, '[role="dialog"]');
                  await page.evaluate(settle);
                  assert.deepEqual(await page.evaluate(() => globalThis.closedDialogs), ['lower']);
                  await waitForFocusTag(page, 'opener', 'expected opener focus after close');
                } else {
                  await page.keyboard.press('Tab');
                  const tag = await readFocusTag(page);
                  assert.match(tag, / in lower$/, `expected Tab inside ${kind}, got ${tag}`);
                }
                assert.deepEqual(pageErrors, []);
              } finally {
                await context.close();
              }
            });
          }
        }
      }

      // C2
      for (const kind of ['modal', 'gate']) {
        for (const startFocus of ['control', 'box']) {
          for (const action of ['Escape', 'Tab']) {
            test(`C2 ${kind} click beside (from ${startFocus}): ${action}`, async () => {
              const { context, page, pageErrors } = await mountScenario(
                browser,
                harnessScript,
                styles,
                reactBundle,
                {
                  lower: kind,
                  upper: null,
                  nested: false,
                  menu: false,
                  tall: false
                }
              );
              try {
                await openLower(page);
                if (startFocus === 'control') {
                  await page.locator('#a-ctl').focus();
                } else {
                  await page.locator('[role="dialog"]').focus();
                }
                await page.mouse.click(8, 8);
                await waitForFocusTag(
                  page,
                  'lower BOX',
                  `expected ${kind} box focus after click beside`
                );
                if (action === 'Escape') {
                  await page.keyboard.press('Escape');
                  await waitGone(page, '[role="dialog"]');
                  await page.evaluate(settle);
                  assert.deepEqual(await page.evaluate(() => globalThis.closedDialogs), ['lower']);
                  await waitForFocusTag(page, 'opener', 'expected opener focus after close');
                } else {
                  await page.keyboard.press('Tab');
                  const tag = await readFocusTag(page);
                  assert.match(tag, / in lower$/, `expected Tab inside ${kind}, got ${tag}`);
                }
                assert.deepEqual(pageErrors, []);
              } finally {
                await context.close();
              }
            });
          }
        }
      }

      // C3
      for (const kind of ['modal', 'gate']) {
        test(`C3 ${kind} autoFocus replacement keeps box out of focus`, async () => {
          const { context, page, pageErrors } = await mountScenario(
            browser,
            harnessScript,
            styles,
            reactBundle,
            {
              lower: kind,
              upper: null,
              nested: false,
              menu: false,
              tall: false
            }
          );
          try {
            await openLower(page);
            await page.locator('#a-ctl').focus();
            await page.evaluate(() => {
              globalThis.focusHistory = [];
            });
            await triggerCause(page, 'a', 'autofocus');
            await waitFor(
              async () => (await readFocusTag(page)) === 'fresh in lower',
              'expected autofocus input to receive focus'
            );
            await page.waitForTimeout(200);
            assert.equal(await readFocusTag(page), 'fresh in lower');
            const history = await page.evaluate(() => globalThis.focusHistory);
            assert.equal(
              history.includes('lower BOX'),
              false,
              `box unexpectedly received focus: ${history.join(', ')}`
            );
            assert.deepEqual(pageErrors, []);
          } finally {
            await context.close();
          }
        });
      }

      // C4
      for (const kind of ['modal', 'gate']) {
        for (const mode of ['effect', 'frame']) {
          test(`C4 ${kind} heading focused by ${mode}`, async () => {
            const { context, page, pageErrors } = await mountScenario(
              browser,
              harnessScript,
              styles,
              reactBundle,
              {
                lower: kind,
                upper: null,
                nested: false,
                menu: false,
                tall: false
              }
            );
            try {
              await openLower(page);
              await page.locator('#a-ctl').focus();
              await triggerCause(page, 'a', mode);
              await waitForFocusTag(page, 'late in lower', 'expected heading focus');
              await page.waitForTimeout(200);
              assert.equal(await readFocusTag(page), 'late in lower');
              assert.deepEqual(pageErrors, []);
            } finally {
              await context.close();
            }
          });
        }
      }

      // C5
      for (const [lower, upper, nested] of DIALOG_PAIRS) {
        test(`C5 ${pairName(lower, upper, nested)}: control removed in upper`, async () => {
          const { context, page, pageErrors } = await mountScenario(
            browser,
            harnessScript,
            styles,
            reactBundle,
            {
              lower,
              upper,
              nested,
              menu: false,
              tall: false
            }
          );
          try {
            await openLower(page);
            await openUpper(page);
            await page.locator('#b-ctl').focus();
            await triggerCause(page, 'b', 'remove');
            await waitForFocusTag(page, 'upper BOX', 'expected upper box focus');
            await page.keyboard.press('Escape');
            await page.evaluate(settle);
            await waitForDialogClosed(page, 1);
            assert.deepEqual(await page.evaluate(() => globalThis.closedDialogs), ['upper']);
            assert.deepEqual(pageErrors, []);
          } finally {
            await context.close();
          }
        });
      }

      // C6
      for (const [lower, upper, nested] of [
        ...DIALOG_PAIRS,
        ['modal', 'gate', false],
        ['modal', 'gate', true]
      ]) {
        test(`C6 ${pairName(lower, upper, nested)}: control removed in lower keeps upper focus`, async () => {
          const { context, page, pageErrors } = await mountScenario(
            browser,
            harnessScript,
            styles,
            reactBundle,
            {
              lower,
              upper,
              nested,
              menu: false,
              tall: false
            }
          );
          try {
            await openLower(page);
            await openUpper(page);
            await page.locator('#b-ctl').focus();
            await triggerCause(page, 'a', 'remove');
            await page.waitForTimeout(200);
            assert.equal(await readFocusTag(page), 'b-ctl in upper');
            assert.deepEqual(pageErrors, []);
          } finally {
            await context.close();
          }
        });
      }

      // C7
      test('C7 Modal as React child of SetupGate traps Tab inside Modal', async () => {
        const { context, page, pageErrors } = await mountScenario(
          browser,
          harnessScript,
          styles,
          reactBundle,
          {
            lower: 'gate',
            upper: 'modal',
            nested: true,
            menu: false,
            tall: false
          }
        );
        try {
          await openLower(page);
          await openUpper(page);
          await page.locator('#b-first').focus();
          for (let step = 0; step < 3; step += 1) {
            await page.keyboard.press('Tab');
            const tag = await readFocusTag(page);
            assert.match(tag, / in upper$/, `Tab ${step + 1} escaped Modal into ${tag}`);
          }
          assert.deepEqual(pageErrors, []);
        } finally {
          await context.close();
        }
      });

      // C8
      test('C8 normal Modal opened after elevated Modal returns focus to elevated Modal', async () => {
        const { context, page, pageErrors } = await mountScenario(
          browser,
          harnessScript,
          styles,
          reactBundle,
          {
            lower: 'elevated',
            upper: 'modal',
            nested: false,
            menu: false,
            tall: false
          }
        );
        try {
          await openLower(page);
          await openUpper(page);
          await page.locator('#b-ctl').focus();
          await triggerCause(page, 'b', 'remove');
          await waitForFocusTag(page, 'lower BOX', 'expected elevated box focus');
          await page.keyboard.press('Escape');
          await page.evaluate(settle);
          await waitForDialogClosed(page, 1);
          assert.deepEqual(await page.evaluate(() => globalThis.closedDialogs), ['lower']);
          assert.deepEqual(pageErrors, []);
        } finally {
          await context.close();
        }
      });

      // C9
      for (const [lower, upper, nested] of DIALOG_PAIRS) {
        test(`C9 ${pairName(lower, upper, nested)}: closing upper restores opener without focusing lower box`, async () => {
          const { context, page, pageErrors } = await mountScenario(
            browser,
            harnessScript,
            styles,
            reactBundle,
            {
              lower,
              upper,
              nested,
              menu: false,
              tall: false
            }
          );
          try {
            await openLower(page);
            await openUpper(page);
            await page.locator('#b-ctl').focus();
            await page.evaluate(() => {
              globalThis.focusHistory = [];
              globalThis.setUpperOpen(false);
            });
            // Between the removal of the closed dialog and the moment the focus is given back,
            // nothing holds the focus, for longer on a busy machine.
            await waitForDialogClosed(page, 1);
            await page.waitForFunction(
              () => globalThis.document.activeElement !== globalThis.document.body
            );
            assert.equal(await readFocusTag(page), 'a-ctl in lower');
            await page.waitForTimeout(300);
            assert.equal(await readFocusTag(page), 'a-ctl in lower');
            const history = await page.evaluate(() => globalThis.focusHistory);
            assert.equal(
              history.includes('lower BOX'),
              false,
              `lower BOX received focus: ${history.join(', ')}`
            );
            assert.deepEqual(pageErrors, []);
          } finally {
            await context.close();
          }
        });
      }

      // C10
      for (const [lower, upper, nested] of DIALOG_PAIRS) {
        test(`C10 ${pairName(lower, upper, nested)}: closing upper without opener focuses lower box`, async () => {
          const { context, page, pageErrors } = await mountScenario(
            browser,
            harnessScript,
            styles,
            reactBundle,
            {
              lower,
              upper,
              nested,
              menu: false,
              tall: false
            }
          );
          try {
            await openLower(page);
            await openUpper(page);
            await page.locator('#b-ctl').focus();
            await triggerCause(page, 'a', 'remove');
            await page.waitForTimeout(100);
            await page.evaluate(() => globalThis.setUpperOpen(false));
            await page.waitForTimeout(600);
            await waitForFocusTag(
              page,
              'lower BOX',
              'expected lower box focus after upper closed without opener'
            );
            await page.keyboard.press('Escape');
            await waitGone(page, '[role="dialog"]');
            await page.evaluate(settle);
            assert.deepEqual(await page.evaluate(() => globalThis.closedDialogs), ['lower']);
            assert.deepEqual(pageErrors, []);
          } finally {
            await context.close();
          }
        });
      }

      // C11
      for (const kind of ['modal', 'gate']) {
        test(`C11 ${kind} fading out ignores control removal`, async () => {
          const { context, page, pageErrors } = await mountScenario(
            browser,
            harnessScript,
            styles,
            reactBundle,
            {
              lower: kind,
              upper: null,
              nested: false,
              menu: false,
              tall: false
            }
          );
          try {
            await openLower(page);
            await page.locator('#a-ctl').focus();
            await page.evaluate(() => {
              globalThis.focusHistory = [];
              globalThis.setLowerOpen(false);
              setTimeout(() => globalThis.cause_a('remove'), 80);
            });
            await page.waitForTimeout(170);
            const midTag = await readFocusTag(page);
            assert.notEqual(midTag, 'lower BOX', 'fading dialog reclaimed focus during fade');
            await page.waitForTimeout(450);
            await waitForFocusTag(page, 'opener', 'expected opener focus after fade');
            const history = await page.evaluate(() => globalThis.focusHistory);
            assert.equal(
              history.includes('lower BOX'),
              false,
              `fading box received focus: ${history.join(', ')}`
            );
            assert.deepEqual(pageErrors, []);
          } finally {
            await context.close();
          }
        });
      }

      // C12
      for (const kind of ['modal', 'gate']) {
        for (const focusTarget of ['button', 'item']) {
          test(`C12 ${kind} ActionMenu label click from ${focusTarget}: menu stays open, Escape closes menu then dialog`, async () => {
            const { context, page, pageErrors } = await mountScenario(
              browser,
              harnessScript,
              styles,
              reactBundle,
              {
                lower: kind,
                upper: null,
                nested: false,
                menu: true,
                tall: false
              }
            );
            try {
              await openLower(page);
              await page.locator('#menu').focus();
              await page.keyboard.press('Enter');
              await page.locator('#label').waitFor();
              await page.evaluate(settle);
              if (focusTarget === 'button') {
                await page.locator('#menu').focus();
              } else {
                await focusMenuItem(page);
              }
              await page.locator('#label').click();
              await page.waitForTimeout(200);
              assert.equal(await page.locator('#label').count(), 1, 'menu closed on label click');
              await page.keyboard.press('Escape');
              await waitGone(page, '#label');
              await page.evaluate(settle);
              assert.equal(
                await page.locator('#label').count(),
                0,
                'first Escape did not close menu'
              );
              assert.deepEqual(await page.evaluate(() => globalThis.closedDialogs), []);
              await waitForFocusTag(
                page,
                'menu in lower',
                'expected focus returned to menu button'
              );
              await page.keyboard.press('Escape');
              await waitGone(page, '[role="dialog"]');
              await page.evaluate(settle);
              assert.deepEqual(await page.evaluate(() => globalThis.closedDialogs), ['lower']);
              assert.deepEqual(pageErrors, []);
            } finally {
              await context.close();
            }
          });
        }
      }

      // C13
      for (const kind of ['modal', 'gate']) {
        test(`C13 ${kind} ActionMenu item focused, click beside closes menu and focuses box`, async () => {
          const { context, page, pageErrors } = await mountScenario(
            browser,
            harnessScript,
            styles,
            reactBundle,
            {
              lower: kind,
              upper: null,
              nested: false,
              menu: true,
              tall: false
            }
          );
          try {
            await openLower(page);
            await page.locator('#menu').focus();
            await page.keyboard.press('Enter');
            await page.locator('#label').waitFor();
            await page.evaluate(settle);
            await focusMenuItem(page);
            await page.mouse.click(8, 8);
            await waitGone(page, '#label');
            await page.evaluate(settle);
            assert.equal(await page.locator('#label').count(), 0);
            await waitForFocusTag(
              page,
              'lower BOX',
              'expected dialog box focus after click beside with menu open'
            );
            await page.keyboard.press('Escape');
            await waitGone(page, '[role="dialog"]');
            await page.evaluate(settle);
            assert.deepEqual(await page.evaluate(() => globalThis.closedDialogs), ['lower']);
            assert.deepEqual(pageErrors, []);
          } finally {
            await context.close();
          }
        });
      }

      // C14
      for (const kind of ['modal', 'gate']) {
        test(`C14 ${kind} focused ActionMenu item removed keeps menu open and focuses box`, async () => {
          const { context, page, pageErrors } = await mountScenario(
            browser,
            harnessScript,
            styles,
            reactBundle,
            {
              lower: kind,
              upper: null,
              nested: false,
              menu: true,
              tall: false
            }
          );
          try {
            await openLower(page);
            await page.locator('#menu').focus();
            await page.keyboard.press('Enter');
            await page.locator('#label').waitFor();
            await page.evaluate(settle);
            await focusMenuItem(page);
            await page.evaluate(() => globalThis.item_a(false));
            await waitForFocusTag(
              page,
              'lower BOX',
              'expected dialog box focus after focused menu item removed'
            );
            assert.equal(await page.locator('#label').count(), 1, 'menu closed when item removed');
            await page.keyboard.press('Escape');
            await waitGone(page, '#label');
            await page.evaluate(settle);
            assert.equal(await page.locator('#label').count(), 0);
            assert.deepEqual(await page.evaluate(() => globalThis.closedDialogs), []);
            await waitForFocusTag(page, 'menu in lower', 'expected focus returned to menu button');
            await page.keyboard.press('Escape');
            await waitGone(page, '[role="dialog"]');
            await page.evaluate(settle);
            assert.deepEqual(await page.evaluate(() => globalThis.closedDialogs), ['lower']);
            assert.deepEqual(pageErrors, []);
          } finally {
            await context.close();
          }
        });
      }

      // C15
      for (const kind of ['modal', 'gate']) {
        test(`C15 ${kind} keeps page and dialog scroll positions when focus returns to box`, async () => {
          const { context, page, pageErrors } = await mountScenario(
            browser,
            harnessScript,
            styles,
            reactBundle,
            {
              lower: kind,
              upper: null,
              nested: false,
              menu: false,
              tall: true
            }
          );
          try {
            await openLower(page);
            await page.evaluate(() => globalThis.scrollTo(0, 300));
            await page.locator('#a-ctl').focus();
            await page.waitForTimeout(400);
            await page.evaluate(() => {
              const scroller = [...globalThis.document.querySelectorAll('[role="dialog"] *')].find(
                (el) =>
                  el.scrollHeight > el.clientHeight + 100 &&
                  globalThis.getComputedStyle(el).overflowY !== 'visible'
              );
              if (scroller) scroller.scrollTop = 400;
            });
            await page.waitForTimeout(400);
            const readScroll = () =>
              page.evaluate(() => ({
                pageY: Math.round(globalThis.scrollY),
                innerTops: [...globalThis.document.querySelectorAll('[role="dialog"] *')]
                  .filter((el) => el.scrollTop > 0)
                  .map((el) => Math.round(el.scrollTop))
              }));
            const before = await readScroll();
            assert.equal(before.pageY, 300, 'page scroll precondition failed');
            assert.ok(
              before.innerTops.includes(400),
              `dialog scroll precondition failed: ${JSON.stringify(before.innerTops)}`
            );
            await triggerCause(page, 'a', 'disabled');
            await waitForFocusTag(
              page,
              'lower BOX',
              'expected dialog box focus after disabling scrolled control'
            );
            await page.waitForTimeout(200);
            const after = await readScroll();
            assert.deepEqual(after, before);
            assert.deepEqual(pageErrors, []);
          } finally {
            await context.close();
          }
        });
      }
    });
  }
}
