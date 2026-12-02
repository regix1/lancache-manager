import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, mountSessionPreferences, quietConsole } from './component-hooks.mjs';
import { elementsIn, withStubs } from './component-tree.mjs';
import { make } from './transpile-module.mjs';

/**
 * An admin has the Users page open on another live session, whose detail shows the clock that
 * session reads by. A preferences reset finishes (the server sends `UserPreferencesReset` with no
 * session type). The detail must show that session's clock again once its preferences are read,
 * without the admin closing and reopening the pane.
 *
 * The shipped session preferences provider runs on a hook store with its reads held until the test
 * answers them, and the shipped session detail is drawn from it on a second store.
 */

const SESSION_DETAIL = 'src/components/features/user/SessionDetail.tsx';
const OWN = 'session-own';
const OTHER = 'session-other';
const CLOCK_LABEL = 'user.panes.facts.labels.clock';

/** A session's saved preferences with its clock set to UTC. */
const SAVED = {
  selectedTheme: 'dark-default',
  sharpCorners: false,
  disableFocusOutlines: true,
  disableTooltips: false,
  picsAlwaysVisible: false,
  disableStickyNotifications: false,
  showDatasourceLabels: true,
  useLocalTimezone: false,
  useUtcTimezone: true,
  use24HourFormat: false,
  refreshRate: null,
  refreshRateLocked: null,
  allowedTimeFormats: ['utc']
};
/** What the server holds for every session once the reset deleted the rows: the defaults. */
const AFTER_RESET = {};

const answer = (body) => ({
  ok: true,
  status: 200,
  json: async () => body,
  text: async () => JSON.stringify(body)
});

/** The other session, live, as the Users page lists it. */
const otherSession = {
  id: OTHER,
  sessionType: 'guest',
  username: null,
  accountId: null,
  accountDeleted: false,
  ipAddress: '192.168.1.30',
  userAgent: null,
  createdAt: '2026-11-14T08:00:00Z',
  lastSeenAt: '2026-11-14T09:00:00Z',
  expiresAt: '2026-12-14T08:00:00Z',
  isExpired: false,
  isRevoked: false,
  revokedAt: null,
  isCurrentSession: false,
  prefillEnabled: false,
  steamPrefillEnabled: false,
  epicPrefillEnabled: false,
  battlenetPrefillEnabled: false,
  riotPrefillEnabled: false,
  xboxPrefillEnabled: false,
  signedOut: false
};

test('after a preferences reset the Users page detail of another session shows its clock again', async () => {
  await quietConsole(async () => {
    const page = await mountSessionPreferences(OWN);
    const { hooks, draw, unmount } = hookStore();
    const Detail = make(SESSION_DETAIL, 'SessionDetail', {
      ...withStubs(SESSION_DETAIL, {}),
      React: { ...React, ...hooks },
      ...hooks,
      useTranslation: () => ({ t: (key) => key }),
      useAuth: () => ({
        authenticationEnabled: true,
        accountId: 'admin-account',
        sessionType: 'admin',
        refreshAuth: async () => undefined,
        logout: async () => true
      }),
      useErrorHandler: () => ({ notifyError: () => undefined }),
      useSessionPreferences: () => page.shown(),
      useCopyFeedback: () => [false, () => undefined],
      useFormattedDateTime: (value) => value ?? '',
      isAccountHolder: (sessionType) => sessionType === 'admin' || sessionType === 'user',
      formatLocation: () => null,
      deviceTitle: () => 'device',
      sessionName: () => 'guest',
      cleanIpAddress: (ip) => ip,
      formatLastSeen: () => 'now',
      formatTimeLeft: () => 'later'
    });
    const showsClock = () =>
      elementsIn(
        draw(() =>
          Detail({
            session: otherSession,
            account: null,
            otherSessions: [],
            availableThemes: [],
            defaultGuestTheme: 'dark-default',
            defaultGuestRefreshRate: 'STANDARD',
            guestRefreshRateLocked: false,
            guestDefaultsLoaded: true,
            guestDefaultsError: null,
            onRetryGuestDefaults: () => undefined,
            guestThreadDefaults: null,
            accountActions: {},
            getSessionStatus: () => 'active',
            onPickSession: () => undefined,
            onRevoke: () => undefined,
            onDelete: () => undefined
          })
        )
      ).some((element) => element.type === 'dt' && element.props.children === CLOCK_LABEL);
    // Answers every read the provider sent, as the server holds the rows now, and draws both.
    const answerReads = async (body) => {
      for (let pass = 0; pass < 4; pass += 1) {
        for (const read of page.reads.splice(0)) read.resolve(answer(body));
        await page.settle();
        showsClock();
      }
    };
    try {
      page.drawOnce();
      showsClock();
      await answerReads(SAVED);
      assert.ok(showsClock(), 'the detail shows the other session clock before the reset');

      page.socket.deliver('UserPreferencesReset', {
        message: 'User preferences have been reset to defaults',
        timestamp: '2026-11-24T10:00:00Z'
      });
      await page.settle();
      showsClock();
      await answerReads(AFTER_RESET);

      assert.ok(
        showsClock(),
        'after the preferences reset the detail of the other session left out its clock, and nothing reads that session again until the pane is reopened'
      );
    } finally {
      unmount();
      page.unmount();
    }
  });
});
