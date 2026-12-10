import assert from 'node:assert/strict';
import test, { mock } from 'node:test';
import { elementsIn } from './component-tree.mjs';
import { PREFILL_SERVICES, mountPane } from './session-preferences-pane.mjs';

/**
 * Users > a guest session > Prefill access. An admin opens a guest session that holds a time-bound
 * prefill grant for one service. While the pane stays open (no reload, no push), the grant's stored
 * expiry passes. The pane must flip that service's toggle to off at expiry and treat a click to
 * turn it back on as a change to save, instead of showing an expired grant as still enabled.
 */

const STARTED_MS = Date.parse('2026-12-09T12:00:00Z');
const GRANT_MS = 2 * 60 * 60 * 1000;
const PAST_MS = 1000;
const PREFILL_SECTION = 'activeSessions.prefill.title';

/** Returns the ToggleSwitch props for `service` inside the pane's Prefill access section. */
const prefillToggle = (pane, service) => {
  const section = pane.section(pane.view(), PREFILL_SECTION);
  assert.ok(section, 'the pane drew no prefill access section');
  const row = elementsIn(section).find((element) => element.key === service.id);
  assert.ok(row, `the pane drew no prefill row for ${service.id}`);
  const toggle = elementsIn(row).find((element) => element.type?.name === 'ToggleSwitch');
  assert.ok(toggle, `the pane drew no toggle for ${service.id}`);
  return toggle.props;
};

/** Builds a guest session whose `grantedService` expires at `expiresAt`. */
const guestSessionWithGrant = (grantedService, expiresAt) => ({
  id: 'guest-1',
  sessionType: 'guest',
  isCurrentSession: false,
  ...Object.fromEntries(
    PREFILL_SERVICES.flatMap((service) => [
      [service.sessionEnabledField, service.id === grantedService.id],
      [service.sessionExpiresAtField, service.id === grantedService.id ? expiresAt : null]
    ])
  )
});

test('a guest prefill grant toggle in SessionPreferences flips off once its expiry passes', async () => {
  assert.ok(PREFILL_SERVICES.length > 0, 'no prefill service was checked');
  const wrong = [];
  const expiresAt = new Date(STARTED_MS + GRANT_MS).toISOString();

  for (const service of PREFILL_SERVICES) {
    mock.timers.enable({ apis: ['setTimeout', 'Date'], now: STARTED_MS });
    try {
      const pane = await mountPane(guestSessionWithGrant(service, expiresAt), {});
      await pane.settle();
      assert.equal(
        prefillToggle(pane, service).value,
        'on',
        `${service.id}: toggle did not start on while grant was active`
      );

      mock.timers.tick(GRANT_MS + PAST_MS);
      await pane.settle();

      const after = prefillToggle(pane, service);
      if (after.value !== 'off') {
        wrong.push(
          `${service.id}: ${PAST_MS} ms after expiry the toggle still shows ${after.value}`
        );
        continue;
      }

      // Clicking on after expiry must be treated as a new change (enabling Save).
      after.onChange('on');
      await pane.settle();
      if (pane.saveButton(pane.view())?.dirty !== true) {
        wrong.push(`${service.id}: re-enabling after expiry left Save not dirty`);
      }
    } finally {
      mock.timers.reset();
    }
  }

  assert.deepEqual(wrong, [], wrong.join('\n'));
});
