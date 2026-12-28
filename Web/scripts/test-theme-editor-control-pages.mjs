import assert from 'node:assert/strict';
import test from 'node:test';
import {
  bindLifted,
  compileToUrl,
  importsOf,
  liftConstArrow,
  moduleUrl
} from './transpile-module.mjs';

/**
 * The theme editor page filter must offer `buttonBg` and `buttonText` on every page that paints
 * main buttons or segmented controls (including `clients`, `authenticate`, and `charts`), offer
 * `buttonHover` on every page with main buttons (including `authenticate`, excluding `clients` and
 * `charts`), and give `checkboxBorder`, `sliderThumb`, and `sliderTrack` the same pages as their
 * sibling checkbox and slider keys.
 */

const CONSTANTS_RELATIVE = 'src/components/features/management/theme/constants.ts';
const EDITOR_FORM = 'src/components/features/management/theme/ThemeEditorForm.tsx';

const iconStubUrl = moduleUrl(
  importsOf(CONSTANTS_RELATIVE)
    .filter((entry) => entry.from === 'lucide-react')
    .map((entry) => `export const ${entry.exported} = () => null;`)
    .join('\n')
);
const { colorGroups, pageDefinitions } = await import(
  await compileToUrl(`../${CONSTANTS_RELATIVE}`, { 'lucide-react': iconStubUrl })
);
const filterByPage = bindLifted(liftConstArrow(EDITOR_FORM, 'filterByPage'), {});

const allColors = colorGroups.flatMap((group) => group.colors);
const filterPages = pageDefinitions.map((page) => page.name).filter((name) => name !== 'all');

test('theme editor page filter offers button, checkbox, and slider colors on the right pages', () => {
  const failures = [];
  const expectPages = (key, expected) => {
    const actual = filterPages.filter((pageName) =>
      filterByPage(colorGroups, pageName)
        .flatMap((group) => group.colors.map((color) => color.key))
        .includes(key)
    );
    if (JSON.stringify(actual) !== JSON.stringify(expected)) {
      failures.push(`${key}: expected ${JSON.stringify(expected)}, got ${JSON.stringify(actual)}`);
    }
  };

  expectPages('buttonBg', [
    'dashboard',
    'downloads',
    'clients',
    'authenticate',
    'users',
    'events',
    'prefill',
    'management',
    'charts'
  ]);
  expectPages('buttonText', [
    'dashboard',
    'downloads',
    'clients',
    'authenticate',
    'users',
    'events',
    'prefill',
    'management',
    'charts'
  ]);
  expectPages('buttonHover', [
    'dashboard',
    'downloads',
    'authenticate',
    'users',
    'events',
    'prefill',
    'management'
  ]);

  const checkboxBg = allColors.find((color) => color.key === 'checkboxBg');
  assert.ok(checkboxBg?.pages?.length, 'expected checkboxBg with pages');
  expectPages('checkboxBorder', checkboxBg.pages);

  const sliderAccent = allColors.find((color) => color.key === 'sliderAccent');
  assert.ok(sliderAccent?.pages?.length, 'expected sliderAccent with pages');
  expectPages('sliderThumb', sliderAccent.pages);
  expectPages('sliderTrack', sliderAccent.pages);

  assert.deepEqual(failures, []);
});
