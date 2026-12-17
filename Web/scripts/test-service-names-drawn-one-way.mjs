import assert from 'node:assert/strict';
import test from 'node:test';
import path from 'node:path';
import ts from 'typescript';
import {
  collectNodes,
  location,
  normalizePath,
  parseSource,
  repository,
  sourceFiles,
  unwrap
} from './source-contracts.mjs';
import { compileTree, importsOf } from './transpile-module.mjs';

/**
 * Each service shows one display name, built from its key, on every page: the Downloads group
 * rows, the service badges and the Management readers draw "Wsus" and "Epic Games" exactly as the
 * Dashboard and the Downloads filter do. Every place that draws a service name through the label
 * helpers draws `formatServiceLabel` (or `formatDownloadTitle`, which is built on it).
 */

const HELPERS = 'src/utils/serviceDisplayName.ts';
const { formatServiceLabel } = await import(await compileTree(`../${HELPERS}`));

/** The helpers that draw a name. `getServiceFilterKey` and `isBlizzardService` are keys and checks. */
const DRAWS_ONE_NAME = new Set(['formatServiceLabel', 'formatDownloadTitle']);
const NOT_A_NAME = new Set(['getServiceFilterKey', 'isBlizzardService']);

/** Every call, in a shipped Web file, of a name imported from the service label helpers. */
const labelCalls = () => {
  const webSources = sourceFiles().filter(
    ({ file }) => /[\\/]Web[\\/]src[\\/]/.test(file) && !normalizePath(file).endsWith(HELPERS)
  );
  const calls = [];
  for (const { file, text } of webSources) {
    if (!text.includes('serviceDisplayName')) continue;
    const source = parseSource(normalizePath(path.relative(repository, file)), text);
    const imported = new Set(
      importsOf(normalizePath(path.relative(path.join(repository, 'Web'), file)))
        .filter((entry) => entry.from.endsWith('/serviceDisplayName'))
        .map((entry) => entry.local)
    );
    for (const call of collectNodes(
      source,
      (node) =>
        ts.isCallExpression(node) &&
        ts.isIdentifier(node.expression) &&
        imported.has(node.expression.text) &&
        !NOT_A_NAME.has(node.expression.text)
    )) {
      calls.push({ at: location(source, call), helper: call.expression.text });
    }
  }
  return calls;
};

test('every service name drawn through the label helpers reads the same as formatServiceLabel', () => {
  assert.equal(formatServiceLabel('wsus'), 'Wsus');
  assert.equal(formatServiceLabel('epicgames'), 'Epic Games');

  const calls = labelCalls();
  assert.ok(calls.length > 0, 'found at least one place that draws a service name');
  const drawnTwoWays = calls
    .filter(({ helper }) => !DRAWS_ONE_NAME.has(helper))
    .map(
      ({ at, helper }) =>
        `${at} draws a service name with ${helper} ("wsus", "epicgames") where formatServiceLabel draws "Wsus" and "Epic Games"`
    );
  assert.deepEqual(drawnTwoWays, [], drawnTwoWays.join('\n'));
});

/** Reads that hold a raw service key, game name or download title. */
const RAW_READS = new Set([
  'service',
  'serviceName',
  'gameName',
  'targetKey',
  'blockedByTarget',
  'displayName'
]);
/**
 * Calls whose result is a download title that can be a raw service key. Any other call, the label
 * helpers `formatServiceLabel`, `formatDownloadTitle` and `labelService` among them, ends the raw
 * value.
 */
const RAW_CALLS = new Set(['getLiveGameDisplayName', 'getGameDisplayName']);
/** Props and object fields whose value a reader sees. */
const DRAWN_PROPS = new Set(['name', 'title', 'label', 'aria-label', 'placeholder']);
/** String steps that keep a raw name raw. */
const STRING_STEPS = new Set(['toUpperCase', 'toLowerCase', 'trim']);

/**
 * Raw reads that hold no service key, game name or download title, keyed by file, the variable
 * the read is made on and the field it reads.
 */
const NOT_A_NAME_READS = [
  {
    file: 'src/components/common/UnifiedNotificationItem.tsx',
    owner: 'notification.details',
    field: 'gameName',
    reason:
      'the game title of a game or named-game removal; a service removal carries details.service, drawn formatted beside it'
  },
  {
    file: 'src/contexts/notifications/notificationRegistry.ts',
    owner: 'event',
    field: 'gameName',
    reason:
      'an eviction removal names a detected game (CacheController StartScopedEvictionRemovalAsync callers); a service scope sends no game name'
  },
  {
    file: 'src/contexts/notifications/recovery.ts',
    owner: 'op',
    field: 'gameName',
    reason: 'the same eviction removal game title, read back from the active removals list'
  },
  {
    file: 'src/components/features/management/status-check/ServiceResultsList.tsx',
    owner: 'service',
    field: 'service',
    reason:
      'part of the lancache-dns variable name DISABLE_<SERVICE>, which is upper case by design'
  },
  {
    file: 'src/components/features/auth/LoginServiceButtons.tsx',
    owner: 'service',
    field: 'displayName',
    reason: 'a sign-in provider name (LoginService), not a download service'
  },
  {
    file: 'src/components/features/user/SignInPane.tsx',
    owner: 'service',
    field: 'displayName',
    reason: 'a sign-in provider name (LoginService), not a download service'
  },
  {
    file: 'src/components/features/user/SignInPane.tsx',
    owner: 'heldRemoving',
    field: 'displayName',
    reason: 'the sign-in provider being removed (LoginService)'
  },
  {
    file: 'src/components/initialization/AccessSetup.tsx',
    owner: 'service',
    field: 'displayName',
    reason: 'a sign-in provider name (LoginService), not a download service'
  },
  {
    file: 'src/components/initialization/AccessSetup.tsx',
    owner: 'testedService',
    field: 'displayName',
    reason: 'the sign-in provider just tested (LoginService)'
  },
  {
    file: 'src/components/features/clients/ClientsTab.tsx',
    owner: 'client',
    field: 'displayName',
    reason: 'a client nickname'
  },
  {
    file: 'src/components/features/dashboard/TopClientsTable.tsx',
    owner: 'client',
    field: 'displayName',
    reason: 'a client nickname'
  },
  {
    file: 'src/components/features/management/epic/EpicDaemonStatus.tsx',
    owner: 'authStatus',
    field: 'displayName',
    reason: 'the signed-in Epic account name'
  },
  {
    file: 'src/components/features/management/xbox/XboxDaemonStatus.tsx',
    owner: 'authStatus',
    field: 'displayName',
    reason: 'the signed-in Xbox account name'
  },
  {
    file: 'src/components/features/prefill/PrefillHomePage.tsx',
    owner: 'service',
    field: 'displayName',
    reason: 'a prefill platform written name from prefillServiceConfig, such as "Epic Games"'
  },
  {
    file: 'src/components/features/user/GuestConfiguration.tsx',
    owner: 'service',
    field: 'displayName',
    reason: 'a prefill platform written name from prefillServiceConfig'
  },
  {
    file: 'src/components/features/user/SessionPreferences.tsx',
    owner: 'service',
    field: 'displayName',
    reason: 'a prefill platform written name from prefillServiceConfig'
  }
];

const isScope = (node) => ts.isSourceFile(node) || ts.isFunctionLike(node);

/**
 * Every place in one parsed file where a raw service key, game name or download title is drawn
 * without a label helper: JSX text, a drawn prop, a Tooltip's content, a `t(...)` value or a drawn
 * field of an object literal. A local `const` or `let` holds a raw name when its initializer or a
 * later assignment does, so a name kept in a local first is followed to where it is drawn.
 */
const rawDraws = (source) => {
  // Locals by the scope that declares them: name to the raw read it holds, or null.
  const locals = new Map();
  const declare = (scope, name, value) => {
    if (!locals.has(scope)) locals.set(scope, new Map());
    const names = locals.get(scope);
    if (!names.has(name)) names.set(name, null);
    if (value && names.get(name) === null) {
      names.set(name, value);
      return true;
    }
    return false;
  };
  const scopeOf = (node) => ts.findAncestor(node.parent, isScope);
  const resolve = (identifier) => {
    for (let scope = scopeOf(identifier); scope; scope = scope.parent && scopeOf(scope)) {
      const names = locals.get(scope);
      if (names?.has(identifier.text)) return { scope, names };
    }
    return null;
  };

  /** The raw read a value draws, or null. */
  const rawRead = (node) => {
    const value = unwrap(node);
    if (ts.isPropertyAccessExpression(value)) return RAW_READS.has(value.name.text) ? value : null;
    if (ts.isIdentifier(value)) return resolve(value)?.names.get(value.text) ?? null;
    if (ts.isConditionalExpression(value))
      return rawRead(value.whenTrue) ?? rawRead(value.whenFalse);
    if (ts.isBinaryExpression(value)) {
      const operator = value.operatorToken.kind;
      if (operator === ts.SyntaxKind.AmpersandAmpersandToken) return rawRead(value.right);
      if (
        operator === ts.SyntaxKind.QuestionQuestionToken ||
        operator === ts.SyntaxKind.BarBarToken ||
        operator === ts.SyntaxKind.PlusToken
      )
        return rawRead(value.left) ?? rawRead(value.right);
      return null;
    }
    if (ts.isTemplateExpression(value)) {
      for (const span of value.templateSpans) {
        const found = rawRead(span.expression);
        if (found) return found;
      }
      return null;
    }
    if (ts.isCallExpression(value)) {
      const callee = unwrap(value.expression);
      if (ts.isIdentifier(callee)) return RAW_CALLS.has(callee.text) ? value : null;
      if (ts.isPropertyAccessExpression(callee) && STRING_STEPS.has(callee.name.text))
        return rawRead(callee.expression);
    }
    return null;
  };

  // Locals declared in each scope, then every initializer and assignment until none changes.
  const declarations = collectNodes(
    source,
    (node) => ts.isVariableDeclaration(node) && node.initializer !== undefined
  );
  for (const declaration of declarations) {
    const scope = scopeOf(declaration);
    if (ts.isIdentifier(declaration.name)) declare(scope, declaration.name.text, null);
    else
      for (const element of collectNodes(declaration.name, ts.isBindingElement))
        if (ts.isIdentifier(element.name)) declare(scope, element.name.text, null);
  }
  const assignments = collectNodes(
    source,
    (node) =>
      ts.isBinaryExpression(node) &&
      node.operatorToken.kind === ts.SyntaxKind.EqualsToken &&
      ts.isIdentifier(node.left)
  );
  for (let changed = true; changed; ) {
    changed = false;
    for (const declaration of declarations) {
      const scope = scopeOf(declaration);
      if (ts.isIdentifier(declaration.name)) {
        changed =
          declare(scope, declaration.name.text, rawRead(declaration.initializer)) || changed;
        continue;
      }
      // `const { service } = entry` reads the field the same way `entry.service` does.
      for (const element of collectNodes(declaration.name, ts.isBindingElement)) {
        const field = element.propertyName ?? element.name;
        if (ts.isIdentifier(element.name) && ts.isIdentifier(field) && RAW_READS.has(field.text))
          changed = declare(scope, element.name.text, element) || changed;
      }
    }
    for (const assignment of assignments) {
      const found = resolve(assignment.left);
      if (found)
        changed = declare(found.scope, assignment.left.text, rawRead(assignment.right)) || changed;
    }
  }

  const draws = [];
  const check = (sink, value) => {
    const read = value && rawRead(value);
    if (read) draws.push({ sink, read });
  };
  const tagOf = (attribute) => attribute.parent.parent.tagName.getText(source);
  collectNodes(source, (node) => {
    if (ts.isJsxExpression(node) && (ts.isJsxElement(node.parent) || ts.isJsxFragment(node.parent)))
      check(node, node.expression);
    else if (ts.isJsxAttribute(node) && node.initializer && ts.isJsxExpression(node.initializer)) {
      const prop = node.name.getText(source);
      if (DRAWN_PROPS.has(prop) || (prop === 'content' && tagOf(node) === 'Tooltip'))
        check(node, node.initializer.expression);
    } else if (
      ts.isPropertyAssignment(node) &&
      ts.isIdentifier(node.name) &&
      DRAWN_PROPS.has(node.name.text)
    )
      check(node, node.initializer);
    else if (ts.isCallExpression(node) && node.arguments.length > 1) {
      const callee = unwrap(node.expression);
      const translates =
        (ts.isIdentifier(callee) && callee.text === 't') ||
        (ts.isPropertyAccessExpression(callee) && callee.name.text === 't');
      const values = unwrap(node.arguments[1]);
      if (translates && ts.isObjectLiteralExpression(values))
        for (const property of values.properties) {
          if (ts.isPropertyAssignment(property)) check(property, property.initializer);
          else if (ts.isShorthandPropertyAssignment(property)) check(property, property.name);
        }
    }
    return false;
  });
  return draws;
};

/** The variable a raw read is made on and the field it reads, or the call that made it. */
const readKey = (source, read) => {
  if (ts.isPropertyAccessExpression(read))
    return { owner: unwrap(read.expression).getText(source), field: read.name.text };
  if (ts.isBindingElement(read))
    return {
      owner: unwrap(ts.findAncestor(read, ts.isVariableDeclaration).initializer).getText(source),
      field: (read.propertyName ?? read.name).getText(source)
    };
  return { owner: unwrap(read.expression).getText(source), field: null };
};

/** Every raw draw in the shipped `.tsx` files and the notification builders. */
const rawDrawsInWeb = () => {
  const found = [];
  for (const { file, text } of sourceFiles()) {
    const shown = normalizePath(path.relative(path.join(repository, 'Web'), file));
    if (
      !shown.startsWith('src/') ||
      !(shown.endsWith('.tsx') || /^src\/contexts\/notifications\/[^/]+\.ts$/.test(shown))
    )
      continue;
    const source = parseSource(shown, text);
    for (const { sink, read } of rawDraws(source)) {
      const { owner, field } = readKey(source, read);
      if (
        NOT_A_NAME_READS.some(
          (entry) => entry.file === shown && entry.owner === owner && entry.field === field
        )
      )
        continue;
      found.push(
        `${location(source, sink)} draws ${field ? `${owner}.${field}` : `${owner}(...)`} (read at line ${location(source, read).split(':').pop()}) without formatServiceLabel, formatDownloadTitle or labelService`
      );
    }
  }
  return found;
};

test('no component or notification builder draws a raw service key or download title', () => {
  const draws = rawDrawsInWeb();
  assert.deepEqual(draws, [], draws.join('\n'));
});
