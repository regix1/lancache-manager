import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import test from 'node:test';
import { pathToFileURL } from 'node:url';
import React from 'react';
import { hookStore, quietConsole, turns } from './component-hooks.mjs';
import { elementsIn, ofType, passThrough, withStubs } from './component-tree.mjs';
import { assertOk } from './failure-attempt.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { bareAnswer, reply } from './sign-out-auth-service.mjs';
import { customTheme, mountManager, themePage, withBrowserGlobals } from './theme-page.mjs';
import { compileToUrl, loadThemeService, make, MemoryStorage } from './transpile-module.mjs';

const IMPORTER = 'src/components/features/management/theme/CommunityThemeImporter.tsx';
const GITHUB_API = 'https://api.github.com/repos/regix1/lancache-manager/contents/community-themes';
const GITHUB_RAW =
  'https://raw.githubusercontent.com/regix1/lancache-manager/refs/heads/main/community-themes';

const require = createRequire(import.meta.url);

const themeServiceAliases = async () => ({
  './themeSchema': await compileToUrl('../src/services/themeSchema.ts'),
  toml: pathToFileURL(require.resolve('toml')).href
});

const makeTheme = (id, version, primaryColor, isCommunityTheme = false) => {
  const base = customTheme(id);
  return {
    ...base,
    meta: {
      ...base.meta,
      version,
      ...(isCommunityTheme ? { isCommunityTheme: true } : {})
    },
    colors: {
      ...base.colors,
      primaryColor
    }
  };
};

const listingResponse = (fileNames) =>
  new Response(
    JSON.stringify(
      fileNames.map((fileName) => ({
        name: fileName,
        type: 'file',
        path: `community-themes/${fileName}`,
        sha: 'abc',
        size: 128,
        download_url: `${GITHUB_RAW}/${fileName}`
      }))
    ),
    {
      status: 200,
      headers: { 'Content-Type': 'application/json', 'X-RateLimit-Remaining': '60' }
    }
  );

const tomlResponse = (content, version = 'v1') =>
  new Response(content, {
    status: 200,
    headers: { 'Content-Type': 'text/plain', 'X-Theme-Version': version }
  });

const menuItemLabeled = (tree, label) => {
  const menu = ofType(tree, 'SectionActionsMenu')[0];
  if (!menu) return null;
  const items = ofType(
    menu.props.children(() => undefined),
    'ActionMenuItem'
  );
  return items.find((item) => [item.props.children].flat().includes(label)) ?? null;
};

const buttonForTheme = (tree, themeName) => {
  const cards = elementsIn(tree).filter(
    (element) =>
      element.type === 'div' &&
      ofType(element, 'Button').length === 1 &&
      ofType(element, 'Tooltip').some((tooltip) => tooltip.props.content === themeName)
  );
  const smallest = cards.sort((a, b) => elementsIn(a).length - elementsIn(b).length)[0];
  return smallest ? ofType(smallest, 'Button')[0] : null;
};

const mountImporter = (themeService, { onThemeImported = () => undefined } = {}) => {
  const store = new MemoryStorage();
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

  let lastProps = null;
  const render = (propsOrThemes) => {
    const props = Array.isArray(propsOrThemes)
      ? {
          isAdmin: true,
          onThemeImported,
          installedThemes: propsOrThemes,
          autoCheckUpdates: true
        }
      : propsOrThemes;
    lastProps = props;
    return elementsIn(draw(() => Importer(props)));
  };
  const redraw = () => (lastProps ? render(lastProps) : []);

  return { render, redraw, unmount };
};

const settleManager = async (manager, cycles = 4) => {
  for (let step = 0; step < cycles; step += 1) {
    await turns(8);
    manager.drawn();
  }
};

test('installed community themes update automatically on page open in both arrival orders', async () => {
  await withBrowserGlobals(async () => {
    const aliases = await themeServiceAliases();
    const failures = [];

    for (const order of ['installed-before-catalog', 'catalog-before-installed']) {
      const themeService = await loadThemeService(aliases);
      const builtIns = themeService.getBuiltInThemes();
      const oldSage = makeTheme('sage-wood', '1.0.0', '#112233', true);
      const remoteSageToml = themeService.exportTheme(
        makeTheme('sage-wood', '2.4.6', '#00aa88', false)
      );
      const catalogGate = deferred();
      const uploaded = [];
      let installed = [...builtIns, oldSage];
      let importer = null;

      globalThis.window = new EventTarget();
      globalThis.fetch = async (url, options = {}) => {
        const target = String(url);
        if (target === GITHUB_API) return catalogGate.promise;
        if (target === `${GITHUB_RAW}/sage-wood.toml`) return tomlResponse(remoteSageToml);
        if (target === '/api/themes/upload' && (options.method ?? 'GET') === 'POST') {
          const file = options.body?.get('file');
          uploaded.push(file?.name ?? '<missing>');
          installed = [...builtIns, makeTheme('sage-wood', '2.4.6', '#00aa88', true)];
          return reply(200, { success: true, themeId: 'sage-wood', version: 'v2' });
        }
        return bareAnswer(404);
      };

      importer = mountImporter(themeService, {
        onThemeImported: () => {
          importer.render(installed);
        }
      });

      try {
        await quietConsole(async () => {
          importer.render([]);
          await turns(4);
          if (order === 'installed-before-catalog') {
            importer.render(installed);
            await turns(4);
            catalogGate.resolve(listingResponse(['sage-wood.toml']));
            await turns(12);
            importer.redraw();
            await turns(16);
          } else {
            catalogGate.resolve(listingResponse(['sage-wood.toml']));
            await turns(12);
            importer.redraw();
            await turns(4);
            importer.render(installed);
            await turns(12);
            importer.redraw();
            await turns(16);
          }
        });
      } finally {
        importer.unmount();
      }

      if (uploaded.length !== 1 || uploaded[0] !== 'sage-wood.toml') {
        failures.push(
          `${order}: expected automatic upload ["sage-wood.toml"] without clicking Refresh, got ${JSON.stringify(uploaded)}`
        );
      }
    }

    assert.deepEqual(failures, [], failures.join('; '));
  });
});

test('replacing or refreshing the active theme file repaints the page across upload, community update, and refresh', async () => {
  await withBrowserGlobals(async () => {
    const aliases = await themeServiceAliases();
    const failures = [];

    {
      const page = await themePage(aliases);
      const oldOcean = makeTheme('ocean', '1.0.0', '#001122', false);
      const newOceanToml = page.themeService.exportTheme(
        makeTheme('ocean', '2.0.0', '#ff0088', false)
      );
      assert.equal(
        page.themeService.parseStoredTheme(newOceanToml, 'ocean')?.colors.primaryColor,
        '#ff0088',
        'exported ocean theme fixture must round-trip #ff0088'
      );
      let servedToml = page.themeService.exportTheme(oldOcean);
      let servedVersion = 'v1';
      let uploads = 0;
      page.themeService.currentTheme = oldOcean;
      const loadThemesFromService = page.themeService.loadThemes.bind(page.themeService);

      globalThis.fetch = async (url, options = {}) => {
        const pathname = new URL(String(url), 'http://localhost').pathname;
        if (pathname === '/api/themes/upload' && (options.method ?? 'GET') === 'POST') {
          uploads += 1;
          servedToml = newOceanToml;
          servedVersion = 'v2';
          globalThis.window.dispatchEvent(new CustomEvent('themes-changed'));
          return reply(200, {
            success: true,
            themeId: 'ocean',
            message: 'Theme uploaded successfully',
            version: 'v2'
          });
        }
        if (pathname === '/api/themes') {
          return reply(200, [{ id: 'ocean', name: 'ocean', format: 'toml' }]);
        }
        if (pathname === '/api/themes/ocean') return tomlResponse(servedToml, servedVersion);
        return bareAnswer(404);
      };

      const manager = mountManager({
        page,
        themes: () => [],
        selectedTheme: 'ocean',
        onLoadThemes: () => loadThemesFromService()
      });
      page.themeService.setupPreferenceListeners();

      try {
        await quietConsole(async () => {
          manager.drawn();
          await settleManager(manager, 2);
          const input = manager
            .drawn()
            .find((element) => element.type === 'input' && element.props.type === 'file');
          assert.ok(input, 'ThemeManager must draw a file upload input');
          input.props.onChange({
            target: { files: [new File([newOceanToml], 'ocean.toml', { type: 'text/plain' })] }
          });
          await settleManager(manager, 4);
        });
      } finally {
        manager.unmount();
      }

      assert.equal(uploads, 1, 'own upload must send POST /api/themes/upload once');
      const primaryColor = page.themeService.currentTheme?.colors?.primaryColor;
      if (primaryColor !== '#ff0088') {
        failures.push(`own upload: active theme ocean stayed ${primaryColor} instead of #ff0088`);
      }
    }

    {
      const page = await themePage(aliases);
      const oldSage = makeTheme('sage-wood', '1.0.0', '#112233', true);
      const remoteSageToml = page.themeService.exportTheme(
        makeTheme('sage-wood', '2.4.6', '#00aa88', false)
      );
      assert.equal(
        page.themeService.parseStoredTheme(remoteSageToml, 'sage-wood')?.colors.primaryColor,
        '#00aa88',
        'exported sage-wood theme fixture must round-trip #00aa88'
      );
      let servedToml = page.themeService.exportTheme(oldSage);
      let servedVersion = 'v1';
      let serveCatalog = false;
      let uploads = 0;
      page.themeService.currentTheme = oldSage;
      const loadThemesFromService = page.themeService.loadThemes.bind(page.themeService);

      globalThis.fetch = async (url, options = {}) => {
        const target = String(url);
        if (target === GITHUB_API) {
          return listingResponse(serveCatalog ? ['sage-wood.toml'] : []);
        }
        if (target === `${GITHUB_RAW}/sage-wood.toml`) return tomlResponse(remoteSageToml);
        const pathname = new URL(target, 'http://localhost').pathname;
        if (pathname === '/api/themes/upload' && (options.method ?? 'GET') === 'POST') {
          uploads += 1;
          const file = options.body?.get('file');
          servedToml = await file.text();
          servedVersion = 'v2';
          globalThis.window.dispatchEvent(new CustomEvent('themes-changed'));
          return reply(200, {
            success: true,
            themeId: 'sage-wood',
            message: 'Theme uploaded successfully',
            version: 'v2'
          });
        }
        if (pathname === '/api/themes') {
          return reply(200, [{ id: 'sage-wood', name: 'sage-wood', format: 'toml' }]);
        }
        if (pathname === '/api/themes/sage-wood') return tomlResponse(servedToml, servedVersion);
        return bareAnswer(404);
      };

      const manager = mountManager({
        page,
        themes: () => [],
        selectedTheme: 'sage-wood',
        onLoadThemes: () => loadThemesFromService()
      });
      page.themeService.setupPreferenceListeners();
      const importer = mountImporter(page.themeService);
      const importerProps = () => ofType(manager.drawn(), 'CommunityThemeImporter')[0].props;

      try {
        await quietConsole(async () => {
          manager.drawn();
          await settleManager(manager, 2);
          let importerTree = importer.render(importerProps());
          await turns(12);
          importerTree = importer.render(importerProps());

          serveCatalog = true;
          const refresh = menuItemLabeled(importerTree, 'management.themes.community.refresh');
          assert.ok(refresh, 'CommunityThemeImporter must expose a Refresh menu item');
          refresh.props.onClick();
          await turns(20);
          importer.render(importerProps());
          await turns(20);
          await settleManager(manager, 3);
          importer.render(importerProps());
          await settleManager(manager, 2);
        });
      } finally {
        importer.unmount();
        manager.unmount();
      }

      assert.equal(uploads, 1, 'community update must send POST /api/themes/upload once');
      const primaryColor = page.themeService.currentTheme?.colors?.primaryColor;
      if (primaryColor !== '#00aa88') {
        failures.push(
          `community update: active theme sage-wood stayed ${primaryColor} instead of #00aa88`
        );
      }
    }

    {
      const page = await themePage(aliases);
      const oldOcean = makeTheme('ocean', '1.0.0', '#001122', false);
      const newOceanToml = page.themeService.exportTheme(
        makeTheme('ocean', '2.0.0', '#22cc66', false)
      );
      assert.equal(
        page.themeService.parseStoredTheme(newOceanToml, 'ocean')?.colors.primaryColor,
        '#22cc66',
        'exported ocean refresh fixture must round-trip #22cc66'
      );
      let servedToml = page.themeService.exportTheme(oldOcean);
      let servedVersion = 'v1';
      page.themeService.currentTheme = oldOcean;
      const loadThemesFromService = page.themeService.loadThemes.bind(page.themeService);

      globalThis.fetch = async (url) => {
        const pathname = new URL(String(url), 'http://localhost').pathname;
        if (pathname === '/api/themes') {
          return reply(200, [{ id: 'ocean', name: 'ocean', format: 'toml' }]);
        }
        if (pathname === '/api/themes/ocean') return tomlResponse(servedToml, servedVersion);
        return bareAnswer(404);
      };

      const manager = mountManager({
        page,
        themes: () => [],
        selectedTheme: 'ocean',
        onLoadThemes: () => loadThemesFromService()
      });

      try {
        await quietConsole(async () => {
          manager.drawn();
          await settleManager(manager, 2);
          servedToml = newOceanToml;
          servedVersion = 'v2';
          const refresh = menuItemLabeled(manager.drawn(), 'management.themes.refreshThemes');
          assert.ok(refresh, 'ThemeManager must expose a Refresh themes menu item');
          refresh.props.onClick();
          await settleManager(manager, 4);
        });
      } finally {
        manager.unmount();
      }

      const primaryColor = page.themeService.currentTheme?.colors?.primaryColor;
      if (primaryColor !== '#22cc66') {
        failures.push(
          `refresh themes: active theme ocean stayed ${primaryColor} instead of #22cc66`
        );
      }
    }

    assert.deepEqual(failures, [], failures.join('; '));
  });
});

test('deleting an imported community theme lets it be imported again without reloading', async () => {
  await withBrowserGlobals(async () => {
    const themeService = await loadThemeService(await themeServiceAliases());
    const builtIns = themeService.getBuiltInThemes();
    const remoteFiles = new Map([
      [
        'charcoal-brown.toml',
        themeService.exportTheme(makeTheme('charcoal-brown', '3.4.5', '#776655', false))
      ],
      [
        'lancache-unofficial.toml',
        themeService.exportTheme(makeTheme('lancache-unofficial', '2.4.5', '#4488cc', false))
      ],
      [
        'sage-wood.toml',
        themeService.exportTheme(makeTheme('sage-wood', '2.4.6', '#00aa88', false))
      ]
    ]);
    const installedSage = makeTheme('sage-wood', '2.4.6', '#00aa88', true);
    const uploaded = [];
    const failures = [];

    globalThis.window = new EventTarget();
    globalThis.fetch = async (url, options = {}) => {
      const target = String(url);
      if (target === GITHUB_API) return listingResponse([...remoteFiles.keys()]);
      if (target.startsWith(`${GITHUB_RAW}/`)) {
        const fileName = target.slice(GITHUB_RAW.length + 1);
        return remoteFiles.has(fileName)
          ? tomlResponse(remoteFiles.get(fileName))
          : bareAnswer(404);
      }
      if (target === '/api/themes/upload' && (options.method ?? 'GET') === 'POST') {
        const file = options.body?.get('file');
        const name = file?.name ?? '<missing>';
        uploaded.push(name);
        return reply(200, { success: true, themeId: name.replace('.toml', ''), version: 'v1' });
      }
      return bareAnswer(404);
    };

    const importer = mountImporter(themeService);

    try {
      let reimportButton = null;
      await quietConsole(async () => {
        importer.render(builtIns);
        await turns(20);
        let tree = importer.render(builtIns);
        const firstImport = buttonForTheme(tree, 'sage-wood');
        assert.ok(firstImport, 'sage-wood Import button must exist before import');
        firstImport.props.onClick();
        await turns(16);

        importer.render([...builtIns, installedSage]);
        await turns(4);

        tree = importer.render(builtIns);
        const afterDeleteHidden = buttonForTheme(tree, 'sage-wood');
        if (!afterDeleteHidden) {
          failures.push('after delete with Show imported off, sage-wood stayed hidden');
        } else {
          const hiddenLabel = [afterDeleteHidden.props.children].flat().join('');
          if (
            hiddenLabel !== 'management.themes.community.import' ||
            afterDeleteHidden.props.disabled !== false
          ) {
            failures.push(
              `after delete with Show imported off, sage-wood button was ${hiddenLabel} (disabled=${afterDeleteHidden.props.disabled})`
            );
          }
        }

        const showImported = menuItemLabeled(tree, 'management.themes.community.showImported');
        assert.ok(showImported, 'Show imported menu item must exist');
        showImported.props.onClick();
        await turns(4);

        tree = importer.render(builtIns);
        const afterDeleteShown = buttonForTheme(tree, 'sage-wood');
        if (!afterDeleteShown) {
          failures.push('after delete with Show imported on, sage-wood button was missing');
        } else {
          const shownLabel = [afterDeleteShown.props.children].flat().join('');
          if (
            shownLabel !== 'management.themes.community.import' ||
            afterDeleteShown.props.disabled !== false
          ) {
            failures.push(
              `after delete with Show imported on, sage-wood button was ${shownLabel} (disabled=${afterDeleteShown.props.disabled})`
            );
          } else {
            reimportButton = afterDeleteShown;
          }
        }

        if (reimportButton) {
          reimportButton.props.onClick();
          await turns(16);
        }
      });
    } finally {
      importer.unmount();
    }

    assert.deepEqual(failures, [], failures.join('; '));
    assert.deepEqual(
      uploaded,
      ['sage-wood.toml', 'sage-wood.toml'],
      `expected sage-wood.toml to be imported again after deletion, got ${JSON.stringify(uploaded)}`
    );
  });
});
