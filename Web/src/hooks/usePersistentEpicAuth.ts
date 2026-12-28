// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useCallback } from 'react';
import type { LoginKey } from '@components/features/prefill/persistentPrefillTypes';
import { usePersistentPrefillAuth } from './usePersistentPrefillAuth';
import type { CredentialChallenge } from '@/types';
import type { EpicAuthActions, EpicAuthState } from './useEpicMappingAuth';
import {
  getPersistentLoginStartRequest,
  resetPersistentLoginAttempt,
  setPersistentLoginStartRequest
} from '@components/features/management/schedules/scheduled-prefill/persistentLoginStore';

interface PersistentEpicAuthState extends EpicAuthState {
  error: string | null;
  authenticated: boolean;
  hasChallenge: boolean;
  dismissed: boolean;
}

interface UsePersistentEpicAuthOptions {
  loginKey?: LoginKey | null;
  onSuccess?: () => void;
  onError?: (message: string) => void;
}

export function usePersistentEpicAuth(options: UsePersistentEpicAuthOptions = {}) {
  const key: LoginKey | null = 'loginKey' in options ? (options.loginKey ?? null) : 'Epic';
  const { state: coreState, actions: coreActions } = usePersistentPrefillAuth({
    ...options,
    loginKey: key
  });

  const startLogin = useCallback(async (): Promise<CredentialChallenge | null> => {
    if (key === null) return null;
    const requestedStart = getPersistentLoginStartRequest(key);
    // The last attempt's failure stays on screen until this start answers.
    coreActions.setAuthorizationCode('');
    resetPersistentLoginAttempt(key);
    if (requestedStart) {
      setPersistentLoginStartRequest(key, requestedStart);
    }
    return coreActions.start();
  }, [coreActions, key]);

  const handleAuthenticate = useCallback(async (): Promise<boolean> => {
    if (!coreState.needsAuthorizationCode) {
      await startLogin();
      return false;
    }

    return coreActions.handleAuthenticate();
  }, [coreActions, coreState.needsAuthorizationCode, startLogin]);

  const state: PersistentEpicAuthState = {
    loading: coreState.loading,
    needsAuthorizationCode: coreState.needsAuthorizationCode,
    authorizationUrl: coreState.authorizationUrl,
    authorizationCode: coreState.authorizationCode,
    error: coreState.error,
    authenticated: coreState.authenticated,
    hasChallenge: coreState.hasChallenge,
    dismissed: coreState.dismissed
  };

  const actions: EpicAuthActions = {
    setAuthorizationCode: coreActions.setAuthorizationCode,
    handleAuthenticate,
    resetAuthForm: coreActions.resetAuthForm,
    cancelPendingRequest: coreActions.cancelPendingRequest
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
