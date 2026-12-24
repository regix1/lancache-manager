import assert from 'node:assert/strict';
import test from 'node:test';
import { eventHub, hookStore, stubTimeout, turns } from './component-hooks.mjs';
import { elementsIn, inert } from './component-tree.mjs';
import { guestPane, guestProps, mountPane as mountGuestPane } from './guest-pane.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { mountPane as mountSessionPane } from './session-preferences-pane.mjs';

/**
 * Closing and reopening the Guest access pane or a session's preferences pane while a Save runs
 * keeps Save busy until that Save finishes, and a second Save cannot overwrite fields the first
 * Save stored.
 */

const STEAM_CONFIG_PATH = '/api/auth/guest/prefill/config';

const mountLiveGuestPane = () => {
  const store = hookStore();
  const hub = eventHub();
  const ToggleSwitch = inert('ToggleSwitch');
  const EnhancedDropdown = inert('EnhancedDropdown');
  const SaveBar = inert('SaveBar');
  const Pane = guestPane(store.hooks, (key) => key, {
    useSignalR: () => ({ on: hub.on, off: hub.off, isConnected: true }),
    ToggleSwitch,
    EnhancedDropdown,
    SaveBar
  });
  const props = guestProps({ durationHours: 6, source: 'ui', envVarValue: 6 });
  const draw = () => {
    const tree = store.draw(() => Pane(props));
    const all = elementsIn(tree);
    const save = all.find(
      (element) => element.type === SaveBar && element.props.label === 'common.save'
    );
    assert.ok(save, 'no Save button is drawn');
    const steamRow = all.find(
      (element) =>
        element.type === 'div' &&
        element.props.className === 'users-svc users-svc--two' &&
        elementsIn(element).some(
          (child) => child.type === 'span' && child.props.children === 'Steam'
        )
    );
    assert.ok(steamRow, 'no Steam row is drawn');
    const steamElements = elementsIn(steamRow);
    const steamToggle = steamElements.find((element) => element.type === ToggleSwitch);
    const steamDuration = steamElements.find((element) => element.type === EnhancedDropdown);
    assert.ok(steamToggle && steamDuration, 'Steam row controls are missing');
    return {
      save: save.props,
      steamToggle: steamToggle.props,
      steamDuration: steamDuration.props
    };
  };
  return { draw, hub, unmount: store.unmount };
};

test('guest access: reopening during Save keeps Save busy and preserves the stored duration', async () => {
  let steamBody = { enabledByDefault: false, durationHours: 2, maxThreadCount: null };
  const posts = [];
  globalThis.fetch = (url, options = {}) => {
    const method = options.method ?? 'GET';
    if (url === '/api/system/default-guest-preferences') {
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
          showClientNicknames: false,
          allowedTimeFormats: ['server-24h']
        })
      });
    }
    if (url === STEAM_CONFIG_PATH && method === 'POST') {
      const gate = deferred();
      posts.push({ body: JSON.parse(options.body), gate });
      return gate.promise;
    }
    if (url === STEAM_CONFIG_PATH) {
      return Promise.resolve({ ok: true, status: 200, json: async () => ({ ...steamBody }) });
    }
    return Promise.resolve({
      ok: true,
      status: 200,
      json: async () => ({ enabledByDefault: false, durationHours: 2, maxThreadCount: null })
    });
  };

  let firstPane;
  let reopened;
  try {
    firstPane = mountLiveGuestPane();
    firstPane.draw();
    await turns(6);

    firstPane.draw().steamDuration.onChange('3');
    await turns(2);
    firstPane.draw().save.onSave();
    await turns(4);
    assert.equal(posts.length, 1);
    assert.deepEqual(posts[0].body, {
      enabledByDefault: false,
      durationHours: 3,
      maxThreadCount: null
    });
    assert.equal(firstPane.draw().save.saving, true);

    firstPane.unmount();
    reopened = mountLiveGuestPane();
    reopened.draw();
    await turns(6);

    assert.equal(reopened.draw().save.saving, true, 'reopened pane must show Save as busy');

    reopened.draw().steamToggle.onChange('on');
    await turns(2);
    reopened.draw().save.onSave();
    await turns(4);
    assert.equal(posts.length, 1, 'second Save must wait until the first Save ends');

    steamBody = { enabledByDefault: false, durationHours: 3, maxThreadCount: null };
    posts[0].gate.resolve({
      ok: true,
      status: 200,
      json: async () => ({ ...steamBody })
    });
    reopened.hub.deliver('GuestPrefillConfigChanged', { ...steamBody });
    await turns(6);
    assert.equal(reopened.draw().save.saving, false, 'Save must clear once the first Save ends');

    reopened.draw().save.onSave();
    await turns(4);
    assert.equal(posts.length, 2);
    assert.deepEqual(posts[1].body, {
      enabledByDefault: true,
      durationHours: 3,
      maxThreadCount: null
    });
  } finally {
    for (const post of posts) {
      post.gate.resolve({
        ok: true,
        status: 200,
        json: async () => ({ ...steamBody })
      });
    }
    await turns(4);
    reopened?.unmount();
    firstPane?.unmount();
    delete globalThis.fetch;
  }
});

test('guest access: an unanswered Save times out at 30 s and frees Save', async (t) => {
  const { timeouts, controllers } = stubTimeout(t);
  const requests = [];
  globalThis.fetch = (_url, options = {}) =>
    new Promise((resolve, reject) => {
      const request = { resolve, reject };
      requests.push(request);
      options.signal?.addEventListener('abort', () => reject(options.signal.reason));
    });
  try {
    const pane = mountGuestPane();
    pane.draw().toggles.sharpCorners.onChange('on');
    await turns(2);
    pane.draw().save.onSave();
    await turns(4);
    assert.equal(pane.draw().save.saving, true);
    assert.deepEqual(timeouts, [30000], 'guest access save request must time out at 30 s');

    controllers[0].abort(new DOMException('The operation timed out.', 'TimeoutError'));
    await turns(6);
    assert.equal(pane.draw().save.saving, false, 'Save must be free after the timeout');
    assert.ok(pane.draw().failure, 'timed-out Save must show its failure');
  } finally {
    for (const request of requests) {
      request.resolve({ ok: true, status: 200, json: async () => ({}) });
    }
    await turns(4);
    delete globalThis.fetch;
  }
});

test('session preferences: reopening during Save shows busy for that session only', async () => {
  const sessionA = {
    id: 'session-a',
    sessionType: 'guest',
    isCurrentSession: false,
    steamPrefillEnabled: false,
    epicPrefillEnabled: false,
    battlenetPrefillEnabled: false,
    riotPrefillEnabled: false,
    xboxPrefillEnabled: false
  };
  const sessionB = { ...sessionA, id: 'session-b' };
  let paneA1;
  try {
    paneA1 = await mountSessionPane(sessionA, {});
    paneA1.view();
    await paneA1.settle();

    paneA1.rowSwitch(paneA1.view(), 'user.guest.preferences.sharpCorners.label').onChange('on');
    await paneA1.settle();
    paneA1.saveButton(paneA1.view()).onSave();
    await paneA1.settle();
    assert.equal(paneA1.saveButton(paneA1.view()).saving, true);

    const paneA2 = await mountSessionPane(sessionA, {});
    paneA2.view();
    await paneA2.settle();
    assert.equal(
      paneA2.saveButton(paneA2.view()).saving,
      true,
      'reopened pane for the same session must show Save as busy'
    );

    const paneB = await mountSessionPane(sessionB, {});
    paneB.view();
    await paneB.settle();
    assert.equal(
      paneB.saveButton(paneB.view()).saving,
      false,
      'another session pane must not show Save as busy'
    );

    await paneA1.releaseWrites();
    await paneA2.settle();
    assert.equal(
      paneA2.saveButton(paneA2.view()).saving,
      false,
      'Save must clear once the first Save ends'
    );
  } finally {
    await paneA1?.releaseWrites();
  }
});
