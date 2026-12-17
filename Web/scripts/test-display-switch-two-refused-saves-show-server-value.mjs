import assert from 'node:assert/strict';
import test from 'node:test';
import { mount, turns } from './component-hooks.mjs';
import { ofType } from './component-tree.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { DISPLAY, SERVER_ROW, SWITCHES, pendingStore } from './display-preferences-card.mjs';
import { customTheme, themePage, withBrowserGlobals } from './theme-page.mjs';
import { moduleUrl } from './transpile-module.mjs';

/**
 * Management > Display Preferences. A person flips one switch, then flips it straight back before
 * the first save answers. The server refuses both saves, so it keeps the value it held before the
 * first click. The switch must show that value again, and the app's theme service, which the page
 * draws from (sharp corners, tooltips, sticky and kept notifications), must hold it too. Saves of
 * one key go out one after another (`preferences.service.ts` chains them), so the first refusal
 * always lands first. Every switch on the card is checked.
 */

test('a switch flipped twice with both saves refused shows the value the server kept', async () => {
  assert.ok(SWITCHES.length > 0, 'no switch was checked');
  const wrong = [];
  await withBrowserGlobals(async () => {
    try {
      for (const member of SWITCHES) {
        const saves = [];
        globalThis.__displayPreferenceSave = (key, value) => {
          const save = deferred();
          saves.push({ key, value, save });
          return save.promise;
        };
        const page = await themePage({
          './preferences.service': moduleUrl(
            `export default {
              setPreference: (...args) => globalThis.__displayPreferenceSave(...args),
              loadPreferences: async () => ({}),
              readPreferences: async () => (${JSON.stringify(SERVER_ROW)})
            };`
          )
        });
        globalThis.window = new EventTarget();
        globalThis.document = { documentElement: { setAttribute: () => undefined } };
        page.themeService.initializePreferences(SERVER_ROW);
        page.themeService.currentTheme = customTheme('dark-default');

        const view = mount(DISPLAY, 'DisplayPreferences', {
          useTranslation: () => ({ t: (key) => key }),
          useSessionPreferences: () => ({
            currentPreferences: SERVER_ROW,
            setOptimisticPreference: () => undefined,
            error: null,
            resyncPreferences: () => undefined
          }),
          useErrorHandler: () => ({ notifyError: () => undefined }),
          themeService: page.themeService,
          preferencesService: {
            setPreference: (...args) => globalThis.__displayPreferenceSave(...args)
          },
          APP_EVENTS: { PREFERENCE_CHANGED: 'preference-changed' },
          setPendingPreference: pendingStore.setPendingPreference,
          dropPendingPreference: pendingStore.dropPendingPreference,
          getPendingValue: pendingStore.getPendingValue
        });
        const row = () => {
          const found = ofType(view.draw({}), 'SettingRow').filter(
            (element) => element.props.label === member.label
          );
          assert.equal(
            found.length,
            1,
            `${member.key}: the card drew ${found.length} such switches`
          );
          return found[0].props;
        };
        row();
        await turns(2);
        const before = row().checked;

        const clicks = [row().onChange(!before)];
        await turns(2);
        clicks.push(row().onChange(before));
        await turns(2);
        for (let index = 0; index < 2; index += 1) {
          assert.ok(saves[index], `${member.key}: save ${index + 1} was never sent`);
          saves[index].save.resolve('failed');
          await turns(4);
        }
        await Promise.all(clicks);
        await turns(2);

        const shown = row().checked;
        if (shown !== before)
          wrong.push(
            `${member.key}: the server kept the switch ${before ? 'on' : 'off'} but it shows ${shown ? 'on' : 'off'}`
          );
        if (member.held && member.held(page.themeService) !== SERVER_ROW[member.key])
          wrong.push(
            `${member.key}: the server holds ${SERVER_ROW[member.key]} but the page draws from ${member.held(page.themeService)}`
          );
        view.unmount();
      }
    } finally {
      delete globalThis.__displayPreferenceSave;
    }
  });
  assert.deepEqual(wrong, [], wrong.join('\n'));
});
