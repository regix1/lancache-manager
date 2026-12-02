import assert from 'node:assert/strict';
import test from 'node:test';
import {
  logOutAndWatch,
  mountAuthWindow,
  signedInAnswer,
  signOutNotice,
  unmountAuthWindow
} from './auth-provider-window.mjs';

/**
 * A sign-out the server refused (400 from the antiforgery check) leaves the cookie and the session
 * live. The status check the sign-out runs next can fail with a server error, or with a proxy's
 * 520-524, which says nothing about the session either. The window must stay signed in, tell no other
 * window it signed out, and show the refusal.
 */

const STATUS_FAILURES = [500, 520, 521, 522, 523, 524];

test('a refused Log Out followed by a status check that fails with a server or proxy error keeps the window signed in and shows the refusal', async () => {
  assert.ok(STATUS_FAILURES.length > 0, 'at least one status failure must be checked');
  const broken = [];
  for (const status of STATUS_FAILURES) {
    try {
      const tab = await mountAuthWindow(signedInAnswer('live-session', true), 400);
      assert.equal(tab.auth().authMode, 'authenticated', 'the window does not start signed in');

      const shown = await logOutAndWatch(tab, status, { reread: false });

      if (shown.includes('unauthenticated')) {
        broken.push(
          `status check answered ${status}: the window signed out (${shown.join(', ')}) while its cookie and session are still live`
        );
      }
      if (tab.posted.includes(null)) {
        broken.push(`status check answered ${status}: the window told other windows it signed out`);
      }
      if (JSON.stringify(tab.toasts) !== JSON.stringify([signOutNotice('logoutUnconfirmed')])) {
        broken.push(
          `status check answered ${status}: the refusal was not shown (toasts ${JSON.stringify(tab.toasts)})`
        );
      }
    } finally {
      unmountAuthWindow();
    }
  }
  assert.deepEqual(broken, [], broken.join('\n'));
});

// Settings' Log Out and the session pane's sign-out read the status again right after the sign-out
// (`handleLogout` in `AuthenticationManager.tsx` and in `SessionDetail.tsx`); that read fails the same way.
test('a refused Log Out, then the page reading the status again against a server error, keeps the window signed in', async () => {
  const broken = [];
  for (const status of STATUS_FAILURES) {
    try {
      const tab = await mountAuthWindow(signedInAnswer('live-session', true), 400);
      assert.equal(tab.auth().authMode, 'authenticated', 'the window does not start signed in');

      const shown = await logOutAndWatch(tab, status);

      if (shown.includes('unauthenticated')) {
        broken.push(
          `status reads answered ${status}: the window signed out (${shown.join(', ')}) after a refused Log Out and the page's status read`
        );
      }
    } finally {
      unmountAuthWindow();
    }
  }
  assert.deepEqual(broken, [], broken.join('\n'));
});
