import { useCallback } from 'react';
import { usePersistentPrefillAuth } from './usePersistentPrefillAuth';
import type { CredentialChallenge } from './usePrefillSteamAuth';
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
  onSuccess?: () => void;
  onError?: (message: string) => void;
}

export function usePersistentEpicAuth(options: UsePersistentEpicAuthOptions = {}) {
  const { state: coreState, actions: coreActions } = usePersistentPrefillAuth({
    ...options,
    service: 'Epic'
  });

  const startLogin = useCallback(async (): Promise<CredentialChallenge | null> => {
    const requestedStart = getPersistentLoginStartRequest('Epic');
    // The last attempt's failure stays on screen until this start answers.
    coreActions.setAuthorizationCode('');
    resetPersistentLoginAttempt('Epic');
    if (requestedStart) {
      setPersistentLoginStartRequest('Epic', requestedStart);
    }
    return coreActions.start();
  }, [coreActions]);

  const handleAuthenticate = useCallback(async (): Promise<boolean> => {
    if (!coreState.needsAuthorizationCode) {
      await startLogin();
      return false;
    }

    const authorizationCode = coreState.authorizationCode.trim();
    if (!authorizationCode) {
      return false;
    }

    return coreActions.submit(authorizationCode);
  }, [coreActions, coreState.authorizationCode, coreState.needsAuthorizationCode, startLogin]);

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
    dismissModal: coreActions.dismissModal,
    resumeModal: coreActions.resumeModal
  };
}
