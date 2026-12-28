import assert from 'node:assert/strict';
import test from 'node:test';
import {
  DESK_IP,
  FOLLOW_WAIT_MS,
  guestServer,
  openDownloads,
  shows,
  switchPush
} from './downloads-page.mjs';
import { withBrowser } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) in Chromium as a guest, with every API answer
// faked, on the Downloads page's retro view, whose one row names its client. uitest-desk is the
// nickname of that client's address. The guest-defaults switch `showClientNicknames` decides
// whether a guest sees it; the tests turn the switch the ways an admin can while the page is open.
// Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.

const DESK = 'uitest-desk';
const RENAMED = 'uitest-desk-renamed';

test(
  'with the switch off a guest sees host names, and the open page follows the switch both ways',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const state = guestServer(false);
    await withBrowser(async (browser) => {
      const { context, page, hub } = await openDownloads(browser, state);
      try {
        await hub.handshakesReach(1);
        assert.ok(await shows(page, DESK_IP, 'visible'), 'the row names its client by address');
        assert.ok(await shows(page, DESK, 'hidden'), 'with the switch off no nickname shows');
        assert.equal(state.groupReads, 0, 'with the switch off the guest reads no nicknames');

        state.nicknames = true;
        hub.send('DefaultGuestPreferencesChanged', switchPush(true));
        assert.ok(await shows(page, DESK, 'visible'), 'turning the switch on shows the nickname');

        state.nicknames = false;
        hub.send('DefaultGuestPreferencesChanged', switchPush(false));
        assert.ok(await shows(page, DESK, 'hidden'), 'turning the switch off hides the nickname');
      } finally {
        await context.close();
      }
    });
  }
);

test(
  'with the switch on a nickname an admin renames shows on the open guest page',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const state = guestServer(true);
    await withBrowser(async (browser) => {
      const { context, page, hub } = await openDownloads(browser, state);
      try {
        await hub.handshakesReach(1);
        assert.ok(await shows(page, DESK, 'visible'), 'with the switch on the nickname shows');
        state.groups = [{ ...state.groups[0], nickname: RENAMED }];
        hub.send('ClientGroupUpdated', state.groups[0]);
        assert.ok(await shows(page, RENAMED, 'visible'), 'the renamed nickname shows');
      } finally {
        await context.close();
      }
    });
  }
);

test(
  'a guest whose connection dropped while the switch was turned off sees host names once it reconnects',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const state = guestServer(true);
    await withBrowser(async (browser) => {
      const { context, page, hub } = await openDownloads(browser, state);
      try {
        await hub.handshakesReach(1);
        assert.ok(await shows(page, DESK, 'visible'), 'with the switch on the nickname shows');
        hub.drop();
        // Turned off while the socket is down, so its push never reaches this page.
        state.nicknames = false;
        await hub.handshakesReach(2);
        assert.ok(await shows(page, DESK, 'hidden'), 'after the reconnect no nickname shows');
        assert.ok(await shows(page, DESK_IP, 'visible'), 'the row names its client by address');
      } finally {
        await context.close();
      }
    });
  }
);

test(
  "turning the switch off while the guest's nickname read is out leaves host names",
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const state = guestServer(false);
    await withBrowser(async (browser) => {
      const { context, page, hub } = await openDownloads(browser, state);
      try {
        await hub.handshakesReach(1);
        state.holdGroups = true;
        state.nicknames = true;
        hub.send('DefaultGuestPreferencesChanged', switchPush(true));
        const deadline = Date.now() + FOLLOW_WAIT_MS;
        while (state.held.length === 0 && Date.now() < deadline) {
          await new Promise((resolve) => setTimeout(resolve, 50));
        }
        assert.equal(state.held.length, 1, 'turning the switch on sent a nickname read');
        // The read answers with the nicknames the server held when it arrived.
        state.nicknames = false;
        // Turning the switch off aborts the held read, so wait for either its failure or a response.
        const settledRead = Promise.race([
          page.waitForResponse(
            (response) => new URL(response.url()).pathname === '/api/client-groups'
          ),
          page.waitForEvent(
            'requestfailed',
            (request) => new URL(request.url()).pathname === '/api/client-groups'
          )
        ]);
        hub.send('DefaultGuestPreferencesChanged', switchPush(false));
        await new Promise((resolve) => setTimeout(resolve, 300));
        state.releaseGroups();
        await settledRead;
        await new Promise((resolve) => setTimeout(resolve, 1500));
        assert.ok(await shows(page, DESK, 'hidden'), 'the late answer shows no nickname');
        assert.ok(await shows(page, DESK_IP, 'visible'), 'the row names its client by address');
      } finally {
        await context.close();
      }
    });
  }
);
