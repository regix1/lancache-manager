import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import { createComponent, quietConsole, reactUrl, turns } from './component-hooks.mjs';
import { repository } from './source-contracts.mjs';
import { compileToUrl, moduleUrl } from './transpile-module.mjs';

/**
 * When a page loads with a baked `__APP_VERSION__` right before an upgrade and its initial
 * `/api/version` GET fails while the server restarts, reconnecting onto the upgraded server must
 * compare against the baked bundle version and show the reload prompt instead of adopting the
 * upgraded server's version as `firstVersionRef`. Also checks that `Dockerfile` passes `ARG VERSION`
 * and `ENV VITE_APP_VERSION=${VERSION}` into the frontend build stage and `Web/vite.config.ts` and
 * `Web/src/vite-env.d.ts` define and declare `__APP_VERSION__`.
 */

globalThis.__APP_VERSION__ = '1.10.7';
globalThis.appVersionReads = [];

const { useAppVersionReload } = await import(
  await compileToUrl('../src/hooks/useAppVersionReload.ts', {
    react: reactUrl,
    '@services/api.service': moduleUrl(`export default {
      getVersion: () => {
        const read = Promise.withResolvers();
        globalThis.appVersionReads.push(read);
        return read.promise;
      }
    };`),
    '@hooks/useReconnectRefetch': await compileToUrl('../src/hooks/useReconnectRefetch.ts', {
      react: reactUrl
    })
  })
);

test('baked __APP_VERSION__ triggers reload prompt when initial /api/version fails during an upgrade, and build contracts wire it', async () => {
  const wrong = [];

  await quietConsole(async () => {
    globalThis.__APP_VERSION__ = '1.10.7';
    globalThis.appVersionReads = [];
    const component = createComponent();
    const view = { connected: false };
    const draw = () => component.render(() => useAppVersionReload(view.connected));
    try {
      draw();
      assert.equal(globalThis.appVersionReads.length, 1, 'initial mount version read started');

      // Initial /api/version fails while the server restarts for an upgrade from 1.10.7 -> 1.10.8.
      globalThis.appVersionReads[0].reject(new Error('HTTP 502: Bad Gateway'));
      await turns(3);
      draw();

      // Reconnect lands against the upgraded 1.10.8 server.
      view.connected = true;
      draw();
      assert.equal(globalThis.appVersionReads.length, 2, 'connect version read started');
      globalThis.appVersionReads[1].resolve('1.10.8');
      await turns(3);
      const promptAfterUpgrade = draw();
      if (promptAfterUpgrade !== true) {
        wrong.push(
          `page loaded bundle 1.10.7, initial /api/version failed during restart, and reconnect answered 1.10.8, yet useAppVersionReload returned ${promptAfterUpgrade}`
        );
      }
    } finally {
      component.unmount();
    }

    // Same version on reconnect after a failed initial read must NOT offer a reload.
    globalThis.__APP_VERSION__ = '1.10.7';
    globalThis.appVersionReads = [];
    const sameComponent = createComponent();
    const sameView = { connected: false };
    const drawSame = () => sameComponent.render(() => useAppVersionReload(sameView.connected));
    try {
      drawSame();
      globalThis.appVersionReads[0].reject(new Error('offline'));
      await turns(3);
      sameView.connected = true;
      drawSame();
      globalThis.appVersionReads[1].resolve('1.10.7');
      await turns(3);
      if (drawSame() !== false) {
        wrong.push('same version 1.10.7 after failed initial read falsely offered a reload');
      }
    } finally {
      sameComponent.unmount();
    }
  });

  // Check Dockerfile frontend-builder stage, vite.config.ts, and vite-env.d.ts contract.
  const dockerfile = readFileSync(path.join(repository, 'Dockerfile'), 'utf8');
  const frontendStageMatch = dockerfile.match(
    /FROM\s+\S+\s+AS\s+frontend-builder\b([\s\S]*?)(?=\nFROM\s+|\s*$)/
  );
  const frontendStage = frontendStageMatch ? frontendStageMatch[1] : '';
  if (!/^\s*ARG\s+VERSION\b/m.test(frontendStage)) {
    wrong.push('Dockerfile frontend-builder stage does not redeclare ARG VERSION');
  }
  if (!/^\s*ENV\s+VITE_APP_VERSION=\$\{?VERSION\}?/m.test(frontendStage)) {
    wrong.push('Dockerfile frontend-builder stage does not set ENV VITE_APP_VERSION=${VERSION}');
  }

  const viteConfig = readFileSync(path.join(repository, 'Web/vite.config.ts'), 'utf8');
  if (!viteConfig.includes('__APP_VERSION__') || !viteConfig.includes('VITE_APP_VERSION')) {
    wrong.push('Web/vite.config.ts does not define __APP_VERSION__ from VITE_APP_VERSION');
  }

  const viteEnv = readFileSync(path.join(repository, 'Web/src/vite-env.d.ts'), 'utf8');
  if (!/\b__APP_VERSION__\b/.test(viteEnv)) {
    wrong.push('Web/src/vite-env.d.ts does not declare __APP_VERSION__');
  }

  assert.deepEqual(
    wrong,
    [],
    `baked bundle version was not preserved across a failed initial /api/version read: ${wrong.join('; ')}`
  );
});
