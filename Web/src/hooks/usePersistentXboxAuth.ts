// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useCallback } from 'react';
import type { LoginKey } from '@components/features/prefill/persistentPrefillTypes';
import { usePersistentPrefillAuth } from './usePersistentPrefillAuth';
import {
  getPersistentLoginStartRequest,
  resetPersistentLoginAttempt,
  setPersistentLoginStartRequest
} from '@components/features/management/schedules/scheduled-prefill/persistentLoginStore';
import type { CredentialChallenge } from '@/types';
import type { XboxAuthActions, XboxAuthState } from './useXboxMappingAuth';

interface PersistentXboxAuthState extends XboxAuthState {
  error: string | null;
  authenticated: boolean;
  hasChallenge: boolean;
  dismissed: boolean;
  accountRefused: boolean;
}

interface UsePersistentXboxAuthOptions {
  loginKey?: LoginKey | null;
  onSuccess?: () => void;
  onError?: (message: string) => void;
}

export function usePersistentXboxAuth(options: UsePersistentXboxAuthOptions = {}) {
  const key: LoginKey | null = 'loginKey' in options ? (options.loginKey ?? null) : 'Xbox';
  const { state: coreState, actions: coreActions } = usePersistentPrefillAuth({
    ...options,
    loginKey: key
  });

  // The device-code approval arrives as AuthStateChanged and any other ending as DaemonSessionUpdated
  // (usePersistentLoginChallengeSignalR), so nothing here asks the server for the result.
  const startLogin = useCallback(async (): Promise<CredentialChallenge | null> => {
    if (key === null) return null;
    const requestedStart = getPersistentLoginStartRequest(key);
    // The last attempt's failure stays on screen until this start answers.
    resetPersistentLoginAttempt(key);
    if (requestedStart) {
      setPersistentLoginStartRequest(key, requestedStart);
    }

    return coreActions.start();
  }, [coreActions, key]);

  const handleAuthenticate = useCallback(async (): Promise<boolean> => {
    await startLogin();
    return false;
  }, [startLogin]);

  const cancelPendingRequest = useCallback(() => {
    void coreActions.cancel();
  }, [coreActions]);

  const state: PersistentXboxAuthState = {
    loading: coreState.loading,
    needsDeviceCode: coreState.needsDeviceCode,
    deviceUserCode: coreState.deviceUserCode,
    deviceVerificationUri: coreState.deviceVerificationUri,
    error: coreState.error,
    authenticated: coreState.authenticated,
    hasChallenge: coreState.hasChallenge,
    dismissed: coreState.dismissed,
    accountRefused: coreState.accountRefused
  };

  const actions: XboxAuthActions = {
    handleAuthenticate,
    resetAuthForm: coreActions.resetAuthForm,
    cancelPendingRequest
  };

  return {
    state,
    actions,
    startLogin,
    cancelLogin: coreActions.cancel,
    dismissModal: coreActions.dismissModal,
    resumeModal: coreActions.resumeModal
  };
}
