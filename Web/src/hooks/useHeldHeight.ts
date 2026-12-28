// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useCallback, useEffect, useRef, type RefObject } from 'react';
import { useTimeFilter } from '@contexts/useTimeFilter';
import { DESKTOP_MEDIA_QUERY, useIsDesktop, useMediaQuery } from './useMediaQuery';

const WIDE_DESKTOP_MEDIA_QUERY = '(min-width: 1180px)';
const ROW_SELECTOR = '.dashboard-analytics-row';
const HELD_HEIGHT_PROPERTY = '--dashboard-analytics-held-height';

interface HeldHeightResult {
  anchorRef: RefObject<HTMLDivElement | null>;
  holdHeight: () => void;
}

/**
 * Holds the shared `.dashboard-analytics-row` height across desktop tab switches
 * via `--dashboard-analytics-held-height`, clearing on time-range changes, mount,
 * and 1024 px / 1180 px breakpoint crossings without clearing on live data refreshes.
 */
export function useHeldHeight(): HeldHeightResult {
  const anchorRef = useRef<HTMLDivElement | null>(null);
  const isDesktop = useIsDesktop();
  const isWideDesktop = useMediaQuery(WIDE_DESKTOP_MEDIA_QUERY);
  const { timeRange, customStartDate, customEndDate, selectedEventIds } = useTimeFilter();

  const customStartKey = customStartDate?.getTime() ?? null;
  const customEndKey = customEndDate?.getTime() ?? null;
  const eventIdsKey = selectedEventIds.join(',');

  const holdHeight = useCallback((): void => {
    if (!window.matchMedia(DESKTOP_MEDIA_QUERY).matches) {
      return;
    }
    const row = anchorRef.current?.closest<HTMLElement>(ROW_SELECTOR);
    if (!row) return;
    const height = row.getBoundingClientRect().height;
    if (height > 0) {
      row.style.setProperty(HELD_HEIGHT_PROPERTY, `${height}px`);
    }
  }, []);

  useEffect(() => {
    const row = anchorRef.current?.closest<HTMLElement>(ROW_SELECTOR);
    row?.style.removeProperty(HELD_HEIGHT_PROPERTY);
    return () => {
      row?.style.removeProperty(HELD_HEIGHT_PROPERTY);
    };
  }, [isDesktop, isWideDesktop, timeRange, customStartKey, customEndKey, eventIdsKey]);

  return { anchorRef, holdHeight };
}
