// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

export type AccountMode = 'password' | 'apiKeyPassword' | 'apiKeyOidc' | 'oidc' | 'unauthenticated';

export function requiresApiKey(mode: AccountMode): boolean {
  return mode === 'apiKeyPassword' || mode === 'apiKeyOidc';
}

export function usesOidc(mode: AccountMode): boolean {
  return mode === 'apiKeyOidc' || mode === 'oidc';
}
