import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import test from 'node:test';
import { pathToFileURL } from 'node:url';
import { quietConsole, turns } from './component-hooks.mjs';
import { reply } from './sign-out-auth-service.mjs';
import {
  customTheme,
  dialogIn,
  mountManager,
  themePage,
  withBrowserGlobals
} from './theme-page.mjs';
import {
  bindLifted,
  compileToUrl,
  compileTree,
  declaredValue,
  liftConstArrow
} from './transpile-module.mjs';

/**
 * A theme file can hold settings the editor has no field for. An edit writes the whole file again,
 * so a setting the edit does not carry over is gone from the file for good. The custom CSS comes
 * back from the file as it was typed, however often the theme is saved; those cases read and write
 * the file with the app's own TOML package.
 */

const MANAGER = 'src/components/features/management/theme/ThemeManager.tsx';
const require = createRequire(import.meta.url);

const { toTheme } = await import(await compileTree('../src/components/modals/theme/constants.ts'));
const themeFromEdit = bindLifted(liftConstArrow(MANAGER, 'themeFromEdit'), {
  toTheme,
  MAX_THEME_ID_LENGTH: declaredValue(MANAGER, 'MAX_THEME_ID_LENGTH'),
  COPY_SUFFIX: declaredValue(MANAGER, 'COPY_SUFFIX')
});

test('an edit stays in the file it was read from, and the copy of a community theme is a new file', () => {
  const stored = { ...customTheme('MyTheme'), fileName: 'My Theme.toml' };
  const values = { ...stored.colors, name: 'Renamed', isDark: true };
  assert.equal(themeFromEdit(stored, values).fileName, 'My Theme.toml');
  const community = { ...stored, meta: { ...stored.meta, isCommunityTheme: true } };
  assert.equal(themeFromEdit(community, values).fileName, undefined);
});

/**
 * Management > Themes with the theme `mine` stored with `css` as its custom CSS. `open` opens its
 * editor and returns the custom CSS in the form, `save` types `typed` there, when given, and saves,
 * and `file` is the text the server holds. `held` keeps every later list read unanswered.
 */
const openMine = async (css) => {
  const page = await themePage({
    './themeSchema': await compileToUrl('../src/services/themeSchema.ts'),
    toml: pathToFileURL(require.resolve('toml')).href
  });
  const { themeService } = page;
  const server = {
    file: themeService.exportTheme({ ...customTheme('mine'), css: { content: css } }),
    held: false
  };
  let version = 1;
  const list = () => ({
    themes: [
      ...themeService.getBuiltInThemes(),
      { ...themeService.parseStoredTheme(server.file, 'mine'), fileVersion: `v${version}` }
    ],
    loadError: null
  });
  const manager = mountManager({
    page,
    themes: () => [],
    selectedTheme: 'dark-default',
    onLoadThemes: () => (server.held ? new Promise(() => undefined) : list())
  });
  globalThis.fetch = async (url, { body } = {}) => {
    assert.match(String(url), /\/themes\/upload$/);
    assert.equal(body.get('expectedVersion'), `v${version}`);
    server.file = await body.get('file').text();
    version += 1;
    return reply(200, { success: true, themeId: 'mine', version: `v${version}` });
  };
  manager.drawn();
  await turns(4);
  return {
    server,
    manager,
    themeService,
    open: () => {
      const { theme, onEdit } = manager.card('mine').props;
      onEdit(theme);
      return dialogIn(manager, 'EditThemeModal').editedTheme.customCSS;
    },
    save: async (typed) => {
      const form = dialogIn(manager, 'EditThemeModal');
      if (typed !== undefined) form.setEditedTheme({ ...form.editedTheme, customCSS: typed });
      const saving = dialogIn(manager, 'EditThemeModal').onSave();
      await turns(8);
      if (!server.held) await saving;
      manager.drawn();
    }
  };
};

test('three saves leave the custom CSS as it was typed, with an empty line at its end or without', async () => {
  await withBrowserGlobals(async () => {
    for (const typed of ['a{}', 'a{}\n', 'a{}\n\nb{}', 'a{}\n\n']) {
      for (const held of [false, true]) {
        await quietConsole(async () => {
          const label = `${JSON.stringify(typed)}${held ? ' while the list is read again' : ''}`;
          const mine = await openMine('old{}');
          assert.equal(mine.open(), 'old{}');
          await mine.save(typed);
          const file = mine.server.file;
          mine.server.held = held;
          for (const save of ['second', 'third']) {
            assert.equal(mine.open(), typed, `${label}: the form before the ${save} save`);
            await mine.save();
            assert.equal(mine.server.file, file, `${label}: the file after the ${save} save`);
          }
          assert.equal(mine.open(), typed, `${label}: the form after the third save`);
          mine.manager.unmount();
        });
      }
    }
  });
});

test('a downloaded theme file is the stored one', async () => {
  await withBrowserGlobals(async () => {
    const { server, manager, themeService, open, save } = await openMine('old{}');
    // A save writes every color into the file, as the download does.
    open();
    await save('a{}');
    const downloads = [];
    const exportTheme = bindLifted(liftConstArrow(MANAGER, 'handleExportTheme'), {
      typedCss: bindLifted(liftConstArrow(MANAGER, 'typedCss'), {}),
      themeService,
      downloadTextFile: (text) => downloads.push(text)
    });
    exportTheme(manager.card('mine').props.theme);
    exportTheme(customTheme('plain'));
    assert.deepEqual(downloads, [server.file, themeService.exportTheme(customTheme('plain'))]);
    manager.unmount();
  });
});

test('an edit keeps the settings of the theme file that the editor does not show', async () => {
  const stored = customTheme('nord-custom');
  Object.assign(stored.meta, {
    isCommunityTheme: false,
    basedOn: 'Nord',
    sharpCorners: true,
    disableFocusOutlines: true,
    disableTooltips: true
  });
  const edited = themeFromEdit(stored, { ...stored.colors, name: 'Renamed', isDark: false });

  await withBrowserGlobals(async () => {
    const { themeService } = await themePage();
    const meta = themeService.exportTheme(edited).split('\n\n')[0].split('\n');
    assert.deepEqual(meta.sort(), [
      '[meta]',
      'basedOn = "Nord"',
      'disableFocusOutlines = true',
      'disableTooltips = true',
      'id = "nord-custom"',
      'isCommunityTheme = false',
      'isDark = false',
      'name = "Renamed"',
      'sharpCorners = true'
    ]);
  });
});
