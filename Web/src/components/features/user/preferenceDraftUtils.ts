// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

/**
 * Compares a drafted preference value against the last value stored on the server.
 * Arrays match when they contain the same elements regardless of order.
 */
export const sameStoredValue = (value: unknown, stored: unknown): boolean =>
  Array.isArray(value) && Array.isArray(stored)
    ? value.length === stored.length &&
      value.every((entry: unknown) => (stored as unknown[]).includes(entry))
    : value === stored;
