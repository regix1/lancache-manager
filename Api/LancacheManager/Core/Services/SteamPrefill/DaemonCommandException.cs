// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Middleware;

namespace LancacheManager.Core.Services.SteamPrefill;

public sealed class DaemonCommandException : ServiceUnavailableException
{
    public string? ErrorCode { get; }
    public bool RequiresLogin { get; }

    public DaemonCommandException(
        string? errorCode = null,
        bool requiresLogin = false,
        string loginStageKey = "errors.steam.signInLost")
        : base(ResolveMessage(errorCode, requiresLogin, loginStageKey))
    {
        ErrorCode = errorCode is "auth-lost" or "game-details-unavailable" or "run-limit"
            or "operation-conflict" or "operation-not-found" or "instance-changed"
            or "ambiguous-operation" or "outcome-unknown" or "daemon-outdated"
            or "prefill-active" or "cache-in-use" or "clear-failed" or "invalid-mode"
            or "invalid-cache-generation" or "login-in-progress" or "already-logged-in" ? errorCode : null;
        RequiresLogin = requiresLogin || ErrorCode == "auth-lost";
        StageKey = RequiresLogin
            ? loginStageKey
            : ErrorCode == "game-details-unavailable" ? "errors.steam.gameDetailsUnavailable"
            : StageKeyForCode(ErrorCode) switch { { } key => key, null => "errors.prefill.requestFailed" };
    }

    private static string ResolveMessage(string? errorCode, bool requiresLogin, string loginStageKey)
    {
        if (errorCode == "auth-lost" || requiresLogin)
        {
            return loginStageKey == "errors.prefill.loginRequired"
                ? "The service account is signed out. Log in again, then run it again."
                : "Steam is no longer signed in. Sign in again, then retry the prefill.";
        }

        return errorCode == "game-details-unavailable"
            ? "Steam did not return game details. Try again."
            : errorCode switch
            {
                "run-limit" => "The prefill daemon has no available run slots.",
                "operation-conflict" => "This operation identifier already belongs to a different prefill.",
                "operation-not-found" => "The daemon no longer has this prefill operation.",
                "instance-changed" => "The prefill daemon restarted. Its previous runs were interrupted.",
                "ambiguous-operation" => "Choose which prefill run to cancel.",
                "outcome-unknown" => "The outcome of this prefill could not be recovered.",
                "daemon-outdated" => "The prefill daemon image is too old for this version. Stop the container and start it again from LANCache Manager, or update a pinned image tag.",
                "prefill-active" => "A prefill is running. Try again after it finishes.",
                "cache-in-use" => "Game details or manifests are still being read. Try again when they finish.",
                "clear-failed" => "The temporary cache could not be deleted. Try again.",
                "invalid-mode" => "The prefill service did not accept this download mode.",
                "invalid-cache-generation" => "The prefill service did not accept the cache record id.",
                "login-in-progress" => "A login attempt is already in progress for this session.",
                _ => "The prefill daemon could not complete the request. Try again."
            };
    }

    internal static string? StageKeyForCode(string? errorCode) => errorCode switch
    {
        "run-limit" => "errors.prefill.runLimit",
        "operation-conflict" => "errors.prefill.operationConflict",
        "operation-not-found" => "errors.prefill.operationNotFound",
        "instance-changed" => "errors.prefill.instanceChanged",
        "ambiguous-operation" => "errors.prefill.ambiguousOperation",
        "outcome-unknown" => "errors.prefill.outcomeUnknown",
        "daemon-outdated" => "errors.prefill.daemonOutdated",
        "prefill-active" => "errors.prefill.prefillActive",
        "cache-in-use" => "errors.prefill.cacheInUse",
        "clear-failed" => "errors.prefill.clearFailed",
        "invalid-mode" => "errors.prefill.invalidMode",
        "invalid-cache-generation" => "errors.prefill.invalidCacheGeneration",
        "login-in-progress" => "errors.prefill.loginInProgress",
        _ => null
    };
}
