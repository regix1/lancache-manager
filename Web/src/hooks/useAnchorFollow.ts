// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useEffect, useLayoutEffect, useRef, type RefObject } from 'react';
import { flushSync } from 'react-dom';

/**
 * Viewport geometry of an anchor (trigger) element. Collision decisions (which
 * side to open on, clamping to the screen edge) are made in viewport space, so
 * this is what the follow handler receives. A plain object rather than the live
 * DOMRect so the previous frame's values survive the next layout.
 */
export interface AnchorRect {
  top: number;
  left: number;
  bottom: number;
  right: number;
  width: number;
  height: number;
}

/** Called when the anchor's position in the *document* changes, with its fresh viewport rect. */
type AnchorMoveHandler = (rect: AnchorRect) => void;

/** Called when the anchor is disconnected, scrolled away by the user, or cannot be brought back into view. */
type AnchorLostHandler = () => void;

interface AnchorFollowOptions {
  /** Whether the overlay is currently mounted / on screen. */
  enabled: boolean;
  /** The trigger element the overlay is positioned from. */
  anchorRef: RefObject<HTMLElement | null>;
  /** Whether the overlay is closing and must not scroll its trigger back into view. */
  closing?: boolean;
  /** Repositions the overlay. Runs inside the frame, so keep it cheap. */
  onAnchorMove: AnchorMoveHandler;
  /**
   * Dismisses the overlay when the user scrolls its trigger away or when scrolling the
   * trigger back into view cannot recover it.
   */
  onAnchorLost?: AnchorLostHandler;
}

/**
 * Sub-pixel threshold below which an anchor is considered stationary. Guards
 * against re-render churn from rounding noise (fractional device pixels,
 * in-flight CSS transforms on ancestors).
 */
const ANCHOR_EPSILON_PX = 0.5;

/** Where the anchor sits on the page, independent of how far the page is scrolled. */
interface DocumentPoint {
  top: number;
  left: number;
  width: number;
  height: number;
}

/** Snapshots an element's viewport box in the same shape the follow loop compares. */
export function readAnchorRect(element: HTMLElement): AnchorRect {
  const rect = element.getBoundingClientRect();
  return {
    top: rect.top,
    left: rect.left,
    bottom: rect.bottom,
    right: rect.right,
    width: rect.width,
    height: rect.height
  };
}

function toDocumentPoint(rect: AnchorRect): DocumentPoint {
  return {
    top: rect.top + window.scrollY,
    left: rect.left + window.scrollX,
    width: rect.width,
    height: rect.height
  };
}

function hasMovedOnPage(previous: DocumentPoint | null, next: DocumentPoint): boolean {
  if (previous === null) return true;
  return (
    Math.abs(previous.top - next.top) > ANCHOR_EPSILON_PX ||
    Math.abs(previous.left - next.left) > ANCHOR_EPSILON_PX ||
    Math.abs(previous.width - next.width) > ANCHOR_EPSILON_PX ||
    Math.abs(previous.height - next.height) > ANCHOR_EPSILON_PX
  );
}

/** True once the anchor has scrolled completely outside the viewport. */
function isAnchorOffscreen(rect: AnchorRect): boolean {
  return (
    rect.bottom <= 0 ||
    rect.right <= 0 ||
    rect.top >= window.innerHeight ||
    rect.left >= window.innerWidth
  );
}

/** Distance from the top of the scrolled content, vertical clip state, and the scroll target to adjust. */
interface AnchorScroll {
  scrolledTop: number;
  clipped: boolean;
  target: HTMLElement | Window | null;
}

/**
 * Sums the anchor's top offset with the scroll of every vertical scroll box around it
 * and the page (counted once, unless an enclosing element is `position: fixed`).
 */
function readAnchorScroll(anchor: HTMLElement, rect: AnchorRect): AnchorScroll {
  let scrolledTop = rect.top;
  let clipped = false;
  let inFixed = false;
  let nearestScroller: HTMLElement | null = null;
  let clippedScroller: HTMLElement | null = null;

  for (let node: HTMLElement | null = anchor.parentElement; node; node = node.parentElement) {
    if (node === document.body || node === document.documentElement) continue;
    const style = getComputedStyle(node);
    const overflowY = style.overflowY;
    const isScrollable =
      (overflowY === 'auto' || overflowY === 'scroll') && node.scrollHeight > node.clientHeight;
    if (isScrollable) {
      scrolledTop += node.scrollTop;
      nearestScroller = node;
    }
    const clipsY =
      overflowY === 'auto' ||
      overflowY === 'scroll' ||
      overflowY === 'hidden' ||
      overflowY === 'clip';
    if (!clipped && clipsY) {
      const box = node.getBoundingClientRect();
      const innerTop = box.top + node.clientTop;
      const innerBottom = innerTop + node.clientHeight;
      if (rect.bottom <= innerTop || rect.top >= innerBottom) {
        clipped = true;
        clippedScroller = nearestScroller;
      }
    }
    if (style.position === 'fixed') {
      inFixed = true;
      break;
    }
  }

  if (!inFixed) {
    scrolledTop += window.scrollY;
  }

  return {
    scrolledTop,
    clipped,
    target: clipped ? clippedScroller : inFixed ? nearestScroller : window
  };
}

/**
 * Keeps a portalled overlay glued to its trigger.
 *
 * Overlays that snapshot `getBoundingClientRect()` at open time detach from their
 * trigger whenever the page reflows underneath them - the trigger moves, the
 * portalled overlay does not. The common case here is UniversalNotificationBar: it
 * is an in-flow sticky bar, so every notification that appears or finishes shifts
 * the whole page (and every trigger on it) vertically.
 *
 * A reflow fires no scroll and no resize event, and it does not necessarily change
 * the size of any element an observer could watch, so there is nothing to
 * subscribe to: the only universal signal is the anchor's own rect. This polls it
 * once per animation frame while `enabled` (the strategy floating-ui calls
 * `autoUpdate({ animationFrame: true })`).
 *
 * What it compares is the anchor's position *on the page*, not in the viewport.
 * Consumers position their overlay in document coordinates (`position: absolute`
 * offset by `window.scrollX/scrollY`), which means an ordinary scroll moves the
 * overlay and its trigger together, natively, on the compositor - so scrolling
 * reports no movement, does no work, and cannot make the overlay lag its trigger.
 * Anchoring an overlay in viewport coordinates instead (`position: fixed`) forces
 * JavaScript to re-place it every scroll frame, and the main thread cannot keep up
 * with a fast fling: the overlay visibly wobbles against its trigger. Only a real
 * reflow moves the anchor on the page. Its new coordinates must publish before
 * the browser paints so a portalled overlay stays attached during that frame.
 *
 * When the anchor leaves the viewport or an enclosing vertical scroll box, compare
 * its distance from the top of the scrolled content with the last visible position.
 * If that distance did not change, the user scrolled and `onAnchorLost` closes the
 * overlay. If it changed and the overlay is not closing, scroll its container (or
 * the page) instantly by that distance; close only if the anchor stays out of view,
 * is hidden, left sideways, or has no earlier position after a resize.
 *
 * The loop runs only while the overlay is on screen, so keep `enabled` tied to
 * mounted-ness (including any exit animation) rather than to the open flag.
 *
 * Two signals decide the anchor left view: its own rect against the viewport and
 * enclosing vertical overflow boxes, and an `IntersectionObserver`, whose
 * intersection rect is clipped by every ancestor.
 */
export function useAnchorFollow(options: AnchorFollowOptions): void {
  const { enabled, anchorRef, closing = false, onAnchorMove, onAnchorLost } = options;

  // Held in refs so a new callback identity each render never restarts the loop.
  const moveRef = useRef<AnchorMoveHandler>(onAnchorMove);
  const lostRef = useRef<AnchorLostHandler | undefined>(onAnchorLost);
  const closingRef = useRef<boolean>(closing);
  const anchorLostRef = useRef<boolean>(false);

  useEffect(() => {
    moveRef.current = onAnchorMove;
    lostRef.current = onAnchorLost;
  }, [onAnchorMove, onAnchorLost]);

  // Updated before paint so a closing render never scrolls on its first frame.
  useLayoutEffect(() => {
    closingRef.current = closing;
    if (!closing) anchorLostRef.current = false;
  }, [closing]);

  useEffect(() => {
    if (!enabled) return;

    anchorLostRef.current = false;
    let frameId = 0;
    let lastPoint: DocumentPoint | null = null;
    let lastScrolledTop: number | null = null;
    let active = true;

    const closeLost = (): void => {
      anchorLostRef.current = true;
      lostRef.current?.();
    };

    const followMovedAnchor = (
      anchor: HTMLElement,
      rect: AnchorRect,
      scroll: AnchorScroll
    ): AnchorRect | null => {
      if (
        closingRef.current ||
        (rect.width === 0 && rect.height === 0) ||
        rect.right <= 0 ||
        rect.left >= window.innerWidth ||
        lastScrolledTop === null ||
        scroll.target === null
      ) {
        return null;
      }
      const delta = scroll.scrolledTop - lastScrolledTop;
      if (Math.abs(delta) <= ANCHOR_EPSILON_PX) return null;

      scroll.target.scrollBy({ top: delta, behavior: 'instant' });
      const nextRect = readAnchorRect(anchor);
      const nextScroll = readAnchorScroll(anchor, nextRect);
      if (isAnchorOffscreen(nextRect) || nextScroll.clipped) return null;
      lastScrolledTop = nextScroll.scrolledTop;
      return nextRect;
    };

    const publishMove = (rect: AnchorRect): void => {
      const point = toDocumentPoint(rect);
      if (hasMovedOnPage(lastPoint, point)) {
        lastPoint = point;
        flushSync(() => {
          moveRef.current(rect);
        });
      }
    };

    const reposition = (): void => {
      const anchor = anchorRef.current;
      if (anchor === null || anchorLostRef.current) return;

      if (!anchor.isConnected) {
        closeLost();
        return;
      }

      let rect = readAnchorRect(anchor);
      const scroll = readAnchorScroll(anchor, rect);
      if (isAnchorOffscreen(rect) || scroll.clipped) {
        const nextRect = followMovedAnchor(anchor, rect, scroll);
        if (nextRect === null) {
          closeLost();
          return;
        }
        rect = nextRect;
      } else {
        lastScrolledTop = scroll.scrolledTop;
      }

      publishMove(rect);
    };

    const tick = (): void => {
      reposition();
      if (active) frameId = requestAnimationFrame(tick);
    };

    // A resize changes the viewport the overlay is clamped and flipped against
    // without necessarily moving the anchor on the page, so force a recompute and
    // drop the earlier scrolled position.
    const handleResize = (): void => {
      lastPoint = null;
      lastScrolledTop = null;
      reposition();
    };

    // The rect checks above only see the viewport and vertical overflow boxes; an
    // intersection catches any other ancestor clip such as horizontal overflow or
    // clip-path.
    const clipObserver = new IntersectionObserver((entries) => {
      const entry = entries[entries.length - 1];
      if (anchorLostRef.current || entry === undefined || entry.isIntersecting) return;
      const anchor = anchorRef.current;
      if (anchor === null || !anchor.isConnected) {
        closeLost();
        return;
      }
      const rect = readAnchorRect(anchor);
      const scroll = readAnchorScroll(anchor, rect);
      const nextRect = followMovedAnchor(anchor, rect, scroll);
      if (nextRect === null) {
        closeLost();
        return;
      }
      publishMove(nextRect);
    });

    const observedAnchor = anchorRef.current;
    if (observedAnchor !== null) {
      clipObserver.observe(observedAnchor);
    }

    frameId = requestAnimationFrame(tick);
    window.addEventListener('resize', handleResize);
    return () => {
      active = false;
      cancelAnimationFrame(frameId);
      clipObserver.disconnect();
      window.removeEventListener('resize', handleResize);
    };
  }, [enabled, anchorRef]);
}
