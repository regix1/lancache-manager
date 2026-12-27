import { existsSync } from 'node:fs';
import { posix } from 'node:path';
import React from 'react';
import typescript from 'typescript';
import { compileTree, importsOf, make, parseSource } from './transpile-module.mjs';

/**
 * A shipped component drawn together with the feature components it draws, so a test reads what the
 * screen shows however those controls are split across files. Every component under
 * `src/components/features/` that a drawn file imports is compiled and drawn in place, on the same
 * hook store. A name in `shared` is bound as given; a plain `.ts` module of the app (a key table, a
 * helper) is the real module; any other import is a stub that draws nothing, so a test still reads
 * the props a `ui/` control was handed.
 */

/**
 * A page element that keeps its children and its parent, for code that builds elements with
 * `document.createElement`; it counts as on the page under `globalThis.document.body`.
 */
export function createEl() {
  const el = {
    className: '',
    hidden: false,
    children: [],
    parentNode: null,
    textContent: '',
    isConnected: false,
    style: {
      props: {},
      setProperty(name, value) {
        this.props[name] = value;
      }
    },
    offsetWidth: 160,
    offsetHeight: 48,
    appendChild(child) {
      this.children.push(child);
      child.parentNode = this;
      child.isConnected = this.isConnected || this === globalThis.document?.body;
      return child;
    },
    append(...nodes) {
      for (const node of nodes) {
        this.appendChild(node);
      }
    },
    replaceChildren(...nodes) {
      this.children = [];
      for (const node of nodes) {
        this.appendChild(node);
      }
    },
    remove() {
      if (!this.parentNode) return;
      const siblings = this.parentNode.children;
      siblings.splice(siblings.indexOf(this), 1);
      this.parentNode = null;
      this.isConnected = false;
    }
  };
  return el;
}

/** Draws nothing; the test reads the props it was handed from the element tree. */
export const inert = (name) => {
  const component = () => null;
  Object.defineProperty(component, 'name', { value: name });
  return component;
};

/** Draws its children in a plain `div`, for a frame or box whose own markup a test does not read. */
export const passThrough = ({ children }) => React.createElement('div', null, children);

/** Draws its children in a fragment, leaving no wrapper element in the markup. */
export const fragmentPassThrough = ({ children }) =>
  React.createElement(React.Fragment, null, children);

/** The shipped `ModalScrollLayout`, its scrollbar drawn by `passThrough`: the content, then the row. */
export const ModalScrollLayout = make(
  'src/components/ui/ModalScrollLayout.tsx',
  'ModalScrollLayout',
  {
    React,
    CustomScrollbar: passThrough
  }
);

/** What a drawn file reads of Demo Mode unless a test gives its own `useMockMode`. */
const DEMO_MODE_OFF = { useMockMode: () => ({ mockMode: false }) };

/**
 * Every name `file` imports draws nothing unless `bindings` gives it. `standIn(name)` gives what an
 * imported name the bindings leave out reads instead, when a test needs another stand-in. Demo Mode
 * is off.
 */
export const withStubs = (file, bindings, standIn = inert) => ({
  ...Object.fromEntries(importsOf(file).map(({ local }) => [local, standIn(local)])),
  ...DEMO_MODE_OFF,
  ...bindings
});

/**
 * Every element in a drawn tree, children and other element props included. Given `field`, a
 * render-prop child (`children` that is a function, as `FormField` takes) is called with it and
 * what it returns is walked too; left out, such a child is skipped. The loading layer of a
 * `HeldHeight` is hidden and only holds its room, so it is left out.
 */
export const elementsIn = (node, field = undefined) => {
  const found = [];
  const walk = (value) => {
    if (Array.isArray(value)) value.forEach(walk);
    else if (React.isValidElement(value)) {
      found.push(value);
      for (const [prop, child] of Object.entries(value.props)) {
        if (prop === 'loading' && value.type?.name === 'HeldHeight') continue;
        if (prop === 'children' && typeof child === 'function' && field !== undefined)
          walk(child(field));
        else walk(child);
      }
    }
  };
  walk(node);
  return found;
};

/** Every drawn element whose component is named `name` (a stand-in from `inert` keeps its name). */
export const ofType = (tree, name) =>
  elementsIn(tree).filter((element) => element.type?.name === name);

/** Whether an element carries the class `name`. */
export const hasClass = (element, name) =>
  typeof element.props?.className === 'string' && element.props.className.split(' ').includes(name);

/** Every drawn element that carries the class `name`. */
export const withClass = (tree, name) =>
  elementsIn(tree).filter((element) => hasClass(element, name));

/** The texts of every string child in a drawn tree. */
export const textsIn = (tree) =>
  elementsIn(tree).flatMap((element) =>
    [element.props.children].flat().filter((child) => typeof child === 'string')
  );

/** The colors the shared `Alert` draws a failure in (`Alert.tsx`). */
export const ERROR_COLORS = ['error'];

/** The shared `Alert` boxes of a drawn tree that are drawn in an error color. */
export const errorAlertsIn = (tree) =>
  elementsIn(tree).filter(
    (element) => element.type?.name === 'Alert' && ERROR_COLORS.includes(element.props.color)
  );

/** The title and the text of each box `errorAlertsIn` finds. */
export const failuresIn = (tree) =>
  errorAlertsIn(tree).map(({ props }) => [props.title, props.children]);

const ERROR_BLOCK = 'src/components/ui/ErrorBlock.tsx';

/** The shipped `useRetry` on `hooks`. */
export const retryOn = (hooks) => make('src/hooks/useRetry.ts', 'useRetry', hooks);

/** The shipped `useNewestRead` on `hooks`. */
export const newestReadOn = (hooks) => make('src/hooks/useNewestRead.ts', 'useNewestRead', hooks);

/**
 * The shipped error block on `hooks`, with the connection never lost. `bindings` give the stand-ins
 * a test finds by identity (its `Button`) and any other import it runs for real.
 */
export const errorBlockOn = (hooks, bindings) =>
  make(ERROR_BLOCK, 'ErrorBlock', {
    ...withStubs(ERROR_BLOCK, {}),
    React: { ...React, ...hooks },
    ...hooks,
    useRetry: retryOn(hooks),
    useConnectionLost: () => false,
    ...bindings
  });

/** The drawn `Button` whose label is `label` (with `t` stood in by the key), or undefined. */
export const buttonLabeled = (tree, label) =>
  elementsIn(tree).find(
    (element) => element.type.name === 'Button' && [element.props.children].flat().includes(label)
  );

/** The drawn `ConfirmationModal` whose title holds `titlePart`, or undefined. */
export const modalTitled = (tree, titlePart) =>
  elementsIn(tree).find(
    (el) => el.type?.name === 'ConfirmationModal' && String(el.props.title).includes(titlePart)
  );

/** The props of the drawn `SaveBar`, or undefined. */
export const saveBar = (SaveBar, tree) =>
  elementsIn(tree).find((element) => element.type === SaveBar)?.props;

/** The app file an import names, relative to `Web/`, or null for a package. */
export const appFile = (from, importer) => {
  let base = null;
  if (from.startsWith('.')) base = posix.join(posix.dirname(importer), from);
  else if (from.startsWith('@/')) base = `src/${from.slice('@/'.length)}`;
  else if (/^@(utils|contexts|services|components|hooks|types)\//.test(from))
    base = `src/${from.slice(1)}`;
  if (base === null) return null;
  return (
    ['', '.tsx', '.ts', '/index.ts', '/index.tsx']
      .map((suffix) => `${base}${suffix}`)
      .find((file) => /\.tsx?$/.test(file) && existsSync(new URL(`../${file}`, import.meta.url))) ??
    null
  );
};

/** The name a file declares its default export under (`export default Name`). */
const defaultExportName = (path) => {
  const sourceFile = parseSource(path, typescript.ScriptKind.TSX);
  const assignment = sourceFile.statements.find(typescript.isExportAssignment);
  return assignment.expression.getText(sourceFile);
};

/** The hook functions in `shared`, so a file that calls `React.useState` and one that imports it agree. */
const hooksOf = (shared) =>
  Object.fromEntries(
    Object.entries(shared).filter(([key]) => /^use[A-Z]/.test(key) && key in React)
  );

/**
 * The component `name` in `path`, with every feature component it draws compiled the same way.
 *
 * @param {string} path The root component file, relative to `Web/`.
 * @param {string} name The name the file declares the root component under.
 * @param {Record<string, unknown>} given Values bound by import name in every drawn file: the hook
 *   store's hooks, `React`, contexts, services and the `ui/` stubs a test reads. Demo Mode is off
 *   unless they give `useMockMode`.
 * @param {Record<string, string>} [aliasUrls] What `compileTree` replaces in the plain modules. A
 *   test that compiles a module with the same aliases holds the instance the drawn files read.
 * @returns {Promise<{ Root: Function, draw: (node: unknown) => unknown }>} The root component, and
 *   the step that draws the feature components in a tree the root returned.
 */
export const featureTree = async (path, name, given, aliasUrls = {}) => {
  const shared = { ...DEMO_MODE_OFF, ...given };
  const compiled = new Map();
  const components = new Set();
  const compile = async (file, declared) => {
    const key = `${file}#${declared}`;
    if (compiled.has(key)) return compiled.get(key);
    const bindings = {};
    for (const { local, from, exported } of importsOf(file)) {
      const source = local in shared ? null : appFile(from, file);
      if (local in shared) bindings[local] = shared[local];
      else if (source?.startsWith('src/components/features/') && source.endsWith('.tsx'))
        bindings[local] = await compile(
          source,
          exported === 'default' ? defaultExportName(source) : exported
        );
      else if (source?.endsWith('.ts'))
        bindings[local] = (await import(await compileTree(`../${source}`, aliasUrls)))[exported];
      else bindings[local] = inert(local);
    }
    const component = make(file, declared, {
      ...bindings,
      React: shared.React,
      ...hooksOf(shared)
    });
    compiled.set(key, component);
    components.add(component);
    return component;
  };
  const Root = await compile(path, name);
  const draw = (node) => {
    if (Array.isArray(node)) return node.map(draw);
    if (!React.isValidElement(node)) return node;
    if (components.has(node.type)) return draw(node.type(node.props));
    const props = Object.fromEntries(
      Object.entries(node.props).map(([prop, value]) => [prop, draw(value)])
    );
    return React.cloneElement(node, props);
  };
  return { Root, draw };
};
