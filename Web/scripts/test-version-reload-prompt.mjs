import assert from 'node:assert/strict';
import test from 'node:test';
import { createComponent, reactUrl, turns } from './component-hooks.mjs';
import { compileToUrl, moduleUrl } from './transpile-module.mjs';

/**
 * A page keeps running the code it loaded while the server behind it restarts. When the server
 * comes back on another version, the page offers a reload. The first `/api/version` answer the
 * page gets, from its page-load read or from the read on its first connect, is what later answers
 * are compared with; a failed or empty answer is not one. The same version, a branch build's
 * suffixed one included, offers nothing.
 */

globalThis.versionReads = [];
const { useAppVersionReload } = await import(
  await compileToUrl('../src/hooks/useAppVersionReload.ts', {
    react: reactUrl,
    '@services/api.service': moduleUrl(`export default {
      getVersion: () => {
        const read = Promise.withResolvers();
        globalThis.versionReads.push(read);
        return read.promise;
      }
    };`),
    '@hooks/useReconnectRefetch': await compileToUrl('../src/hooks/useReconnectRefetch.ts', {
      react: reactUrl
    })
  })
);

/** The hook mounted before the live connection is up, as on a normal page load. */
const mountPage = () => {
  globalThis.versionReads = [];
  const component = createComponent();
  const view = { connected: false };
  const draw = () => component.render(() => useAppVersionReload(view.connected));
  draw();
  return {
    reads: globalThis.versionReads,
    draw,
    /** The live connection comes up (`true`) or drops (`false`). */
    connect: (connected) => {
      view.connected = connected;
      return draw();
    },
    unmount: component.unmount
  };
};

/** Answers the read at `index` with `version` and draws the page again. */
const answer = async (page, index, version) => {
  page.reads[index].resolve(version);
  await turns(3);
  return page.draw();
};

/** Drops and restores the connection, then answers the read that the reconnect sent. */
const reconnect = async (page, version) => {
  page.connect(false);
  page.connect(true);
  return answer(page, page.reads.length - 1, version);
};

test('a reconnect onto another version offers a reload', async () => {
  const page = mountPage();
  try {
    assert.equal(await answer(page, 0, '1.10.7'), false, 'the page-load answer offers nothing');
    page.connect(true);
    assert.equal(await answer(page, 1, '1.10.7'), false, 'the first connect offers nothing');
    assert.equal(await reconnect(page, '1.10.8'), true);
  } finally {
    page.unmount();
  }
});

test('a reconnect onto the same version offers nothing, a branch build included', async () => {
  for (const version of ['1.10.7', '1.10.7-main', 'dev']) {
    const page = mountPage();
    try {
      await answer(page, 0, version);
      page.connect(true);
      await answer(page, 1, version);
      assert.equal(await reconnect(page, version), false, `${version} offered a reload`);
    } finally {
      page.unmount();
    }
  }
});

test('a first connect that answers before the page-load read offers nothing', async () => {
  const page = mountPage();
  try {
    page.connect(true);
    assert.equal(page.reads.length, 2, 'the page-load read and the first connect read are out');
    assert.equal(await answer(page, 1, '1.10.7'), false);
    assert.equal(await answer(page, 0, '1.10.7'), false);
    assert.equal(await reconnect(page, '1.10.8'), true, 'the first answer was not kept');
  } finally {
    page.unmount();
  }
});

test('a failed or empty page-load read leaves the next answer as the one compared with', async () => {
  for (const fail of [(read) => read.reject(new Error('offline')), (read) => read.resolve('')]) {
    const page = mountPage();
    const consoleError = console.error;
    console.error = () => undefined;
    try {
      fail(page.reads[0]);
      await turns(3);
      page.connect(true);
      assert.equal(await answer(page, 1, '1.10.8'), false, 'the first answer offered a reload');
      assert.equal(await reconnect(page, '1.10.8'), false);
      assert.equal(await reconnect(page, '1.10.9'), true);
    } finally {
      console.error = consoleError;
      page.unmount();
    }
  }
});
