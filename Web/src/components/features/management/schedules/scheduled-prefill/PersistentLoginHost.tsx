// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useEffect, useRef, useState } from 'react';
import { SteamPersistentLogin } from './login/SteamPersistentLogin';
import { EpicPersistentLogin } from './login/EpicPersistentLogin';
import { XboxPersistentLogin } from './login/XboxPersistentLogin';
import { SCHEDULED_PREFILL_TRANSIENT_STOP_GRACE_MS } from './constants';
import { getPersistentServiceId } from './scheduledPrefillPlatformUi';
import {
  hasUnconsumedLoginAttempt,
  usePersistentLoginRequestNonce,
  usePersistentLoginStoreState
} from './persistentLoginStore';
import type { ScheduledPrefillServiceKey } from './types';

interface PersistentLoginHostProps {
  serviceKey: ScheduledPrefillServiceKey;
  /** False while the parent is closing this host: the prompt plays its close before it unmounts. */
  open: boolean;
  isRunning: boolean;
  isAuthenticated: boolean;
  onAuthenticated: (sessionId: string | null) => void;
  onDismiss: () => void;
  onRetry: () => void;
}

/**
 * Hidden host that opens the persistent-container login modal when the parent
 * requests interactive login (after start or game selection). No visible button.
 */
export function PersistentLoginHost({
  serviceKey,
  open,
  isRunning,
  isAuthenticated,
  onAuthenticated,
  onDismiss,
  onRetry
}: PersistentLoginHostProps) {
  const serviceId = getPersistentServiceId(serviceKey);
  const loginState = usePersistentLoginStoreState(serviceId);
  // Subscribed for its re-render alone, not its value: hasUnconsumedLoginAttempt() below is a
  // plain Map peek, not itself reactive. Without this subscription, a "Log in" click that bumps
  // the nonce without changing persistentLoginTarget (the target was already this service - a
  // dismissed-but-pending challenge, or a retry after a wedge) would never make this component
  // re-render, so autoStart would stay on its stale value and the login component's own nonce
  // effect would see a stale `false` and silently skip beginLogin().
  const loginAttemptNonce = usePersistentLoginRequestNonce(serviceId);
  // Explicit-click-only gate for auto-firing the login: this host bridges the two legitimate
  // triggers into the login components' own autoStart effect - an explicit "Log in" click (bumps
  // the nonce these components consume exactly once - see
  // `requestPersistentLoginAttempt`/`consumeLoginAttemptNonce`) or a reconcile-confirmed cached
  // challenge already applied to the store (`pendingChallenge !== null` - see
  // `reconcilePersistentLoginFromServer`). `persistentLoginTarget` is in fact only ever set to this
  // service by those same two callers, so deriving it here (rather than hardcoding `true`) keeps a
  // hypothetical future caller that sets the target without either signal from silently auto-firing
  // a real daemon login - it would simply do nothing until a real trigger arrives.
  const autoStart =
    loginState.pendingChallenge !== null || hasUnconsumedLoginAttempt(serviceId, loginAttemptNonce);
  const dismissedRef = useRef(false);
  const [stableRunning, setStableRunning] = useState(isRunning);

  useEffect(() => {
    dismissedRef.current = false;
  }, [loginAttemptNonce, serviceKey]);

  // Grace period applies unconditionally on every reported stop, regardless of whether a login is
  // active (diagnostic §3 fix direction) - a single transient container-list refresh reporting
  // isRunning=false must never itself unmount the login children, since that remount is exactly
  // what re-triggers diagnostic §2's automatic login wedge. The grace timer alone decides whether
  // a stop is real; it is canceled below the moment isRunning flips back to true.
  useEffect(() => {
    if (isRunning) {
      setStableRunning(true);
      return;
    }

    const timer = setTimeout(
      () => setStableRunning(false),
      SCHEDULED_PREFILL_TRANSIENT_STOP_GRACE_MS
    );
    return () => clearTimeout(timer);
  }, [isRunning]);

  useEffect(() => {
    if (open && isAuthenticated && !dismissedRef.current) {
      dismissedRef.current = true;
      onDismiss();
    }
  }, [open, isAuthenticated, onDismiss]);

  const handleAuthenticated = () => {
    dismissedRef.current = true;
    onAuthenticated(loginState.sessionId);
    onDismiss();
  };

  const handleDismiss = () => {
    dismissedRef.current = true;
    onDismiss();
  };

  // A stopped container or a finished sign-in closes the prompt through `open`, so it fades out
  // instead of vanishing the moment the login component would unmount.
  const promptOpen = open && stableRunning && !isAuthenticated;

  if (serviceKey === 'steam') {
    return (
      <SteamPersistentLogin
        open={promptOpen}
        isRunning={stableRunning}
        isAuthenticated={isAuthenticated}
        onAuthenticated={handleAuthenticated}
        autoStart={autoStart}
        onDismiss={handleDismiss}
        onRetry={onRetry}
      />
    );
  }

  if (serviceKey === 'epic') {
    return (
      <EpicPersistentLogin
        open={promptOpen}
        isRunning={stableRunning}
        isAuthenticated={isAuthenticated}
        onAuthenticated={handleAuthenticated}
        autoStart={autoStart}
        onDismiss={handleDismiss}
        onRetry={onRetry}
      />
    );
  }

  if (serviceKey === 'xbox') {
    return (
      <XboxPersistentLogin
        open={promptOpen}
        isRunning={stableRunning}
        isAuthenticated={isAuthenticated}
        onAuthenticated={handleAuthenticated}
        autoStart={autoStart}
        onDismiss={handleDismiss}
        onRetry={onRetry}
      />
    );
  }

  return null;
}
