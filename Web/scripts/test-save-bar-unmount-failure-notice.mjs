import assert from 'node:assert/strict';
import test from 'node:test';
import { DESK, DESK_ADDRESS, DESK_ID, group, mountClients, rule } from './clients-page.mjs';
import { hookStore, quietConsole, turn } from './component-hooks.mjs';
import { elementsIn } from './component-tree.mjs';
import { guestPane, guestProps } from './guest-pane.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { mountSessionPreferencesPane, storedRow } from './session-preferences-pane.mjs';
import { sourceFiles } from './source-contracts.mjs';

// Every pane that renders SaveBar must report a failed save through the app-level notice when the
// pane unmounts before the request settles, and keep showing the error inline when still mounted.

const EXPECTED_SAVE_BAR_FILES = [
  'src/components/features/management/sections/ClientPane.tsx',
  'src/components/features/management/sections/HostnameLookupPane.tsx',
  'src/components/features/management/sections/PrefillTrafficPane.tsx',
  'src/components/features/user/GuestConfiguration.tsx',
  'src/components/features/user/SessionPreferences.tsx'
];

const foundSaveBarFiles = sourceFiles()
  .filter(
    ({ file, text }) =>
      file.endsWith('.tsx') &&
      !file.replaceAll('\\', '/').endsWith('/components/common/SaveBar.tsx') &&
      /<SaveBar\b/.test(text)
  )
  .map(({ file }) => {
    const normalized = file.replaceAll('\\', '/');
    const marker = '/Web/';
    const index = normalized.indexOf(marker);
    return index === -1 ? normalized : normalized.slice(index + marker.length);
  })
  .sort();

const settleTicks = async () => {
  for (let step = 0; step < 8; step += 1) await turn();
};

const runGuestConfigurationCase = async (unmountBeforeAnswer) => {
  const notices = [];
  const heldWrites = [];
  globalThis.fetch = (url, options) => {
    const method = options?.method ?? 'GET';
    if (method !== 'GET') {
      const write = deferred();
      heldWrites.push(write);
      return write.promise;
    }
    if (String(url).includes('default-guest-preferences')) {
      return Promise.resolve({
        ok: true,
        status: 200,
        json: async () => ({
          useLocalTimezone: false,
          useUtcTimezone: false,
          use24HourFormat: true,
          sharpCorners: false,
          disableTooltips: false,
          showDatasourceLabels: true,
          showClientNicknames: true,
          allowedTimeFormats: ['server', 'local', 'utc']
        })
      });
    }
    return Promise.resolve({
      ok: true,
      status: 200,
      json: async () => ({
        enabledByDefault: false,
        durationHours: 2,
        maxThreadCount: null
      })
    });
  };
  const store = hookStore();
  try {
    const Pane = guestPane(store.hooks, (key) => key, {
      useErrorHandler: () => ({
        notifyError: (message, error) => notices.push({ message, error })
      })
    });
    const props = guestProps({ durationHours: 6, source: 'ui', envVarValue: 6 });
    const draw = () => elementsIn(store.draw(() => Pane(props)));
    draw();
    await settleTicks();

    const tree = draw();
    const sharpRow = tree.find(
      (element) =>
        element.type?.name === 'PaneSettingRow' &&
        element.props.label === 'user.guest.preferences.sharpCorners.label'
    );
    assert.ok(sharpRow, 'GuestConfiguration: sharpCorners row missing');
    const toggle = elementsIn(sharpRow).find((element) => element.type?.name === 'ToggleSwitch');
    assert.ok(toggle, 'GuestConfiguration: sharpCorners toggle missing');
    toggle.props.onChange('on');
    await settleTicks();

    const saveBar = draw().find(
      (element) => element.type?.name === 'SaveBar' && element.props.label === 'common.save'
    );
    assert.ok(saveBar, 'GuestConfiguration: SaveBar missing');
    saveBar.props.onSave();
    await settleTicks();
    assert.equal(heldWrites.length, 1, 'GuestConfiguration: expected one held PATCH request');

    if (unmountBeforeAnswer) {
      store.unmount();
    }
    heldWrites[0].resolve({ ok: false, status: 500, json: async () => ({}) });
    await settleTicks();
    const inlineFailure = unmountBeforeAnswer
      ? null
      : draw().find(
          (element) => element.type?.name === 'SaveBar' && element.props.label === 'common.save'
        )?.props.failure;
    return { notices: notices.length, hasInlineFailure: Boolean(inlineFailure) };
  } finally {
    for (const write of heldWrites)
      write.resolve({ ok: true, status: 200, json: async () => ({}) });
    store.unmount();
    delete globalThis.fetch;
  }
};

const runSessionPreferencesCase = async () => {
  const notices = [];
  const write = deferred();
  const session = { id: 'sess-unmount-1', isCurrentSession: false, sessionType: 'admin' };
  const api = {
    getFetchOptions: () => ({}),
    getSessionPreferences: async () => storedRow({ sharpCorners: false }),
    updateSessionPreference: () => write.promise,
    setSessionRefreshRate: async () => undefined
  };
  const pane = await mountSessionPreferencesPane({
    session,
    viewer: 'admin',
    api,
    cached: storedRow({ sharpCorners: false }),
    notifyError: (message, error) => notices.push({ message, error })
  });
  try {
    pane.view();
    await pane.settle();

    const tree = pane.view();
    const sharpRow = elementsIn(tree).find(
      (element) =>
        element.type === pane.PaneSettingRow &&
        element.props.label === 'user.guest.preferences.sharpCorners.label'
    );
    assert.ok(sharpRow, 'SessionPreferences: sharpCorners row missing');
    const toggle = elementsIn(sharpRow).find((element) => element.type === pane.ToggleSwitch);
    assert.ok(toggle, 'SessionPreferences: sharpCorners toggle missing');
    toggle.props.onChange('on');
    await pane.settle();

    const saveBar = elementsIn(pane.view()).find(
      (element) => element.type === pane.SaveBar && element.props.label === 'common.save'
    );
    assert.ok(saveBar, 'SessionPreferences: SaveBar missing');
    saveBar.props.onSave();
    await pane.settle();

    pane.unmount();
    write.reject(new Error('save refused'));
    await settleTicks();
    return notices.length;
  } finally {
    write.resolve(undefined);
    pane.unmount();
    delete globalThis.fetch;
  }
};

const runHostnameLookupCase = async (resolveFalse) => {
  const page = mountClients({
    rules: [rule(DESK_ADDRESS, 'hide')],
    groups: [group(DESK_ID, DESK, [DESK_ADDRESS])]
  });
  const pending = deferred();
  page.hostnames.setSettings = () => pending.promise;

  await page.settle();
  await page.choose('management.sections.clients.list.hostnameLookup');
  const resolverInput = page
    .of(page.stubFor('TextInput'), page.pane().id)
    .find(
      (entry) => entry.props['aria-label'] === 'management.sections.clients.hostnames.resolverLabel'
    );
  assert.ok(resolverInput, 'HostnameLookupPane: resolver input missing');
  resolverInput.props.onChange({ target: { value: '192.168.1.1' } });
  await page.settle();

  page.saveBar().onSave();
  await page.settle();
  await page.choose(DESK);

  if (resolveFalse) {
    pending.resolve(false);
  } else {
    pending.reject(new Error('hostname save failed'));
  }
  await settleTicks();
  return page.notifyErrors.length + page.errors.length;
};

const runRulePaneCase = async (firstPick, secondPick) => {
  const page = mountClients({
    rules: [rule(DESK_ADDRESS, 'hide')],
    groups: [group(DESK_ID, DESK, [DESK_ADDRESS])]
  });
  await page.settle();
  await page.choose(firstPick);
  await page.pickPaneMode('exclude');
  page.server.holdPuts = true;

  page.saveBar().onSave();
  await page.settle();
  assert.equal(page.server.heldPutRejects.length, 1, `${firstPick}: expected one held rule save`);

  await page.choose(secondPick);
  page.server.heldPutRejects.shift()('rule save refused');
  await settleTicks();
  return page.notifyErrors.length + page.errors.length;
};

test('a nickname refused after its pane was left is named in a notice', async () => {
  const page = mountClients({ groups: [group(DESK_ID, DESK, [DESK_ADDRESS])] });
  await page.settle();
  await page.typeNickname('Desk PC');
  const answer = deferred();
  page.groupWrites.updateClientGroup = () => answer.promise;
  await page.settle();
  await page.save();
  await page.choose('management.sections.clients.list.prefillTraffic');
  answer.resolve({ status: 'stale', currentGroup: group(DESK_ID, 'Study', [DESK_ADDRESS], 's2') });
  await settleTicks();
  assert.deepEqual(page.notifyErrors, [
    {
      message: 'management.sections.clients.pane.unsavedPart.nickname',
      error: 'modals.clientGroup.errors.changedElsewhere'
    }
  ]);
});

test('every SaveBar pane reports a failed save via an app-level notice after unmounting', async () => {
  assert.ok(foundSaveBarFiles.length > 0, 'expected at least one <SaveBar caller in Web/src');
  assert.deepEqual(
    foundSaveBarFiles,
    EXPECTED_SAVE_BAR_FILES,
    'SaveBar caller list changed; cover every SaveBar pane in this test'
  );

  const missingNotices = [];
  await quietConsole(async () => {
    const guestUnmounted = await runGuestConfigurationCase(true);
    if (guestUnmounted.notices === 0) {
      missingNotices.push('GuestConfiguration.tsx');
    }
    const guestMounted = await runGuestConfigurationCase(false);
    assert.equal(
      guestMounted.notices,
      0,
      'GuestConfiguration: a mounted pane must not duplicate its inline failure as a notice'
    );
    assert.equal(
      guestMounted.hasInlineFailure,
      true,
      'GuestConfiguration: a mounted pane must keep showing its inline failure'
    );

    if ((await runSessionPreferencesCase()) === 0) {
      missingNotices.push('SessionPreferences.tsx');
    }
    if ((await runHostnameLookupCase(false)) === 0) {
      missingNotices.push('HostnameLookupPane.tsx (rejected)');
    }
    if ((await runHostnameLookupCase(true)) === 0) {
      missingNotices.push('HostnameLookupPane.tsx (returned false)');
    }
    if ((await runRulePaneCase(DESK, 'management.sections.clients.list.prefillTraffic')) === 0) {
      missingNotices.push('ClientPane.tsx');
    }
    if ((await runRulePaneCase('management.sections.clients.list.prefillTraffic', DESK)) === 0) {
      missingNotices.push('PrefillTrafficPane.tsx');
    }
  });

  assert.deepEqual(
    missingNotices,
    [],
    `unmounted SaveBar panes dropped their save failure without notifying: ${missingNotices.join(', ')}`
  );
});
