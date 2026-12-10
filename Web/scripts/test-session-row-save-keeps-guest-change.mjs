import assert from 'node:assert/strict';
import test from 'node:test';
import { PREFILL_SERVICES, mountPane } from './session-preferences-pane.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * Users > a guest session > Preferences for this session. The admin turns Sharp corners on and
 * presses Save while the guest, in its own browser, turns tooltips off. The guest's change is stored
 * and announced at some point around the admin's save: before the save is sent, while it is on the
 * wire, or after it landed. Whichever it is, once both have landed the session's stored row holds
 * both changes: the admin's save writes Sharp corners and leaves the tooltips setting the guest just
 * stored alone.
 *
 * The shipped pane runs on a hook store over a server that holds one row; the admin's write stays
 * open until the test lets it land.
 */

const SHARP_CORNERS = 'user.guest.preferences.sharpCorners.label';

const GUEST_SESSION = {
  id: 'guest-1',
  sessionType: 'guest',
  isCurrentSession: false,
  ...Object.fromEntries(PREFILL_SERVICES.map((service) => [service.sessionEnabledField, false]))
};

test("an admin's Save on a session's row keeps the change the guest stored meanwhile", async () => {
  for (const order of ordersOf(['admin saves', 'guest stores its change', 'admin save lands'])) {
    const pane = await mountPane(GUEST_SESSION, { sharpCorners: false, disableTooltips: false });
    await pane.settle();
    pane.rowSwitch(pane.view(), SHARP_CORNERS).onChange('on');
    await pane.settle();

    const steps = {
      'admin saves': () => pane.saveButton(pane.view()).onSave(),
      'guest stores its change': () => pane.pushFromAnotherWindow({ disableTooltips: true }),
      // Lands only a write already sent; one sent later lands after the last step.
      'admin save lands': () => pane.releaseWrites()
    };
    for (const step of order) {
      await steps[step]();
      await pane.settle();
    }
    await pane.releaseWrites();

    assert.deepEqual(
      {
        sharpCorners: pane.server.stored.sharpCorners,
        disableTooltips: pane.server.stored.disableTooltips
      },
      { sharpCorners: true, disableTooltips: true },
      `the admin's save wrote the older tooltips value over the guest's change (${order.join(' then ')})`
    );
  }
});
