// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useCallback, useEffect, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Rocket } from 'lucide-react';
import { NotificationsProvider } from '@contexts/notifications';
import { BulkRemovalProvider } from '@contexts/BulkRemovalContext';
import { CacheSizeProvider } from '@contexts/CacheSizeContext';
import { DashboardDataProvider } from '@contexts/DashboardDataContext';
import { TimeFilterProvider } from '@contexts/TimeFilterContext';
import { EventProvider } from '@contexts/EventContext';
import { CalendarSettingsProvider } from '@contexts/CalendarSettingsContext';
import { ClientGroupProvider } from '@contexts/ClientGroupContext';
import { ClientHostnameProvider } from '@contexts/ClientHostnameContext';
import { DownloadAssociationsProvider } from '@contexts/DownloadAssociationsContext';
import { RefreshRateProvider } from '@contexts/RefreshRateContext';
import { SignalRProvider } from '@contexts/SignalRContext';
import { ActivityProvider } from '@contexts/ActivityContext/ActivityProvider';
import { ConfigProvider } from '@contexts/ConfigContext';
import { SpeedProvider } from '@contexts/SpeedContext';
import { MockModeProvider } from '@contexts/MockModeContext';
import { useMockMode } from '@contexts/useMockMode';
import { GuestConfigProvider } from '@contexts/GuestConfigContext';
import { PicsProgressProvider } from '@contexts/PicsProgressContext';
import { SetupStatusProvider } from '@contexts/SetupStatusContext';
import { SteamAuthProvider } from '@contexts/SteamAuthContext';
import { PrefillProvider } from '@contexts/PrefillContext';
import { AuthProvider } from '@contexts/AuthContext';
import { useAuth } from '@contexts/useAuth';
import { useSetupStatus } from '@contexts/useSetupStatus';
import { UserPresenceProvider } from '@contexts/UserPresenceContext/UserPresenceProvider';
import { SteamWebApiStatusProvider } from '@contexts/SteamWebApiStatusContext';
import { TimezoneProvider } from '@contexts/TimezoneContext';
import { SessionPreferencesProvider } from '@contexts/SessionPreferencesContext';
import { DockerSocketProvider } from '@contexts/DockerSocketContext';
import { GameServiceProvider } from '@contexts/GameServiceContext';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import {
  failedResetIncludes,
  type DatabaseResetProgressEvent,
  type DatabaseResetTableId
} from '@contexts/SignalRContext/types';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import { MODAL_EXIT_MS, useExitPresence } from '@hooks/useExitPresence';
import { useHeldValue } from '@hooks/useHeldValue';
import ErrorBoundary from '@components/common/ErrorBoundary';
import LoadingSpinner from '@components/common/LoadingSpinner';
import StartupErrorCard from '@components/common/StartupErrorCard';
import { AccessSetup } from '@components/initialization/AccessSetup';
import { AdminAccountStep } from '@components/initialization/steps/AdminAccountStep';
import { DatabaseSetupStep } from '@components/initialization/steps/DatabaseSetupStep';
import { ExternalDatabaseSetupStep } from '@components/initialization/steps/ExternalDatabaseSetupStep';
import { SetupGate } from '@components/modals/SetupGate';
import { resolveInitialStep } from '@hooks/useInitializationFlow';
import { ImageCacheContext, ImageInvalidateContext } from '@components/common/ImageCacheContext';
import ApiService from '@services/api.service';
import type { DatabaseResetStatusResponse } from '@contexts/notifications/recoveryStatusResponses';
import { API_BASE } from '@utils/constants';

// Wrapper components that inject mockMode from context into providers that require it.
// These must live here (inside MockModeProvider) so the useMockMode hook is available.
const DashboardDataProviderWithMockMode: React.FC<{ children: React.ReactNode }> = ({
  children
}) => {
  const { mockMode } = useMockMode();
  return <DashboardDataProvider mockMode={mockMode}>{children}</DashboardDataProvider>;
};

const PicsProgressProviderWithMockMode: React.FC<{ children: React.ReactNode }> = ({
  children
}) => {
  const { mockMode } = useMockMode();
  return <PicsProgressProvider mockMode={mockMode}>{children}</PicsProgressProvider>;
};

const EventProviderWithMockMode: React.FC<{ children: React.ReactNode }> = ({ children }) => {
  const { mockMode } = useMockMode();
  return <EventProvider mockMode={mockMode}>{children}</EventProvider>;
};

/** The reset table whose rows the banners are; a failed reset of it reads them again. */
const SHOWN_TABLES: readonly DatabaseResetTableId[] = ['GameImages'];

// The image cache version spans the whole app: the Downloads page renders banners and the
// Management page's game detection bumps the version, and each used to own its own provider with a
// value the other could not compare against. One provider here means GameImagesUpdated is still
// handled while the Downloads tab is unmounted, and every banner reads the same number.
const ImageCacheProvider: React.FC<{ children: React.ReactNode }> = ({ children }) => {
  const { on, off, isConnected } = useSignalR();
  const { authMode, isLoading: authLoading } = useAuth();
  const accountHolder = !authLoading && authMode === 'authenticated';
  const [imageCacheVersion, setImageCacheVersion] = useState(0);
  /** Whether the reset running now has reported the artwork table cleared. */
  const gameImagesCleared = useRef(false);
  /** Operation id of the last terminal reset push, matched when reset-status answers later. */
  const endedResetIdRef = useRef<string | null>(null);
  const invalidateImageCache = useCallback(() => {
    setImageCacheVersion((prev) => prev + 1);
  }, []);

  // Seed from the backend generation so the version survives a page reload.
  useEffect(() => {
    ApiService.getImageCacheVersion()
      .then((v) => {
        if (v > 0) setImageCacheVersion(v);
      })
      .catch((err: unknown) => {
        console.error('Failed to read the image cache version, banner URLs stay unversioned:', err);
      });
  }, []);

  // A reset already running at page load sent its cleared report before this page listened, so
  // its end reads the banners again; one that cleared no artwork costs one needless read. Only an
  // account holder may ask, so the read waits until the sign-in check says this is one.
  useEffect(() => {
    if (!accountHolder) return;
    fetch(`${API_BASE}/database/reset-status`, ApiService.getFetchOptions({}))
      .then((response) => ApiService.handleResponse<DatabaseResetStatusResponse>(response))
      .then((status) => {
        if (!status.isProcessing) return;
        if (status.operationId != null && status.operationId === endedResetIdRef.current) {
          setImageCacheVersion((prev) => prev + 1);
        } else {
          gameImagesCleared.current = true;
        }
      })
      .catch((err: unknown) => {
        console.error('Failed to read the database reset status for the banners:', err);
      });
  }, [accountHolder]);

  useEffect(() => {
    const handleGameImagesUpdated = () => {
      setImageCacheVersion((prev) => prev + 1);
    };
    // A reset that clears the artwork table sends no GameImagesUpdated. Its cleared report comes
    // before the commit, so the banners are read again only at the reset's end; a failed reset
    // can still have committed its delete.
    const handleDatabaseResetProgress = (event: DatabaseResetProgressEvent) => {
      if (event.stageKey === 'signalr.dbReset.clearedTable') {
        if (event.context?.tableName === 'GameImages') gameImagesCleared.current = true;
        return;
      }
      if (event.status !== 'completed' && event.status !== 'failed' && event.status !== 'canceled')
        return;
      endedResetIdRef.current = event.operationId ?? null;
      const cleared = gameImagesCleared.current;
      gameImagesCleared.current = false;
      if ((event.status === 'completed' && cleared) || failedResetIncludes(event, SHOWN_TABLES)) {
        setImageCacheVersion((prev) => prev + 1);
      }
    };
    on('GameImagesUpdated', handleGameImagesUpdated);
    on('DatabaseResetProgress', handleDatabaseResetProgress);
    return () => {
      off('GameImagesUpdated', handleGameImagesUpdated);
      off('DatabaseResetProgress', handleDatabaseResetProgress);
    };
  }, [on, off]);

  // GameImagesUpdated events emitted while the connection was down are gone forever, so every
  // reconnect re-reads the backend generation and bumps past it to force a fresh /available fetch.
  const resyncImageCacheVersion = useCallback(() => {
    ApiService.getImageCacheVersion()
      .then((v) => {
        setImageCacheVersion((prev) => Math.max(prev, v));
      })
      .catch(() => {
        setImageCacheVersion((prev) => prev + 1);
      });
  }, []);
  useReconnectRefetch(isConnected, resyncImageCacheVersion);

  return (
    <ImageCacheContext.Provider value={imageCacheVersion}>
      <ImageInvalidateContext.Provider value={invalidateImageCache}>
        {children}
      </ImageInvalidateContext.Provider>
    </ImageCacheContext.Provider>
  );
};

const AppSetup: React.FC<{ children: React.ReactNode }> = ({ children }) => {
  const { t } = useTranslation();
  const { isLoading: checkingAuth, authenticationSetupRequired } = useAuth();
  const {
    setupStatus,
    isLoading: checkingSetup,
    isSetupStatusKnown,
    error: setupError,
    refreshSetupStatus
  } = useSetupStatus();
  // A refresh never raises the context's loading flag, so the card stays drawn while its Retry
  // runs; this flag is what shows that Retry as busy.
  const [retryingStatus, setRetryingStatus] = useState(false);

  const loading = checkingAuth || (checkingSetup && !isSetupStatusKnown);
  // No setup read has answered, so the access-setup screen or the wizard would open on a
  // placeholder. The reason and Retry show instead; a later failure after a good read keeps the
  // last known status.
  const statusFailed = !isSetupStatusKnown && setupError !== null;
  const gateOpen = !loading && !statusFailed && authenticationSetupRequired;
  // Which gate is up: the owner-recovery wizard on its entry step, or access setup. Held once the
  // setup is done, so the gate keeps drawing the same screen while it fades out over the app.
  const gateKind = useHeldValue(
    gateOpen
      ? setupStatus?.mainAdminRecoveryAvailable
        ? resolveInitialStep(setupStatus, true)
        : 'access'
      : null
  );
  const gatePresence = useExitPresence(gateOpen, MODAL_EXIT_MS);
  const gate =
    gatePresence.present &&
    gateKind !== null &&
    (gateKind === 'access' ? (
      <AccessSetup opened={gateOpen} />
    ) : (
      <SetupGate
        maxWidth="4xl"
        opened={gateOpen}
        icon={<Rocket className="w-5 h-5 text-primary" aria-hidden="true" />}
        title={t('initialization.modal.setupWizard')}
      >
        {gateKind === 'external-db-form' ? (
          <ExternalDatabaseSetupStep onSetupComplete={refreshSetupStatus} />
        ) : gateKind === 'database-setup' ? (
          <DatabaseSetupStep onSetupComplete={refreshSetupStatus} />
        ) : (
          <AdminAccountStep />
        )}
      </SetupGate>
    ));

  // The gate comes first in every draw, so it keeps its place and its fade when the screen under
  // it changes.
  if (loading) {
    return (
      <>
        {gate}
        <LoadingSpinner fullScreen message={t('app.loading.checkingSetup')} />
      </>
    );
  }

  if (statusFailed) {
    return (
      <>
        {gate}
        <StartupErrorCard
          title={t('initialization.errors.statusCheckFailed')}
          message={setupError}
          onRetry={() => {
            setRetryingStatus(true);
            void refreshSetupStatus().then(() => setRetryingStatus(false));
          }}
          retrying={retryingStatus}
        />
      </>
    );
  }

  // The setup API remains available while ordinary requests are blocked. Mounting their
  // consumers early caches failed checks, including Docker availability, beyond setup completion.
  if (gateOpen) {
    return <>{gate}</>;
  }

  return (
    <>
      {gate}
      {children}
    </>
  );
};

const AppProviders: React.FC<{ children: React.ReactNode }> = ({ children }) => {
  return (
    <ErrorBoundary>
      {/* System / mock layer */}
      <MockModeProvider>
        <GameServiceProvider>
          {/* Data / filter layer */}
          <TimeFilterProvider>
            {/* Real-time communication */}
            <SignalRProvider>
              {/* Activity/presence subscription mounts here, above ConfigProvider's blocking gate, so it
                  subscribes to ActivityUpdated before the hub's connect-time seed snapshot arrives. */}
              <ActivityProvider>
                {/* Config layer - blocks rendering until config loads */}
                <ConfigProvider>
                  {/* Auth layer */}
                  <AuthProvider>
                    <SetupStatusProvider>
                      <AppSetup>
                        {/* Presence heartbeat mounts here, above every route, so LastSeenAtUtc keeps
                        being refreshed no matter which page is open - not just the Users page. */}
                        <UserPresenceProvider>
                          <DockerSocketProvider>
                            {/* User preferences */}
                            <SessionPreferencesProvider>
                              <RefreshRateProvider>
                                <SpeedProvider>
                                  <TimezoneProvider>
                                    {/* Steam / setup status */}
                                    <SteamWebApiStatusProvider>
                                      <GuestConfigProvider>
                                        <SteamAuthProvider>
                                          <PrefillProvider>
                                            {/* Data providers */}
                                            <PicsProgressProviderWithMockMode>
                                              <NotificationsProvider>
                                                <BulkRemovalProvider>
                                                  <CacheSizeProvider>
                                                    <DashboardDataProviderWithMockMode>
                                                      {/* UI / calendar / event providers */}
                                                      <CalendarSettingsProvider>
                                                        <EventProviderWithMockMode>
                                                          <ClientGroupProvider>
                                                            <ClientHostnameProvider>
                                                              <DownloadAssociationsProvider>
                                                                <ImageCacheProvider>
                                                                  {children}
                                                                </ImageCacheProvider>
                                                              </DownloadAssociationsProvider>
                                                            </ClientHostnameProvider>
                                                          </ClientGroupProvider>
                                                        </EventProviderWithMockMode>
                                                      </CalendarSettingsProvider>
                                                    </DashboardDataProviderWithMockMode>
                                                  </CacheSizeProvider>
                                                </BulkRemovalProvider>
                                              </NotificationsProvider>
                                            </PicsProgressProviderWithMockMode>
                                          </PrefillProvider>
                                        </SteamAuthProvider>
                                      </GuestConfigProvider>
                                    </SteamWebApiStatusProvider>
                                  </TimezoneProvider>
                                </SpeedProvider>
                              </RefreshRateProvider>
                            </SessionPreferencesProvider>
                          </DockerSocketProvider>
                        </UserPresenceProvider>
                      </AppSetup>
                    </SetupStatusProvider>
                  </AuthProvider>
                </ConfigProvider>
              </ActivityProvider>
            </SignalRProvider>
          </TimeFilterProvider>
        </GameServiceProvider>
      </MockModeProvider>
    </ErrorBoundary>
  );
};

export default AppProviders;
