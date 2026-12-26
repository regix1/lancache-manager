import assert from 'node:assert/strict';
import test from 'node:test';
import { DESK, DESK_ADDRESS, DESK_ID, group, mountClients, rule } from './clients-page.mjs';
import { buttonLabeled, elementsIn, textsIn } from './component-tree.mjs';
import { failedAttempt, isUnansweredError } from './failure-attempt.mjs';
import { mountSection } from './log-sources-section.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { LOST_ANSWERS } from './lost-answers.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * A settings save whose answer never came may still be stored. Once the page shows the stored
 * change, the failure text leaves, whether the change showed before the answer was lost or after it. A
 * refused save keeps its text, and so does an unanswered one while nothing changed.
 */

const noAnswer = LOST_ANSWERS['the answer took too long'];
const STORED = 'the stored change shows';

/** The hostname pane with another resolver typed and its save on the way. */
const savingHostnames = async () => {
  const page = mountClients({
    rules: [rule(DESK_ADDRESS, 'hide')],
    groups: [group(DESK_ID, DESK, [DESK_ADDRESS])]
  });
  const answer = deferred();
  page.hostnames.setSettings = () => answer.promise;
  await page.settle();
  await page.choose('management.sections.clients.list.hostnameLookup');
  page
    .of(page.stubFor('TextInput'), page.pane().id)
    .find(
      (entry) => entry.props['aria-label'] === 'management.sections.clients.hostnames.resolverLabel'
    )
    .props.onChange({ target: { value: '192.168.1.1' } });
  await page.settle();
  page.saveBar().onSave();
  await page.settle();
  return {
    failure: () => page.saveBar().failure,
    fail: async (error) => {
      answer.reject(error);
      await page.settle();
    },
    store: async () => {
      page.hostnames.settings = { ...page.hostnames.settings, resolver: '192.168.1.1' };
      await page.settle();
    }
  };
};

/** The Log sources section with a cache size typed and its save on the way. */
const savingCacheSize = async () => {
  const source = {
    name: 'default',
    cachePath: '/cache',
    logsPath: '/logs',
    cacheWritable: true,
    logsWritable: true,
    enabled: true,
    cacheSizeOverrideBytes: null
  };
  let config = { dataSources: [source] };
  const answer = deferred();
  let section;
  section = mountSection(true, {
    useConfig: () => ({
      config,
      refreshConfig: async () => undefined,
      updateConfig: () => undefined
    }),
    ApiService: {
      getLogPositions: (...args) => section.held('getLogPositions')(...args),
      getFetchOptions: (init) => init,
      setDatasourceCacheSize: () => answer.promise
    },
    getChangeErrorMessage: (error) => error.message,
    failedAttempt,
    isUnansweredError
  });
  await section.settle();
  await section.answer(section.reads, []);
  const box = () =>
    elementsIn(section.drawOnce()).find(
      (element) => element.props['aria-label'] === 'management.datasources.cacheSize.title'
    );
  const type = (value) => box().props.onChange({ target: { value } });
  type('250G');
  await section.settle();
  buttonLabeled(section.drawOnce(), 'common.save').props.onClick({
    stopPropagation: () => undefined
  });
  await section.settle();
  return {
    type,
    typed: () => box().props.value,
    failure: () => {
      const alert = elementsIn(section.drawOnce()).find(
        (element) => element.type === 'p' && element.props.role === 'alert'
      );
      return alert ? textsIn(alert).join('') : null;
    },
    fail: async (error) => {
      answer.reject(error);
      await section.settle();
    },
    store: async () => {
      config = { dataSources: [{ ...source, cacheSizeOverrideBytes: 250 }] };
      await section.settle();
    },
    unmount: section.unmount
  };
};

const SAVES = { 'hostname lookup': savingHostnames, 'cache size of a log source': savingCacheSize };

for (const [name, saving] of Object.entries(SAVES)) {
  test(`${name}: the failure of a save without an answer leaves once the stored change shows`, async () => {
    const left = [];
    for (const [lost, failure] of Object.entries(LOST_ANSWERS)) {
      for (const order of ordersOf([lost, STORED])) {
        const save = await saving();
        for (const step of order) {
          if (step === lost) await save.fail(failure());
          else await save.store();
          if (step === lost && step === order[0])
            assert.ok(save.failure(), 'a save without an answer says nothing');
        }
        if (save.failure()) left.push(order.join(', '));
        save.unmount?.();
      }
    }
    assert.deepEqual(left, [], `the failure stays after: ${left.join('; ')}`);
  });

  test(`${name}: a refused save keeps its failure when the setting changes`, async () => {
    const save = await saving();
    await save.fail(new Error('refused'));
    await save.store();
    assert.ok(save.failure());
    save.unmount?.();
  });
}

test('a landed cache size clears the size that was sent and keeps one typed since', async () => {
  const sent = await savingCacheSize();
  await sent.fail(noAnswer());
  assert.equal(sent.typed(), '250G');
  await sent.store();
  assert.equal(sent.typed(), '');
  sent.unmount();

  const typedSince = await savingCacheSize();
  await typedSince.fail(noAnswer());
  typedSince.type('300G');
  await typedSince.store();
  assert.equal(typedSince.typed(), '300G');
  typedSince.unmount();
});
