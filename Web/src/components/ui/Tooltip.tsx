// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useState, useRef, useCallback, useEffect, useLayoutEffect } from 'react';
import { createPortal } from 'react-dom';
import { Info } from 'lucide-react';
import { useTranslation } from 'react-i18next';
import { useMediaQuery } from '@hooks/useMediaQuery';
import { APP_EVENTS } from '@utils/constants';
import { clampToViewport } from '@utils/viewportClamp';

type TooltipPosition = 'top' | 'bottom' | 'left' | 'right';
type TooltipStrategy = 'edge' | 'overlay';

interface TooltipProps {
  children?: React.ReactNode;
  content: React.ReactNode;
  position?: TooltipPosition;
  offset?: number;
  className?: string;
  contentClassName?: string;
  strategy?: TooltipStrategy;
  style?: React.CSSProperties;
}

const DEFAULT_OFFSET = 8;

// Long enough to cross the gap between the trigger and the box, so the pointer can reach the text
// instead of the box vanishing on the way. Required for hover content: someone magnifying the screen
// has to be able to pan across it.
const HIDE_GRACE_MS = 150;

const SHOW_DELAY_MS = 150;

// One box at a time, shared by every tooltip on the page. Without this, moving along a row of
// controls leaves the box you just left waiting out its grace period while the next one waits out
// its delay, so two are on screen at once and the swap reads as a stutter. The neighbor is closed
// the instant the pointer arrives, and because a tooltip is already being read the replacement skips
// the delay and appears at once, which is what makes a run along a toolbar feel like one box
// following the pointer.
let closeOpenTooltip: (() => void) | null = null;

// True when the trigger, or anything inside it, is painting less text than it holds. Both axes
// count, because the ellipsis comes from `truncate` on the width or `line-clamp` on the height, and
// only elements that actually clip are asked: one with visible overflow spills rather than hides, so
// its scroll size exceeding its client size hides nothing from the reader. Measured per hover rather
// than cached, which keeps it honest across resizes and font swaps.
const hasClippedText = (root: HTMLElement | null): boolean => {
  if (!root) {
    return false;
  }
  const nodes: HTMLElement[] = [root, ...root.querySelectorAll<HTMLElement>('*')];
  return nodes.some((node) => {
    const { overflowX, overflowY } = window.getComputedStyle(node);
    return (
      (overflowX !== 'visible' && node.scrollWidth > node.clientWidth + 1) ||
      (overflowY !== 'visible' && node.scrollHeight > node.clientHeight + 1)
    );
  });
};

// The open panels of EnhancedDropdown (TimeFilter's menu shares its class), MultiSelectDropdown,
// ActionMenu, the GitHub projects list and the calendar settings popover, each portalled straight
// into document.body, and the Dashboard's hidden-cards menu, which opens inside its own toolbar.
const MENU_PANEL_SELECTOR =
  '.ed-dropdown, .msd-dropdown, .am-dropdown, .github-dropdown-container, .calendar-settings-popover, .dash-hidden-dropdown';

// The tooltip layer paints above every menu panel, so while a menu is open a box from a control
// outside it, the menu's own trigger included, would land on its options. A panel marked
// data-closing is fading out and covers nothing, and Tab out of its last item lands focus on the
// next control while it is still on the page.
const menuCoversTrigger = (trigger: HTMLElement | null): boolean =>
  trigger !== null &&
  trigger.closest(MENU_PANEL_SELECTOR) === null &&
  Array.from(document.querySelectorAll(MENU_PANEL_SELECTOR)).some(
    (panel: Element) => !panel.hasAttribute('data-closing')
  );

const normalizeText = (value: string): string => value.replace(/\s+/g, ' ').trim();

// A box repeating words the reader can already read adds nothing, and lands on top of the very text
// it copies. So a plain-string content that matches the trigger's own visible text earns its box
// only while that text is actually cut off. Content saying anything the trigger does not - a full
// timestamp behind a relative one, the reason a control is disabled - is never suppressed, because
// the strings differ. Nothing at the call site has to opt in, and nothing written later has to
// remember to.
const repeatsVisibleText = (trigger: HTMLElement | null, content: React.ReactNode): boolean => {
  if (typeof content !== 'string' || trigger === null) {
    return false;
  }
  const visible = normalizeText(trigger.textContent);
  return visible !== '' && visible === normalizeText(content);
};

export const Tooltip: React.FC<TooltipProps> = ({
  children,
  content,
  position = 'top',
  offset = DEFAULT_OFFSET,
  className,
  contentClassName = '',
  strategy = 'edge',
  style
}) => {
  const [show, setShow] = useState(false);
  const [x, setX] = useState(0);
  const [y, setY] = useState(0);
  const isMobile = useMediaQuery('(max-width: 767px), (hover: none), (pointer: coarse)');
  const [globallyDisabled, setGloballyDisabled] = useState(
    document.documentElement.getAttribute('data-disable-tooltips') === 'true'
  );
  const triggerRef = useRef<HTMLDivElement>(null);
  const showTimeoutRef = useRef<NodeJS.Timeout | null>(null);
  const hideTimeoutRef = useRef<NodeJS.Timeout | null>(null);
  // The pointer arrived while a menu was open, so this box waits for the menu to close.
  const [hoverHeldByMenu, setHoverHeldByMenu] = useState(false);
  // Tab reached the trigger while a menu was open, so this box waits for the menu to close.
  const [focusHeldByMenu, setFocusHeldByMenu] = useState(false);
  // The box came up from a tap on a touch layout. The browser follows a tap with mouse events from
  // wherever its pointer last was, and the leave among them must not take the box away again: it
  // stays until the next tap elsewhere, a scroll or Escape.
  const openedByTapRef = useRef(false);

  // However the box went away, the next one comes up by hover or a new tap, never by this tap.
  useEffect(() => {
    if (!show) {
      openedByTapRef.current = false;
    }
  }, [show]);

  // Listen for tooltips setting changes
  useEffect(() => {
    const handleTooltipsChange = () => {
      const disabled = document.documentElement.getAttribute('data-disable-tooltips') === 'true';
      setGloballyDisabled(disabled);
      if (disabled) {
        setShow(false);
      }
    };
    window.addEventListener(APP_EVENTS.TOOLTIPS_CHANGE, handleTooltipsChange);
    return () => window.removeEventListener(APP_EVENTS.TOOLTIPS_CHANGE, handleTooltipsChange);
  }, []);

  // Only disable if globally disabled (not on mobile - we use touch there)
  const tooltipsDisabled = globallyDisabled;

  // Add scroll listener and click-outside handler to hide tooltip
  useEffect(() => {
    if (!show) return;

    const handleScroll = () => {
      setShow(false);
    };

    // Close tooltip when clicking outside (for mobile tap-to-toggle)
    const handleClickOutside = (e: MouseEvent | TouchEvent) => {
      if (triggerRef.current && !triggerRef.current.contains(e.target as Node)) {
        setShow(false);
      }
    };

    // Escape closes it without moving the pointer or the focus, which hover content has to allow.
    const handleKeyDown = (event: KeyboardEvent) => {
      if (event.key === 'Escape') {
        event.stopPropagation();
        // A show still pending from a pointer arrival would reopen the box the reader just dismissed.
        if (showTimeoutRef.current) {
          clearTimeout(showTimeoutRef.current);
          showTimeoutRef.current = null;
        }
        setShow(false);
      }
    };

    // A drawer or modal covering an open tooltip. The tooltip paints at z-300, above the drawer's
    // 200/201 on purpose so tooltips inside a drawer stay readable, which means a phone tap on a
    // Downloads card leaves the card's title tooltip stranded over the panel that same tap opened:
    // the tap never lands outside the trigger, so click-outside never fires.
    // What decides it is where the trigger sits, not when the panel appeared. Only Drawer and Modal
    // carry role="dialog", so a trigger inside one is on top of the panel and keeps its tooltip,
    // while a trigger outside is behind it and loses one. Asking about position rather than timing
    // is what makes this independent of whether the panel or the tooltip updated first, which a
    // check for the class arriving was not.
    const overlayCoversTrigger = () =>
      document.documentElement.classList.contains('modal-open') &&
      !!triggerRef.current &&
      !triggerRef.current.closest('[role="dialog"]');

    // A menu opening is the same case: a phone tap on a dropdown's label shows the label's box and
    // opens the menu in one event, and the box would sit on the first option.
    const coveredNow = () => overlayCoversTrigger() || menuCoversTrigger(triggerRef.current);

    if (coveredNow()) {
      setShow(false);
      return;
    }

    const overlayObserver = new MutationObserver(() => {
      if (coveredNow()) {
        setShow(false);
      }
    });
    overlayObserver.observe(document.documentElement, {
      attributes: true,
      attributeFilter: ['class']
    });
    // The whole subtree: a menu that opens in place (the hidden-cards menu) mounts a frame after
    // the tap that showed this box, deep inside the page rather than as a child of the body.
    overlayObserver.observe(document.body, { childList: true, subtree: true });

    // Listen for scroll events on window and any scrollable parents
    window.addEventListener('scroll', handleScroll, { passive: true, capture: true });
    window.addEventListener('touchmove', handleScroll, { passive: true, capture: true });
    document.addEventListener('keydown', handleKeyDown, { capture: true });

    // Add click-outside listener with a small delay to avoid immediate close
    const timeoutId = setTimeout(() => {
      document.addEventListener('click', handleClickOutside, { capture: true });
      document.addEventListener('touchstart', handleClickOutside, { capture: true });
    }, 10);

    return () => {
      clearTimeout(timeoutId);
      overlayObserver.disconnect();
      window.removeEventListener('scroll', handleScroll, { capture: true });
      window.removeEventListener('touchmove', handleScroll, { capture: true });
      document.removeEventListener('keydown', handleKeyDown, { capture: true });
      document.removeEventListener('click', handleClickOutside, { capture: true });
      document.removeEventListener('touchstart', handleClickOutside, { capture: true });
    };
  }, [show]);

  // The default icon opens on a tap on a phone, so its wrapper carries the 44px tap overlay,
  // which an svg cannot draw itself.
  const defaultChildren = (
    <span className="pointer-target-44 inline-flex">
      <Info
        className={`w-5 h-5 text-themed-muted p-1.5 -m-1.5 ${tooltipsDisabled ? '' : 'cursor-help'}`}
      />
    </span>
  );
  const childContent = children ?? defaultChildren;

  // A tooltip with no content must not render an empty hover box. Callers commonly pass
  // content conditionally (e.g. only when a control is disabled/read-only), so guard on it.
  const hasContent = content != null && content !== '';

  const closeNow = useCallback((): void => {
    if (showTimeoutRef.current) {
      clearTimeout(showTimeoutRef.current);
      showTimeoutRef.current = null;
    }
    if (hideTimeoutRef.current) {
      clearTimeout(hideTimeoutRef.current);
      hideTimeoutRef.current = null;
    }
    setShow(false);
  }, []);

  // Claim the page's single open slot while this box is up, and release it on the way down so a
  // later neighbor does not try to close a tooltip that has already gone.
  useEffect(() => {
    if (!show) {
      return;
    }
    closeOpenTooltip = closeNow;
    return () => {
      if (closeOpenTooltip === closeNow) {
        closeOpenTooltip = null;
      }
    };
  }, [show, closeNow]);

  // Nothing else replays a pointer or focus arrival, so a disabled control under a resting pointer,
  // or one Tab reached while the menu was open, would give no reason after the menu closes until it
  // was hovered or focused again.
  useEffect(() => {
    if (!hoverHeldByMenu && !focusHeldByMenu) return;
    const menuObserver = new MutationObserver(() => {
      if (menuCoversTrigger(triggerRef.current)) return;
      setHoverHeldByMenu(false);
      setFocusHeldByMenu(false);
      if (
        (hoverHeldByMenu && triggerRef.current?.matches(':hover')) ||
        (focusHeldByMenu && triggerRef.current?.contains(document.activeElement))
      ) {
        // The box focus put up when Tab left the menu still holds the slot.
        if (closeOpenTooltip !== null && closeOpenTooltip !== closeNow) {
          closeOpenTooltip();
        }
        setShow(true);
      }
    });
    // The whole subtree: a menu that opens in place (the hidden-cards menu) leaves from inside
    // the page rather than from the body's direct children.
    menuObserver.observe(document.body, { childList: true, subtree: true });
    return () => menuObserver.disconnect();
  }, [hoverHeldByMenu, focusHeldByMenu, closeNow]);

  // Cleanup timeouts on unmount
  useEffect(() => {
    return () => {
      if (showTimeoutRef.current) clearTimeout(showTimeoutRef.current);
      if (hideTimeoutRef.current) clearTimeout(hideTimeoutRef.current);
    };
  }, []);

  // Everything this box would say is already on the screen, unclipped.
  const addsNothing = (): boolean =>
    repeatsVisibleText(triggerRef.current, content) && !hasClippedText(triggerRef.current);

  // Tooltips nest: a disabled control can sit inside several, each with its own reason, and one
  // pointer arrival, focus or tap reaches all of them. Only the innermost one that has something to
  // say answers it; otherwise every box opens on the same spot and the outermost covers the reason
  // for this control. A box portalled out of a nested tooltip still bubbles through this trigger,
  // and is outside every trigger in the page, so it is not this tooltip's event either.
  const ownsEvent = (event: React.SyntheticEvent): boolean =>
    (event.target as Element).closest('[data-tooltip]') === triggerRef.current;

  const handleMouseEnter = (e: React.MouseEvent) => {
    if (tooltipsDisabled) return;

    // Clear any pending hide
    if (hideTimeoutRef.current) {
      clearTimeout(hideTimeoutRef.current);
      hideTimeoutRef.current = null;
    }

    if (addsNothing()) return;

    if (menuCoversTrigger(triggerRef.current)) {
      setX(e.clientX);
      setY(e.clientY);
      setHoverHeldByMenu(true);
      return;
    }

    // A neighbor's box goes at once rather than lingering through its grace period, and its
    // departure is what earns this one an immediate appearance.
    const replacingAnother = closeOpenTooltip !== null && closeOpenTooltip !== closeNow;
    if (replacingAnother) {
      closeOpenTooltip?.();
    }

    setX(e.clientX);
    setY(e.clientY);

    if (replacingAnother) {
      setShow(true);
      return;
    }

    showTimeoutRef.current = setTimeout(() => {
      setShow(true);
    }, SHOW_DELAY_MS);
  };

  // Keyboard reaches the same content, without which a tooltip is mouse-only and the full text
  // behind an ellipsis is unreachable for anyone tabbing. Focus lands on an interactive trigger, so
  // it anchors to the element's own box rather than to a pointer position, and shows without the
  // hover delay because arriving by Tab is already deliberate.
  const handleFocus = (event: React.FocusEvent) => {
    if (tooltipsDisabled || addsNothing()) return;

    // Keyboard arrivals only. A mouse press focuses the control too, and `focusin` beats the click,
    // so showing on every focus put the box on screen during the press and the click handler below
    // took it away again: a blink on every click of a control that has a tooltip. `:focus-visible`
    // is the browser's own answer to which arrivals deserve a focus affordance.
    if (!(event.target as HTMLElement).matches(':focus-visible')) return;

    closeNow();
    const rect = triggerRef.current?.getBoundingClientRect();
    if (rect) {
      setX(rect.left + rect.width / 2);
      setY(rect.top);
    }
    // Tab can scroll the trigger into view. Open after that scroll so it does not dismiss the hint.
    const focused = event.target;
    requestAnimationFrame(() => {
      if (document.activeElement === focused && triggerRef.current?.contains(focused as Node)) {
        if (menuCoversTrigger(triggerRef.current)) {
          setFocusHeldByMenu(true);
          return;
        }
        setShow(true);
      }
    });
  };

  const handleBlur = () => {
    if (showTimeoutRef.current) {
      clearTimeout(showTimeoutRef.current);
      showTimeoutRef.current = null;
    }
    setShow(false);
  };

  // Entering the box itself cancels the pending hide, so the pointer can rest on the text.
  const handleTooltipEnter = () => {
    if (hideTimeoutRef.current) {
      clearTimeout(hideTimeoutRef.current);
      hideTimeoutRef.current = null;
    }
  };

  const handleMouseMove = (e: React.MouseEvent) => {
    if (!tooltipsDisabled && strategy === 'overlay') {
      setX(e.clientX);
      setY(e.clientY);
    }
  };

  const handleMouseLeave = () => {
    // Clear any pending show
    if (showTimeoutRef.current) {
      clearTimeout(showTimeoutRef.current);
      showTimeoutRef.current = null;
    }

    if (openedByTapRef.current) return;

    // Hide after a grace period rather than at once, so the pointer can travel the gap into the box.
    hideTimeoutRef.current = setTimeout(() => {
      setShow(false);
    }, HIDE_GRACE_MS);
  };

  return (
    <>
      <div
        ref={triggerRef}
        className={className || 'inline-flex'}
        style={style}
        data-tooltip={hasContent ? '' : undefined}
        onMouseEnter={(e) => {
          if (ownsEvent(e)) handleMouseEnter(e);
        }}
        onMouseMove={handleMouseMove}
        onMouseLeave={handleMouseLeave}
        onFocus={(e) => {
          if (ownsEvent(e)) handleFocus(e);
        }}
        onBlur={handleBlur}
        onClick={(e) => {
          // On mobile, toggle tooltip on tap. Do NOT stopPropagation: the tap must
          // still bubble to a clickable parent (e.g. a Downloads card whose onClick
          // opens the details Drawer). Keep preventDefault to cancel the wrapped
          // element's default action without blocking the parent's click handler.
          if (isMobile && !tooltipsDisabled) {
            if (addsNothing() || !ownsEvent(e)) {
              return;
            }
            e.preventDefault();
            if (!show) {
              const rect = triggerRef.current?.getBoundingClientRect();
              if (rect) {
                setX(rect.left + rect.width / 2);
                setY(rect.top);
              }
            }
            openedByTapRef.current = !show;
            setShow(!show);
          }
        }}
        onClickCapture={() => {
          // On desktop, hide tooltip on click (user is taking action). A show still waiting out
          // its delay is dropped too, or it would appear over the menu the click just opened.
          // An arrival held back by the menu this click closes is dropped as well. This runs on
          // the way down because a dropdown trigger inside stops its click from bubbling.
          if (!isMobile || tooltipsDisabled) {
            closeNow();
            setHoverHeldByMenu(false);
            setFocusHeldByMenu(false);
          }
        }}
      >
        {childContent}
      </div>

      {show &&
        hasContent &&
        !tooltipsDisabled &&
        strategy === 'overlay' &&
        createPortal(<OverlayTooltip x={x} y={y} content={content} />, document.body)}

      {show &&
        hasContent &&
        !tooltipsDisabled &&
        strategy === 'edge' &&
        triggerRef.current &&
        createPortal(
          <EdgeTooltip
            trigger={triggerRef.current}
            content={content}
            position={position}
            offset={offset}
            contentClassName={contentClassName}
            onMouseEnter={handleTooltipEnter}
            onMouseLeave={handleMouseLeave}
            onNoRoom={closeNow}
          />,
          document.body
        )}
    </>
  );
};

// Cursor/tap-anchored tooltips for the 'overlay' strategy. Positioned relative to the
// pointer, then flipped/clamped to the viewport so they don't run off-screen near
// edges (a raw x+10/y+10 offset with no clamping was the cause of tooltips and
// popovers being cut off near the right/bottom edge, especially on mobile taps).
const OverlayTooltip: React.FC<{
  x: number;
  y: number;
  content: React.ReactNode;
}> = ({ x, y, content }) => {
  const ref = useRef<HTMLDivElement>(null);
  const [pos, setPos] = useState<{ x: number; y: number } | null>(null);
  const [isReady, setIsReady] = useState(false);

  useLayoutEffect(() => {
    if (!ref.current) return;

    const rect = ref.current.getBoundingClientRect();
    const viewportPadding = 12;
    const offset = 10;

    let left = x + offset;
    let top = y + offset;

    // Flip to the other side of the cursor if the default placement would overflow
    if (left + rect.width > window.innerWidth - viewportPadding) {
      left = x - rect.width - offset;
    }
    if (top + rect.height > window.innerHeight - viewportPadding) {
      top = y - rect.height - offset;
    }

    // Final clamp in case flipping still doesn't fit (e.g. near a corner)
    left = clampToViewport(left, rect.width, window.innerWidth, viewportPadding);
    top = clampToViewport(top, rect.height, window.innerHeight, viewportPadding);

    setPos({ x: left, y: top });
    setIsReady(true);
  }, [x, y]);

  return (
    <div
      ref={ref}
      className="tooltip-overlay"
      style={{
        left: pos?.x ?? x + 10,
        top: pos?.y ?? y + 10,
        opacity: isReady ? 1 : 0,
        transition: 'none'
      }}
    >
      {content}
    </div>
  );
};

// Edge-positioned tooltips for info icons
const EdgeTooltip: React.FC<{
  trigger: HTMLElement;
  content: React.ReactNode;
  position: TooltipPosition;
  offset: number;
  contentClassName: string;
  onMouseEnter: () => void;
  onMouseLeave: () => void;
  onNoRoom: () => void;
}> = ({
  trigger,
  content,
  position,
  offset,
  contentClassName,
  onMouseEnter,
  onMouseLeave,
  onNoRoom
}) => {
  const ref = useRef<HTMLDivElement>(null);
  const [pos, setPos] = useState<{ x: number; y: number } | null>(null);
  const [isReady, setIsReady] = useState(false);

  // Use useLayoutEffect to calculate position before browser paint
  useLayoutEffect(() => {
    if (!ref.current) return;

    const triggerRect = trigger.getBoundingClientRect();
    const tooltipRect = ref.current.getBoundingClientRect();
    const viewportPadding = 12;

    // A row inside an open menu has its neighbors directly above and below, so a box there covers
    // the next option. It goes beside the menu instead, level with the row, which takes the menu's
    // own left and right edges in place of the row's.
    const panelRect = trigger.closest(MENU_PANEL_SELECTOR)?.getBoundingClientRect();
    const rect = panelRect
      ? {
          left: panelRect.left,
          right: panelRect.right,
          width: panelRect.width,
          top: triggerRect.top,
          bottom: triggerRect.bottom,
          height: triggerRect.height
        }
      : triggerRect;

    const placeAt = (side: TooltipPosition, box: typeof rect): { x: number; y: number } => {
      switch (side) {
        case 'top': {
          const above = box.top - tooltipRect.height - offset;
          return {
            x: box.left + box.width / 2 - tooltipRect.width / 2,
            // Flip to bottom if would go off top
            y: above < viewportPadding ? box.bottom + offset : above
          };
        }
        case 'bottom': {
          const below = box.bottom + offset;
          return {
            x: box.left + box.width / 2 - tooltipRect.width / 2,
            // Flip to top if would go off bottom
            y:
              below + tooltipRect.height > window.innerHeight - viewportPadding
                ? box.top - tooltipRect.height - offset
                : below
          };
        }
        case 'left': {
          const left = box.left - tooltipRect.width - offset;
          return {
            // Flip to right if would go off left
            x: left < viewportPadding ? box.right + offset : left,
            y: box.top + box.height / 2 - tooltipRect.height / 2
          };
        }
        case 'right': {
          const right = box.right + offset;
          return {
            // Flip to left if would go off right
            x:
              right + tooltipRect.width > window.innerWidth - viewportPadding
                ? box.left - tooltipRect.width - offset
                : right,
            y: box.top + box.height / 2 - tooltipRect.height / 2
          };
        }
      }
    };

    let { x, y } = placeAt(panelRect ? 'left' : position, rect);

    // A menu on a narrow screen can leave no room on either side, and the clamp below would pull the
    // box back over the row it describes. An enabled row prints what its box would say, so that box
    // closes: one kept open but undrawn would still take the Escape meant for the menu. A disabled
    // row's box is the only place its reason shows, so it goes above or below the row instead, over
    // a neighboring option while it is open but never over this one.
    if (panelRect && x + tooltipRect.width > window.innerWidth - viewportPadding) {
      if (!trigger.querySelector(':disabled, [aria-disabled="true"]')) {
        onNoRoom();
        return;
      }
      ({ x, y } = placeAt('top', triggerRect));
    }

    // Clamp to viewport bounds
    x = clampToViewport(x, tooltipRect.width, window.innerWidth, viewportPadding);
    y = clampToViewport(y, tooltipRect.height, window.innerHeight, viewportPadding);

    // Update position and mark as ready - this happens synchronously before paint
    setPos({ x, y });
    setIsReady(true);
  }, [trigger, position, offset, onNoRoom]);

  // A long value like a filesystem path is a single unbreakable word, so the max-width caps the
  // box while the text paints straight through it and off the screen. break-words splits a word
  // only when it cannot fit on its own line, so ordinary prose is left exactly as it was.
  //
  // z-300 is the top of the overlay scale, above the drawer (200/201) and the dropdown panels
  // (250/251). Those panels are opaque, so at the old 90 a tooltip on a menu row landed behind
  // the menu. .tooltip-overlay in user.css carries the same value.
  return (
    <div
      ref={ref}
      className={`fixed z-[300] max-w-[min(448px,calc(100vw-24px))] break-words px-2.5 py-1.5 text-xs themed-card text-themed-secondary rounded-md tooltip-edge ${contentClassName}`}
      onMouseEnter={onMouseEnter}
      onMouseLeave={onMouseLeave}
      style={{
        left: pos?.x ?? 0,
        top: pos?.y ?? 0,
        // Use opacity for instant appear/disappear without animation
        opacity: isReady ? 1 : 0,
        // Ensure no transitions that could cause flying effect
        transition: 'none',
        // Prevent interaction during measurement
        pointerEvents: isReady ? 'auto' : 'none'
      }}
    >
      {content}
    </div>
  );
};

export const CacheInfoTooltip: React.FC = () => {
  const isMobile = useMediaQuery('(max-width: 767px)');
  const [globallyDisabled, setGloballyDisabled] = useState(
    document.documentElement.getAttribute('data-disable-tooltips') === 'true'
  );

  // Listen for tooltips setting changes
  useEffect(() => {
    const handleTooltipsChange = () => {
      const disabled = document.documentElement.getAttribute('data-disable-tooltips') === 'true';
      setGloballyDisabled(disabled);
    };
    window.addEventListener(APP_EVENTS.TOOLTIPS_CHANGE, handleTooltipsChange);
    return () => window.removeEventListener(APP_EVENTS.TOOLTIPS_CHANGE, handleTooltipsChange);
  }, []);

  const tooltipsDisabled = globallyDisabled || isMobile;

  return <CacheInfoTooltipInner tooltipsDisabled={tooltipsDisabled} />;
};

const CacheInfoTooltipInner: React.FC<{ tooltipsDisabled: boolean }> = ({ tooltipsDisabled }) => {
  const { t } = useTranslation();

  return (
    <Tooltip
      content={
        <div className="whitespace-normal sm:whitespace-nowrap">
          <span className="cache-hit font-medium">{t('cacheInfo.cacheHits')}</span>
          <span className="text-themed-secondary"> {t('cacheInfo.cacheHitsDesc')}</span>
          <span className="text-themed-muted mx-2">|</span>
          <span className="cache-miss font-medium">{t('cacheInfo.cacheMisses')}</span>
          <span className="text-themed-secondary"> {t('cacheInfo.cacheMissesDesc')}</span>
        </div>
      }
      contentClassName="sm:!max-w-none"
    >
      <Info className={`w-5 h-5 text-themed-muted ${tooltipsDisabled ? '' : 'cursor-help'}`} />
    </Tooltip>
  );
};
