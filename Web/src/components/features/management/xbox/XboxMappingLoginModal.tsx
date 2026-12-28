// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';
import { XboxAuthModal } from '@components/modals/auth/XboxAuthModal';
import type { XboxAuthState, XboxAuthActions } from '@hooks/useXboxMappingAuth';

interface XboxMappingLoginModalProps {
  opened: boolean;
  onClose: () => void;
  state: XboxAuthState;
  actions: XboxAuthActions;
  onCancelLogin?: () => void;
  loginDeadline?: number | null;
  onRetry?: () => void | Promise<unknown>;
}

// Thin adapter: gives XboxAuthModal the manager's own Xbox sign-in (useXboxMappingAuth), where a Prefill
// container's sign-in gives it the state of usePersistentXboxAuth.
// XboxAuthModal consumes only the device-code slice, which XboxAuthState/XboxAuthActions
// satisfy directly. Completion arrives via SignalR XboxMappingAuthStateChanged in the hook;
// onCancelLogin stops a pending poll server-side when the modal is closed.
const XboxMappingLoginModal: React.FC<XboxMappingLoginModalProps> = ({
  opened,
  onClose,
  state,
  actions,
  onCancelLogin,
  loginDeadline,
  onRetry
}) => (
  <XboxAuthModal
    opened={opened}
    onClose={onClose}
    state={state}
    actions={actions}
    onCancelLogin={onCancelLogin}
    loginDeadline={loginDeadline}
    onRetry={onRetry}
  />
);

export default XboxMappingLoginModal;
