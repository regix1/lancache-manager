// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

export interface SteamLoginFlowState {
  attemptId?: string | null;
  canAuthenticate?: boolean;
  accessUnavailable?: boolean;
  ownershipReason?: string | null;
  recovering?: boolean;
  loading: boolean;
  needsTwoFactor: boolean;
  needsEmailCode: boolean;
  waitingForMobileConfirmation: boolean;
  useManualCode: boolean;
  username: string;
  password: string;
  twoFactorCode: string;
  emailCode: string;
  /** Epic OAuth: whether we're waiting for the user to provide an authorization code */
  needsAuthorizationCode: boolean;
  /** Epic OAuth: the URL the user must visit to authorize */
  authorizationUrl: string;
  /** Epic OAuth: the authorization code entered by the user */
  authorizationCode: string;
  /** Xbox device-code: whether we're waiting for the user to approve via the device flow */
  needsDeviceCode: boolean;
  /** Xbox device-code: the short user code to enter at the verification URL */
  deviceUserCode: string;
  /** Xbox device-code: the URL the user opens to enter the device user code */
  deviceVerificationUri: string;
  /** Why the last attempt failed, or `null` while nothing has failed. The auth modals draw it
   *  inside themselves: they cover the notification bar, so a failure that only lands there is
   *  invisible to the person looking at the login. */
  error: string | null;
  /** The i18n key `error` was translated from, when the sign-in's own hook names one. */
  errorKey?: string;
}

export interface SteamAuthActions {
  setUsername: (value: string) => void;
  setPassword: (value: string) => void;
  setTwoFactorCode: (value: string) => void;
  setEmailCode: (value: string) => void;
  setUseManualCode: (value: boolean) => void;
  setNeedsTwoFactor: (value: boolean) => void;
  setWaitingForMobileConfirmation: (value: boolean) => void;
  setAuthorizationCode: (value: string) => void;
  handleAuthenticate: () => Promise<boolean>;
  resetAuthForm: () => void;
  cancelPendingRequest: () => void;
  cancelLogin?: () => void;
  /** Opens the code box while Steam keeps waiting for the phone approval. Present only while a code can be taken. */
  switchToManualCode?: () => void;
}
