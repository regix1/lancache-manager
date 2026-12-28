// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Text.Json.Serialization;

namespace LancacheManager.Core.Services;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SessionStartStep
{
    Preparing,
    DownloadingImage,
    StartingContainer
}

public sealed class SessionStart
{
    public required Guid UserId { get; init; }
    public SessionStartStep Step { get; set; } = SessionStartStep.Preparing;
}
