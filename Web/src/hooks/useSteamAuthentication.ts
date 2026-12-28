// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useSteamLoginFlow } from './useSteamLoginFlow';
import { useAuth } from '@contexts/useAuth';
import { useSteamAuth } from '@contexts/useSteamAuth';

export type { SteamAuthActions, SteamLoginFlowState } from './steamAuthTypes';

interface SteamAuthOptions {
  autoStartPics?: boolean;
  onSuccess?: (message: string) => void;
  onError?: (message: string) => void;
}

export function useSteamAuthentication(options: SteamAuthOptions = {}) {
  const { autoStartPics = false, onSuccess, onError } = options;
  const { authenticationEnabled, authMode, accountId, sessionId } = useAuth();
  const { access, steamAuthMode, error, refreshSteamAuth, setSteamAuthMode, setUsername } =
    useSteamAuth();

  return useSteamLoginFlow({
    loginUrl: '/api/steam-auth/login',
    // The Steam card names the account that was signed in until the next status read lands.
    onSuccess: (message, username) => {
      setSteamAuthMode('authenticated');
      setUsername(username);
      onSuccess?.(message);
    },
    onError,
    integration: {
      identity: JSON.stringify([authenticationEnabled, authMode, accountId, sessionId]),
      access,
      isAuthenticated: steamAuthMode === 'authenticated',
      statusError: error,
      refresh: refreshSteamAuth
    },
    getExtraRequestBody: () => ({ autoStartPicsRebuild: autoStartPics })
  });
}
