// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useEffect, useState } from 'react';

/**
 * Returns `expiresAt` while `active` is true and `expiresAt` is still in the future, then
 * triggers a re-render once `expiresAt` passes so callers drop expired text without polling.
 */
export function useActiveExpiry(
  expiresAt: string | null | undefined,
  active: boolean
): string | null {
  const expiresAtMs = active && expiresAt ? Date.parse(expiresAt) : Number.NaN;
  const [tick, setTick] = useState(0);
  const expired = expiresAtMs <= Date.now();

  useEffect(() => {
    if (!Number.isFinite(expiresAtMs)) return;
    const remainingMs = expiresAtMs - Date.now();
    if (remainingMs <= 0) {
      // The end passed after the draw, which still shows it as active, so draw once more.
      if (!expired) setTick((current) => current + 1);
      return;
    }
    // setTimeout clamps delays above the signed 32-bit integer limit to 1 ms, so cap each wait
    // and let the effect re-arm for the remainder if a far-future timestamp is ever passed.
    const timer = setTimeout(
      () => {
        setTick((current) => current + 1);
      },
      Math.min(remainingMs, 2_147_483_647)
    );
    return () => clearTimeout(timer);
  }, [expiresAtMs, expired, tick]);

  if (!expiresAt || !Number.isFinite(expiresAtMs) || expired) {
    return null;
  }
  return expiresAt;
}
