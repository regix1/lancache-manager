// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.ComponentModel.DataAnnotations;

namespace LancacheManager.Models;

#region Database Requests

public class ResetTablesRequest
{
    public List<string> Tables { get; set; } = new();
}

#endregion

#region Data Migration Requests

public class DataMigrationImportRequest
{
    public string ConnectionString { get; set; } = string.Empty;
    public int? BatchSize { get; set; } = 1000;
    public bool OverwriteExisting { get; set; } = false;
}

public class MigrationConnectionRequest
{
    public string ConnectionString { get; set; } = string.Empty;
}

#endregion

#region Download Requests

public class BatchDownloadEventsRequest
{
    public List<long> DownloadIds { get; set; } = new();
}

#endregion

#region Event Requests

public class CreateEventRequest
{
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long StartTime { get; set; }
    public long EndTime { get; set; }
    public int? ColorIndex { get; set; }
}

public class UpdateEventRequest
{
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long StartTime { get; set; }
    public long EndTime { get; set; }
    public int? ColorIndex { get; set; }

    /// <summary>
    /// The event's stamp as the caller last read it (its creation time if it has never been edited).
    /// The write is turned down when the event has moved on since. Null means the caller is not
    /// tracking the stamp and the write goes through unconditionally, which is how clients written
    /// before this existed keep working.
    /// </summary>
    public DateTime? ExpectedUpdatedAtUtc { get; set; }
}

#endregion

#region Logs Requests

public class UpdateLogPositionRequest
{
    public long? Position { get; set; }
    public bool? Reset { get; set; }
}

#endregion

#region Metrics Requests

public class SetIntervalRequest
{
    public int Interval { get; set; }
}

public class SetSecurityRequest
{
    public bool? Enabled { get; set; }
}

public class SetGameLimitRequest
{
    public int GameLimit { get; set; }
}

#endregion

#region Prefill Daemon Requests

public class SetSelectedAppsRequest
{
    public List<string>? AppIds { get; set; }
}

public class PrefillCacheStatusRequest
{
    public List<string>? AppIds { get; set; }
    public List<string>? OperatingSystems { get; set; }
}

public class StartPrefillRequest
{
    public List<string>? AppIds { get; set; }
    public bool All { get; set; }
    public bool Recent { get; set; }
    public bool RecentlyPurchased { get; set; }
    public int? Top { get; set; }
    public bool Force { get; set; }
    public List<string>? OperatingSystems { get; set; }
    public int? MaxConcurrency { get; set; }

    /// <summary>The Steam download mode, <c>full</c> or <c>incremental</c>; null runs in the stored mode.</summary>
    public string? Mode { get; set; }
}

#endregion

#region Steam API Key Requests

public class SaveApiKeyRequest
{
    public string ApiKey { get; set; } = string.Empty;
}

public class TestApiKeyRequest
{
    public string ApiKey { get; set; } = string.Empty;
}

#endregion

#region Steam Auth Requests

public class SetSteamModeRequest
{
    public SteamAuthMode? Mode { get; set; }
}

public class SteamLoginRequest
{
    public Guid? AttemptId { get; set; }
    public bool Recover { get; set; }
    [StringLength(64, ErrorMessage = "Username cannot exceed 64 characters")]
    public string? Username { get; set; }

    [StringLength(256, ErrorMessage = "Password cannot exceed 256 characters")]
    public string? Password { get; set; }

    [StringLength(10, ErrorMessage = "TwoFactorCode cannot exceed 10 characters")]
    [RegularExpression(@"^[A-Z0-9]*$", ErrorMessage = "TwoFactorCode contains invalid characters")]
    public string? TwoFactorCode { get; set; }

    [StringLength(10, ErrorMessage = "EmailCode cannot exceed 10 characters")]
    [RegularExpression(@"^[A-Z0-9]*$", ErrorMessage = "EmailCode contains invalid characters")]
    public string? EmailCode { get; set; }

    public bool AllowMobileConfirmation { get; set; } = true;
    public bool AutoStartPicsRebuild { get; set; } = false;
}

#endregion

#region Prefill Defaults Requests

public class SetPrefillDefaultsRequest
{
    public List<string>? OperatingSystems { get; set; }
    public string? MaxConcurrency { get; set; }

    /// <summary>The Steam download mode, <c>full</c> or <c>incremental</c>; null leaves it unchanged.</summary>
    public string? Mode { get; set; }

    /// <summary>The languages every Riot prefill downloads, values of <see cref="RiotLanguages.All"/>; null leaves them unchanged.</summary>
    public List<string>? Languages { get; set; }
}

/// <summary>The Steam download modes a prefill takes, checked where a request names one.</summary>
internal static class PrefillDownloadMode
{
    /// <summary>Refuses a mode other than <c>full</c> or <c>incremental</c>; null names no mode.</summary>
    internal static void RefuseUnknown(string? mode)
    {
        if (mode is not (null or "full" or "incremental"))
        {
            throw new LancacheManager.Middleware.ValidationException("The download mode must be Full or Incremental.")
            {
                StageKey = "errors.prefill.modeUnknown"
            };
        }
    }
}

/// <summary>The languages a Riot prefill takes, checked where a request names them and where the stored list is loaded.</summary>
internal static class RiotLanguages
{
    // RIOT_LANGUAGES in Web/src/components/features/prefill/types.ts holds the same values for the Prefill page.
    internal static readonly IReadOnlyList<string> All =
    [
        "en", "ar_AE", "cs_CZ", "de_DE", "el_GR", "es_AR", "es_ES", "es_MX", "fr_FR", "hu_HU", "id_ID", "it_IT", "ja_JP",
        "ko_KR", "pl_PL", "pt_BR", "ro_RO", "ru_RU", "th_TH", "tr_TR", "vi_VN", "zh_CN", "zh_MY", "zh_SG", "zh_TW", "all"
    ];

    /// <summary>Refuses an empty list and a value outside <see cref="All"/>; null names no languages.</summary>
    internal static void RefuseUnknown(List<string>? languages)
    {
        if (languages is not null && (languages.Count == 0 || languages.Any(language => !All.Contains(language))))
        {
            throw new LancacheManager.Middleware.ValidationException("Pick at least one known language, or all languages.")
            {
                StageKey = "errors.prefill.languagesUnknown"
            };
        }
    }

    /// <summary>
    /// The list as it is stored: each known value once, at its first place, <c>all</c> alone when it is among them, and
    /// English when no known value is left.
    /// </summary>
    internal static List<string> Normalize(List<string>? languages)
    {
        List<string> known = (languages ?? []).Where(language => All.Contains(language)).Distinct(StringComparer.Ordinal).ToList();
        if (known.Contains("all"))
            return ["all"];
        return known.Count == 0 ? ["en"] : known;
    }
}

#endregion

#region System Requests

public class SetDatasourceCacheSizeRequest
{
    /// <summary>
    /// Human-readable size or byte count. JSON strings and integer numbers are accepted;
    /// null or blank clears the override.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("size")]
    [System.Text.Json.Serialization.JsonConverter(typeof(FlexibleStringConverter))]
    public string? Size { get; set; }
}

public class SetAllowedTimeFormatsRequest
{
    public List<string> Formats { get; set; } = new();
}

public class SetBoolPreferenceRequest
{
    public bool Value { get; set; }
}

public class SetCacheDeleteModeRequest
{
    public CacheDeleteMode DeleteMode { get; set; } = CacheDeleteMode.Preserve;
}

public class CacheSliceSizeRequest
{
    /// <summary>
    /// Slice size in bytes; null selects Auto.
    /// </summary>
    public long? SliceSizeBytes { get; set; }
}

public class SetRefreshRateRequest
{
    public string RefreshRate { get; set; } = string.Empty;

    /// <summary>
    /// The saving window's id for this save, copied into the push the save sends so that window can tell
    /// its own announcement from another writer's.
    /// </summary>
    [StringLength(64, ErrorMessage = "SaveId cannot exceed 64 characters")]
    public string? SaveId { get; set; }
}

public class GuestRefreshRateLockRequest
{
    public bool Locked { get; set; }
}

#endregion

#region Prefill Admin Requests

public class TerminateSessionRequest
{
    public string? Reason { get; set; }
    public bool Force { get; set; }
}

public class BanRequest
{
    public string? Reason { get; set; }
}

public class BanByUsernameRequest
{
    public string Username { get; set; } = string.Empty;
    public string? Reason { get; set; }
    public Guid? SessionId { get; set; }
}

#endregion

#region Stats Requests

public class UpdateStatsExclusionsRequest
{
    /// <summary>
    /// Legacy ips-only payload. When <see cref="Rules"/> is provided it takes precedence.
    /// IPs sent here are treated as stats-only exclusions.
    /// </summary>
    public List<string> Ips { get; set; } = new();

    /// <summary>
    /// Mode-aware exclusion rules (hide or exclude). Preferred over <see cref="Ips"/>.
    /// </summary>
    public List<ClientExclusionRule>? Rules { get; set; }

    /// <summary>
    /// The version of the exclusions the sender last read, so a save over a newer change can be refused.
    /// </summary>
    public string? Version { get; set; }
}

public class UpdateEvictionSettingsRequest
{
    public string EvictedDataMode { get; set; } = string.Empty;
}

public class RemoveOrphanedDownloadsRequest
{
    public List<long> DownloadIds { get; set; } = new();
}

#endregion

#region Theme Requests

public class ThemePreferenceRequest
{
    public string ThemeId { get; set; } = string.Empty;
}

#endregion

#region Account Requests

/// <summary>
/// The username and password submitted when an account's password is set. Bound as the request body
/// so that AccountCredentialsRequestValidator runs against it: ValidationFilter resolves the
/// validator from the runtime type of the action argument (ValidationFilter.OnActionExecutionAsync), so an endpoint
/// that binds its own request type gets no password rules.
/// </summary>
public class AccountCredentialsRequest
{
    public string Username { get; set; } = string.Empty;

    public string Password { get; set; } = string.Empty;

    /// <summary>
    /// The installation's API key, read by the endpoints that run before any account exists and so
    /// cannot be reached with a session. It travels in the body rather than the X-Api-Key header
    /// because the header path has been narrowed to the two documentation routes and no longer
    /// authorizes anything else; a body field is the endpoint's own check and was unaffected by the
    /// narrowing. Endpoints reached with a session ignore it.
    /// </summary>
    public string ApiKey { get; set; } = string.Empty;
}

/// <summary>
/// The installation key submitted by the host recovery script before the browser is allowed to
/// offer main-administrator password recovery.
/// </summary>
public class RecoveryWindowRequest
{
    public string ApiKey { get; set; } = string.Empty;
    public string RecoveryToken { get; set; } = string.Empty;
}

#endregion
