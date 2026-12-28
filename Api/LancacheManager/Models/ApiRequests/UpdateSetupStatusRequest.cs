// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Text.Json.Serialization;

namespace LancacheManager.Models.ApiRequests;

/// <summary>
/// Request body for <c>PATCH /api/system/setup</c>.
/// Every property is optional: the controller stores each wizard field the body holds, <c>null</c>
/// included, and leaves the others as they are. A body that holds none of the four clears all three
/// wizard fields.
/// <see cref="CompletedPlatforms"/> is intentionally typed <c>string?</c> (not a list)
/// because the frontend persists a serialized JSON object
/// (<c>{"steam":"github"|"steam"|null,"epic":bool}</c>) and <c>AppState.CompletedPlatforms</c>
/// stores it verbatim - see <c>Web/src/hooks/useInitializationFlow.ts</c>
/// (<c>JSON.stringify(completedPlatforms)</c>) and <c>StateModels.cs</c>.
/// </summary>
public class UpdateSetupStatusRequest
{
    private SetupStep? _currentSetupStep;
    private DataSourceChoice? _sourceChoice;
    private string? _completedPlatforms;

    /// <summary>
    /// When set, marks the setup as complete (<c>true</c>) or incomplete (<c>false</c>)
    /// and clears all wizard state fields (<see cref="CurrentSetupStep"/>,
    /// <see cref="DataSourceChoice"/>, <see cref="CompletedPlatforms"/>).
    /// </summary>
    [JsonPropertyName("completed")]
    public bool? Completed { get; set; }

    /// <summary>
    /// Current step in the setup wizard. Uses the <see cref="SetupStep"/> enum with
    /// kebab-case wire values ("database-setup", "platform-setup", etc.). Null clears it.
    /// </summary>
    [JsonPropertyName("currentSetupStep")]
    public SetupStep? CurrentSetupStep
    {
        get => _currentSetupStep;
        set
        {
            _currentSetupStep = value;
            CurrentSetupStepSent = true;
        }
    }

    /// <summary>
    /// Whether the body carried <see cref="CurrentSetupStep"/>, null included.
    /// </summary>
    [JsonIgnore]
    public bool CurrentSetupStepSent { get; private set; }

    /// <summary>
    /// The data source the user selected during the wizard. Uses the
    /// <see cref="Models.DataSourceChoice"/> enum with lowercase wire values
    /// ("github", "steam", "epic", "skip"). Null clears it, as the wizard does when a platform is left.
    /// </summary>
    [JsonPropertyName("dataSourceChoice")]
    public DataSourceChoice? DataSourceChoice
    {
        get => _sourceChoice;
        set
        {
            _sourceChoice = value;
            SourceChoiceSent = true;
        }
    }

    /// <summary>
    /// Whether the body carried <see cref="DataSourceChoice"/>, null included.
    /// </summary>
    [JsonIgnore]
    public bool SourceChoiceSent { get; private set; }

    /// <summary>
    /// Opaque JSON string describing per-platform completion state. The frontend
    /// serializes a <c>{ steam, epic }</c> object. The server merges it with the
    /// stored object, so a platform that is already finished stays finished. Null clears it.
    /// </summary>
    [JsonPropertyName("completedPlatforms")]
    public string? CompletedPlatforms
    {
        get => _completedPlatforms;
        set
        {
            _completedPlatforms = value;
            CompletedPlatformsSent = true;
        }
    }

    /// <summary>
    /// Whether the body carried <see cref="CompletedPlatforms"/>, null included.
    /// </summary>
    [JsonIgnore]
    public bool CompletedPlatformsSent { get; private set; }
}
