// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Models;

/// <summary>
/// An event whose dates cover the download, in the shape a batch/list endpoint needs (no timing fields).
/// </summary>
public class DownloadEventTag
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public int ColorIndex { get; set; }
}

/// <summary>
/// An event whose dates cover the download, including when the event started and ended.
/// </summary>
public class DownloadEventAssociation
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public int ColorIndex { get; set; }
    public DateTime StartTimeUtc { get; set; }
    public DateTime EndTimeUtc { get; set; }
}

/// <summary>
/// Response for a single download looked up by ID, with the events whose dates cover it.
/// </summary>
public class DownloadWithEventsResponse
{
    public Download Download { get; set; } = null!;
    public List<DownloadEventAssociation> Events { get; set; } = new();
}

/// <summary>
/// The events covering one download, keyed by download ID in a batch lookup.
/// </summary>
public class DownloadEventBatchEntry
{
    public List<DownloadEventTag> Events { get; set; } = new();
}

/// <summary>
/// One download and the events covering it, as returned in a time-range listing.
/// </summary>
public class DownloadWithEventTags
{
    public Download Download { get; set; } = null!;
    public List<DownloadEventTag> Events { get; set; } = new();
}
