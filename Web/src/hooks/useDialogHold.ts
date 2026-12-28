// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useEffect, type RefObject } from 'react';
import { holdAppRoot, holdScrollLock } from '@utils/appRoot';

/** While `drawn`, holds the page behind a dialog, moves the focus into it, and gives the focus back at the end. */
export function useDialogHold(dialog: RefObject<HTMLElement | null>, drawn: boolean): void {
  useEffect(() => {
    if (!drawn) return;
    const previous = document.activeElement;
    const element = dialog.current;
    if (element && !element.contains(previous)) element.focus();
    const releaseScrollLock = holdScrollLock();
    const releaseRoot = holdAppRoot(true);
    return () => {
      releaseScrollLock();
      releaseRoot();
      if (previous instanceof HTMLElement && document.contains(previous)) previous.focus();
    };
  }, [dialog, drawn]);
}
