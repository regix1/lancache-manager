/**
 * The smallest React that draws a component again the moment its state changes: ordered hook slots,
 * memoized callbacks and values, effects with cleanup, and a draw loop that keeps going while a
 * state write made during the draw dirties it. A test that writes state twice in one turn sees the
 * component draw between the two writes, which `component-hooks.mjs` `createComponent` (it draws
 * only when the test asks) cannot show. A source compiled against `redrawingReactUrl` in place of
 * `react` runs its hooks here; its elements come back as `{ type, props, children }`.
 */

import { moduleUrl } from './transpile-module.mjs';

export const redrawingReactUrl = moduleUrl(`
let slots = null;
let cursor = 0;
let pendingEffects = [];
let currentRender = null;

const changed = (previous, next) =>
  !next || next.some((value, index) => !Object.is(value, previous[index]));

// An effect's cleanup is the function it returns; React ignores any other return value.
const cleanupOf = (returned) => (typeof returned === 'function' ? returned : null);

export const useState = (initial) => {
  if (!slots[cursor]) {
    slots[cursor] = { value: typeof initial === 'function' ? initial() : initial, render: currentRender };
  }
  const slot = slots[cursor++];
  const setValue = (update) => {
    const next = typeof update === 'function' ? update(slot.value) : update;
    if (Object.is(next, slot.value)) return;
    slot.value = next;
    slot.render();
  };
  return [slot.value, setValue];
};

export const useRef = (initial) => {
  if (!slots[cursor]) slots[cursor] = { current: initial };
  return slots[cursor++];
};

export const useCallback = (fn, deps) => {
  if (!slots[cursor]) slots[cursor] = { fn, deps };
  const slot = slots[cursor++];
  if (changed(slot.deps, deps)) {
    slot.fn = fn;
    slot.deps = deps;
  }
  return slot.fn;
};

export const useMemo = (build, deps) => {
  if (!slots[cursor]) {
    slots[cursor] = { value: build(), deps };
    return slots[cursor++].value;
  }
  const slot = slots[cursor++];
  if (changed(slot.deps, deps)) {
    slot.value = build();
    slot.deps = deps;
  }
  return slot.value;
};

export const useEffect = (run, deps) => {
  if (!slots[cursor]) slots[cursor] = { isEffect: true, deps: null, ran: false, cleanup: null, run: null };
  const slot = slots[cursor++];
  const due = !slot.ran || changed(slot.deps, deps);
  slot.ran = true;
  slot.deps = deps;
  if (due) pendingEffects.push({ slot, run });
};

export const useLayoutEffect = useEffect;

export const createElement = (type, props, ...children) => ({ type, props, children });

export default { createElement, useState, useRef, useCallback, useMemo, useEffect, useLayoutEffect };

// A component: \`render\` draws \`body\` until a draw writes no state, and \`output\` holds what the
// last draw returned. \`strictRemount\` replays what React Strict Mode does on mount: every effect
// torn down and run a second time before any timer fires. \`unmount\` runs every cleanup.
export const createComponent = (body) => {
  const componentSlots = [];
  const component = { output: null };
  let dirty = false;
  let rendering = false;

  const renderOnce = () => {
    slots = componentSlots;
    cursor = 0;
    pendingEffects = [];
    currentRender = component.render;
    component.output = body();
    const effects = pendingEffects;
    pendingEffects = [];
    slots = null;
    currentRender = null;
    for (const { slot, run } of effects) {
      if (slot.cleanup) slot.cleanup();
      slot.run = run;
      slot.cleanup = cleanupOf(run());
    }
  };

  component.render = () => {
    if (rendering) {
      dirty = true;
      return;
    }
    rendering = true;
    try {
      do {
        dirty = false;
        renderOnce();
      } while (dirty);
    } finally {
      rendering = false;
    }
  };

  component.strictRemount = () => {
    for (const slot of componentSlots) {
      if (!slot.isEffect || !slot.run) continue;
      if (slot.cleanup) slot.cleanup();
      slot.cleanup = cleanupOf(slot.run());
    }
  };

  // Runs every effect's cleanup, as React does when the component leaves the screen.
  component.unmount = () => {
    for (const slot of componentSlots) {
      if (!slot.isEffect || !slot.cleanup) continue;
      slot.cleanup();
      slot.cleanup = null;
    }
  };

  return component;
};
`);

/** A component drawn on the runtime above: see its `createComponent`. */
export const { createComponent: createRedrawingComponent } = await import(redrawingReactUrl);
