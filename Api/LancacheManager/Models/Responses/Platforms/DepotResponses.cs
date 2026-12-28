// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Models;

/// <summary>
/// Response for depot status including JSON file and database info
/// </summary>
public class DepotFullStatusResponse
{
    public DepotJsonFileStatus JsonFile { get; set; } = new();
    public DepotDatabaseStatus Database { get; set; } = new();
    public DepotSteamKit2Status SteamKit2 { get; set; } = new();
}

public class DepotJsonFileStatus
{
    public bool Exists { get; set; }
    public string Path { get; set; } = string.Empty;

    /// <summary>
    /// When the PICS JSON file was last written. Null when <see cref="Exists"/> is false.
    /// </summary>
    public DateTime? LastUpdated { get; set; }
    public int TotalMappings { get; set; }

    /// <summary>
    /// Localization key when the PICS JSON file exists but could not be read.
    /// </summary>
    public string? StageKey { get; set; }
}

public class DepotDatabaseStatus
{
    public int TotalMappings { get; set; }
}

public class DepotSteamKit2Status
{
    public bool IsReady { get; set; }
    public bool IsRebuildRunning { get; set; }
    public int DepotCount { get; set; }
}

/// <summary>
/// Response for depot rebuild viability pre-flight check
/// </summary>
public class DepotRebuildViabilityResponse
{
    public bool Started { get; set; }
    public bool RequiresFullScan { get; set; }

    /// <summary>
    /// How many PICS changes behind the last checked baseline is. Null unless
    /// <see cref="RequiresFullScan"/> is true.
    /// </summary>
    public uint? ChangeGap { get; set; }

    /// <summary>
    /// Rough estimate of how many apps a full scan would need to process. Null unless
    /// <see cref="RequiresFullScan"/> is true.
    /// </summary>
    public int? EstimatedApps { get; set; }

    /// <summary>
    /// Human-readable explanation of why a full scan is required. Null unless
    /// <see cref="RequiresFullScan"/> is true.
    /// </summary>
    public string? Message { get; set; }
}

/// <summary>
/// Response for depot rebuild operation start
/// </summary>
public class DepotRebuildStartResponse
{
    public bool Started { get; set; }
    public bool RequiresFullScan { get; set; }
    public bool RebuildInProgress { get; set; }
    public bool Ready { get; set; }
    public int DepotCount { get; set; }
}

/// <summary>
/// Response for depot import operation
/// </summary>
public class DepotImportResponse
{
    public string Message { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public DateTime Timestamp { get; set; }
}

/// <summary>
/// Response for depot mapping application
/// </summary>
public class DepotMappingApplyResponse
{
    public string Message { get; set; } = string.Empty;
    public DateTime Timestamp { get; set; }
}

/// <summary>
/// Response for crawl mode update
/// </summary>
public class CrawlModeResponse
{
    public object? IncrementalMode { get; set; }
    public string Message { get; set; } = string.Empty;
}

/// <summary>
/// Response for crawl interval update
/// </summary>
public class CrawlIntervalResponse
{
    public string Message { get; set; } = string.Empty;
    public double IntervalHours { get; set; }
}

