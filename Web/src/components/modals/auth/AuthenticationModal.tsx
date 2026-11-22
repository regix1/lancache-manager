import React, { useState, useEffect, useRef } from 'react';
import { Eye, Shield, Database, CheckCircle, AlertCircle, Info } from 'lucide-react';
import { Alert } from '@components/ui/Alert';
import { Button } from '@components/ui/Button';
import CredentialFields from '@components/ui/CredentialFields';
import type { CredentialField } from '@components/ui/CredentialFields.types';
import { LoginServiceButtons } from '@components/features/auth/LoginServiceButtons';
import { ProgressBar } from '@components/ui/ProgressBar';
import { SetupGate } from '@components/modals/SetupGate';
import authService from '@services/auth.service';
import { requiresApiKey, usesOidc } from '@utils/accountMode';
import { loginErrorKey, signInServices, type LoginService } from '@utils/loginService';
import { useAuth } from '@contexts/useAuth';
import { useGuestConfig } from '@contexts/useGuestConfig';
import { useSetupStatus } from '@contexts/useSetupStatus';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import type { DatabaseResetProgressEvent } from '@contexts/SignalRContext/types';
import {
  formatDatabaseResetCompleteMessage,
  formatDatabaseResetProgressMessage
} from '@contexts/notifications/detailMessageFormatters';
import { useTranslation } from 'react-i18next';
import { useTimeoutCallback } from '@hooks/useTimeoutCallback';
import { formatPercent } from '@utils/formatters';
import { getErrorMessage } from '@utils/error';
import { failedAttempt, type FailureAttempt } from '@utils/failureAttempt';

interface DatabaseResetStatus {
  isResetting: boolean;
  percentComplete: number;
  message: string;
  status: string;
}

interface AuthenticationModalProps {
  /** False fades the sign-in card out; the host keeps it drawn until the fade has run. */
  opened: boolean;
  onAuthComplete: () => void;
  title?: string;
  subtitle?: string;
  allowGuestMode?: boolean;
}

const AuthenticationModal: React.FC<AuthenticationModalProps> = ({
  opened,
  onAuthComplete,
  title,
  subtitle,
  allowGuestMode = true
}) => {
  const { t } = useTranslation();
  const {
    startGuestSession: authStartGuest,
    login: authLogin,
    authenticationEnabled,
    accountMode,
    oidcDisplayName,
    loginServices
  } = useAuth();
  const { guestDurationHours, guestModeLocked: contextGuestModeLocked } = useGuestConfig();
  const { setupStatus, isSetupStatusKnown } = useSetupStatus();
  const { on, off } = useSignalR();
  const [apiKey, setApiKey] = useState('');
  const [username, setUsername] = useState('');
  const [password, setPassword] = useState('');
  const [authenticating, setAuthenticating] = useState(false);
  const authenticateInProgressRef = useRef(false);
  // The service whose challenge is being fetched, so only its button shows the spinner.
  const [startingService, setStartingService] = useState<string | null>(null);
  // A failed external sign-in lands back here with a bounded category in the URL; the text the
  // identity service produced never reaches this screen.
  const [authError, setAuthError] = useState<FailureAttempt | null>(() => {
    const code = new URLSearchParams(window.location.search).get('oidcError');
    return code === null ? null : { text: t(loginErrorKey(code)), attempt: 0 };
  });
  useEffect(() => {
    const url = new URL(window.location.href);
    if (url.searchParams.has('oidcError')) {
      url.searchParams.delete('oidcError');
      window.history.replaceState(window.history.state, '', url);
    }
  }, []);
  // Set only when the server refuses the credentials, never when guest mode fails or the network
  // does, because it decides whether the rotation notice is shown.
  const [signInRefused, setSignInRefused] = useState(false);
  // Null until a status call actually answers. A failed or timed-out check used to store false,
  // which is the same value as "the server said there are no download rows", and that disabled
  // the guest button on an installation that had data. Same unread-vs-false split as
  // accountExists / installationUnclaimed below.
  const [dataAvailable, setDataAvailable] = useState<boolean | null>(null);
  const [checkingDataAvailability, setCheckingDataAvailability] = useState(false);

  // Local state for guest mode lock - synced via SignalR for fast updates
  const [localGuestModeLocked, setLocalGuestModeLocked] = useState(contextGuestModeLocked);

  // Use local state but sync with context
  const guestModeLocked = localGuestModeLocked;

  // The server refuses a guest session while authentication is on and no account exists yet, so the
  // button is never offered in that state. An unknown account flag is a different thing: it is a
  // setup status nobody has managed to read, which is what a failed or timed-out status call leaves
  // behind (SetupStatusContext.tsx, UNREAD_SETUP_STATUS). Counting that as unclaimed disabled this
  // button on an installation that has accounts, leaving a sign-in form and no other way forward
  // when the credentials were the thing in doubt. The server still turns a genuinely unclaimed
  // guest away by itself. With authentication off the installation is account-less on purpose, so
  // the flag says nothing there and the button stays as it was.
  const installationUnclaimed = authenticationEnabled && setupStatus?.accountExists === false;
  // isCompleted is false on the unread placeholder too, so only a status call that actually
  // answered can hide guest for an unfinished wizard. StartGuest refuses that state.
  const setupKnownIncomplete = isSetupStatusKnown && setupStatus?.isCompleted === false;
  const offerGuest = allowGuestMode && !installationUnclaimed && !setupKnownIncomplete;

  // Database reset status
  const [resetStatus, setResetStatus] = useState<DatabaseResetStatus>({
    isResetting: false,
    percentComplete: 0,
    message: '',
    status: ''
  });
  const [resetJustCompleted, setResetJustCompleted] = useState(false);
  const scheduleResetBannerHide = useTimeoutCallback(5000);
  // A reset that did not complete keeps the box up for the same 5 s but must not look like a success:
  // a failed one is red, a canceled one is gray like canceled runs elsewhere.
  const resetFailed = resetJustCompleted && resetStatus.status === 'failed';
  const resetCanceled = resetJustCompleted && resetStatus.status === 'canceled';
  const resetTextClass = resetFailed
    ? 'text-error-text'
    : resetCanceled
      ? 'text-themed-primary'
      : resetJustCompleted
        ? 'text-success-text'
        : 'text-warning-text';

  // Note: Auth state is managed by the session system
  // No need to manually clear auth on mount

  useEffect(() => {
    if (offerGuest) {
      void checkDataAvailability();
    }
  }, [offerGuest]);

  // Subscribe to SignalR database reset progress events (no polling - SignalR only)
  useEffect(() => {
    const handleDatabaseResetProgress = (event: DatabaseResetProgressEvent) => {
      const statusLower = (event.status || '').toLowerCase();
      const isComplete = statusLower === 'completed';
      const isError = statusLower === 'failed';

      if (isComplete) {
        setResetStatus({
          isResetting: false,
          percentComplete: 100,
          message: formatDatabaseResetCompleteMessage(event),
          status: 'completed'
        });
        setResetJustCompleted(true);
        scheduleResetBannerHide(() => setResetJustCompleted(false));
      } else if (isError || statusLower === 'canceled') {
        setResetStatus({
          isResetting: false,
          percentComplete: 0,
          message: formatDatabaseResetProgressMessage(event),
          status: statusLower
        });
        setResetJustCompleted(true);
        scheduleResetBannerHide(() => setResetJustCompleted(false));
      } else {
        // A waiting reset can start inside the last one's 5 s banner; that ending is not this run's.
        setResetJustCompleted(false);
        setResetStatus({
          isResetting: true,
          percentComplete: event.percentComplete || 0,
          message: formatDatabaseResetProgressMessage(event),
          status: event.status || 'running'
        });
      }
    };

    on('DatabaseResetProgress', handleDatabaseResetProgress);

    return () => {
      off('DatabaseResetProgress', handleDatabaseResetProgress);
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [on, off]);

  // Subscribe directly to GuestModeLockChanged for fast updates
  useEffect(() => {
    const handleGuestModeLockChanged = (event: { isLocked: boolean }) => {
      setLocalGuestModeLocked(event.isLocked);
    };

    on('GuestModeLockChanged', handleGuestModeLockChanged);

    return () => {
      off('GuestModeLockChanged', handleGuestModeLockChanged);
    };
  }, [on, off]);

  // Sync with context when it changes (initial load)
  useEffect(() => {
    setLocalGuestModeLocked(contextGuestModeLocked);
  }, [contextGuestModeLocked]);

  const checkDataAvailability = async (): Promise<boolean | null> => {
    setCheckingDataAvailability(true);
    try {
      // Use the public auth status endpoint for this check. /api/system/setup is anonymous too, but
      // it answers with setup progress rather than whether any download rows exist.
      const authCheck = await authService.checkAuth();
      if (authCheck.reachable === false) {
        return null;
      }
      const hasData = Boolean(authCheck.hasDataLoaded || authCheck.hasData);
      setDataAvailable(hasData);
      return hasData;
    } catch (error) {
      console.error('Failed to check data availability:', error);
      return null;
    } finally {
      setCheckingDataAvailability(false);
    }
  };

  const handleAuthenticate = async () => {
    if (resetStatus.isResetting || authenticateInProgressRef.current) {
      return;
    }
    if (requiresApiKey(accountMode) && !apiKey.trim()) {
      setAuthError(failedAttempt(t('modals.auth.errors.apiKeyRequired')));
      return;
    }
    authenticateInProgressRef.current = true;

    setAuthenticating(true);

    try {
      if (usesOidc(accountMode)) {
        const result = await authService.startOidc(apiKey.trim());
        window.location.assign(result.url);
        return;
      }
      // Use AuthContext login which awaits fetchAuth() to fully settle state
      // before returning, ensuring all downstream contexts react properly
      const result = await authLogin(apiKey, username.trim(), password);
      if (result.success) {
        onAuthComplete();
      } else {
        setAuthError(failedAttempt(result.message));
        setSignInRefused(true);
      }
    } catch (error: unknown) {
      setAuthError(failedAttempt(getErrorMessage(error)));
      setSignInRefused(false);
    } finally {
      setAuthenticating(false);
      authenticateInProgressRef.current = false;
    }
  };

  const credentialsFilled =
    (!requiresApiKey(accountMode) || apiKey.trim() !== '') &&
    (usesOidc(accountMode) || (username.trim() !== '' && password !== ''));

  // One button per active connection. An installation still on the legacy single custom OpenID
  // Connect entry advertises no services and keeps the compatibility button below.
  const services = signInServices(loginServices, accountMode);
  const startService = async (service: LoginService) => {
    if (startingService !== null) return;
    if (requiresApiKey(accountMode) && !apiKey.trim()) {
      setAuthError(failedAttempt(t('modals.auth.errors.apiKeyRequired')));
      return;
    }
    setStartingService(service.id);
    try {
      const result = await authService.startLogin(service.id, apiKey.trim());
      window.location.assign(result.url);
    } catch (error: unknown) {
      setAuthError(failedAttempt(getErrorMessage(error)));
      setSignInRefused(false);
      setStartingService(null);
    }
  };

  const handleCredentialChange = (field: CredentialField, value: string) => {
    if (field === 'apiKey') {
      setApiKey(value);
    } else if (field === 'username') {
      setUsername(value);
    } else {
      setPassword(value);
    }
  };

  const handleStartGuestMode = async () => {
    if (guestModeLocked) {
      setAuthError(failedAttempt(t('modals.auth.errors.guestModeDisabled')));
      return;
    }

    const hasData = await checkDataAvailability();
    if (hasData === false) {
      setAuthError(failedAttempt(t('modals.auth.errors.guestModeNoData')));
      return;
    }

    try {
      // Use AuthContext startGuestSession which awaits fetchAuth() to fully
      // settle state before returning, ensuring all downstream contexts
      // (DashboardDataContext, RefreshRateContext, etc.) react properly
      const result = await authStartGuest();
      if (result.success) {
        onAuthComplete();
      } else {
        setAuthError(failedAttempt(result.message));
      }
    } catch {
      setAuthError(failedAttempt(t('modals.auth.errors.guestModeUnavailable')));
    }
  };

  return (
    <SetupGate
      maxWidth="xl"
      opened={opened}
      icon={<Shield className="w-5 h-5 text-primary" aria-hidden="true" />}
      title={title ?? t('modals.auth.defaultTitle')}
    >
      {/* Database Reset Status Banner */}
      {(resetStatus.isResetting || resetJustCompleted) && (
        <div
          className={`mb-6 p-4 rounded-lg border ${
            resetFailed
              ? 'bg-error border-error'
              : resetCanceled
                ? 'bg-themed-tertiary border-themed-secondary'
                : resetJustCompleted
                  ? 'bg-success border-success'
                  : 'bg-warning border-warning'
          }`}
        >
          <div className="flex items-center gap-3">
            {resetFailed ? (
              <AlertCircle className="w-5 h-5 flex-shrink-0 text-error" />
            ) : resetCanceled ? (
              <Info className="w-5 h-5 flex-shrink-0 text-themed-secondary" />
            ) : resetJustCompleted ? (
              <CheckCircle className="w-5 h-5 flex-shrink-0 text-success" />
            ) : (
              <Database className="w-5 h-5 flex-shrink-0 animate-pulse text-warning" />
            )}
            <div className="flex-1 min-w-0">
              <p className={`font-medium text-sm ${resetTextClass}`}>
                {resetFailed
                  ? t('modals.auth.databaseReset.notFinished')
                  : resetCanceled
                    ? t('modals.auth.databaseReset.canceled')
                    : resetJustCompleted
                      ? t('modals.auth.databaseReset.complete')
                      : t('modals.auth.databaseReset.inProgress')}
              </p>
              <p className={`text-xs mt-1 opacity-90 ${resetTextClass}`}>{resetStatus.message}</p>
              {resetStatus.isResetting && resetStatus.percentComplete > 0 && (
                <div className="mt-2">
                  <ProgressBar
                    value={resetStatus.percentComplete}
                    height="md"
                    color="warning"
                    label={t('aria.progressLabel')}
                    caption={
                      <p className="text-xs mt-1 text-right text-warning-text opacity-80">
                        {formatPercent(resetStatus.percentComplete, 1)}
                      </p>
                    }
                  />
                </div>
              )}
            </div>
          </div>
        </div>
      )}

      <p className="text-themed-secondary text-center mb-6">
        {subtitle ?? t(`accessSetup.login.${accountMode}`)}
        {offerGuest && (
          <>
            <br />
            <span className={`text-sm ${guestModeLocked ? 'text-error' : 'text-themed-muted'}`}>
              {guestModeLocked
                ? t('modals.auth.guestMode.disabled')
                : t('modals.auth.guestMode.available', { count: guestDurationHours })}
            </span>
          </>
        )}
      </p>

      <form
        className="space-y-4"
        method="post"
        onSubmit={(event) => {
          event.preventDefault();
          if (
            credentialsFilled &&
            !authenticating &&
            !resetStatus.isResetting &&
            services.length === 0
          ) {
            void handleAuthenticate();
          }
        }}
      >
        <CredentialFields
          accountMode={accountMode}
          apiKey={apiKey}
          username={username}
          password={password}
          onChange={handleCredentialChange}
          onSubmit={handleAuthenticate}
          apiKeyPlaceholder={
            resetStatus.isResetting
              ? t('modals.auth.placeholders.waitForReset')
              : t('modals.auth.placeholders.enterApiKey')
          }
          autoFocus={!resetStatus.isResetting}
        />

        <div className="flex flex-col gap-3">
          {services.length > 0 ? (
            <LoginServiceButtons
              services={services}
              starting={startingService}
              disabled={!credentialsFilled || resetStatus.isResetting}
              onStart={(service) => void startService(service)}
            />
          ) : (
            <Button
              variant="filled"
              color="primary"
              loading={authenticating}
              type="submit"
              disabled={authenticating || !credentialsFilled || resetStatus.isResetting}
              fullWidth
            >
              {resetStatus.isResetting
                ? t('modals.auth.actions.pleaseWait')
                : authenticating
                  ? t('modals.auth.actions.authenticating')
                  : usesOidc(accountMode)
                    ? t('accessSetup.signInSso', { name: oidcDisplayName || t('accessSetup.sso') })
                    : t('modals.auth.actions.authenticate')}
            </Button>
          )}

          {/* Show guest mode divider and button if allowed (disabled when locked) */}
          {offerGuest && (
            <>
              <div className="flex items-center gap-4">
                <div className="flex-1 h-px bg-themed-border-secondary" />
                <span className="text-xs text-themed-muted">{t('modals.auth.labels.or')}</span>
                <div className="flex-1 h-px bg-themed-border-secondary" />
              </div>

              <Button
                variant="default"
                leftSection={<Eye className="w-4 h-4" />}
                onClick={handleStartGuestMode}
                disabled={
                  authenticating ||
                  checkingDataAvailability ||
                  dataAvailable === false ||
                  resetStatus.isResetting ||
                  guestModeLocked
                }
                fullWidth
                title={
                  guestModeLocked
                    ? t('modals.auth.guestMode.disabledTitle')
                    : dataAvailable === false
                      ? t('modals.auth.guestMode.noDataTitle')
                      : t('modals.auth.guestMode.viewDataTitle', { count: guestDurationHours })
                }
              >
                {guestModeLocked
                  ? t('modals.auth.guestMode.disabledButton')
                  : dataAvailable === false
                    ? t('modals.auth.guestMode.noDataButton')
                    : t('modals.auth.guestMode.continueButton', { count: guestDurationHours })}
              </Button>
            </>
          )}
        </div>
      </form>

      {/* API Key Help */}
      {requiresApiKey(accountMode) && (
        <Alert color="info" className="mt-6" title={t('modals.auth.help.title')}>
          {t('modals.auth.help.description')}
        </Alert>
      )}

      {authError && (
        <div className="mt-4" key={authError.attempt}>
          <Alert color="error">{authError.text}</Alert>
        </div>
      )}

      {/* Rotating the API key ends every session at once, so after a rotation everyone arrives
              here together and reads the refusal above as a wrong password. The server answers every
              sign-in failure identically on purpose, so the key cannot be named as the cause - it is
              named as the possibility, in copy of its own. */}
      {signInRefused && requiresApiKey(accountMode) && (
        <Alert color="warning" className="mt-4" title={t('modals.auth.keyRotated.title')}>
          {t('modals.auth.keyRotated.description')}
        </Alert>
      )}
    </SetupGate>
  );
};

export default AuthenticationModal;
