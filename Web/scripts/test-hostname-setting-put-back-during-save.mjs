import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, saveFailure, turns } from './component-hooks.mjs';
import { elementsIn, inert, withStubs } from './component-tree.mjs';
import { failedWith } from './failure-attempt.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { compileToUrl, make } from './transpile-module.mjs';

/**
 * Management > Clients > Host name lookup. The admin changes a setting, presses Save, and touches
 * the same setting again while the save runs. The control ends where the admin left it, whether the
 * server stores or refuses the save, and Save is lit only over a change that is not stored. A
 * setting nobody touched still follows a change made elsewhere.
 *
 * The shipped pane runs on a hook store over a server that holds the settings; every write stays
 * open until the test stores or refuses it.
 */

const PANE = 'src/components/features/management/sections/HostnameLookupPane.tsx';
const { withoutSent } = await import(
  await compileToUrl('../src/components/features/user/draftEdits.ts')
);

const openPane = async () => {
  const store = hookStore();
  const Row = inert('PaneSettingRow');
  const Switch = inert('ToggleSwitch');
  const Input = inert('TextInput');
  const Bar = inert('SaveBar');
  const server = {
    enabled: false,
    settings: { guestAccess: false, routerLookup: true, dockerLookup: true, resolver: null }
  };
  const writes = [];
  /** Holds one write; `store` puts it on the server, `refuse` fails it. */
  const hold = (put) => {
    const request = deferred();
    writes.push({
      store: () => {
        put();
        request.resolve(true);
      },
      refuse: () => request.reject(new Error('server said no'))
    });
    return request.promise;
  };
  const Pane = make(PANE, 'HostnameLookupPane', {
    ...withStubs(PANE, {}),
    React: { ...React, ...store.hooks },
    ...store.hooks,
    useTranslation: () => ({ t: (key) => key }),
    useClientHostnames: () => ({
      ...server,
      loading: false,
      loaded: true,
      error: null,
      reason: 'none',
      refreshHostnames: () => undefined,
      setEnabled: (enabled) =>
        hold(() => {
          server.enabled = enabled;
        }),
      setSettings: (settings) =>
        hold(() => {
          server.settings = settings;
        })
    }),
    useSaveFailure: saveFailure(store.hooks),
    getClientHostnameReasonKey: () => null,
    getChangeErrorMessage: (error) => error.message,
    isUnansweredError: () => false,
    failedWith,
    withoutSent,
    noAutofill: {},
    PaneSettingRow: Row,
    ToggleSwitch: Switch,
    TextInput: Input,
    SaveBar: Bar
  });
  const draw = () =>
    elementsIn(
      store.draw(() =>
        Pane({ mockMode: false, unnamedCount: 0, namedCount: 0, onSuccess: () => undefined })
      )
    );
  const settle = async () => {
    for (let step = 0; step < 6; step += 1) {
      await turns(1);
      draw();
    }
  };
  await settle();
  return {
    server,
    writes,
    settle,
    toggle: (label) =>
      elementsIn(
        draw().find(
          (element) =>
            element.type === Row &&
            element.props.label === `management.sections.clients.hostnames.${label}Label`
        )
      ).find((element) => element.type === Switch).props,
    resolver: () => draw().find((element) => element.type === Input).props,
    save: () => draw().find((element) => element.type === Bar).props
  };
};

/** The three kinds of setting: how to give one a value, what it shows, and which write stores it. */
const SETTINGS = [
  {
    name: 'Guest access',
    set: (pane, value) => pane.toggle('guestAccess').onChange(value),
    shown: (pane) => pane.toggle('guestAccess').value,
    old: 'off',
    changed: 'on',
    writesBefore: 0
  },
  {
    // The switch is the second write, sent once the settings are stored.
    name: 'Lookup switch',
    set: (pane, value) => pane.toggle('toggle').onChange(value),
    shown: (pane) => pane.toggle('toggle').value,
    old: 'off',
    changed: 'on',
    writesBefore: 1
  },
  {
    name: 'DNS server',
    set: (pane, value) => pane.resolver().onChange({ target: { value } }),
    shown: (pane) => pane.resolver().value,
    old: '',
    changed: '192.168.1.1',
    writesBefore: 0
  }
];

const pick = async (pane, setting, value) => {
  setting.set(pane, value);
  await pane.settle();
  assert.equal(setting.shown(pane), value);
};

/** Changes `setting` and presses Save; the write that stores it is then the newest one out. */
const saveSetting = async (setting) => {
  const pane = await openPane();
  assert.equal(setting.shown(pane), setting.old);
  await pick(pane, setting, setting.changed);
  pane.save().onSave();
  await pane.settle();
  for (let sent = 0; sent < setting.writesBefore; sent += 1) {
    pane.writes[sent].store();
    await pane.settle();
  }
  assert.equal(pane.writes.length, setting.writesBefore + 1);
  return pane;
};

for (const setting of SETTINGS) {
  test(`host name lookup: ${setting.name} put back while its save runs stays put back and waits for Save`, async () => {
    const pane = await saveSetting(setting);
    await pick(pane, setting, setting.old);
    pane.writes.at(-1).store();
    await pane.settle();
    assert.equal(setting.shown(pane), setting.old, 'the control moved to the sent value');
    assert.equal(pane.save().saving, false);
    assert.equal(pane.save().dirty, true, 'Save is dark over a change nobody stored');
  });

  for (const answer of ['store', 'refuse']) {
    test(`host name lookup: ${setting.name} put back and changed again while its save runs does not move by itself (${answer})`, async () => {
      const pane = await saveSetting(setting);
      await pick(pane, setting, setting.old);
      await pick(pane, setting, setting.changed);
      pane.writes.at(-1)[answer]();
      await pane.settle();
      assert.equal(setting.shown(pane), setting.changed, 'the control moved by itself');
      assert.equal(pane.save().dirty, answer === 'refuse');
    });
  }

  test(`host name lookup: ${setting.name} put back while its save runs follows the server again after a refusal`, async () => {
    const pane = await saveSetting(setting);
    await pick(pane, setting, setting.old);
    pane.writes.at(-1).refuse();
    await pane.settle();
    assert.equal(setting.shown(pane), setting.old);
    // Another admin stores the value later; nothing is left here that would hide it.
    pane.server.enabled = true;
    pane.server.settings = { ...pane.server.settings, guestAccess: true, resolver: '192.168.1.1' };
    await pane.settle();
    assert.equal(setting.shown(pane), setting.changed);
  });
}

test('host name lookup: a change made elsewhere moves only the settings nobody changed here', async () => {
  const pane = await openPane();
  const [guestAccess] = SETTINGS;
  await pick(pane, guestAccess, 'on');
  pane.server.enabled = true;
  pane.server.settings = { ...pane.server.settings, routerLookup: false };
  await pane.settle();
  assert.equal(guestAccess.shown(pane), 'on');
  assert.equal(pane.toggle('toggle').value, 'on');
  assert.equal(pane.toggle('routerLookup').value, 'off');
  assert.equal(pane.save().dirty, true);
});
