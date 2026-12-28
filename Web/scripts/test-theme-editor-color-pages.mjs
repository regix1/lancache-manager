import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import ts from 'typescript';
import {
  collectNodes,
  cssFiles,
  normalizePath,
  parseSource,
  repository,
  sourceFiles,
  tagNameOf
} from './source-contracts.mjs';
import {
  bindLifted,
  compileToUrl,
  importsOf,
  liftConstArrow,
  moduleUrl
} from './transpile-module.mjs';

/**
 * Every theme color with a page list in `constants.ts` must appear under the theme editor page
 * filter for every page that paints it: directly via its `--theme-*` custom property in the
 * page's components or stylesheets, or through the shared `Checkbox` component (and native
 * `type="checkbox"` inputs) styled by `.themed-checkbox` in `forms.css`.
 */

const CONSTANTS_RELATIVE = 'src/components/features/management/theme/constants.ts';
const EDITOR_FORM = 'src/components/features/management/theme/ThemeEditorForm.tsx';
const THEME_SERVICE = path.join(repository, 'Web/src/services/theme.service.ts');
const FORMS_CSS = path.join(repository, 'Web/src/styles/components/forms.css');
const CHECKBOX_FILE = 'Web/src/components/ui/Checkbox.tsx';
const FEATURE_COMPONENTS_DIR = path.join(repository, 'Web/src/components/features');
const FEATURE_STYLES_DIR = path.join(repository, 'Web/src/styles/features');

const FEATURE_DIR_PAGES = new Map([
  ['dashboard', 'dashboard'],
  ['downloads', 'downloads'],
  ['clients', 'clients'],
  ['auth', 'authenticate'],
  ['user', 'users'],
  ['events', 'events'],
  ['prefill', 'prefill'],
  ['management', 'management']
]);

const SHARED_IMPORT_PREFIXES = [
  'Web/src/components/ui/',
  'Web/src/components/common/',
  'Web/src/components/modals/',
  'Web/src/components/initialization/'
];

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
const visibleKeysByPage = new Map(
  filterPages.map((pageName) => [
    pageName,
    new Set(
      filterByPage(colorGroups, pageName).flatMap((group) => group.colors.map((color) => color.key))
    )
  ])
);

const themeServiceText = readFileSync(THEME_SERVICE, 'utf8');
const varToKeys = new Map();
for (const color of allColors) {
  const matches = themeServiceText.matchAll(
    new RegExp(`(--theme-[a-z0-9-]+):\\s*\\$\\{colors\\.${color.key}(?![A-Za-z0-9_])`, 'g')
  );
  for (const match of matches) {
    const varName = match[1];
    const keys = varToKeys.get(varName) ?? new Set();
    keys.add(color.key);
    varToKeys.set(varName, keys);
  }
}

const stripCssComments = (css) => css.replace(/\/\*[\s\S]*?\*\//g, '');

const themeVarsInText = (text) =>
  [...text.matchAll(/--theme-[a-z0-9-]+(?![a-z0-9-])/g)].map((m) => m[0]);

const themeVarsInScript = (relativePath, text) => {
  const sourceFile = parseSource(relativePath, text);
  const found = new Set();
  for (const node of collectNodes(
    sourceFile,
    (item) =>
      ts.isStringLiteral(item) ||
      ts.isNoSubstitutionTemplateLiteral(item) ||
      ts.isTemplateHead(item) ||
      ts.isTemplateMiddle(item) ||
      ts.isTemplateTail(item)
  )) {
    for (const varName of themeVarsInText(node.text)) {
      found.add(varName);
    }
  }
  return found;
};

const checkboxVarsFromFormsCss = () => {
  const css = stripCssComments(readFileSync(FORMS_CSS, 'utf8'));
  const found = new Set();
  for (const match of css.matchAll(/([^{}]+)\{([^{}]*)\}/g)) {
    const selector = match[1];
    const body = match[2];
    if (!selector.includes('.themed-checkbox')) continue;
    for (const varName of themeVarsInText(body)) {
      if (varToKeys.has(varName)) found.add(varName);
    }
  }
  return found;
};

const webSources = sourceFiles()
  .filter(({ file }) => normalizePath(file).includes('/Web/src/'))
  .map(({ file, text }) => ({
    shown: normalizePath(path.relative(repository, file)),
    text
  }));
const sourceByPath = new Map(webSources.map((entry) => [entry.shown, entry.text]));

const resolveLocalImport = (fromPath, specifier) => {
  let base;
  if (specifier.startsWith('.')) {
    base = path.posix.normalize(path.posix.join(path.posix.dirname(fromPath), specifier));
  } else if (specifier.startsWith('@/')) {
    base = `Web/src/${specifier.slice(2)}`;
  } else if (specifier.startsWith('@components/')) {
    base = `Web/src/components/${specifier.slice('@components/'.length)}`;
  } else {
    return null;
  }
  for (const suffix of ['', '.ts', '.tsx', '/index.ts', '/index.tsx']) {
    const candidate = base + suffix;
    if (sourceByPath.has(candidate)) return candidate;
  }
  return null;
};

const directImportsOf = (filePath) => {
  const text = sourceByPath.get(filePath);
  if (!text) return [];
  const sourceFile = parseSource(filePath, text);
  const targets = [];
  for (const statement of sourceFile.statements) {
    if (
      (ts.isImportDeclaration(statement) || ts.isExportDeclaration(statement)) &&
      statement.moduleSpecifier &&
      ts.isStringLiteral(statement.moduleSpecifier)
    ) {
      if (ts.isImportDeclaration(statement) && statement.importClause?.isTypeOnly) continue;
      if (ts.isExportDeclaration(statement) && statement.isTypeOnly) continue;
      const target = resolveLocalImport(filePath, statement.moduleSpecifier.text);
      if (target) targets.push(target);
    }
  }
  for (const node of collectNodes(
    sourceFile,
    (item) =>
      ts.isCallExpression(item) &&
      item.expression.kind === ts.SyntaxKind.ImportKeyword &&
      item.arguments.length === 1 &&
      ts.isStringLiteral(item.arguments[0])
  )) {
    const target = resolveLocalImport(filePath, node.arguments[0].text);
    if (target) targets.push(target);
  }
  return targets;
};

const rendersNativeCheckbox = (filePath) => {
  const text = sourceByPath.get(filePath);
  if (!text || !filePath.endsWith('.tsx')) return false;
  const sourceFile = parseSource(filePath, text);
  return (
    collectNodes(
      sourceFile,
      (node) =>
        (ts.isJsxSelfClosingElement(node) || ts.isJsxOpeningElement(node)) &&
        tagNameOf(node) === 'input' &&
        node.attributes.properties.some(
          (property) =>
            ts.isJsxAttribute(property) &&
            property.name.getText(sourceFile) === 'type' &&
            property.initializer !== undefined &&
            ts.isStringLiteral(property.initializer) &&
            property.initializer.text === 'checkbox'
        )
    ).length > 0
  );
};

const featureDirOf = (shown) => {
  const match = shown.match(/^Web\/src\/(?:components|styles)\/features\/([a-z-]+)(?:\/|\.css$)/);
  return match ? match[1] : null;
};

const pageCanFollow = (pageDir, targetPath) => {
  if (targetPath.startsWith(`Web/src/components/features/${pageDir}/`)) return true;
  if (targetPath === CHECKBOX_FILE) return true;
  return SHARED_IMPORT_PREFIXES.some((prefix) => targetPath.startsWith(prefix));
};

test('theme editor page filter names every page that paints each color directly or through Checkbox', () => {
  assert.ok(filterPages.length > 0, 'expected at least one non-all page in pageDefinitions');
  assert.ok(allColors.length > 0, 'expected at least one color in colorGroups');
  assert.ok(varToKeys.size > 0, 'expected at least one CSS custom property mapping');

  const checkboxVars = checkboxVarsFromFormsCss();
  assert.ok(checkboxVars.size > 0, 'expected at least one checkbox color variable in forms.css');

  const missing = new Map();
  const recordMissing = (colorKey, pageName, reason) => {
    const id = `${colorKey} -> ${pageName}`;
    const existing = missing.get(id) ?? [];
    if (!existing.includes(reason)) existing.push(reason);
    missing.set(id, existing);
  };

  let checkedFeatureFiles = 0;

  for (const { shown, text } of webSources) {
    const dir = featureDirOf(shown);
    const pageName = dir ? FEATURE_DIR_PAGES.get(dir) : undefined;
    if (!pageName) continue;
    checkedFeatureFiles += 1;

    const visibleKeys = visibleKeysByPage.get(pageName);
    for (const varName of themeVarsInScript(shown, text)) {
      const keys = varToKeys.get(varName);
      if (!keys) continue;
      for (const key of keys) {
        const color = allColors.find((entry) => entry.key === key);
        if (!color?.pages || visibleKeys.has(key)) continue;
        recordMissing(key, pageName, `${shown} (${varName})`);
      }
    }
  }

  for (const cssFile of [...cssFiles(FEATURE_COMPONENTS_DIR), ...cssFiles(FEATURE_STYLES_DIR)]) {
    const shown = normalizePath(path.relative(repository, cssFile));
    const dir = featureDirOf(shown);
    const pageName = dir ? FEATURE_DIR_PAGES.get(dir) : undefined;
    if (!pageName) continue;
    checkedFeatureFiles += 1;

    const visibleKeys = visibleKeysByPage.get(pageName);
    for (const varName of themeVarsInText(stripCssComments(readFileSync(cssFile, 'utf8')))) {
      const keys = varToKeys.get(varName);
      if (!keys) continue;
      for (const key of keys) {
        const color = allColors.find((entry) => entry.key === key);
        if (!color?.pages || visibleKeys.has(key)) continue;
        recordMissing(key, pageName, `${shown} (${varName})`);
      }
    }
  }

  assert.ok(checkedFeatureFiles > 0, 'expected at least one feature source or stylesheet');

  const checkboxPages = new Set();
  for (const [dir, pageName] of FEATURE_DIR_PAGES) {
    const visited = new Set();
    const queue = webSources
      .map((entry) => entry.shown)
      .filter((shown) => shown.startsWith(`Web/src/components/features/${dir}/`));

    let checkboxSource = null;
    while (queue.length > 0 && checkboxSource === null) {
      const current = queue.shift();
      if (visited.has(current)) continue;
      visited.add(current);
      if (current === CHECKBOX_FILE || rendersNativeCheckbox(current)) {
        checkboxSource = current;
        break;
      }
      for (const next of directImportsOf(current)) {
        if (!visited.has(next) && pageCanFollow(dir, next)) {
          queue.push(next);
        }
      }
    }

    if (checkboxSource === null) continue;
    checkboxPages.add(pageName);

    const visibleKeys = visibleKeysByPage.get(pageName);
    for (const varName of checkboxVars) {
      const keys = varToKeys.get(varName);
      if (!keys) continue;
      for (const key of keys) {
        const color = allColors.find((entry) => entry.key === key);
        if (!color?.pages || visibleKeys.has(key)) continue;
        recordMissing(key, pageName, `${checkboxSource} (${varName})`);
      }
    }
  }

  assert.ok(checkboxPages.size > 0, 'expected at least one page rendering a checkbox');

  const failures = [...missing.entries()]
    .sort(([left], [right]) => left.localeCompare(right))
    .map(([id, reasons]) => `${id}: ${reasons.join(', ')}`);

  assert.deepEqual(failures, []);
});
