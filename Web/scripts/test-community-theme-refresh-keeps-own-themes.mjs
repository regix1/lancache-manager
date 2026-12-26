import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import test from 'node:test';
import { pathToFileURL } from 'node:url';
import React from 'react';
import { hookStore, quietConsole, turns } from './component-hooks.mjs';
import { elementsIn, passThrough, withStubs } from './component-tree.mjs';
import { assertOk } from './failure-attempt.mjs';
import { bareAnswer, reply } from './sign-out-auth-service.mjs';
import { withBrowserGlobals } from './theme-page.mjs';
import { compileToUrl, loadThemeService, make, MemoryStorage } from './transpile-module.mjs';

// Refresh in CommunityThemeImporter must update only installed themes marked with
// isCommunityTheme: true and leave a user's own theme with the same id untouched.

const IMPORTER = 'src/components/features/management/theme/CommunityThemeImporter.tsx';
const GITHUB_API = 'https://api.github.com/repos/regix1/lancache-manager/contents/community-themes';
const GITHUB_RAW =
  'https://raw.githubusercontent.com/regix1/lancache-manager/refs/heads/main/community-themes';

const require = createRequire(import.meta.url);

const communityToml = (id, name, version) =>
  `[meta]\nname = "${name}"\nid = "${id}"\nversion = "${version}"\nisDark = true\n\n` +
  '[colors]\nprimaryColor = "#00aa88"\nbgPrimary = "#101018"\ntextPrimary = "#f0f0f0"\nbgSecondary = "#181824"\n';

const installedTheme = (id, name, version, isCommunityTheme) => ({
  meta: {
    id,
    name,
    version,
    isDark: true,
    ...(isCommunityTheme !== undefined ? { isCommunityTheme } : {})
  },
  colors: {
    primaryColor: '#112233',
    bgPrimary: '#101018',
    textPrimary: '#f0f0f0',
    bgSecondary: '#181824'
  }
});

const refreshItemIn = (tree) => {
  const menu = elementsIn(tree).find((el) => el.type?.name === 'SectionActionsMenu');
  if (!menu) return null;
  return elementsIn(menu.props.children(() => undefined)).find(
    (el) =>
      el.type?.name === 'ActionMenuItem' &&
      el.props.children === 'management.themes.community.refresh'
  );
};

test('refreshing community themes does not overwrite a user theme sharing a community theme id', async () => {
  await withBrowserGlobals(async () => {
    const store = new MemoryStorage();
    const themeService = await loadThemeService({
      './themeSchema': await compileToUrl('../src/services/themeSchema.ts'),
      toml: pathToFileURL(require.resolve('toml')).href
    });

    const remoteThemes = [
      {
        fileName: 'charcoal-brown.toml',
        content: communityToml('charcoal-brown', 'Timber & Stone', '3.4.5')
      },
      {
        fileName: 'lancache-unofficial.toml',
        content: communityToml('lancache-unofficial', 'LANCache Unofficial', '2.4.5')
      },
      {
        fileName: 'sage-wood.toml',
        content: communityToml('sage-wood', 'Sage & Wood', '2.4.6')
      }
    ];

    const uploadedFiles = [];
    let serveCatalog = false;
    globalThis.window = new EventTarget();
    globalThis.fetch = async (url, options = {}) => {
      const target = String(url);
      if (target === GITHUB_API) {
        if (!serveCatalog) {
          return new Response(JSON.stringify([]), {
            status: 200,
            headers: { 'Content-Type': 'application/json', 'X-RateLimit-Remaining': '60' }
          });
        }
        const listing = remoteThemes.map((entry) => ({
          name: entry.fileName,
          type: 'file',
          path: `community-themes/${entry.fileName}`,
          sha: 'abc',
          size: entry.content.length,
          download_url: `${GITHUB_RAW}/${entry.fileName}`
        }));
        return new Response(JSON.stringify(listing), {
          status: 200,
          headers: { 'Content-Type': 'application/json', 'X-RateLimit-Remaining': '60' }
        });
      }
      if (target.startsWith(`${GITHUB_RAW}/`)) {
        const fileName = target.slice(GITHUB_RAW.length + 1);
        const match = remoteThemes.find((entry) => entry.fileName === fileName);
        if (!match) return bareAnswer(404);
        return new Response(match.content, {
          status: 200,
          headers: { 'Content-Type': 'text/plain' }
        });
      }
      if (target === '/api/themes/upload' && (options.method ?? 'GET') === 'POST') {
        const file = options.body?.get('file');
        uploadedFiles.push(file?.name ?? '<missing>');
        return reply(200, { success: true, version: 'v2' });
      }
      return bareAnswer(404);
    };

    const { hooks, draw, unmount } = hookStore();
    const Importer = make(
      IMPORTER,
      'CommunityThemeImporter',
      withStubs(IMPORTER, {
        React: { ...React, ...hooks },
        ...hooks,
        AccordionSection: ({ children, badge }) =>
          React.createElement(React.Fragment, null, badge, children),
        SectionHeaderActions: passThrough,
        useTranslation: () => ({ t: (key) => key }),
        useErrorHandler: () => ({ notifyError: () => undefined }),
        useAccordionGroupItem: () => undefined,
        themeService,
        ApiService: { getFetchOptions: (options) => options },
        API_BASE: '/api',
        assertOk,
        APP_EVENTS: { SHOW_TOAST: 'show-toast' },
        MANAGER_REPO_URL: 'https://github.com/regix1/lancache-manager',
        storage: {
          getItem: (key) => store.getItem(key),
          setItem: (key, value) => store.setItem(key, value),
          removeItem: (key) => store.removeItem(key)
        },
        getErrorMessage: (error) => (error instanceof Error ? error.message : String(error)),
        isUnansweredError: () => false,
        uploadBody: make('src/components/features/management/theme/uploadBody.ts', 'uploadBody', {})
      })
    );

    try {
      const renderWith = (installedThemes) =>
        elementsIn(
          draw(() =>
            Importer({
              isAdmin: true,
              onThemeImported: () => undefined,
              installedThemes,
              autoCheckUpdates: true
            })
          )
        );

      await quietConsole(async () => {
        renderWith([]);
        await turns(6);
      });

      const installed = [
        installedTheme('charcoal-brown', 'Charcoal Brown', '1.0.0', undefined),
        installedTheme('lancache-unofficial', 'LANCache Unofficial', '1.0.0', false),
        installedTheme('sage-wood', 'Sage & Wood', '1.0.0', true)
      ];
      serveCatalog = true;
      const tree = renderWith(installed);
      const refresh = refreshItemIn(tree);
      assert.ok(refresh, 'Refresh action must exist in CommunityThemeImporter');

      await quietConsole(async () => {
        refresh.props.onClick();
        await turns(12);
        renderWith(installed);
        await turns(12);
      });
    } finally {
      unmount();
    }

    assert.equal(
      uploadedFiles.includes('charcoal-brown.toml'),
      false,
      `Refresh overwrote user theme charcoal-brown.toml (uploaded: ${JSON.stringify(uploadedFiles)})`
    );
    assert.equal(
      uploadedFiles.includes('lancache-unofficial.toml'),
      false,
      `Refresh overwrote user theme lancache-unofficial.toml (uploaded: ${JSON.stringify(uploadedFiles)})`
    );
    assert.equal(
      uploadedFiles.includes('sage-wood.toml'),
      true,
      `Refresh did not update installed community theme sage-wood.toml (uploaded: ${JSON.stringify(uploadedFiles)})`
    );
  });
});
