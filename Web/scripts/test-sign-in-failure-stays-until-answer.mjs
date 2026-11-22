import assert from 'node:assert/strict';
import path from 'node:path';
import test from 'node:test';
import ts from 'typescript';
import {
  beforeFirstWait,
  collectNodes,
  failureSetters,
  isEmptyValue,
  isMethodCall,
  namesReadIn,
  normalizePath,
  parseSource,
  repository,
  sourceFiles
} from './source-contracts.mjs';
import { localFunction } from './transpile-module.mjs';

/**
 * The Steam, Epic and Xbox sign-in dialogs draw the last attempt's failure under the attempt's
 * status line, from the sign-in hook that runs the attempt. When the person submits a code again or
 * starts a new sign-in from the same dialog, that failure stays on screen until the new attempt
 * answers: clearing it at the click and drawing it again when the attempt fails too makes the
 * dialog shrink and grow back. Checked for every sign-in hook (`Web/src/hooks/use*Auth*.ts` and
 * `use*Login*.ts`): no async handler may set the failure back to empty before its first wait,
 * whether it clears it itself or through a function it calls first, in the hook (`resetAuthForm`),
 * in another hook it runs on (`coreActions.resetAuthForm()`) or in a store it imports
 * (`beginPersistentLoginStep`). A clear is a setter of the shown failure called with an empty value,
 * or a state update that writes an empty value under a failure's name (`error: null`).
 */

const SIGN_IN_HOOK = /^use\w*(Auth|Login)\w*\.ts$/;
// A field that holds a failure: `error`, `refusedCodeError` (not `confirmationErrorChallengeId`).
const FAILURE_FIELD = /(error|failure|refused)$/i;
// A call that writes state: a setter, `updatePersistentLoginState`, a store's `states.set`.
const STATE_UPDATE = /^(set|update)([A-Z]\w*)?$/;

/** The name a call calls: `name()` or `<object>.name()`. */
const calledName = (call) =>
  ts.isIdentifier(call.expression)
    ? call.expression.text
    : ts.isPropertyAccessExpression(call.expression)
      ? call.expression.name.text
      : null;

/** The name a hook gives a function: the variable it is assigned to, directly or through a hook. */
const nameOf = (sourceFile, handler) =>
  ts.findAncestor(handler, ts.isVariableDeclaration)?.name.getText(sourceFile) ??
  (ts.isFunctionDeclaration(handler) ? handler.name?.text : undefined) ??
  '(function)';

test('every sign-in dialog keeps its last failure on screen until the new attempt answers', () => {
  const files = sourceFiles()
    .filter(({ file }) => normalizePath(file).includes('/Web/src/'))
    .map(({ file, text }) => ({ file, text, sourceFile: null }));
  const parsed = (entry) => (entry.sourceFile ??= parseSource(entry.file, entry.text));
  const byBase = new Map();
  for (const entry of files) {
    const base = path.basename(entry.file).replace(/\.tsx?$/, '');
    byBase.set(base, [...(byBase.get(base) ?? []), entry]);
  }
  const hooks = files.filter(
    ({ file }) =>
      normalizePath(file).includes('/Web/src/hooks/') && SIGN_IN_HOOK.test(path.basename(file))
  );
  assert.ok(hooks.length > 0, 'no sign-in hook was found, so the rule checked nothing');

  // Per file: the setters of the state it hands out as `error`, and the files it imports.
  const facts = new Map();
  const factsOf = (entry) => {
    if (facts.has(entry)) return facts.get(entry);
    const sourceFile = parsed(entry);
    const shown = new Set();
    for (const property of collectNodes(
      sourceFile,
      (node) =>
        (ts.isPropertyAssignment(node) || ts.isShorthandPropertyAssignment(node)) &&
        node.name.getText(sourceFile) === 'error'
    ))
      for (const name of namesReadIn(sourceFile, property)) shown.add(name);
    const imported = collectNodes(sourceFile, ts.isImportDeclaration).flatMap((node) =>
      ts.isStringLiteral(node.moduleSpecifier)
        ? (byBase.get(node.moduleSpecifier.text.split('/').at(-1)) ?? [])
        : []
    );
    const result = { setters: failureSetters(sourceFile, shown), imported };
    facts.set(entry, result);
    return result;
  };

  // Whether `node` clears a shown failure at once.
  const clears = (entry, node) => {
    if (!ts.isCallExpression(node)) return false;
    const name = calledName(node);
    if (name === null) return false;
    if (
      factsOf(entry).setters.includes(name) &&
      node.arguments.length === 1 &&
      isEmptyValue(node.arguments[0])
    )
      return true;
    const sourceFile = parsed(entry);
    // A value written: the argument itself, or the object a constant of the file names.
    const written = (argument) => {
      if (!ts.isIdentifier(argument)) return argument;
      const [constant] = collectNodes(
        sourceFile,
        (inner) =>
          ts.isVariableDeclaration(inner) &&
          inner.name.getText(sourceFile) === argument.text &&
          inner.initializer !== undefined &&
          ts.isObjectLiteralExpression(inner.initializer)
      );
      return constant?.initializer ?? argument;
    };
    return (
      STATE_UPDATE.test(name) &&
      node.arguments.some(
        (argument) =>
          collectNodes(
            written(argument),
            (inner) =>
              ts.isPropertyAssignment(inner) &&
              FAILURE_FIELD.test(inner.name.getText(sourceFile)) &&
              isEmptyValue(inner.initializer)
          ).length > 0
      )
    );
  };
  // The function a call reaches: one of the file's own, else one of a file it imports.
  const resolve = (entry, call) => {
    const name = calledName(call);
    if (name === null) return null;
    for (const candidate of [entry, ...factsOf(entry).imported]) {
      const declared = localFunction(parsed(candidate), name);
      if (declared !== null && declared !== call) return { entry: candidate, declared };
    }
    return null;
  };
  const lineOf = (entry, node) => {
    const sourceFile = parsed(entry);
    return sourceFile.getLineAndCharacterOfPosition(node.getStart(sourceFile)).line + 1;
  };
  const where = (entry, node) =>
    `${normalizePath(path.relative(repository, entry.file))}:${lineOf(entry, node)}`;
  // Each clear a function makes before its first wait, its own and those of what it calls first.
  const clearsOf = (entry, handler, seen) => {
    if (seen.has(handler)) return [];
    seen.add(handler);
    const sourceFile = parsed(entry);
    const direct = beforeFirstWait(sourceFile, handler, (node) => clears(entry, node)).map(
      (node) => ({ entry, node })
    );
    const through = beforeFirstWait(
      sourceFile,
      handler,
      (node) => ts.isCallExpression(node) && !clears(entry, node)
    ).flatMap((call) => {
      const reached = resolve(entry, call);
      return reached === null
        ? []
        : clearsOf(reached.entry, reached.declared, seen).map((clear) => ({
            ...clear,
            via: [`${calledName(call)} (${where(entry, call)})`, ...(clear.via ?? [])]
          }));
    });
    return [...direct, ...through];
  };

  const wrong = [];
  let checked = 0;
  for (const entry of hooks) {
    const sourceFile = parsed(entry);
    // Functions that run when an answer arrives, not at a click: those handed to a hub's or an
    // element's `on`, `once`, `subscribe` or `addEventListener`, by name or written in place.
    const listeners = collectNodes(sourceFile, (node) =>
      isMethodCall(node, ['on', 'once', 'subscribe', 'addEventListener'])
    ).flatMap((call) => call.arguments);
    const listens = (handler) =>
      listeners.some(
        (argument) =>
          argument === handler ||
          (ts.isIdentifier(argument) && argument.text === nameOf(sourceFile, handler))
      );
    const handlers = collectNodes(
      sourceFile,
      (node) =>
        ts.isFunctionLike(node) &&
        (ts.getCombinedModifierFlags(node) & ts.ModifierFlags.Async) !== 0 &&
        !listens(node)
    );
    checked += handlers.length;
    for (const handler of handlers)
      for (const { entry: at, node, via } of clearsOf(entry, handler, new Set())) {
        const path = via ? ` through ${via.join(', then ')}` : '';
        wrong.push(
          `${where(entry, handler)} ${nameOf(sourceFile, handler)} clears the failure its sign-in dialog shows${path} (${node.getText(parsed(at)).split('\n')[0]} at ${where(at, node)}) at the click, before the attempt answers`
        );
      }
  }
  assert.ok(checked > 0, 'no sign-in hook has an async handler, so the rule checked nothing');
  assert.deepEqual(wrong, [], `a sign-in click removes the visible failure: ${wrong.join('; ')}`);
});
