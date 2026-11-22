import assert from 'node:assert/strict';
import { readdirSync } from 'node:fs';
import test from 'node:test';
import typescript from 'typescript';
import { location } from './source-contracts.mjs';
import { collectNodes, localFunction, parseSource } from './transpile-module.mjs';

/**
 * A test that mounts a shipped file stands in for every name that file imports through
 * `withStubs` in `component-tree.mjs`, and a component that draws nothing is `inert` from the same
 * file. A script that walks the imports itself, or declares its own copy of `inert`, keeps a second
 * copy of the helper that the next test copies again. The locale files are read once, by the folder
 * walk in `transpile-module.mjs` that `translator` and `appTranslator` both read from.
 */

const HELPERS = 'component-tree.mjs';
const TRANSLATIONS = 'scripts/transpile-module.mjs';

const scripts = readdirSync(new URL('./', import.meta.url)).filter((file) => file.endsWith('.mjs'));
const parsed = (file) => parseSource(`scripts/${file}`, typescript.ScriptKind.JS);
const calls = (node, name) =>
  typescript.isCallExpression(node) &&
  typescript.isIdentifier(node.expression) &&
  node.expression.text === name;

/** Does `node` read a file's import list: a call of `importsOf`, or its own import walk. */
const walksImports = (sourceFile, node) =>
  collectNodes(
    sourceFile,
    (inner) =>
      inner.pos >= node.pos &&
      inner.end <= node.end &&
      (calls(inner, 'importsOf') ||
        (typescript.isPropertyAccessExpression(inner) && inner.name.text === 'isImportDeclaration'))
  ).length > 0;

/** The functions and values a script declares at any depth, by name. */
const declarationsOf = (sourceFile) =>
  new Map(
    collectNodes(
      sourceFile,
      (node) =>
        (typescript.isVariableDeclaration(node) || typescript.isFunctionDeclaration(node)) &&
        node.name !== undefined &&
        typescript.isIdentifier(node.name)
    ).map((node) => [node.name.text, node])
  );

/**
 * The tokens of a function body, every identifier renamed by first use, so two bodies that differ
 * only in their names compare equal.
 */
const bodyShape = (sourceFile, body) => {
  const scanner = typescript.createScanner(
    typescript.ScriptTarget.Latest,
    true,
    typescript.LanguageVariant.Standard,
    body.getText(sourceFile)
  );
  const renamed = new Map();
  const shape = [];
  for (let token = scanner.scan(); token !== typescript.SyntaxKind.EndOfFileToken; ) {
    const text = scanner.getTokenText();
    if (
      token === typescript.SyntaxKind.Identifier &&
      !['Object', 'defineProperty'].includes(text)
    ) {
      if (!renamed.has(text)) renamed.set(text, `#${renamed.size}`);
      shape.push(renamed.get(text));
    } else shape.push(text);
    token = scanner.scan();
  }
  return shape.join(' ');
};

const inertShape = (() => {
  const sourceFile = parsed(HELPERS);
  return bodyShape(sourceFile, localFunction(sourceFile, 'inert').body);
})();

test('test scripts stand in for imports through withStubs and inert, and the locale files are read once', () => {
  const problems = [];
  let withStubsCallers = 0;
  for (const file of scripts.filter((name) => name !== HELPERS)) {
    const sourceFile = parsed(file);
    const declarations = declarationsOf(sourceFile);
    if (collectNodes(sourceFile, (node) => calls(node, 'withStubs')).length > 0)
      withStubsCallers += 1;

    // Object.fromEntries(<a file's imports>.map(...)): every import stands in, built by hand.
    for (const entries of collectNodes(
      sourceFile,
      (node) =>
        typescript.isCallExpression(node) &&
        typescript.isPropertyAccessExpression(node.expression) &&
        node.expression.getText(sourceFile) === 'Object.fromEntries'
    )) {
      const [list] = entries.arguments;
      if (
        !list ||
        !typescript.isCallExpression(list) ||
        !typescript.isPropertyAccessExpression(list.expression) ||
        list.expression.name.text !== 'map'
      )
        continue;
      const source = list.expression.expression;
      const named = collectNodes(
        sourceFile,
        (node) =>
          typescript.isIdentifier(node) &&
          node.pos >= source.pos &&
          node.end <= source.end &&
          declarations.has(node.text)
      ).map((node) => declarations.get(node.text));
      if (walksImports(sourceFile, source) || named.some((node) => walksImports(sourceFile, node)))
        problems.push(
          `${location(sourceFile, entries)} stands in for every import by hand instead of withStubs`
        );
    }

    // A local function whose body is component-tree.mjs inert, names aside.
    for (const [name, declaration] of declarations) {
      const declared = localFunction(sourceFile, name);
      if (
        declared?.body &&
        typescript.isBlock(declared.body) &&
        declared.parameters.length === 1 &&
        bodyShape(sourceFile, declared.body) === inertShape
      )
        problems.push(
          `${location(sourceFile, declaration)} declares ${name}, a copy of inert in ${HELPERS}`
        );
    }
  }

  const translations = parseSource(TRANSLATIONS, typescript.ScriptKind.JS);
  for (const literal of collectNodes(
    translations,
    (node) =>
      (typescript.isStringLiteral(node) ||
        typescript.isNoSubstitutionTemplateLiteral(node) ||
        typescript.isTemplateHead(node)) &&
      node.text.includes('i18n/locales')
  ).slice(1))
    problems.push(`${location(translations, literal)} reads the locale folder a second time`);

  assert.ok(withStubsCallers > 0, 'no test script calls withStubs, so the scan read nothing');
  assert.deepEqual(problems, []);
});
