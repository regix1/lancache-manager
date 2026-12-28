// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import type { PrefillServiceConfig } from '@components/features/prefill/hooks/prefillServiceConfig';

export interface GuestPrefillConfig {
  enabledByDefault: boolean;
  durationHours: number;
  maxThreadCount: number | null;
}

export interface GuestPrefillConfigResponse {
  enabledByDefault: boolean;
  durationHours: number;
  maxThreadCount?: number | null;
}

export const toGuestPrefillConfig = (
  service: PrefillServiceConfig,
  response: GuestPrefillConfigResponse
): GuestPrefillConfig => ({
  enabledByDefault: response.enabledByDefault,
  durationHours: response.durationHours,
  maxThreadCount: service.supportsMaxThreads ? (response.maxThreadCount ?? null) : null
});
