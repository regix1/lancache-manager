import assert from 'node:assert/strict';
import test from 'node:test';
import { setTimeout as delay } from 'node:timers/promises';
import React from 'react';
import { ofType, withStubs } from './component-tree.mjs';
import {
  cachedOnCard,
  estimateText,
  mountPanel,
  riotLanguages,
  t as keyText
} from './prefill-panel.mjs';
import { prefillAnswers, prefillHubRoute, riotAnswers, session } from './prefill-page.mjs';
import { openTab } from './tab-page.mjs';
import {
  compileTree,
  make,
  moduleUrl,
  server,
  settle,
  translator,
  withBrowser
} from './transpile-module.mjs';

/**
 * An admin picks the Riot languages on the Prefill page. The server holds one list for everybody and
 * reads it for every run, every cached mark and every size, so the page shows the marks and the size
 * of the stored list, and a Start waits for a pick that is still being saved. The page-wide tests
 * draw the shipped page on a stand-in server; the last test opens the built app and runs only with
 * PLAYWRIGHT_PATH set.
 */

const COMMANDS = 'src/components/features/prefill/PrefillCommandButtons.tsx';
const ENGLISH_SIZE = 1000;
const LANGUAGE_SIZE = 500;
const SETTING_NOT_SAVED = 'prefill.errors.saveSettingsFailed';
const NO_ANSWER = 'common.errors.changeNoAnswer';

/**
 * The page of `serviceId` with one game picked. The game is current in English only; every further
 * stored language makes it outdated and adds to its size. An `older` container reads no languages.
 */
const mountPicked = async ({ older = false, serviceId = 'riot', ...options } = {}) => {
  const asked = { sizes: 0, marks: 0 };
  let page;
  const languages = () => (older || page === undefined ? ['en'] : page.server.stored.languages);
  page = await mountPanel({
    serviceId,
    signalR: {
      session: {
        id: 'session-1',
        status: 'Active',
        expiresAt: '2999-01-01T00:00:00Z',
        loginAttempt: null,
        maxConcurrentRuns: 1
      },
      hubConnection: {
        current: {
          state: 'Connected',
          invoke: async () => {
            asked.sizes += 1;
            const bytes = ENGLISH_SIZE + LANGUAGE_SIZE * (languages().length - 1);
            return {
              totalDownloadSize: bytes,
              apps: [{ appId: '1', name: 'Game 1', downloadSize: bytes, isUpToDate: false }]
            };
          }
        }
      },
      refreshRuns: async () => undefined
    },
    fetch: async (url) => ({
      ok: true,
      json: async () => (String(url).endsWith('/games') ? [{ appId: '1', name: 'Game 1' }] : {})
    }),
    ...options,
    api: {
      getPrefillCachedApps: async () => [{ appId: '1' }],
      getPrefillCacheStatus: async () => {
        asked.marks += 1;
        const current = languages().length === 1;
        return {
          upToDateAppIds: current ? ['1'] : [],
          outdatedAppIds: current ? [] : ['1'],
          unknownAppIds: [],
          message: null
        };
      },
      ...options.api
    }
  });
  const card = () => page.propsOf('PrefillCommandButtons');
  const picked = {
    ...page,
    asked,
    card,
    /** The size the card and the confirm dialog show: its bytes, or 'calculating'. */
    size: () => (card().estimatedSize.loading ? 'calculating' : card().estimatedSize.bytes),
    pick: async (languagesPicked) => {
      card().onLanguagesChange(languagesPicked);
      await page.settle();
    },
    /** Waits until a size shows; the page reads it 400 ms after the last change. */
    sizeRead: async () => {
      for (let tries = 0; tries < 40; tries += 1) {
        await delay(100);
        await page.settle();
        if (!card().estimatedSize.loading) return;
      }
      assert.fail('the size reads "calculating" for four seconds');
    },
    /** The server stores the save and answers it, and the broadcast is lost with the connection. */
    answerUnheard: async (save) => {
      page.server.pending.splice(page.server.pending.indexOf(save), 1);
      Object.assign(page.server.stored, save.body);
      save.resolve(undefined);
      await page.settle();
    },
    runOutOfTime: async (save) => {
      page.server.pending.splice(page.server.pending.indexOf(save), 1);
      save.reject(new DOMException('The operation timed out.', 'TimeoutError'));
      await page.settle();
    },
    start: async () => {
      card().onCommandClick('prefill-all');
      await page.settle();
      page.propsOf('ConfirmationModal').onConfirm();
      await page.settle();
    },
    starts: () => page.server.requests.filter((request) => request.body?.all === true),
    startLines: () =>
      page.logs.filter(({ message }) => message === 'prefill.log.startingPrefillAll').length
  };
  try {
    card().onCommandClick('select-apps');
    await page.settle();
    await page.propsOf('GameSelectionModal').onSave(['1']);
    await page.settle();
    await picked.sizeRead();
  } catch (error) {
    page.unmount();
    throw error;
  }
  return picked;
};

test('the row lists All languages first and then the 25 languages by their shown name', async () => {
  const { RIOT_LANGUAGES, shownLanguageName } = riotLanguages;
  const names = RIOT_LANGUAGES.map(shownLanguageName);
  assert.equal(new Set(names).size, 25);
  assert.equal(shownLanguageName('en'), 'English');
  assert.equal(shownLanguageName('de_DE'), 'German');
  assert.equal(shownLanguageName('es_MX'), 'Spanish (Mexico)');
  assert.equal(shownLanguageName('zh_TW'), 'Chinese (Taiwan)');

  const chinese = await import(
    await compileTree('../src/components/features/prefill/types.ts', {
      '@/i18n': moduleUrl("export default { language: 'zh', t: (key) => key };")
    })
  );
  assert.equal(new Set(RIOT_LANGUAGES.map(chinese.shownLanguageName)).size, 25);
  assert.equal(chinese.shownLanguageName('de_DE'), '德语');

  const Card = make(
    COMMANDS,
    'PrefillCommandButtons',
    withStubs(COMMANDS, {
      React,
      useTranslation: () => ({ t: keyText }),
      PREFILL_COMMANDS: [{ id: 'prefill', icon: () => null }],
      UTILITY_COMMANDS: [],
      OS_OPTIONS: [],
      getThreadOptions: () => [],
      resolveDisplayLocale: () => 'en',
      ...riotLanguages,
      ...estimateText
    })
  );
  const props = {
    selectedAppIds: [],
    supportedCommands: ['prefill'],
    supportedOperatingSystems: [],
    cachedAppIds: [],
    estimatedSize: { bytes: 0, loading: false },
    mode: null
  };
  const [field] = ofType(Card({ ...props, languages: ['en'] }), 'MultiSelectDropdown');
  const labels = field.props.options.map((option) => option.label);
  assert.equal(labels[0], 'prefill.languages.all');
  assert.deepEqual(
    labels.slice(1),
    [...names].sort((a, b) => a.localeCompare(b, 'en'))
  );
  assert.equal(field.props.minSelections, 1);
  assert.equal(field.props.searchable, true);
  assert.equal(field.props.placeholder, 'prefill.languages.label');
  assert.equal(ofType(Card({ ...props, languages: null }), 'MultiSelectDropdown').length, 0);
});

test('only an admin on the Riot page gets the row', async () => {
  const admin = { isAdmin: true, sessionType: 'admin' };
  for (const [serviceId, auth, shown] of [
    ['riot', admin, true],
    ['riot', { isAdmin: true, sessionType: 'user' }, false],
    ['riot', { isAdmin: false, sessionType: 'guest' }, false],
    ...['steam', 'epic', 'battlenet', 'xbox'].map((service) => [service, admin, false])
  ]) {
    const page = await mountPanel({ serviceId, auth });
    const { languages } = page.propsOf('PrefillCommandButtons');
    page.unmount();
    assert.deepEqual(languages, shown ? ['en'] : null, `${serviceId}, ${auth.sessionType}`);
  }
});

test('two picked languages are stored and still there after a reload, and All languages stands alone', async () => {
  const page = await mountPicked();
  try {
    await page.pick(['en', 'de_DE']);
    assert.deepEqual(page.server.sent[0].body, { languages: ['en', 'de_DE'] });
    assert.ok(
      page.logs.some(({ message }) => message.includes('{"languages":"English, German"}')),
      'the pick is not in the activity log'
    );
    await page.answer(page.server.pending[0]);
    await page.revisit();
    assert.deepEqual(page.card().languages, ['en', 'de_DE']);

    await page.pick(['en', 'de_DE', 'all']);
    assert.deepEqual(page.card().languages, ['all']);
    await page.answer(page.server.pending[0]);
    await page.pick(['all', 'fr_FR']);
    assert.deepEqual(page.card().languages, ['fr_FR']);
    await page.answer(page.server.pending[0]);
    assert.deepEqual(page.server.stored.languages, ['fr_FR']);
  } finally {
    page.unmount();
  }
});

test('the marks and the size follow the stored languages, with no old size from the pick until then', async () => {
  for (const heard of [true, false]) {
    const page = await mountPicked();
    try {
      assert.equal(page.size(), ENGLISH_SIZE);
      assert.equal(cachedOnCard(page), 1);
      await page.pick(['en', 'de_DE']);
      assert.equal(page.size(), 'calculating', 'the old size shows during the save');
      await delay(600);
      await page.settle();
      assert.equal(page.size(), 'calculating', 'the old size came back during the save');
      await (heard ? page.answer : page.answerUnheard)(page.server.pending[0]);
      assert.equal(page.size(), 'calculating', 'the old size shows after the save');
      await page.sizeRead();
      assert.equal(page.size(), ENGLISH_SIZE + LANGUAGE_SIZE, `broadcast heard: ${heard}`);
      assert.equal(cachedOnCard(page), 0, `broadcast heard: ${heard}`);
      assert.equal(page.starts().length, 0);
    } finally {
      page.unmount();
    }
  }
});

test('a save that stores nothing brings the stored languages and their size back', async () => {
  for (const [name, end, notice] of [
    ['refused', (page) => page.fail(page.server.pending[0]), SETTING_NOT_SAVED],
    ['no answer', (page) => page.runOutOfTime(page.server.pending[0]), NO_ANSWER]
  ]) {
    const page = await mountPicked();
    try {
      const before = { ...page.asked };
      await page.pick(['en', 'de_DE']);
      await end(page);
      assert.deepEqual(page.notified, [notice], name);
      assert.deepEqual(page.card().languages, ['en'], name);
      assert.equal(page.size(), ENGLISH_SIZE, name);
      assert.deepEqual(page.asked, before, `${name}: the marks or the size were read again`);
      page.card().onCommandClick('prefill');
      await page.settle();
      assert.equal(page.propsOf('ConfirmationModal').confirmDisabled, false, name);
    } finally {
      page.unmount();
    }
  }
});

test('a pick taken back during its save ends on the size of the stored languages', async () => {
  const page = await mountPicked();
  try {
    await page.pick(['en', 'de_DE']);
    await page.pick(['en']);
    await page.answer(page.server.pending[0]);
    assert.equal(page.size(), 'calculating', 'a size shows while the second save is out');
    await page.answer(page.server.pending[0]);
    await page.sizeRead();
    assert.deepEqual(page.card().languages, ['en']);
    assert.equal(page.size(), ENGLISH_SIZE);
    assert.equal(cachedOnCard(page), 1);
  } finally {
    page.unmount();
  }
});

test('a second browser and a guest follow a change of the languages, and a Steam page does not', async () => {
  for (const [serviceId, auth, size, cached] of [
    ['riot', { isAdmin: true, sessionType: 'admin' }, ENGLISH_SIZE + LANGUAGE_SIZE, 0],
    ['riot', { isAdmin: false, sessionType: 'guest' }, ENGLISH_SIZE + LANGUAGE_SIZE, 0],
    ['steam', { isAdmin: true, sessionType: 'admin' }, ENGLISH_SIZE, 1]
  ]) {
    const label = `${serviceId}, ${auth.sessionType}`;
    const page = await mountPicked({ serviceId, auth });
    try {
      const before = { ...page.asked };
      page.server.stored.languages = ['en', 'de_DE'];
      await page.broadcast('PrefillDefaultsChanged');
      assert.equal(page.size(), serviceId === 'riot' ? 'calculating' : ENGLISH_SIZE, label);
      await page.sizeRead();
      assert.equal(page.size(), size, label);
      assert.equal(cachedOnCard(page), cached, label);
      if (serviceId === 'steam') assert.deepEqual(page.asked, before, label);
    } finally {
      page.unmount();
    }
  }
});

test('an older container is asked again and its answer shows', async () => {
  const page = await mountPicked({ older: true });
  try {
    const before = { ...page.asked };
    await page.pick(['en', 'de_DE']);
    await page.answer(page.server.pending[0]);
    await page.sizeRead();
    assert.ok(page.asked.sizes > before.sizes, 'the size was not read again');
    assert.ok(page.asked.marks > before.marks, 'the marks were not read again');
    assert.equal(page.size(), ENGLISH_SIZE);
    assert.equal(cachedOnCard(page), 1);
  } finally {
    page.unmount();
  }
});

test('without a session the page asks for no marks and no size', async () => {
  const page = await mountPanel({ serviceId: 'riot', signalR: { session: null } });
  try {
    page.server.stored.languages = ['en', 'de_DE'];
    await page.broadcast('PrefillDefaultsChanged');
    await delay(500);
    await page.settle();
    assert.equal(page.drawn().filter((el) => el.type.name === 'PrefillCommandButtons').length, 0);
    assert.deepEqual(page.server.requests, []);
  } finally {
    page.unmount();
  }
});

test('a Start clicked during the save goes out after it, and never after a save that failed', async () => {
  for (const [name, end, notices] of [
    ['stored', (page) => page.answer(page.server.pending[0]), []],
    ['refused', (page) => page.fail(page.server.pending[0]), [SETTING_NOT_SAVED]],
    ['no answer', (page) => page.runOutOfTime(page.server.pending[0]), [NO_ANSWER]]
  ]) {
    const page = await mountPicked();
    try {
      await page.pick(['en', 'de_DE']);
      await page.start();
      assert.equal(page.starts().length, 0, `${name}: the Start left before the save ended`);
      assert.equal(page.startLines(), 0, `${name}: the log names a start before the save ended`);
      assert.equal(page.card().isExecuting, true, name);
      await end(page);
      assert.deepEqual(page.notified, notices, name);
      const goes = name === 'stored';
      assert.equal(page.starts().length, goes ? 1 : 0, name);
      assert.equal(page.startLines(), goes ? 1 : 0, name);
      if (goes) {
        assert.deepEqual(page.starts()[0].stored.languages, ['en', 'de_DE']);
        assert.equal('languages' in page.starts()[0].body, false, 'the Start names languages');
      } else {
        assert.equal(page.card().isExecuting, false, `${name}: the Start button stays busy`);
        assert.deepEqual(page.card().languages, ['en'], name);
        await page.start();
        assert.equal(page.starts().length, 1, `${name}: the ended save holds the next Start back`);
      }
    } finally {
      page.unmount();
    }
  }
});

test('a save dropped because the session changed shows the error and sends no waiting Start', async () => {
  const page = await mountPicked({
    auth: { isAdmin: true, sessionType: 'admin', sessionId: 'session-1' }
  });
  try {
    await page.pick(['en', 'de_DE']);
    await page.pick(['en', 'de_DE', 'fr_FR']);
    await page.start();
    page.queueAuth.sessionId = 'session-2';
    await page.answer(page.server.pending[0]);
    assert.equal(page.server.sent.length, 1);
    assert.deepEqual(page.notified, [SETTING_NOT_SAVED]);
    assert.equal(page.starts().length, 0);
    assert.equal(page.startLines(), 0);
    assert.equal(page.card().isExecuting, false);
    assert.deepEqual(page.card().languages, ['en', 'de_DE']);
  } finally {
    page.unmount();
  }
});

test('a Start after a change to another service and back waits for the save too', async () => {
  const saves = [];
  const api = {
    updatePrefillDefaults: (body) =>
      new Promise((resolve, reject) => {
        saves.push({ body, resolve, reject });
      })
  };
  for (const stored of [true, false]) {
    const left = await mountPicked({ api });
    try {
      await left.pick(['en', 'de_DE']);
    } finally {
      left.unmount();
    }
    const back = await mountPicked({
      api,
      saveInTurn: left.saveInTurn,
      unfinishedSave: left.unfinishedSave
    });
    try {
      await back.start();
      assert.equal(back.starts().length, 0, 'the Start left before the save ended');
      const save = saves.pop();
      if (stored) save.resolve(undefined);
      else save.reject(new Error('refused'));
      await back.settle();
      assert.equal(back.starts().length, stored ? 1 : 0);
      assert.equal(back.card().isExecuting, false);
    } finally {
      back.unmount();
    }
  }
});

test(
  'the closed field reads the count and a noun, and the open list fits the page',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const base = prefillAnswers();
    const twoLanguages = {
      ...riotAnswers(),
      '/api/system/prefill-defaults': {
        ...base['/api/system/prefill-defaults'],
        languages: ['en', 'de_DE']
      }
    };
    const steamAnswers = {
      ...base,
      '/api/system/prefill-defaults': {
        ...base['/api/system/prefill-defaults'],
        operatingSystems: ['windows', 'linux']
      }
    };
    const field = (page, label) =>
      page.locator('.cmd-center .stat-pair', { hasText: label }).locator('.msd-trigger');
    const textOf = async (locator) => (await locator.innerText()).split(/\s+/).join(' ').trim();
    await withBrowser(async (browser) => {
      for (const language of ['en', 'zh']) {
        const t = translator(language);
        for (const [service, hub, answers, labelKey, nounKey] of [
          [
            'riot',
            'riot-prefill-daemon',
            twoLanguages,
            'prefill.languages.label',
            'prefill.languages.label'
          ],
          [
            'steam',
            'steam-daemon',
            steamAnswers,
            'prefill.runs.platformsLabel',
            'prefill.placeholders.selectPlatforms'
          ]
        ]) {
          for (const width of [320, 390, 1440]) {
            const at = `${service}, ${language}, ${width}px`;
            const { context, page } = await openTab(browser, {
              width,
              language,
              stored: { 'lancache-selected-service': service },
              route: prefillHubRoute(hub, server(answers), {
                GetMySessions: [{ ...session(), platform: service }]
              }),
              tab: 'prefill',
              shown: '.prefill-end-session'
            });
            try {
              const trigger = field(page, t(labelKey));
              assert.equal(await textOf(trigger), `2 ${t(nounKey)}`, at);
              if (service !== 'riot') continue;
              await trigger.scrollIntoViewIfNeeded();
              await trigger.click();
              await page.evaluate(settle);
              const list = page.locator('.msd-dropdown');
              assert.equal(await list.locator('.msd-option').count(), 26, at);
              const box = await list.boundingBox();
              const { height } = page.viewportSize();
              assert.ok(
                box.x >= 0 &&
                  box.x + box.width <= width &&
                  box.y >= 0 &&
                  box.y + box.height <= height,
                `${at}: the list lies at ${JSON.stringify(box)}, outside the page`
              );
              await list.locator('input').fill('es_MX');
              assert.equal(await list.locator('.msd-option').count(), 1, at);
              const wide = await page.evaluate(() => globalThis.document.body.scrollWidth);
              assert.ok(wide <= width, `${at}: the page is ${wide} px wide`);
            } finally {
              await context.close();
            }
          }
        }
      }
    });
  }
);
