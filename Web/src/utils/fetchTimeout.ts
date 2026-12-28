// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { isTimeoutError } from './error';

/**
 * Makes `fetch` throw the reason of a time limit that ended it. Chrome before 124 ends every abort
 * as an `AbortError`, so a request that ran out of time would read as one the person canceled.
 * Every answer and every other error pass through as they are.
 */
export function throwTimeoutReason(): void {
  const send = globalThis.fetch;
  globalThis.fetch = async (input: RequestInfo | URL, init?: RequestInit): Promise<Response> => {
    try {
      return await send(input, init);
    } catch (error: unknown) {
      const signal = init?.signal ?? (input instanceof Request ? input.signal : null);
      throw isTimeoutError(signal?.reason) ? signal?.reason : error;
    }
  };
}
