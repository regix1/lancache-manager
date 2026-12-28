// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

interface AuthModalCancelHandlers {
  setIsSubmitting: (submitting: boolean) => void;
  cancelPendingRequest: () => void;
  resetAuthForm: () => void;
  onCancelLogin?: () => void;
  onClose: () => void;
}

/**
 * Cancels an in-flight login and closes its modal: clears the busy mark first because the canceled
 * request can still be waiting and the next sign-in does not wait for it, stops any pending
 * request, clears the typed credentials, tells the caller the login ended, then closes.
 * `handleExplicitCancel` was byte-identical across the Steam, Epic and Xbox auth modals, so it
 * lives here once instead of three times.
 */
export function cancelAuthModalLogin({
  setIsSubmitting,
  cancelPendingRequest,
  resetAuthForm,
  onCancelLogin,
  onClose
}: AuthModalCancelHandlers): void {
  setIsSubmitting(false);
  cancelPendingRequest();
  resetAuthForm();
  onCancelLogin?.();
  onClose();
}

/**
 * Cancel in a dialog whose other closes only hide it (the Prefill page). The page ends the sign-in
 * itself and writes how that went, so nothing is canceled or cleared here first. A start that is
 * still held would keep the button busy and block the next Log in.
 */
export function cancelHiddenLogin({
  setIsSubmitting,
  onCancelLogin,
  onClose
}: Pick<AuthModalCancelHandlers, 'setIsSubmitting' | 'onCancelLogin' | 'onClose'>): void {
  setIsSubmitting(false);
  onCancelLogin?.();
  onClose();
}
