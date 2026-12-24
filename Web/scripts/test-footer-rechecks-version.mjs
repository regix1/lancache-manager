import assert from 'node:assert/strict';
import test from 'node:test';
import { mount, turns } from './component-hooks.mjs';
import { elementsIn, textsIn } from './component-tree.mjs';
import { appTranslator, declaredValue } from './transpile-module.mjs';

/**
 * The server checks GitHub for a newer release every 6 hours (`UpdateCheckService.cs`). A page
 * that stays open and connected without reloading or reconnecting must check `/api/version` again
 * every 6 hours and show the "Update available" link once the server reports a newer version.
 */

const SIX_HOURS_MS = 6 * 60 * 60 * 1000;
const REPO_URL = declaredValue('src/utils/constants.ts', 'MANAGER_REPO_URL');
const t = appTranslator.getFixedT('en');

const releaseResponse = (newerVersion) => ({
  version: '1.10.7',
  channel: 'latest',
  commit: null,
  newerVersion,
  newerCommit: null
});

const linksIn = (tree) =>
  elementsIn(tree)
    .filter((node) => node.type === 'a')
    .map((node) => ({
      href: node.props?.href,
      text: textsIn(node).join('').trim()
    }));

test('an open footer checks /api/version again every 6 hours and shows the update link without reconnecting', async (tContext) => {
  const originalWindow = globalThis.window;
  globalThis.window = globalThis;
  tContext.mock.timers.enable({ apis: ['setInterval', 'setTimeout', 'Date'] });

  const initial = releaseResponse(null);
  let current = initial;
  let calls = 0;
  const { draw, unmount } = mount('src/components/layout/Footer.tsx', 'Footer', {
    use: () => initial,
    useTranslation: () => ({ t }),
    useSignalR: () => ({ isConnected: true }),
    ApiService: {
      getVersionResponse: async () => {
        calls += 1;
        return current;
      }
    },
    MANAGER_REPO_URL: REPO_URL
  });

  try {
    const firstLinks = linksIn(draw({}));
    await turns(4);
    assert.equal(calls, 1, 'initial render must fetch /api/version once');
    assert.deepEqual(
      firstLinks,
      [
        {
          href: `${REPO_URL}/releases/tag/v1.10.7`,
          text: t('footer.versionNumber', { version: '1.10.7' })
        }
      ],
      'initial footer must not show an update link'
    );

    current = releaseResponse('1.10.8');
    tContext.mock.timers.tick(SIX_HOURS_MS);
    await turns(6);
    const updatedLinks = linksIn(draw({}));

    const expectedUpdate = {
      href: `${REPO_URL}/releases/tag/v1.10.8`,
      text: t('footer.updateAvailableVersion', { version: '1.10.8' })
    };
    assert.ok(
      calls >= 2,
      `open footer never fetched /api/version again after 6 hours without reconnecting (calls=${calls})`
    );
    assert.deepEqual(
      updatedLinks.find((link) => link.href === expectedUpdate.href),
      expectedUpdate,
      `open footer did not show the update link after 6 hours (links=${JSON.stringify(updatedLinks)})`
    );

    const callsBeforeUnmount = calls;
    unmount();
    tContext.mock.timers.tick(SIX_HOURS_MS);
    await turns(6);
    assert.equal(calls, callsBeforeUnmount, 'unmounted footer must stop checking /api/version');
  } finally {
    unmount();
    globalThis.window = originalWindow;
  }
});
