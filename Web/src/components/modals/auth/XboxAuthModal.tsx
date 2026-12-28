// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';
import { Alert } from '@components/ui/Alert';
import { Modal } from '@components/ui/Modal';
import { ModalScrollLayout } from '@components/ui/ModalScrollLayout';
import { Button } from '@components/ui/Button';
import { XboxIcon } from '@components/ui/XboxIcon';
import { LoginSteps } from './LoginSteps';
import { LoginAttemptStatus } from './LoginAttemptStatus';
import { accessReasonKey } from './accessReason';
import { cancelAuthModalLogin, cancelHiddenLogin } from './authModalCancel';
import { useCopyFeedback } from '@hooks/useCopyFeedback';
import { useHeldValue } from '@hooks/useHeldValue';
import { useRetry } from '@hooks/useRetry';
import { copyText } from '@utils/clipboard';
import { useTranslation } from 'react-i18next';

// The Xbox modal only consumes the device-code slice of an auth flow. Both the prefill-daemon
// flow (SteamLoginFlowState/SteamAuthActions, a superset) and the manager-side useXboxMappingAuth
// hook satisfy these narrow shapes structurally, so the modal stays decoupled from either stack.
interface XboxAuthModalState {
  canAuthenticate?: boolean;
  accessUnavailable?: boolean;
  ownershipReason?: string | null;
  recovering?: boolean;
  loading: boolean;
  needsDeviceCode: boolean;
  deviceUserCode: string;
  deviceVerificationUri: string;
  error: string | null;
  errorKey?: string;
  /** Persistent-container flow only: the i18n key of what the Log in waits for before it starts. */
  loginWaitKey?: string | null;
  /** Persistent-container flow only: Xbox refused the saved account, so this device code is a new one. */
  accountRefused?: boolean;
}

interface XboxAuthModalActions {
  handleAuthenticate: () => Promise<boolean>;
  resetAuthForm: () => void;
  cancelPendingRequest: () => void;
}

interface XboxAuthModalProps {
  opened: boolean;
  onClose: () => void;
  state: XboxAuthModalState;
  actions: XboxAuthModalActions;
  onCancelLogin?: () => void;
  /**
   * 'cancel' (default, the manager's own mapping-login flow): any close - X, backdrop, Escape, or
   * the footer button - cancels the in-flight login. 'keep-pending' (the persistent-container
   * flow): X, Escape and the footer button cancel the daemon login (including mid device-code); a
   * backdrop click does nothing. 'hide' (the Prefill page): X, Escape and a backdrop click hide
   * the dialog without canceling; only the Cancel button ends the sign-in.
   */
  dismissBehavior?: 'cancel' | 'keep-pending' | 'hide';
  /** Milliseconds since 1970-01-01 UTC at which this login attempt expires, from the login store.
   *  `null`/unset renders no countdown, which is the honest answer where nothing client-side is
   *  counting - the manager-side mapping login is polled by the backend and has no timer here. */
  loginDeadline?: number | null;
  /** Persistent-container flow: set when the attempt ended before Microsoft sent a device code. The
   *  prompt keeps its error on screen and offers a new attempt in place of Continue.
   *  Mapping sign-in: set while `canAuthenticate` is false. The step stays, disabled, and its button
   *  reads the sign-in status again. */
  onRetry?: () => void | Promise<unknown>;
}

/**
 * Microsoft OAuth device-code modal for Xbox prefill.
 *
 * No password ever enters the daemon container: the user opens the verification URL in
 * their own browser and enters the short user code shown here. The modal stays open while
 * the daemon polls Microsoft; AuthStateChanged drives success through the login store.
 * This is the closest sibling to Steam's device-confirmation, NOT Epic's code-paste flow.
 */
export const XboxAuthModal: React.FC<XboxAuthModalProps> = ({
  opened,
  onClose,
  state,
  actions,
  onCancelLogin,
  dismissBehavior = 'cancel',
  loginDeadline = null,
  onRetry
}) => {
  const { t } = useTranslation();
  const isKeepPending = dismissBehavior === 'keep-pending';
  const isHide = dismissBehavior === 'hide';
  const { loading, needsDeviceCode, deviceUserCode, deviceVerificationUri } = state;
  // A sign-in that ends clears its step in the same update that closes the dialog, so the dialog
  // draws what it showed when it was closed until it has faded out.
  const live = React.useMemo(
    () => ({ ...state, loginDeadline, onRetry }),
    [state, loginDeadline, onRetry]
  );
  const shown = useHeldValue(opened ? live : null) ?? live;
  const { running: retrying, retry } = useRetry(() => onRetry?.());
  const accessReason = accessReasonKey(shown);
  // Retry reads the status again and has no attempt of its own, so the step on screen stays.
  const canReadAgain = shown.onRetry !== undefined && shown.canAuthenticate === false;

  const { handleAuthenticate, cancelPendingRequest } = actions;

  const [isSubmitting, setIsSubmitting] = React.useState(false);
  const [copied, markCopied] = useCopyFeedback(false);
  const [copyFailed, setCopyFailed] = React.useState(false);

  // The device-code challenge has not come back from the daemon yet.
  const isConnecting = (shown.loading || isSubmitting) && !shown.needsDeviceCode;

  const handleCloseModal = () => {
    if (isHide) {
      onClose();
      return;
    }
    if (loading || isSubmitting || needsDeviceCode) {
      handleExplicitCancel();
      return;
    }

    onClose();
  };

  const handleExplicitCancel = () => {
    cancelAuthModalLogin({
      setIsSubmitting,
      cancelPendingRequest,
      resetAuthForm: actions.resetAuthForm,
      onCancelLogin,
      onClose
    });
  };

  const cancelHidden = () => cancelHiddenLogin({ setIsSubmitting, onCancelLogin, onClose });

  const handleSubmit = async () => {
    if (state.canAuthenticate === false || isSubmitting || loading) return;
    setIsSubmitting(true);

    try {
      const success = await handleAuthenticate();
      if (success) {
        onClose();
      }
    } finally {
      setIsSubmitting(false);
    }
  };

  const handleOpenVerificationUrl = () => {
    if (state.canAuthenticate === false) return;
    if (deviceVerificationUri) {
      window.open(deviceVerificationUri, '_blank', 'noopener,noreferrer');
    }
  };

  const handleCopyCode = async () => {
    if (state.canAuthenticate === false) return;
    // Says which of the two happened. navigator.clipboard is absent over plain http, which is how
    // most people reach this app, and a button that reports nothing there reads as dead next to a
    // nine-character code the user would otherwise retype by hand.
    const ok = await copyText(deviceUserCode);
    setCopyFailed(!ok);
    if (ok) {
      markCopied(true);
    }
  };

  return (
    <Modal
      opened={opened}
      onClose={isKeepPending ? handleExplicitCancel : handleCloseModal}
      dismissOnBackdrop={!isKeepPending}
      bodyFlexLayout
      // Keep-pending persistent-container login must stay clickable above a reopened Configure modal:
      // open it in the elevated stacking band. The guest/mapping flow ('cancel') stacks normally.
      stackPriority={isKeepPending ? 'elevated' : 'normal'}
      title={
        <div className="login-modal-header">
          <span className="icon-box login-modal-icon login-modal-icon--xbox">
            <XboxIcon size={20} />
          </span>
          <div className="min-w-0">
            <div>{t('modals.xboxAuth.title')}</div>
            {isKeepPending && (
              <p className="login-modal-notice">{t('modals.xboxAuth.containerAccountNotice')}</p>
            )}
          </div>
        </div>
      }
      size="md"
    >
      <ModalScrollLayout
        contentClassName="space-y-4 sm:space-y-6"
        actions={
          <div className="confirmation-modal__actions">
            <Button
              variant="default"
              onClick={
                isHide ? cancelHidden : isKeepPending ? handleExplicitCancel : handleCloseModal
              }
              className="min-h-[44px] sm:min-h-10"
            >
              {t('common.cancel')}
            </Button>
            {(!shown.needsDeviceCode || canReadAgain) &&
              (shown.onRetry ? (
                <Button
                  variant="filled"
                  color="primary"
                  onClick={retry}
                  loading={retrying}
                  aria-disabled={shown.loading && !canReadAgain}
                  className="min-h-[44px] sm:min-h-10"
                >
                  {t('common.retry')}
                </Button>
              ) : (
                <Button
                  variant="filled"
                  color="primary"
                  onClick={handleSubmit}
                  disabled={shown.canAuthenticate === false}
                  aria-disabled={shown.loading || isSubmitting}
                  className="min-h-[44px] sm:min-h-10"
                >
                  {t('modals.xboxAuth.actions.continue')}
                </Button>
              ))}
          </div>
        }
      >
        {accessReason && (
          <p className="text-sm text-themed-muted" role="status">
            {t(accessReason)}
          </p>
        )}
        {shown.recovering && (
          <p className="text-sm text-themed-muted">{t('errors.integration.recovery')}</p>
        )}
        <LoginSteps
          steps={[t('modals.xboxAuth.steps.code'), t('modals.xboxAuth.steps.approve')]}
          pastFirstStep={shown.needsDeviceCode}
        />

        <div className="login-states">
          {/* Rendered in every state, so the live region is already in the page when the login
            moves on and its label changes. The error rides under it: it is the same title and
            reason the notification bar gets, drawn where the person is actually looking,
            because the modal sits over the bar and a refused sign-in used to change nothing on
            screen at all. */}
          <LoginAttemptStatus
            label={
              isConnecting && shown.loginWaitKey
                ? t(shown.loginWaitKey)
                : isConnecting
                  ? t('modals.xboxAuth.connectingSubtitle')
                  : shown.needsDeviceCode
                    ? t('modals.xboxAuth.waitingMessage')
                    : shown.onRetry
                      ? t('common.pressRetry')
                      : ''
            }
            busy={isConnecting || shown.needsDeviceCode}
            deadline={shown.loginDeadline}
            error={shown.error}
            errorTitle={t('common.errors.signInFailed', {
              platform: t('prefill.persistent.services.xbox')
            })}
          />

          {/* Sign-in prompt, and the connect that follows it: the same box either way, so pressing
            Continue changes the line in the strip and moves the panel no pixels. A failed attempt
            swaps it for the error, so the prompt keeps about the same height. */}
          {!shown.needsDeviceCode && (!shown.onRetry || canReadAgain) && (
            <div>
              <h3 className="text-base font-semibold text-themed-primary">
                {t('modals.xboxAuth.signInTitle')}
              </h3>
              <p className="mt-1 text-sm text-themed-muted">
                {t('modals.xboxAuth.signInDescription')}
              </p>
            </div>
          )}

          {/* Device-code state - show the user code + verification URL */}
          {shown.needsDeviceCode && (
            <h3 className="text-base font-semibold text-themed-primary">
              {t('modals.xboxAuth.enterCodeTitle')}
            </h3>
          )}

          {/* Rendered in every state, like the strip above: a live region announces only what comes
            into it after the page has it. Empty, it takes no gap. */}
          <div className="login-task" role="status">
            {shown.accountRefused && (
              <Alert color="warning">{t('prefill.auth.xboxAccountRefused')}</Alert>
            )}
          </div>

          {shown.needsDeviceCode && (
            <div className="login-task">
              {shown.deviceUserCode && (
                <div className="well-surface flex flex-wrap items-center justify-between gap-3 px-4 py-2.5">
                  <span className="font-mono text-xl font-bold tracking-widest text-themed-primary select-all break-all">
                    {shown.deviceUserCode}
                  </span>
                  <span className="caps-label">{t('modals.xboxAuth.yourCode')}</span>
                </div>
              )}

              {/* Copy and open share one width, so the copied/failed feedback never moves them.
                  They stack below 640px: at 390px half the row is narrower than "Open
                  Microsoft page" on one line. */}
              <div className="flex flex-col gap-3 sm:flex-row">
                {shown.deviceUserCode && (
                  <Button
                    variant="default"
                    onClick={handleCopyCode}
                    disabled={shown.canAuthenticate === false}
                    className="sm:w-48 min-h-[44px] sm:min-h-10"
                  >
                    {copied
                      ? t('modals.xboxAuth.codeCopied')
                      : copyFailed
                        ? t('modals.xboxAuth.copyFailed')
                        : t('modals.xboxAuth.copyCode')}
                  </Button>
                )}
                {shown.deviceVerificationUri && (
                  <Button
                    variant="default"
                    onClick={handleOpenVerificationUrl}
                    disabled={shown.canAuthenticate === false}
                    className="sm:w-48 min-h-[44px] sm:min-h-10"
                  >
                    {t('modals.xboxAuth.openVerification')}
                  </Button>
                )}
              </div>

              <ol className="list-decimal pl-5 text-sm text-themed-secondary">
                <li>{t('modals.xboxAuth.instructions.open')}</li>
                <li>{t('modals.xboxAuth.instructions.approve')}</li>
                <li>{t('modals.xboxAuth.instructions.closes')}</li>
              </ol>
            </div>
          )}
        </div>
      </ModalScrollLayout>
    </Modal>
  );
};
