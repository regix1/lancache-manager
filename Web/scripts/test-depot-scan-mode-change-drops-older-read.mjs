import assert from 'node:assert/strict';
import test from 'node:test';
import { turns } from './component-hooks.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { mountProgress, running } from './pics-step.mjs';
import { reply } from './sign-out-auth-service.mjs';
import { bindLifted, liftConstArrow, liftHookCallback, ordersOf } from './transpile-module.mjs';

/**
 * Choosing a new depot scan mode on the Schedules page shows it at once, before the save answers. A
 * progress read that was already out when the person chose it was asked before the change, so its
 * answer must not put the old mode back on screen while the save is still out, in whichever order
 * that answer and the choice arrive.
 */

const SCHEDULES = 'src/components/features/management/schedules/SchedulesSection.tsx';

const changeSource = liftHookCallback(
  SCHEDULES,
  'useCallback',
  'ApiService.setDepotScheduledScanMode(mode)'
);
// The shipped mapping from a scan mode to the value the route takes.
const modeOnWire = bindLifted(liftConstArrow(SCHEDULES, 'toDepotScheduledScanModePayload'), {});
const getDepotScanModeRequirement = bindLifted(
  liftConstArrow(SCHEDULES, 'getDepotScanModeRequirement'),
  {}
);

test('a progress read out before a depot scan mode change never draws the old mode while the save is out', async () => {
  for (const order of ordersOf(['choose', 'olderAnswer'])) {
    // Incremental is saved; the page restored it and its first read is out.
    const page = mountProgress({ ...running, crawlIncrementalMode: true });
    const save = deferred();
    try {
      page.shown();
      assert.equal(
        page.reads.length,
        1,
        'the page sent no first read, so this check reads nothing'
      );
      const progress = page.shown();
      const changeMode = bindLifted(changeSource, {
        getDepotScanModeRequirement,
        depotScanModeAvailability: {
          isKnown: true,
          isSetupCompleted: true,
          hasDepotMappings: true,
          isSteamWebApiAvailable: true
        },
        addNotification: () => undefined,
        t: (key) => key,
        crawlIncrementalModeRef: { current: true },
        updateProgress: progress.updateProgress,
        refreshProgress: progress.refreshProgress,
        dropProgressReads: progress.dropProgressReads,
        toDepotScheduledScanModePayload: modeOnWire,
        ApiService: { setDepotScheduledScanMode: () => save.promise },
        notifyError: () => undefined,
        isUnansweredError: () => false
      });

      let changing = null;
      for (const step of order) {
        if (step === 'choose') {
          changing = changeMode('full');
        } else {
          page.reads[0].resolve(reply(200, { ...running, crawlIncrementalMode: true }));
        }
        await turns(4);
        page.shown();
      }

      assert.equal(
        page.shown().progress.crawlIncrementalMode,
        false,
        `order ${order.join('->')}: the read asked before the change drew the old scan mode back while the save is out`
      );

      save.resolve(undefined);
      await turns(4);
      page.reads.at(-1).resolve(reply(200, { ...running, crawlIncrementalMode: false }));
      await changing;
      await turns(4);
      assert.equal(
        page.shown().progress.crawlIncrementalMode,
        false,
        `order ${order.join('->')}: the read after the save did not show the saved scan mode`
      );
    } finally {
      page.unmount();
    }
  }
});
