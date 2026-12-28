// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useCallback, useState, useEffect, useRef } from 'react';
import { useTranslation } from 'react-i18next';
import { Key, Lock, Unlock, Eye } from 'lucide-react';
import authService, { isAccountHolder } from '@services/auth.service';
import { requiresApiKey, usesOidc } from '@utils/accountMode';
import {
  signInByEnter,
  signInMode,
  signInServices,
  signInTextKey,
  type LoginService
} from '@utils/loginService';
import ApiService from '@services/api.service';
import { Button } from '@components/ui/Button';
import { Alert } from '@components/ui/Alert';
import { Modal } from '@components/ui/Modal';
import CredentialFields from '@components/ui/CredentialFields';
import type { CredentialField } from '@components/ui/CredentialFields.types';
import { LoginServiceButtons } from '@components/features/auth/LoginServiceButtons';
import { ConfirmationModal } from '@components/common/ConfirmationModal';
import { ApiKeyRotatedModal } from '@components/modals/auth/ApiKeyRotatedModal';
import { HeldHeight } from '@components/ui/HeldHeight';
import { LoadingState } from '@components/ui/ManagerCard';
import { useGuestConfig } from '@contexts/useGuestConfig';
import { useAuth } from '@contexts/useAuth';
import { useMockMode } from '@contexts/useMockMode';
import { DisabledActionGate } from '@components/features/management/DisabledActionGate';
import { formatSessionTimeRemaining } from '@utils/timeFormatters';
import { getChangeErrorMessage, getErrorMessage } from '@utils/error';
import { LONG_CHANGE_TIMEOUT_MS } from '@utils/saveQueue';
import { failedAttempt, type FailureAttempt } from '@utils/failureAttempt';
import { useHeldValue } from '@hooks/useHeldValue';
import { useKeptPageShown } from '@hooks/useKeptPageShown';

interface AuthenticationManagerProps {
  onError?: (message: string, error?: unknown) => void;
  onSuccess?: (message: string) => void;
}

const AuthenticationManager: React.FC<AuthenticationManagerProps> = ({ onError, onSuccess }) => {
  const { t } = useTranslation();
  const { mockMode } = useMockMode();
  const { guestDurationHours } = useGuestConfig();
  const {
    authMode,
    refreshAuth,
    holdAuth,
    logout,
    startGuestSession,
    sessionExpiresAt,
    authenticationEnabled,
    isMainAdmin,
    accountMode: savedMode,
    loginServices
  } = useAuth();
  const accountMode = signInMode(loginServices, savedMode);
  const [authChecking, setAuthChecking] = useState(true);
  const [showAuthModal, setShowAuthModal] = useState(false);
  const [startingService, setStartingService] = useState<string | null>(null);
  const [apiKey, setApiKey] = useState('');
  const [accountUsername, setAccountUsername] = useState('');
  const [password, setPassword] = useState('');
  const [authError, setAuthError] = useState<FailureAttempt | null>(null);
  const [authLoading, setAuthLoading] = useState(false);
  // Null until a status call answers. A failed checkAuth used to write false here, which is the
  // same value as "no download rows / setup unfinished", and that hid both guest buttons.
  const [hasData, setHasData] = useState<boolean | null>(null);
  const [hasBeenInitialized, setHasBeenInitialized] = useState<boolean | null>(null);
  const [timeRemaining, setTimeRemaining] = useState<string | null>(null);
  const [showRegenerateConfirm, setShowRegenerateConfirm] = useState(false);
  const [regenerating, setRegenerating] = useState(false);
  const [regenerateError, setRegenerateError] = useState<FailureAttempt | null>(null);
  // Held from the rotation's own answer. There is no second chance to read it: the request that
  // produced it ended this session, so everything after it is answered 401.
  const [rotatedKey, setRotatedKey] = useState<string | null>(null);
  const shownRotatedKey = useHeldValue(rotatedKey);
  // Set from the same answer when the other accounts could not be removed. Left in place when the
  // dialog closes so it keeps its text while it fades; the next rotation replaces it.
  const [rotatedStageKey, setRotatedStageKey] = useState<string | null>(null);

  useEffect(() => {
    if (authMode !== 'guest' || !sessionExpiresAt) {
      setTimeRemaining(null);
      return;
    }
    setTimeRemaining(formatSessionTimeRemaining(sessionExpiresAt));
    const interval = setInterval(() => {
      setTimeRemaining(formatSessionTimeRemaining(sessionExpiresAt));
    }, 30_000);
    return () => clearInterval(interval);
  }, [authMode, sessionExpiresAt]);

  // Track previous auth mode to detect unexpected logouts
  const prevAuthMode = useRef<typeof authMode>(authMode);
  // Track if we've already shown the revocation modal (to prevent repeated triggers)
  const hasShownRevocationModal = useRef(false);
  // Set while the rotated-key dialog's dismiss reads the status, so the detector below opens sign-in
  // only when that read says this window was signed out.
  const rotationDismissed = useRef(false);
  const releaseRotationHoldRef = useRef<(() => void) | null>(null);
  const refreshAuthRef = useRef(refreshAuth);
  refreshAuthRef.current = refreshAuth;

  const releaseRotationHold = useCallback(() => {
    const release = releaseRotationHoldRef.current;
    if (release === null) return;
    releaseRotationHoldRef.current = null;
    release();
  }, []);

  useEffect(() => {
    return () => {
      const release = releaseRotationHoldRef.current;
      if (release !== null) {
        releaseRotationHoldRef.current = null;
        release();
        void refreshAuthRef.current();
      }
    };
  }, []);

  useEffect(() => {
    checkAuth();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  // A refusal can be stored after the dialog was closed, so the next opening starts without it.
  const openAuthModal = useCallback(() => {
    setAuthError(null);
    setShowAuthModal(true);
  }, []);

  // Auto-show auth modal when unexpectedly logged out
  useEffect(() => {
    // Skip during initial auth check
    if (authChecking) {
      prevAuthMode.current = authMode;
      return;
    }

    // The rotation ended this session on purpose, and its answer carried the only copy of the new
    // key. Opening the sign-in modal over that display would take the copy with it, so the detector
    // stays quiet while the key is on screen and the dismiss handler lands on sign-in itself.
    if (rotatedKey !== null) {
      prevAuthMode.current = authMode;
      return;
    }

    if (rotationDismissed.current) {
      rotationDismissed.current = false;
      prevAuthMode.current = authMode;
      if (authMode === 'unauthenticated') openAuthModal();
      return;
    }

    // Don't show modal repeatedly - only once per logout
    if (hasShownRevocationModal.current && authMode === 'unauthenticated') {
      prevAuthMode.current = authMode;
      return;
    }

    // Reset flag when user becomes authenticated again
    if (authMode === 'authenticated' || authMode === 'guest') {
      hasShownRevocationModal.current = false;
      prevAuthMode.current = authMode;
      return;
    }

    // Detect transition from authenticated/guest to unauthenticated (logout/revocation)
    const wasLoggedOut =
      prevAuthMode.current === 'authenticated' || prevAuthMode.current === 'guest';

    if (wasLoggedOut) {
      openAuthModal();
      hasShownRevocationModal.current = true; // Mark as shown
      onError?.(t('management.auth.notifications.sessionRevoked'));
    }

    // Update ref for next check
    prevAuthMode.current = authMode;
  }, [authMode, authChecking, onError, openAuthModal, rotatedKey, t]);

  const checkAuth = async () => {
    setAuthChecking(true);
    try {
      const result = await authService.checkAuth();
      if (result.reachable !== false) {
        setHasData(result.hasData);
        setHasBeenInitialized(result.hasBeenInitialized);
      }

      // Refresh the global auth context
      await refreshAuth();
    } catch (error) {
      // Intentional silent probe: a failed auth check degrades gracefully to the
      // unauthenticated state (visible via the auth UI itself), not an error dialog.
      console.error('Auth check failed:', error);
      await refreshAuth();
    } finally {
      setAuthChecking(false);
    }
  };

  const clearCredentials = () => {
    setApiKey('');
    setAccountUsername('');
    setPassword('');
  };

  const authenticateInProgressRef = useRef(false);

  const handleAuthenticate = async () => {
    if (authenticateInProgressRef.current) {
      return;
    }
    if (requiresApiKey(accountMode) && !apiKey.trim()) {
      setAuthError(failedAttempt(t('auth.errors.missingKey')));
      return;
    }
    authenticateInProgressRef.current = true;

    setAuthLoading(true);

    try {
      const result = await authService.login(apiKey, accountUsername.trim(), password);

      if (!result.success) {
        // No answer: the server may have started the session anyway, so the status read decides.
        const status = result.refused ? null : await refreshAuth();
        if (!status || !isAccountHolder(status.sessionType)) {
          setAuthError(failedAttempt(result.message));
          return;
        }
      }

      // Refresh auth context
      if (result.success) await refreshAuth();

      // Close modal and clear
      setShowAuthModal(false);
      clearCredentials();
      setAuthError(null);
      onSuccess?.(t('management.auth.notifications.authenticated'));
    } catch (error: unknown) {
      console.error('Authentication error:', error);
      setAuthError(failedAttempt(getErrorMessage(error)));
    } finally {
      setAuthLoading(false);
      authenticateInProgressRef.current = false;
    }
  };

  const credentialsFilled =
    (!requiresApiKey(accountMode) || apiKey.trim() !== '') &&
    (usesOidc(accountMode) || (accountUsername.trim() !== '' && password !== ''));

  // One button per active connection.
  const services = signInServices(loginServices, accountMode);
  useKeptPageShown(() => setStartingService(null));
  const startService = async (service: LoginService) => {
    if (startingService !== null) return;
    if (requiresApiKey(accountMode) && !apiKey.trim()) {
      setAuthError(failedAttempt(t('auth.errors.missingKey')));
      return;
    }
    setStartingService(service.id);
    try {
      const result = await authService.startLogin(service.id, apiKey.trim());
      window.location.assign(result.url);
    } catch (error: unknown) {
      setAuthError(failedAttempt(getErrorMessage(error)));
      setStartingService(null);
    }
  };

  const handleCredentialChange = (field: CredentialField, value: string) => {
    if (field === 'apiKey') {
      setApiKey(value);
    } else if (field === 'username') {
      setAccountUsername(value);
    } else {
      setPassword(value);
    }
  };

  const handleStartGuestMode = async () => {
    const result = await startGuestSession();
    if (!result.success) {
      // The card's own button has no dialog to show this in; the notification below tells it.
      if (showAuthModal) setAuthError(failedAttempt(result.message));
      onError?.(t('management.auth.errors.startGuestFailed'), result.message);
      return;
    }

    setShowAuthModal(false);
    clearCredentials();
    setAuthError(null);
    onSuccess?.(t('management.auth.notifications.guestModeStarted', { count: guestDurationHours }));
  };

  const handleRegenerate = async () => {
    setRegenerating(true);
    // The rotation ends every session before answering with the only copy of the new key, so hold
    // the signed-in view from the click until failure, dialog close, or unmount.
    releaseRotationHoldRef.current ??= holdAuth();

    try {
      const response = await fetch(
        '/api/api-keys/regenerate',
        ApiService.getFetchOptions({
          method: 'POST',
          signal: AbortSignal.timeout(LONG_CHANGE_TIMEOUT_MS)
        })
      );
      const rotated = await ApiService.handleResponse<{ apiKey: string; stageKey?: string }>(
        response
      );

      setShowRegenerateConfirm(false);
      setRotatedStageKey(rotated.stageKey ?? null);
      setRotatedKey(rotated.apiKey);
    } catch (error: unknown) {
      // Shown in the confirmation rather than as a toast: the refusal is about the button that was
      // just pressed, and the dialog stays open to carry it.
      setRegenerateError(failedAttempt(getChangeErrorMessage(error)));
      // Release before re-reading status so a rotation that ended the session updates the window.
      releaseRotationHold();
      void refreshAuth();
    } finally {
      setRegenerating(false);
    }
  };

  const handleRotatedKeyDismissed = async () => {
    // The server usually ended this session when the key rotated, so no sign-out is sent for it. The
    // status read runs before the key is cleared, and the detector opens sign-in only when that read
    // says this window is signed out: a rotation that kept the sessions leaves this window signed in.
    rotationDismissed.current = true;
    releaseRotationHold();
    await refreshAuth();
    setRotatedKey(null);
  };

  const handleLogout = async () => {
    setAuthLoading(true);

    try {
      // A refused sign-out already raised its own notice, so it gets no success notice on top.
      const ended = await logout();
      await refreshAuth();
      if (ended) onSuccess?.(t('management.auth.notifications.loggedOut'));
    } catch (error: unknown) {
      console.error('Error logging out:', error);
      onError?.(t('management.auth.errors.logoutFailed'), error);
    } finally {
      setAuthLoading(false);
    }
  };

  // The check keeps the box of the state the page already knows, hidden, so nothing below moves.
  const whenChecked = (statusBox: React.ReactElement) =>
    authChecking ? (
      <HeldHeight loading={statusBox}>
        <LoadingState message={t('management.auth.checkingStatus')} shape="panel" />
      </HeldHeight>
    ) : (
      statusBox
    );

  // Open access permits management without establishing an account identity.
  if (!authenticationEnabled) {
    return whenChecked(
      <Alert color="info" icon={<Lock className="w-5 h-5" />}>
        <div className="flex-1 min-w-0">
          <div className="flex items-center gap-2">
            <span className="font-medium text-sm sm:text-base">
              {t('management.auth.status.disabled')}
            </span>
          </div>
          <p className="text-xs mt-1">{t('management.auth.description.disabled')}</p>
        </div>
      </Alert>
    );
  }

  const getAlertColor = () => {
    switch (authMode) {
      case 'authenticated':
        return 'success';
      case 'guest':
        return 'info';
      default:
        return 'warning';
    }
  };

  const getAlertIcon = () => {
    switch (authMode) {
      case 'authenticated':
        return <Unlock className="w-5 h-5" />;
      case 'guest':
        return <Eye className="w-5 h-5" />;
      default:
        return <Lock className="w-5 h-5" />;
    }
  };

  const getStatusText = () => {
    switch (authMode) {
      case 'authenticated':
        return t('management.auth.status.authenticated');
      case 'guest':
        return timeRemaining
          ? t('management.auth.status.guestMode', { time: timeRemaining })
          : t('management.auth.status.guestModeNoTime');
      default:
        return t('management.auth.status.notAuthenticated');
    }
  };

  const getDescriptionText = () => {
    switch (authMode) {
      case 'authenticated':
        return t('management.auth.description.authenticated');
      case 'guest':
        return t('management.auth.description.guest');
      default: {
        return t(signInTextKey(loginServices, savedMode));
      }
    }
  };

  // Check if guest mode should be available
  // Requires: 1) Database has data, 2) Setup has been completed (persistent initialization flag)
  const isGuestModeAvailable = hasData !== false && hasBeenInitialized !== false;

  return (
    <>
      {whenChecked(
        <Alert
          color={getAlertColor()}
          icon={getAlertIcon()}
          action={
            <>
              {authMode === 'authenticated' && (
                <>
                  {/* Rotating signs everyone out and hands the new key to whoever asked, so only the
                      account that owns the installation gets the control. The server refuses anyone
                      else as well - a hidden button is a courtesy, not a permission. */}
                  {isMainAdmin && (
                    <DisabledActionGate
                      disabled={mockMode}
                      reason={mockMode ? t('management.sections.settings.mockModeActive') : ''}
                      label={t('management.auth.regenerate')}
                    >
                      <Button
                        variant="filled"
                        color="destructive"
                        size="sm"
                        onClick={() => {
                          setRegenerateError(null);
                          setShowRegenerateConfirm(true);
                        }}
                        disabled={authLoading || mockMode}
                        className="pointer-target-44"
                      >
                        {t('management.auth.regenerate')}
                      </Button>
                    </DisabledActionGate>
                  )}
                  <Button
                    variant="filled"
                    color="secondary"
                    size="sm"
                    onClick={handleLogout}
                    loading={authLoading}
                    className="pointer-target-44"
                  >
                    <span className="hidden sm:inline">{t('management.auth.logout')}</span>
                    <span className="sm:hidden">{t('management.auth.logout')}</span>
                  </Button>
                </>
              )}

              {authMode === 'unauthenticated' && (
                <>
                  {isGuestModeAvailable && (
                    <Button
                      variant="filled"
                      color="secondary"
                      onClick={handleStartGuestMode}
                      disabled={authLoading}
                      size="sm"
                      className="pointer-target-44"
                    >
                      <span className="hidden sm:inline">{t('management.auth.guestMode')}</span>
                      <span className="sm:hidden">{t('management.auth.guest')}</span>
                    </Button>
                  )}
                  <Button
                    variant="filled"
                    color="primary"
                    onClick={openAuthModal}
                    size="sm"
                    className="pointer-target-44"
                  >
                    <span className="hidden sm:inline">{t('management.auth.authenticate')}</span>
                    <span className="sm:hidden">{t('management.auth.auth')}</span>
                  </Button>
                </>
              )}

              {authMode === 'guest' && (
                <Button
                  variant="filled"
                  color="primary"
                  size="sm"
                  onClick={openAuthModal}
                  className="pointer-target-44"
                >
                  <span className="hidden sm:inline">{t('management.auth.fullAccess')}</span>
                  <span className="sm:hidden">{t('management.auth.auth')}</span>
                </Button>
              )}
            </>
          }
        >
          <div className="flex items-center gap-2">
            <span className="font-medium text-sm sm:text-base">{getStatusText()}</span>
          </div>
          <p className="text-xs mt-1">{getDescriptionText()}</p>
        </Alert>
      )}

      <Modal
        opened={showAuthModal}
        onClose={() => {
          setShowAuthModal(false);
          clearCredentials();
          setAuthError(null);
        }}
        title={
          <div className="flex items-center space-x-3">
            <Key className="w-6 h-6 text-themed-warning" />
            <span>
              {authMode === 'guest'
                ? t('management.auth.modal.fullAccessRequired')
                : t('management.auth.modal.authenticationRequired')}
            </span>
          </div>
        }
      >
        <div className="space-y-4">
          <p className="text-themed-secondary">{t(signInTextKey(loginServices, savedMode))}</p>

          <CredentialFields
            accountMode={accountMode}
            apiKey={apiKey}
            username={accountUsername}
            password={password}
            onChange={handleCredentialChange}
            onSubmit={() => signInByEnter(services, startService, handleAuthenticate)}
            apiKeyPlaceholder={t('auth.form.placeholder')}
          />

          {/* The dialog title already carries the Key icon; one icon per item. */}
          {authError && (
            <Alert color="error" icon={null} key={authError.attempt}>
              {authError.text}
            </Alert>
          )}

          {requiresApiKey(accountMode) && (
            <Alert color="info" icon={null}>
              <div>
                <p className="font-medium mb-2">{t('management.auth.modal.findApiKey')}</p>
                <ol className="list-decimal list-inside text-sm space-y-1 ml-2">
                  <li>{t('management.auth.modal.step1')}</li>
                  <li>
                    {t('management.auth.modal.step2Before')}{' '}
                    <code className="bg-themed-tertiary px-1 rounded">
                      /data/security/api_key.txt
                    </code>
                  </li>
                  <li>{t('management.auth.modal.step3Before')}</li>
                </ol>
              </div>
            </Alert>
          )}

          <div className="flex flex-col sm:flex-row justify-between gap-3 pt-2">
            <div className="flex gap-3">
              <Button
                variant="default"
                onClick={() => {
                  setShowAuthModal(false);
                  clearCredentials();
                  setAuthError(null);
                }}
                disabled={authLoading}
              >
                {t('common.cancel')}
              </Button>
              {/* Show guest mode option only when not already in guest mode and guest mode is available */}
              {authMode === 'unauthenticated' && isGuestModeAvailable && (
                <Button
                  variant="filled"
                  color="secondary"
                  onClick={handleStartGuestMode}
                  disabled={authLoading}
                >
                  {t('management.auth.modal.continueAsGuest')}
                </Button>
              )}
            </div>

            {services.length > 0 ? (
              <LoginServiceButtons
                services={services}
                starting={startingService}
                disabled={!credentialsFilled}
                onStart={(service) => void startService(service)}
              />
            ) : (
              <Button
                variant="filled"
                color="primary"
                onClick={handleAuthenticate}
                loading={authLoading}
                disabled={!credentialsFilled}
              >
                {authMode === 'guest'
                  ? t('management.auth.modal.upgradeToFullAccess')
                  : t('management.auth.authenticate')}
              </Button>
            )}
          </div>
        </div>
      </Modal>

      <ConfirmationModal
        opened={showRegenerateConfirm}
        onClose={() => setShowRegenerateConfirm(false)}
        onConfirm={handleRegenerate}
        loading={regenerating}
        title={t('management.auth.regenerateModal.title')}
      >
        <p className="text-themed-secondary">
          <span className="font-medium text-themed-primary">
            {t('management.auth.regenerateModal.important')}
          </span>{' '}
          {t('management.auth.regenerateModal.message')}
        </p>

        {/* The dialog title already carries the warning icon; one icon per item. */}
        {regenerateError && (
          <Alert color="error" icon={null} key={regenerateError.attempt}>
            {regenerateError.text}
          </Alert>
        )}
      </ConfirmationModal>

      {/* Rendered before any key exists so it can fade out after one; it is never visible then. */}
      <ApiKeyRotatedModal
        opened={rotatedKey !== null}
        apiKey={shownRotatedKey ?? ''}
        stageKey={rotatedStageKey}
        onClose={handleRotatedKeyDismissed}
      />
    </>
  );
};

export default AuthenticationManager;
