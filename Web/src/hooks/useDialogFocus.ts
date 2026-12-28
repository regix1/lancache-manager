// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useEffect, useRef, type RefObject } from 'react';

interface DrawnDialog {
  box: RefObject<HTMLElement | null>;
  opened: boolean;
  layer: number;
}

// Every dialog currently in the DOM, including closing fades, in insertion order.
const drawnDialogs = new Set<DrawnDialog>();
let pendingTimer: ReturnType<typeof setTimeout> | null = null;
let removals: MutationObserver | null = null;

const giveFocusToTopDialog = (): void => {
  pendingTimer = null;
  if (document.activeElement !== document.body) return;
  let top: DrawnDialog | null = null;
  for (const dialog of drawnDialogs) {
    if (top === null || dialog.layer >= top.layer) top = dialog;
  }
  // A closing dialog stays in the set so any dialog underneath waits until the fade finishes.
  if (top?.opened) top.box.current?.focus({ preventScroll: true });
};

const checkOnceFocusSettled = (): void => {
  if (pendingTimer !== null) return;
  // Wait one macrotask so activeElement settles after focusout and opening or restore effects run first.
  pendingTimer = setTimeout(giveFocusToTopDialog, 0);
};

/**
 * Moves focus back to the topmost open dialog box whenever focus drops to document.body,
 * covering removed, disabled, or hidden controls, clicks beside non-dismissible dialogs,
 * and controls removed inside portaled panels.
 */
export function useDialogFocus(
  box: RefObject<HTMLElement | null>,
  opened: boolean,
  drawn: boolean,
  layer: number
): void {
  const entry = useRef<DrawnDialog>({ box, opened, layer });
  useEffect(() => {
    entry.current.opened = opened;
    entry.current.layer = layer;
  }, [opened, layer]);
  useEffect(() => {
    if (!drawn) return;
    const dialog = entry.current;
    drawnDialogs.add(dialog);
    if (drawnDialogs.size === 1) {
      // Listen on document and observe body because portaled panels live outside the dialog box.
      document.addEventListener('focusout', checkOnceFocusSettled);
      removals = new MutationObserver(checkOnceFocusSettled);
      removals.observe(document.body, { childList: true, subtree: true });
    }
    return () => {
      drawnDialogs.delete(dialog);
      if (drawnDialogs.size === 0) {
        document.removeEventListener('focusout', checkOnceFocusSettled);
        removals?.disconnect();
        removals = null;
        if (pendingTimer !== null) {
          clearTimeout(pendingTimer);
          pendingTimer = null;
        }
        return;
      }
      // Recheck after removal so a dialog underneath recovers when the closed dialog's opener is gone.
      checkOnceFocusSettled();
    };
  }, [drawn]);
}
