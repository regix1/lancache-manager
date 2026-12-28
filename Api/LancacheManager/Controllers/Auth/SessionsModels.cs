// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Controllers;

public class RefreshRateRequest
{
    public string? RefreshRate { get; set; }
}

public class ClientInfoRequest
{
    public string? Timezone { get; set; }
    public string? Language { get; set; }
    public string? ScreenResolution { get; set; }
}
