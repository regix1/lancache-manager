import assert from 'node:assert/strict';
import test from 'node:test';
import { customTheme, themePage, withBrowserGlobals } from './theme-page.mjs';
import { bindLifted, compileTree, declaredValue, liftConstArrow } from './transpile-module.mjs';

/**
 * A theme file can hold settings the editor has no field for. An edit writes the whole file again,
 * so a setting the edit does not carry over is gone from the file for good.
 */

const MANAGER = 'src/components/features/management/theme/ThemeManager.tsx';

test('an edit keeps the settings of the theme file that the editor does not show', async () => {
  const { toTheme } = await import(
    await compileTree('../src/components/modals/theme/constants.ts')
  );
  const themeFromEdit = bindLifted(liftConstArrow(MANAGER, 'themeFromEdit'), {
    toTheme,
    MAX_THEME_ID_LENGTH: declaredValue(MANAGER, 'MAX_THEME_ID_LENGTH'),
    COPY_SUFFIX: declaredValue(MANAGER, 'COPY_SUFFIX')
  });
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
