import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import test from 'node:test';
import { pathToFileURL } from 'node:url';
import { compileToUrl, loadThemeService } from './transpile-module.mjs';

// Exporting a theme whose name, author, or description contains a double quote must produce TOML
// that parses back to the exact original values through the shipped toml parser.

const require = createRequire(import.meta.url);

const loadWithRealToml = async () =>
  loadThemeService({
    './themeSchema': await compileToUrl('../src/services/themeSchema.ts'),
    toml: pathToFileURL(require.resolve('toml')).href
  });

const buildTheme = (metaOverrides) => ({
  meta: {
    id: 'quoted-theme',
    name: 'Quoted Theme',
    version: '1.0.0',
    isDark: true,
    ...metaOverrides
  },
  colors: {
    primaryColor: '#00aa88',
    bgPrimary: '#101018',
    textPrimary: '#f0f0f0',
    bgSecondary: '#181824'
  }
});

test('exportTheme escapes double quotes in name, author, and description so parseTomlTheme reads them back', async () => {
  const service = await loadWithRealToml();
  const cases = [
    { field: 'name', value: 'Dark "Neon" Theme' },
    { field: 'author', value: 'Ada "Lovelace"' },
    { field: 'description', value: 'High "glow" palette' }
  ];

  const failures = [];
  for (const entry of cases) {
    const exported = service.exportTheme(buildTheme({ [entry.field]: entry.value }));
    const parsed = service.parseTomlTheme(exported);
    if (!parsed) {
      failures.push(
        `${entry.field} containing quotes failed to parse back: ${JSON.stringify(exported)}`
      );
      continue;
    }
    if (parsed.meta[entry.field] !== entry.value) {
      failures.push(
        `${entry.field} round-tripped as ${JSON.stringify(parsed.meta[entry.field])} instead of ${JSON.stringify(entry.value)}`
      );
    }
  }

  assert.deepEqual(failures, []);
});
