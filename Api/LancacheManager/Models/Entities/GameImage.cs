// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Models;

public class GameImage
{
    public long Id { get; set; }
    public string AppId { get; set; } = string.Empty;
    public string Service { get; set; } = string.Empty;
    public byte[] ImageData { get; set; } = Array.Empty<byte>();
    public string ContentType { get; set; } = "image/jpeg";
    public string? SourceUrl { get; set; }
    public DateTime FetchedAtUtc { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
}
