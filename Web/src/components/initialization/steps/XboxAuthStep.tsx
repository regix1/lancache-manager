// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useEffect, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { CheckCircle, ExternalLink, KeyRound, Shield } from 'lucide-react';
import { Alert } from '@components/ui/Alert';
import { Button } from '@components/ui/Button';
import { XboxIcon } from '@components/ui/XboxIcon';
import { StepHeader } from '@components/initialization/StepHeader';
import { SignInReason } from '@components/initialization/SignInReason';
import LoadingSpinner from '@components/common/LoadingSpinner';
import { accessReasonKey } from '@components/modals/auth/accessReason';
import { useXboxMappingAuth } from '@hooks/useXboxMappingAuth';
import { useRetry } from '@hooks/useRetry';
import { failedAttempt, type FailureAttempt } from '@utils/failureAttempt';

interface XboxAuthStepProps {
  onComplete: () => void;
  onSkip: () => void;
  onAuthStateChange?: (busy: boolean) => void;
}

export const XboxAuthStep: React.FC<XboxAuthStepProps> = ({
  onComplete,
  onSkip,
  onAuthStateChange
}) => {
  const { t } = useTranslation();
  const [error, setError] = useState<FailureAttempt | null>(null);
  const [succeeded, setSucceeded] = useState<string | null>(null);

  const handleSuccess = () => {
    setSucceeded(identity);
  };

  const handleError = (message: string) => {
    setError(failedAttempt(message));
  };

  const {
    state,
    actions,
    startLogin,
    cancelLogin,
    authStatus,
    statusLoading,
    identity,
    refreshStatus
  } = useXboxMappingAuth({
    onSuccess: handleSuccess,
    onError: handleError
  });
  const statusRetry = useRetry(refreshStatus);

  const savedSignIn = authStatus?.canManage === true && authStatus.isAuthenticated;
  const succeededForCaller = succeeded === identity || savedSignIn;
  // The hook drops a failure that no longer holds, and the box goes in the same draw.
  const shownError = state.error === null ? null : error;
  // While the first read is out nothing is known yet, so nothing is said. A failure on the page that already gives the
  // reason says it alone.
  const reasonKey = statusLoading
    ? null
    : state.canAuthenticate === false
      ? accessReasonKey({ ...state, errorKey: shownError ? state.errorKey : undefined })
      : state.recovering
        ? 'errors.integration.recovery'
        : null;
  const reason = reasonKey && t(reasonKey);
  const blocked = state.canAuthenticate === false;
  useEffect(() => {
    setError(null);
  }, [identity]);

  useEffect(() => {
    if (savedSignIn) setError(null);
  }, [savedSignIn]);

  useEffect(() => {
    // Xbox has no code-paste step: once the device code is issued the server actively polls
    // Microsoft, so that wait counts as busy too, not just the initial request for the code.
    onAuthStateChange?.(state.loading || state.needsDeviceCode);
    return () => {
      onAuthStateChange?.(false);
    };
  }, [state.loading, state.needsDeviceCode, onAuthStateChange]);

  useEffect(() => {
    if (succeededForCaller) {
      const timer = setTimeout(() => {
        onComplete();
      }, 1500);
      return () => clearTimeout(timer);
    }
  }, [succeededForCaller, onComplete]);

  // The unmount cleanup below keeps its mount-time closure, so the pending flags are mirrored
  // into refs that every render refreshes. Depending on them directly instead would re-run the
  // cleanup on the true-to-false success transition and cancel a login that had just completed.
  const needsDeviceCodeRef = useRef(state.needsDeviceCode);
  const loadingRef = useRef(state.loading);
  const cancelLoginRef = useRef(cancelLogin);
  cancelLoginRef.current = cancelLogin;
  useEffect(() => {
    needsDeviceCodeRef.current = state.needsDeviceCode;
    loadingRef.current = state.loading;
  });

  useEffect(() => {
    // If the wizard closes or unmounts while the start-login request is in flight or a
    // device-code poll is still pending, tell the server to stop polling Microsoft instead of
    // leaving it running until the code expires. The request window counts because the server
    // has already asked Microsoft for a code by the time the response comes back.
    return () => {
      if (loadingRef.current || needsDeviceCodeRef.current) {
        void cancelLoginRef.current();
      }
    };
  }, []);

  const handleStartLogin = async () => {
    if (state.canAuthenticate === false) return;
    if (await startLogin()) setError(null);
  };

  const handleBackFromDeviceCode = () => {
    void cancelLogin();
    actions.resetAuthForm();
  };

  // State 3: Success
  if (succeededForCaller) {
    return (
      <div className="space-y-5">
        <StepHeader
          icon={<CheckCircle className="w-7 h-7 icon-success" />}
          iconBackground="bg-themed-success"
          title={t('initialization.xboxAuth.success')}
          description={t('initialization.xboxAuth.successSubtitle')}
        />
        <div className="flex justify-center">
          <LoadingSpinner inline size="md" className="text-themed-secondary" />
        </div>
      </div>
    );
  }

  // State 2: waiting for the user to approve the device code on Microsoft's site
  if (state.needsDeviceCode) {
    return (
      <div className="space-y-5">
        <StepHeader
          icon={<KeyRound className="w-7 h-7 icon-info" />}
          iconBackground="bg-themed-info"
          title={t('initialization.xboxAuth.deviceCodeTitle')}
          description={t('initialization.xboxAuth.deviceCodeSubtitle')}
        />

        {/* Device Code */}
        <div className="text-center">
          <label className="form-field-label">{t('initialization.xboxAuth.userCodeLabel')}</label>
          <div className="px-3 py-2.5 rounded-lg bg-themed-tertiary font-mono text-xl font-bold tracking-widest text-themed-primary select-all">
            {state.deviceUserCode}
          </div>
        </div>

        {/* Open Microsoft's verification page */}
        <a
          href={state.canAuthenticate === false ? undefined : state.deviceVerificationUri}
          aria-disabled={state.canAuthenticate === false}
          tabIndex={state.canAuthenticate === false ? -1 : undefined}
          onClick={(event) => {
            if (state.canAuthenticate === false) event.preventDefault();
          }}
          target="_blank"
          rel="noopener noreferrer"
          className="flex items-center justify-center gap-2 w-full px-4 py-2 bg-themed-tertiary hover:bg-themed-hover text-themed-primary border border-themed-secondary themed-button-radius font-medium smooth-transition"
        >
          <ExternalLink className="w-4 h-4" />
          {t('initialization.xboxAuth.openVerificationLink')}
        </a>

        {reason && (
          <SignInReason
            reason={reason}
            onRetry={state.canAuthenticate === false ? () => refreshStatus() : undefined}
          />
        )}

        {/* Waiting for approval */}
        <div className="flex items-center justify-center gap-2 text-themed-muted">
          <LoadingSpinner inline size="sm" />
          <span className="text-sm">{t('initialization.xboxAuth.waitingMessage')}</span>
        </div>

        {/* Back */}
        <Button variant="default" onClick={handleBackFromDeviceCode} fullWidth>
          {t('initialization.xboxAuth.back')}
        </Button>
      </div>
    );
  }

  // State 1: Initial
  return (
    <div className="space-y-5">
      <StepHeader
        icon={<XboxIcon size={28} className="icon-info" />}
        iconBackground="bg-themed-info"
        title={t('initialization.xboxAuth.title')}
        description={t('initialization.xboxAuth.subtitle')}
      />

      {/* Security Note */}
      <div className="p-3 rounded-lg bg-themed-tertiary">
        <div className="flex items-start gap-2">
          <Shield className="w-4 h-4 flex-shrink-0 mt-0.5 icon-success" />
          <p className="text-sm text-themed-secondary">
            {t('initialization.xboxAuth.securityNote')}
          </p>
        </div>
      </div>

      {/* Error Display */}
      {reason && (
        <SignInReason
          reason={reason}
          onRetry={state.canAuthenticate === false ? () => refreshStatus() : undefined}
        />
      )}
      {shownError && (
        <Alert
          color="error"
          key={shownError.attempt}
          action={
            // The box that gives the reason alone also carries its Retry. The server's refusal comes before the
            // status that turns signing in off, so its box keeps the button's room until then and does not grow.
            !reason &&
            (blocked || state.loginInUse) && (
              <Button
                variant="filled"
                color="secondary"
                size="sm"
                className={blocked ? 'pointer-target-44' : 'pointer-target-44 invisible'}
                loading={statusRetry.running}
                onClick={statusRetry.retry}
              >
                {t('common.retry')}
              </Button>
            )
          }
        >
          {shownError.text}
        </Alert>
      )}

      {/* Connect Button */}
      <Button
        variant="filled"
        color="primary"
        onClick={handleStartLogin}
        loading={state.loading}
        disabled={state.canAuthenticate === false}
        fullWidth
      >
        {t('initialization.xboxAuth.connectButton')}
      </Button>

      {/* Skip */}
      <div className="flex justify-center">
        <Button
          type="button"
          variant="transparent"
          size="sm"
          onClick={onSkip}
          disabled={state.loading}
          className="text-sm text-themed-muted hover:text-themed-secondary smooth-transition !whitespace-normal"
        >
          {t('initialization.xboxAuth.skipNote')}
        </Button>
      </div>
    </div>
  );
};
