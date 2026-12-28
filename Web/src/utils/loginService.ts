// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { usesOidc, type AccountMode } from './accountMode';
import type { EnvironmentField } from '@contexts/AuthContext.types';

/** Wire values of `loginServices[].kind`, `pendingLoginKind` and `login.kind` on /api/auth. */
export type LoginKind = 'google' | 'github' | 'microsoft' | 'apple' | 'customOidc';

/** One tested connection as the public status advertises it. Never carries a secret. */
export interface LoginService {
  id: string;
  kind: LoginKind;
  displayName: string;
  environmentFields: EnvironmentField[];
  /**
   * Sent only to the primary administrator, or to everybody while sign-in is off and no account
   * exists. Never sent when an environment variable sets the list.
   */
  allowedSubjects?: string[];
  /** True when a list is stored that this reader is not sent, so the screen never saves over it. */
  allowedSubjectsHidden?: boolean;
}

/** Order the setup screen offers the kinds in. Custom OpenID Connect stays last as "Other". */
export const LOGIN_KINDS: readonly LoginKind[] = [
  'google',
  'github',
  'microsoft',
  'apple',
  'customOidc'
];

/** Kinds whose registration console issues a client secret. Apple signs its own on the server. */
export function needsClientSecret(kind: LoginKind): boolean {
  return kind !== 'apple';
}

/**
 * The buttons an ordinary visitor sees. The status lists every tested connection, including ones
 * kept dormant while the mode is password or unauthenticated, and those must only ever be reached
 * through the owner reauthentication flow.
 */
export function signInServices(
  services: readonly LoginService[],
  mode: AccountMode
): LoginService[] {
  return usesOidc(mode) ? [...services] : [];
}

/**
 * The mode a sign-in form works in. With single sign-on and no service left, only the primary
 * administrator can sign in, with a password, so the form asks for one.
 */
export function signInMode(services: readonly LoginService[], mode: AccountMode): AccountMode {
  if (services.length > 0 || !usesOidc(mode)) return mode;
  return mode === 'apiKeyOidc' ? 'apiKeyPassword' : 'password';
}

/**
 * What Enter in a sign-in form's boxes does: the one service offered starts, as its button does, and
 * without a service the password signs in. With several services only the person can say which.
 */
export function signInByEnter(
  services: readonly LoginService[],
  startService: (service: LoginService) => Promise<void>,
  signInWithPassword: () => Promise<void>
): void {
  if (services.length === 0) void signInWithPassword();
  else if (services.length === 1) void startService(services[0]);
}

/** The translation key for the line above a sign-in form. */
export function signInTextKey(services: readonly LoginService[], mode: AccountMode): string {
  return services.length === 0 && usesOidc(mode)
    ? 'accessSetup.login.noService'
    : `accessSetup.login.${mode}`;
}

/** Both exact redirect paths the identity service has to allow for one kind. */
export function callbackPaths(kind: LoginKind): { callback: string; setupCallback: string } {
  const base = kind === 'customOidc' ? '/api/auth/oidc' : `/api/auth/login/${kind}`;
  return { callback: `${base}/callback`, setupCallback: `${base}/setup-callback` };
}

/**
 * The failure categories a sign-in callback can send back in `?oidcError=`. Anything else, and any
 * text the identity service produced, is never shown; it falls through to the general message.
 */
const LOGIN_ERROR_CODES: readonly string[] = [
  'connection',
  'authentication',
  'identity',
  'expired',
  'state',
  'unavailable'
];

/** The translation key for one bounded failure code, or the general failure message. */
export function loginErrorKey(code: string | null): string {
  return code !== null && LOGIN_ERROR_CODES.includes(code)
    ? `accessSetup.errors.${code}`
    : 'accessSetup.oidcFailed';
}
