// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { getIntegrationReasonKey } from '../../../types';

/** The i18n key of why a sign-in is refused: the status could not be read, or the server's own reason. */
export function signInRefusalKey(
  accessUnavailable: boolean | undefined,
  ownershipReason: string | null | undefined
): string {
  return accessUnavailable
    ? 'errors.integration.statusUnavailable'
    : getIntegrationReasonKey(ownershipReason);
}

/**
 * The i18n key of why nobody can sign in here now, or null while someone can. It is null too when the
 * failure on screen already gives that reason, so it is said once.
 */
export function accessReasonKey({
  canAuthenticate,
  accessUnavailable,
  ownershipReason,
  errorKey
}: {
  canAuthenticate?: boolean;
  accessUnavailable?: boolean;
  ownershipReason?: string | null;
  errorKey?: string;
}): string | null {
  if (canAuthenticate !== false) return null;
  const key = signInRefusalKey(accessUnavailable, ownershipReason);
  return key === errorKey ? null : key;
}
