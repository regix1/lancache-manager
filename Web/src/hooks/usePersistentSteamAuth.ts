// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import type { LoginKey } from '@components/features/prefill/persistentPrefillTypes';
import {
  usePersistentPrefillAuth,
  type PersistentPrefillAuthActions
} from './usePersistentPrefillAuth';
import type { SteamAuthActions, SteamLoginFlowState } from './useSteamAuthentication';

interface PersistentSteamAuthState extends SteamLoginFlowState {
  error: string | null;
  authenticated: boolean;
  hasChallenge: boolean;
  dismissed: boolean;
}

interface PersistentSteamAuthActions extends SteamAuthActions {
  start: PersistentPrefillAuthActions['start'];
  cancel: PersistentPrefillAuthActions['cancel'];
}

interface UsePersistentSteamAuthOptions {
  loginKey?: LoginKey | null;
  onSuccess?: () => void;
  onError?: (message: string) => void;
}

export function usePersistentSteamAuth(options: UsePersistentSteamAuthOptions = {}) {
  const key: LoginKey | null = 'loginKey' in options ? (options.loginKey ?? null) : 'Steam';
  const { state: coreState, actions: coreActions } = usePersistentPrefillAuth({
    ...options,
    loginKey: key
  });

  const state: PersistentSteamAuthState = {
    loading: coreState.loading,
    needsTwoFactor: coreState.needsTwoFactor,
    needsEmailCode: coreState.needsEmailCode,
    waitingForMobileConfirmation: coreState.waitingForMobileConfirmation,
    // The code box of a daemon sign-in takes only a code; an empty one starts no phone approval.
    useManualCode: coreState.useManualCode || coreState.needsTwoFactor,
    username: coreState.username,
    password: coreState.password,
    twoFactorCode: coreState.twoFactorCode,
    emailCode: coreState.emailCode,
    needsAuthorizationCode: false,
    authorizationUrl: '',
    authorizationCode: '',
    needsDeviceCode: false,
    deviceUserCode: '',
    deviceVerificationUri: '',
    error: coreState.error,
    authenticated: coreState.authenticated,
    hasChallenge: coreState.hasChallenge,
    dismissed: coreState.dismissed
  };

  const actions: PersistentSteamAuthActions = {
    setUsername: coreActions.setUsername,
    setPassword: coreActions.setPassword,
    setTwoFactorCode: coreActions.setTwoFactorCode,
    setEmailCode: coreActions.setEmailCode,
    setUseManualCode: coreActions.setUseManualCode,
    setNeedsTwoFactor: coreActions.setNeedsTwoFactor,
    setWaitingForMobileConfirmation: coreActions.setWaitingForMobileConfirmation,
    setAuthorizationCode: coreActions.setAuthorizationCode,
    handleAuthenticate: coreActions.handleAuthenticate,
    resetAuthForm: coreActions.resetAuthForm,
    cancelPendingRequest: coreActions.cancelPendingRequest,
    start: coreActions.start,
    cancel: coreActions.cancel,
    ...(coreActions.switchToManualCode
      ? { switchToManualCode: coreActions.switchToManualCode }
      : {})
  };

  return {
    state,
    actions,
    dismissModal: coreActions.dismissModal,
    resumeModal: coreActions.resumeModal
  };
}
