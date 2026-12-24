import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import test from 'node:test';
import { pathToFileURL } from 'node:url';
import { loadThemeService, moduleUrl } from './transpile-module.mjs';

// Every text a person can type into a theme has to come back from the file the page stores,
// or the theme is saved and never shows.

const require = createRequire(import.meta.url);

const TEXTS = ['My "Blue"', 'C:\\new\\theme', 'two\nlines', '深海蓝色', '"""', 'ends in \\'];
const COLORS = {
  primaryColor: '#00ffcc',
  bgPrimary: '#101018',
  textPrimary: '#ffffff',
  bgSecondary: '#181824'
};

test('a theme is read back from its file with the texts that were typed', async () => {
  const themeService = await loadThemeService({
    toml: pathToFileURL(require.resolve('toml')).href,
    './themeSchema': moduleUrl(
      `export const parseThemeColors = (colors) => colors;
       export const hexToRgba = () => '';
       export const readableTextColor = () => '';
       export const indicatorColor = () => '';`
    )
  });
  const wrong = [];
  for (const text of TEXTS) {
    const file = themeService.exportTheme({
      meta: { id: text, name: text, description: text, author: text, version: text, basedOn: text },
      colors: { ...COLORS, borderPrimary: text },
      css: { content: `.a::before { content: '${text}'; }` }
    });
    const read = themeService.parseTomlTheme(file);
    const same =
      read !== null &&
      ['id', 'name', 'description', 'author', 'version', 'basedOn'].every(
        (key) => read.meta[key] === text
      ) &&
      read.colors.borderPrimary === text &&
      read.css.content === `.a::before { content: '${text}'; }\n`;
    if (!same) wrong.push(text);
  }
  assert.deepEqual(wrong, [], 'these texts do not come back from the theme file');
});
