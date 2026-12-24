import assert from 'node:assert/strict';
import test from 'node:test';
import { bareAnswer, reply } from './sign-out-auth-service.mjs';
import { customTheme, themePage, withBrowserGlobals } from './theme-page.mjs';

// The server knows a theme by its file name. A file whose own id differs, such as a browser's
// "mine (1).toml" or a name cut to 50 characters, must be listed, applied and restored by the
// server's id.

/** A theme page whose server holds `files`, each text under its file name. */
const pageWithFiles = async (files) => {
  globalThis.window = new EventTarget();
  const page = await themePage();
  globalThis.fetch = async (url) => {
    const id = String(url).split('/themes/')[1];
    if (id === undefined) {
      return reply(
        200,
        Object.keys(files).map((name) => ({ id: name, format: 'toml' }))
      );
    }
    return files[id] ? reply(200, files[id]) : bareAnswer(404);
  };
  return page;
};

test('a theme whose file name differs from its own id is listed, applied and restored', () =>
  withBrowserGlobals(async () => {
    const { themeService, painted } = await pageWithFiles({ 'mine--1-': customTheme('mine') });

    const { themes } = await themeService.loadThemes();
    const listed = themes.find((theme) => theme.meta.name === 'mine');
    assert.equal(listed.meta.id, 'mine--1-');
    assert.equal(await themeService.setTheme(listed.meta.id), true);
    assert.equal(painted.at(-1), 'mine--1-');

    themeService.setOriginalThemeBeforePreview(listed.meta.id);
    themeService.setPreviewTheme('dark-default');
    await themeService.stopPreview();
    assert.equal(painted.at(-1), 'mine--1-');
  }));

test('two files with one inner id are both listed and none replaces a built-in theme', () =>
  withBrowserGlobals(async () => {
    const { themeService } = await pageWithFiles({
      one: customTheme('dark-default'),
      two: customTheme('dark-default')
    });

    const { themes } = await themeService.loadThemes();
    const ids = themes.map((theme) => theme.meta.id);
    assert.ok(ids.includes('one') && ids.includes('two'));
    assert.equal(ids.filter((id) => id === 'dark-default').length, 1);
  }));
