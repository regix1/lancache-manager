// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { noAutofill } from '@utils/autofill';
import React from 'react';
import { Modal } from '@components/ui/Modal';
import { ModalScrollLayout } from '@components/ui/ModalScrollLayout';
import { Button } from '@components/ui/Button';
import { EpicIcon } from '@components/ui/EpicIcon';
import FormField from '@components/ui/FormField';
import { ProgressBar } from '@components/ui/ProgressBar';
import { LoginSteps } from './LoginSteps';
import { LoginAttemptStatus } from './LoginAttemptStatus';
import { accessReasonKey } from './accessReason';
import { cancelAuthModalLogin, cancelHiddenLogin } from './authModalCancel';
import { type EpicAuthState, type EpicAuthActions } from '@hooks/useEpicMappingAuth';
import { useHeldValue } from '@hooks/useHeldValue';
import { useRetry } from '@hooks/useRetry';
import { describeEpicMappingRun } from '@hooks/useEpicMappingRun';
import { useTranslation } from 'react-i18next';

interface EpicAuthModalProps {
  opened: boolean;
  onClose: () => void;
  state: EpicAuthState;
  actions: EpicAuthActions;
  onCancelLogin?: () => void;
  /**
   * 'keep-pending' (the persistent-container flow): X, Escape and the footer button cancel the
   * daemon login; a backdrop click does nothing.
   * 'background' (the mapping sign-in): cancels until the server accepts the code; after that the
   * account is saved and the games are mapped in the background, so every close leaves the mapping
   * running.
   * 'hide' (the Prefill page): X, Escape and a backdrop click hide the dialog without canceling;
   * only the Cancel button ends the sign-in.
   */
  dismissBehavior: 'keep-pending' | 'background' | 'hide';
  /** Unix time in ms this login attempt expires at, from whichever timer governs THIS mount - only
   *  the login store has one. `null`/unset renders no countdown, which is the honest answer for the
   *  other Epic mounts: nothing client-side is counting there. */
  loginDeadline?: number | null;
  /** Persistent-container flow: set when the attempt ended before Epic asked for anything. The
   *  prompt keeps its error on screen and offers a new attempt in place of Continue.
   *  Mapping sign-in: set while `canAuthenticate` is false. The step stays, disabled, and its button
   *  reads the sign-in status again. */
  onRetry?: () => void | Promise<unknown>;
}

export const EpicAuthModal: React.FC<EpicAuthModalProps> = ({
  opened,
  onClose,
  state,
  actions,
  onCancelLogin,
  dismissBehavior,
  loginDeadline = null,
  onRetry
}) => {
  const { t } = useTranslation();
  const isKeepPending = dismissBehavior === 'keep-pending';
  const isHide = dismissBehavior === 'hide';
  const accepted = dismissBehavior === 'background' && state.codeAccepted === true;
  const { loading, needsAuthorizationCode, authorizationUrl } = state;
  // Hold the current step while the exit fade runs so closing on Cancel or success does not swap
  // back to the first step mid-animation.
  const live = React.useMemo(
    () => ({ ...state, loginDeadline, onRetry }),
    [state, loginDeadline, onRetry]
  );
  const shown = useHeldValue(opened ? live : null) ?? live;
  const { running: retrying, retry } = useRetry(() => onRetry?.());
  const mapping = shown.mapping;
  const accessReason = accepted ? null : accessReasonKey(shown);
  // Retry reads the status again and has no attempt of its own, so the step on screen stays.
  const canReadAgain = shown.onRetry !== undefined && shown.canAuthenticate === false;

  const { setAuthorizationCode, handleAuthenticate, cancelPendingRequest } = actions;

  const [isSubmitting, setIsSubmitting] = React.useState(false);

  // The code this step sends is not typed yet.
  const inputMissing = shown.needsAuthorizationCode && !shown.authorizationCode.trim();

  // The authorization URL has not come back from the daemon yet.
  const isConnecting = (shown.loading || isSubmitting) && !shown.needsAuthorizationCode;

  const handleCloseModal = () => {
    if (isHide || accepted) {
      onClose();
      return;
    }
    if (state.canAuthenticate !== undefined) {
      handleExplicitCancel();
      return;
    }
    if (loading || isSubmitting || needsAuthorizationCode) {
      cancelAuthModalLogin({
        setIsSubmitting,
        cancelPendingRequest,
        resetAuthForm: actions.resetAuthForm,
        onCancelLogin,
        onClose
      });
      return;
    }

    onClose();
  };

  const handleExplicitCancel = () => {
    cancelAuthModalLogin({
      setIsSubmitting,
      cancelPendingRequest,
      resetAuthForm: actions.resetAuthForm,
      onCancelLogin: actions.cancelLogin ?? onCancelLogin,
      onClose
    });
  };

  const cancelHidden = () => cancelHiddenLogin({ setIsSubmitting, onCancelLogin, onClose });

  const handleSubmit = async () => {
    if (isSubmitting || loading || inputMissing || state.canAuthenticate === false) return;
    setIsSubmitting(true);

    try {
      // The host closes the dialog when its task ends; a mapping sign-in keeps it open for the mapping's progress.
      await handleAuthenticate();
    } finally {
      setIsSubmitting(false);
    }
  };

  const handleOpenAuthUrl = () => {
    if (state.canAuthenticate === false || loading || isSubmitting) return;
    if (authorizationUrl) {
      window.open(authorizationUrl, '_blank', 'noopener,noreferrer');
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
          <span className="icon-box login-modal-icon login-modal-icon--epic">
            <EpicIcon size={20} />
          </span>
          <div className="min-w-0">
            <div>{t('modals.epicAuth.title')}</div>
            {isKeepPending && (
              <p className="login-modal-notice">{t('modals.epicAuth.containerAccountNotice')}</p>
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
            {accepted ? (
              <>
                <Button variant="default" onClick={onClose} className="min-h-[44px] sm:min-h-10">
                  {mapping?.phase === 'done' ||
                  mapping?.phase === 'failed' ||
                  mapping?.phase === 'canceled'
                    ? t('common.close')
                    : t('modals.epicAuth.actions.continueInBackground')}
                </Button>
                {(mapping?.phase === 'failed' || mapping?.phase === 'canceled') && (
                  <Button
                    variant="filled"
                    color="primary"
                    onClick={actions.retryLogin}
                    className="min-h-[44px] sm:min-h-10"
                  >
                    {t('common.retry')}
                  </Button>
                )}
              </>
            ) : (
              <Button
                variant="default"
                onClick={
                  isHide ? cancelHidden : isKeepPending ? handleExplicitCancel : handleCloseModal
                }
                className="min-h-[44px] sm:min-h-10"
              >
                {t('common.cancel')}
              </Button>
            )}
            {accepted ? null : shown.needsAuthorizationCode && !canReadAgain ? (
              <Button
                variant="filled"
                color="primary"
                onClick={handleSubmit}
                disabled={shown.canAuthenticate === false || inputMissing}
                aria-disabled={shown.loading || isSubmitting}
                className="min-h-[44px] sm:min-h-10"
              >
                {t('modals.epicAuth.actions.submitCode')}
              </Button>
            ) : shown.onRetry ? (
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
                {t('modals.epicAuth.actions.continue')}
              </Button>
            )}
          </div>
        }
      >
        {shown.recovering && (
          <p className="text-sm text-themed-secondary">{t('errors.integration.recovery')}</p>
        )}
        {accessReason && <p className="text-sm text-themed-secondary">{t(accessReason)}</p>}
        <LoginSteps
          steps={[t('modals.epicAuth.steps.link'), t('modals.epicAuth.steps.code')]}
          pastFirstStep={shown.needsAuthorizationCode}
        />

        {accepted && mapping && (
          <div className="space-y-3" role="status" aria-live="polite">
            <p className="text-sm text-themed-primary">{describeEpicMappingRun(mapping, t)}</p>
            {(mapping.phase === 'none' || mapping.phase === 'running') && (
              <ProgressBar
                value={mapping.percent}
                height="md"
                label={describeEpicMappingRun(mapping, t)}
              />
            )}
          </div>
        )}

        <div className="login-states">
          {/* Rendered in every state, so the live region is already in the page when the login
            moves on and its label changes. The error rides under it: it is the same title and
            reason the notification bar gets, drawn where the person is actually looking,
            because the modal sits over the bar and a rejected code used to change nothing on
            screen at all. */}
          {!accepted && (
            <LoginAttemptStatus
              label={
                isConnecting
                  ? t('modals.epicAuth.connectingSubtitle')
                  : shown.needsAuthorizationCode && (shown.loading || isSubmitting)
                    ? t('modals.epicAuth.authenticatingMessage')
                    : shown.needsAuthorizationCode
                      ? t('common.waitingForCode')
                      : shown.onRetry
                        ? t('common.pressRetry')
                        : ''
              }
              busy={shown.loading || isSubmitting}
              deadline={shown.loginDeadline}
              error={shown.error}
              errorTitle={t('common.errors.signInFailed', {
                platform: t('prefill.persistent.services.epic')
              })}
            />
          )}

          {/* Sign-in prompt, and the connect that follows it: the same box either way, so pressing
            Continue changes the line in the strip and moves the panel no pixels. A failed attempt
            swaps it for the error, so the prompt keeps about the same height. */}
          {!accepted && !shown.needsAuthorizationCode && (!shown.onRetry || canReadAgain) && (
            <div>
              <h3 className="text-base font-semibold text-themed-primary">
                {t('modals.epicAuth.signInTitle')}
              </h3>
              <p className="mt-1 text-sm text-themed-muted">
                {t('modals.epicAuth.signInDescription')}
              </p>
            </div>
          )}

          {/* Authorization Code Input - shown after user gets the URL */}
          {!accepted && shown.needsAuthorizationCode && (
            <>
              <h3 className="text-base font-semibold text-themed-primary">
                {t('modals.epicAuth.enterCodeTitle')}
              </h3>
              <div className="login-task">
                <ol className="list-decimal pl-5 text-sm text-themed-secondary">
                  <li>{t('modals.epicAuth.instructions.open')}</li>
                  <li>{t('modals.epicAuth.instructions.copy')}</li>
                  <li>{t('modals.epicAuth.instructions.paste')}</li>
                </ol>

                {shown.authorizationUrl && (
                  <Button
                    variant="default"
                    onClick={handleOpenAuthUrl}
                    disabled={shown.canAuthenticate === false || shown.loading || isSubmitting}
                    className="w-full sm:w-56 min-h-[44px] sm:min-h-10"
                  >
                    {t('modals.epicAuth.openEpicLogin')}
                  </Button>
                )}

                {/* Code Input */}
                <div>
                  <FormField label={t('modals.epicAuth.authorizationCodeLabel')}>
                    {(field) => (
                      <input
                        {...noAutofill}
                        {...field}
                        type="password"
                        value={shown.authorizationCode}
                        onChange={(e: React.ChangeEvent<HTMLInputElement>) =>
                          setAuthorizationCode(e.target.value)
                        }
                        onKeyPress={(e: React.KeyboardEvent<HTMLInputElement>) =>
                          e.key === 'Enter' && handleSubmit()
                        }
                        placeholder={t('modals.epicAuth.authorizationCodePlaceholder')}
                        className="w-full px-3 py-2.5 themed-input font-mono text-sm"
                        disabled={shown.canAuthenticate === false}
                        autoFocus
                      />
                    )}
                  </FormField>
                </div>
              </div>
            </>
          )}
        </div>
      </ModalScrollLayout>
    </Modal>
  );
};
