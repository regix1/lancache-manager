import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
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
const DEV_COMMIT = 'a05e93b1234567890abcdef1234567890abcdef1';
const t = appTranslator.getFixedT('en');

const releaseResponse = (newerVersion) => ({
  version: '1.10.7',
  channel: 'latest',
  commit: null,
  newerVersion,
  newerCommit: null
});

const ModalStub = ({ children }) => React.createElement('license-modal', null, children);

const linksIn = (tree) =>
  elementsIn(tree)
    .filter((node) => node.type === 'a')
    .map((node) => ({
      href: node.props?.href,
      text: textsIn(node).join('').trim()
    }));

const footerLinksIn = (tree) => {
  const results = [];
  const walk = (node) => {
    if (!node) return;
    if (Array.isArray(node)) {
      node.forEach(walk);
      return;
    }
    if (typeof node !== 'object') return;
    if (node.type === ModalStub) return;
    if (node.type === 'a') {
      results.push({ href: node.props?.href, text: textsIn(node).join('').trim() });
      return;
    }
    walk(node.props?.children);
  };
  walk(tree);
  return results;
};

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
    Modal: ModalStub,
    Trans: ({ i18nKey }) => i18nKey,
    ApiService: {
      getVersionResponse: async () => {
        calls += 1;
        return current;
      }
    },
    MANAGER_REPO_URL: REPO_URL
  });

  try {
    const firstTree = draw({});
    const firstLinks = footerLinksIn(firstTree);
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
    const updatedTree = draw({});
    const updatedLinks = footerLinksIn(updatedTree);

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

test('footer dialog links point at the running release, dev commit, or repo fallback', () => {
  const cases = [
    {
      name: 'release',
      version: releaseResponse(null),
      licenseHref: `${REPO_URL}/blob/v1.10.7/LICENSE`,
      sourceHref: `${REPO_URL}/tree/v1.10.7`,
      noticesHref: `${REPO_URL}/blob/v1.10.7/THIRD-PARTY-NOTICES.txt`
    },
    {
      name: 'dev',
      version: {
        version: '1.10.7',
        channel: 'dev',
        commit: DEV_COMMIT,
        newerVersion: null,
        newerCommit: null
      },
      licenseHref: `${REPO_URL}/blob/${DEV_COMMIT}/LICENSE`,
      sourceHref: `${REPO_URL}/tree/${DEV_COMMIT}`,
      noticesHref: `${REPO_URL}/blob/${DEV_COMMIT}/THIRD-PARTY-NOTICES.txt`
    },
    {
      name: 'null',
      version: null,
      licenseHref: `${REPO_URL}/blob/HEAD/LICENSE`,
      sourceHref: REPO_URL,
      noticesHref: `${REPO_URL}/blob/HEAD/THIRD-PARTY-NOTICES.txt`
    }
  ];

  for (const item of cases) {
    const footer = mount('src/components/layout/Footer.tsx', 'Footer', {
      use: () => item.version,
      useTranslation: () => ({ t }),
      useSignalR: () => ({ isConnected: true }),
      Modal: ModalStub,
      Trans: ({ i18nKey }) => i18nKey,
      ApiService: {
        getVersionResponse: async () => item.version
      },
      MANAGER_REPO_URL: REPO_URL
    });
    try {
      const tree = footer.draw({});
      const modal = elementsIn(tree).find((node) => node.type === ModalStub);
      assert.ok(modal, `${item.name}: license dialog missing`);
      assert.deepEqual(linksIn(modal), [
        { href: item.licenseHref, text: t('footer.license') },
        { href: item.sourceHref, text: t('footer.sourceCode') },
        { href: item.noticesHref, text: t('footer.thirdPartyNotices') }
      ]);
    } finally {
      footer.unmount();
    }
  }
});
