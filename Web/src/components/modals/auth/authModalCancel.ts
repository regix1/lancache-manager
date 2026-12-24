interface AuthModalCancelHandlers {
  cancelPendingRequest: () => void;
  resetAuthForm: () => void;
  onCancelLogin?: () => void;
  onClose: () => void;
}

/**
 * Cancels an in-flight login and closes its modal: stops any pending request, clears the typed
 * credentials, tells the caller the login ended, then closes. `handleExplicitCancel` was
 * byte-identical across the Steam, Epic and Xbox auth modals, so it lives here once instead of
 * three times.
 */
export function cancelAuthModalLogin({
  cancelPendingRequest,
  resetAuthForm,
  onCancelLogin,
  onClose
}: AuthModalCancelHandlers): void {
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
}: Pick<AuthModalCancelHandlers, 'onCancelLogin' | 'onClose'> & {
  setIsSubmitting: (submitting: boolean) => void;
}): void {
  setIsSubmitting(false);
  onCancelLogin?.();
  onClose();
}
