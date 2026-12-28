// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Models;

/// <summary>
/// Response for async operations that return an operation ID for tracking
/// </summary>
public class OperationResponse
{
    public string Message { get; set; } = string.Empty;
    public Guid OperationId { get; set; }
    public OperationStatus Status { get; set; } = OperationStatus.Running;

    public static OperationResponse Started(Guid operationId, string message) => new()
    {
        OperationId = operationId,
        Message = message,
        Status = OperationStatus.Running
    };
}

/// <summary>
/// Response for operation state update
/// </summary>
public class StateUpdateResponse
{
    public bool Success { get; set; }
}

/// <summary>
/// Lightweight liveness/progress snapshot for a single tracked operation
/// (<c>GET /api/operations/{id}</c>).
/// </summary>
public class OperationStatusResponse
{
    public Guid Id { get; set; }

    /// <summary>False means the operation is no longer tracked (completed, failed, canceled, or never existed).</summary>
    public bool Active { get; set; }

    public double PercentComplete { get; set; }

    /// <summary>Progress message for the operation. Null when the operation is not tracked.</summary>
    public string? Message { get; set; }
    public OperationStatus? Status { get; set; }
    public DateTime? StartedAt { get; set; }
    public Guid? ParentOperationId { get; set; }
    public Guid? NextOperationId { get; set; }
    public OperationStatus? NextStatus { get; set; }
    public string? Error { get; set; }

    /// <summary>The datasource a failed log processing run stopped on; the value its error key's text names.</summary>
    public string? FailedDatasource { get; set; }

    /// <summary>The database error that stopped that datasource, when there was one.</summary>
    public string? DatabaseError { get; set; }

    /// <summary>The values the error key's text names; null when the failure carries none.</summary>
    public IReadOnlyDictionary<string, object?>? Context { get; set; }
}

/// <summary>
/// A single row in <c>GET /api/operations/waiting</c> - an operation parked in the wait-queue.
/// </summary>
public class WaitingOperationResponse
{
    public string Status { get; set; } = "queued";
    public Guid OperationId { get; set; }
    public string OperationType { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;

    /// <summary>Name of the operation currently blocking this one from starting. Null when nothing is recorded as blocking it.</summary>
    public string? BlockedByName { get; set; }

    /// <summary>Wire type of the blocking operation, so a reader can name it in its own language; null when unknown.</summary>
    public string? BlockedByOperationType { get; set; }

    /// <summary>The target the blocking operation works on; null when it has none.</summary>
    public string? BlockedByTarget { get; set; }

    /// <summary>True when the blocking operation is a full cache repair, which shares the cache clearing type.</summary>
    public bool BlockedByFullRepair { get; set; }
}

/// <summary>
/// Result of <c>POST /api/operations/{id}/cancel</c>.
/// </summary>
public class OperationCancelResponse
{
    public Guid OperationId { get; set; }
    public OperationStatus Status { get; set; }

    /// <summary>True when the operation had already reached a terminal state before this call arrived.</summary>
    public bool AlreadyFinished { get; set; }
}

/// <summary>
/// Success body for <c>POST /api/operations/{id}/force-kill</c>.
/// </summary>
public class OperationForceKillResponse
{
    public Guid OperationId { get; set; }
}
