// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { createContextHook } from '../createContextHook';
import { UserPresenceContext } from './context';

/**
 * Read this tab's live presence (drives the current session's own status dot). Must be used within a
 * UserPresenceProvider. Consumers re-render when the tab flips between active and idle.
 */
export const useUserPresence = createContextHook(UserPresenceContext, 'useUserPresence');
