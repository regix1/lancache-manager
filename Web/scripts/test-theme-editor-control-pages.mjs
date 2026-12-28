import assert from 'node:assert/strict';
import test from 'node:test';
import {
  bindLifted,
  compileToUrl,
  importsOf,
  liftConstArrow,
  locales,
  moduleUrl
} from './transpile-module.mjs';

/**
 * The theme editor page filter must offer `buttonBg` and `buttonText` on every page that paints
 * main buttons or segmented controls (including `clients`, `authenticate`, and `charts`), offer
 * `buttonHover` on every page with main buttons (including `authenticate`, excluding `clients` and
 * `charts`), give `checkboxBorder`, `sliderThumb`, and `sliderTrack` the same pages as their
 * sibling checkbox and slider keys, list `textPlaceholder`, `inputBg`, `inputBorder`, and
 * `inputFocus` under at least one page of the page filter, and describe primary buttons and picked
 * button-background controls accurately in both English and Chinese.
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
const visibleKeysOn = (pageName) =>
  filterByPage(colorGroups, pageName).flatMap((group) => group.colors.map((color) => color.key));

test('theme editor page filter offers button, checkbox, and slider colors on the right pages', () => {
  const failures = [];
  const expectPages = (key, expected) => {
    const actual = filterPages.filter((pageName) => visibleKeysOn(pageName).includes(key));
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

test('theme editor page filter and descriptions match buttonBg and input colors', () => {
  assert.ok(filterPages.length > 0, 'expected at least one non-all page in pageDefinitions');
  assert.ok(allColors.length > 0, 'expected at least one color in colorGroups');

  const buttonText = allColors.find((color) => color.key === 'buttonText');
  assert.ok(buttonText && buttonText.pages?.length > 0, 'expected buttonText with pages');

  const failures = [];

  const requiredButtonBgPages = [...new Set([...(buttonText.pages ?? []), 'clients'])];
  for (const pageName of requiredButtonBgPages) {
    if (!visibleKeysOn(pageName).includes('buttonBg')) {
      failures.push(`page filter "${pageName}" omits buttonBg`);
    }
  }

  for (const inputKey of ['textPlaceholder', 'inputBg', 'inputBorder', 'inputFocus']) {
    const appearsOn = filterPages.filter((pageName) => visibleKeysOn(pageName).includes(inputKey));
    if (appearsOn.length === 0) {
      failures.push(`color "${inputKey}" appears on no page in the theme editor page filter`);
    }
  }

  const localeChecks = [
    {
      locale: 'en',
      wrongPrimaryButton: 'Primary buttons',
      parts: [
        { label: 'segments', pattern: /segment/i },
        { label: 'days or dates', pattern: /day|date/i },
        { label: 'count badges', pattern: /badge/i }
      ]
    },
    {
      locale: 'zh',
      wrongPrimaryButton: '主要按钮',
      parts: [
        { label: 'segments', pattern: /分段|选项/ },
        { label: 'days or dates', pattern: /日期|天|日/ },
        { label: 'count badges', pattern: /徽章|角标/ }
      ]
    }
  ];

  for (const check of localeChecks) {
    const colors = locales[check.locale].modals.theme.colors;
    const primaryAffects = colors.primaryColor.affects;
    const buttonBgAffects = colors.buttonBg.affects;

    if (primaryAffects.includes(check.wrongPrimaryButton)) {
      failures.push(
        `${check.locale} primaryColor.affects still lists "${check.wrongPrimaryButton}": ${JSON.stringify(primaryAffects)}`
      );
    }

    for (const part of check.parts) {
      if (!buttonBgAffects.some((item) => part.pattern.test(item))) {
        failures.push(
          `${check.locale} buttonBg.affects does not mention ${part.label}: ${JSON.stringify(buttonBgAffects)}`
        );
      }
    }
  }

  assert.deepEqual(failures, []);
});
