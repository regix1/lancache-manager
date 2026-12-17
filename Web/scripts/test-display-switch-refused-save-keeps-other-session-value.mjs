import assert from 'node:assert/strict';
import test from 'node:test';
import { mount, turns } from './component-hooks.mjs';
import { ofType } from './component-tree.mjs';
import { deferred } from './login-hook-drivers.mjs';
import {
  DISPLAY,
  DISPLAY_EVENTS,
  SERVER_ROW,
  SWITCHES,
  pendingStore
} from './display-preferences-card.mjs';
import { customTheme, themePage, withBrowserGlobals } from './theme-page.mjs';
import { moduleUrl, ordersOf } from './transpile-module.mjs';

/**
 * Management > Display Preferences. A person flips a switch, and while that save is out another
 * session of the same account saves the same switch to the same new value, so the server holds it
 * and broadcasts the change. Then this window's save is refused. The switch must show what the
 * server holds, and the app's theme service, which the page draws from (sharp corners, tooltips,
 * sticky and kept notifications), must hold it too, whatever order the broadcast and the refusal
 * arrive in. Every switch on the card is checked.
 */

const ORDERS = ordersOf(['other session saves the same value', 'this save is refused']);

test('a refused switch save shows the value another session saved while it was out', async () => {
  assert.ok(SWITCHES.length > 0, 'no switch was checked');
  const wrong = [];
  await withBrowserGlobals(async () => {
    try {
      for (const member of SWITCHES) {
        for (const order of ORDERS) {
          const server = { ...SERVER_ROW };
          const saves = [];
          globalThis.__displayPreferenceSave = (key, value) => {
            const save = deferred();
            saves.push({ key, value, save });
            return save.promise;
          };
          globalThis.__displayPreferenceRow = () => ({ ...server });
          const page = await themePage({
            '@utils/constants': DISPLAY_EVENTS,
            './preferences.service': moduleUrl(
              `export default {
                setPreference: (...args) => globalThis.__displayPreferenceSave(...args),
                loadPreferences: async () => globalThis.__displayPreferenceRow(),
                readPreferences: async () => globalThis.__displayPreferenceRow()
              };`
            )
          });
          globalThis.window = new EventTarget();
          globalThis.document = { documentElement: { setAttribute: () => undefined } };
          page.themeService.initializePreferences(SERVER_ROW);
          page.themeService.currentTheme = customTheme('dark-default');
          page.themeService.setupPreferenceListeners();

          // The account's preferences as the context last read them; a reread takes the server row.
          let current = SERVER_ROW;
          const view = mount(DISPLAY, 'DisplayPreferences', {
            useTranslation: () => ({ t: (key) => key }),
            useSessionPreferences: () => ({
              currentPreferences: current,
              setOptimisticPreference: () => undefined,
              error: null,
              resyncPreferences: async () => {
                current = { ...server };
              }
            }),
            useErrorHandler: () => ({ notifyError: () => undefined }),
            themeService: page.themeService,
            preferencesService: {
              setPreference: (...args) => globalThis.__displayPreferenceSave(...args),
              loadPreferences: async () => ({ ...server })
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
          const picked = !before;
          // Some switches show the stored value turned over (Tooltips is on while
          // `disableTooltips` is false).
          const turnedOver = before !== SERVER_ROW[member.key];
          const stored = turnedOver ? !picked : picked;

          const click = row().onChange(picked);
          await turns(2);
          assert.ok(saves[0], `${member.key}: the click sent no save`);

          for (const step of order) {
            if (step === 'other session saves the same value') {
              server[member.key] = stored;
              globalThis.window.dispatchEvent(
                new CustomEvent('preference-changed', {
                  detail: { key: member.key, value: stored }
                })
              );
            } else saves[0].save.resolve('failed');
            await turns(4);
            row();
          }
          await click;
          await turns(4);
          row();
          await turns(2);

          const shown = row().checked;
          const where = `${member.key}, ${order.join(', then ')}`;
          if (shown !== picked)
            wrong.push(
              `${where}: the server holds ${member.key} ${server[member.key]}, so the switch should show ${picked ? 'on' : 'off'}, but it shows ${shown ? 'on' : 'off'}`
            );
          if (member.held && member.held(page.themeService) !== server[member.key])
            wrong.push(
              `${where}: the server holds ${server[member.key]} but the page draws from ${member.held(page.themeService)}`
            );
          view.unmount();
        }
      }
    } finally {
      delete globalThis.__displayPreferenceSave;
      delete globalThis.__displayPreferenceRow;
    }
  });
  assert.deepEqual(wrong, [], wrong.join('\n'));
});
