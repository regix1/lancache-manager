// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Models;

/// <summary>
/// Response for Steam authentication status
/// </summary>
public class SteamAuthStatusResponse
{
    public bool CanManage { get; set; }
    public bool CanSignIn { get; set; }
    public bool CanLogout { get; set; }
    public bool CanCancel { get; set; }
    public bool CanRecover { get; set; }
    public string? OwnershipReason { get; set; }
    public Guid? AttemptId { get; set; }
    public DateTime? LoginExpiresAtUtc { get; set; }

    /// <summary>
    /// The ending of the sign-in the caller asked about by its attempt id, once it ended. A browser that lost the
    /// sign-in's answer reads how its own sign-in ended here.
    /// </summary>
    public IntegrationLoginEnding? LoginEnding { get; set; }

    /// <summary>
    /// The code the caller's own running sign-in waits for ("twoFactor" or "email"), when its answer asked for one.
    /// </summary>
    public string? PendingPrompt { get; set; }
    public string Mode { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public bool IsAuthenticated { get; set; }
    public string AuthMode { get; set; } = string.Empty;
    public bool IsConnected { get; set; }
}

/// <summary>
/// Response for Steam login operations
/// </summary>
public class SteamLoginResponse
{
    public Guid? AttemptId { get; set; }
    public DateTime? ExpiresAtUtc { get; set; }
    public bool Success { get; set; }
    public string? Message { get; set; }

    /// <summary>
    /// The current Steam auth mode ("anonymous" | "authenticated"). Null when the response represents
    /// a two-factor, email-code, or session-expired challenge rather than a status report or a
    /// successful login.
    /// </summary>
    public string? AuthMode { get; set; }

    /// <summary>
    /// The authenticated Steam username. Null unless the response reports a successful login or an
    /// already-authenticated session.
    /// </summary>
    public string? Username { get; set; }

    /// <summary>
    /// Connection status ("connected"). Null except when reporting the current connection status
    /// without an active login attempt.
    /// </summary>
    public string? Status { get; set; }
    public bool RequiresTwoFactor { get; set; }
    public bool RequiresEmailCode { get; set; }
    public bool SessionExpired { get; set; }

    /// <summary>
    /// The tracked operation the sign-in attempt ran under. Null on the status-report responses,
    /// which never started one.
    /// </summary>
    public Guid? OperationId { get; set; }
}

/// <summary>
/// Response for Steam mode update
/// </summary>
public class SteamModeResponse
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public string Mode { get; set; } = string.Empty;
}

public sealed class SteamAuthChallengeResponse : ErrorResponse
{
    /// <summary>True when the code to enter again comes by email, false when it comes from the authenticator.</summary>
    public bool RequiresEmailCode { get; set; }
    public Guid? AttemptId { get; set; }
    public DateTime? ExpiresAtUtc { get; set; }
}

/// <summary>
/// Response for Steam API status
/// </summary>
public class SteamApiStatusResponse
{
    public bool CanManage { get; set; }
    public string? OwnershipReason { get; set; }
    public string Version { get; set; } = string.Empty;
    public bool IsV2Available { get; set; }
    public bool IsV1Available { get; set; }
    public bool HasApiKey { get; set; }
    public bool IsFullyOperational { get; set; }
    public string? Message { get; set; }
    public DateTime LastChecked { get; set; }
}

/// <summary>
/// Response for API key test. Verdict only: the browser writes the sentence, in the reader's
/// language, from this flag.
/// </summary>
public class ApiKeyTestResponse
{
    public bool Valid { get; set; }
}

/// <summary>
/// Response for API key save
/// </summary>
public class ApiKeySaveResponse
{
    public string Message { get; set; } = string.Empty;
    public bool Encrypted { get; set; }
}
