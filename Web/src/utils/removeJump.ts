// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { APP_EVENTS } from './constants';

// Which cached game or service the Logs & Cache Remove dialog should open for. A finished count
// card sets this before asking App to switch to Management; when Management is already open it
// listens for the window event instead of waiting for a remount.
export type RemoveJumpKind = 'steam' | 'epic' | 'named' | 'service';

interface RemoveJumpTarget {
  kind: RemoveJumpKind;
  key: string;
}

let pendingTarget: RemoveJumpTarget | null = null;

export const requestRemoveJump = (target: RemoveJumpTarget): void => {
  pendingTarget = target;
  window.dispatchEvent(
    new CustomEvent<RemoveJumpTarget>(APP_EVENTS.OPEN_REMOVE_FOR_TARGET, { detail: target })
  );
};

// Reading leaves the target in place so it can be read across render passes; the consumer that
// opens the dialog (or a non-admin page that never mounts it) clears it.
export const readRemoveJump = (): RemoveJumpTarget | null => pendingTarget;

export const clearRemoveJump = (): void => {
  pendingTarget = null;
};
