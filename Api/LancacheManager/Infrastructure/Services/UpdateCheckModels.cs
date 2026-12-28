// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Text.Json.Serialization;

namespace LancacheManager.Infrastructure.Services;

/// <summary>Subset of a GitHub release entry read by <see cref="UpdateCheckService"/>.</summary>
internal sealed class GitHubRelease
{
    [JsonPropertyName("tag_name")]
    public string? TagName { get; set; }

    [JsonPropertyName("prerelease")]
    public bool Prerelease { get; set; }

    [JsonPropertyName("published_at")]
    public DateTimeOffset? PublishedAt { get; set; }
}

/// <summary>Envelope returned by GitHub Actions workflow-run list endpoints.</summary>
internal sealed class GitHubWorkflowRunsResponse
{
    [JsonPropertyName("workflow_runs")]
    public List<GitHubWorkflowRun>? WorkflowRuns { get; set; }
}

/// <summary>Subset of a GitHub Actions workflow run read by <see cref="UpdateCheckService"/>.</summary>
internal sealed class GitHubWorkflowRun
{
    [JsonPropertyName("head_sha")]
    public string? HeadSha { get; set; }

    [JsonPropertyName("conclusion")]
    public string? Conclusion { get; set; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; set; }
}
