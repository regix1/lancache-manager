// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useEffect, useLayoutEffect, useRef, useState, type RefObject } from 'react';
import { useVirtualizer, useWindowVirtualizer } from '@tanstack/react-virtual';
import { useIsDesktop } from '@hooks/useMediaQuery';

interface ListVirtualizerOptions<TElement extends HTMLElement = HTMLDivElement> {
  count: number;
  scrollElementRef: RefObject<TElement | null>;
  estimateSize: (index: number) => number;
  overscan: number;
  measureElement: (element: Element) => number;
  scrollResetKey?: string;
}

/**
 * Switches between an inner-box virtualizer at desktop widths (>= 1024 px) and
 * a window virtualizer on narrow viewports so touch drags scroll the page.
 * Both underlying hooks run unconditionally to satisfy the Rules of Hooks, with
 * `enabled` gating the inactive instance so it attaches no listeners.
 */
export function useListVirtualizer<TElement extends HTMLElement = HTMLDivElement>({
  count,
  scrollElementRef,
  estimateSize,
  overscan,
  measureElement,
  scrollResetKey
}: ListVirtualizerOptions<TElement>) {
  const isDesktop = useIsDesktop();
  const active = count > 0;
  const [scrollMargin, setScrollMargin] = useState(0);

  useLayoutEffect(() => {
    if (isDesktop || !active) {
      setScrollMargin(0);
      return;
    }
    const el = scrollElementRef.current;
    if (!el) return;

    const readOffset = () => {
      const rect = el.getBoundingClientRect();
      if (rect.width === 0 && rect.height === 0) return;
      const next = Math.round(rect.top + window.scrollY);
      setScrollMargin((prev) => (prev === next ? prev : next));
    };

    readOffset();
    const observer = new ResizeObserver(readOffset);
    for (let node: HTMLElement | null = el; node; node = node.parentElement) {
      observer.observe(node);
    }
    window.addEventListener('resize', readOffset);
    return () => {
      observer.disconnect();
      window.removeEventListener('resize', readOffset);
    };
  }, [isDesktop, active, scrollElementRef]);

  const elementRef = useRef(scrollElementRef);
  elementRef.current = scrollElementRef;
  const isDesktopRef = useRef(isDesktop);
  isDesktopRef.current = isDesktop;

  // Reset scroll to the top of the list when the reader changes filter, sort,
  // page size, or page. On desktop this resets the inner box; on phones it
  // scrolls the page back to the list top only when already scrolled past it.
  useEffect(() => {
    if (scrollResetKey === undefined) return;
    const el = elementRef.current.current;
    if (!el) return;
    if (isDesktopRef.current) {
      el.scrollTop = 0;
      return;
    }
    const listTop = Math.round(el.getBoundingClientRect().top + window.scrollY);
    if (window.scrollY > listTop) {
      window.scrollTo(0, listTop);
    }
  }, [scrollResetKey]);

  const elementVirtualizer = useVirtualizer({
    count: isDesktop && active ? count : 0,
    enabled: isDesktop && active,
    getScrollElement: () => scrollElementRef.current,
    estimateSize,
    overscan,
    measureElement
  });

  const windowVirtualizer = useWindowVirtualizer({
    count: !isDesktop && active ? count : 0,
    enabled: !isDesktop && active,
    scrollMargin,
    estimateSize,
    overscan,
    measureElement
  });

  return {
    virtualizer: isDesktop ? elementVirtualizer : windowVirtualizer,
    isDesktop,
    scrollMargin: isDesktop ? 0 : scrollMargin
  };
}
