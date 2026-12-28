import assert from 'node:assert/strict';
import { readdirSync, readFileSync, statSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import ts from 'typescript';
import { bindLifted, collectNodes, localFunction } from './transpile-module.mjs';

export { collectNodes };
export const repository = fileURLToPath(new URL('../../', import.meta.url));
export const normalizePath = (file) => file.replaceAll('\\', '/');

export function sourceFiles(root = repository) {
  const files = [];
  const excluded = new Set([
    'bin',
    'obj',
    'node_modules',
    'target',
    '.git',
    'wwwroot',
    'Migrations'
  ]);
  function walk(directory, extensions) {
    for (const entry of readdirSync(directory, { withFileTypes: true })) {
      const file = path.join(directory, entry.name);
      if (entry.isDirectory() && !excluded.has(entry.name)) walk(file, extensions);
      else if (
        entry.isFile() &&
        extensions.has(path.extname(entry.name)) &&
        !/\.(?:g|generated|Designer|test|spec)\./i.test(entry.name)
      )
        files.push(file);
    }
  }
  for (const [directory, extensions] of [
    ['Api/LancacheManager', new Set(['.cs'])],
    ['Web/src', new Set(['.ts', '.tsx'])],
    ['rust-processor/src', new Set(['.rs'])]
  ])
    walk(path.join(root, directory), extensions);
  if (!files.length) throw new Error('No shipped sources were found');
  return files.sort().map((file) => ({ file, text: readFileSync(file, 'utf8') }));
}

/** Every shipped `.tsx` file, with its path from the repository root as `shown`. */
export const shippedTsx = () =>
  sourceFiles()
    .filter(({ file }) => file.endsWith('.tsx'))
    .map(({ file, text }) => ({ shown: normalizePath(path.relative(repository, file)), text }));

/** Every `.css` file at `target`, a file or a folder walked to its end. */
export function* cssFiles(target) {
  if (statSync(target).isDirectory()) {
    for (const entry of readdirSync(target)) yield* cssFiles(path.join(target, entry));
  } else if (target.endsWith('.css')) {
    yield target;
  }
}

/** Removes block comments from CSS source text. */
export const stripCssComments = (css) => css.replace(/\/\*[\s\S]*?\*\//g, '');

/** Every innermost `selector { body }` rule of a stylesheet, comments removed. */
export const cssRules = (css) =>
  [...stripCssComments(css).matchAll(/([^{}]+)\{([^{}]*)\}/g)].map((match) => [match[1], match[2]]);

export function parseSource(file, text) {
  const source = ts.createSourceFile(
    file,
    text,
    ts.ScriptTarget.Latest,
    true,
    /\.tsx$/.test(file) ? ts.ScriptKind.TSX : ts.ScriptKind.TS
  );
  if (source.parseDiagnostics.length)
    throw new Error(
      ts.formatDiagnosticsWithColorAndContext(source.parseDiagnostics, {
        getCanonicalFileName: (name) => name,
        getCurrentDirectory: () => repository,
        getNewLine: () => '\n'
      })
    );
  return source;
}

/** The one type alias declaration named `name` in the parsed `sourceFile`. */
export const typeAlias = (sourceFile, name) => {
  const declarations = collectNodes(
    sourceFile,
    (node) => ts.isTypeAliasDeclaration(node) && node.name.text === name
  );
  assert.equal(declarations.length, 1, `${sourceFile.fileName} does not declare ${name} once`);
  return declarations[0];
};

/**
 * The string members of the type alias `name`, declared once in the parsed `sourceFile`: a union of
 * string literals, or a type built from them (an `Extract<...>` of a union).
 */
export const unionMembers = (sourceFile, name) => {
  const members = collectNodes(
    typeAlias(sourceFile, name).type,
    (node) => ts.isLiteralTypeNode(node) && ts.isStringLiteral(node.literal)
  ).map((node) => node.literal.text);
  assert.ok(members.length > 0, `${name} in ${sourceFile.fileName} names no string`);
  return members;
};

/**
 * The members of the type alias `name` when it is a closed union of string literals. Any other
 * member (`string`, another alias, a template) fails, so a check built on the list covers every
 * value the type allows.
 */
export const closedUnionMembers = (sourceFile, name) => {
  const { type } = typeAlias(sourceFile, name);
  assert.ok(ts.isUnionTypeNode(type), `${name} in ${sourceFile.fileName} is not a union`);
  return type.types.map((member) => {
    assert.ok(
      ts.isLiteralTypeNode(member) && ts.isStringLiteral(member.literal),
      `${name} in ${sourceFile.fileName} has a member that is not a string literal: ${member.getText(sourceFile)}`
    );
    return member.literal.text;
  });
};

/** Every JSX element with the given tag, as a map of attribute name to source text. */
export const attributesOf = (sourceFile, tagName) =>
  collectNodes(
    sourceFile,
    (node) =>
      (ts.isJsxSelfClosingElement(node) || ts.isJsxOpeningElement(node)) &&
      node.tagName.getText(sourceFile) === tagName
  ).map((node) =>
    Object.fromEntries(
      node.attributes.properties
        .filter((attribute) => ts.isJsxAttribute(attribute))
        .map((attribute) => [
          attribute.name.getText(sourceFile),
          attribute.initializer?.getText(sourceFile) ?? null
        ])
    )
  );

/** The attributes of `sourceFile`'s one `tag` element whose `target` text holds `target`, when given. */
export const dialogAttributes = (sourceFile, tag, target) => {
  const found = attributesOf(sourceFile, tag).filter(
    (attributes) => target === undefined || attributes.target.includes(target)
  );
  assert.equal(found.length, 1, `expected one ${tag} element, target text ${target}`);
  return found[0];
};

/**
 * The props a parent hands a child element (one `attributesOf` entry), each shipped expression read
 * on `state`.
 */
export const shippedProps = (attributes, state) => {
  const entries = Object.entries(attributes).map(
    ([name, text]) => `${name}: (${text.startsWith('{') ? text.slice(1, -1) : text})`
  );
  return bindLifted(`() => ({ ${entries.join(', ')} })`, state)();
};

/** The opening tag of a JSX element: the element itself when it closes itself. */
export const elementOpening = (element) =>
  ts.isJsxSelfClosingElement(element) ? element : element.openingElement;

/** The attribute `name` of a JSX element, or `undefined` when it has none (a fragment has none). */
export const attributeOf = (sourceFile, node, name) =>
  ts.isJsxFragment(node)
    ? undefined
    : elementOpening(node).attributes.properties.find(
        (property) => ts.isJsxAttribute(property) && property.name.getText(sourceFile) === name
      );

/** The tag of a JSX element, or `null` for a fragment or any other node. */
export const tagNameOf = (node) => {
  if (ts.isJsxSelfClosingElement(node)) return node.tagName.getText(node.getSourceFile());
  if (ts.isJsxElement(node)) return node.openingElement.tagName.getText(node.getSourceFile());
  return null;
};

/** Every `const [value, setValue] = useState(...)` or `useSaveFailure(...)` of a file, as value name to setter name. */
export const stateSetters = (sourceFile) =>
  new Map(
    collectNodes(
      sourceFile,
      (node) =>
        ts.isVariableDeclaration(node) &&
        ts.isArrayBindingPattern(node.name) &&
        node.initializer !== undefined &&
        ts.isCallExpression(node.initializer) &&
        /\buse(?:State|SaveFailure)$/.test(node.initializer.expression.getText(sourceFile))
    )
      .filter((node) => node.name.elements.length === 2)
      .map((node) => node.name.elements.map((element) => element.name.getText(sourceFile)))
  );

/**
 * Identifiers read in `node`, `node` itself included when it is one (a `[error]` dependency, a
 * `key={attempt}`), following the file's own functions it calls, one visit each.
 */
export const namesReadIn = (sourceFile, node, seen = new Set()) => {
  const names = new Set();
  const identifiers = collectNodes(node, ts.isIdentifier);
  if (ts.isIdentifier(node)) identifiers.unshift(node);
  for (const identifier of identifiers) {
    const name = identifier.text;
    names.add(name);
    if (seen.has(name)) continue;
    seen.add(name);
    const declared = localFunction(sourceFile, name);
    if (declared !== null)
      for (const inner of namesReadIn(sourceFile, declared, seen)) names.add(inner);
  }
  return names;
};

/** An empty value a setter or a state field is set back to: `null`, `false`, `undefined` or `''`. */
export const isEmptyValue = (value) =>
  value.kind === ts.SyntaxKind.NullKeyword ||
  value.kind === ts.SyntaxKind.FalseKeyword ||
  (ts.isIdentifier(value) && value.text === 'undefined') ||
  (ts.isStringLiteral(value) && value.text === '');

/** The function `node` runs in (`node` itself left out). */
const functionOf = (node) => ts.findAncestor(node.parent, ts.isFunctionLike);

/** The name a call calls: `name()` or `<object>.name()`. */
export const calledName = (call) =>
  ts.isIdentifier(call.expression)
    ? call.expression.text
    : ts.isPropertyAccessExpression(call.expression)
      ? call.expression.name.text
      : null;

/** A `<receiver>.<name>(...)` call. */
export const isMethodCall = (node, names) =>
  ts.isCallExpression(node) &&
  ts.isPropertyAccessExpression(node.expression) &&
  names.includes(node.expression.name.text);

/** A block or `case` whose last statement leaves it: a `return` or a `throw`. */
const leaves = (node) => {
  if (!ts.isBlock(node) && !ts.isCaseOrDefaultClause(node)) return false;
  const last = node.statements.at(-1);
  return last !== undefined && (ts.isReturnStatement(last) || ts.isThrowStatement(last));
};

/**
 * The nodes `matches` accepts that run in `handler`'s own body at the click, before a wait on the
 * way to them: no `await` of the handler starts before the node, except one inside a branch that
 * returns or throws before reaching it (an earlier step's retry, which ends the handler there). A
 * node counts whatever block holds it, unless that block ends in `return` without waiting (a
 * branch that sets its own outcome and sends nothing). A node inside a function the handler
 * declares runs later, so it does not count. In a handler that never waits itself, every node of
 * its own body counts.
 *
 * @param {ts.SourceFile} sourceFile The file `handler` is declared in.
 * @param {ts.Node} handler The function a retry or save click runs.
 * @param {(node: ts.Node) => boolean} matches The nodes looked for.
 * @returns {ts.Node[]} The nodes, in source order.
 */
export const beforeFirstWait = (sourceFile, handler, matches) => {
  const waits = collectNodes(
    handler,
    (node) => ts.isAwaitExpression(node) && functionOf(node) === handler
  );
  const holds = (outer, inner) =>
    outer.getStart(sourceFile) <= inner.getStart(sourceFile) && inner.getEnd() <= outer.getEnd();
  // A wait that starts first is on the way to `node` unless a block between it and the innermost
  // node holding both leaves before `node`.
  const waitsBefore = (node) =>
    waits.some((wait) => {
      // The expression a wait waits on runs before the wait does.
      if (wait.getStart(sourceFile) >= node.getStart(sourceFile) || holds(wait, node)) return false;
      for (let ancestor = wait.parent; !holds(ancestor, node); ancestor = ancestor.parent)
        // A `try` block that returns still hands a failed wait on to its `catch`.
        if (
          leaves(ancestor) &&
          !(ts.isTryStatement(ancestor.parent) && holds(ancestor.parent, node))
        )
          return false;
      return true;
    });
  const returnsWithoutWait = (node) => {
    for (let ancestor = node.parent; ancestor !== handler; ancestor = ancestor.parent) {
      if (ancestor === handler.body) return false;
      if (!ts.isBlock(ancestor) && !ts.isCaseOrDefaultClause(ancestor)) continue;
      const last = ancestor.statements.at(-1);
      if (
        last !== undefined &&
        ts.isReturnStatement(last) &&
        !waits.some((wait) => holds(ancestor, wait))
      )
        return true;
    }
    return false;
  };
  return collectNodes(
    handler,
    (node) =>
      matches(node) &&
      functionOf(node) === handler &&
      !waitsBefore(node) &&
      !returnsWithoutWait(node)
  );
};

/**
 * The calls in `handler` that set a shown failure back to empty (`null`, `false`, `undefined` or
 * `''`) before it first waits (see `beforeFirstWait`): the failure a retry click hides before the
 * retry answers.
 *
 * @param {ts.SourceFile} sourceFile The file `handler` is declared in.
 * @param {ts.Node} handler The function a retry or save click runs.
 * @param {string[]} failureSetters The setters of the states the failure is drawn from.
 * @returns {ts.CallExpression[]} The clearing calls, in source order.
 */
export const clearsBeforeFirstWait = (sourceFile, handler, failureSetters) =>
  beforeFirstWait(
    sourceFile,
    handler,
    (node) =>
      ts.isCallExpression(node) &&
      ts.isIdentifier(node.expression) &&
      failureSetters.includes(node.expression.text) &&
      node.arguments.length === 1 &&
      isEmptyValue(node.arguments[0])
  );

/** The name of a value that holds a failure: an error, a failure or a refusal. */
export const FAILURE_NAME = /error|failure|refused/i;

/** A drawn element: `<a>...</a>`, `<a />` or `<>...</>`. */
export const isMarkup = (node) =>
  ts.isJsxElement(node) || ts.isJsxSelfClosingElement(node) || ts.isJsxFragment(node);

/**
 * The setters `node` calls with a value on a failure path: inside a `catch` block, or inside the
 * function `.catch` takes or the second one `.then` takes. Empty values, empty lists and objects,
 * zero and update functions are not a failure's value.
 */
const failureWrites = (node) =>
  new Set(
    collectNodes(node, (call) => {
      if (
        !ts.isCallExpression(call) ||
        !ts.isIdentifier(call.expression) ||
        call.arguments.length !== 1
      )
        return false;
      const [value] = call.arguments;
      if (
        isEmptyValue(value) ||
        ts.isFunctionLike(value) ||
        (ts.isArrayLiteralExpression(value) && value.elements.length === 0) ||
        (ts.isObjectLiteralExpression(value) && value.properties.length === 0) ||
        (ts.isNumericLiteral(value) && value.text === '0')
      )
        return false;
      return (
        ts.findAncestor(call.parent, (ancestor) => {
          if (ancestor === node) return 'quit';
          if (ts.isCatchClause(ancestor)) return true;
          const chain = ancestor.parent;
          return (
            ts.isFunctionLike(ancestor) &&
            chain !== undefined &&
            ((isMethodCall(chain, ['catch']) && chain.arguments[0] === ancestor) ||
              (isMethodCall(chain, ['then']) && chain.arguments[1] === ancestor))
          );
        }) !== undefined
      );
    }).map((call) => call.expression.text)
  );

/**
 * The setters of the failure states among `names`: a state named as an error, failure or refusal,
 * or one the file writes on a failure path (a `{ failed: true }` outcome, a `countFailed` flag).
 *
 * @param {ts.SourceFile} sourceFile The component file.
 * @param {Set<string>} names The names the screen draws.
 * @returns {string[]} The setters, in declaration order.
 */
export const failureSetters = (sourceFile, names) => {
  if (!names.size) return [];
  const written = failureWrites(sourceFile);
  return [...stateSetters(sourceFile)]
    .filter(
      ([value, setter]) => names.has(value) && (FAILURE_NAME.test(value) || written.has(setter))
    )
    .map(([, setter]) => setter);
};

/**
 * Every call of `sourceFile` that hides a shown failure before the request that may draw it again
 * answers. Two kinds of function start such a request: an async function that waits, and a
 * function whose own body starts one with `.then`, `.catch` or `.finally`, an effect most often.
 * An effect also runs when its screen opens or changes subject, so in such a function only the
 * failures its own request writes on a failure path count.
 *
 * @param {ts.SourceFile} sourceFile The component file.
 * @param {string[]} setters The failure setters, from `failureSetters`.
 * @returns {ts.CallExpression[]} The clearing calls.
 */
export const failureClears = (sourceFile, setters) =>
  collectNodes(sourceFile, ts.isFunctionLike).flatMap((handler) => {
    if ((ts.getCombinedModifierFlags(handler) & ts.ModifierFlags.Async) !== 0)
      return collectNodes(handler, ts.isAwaitExpression).length > 0
        ? clearsBeforeFirstWait(sourceFile, handler, setters)
        : [];
    const starts = collectNodes(
      handler,
      (node) => isMethodCall(node, ['then', 'catch', 'finally']) && functionOf(node) === handler
    );
    if (!starts.length) return [];
    const own = failureWrites(handler);
    return clearsBeforeFirstWait(
      sourceFile,
      handler,
      setters.filter((setter) => own.has(setter))
    );
  });

/**
 * The names each component draws inside a dialog: an element with an `opened` prop. A component
 * drawn inside one (a setup step inside the setup gate) is dialog content, so all of its names
 * count. A value a dialog draws from a hook of the app (`const { testResult } = useSteamApiKey()`)
 * is drawn from that hook's file too, under the name the hook returns it by and the names its
 * returned value reads.
 *
 * @param {{ file: string, sourceFile: ts.SourceFile }[]} components The parsed `.tsx` files, and
 *   the `.ts` files of the hooks they call.
 * @returns {Map<object, Set<string>>} Each component or hook with a dialog's names, to those names.
 */
export const dialogNames = (components) => {
  const byName = new Map(
    components
      .filter((component) => component.file.endsWith('.tsx'))
      .map((component) => [path.basename(component.file, '.tsx'), component])
  );
  const hooks = new Map(
    components
      .filter((component) => /^use[A-Z]/.test(path.basename(component.file)))
      .map((component) => [path.basename(component.file).replace(/\.tsx?$/, ''), component])
  );
  const drawn = new Map();
  const nested = [];
  const add = (component, names) => {
    const known = drawn.get(component) ?? new Set();
    for (const name of names) {
      known.add(name);
      const inner = byName.get(name);
      if (inner && inner !== component) nested.push(inner);
    }
    drawn.set(component, known);
  };
  for (const component of components)
    for (const dialog of collectNodes(
      component.sourceFile,
      (node) =>
        (ts.isJsxSelfClosingElement(node) || ts.isJsxOpeningElement(node)) &&
        node.attributes.properties.some(
          (property) =>
            ts.isJsxAttribute(property) && property.name.getText(component.sourceFile) === 'opened'
        )
    ))
      add(
        component,
        namesReadIn(component.sourceFile, ts.isJsxOpeningElement(dialog) ? dialog.parent : dialog)
      );
  const whole = new Set();
  while (nested.length) {
    const component = nested.pop();
    if (whole.has(component)) continue;
    whole.add(component);
    add(component, namesReadIn(component.sourceFile, component.sourceFile));
  }
  for (const [component, names] of [...drawn]) {
    const { sourceFile } = component;
    for (const declaration of collectNodes(
      sourceFile,
      (node) =>
        ts.isVariableDeclaration(node) &&
        ts.isObjectBindingPattern(node.name) &&
        node.initializer !== undefined &&
        ts.isCallExpression(node.initializer) &&
        ts.isIdentifier(node.initializer.expression) &&
        hooks.has(node.initializer.expression.text)
    )) {
      const hook = hooks.get(declaration.initializer.expression.text);
      if (hook === component) continue;
      const returned = new Set();
      for (const element of declaration.name.elements) {
        if (!ts.isIdentifier(element.name) || !names.has(element.name.text)) continue;
        const property = (element.propertyName ?? element.name).getText(sourceFile);
        returned.add(property);
        for (const assignment of collectNodes(
          hook.sourceFile,
          (node) =>
            ts.isPropertyAssignment(node) &&
            node.name.getText(hook.sourceFile) === property &&
            ts.findAncestor(node, ts.isReturnStatement) !== undefined
        ))
          for (const name of namesReadIn(hook.sourceFile, assignment.initializer))
            returned.add(name);
      }
      if (!returned.size) continue;
      const known = drawn.get(hook) ?? new Set();
      for (const name of returned) known.add(name);
      drawn.set(hook, known);
    }
  }
  return drawn;
};

export function sourceProgram(sources) {
  const configPath = path.join(repository, 'Web/tsconfig.json');
  const config = ts.readConfigFile(configPath, ts.sys.readFile);
  if (config.error)
    throw new Error(ts.flattenDiagnosticMessageText(config.error.messageText, '\n'));
  const options = ts.parseJsonConfigFileContent(
    config.config,
    ts.sys,
    path.dirname(configPath)
  ).options;
  const host = ts.createCompilerHost(options);
  const originals = new Map(
    sources.map(({ file, text }) => [normalizePath(path.resolve(file)), text])
  );
  const read = host.readFile.bind(host);
  host.readFile = (file) => originals.get(normalizePath(path.resolve(file))) ?? read(file);
  const exists = host.fileExists.bind(host);
  host.fileExists = (file) => originals.has(normalizePath(path.resolve(file))) || exists(file);
  const program = ts.createProgram(
    sources.map(({ file }) => file),
    options,
    host
  );
  const diagnostics = program.getSyntacticDiagnostics();
  if (diagnostics.length)
    throw new Error(ts.flattenDiagnosticMessageText(diagnostics[0].messageText, '\n'));
  return program;
}

/** Keep token offsets and literal values, but exclude comment text from every consumer. */
export function tokens(source, file = 'source') {
  const result = [];
  let line = 1;
  let offset = 0;
  const expression =
    /\/\/[^\r\n]*|\/\*[\s\S]*?\*\/|r(#{0,})"[\s\S]*?"\1|"""[\s\S]*?"""|@?"(?:""|\\[\s\S]|[^"\\])*"|'(?:\\.|[^'\\])'|[A-Za-z_$][\w$]*|\d+(?:\.\d+)?|=>|\?\?|\|\||\?\.|[^\s]/g;
  for (const match of source.matchAll(expression)) {
    line += source.slice(offset, match.index).split('\n').length - 1;
    offset = match.index;
    const word = match[0];
    if (word.startsWith('//') || word.startsWith('/*')) continue;
    const literal = word.startsWith('"') || word.startsWith('@"') || word.startsWith("'");
    result.push({
      text: word,
      value: literal ? word.replace(/^@?["']|["']$/g, '') : undefined,
      offset: match.index,
      line
    });
  }
  const stack = [];
  for (let index = 0; index < result.length; index++) {
    const token = result[index];
    if (token.value !== undefined) continue;
    if (['{', '(', '['].includes(token.text)) stack.push(index);
    else if (['}', ')', ']'].includes(token.text)) {
      const opening = stack.pop();
      if (
        opening === undefined ||
        result[opening].text !== { '}': '{', ')': '(', ']': '[' }[token.text]
      )
        throw new Error(`${file}:${token.line}: unbalanced source delimiter`);
      token.pair = opening;
      result[opening].pair = index;
    }
  }
  if (stack.length) throw new Error(`${file}: unclosed source delimiter`);
  return result;
}

const KEY_PATH = /^[a-z][A-Za-z0-9]*(?:\.[A-Za-z0-9]+)+$/;

/**
 * The `errors.` and `signalr.` stage keys `entries` (`{ file, text }`; C# sources and `.ts`/`.tsx`
 * sources) emit, with constants, record prefixes and composed strings resolved: `keys` maps each
 * key to the file names that emit it, and `violations` lists every key that could not be resolved.
 */
export function readEmissions(entries) {
  const keys = new Map();
  const violations = [];
  const record = (key, file) => {
    if (!KEY_PATH.test(key)) return;
    if (!keys.has(key)) keys.set(key, new Set());
    keys.get(key).add(path.basename(file));
  };
  const constants = new Map();
  const prefixes = new Map();
  const parsed = entries
    .filter(({ file }) => !/\.tsx?$/.test(file))
    .map(({ file, text }) => ({ file, words: tokens(text, file) }));
  for (const { file, words } of parsed) {
    const scopes = [];
    for (let index = 0; index < words.length; index++) {
      while (scopes.length && index > scopes.at(-1).end) scopes.pop();
      if (['class', 'record', 'struct'].includes(words[index].text)) {
        let start = index + 2;
        while (start < words.length && !['{', ';'].includes(words[start].text)) start++;
        if (words[start]?.text === '{')
          scopes.push({ name: words[index + 1].text, end: words[start].pair });
      }
      words[index].scope = scopes.map((scope) => scope.name).join('.');
      if (
        words[index].text === 'const' &&
        words[index + 3]?.text === '=' &&
        words[index + 4]?.value !== undefined
      ) {
        const name = `${words[index].scope}.${words[index + 2].text}`;
        constants.set(`${file}:${name}`, words[index + 4].value);
        constants.set(name, words[index + 4].value);
        words[index + 4].constant = name;
      }
    }
  }
  for (const { words } of parsed) {
    for (let index = 0; index < words.length; index++) {
      if (words[index].text !== 'record' || words[index + 2]?.text !== '(') continue;
      const type = words[index + 1].text;
      const start = index + 2;
      const parameters = [];
      for (let field = start + 1; field < words[start].pair; field++)
        if ([',', ')'].includes(words[field + 1]?.text)) parameters.push(words[field].text);
      parameters.forEach((name, argument) => {
        if (!name.endsWith('Prefix')) return;
        const values = new Set();
        for (const entry of parsed)
          for (let offset = 0; offset < entry.words.length; offset++) {
            const sequence = entry.words;
            if (
              sequence[offset].text !== type ||
              sequence[offset + 2]?.text !== '=' ||
              sequence[offset + 3]?.text !== 'new' ||
              sequence[offset + 4]?.text !== '('
            )
              continue;
            const opening = offset + 4;
            const argumentsList = [[]];
            for (let item = opening + 1; item < sequence[opening].pair; item++) {
              if (sequence[item].text === ',') argumentsList.push([]);
              else {
                argumentsList.at(-1).push(sequence[item]);
                if (['(', '{', '['].includes(sequence[item].text)) item = sequence[item].pair;
              }
            }
            const value = argumentsList[argument];
            if (value?.length === 1 && value[0].value !== undefined) {
              values.add(value[0].value);
              value[0].prefix = true;
            } else violations.push(`Unresolved ${type}.${name} constructor argument`);
          }
        if (values.size) prefixes.set(`${type}.${name}`, values);
      });
    }
  }
  for (const { file, words } of parsed) {
    const receivers = new Map();
    for (let index = 0; index < words.length - 1; index++)
      if ([...prefixes.keys()].some((key) => key.startsWith(words[index].text + '.')))
        receivers.set(words[index + 1].text, words[index].text);
    const usedPrefixes = new Set();
    for (const token of words)
      for (const match of token.value?.matchAll(/\{([\w.]+)\}\./g) ?? [])
        usedPrefixes.add(`${token.scope}.${match[1]}`);
    function expand(expression, token) {
      const literal =
        constants.get(`${file}:${token.scope}.${expression}`) ?? constants.get(expression);
      if (literal !== undefined) return [literal];
      const member = expression.match(/^(\w+)\.(\w+)$/);
      if (member) {
        const values = prefixes.get(`${receivers.get(member[1])}.${member[2]}`);
        if (values) return [...values];
      }
      const call = expression.match(/^(\w+)\(/);
      if (call)
        for (let index = 0; index < words.length; index++) {
          if (
            words[index].text !== call[1] ||
            words[index - 1]?.text !== 'string' ||
            words[index + 1]?.text !== '('
          )
            continue;
          const start = words[index + 1].pair + 1;
          if (words[start]?.text !== '=>') continue;
          const values = [];
          for (let arm = start + 1; arm < words.length && words[arm].text !== ';'; arm++)
            if (words[arm].value !== undefined) values.push(words[arm].value);
          if (values.length) return values;
        }
      return undefined;
    }
    for (let index = 0; index < words.length; index++) {
      const token = words[index];
      if (
        token.value &&
        !token.prefix &&
        !usedPrefixes.has(token.constant) &&
        /^(?:errors|signalr)\./.test(token.value) &&
        !['+', '.'].includes(words[index + 1]?.text) &&
        !['StartsWith', 'Contains'].includes(words[index - 2]?.text)
      )
        record(token.value, file);
      if (token.value && words[index - 1]?.text === '$') {
        let values = [''];
        let offset = 0;
        let relevant = false;
        for (const match of token.value.matchAll(/\{([^{}]+)\}/g)) {
          const choices = expand(match[1], token);
          if (!choices) {
            values = [];
            break;
          }
          relevant ||= choices.some((choice) => /^(?:errors|signalr)\./.test(choice));
          values = values.flatMap((prefix) =>
            choices.map((choice) => prefix + token.value.slice(offset, match.index) + choice)
          );
          offset = match.index + match[0].length;
        }
        if (relevant || /^(?:[Tt]itle)?[Ss]tageKey$/.test(words[index - 3]?.text ?? '')) {
          if (!values.length)
            violations.push(`${normalizePath(file)}:${token.line}: unresolved composed stage key`);
          for (const value of values) record(value + token.value.slice(offset), file);
        }
      }
      if (
        !/^(?:[Tt]itle)?[Ss]tageKey$/.test(token.text) ||
        !['=', ':'].includes(words[index + 1]?.text)
      )
        continue;
      const expression = [];
      let end = index + 2;
      for (; end < words.length && ![',', ';', '}'].includes(words[end].text); end++)
        expression.push(words[end]);
      if (expression.some((word) => word.value !== undefined)) {
        for (const word of expression) if (word.value !== undefined) record(word.value, file);
        continue;
      }
      const name = expression.map((word) => word.text).join('');
      const value = constants.get(`${file}:${token.scope}.${name}`) ?? constants.get(name);
      if (value !== undefined) record(value, file);
      else if (/^[A-Z]\w*(?:\.[A-Z]\w*)*$/.test(name) && !/StageKey$/.test(name))
        violations.push(
          `${normalizePath(file)}:${token.line}: unresolved stage-key constant ${name}`
        );
    }
  }
  const scripts = entries.filter(({ file }) => /\.tsx?$/.test(file));
  const program = sourceProgram(scripts);
  const checker = program.getTypeChecker();
  const propertyValues = new Map();
  const prefixSymbols = new Set();
  function symbolOf(node) {
    let symbol = checker.getSymbolAtLocation(node);
    if (symbol?.flags & ts.SymbolFlags.Alias) symbol = checker.getAliasedSymbol(symbol);
    const declaration = symbol?.declarations?.[0];
    if (declaration && ts.isBindingElement(declaration)) {
      const owner = declaration.parent.parent;
      const receiver = ts.isVariableDeclaration(owner) ? owner.initializer : owner;
      if (receiver)
        symbol = checker
          .getTypeAtLocation(receiver)
          .getProperty(declaration.propertyName?.getText() ?? declaration.name.getText());
    }
    return symbol;
  }
  for (const { file } of scripts) {
    const source = program.getSourceFile(file);
    for (const node of collectNodes(source, (node) => ts.isTemplateExpression(node)))
      for (const span of node.templateSpans) {
        const symbol = symbolOf(span.expression);
        if (symbol) prefixSymbols.add(symbol);
      }
    for (const node of collectNodes(
      source,
      (node) => ts.isPropertyAssignment(node) && ts.isStringLiteral(node.initializer)
    )) {
      const symbol = checker.getContextualType(node.parent)?.getProperty(node.name.getText(source));
      if (!symbol) continue;
      if (!propertyValues.has(symbol)) propertyValues.set(symbol, new Set());
      propertyValues.get(symbol).add(node.initializer.text);
    }
  }
  function resolve(node, seen = new Set()) {
    if (!node || seen.has(node)) return undefined;
    seen.add(node);
    if (ts.isStringLiteral(node) || ts.isNoSubstitutionTemplateLiteral(node)) return [node.text];
    if (
      ts.isParenthesizedExpression(node) ||
      ts.isAsExpression(node) ||
      ts.isSatisfiesExpression(node)
    )
      return resolve(node.expression, seen);
    if (ts.isConditionalExpression(node)) {
      const yes = resolve(node.whenTrue, new Set(seen));
      const no = resolve(node.whenFalse, new Set(seen));
      return yes && no ? [...yes, ...no] : undefined;
    }
    if (ts.isBinaryExpression(node) && node.operatorToken.kind === ts.SyntaxKind.PlusToken) {
      const left = resolve(node.left, new Set(seen));
      const right = resolve(node.right, new Set(seen));
      return left && right
        ? left.flatMap((prefix) => right.map((suffix) => prefix + suffix))
        : undefined;
    }
    if (ts.isTemplateExpression(node)) {
      let values = [node.head.text];
      for (const span of node.templateSpans) {
        const choices = resolve(span.expression, new Set(seen));
        if (!choices) return undefined;
        values = values.flatMap((prefix) =>
          choices.map((choice) => prefix + choice + span.literal.text)
        );
      }
      return values;
    }
    const symbol = symbolOf(node);
    if (propertyValues.has(symbol)) return [...propertyValues.get(symbol)];
    for (const declaration of symbol?.declarations ?? [])
      if (ts.isVariableDeclaration(declaration) && declaration.initializer)
        return resolve(declaration.initializer, seen);
    const type = checker.getTypeAtLocation(node);
    const choices = type.isUnion() ? type.types : [type];
    if (choices.length && choices.every((choice) => choice.isStringLiteral()))
      return choices.map((choice) => choice.value);
    return undefined;
  }
  for (const { file } of scripts) {
    const source = program.getSourceFile(file);
    for (const node of collectNodes(source, (node) => ts.isStringLiteral(node))) {
      if (!/^(?:errors|signalr)\./.test(node.text)) continue;
      if (
        ts.isBinaryExpression(node.parent) &&
        node.parent.operatorToken.kind === ts.SyntaxKind.PlusToken
      )
        continue;
      if (
        ts.isCallExpression(node.parent) &&
        ts.isPropertyAccessExpression(node.parent.expression) &&
        ['startsWith', 'includes', 'replace'].includes(node.parent.expression.name.text)
      )
        continue;
      if (ts.isVariableDeclaration(node.parent) && prefixSymbols.has(symbolOf(node.parent.name)))
        continue;
      if (
        ts.isPropertyAssignment(node.parent) &&
        prefixSymbols.has(
          checker
            .getContextualType(node.parent.parent)
            ?.getProperty(node.parent.name.getText(source))
        )
      )
        continue;
      record(node.text, file);
    }
    for (const node of collectNodes(
      source,
      (node) =>
        ts.isTemplateExpression(node) ||
        (ts.isBinaryExpression(node) && node.operatorToken.kind === ts.SyntaxKind.PlusToken)
    )) {
      const values = resolve(node);
      if (values) {
        for (const value of values) if (/^(?:errors|signalr)\./.test(value)) record(value, file);
      } else if (
        /^[`"'](?:errors|signalr)\./.test(node.getText(source)) ||
        (ts.isTemplateExpression(node) &&
          node.templateSpans.some((span) =>
            resolve(span.expression)?.some((value) => /^(?:errors|signalr)\./.test(value))
          ))
      ) {
        violations.push(`${location(source, node)}: unresolved composed stage key`);
      }
    }
    for (const node of collectNodes(
      source,
      (node) =>
        ts.isPropertyAssignment(node) &&
        /^(?:titleStageKey|stageKey)$/.test(node.name.getText(source))
    )) {
      const values = resolve(node.initializer);
      if (values) values.forEach((value) => record(value, file));
      else if (
        ts.isIdentifier(node.initializer) &&
        /^[A-Z_][A-Z_0-9]*$/.test(node.initializer.text)
      )
        violations.push(
          `${location(source, node)}: unresolved stage-key constant ${node.initializer.text}`
        );
    }
  }
  return { keys, violations };
}

/** Strip the wrappers that sit between a declaration and its value. */
export function unwrap(node) {
  let current = node;
  while (
    current &&
    (ts.isParenthesizedExpression(current) ||
      ts.isAsExpression(current) ||
      ts.isSatisfiesExpression(current) ||
      ts.isNonNullExpression(current) ||
      ts.isTypeAssertionExpression(current))
  ) {
    current = current.expression;
  }
  return current;
}

/** Is this call t(...), i18n.t(...) or i18next.t(...)? */
export function isTranslationCall(node) {
  const callee = node.expression;
  if (ts.isIdentifier(callee)) return callee.text === 't';
  if (ts.isPropertyAccessExpression(callee) && callee.name.text === 't') {
    return (
      ts.isIdentifier(callee.expression) && ['i18n', 'i18next'].includes(callee.expression.text)
    );
  }
  return false;
}

/** Walk a JSON object recursively, collecting all leaf-node dot-paths. */
export function collectLeafPaths(obj, prefix = '') {
  const result = new Set();
  for (const [key, value] of Object.entries(obj)) {
    const path = prefix ? `${prefix}.${key}` : key;
    if (value !== null && typeof value === 'object' && !Array.isArray(value)) {
      for (const sub of collectLeafPaths(value, path)) result.add(sub);
    } else {
      result.add(path);
    }
  }
  return result;
}

export function location(source, node) {
  return `${normalizePath(source.fileName)}:${source.getLineAndCharacterOfPosition(node.getStart(source)).line + 1}`;
}

export function assertClean(violations) {
  if (violations.length) throw new Error(violations.join('\n'));
}
