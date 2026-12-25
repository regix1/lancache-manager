import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import test from 'node:test';
import ts from 'typescript';
import { compileToUrl, findSoleNode, transpile } from './transpile-module.mjs';

const scriptDirectory = dirname(fileURLToPath(import.meta.url));
const webRoot = resolve(scriptDirectory, '..');
const followPath =
  process.env.ANCHOR_FOLLOW_SOURCE ?? resolve(webRoot, 'src/hooks/useAnchorFollow.ts');
const panelPath =
  process.env.ANCHORED_PANEL_SOURCE ?? resolve(webRoot, 'src/hooks/useAnchoredPanel.ts');
const exitPath = resolve(webRoot, 'src/hooks/useExitPresence.ts');
const { clampToViewport } = await import(await compileToUrl('../src/utils/viewportClamp.ts'));

const parseFile = (path) =>
  ts.createSourceFile(
    path,
    readFileSync(path, 'utf8'),
    ts.ScriptTarget.Latest,
    true,
    ts.ScriptKind.TS
  );

const declarationText = (source, name) => {
  const declaration = findSoleNode(
    source,
    `${name} declaration`,
    (node) =>
      (ts.isFunctionDeclaration(node) && node.name?.text === name) ||
      (ts.isVariableDeclaration(node) && node.name.getText(source) === name)
  );
  const statement = ts.isVariableDeclaration(declaration) ? declaration.parent.parent : declaration;
  return statement.getText(source).replace(/^export\s+/, '');
};

const loadDeclarations = (path, names, bindings) => {
  const source = parseFile(path);
  const selected = names.map((name) => declarationText(source, name)).join('\n');
  const compiled = transpile(
    `${selected}\nmodule.exports = { ${names.join(', ')} };`,
    ts.ModuleKind.CommonJS
  );
  const loaded = { exports: {} };
  const bindingNames = Object.keys(bindings);
  new Function('module', 'exports', ...bindingNames, compiled)(
    loaded,
    loaded.exports,
    ...bindingNames.map((name) => bindings[name])
  );
  return loaded.exports;
};

const createTarget = () => {
  const listeners = new Map();
  return {
    listeners,
    addEventListener(name, callback) {
      if (!listeners.has(name)) listeners.set(name, new Set());
      listeners.get(name).add(callback);
    },
    removeEventListener(name, callback) {
      listeners.get(name)?.delete(callback);
    },
    dispatch(name, event = {}) {
      for (const callback of [...(listeners.get(name) ?? [])]) callback(event);
    }
  };
};

const createHookRun = () => {
  const slots = [];
  const passive = new Map();
  const layout = new Map();
  const frames = new Map();
  const timers = new Map();
  const resizeObservers = new Set();
  const intersectionObservers = new Set();
  const warnings = [];
  const observerErrors = [];
  const windowTarget = createTarget();
  const documentTarget = createTarget();
  let cursor = 0;
  let dirty = false;
  let frameSequence = 0;
  let timerSequence = 0;
  let time = 0;
  let phase = null;
  let hook = () => undefined;
  let props;
  let output;
  let mounted = true;
  let renderCount = 0;

  const same = (left, right) =>
    left !== undefined &&
    right !== undefined &&
    left.length === right.length &&
    left.every((value, index) => Object.is(value, right[index]));

  const useState = (initial) => {
    const index = cursor++;
    slots[index] ??= { value: typeof initial === 'function' ? initial() : initial };
    return [
      slots[index].value,
      (update) => {
        const next = typeof update === 'function' ? update(slots[index].value) : update;
        if (!Object.is(next, slots[index].value)) {
          slots[index].value = next;
          dirty = true;
        }
      }
    ];
  };

  const useRef = (initial) => {
    const index = cursor++;
    slots[index] ??= { current: initial };
    return slots[index];
  };

  const registerEffect = (queue) => (setup, dependencies) => {
    const index = cursor++;
    const slot = (slots[index] ??= {});
    if (!same(slot.dependencies, dependencies)) {
      slot.dependencies = dependencies;
      queue.set(index, setup);
    }
  };

  const useCallback = (callback, dependencies) => {
    const index = cursor++;
    const slot = (slots[index] ??= {});
    if (!same(slot.dependencies, dependencies)) {
      slot.dependencies = dependencies;
      slot.callback = callback;
    }
    return slot.callback;
  };

  const runEffects = (queue, nextPhase) => {
    const pending = [...queue];
    queue.clear();
    for (const [index, setup] of pending) {
      slots[index].cleanup?.();
      phase = nextPhase;
      slots[index].cleanup = setup();
      phase = null;
    }
  };

  const commit = () => {
    if (!mounted) return output;
    let passes = 0;
    do {
      assert.ok(++passes < 30, 'layout updates settle');
      dirty = false;
      cursor = 0;
      phase = 'render';
      output = hook(props);
      renderCount += 1;
      phase = null;
      runEffects(layout, 'layout');
    } while (dirty && mounted);
    return output;
  };

  const flushOrdinary = () => {
    if (dirty && mounted) commit();
    return output;
  };

  const flushPassive = () => {
    let passes = 0;
    while ((passive.size > 0 || dirty) && mounted) {
      assert.ok(++passes < 30, 'passive updates settle');
      if (passive.size > 0) runEffects(passive, 'passive');
      if (dirty) commit();
    }
    return output;
  };

  const requestAnimationFrame = (callback) => {
    const id = ++frameSequence;
    frames.set(id, callback);
    return id;
  };

  const cancelAnimationFrame = (id) => frames.delete(id);

  const setTimeout = (callback, delay) => {
    const id = ++timerSequence;
    timers.set(id, { callback, due: time + delay });
    return id;
  };

  const clearTimeout = (id) => timers.delete(id);

  const flushSync = (callback) => {
    if (phase === 'render' || phase === 'layout' || phase === 'passive') {
      warnings.push(`flushSync called during ${phase}`);
    }
    callback();
    flushOrdinary();
  };

  class ResizeObserver {
    constructor(callback) {
      this.callback = callback;
      this.active = true;
      this.target = null;
      resizeObservers.add(this);
    }
    observe(target) {
      this.target = target;
    }
    disconnect() {
      this.active = false;
      this.target = null;
    }
  }

  class IntersectionObserver {
    constructor(callback) {
      this.callback = callback;
      this.active = true;
      this.target = null;
      intersectionObservers.add(this);
    }
    observe(target) {
      this.target = target;
    }
    disconnect() {
      this.active = false;
      this.target = null;
    }
  }

  let onWindowScroll = null;
  const scrollCalls = [];
  const window = Object.assign(windowTarget, {
    scrollX: 0,
    scrollY: 0,
    innerWidth: 1000,
    innerHeight: 600,
    scrollTo({ left, top }) {
      this.scrollX = left;
      this.scrollY = top;
    },
    scrollBy({ left = 0, top = 0, behavior } = {}) {
      this.scrollX += left;
      this.scrollY += top;
      scrollCalls.push({ target: 'window', left, top, behavior });
      onWindowScroll?.(left, top);
    }
  });
  const document = Object.assign(documentTarget, {
    body: { tagName: 'BODY', parentElement: null },
    documentElement: {
      tagName: 'HTML',
      clientWidth: 1000,
      clientHeight: 600,
      scrollTop: 0,
      parentElement: null
    }
  });
  const getComputedStyle = (element) =>
    element.style ?? { overflowY: 'visible', position: 'static' };

  const bindings = {
    useState,
    useRef,
    useCallback,
    useEffect: registerEffect(passive),
    useLayoutEffect: registerEffect(layout),
    flushSync,
    requestAnimationFrame,
    cancelAnimationFrame,
    setTimeout,
    clearTimeout,
    ResizeObserver,
    IntersectionObserver,
    window,
    document,
    getComputedStyle
  };

  const dispose = () => {
    if (!mounted) return;
    mounted = false;
    for (const slot of slots) {
      slot?.cleanup?.();
      if (slot) slot.cleanup = undefined;
    }
    passive.clear();
    layout.clear();
  };

  return {
    bindings,
    warnings,
    observerErrors,
    window,
    document,
    scrollCalls,
    setWindowScrollHandler(handler) {
      onWindowScroll = handler;
    },
    get output() {
      return output;
    },
    get renderCount() {
      return renderCount;
    },
    setHook(next) {
      hook = next;
    },
    render(nextProps) {
      props = nextProps;
      return commit();
    },
    flushOrdinary,
    flushPassive,
    runFrame() {
      const next = frames.entries().next().value;
      assert.ok(next, 'a frame is requested');
      const [id, callback] = next;
      frames.delete(id);
      phase = 'frame';
      callback(time);
      phase = null;
      return output;
    },
    emitResize(target) {
      for (const observer of [...resizeObservers]) {
        if (!observer.active || (target !== undefined && observer.target !== target)) continue;
        phase = 'observer';
        try {
          observer.callback([{ target: observer.target }]);
        } catch (error) {
          observerErrors.push(error);
          throw error;
        } finally {
          phase = null;
        }
      }
      return output;
    },
    emitIntersection(isIntersecting) {
      for (const observer of [...intersectionObservers]) {
        if (!observer.active) continue;
        phase = 'observer';
        observer.callback([{ target: observer.target, isIntersecting }]);
        phase = null;
      }
    },
    advance(milliseconds) {
      const end = time + milliseconds;
      for (;;) {
        const next = [...timers].sort(
          (left, right) => left[1].due - right[1].due || left[0] - right[0]
        )[0];
        if (!next || next[1].due > end) break;
        time = next[1].due;
        timers.delete(next[0]);
        phase = 'timer';
        next[1].callback();
        phase = null;
        flushOrdinary();
        flushPassive();
      }
      time = end;
      return output;
    },
    pendingFrames: () => frames.size,
    pendingTimers: () => timers.size,
    windowListeners: (name) => window.listeners.get(name)?.size ?? 0,
    documentListeners: (name) => document.listeners.get(name)?.size ?? 0,
    activeResizeObservers: () => [...resizeObservers].filter((observer) => observer.active).length,
    activeIntersectionObservers: () =>
      [...intersectionObservers].filter((observer) => observer.active).length,
    dispose
  };
};

const followNames = [
  'ANCHOR_EPSILON_PX',
  'readAnchorRect',
  'toDocumentPoint',
  'hasMovedOnPage',
  'isAnchorOffscreen',
  'readAnchorScroll',
  'useAnchorFollow'
];
const panelNames = [
  'DEFAULT_ANCHOR_GAP_PX',
  'POSITION_EPSILON_PX',
  'openPanels',
  'isSamePlacement',
  'placeBelowAnchor',
  'useAnchoredPanel'
];

const loadFollow = (run) => loadDeclarations(followPath, followNames, run.bindings);

const loadPanel = (run) => {
  const follow = loadFollow(run);
  const exit = loadDeclarations(exitPath, ['DROPDOWN_EXIT_MS', 'useExitPresence'], run.bindings);
  return loadDeclarations(panelPath, panelNames, {
    ...run.bindings,
    ...follow,
    ...exit,
    clampToViewport
  });
};

const makeAnchor = (top = 300, left = 400, width = 100, height = 20) => {
  const anchor = {
    isConnected: true,
    rect: { top, left, bottom: top + height, right: left + width, width, height },
    getBoundingClientRect() {
      return this.rect;
    }
  };
  anchor.move = (nextTop, nextLeft = anchor.rect.left) => {
    anchor.rect = {
      ...anchor.rect,
      top: nextTop,
      left: nextLeft,
      bottom: nextTop + anchor.rect.height,
      right: nextLeft + anchor.rect.width
    };
  };
  return anchor;
};

test('anchor and panel changes publish before the next paint boundary', () => {
  const run = createHookRun();
  const { useAnchoredPanel } = loadPanel(run);
  const anchor = makeAnchor(500, 400);
  const panel = { offsetWidth: 160, offsetHeight: 100 };
  const anchorRef = { current: anchor };
  const panelRef = { current: null };
  let closes = 0;
  const props = {
    open: false,
    anchorRef,
    panelRef,
    onClose: () => {
      closes += 1;
    },
    gutter: 8,
    align: 'right',
    initialWidth: () => 160
  };
  run.setHook((options) => useAnchoredPanel(options));
  run.render(props);
  run.flushPassive();

  run.render({ ...props, open: true });
  assert.deepEqual(run.output.position, {
    top: 524,
    left: 340,
    openUpward: false,
    availableHeight: undefined
  });
  assert.deepEqual(run.warnings, [], 'opening layout work must not call flushSync');

  panelRef.current = panel;
  run.flushPassive();
  assert.equal(run.output.present, true);
  assert.equal(run.output.position.top, 396);
  run.runFrame();

  anchor.move(460);
  run.runFrame();
  assert.equal(run.output.position.top, 484, 'follow publication is visible to the same paint');

  panel.offsetHeight = 160;
  run.emitResize(panel);
  assert.equal(
    run.output.position.top,
    296,
    'panel resize publication is visible to the same paint'
  );
  assert.deepEqual(run.warnings, []);
  assert.deepEqual(run.observerErrors, []);
  assert.equal(closes, 0);
  run.dispose();
});

test('opening a second panel closes the first and the second stays open', () => {
  const run = createHookRun();
  const { useAnchoredPanel } = loadPanel(run);
  const { useState } = run.bindings;
  const panelProps = (open, setOpen, top) => ({
    open,
    anchorRef: { current: makeAnchor(top) },
    panelRef: { current: null },
    // A fresh arrow each render, the way callers write it.
    onClose: () => setOpen(false),
    gutter: 8
  });
  // The panel opened second renders first, as the add menu sits before the actions menu.
  run.setHook(() => {
    const [secondOpen, setSecondOpen] = useState(false);
    const [firstOpen, setFirstOpen] = useState(false);
    useAnchoredPanel(panelProps(secondOpen, setSecondOpen, 100));
    useAnchoredPanel(panelProps(firstOpen, setFirstOpen, 200));
    return { firstOpen, secondOpen, setFirstOpen, setSecondOpen };
  });
  run.render({});
  run.flushPassive();

  run.output.setFirstOpen(true);
  run.flushOrdinary();
  run.flushPassive();
  assert.equal(run.output.firstOpen, true);

  run.output.setSecondOpen(true);
  run.flushOrdinary();
  run.flushPassive();
  assert.equal(run.output.secondOpen, true, 'the panel just opened stays open');
  assert.equal(run.output.firstOpen, false, 'the panel open before it closes');

  run.output.setSecondOpen(false);
  run.flushOrdinary();
  run.flushPassive();
  run.output.setFirstOpen(true);
  run.flushOrdinary();
  run.flushPassive();
  assert.equal(run.output.firstOpen, true, 'a closed panel no longer closes others');
  assert.equal(run.output.secondOpen, false);
  run.dispose();
});

test('follow filters idle, sub-pixel, and document-scroll frames but recomputes on resize', () => {
  const run = createHookRun();
  const { useAnchorFollow } = loadFollow(run);
  const anchor = makeAnchor();
  const moves = [];
  const anchorRef = { current: anchor };
  run.setHook((options) => useAnchorFollow(options));
  run.render({ enabled: true, anchorRef, onAnchorMove: (rect) => moves.push(rect) });
  run.flushPassive();
  assert.equal(run.pendingFrames(), 1);
  assert.equal(run.windowListeners('resize'), 1);
  assert.equal(run.activeIntersectionObservers(), 1);

  run.runFrame();
  assert.equal(moves.length, 1, 'the first frame places the panel');
  run.runFrame();
  assert.equal(moves.length, 1, 'an idle frame does no work');

  anchor.move(300.25, 400.25);
  run.runFrame();
  assert.equal(moves.length, 1, 'sub-pixel noise stays below the movement threshold');

  run.window.scrollY = 100;
  anchor.move(200.25, 400.25);
  run.runFrame();
  assert.equal(moves.length, 1, 'pure document scroll preserves the document point');

  run.window.dispatch('resize');
  assert.equal(moves.length, 2, 'resize forces viewport clamp and flip recomputation');
  anchor.move(220.25, 400.25);
  run.runFrame();
  assert.equal(moves.length, 3, 'meaningful document movement publishes once');

  run.dispose();
  assert.equal(run.pendingFrames(), 0);
  assert.equal(run.windowListeners('resize'), 0);
  assert.equal(run.activeIntersectionObservers(), 0);
});

test('synchronous unmount during movement cannot queue a successor frame', () => {
  const run = createHookRun();
  const { useAnchorFollow } = loadFollow(run);
  const anchorRef = { current: makeAnchor() };
  run.setHook((options) => useAnchorFollow(options));
  run.render({ enabled: true, anchorRef, onAnchorMove: () => run.dispose() });
  run.flushPassive();
  run.runFrame();
  assert.equal(run.pendingFrames(), 0);
  assert.equal(run.windowListeners('resize'), 0);
  assert.equal(run.activeIntersectionObservers(), 0);
});

test('clipping and anchor loss close once and cleanup all follow resources', () => {
  for (const loss of ['clipped', 'disconnected', 'scrolled-offscreen', 'hidden', 'sideways']) {
    const run = createHookRun();
    const { useAnchorFollow } = loadFollow(run);
    const anchor = makeAnchor();
    const anchorRef = { current: anchor };
    let closes = 0;
    run.setHook((options) => useAnchorFollow(options));
    run.render({
      enabled: true,
      anchorRef,
      onAnchorMove: () => undefined,
      onAnchorLost: () => {
        closes += 1;
      }
    });
    run.flushPassive();
    run.runFrame();
    if (loss === 'clipped') run.emitIntersection(false);
    if (loss === 'disconnected') {
      anchor.isConnected = false;
      run.runFrame();
    }
    if (loss === 'scrolled-offscreen') {
      run.window.scrollY = 400;
      anchor.move(-100);
      run.runFrame();
    }
    if (loss === 'hidden') {
      anchor.rect = { top: 0, left: 0, bottom: 0, right: 0, width: 0, height: 0 };
      run.runFrame();
    }
    if (loss === 'sideways') {
      anchor.move(300, 1200);
      run.runFrame();
    }
    assert.equal(closes, 1, `${loss} anchor closes once`);
    assert.equal(run.scrollCalls.length, 0, `${loss} anchor does not scroll`);
    if (run.pendingFrames() > 0) run.runFrame();
    assert.equal(closes, 1, `${loss} anchor stays closed`);
    run.dispose();
    assert.equal(run.pendingFrames(), 0);
    assert.equal(run.windowListeners('resize'), 0);
    assert.equal(run.activeIntersectionObservers(), 0);
  }
});

test('layout move offscreen scrolls the page and keeps the overlay open', () => {
  const run = createHookRun();
  const { useAnchorFollow } = loadFollow(run);
  const anchor = makeAnchor(300, 400);
  const anchorRef = { current: anchor };
  const moves = [];
  let closes = 0;
  run.setWindowScrollHandler((left, top) => {
    anchor.move(anchor.rect.top - top, anchor.rect.left - left);
  });
  run.setHook((options) => useAnchorFollow(options));
  run.render({
    enabled: true,
    anchorRef,
    onAnchorMove: (rect) => moves.push(rect),
    onAnchorLost: () => {
      closes += 1;
    }
  });
  run.flushPassive();
  run.runFrame();
  assert.equal(moves.length, 1);

  anchor.move(700);
  run.runFrame();
  assert.equal(closes, 0, 'moved anchor stays open');
  assert.equal(run.window.scrollY, 400, 'page scrolled by the moved distance');
  assert.equal(anchor.rect.top, 300, 'anchor returned to its screen position');
  assert.equal(run.scrollCalls.length, 1);
  assert.equal(run.scrollCalls[0].behavior, 'instant');
  assert.equal(moves.length, 2, 'overlay updated to the new document point');
  run.dispose();
});

test('inner scroll box clips trigger: layout move scrolls box via frame or observer', () => {
  for (const trigger of ['frame', 'observer']) {
    const run = createHookRun();
    const { useAnchorFollow } = loadFollow(run);
    const scrollBox = {
      scrollTop: 0,
      clientTop: 0,
      clientHeight: 336,
      scrollHeight: 1288,
      style: { overflowY: 'auto', position: 'static' },
      parentElement: {
        clientTop: 0,
        clientHeight: 540,
        style: { overflowY: 'hidden', position: 'fixed' },
        parentElement: run.document.body,
        getBoundingClientRect() {
          return { top: 0, bottom: 540, left: 0, right: 390, width: 390, height: 540 };
        }
      },
      getBoundingClientRect() {
        return { top: 102, bottom: 438, left: 0, right: 390, width: 390, height: 336 };
      },
      scrollBy({ top = 0, behavior } = {}) {
        this.scrollTop += top;
        run.scrollCalls.push({ target: 'box', top, behavior });
        anchor.move(anchor.rect.top - top);
      }
    };
    const anchor = makeAnchor(375, 20, 300, 44);
    anchor.parentElement = scrollBox;
    const anchorRef = { current: anchor };
    let closes = 0;
    run.window.scrollY = 1764;
    run.setHook((options) => useAnchorFollow(options));
    run.render({
      enabled: true,
      anchorRef,
      onAnchorMove: () => undefined,
      onAnchorLost: () => {
        closes += 1;
      }
    });
    run.flushPassive();
    run.runFrame();

    anchor.move(475);
    if (trigger === 'frame') run.runFrame();
    else run.emitIntersection(false);
    assert.equal(closes, 0, `${trigger}: short move inside dialog stays open`);
    assert.equal(scrollBox.scrollTop, 100, `${trigger}: scroll box scrolled by the moved distance`);
    assert.equal(run.window.scrollY, 1764, `${trigger}: page behind fixed dialog stayed still`);
    assert.equal(
      anchor.rect.top,
      375,
      `${trigger}: trigger returned to its position in the dialog`
    );
    assert.equal(run.scrollCalls[0].behavior, 'instant');
    run.dispose();
  }
});

test('page shift of an inner scroll box scrolls the page instead of the box', () => {
  const run = createHookRun();
  const { useAnchorFollow } = loadFollow(run);
  const boxRect = { top: 100, bottom: 400, left: 0, right: 390, width: 390, height: 300 };
  const scrollBox = {
    scrollTop: 0,
    clientTop: 0,
    clientHeight: 300,
    scrollHeight: 800,
    style: { overflowY: 'auto', position: 'static' },
    parentElement: run.document.body,
    getBoundingClientRect() {
      return boxRect;
    },
    scrollBy({ top = 0, behavior } = {}) {
      this.scrollTop += top;
      run.scrollCalls.push({ target: 'box', top, behavior });
      anchor.move(anchor.rect.top - top);
    }
  };
  const anchor = makeAnchor(200, 20, 200, 40);
  anchor.parentElement = scrollBox;
  const anchorRef = { current: anchor };
  let closes = 0;
  run.setWindowScrollHandler((left, top) => {
    boxRect.top -= top;
    boxRect.bottom -= top;
    anchor.move(anchor.rect.top - top, anchor.rect.left - left);
  });
  run.setHook((options) => useAnchorFollow(options));
  run.render({
    enabled: true,
    anchorRef,
    onAnchorMove: () => undefined,
    onAnchorLost: () => {
      closes += 1;
    }
  });
  run.flushPassive();
  run.runFrame();

  boxRect.top = 1100;
  boxRect.bottom = 1400;
  anchor.move(1200);
  run.runFrame();
  assert.equal(closes, 0, 'trigger stays open when enclosing box shifts on the page');
  assert.equal(scrollBox.scrollTop, 0, 'inner box does not scroll when the page shifted it');
  assert.equal(run.window.scrollY, 1000, 'page scrolls by the shift distance');
  assert.equal(anchor.rect.top, 200);
  assert.equal(run.scrollCalls.length, 1);
  run.dispose();
});

test('closing, resize without prior place, and unrecoverable scroll never keep scrolling', () => {
  for (const scenario of ['closing', 'after-resize', 'unrecoverable']) {
    const run = createHookRun();
    const { useAnchorFollow } = loadFollow(run);
    const anchor = makeAnchor(300, 400);
    const anchorRef = { current: anchor };
    let closes = 0;
    run.setHook((options) => useAnchorFollow(options));
    run.render({
      enabled: true,
      closing: false,
      anchorRef,
      onAnchorMove: () => undefined,
      onAnchorLost: () => {
        closes += 1;
      }
    });
    run.flushPassive();
    run.runFrame();

    if (scenario === 'closing') {
      run.render({
        enabled: true,
        closing: true,
        anchorRef,
        onAnchorMove: () => undefined,
        onAnchorLost: () => {
          closes += 1;
        }
      });
      anchor.move(700);
      run.runFrame();
      assert.equal(run.scrollCalls.length, 0, 'closing panel does not scroll');
    }
    if (scenario === 'after-resize') {
      anchor.move(700);
      run.window.dispatch('resize');
      assert.equal(run.scrollCalls.length, 0, 'resize clears prior position so move closes');
    }
    if (scenario === 'unrecoverable') {
      anchor.move(700);
      run.runFrame();
      assert.equal(run.scrollCalls.length, 1, 'attempts one instant scroll when moved');
    }
    assert.equal(closes, 1, `${scenario} closes once`);
    run.dispose();
  }
});

test('reopening during fade after anchor loss follows layout shifts and closes when lost again', () => {
  const run = createHookRun();
  const { useAnchorFollow } = loadFollow(run);
  const anchor = makeAnchor(300, 400);
  const anchorRef = { current: anchor };
  const moves = [];
  let closes = 0;
  const props = {
    enabled: true,
    closing: false,
    anchorRef,
    onAnchorMove: (rect) => {
      moves.push(rect);
    },
    onAnchorLost: () => {
      closes += 1;
    }
  };
  run.setHook((options) => useAnchorFollow(options));
  run.render(props);
  run.flushPassive();
  run.runFrame();

  run.window.scrollY = 400;
  anchor.move(-100);
  run.runFrame();
  assert.equal(closes, 1, 'initial scroll away closes the panel');

  run.render({ ...props, closing: true });
  run.flushPassive();

  run.window.scrollY = 0;
  anchor.move(300);
  run.render({ ...props, closing: false });
  run.flushPassive();

  moves.length = 0;
  anchor.move(390);
  run.runFrame();
  assert.equal(moves.at(-1)?.top, 390, 'reopened panel follows layout shift without scrolling');

  run.window.scrollY = 400;
  anchor.move(-100);
  run.runFrame();
  assert.equal(closes, 2, 'scrolling away after reopening closes the panel again');
  run.dispose();
});

test('closing keeps follow active, reopening cancels exit, and final close releases resources', () => {
  const run = createHookRun();
  const { useAnchoredPanel } = loadPanel(run);
  const anchor = makeAnchor(500, 400);
  const panel = { offsetWidth: 160, offsetHeight: 100 };
  const anchorRef = { current: anchor };
  const panelRef = { current: panel };
  const openProps = {
    open: true,
    anchorRef,
    panelRef,
    onClose: () => undefined,
    gutter: 8,
    align: 'right'
  };
  run.setHook((options) => useAnchoredPanel(options));
  run.render(openProps);
  run.flushPassive();
  run.runFrame();

  run.render({ ...openProps, open: false });
  run.flushPassive();
  assert.equal(run.output.present, true);
  assert.equal(run.output.closing, true);
  assert.equal(run.pendingTimers(), 1);
  anchor.move(470);
  run.runFrame();
  assert.equal(run.output.position.top, 366, 'the exiting panel still follows its anchor');

  run.render(openProps);
  run.flushPassive();
  assert.equal(run.output.present, true);
  assert.equal(run.output.closing, false);
  assert.equal(run.pendingTimers(), 0, 'reopening cancels the pending unmount');
  assert.equal(run.pendingFrames(), 1);

  run.render({ ...openProps, open: false });
  run.flushPassive();
  run.advance(150);
  assert.equal(run.output.present, false);
  assert.equal(run.pendingFrames(), 0);
  assert.equal(run.pendingTimers(), 0);
  assert.equal(run.windowListeners('resize'), 0);
  assert.equal(run.documentListeners('keydown'), 0);
  assert.equal(run.activeResizeObservers(), 0);
  assert.equal(run.activeIntersectionObservers(), 0);
  assert.deepEqual(run.warnings, []);
  assert.deepEqual(run.observerErrors, []);
  run.dispose();
});
