import assert from 'node:assert/strict';
import path from 'node:path';
import test from 'node:test';
import ts from 'typescript';
import { hookStore, quietConsole, stubTimeout, turns } from './component-hooks.mjs';
import { elementsIn, withStubs } from './component-tree.mjs';
import { failedAttempt, failedWith, shownText } from './failure-attempt.mjs';
import { mountEvents } from './reset-readers.mjs';
import { mountSignInPane } from './sign-in-pane.mjs';
import { bareAnswer, reply } from './sign-out-auth-service.mjs';
import {
  beforeFirstWait,
  collectNodes,
  normalizePath,
  parseSource,
  repository,
  sourceFiles
} from './source-contracts.mjs';
import {
  bindLifted,
  compileToUrl,
  compileTree,
  declaredValue,
  findSoleNode,
  liftHookCallback,
  loadApi,
  moduleUrl
} from './transpile-module.mjs';
import { ACCOUNT_WRITES, openUsersPage } from './users-page.mjs';

const STANDARD_LIMIT_MS = declaredValue('src/utils/saveQueue.ts', 'SAVE_TIMEOUT_MS');
const LONG_LIMIT_MS = 120_000;
const API_FILE = 'Web/src/services/api.service.ts';
const AUTH_FILE = 'Web/src/services/auth.service.ts';
const TIMEOUT_ERROR = () => new DOMException('The operation timed out.', 'TimeoutError');

const waitForAbort = (_url, options = {}) =>
  new Promise((_resolve, reject) => {
    options.signal?.addEventListener('abort', () => reject(options.signal.reason), { once: true });
  });

const keyTranslator = { '@/i18n': moduleUrl('export default { t: (key) => key };') };
// The shipped modules a lifted handler imports from, each bound whole under its own export names.
const shippedErrors = await import(await compileTree('../src/utils/error.ts', keyTranslator));
const shippedApiErrors = await import(
  await compileTree('../src/services/apiError.ts', keyTranslator)
);
const shippedLimits = await import(
  await compileTree('../src/utils/saveQueue.ts', {
    '@services/auth.service': moduleUrl('export default { sessionId: null };')
  })
);

const checkDeadline = async ({ name, timeouts, controllers, run, expectedMs, isReleased }) => {
  timeouts.length = 0;
  controllers.length = 0;
  const settled = run().then(
    () => 'resolved',
    (error) => error?.name ?? String(error)
  );
  await turns(3);
  for (const controller of controllers) {
    controller.abort(TIMEOUT_ERROR());
  }
  await turns(4);
  const outcome = await Promise.race([settled, turns(8).then(() => 'still hanging')]);
  const issues = [];
  if (timeouts.length !== 1 || timeouts[0] !== expectedMs) {
    issues.push(
      `${name}: expected AbortSignal.timeout(${expectedMs}), got [${timeouts.join(', ')}]`
    );
  }
  if (outcome === 'still hanging') {
    issues.push(`${name}: unanswered request did not end when its deadline aborted`);
  } else if (!isReleased && outcome !== 'TimeoutError') {
    issues.push(`${name}: expected TimeoutError, got ${outcome}`);
  }
  if (isReleased && !isReleased()) {
    issues.push(`${name}: busy state remained set after timeout`);
  }
  return issues;
};

const loadWebSources = () => {
  const byRel = new Map();
  for (const { file, text } of sourceFiles(repository)) {
    const rel = normalizePath(path.relative(repository, file));
    if (!rel.startsWith('Web/src/') || !/\.(ts|tsx)$/.test(rel)) continue;
    byRel.set(rel, { rel, text, sourceFile: parseSource(file, text) });
  }
  assert.ok(byRel.size > 0, 'no Web/src sources were loaded');
  return byRel;
};

const indexMethods = (entry, className) => {
  const methods = new Map();
  const classNode = collectNodes(
    entry.sourceFile,
    (node) => ts.isClassDeclaration(node) && node.name?.text === className
  )[0];
  assert.ok(classNode, `${entry.rel} does not declare ${className}`);
  for (const member of classNode.members) {
    if (ts.isMethodDeclaration(member) && member.name && member.body) {
      methods.set(member.name.getText(entry.sourceFile), member);
    }
  }
  return methods;
};

const indexLocalFunctions = (sourceFile) => {
  const functions = new Map();
  for (const node of collectNodes(sourceFile, ts.isFunctionDeclaration)) {
    if (node.name && node.body) functions.set(node.name.text, node);
  }
  for (const node of collectNodes(sourceFile, ts.isVariableDeclaration)) {
    if (!ts.isIdentifier(node.name) || !node.initializer) continue;
    let target = node.initializer;
    if (
      ts.isCallExpression(target) &&
      ts.isIdentifier(target.expression) &&
      target.expression.text === 'useCallback' &&
      target.arguments[0]
    ) {
      target = target.arguments[0];
    }
    if (ts.isArrowFunction(target) || ts.isFunctionExpression(target)) {
      functions.set(node.name.text, target);
    }
  }
  return functions;
};

const makesTimeout = (sourceFile, node) =>
  ts.isCallExpression(node) && node.expression.getText(sourceFile) === 'AbortSignal.timeout';

const hasTimeoutCall = (sourceFile, node) =>
  makesTimeout(sourceFile, node) ||
  collectNodes(
    node,
    (child) =>
      makesTimeout(sourceFile, child) ||
      (ts.isCallExpression(child) &&
        ts.isIdentifier(child.expression) &&
        child.expression.text === 'setTimeout' &&
        child.arguments[0] !== undefined &&
        /\.abort\(/.test(child.arguments[0].getText(sourceFile)))
  ).length > 0;

/**
 * True when `node`, read inside the function `root`, is a signal with a time limit: a timeout made
 * on the spot, a `const` holding one, or a parameter of `root` named in `limitedParams`, the ones
 * its caller gave a limited signal.
 */
const isLimitedSignal = (sourceFile, node, root, limitedParams) => {
  if (makesTimeout(sourceFile, node)) return true;
  if (!ts.isIdentifier(node)) return false;
  for (let scope = node.parent; scope; scope = scope.parent) {
    if (ts.isBlock(scope)) {
      const declaration = scope.statements
        .filter(ts.isVariableStatement)
        .flatMap((statement) => [...statement.declarationList.declarations])
        .find((candidate) => candidate.name.getText(sourceFile) === node.text);
      if (declaration) {
        return (
          (declaration.parent.flags & ts.NodeFlags.Const) !== 0 &&
          declaration.initializer !== undefined &&
          isLimitedSignal(sourceFile, declaration.initializer, root, limitedParams)
        );
      }
    }
    if (
      ts.isFunctionLike(scope) &&
      scope.parameters.some((parameter) => parameter.name.getText(sourceFile) === node.text)
    ) {
      return scope === root && limitedParams.has(node.text);
    }
    if (scope === root) return false;
  }
  return false;
};

/** True when `call` is handed a time limit: one made in an argument, or a limited signal by name. */
const passesLimit = (sourceFile, call, root, limitedParams) =>
  call.arguments.some(
    (argument) =>
      hasTimeoutCall(sourceFile, argument) ||
      isLimitedSignal(sourceFile, argument, root, limitedParams) ||
      collectNodes(
        argument,
        (node) =>
          ts.isIdentifier(node) &&
          (ts.isShorthandPropertyAssignment(node.parent) ||
            (ts.isPropertyAssignment(node.parent) && node.parent.initializer === node)) &&
          node.parent.name.getText(sourceFile) === 'signal' &&
          isLimitedSignal(sourceFile, node, root, limitedParams)
      ).length > 0
  );

/** The parameters of `target` that hold a limited signal when `call`, made inside `root`, runs it. */
const limitedParamsOf = (sourceFile, call, root, limitedParams, target) =>
  new Set(
    (target.parameters ?? [])
      .filter((parameter, index) => {
        const argument = call.arguments[index];
        return argument
          ? isLimitedSignal(sourceFile, argument, root, limitedParams)
          : parameter.initializer !== undefined &&
              makesTimeout(parameter.getSourceFile(), parameter.initializer);
      })
      .map((parameter) => parameter.name.getText())
  );

const methodCallsFetch = (entry, methods, methodName, seen = new Set()) => {
  if (seen.has(methodName)) return false;
  seen.add(methodName);
  const body = methods.get(methodName);
  if (!body) return false;
  for (const call of collectNodes(body, ts.isCallExpression)) {
    if (ts.isIdentifier(call.expression) && call.expression.text === 'fetch') return true;
    if (
      ts.isPropertyAccessExpression(call.expression) &&
      call.expression.expression.kind === ts.SyntaxKind.ThisKeyword &&
      methodCallsFetch(entry, methods, call.expression.name.text, seen)
    ) {
      return true;
    }
  }
  return false;
};

const methodHasTimeout = (entry, methods, methodName, seen = new Set()) => {
  if (seen.has(methodName)) return false;
  seen.add(methodName);
  const body = methods.get(methodName);
  if (!body) return false;
  if (hasTimeoutCall(entry.sourceFile, body)) return true;
  for (const call of collectNodes(body, ts.isCallExpression)) {
    if (
      ts.isPropertyAccessExpression(call.expression) &&
      call.expression.expression.kind === ts.SyntaxKind.ThisKeyword &&
      methodHasTimeout(entry, methods, call.expression.name.text, seen)
    ) {
      return true;
    }
  }
  return false;
};

const unwrapConfirmRoot = (entry, expression) => {
  let node = expression;
  while (node && ts.isParenthesizedExpression(node)) node = node.expression;
  if (!node) return null;
  if (ts.isJsxExpression(node) && node.expression) return unwrapConfirmRoot(entry, node.expression);
  if (ts.isArrowFunction(node) || ts.isFunctionExpression(node)) return node;
  if (ts.isIdentifier(node)) {
    return indexLocalFunctions(entry.sourceFile).get(node.text) ?? node;
  }
  return node;
};

const closeSetterFrom = (entry, onCloseAttr) => {
  if (!onCloseAttr?.initializer || !ts.isJsxExpression(onCloseAttr.initializer)) return null;
  const expr = onCloseAttr.initializer.expression;
  if (!expr) return null;
  if (ts.isIdentifier(expr)) {
    return { kind: 'helper', name: expr.text };
  }
  if (ts.isArrowFunction(expr) || ts.isFunctionExpression(expr)) {
    const setters = collectNodes(
      expr,
      (node) =>
        ts.isCallExpression(node) &&
        ts.isIdentifier(node.expression) &&
        /^set[A-Z]/.test(node.expression.text) &&
        node.arguments.length === 1 &&
        (node.arguments[0].kind === ts.SyntaxKind.FalseKeyword ||
          node.arguments[0].kind === ts.SyntaxKind.NullKeyword)
    ).map((call) => call.expression.text);
    if (setters.length > 0) return { kind: 'setters', names: new Set(setters) };
  }
  return null;
};

const unwrapSingleCall = (sourceFile, handler, localFunctions) => {
  if (!ts.isArrowFunction(handler) && !ts.isFunctionExpression(handler)) return handler;
  let expr = null;
  if (ts.isBlock(handler.body) && handler.body.statements.length === 1) {
    const stmt = handler.body.statements[0];
    if (ts.isExpressionStatement(stmt)) expr = stmt.expression;
    else if (ts.isReturnStatement(stmt) && stmt.expression) expr = stmt.expression;
  } else if (!ts.isBlock(handler.body)) {
    expr = handler.body;
  }
  while (expr && (ts.isVoidExpression(expr) || ts.isParenthesizedExpression(expr))) {
    expr = expr.expression;
  }
  if (expr && ts.isCallExpression(expr) && ts.isIdentifier(expr.expression)) {
    return localFunctions.get(expr.expression.text) ?? handler;
  }
  void sourceFile;
  return handler;
};

const closesBeforeFirstWait = (entry, handler, closeTarget) => {
  if (!closeTarget || !ts.isFunctionLike(handler)) return false;
  const localFunctions = indexLocalFunctions(entry.sourceFile);
  const resolved = unwrapSingleCall(entry.sourceFile, handler, localFunctions);
  const direct = beforeFirstWait(entry.sourceFile, resolved, (node) => {
    if (!ts.isCallExpression(node) || !ts.isIdentifier(node.expression)) return false;
    if (closeTarget.kind === 'helper') return node.expression.text === closeTarget.name;
    return (
      closeTarget.names.has(node.expression.text) &&
      node.arguments.length === 1 &&
      (node.arguments[0].kind === ts.SyntaxKind.FalseKeyword ||
        node.arguments[0].kind === ts.SyntaxKind.NullKeyword)
    );
  });
  if (direct.length > 0) return true;
  if (closeTarget.kind === 'helper') {
    const closeFn = localFunctions.get(closeTarget.name);
    if (closeFn) {
      const innerSetters = collectNodes(
        closeFn,
        (node) =>
          ts.isCallExpression(node) &&
          ts.isIdentifier(node.expression) &&
          /^set[A-Z]/.test(node.expression.text)
      ).map((call) => call.expression.text);
      if (innerSetters.length > 0) {
        return (
          beforeFirstWait(
            entry.sourceFile,
            resolved,
            (node) =>
              ts.isCallExpression(node) &&
              ts.isIdentifier(node.expression) &&
              innerSetters.includes(node.expression.text)
          ).length > 0
        );
      }
    }
  }
  return false;
};

const resolveImportedFile = (fromEntry, specifier, byRel) => {
  let base;
  if (specifier.startsWith('.')) {
    base = normalizePath(
      path.posix.normalize(path.posix.join(path.posix.dirname(fromEntry.rel), specifier))
    );
  } else if (specifier.startsWith('@services/')) {
    base = `Web/src/services/${specifier.slice('@services/'.length)}`;
  } else if (specifier.startsWith('@contexts/')) {
    base = `Web/src/contexts/${specifier.slice('@contexts/'.length)}`;
  } else if (specifier.startsWith('@hooks/')) {
    base = `Web/src/hooks/${specifier.slice('@hooks/'.length)}`;
  } else if (specifier.startsWith('@components/')) {
    base = `Web/src/components/${specifier.slice('@components/'.length)}`;
  } else if (specifier.startsWith('@/')) {
    base = `Web/src/${specifier.slice('@/'.length)}`;
  } else {
    return null;
  }
  for (const candidate of [
    base,
    `${base}.ts`,
    `${base}.tsx`,
    `${base}/index.ts`,
    `${base}/index.tsx`
  ]) {
    const found = byRel.get(candidate);
    if (found) return found;
  }
  return null;
};

const importedSymbolsOf = (entry, byRel) => {
  const symbols = new Map();
  for (const node of entry.sourceFile.statements) {
    if (!ts.isImportDeclaration(node) || !ts.isStringLiteral(node.moduleSpecifier)) continue;
    const target = resolveImportedFile(entry, node.moduleSpecifier.text, byRel);
    if (!target || !node.importClause?.namedBindings) continue;
    if (ts.isNamedImports(node.importClause.namedBindings)) {
      for (const spec of node.importClause.namedBindings.elements) {
        symbols.set(spec.name.text, {
          entry: target,
          name: (spec.propertyName ?? spec.name).text
        });
      }
    }
  }
  return symbols;
};

const propCallersOf = (componentEntry, byRel) => {
  const componentName = path.basename(componentEntry.rel, '.tsx');
  const callers = [];
  for (const entry of byRel.values()) {
    if (!entry.rel.endsWith('.tsx') || entry === componentEntry) continue;
    if (!entry.text.includes(componentName)) continue;
    for (const node of collectNodes(
      entry.sourceFile,
      (child) =>
        (ts.isJsxSelfClosingElement(child) || ts.isJsxOpeningElement(child)) &&
        child.tagName.getText(entry.sourceFile) === componentName
    )) {
      const confirmAttr = node.attributes.properties.find(
        (prop) => ts.isJsxAttribute(prop) && prop.name.getText(entry.sourceFile) === 'onConfirm'
      );
      if (confirmAttr?.initializer) {
        callers.push({ entry, initializer: confirmAttr.initializer });
      }
    }
  }
  return callers;
};

const isFireAndForget = (call, rootNode) => {
  const sourceFile = rootNode.getSourceFile();
  const awaits = collectNodes(
    rootNode,
    (node) =>
      ts.isAwaitExpression(node) && ts.findAncestor(node.parent, ts.isFunctionLike) === rootNode
  );
  const firstAwait = awaits[0];
  if (!firstAwait || call.getStart(sourceFile) < firstAwait.getStart(sourceFile)) return false;
  for (let current = call; current?.parent && current !== rootNode; current = current.parent) {
    if (ts.isVoidExpression(current)) return true;
    if (ts.isBlock(current) || ts.isFunctionLike(current)) return false;
  }
  return false;
};

const releasePosition = (sourceFile, startNode, closeTarget, loadingSetter) => {
  const names = new Set();
  if (closeTarget?.kind === 'setters') for (const name of closeTarget.names) names.add(name);
  if (loadingSetter) names.add(loadingSetter);
  if (names.size === 0) return Number.POSITIVE_INFINITY;
  const calls = collectNodes(
    startNode,
    (node) =>
      ts.isCallExpression(node) &&
      ts.isIdentifier(node.expression) &&
      names.has(node.expression.text) &&
      node.arguments.length === 1 &&
      (node.arguments[0].kind === ts.SyntaxKind.FalseKeyword ||
        node.arguments[0].kind === ts.SyntaxKind.NullKeyword)
  );
  if (calls.length === 0) return Number.POSITIVE_INFINITY;
  const mainFlow = calls.filter((call) => {
    if (
      ts.findAncestor(call, (ancestor) =>
        ancestor === startNode ? 'quit' : ts.isCatchClause(ancestor)
      )
    ) {
      return false;
    }
    const block = ts.findAncestor(call.parent, ts.isBlock);
    if (
      block &&
      block !== startNode.body &&
      block.statements.at(-1) &&
      ts.isReturnStatement(block.statements.at(-1))
    ) {
      return false;
    }
    return true;
  });
  const first = mainFlow[0];
  return first ? first.getEnd() : Number.POSITIVE_INFINITY;
};

const loadingSetterFrom = (sourceFile, loadingAttr) => {
  if (!loadingAttr?.initializer || !ts.isJsxExpression(loadingAttr.initializer)) return null;
  const expr = loadingAttr.initializer.expression;
  if (!expr || !ts.isIdentifier(expr)) return null;
  const name = expr.text;
  return `set${name[0].toUpperCase()}${name.slice(1)}`;
};

const collectRequests = ({
  startEntry,
  startNode,
  byRel,
  apiMethods,
  authMethods,
  closeTarget = null,
  loadingSetter = null,
  limitedParams = new Set(),
  visited = new Set()
}) => {
  const requests = [];
  const visitKey = `${startEntry.rel}:${startNode.getStart(startEntry.sourceFile)}:${[...limitedParams].join()}`;
  if (visited.has(visitKey)) return requests;
  visited.add(visitKey);

  const apiEntry = byRel.get(API_FILE);
  const authEntry = byRel.get(AUTH_FILE);
  const locals = indexLocalFunctions(startEntry.sourceFile);
  const imports = importedSymbolsOf(startEntry, byRel);
  const hookModules = [
    byRel.get('Web/src/contexts/EventContext.tsx'),
    byRel.get('Web/src/contexts/ClientGroupContext.tsx'),
    byRel.get('Web/src/contexts/AuthContext.tsx'),
    byRel.get('Web/src/components/features/user/useUserAccounts.ts'),
    byRel.get(
      'Web/src/components/features/management/schedules/scheduled-prefill/useScheduledPrefillContainers.ts'
    )
  ].filter(Boolean);
  const hookFunctions = new Map();
  for (const mod of hookModules) {
    for (const [name, fn] of indexLocalFunctions(mod.sourceFile)) {
      if (!hookFunctions.has(name)) hookFunctions.set(name, { entry: mod, node: fn });
    }
  }

  if (ts.isIdentifier(startNode) && startNode.text === 'onConfirm') {
    for (const caller of propCallersOf(startEntry, byRel)) {
      const target = unwrapConfirmRoot(caller.entry, caller.initializer);
      if (target) {
        requests.push(
          ...collectRequests({
            startEntry: caller.entry,
            startNode: target,
            byRel,
            apiMethods,
            authMethods,
            visited
          })
        );
      }
    }
    return requests;
  }

  const cutoff = releasePosition(startEntry.sourceFile, startNode, closeTarget, loadingSetter);

  for (const call of collectNodes(startNode, ts.isCallExpression)) {
    if (isFireAndForget(call, startNode)) continue;
    // Skip follow-ups that only execute after the dialog closed or cleared its loading flag.
    if (
      call.getStart(startEntry.sourceFile) > cutoff &&
      !ts.findAncestor(call, (ancestor) =>
        ancestor === startNode ? 'quit' : ts.isCatchClause(ancestor)
      )
    ) {
      continue;
    }
    const boundedHere = passesLimit(startEntry.sourceFile, call, startNode, limitedParams);
    const limitsFor = (target) =>
      limitedParamsOf(startEntry.sourceFile, call, startNode, limitedParams, target);

    if (ts.isPropertyAccessExpression(call.expression)) {
      const receiver = call.expression.expression.getText(startEntry.sourceFile);
      const method = call.expression.name.text;
      if (receiver === 'ApiService') {
        if (!methodCallsFetch(apiEntry, apiMethods, method)) continue;
        requests.push({
          label: `ApiService.${method}`,
          bounded: boundedHere || methodHasTimeout(apiEntry, apiMethods, method)
        });
        continue;
      }
      if (receiver === 'authService') {
        if (!methodCallsFetch(authEntry, authMethods, method)) continue;
        requests.push({
          label: `authService.${method}`,
          bounded: boundedHere || methodHasTimeout(authEntry, authMethods, method)
        });
        continue;
      }
      const hooked = hookFunctions.get(method);
      if (hooked && (receiver === 'containers' || receiver === 'accountActions')) {
        requests.push(
          ...collectRequests({
            startEntry: hooked.entry,
            startNode: hooked.node,
            byRel,
            apiMethods,
            authMethods,
            limitedParams: limitsFor(hooked.node),
            visited
          })
        );
      }
      continue;
    }

    if (!ts.isIdentifier(call.expression)) continue;
    const name = call.expression.text;
    if (name === 'fetch') {
      const line =
        startEntry.sourceFile.getLineAndCharacterOfPosition(call.getStart(startEntry.sourceFile))
          .line + 1;
      requests.push({
        label: `fetch (${startEntry.rel}:${line})`,
        bounded: boundedHere
      });
      continue;
    }
    if (name === 'onConfirm') {
      for (const caller of propCallersOf(startEntry, byRel)) {
        const target = unwrapConfirmRoot(caller.entry, caller.initializer);
        if (target) {
          requests.push(
            ...collectRequests({
              startEntry: caller.entry,
              startNode: target,
              byRel,
              apiMethods,
              authMethods,
              limitedParams: limitsFor(target),
              visited
            })
          );
        }
      }
      continue;
    }
    const localFn = locals.get(name);
    if (localFn) {
      requests.push(
        ...collectRequests({
          startEntry,
          startNode: localFn,
          byRel,
          apiMethods,
          authMethods,
          limitedParams: limitsFor(localFn),
          visited
        })
      );
      continue;
    }
    const imported = imports.get(name);
    if (imported) {
      const importedFn = indexLocalFunctions(imported.entry.sourceFile).get(imported.name);
      if (importedFn) {
        requests.push(
          ...collectRequests({
            startEntry: imported.entry,
            startNode: importedFn,
            byRel,
            apiMethods,
            authMethods,
            limitedParams: limitsFor(importedFn),
            visited
          })
        );
      }
      continue;
    }
    const hooked = hookFunctions.get(name);
    if (hooked && name !== 'save') {
      requests.push(
        ...collectRequests({
          startEntry: hooked.entry,
          startNode: hooked.node,
          byRel,
          apiMethods,
          authMethods,
          limitedParams: limitsFor(hooked.node),
          visited
        })
      );
    }
  }
  return requests;
};

/**
 * Runs `run`, a dialog's confirm action, against a server that answers its change with `answer` and
 * never answers a read, then ends every deadline the page set. The dialog has to be unlocked by then.
 */
const checkUnlockWithoutReads = async ({
  name,
  controllers,
  answer,
  run,
  isReleased = () => true
}) => {
  controllers.length = 0;
  let changes = 0;
  const heldSignals = [];
  globalThis.fetch = (url, options = {}) => {
    if ((options.method ?? 'GET') !== 'GET') {
      changes += 1;
      return Promise.resolve(answer);
    }
    heldSignals.push(options.signal);
    return waitForAbort(url, options);
  };
  const settled = run().then(
    () => 'resolved',
    (error) => String(error)
  );
  const waited = await Promise.race([settled, turns(8).then(() => 'still hanging')]);
  const unlimited = heldSignals.filter(
    (signal) => !controllers.some((controller) => controller.signal === signal)
  ).length;
  for (const controller of controllers) controller.abort(TIMEOUT_ERROR());
  const outcome = await Promise.race([settled, turns(8).then(() => 'still hanging')]);
  if (changes === 0) return `${name}: sent no change request`;
  // Reads awaited together end with the first one that fails, so one with a limit hides one
  // without; the server can answer the first and leave the other open.
  if (outcome === 'still hanging' || (waited === 'still hanging' && unlimited > 0)) {
    return `${name}: dialog stayed locked on its follow-up list reads, ${unlimited} of ${heldSignals.length} have no AbortSignal.timeout`;
  }
  if (outcome !== 'resolved') return `${name}: ended with ${outcome}`;
  return isReleased() ? null : `${name}: busy state remained set after the action ended`;
};

test('every locking ConfirmationModal caller has a timeout or closes before waiting', () => {
  const byRel = loadWebSources();
  const apiMethods = indexMethods(byRel.get(API_FILE), 'ApiService');
  const authMethods = indexMethods(byRel.get(AUTH_FILE), 'AuthService');
  const lockingModals = [];
  const failures = [];

  for (const entry of byRel.values()) {
    if (!entry.rel.endsWith('.tsx') || !entry.text.includes('ConfirmationModal')) continue;
    for (const node of collectNodes(
      entry.sourceFile,
      (child) =>
        (ts.isJsxSelfClosingElement(child) || ts.isJsxOpeningElement(child)) &&
        child.tagName.getText(entry.sourceFile) === 'ConfirmationModal'
    )) {
      const attrs = new Map(
        node.attributes.properties
          .filter(ts.isJsxAttribute)
          .map((attr) => [attr.name.getText(entry.sourceFile), attr])
      );
      if (!attrs.has('loading')) continue;
      const line =
        entry.sourceFile.getLineAndCharacterOfPosition(node.getStart(entry.sourceFile)).line + 1;
      lockingModals.push(`${entry.rel}:${line}`);
      const onConfirmAttr = attrs.get('onConfirm');
      assert.ok(onConfirmAttr?.initializer, `${entry.rel}:${line}: missing onConfirm`);
      const handler = unwrapConfirmRoot(entry, onConfirmAttr.initializer);
      assert.ok(handler, `${entry.rel}:${line}: could not resolve onConfirm`);
      const closeTarget = closeSetterFrom(entry, attrs.get('onClose'));
      if (closesBeforeFirstWait(entry, handler, closeTarget)) {
        continue;
      }
      const resolvedHandler = ts.isFunctionLike(handler)
        ? unwrapSingleCall(entry.sourceFile, handler, indexLocalFunctions(entry.sourceFile))
        : handler;
      const requests = collectRequests({
        startEntry: entry,
        startNode: resolvedHandler,
        byRel,
        apiMethods,
        authMethods,
        closeTarget,
        loadingSetter: loadingSetterFrom(entry.sourceFile, attrs.get('loading'))
      });
      if (requests.length === 0) {
        failures.push(`${entry.rel}:${line}: found no reachable request behind locking modal`);
        continue;
      }
      const unbounded = [
        ...new Set(requests.filter((req) => !req.bounded).map((req) => req.label))
      ];
      if (unbounded.length > 0) {
        failures.push(`${entry.rel}:${line}: unbounded request(s): ${unbounded.join(', ')}`);
      }
    }
  }

  assert.ok(lockingModals.length > 0, 'no locking ConfirmationModal callers were found');
  assert.deepEqual(failures, [], failures.join('\n'));
});

test('every request behind a locking ConfirmationModal uses a 30 s or 120 s deadline and settles on timeout', async (t) => {
  const { timeouts, controllers } = stubTimeout(t);
  const api = await loadApi('confirmation-modal-timeouts');
  const shippedFetch = globalThis.fetch;
  const users = await openUsersPage();
  const failures = [];

  const authManagerFile = 'src/components/features/management/steam/AuthenticationManager.tsx';
  const regenerateSource = findSoleNode(
    parseSource(
      path.join(repository, 'Web', authManagerFile),
      sourceFiles(repository).find(({ file }) => normalizePath(file).endsWith(authManagerFile)).text
    ),
    'handleRegenerate',
    (node) => ts.isVariableDeclaration(node) && node.name.getText() === 'handleRegenerate'
  ).initializer.getText();
  let regenerating = false;
  const regenerateErrors = [];
  const runRegenerate = bindLifted(regenerateSource, {
    setRegenerating: (value) => {
      regenerating = value;
    },
    ApiService: {
      getFetchOptions: (options) => options,
      handleResponse: async (res) => res.json()
    },
    setShowRegenerateConfirm: () => undefined,
    setRotatedStageKey: () => undefined,
    setRotatedKey: () => undefined,
    setRegenerateError: (update) => regenerateErrors.push(shownText(update)),
    holdAuth: () => () => undefined,
    releaseRotationHoldRef: { current: null },
    releaseRotationHold: () => undefined,
    refreshAuth: async () => undefined,
    failedAttempt,
    ...shippedErrors,
    ...shippedLimits
  });

  const wipeDialog = mountSignInPane(
    () => ({
      authenticationEnabled: true,
      isMainAdmin: true,
      accountMode: 'apiKeyPassword',
      signInModeFromEnvironment: false,
      loginServices: [],
      holdAuth: () => () => undefined,
      refreshAuth: async () => undefined
    }),
    {
      ApiService: {
        getJsonFetchOptions: (_body, options) => options,
        handleResponse: async (res) => res.json()
      }
    }
  );
  const findWipeModal = () =>
    elementsIn(wipeDialog.drawOnce()).find(
      (el) =>
        el.type?.name === 'ConfirmationModal' &&
        el.props.title === 'user.accounts.confirm.wipeTitle'
    );

  try {
    globalThis.fetch = waitForAbort;
    const cases = [
      {
        name: 'ApiService.clearPersistentLogins',
        expectedMs: LONG_LIMIT_MS,
        run: () => api.clearPersistentLogins()
      },
      {
        name: 'ApiService.removeOrphanedDownloads',
        expectedMs: LONG_LIMIT_MS,
        run: () => api.removeOrphanedDownloads([1, 2])
      },
      {
        name: 'AuthenticationManager.handleRegenerate',
        expectedMs: LONG_LIMIT_MS,
        run: () => runRegenerate(),
        isReleased: () => regenerating === false
      },
      {
        name: 'ApiService.deleteEvent',
        expectedMs: STANDARD_LIMIT_MS,
        run: () => api.deleteEvent(7)
      },
      {
        name: 'ApiService.clearAllCache',
        expectedMs: STANDARD_LIMIT_MS,
        run: () => api.clearAllCache()
      },
      {
        name: 'ApiService.clearDatasourceCache',
        expectedMs: STANDARD_LIMIT_MS,
        run: () => api.clearDatasourceCache('primary')
      },
      {
        name: 'ApiService.setCacheRemovalMode',
        expectedMs: STANDARD_LIMIT_MS,
        run: () => api.setCacheRemovalMode('fast')
      },
      {
        name: 'ApiService.removeAllCorruptedChunks (all)',
        expectedMs: STANDARD_LIMIT_MS,
        run: () => api.removeAllCorruptedChunks('scan-1')
      },
      {
        name: 'ApiService.removeAllCorruptedChunks (selected)',
        expectedMs: STANDARD_LIMIT_MS,
        run: () => api.removeAllCorruptedChunks('scan-1', ['steam'])
      },
      {
        name: 'ApiService.removeCorruptedChunks',
        expectedMs: STANDARD_LIMIT_MS,
        run: () => api.removeCorruptedChunks('steam', 'scan-1')
      },
      {
        name: 'ApiService.removeServiceFromDatasourceLogs',
        expectedMs: STANDARD_LIMIT_MS,
        run: () => api.removeServiceFromDatasourceLogs('primary', 'steam')
      },
      {
        name: 'ApiService.runAllSchedules',
        expectedMs: STANDARD_LIMIT_MS,
        run: () => api.runAllSchedules()
      },
      {
        name: 'ApiService.resetSchedules',
        expectedMs: STANDARD_LIMIT_MS,
        run: () => api.resetSchedules()
      },
      {
        name: 'ApiService.deleteScheduledPrefillSchedule',
        expectedMs: STANDARD_LIMIT_MS,
        run: () => api.deleteScheduledPrefillSchedule('steam', 'sched-1')
      },
      {
        name: 'ApiService.deleteClientGroup',
        expectedMs: STANDARD_LIMIT_MS,
        run: () => api.deleteClientGroup(3)
      },
      {
        name: 'ApiService.resetSelectedTables',
        expectedMs: STANDARD_LIMIT_MS,
        run: () => api.resetSelectedTables(['Downloads'])
      },
      {
        name: 'ApiService.terminateAllPrefillSessions',
        expectedMs: STANDARD_LIMIT_MS,
        run: () => api.terminateAllPrefillSessions('reason')
      },
      {
        name: 'ApiService.banPrefillUserBySession',
        expectedMs: STANDARD_LIMIT_MS,
        run: () => api.banPrefillUserBySession('session-1', 'reason')
      },
      {
        name: 'ApiService.liftPrefillBan',
        expectedMs: STANDARD_LIMIT_MS,
        run: () => api.liftPrefillBan(5)
      },
      {
        name: 'ApiService.updateEvictionSettings',
        expectedMs: STANDARD_LIMIT_MS,
        run: () => api.updateEvictionSettings('remove')
      },
      {
        name: 'ApiService.removeAllEvicted',
        expectedMs: STANDARD_LIMIT_MS,
        run: () => api.removeAllEvicted()
      },
      {
        name: 'ApiService.bulkResetSessionsToDefaults',
        expectedMs: STANDARD_LIMIT_MS,
        run: () => api.bulkResetSessionsToDefaults()
      },
      {
        name: 'ApiService.bulkClearGuestSessions',
        expectedMs: STANDARD_LIMIT_MS,
        run: () => api.bulkClearGuestSessions()
      },
      {
        name: 'ApiService.revokeSession',
        expectedMs: STANDARD_LIMIT_MS,
        run: () => api.revokeSession('session-1')
      },
      {
        name: 'ApiService.deleteSession',
        expectedMs: STANDARD_LIMIT_MS,
        run: () => api.deleteSession('session-1')
      },
      {
        name: 'ApiService.removeGameFromCache',
        expectedMs: STANDARD_LIMIT_MS,
        run: () => api.removeGameFromCache(730)
      },
      {
        name: 'ApiService.removeEpicGameFromCache',
        expectedMs: STANDARD_LIMIT_MS,
        run: () => api.removeEpicGameFromCache('Fortnite', 'fn-1')
      },
      {
        name: 'ApiService.removeNamedGameFromCache',
        expectedMs: STANDARD_LIMIT_MS,
        run: () => api.removeNamedGameFromCache('xbox', 'Halo', 'halo-1')
      },
      {
        name: 'ApiService.removeServiceFromCache',
        expectedMs: STANDARD_LIMIT_MS,
        run: () => api.removeServiceFromCache('steam')
      },
      {
        name: 'ApiService.removeEvictedForGame',
        expectedMs: STANDARD_LIMIT_MS,
        run: () => api.removeEvictedForGame(730)
      },
      {
        name: 'ApiService.removeEvictedForEpicGame',
        expectedMs: STANDARD_LIMIT_MS,
        run: () => api.removeEvictedForEpicGame('fn-1')
      },
      {
        name: 'ApiService.removeEvictedForNamedGame',
        expectedMs: STANDARD_LIMIT_MS,
        run: () => api.removeEvictedForNamedGame('xbox', 'Halo', 'halo-1')
      },
      {
        name: 'ApiService.removeEvictedForService',
        expectedMs: STANDARD_LIMIT_MS,
        run: () => api.removeEvictedForService('steam')
      },
      {
        name: 'ApiService.removeUnmappedFiles',
        expectedMs: STANDARD_LIMIT_MS,
        run: () => api.removeUnmappedFiles(10, 1024)
      },
      {
        name: 'useUserAccounts.deleteAccount',
        expectedMs: STANDARD_LIMIT_MS,
        run: () => ACCOUNT_WRITES[3].save(users.page.drawOnce())
      },
      {
        name: 'SignInPane.wipeAccounts',
        expectedMs: LONG_LIMIT_MS,
        run: () => findWipeModal().props.onConfirm(),
        isReleased: () => findWipeModal()?.props.loading === false
      }
    ];
    assert.ok(cases.length > 0, 'no confirmation modal requests were checked');

    await quietConsole(async () => {
      for (const entry of cases) {
        failures.push(...(await checkDeadline({ ...entry, timeouts, controllers })));
      }
    });
  } finally {
    wipeDialog.unmount();
    users.page.unmount();
    globalThis.fetch = shippedFetch;
  }

  assert.deepEqual(failures, [], failures.join('\n'));
});

test('post-change list reads do not hold confirmation dialogs locked without a deadline', async (t) => {
  const { controllers } = stubTimeout(t);
  const api = await loadApi('confirmation-modal-list-reads');
  const shippedFetch = globalThis.fetch;
  t.after(() => {
    globalThis.fetch = shippedFetch;
  });
  const failures = [];
  const check = async (options) => {
    const issue = await quietConsole(() => checkUnlockWithoutReads({ controllers, ...options }));
    if (issue) failures.push(issue);
  };

  // EventContext.deleteEvent reads the event lists again after its change.
  globalThis.fetch = waitForAbort;
  const eventsPage = mountEvents(() => ({ ApiService: api }));
  try {
    const initial = eventsPage.drawOnce();
    await eventsPage.settle();
    await check({
      name: 'EventContext.deleteEvent',
      answer: reply(200, {}),
      run: () => initial.deleteEvent(1)
    });
  } finally {
    eventsPage.unmount();
  }

  // SchedulesSection handleResetDefaults and handleRunAll read the schedules again.
  const schedulesFile = 'src/components/features/management/schedules/SchedulesSection.tsx';
  const fetchSchedulesSource = liftHookCallback(
    schedulesFile,
    'useCallback',
    'ApiService.getSchedules()'
  );
  for (const [label, marker] of [
    ['SchedulesSection.handleResetDefaults', 'ApiService.resetSchedules()'],
    ['SchedulesSection.handleRunAll', 'ApiService.runAllSchedules()']
  ]) {
    let busy = false;
    const setBusy = (value) => {
      busy = value;
    };
    const isFetchingRef = { current: null };
    const pendingRefetchRef = { current: false };
    const signalrGenerationRef = { current: 0 };
    const fetchSchedules = bindLifted(fetchSchedulesSource, {
      mockMode: false,
      isFetchingRef,
      pendingRefetchRef,
      signalrGenerationRef,
      ApiService: api,
      readSchedules: (rows) => rows,
      setSchedules: () => undefined,
      setError: () => undefined,
      ...shippedErrors
    });
    const handler = bindLifted(liftHookCallback(schedulesFile, 'useCallback', marker), {
      ApiService: api,
      fetchSchedules,
      flashAll: () => undefined,
      addNotification: () => undefined,
      notifySuccess: () => undefined,
      notifyError: () => undefined,
      t: (key) => key,
      setResetting: setBusy,
      setResetConfirmOpen: () => undefined,
      setResetError: () => undefined,
      setRunningAll: setBusy,
      setRunAllConfirmOpen: () => undefined,
      setRunAllError: () => undefined,
      failedAttempt,
      ...shippedErrors
    });
    await check({
      name: label,
      answer: reply(200, { triggeredCount: 1, alreadyRunningCount: 0, skippedCount: 0 }),
      run: () => handler(),
      isReleased: () => !busy
    });
  }

  // PrefillSessionsSection handleTerminateAll and handleBanBySession await loadSessions/loadBans
  // in finally even when the action is refused and the confirmation dialog stays open.
  const sessionsFile = 'src/components/features/management/sections/PrefillSessionsSection.tsx';
  const sessionsSource = parseSource(
    path.join(repository, 'Web', sessionsFile),
    sourceFiles(repository).find(({ file }) => normalizePath(file).endsWith(sessionsFile)).text
  );
  const readVarArrow = (name) =>
    findSoleNode(
      sessionsSource,
      name,
      (node) => ts.isVariableDeclaration(node) && node.name.getText(sessionsSource) === name
    ).initializer;
  const loadSessionsSource = readVarArrow('loadSessions').arguments[0].getText(sessionsSource);
  const loadBansSource = readVarArrow('loadBans').arguments[0].getText(sessionsSource);
  for (const [label, actionName] of [
    ['PrefillSessionsSection.handleTerminateAll', 'handleTerminateAll'],
    ['PrefillSessionsSection.handleBanBySession', 'handleBanBySession']
  ]) {
    let busy = false;
    const setBusy = (value) => {
      busy = Boolean(value);
    };
    const loadSessions = bindLifted(loadSessionsSource, {
      sessionsRequestRef: { current: 0 },
      mockMode: false,
      setSessions: () => undefined,
      setAnsweredFilters: () => undefined,
      setActiveSessions: () => undefined,
      setTotalCount: () => undefined,
      setHasLoadedSessions: () => undefined,
      setLoadingSessions: () => undefined,
      snapshotSessionPushes: () => new Map(),
      sessionPushesRef: { current: new Map() },
      ApiService: api,
      page: 1,
      pageSize: 20,
      statusFilter: '',
      platformFilter: 'all',
      pushedSessionsSince: () => [],
      overlayPushedSessions: (rows) => rows,
      setSessionsError: () => undefined,
      setCacheRoute: () => undefined,
      newestHistoryReadRef: { current: new Map() },
      storeHistory: () => undefined,
      finishHistoryRead: () => undefined,
      ...shippedErrors
    });
    const loadBans = bindLifted(loadBansSource, {
      mockMode: false,
      sessionType: 'admin',
      bansRequestRef: { current: 0 },
      setLoadingBans: () => undefined,
      ApiService: api,
      setBansError: () => undefined,
      setBans: () => undefined,
      setHasLoadedBans: () => undefined,
      ...shippedErrors
    });
    const action = bindLifted(readVarArrow(actionName).getText(sessionsSource), {
      setTerminatingAll: setBusy,
      setBanningSession: setBusy,
      banConfirm: { sessionId: 'guest-1', reason: '' },
      failedWith,
      ApiService: api,
      onSuccess: () => undefined,
      onError: () => undefined,
      setTerminateAllConfirm: () => undefined,
      setTerminateAllError: () => undefined,
      setBanConfirm: () => undefined,
      loadSessions,
      loadBans,
      t: (key) => key,
      ...shippedErrors
    });
    await check({
      name: label,
      answer: bareAnswer(500),
      run: () => action(),
      isReleased: () => !busy
    });
  }

  // ScheduledPrefillSharedSettingsModal stays locked until
  // useScheduledPrefillContainers.clearLogins resolves.
  const containersFile =
    'src/components/features/management/schedules/scheduled-prefill/useScheduledPrefillContainers.ts';
  const { SCHEDULED_PREFILL_SERVICE_RUN_ORDER, SCHEDULED_PREFILL_ACCOUNT_SERVICE_IDS } =
    await import(
      await compileToUrl(
        '../src/components/features/management/schedules/scheduled-prefill/constants.ts',
        {
          '@components/features/prefill/hooks/prefillConstants': await compileToUrl(
            '../src/components/features/prefill/hooks/prefillConstants.ts'
          )
        }
      )
    );
  const containersSource = parseSource(
    path.join(repository, 'Web', containersFile),
    sourceFiles(repository).find(({ file }) => normalizePath(file).endsWith(containersFile)).text
  );
  const readContainersVar = (name) =>
    findSoleNode(
      containersSource,
      name,
      (node) => ts.isVariableDeclaration(node) && node.name.getText(containersSource) === name
    ).initializer;
  const loadPersistentContainers = bindLifted(
    liftHookCallback(containersFile, 'useCallback', 'const nextContainers'),
    {
      mergePrefillRuns: (prev) => prev,
      dropUnlistedFinishedRuns: (_prev, next) => next,
      persistentContainersRequestRef: { current: null },
      persistentContainersRef: { current: null },
      ApiService: api,
      setLoadingPersistentContainers: () => undefined,
      setRetryingPersistentContainers: () => undefined,
      setPersistentContainers: () => undefined,
      setPersistentError: () => undefined,
      unansweredCancelsRef: { current: new Set() },
      failedAttempt,
      ...shippedErrors
    }
  );
  const loadIntegrationLoginAvailability = bindLifted(
    readContainersVar('readIntegrationLoginAvailability').arguments[0].getText(containersSource),
    {
      integrationLoginRequestRef: { current: null },
      privateAvailabilityIdentityRef: { current: 'id' },
      canUseSavedLogin: true,
      requiresIndividualAccount: false,
      integrationLoginAvailabilityIdentityRef: { current: '' },
      setLoadingIntegrationLoginAvailability: () => undefined,
      SCHEDULED_PREFILL_ACCOUNT_SERVICE_IDS,
      ApiService: api,
      getPersistentServiceId: (key) => key,
      ...shippedErrors,
      setIntegrationLoginAvailabilityByService: () => undefined,
      setIntegrationLoginErrors: () => undefined,
      setIntegrationLoginAvailabilityIdentity: () => undefined,
      setIntegrationLoginErrorsIdentity: () => undefined
    }
  );
  const clearLogins = bindLifted(readContainersVar('clearLogins').getText(containersSource), {
    ApiService: api,
    SCHEDULED_PREFILL_SERVICE_RUN_ORDER,
    resetPersistentLoginState: () => undefined,
    getPersistentServiceId: (key) => key,
    login: { current: new Map() },
    setPersistentLoginTarget: () => undefined,
    loadPersistentContainers,
    loadIntegrationLoginAvailability,
    normalizePersistentLoginClearResults: (rows) => rows
  });
  await check({
    name: 'useScheduledPrefillContainers.clearLogins',
    answer: reply(200, []),
    run: () => clearLogins()
  });

  assert.deepEqual(failures, [], failures.join('\n'));
});

test('a repeated delete that answers 404 after a timeout counts as deleted', async (t) => {
  const { controllers } = stubTimeout(t);
  const api = await loadApi('confirmation-modal-delete-404');
  const shippedFetch = globalThis.fetch;
  const failures = [];

  // The first delete gets no answer, so only its own deadline can end it.
  const runDeleteRetry = async (label, runDelete) => {
    controllers.length = 0;
    globalThis.fetch = waitForAbort;
    const attempt = runDelete();
    await turns(3);
    for (const controller of controllers) controller.abort(TIMEOUT_ERROR());
    const first = await Promise.race([attempt, turns(8).then(() => null)]);
    if (first === null) {
      failures.push(`${label}: dialog stayed locked, its delete has no AbortSignal.timeout`);
      return;
    }
    if (first.closed) {
      failures.push(`${label}: first attempt closed the dialog despite TimeoutError`);
      return;
    }
    globalThis.fetch = async () => bareAnswer(404);
    const second = await runDelete();
    if (!second.closed) {
      failures.push(`${label}: repeated delete answering 404 failed with "${second.error}"`);
    }
  };

  const eventFile = 'src/components/features/events/EventModal.tsx';
  let eventConfirmOpen = true;
  const eventErrors = [];
  const deleteEventHandler = bindLifted(
    liftHookCallback(eventFile, 'useCallback', 'await deleteEvent('),
    {
      shownEvent: { id: 7 },
      savingRef: { current: false },
      deletingRef: { current: false },
      setDeleting: () => undefined,
      deleteEvent: (id) => api.deleteEvent(id),
      setShowDeleteConfirm: (value) => {
        eventConfirmOpen = value;
      },
      onSave: () => undefined,
      setDeleteError: (update) => eventErrors.push(shownText(update)),
      t: (key) => key,
      failedWith,
      ...shippedErrors
    }
  );

  const clientsFile = 'src/components/features/management/sections/ClientsSection.tsx';
  let clientConfirm = { id: 3, nickname: 'Desk' };
  const clientErrors = [];
  const clientsSource = parseSource(
    path.join(repository, 'Web', clientsFile),
    sourceFiles(repository).find(({ file }) => normalizePath(file).endsWith(clientsFile)).text
  );
  const deleteClientHandler = bindLifted(
    findSoleNode(
      clientsSource,
      'confirmDeleteGroup',
      (node) =>
        ts.isVariableDeclaration(node) && node.name.getText(clientsSource) === 'confirmDeleteGroup'
    ).initializer.getText(clientsSource),
    {
      deleteConfirmGroup: clientConfirm,
      deletingGroup: false,
      setDeletingGroup: () => undefined,
      deletedHereRef: { current: null },
      deleteClientGroup: (id) => api.deleteClientGroup(id),
      onSuccess: () => undefined,
      onError: () => assert.fail('a popup repeats what the open dialog says'),
      setDeleteGroupError: (update) => clientErrors.push(shownText(update)),
      failedWith,
      t: (key) => key,
      setDeleteConfirmGroup: (value) => {
        clientConfirm = value;
      },
      ...shippedErrors
    }
  );

  const detailFile =
    'src/components/features/management/schedules/scheduled-prefill/ScheduledPrefillScheduleDetail.tsx';
  let deleteTarget = { serviceKey: 'steam', scheduleId: 'sched-1' };
  const detailErrors = [];
  const detailTargetRef = { current: deleteTarget };
  const detailSource = parseSource(
    path.join(repository, 'Web', detailFile),
    sourceFiles(repository).find(({ file }) => normalizePath(file).endsWith(detailFile)).text
  );
  const deleteScheduleHandler = bindLifted(
    findSoleNode(
      detailSource,
      'remove',
      (node) => ts.isVariableDeclaration(node) && node.name.getText(detailSource) === 'remove'
    ).initializer.getText(detailSource),
    {
      deleteTarget,
      deleteTargetRef: detailTargetRef,
      pending: { current: new Set() },
      setPendingKeys: () => undefined,
      ApiService: api,
      getPersistentServiceId: (key) => key,
      records: { current: new Map() },
      revision: { current: 0 },
      setConfig: () => undefined,
      setSchedule: () => undefined,
      setDeleteTarget: (value) => {
        deleteTarget = value;
        detailTargetRef.current = value;
      },
      setDeleteFailure: (update) => detailErrors.push(shownText(update)),
      refreshSchedule: async () => undefined,
      rowRefs: { current: new Map() },
      addTriggerRef: { current: null },
      actionsRef: { current: null },
      baseKey: 'config',
      failedWith,
      ...shippedErrors,
      notifyError: (msg) => detailErrors.push(msg),
      t: (key) => key
    }
  );

  const sessionsDialogFile = 'src/components/features/user/SessionDialogs.tsx';
  const sessionDialogErrors = [];
  let sessionDeleteClosed = false;
  const sessionDialogSource = parseSource(
    path.join(repository, 'Web', sessionsDialogFile),
    sourceFiles(repository).find(({ file }) => normalizePath(file).endsWith(sessionsDialogFile))
      .text
  );
  const deleteSessionHandler = bindLifted(
    findSoleNode(
      sessionDialogSource,
      'confirmDeleteSession',
      (node) =>
        ts.isVariableDeclaration(node) &&
        node.name.getText(sessionDialogSource) === 'confirmDeleteSession'
    ).initializer.getText(sessionDialogSource),
    {
      deleting: { id: 'session-1' },
      deleteInFlight: false,
      setDeleteInFlight: () => undefined,
      ApiService: api,
      onSessionsChange: () => undefined,
      onDeleteClose: () => {
        sessionDeleteClosed = true;
      },
      setDeleteError: (update) => sessionDialogErrors.push(shownText(update)),
      failedWith,
      notifyError: (_message, _error, { silent }) =>
        assert.equal(silent, true, 'a popup repeats what the open dialog says'),
      t: (key) => key,
      ...shippedErrors
    }
  );

  const accountHookFile = 'src/components/features/user/useUserAccounts.ts';
  const accountHookStore = hookStore({ effects: false });
  const accountDeleteHook = bindLifted(
    findSoleNode(
      parseSource(
        path.join(repository, 'Web', accountHookFile),
        sourceFiles(repository).find(({ file }) => normalizePath(file).endsWith(accountHookFile))
          .text
      ),
      'deleteAccount',
      (node) => ts.isVariableDeclaration(node) && node.name.getText() === 'deleteAccount'
    ).initializer.getText(),
    withStubs(accountHookFile, {
      ...accountHookStore.hooks,
      API_BASE: '/api',
      ApiService: api,
      ...shippedApiErrors,
      ...shippedLimits,
      accountsWriteRef: { current: 0 },
      setAccounts: () => undefined
    })
  );
  const accountDialogFile = 'src/components/features/user/AccountDialogs.tsx';
  const accountDialogSource = parseSource(
    path.join(repository, 'Web', accountDialogFile),
    sourceFiles(repository).find(({ file }) => normalizePath(file).endsWith(accountDialogFile)).text
  );
  let accountDeleteClosed = false;
  const accountDialogErrors = [];
  const deleteAccountHandler = bindLifted(
    findSoleNode(
      accountDialogSource,
      'runConfirmation',
      (node) =>
        ts.isVariableDeclaration(node) &&
        node.name.getText(accountDialogSource) === 'runConfirmation'
    ).initializer.getText(accountDialogSource),
    {
      deleteInProgressRef: { current: false },
      setBusyAccountId: () => undefined,
      deleteAccount: (account) => accountDeleteHook(account),
      onConfirmationClose: () => {
        accountDeleteClosed = true;
      },
      setDeleteError: (update) => accountDialogErrors.push(shownText(update)),
      failedWith,
      ...shippedErrors,
      notifyError: () => undefined,
      t: (key) => key
    }
  );

  try {
    await quietConsole(async () => {
      await runDeleteRetry('EventModal.handleDeleteConfirm', async () => {
        eventConfirmOpen = true;
        eventErrors.length = 0;
        await deleteEventHandler();
        return { closed: !eventConfirmOpen, error: eventErrors.at(-1) ?? '' };
      });
      await runDeleteRetry('ClientsSection.confirmDeleteGroup', async () => {
        clientConfirm = { id: 3, nickname: 'Desk' };
        clientErrors.length = 0;
        await deleteClientHandler();
        return { closed: clientConfirm === null, error: clientErrors.at(-1) ?? '' };
      });
      await runDeleteRetry('ScheduledPrefillScheduleDetail.remove', async () => {
        deleteTarget = { serviceKey: 'steam', scheduleId: 'sched-1' };
        detailTargetRef.current = deleteTarget;
        detailErrors.length = 0;
        await deleteScheduleHandler();
        return {
          closed: deleteTarget === null,
          error: detailErrors.at(-1) ?? 'delete confirmation stayed open'
        };
      });
      await runDeleteRetry('SessionDialogs.confirmDeleteSession', async () => {
        sessionDeleteClosed = false;
        sessionDialogErrors.length = 0;
        await deleteSessionHandler();
        return { closed: sessionDeleteClosed, error: sessionDialogErrors.at(-1) ?? '' };
      });
      await runDeleteRetry('AccountDialogs.runConfirmation', async () => {
        accountDeleteClosed = false;
        accountDialogErrors.length = 0;
        await deleteAccountHandler({ account: { id: 'account-bob', username: 'bob' } });
        return { closed: accountDeleteClosed, error: accountDialogErrors.at(-1) ?? '' };
      });
    });
  } finally {
    accountHookStore.unmount();
    globalThis.fetch = shippedFetch;
  }

  assert.deepEqual(failures, [], failures.join('\n'));
});
