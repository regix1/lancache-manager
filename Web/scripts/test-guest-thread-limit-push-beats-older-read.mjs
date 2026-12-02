import assert from 'node:assert/strict';
import test from 'node:test';
import { eventHub, hookStore, turn } from './component-hooks.mjs';
import { compileTree, make, moduleUrl } from './transpile-module.mjs';

/**
 * The Users page reads the install-wide guest thread limits once, one read per service, and each
 * service pushes its own limit when an admin saves it. A read that left before the save answers
 * with the old limit, so it must not put that limit back over the pushed one; the other services
 * it read still land, and a Retry that started it stops spinning. A push that lands before any
 * guest was picked must not stop the first pick from reading.
 */

const HOOK = 'src/components/features/user/useGuestThreadDefaults.ts';

const { PREFILL_SERVICES, prefillServiceRecord } = await import(
  await compileTree(
    '../src/components/features/prefill/hooks/prefillServiceConfig.ts',
    Object.fromEntries(
      ['SteamIcon', 'EpicIcon', 'BlizzardIcon', 'RiotIcon', 'XboxIcon'].map((name) => [
        `@components/ui/${name}`,
        moduleUrl(`export const ${name} = () => null;`)
      ])
    )
  )
);
const { toGuestPrefillConfig } = await import(
  await compileTree('../src/components/features/user/guestPrefillConfig.ts')
);
const limited = PREFILL_SERVICES.filter((service) => service.supportsMaxThreads);
const steam = limited.find((service) => service.id === 'steam');
const epic = limited.find((service) => service.id === 'epic');

/** The hook on its own store, with each service's read held until the test answers it. */
const mountLimits = () => {
  // The limit the server holds per service; a read answers with the value held when it left.
  const server = Object.fromEntries(limited.map((service) => [service.id, 4]));
  const reads = [];
  const hub = eventHub();
  let reconnect = null;
  globalThis.fetch = (url) => {
    const service = limited.find((item) => item.guestConfigPath === url);
    const body = { enabledByDefault: false, durationHours: 2, maxThreadCount: server[service.id] };
    const { promise, resolve, reject } = Promise.withResolvers();
    reads.push({
      service: service.id,
      answer: () => resolve(new Response(JSON.stringify(body), { status: 200 })),
      fail: () => reject(new Error('read failed'))
    });
    return promise;
  };
  const { hooks, draw } = hookStore();
  const useGuestThreadDefaults = make(HOOK, 'useGuestThreadDefaults', {
    ...hooks,
    ApiService: { getFetchOptions: () => ({}) },
    assertOk: async () => undefined,
    useSignalR: () => hub,
    useReconnectRefetch: (_isConnected, refetch) => {
      reconnect = refetch;
    },
    getErrorMessage: (error) => error.message,
    PREFILL_SERVICES,
    prefillServiceRecord,
    toGuestPrefillConfig
  });
  let guest = null;
  const shown = () => draw(() => useGuestThreadDefaults(guest));
  const settle = async () => {
    for (let pass = 0; pass < 6; pass += 1) {
      await turn();
      shown();
    }
  };
  return {
    server,
    reads,
    shown,
    settle,
    pick: (sessionId) => {
      guest = sessionId;
    },
    reconnect: () => reconnect(),
    /** The service's own push of its saved limit. */
    push: (service, limit) =>
      hub.deliver(service.guestConfigChangedEvent, { [service.configEventThreadField]: limit })
  };
};

test("an admin's pushed limit beats an older read, the read fills the rest and Retry ends", async () => {
  const shippedFetch = globalThis.fetch;
  try {
    const page = mountLimits();
    page.pick('guest-1');
    await page.settle();
    // The pick's read fails, so the pane shows the error and its Retry.
    page.reads.splice(0).forEach((read) => read.fail());
    await page.settle();
    assert.equal(page.shown().error, 'read failed');

    // Retry leaves while the server holds 8 threads for every service.
    for (const service of limited) page.server[service.id] = 8;
    const retrying = page.shown().retry();
    await page.settle();
    assert.equal(page.shown().retrying, true);

    // An admin saves 16 threads for Steam while the read is out, and the server pushes it.
    page.server.steam = 16;
    page.push(steam, 16);
    await page.settle();
    page.reads.splice(0).forEach((read) => read.answer());
    await retrying;
    await page.settle();

    const { values, retrying: stillRetrying, error } = page.shown();
    const wrong = [];
    if (values.steam !== 16)
      wrong.push(`Steam shows ${values.steam} threads after the push of 16 and the older read`);
    for (const service of limited.filter((item) => item !== steam))
      if (values[service.id] !== 8)
        wrong.push(`${service.id} shows ${values[service.id]}, not the read's 8`);
    if (stillRetrying) wrong.push('Retry still spins after the read answered');
    if (error !== null) wrong.push(`the error stays: ${error}`);
    assert.deepEqual(wrong, [], wrong.join('; '));
  } finally {
    globalThis.fetch = shippedFetch;
  }
});

test('a push before the first guest pick still lets the pick read every service', async () => {
  const shippedFetch = globalThis.fetch;
  try {
    const page = mountLimits();
    page.shown();
    for (const service of limited) page.server[service.id] = 6;
    page.push(epic, 6);
    await page.settle();

    page.pick('guest-1');
    await page.settle();
    assert.deepEqual(
      page.reads.map((read) => read.service).sort(),
      limited.map((service) => service.id).sort(),
      'the first pick did not read every service'
    );
    page.reads.splice(0).forEach((read) => read.answer());
    await page.settle();

    const { values, error } = page.shown();
    for (const service of limited)
      assert.equal(values[service.id], 6, `${service.id} did not load after the pick`);
    assert.equal(error, null);

    // A reconnect reads again once a pane has asked.
    page.reconnect();
    await page.settle();
    assert.equal(page.reads.length, limited.length, 'a reconnect after the pick did not read');
  } finally {
    globalThis.fetch = shippedFetch;
  }
});
