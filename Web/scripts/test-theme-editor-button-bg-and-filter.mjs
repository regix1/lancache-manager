import assert from 'node:assert/strict';
import test from 'node:test';
import {
  bindLifted,
  compileToUrl,
  liftConstArrow,
  locales,
  moduleUrl
} from './transpile-module.mjs';

/**
 * The theme editor must offer `buttonBg` under every page that draws `buttonText` plus `clients`
 * (which renders a segmented control), must list `textPlaceholder`, `inputBg`, `inputBorder`, and
 * `inputFocus` under at least one page of the page filter, and must describe primary buttons and
 * picked button-background controls accurately in both English and Chinese.
 */

const CONSTANTS_PATH = '../src/components/features/management/theme/constants.ts';
const EDITOR_FORM = 'src/components/features/management/theme/ThemeEditorForm.tsx';

const ICON_NAMES = [
  'Palette',
  'Type',
  'Layout',
  'Component',
  'Square',
  'AlertCircle',
  'Activity',
  'Gamepad2',
  'Brush',
  'Sparkles',
  'Home',
  'Download',
  'Users',
  'Key',
  'Settings',
  'BarChart3',
  'Layers',
  'CalendarDays',
  'Terminal'
];

const iconStubUrl = moduleUrl(
  ICON_NAMES.map((name) => `export const ${name} = () => null;`).join('\n')
);
const { colorGroups, pageDefinitions } = await import(
  await compileToUrl(CONSTANTS_PATH, { 'lucide-react': iconStubUrl })
);
const filterByPage = bindLifted(liftConstArrow(EDITOR_FORM, 'filterByPage'), {});

const allColors = colorGroups.flatMap((group) => group.colors);
const filterPages = pageDefinitions.map((page) => page.name).filter((name) => name !== 'all');
const visibleKeysOn = (pageName) =>
  filterByPage(colorGroups, pageName).flatMap((group) => group.colors.map((color) => color.key));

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
