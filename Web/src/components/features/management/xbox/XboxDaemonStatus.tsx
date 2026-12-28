// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useState, useEffect, useRef } from 'react';
import { useTranslation } from 'react-i18next';
import { XboxIcon } from '@components/ui/XboxIcon';
import DaemonStatusCard from '../daemon-status/DaemonStatusCard';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import type {
  XboxMappingAuthStateChangedEvent,
  XboxMappingCompleteEvent
} from '@contexts/SignalRContext/types';
import ApiService from '@services/api.service';
import { type AuthMode } from '@services/auth.service';
import { getIntegrationReasonKey } from '../../../../types';
import XboxGameMappings from './XboxGameMappings';
import XboxMappingLoginModal from './XboxMappingLoginModal';
import { useXboxMappingAuth } from '@hooks/useXboxMappingAuth';
import { useActiveExpiry } from '@hooks/useActiveExpiry';
import { parseUtcDate } from '@utils/timezone';
import { isUnansweredError } from '@utils/error';

// Xbox mapping is login-required (Microsoft account device-code). An admin signs in HERE — on the
// mapping admin card — to discover their library and populate the shared mapping table WITHOUT
// starting a prefill, mirroring Epic's admin-page login (EpicDaemonStatus). Login is daemon-free:
// the manager hosts the MSA OAuth device-code flow directly, so Docker is NOT required to sign in.
// Status is refreshed live via mapping/auth completion and mapping-data update events.

interface XboxDaemonStatusProps {
  authMode: AuthMode;
  mockMode: boolean;
  onError?: (message: string, error?: unknown) => void;
  onSuccess?: (message: string) => void;
}

const TERMINAL_AUTH_STATUSES = new Set(['completed', 'failed', 'canceled']);

const XboxDaemonStatus: React.FC<XboxDaemonStatusProps> = ({ mockMode, onError, onSuccess }) => {
  const { t } = useTranslation();
  const { on, off, isConnected } = useSignalR();
  const [showAuthModal, setShowAuthModal] = useState(false);
  const [loggingOut, setLoggingOut] = useState(false);

  const {
    state: loginState,
    actions: loginActions,
    startLogin,
    cancelLogin,
    authStatus,
    refreshStatus: loadStatus,
    statusLoading: loading,
    statusError: loadError,
    loginDeadline,
    identity
  } = useXboxMappingAuth({
    onSuccess: () => {
      setShowAuthModal(false);
      loadStatus();
      onSuccess?.(t('management.sections.integrations.xboxDaemonStatus.loginSuccess'));
    }
    // No onError: a failed sign-in happens with the sign-in dialog open (closing it cancels the
    // attempt), and the dialog shows "Failed to sign in" with the reason.
  });

  const identityRef = useRef(identity);
  identityRef.current = identity;
  useEffect(() => {
    setShowAuthModal(false);
    setLoggingOut(false);
  }, [identity]);

  // Refresh on relevant events
  useEffect(() => {
    const handleMappingsUpdated = () => {
      loadStatus();
    };
    const handleMappingComplete = (_event: XboxMappingCompleteEvent) => {
      loadStatus();
    };
    const handleAuthStateChanged = (event: XboxMappingAuthStateChangedEvent) => {
      if (TERMINAL_AUTH_STATUSES.has(event.status)) loadStatus();
    };
    on('XboxGameMappingsUpdated', handleMappingsUpdated);
    on('XboxMappingComplete', handleMappingComplete);
    on('XboxMappingAuthStateChanged', handleAuthStateChanged);
    return () => {
      off('XboxGameMappingsUpdated', handleMappingsUpdated);
      off('XboxMappingComplete', handleMappingComplete);
      off('XboxMappingAuthStateChanged', handleAuthStateChanged);
    };
  }, [on, off, loadStatus]);

  // Refresh data when SignalR reconnects (catches events missed during disconnect)
  useReconnectRefetch(isConnected, loadStatus);

  const handleLoginClick = async () => {
    if (
      mockMode ||
      (authStatus?.canSignIn !== true && authStatus?.canRecover !== true && !loginState.attemptId)
    )
      return;
    // Guard against a double-click: a second login-start would mint a second operationId and its own
    // terminal notification, showing the card twice. The modal being open (or a start in flight) means
    // one attempt already owns the flow.
    if (showAuthModal || loginState.loading) return;
    setShowAuthModal(true);
    await startLogin();
  };

  const handleLogout = async () => {
    if (
      identityRef.current !== identity ||
      mockMode ||
      authStatus?.canLogout !== true ||
      loggingOut
    )
      return;
    const caller = identity;
    setLoggingOut(true);
    try {
      await ApiService.logoutXboxMapping();
      if (identityRef.current !== caller) return;
      await loadStatus();
      if (identityRef.current !== caller) return;
      onSuccess?.(t('management.sections.integrations.xboxDaemonStatus.logoutSuccess'));
    } catch (err) {
      if (identityRef.current !== caller) return;
      console.error('Logout failed:', err);
      if (isUnansweredError(err))
        onError?.(
          t('common.notifications.runNameWithTarget', {
            title: t('management.sections.integrations.xboxDaemonStatus.logout'),
            target: t('management.sections.integrations.xboxDaemonStatus.title')
          }),
          t('common.errors.changeNoAnswer')
        );
      else onError?.(t('management.sections.integrations.xboxDaemonStatus.logoutFailed'), err);
    } finally {
      if (identityRef.current === caller) setLoggingOut(false);
    }
  };

  const isAuthenticated = authStatus?.canManage === true && authStatus.isAuthenticated;
  const reason = authStatus?.ownershipReason
    ? t(getIntegrationReasonKey(authStatus.ownershipReason))
    : authStatus
      ? null
      : t('errors.integration.statusUnavailable');

  const normalizedExpiresAtUtc =
    authStatus?.expiresAtUtc != null ? parseUtcDate(authStatus.expiresAtUtc).toISOString() : null;
  useActiveExpiry(normalizedExpiresAtUtc, isAuthenticated);

  const remainingMs =
    normalizedExpiresAtUtc != null ? Date.parse(normalizedExpiresAtUtc) - Date.now() : null;
  const loginExpiresInDays =
    remainingMs !== null && remainingMs > 0 ? Math.ceil(remainingMs / 86_400_000) : null;

  return (
    <>
      <DaemonStatusCard
        accordionId="integrations-xbox"
        title={t('management.sections.integrations.xboxDaemonStatus.title')}
        description={t('management.sections.integrations.xboxDaemonStatus.summary')}
        icon={XboxIcon}
        iconColor="--theme-xbox"
        help={{
          title: t('management.sections.integrations.xboxDaemonStatus.help.authentication.title'),
          definitions: [
            {
              term: t(
                'management.sections.integrations.xboxDaemonStatus.help.authentication.loginRequired.term'
              ),
              description: t(
                'management.sections.integrations.xboxDaemonStatus.help.authentication.loginRequired.description'
              )
            },
            {
              term: t(
                'management.sections.integrations.xboxDaemonStatus.help.authentication.gameDiscovery.term'
              ),
              description: t(
                'management.sections.integrations.xboxDaemonStatus.help.authentication.gameDiscovery.description'
              )
            }
          ],
          note: t('management.sections.integrations.xboxDaemonStatus.help.note')
        }}
        loading={loading}
        loadingMessage={t('management.sections.integrations.xboxDaemonStatus.loadingStatus')}
        loadError={loadError}
        loadErrorTitle={t('management.sections.integrations.xboxDaemonStatus.loadError')}
        onRetry={() => loadStatus()}
        connected={isAuthenticated}
        connectedLabel={t('management.sections.integrations.xboxDaemonStatus.connected')}
        notConnectedLabel={t('management.sections.integrations.xboxDaemonStatus.notConnected')}
        headline={
          !isAuthenticated
            ? t('management.sections.integrations.xboxDaemonStatus.notConnected')
            : !mockMode && authStatus?.displayName
              ? t('management.sections.integrations.xboxDaemonStatus.connectedAs', {
                  name: authStatus.displayName
                })
              : t('management.sections.integrations.xboxDaemonStatus.connected')
        }
        detail={
          isAuthenticated
            ? t('management.sections.integrations.xboxDaemonStatus.connectedDesc')
            : authStatus?.canManage === true && authStatus.loginUnchecked
              ? t('management.sections.integrations.loginUnchecked')
              : t('management.sections.integrations.xboxDaemonStatus.notConnectedDesc')
        }
        extraDetail={
          isAuthenticated &&
          (loginExpiresInDays !== null ? (
            <p className="text-xs text-themed-muted mt-1">
              {t('management.sections.integrations.xboxDaemonStatus.loginExpiresInDays', {
                count: loginExpiresInDays
              })}
            </p>
          ) : (
            // The server's estimate has passed while it still counts the sign-in as valid, so the
            // card says it may no longer work rather than dropping the line.
            remainingMs !== null &&
            remainingMs <= 0 && (
              <p className="text-xs text-themed-warning mt-1">
                {t('management.sections.integrations.xboxDaemonStatus.loginEstimatePassed')}
              </p>
            )
          ))
        }
        connectedDetail={t('management.sections.integrations.xboxDaemonStatus.connectedDesc')}
        connectedExtraDetail={
          <div className="text-xs mt-1">
            {t('management.sections.integrations.xboxDaemonStatus.loginExpiresInDays', {
              count: 90
            })}
          </div>
        }
        auth={{
          enabled: !mockMode,
          reason,
          logoutDisabled: authStatus?.canLogout !== true,
          loginDisabled: loginState.canAuthenticate !== true,
          loginPending: loginState.loading,
          loginLabel: t('management.sections.integrations.xboxDaemonStatus.loginButton'),
          logoutLabel: t('management.sections.integrations.xboxDaemonStatus.logout'),
          onLogin: handleLoginClick,
          onLogout: handleLogout,
          loggingOut
        }}
      >
        <XboxGameMappings />
      </DaemonStatusCard>

      <XboxMappingLoginModal
        opened={showAuthModal}
        onClose={() => setShowAuthModal(false)}
        state={loginState}
        actions={loginActions}
        onCancelLogin={cancelLogin}
        loginDeadline={loginDeadline}
        onRetry={loginState.canAuthenticate === false ? () => loadStatus() : undefined}
      />
    </>
  );
};

export default XboxDaemonStatus;
