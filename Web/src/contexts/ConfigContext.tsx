// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { noAutofill } from '@utils/autofill';
import React, { useState, useEffect, useCallback, useRef, type ReactNode } from 'react';
import { useTranslation } from 'react-i18next';
import { ConfigContext } from './ConfigContext.types';
import type { Config } from '../types';
import ApiService from '../services/api.service';
import LoadingSpinner from '../components/common/LoadingSpinner';
import DatabaseUpgradeCard from '@components/common/DatabaseUpgradeCard';
import StartupErrorCard from '@components/common/StartupErrorCard';
import { Button } from '@components/ui/Button';
import FormField from '@components/ui/FormField';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import { useTimeoutCallback } from '@hooks/useTimeoutCallback';
import { ApiError } from '../services/apiError';
import { API_BASE } from '../utils/constants';
import {
  getChangeErrorMessage,
  getErrorMessage,
  isAbortError,
  isErrorWithoutReason
} from '../utils/error';
import { failedAttempt, type FailureAttempt } from '../utils/failureAttempt';
import { setServerTimezone } from '../utils/timezone';

interface ConfigProviderProps {
  children: ReactNode;
}

interface ConfigLoadError {
  message: string;
  isTimeout: boolean;
}

type DatabaseUpgradeState = { status: 'running' } | { status: 'failed'; message: string };

interface CredentialsResponse {
  success: boolean;
  message: string;
}

interface PostgresPasswordRecoveryProps {
  onSaved: () => void;
}

// The server answers a stalled log mount after its own 10 s limit; waiting longer lets that answer through.
const CONFIG_TIMEOUT_MS = 15000;
const UPGRADE_POLL_MS = 3000;
const UPGRADE_UNANSWERED_LIMIT_MS = 120_000;
const DATABASE_UPGRADE_RUNNING_CODE = 'databaseUpgradeRunning';
const DATABASE_UPGRADE_FAILED_CODE = 'databaseUpgradeFailed';

// Mirrors the server-side rule in SetupController so the button stays disabled instead of
// spending a round trip on a password the endpoint will reject.
const MIN_PASSWORD_LENGTH = 12;

// A wrong embedded-PostgreSQL password looks like a dead API, so every failure offers the way back
// in except a timeout, where nothing points at the database and the screen already says to retry.
function shouldOfferPasswordRecovery(error: ConfigLoadError): boolean {
  return !error.isTimeout;
}

/**
 * The way back in when the app cannot load its own config: set the embedded PostgreSQL
 * password again from the only screen that still renders. The API key is the proof of
 * possession here because it is checked against a file, with no database access at all.
 * Collapsed by default and inert until a key is pasted, so it cannot be triggered by a
 * stray click on what is also the screen for an ordinary network blip.
 */
const PostgresPasswordRecovery: React.FC<PostgresPasswordRecoveryProps> = ({ onSaved }) => {
  const { t } = useTranslation();
  const [isOpen, setIsOpen] = useState(false);
  const [apiKey, setApiKey] = useState('');
  const [username, setUsername] = useState('');
  const [password, setPassword] = useState('');
  const [isSaving, setIsSaving] = useState(false);
  const [failureMessage, setFailureMessage] = useState<FailureAttempt | null>(null);
  const [savedMessage, setSavedMessage] = useState<string | null>(null);

  const canSubmit = apiKey.trim().length > 0 && password.length >= MIN_PASSWORD_LENGTH;

  const handleSubmit = useCallback(async (): Promise<void> => {
    if (!canSubmit || isSaving) {
      return;
    }

    setIsSaving(true);

    try {
      const response = await fetch(
        `${API_BASE}/setup/credentials`,
        ApiService.getJsonFetchOptions(
          { username: username.trim(), password },
          { method: 'POST', headers: { 'X-Api-Key': apiKey.trim() } }
        )
      );
      // A refusal throws here and carries its i18n key to getChangeErrorMessage below.
      await ApiService.handleResponse<CredentialsResponse>(response);

      // A key or password retyped while the request ran stays in its box.
      setApiKey((current) => (current === apiKey ? '' : current));
      setPassword((current) => (current === password ? '' : current));
      setFailureMessage(null);
      setSavedMessage(t('app.configError.recovery.saved'));
      onSaved();
    } catch (err: unknown) {
      setSavedMessage(null);
      setFailureMessage(failedAttempt(getChangeErrorMessage(err)));
    } finally {
      setIsSaving(false);
    }
  }, [apiKey, canSubmit, isSaving, onSaved, password, t, username]);

  if (!isOpen) {
    return (
      <div className="config-error-recovery">
        <Button
          type="button"
          variant="transparent"
          className="config-error-recovery-toggle"
          onClick={() => setIsOpen(true)}
        >
          {t('app.configError.recovery.toggle')}
        </Button>
      </div>
    );
  }

  return (
    <div className="config-error-recovery">
      <form
        className="config-error-recovery-form"
        onSubmit={(event) => {
          event.preventDefault();
          void handleSubmit();
        }}
      >
        <h3 className="config-error-recovery-heading">{t('app.configError.recovery.heading')}</h3>
        <p className="config-error-recovery-description">
          {t('app.configError.recovery.description')}
        </p>

        <div>
          <FormField label={t('modals.auth.labels.apiKey')}>
            {(field) => (
              <input
                {...noAutofill}
                {...field}
                type="password"
                className="themed-input config-error-recovery-input"
                value={apiKey}
                onChange={(event) => setApiKey(event.target.value)}
                placeholder={t('app.configError.recovery.apiKeyPlaceholder')}
              />
            )}
          </FormField>
        </div>

        <div>
          <FormField label={t('app.configError.recovery.usernameLabel')}>
            {(field) => (
              <input
                {...field}
                type="text"
                className="themed-input config-error-recovery-input"
                value={username}
                onChange={(event) => setUsername(event.target.value)}
                placeholder={t('app.configError.recovery.usernamePlaceholder')}
                autoComplete="username"
              />
            )}
          </FormField>
        </div>

        <div>
          <FormField label={t('app.configError.recovery.passwordLabel')}>
            {(field) => (
              <input
                {...field}
                type="password"
                className="themed-input config-error-recovery-input"
                value={password}
                onChange={(event) => setPassword(event.target.value)}
                placeholder={t('app.configError.recovery.passwordPlaceholder')}
                autoComplete="new-password"
              />
            )}
          </FormField>
        </div>

        {failureMessage && (
          <p key={failureMessage.attempt} className="config-error-recovery-note" role="alert">
            {failureMessage.text}
          </p>
        )}
        {savedMessage && (
          <p className="config-error-recovery-note config-error-recovery-note-ok" role="status">
            {savedMessage}
          </p>
        )}

        <Button
          type="submit"
          variant="filled"
          color="primary"
          disabled={!canSubmit}
          loading={isSaving}
          fullWidth
        >
          {t('app.configError.recovery.submit')}
        </Button>
      </form>
    </div>
  );
};

export const ConfigProvider: React.FC<ConfigProviderProps> = ({ children }) => {
  const { t } = useTranslation();
  const { isConnected, on, off } = useSignalR();
  const [config, setConfig] = useState<Config | null>(null);
  const [error, setError] = useState<ConfigLoadError | null>(null);
  const [upgradeState, setUpgradeState] = useState<DatabaseUpgradeState | null>(null);
  const [isLoading, setIsLoading] = useState(false);
  const configRef = useRef<Config | null>(null);
  const upgradeStateRef = useRef<DatabaseUpgradeState | null>(null);
  const upgradeDeadlineRef = useRef<number | null>(null);
  const configRequestRef = useRef(0);
  const initialLoadRef = useRef<Promise<void> | null>(null);
  const refreshInFlightRef = useRef(0);
  const scheduleUpgradePoll = useTimeoutCallback(UPGRADE_POLL_MS);
  configRef.current = config;

  const loadConfig = useCallback(
    async (options?: { isRefresh?: boolean }): Promise<void> => {
      const isRefresh = options?.isRefresh ?? false;
      const request = ++configRequestRef.current;
      // The failure card stays up while this read runs, with its Retry busy; the answer replaces
      // it. Swapping it for the spinner unmounted the recovery form and lost what was typed there.
      if (!isRefresh) {
        setIsLoading(true);
      }

      const controller = new AbortController();
      const timeoutId = window.setTimeout(() => {
        controller.abort();
      }, CONFIG_TIMEOUT_MS);

      try {
        const response = await fetch(
          `${API_BASE}/system/config`,
          ApiService.getFetchOptions({ signal: controller.signal })
        );
        const data = await ApiService.handleResponse<Config>(response);
        if (request !== configRequestRef.current) return;
        // Written before the children render, because this provider gates them and a consumer that
        // reads the server zone during its first render would otherwise seed itself from the
        // browser's zone and correct it a render later.
        setServerTimezone(data.timeZone);
        configRef.current = data;
        upgradeDeadlineRef.current = null;
        upgradeStateRef.current = null;
        setUpgradeState(null);
        setConfig(data);
        setError(null);
      } catch (err: unknown) {
        if (request !== configRequestRef.current) return;
        if (isRefresh && configRef.current) {
          // Background refresh - keep serving the last-good cached config. Deliberately silent;
          // not user-actionable and the app already has working config to render.
          console.warn('[ConfigProvider] Config refresh failed, keeping cached config:', err);
          return;
        }

        // Check the upgrade code before treating a body with no reason as a missing answer:
        // databaseUpgradeRunning carries a code with no stageKey, message, or error.
        const isUpgradeCode =
          err instanceof ApiError &&
          err.status === 503 &&
          (err.body?.code === DATABASE_UPGRADE_RUNNING_CODE ||
            err.body?.code === DATABASE_UPGRADE_FAILED_CODE);

        if (isUpgradeCode) {
          upgradeDeadlineRef.current = null;
          setError(null);
          const nextState: DatabaseUpgradeState =
            err.body?.code === DATABASE_UPGRADE_RUNNING_CODE
              ? { status: 'running' }
              : { status: 'failed', message: getErrorMessage(err) };
          const current = upgradeStateRef.current;
          if (!current || current.status !== 'running' || nextState.status !== 'running') {
            upgradeStateRef.current = nextState;
            setUpgradeState(nextState);
          }
          scheduleUpgradePoll(() => {
            if (configRef.current === null && upgradeStateRef.current !== null) {
              void loadConfig();
            }
          });
          return;
        }

        if (upgradeStateRef.current !== null && (isAbortError(err) || isErrorWithoutReason(err))) {
          const now = Date.now();
          if (upgradeDeadlineRef.current === null) {
            upgradeDeadlineRef.current = now + UPGRADE_UNANSWERED_LIMIT_MS;
          }
          if (now < upgradeDeadlineRef.current) {
            scheduleUpgradePoll(() => {
              if (configRef.current === null && upgradeStateRef.current !== null) {
                void loadConfig();
              }
            });
            return;
          }
        }

        upgradeDeadlineRef.current = null;
        upgradeStateRef.current = null;
        setUpgradeState(null);

        if (err instanceof DOMException && err.name === 'AbortError') {
          console.error('[ConfigProvider] Config request timed out after', CONFIG_TIMEOUT_MS, 'ms');
          setError({ message: t('errors.http.timeout'), isTimeout: true });
        } else {
          console.error('[ConfigProvider] Failed to load config:', err);
          // Never render the raw error message - extract via the shared helper so an ApiError's
          // parsed backend body wins over a generic Error/TypeError string.
          const message = getErrorMessage(err);
          setError({ message, isTimeout: false });
        }
      } finally {
        window.clearTimeout(timeoutId);
        if (request === configRequestRef.current) {
          setIsLoading(false);
        }
      }
    },
    [t, scheduleUpgradePoll]
  );

  const startLoad = useCallback(async (): Promise<void> => {
    const run = loadConfig();
    initialLoadRef.current = run;
    try {
      await run;
    } finally {
      if (initialLoadRef.current === run) {
        initialLoadRef.current = null;
      }
    }
  }, [loadConfig]);

  const refreshConfig = useCallback(async (): Promise<void> => {
    // Wait for an in-flight initial load before starting a background refresh so the refresh
    // cannot supersede the first good answer and surface a startup error if the refresh fails.
    if (configRef.current === null && initialLoadRef.current !== null) {
      await initialLoadRef.current;
      if (configRef.current === null) {
        return;
      }
    }
    refreshInFlightRef.current += 1;
    try {
      await loadConfig({ isRefresh: true });
    } finally {
      refreshInFlightRef.current -= 1;
    }
  }, [loadConfig]);

  const updateConfig = useCallback(
    (patch: Partial<Config> | ((current: Config) => Partial<Config> | null)) => {
      if (configRef.current === null) return;
      configRequestRef.current += 1;
      setConfig((prev) => {
        if (!prev) return prev;
        const resolved = typeof patch === 'function' ? patch(prev) : patch;
        return resolved === null ? prev : { ...prev, ...resolved };
      });
      // A broadcast or reconnect refresh retired above may carry server-side changes (permissions,
      // nginx reopen state) that this patch does not include; re-fetch post-save so they still land.
      if (refreshInFlightRef.current > 0) {
        void refreshConfig();
      }
    },
    [refreshConfig]
  );

  useEffect(() => {
    void startLoad();
  }, [startLoad]);

  useEffect(() => {
    const handleNginxReopenAvailabilityChanged = () => {
      void refreshConfig();
    };
    on('NginxReopenAvailabilityChanged', handleNginxReopenAvailabilityChanged);
    on('DirectoryPermissionsChanged', handleNginxReopenAvailabilityChanged);
    on('CacheDeleteModeChanged', handleNginxReopenAvailabilityChanged);
    on('DatasourceCacheSizeChanged', handleNginxReopenAvailabilityChanged);
    return () => {
      off('NginxReopenAvailabilityChanged', handleNginxReopenAvailabilityChanged);
      off('DirectoryPermissionsChanged', handleNginxReopenAvailabilityChanged);
      off('CacheDeleteModeChanged', handleNginxReopenAvailabilityChanged);
      off('DatasourceCacheSizeChanged', handleNginxReopenAvailabilityChanged);
    };
  }, [on, off, refreshConfig]);

  // Other config fields have no broadcast event, and an event sent while this tab was
  // disconnected is missed; asking again on reconnect keeps the cached config if the request fails.
  useReconnectRefetch(isConnected, () => {
    void refreshConfig();
  });

  if (upgradeState !== null && config === null) {
    return (
      <DatabaseUpgradeCard
        status={upgradeState.status}
        message={upgradeState.status === 'failed' ? upgradeState.message : undefined}
      />
    );
  }

  if (error !== null && config === null) {
    return (
      <StartupErrorCard
        title={t('app.configError.failedTitle')}
        message={error.message}
        onRetry={() => void startLoad()}
        retrying={isLoading}
      >
        {shouldOfferPasswordRecovery(error) && (
          <PostgresPasswordRecovery onSaved={() => void startLoad()} />
        )}
      </StartupErrorCard>
    );
  }

  if (!config) {
    return <LoadingSpinner fullScreen message={t('app.loading.configuration')} />;
  }

  return (
    <ConfigContext.Provider value={{ config, refreshConfig, updateConfig }}>
      {children}
    </ConfigContext.Provider>
  );
};
