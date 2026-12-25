import assert from 'node:assert/strict';
import test from 'node:test';
import {
  answers,
  detail,
  isFocused,
  listRow,
  openUsers,
  pickFilter,
  pickRow,
  putBackButton,
  refuseSave
} from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const OPENED = '2026-12-01T10:00:00.123456Z';
const NEWER = '2026-12-02T10:00:00.654321Z';

/**
 * The faked server with one member account it stores. `before` runs at each save with the save's number,
 * the stored account and its secret, which no answer holds; `lose` holds the numbers of the saves that are
 * stored and never answered; `taken` is a name another account holds.
 */
const accountServer = ({ lose = [], before = () => undefined, taken = null, theme }) => {
  const stub = answers();
  stub['/api/user-preferences'] = { ...stub['/api/user-preferences'], selectedTheme: theme };
  const [own] = stub['/api/accounts'];
  const member = {
    ...own,
    id: 'account-member',
    username: 'member',
    role: 'user',
    isMainAdmin: false,
    createdAtUtc: OPENED,
    updatedAtUtc: undefined
  };
  const secret = { password: 'old' };
  // Like the server's, it changes with the name and the password only.
  const answer = () => ({ ...member, fingerprint: `${member.username}:${secret.password}` });
  const sent = [];
  const base = server(stub);
  const route = async (handled) => {
    const request = handled.request();
    const path = new URL(request.url()).pathname;
    if (request.method() === 'GET' && path === '/api/accounts') {
      return handled.fulfill({ json: [own, answer()] });
    }
    if (request.method() !== 'PUT' || path !== '/api/accounts/account-member') return base(handled);
    const body = request.postDataJSON();
    sent.push(body);
    before(sent.length, member, secret);
    const { expectedUpdatedAtUtc, expectedFingerprint } = body;
    const sameAsStored =
      member.username === body.username &&
      (body.password === null || secret.password === body.password);
    const otherTime =
      expectedUpdatedAtUtc !== undefined &&
      expectedUpdatedAtUtc !== (member.updatedAtUtc ?? member.createdAtUtc);
    const otherFingerprint =
      expectedFingerprint !== undefined && expectedFingerprint !== answer().fingerprint;
    if ((otherTime || otherFingerprint) && !sameAsStored) {
      return refuseSave(handled, answer());
    }
    if (body.username === taken) {
      return handled.fulfill({
        status: 409,
        json: { stageKey: 'errors.accounts.usernameTaken', error: 'That username is already taken' }
      });
    }
    member.username = body.username;
    if (body.password !== null) secret.password = body.password;
    member.updatedAtUtc = `2026-12-05T10:00:0${sent.length}.111111Z`;
    return lose.includes(sent.length) ? handled.abort() : handled.fulfill({ json: answer() });
  };
  return { route, sent, member };
};

/** Another admin renames the account. */
const rename = (member) => {
  member.username = 'renamed-elsewhere';
  member.updatedAtUtc = NEWER;
};

const withDialog = ({ width = 1440, theme = 'dark-default', language = 'en', ...options }, steps) =>
  withBrowser(async (browser) => {
    const t = translator(language);
    const store = accountServer({ ...options, theme });
    const { context, page, hub } = await openUsers(browser, {
      width,
      language,
      route: store.route,
      stored: { selectedTheme: theme }
    });
    try {
      const open = async (name) => {
        await pickRow(page, t, name);
        await detail(page)
          .getByRole('button', { name: t('common.moreActions') })
          .click();
        await page.evaluate(settle);
        await page.getByText(t('user.panes.menu.editAccount'), { exact: true }).click();
        await page.getByRole('dialog').waitFor();
        await page.evaluate(settle);
      };
      await pickFilter(page, t, 'activeSessions.accountFilter');
      await listRow(page, 'member').waitFor();
      const dialog = page.getByRole('dialog');
      await open('member');
      await steps({
        page,
        hub,
        store,
        open,
        dialog,
        name: dialog.locator('input[type="text"]'),
        password: dialog.locator('input[type="password"]'),
        save: dialog.getByRole('button', { name: t('common.save'), exact: true }),
        box: dialog.locator('.alert'),
        failure: dialog.getByRole('alert'),
        closed: () => dialog.waitFor({ state: 'detached', timeout: 4000 })
      });
    } finally {
      await context.close();
    }
  });

const seen = (locator) => locator.waitFor({ timeout: 4000 });
const renamedAtFirstSave = {
  before: (save, member) => {
    if (save === 1) rename(member);
  }
};

const viewports = [
  { width: 1440, theme: 'dark-default', language: 'en' },
  { width: 390, theme: 'light-default', language: 'en' }
];
for (const view of viewports) {
  test(
    `a refused save shows the newer name and gives the typed values back (${Object.values(view).join(', ')})`,
    runsIfPlaywright,
    () =>
      withDialog({ ...renamedAtFirstSave, ...view }, async (d) => {
        await d.password.fill('New-Pass-1');
        await d.save.click();
        await seen(d.box);
        await d.page.evaluate(settle);
        assert.equal(await d.name.inputValue(), 'renamed-elsewhere');
        assert.equal(await d.password.inputValue(), '');
        await putBackButton(d.dialog).click();
        assert.equal(await d.name.inputValue(), 'member');
        assert.equal(await d.password.inputValue(), 'New-Pass-1');
        assert.equal(await d.box.count(), 0);
        assert.ok(await isFocused(d.name), 'the focus is not on the name');
        await d.save.click();
        await d.closed();
        assert.deepEqual(
          d.store.sent.map((body) => body.expectedUpdatedAtUtc),
          [OPENED, NEWER]
        );
        assert.equal(d.store.member.username, 'member');
        await d.open('member');
        assert.equal(await d.box.count(), 0, 'the box of the last opening is still there');
      })
  );
}

for (const changed of ['name', 'password']) {
  test(
    `a save is refused when only the ${changed} changed and the time did not, and saving again works`,
    runsIfPlaywright,
    () =>
      withDialog(
        {
          before: (save, member, secret) => {
            if (save !== 1) return;
            if (changed === 'name') member.username = 'renamed-elsewhere';
            else secret.password = 'set-elsewhere';
          }
        },
        async (d) => {
          const newer = changed === 'name' ? 'renamed-elsewhere:old' : 'member:set-elsewhere';
          await d.password.fill('New-Pass-1');
          await d.save.click();
          await seen(d.box);
          await d.page.evaluate(settle);
          assert.equal(
            await d.name.inputValue(),
            changed === 'name' ? 'renamed-elsewhere' : 'member'
          );
          assert.equal(await d.password.inputValue(), '');
          await putBackButton(d.dialog).click();
          await d.save.click();
          await d.closed();
          assert.deepEqual(
            d.store.sent.map((body) => [body.expectedUpdatedAtUtc, body.expectedFingerprint]),
            [
              [OPENED, 'member:old'],
              [OPENED, newer]
            ]
          );
          assert.equal(d.store.member.username, 'member');
        }
      )
  );
}

test(
  'a list read again while the dialog is open keeps the time it opened with',
  runsIfPlaywright,
  () =>
    withDialog({}, async (d) => {
      rename(d.store.member);
      const read = d.page.waitForResponse(
        (response) =>
          response.url().endsWith('/api/accounts') && response.request().method() === 'GET'
      );
      d.hub.send('AccountsChanged');
      await read;
      await d.page.evaluate(settle);
      await d.password.fill('New-Pass-1');
      await d.save.click();
      await seen(d.box);
      assert.deepEqual(
        d.store.sent.map((body) => [body.username, body.expectedUpdatedAtUtc]),
        [['member', OPENED]]
      );
    })
);

test('a lost rename and then another name shows no box', runsIfPlaywright, () =>
  withDialog({ lose: [1] }, async (d) => {
    await d.name.fill('first');
    await d.save.click();
    await seen(d.failure);
    await d.name.fill('second');
    await d.save.click();
    await d.closed();
    assert.equal(d.store.sent.length, 3);
    assert.equal(d.store.member.username, 'second');
  })
);

test('a lost password and then another password shows the box', runsIfPlaywright, () =>
  withDialog({ lose: [1] }, async (d) => {
    await d.password.fill('New-Pass-1');
    await d.save.click();
    await seen(d.failure);
    await d.password.fill('New-Pass-2');
    await d.save.click();
    await seen(d.box);
    assert.equal(await d.failure.count(), 1, 'the older failure text stands beside the box');
  })
);

test('a lost password and the same password again closes', runsIfPlaywright, () =>
  withDialog({ lose: [1] }, async (d) => {
    await d.password.fill('New-Pass-1');
    await d.save.click();
    await seen(d.failure);
    await d.save.click();
    await d.closed();
    assert.equal(d.store.sent.length, 2);
    assert.equal(d.store.sent[1].expectedUpdatedAtUtc, OPENED);
  })
);

test('a taken name keeps the typed name and shows the reason without a box', runsIfPlaywright, () =>
  withDialog({ taken: 'admin' }, async (d) => {
    await d.name.fill('admin');
    await d.save.click();
    await seen(d.failure);
    assert.equal(await d.box.count(), 0);
    assert.equal(await d.name.inputValue(), 'admin');
  })
);
