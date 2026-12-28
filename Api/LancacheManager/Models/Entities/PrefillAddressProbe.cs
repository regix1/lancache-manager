// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Models;

/// <summary>
/// One row per tagged request a prefill daemon sent at run start. Written by the Rust log ingest,
/// read by <c>PrefillSessionService.ReadMeasuredAddressesAsync</c> and deleted by
/// <c>PrefillSessionService.CommitMeasuredAddressesAsync</c> after the marking.
/// <see cref="Token"/> is the run's <c>PrefillRuns.Id</c>.
/// </summary>
public class PrefillAddressProbe
{
    public Guid Token { get; set; }
    public required string ClientIp { get; set; }
    public required string Datasource { get; set; }
}
