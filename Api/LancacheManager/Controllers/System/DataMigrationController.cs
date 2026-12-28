// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Models;
using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Filters;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using static LancacheManager.Infrastructure.Utilities.SignalRNotifications;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace LancacheManager.Controllers;

/// <summary>
/// Controller for importing historical download data from another LANCache Manager database.
/// </summary>
[ApiController]
[Route("api/migration")]
[Authorize(Policy = "AccountHolder")]
public class DataMigrationController : ControllerBase
{
    /// <summary>
    /// Matches the source row's service. Either side may already have renamed a raw wsus or xboxlive
    /// row to xbox.
    /// </summary>
    private const string ImportSameServiceFilter = "(lower(\"Service\") = lower(@service) OR (lower(@service) IN ('wsus', 'xboxlive') AND \"Service\" = 'xbox') OR (lower(@service) = 'xbox' AND lower(\"Service\") IN ('wsus', 'xboxlive')))";

    /// <summary>
    /// Counts downloads of the same client, datasource, service and depot that contain the source
    /// row's full interval. A merged history has one row per download, so importing its older
    /// per-pass rows again would count their bytes twice.
    /// </summary>
    internal const string ImportCoveredRowSql = "SELECT COUNT(*) FROM \"Downloads\" WHERE \"Id\" <= @existingMaxId AND \"ClientIp\" = @clientIp AND lower(\"Datasource\") = lower(@datasource) AND \"DepotId\" IS NOT DISTINCT FROM @depotId AND (\"DepotId\" IS NOT NULL OR \"SteamAppId\" IS NOT DISTINCT FROM @steamAppId) AND " + ImportSameServiceFilter + " AND \"StartTimeUtc\" <= @startTimeUtc AND \"EndTimeUtc\" >= @endTimeUtc";

    /// <summary>
    /// Matches the source row's download among the rows stored before the import, so two rows of one
    /// source are never taken for each other.
    /// </summary>
    private const string ImportExistingRowFilter = "\"Id\" <= @existingMaxId AND \"ClientIp\" = @clientIp AND \"StartTimeUtc\" = @startTimeUtc AND \"DepotId\" IS NOT DISTINCT FROM @depotId AND " + ImportSameServiceFilter;

    internal Func<Task>? BatchCommitted { get; init; }

    private readonly ILogger<DataMigrationController> _logger;
    private readonly ISignalRNotificationService _notifications;
    private readonly IUnifiedOperationTracker _operationTracker;
    private readonly IOperationWaitlist _operationQueue;
    private readonly IConfiguration _configuration;
    private readonly IOperationConflictChecker _conflictChecker;
    private readonly DownloadHistoryUpgradeService _historyUpgrade;
    private readonly ProgressEmitGate _progressEmitGate = new();

    public DataMigrationController(
        ILogger<DataMigrationController> logger,
        ISignalRNotificationService notifications,
        IUnifiedOperationTracker operationTracker,
        IOperationWaitlist operationQueue,
        IConfiguration configuration,
        IOperationConflictChecker conflictChecker,
        DownloadHistoryUpgradeService historyUpgrade)
    {
        _logger = logger;
        _notifications = notifications;
        _operationTracker = operationTracker;
        _operationQueue = operationQueue;
        _configuration = configuration;
        _conflictChecker = conflictChecker;
        _historyUpgrade = historyUpgrade;
    }

    /// <summary>
    /// Imports historical download rows from another LANCache Manager database.
    /// </summary>
    /// <remarks>
    /// Streams rows batch by batch, skipping or overwriting rows that were stored before the import with
    /// the same client, start, service and depot. Runs as a tracked, cancelable operation reported over SignalR;
    /// the HTTP response only carries the final tally.
    /// </remarks>
    /// <param name="request">
    /// Connection string for the source database plus <c>batchSize</c> (default 1000) and
    /// <c>overwriteExisting</c> (default false).
    /// </param>
    [HttpPost("import-lancache-manager")]
    [ProducesResponseType(typeof(MigrationImportResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> ImportLancacheManagerAsync([FromBody] DataMigrationImportRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ConnectionString))
        {
            return BadRequest(ApiResponse.Error("Connection string is required"));
        }

        var start = await StartImportAsync("LancacheManager Import");
        if (start.Conflict != null)
        {
            return Conflict(start.Conflict);
        }

        _logger.LogInformation("Starting import from LancacheManager database");

        var token = start.Token;
        var operationId = start.OperationId!.Value;
        var result = start.Result!;
        // A force stop ends the card at once while this request may still be writing rows; the hold keeps a second
        // import, and every job that conflicts with one, out until this method returns.
        using var hold = _conflictChecker.HoldRun(OperationType.DataImport, [ConflictScope.Bulk()], () => operationId);

        NpgsqlConnectionStringBuilder sourceConnBuilder;
        try
        {
            sourceConnBuilder = new NpgsqlConnectionStringBuilder(request.ConnectionString);
            if (string.IsNullOrWhiteSpace(sourceConnBuilder.Host) || string.IsNullOrWhiteSpace(sourceConnBuilder.Database))
            {
                throw new InvalidOperationException("Host and Database are required");
            }
        }
        catch (Exception ex)
        {
            _operationTracker.CompleteOperation(operationId, false, "errors.dataImport.invalidSource");
            _logger.LogWarning(ex, "Invalid source connection string for LancacheManager import");
            return BadRequest(new ErrorResponse
            {
                Error = "Invalid source PostgreSQL connection string",
                StageKey = "errors.dataImport.invalidSource"
            });
        }

        var targetConnectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(targetConnectionString))
        {
            _operationTracker.CompleteOperation(operationId, false, "errors.dataImport.targetMissing");
            return StatusCode(500, new ErrorResponse
            {
                Error = "Server database connection is not configured",
                StageKey = "errors.migration.notConfigured"
            });
        }

        var batchSize = request.BatchSize ?? 1000;
        var overwriteExisting = request.OverwriteExisting;

        ulong totalRecords = 0;
        ulong recordsImported = 0;
        ulong recordsSkipped = 0;
        ulong recordsErrors = 0;
        var planInvalidated = false;

        // Send started notification
        var startingSnapshot = result.CurrentProgress!;
        _operationTracker.UpdateProgress(operationId, 0, startingSnapshot.StageKey);
        await _notifications.NotifyAllAsync(SignalREvents.DataImportStarted, new
        {
            OperationId = operationId,
            Message = "Starting LancacheManager import...",
            startingSnapshot.StageKey,
            startingSnapshot.Context,
            // Wire value matches the old ImportType enum's JSON converter output exactly.
            ImportType = "lancache-manager"
        });

        try
        {
            var targetConnBuilder = new NpgsqlConnectionStringBuilder(targetConnectionString);
            if (string.Equals(sourceConnBuilder.Host, targetConnBuilder.Host, StringComparison.OrdinalIgnoreCase) &&
                sourceConnBuilder.Port == targetConnBuilder.Port &&
                string.Equals(sourceConnBuilder.Database, targetConnBuilder.Database, StringComparison.OrdinalIgnoreCase))
            {
                _operationTracker.CompleteOperation(operationId, false, "errors.dataImport.sameDatabase");
                return BadRequest(new ErrorResponse
                {
                    Error = "Cannot import from the same database that is currently in use",
                    StageKey = "errors.dataImport.sameDatabase"
                });
            }

            // Open source database (read-only)
            using var sourceConn = new NpgsqlConnection(request.ConnectionString);
            await sourceConn.OpenAsync(CancellationToken.None);

            // Open target database
            using var targetConn = new NpgsqlConnection(targetConnectionString);
            await targetConn.OpenAsync(CancellationToken.None);

            long existingMaxId;
            using (var maxIdCmd = targetConn.CreateCommand())
            {
                maxIdCmd.CommandText = "SELECT COALESCE(MAX(\"Id\"), 0) FROM \"Downloads\"";
                existingMaxId = Convert.ToInt64(await maxIdCmd.ExecuteScalarAsync(CancellationToken.None));
            }

            // Get total count from source
            using (var countCmd = sourceConn.CreateCommand())
            {
                countCmd.CommandText = "SELECT COUNT(*) FROM \"Downloads\"";
                totalRecords = Convert.ToUInt64(await countCmd.ExecuteScalarAsync(CancellationToken.None));
            }

            _logger.LogInformation("Found {TotalRecords} records in source LancacheManager database", totalRecords);

            // Send initial progress
            await ReportProgressAsync(
                operationId,
                result,
                processed: 0,
                total: totalRecords,
                imported: recordsImported,
                skipped: recordsSkipped,
                errors: recordsErrors,
                message: $"Found {totalRecords:N0} records to import");

            // The source may be an older install, whose Steam app id column has the name it had before.
            string sourceSteamAppIdColumn;
            using (var columnCmd = sourceConn.CreateCommand())
            {
                columnCmd.CommandText = "SELECT 1 FROM information_schema.columns WHERE table_schema = current_schema() AND table_name='Downloads' AND column_name='SteamAppId'";
                sourceSteamAppIdColumn = await columnCmd.ExecuteScalarAsync(CancellationToken.None) == null ? "GameAppId" : "SteamAppId";
            }

            // Read and insert in batches
            var offset = 0;
            while (true)
            {
                // Check for cancellation between batches
                token.ThrowIfCancellationRequested();

                // Read batch from source
                using var readCmd = sourceConn.CreateCommand();
                readCmd.CommandText = $@"
                    SELECT ""Service"", ""ClientIp"", ""StartTimeUtc"", ""EndTimeUtc"",
                           ""CacheHitBytes"", ""CacheMissBytes"", ""IsActive"", ""DepotId"", ""{sourceSteamAppIdColumn}"", ""Datasource""
                    FROM ""Downloads""
                    ORDER BY ""StartTimeUtc"", ""Id""
                    LIMIT @limit OFFSET @offset";
                readCmd.Parameters.AddWithValue("@limit", batchSize);
                readCmd.Parameters.AddWithValue("@offset", offset);

                using NpgsqlDataReader reader = await readCmd.ExecuteReaderAsync(CancellationToken.None);
                var hasRecords = false;
                // Counted into the totals only once the batch commits, so a batch that never lands
                // is never reported as imported.
                ulong batchImported = 0;
                ulong batchSkipped = 0;
                ulong batchErrors = 0;

                using var transaction = targetConn.BeginTransaction();

                while (await reader.ReadAsync(CancellationToken.None))
                {
                    hasRecords = true;

                    var service = reader.GetString(0);
                    var clientIp = reader.GetString(1);
                    // The source is Postgres, where these are timestamptz and boolean. Npgsql refuses
                    // to hand a timestamp back as a string or a boolean back as an int, so reading
                    // them by their real type is what keeps the row from throwing.
                    var startTimeUtc = reader.GetDateTime(2);
                    var endTimeUtc = reader.GetDateTime(3);
                    var cacheHitBytes = reader.GetInt64(4);
                    var cacheMissBytes = reader.GetInt64(5);
                    var isActive = !reader.IsDBNull(6) && reader.GetBoolean(6);
                    var depotId = reader.IsDBNull(7) ? (long?)null : reader.GetInt64(7);
                    var steamAppId = reader.IsDBNull(8) ? (long?)null : reader.GetInt64(8);
                    var datasource = reader.IsDBNull(9) ? "default" : reader.GetString(9);

                    try
                    {
                        // A statement Postgres refuses aborts the whole transaction, so each row runs
                        // under its own savepoint and a refused row is undone alone.
                        await transaction.SaveAsync("import_row", CancellationToken.None);
                        bool imported;

                        // Check if record exists
                        using var checkCmd = targetConn.CreateCommand();
                        checkCmd.Transaction = transaction;
                        checkCmd.CommandText = $"SELECT COUNT(*) FROM \"Downloads\" WHERE {ImportExistingRowFilter}";
                        checkCmd.Parameters.AddWithValue("@existingMaxId", existingMaxId);
                        checkCmd.Parameters.AddWithValue("@clientIp", clientIp);
                        checkCmd.Parameters.AddWithValue("@startTimeUtc", startTimeUtc);
                        checkCmd.Parameters.AddWithValue("@service", service);
                        checkCmd.Parameters.Add(
                            new NpgsqlParameter("depotId", NpgsqlDbType.Bigint)
                            {
                                Value = (object?)depotId ?? DBNull.Value
                            });
                        int existingRows = Convert.ToInt32(await checkCmd.ExecuteScalarAsync(CancellationToken.None));

                        if (existingRows > 0)
                        {
                            // Downloads without a depot can share client, service and second. Nothing read here
                            // tells them apart, so an update would write one of them over the other.
                            if (overwriteExisting && existingRows == 1)
                            {
                                // Keep accumulated history unless the source covers the current interval and byte totals.
                                using var updateCmd = targetConn.CreateCommand();
                                updateCmd.Transaction = transaction;
                                updateCmd.CommandText = $@"
                                    UPDATE ""Downloads"" SET
                                        ""Service"" = @service, ""EndTimeUtc"" = @endTimeUtc,
                                        ""CacheHitBytes"" = @cacheHitBytes, ""CacheMissBytes"" = @cacheMissBytes,
                                        ""IsActive"" = @isActive, ""DepotId"" = @depotId, ""SteamAppId"" = @steamAppId, ""Datasource"" = @datasource
                                    WHERE {ImportExistingRowFilter}
                                      AND ""EndTimeUtc"" <= @endTimeUtc
                                      AND ""CacheHitBytes"" <= @cacheHitBytes
                                      AND ""CacheMissBytes"" <= @cacheMissBytes";
                                updateCmd.Parameters.AddWithValue("@existingMaxId", existingMaxId);
                                updateCmd.Parameters.AddWithValue("@service", service);
                                updateCmd.Parameters.AddWithValue("@endTimeUtc", endTimeUtc);
                                updateCmd.Parameters.AddWithValue("@cacheHitBytes", cacheHitBytes);
                                updateCmd.Parameters.AddWithValue("@cacheMissBytes", cacheMissBytes);
                                updateCmd.Parameters.AddWithValue("@isActive", isActive);
                                updateCmd.Parameters.AddWithValue("@depotId", (object?)depotId ?? DBNull.Value);
                                updateCmd.Parameters.AddWithValue("@steamAppId", (object?)steamAppId ?? DBNull.Value);
                                updateCmd.Parameters.AddWithValue("@datasource", datasource);
                                updateCmd.Parameters.AddWithValue("@clientIp", clientIp);
                                updateCmd.Parameters.AddWithValue("@startTimeUtc", startTimeUtc);
                                int updated = await updateCmd.ExecuteNonQueryAsync(CancellationToken.None);
                                imported = updated > 0;
                            }
                            else
                            {
                                imported = false;
                            }
                        }
                        else
                        {
                            using var coveredCmd = targetConn.CreateCommand();
                            coveredCmd.Transaction = transaction;
                            coveredCmd.CommandText = ImportCoveredRowSql;
                            coveredCmd.Parameters.AddWithValue("@clientIp", clientIp);
                            coveredCmd.Parameters.AddWithValue("@datasource", datasource);
                            coveredCmd.Parameters.AddWithValue("@service", service);
                            coveredCmd.Parameters.AddWithValue("@startTimeUtc", startTimeUtc);
                            coveredCmd.Parameters.AddWithValue("@endTimeUtc", endTimeUtc);
                            coveredCmd.Parameters.AddWithValue("@existingMaxId", existingMaxId);
                            coveredCmd.Parameters.Add(
                                new NpgsqlParameter("depotId", NpgsqlDbType.Bigint)
                                {
                                    Value = (object?)depotId ?? DBNull.Value
                                });
                            coveredCmd.Parameters.Add(
                                new NpgsqlParameter("steamAppId", NpgsqlDbType.Bigint)
                                {
                                    Value = (object?)steamAppId ?? DBNull.Value
                                });
                            bool covered = Convert.ToInt32(await coveredCmd.ExecuteScalarAsync(CancellationToken.None)) > 0;

                            if (covered)
                            {
                                imported = false;
                            }
                            else
                            {
                                using var insertCmd = targetConn.CreateCommand();
                                insertCmd.Transaction = transaction;
                                insertCmd.CommandText = @"
                                    INSERT INTO ""Downloads"" (""Service"", ""ClientIp"", ""StartTimeUtc"", ""EndTimeUtc"",
                                        ""CacheHitBytes"", ""CacheMissBytes"", ""IsActive"", ""DepotId"", ""SteamAppId"", ""Datasource"")
                                    VALUES (@service, @clientIp, @startTimeUtc, @endTimeUtc,
                                        @cacheHitBytes, @cacheMissBytes, @isActive, @depotId, @steamAppId, @datasource)";
                                insertCmd.Parameters.AddWithValue("@service", service);
                                insertCmd.Parameters.AddWithValue("@clientIp", clientIp);
                                insertCmd.Parameters.AddWithValue("@startTimeUtc", startTimeUtc);
                                insertCmd.Parameters.AddWithValue("@endTimeUtc", endTimeUtc);
                                insertCmd.Parameters.AddWithValue("@cacheHitBytes", cacheHitBytes);
                                insertCmd.Parameters.AddWithValue("@cacheMissBytes", cacheMissBytes);
                                insertCmd.Parameters.AddWithValue("@isActive", isActive);
                                insertCmd.Parameters.AddWithValue("@depotId", (object?)depotId ?? DBNull.Value);
                                insertCmd.Parameters.AddWithValue("@steamAppId", (object?)steamAppId ?? DBNull.Value);
                                insertCmd.Parameters.AddWithValue("@datasource", datasource);
                                await insertCmd.ExecuteNonQueryAsync(CancellationToken.None);
                                imported = true;
                            }
                        }

                        await transaction.ReleaseAsync("import_row", CancellationToken.None);
                        if (imported)
                        {
                            batchImported++;
                        }
                        else
                        {
                            batchSkipped++;
                        }
                    }
                    catch (Exception ex)
                    {
                        await transaction.RollbackAsync("import_row", CancellationToken.None);
                        _logger.LogWarning(ex, "Error processing record");
                        batchErrors++;
                    }
                }

                // The other database answers as slowly as it likes, and the session can have ended until its first rows
                // are here. Once a batch is stored the import runs on without the session, as every operation does.
                if (offset == 0 && !await LiveSessionFilter.IsLiveAsync(HttpContext))
                {
                    _operationTracker.CompleteOperation(operationId, false, canceled: true, onCompleting: _ =>
                    {
                        result.Message = "Import was canceled";
                        result.TotalRecords = totalRecords;
                    });
                    return Challenge();
                }

                var batchChanged = batchImported > 0;
                var invalidatePlan = batchChanged && !planInvalidated;
                if (invalidatePlan)
                {
                    using var dropPlanCmd = targetConn.CreateCommand();
                    dropPlanCmd.Transaction = transaction;
                    dropPlanCmd.CommandText = DownloadHistoryUpgradeSql.DropPlan;
                    await dropPlanCmd.ExecuteNonQueryAsync(CancellationToken.None);
                }

                transaction.Commit();
                recordsImported += batchImported;
                recordsSkipped += batchSkipped;
                recordsErrors += batchErrors;
                if (invalidatePlan)
                {
                    planInvalidated = true;
                }
                if (batchChanged && BatchCommitted is not null)
                {
                    await BatchCommitted();
                }

                // The batch before this empty one already sent the final count.
                if (!hasRecords)
                    break;

                // Send progress notification after each batch
                var recordsProcessed = (ulong)offset + (ulong)batchSize;
                if (recordsProcessed > totalRecords) recordsProcessed = totalRecords;

                var progressMessage = $"Importing records... {recordsProcessed:N0} of {totalRecords:N0}";
                await ReportProgressAsync(
                    operationId,
                    result,
                    recordsProcessed,
                    totalRecords,
                    recordsImported,
                    recordsSkipped,
                    recordsErrors,
                    progressMessage);

                offset += batchSize;

                _logger.LogDebug("Processed {Offset} of {Total} records", offset, totalRecords);
            }

            _logger.LogInformation(
                "Import completed: {Imported} imported, {Skipped} skipped, {Errors} errors",
                recordsImported, recordsSkipped, recordsErrors);

            // A run that landed nothing while hitting errors did not import, so it must not report
            // as one. Rows are caught and counted individually, so without this every row could
            // fail and the card would still read "Import completed".
            var importedNothing = recordsImported == 0 && recordsErrors > 0;

            // The count belongs in the message wherever it is shown: the HTTP response has always
            // carried it, and the notification card used to drop it.
            var completionMessage = recordsErrors > 0
                ? $"Import completed: {recordsImported:N0} imported, {recordsSkipped:N0} skipped, {recordsErrors:N0} errors"
                : $"Import completed: {recordsImported:N0} imported, {recordsSkipped:N0} skipped";

            var finalMessage = importedNothing
                ? $"Import failed: every one of {recordsErrors:N0} record(s) errored"
                : completionMessage;
            _operationTracker.CompleteOperation(operationId, success: !importedNothing,
                error: importedNothing ? "signalr.dataImport.allRecordsFailed" : null, onCompleting: operation =>
                {
                    operation.PercentComplete = 100;
                    operation.Message = completionMessage;
                    if (importedNothing)
                    {
                        operation.FailureReason = new RunWarning(
                            "signalr.dataImport.allRecordsFailed",
                            new Dictionary<string, object?> { ["count"] = recordsErrors });
                    }
                    result.Message = finalMessage;
                    result.RecordsImported = recordsImported;
                    result.RecordsSkipped = recordsSkipped;
                    result.RecordsErrors = recordsErrors;
                    result.TotalRecords = totalRecords;
                });

            return Ok(new MigrationImportResponse
            {
                Message = $"Import completed: {recordsImported} imported, {recordsSkipped} skipped, {recordsErrors} errors",
                StageKey = "management.database.import.completed",
                TotalRecords = totalRecords,
                Imported = recordsImported,
                Skipped = recordsSkipped,
                Errors = recordsErrors
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _logger.LogInformation("LancacheManager import was canceled");
            _operationTracker.CompleteOperation(operationId, false, canceled: true, onCompleting: _ =>
            {
                result.Message = "Import was canceled";
                result.RecordsImported = recordsImported;
                result.RecordsSkipped = recordsSkipped;
                result.RecordsErrors = recordsErrors;
                result.TotalRecords = totalRecords;
            });

            return Ok(new MigrationImportResponse
            {
                Message = $"Import canceled: {recordsImported} imported before cancellation",
                StageKey = "management.database.import.canceledWithCount",
                TotalRecords = totalRecords,
                Imported = recordsImported,
                Skipped = recordsSkipped,
                Errors = recordsErrors
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during LancacheManager import");
            _operationTracker.CompleteOperation(operationId, false, "signalr.dataImport.failed", onCompleting: operation =>
            {
                operation.FailureReason = new RunWarning(
                    "signalr.dataImport.failed",
                    new Dictionary<string, object?> { ["errorDetail"] = ex.Message });
                result.Message = $"Import failed: {ex.Message}";
                result.RecordsImported = recordsImported;
                result.RecordsSkipped = recordsSkipped;
                result.RecordsErrors = recordsErrors;
                result.TotalRecords = totalRecords;
            });
            throw;
        }
        finally
        {
            // Imported rows can be of any age, so every range reads again. Sent after the last batch, because a
            // force stop ends the card while a batch is still writing.
            if (planInvalidated)
            {
                await _notifications.NotifyAllAsync(SignalREvents.DownloadsRefresh, new SignalRNotifications.HistoryRefresh());
                await _notifications.NotifyAllAsync(SignalREvents.DownloadHistoryChanged);
            }

            // The run's ending asks for the history merge when its row holds imported rows. A force stop can end
            // the run with 0 while a batch is still writing; that batch then commits and drops the merge plan, so
            // the import asks itself, as a replan so a request still reading the plan cannot drop it. The hold keeps
            // the merge waiting until this method returns.
            if (planInvalidated && result.RecordsImported == 0)
            {
                _ = _historyUpgrade.RequestReplanAsync();
            }
        }
    }

    /// <summary>
    /// Reports whether a LANCache Manager import is currently running.
    /// </summary>
    /// <remarks>
    /// Recovery endpoint for the import notification card. Also reports progress, so a page
    /// refresh mid-import can resume showing the card instead of losing it.
    /// </remarks>
    [HttpGet("import/status")]
    [ProducesResponseType(typeof(DataImportStatusResponse), StatusCodes.Status200OK)]
    public ActionResult<DataImportStatusResponse> GetImportStatus()
    {
        var activeImports = _operationTracker.GetActiveOperations(OperationType.DataImport).ToList();

        if (activeImports.Count == 0)
        {
            return Ok(new DataImportStatusResponse
            {
                IsProcessing = false
            });
        }

        var operation = activeImports.First();
        var snapshot = (operation.Metadata as DataImportMetrics)?.CurrentProgress;
        return Ok(new DataImportStatusResponse
        {
            IsProcessing = true,
            Status = operation.Status,
            Message = operation.Message,
            PercentComplete = snapshot?.PercentComplete ?? operation.PercentComplete,
            OperationId = operation.Id,
            StageKey = snapshot?.StageKey,
            Context = snapshot?.Context ?? new Dictionary<string, object?>()
        });
    }

    /// <summary>
    /// Validates a connection string against a source LANCache Manager database.
    /// </summary>
    /// <remarks>
    /// Confirms it has a Downloads table, so the import form can validate a connection before the
    /// caller commits to a full import run. Connection and query failures are reported in the
    /// response body (<c>Valid = false</c>), not as an HTTP error, since a bad connection string
    /// is an expected input here rather than a server fault.
    /// </remarks>
    /// <param name="request">PostgreSQL connection string for the source database. It travels in the body, so the
    /// password stays out of the address and out of proxy access logs.</param>
    [HttpPost("validate-connection")]
    [ProducesResponseType(typeof(ConnectionValidationResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<ConnectionValidationResponse>> ValidateConnectionAsync(
        [FromBody] MigrationConnectionRequest request,
        CancellationToken cancellationToken = default)
    {
        var connectionString = request.ConnectionString;
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return BadRequest(ApiResponse.Error("Connection string is required"));
        }

        try
        {
            using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);

            // Check for the Downloads table
            var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT table_name FROM information_schema.tables WHERE table_schema='public' AND LOWER(table_name)=LOWER(@tableName)";
            cmd.Parameters.AddWithValue("@tableName", "Downloads");
            object? tableExists = await cmd.ExecuteScalarAsync(cancellationToken);

            if (tableExists == null)
            {
                return Ok(new ConnectionValidationResponse
                {
                    Valid = false,
                    Message = "Connection successful, but Downloads table not found",
                    StageKey = "management.database.import.connectedNoTable"
                });
            }

            var countCmd = connection.CreateCommand();
            countCmd.CommandText = "SELECT COUNT(*) FROM \"Downloads\"";
            int recordCount = Convert.ToInt32(await countCmd.ExecuteScalarAsync(cancellationToken));

            return Ok(new ConnectionValidationResponse
            {
                Valid = true,
                Message = "Connection successful",
                StageKey = "management.database.import.connected",
                RecordCount = recordCount
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to validate connection");
            return Ok(new ConnectionValidationResponse
            {
                Valid = false,
                Message = ex.Message,
                StageKey = "management.database.import.connectionFailed"
            });
        }
    }

    private async Task<(Guid? OperationId, CancellationToken Token, DataImportMetrics? Result, OperationConflictResponse? Conflict)> StartImportAsync(
        string operationName)
    {
        // The queue checks and registers under one lock, so a clear and an import sent at the same moment
        // cannot both start; a conflicting import is still answered 409, never parked.
        (Guid? OperationId, CancellationToken Token, DataImportMetrics? Result, OperationConflictResponse? Conflict) started = default;
        var conflict = await _operationQueue.StartUnlessBusyAsync(
            OperationType.DataImport,
            ConflictScope.Bulk(),
            StartAsync,
            OperationRequestKey.Plain,
            CancellationToken.None);
        return conflict != null ? (null, default, null, conflict) : started;

        Task<Guid?> StartAsync()
        {
            var cts = new CancellationTokenSource();
            // Read before the tracker owns the source: a force stop disposes it when it ends the card while this
            // request still runs, and a token read from the disposed source throws instead of reporting the cancel.
            var token = cts.Token;
            var result = new DataImportMetrics();
            var startingSnapshot = result.CaptureProgress(
                "signalr.dataImport.starting",
                0,
                new Dictionary<string, object?>());
            // Single terminal emit for the whole op: every CompleteOperation (success, cancel,
            // exception, AND the early validation fast-fails) funnels here exactly once. The owning
            // method fills `result` before completing when it can; a force stop or a request refused
            // before the import began leaves `result.Message` unset, and the card reads the stage key.
            Guid registeredId = Guid.Empty;
            var operationId = _operationTracker.RegisterOperation(
                OperationType.DataImport,
                operationName,
                cts,
                metadata: result,
                onTerminalCleanup: result.ClearProgress,
                onTerminalEmit: ending => ending.Canceled
                    ? _notifications.NotifyAllAsync(SignalREvents.DataImportComplete,
                        new DataImportComplete(
                            OperationId: registeredId,
                            Success: false,
                            StageKey: "signalr.dataImport.canceled",
                            Message: result.Message,
                            Canceled: true,
                            RecordsImported: result.RecordsImported,
                            RecordsSkipped: result.RecordsSkipped,
                            RecordsErrors: result.RecordsErrors,
                            TotalRecords: result.TotalRecords))
                    : ending.Success
                        ? _notifications.NotifyAllAsync(SignalREvents.DataImportComplete,
                            new DataImportComplete(
                                OperationId: registeredId,
                                Success: true,
                                StageKey: "management.database.import.completed",
                                Message: result.Message,
                                RecordsImported: result.RecordsImported,
                                RecordsSkipped: result.RecordsSkipped,
                                RecordsErrors: result.RecordsErrors,
                                TotalRecords: result.TotalRecords))
                        : NotifyImportFailedAsync(registeredId, result));
            registeredId = operationId;
            _operationTracker.UpdateProgress(
                operationId,
                startingSnapshot.PercentComplete,
                startingSnapshot.StageKey);
            started = (operationId, token, result, null);
            return Task.FromResult<Guid?>(operationId);
        }
    }

    // Called from the terminal emit, which starts only after CompleteOperation stored the key the run
    // ended on and that key's values, so the live card reads the reason a restored card reads.
    private Task NotifyImportFailedAsync(Guid operationId, DataImportMetrics result)
    {
        var ended = _operationTracker.GetOperation(operationId)!;
        return _notifications.NotifyOperationFailedAsync(SignalREvents.DataImportComplete,
            new DataImportComplete(
                OperationId: operationId,
                Success: false,
                StageKey: ended.Message,
                Message: result.Message,
                RecordsImported: result.RecordsImported,
                RecordsSkipped: result.RecordsSkipped,
                RecordsErrors: result.RecordsErrors,
                TotalRecords: result.TotalRecords,
                Context: ended.FailureReason is { } reason && reason.StageKey == ended.Message
                    ? new Dictionary<string, object?>(reason.Context)
                    : null));
    }

    private async Task ReportProgressAsync(
        Guid operationId,
        DataImportMetrics metrics,
        ulong processed,
        ulong total,
        ulong imported,
        ulong skipped,
        ulong errors,
        string message)
    {
        var percentComplete = total > 0 ? (double)processed / total * 100.0 : 0.0;
        var snapshot = OperationProgressSnapshot.Create(
            "signalr.dataImport.progress",
            percentComplete,
            new Dictionary<string, object?>
            {
                ["processed"] = processed,
                ["total"] = total
            }, revision: 0);
        var accepted = false;
        _operationTracker.UpdateProgress(operationId, snapshot.PercentComplete, snapshot.StageKey, _ =>
        {
            snapshot = metrics.CaptureProgress(snapshot.StageKey, snapshot.PercentComplete, snapshot.Context);
            // Stored under the same lock that ends the run, so a force stop's terminal row carries the rows counted
            // before the stop and the download history upgrade merges them. A batch that commits after the stop is
            // not counted here; when no earlier batch was, the import asks for the merge itself when it ends.
            metrics.RecordsImported = imported;
            metrics.RecordsSkipped = skipped;
            metrics.RecordsErrors = errors;
            metrics.TotalRecords = total;
            accepted = true;
        });
        if (!accepted)
        {
            return;
        }
        // Every browser gets each send and a batch can hold one row, so the broadcast goes out on a stage change or
        // at most every 250 ms while the tracker takes every batch. The last batch's count always goes out.
        if (processed < total && !_progressEmitGate.ShouldEmit(snapshot.StageKey, snapshot.Revision))
        {
            return;
        }
        await _notifications.NotifyAllAsync(SignalREvents.DataImportProgress, new
        {
            OperationId = operationId,
            snapshot.PercentComplete,
            Status = OperationStatus.Running,
            Message = message,
            snapshot.StageKey,
            snapshot.Context,
            RecordsProcessed = processed,
            TotalRecords = total,
            RecordsImported = imported,
            RecordsSkipped = skipped
        });
    }

}
