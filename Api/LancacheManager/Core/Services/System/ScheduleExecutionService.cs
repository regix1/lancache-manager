// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Text.Json;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace LancacheManager.Core.Services;

/// <summary>
/// Creates and stores the append-only history of completed schedule runs.
/// </summary>
public class ScheduleExecutionService
{
    private const int DetailLimit = 4096;
    private const string OperationIdIndex = "IX_ScheduleExecutions_OperationId";

    private readonly IDbContextFactory<AppDbContext> _dbContextSource;
    private readonly ILogger<ScheduleExecutionService> _logger;

    public ScheduleExecutionService(
        IDbContextFactory<AppDbContext> dbContextSource,
        ILogger<ScheduleExecutionService> logger)
    {
        _dbContextSource = dbContextSource;
        _logger = logger;
    }

    public virtual async Task<ScheduleActor> ResolveActorAsync(
        Guid? accountId,
        CancellationToken cancellationToken = default)
    {
        if (accountId is null)
        {
            return new ScheduleActor(ScheduleActorKind.Unknown, null, null);
        }

        await using var context = await _dbContextSource.CreateDbContextAsync(cancellationToken);
        var account = await context.UserAccounts
            .AsNoTracking()
            .Where(candidate => candidate.Id == accountId.Value)
            .Select(candidate => new { candidate.Id, candidate.Username })
            .SingleOrDefaultAsync(cancellationToken);

        return account is null
            ? new ScheduleActor(ScheduleActorKind.Unknown, null, null)
            : new ScheduleActor(ScheduleActorKind.Account, account.Id, account.Username);
    }

    public ScheduleExecution Capture(OperationInfo operation, string serviceKey)
    {
        var notice = operation.Notice;
        var restored = notice?.RestoredOrigin == true;
        var actor = restored ? null : notice?.Actor;
        if (actor is null)
        {
            actor = !restored && notice?.Trigger is RunTrigger.Scheduled or RunTrigger.Startup
                ? new ScheduleActor(ScheduleActorKind.Server, null, null)
                : new ScheduleActor(ScheduleActorKind.Unknown, null, null);
        }

        var serviceRun = operation.Metadata as ScheduledPrefillServiceRunState;
        // A failed run that keeps its error text apart from a keyed message shows that text, as its row does.
        var reason = operation.ErrorDetail ?? operation.Message;
        var detail = operation.Status == OperationStatus.Completed || string.IsNullOrWhiteSpace(reason)
            ? null
            : reason[..Math.Min(reason.Length, DetailLimit)];

        var warning = operation.Status == OperationStatus.Completed
            ? UnifiedOperationTracker.ReadWarnings(operation).FirstOrDefault()
            : null;

        return new ScheduleExecution
        {
            OperationId = operation.Id,
            ServiceKey = serviceKey,
            Status = operation.Status,
            Trigger = restored ? null : notice?.Trigger,
            ActorKind = actor.Kind,
            AccountId = actor.AccountId,
            Username = actor.Username,
            StartedAt = DateTime.SpecifyKind(operation.StartedAt, DateTimeKind.Utc),
            CompletedAt = DateTime.SpecifyKind(operation.CompletedAt!.Value, DateTimeKind.Utc),
            Detail = detail,
            Warning = warning is null ? null : CutToColumn(warning),
            FailureReason = operation.Status == OperationStatus.Failed && operation.FailureReason is { } failureReason
                ? CutToColumn(failureReason)
                : null,
            ScheduleId = serviceRun?.ScheduleId,
            ScheduleName = serviceRun?.Name,
            Platform = serviceRun?.ServiceId,
            WorkerStarted = operation.WorkerStarted
        };
    }

    /// <summary>
    /// The column holds 4096 characters of serialized warning or reason. A longer one, such as a nginx
    /// writer's stderr, would fail the insert and drop the row, so its longest text value is cut until it fits.
    /// </summary>
    private static RunWarning CutToColumn(RunWarning warning)
    {
        var context = new Dictionary<string, object?>(warning.Context);
        var json = JsonSerializer.Serialize(new RunWarning(warning.StageKey, context));
        while (json.Length > DetailLimit
            && context.Where(pair => pair.Value is string { Length: > 0 })
                .OrderByDescending(pair => ((string)pair.Value!).Length)
                .FirstOrDefault() is { Key: { } name, Value: string text })
        {
            context[name] = text[..Math.Max(0, text.Length - (json.Length - DetailLimit))];
            json = JsonSerializer.Serialize(new RunWarning(warning.StageKey, context));
        }
        return new RunWarning(warning.StageKey, context);
    }

    public virtual async Task<bool> InsertAsync(
        ScheduleExecution execution,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await using var context = await _dbContextSource.CreateDbContextAsync(cancellationToken);
            context.ScheduleExecutions.Add(execution);
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: OperationIdIndex
        })
        {
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not store schedule execution {OperationId}", execution.OperationId);
            return false;
        }
    }

    public virtual async Task<ScheduleExecutionResponse> GetPageAsync(
        int page,
        int pageSize,
        string? serviceKey = null,
        OperationStatus? status = null,
        string? search = null,
        CancellationToken cancellationToken = default)
    {
        await using var context = await _dbContextSource.CreateDbContextAsync(cancellationToken);
        var query = context.ScheduleExecutions.AsNoTracking();
        var selectedService = string.IsNullOrWhiteSpace(serviceKey) ? null : serviceKey.Trim();
        var text = string.IsNullOrWhiteSpace(search) ? null : search.Trim().ToLowerInvariant();

        if (selectedService is not null)
        {
            query = query.Where(execution => execution.ServiceKey == selectedService);
        }
        if (status.HasValue)
        {
            query = query.Where(execution => execution.Status == status.Value);
        }
        if (text is not null)
        {
            var operationIdMatch = Guid.TryParse(text, out var operationId);
            query = query.Where(execution =>
                (execution.ScheduleName != null && execution.ScheduleName.ToLower().Contains(text))
                || (execution.Username != null && execution.Username.ToLower().Contains(text))
                || execution.ServiceKey.ToLower().Contains(text)
                || (operationIdMatch && execution.OperationId == operationId));
        }

        var totalCount = await query.CountAsync(cancellationToken);
        var totalPages = totalCount == 0
            ? 0
            : (int)Math.Ceiling(totalCount / (double)pageSize);
        var returnedPage = totalPages == 0 ? 1 : Math.Clamp(page, 1, totalPages);
        var items = await query
            .OrderByDescending(execution => execution.StartedAt)
            .ThenByDescending(execution => execution.Id)
            .Skip((returnedPage - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        return new ScheduleExecutionResponse
        {
            Items = items,
            Page = returnedPage,
            PageSize = pageSize,
            TotalCount = totalCount,
            TotalPages = totalPages
        };
    }
}
