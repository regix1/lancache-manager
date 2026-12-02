import React from 'react';
import { hookStore } from './component-hooks.mjs';
import { createEl, elementsIn, withStubs } from './component-tree.mjs';
import { heldTimers } from './removal-managers.mjs';
import { inert, make } from './transpile-module.mjs';

/** The header's GitHub menu drawn on a hook store, with its fireworks' timers held by the test. */

const DROPDOWN = 'src/components/common/GitHubProjectsDropdown.tsx';

/** `bindings` replace any stand-in, for a test that reads the page or the frames a burst asks for. */
export const mountDropdown = (bindings = {}) => {
  const { hooks, draw, unmount } = hookStore();
  const timers = heldTimers();
  const motion = { reduced: false };
  const Dropdown = make(
    DROPDOWN,
    'GitHubProjectsDropdown',
    withStubs(DROPDOWN, {
      React: { ...React, ...hooks },
      ...hooks,
      useTranslation: () => ({ t: (key) => key }),
      useMediaQuery: () => motion.reduced,
      useTimeoutCallback: () => () => undefined,
      useAnchoredPanel: () => ({ present: false, closing: false, position: {} }),
      createPortal: (node) => node,
      setTimeout: timers.setTimeout,
      clearTimeout: timers.clearTimeout,
      requestAnimationFrame: () => 0,
      getComputedStyle: inert(),
      document: inert(),
      window: { dispatchEvent: () => true },
      CustomEvent: class {},
      ...bindings
    })
  );
  // A draw runs the effects, and the state they write shows on the next draw.
  const shown = () => {
    draw(() => Dropdown({}));
    return draw(() => Dropdown({}));
  };
  const fireworks = () => elementsIn(shown()).filter((el) => el.type?.name === 'Firework');
  return { motion, timers, shown, fireworks, unmount };
};

const PARTICLE_CONTAINER = 'firework-particle-container';
const FRAME_MS = 16;

/**
 * A page whose body, frames and clock the test owns, for a dropdown mounted with its `bindings`; a
 * burst's sparks are read with `sparks`. Moved from `test-firework-burst-stops-under-reduced-motion.mjs`.
 */
export const burstPage = () => {
  const body = createEl();
  const clock = { now: 0 };
  const frames = new Map();
  let nextFrame = 1;
  // The dropdown's own reduced-motion switch, set once it is mounted; the page's media list reads it too.
  const scene = { motion: { reduced: false } };
  const bindings = {
    document: {
      body,
      documentElement: createEl(),
      createElement: createEl,
      getElementById: () => null,
      addEventListener: () => undefined,
      removeEventListener: () => undefined
    },
    window: {
      innerWidth: 1440,
      innerHeight: 900,
      dispatchEvent: () => true,
      matchMedia: (query) => ({
        matches: query.includes('reduce') && scene.motion.reduced,
        addEventListener: () => undefined,
        removeEventListener: () => undefined
      })
    },
    getComputedStyle: () => ({ getPropertyValue: () => '' }),
    performance: { now: () => clock.now },
    requestAnimationFrame: (callback) => {
      const id = nextFrame++;
      frames.set(id, callback);
      return id;
    },
    cancelAnimationFrame: (id) => frames.delete(id)
  };
  /** Runs every frame asked for so far, one frame later on the clock. */
  const runFrame = () => {
    clock.now += FRAME_MS;
    const due = [...frames.values()];
    frames.clear();
    due.forEach((callback) => callback(clock.now));
  };
  const sparks = () =>
    body.children
      .filter((child) => child.className === PARTICLE_CONTAINER)
      .flatMap((container) => container.children);
  return Object.assign(scene, { bindings, clock, runFrame, sparks });
};

/** Opens the menu and lets the icon's spin end, which launches the first firework. */
export const launchChain = (page) => {
  const trigger = elementsIn(page.shown()).find((el) => el.type === 'button');
  (trigger.props.ref ?? trigger.ref).current = {
    getBoundingClientRect: () => ({ left: 100, width: 40, bottom: 60 }),
    contains: () => false
  };
  trigger.props.onClick({});
  const icon = elementsIn(page.shown()).find((el) => el.props?.onAnimationEnd);
  icon.props.onAnimationEnd();
};
