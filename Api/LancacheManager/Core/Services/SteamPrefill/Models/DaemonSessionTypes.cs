// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Text.Json.Serialization;

namespace LancacheManager.Core.Services.SteamPrefill;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DaemonSessionStatus
{
    Active,
    Canceled,
    Failed
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DaemonSessionHealth
{
    Running,
    Stalled,
    NeedsSignIn,
    Failed
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DaemonAuthState
{
    NotAuthenticated,
    LoggingIn,
    UsernameRequired,
    PasswordRequired,
    TwoFactorRequired,
    SteamGuardRequired,
    DeviceConfirmationRequired,
    AuthorizationUrlRequired,
    Authenticated
}
