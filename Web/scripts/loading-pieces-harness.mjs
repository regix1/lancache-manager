import { adminAnswers, buildBatch, dashboardBatch } from './live-refetch-harness.mjs';
import { failed, openTab, showing, showTab } from './tab-page.mjs';
import { server } from './transpile-module.mjs';

// The loading pieces, the reads of their room in a page and of the loaded content that replaces
// them, and the held answers that keep a page loading, shared by the loading-room tests.

export const PIECES = '.skeleton-shimmer, .text-skeleton, .animate-spin, [role="progressbar"]';
export const MARK = 'data-loading-box';

/**
 * Runs in the page. Every drawn loading piece inside `scope` that is not inside another piece, the
 * nearest ancestor that draws a border or a fill (marked `mark` with an index so the loaded twin
 * can be found), and the smallest room on each side between the pieces and that box's border edge.
 * Every endless animation is stopped at its start first, so a spinner is read unturned. A side a scrolling
 * ancestor cuts a piece on is left out (null): the piece is scrolled, not drawn on the edge.
 */
export const readLoading = ({ scope, pieces, mark, skip }) => {
  const document = globalThis.document;
  for (const animation of document.getAnimations()) {
    if (animation.effect?.getComputedTiming().endTime !== Infinity) continue;
    animation.pause();
    animation.currentTime = 0;
  }
  const rect = (element) => element.getBoundingClientRect();
  const clear = (color) => color === 'transparent' || /rgba\([^)]*,\s*0\)$/.test(color);
  const drawsEdge = (element) => {
    const style = globalThis.getComputedStyle(element);
    const border = ['Top', 'Right', 'Bottom', 'Left'].some(
      (side) =>
        parseFloat(style[`border${side}Width`]) > 0 &&
        style[`border${side}Style`] !== 'none' &&
        !clear(style[`border${side}Color`])
    );
    return border || !clear(style.backgroundColor);
  };
  const label = (element) =>
    [
      element.tagName.toLowerCase(),
      ...(element.getAttribute('class') ?? '').trim().split(/\s+/).slice(0, 5)
    ]
      .filter(Boolean)
      .join('.');
  const scrolls = (element) => {
    const style = globalThis.getComputedStyle(element);
    return {
      y: /auto|scroll/.test(style.overflowY) && element.scrollHeight > element.clientHeight + 1,
      x: /auto|scroll/.test(style.overflowX) && element.scrollWidth > element.clientWidth + 1
    };
  };
  const roots = [...document.querySelectorAll(scope)].filter((root) => rect(root).width > 0);
  const drawn = roots
    .flatMap((root) => [...root.querySelectorAll(pieces)])
    .filter(
      (piece) =>
        rect(piece).width > 0 &&
        rect(piece).height > 0 &&
        piece.checkVisibility({ opacityProperty: true, visibilityProperty: true }) &&
        !piece.parentElement.closest(pieces)
    );
  const found = drawn.filter((piece) => !piece.matches(skip));
  const boxes = new Map();
  let next = document.querySelectorAll(`[${mark}]`).length;
  for (const piece of found) {
    let box = piece.parentElement;
    while (box && box !== document.body && !drawsEdge(box)) box = box.parentElement;
    if (!box || box === document.body) continue;
    if (!box.hasAttribute(mark)) box.setAttribute(mark, String(next++));
    const p = rect(piece);
    const b = rect(box);
    const cut = { top: false, right: false, bottom: false, left: false };
    for (let up = piece.parentElement; up && up !== box.parentElement; up = up.parentElement) {
      const scroll = scrolls(up);
      const u = rect(up);
      if (scroll.y && p.top < u.top) cut.top = true;
      if (scroll.y && p.bottom > u.bottom) cut.bottom = true;
      if (scroll.x && p.left < u.left) cut.left = true;
      if (scroll.x && p.right > u.right) cut.right = true;
    }
    const gaps = {
      top: p.top - b.top,
      right: b.right - p.right,
      bottom: b.bottom - p.bottom,
      left: p.left - b.left
    };
    const id = box.getAttribute(mark);
    // Progress bars are few and often share one box, so each is kept apart.
    const kind = piece.matches('[role="progressbar"]')
      ? `progress bar ${found.indexOf(piece) + 1}`
      : label(piece).split('.').slice(0, 3).join('.');
    const entry = boxes.get(`${id}|${kind}`) ?? {
      id,
      box: label(box),
      piece: kind,
      pieces: 0,
      top: null,
      right: null,
      bottom: null,
      left: null
    };
    entry.pieces += 1;
    for (const side of ['top', 'right', 'bottom', 'left']) {
      if (cut[side]) continue;
      const gap = Math.round(gaps[side] * 10) / 10;
      entry[side] = entry[side] === null ? gap : Math.min(entry[side], gap);
    }
    boxes.set(`${id}|${kind}`, entry);
  }
  return {
    innerWidth: globalThis.innerWidth,
    boxes: [...boxes.values()],
    skipped: drawn.length - found.length
  };
};

/**
 * Runs in the page once the held answers are released. For each box `readLoading` marked that is
 * still drawn: `content`, the smallest room on each side between the box's border edge and its
 * loaded content (text, icons, images, controls), leaving out what a scrolling ancestor cuts; and
 * `rows`, the smallest room on each side between the box's border edge and the content edge of
 * the loaded rows `rows` names inside it. Null for a box that is gone.
 */
export const readLoaded = ({ ids, pieces, mark, rows }) => {
  const document = globalThis.document;
  const rect = (element) => element.getBoundingClientRect();
  const drawn = (element) => rect(element).width > 0 && rect(element).height > 0;
  const scrolls = (element) => {
    const style = globalThis.getComputedStyle(element);
    return /auto|scroll/.test(style.overflowY) && element.scrollHeight > element.clientHeight + 1;
  };
  const clear = (color) => color === 'transparent' || /rgba\([^)]*,\s*0\)$/.test(color);
  const drawsEdge = (element) => {
    const style = globalThis.getComputedStyle(element);
    const border = ['Top', 'Right', 'Bottom', 'Left'].some(
      (side) =>
        parseFloat(style[`border${side}Width`]) > 0 &&
        style[`border${side}Style`] !== 'none' &&
        !clear(style[`border${side}Color`])
    );
    return border || !clear(style.backgroundColor);
  };
  const least = () => ({ top: null, right: null, bottom: null, left: null });
  const keep = (room, side, value) => {
    const gap = Math.round(value * 10) / 10;
    room[side] = room[side] === null ? gap : Math.min(room[side], gap);
  };
  return Object.fromEntries(
    ids.map((id) => {
      const box = document.querySelector(`[${mark}="${id}"]`);
      if (!box || !drawn(box)) return [id, null];
      const b = rect(box);
      // Text is read by its own glyph box, so a box's own text does not count as its border edge.
      const shown = [box, ...box.querySelectorAll('*')].filter(
        (element) =>
          drawn(element) &&
          !element.closest(pieces) &&
          element.checkVisibility({ opacityProperty: true, visibilityProperty: true })
      );
      const leaves = [
        ...shown
          .filter((element) => element.matches('svg, img, canvas, input, button, select, textarea'))
          .map((element) => ({ parent: element.parentElement, box: rect(element) })),
        ...shown.flatMap((element) =>
          [...element.childNodes]
            .filter((node) => node.nodeType === 3 && node.textContent.trim())
            .map((node) => {
              const range = document.createRange();
              range.selectNodeContents(node);
              return { parent: element, box: range.getBoundingClientRect() };
            })
        )
      ].filter((leaf) => leaf.box.width > 0 && leaf.box.height > 0);
      const content = least();
      for (const leaf of leaves) {
        const l = leaf.box;
        let cutTop = false;
        let cutBottom = false;
        for (let up = leaf.parent; up && up !== box.parentElement; up = up.parentElement) {
          if (!scrolls(up)) continue;
          if (l.top < rect(up).top) cutTop = true;
          if (l.bottom > rect(up).bottom) cutBottom = true;
        }
        if (!cutTop) keep(content, 'top', l.top - b.top);
        if (!cutBottom) keep(content, 'bottom', b.bottom - l.bottom);
        keep(content, 'left', l.left - b.left);
        keep(content, 'right', b.right - l.right);
      }
      const rowRoom = least();
      for (const row of rows ? [...box.querySelectorAll(rows)].filter(drawn) : []) {
        // Count a row only for its own nearest bordered/filled box, not an outer card that wraps a well.
        let owner = row.parentElement;
        while (owner && owner !== box && !drawsEdge(owner)) owner = owner.parentElement;
        if (owner !== box) continue;
        const r = rect(row);
        const style = globalThis.getComputedStyle(row);
        const inner = (side) =>
          parseFloat(style[`border${side}Width`]) + parseFloat(style[`padding${side}`]);
        keep(rowRoom, 'top', r.top + inner('Top') - b.top);
        keep(rowRoom, 'right', b.right - (r.right - inner('Right')));
        keep(rowRoom, 'bottom', b.bottom - (r.bottom - inner('Bottom')));
        keep(rowRoom, 'left', r.left + inner('Left') - b.left);
      }
      return [id, { content, rows: rowRoom }];
    })
  );
};

/**
 * Runs in the page. Marks every box `selector` matches with `mark` set to `loaded-<key>`, the key
 * being the box's `key` attribute or its place among the matches, and returns the ids for
 * `readLoaded`: the loaded box a placeholder box's twin is when the answer drew a new element.
 */
export const markLoaded = ({ selector, key, mark }) =>
  [...globalThis.document.querySelectorAll(selector)].map((box, index) => {
    const id = `loaded-${key ? box.getAttribute(key) : index}`;
    box.setAttribute(mark, id);
    return id;
  });

/**
 * The least room on `side` over `boxes` (readings from `readLoading` or `readLoaded`), null when
 * none was read: a missing reading or side counts as not read.
 */
export const leastRoom = (boxes, side) => {
  const gaps = boxes.map((box) => box?.[side]).filter((gap) => gap !== null && gap !== undefined);
  return gaps.length ? Math.min(...gaps) : null;
};

/**
 * `answer` (a route handler), holding every request `hold(url, request)` picks until
 * `release(next)` answers them, and every later one, with the route handler `next`. Holding starts
 * at once with `from: 'start'`, else when `start()` is called. `extra(route, url, request)` answers
 * a request first when it returns true.
 */
export const heldRoute = (answer, { hold, from = 'start', extra }) => {
  let holding = from === 'start';
  let released = false;
  const held = [];
  return {
    route: async (route) => {
      const request = route.request();
      const url = new URL(request.url());
      if (holding && !released && hold(url, request)) {
        held.push(route);
        return;
      }
      if (extra && (await extra(route, url, request))) return;
      await answer(route);
    },
    start: () => {
      holding = true;
    },
    release: async (next) => {
      released = true;
      answer = next;
      await Promise.all(held.splice(0).map((waiting) => answer(waiting).catch(() => null)));
    }
  };
};

/**
 * The server of `stub` with the reads of `paths` held until `end('answered')` answers them or
 * `end('failed')` lets them fail.
 */
export const heldReads = (stub, paths, serve = server(stub)) => {
  const hold = (url, request) => request.method() === 'GET' && paths.includes(url.pathname);
  const held = heldRoute(serve, { hold });
  const endings = {
    answered: serve,
    failed: (route) => {
      const request = route.request();
      return hold(new URL(request.url()), request) ? failed(route) : serve(route);
    }
  };
  return { route: held.route, end: (ending) => held.release(endings[ending]) };
};

/**
 * A route handler that answers each request of `paths` with `reads.next`, or what the promise there
 * resolves to (null is a failure), and counts it in `reads.asked`. `rest` answers the others.
 */
export const routeReads = (paths, reads, rest) => async (route) => {
  if (!paths.includes(new URL(route.request().url()).pathname)) return rest(route);
  reads.asked += 1;
  const answer = await reads.next;
  return answer === null
    ? route.fulfill({ status: 503, json: {} })
    : route.fulfill({ json: answer });
};

/** `heldRoute` over `server(stub)`; its `release(next)` takes the next answers, as `server` does. */
const heldServer = (stub, options) => {
  const held = heldRoute(server(stub), options);
  return { ...held, release: (next) => held.release(server(next)) };
};

export const apiGet = (url, request) =>
  url.pathname.startsWith('/api/') && request.method() === 'GET';
export const under =
  (...paths) =>
  (url) =>
    paths.some((path) => url.pathname.startsWith(path));

export const base = () => ({ ...adminAnswers, '/api/dashboard/batch': dashboardBatch() });
export const LIVE = { lancache_time_range: 'live' };

/** One client row of the dashboard batch, so the loaded Top Clients table and Clients page draw rows. */
const clientRow = {
  clientIp: '10.0.0.1',
  totalCacheHitBytes: 60 * 1024 ** 3,
  totalCacheMissBytes: 40 * 1024 ** 3,
  totalBytes: 100 * 1024 ** 3,
  cacheHitPercent: 60,
  totalDownloads: 12,
  lastActivityUtc: '2026-12-07T08:59:00Z',
  isGrouped: false
};
export const loadedBatch = () => ({
  ...base(),
  '/api/dashboard/batch': {
    ...buildBatch({ servicesCount: 7, downloadsCount: 5, gamesCount: 6 }),
    clients: [clientRow]
  }
});

/** The filled app of `loadedBatch` while `events` run. */
export const whileRunning = (events) => ({
  ...loadedBatch(),
  '/api/events': events,
  '/api/events/active': events
});

/** The memory page's figures. */
export const memoryStats = {
  totalSystemMemoryMB: 16384,
  totalSystemMemoryGB: 16,
  workingSetMB: 512,
  workingSetGB: 0.5,
  managedMB: 256,
  managedGB: 0.25,
  unmanagedMB: 256,
  unmanagedGB: 0.25,
  totalAllocatedMB: 1024,
  totalAllocatedGB: 1,
  heapSizeMB: 300,
  heapSizeGB: 0.29,
  committedMB: 600,
  committedGB: 0.59,
  fragmentedMB: 10,
  fragmentedGB: 0.01,
  threadCount: 40,
  handleCount: 900,
  gen0Collections: 10,
  gen1Collections: 5,
  gen2Collections: 1,
  timestamp: '2026-12-07T12:00:00Z'
};

/** Opens `state` and leaves it loading; null when the app never showed it. */
export const reach = async (browser, state, width) => {
  const held = heldServer(state.stub, {
    hold: state.hold,
    from: state.from ?? 'start',
    extra: state.extra
  });
  const opened = await openTab(browser, {
    width,
    language: 'en',
    stored: state.stored,
    route: state.wrap ? state.wrap(held.route) : held.route,
    tab: state.from === 'tab' ? 'dashboard' : state.tab,
    shown: state.from === 'tab' ? '.recent-downloads-panel' : state.shown
  }).catch(() => null);
  if (!opened) return null;
  if (state.from === 'tab') {
    held.start();
    if (!(await showTab(opened.page, state.tab, showing(opened.page, state.shown)))) {
      await opened.context.close();
      return null;
    }
  }
  if (state.act) {
    const acted = await state.act(opened.page).then(
      () => true,
      () => false
    );
    if (!acted) {
      await opened.context.close();
      return null;
    }
  }
  return { ...opened, held };
};
