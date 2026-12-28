// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useState, useEffect, useRef } from 'react';
import { useTranslation } from 'react-i18next';
import { EpicIcon } from '@components/ui/EpicIcon';
import { EpicAuthModal } from '@components/modals/auth/EpicAuthModal';
import EpicGameMappings from './EpicGameMappings';
import DaemonStatusCard from '../daemon-status/DaemonStatusCard';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import { useEpicMappingAuth } from '@hooks/useEpicMappingAuth';
import ApiService from '@services/api.service';
import { type AuthMode } from '@services/auth.service';
import { isUnansweredError } from '@utils/error';
import { getIntegrationReasonKey } from '../../../../types';

interface EpicDaemonStatusProps {
  authMode: AuthMode;
  mockMode: boolean;
  onError?: (message: string, error?: unknown) => void;
  onSuccess?: (message: string) => void;
}

const EpicDaemonStatus: React.FC<EpicDaemonStatusProps> = ({ mockMode, onError, onSuccess }) => {
  const { t } = useTranslation();
  const { on, off } = useSignalR();
  const [showAuthModal, setShowAuthModal] = useState(false);
  const [loggingOut, setLoggingOut] = useState(false);

  const {
    state: loginState,
    actions: loginActions,
    startLogin,
    authStatus,
    refreshStatus: loadStatus,
    statusLoading: loading,
    statusError: loadError,
    loginDeadline,
    identity
  } = useEpicMappingAuth({
    onSuccess: () => {
      // The dialog stays open for the mapping's progress; the user closes it.
      loadStatus();
      onSuccess?.(t('management.sections.integrations.epicDaemonStatus.authSuccess'));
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
    const handleUpdate = () => {
      loadStatus();
    };
    on('EpicGameMappingsUpdated', handleUpdate);
    on('EpicMappingProgress', handleUpdate);
    on('EpicMappingComplete', handleUpdate);
    return () => {
      off('EpicGameMappingsUpdated', handleUpdate);
      off('EpicMappingProgress', handleUpdate);
      off('EpicMappingComplete', handleUpdate);
    };
  }, [on, off, loadStatus]);

  const handleLoginClick = async () => {
    if (
      mockMode ||
      (authStatus?.canSignIn !== true && authStatus?.canRecover !== true && !loginState.attemptId)
    )
      return;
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
      await ApiService.logoutEpicMapping();
      if (identityRef.current !== caller) return;
      await loadStatus();
      if (identityRef.current !== caller) return;
      onSuccess?.(t('management.sections.integrations.epicDaemonStatus.logoutSuccess'));
    } catch (err) {
      if (identityRef.current !== caller) return;
      console.error('Logout failed:', err);
      if (isUnansweredError(err))
        onError?.(
          t('common.notifications.runNameWithTarget', {
            title: t('management.sections.integrations.epicDaemonStatus.logout'),
            target: t('management.sections.integrations.epicDaemonStatus.title')
          }),
          t('common.errors.changeNoAnswer')
        );
      else onError?.(t('management.sections.integrations.epicDaemonStatus.logoutError'), err);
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

  return (
    <>
      <DaemonStatusCard
        accordionId="integrations-epic"
        title={t('management.sections.integrations.epicDaemonStatus.title')}
        description={t('management.sections.integrations.epicDaemonStatus.summary')}
        icon={EpicIcon}
        iconColor="--theme-epic"
        help={{
          title: t('management.sections.integrations.epicDaemonStatus.help.authentication.title'),
          definitions: [
            {
              term: t(
                'management.sections.integrations.epicDaemonStatus.help.authentication.loginRequired.term'
              ),
              description: t(
                'management.sections.integrations.epicDaemonStatus.help.authentication.loginRequired.description'
              )
            },
            {
              term: t(
                'management.sections.integrations.epicDaemonStatus.help.authentication.gameDiscovery.term'
              ),
              description: t(
                'management.sections.integrations.epicDaemonStatus.help.authentication.gameDiscovery.description'
              )
            }
          ],
          note: t('management.sections.integrations.epicDaemonStatus.help.note')
        }}
        loading={loading}
        loadingMessage={t('management.sections.integrations.epicDaemonStatus.loadingStatus')}
        loadError={loadError}
        loadErrorTitle={t('management.sections.integrations.epicDaemonStatus.loadError')}
        onRetry={() => loadStatus()}
        connected={isAuthenticated}
        connectedLabel={t('management.sections.integrations.epicDaemonStatus.connected')}
        notConnectedLabel={t('management.sections.integrations.epicDaemonStatus.notConnected')}
        headline={
          !isAuthenticated
            ? t('management.sections.integrations.epicDaemonStatus.notConnected')
            : !mockMode && authStatus?.displayName
              ? t('management.sections.integrations.epicDaemonStatus.connectedAs', {
                  name: authStatus.displayName
                })
              : t('management.sections.integrations.epicDaemonStatus.connected')
        }
        detail={
          isAuthenticated
            ? t('management.sections.integrations.epicDaemonStatus.connectedDesc')
            : authStatus?.canManage === true && authStatus.loginUnchecked
              ? t('management.sections.integrations.loginUnchecked')
              : t('management.sections.integrations.epicDaemonStatus.notConnectedDesc')
        }
        connectedDetail={t('management.sections.integrations.epicDaemonStatus.connectedDesc')}
        auth={{
          enabled: !mockMode,
          reason,
          logoutDisabled: authStatus?.canLogout !== true,
          loginDisabled: loginState.canAuthenticate !== true,
          loginPending: loginState.loading,
          loginLabel: t('management.sections.integrations.epicDaemonStatus.loginButton'),
          logoutLabel: t('management.sections.integrations.epicDaemonStatus.logout'),
          onLogin: handleLoginClick,
          onLogout: handleLogout,
          loggingOut
        }}
      >
        <EpicGameMappings />
      </DaemonStatusCard>

      <EpicAuthModal
        dismissBehavior="background"
        loginDeadline={loginState.codeAccepted ? null : loginDeadline}
        opened={showAuthModal}
        onClose={() => setShowAuthModal(false)}
        state={loginState}
        actions={loginActions}
        onRetry={loginState.canAuthenticate === false ? () => loadStatus() : undefined}
      />
    </>
  );
};

export default EpicDaemonStatus;
