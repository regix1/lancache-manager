// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useCallback, useEffect, useLayoutEffect, useRef, useState, type RefObject } from 'react';
import { flushSync } from 'react-dom';
import { useAnchorFollow, readAnchorRect, type AnchorRect } from './useAnchorFollow';
import { useExitPresence, DROPDOWN_EXIT_MS } from './useExitPresence';
import { clampToViewport } from '@utils/viewportClamp';

/** Where the panel's near edges sit, plus which way it opened. */
export interface PanelPlacement {
  top: number;
  left: number;
  /** True when the panel opened above its anchor, so the caller can pick the matching keyframe. */
  openUpward: boolean;
  /**
   * Height the panel has room for on the side it opened. Only a placement that sizes the
   * panel into its room returns this; the hook hands it back with the coordinates, so the
   * decision stays a function of the space it was given rather than a write during layout.
   */
  availableHeight?: number;
}

/**
 * Everything a placement decision can read, all of it in viewport CSS pixels.
 * Before mount, width uses the optional estimate and height is 0; see `useAnchoredPanel`.
 */
export interface PanelSpace {
  anchor: AnchorRect;
  panelWidth: number;
  panelHeight: number;
  viewportWidth: number;
  viewportHeight: number;
  gutter: number;
}

/** Replaces the built-in placement; returns viewport coordinates, same as it received. */
type PanelPlaceHandler = (space: PanelSpace) => PanelPlacement;

interface AnchoredPanelOptions {
  open: boolean;
  /** The trigger the panel is positioned from and follows. */
  anchorRef: RefObject<HTMLElement | null>;
  /** The panel itself, measured to decide the flip and the clamp. */
  panelRef: RefObject<HTMLElement | null>;
  /** Called on Escape and once the anchor is gone. */
  onClose: () => void;
  /**
   * Called on Escape, immediately after `onClose`. Separate from it because the hook also
   * closes when the anchor is lost, and a panel that returns focus to its trigger must not
   * do that to a trigger the reader has just scrolled away from.
   */
  onEscape?: () => void;
  /** Smallest gap kept between the panel and the viewport edge: `MENU_GUTTER_PX` or `POPOVER_GUTTER_PX`. */
  gutter: number;
  /** Which of the panel's edges lines up with the anchor's. */
  align?: 'left' | 'right';
  /** Gap between the anchor and the panel. Popovers use 8. */
  gap?: number;
  /** Estimates width before a positive panel layout width exists. */
  initialWidth?: (anchor: AnchorRect) => number;
  /** For a panel whose position is not an aligned box under its trigger. */
  place?: PanelPlaceHandler;
}

interface AnchoredPanel {
  /** True while the panel should stay mounted, including its exit animation. */
  present: boolean;
  /** True during the exit window, so the caller can swap in the exit animation. */
  closing: boolean;
  /** Document coordinates, for an absolutely positioned panel in a body portal. */
  position: PanelPlacement;
  /** The anchor's measured width, for a panel that takes its trigger's width as a minimum. */
  anchorWidth: number;
}

const DEFAULT_ANCHOR_GAP_PX = 4;
/** Position deltas at or below this are rounding noise, not movement. */
const POSITION_EPSILON_PX = 0.5;

/** A panel open right now: how to close it, its trigger, and its own element. */
interface OpenPanel {
  close: () => void;
  anchorRef: RefObject<HTMLElement | null>;
  panelRef: RefObject<HTMLElement | null>;
}

/**
 * Every panel open right now, app-wide, in the order they opened, so opening one can close the
 * others and Escape can close the newest one alone.
 */
const openPanels = new Set<OpenPanel>();

function isSamePlacement(a: PanelPlacement, b: PanelPlacement): boolean {
  return (
    a.openUpward === b.openUpward &&
    a.availableHeight === b.availableHeight &&
    Math.abs(a.top - b.top) <= POSITION_EPSILON_PX &&
    Math.abs(a.left - b.left) <= POSITION_EPSILON_PX
  );
}

function placeBelowAnchor(space: PanelSpace, align: 'left' | 'right', gap: number): PanelPlacement {
  const { anchor, panelWidth, panelHeight, viewportWidth, viewportHeight, gutter } = space;

  // Line the panel's matching edge up with the anchor's, then keep it on screen.
  const desiredLeft = align === 'right' ? anchor.right - panelWidth : anchor.left;
  const left = clampToViewport(desiredLeft, panelWidth, viewportWidth, gutter);

  // Open upward when the panel would not fit between the anchor and the viewport
  // bottom and there is more room above. Without this the absolutely positioned panel
  // overflows past the document's end, which grows the page's scroll height and reads
  // as the panel shoving the footer down instead of overlaying content. Height is 0
  // until the panel mounts, and a zero-height panel must not pick a side.
  const spaceBelow = viewportHeight - anchor.bottom;
  const fitsBelow = spaceBelow >= panelHeight + gap + gutter;
  const openUpward = panelHeight > 0 && !fitsBelow && anchor.top > spaceBelow;
  // A panel taller than the room on the side it picked is cut to that room and scrolls,
  // rather than being pulled back over its own trigger, where a second tap meant to close
  // it would land on one of its items instead.
  const room = Math.max(0, Math.floor((openUpward ? anchor.top : spaceBelow) - gap - gutter));
  const height = Math.min(panelHeight, room);
  const top = openUpward ? anchor.top - height - gap : anchor.bottom + gap;

  // A custom placement measures its panel at the height it was cut to, which equals the room,
  // so a height that reaches the room keeps the cut rather than dropping it on every pass.
  return {
    top,
    left,
    openUpward,
    availableHeight: panelHeight > 0 && panelHeight >= room ? room : undefined
  };
}

// Exported apart from its declaration: a panel with its own horizontal rule still takes the side
// and the cut from here, and the declaration stays a plain function that tests lift by its text.
export { placeBelowAnchor };

/**
 * Places a portalled panel against its trigger and keeps it there.
 *
 * This is the composition every floating panel here needs: clamp the panel inside the
 * viewport (`clampToViewport`), carry it with its trigger through a reflow
 * (`useAnchorFollow`), re-place it when its own height changes, hold it mounted through
 * its exit animation (`useExitPresence`), and close it on Escape. None of that is
 * re-implemented here.
 *
 * `position` comes back in DOCUMENT coordinates, so the panel is `position: absolute`
 * in a body portal. Anchoring it in viewport coordinates instead (`position: fixed`)
 * forces JavaScript to re-place it on every scroll frame and it visibly wobbles against
 * its trigger; absolute placement lets the compositor carry both together for free.
 *
 * There is deliberately no scroll listener and no click-outside handling. Scrolling can
 * no longer misposition a panel that follows its trigger; a panel whose trigger the user
 * scrolled away closes through `onClose`, while a layout shift scrolls the trigger back
 * into view as long as the panel is still open. Click-outside stays with the caller,
 * whose trigger detection differs panel by panel.
 */
export function useAnchoredPanel(options: AnchoredPanelOptions): AnchoredPanel {
  const {
    open,
    anchorRef,
    panelRef,
    onClose,
    onEscape,
    gutter,
    align = 'left',
    gap = DEFAULT_ANCHOR_GAP_PX,
    initialWidth,
    place
  } = options;

  const [position, setPosition] = useState<PanelPlacement>({
    top: 0,
    left: 0,
    openUpward: false
  });
  const [anchorWidth, setAnchorWidth] = useState(0);
  const { present, closing } = useExitPresence(open, DROPDOWN_EXIT_MS);
  const scrollAtOpen = useRef<{ x: number; y: number } | null>(null);
  // Set while this hook holds a cut-down height on the panel, so the next placement measures
  // the panel's full content height instead of the height it was cut to.
  const cappedRef = useRef(false);

  const handleAnchorMove = useCallback(
    (anchor: AnchorRect): void => {
      const panel = panelRef.current;
      const measuredWidth = panel?.offsetWidth ?? 0;
      // A cut-down panel's own box is the room it was given, so deciding the side from it
      // would keep a panel on the side it is on even after the page made room elsewhere.
      const panelHeight =
        panel === null
          ? 0
          : cappedRef.current
            ? panel.scrollHeight + panel.offsetHeight - panel.clientHeight
            : panel.offsetHeight;
      const estimatedWidth = measuredWidth > 0 ? measuredWidth : (initialWidth?.(anchor) ?? 0);
      const space: PanelSpace = {
        anchor,
        // offsetWidth/offsetHeight, NOT getBoundingClientRect: the entrance keyframes
        // scale the panel, and a rect measured mid-animation reports that scaled size,
        // so an upward panel, placed by subtracting its height from the anchor's top,
        // would land on top of the trigger. Both are 0 before the panel mounts.
        panelWidth: Number.isFinite(estimatedWidth) && estimatedWidth >= 0 ? estimatedWidth : 0,
        panelHeight,
        // clientWidth/clientHeight over innerWidth/innerHeight: the scrollbar is not
        // space the panel can occupy, and clamping against it leaves the panel under it.
        viewportWidth: document.documentElement.clientWidth || window.innerWidth,
        viewportHeight: document.documentElement.clientHeight || window.innerHeight,
        gutter
      };

      const placement = place ? place(space) : placeBelowAnchor(space, align, gap);
      // A custom placement sizes its own panel from `availableHeight`; the default one has
      // no caller-side code for it, so the cut and the scroll are applied here, and every
      // menu placed below its trigger gets them.
      if (!place && panel !== null) {
        const capped = placement.availableHeight !== undefined;
        if (capped || cappedRef.current) {
          panel.style.maxHeight = capped ? `${placement.availableHeight}px` : '';
          panel.style.overflowY = capped ? 'auto' : '';
          cappedRef.current = capped;
        }
      }
      const next: PanelPlacement = {
        top: placement.top + window.scrollY,
        left: placement.left + window.scrollX,
        openUpward: placement.openUpward,
        availableHeight: placement.availableHeight
      };

      // An anchor sliding along while the panel is pinned at a gutter recomputes to the
      // same place every frame; without this that is a re-render per frame.
      setPosition((prev) => (isSamePlacement(prev, next) ? prev : next));
      setAnchorWidth((prev) =>
        Math.abs(prev - anchor.width) <= POSITION_EPSILON_PX ? prev : anchor.width
      );
    },
    [panelRef, gutter, align, gap, initialWidth, place]
  );

  // Keyed on `present` as well as `open`: the panel mounts a render after `open` flips,
  // and the flip decision needs its measured height, so place it again in the same
  // commit it appears in, before paint, rather than a frame later. This effect stops
  // once `open` goes false; the follow loop below stays on through the exit, so a panel
  // closing while the page reflows under it still fades out against its trigger.
  useLayoutEffect(() => {
    if (!open || !anchorRef.current) return;
    // Chrome can scroll the window while the panel's portal div is inserted (observed
    // inside the appendChild that mounts it, with no scroll API called anywhere). The
    // jump throws the anchor out of the viewport, and the follow loop's anchor-lost
    // check then closes a menu the reader just opened. Both passes of this effect run
    // before paint in the opening commit - one before the panel mounts, one after - so
    // no person can have scrolled between them: any delta seen here is that browser
    // adjustment, and putting the page back where it was cancels it.
    if (panelRef.current === null) {
      scrollAtOpen.current = { x: window.scrollX, y: window.scrollY };
    } else if (scrollAtOpen.current !== null) {
      const { x, y } = scrollAtOpen.current;
      scrollAtOpen.current = null;
      if (
        Math.abs(window.scrollX - x) > POSITION_EPSILON_PX ||
        Math.abs(window.scrollY - y) > POSITION_EPSILON_PX
      ) {
        window.scrollTo({ left: x, top: y, behavior: 'instant' });
      }
    }
    handleAnchorMove(readAnchorRect(anchorRef.current));
  }, [open, present, anchorRef, panelRef, handleAnchorMove]);

  useAnchorFollow({
    enabled: present,
    anchorRef,
    closing: !open,
    onAnchorMove: handleAnchorMove,
    // Closes when the user scrolls the trigger away or when it cannot be scrolled back.
    onAnchorLost: onClose
  });

  // The follow loop watches the ANCHOR, so a panel that changes its own height reports
  // nothing. A panel opened upward is placed by subtracting its height from the trigger,
  // so a menu that filtering makes shorter would drift off its button as the reader types.
  useEffect(() => {
    const panel = panelRef.current;
    if (!present || panel === null) return;

    const sizeObserver = new ResizeObserver(() => {
      const anchor = anchorRef.current;
      if (anchor !== null) {
        flushSync(() => {
          handleAnchorMove(readAnchorRect(anchor));
        });
      }
    });
    sizeObserver.observe(panel);
    return () => sizeObserver.disconnect();
  }, [present, panelRef, anchorRef, handleAnchorMove]);

  // Held in refs so new callback identities each render do not re-register the panel or
  // reorder its capture-phase Escape listener behind an enclosing menu's listener.
  const closeRef = useRef(onClose);
  const escapeRef = useRef(onEscape);
  useEffect(() => {
    closeRef.current = onClose;
    escapeRef.current = onEscape;
  }, [onClose, onEscape]);

  // This panel's one entry in `openPanels`, so the open loop and the Escape listener find the same
  // one. Built on the first render: callers pass refs that live as long as the panel does.
  const entryRef = useRef<OpenPanel>({ close: () => closeRef.current(), anchorRef, panelRef });

  // Only one panel is open at a time. A click-outside handler cannot promise that on its
  // own: a trigger opened from the keyboard sends no pointer event to the open panel.
  // A panel whose trigger sits inside another open panel (a dropdown in an Actions menu) is
  // drawn on top of it, so the panel holding that trigger stays open under it.
  useEffect(() => {
    if (!open) return;

    const entry = entryRef.current;
    for (const other of openPanels) {
      if (other.panelRef.current?.contains(entry.anchorRef.current)) continue;
      other.close();
    }
    openPanels.add(entry);
    return () => {
      openPanels.delete(entry);
    };
  }, [open]);

  useEffect(() => {
    if (!open) return;

    const handleEscape = (event: KeyboardEvent): void => {
      if (event.key !== 'Escape') return;
      // Every open panel listens. Only the one opened last answers, so Escape closes a list
      // and leaves the menu it was opened from, and the next Escape closes the menu.
      if (Array.from(openPanels).pop() !== entryRef.current) return;
      // Unwrap enclosing open panels so a panel inside a dialog still handles Escape when focus
      // sits on the dialog, while a panel left open behind another dialog yields to that dialog.
      let anchor = entryRef.current.anchorRef.current;
      for (const other of Array.from(openPanels).reverse()) {
        if (other.panelRef.current?.contains(anchor)) anchor = other.anchorRef.current;
      }
      const dialog =
        event.target instanceof Element ? event.target.closest('[aria-modal="true"]') : null;
      if (dialog !== null && !dialog.contains(anchor)) return;
      event.stopPropagation();
      closeRef.current();
      escapeRef.current?.();
    };

    document.addEventListener('keydown', handleEscape, true);
    return () => document.removeEventListener('keydown', handleEscape, true);
  }, [open]);

  return { present, closing, position, anchorWidth };
}
