// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

// Main context provider
export { NotificationsProvider } from './NotificationsContext';

// Hook (re-exported for backward compatibility)
export { useNotifications } from './useNotifications';

// Types (only exporting what's used externally)
export type { UnifiedNotification } from './types';

// Constants (only exporting what's used externally)
export { NOTIFICATION_ANIMATION_DURATION_MS } from './constants';
