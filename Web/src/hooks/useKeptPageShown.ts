// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useEffect, useRef } from 'react';

/**
 * Runs `onShown` when the browser shows a page it had kept, as after Back from an identity service.
 * Such a page goes on with the state it left with, so a button that was busy when the page left
 * would stay busy.
 */
export function useKeptPageShown(onShown: () => void): void {
  const onShownRef = useRef(onShown);
  onShownRef.current = onShown;

  useEffect(() => {
    const handlePageShow = (event: PageTransitionEvent): void => {
      if (event.persisted) onShownRef.current();
    };
    window.addEventListener('pageshow', handlePageShow);
    return () => window.removeEventListener('pageshow', handlePageShow);
  }, []);
}
