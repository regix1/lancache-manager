// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Net;

namespace LancacheManager.Core.Services.StatusCheck;

internal sealed record DohResolutionResult(
    IReadOnlyList<IPAddress> Addresses,
    int TotalAddresses,
    bool TooManyAddresses,
    string? FailureReason);
