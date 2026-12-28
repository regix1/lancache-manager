// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { noAutofill } from '@utils/autofill';
import React, { useEffect } from 'react';
import { Modal } from '@components/ui/Modal';
import { ModalScrollLayout } from '@components/ui/ModalScrollLayout';
import { Button } from '@components/ui/Button';
import { SteamIcon } from '@components/ui/SteamIcon';
import FormField from '@components/ui/FormField';
import { accessReasonKey } from './accessReason';
import { cancelAuthModalLogin, cancelHiddenLogin } from './authModalCancel';
import { LoginSteps } from './LoginSteps';
import { LoginAttemptStatus } from './LoginAttemptStatus';
import { type SteamLoginFlowState, type SteamAuthActions } from '@hooks/useSteamAuthentication';
import { useHeldValue } from '@hooks/useHeldValue';
import { useRetry } from '@hooks/useRetry';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import { useTranslation } from 'react-i18next';

interface SteamAuthModalProps {
  opened: boolean;
  onClose: () => void;
  state: SteamLoginFlowState;
  actions: SteamAuthActions;
  /** Called when user cancels during device confirmation or under dismissBehavior 'hide'. */
  onCancelLogin?: () => void;
  /**
   * 'cancel' (default, the manager's own mapping-login flow): any close - X, backdrop, Escape, or
   * the footer button - cancels the in-flight login. 'keep-pending' (the persistent-container
   * flow): X, Escape and the footer button cancel the daemon login; a backdrop click does nothing.
   * 'hide' (the Prefill page): X, Escape and a backdrop click hide the dialog without canceling;
   * only the Cancel button ends the sign-in.
   */
  dismissBehavior?: 'cancel' | 'keep-pending' | 'hide';
  /** Prefill and persistent-container flows: the manager's own SteamAutoLogout event must not
   *  force-close a container login (that event is about the manager's mapping-flow session). */
  disableAutoLogoutClose?: boolean;
  /** Persistent-container flow only: show a "contacting daemon" state before any challenge has
   *  arrived, instead of the (empty) credentials form. */
  awaitingChallenge?: boolean;
  /** Milliseconds since 1970-01-01 UTC at which this login attempt expires, from whichever timer
   *  governs THIS mount: the login store or `useSteamLoginFlow`'s request timeout. `null`/unset
   *  renders no countdown. */
  loginDeadline?: number | null;
  /** Persistent-container flow: set when the attempt ended before Steam asked for anything. The
   *  prompt keeps its error on screen and offers a new attempt instead of a form that has no
   *  attempt to answer.
   *  Mapping sign-in: set while `canAuthenticate` is false. The step stays, disabled, and its button
   *  reads the sign-in status again. */
  onRetry?: () => void | Promise<unknown>;
}

export const SteamAuthModal: React.FC<SteamAuthModalProps> = ({
  opened,
  onClose,
  state,
  actions,
  onCancelLogin,
  dismissBehavior = 'cancel',
  disableAutoLogoutClose = false,
  awaitingChallenge = false,
  loginDeadline = null,
  onRetry
}) => {
  const { t } = useTranslation();
  const { on, off } = useSignalR();
  const isKeepPending = dismissBehavior === 'keep-pending';
  const isHide = dismissBehavior === 'hide';
  const { waitingForMobileConfirmation } = state;
  // Hold the current step while the exit fade runs so closing on Cancel or success does not swap
  // back to the credentials form mid-animation.
  const live = React.useMemo(
    () => ({ ...state, awaitingChallenge, loginDeadline, onRetry }),
    [state, awaitingChallenge, loginDeadline, onRetry]
  );
  const shown = useHeldValue(opened ? live : null) ?? live;
  const { running: retrying, retry } = useRetry(() => onRetry?.());

  const { loading, needsTwoFactor, needsEmailCode, username, password, twoFactorCode } = shown;
  const useManualCode = shown.useManualCode;

  const {
    setUsername,
    setPassword,
    setTwoFactorCode,
    setEmailCode,
    handleAuthenticate,
    cancelPendingRequest
  } = actions;

  // What this step sends is not typed yet. An app code step without the code box takes an empty code, which starts
  // the phone approval.
  const inputMissing = needsEmailCode
    ? !shown.emailCode.trim()
    : needsTwoFactor
      ? useManualCode && !twoFactorCode.trim()
      : !username.trim() || !password.trim();

  // Track if a submit is in progress to prevent spam clicks.
  const [isSubmitting, setIsSubmitting] = React.useState(false);

  // Listen for SteamAutoLogout event - if session is replaced, close the modal. This is about the
  // MANAGER's own mapping-flow session; a persistent-container login is unrelated and must not be
  // force-closed by it (diagnostic §6 item 5).
  useEffect(() => {
    if (!opened || disableAutoLogoutClose || state.canAuthenticate !== undefined) return;

    const handleAutoLogout = () => {
      cancelPendingRequest();
      actions.resetAuthForm();
      onClose();
    };

    on('SteamAutoLogout', handleAutoLogout);
    return () => {
      off('SteamAutoLogout', handleAutoLogout);
    };
  }, [
    opened,
    disableAutoLogoutClose,
    on,
    off,
    cancelPendingRequest,
    actions,
    onClose,
    state.canAuthenticate
  ]);

  const handleCloseModal = () => {
    if (isHide) {
      onClose();
      return;
    }
    if (state.canAuthenticate !== undefined) {
      handleExplicitCancel();
      return;
    }
    // Allow closing when waiting for mobile confirmation (user should be able to cancel).
    // onCancelLogin ends the daemon session in prefill mode and stops the credentials poll in the
    // manager's own flow: both are this dismiss ending the sign-in, so neither is gated on the mode.
    if (waitingForMobileConfirmation) {
      cancelAuthModalLogin({
        setIsSubmitting,
        cancelPendingRequest,
        resetAuthForm: actions.resetAuthForm,
        onCancelLogin,
        onClose
      });
      return;
    }

    if (!loading && !isSubmitting) {
      onClose();
    }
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
    // Prevent multiple clicks - check immediately before any async work
    if (isSubmitting || loading || inputMissing || state.canAuthenticate === false) return;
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

  // Opens the code box. The phone approval keeps waiting, and the code typed here goes into the
  // same sign-in, so nothing is canceled: whichever the person finishes first signs in.
  const handleSwitchToManualCode = () => {
    if (state.canAuthenticate === false) return;
    actions.switchToManualCode?.();
    actions.setWaitingForMobileConfirmation(false);
    actions.setNeedsTwoFactor(true);
    actions.setUseManualCode(true);
    actions.setTwoFactorCode('');
  };

  // Determine current step for visual indicator
  const getCurrentStep = () => {
    if (shown.waitingForMobileConfirmation) return 'mobile';
    if (shown.needsEmailCode) return 'email';
    if (shown.needsTwoFactor) return '2fa';
    return 'credentials';
  };

  const currentStep = getCurrentStep();

  const secondStepName = {
    credentials: t('modals.steamAuth.steps.verify'),
    email: t('modals.steamAuth.steps.email'),
    '2fa': t('modals.steamAuth.steps.guard'),
    mobile: t('modals.steamAuth.steps.phone')
  }[currentStep];

  // The manual-code escape hatch sits in the phone-approval step's own body rather than the
  // footer, so the footer keeps Cancel as its only button in that step and a mistaken press on
  // one never lands on the other.
  const showManualCodeButton =
    shown.waitingForMobileConfirmation && actions.switchToManualCode !== undefined;
  const isPhoneStage = !shown.awaitingChallenge && shown.waitingForMobileConfirmation;
  const accessReason = accessReasonKey(shown);
  // Retry reads the status again and has no attempt of its own, so the step on screen stays.
  const canReadAgain = shown.onRetry !== undefined && shown.canAuthenticate === false;
  const showsForm = !shown.onRetry || canReadAgain;

  return (
    <Modal
      opened={opened}
      onClose={isKeepPending ? handleExplicitCancel : handleCloseModal}
      dismissOnBackdrop={!isKeepPending}
      bodyFlexLayout
      // The persistent-container login (keep-pending) is a prompt that must always stay clickable
      // above the Configure modal, even if Configure is reopened after it - open it in the elevated
      // stacking band. The mapping/guest flow (dismissBehavior 'cancel') stacks normally.
      stackPriority={isKeepPending ? 'elevated' : 'normal'}
      title={
        <div className="login-modal-header">
          <span className="icon-box login-modal-icon login-modal-icon--steam">
            <SteamIcon size={20} />
          </span>
          <div className="min-w-0">
            <div>{t('modals.steamAuth.title')}</div>
            {isKeepPending && (
              <p className="login-modal-notice">{t('modals.steamAuth.containerAccountNotice')}</p>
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
            {shown.onRetry ? (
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
              !shown.waitingForMobileConfirmation && (
                <Button
                  variant="filled"
                  color="primary"
                  onClick={handleSubmit}
                  disabled={awaitingChallenge || shown.canAuthenticate === false || inputMissing}
                  aria-disabled={loading || isSubmitting}
                  className="min-h-[44px] sm:min-h-10"
                >
                  {shown.needsEmailCode
                    ? t('modals.steamAuth.actions.verify')
                    : shown.needsTwoFactor
                      ? t('modals.steamAuth.actions.confirm')
                      : t('modals.steamAuth.actions.login')}
                </Button>
              )
            )}
          </div>
        }
      >
        {shown.recovering && (
          <p className="text-sm text-themed-secondary">{t('errors.integration.recovery')}</p>
        )}
        {accessReason && (
          <p className="text-sm text-themed-secondary" role="status">
            {t(accessReason)}
          </p>
        )}
        <LoginSteps
          steps={[t('modals.steamAuth.steps.signIn'), secondStepName]}
          pastFirstStep={currentStep !== 'credentials'}
        />

        <div className="login-states">
          {/* Rendered in every state, so the live region is already in the page when the login
            moves on and its label changes. The error rides under it: it is the same title and
            reason the notification bar gets, drawn where the person is actually looking,
            because the modal sits over the bar and a wrong password used to change nothing on
            screen at all. */}
          <LoginAttemptStatus
            label={
              isPhoneStage
                ? t('modals.steamAuth.mobileConfirmation.waiting')
                : shown.awaitingChallenge || shown.loading || isSubmitting
                  ? t('modals.steamAuth.connectingSubtitle')
                  : shown.needsTwoFactor || shown.needsEmailCode
                    ? t('common.waitingForCode')
                    : shown.onRetry
                      ? t('common.pressRetry')
                      : t('modals.steamAuth.status.credentials')
            }
            busy={isPhoneStage || shown.awaitingChallenge || shown.loading || isSubmitting}
            deadline={shown.loginDeadline}
            error={shown.error}
            errorTitle={t('common.errors.signInFailed', {
              platform: t('prefill.persistent.services.steam')
            })}
          />

          {/* A new attempt has nothing to fill in: the status row above carries its error and the
              footer its Retry, so no heading is left standing over an empty step. */}
          {showsForm && (
            <div>
              <h3 className="text-base font-semibold text-themed-primary">
                {shown.needsEmailCode
                  ? t('modals.steamAuth.emailVerification.title')
                  : shown.needsTwoFactor
                    ? t('modals.steamAuth.twoFactor.title')
                    : isPhoneStage
                      ? t('modals.steamAuth.mobileConfirmation.title')
                      : t('modals.steamAuth.signInTitle')}
              </h3>
              {shown.needsEmailCode ? (
                <p className="mt-1 text-sm text-themed-muted">
                  {t('modals.steamAuth.emailVerification.help')}
                </p>
              ) : shown.needsTwoFactor ? (
                <p className="mt-1 text-sm text-themed-muted">
                  {t('modals.steamAuth.twoFactor.help')}
                  {!shown.useManualCode && <> {t('modals.steamAuth.twoFactor.leaveEmptyHint')}</>}
                </p>
              ) : isPhoneStage ? (
                <p className="mt-1 text-sm text-themed-muted">
                  {showManualCodeButton
                    ? t('modals.steamAuth.mobileConfirmation.phoneOrCode')
                    : t('modals.steamAuth.mobileConfirmation.phoneOnly')}
                </p>
              ) : shown.awaitingChallenge ? (
                <p className="mt-1 text-sm text-themed-muted">
                  {t('modals.steamAuth.connectingHelp')}
                </p>
              ) : null}
            </div>
          )}

          <div className="login-task">
            {!shown.needsTwoFactor &&
              !shown.needsEmailCode &&
              !shown.waitingForMobileConfirmation &&
              !shown.awaitingChallenge &&
              showsForm && (
                <>
                  <div>
                    <FormField label={t('modals.steamAuth.labels.username')}>
                      {(field) => (
                        <input
                          {...field}
                          type="text"
                          value={shown.username}
                          onChange={(e) => setUsername(e.target.value)}
                          placeholder={t('modals.steamAuth.placeholders.username')}
                          className="w-full px-3 py-2.5 themed-input"
                          disabled={
                            shown.canAuthenticate === false ||
                            shown.awaitingChallenge ||
                            shown.waitingForMobileConfirmation
                          }
                          autoComplete="username"
                        />
                      )}
                    </FormField>
                  </div>

                  <div>
                    <FormField label={t('modals.steamAuth.labels.password')}>
                      {(field) => (
                        <input
                          {...field}
                          type="password"
                          value={shown.password}
                          onChange={(e) => setPassword(e.target.value)}
                          onKeyPress={(e) => e.key === 'Enter' && handleSubmit()}
                          placeholder={t('modals.steamAuth.placeholders.password')}
                          className="w-full px-3 py-2.5 themed-input"
                          disabled={
                            shown.canAuthenticate === false ||
                            shown.awaitingChallenge ||
                            shown.waitingForMobileConfirmation
                          }
                          autoComplete="current-password"
                        />
                      )}
                    </FormField>
                  </div>

                  <p className="text-sm text-themed-muted">
                    {t('modals.steamAuth.security.description')}
                  </p>
                </>
              )}

            {shown.needsEmailCode && (
              <div>
                <FormField label={t('modals.steamAuth.labels.emailCode')}>
                  {(field) => (
                    <input
                      {...noAutofill}
                      {...field}
                      type="text"
                      value={shown.emailCode}
                      onChange={(e) => setEmailCode(e.target.value)}
                      onKeyPress={(e) => e.key === 'Enter' && handleSubmit()}
                      placeholder={t('modals.steamAuth.placeholders.guardCode')}
                      className="w-full px-3 py-3 themed-input text-center text-xl tracking-[0.5em] font-mono uppercase"
                      disabled={shown.canAuthenticate === false}
                      autoFocus
                      maxLength={5}
                    />
                  )}
                </FormField>
              </div>
            )}

            {shown.needsTwoFactor && (
              <div>
                <FormField label={t('modals.steamAuth.labels.guardCode')}>
                  {(field) => (
                    <input
                      {...noAutofill}
                      {...field}
                      type="text"
                      value={shown.twoFactorCode}
                      onChange={(e) => setTwoFactorCode(e.target.value.toUpperCase())}
                      onKeyPress={(e) => e.key === 'Enter' && handleSubmit()}
                      placeholder={t('modals.steamAuth.placeholders.guardCode')}
                      className="w-full px-3 py-3 themed-input text-center text-xl tracking-[0.5em] font-mono uppercase"
                      disabled={shown.canAuthenticate === false}
                      autoFocus
                      maxLength={5}
                    />
                  )}
                </FormField>
              </div>
            )}

            {/* Offered while the sign-in can take a code beside the phone approval: always on the
              manager's own sign-in, and on a container sign-in once its daemon asked for one. */}
            {showManualCodeButton && (
              <Button
                variant="default"
                onClick={handleSwitchToManualCode}
                disabled={shown.canAuthenticate === false}
                className="w-full sm:w-56 min-h-[44px] sm:min-h-10"
              >
                {t('modals.steamAuth.actions.enterCodeManually')}
              </Button>
            )}
          </div>
        </div>
      </ModalScrollLayout>
    </Modal>
  );
};
