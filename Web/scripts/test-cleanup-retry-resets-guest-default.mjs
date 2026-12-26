import assert from 'node:assert/strict';
import test from 'node:test';
import { quietConsole, turns } from './component-hooks.mjs';
import { elementsIn, failuresIn } from './component-tree.mjs';
import { bareAnswer, reply } from './sign-out-auth-service.mjs';
import {
  cleanupModalIn,
  customTheme,
  mountManager,
  themePage,
  withBrowserGlobals
} from './theme-page.mjs';

/**
 * When "Delete all custom themes" removes a theme file and then fails to write the state file for
 * the guest default, the list reload drops the deleted theme while the guest default still names
 * it. A second confirmation press must still send DELETE for that theme so the server repairs the
 * guest default before answering 404.
 */
test('retrying delete all custom themes after a state write failure still resets the guest default', async () => {
  await withBrowserGlobals(async () => {
    const ocean = customTheme('ocean');
    const files = new Map([['ocean', ocean]]);
    let defaultGuestTheme = 'ocean';
    let stateWriteFails = true;
    const deletes = [];

    const page = await themePage();
    page.themeService.currentTheme = page.themeService
      .getBuiltInThemes()
      .find((theme) => theme.meta.id === 'dark-default');

    const manager = mountManager({
      page,
      themes: () => [...files.values()],
      selectedTheme: 'dark-default'
    });

    globalThis.fetch = async (url, options = {}) => {
      const parsed = new URL(String(url), 'http://localhost');
      if (parsed.pathname.startsWith('/api/themes/') && (options.method ?? 'GET') === 'DELETE') {
        const id = parsed.pathname.slice('/api/themes/'.length);
        deletes.push(id);
        const existed = files.delete(id);
        if (stateWriteFails) {
          stateWriteFails = false;
          return bareAnswer(503);
        }
        if (defaultGuestTheme === id) {
          defaultGuestTheme = 'dark-default';
        }
        return existed
          ? reply(200, { success: true, filesDeleted: [`${id}.toml`], errors: [] })
          : bareAnswer(404);
      }
      return bareAnswer(404);
    };

    try {
      manager.drawn();
      await turns(4);

      const menu = elementsIn(manager.drawn()).find((el) => el.type?.name === 'SectionActionsMenu');
      elementsIn(menu.props.children(() => undefined))
        .find((el) => el.type?.name === 'ActionMenuDangerItem')
        .props.onClick();

      const firstModal = cleanupModalIn(manager.drawn());
      assert.equal(firstModal.props.opened, true, 'cleanup confirmation modal must open');

      await quietConsole(async () => {
        await firstModal.props.onConfirm();
        await turns(4);
      });

      assert.deepEqual(deletes, ['ocean'], 'first press must attempt deleting ocean');
      assert.equal(
        defaultGuestTheme,
        'ocean',
        'guest default stayed ocean because the state write failed'
      );
      const secondModal = cleanupModalIn(manager.drawn());
      assert.deepEqual(
        failuresIn(secondModal),
        [['management.themes.notifications.cleanupFailed', 'common.errors.serverUnreachable']],
        'first press must report cleanup failure'
      );
      assert.deepEqual(manager.notified, [], 'a popup repeats what the open dialog says');
      assert.equal(secondModal.props.opened, true, 'modal must stay open for retry');
      assert.equal(secondModal.props.loading, false, 'modal must unlock after failure');

      await quietConsole(async () => {
        await secondModal.props.onConfirm();
        await turns(4);
      });

      assert.deepEqual(
        deletes,
        ['ocean', 'ocean'],
        `second press did not retry deleting 'ocean' to repair the guest default; sent ${JSON.stringify(deletes)}`
      );
      assert.equal(
        defaultGuestTheme,
        'dark-default',
        `default guest theme stayed '${defaultGuestTheme}' instead of 'dark-default' after retry`
      );
      assert.equal(
        cleanupModalIn(manager.drawn()).props.opened,
        false,
        'modal must close after successful retry'
      );
      assert.equal(manager.getReloads(), 1, 'page must reload after successful retry');
    } finally {
      manager.unmount();
    }
  });
});
