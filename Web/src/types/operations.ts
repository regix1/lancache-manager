// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

/**
 * Canonical operation lifecycle status used across SignalR progress events and
 * the notification system. Mirrors the backend `OperationStatus` enum.
 */
export type OperationStatus =
  | 'queued'
  | 'running'
  | 'canceling'
  | 'completed'
  | 'failed'
  | 'canceled'
  /** The run started, found nothing to do, and stopped. Terminal, but neither a success nor an error. */
  | 'skipped';

/** Terminal subset of `OperationStatus`, matching `OperationStatusExtensions.IsTerminal`. */
export type TerminalOperationStatus = Extract<
  OperationStatus,
  'completed' | 'failed' | 'canceled' | 'skipped'
>;

/**
 * Variant used by transient system toast/banner events (ShowToast).
 * Keep in sync with backend `NotificationVariant` / toast type literals.
 */
export type NotificationVariant = 'success' | 'error' | 'info' | 'warning';

/**
 * Lifecycle status for a persisted `PrefillSession`. Mirrors the backend
 * `PrefillSessionStatus` enum which is explicitly serialized as PascalCase
 * (see comment in `Api/LancacheManager/Models/Prefill/PrefillSessionStatus.cs`).
 */
export type PrefillSessionStatus = 'Active' | 'Orphaned' | 'Cleaned' | 'Canceled';

/**
 * In-flight status of the short-lived daemon container (not the persisted
 * PrefillSession). Mirrors backend `DaemonSessionStatus` enum.
 * (See `Api/LancacheManager/Core/Services/SteamPrefill/Models/DaemonSessionTypes.cs`.)
 */
export type DaemonSessionStatus = 'Active' | 'Canceled' | 'Failed';

/**
 * Live health of an active daemon container, derived on the server. Mirrors backend
 * `DaemonSessionHealth` enum verbatim - PascalCase wire format via `JsonStringEnumConverter`.
 * (See `Api/LancacheManager/Core/Services/SteamPrefill/Models/DaemonSessionTypes.cs`.)
 */
export type DaemonSessionHealth = 'Running' | 'Stalled' | 'NeedsSignIn' | 'Failed';

/**
 * Auth state of the daemon's Steam connection. Mirrors backend `DaemonAuthState` enum
 * verbatim - PascalCase wire format via the default `JsonStringEnumConverter`.
 * (See `Api/LancacheManager/Core/Services/SteamPrefill/Models/DaemonSessionTypes.cs`.)
 */
export type DaemonAuthState =
  | 'NotAuthenticated'
  | 'LoggingIn'
  | 'UsernameRequired'
  | 'PasswordRequired'
  | 'TwoFactorRequired'
  | 'SteamGuardRequired'
  | 'DeviceConfirmationRequired'
  | 'AuthorizationUrlRequired'
  | 'Authenticated';
