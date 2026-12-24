import assert from 'node:assert/strict';
import test from 'node:test';
import { browserBundle } from './browser-bundle.mjs';
import {
  eventRow,
  openCreateTheme,
  openCustomDialog,
  openMinutesBox,
  openScheduleEditor,
  openThemes,
  themeAnswers
} from './live-refetch-harness.mjs';
import {
  activeLabel,
  answers,
  closeMenu,
  isFocused,
  openClients,
  openTab,
  pickRow,
  waitForDialogClosed,
  waitGone,
  withLivingRoom
} from './tab-page.mjs';
import { reactScript, server, settle, translator, withBrowser } from './transpile-module.mjs';

// Checks Escape layering and focus return across anchored panels using real `page.keyboard.press`
// and clicks: dialogs opened over a page panel, panels inside a dialog, controls that close their
// panel directly or open a dialog, and a nested dropdown inside a re-rendering row menu.
// Runs only with PLAYWRIGHT_PATH set, after `npm run build`.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const t = translator('en');

const makeSixDayEvents = () => {
  const today = new Date();
  const start = Date.UTC(today.getUTCFullYear(), today.getUTCMonth(), today.getUTCDate(), 12, 0, 0);
  const startTimeUtc = new Date(start).toISOString();
  const endTimeUtc = new Date(start + 2 * 3600000).toISOString();
  return Array.from({ length: 6 }, (_, idx) => ({
    ...eventRow(idx + 1, `Day Event ${idx + 1}`, startTimeUtc, endTimeUtc),
    description: 'Calendar overflow test event',
    colorIndex: (idx % 8) + 1
  }));
};

const bundleNestedMenuHarness = async () => {
  const entry = `
    import React, { useState } from 'react';
    import { createRoot } from 'react-dom/client';
    import { flushSync } from 'react-dom';
    import { RowActionsMenu } from '@components/ui/RowActionsMenu';
    import { ActionMenuItem } from '@components/ui/ActionMenu';
    import { EnhancedDropdown } from '@components/ui/EnhancedDropdown';
    import { HelpPopover } from '@components/ui/HelpPopover';
    import { Modal } from '@components/ui/Modal';
    const options = [{ value: 'a', label: 'Alpha' }, { value: 'b', label: 'Beta' }];
    function NestedMenuDemo() {
      const [menuOpen, setMenuOpen] = useState(false);
      const [tick, setTick] = useState(0);
      window.redrawMenu = () => flushSync(() => setTick((n) => n + 1));
      return (
        <div data-tick={tick}>
          <RowActionsMenu open={menuOpen} onOpenChange={setMenuOpen}>
            {() => (
              <>
                <ActionMenuItem onClick={() => setMenuOpen(false)}>First</ActionMenuItem>
                <span id="nested-drop">
                  <EnhancedDropdown options={options} value="a" onChange={() => undefined} variant="button" />
                </span>
              </>
            )}
          </RowActionsMenu>
        </div>
      );
    }
    function PagePanelUnderDialogDemo({ kind }) {
      const [dialogOpen, setDialogOpen] = useState(false);
      return (
        <div>
          <span id="panel-host">
            {kind === 'help' ? (
              <HelpPopover>Help text</HelpPopover>
            ) : (
              <EnhancedDropdown options={options} value="a" onChange={() => undefined} variant="button" />
            )}
          </span>
          <button id="open-dialog" type="button" onClick={() => setDialogOpen(true)}>Open dialog</button>
          <Modal opened={dialogOpen} title="Dialog" onClose={() => setDialogOpen(false)}>
            <button id="dialog-save" type="button">Save</button>
          </Modal>
        </div>
      );
    }
    window.mountNestedMenu = () => {
      const host = document.getElementById('root');
      flushSync(() => createRoot(host).render(<NestedMenuDemo />));
    };
    window.mountPanelUnderDialog = (kind) => {
      const host = document.getElementById('root');
      flushSync(() => createRoot(host).render(<PagePanelUnderDialogDemo kind={kind} />));
    };
  `;
  return browserBundle(entry);
};

const openCreateThemeDialog = async (browser) => {
  const opened = await openThemes(browser, server(themeAnswers('dark-default')), t);
  return { ...opened, dialog: await openCreateTheme(opened.page, t) };
};

test(
  'Escape closes a dialog over a page panel first, then the panel, restoring focus at each step',
  runsIfPlaywright,
  async (tContext) => {
    const bundleCode = await bundleNestedMenuHarness();
    await withBrowser(async (browser) => {
      for (const [kind, panelSel, triggerSel] of [
        ['help', '.help-popover', '#panel-host button'],
        ['dropdown', '.ed-dropdown', '#panel-host .ed-trigger']
      ]) {
        await tContext.test(`dialog over ${kind}`, async () => {
          const context = await browser.newContext({ viewport: { width: 1280, height: 800 } });
          const page = await context.newPage();
          try {
            await page.setContent('<!doctype html><html><body><div id="root"></div></body></html>');
            await page.addScriptTag({ content: reactScript() });
            await page.addScriptTag({ content: bundleCode });
            await page.evaluate((k) => globalThis.mountPanelUnderDialog(k), kind);
            await page.evaluate(settle);

            const trigger = page.locator(triggerSel).first();
            const opener = page.locator('#open-dialog');
            await trigger.focus();
            await page.keyboard.press('Enter');
            await page.locator(panelSel).waitFor({ state: 'visible' });
            await page.evaluate(settle);

            for (let step = 0; step < 5; step += 1) {
              if (await isFocused(opener)) break;
              await page.keyboard.press('Tab');
            }
            assert.equal(await isFocused(opener), true, `${kind}: Tab did not reach dialog opener`);
            await page.keyboard.press('Enter');
            await page.locator('[role="dialog"]').waitFor({ state: 'visible' });
            await page.evaluate(settle);

            await closeMenu(page);
            await waitGone(page, '[role="dialog"]');
            assert.equal(
              await page.locator('[role="dialog"]').count(),
              0,
              `${kind}: first Escape did not close dialog`
            );
            assert.equal(
              await page.locator(panelSel).count(),
              1,
              `${kind}: first Escape also closed page panel`
            );
            assert.equal(
              await isFocused(opener),
              true,
              `${kind}: focus did not return to opener, got ${await activeLabel(page)}`
            );

            await closeMenu(page);
            await waitGone(page, panelSel);
            assert.equal(
              await page.locator(panelSel).count(),
              0,
              `${kind}: second Escape did not close page panel`
            );
            assert.equal(
              await isFocused(trigger),
              true,
              `${kind}: focus did not return to panel button, got ${await activeLabel(page)}`
            );
          } finally {
            await context.close();
          }
        });
      }

      await tContext.test('dialog over calendar settings on Events page', async () => {
        const { context, page } = await openTab(browser, {
          width: 1440,
          language: 'en',
          route: server(
            themeAnswers('dark-default', { '/api/events': [], '/api/events/active': [] })
          ),
          tab: 'events',
          shown: `button[aria-label="${t('events.calendar.settings.title')}"]`
        });
        try {
          const settingsBtn = page.locator(
            `button[aria-label="${t('events.calendar.settings.title')}"]`
          );
          await settingsBtn.focus();
          await page.keyboard.press('Enter');
          await page.locator('.calendar-settings-popover').waitFor({ state: 'visible' });
          await page.evaluate(settle);

          let reachedDay = false;
          for (let step = 0; step < 25; step += 1) {
            await page.keyboard.press('Tab');
            const isDay = await page.evaluate(
              () => globalThis.document.activeElement?.getAttribute('role') === 'button'
            );
            if (isDay) {
              reachedDay = true;
              break;
            }
          }
          assert.equal(
            reachedDay,
            true,
            'calendar settings: Tab did not reach a calendar day button'
          );
          const dayHandle = await page.evaluateHandle(() => globalThis.document.activeElement);
          await page.keyboard.press('Enter');
          await page.locator('[role="dialog"]').waitFor({ state: 'visible' });
          await page.evaluate(settle);

          await closeMenu(page);
          await waitGone(page, '[role="dialog"]');
          assert.equal(
            await page.locator('[role="dialog"]:visible').count(),
            0,
            'calendar settings: first Escape did not close dialog'
          );
          assert.equal(
            await page.locator('.calendar-settings-popover').count(),
            1,
            'calendar settings: first Escape closed popover'
          );
          assert.equal(
            await page.evaluate((el) => el === globalThis.document.activeElement, dayHandle),
            true,
            `calendar settings: focus did not return to day button, got ${await activeLabel(page)}`
          );

          await closeMenu(page);
          await waitGone(page, '.calendar-settings-popover');
          assert.equal(
            await page.locator('.calendar-settings-popover').count(),
            0,
            'calendar settings: second Escape did not close popover'
          );
          assert.equal(
            await isFocused(settingsBtn),
            true,
            `calendar settings: focus did not return to settings button, got ${await activeLabel(page)}`
          );
        } finally {
          await context.close();
        }
      });
    });
  }
);

test(
  'Escape on a three-dot menu item and inside the color picker field closes only the panel and returns focus',
  runsIfPlaywright,
  async (tContext) => {
    await withBrowser(async (browser) => {
      await tContext.test('three-dot menu item Escape', async () => {
        const { context, page } = await openTab(browser, {
          width: 1440,
          language: 'en',
          route: server(
            themeAnswers('dark-default', {
              '/api/events': makeSixDayEvents().slice(0, 1),
              '/api/events/active': []
            })
          ),
          tab: 'events',
          shown: `button[aria-label="${t('events.calendar.settings.title')}"]`
        });
        try {
          await page.getByRole('radio', { name: t('events.view.list'), exact: true }).click();
          await page.evaluate(settle);
          const trigger = page.locator(`button[aria-label="${t('common.moreActions')}"]`).first();
          await trigger.click();
          await page.locator('.am-dropdown').waitFor({ state: 'visible' });
          await page.locator('.am-dropdown button').first().focus();
          await closeMenu(page);
          await waitGone(page, '.am-dropdown');
          assert.equal(await page.locator('.am-dropdown').count(), 0);
          assert.equal(
            await isFocused(trigger),
            true,
            `menu Escape focus got ${await activeLabel(page)}`
          );
        } finally {
          await context.close();
        }
      });

      await tContext.test('color picker field Escape in theme dialog', async () => {
        const { context, page, dialog } = await openCreateThemeDialog(browser);
        try {
          const swatch = dialog.locator('.theme-color-swatch').first();
          await swatch.click();
          const popup = page.locator('.theme-color-popup');
          await popup.waitFor({ state: 'visible' });
          await popup.locator('input').first().focus();
          await page.evaluate(settle);

          await closeMenu(page);
          await waitGone(page, '.theme-color-popup');
          assert.equal(await popup.count(), 0, 'color picker: first Escape did not close picker');
          assert.equal(await dialog.isVisible(), true, 'color picker: first Escape closed dialog');
          assert.equal(
            await isFocused(swatch),
            true,
            `color picker: focus did not return to swatch, got ${await activeLabel(page)}`
          );

          await closeMenu(page);
          await page.waitForTimeout(300);
          assert.equal(
            await dialog.isVisible(),
            true,
            'color picker: second Escape closed dialog instead of tooltip'
          );

          await closeMenu(page);
          await waitGone(page, '[role="dialog"]');
          assert.equal(
            await dialog.isVisible(),
            false,
            'color picker: third Escape did not close dialog'
          );
        } finally {
          await context.close();
        }
      });
    });
  }
);

test(
  'panel selections and close buttons return focus to the opening button, including after a dialog closes',
  runsIfPlaywright,
  async (tContext) => {
    await withBrowser(async (browser) => {
      await tContext.test('minutes box Enter in Edit schedule dialog', async () => {
        const { context, page, trigger } = await openScheduleEditor(browser, {
          width: 1440,
          height: 900,
          t
        });
        try {
          await openMinutesBox(page, trigger, t);
          await page.keyboard.type('25');
          await page.keyboard.press('Enter');
          await waitGone(page, '.schedule-interval-popover');
          assert.equal(await page.locator('.schedule-interval-popover').count(), 0);
          assert.equal(
            await isFocused(trigger),
            true,
            `minutes Enter focus got ${await activeLabel(page)}`
          );
          await closeMenu(page);
          await page
            .getByText(
              t(
                'management.schedules.services.scheduledPrefill.config.discardChanges.confirmTitle'
              ),
              { exact: true }
            )
            .waitFor({ state: 'visible', timeout: 1000 });
          assert.equal(
            await page.locator('[role="dialog"]').count(),
            2,
            'Escape did not reach Edit schedule dialog'
          );
        } finally {
          await context.close();
        }
      });

      await tContext.test('minutes box Apply click in Edit schedule dialog', async () => {
        const { context, page, trigger } = await openScheduleEditor(browser, {
          width: 1440,
          height: 900,
          t
        });
        try {
          await openMinutesBox(page, trigger, t);
          await page.locator('.schedule-interval-popover button').click();
          await waitGone(page, '.schedule-interval-popover');
          assert.equal(await page.locator('.schedule-interval-popover').count(), 0);
          assert.equal(
            await isFocused(trigger),
            true,
            `minutes Apply focus got ${await activeLabel(page)}`
          );
          await closeMenu(page);
          await page
            .getByText(
              t(
                'management.schedules.services.scheduledPrefill.config.discardChanges.confirmTitle'
              ),
              { exact: true }
            )
            .waitFor({ state: 'visible', timeout: 1000 });
          assert.equal(
            await page.locator('[role="dialog"]').count(),
            2,
            'Escape did not reach Edit schedule dialog'
          );
        } finally {
          await context.close();
        }
      });

      await tContext.test('plain dropdown option click in Edit schedule dialog', async () => {
        const { context, page, trigger } = await openScheduleEditor(browser, {
          width: 1440,
          height: 900,
          t
        });
        try {
          await trigger.click();
          await page.evaluate(settle);
          await page.locator('.ed-dropdown [role="option"]').first().click();
          await waitGone(page, '.ed-dropdown');
          assert.equal(await page.locator('.ed-dropdown').count(), 0);
          assert.equal(
            await isFocused(trigger),
            true,
            `dropdown option focus got ${await activeLabel(page)}`
          );
          await closeMenu(page);
          await page
            .getByText(
              t(
                'management.schedules.services.scheduledPrefill.config.discardChanges.confirmTitle'
              ),
              { exact: true }
            )
            .waitFor({ state: 'visible', timeout: 1000 });
          assert.equal(
            await page.locator('[role="dialog"]').count(),
            2,
            'Escape did not reach Edit schedule dialog'
          );
        } finally {
          await context.close();
        }
      });

      await tContext.test(
        'searchable time zone dropdown Enter in Custom schedule dialog',
        async () => {
          const { context, page, trigger } = await openScheduleEditor(browser, {
            width: 1440,
            height: 900,
            t
          });
          try {
            const customDialog = await openCustomDialog(
              page,
              trigger,
              t('management.schedules.customSchedule.optionLabel')
            );
            const tzLabel = t('management.schedules.customSchedule.timezone.label');
            const tzTrigger = customDialog.locator(`button[aria-label="${tzLabel}"]`);
            await tzTrigger.click();
            await page
              .locator('.ed-dropdown input[role="searchbox"]')
              .waitFor({ state: 'visible' });
            await page.keyboard.type('UTC');
            await page.keyboard.press('ArrowDown');
            await page.keyboard.press('Enter');
            await waitGone(page, '.ed-dropdown');
            assert.equal(
              await page.locator('.ed-dropdown').count(),
              0,
              'timezone dropdown stayed open after Enter'
            );
            assert.equal(
              await isFocused(tzTrigger),
              true,
              `timezone Enter focus got ${await activeLabel(page)}`
            );
            await closeMenu(page);
            await waitForDialogClosed(page, 1).catch(() => undefined);
            assert.equal(
              await page.locator('[role="dialog"]').count(),
              1,
              'Escape did not close Custom schedule dialog'
            );
          } finally {
            await context.close();
          }
        }
      );

      await tContext.test('color picker X click in theme dialog', async () => {
        const { context, page, dialog } = await openCreateThemeDialog(browser);
        try {
          const swatch = dialog.locator('.theme-color-swatch').first();
          await swatch.click();
          const popup = page.locator('.theme-color-popup');
          await popup.waitFor({ state: 'visible' });
          await page.evaluate(settle);
          await popup.locator(`button[aria-label="${t('common.close')}"]`).click();
          await waitGone(page, '.theme-color-popup');
          assert.equal(await popup.count(), 0);
          assert.equal(
            await isFocused(swatch),
            true,
            `color picker X focus got ${await activeLabel(page)}`
          );
          await closeMenu(page);
          await page.waitForTimeout(300);
          await closeMenu(page);
          await waitGone(page, '[role="dialog"]');
          assert.equal(
            await dialog.isVisible(),
            false,
            'Escape did not close theme dialog after X'
          );
        } finally {
          await context.close();
        }
      });

      await tContext.test('calendar day list X click', async () => {
        const { context, page } = await openTab(browser, {
          width: 1440,
          language: 'en',
          route: server(
            themeAnswers('dark-default', {
              '/api/events': makeSixDayEvents(),
              '/api/events/active': []
            })
          ),
          tab: 'events',
          shown: 'button.calendar-day-count'
        });
        try {
          const dayBtn = page.locator('button.calendar-day-count').first();
          await dayBtn.click();
          const popover = page.locator('.calendar-day-popover');
          await popover.waitFor({ state: 'visible' });
          await page.evaluate(settle);
          await popover.locator(`button[aria-label="${t('common.close')}"]`).click();
          await waitGone(page, '.calendar-day-popover');
          assert.equal(await popover.count(), 0);
          assert.equal(
            await isFocused(dayBtn),
            true,
            `day list X focus got ${await activeLabel(page)}`
          );
        } finally {
          await context.close();
        }
      });

      await tContext.test('calendar day list event click then dialog Escape', async () => {
        const { context, page } = await openTab(browser, {
          width: 1440,
          language: 'en',
          route: server(
            themeAnswers('dark-default', {
              '/api/events': makeSixDayEvents(),
              '/api/events/active': []
            })
          ),
          tab: 'events',
          shown: 'button.calendar-day-count'
        });
        try {
          const dayBtn = page.locator('button.calendar-day-count').first();
          await dayBtn.click();
          const popover = page.locator('.calendar-day-popover');
          await popover.waitFor({ state: 'visible' });
          await page.evaluate(settle);
          await popover.locator('.calendar-day-popover-event').first().click();
          await page.locator('[role="dialog"]').waitFor({ state: 'visible' });
          await closeMenu(page);
          await waitGone(page, '[role="dialog"]');
          assert.equal(await page.locator('[role="dialog"]:visible').count(), 0);
          assert.equal(
            await isFocused(dayBtn),
            true,
            `day list event dialog close focus got ${await activeLabel(page)}`
          );
        } finally {
          await context.close();
        }
      });

      await tContext.test('time filter 24h choice', async () => {
        const { context, page } = await openTab(browser, {
          width: 1440,
          language: 'en',
          route: server(answers()),
          tab: 'dashboard',
          shown: 'button[aria-label="Time Range"]'
        });
        try {
          const rangeBtn = page.locator('button[aria-label="Time Range"]:visible').first();
          await rangeBtn.click();
          await page.evaluate(settle);
          await page
            .getByText(t('common.timeFilter.options.24h.label'), { exact: true })
            .first()
            .click();
          await waitGone(page, '.ed-dropdown');
          assert.equal(
            await isFocused(rangeBtn),
            true,
            `time filter 24h focus got ${await activeLabel(page)}`
          );
        } finally {
          await context.close();
        }
      });

      await tContext.test('time filter Custom choice then dialog Escape', async () => {
        const { context, page } = await openTab(browser, {
          width: 1440,
          language: 'en',
          route: server(answers()),
          tab: 'dashboard',
          shown: 'button[aria-label="Time Range"]'
        });
        try {
          const rangeBtn = page.locator('button[aria-label="Time Range"]:visible').first();
          await rangeBtn.click();
          await page.evaluate(settle);
          await page
            .getByText(t('common.timeFilter.options.custom.label'), { exact: true })
            .first()
            .click();
          await page.locator('[role="dialog"]').waitFor({ state: 'visible' });
          await closeMenu(page);
          await waitGone(page, '[role="dialog"]');
          assert.equal(await page.locator('[role="dialog"]:visible').count(), 0);
          assert.equal(
            await isFocused(rangeBtn),
            true,
            `time filter Custom dialog close focus got ${await activeLabel(page)}`
          );
        } finally {
          await context.close();
        }
      });

      await tContext.test(
        'three-dot menu item opening no dialog (Recent Downloads gear)',
        async () => {
          const { context, page } = await openTab(browser, {
            width: 1440,
            language: 'en',
            route: server(answers()),
            tab: 'dashboard',
            shown: `button[aria-label="${t('dashboard.downloadsPanel.settings')}"]`
          });
          try {
            const gear = page
              .locator(`button[aria-label="${t('dashboard.downloadsPanel.settings')}"]`)
              .first();
            await gear.click();
            await page.evaluate(settle);
            await page.locator('.am-dropdown button').first().click();
            await waitGone(page, '.am-dropdown');
            assert.equal(await page.locator('.am-dropdown').count(), 0);
            assert.equal(
              await isFocused(gear),
              true,
              `gear menu item focus got ${await activeLabel(page)}`
            );
          } finally {
            await context.close();
          }
        }
      );

      await tContext.test(
        'three-dot menu ActionMenuItem opening a dialog (Events list Edit)',
        async () => {
          const { context, page } = await openTab(browser, {
            width: 1440,
            language: 'en',
            route: server(
              themeAnswers('dark-default', {
                '/api/events': makeSixDayEvents().slice(0, 1),
                '/api/events/active': []
              })
            ),
            tab: 'events',
            shown: `button[aria-label="${t('events.calendar.settings.title')}"]`
          });
          try {
            await page.getByRole('radio', { name: t('events.view.list'), exact: true }).click();
            await page.evaluate(settle);
            const trigger = page.locator(`button[aria-label="${t('common.moreActions')}"]`).first();
            await trigger.click();
            await page.evaluate(settle);
            await page.getByText(t('events.list.tooltips.edit'), { exact: true }).click();
            await page.locator('[role="dialog"]').waitFor({ state: 'visible' });
            await closeMenu(page);
            await waitGone(page, '[role="dialog"]');
            assert.equal(await page.locator('[role="dialog"]:visible').count(), 0);
            assert.equal(
              await isFocused(trigger),
              true,
              `Events Edit dialog close focus got ${await activeLabel(page)}`
            );
          } finally {
            await context.close();
          }
        }
      );

      await tContext.test(
        'three-dot menu ActionMenuDangerItem opening a confirm dialog (Clients Delete nickname)',
        async () => {
          const { context, page } = await openClients(browser, {
            width: 1440,
            language: 'en',
            stored: { 'management-active-section': 'clients' },
            route: server(withLivingRoom())
          });
          try {
            await pickRow(page, t, 'Living Room PC');
            const trigger = page
              .locator(`.split-view-detail button[aria-label="${t('common.moreActions')}"]`)
              .first();
            await trigger.click();
            await page.evaluate(settle);
            await page
              .getByText(t('management.sections.clients.deleteNickname'), { exact: true })
              .click();
            await page.locator('[role="dialog"]').waitFor({ state: 'visible' });
            await closeMenu(page);
            await waitGone(page, '[role="dialog"]');
            assert.equal(await page.locator('[role="dialog"]:visible').count(), 0);
            assert.equal(
              await isFocused(trigger),
              true,
              `Delete nickname dialog close focus got ${await activeLabel(page)}`
            );
          } finally {
            await context.close();
          }
        }
      );
    });
  }
);

test(
  'Escape closes only the nested dropdown even after the row menu re-renders with a new onClose',
  runsIfPlaywright,
  async () => {
    const bundleCode = await bundleNestedMenuHarness();
    await withBrowser(async (browser) => {
      const context = await browser.newContext({ viewport: { width: 1280, height: 800 } });
      const page = await context.newPage();
      try {
        await page.setContent('<!doctype html><html><body><div id="root"></div></body></html>');
        await page.addScriptTag({ content: reactScript() });
        await page.addScriptTag({ content: bundleCode });
        await page.evaluate(() => globalThis.mountNestedMenu());
        await page.evaluate(settle);

        const menuBtn = page.locator('[data-action-menu-trigger="true"] button').first();
        await menuBtn.click();
        await page.locator('.am-dropdown').waitFor({ state: 'visible' });
        const dropBtn = page.locator('#nested-drop .ed-trigger');
        await dropBtn.click();
        await page.locator('.ed-dropdown').waitFor({ state: 'visible' });
        await page.evaluate(() => globalThis.redrawMenu());
        await page.evaluate(settle);

        await closeMenu(page);
        await waitGone(page, '.ed-dropdown');
        assert.equal(
          await page.locator('.ed-dropdown').count(),
          0,
          'first Escape did not close dropdown'
        );
        assert.equal(
          await page.locator('.am-dropdown').count(),
          1,
          'first Escape also closed menu after re-render'
        );
        assert.equal(
          await isFocused(dropBtn),
          true,
          `first Escape focus got ${await activeLabel(page)}`
        );

        await closeMenu(page);
        await waitGone(page, '.am-dropdown');
        assert.equal(
          await page.locator('.am-dropdown').count(),
          0,
          'second Escape did not close menu'
        );
        assert.equal(
          await isFocused(menuBtn),
          true,
          `second Escape focus got ${await activeLabel(page)}`
        );
      } finally {
        await context.close();
      }
    });
  }
);
