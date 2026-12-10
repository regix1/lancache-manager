using System.Text.Json;
using System.Reflection;
using System.Diagnostics;
using System.IO.Pipes;
using System.Threading.Channels;
using System.Collections.Concurrent;
using LancacheManager.Configuration;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Platform;
using LancacheManager.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace LancacheManager.Tests;

public sealed class CorruptionRemovalContractTests
{
    [Fact]
    public async Task OrphanedRunningPresentationCleanupPreservesRepairOwnedStateAndAcceptedScan()
    {
        await using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural);
        var orphanedId = Guid.NewGuid();
        var ownedId = Guid.NewGuid();
        fixture.States.SaveState(orphanedId.ToString(), new LancacheManager.Core.Services.OperationState
        {
            Key = orphanedId.ToString(),
            Type = OperationType.CorruptionDetection.ToWireString(),
            Status = OperationStatus.Running.ToWireString()
        });
        fixture.States.SaveState(ownedId.ToString(), new LancacheManager.Core.Services.OperationState
        {
            Key = ownedId.ToString(),
            Type = OperationType.CorruptionDetection.ToWireString(),
            Status = OperationStatus.Running.ToWireString()
        });
        await fixture.States.PrepareRepairAsync(
            new OperationRepair
            {
                Id = ownedId,
                Type = OperationType.CorruptionRemoval,
                Name = "Corruption removal: steam",
                StartedAt = DateTime.UtcNow,
                Corruption = new CorruptionRepair
                {
                    ScanId = fixture.ScanId,
                    ContractVersion = CorruptionReport.SupportedContractVersion,
                    DetectionMethod = CorruptionDetectionMethod.Structural,
                    Service = "steam"
                },
                Removal = new RemovalRepair
                {
                    EntityKey = "steam",
                    EntityName = "steam",
                    EntityKind = "service",
                    Service = "steam",
                    DetectionMethod = CorruptionDetectionMethod.Structural,
                    CorruptionScanId = fixture.ScanId
                },
                Target = new CacheRepairTarget { Service = "steam" },
                Sources =
                [
                    new OperationRepairSource
                    {
                        Datasource = "default",
                        CacheRoot = fixture.Datasources[0].CachePath,
                        KeyScheme = "monolithic",
                        ApplyCorruptionCandidates = true
                    }
                ]
            },
            CancellationToken.None);

        await fixture.Detection.ClearOrphanedPresentationAsync(CancellationToken.None);

        Assert.Null(fixture.States.GetState(orphanedId.ToString()));
        Assert.NotNull(fixture.States.GetState(ownedId.ToString()));
        Assert.True(fixture.States.OwnsRepair(ownedId));
        Assert.NotEmpty((await fixture.Detection.GetRemovalSelectionAsync(fixture.ScanId, "steam")).CandidateIds);
    }

    [Fact]
    public void ReadContextStemCounts_reads_the_map_a_rust_checkpoint_round_trips()
    {
        var json = JsonSerializer.Deserialize<Dictionary<string, object?>>(
            "{\"logLines\":41,\"logLinesBySource\":{\"access.log\":40,\"steam-access.log\":1},\"logLinesBeforePositionBySource\":{\"access.log\":39}}")!;

        var counts = CorruptionDetectionService.ReadContextStemCounts(json, "logLinesBySource");

        Assert.Equal(2, counts.Count);
        Assert.Equal(40, counts["access.log"]);
        Assert.Equal(1, counts["steam-access.log"]);

        var before = CorruptionDetectionService.ReadContextStemCounts(json, "logLinesBeforePositionBySource");
        Assert.Equal(39, before["access.log"]);
    }

    [Fact]
    public void ReadContextStemCounts_is_empty_for_a_missing_or_malformed_map()
    {
        Assert.Empty(CorruptionDetectionService.ReadContextStemCounts(null, "logLinesBySource"));
        Assert.Empty(CorruptionDetectionService.ReadContextStemCounts(
            new Dictionary<string, object?>(), "logLinesBySource"));
        var notAMap = JsonSerializer.Deserialize<Dictionary<string, object?>>(
            "{\"logLinesBySource\":\"41\"}")!;
        Assert.Empty(CorruptionDetectionService.ReadContextStemCounts(notAMap, "logLinesBySource"));
    }

    [Fact]
    public void StructuralSelection_DoesNotRequireLogMutation()
    {
        var selection = Selection(
            CorruptionDetectionMethod.Structural,
            new StructuralCorruptionEvidence
            {
                Issues = [StructuralCorruptionIssue.EmptyCacheFile],
                CacheKeyEncoding = "hex",
                CacheKey = string.Empty,
                CacheKeyMd5 = "d41d8cd98f00b204e9800998ecf8427e",
                CacheVersion = 5,
                FileLength = 0,
                Fingerprint = new StructuralFileFingerprint(),
                DetectedAtUtc = "2026-07-12T00:00:00Z"
            });

        Assert.True(selection.HasStructuralEvidence);
        Assert.False(selection.HasRepeatedMissEvidence);
        Assert.False(CacheController.RequiresLogMutation([selection]));
        Assert.False(CacheController.RequiresLogMutation([selection], "default"));
        Assert.True(CacheController.HasRequiredWritePermissions(
            DirectoryWriteAccess.Writable, DirectoryWriteAccess.OwnershipOrModeDenied,
            CacheController.RequiresLogMutation([selection], "default")));
        Assert.False(CacheController.HasRequiredWritePermissions(
            DirectoryWriteAccess.OwnershipOrModeDenied, DirectoryWriteAccess.Writable,
            CacheController.RequiresLogMutation([selection], "default")));
    }

    [Fact]
    public void RepeatedMissSelection_RequiresLogMutationOnlyForItsDatasource()
    {
        var selection = Selection(
            CorruptionDetectionMethod.RepeatedMiss,
            new RepeatedMissCorruptionEvidence());

        Assert.True(selection.HasRepeatedMissEvidence);
        Assert.True(CacheController.RequiresLogMutation([selection]));
        Assert.True(CacheController.RequiresLogMutation([selection], "default"));
        Assert.False(CacheController.RequiresLogMutation([selection], "secondary"));
        Assert.False(CacheController.HasRequiredWritePermissions(
            DirectoryWriteAccess.Writable, DirectoryWriteAccess.OwnershipOrModeDenied,
            CacheController.RequiresLogMutation([selection], "default")));
    }

    /// <summary>
    /// A Steam CDN request URL carries the account's token in its query. The stored evidence keeps
    /// it for exact log-line removal, but the browser gets the URL without it.
    /// </summary>
    [Fact]
    public void RepeatedMissEvidence_GoesToTheBrowserWithoutTheRequestQuery()
    {
        const string rawUrl = "/depot/1/chunk/ab?token=SECRET";
        var evidence = new RepeatedMissCorruptionEvidence
        {
            RawUrl = rawUrl, NormalizedUri = "/depot/1/chunk/ab", EvidenceCount = 1,
            FirstSeen = "2026-07-12T00:00:00Z", LastSeen = "2026-07-12T00:00:00Z",
            Observations =
            [
                new CandidateObservation
                {
                    RawUrl = rawUrl, Timestamp = "2026-07-12T00:00:00Z", ClientIp = "127.0.0.1",
                    Method = "GET", HttpStatus = 200, CacheStatus = "MISS"
                }
            ]
        };

        var response = RepeatedMissCorruptionEvidenceResponse.From(evidence);
        var json = JsonSerializer.Serialize(response, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.DoesNotContain("SECRET", json);
        Assert.Equal("/depot/1/chunk/ab", response.RawUrl);
        Assert.Equal("/depot/1/chunk/ab", Assert.Single(response.Observations).RawUrl);
        Assert.Equal(rawUrl, evidence.RawUrl);
    }

    [Fact]
    public void RustStructuralRemovalCommand_HasNoLogOrServiceArguments()
    {
        var operationId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var arguments = RustProcessHelper.BuildCorruptionManagerArguments(
            "remove-structural",
            "C:/logs-secret",
            "C:/cache",
            "steam",
            "C:/ops/evidence.json",
            "C:/ops/progress.json",
            "bare_metal",
            operationId: operationId);

        Assert.Equal(
            ["remove-structural", "C:/cache", "C:/ops/progress.json", "--evidence-file", "C:/ops/evidence.json", "--progress", "--key-scheme", "bare_metal", "--operation-id", "11111111-2222-3333-4444-555555555555"],
            arguments);
        Assert.DoesNotContain(arguments, argument => argument.Contains("logs-secret", StringComparison.Ordinal));
        Assert.DoesNotContain(arguments, argument => argument.Contains("steam", StringComparison.Ordinal));
        Assert.Throws<ArgumentException>(() => RustProcessHelper.BuildCorruptionManagerArguments(
            "remove-structural", "", "", null, "evidence", "progress", "bare_metal", null, null));
    }

    [Fact]
    public void RustRepeatedMissRemovalCommand_UsesMonolithicKeyScheme()
    {
        var operationId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var arguments = RustProcessHelper.BuildCorruptionManagerArguments(
            "remove",
            "C:/logs",
            "C:/cache",
            "steam",
            "C:/ops/evidence.json",
            "C:/ops/progress.json",
            "monolithic",
            operationId: operationId);

        Assert.Equal(
            ["remove", "--evidence-file", "C:/ops/evidence.json", "--progress", "--key-scheme", "monolithic", "--operation-id", "11111111-2222-3333-4444-555555555555", "--", "C:/logs", "C:/cache", "steam", "C:/ops/progress.json"],
            arguments);
    }

    [Fact]
    public void RemovalEvidence_CarriesTheScanStart()
    {
        var selection = Selection(
            CorruptionDetectionMethod.Structural,
            new StructuralCorruptionEvidence());
        var envelope = new CorruptionRemovalEvidence
        {
            ContractVersion = 4,
            DetectionMethod = CorruptionDetectionMethod.Structural,
            ScanId = selection.ScanId,
            ScanStartedUtc = selection.ScanStartedUtc,
            Datasource = "default"
        };

        var json = JsonSerializer.Serialize(envelope);

        Assert.Contains("\"scan_started_utc\":\"2026-09-26T18:01:00Z\"", json);
    }

    [Fact]
    public void StructuralRemovalEvidence_OmitsThresholdAndKeepsServerDatasource()
    {
        var selection = Selection(
            CorruptionDetectionMethod.Structural,
            new StructuralCorruptionEvidence());
        var stored = selection.CandidatesByDatasource["default"].Single();
        var envelope = new CorruptionRemovalEvidence
        {
            ContractVersion = 4,
            DetectionMethod = CorruptionDetectionMethod.Structural,
            ScanId = selection.ScanId,
            ScanStartedUtc = selection.ScanStartedUtc,
            Threshold = null,
            Datasource = "default",
            Candidates =
            [
                new CorruptionCandidate
                {
                    CandidateId = stored.CandidateId,
                    Datasource = stored.Datasource,
                    Service = stored.Service,
                    ExactPaths = stored.ExactPaths,
                    Evidence = stored.Evidence
                }
            ]
        };

        var json = JsonSerializer.Serialize(envelope);
        Assert.Contains("\"detection_method\":\"structural\"", json);
        Assert.Contains("\"datasource\":\"default\"", json);
        Assert.Contains("\"exact_paths\":[\"C:/cache/exact\"]", json);
        Assert.DoesNotContain("\"threshold\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void MultiDatasourceProgress_IsMonotonicAndRejectsMalformedRustValues()
    {
        var values = new[]
        {
            CorruptionDetectionService.CalculateOverallProgress(0, 2, 0),
            CorruptionDetectionService.CalculateOverallProgress(0, 2, 100),
            CorruptionDetectionService.CalculateOverallProgress(1, 2, 0),
            CorruptionDetectionService.CalculateOverallProgress(1, 2, 100)
        };
        Assert.Equal([0, 50, 50, 100], values);
        Assert.True(values.SequenceEqual(values.Order()));
        Assert.Throws<InvalidDataException>(() =>
            CorruptionDetectionService.CalculateOverallProgress(0, 1, 101));
        Assert.Throws<InvalidDataException>(() =>
            CorruptionDetectionService.CalculateOverallProgress(0, 0, 0));
    }

    [Fact]
    public void StructuralRemovalCompletion_StrictlyValidatesRustOutcome()
    {
        var valid = new Dictionary<string, object?>
        {
            ["detectionMethod"] = "structural",
            ["count"] = 3,
            ["files"] = 1,
            ["alreadyMissing"] = 1,
            ["healed"] = 1,
            ["keyVerificationSkipped"] = 0,
            ["bytesFreed"] = 512L
        };
        var outcome = CacheController.ValidateStructuralRemovalCompletion(valid, 3);
        Assert.Equal(1, outcome.Files);
        Assert.Equal(512, outcome.BytesFreed);

        var unknownField = new Dictionary<string, object?>(valid) { ["logLines"] = 1 };
        Assert.Throws<InvalidDataException>(() =>
            CacheController.ValidateStructuralRemovalCompletion(unknownField, 3));
        var wrongTotal = new Dictionary<string, object?>(valid) { ["count"] = 4 };
        Assert.Throws<InvalidDataException>(() =>
            CacheController.ValidateStructuralRemovalCompletion(wrongTotal, 3));
        var stringlyTyped = new Dictionary<string, object?>(valid) { ["files"] = "1" };
        Assert.Throws<InvalidDataException>(() =>
            CacheController.ValidateStructuralRemovalCompletion(stringlyTyped, 3));
        var skippedKeys = new Dictionary<string, object?>(valid) { ["keyVerificationSkipped"] = 1 };
        Assert.Throws<InvalidDataException>(() =>
            CacheController.ValidateStructuralRemovalCompletion(skippedKeys, 3));
    }

    [Fact]
    public void ExistingRemovalSignalREvents_AreMethodAwareWithoutNewEventNames()
    {
        var payload = new SignalRNotifications.CorruptionRemovalComplete(
            Success: true,
            Service: "steam",
            StageKey: "signalr.corruptionRemove.complete",
            DetectionMethod: "structural");
        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Contains("\"detectionMethod\":\"structural\"", json);
        Assert.Null(typeof(SignalRNotifications).GetNestedType("StructuralCorruptionRemovalComplete"));
    }

    [Fact]
    public void CorruptionCurrentAndHistoryRoutes_AreMethodAwareAndDedicated()
    {
        var cachedMethod = typeof(CacheController)
            .GetMethod(nameof(CacheController.GetCachedCorruptionAsync))!;
        Assert.Equal(
            ["detectionMethod", "cancellationToken"],
            cachedMethod.GetParameters().Select(parameter => parameter.Name));
        Assert.Equal(
            "corruption/cached",
            cachedMethod.GetCustomAttributes(typeof(HttpGetAttribute), inherit: true)
                .Cast<HttpGetAttribute>()
                .Single()
                .Template);

        Assert.Equal(
            "corruption/history",
            RouteTemplate<HttpGetAttribute>(nameof(CacheController.GetCorruptionHistoryAsync)));
        Assert.Equal(
            "corruption/history/{scanId:guid}/services/{service}",
            RouteTemplate<HttpGetAttribute>(nameof(CacheController.GetCorruptionHistoryDetailsAsync)));
        Assert.Equal(
            "corruption/history/{scanId:guid}",
            RouteTemplate<HttpDeleteAttribute>(nameof(CacheController.DeleteCorruptionHistoryAsync)));
    }

    [Fact]
    public void CorruptionHistoryWireContract_IsClosedAndTruthfulAboutScanMode()
    {
        var entry = new CorruptionScanHistoryEntryResponse
        {
            ScanId = Guid.NewGuid(),
            ContractVersion = CorruptionReport.SupportedContractVersion,
            DetectionMethod = "structural",
            ScanMode = null,
            IsCurrent = false,
            CompletedAtUtc = "2026-07-12T00:01:00.0000000Z",
            Settings = new CorruptionScanSettingsResponse
            {
                MinStableAgeSeconds = 60,
                MaxPrefixBytes = 4096
            },
            CorruptionCounts = new Dictionary<string, long> { ["steam"] = 2 },
            DetectionCounts = new Dictionary<string, long> { ["structural"] = 2 },
            Coverage = new CorruptionScanCoverageResponse { FilesChecked = 2 },
            TotalServicesWithCorruption = 1,
            TotalCorruptedChunks = 2
        };

        var json = JsonSerializer.SerializeToElement(
            new CorruptionScanHistoryResponse { Scans = [entry] },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var scan = json.GetProperty("scans").EnumerateArray().Single();

        Assert.Equal("structural", scan.GetProperty("detectionMethod").GetString());
        Assert.Equal(JsonValueKind.Null, scan.GetProperty("scanMode").ValueKind);
        Assert.False(scan.GetProperty("isCurrent").GetBoolean());
        Assert.Equal(2, scan.GetProperty("corruptionCounts").GetProperty("steam").GetInt64());
        Assert.False(scan.TryGetProperty("removalAllowed", out _));
        Assert.False(scan.TryGetProperty("isReadOnly", out _));
    }

    [Fact]
    public void CachedCorruptionWireContract_IncludesPersistedStructuralScanMode()
    {
        var json = JsonSerializer.SerializeToElement(
            new CachedCorruptionResponse
            {
                HasCachedResults = true,
                ScanId = Guid.NewGuid(),
                DetectionMethod = "structural",
                ScanMode = "incremental"
            },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.Equal("structural", json.GetProperty("detectionMethod").GetString());
        Assert.Equal("incremental", json.GetProperty("scanMode").GetString());
    }

    [Fact]
    public void CorruptionRemovalMetadata_CarriesTheExactScanIdentity()
    {
        var scanId = Guid.NewGuid();
        var metadata = new RemovalMetrics
        {
            EntityKey = "steam",
            EntityName = "steam",
            DetectionMethod = CorruptionDetectionMethod.Structural,
            CorruptionScanId = scanId
        };

        Assert.Equal(scanId, metadata.CorruptionScanId);
        Assert.Equal(CorruptionDetectionMethod.Structural, metadata.DetectionMethod);
    }

    [Fact]
    public void SnapshotDeletionGuard_MatchesOnlyTheExactCorruptionRemovalScan()
    {
        var activeScanId = Guid.NewGuid();
        var otherScanId = Guid.NewGuid();
        var operations = new[]
        {
            Operation(
                OperationType.CorruptionRemoval,
                new RemovalMetrics
                {
                    EntityKey = "steam",
                    CorruptionScanId = activeScanId
                }),
            Operation(
                OperationType.CorruptionRemoval,
                new RemovalMetrics
                {
                    EntityKey = "wsus",
                    CorruptionScanId = otherScanId
                }),
            Operation(
                OperationType.ServiceRemoval,
                new RemovalMetrics
                {
                    EntityKey = "steam",
                    CorruptionScanId = activeScanId
                })
        };

        Assert.True(CacheController.HasActiveCorruptionRemovalForScan(operations, activeScanId));
        Assert.True(CacheController.HasActiveCorruptionRemovalForScan(operations, otherScanId));
        Assert.False(CacheController.HasActiveCorruptionRemovalForScan(operations, Guid.NewGuid()));
        Assert.False(CacheController.HasActiveCorruptionRemovalForScan(
            [Operation(OperationType.CorruptionRemoval, new RemovalMetrics { EntityKey = "steam" })],
            activeScanId));
    }

    [Fact]
    public async Task CorruptionRemovalRegistration_FinalRevalidationPrecedesRegistrationUnderSameGate()
    {
        using var mutationGate = new SemaphoreSlim(1, 1);
        var expectedOperationId = Guid.NewGuid();
        var calls = new List<string>();

        var operationId = await CacheController.RevalidateAndRegisterCorruptionRemovalAsync(
            mutationGate,
            () =>
            {
                Assert.False(mutationGate.Wait(0));
                calls.Add("revalidate");
                return Task.CompletedTask;
            },
            () =>
            {
                Assert.False(mutationGate.Wait(0));
                calls.Add("register");
                return expectedOperationId;
            });

        Assert.Equal(expectedOperationId, operationId);
        Assert.Equal(["revalidate", "register"], calls);
        Assert.True(mutationGate.Wait(0));
        mutationGate.Release();
    }

    [Fact]
    public async Task PreparedRemovalCapturesEachRootReceiptPath()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural, datasourceCount: 2);
        var selection = await fixture.Detection.GetRemovalSelectionAsync(fixture.ScanId, "steam");
        var operationId = Guid.NewGuid();
        var build = typeof(CacheController).GetMethod(
            "BuildCorruptionRepair",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var repair = Assert.IsType<OperationRepair>(build.Invoke(
            fixture.Controller,
            [
                operationId,
                DateTime.UtcNow,
                selection,
                fixture.Datasources,
                CacheController.CreateCorruptionRemovalMetadata(selection)
            ]));

        Assert.Equal("steam", repair.Target?.Service);
        Assert.Equal("service", repair.Removal?.EntityKind);
        Assert.Equal(2, repair.Sources.Count);
        Assert.All(repair.Sources, source => Assert.Equal(
            Path.Combine(source.CacheRoot!, $".lancache-repair-{operationId:N}.json"),
            source.ReceiptPath));
    }

    [Theory]
    [InlineData(CorruptionDetectionMethod.Structural, OperationStatus.Completed)]
    [InlineData(CorruptionDetectionMethod.Structural, OperationStatus.Failed)]
    [InlineData(CorruptionDetectionMethod.Structural, OperationStatus.Canceled)]
    [InlineData(CorruptionDetectionMethod.RepeatedMiss, OperationStatus.Completed)]
    [InlineData(CorruptionDetectionMethod.RepeatedMiss, OperationStatus.Failed)]
    [InlineData(CorruptionDetectionMethod.RepeatedMiss, OperationStatus.Canceled)]
    public async Task Core_AwaitsTheWinningContributionAndRejectsItsLaterFailure(
        CorruptionDetectionMethod method, OperationStatus outcome)
    {
        using var fixture = new RemovalRun(method);
        var selection = await fixture.Detection.GetRemovalSelectionAsync(fixture.ScanId, "steam");
        var bulkType = typeof(CacheController).GetNestedType("BulkCorruptionRemovalState", BindingFlags.NonPublic)!;
        var bulk = Activator.CreateInstance(bulkType)!;
        bulkType.GetProperty("ServiceCount")!.SetValue(bulk, 2);
        bulkType.GetField("ServiceIndex")!.SetValue(bulk, 1);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Guid operationId = default;
        Action<Guid> registered = id =>
        {
            operationId = id;
            var operation = fixture.Tracker.GetOperation(id)!;
            var emit = operation.OnTerminalEmit!;
            operation.OnTerminalEmit = async terminal =>
            {
                reached.TrySetResult();
                await release.Task;
                await emit(terminal);
            };
            if (outcome == OperationStatus.Canceled) fixture.Tracker.ForceKillOperation(id);
            fixture.Tracker.CompleteOperation(id, outcome == OperationStatus.Completed,
                error: outcome == OperationStatus.Failed ? "external failure" : null,
                canceled: outcome == OperationStatus.Canceled);
        };
        var core = typeof(CacheController).GetMethod("RunCorruptionRemovalCoreAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var run = (Task<bool>)core.Invoke(fixture.Controller, [selection, fixture.Datasources, registered, bulk])!;
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(run.IsCompleted);
        Assert.Equal(0, bulkType.GetField("SucceededServices")!.GetValue(bulk));
        Assert.Equal(0, bulkType.GetField("FailedServices")!.GetValue(bulk));
        release.TrySetResult();
        if (outcome == OperationStatus.Canceled)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
        else
            Assert.Equal(outcome == OperationStatus.Completed, await run.WaitAsync(TimeSpan.FromSeconds(10)));

        fixture.Tracker.CompleteOperation(operationId, true);
        Assert.Equal(outcome, fixture.Tracker.GetOperation(operationId)!.Status);
        Assert.Equal(outcome == OperationStatus.Completed ? 1 : 0, bulkType.GetField("SucceededServices")!.GetValue(bulk));
        Assert.Equal(outcome == OperationStatus.Failed ? 1 : 0, bulkType.GetField("FailedServices")!.GetValue(bulk));
        Assert.Equal(outcome == OperationStatus.Canceled, bulkType.GetField("Canceled")!.GetValue(bulk));
        Assert.Equal(operationId, bulkType.GetField("LastOperationId")!.GetValue(bulk));
        Assert.Empty(fixture.Messages.Completions);
    }

    [Theory]
    [InlineData(CorruptionDetectionMethod.Structural, OperationStatus.Completed)]
    [InlineData(CorruptionDetectionMethod.Structural, OperationStatus.Failed)]
    [InlineData(CorruptionDetectionMethod.Structural, OperationStatus.Canceled)]
    [InlineData(CorruptionDetectionMethod.RepeatedMiss, OperationStatus.Completed)]
    [InlineData(CorruptionDetectionMethod.RepeatedMiss, OperationStatus.Failed)]
    [InlineData(CorruptionDetectionMethod.RepeatedMiss, OperationStatus.Canceled)]
    public async Task AllServices_EmitsOneCapturedAggregateFromWinningOutcomes(
        CorruptionDetectionMethod method, OperationStatus outcome)
    {
        using var fixture = new RemovalRun(method);
        fixture.Messages.OnStarted = id =>
        {
            if (outcome == OperationStatus.Canceled) fixture.Tracker.ForceKillOperation(id);
            fixture.Tracker.CompleteOperation(id, outcome == OperationStatus.Completed,
                error: outcome == OperationStatus.Failed ? "external failure" : null,
                canceled: outcome == OperationStatus.Canceled);
        };
        var startedId = RequireImmediateRemoval(await fixture.Controller.RemoveAllCorruptedChunksAsync(CancellationToken.None, fixture.ScanId));
        var aggregate = await fixture.Messages.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(startedId, fixture.Messages.Started.First());
        Assert.Equal("all", aggregate.Service);
        Assert.Equal(method.ToWireString(), aggregate.DetectionMethod);
        Assert.Equal(outcome == OperationStatus.Completed, aggregate.Success);
        Assert.Equal(outcome == OperationStatus.Canceled, aggregate.Canceled);
        Assert.Equal(fixture.Messages.Started.Last(), aggregate.OperationId);
        Assert.Equal(outcome == OperationStatus.Canceled ? 1 : 2, fixture.Messages.Started.Count);
        Assert.Single(fixture.Messages.Completions);
        var savedContext = JsonSerializer.Serialize(aggregate.Context);
        var next = fixture.Tracker.RegisterOperation(OperationType.CorruptionRemoval, "next", new CancellationTokenSource());
        fixture.Messages.Resume.TrySetResult();
        Assert.Equal(savedContext, JsonSerializer.Serialize(aggregate.Context));
        Assert.NotEqual(next, aggregate.OperationId);
        Assert.False(fixture.Tracker.GetOperation(next)!.Status.IsTerminal());
        fixture.Tracker.CompleteOperation(next, false, canceled: true);
    }

    [Theory]
    [InlineData(CorruptionDetectionMethod.Structural)]
    [InlineData(CorruptionDetectionMethod.RepeatedMiss)]
    public async Task AllServices_XThatTheCurrentServiceOutlivesStopsTheRemainingServicesAsync(CorruptionDetectionMethod method)
    {
        using var fixture = new RemovalRun(method);
        // X, then the service ends green: its last steps ignore the token (the nginx reopen at the end of a removal).
        fixture.Messages.OnStarted = id =>
        {
            if (fixture.Messages.Started.Count == 1)
            {
                fixture.Tracker.CancelOperation(id);
                fixture.Tracker.CompleteOperation(id, success: true);
            }
        };
        var startedId = RequireImmediateRemoval(await fixture.Controller.RemoveAllCorruptedChunksAsync(CancellationToken.None, fixture.ScanId));
        var aggregate = await fixture.Messages.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(aggregate.Canceled);
        Assert.Equal(startedId, Assert.Single(fixture.Messages.Started));
        fixture.Messages.Resume.TrySetResult();
    }

    [Theory]
    [InlineData(CorruptionDetectionMethod.Structural)]
    [InlineData(CorruptionDetectionMethod.RepeatedMiss)]
    public async Task AllServices_XThatTheCurrentServiceFailsAfterStopsTheRemainingServicesAsync(CorruptionDetectionMethod method)
    {
        using var fixture = new RemovalRun(method);
        // X, then the service ends red (a failed nginx reopen): Remove all stops, and the red card keeps the failures summary.
        fixture.Messages.OnStarted = id =>
        {
            if (fixture.Messages.Started.Count == 1)
            {
                fixture.Tracker.CancelOperation(id);
                fixture.Tracker.CompleteOperation(id, success: false, error: "Could not reopen nginx", canceled: false);
            }
        };
        var startedId = RequireImmediateRemoval(await fixture.Controller.RemoveAllCorruptedChunksAsync(CancellationToken.None, fixture.ScanId));
        var aggregate = await fixture.Messages.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(startedId, Assert.Single(fixture.Messages.Started));
        Assert.False(aggregate.Canceled);
        Assert.False(aggregate.Success);
        Assert.Equal(method == CorruptionDetectionMethod.Structural
            ? "signalr.corruptionRemove.allStoppedWithFailuresStructural"
            : "signalr.corruptionRemove.allStoppedWithFailures", aggregate.StageKey);
        Assert.Equal(1, aggregate.Context!["failedCount"]);
        Assert.Equal(1, aggregate.Context!["completedCount"]);
        Assert.Equal(2, aggregate.Context!["serviceCount"]);
        Assert.Single(fixture.Messages.Started);
        fixture.Messages.Resume.TrySetResult();
    }

    [Fact]
    public async Task AllServices_HoldTheCheckBetweenServicesAndUntilTheRunEndsAsync()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural);
        var registrationGate = (SemaphoreSlim)typeof(CacheController)
            .GetField("_corruptionSnapshotMutationGate", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var firstStarted = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Messages.OnStarted = id =>
        {
            // The next service registers under this gate, so holding it keeps the run between its services.
            if (fixture.Messages.Started.Count == 1)
            {
                registrationGate.Wait();
                firstStarted.TrySetResult(id);
            }
            fixture.Tracker.CompleteOperation(id, success: true);
        };
        var startedId = RequireImmediateRemoval(await fixture.Controller.RemoveAllCorruptedChunksAsync(CancellationToken.None, fixture.ScanId));
        var firstStep = await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(startedId, firstStep);
        OperationConflictResponse? betweenServices;
        try
        {
            await fixture.WaitForCompletedRepairAsync(firstStep);
            betweenServices = await fixture.Checker.CheckAsync(
                OperationType.UnmappedFileRemoval, ConflictScope.Bulk(), CancellationToken.None);
        }
        finally
        {
            registrationGate.Release();
        }
        await fixture.Messages.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var lastStep = fixture.Messages.Started.Last();
        await fixture.WaitForCompletedRepairAsync(lastStep);
        var whileSummarizing = await fixture.Checker.CheckAsync(
            OperationType.UnmappedFileRemoval, ConflictScope.Bulk(), CancellationToken.None);
        fixture.Messages.Resume.TrySetResult();

        // A pending repair would answer with the same id, so the scope proves the hold answered.
        Assert.Equal(firstStep, betweenServices?.ActiveOperationId);
        Assert.StartsWith("service:", betweenServices?.ActiveOperationScope);
        Assert.Equal(lastStep, whileSummarizing?.ActiveOperationId);
        Assert.StartsWith("service:", whileSummarizing?.ActiveOperationScope);
        Assert.True(await HoldReleasedAsync(fixture.Checker));
    }

    [Theory]
    [InlineData(OperationStatus.Failed, false)]
    [InlineData(OperationStatus.Canceled, false)]
    [InlineData(OperationStatus.Completed, true)]
    public async Task AllServices_ReleaseTheHoldWhenTheRunFailsStopsOrThrowsAsync(OperationStatus outcome, bool summaryThrows)
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural);
        fixture.Messages.OnStarted = id =>
        {
            if (outcome == OperationStatus.Canceled) fixture.Tracker.ForceKillOperation(id);
            fixture.Tracker.CompleteOperation(id, outcome == OperationStatus.Completed,
                error: outcome == OperationStatus.Failed ? "external failure" : null,
                canceled: outcome == OperationStatus.Canceled);
        };
        var startedId = RequireImmediateRemoval(await fixture.Controller.RemoveAllCorruptedChunksAsync(CancellationToken.None, fixture.ScanId));
        await fixture.Messages.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(startedId, fixture.Messages.Started.First());
        var whileSummarizing = await fixture.Checker.CheckAsync(
            OperationType.CacheFileCount, ConflictScope.Service("steam"), CancellationToken.None);
        if (summaryThrows) fixture.Messages.Resume.TrySetException(new IOException("summary not sent"));
        else fixture.Messages.Resume.TrySetResult();

        Assert.Equal(fixture.Messages.Started.Last(), whileSummarizing?.ActiveOperationId);
        Assert.True(await HoldReleasedAsync(fixture.Checker));
    }

    [Fact]
    public async Task AllServices_ParkAgainOnAServiceStillBusyWhenTheFirstBlockerEndsAsync()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural);
        var blockers = new[] { "steam", "epicgames" }.ToDictionary(
            service => service,
            service => fixture.Tracker.RegisterOperation(
                OperationType.ServiceRemoval,
                $"ServiceRemoval: {service}",
                new CancellationTokenSource(),
                new RemovalMetrics { EntityKind = "service", EntityKey = service, EntityName = service }));
        OperationConflictResponse? otherServiceDuringStep = null;
        fixture.Messages.OnStarted = id =>
        {
            if (fixture.Messages.Started.Count == 1)
            {
                // A request for the service the run has not reached yet, arriving after the run's own check.
                var stepService = ((RemovalMetrics)fixture.Tracker.GetOperation(id)!.Metadata!).Service;
                otherServiceDuringStep = fixture.Checker.CheckAsync(
                    OperationType.ServiceRemoval,
                    ConflictScope.Service(blockers.Keys.Single(service => service != stepService)),
                    CancellationToken.None).GetAwaiter().GetResult();
            }
            fixture.Tracker.CompleteOperation(id, success: true);
        };

        var response = (OperationStartResponse)((AcceptedResult)await fixture.Controller.RemoveAllCorruptedChunksAsync(
            CancellationToken.None, fixture.ScanId)).Value!;
        var waitingId = response.OperationId;
        var firstBlocked = blockers.Single(blocker =>
            fixture.Tracker.GetOperation(waitingId)!.BlockedByName == $"ServiceRemoval: {blocker.Key}");
        var later = blockers.Single(blocker => blocker.Key != firstBlocked.Key);
        fixture.Tracker.CompleteOperation(firstBlocked.Value, success: true);

        var waiting = await OperationConflictCheckerTests.WaitForBlockerAsync(
            fixture.Tracker, waitingId, $"ServiceRemoval: {later.Key}");
        Assert.Equal(OperationStatus.Queued, waiting.Status);
        Assert.Empty(fixture.Messages.Started);
        fixture.Tracker.CompleteOperation(later.Value, success: true);
        var aggregate = await fixture.Messages.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        fixture.Messages.Resume.TrySetResult();

        Assert.True(aggregate.Success);
        Assert.Equal(2, fixture.Messages.Started.Count);
        Assert.Equal("errors.conflict.serviceWideActive", otherServiceDuringStep?.StageKey);
    }

    [Fact]
    public async Task AllServices_StartedFromTheQueue_NamesItsFirstStepOnTheNextWaitingCardAsync()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural);
        var registrationGate = CorruptionSnapshotGate();
        var blocker = OperationConflictCheckerTests.RegisterServiceRemoval(fixture.Tracker, "steam");
        var firstStep = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishSteps = new ManualResetEventSlim();
        fixture.Messages.OnStarted = id =>
        {
            firstStep.TrySetResult(id);
            finishSteps.Wait();
            fixture.Tracker.CompleteOperation(id, success: true);
        };
        var removeAll = (OperationStartResponse)((AcceptedResult)await fixture.Controller.RemoveAllCorruptedChunksAsync(
            CancellationToken.None, fixture.ScanId)).Value!;
        var unmapped = await EnqueueUnmappedRemovalAsync(fixture);
        await OperationConflictCheckerTests.WaitForBlockerAsync(fixture.Tracker, unmapped, "Service removal: steam");

        // The first step registers under this gate, so a pass that does not wait for it checks the next card first.
        await registrationGate.WaitAsync();
        fixture.Tracker.CompleteOperation(blocker, success: true);
        await WaitForHoldAsync(fixture.Checker);
        await Task.Delay(300);
        registrationGate.Release();
        var step = await firstStep.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var named = await OperationConflictCheckerTests.WaitForBlockerAsync(
            fixture.Tracker, unmapped, fixture.Tracker.GetOperation(step)!.Name);
        var statusWhenNamed = named.Status;
        finishSteps.Set();
        fixture.Tracker.CancelOperation(unmapped);
        await fixture.Messages.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(OperationStartStatus.Queued, removeAll.Status);
        Assert.Equal(OperationStatus.Queued, statusWhenNamed);
    }

    [Fact]
    public async Task AllServices_NameEachNewStepOnARequestParkedBehindTheRunAsync()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural);
        var registrationGate = CorruptionSnapshotGate();
        var steps = Channel.CreateUnbounded<Guid>();
        var finishFirst = new ManualResetEventSlim();
        var finishSecond = new ManualResetEventSlim();
        fixture.Messages.OnStarted = id =>
        {
            steps.Writer.TryWrite(id);
            if (fixture.Messages.Started.Count == 1)
            {
                finishFirst.Wait();
                // The next service registers under this gate, so holding it keeps the run between its services.
                registrationGate.Wait();
            }
            else
            {
                finishSecond.Wait();
            }
            fixture.Tracker.CompleteOperation(id, success: true);
        };
        var startedId = RequireImmediateRemoval(await fixture.Controller.RemoveAllCorruptedChunksAsync(CancellationToken.None, fixture.ScanId));
        var first = await steps.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(startedId, first);
        var unmapped = await EnqueueUnmappedRemovalAsync(fixture);
        await OperationConflictCheckerTests.WaitForBlockerAsync(fixture.Tracker, unmapped, fixture.Tracker.GetOperation(first)!.Name);

        finishFirst.Set();
        await fixture.WaitForCompletedRepairAsync(first);
        // The passes the first step's end started finish while the next service cannot register.
        await Task.Delay(300);
        registrationGate.Release();
        var second = await steps.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        var named = await OperationConflictCheckerTests.WaitForBlockerAsync(
            fixture.Tracker, unmapped, fixture.Tracker.GetOperation(second)!.Name);
        finishSecond.Set();
        fixture.Tracker.CancelOperation(unmapped);
        await fixture.Messages.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.NotEqual(fixture.Tracker.GetOperation(first)!.Name, named.BlockedByName);
    }

    [Fact]
    public async Task AllServices_ACancelWhileTheQueueStartsTheRunStopsTheRunAsync()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural);
        var registrationGate = CorruptionSnapshotGate();
        var blocker = OperationConflictCheckerTests.RegisterServiceRemoval(fixture.Tracker, "steam");
        fixture.Messages.OnStarted = id => fixture.Tracker.CompleteOperation(id, success: true);
        var removeAll = (OperationStartResponse)((AcceptedResult)await fixture.Controller.RemoveAllCorruptedChunksAsync(
            CancellationToken.None, fixture.ScanId)).Value!;
        // The queue links the waiting card to the first service only once that service has ended, so the cancel it
        // forwards always lands on an ended service.
        var holding = DispatchProxy.Create<IUnifiedOperationTracker, HeldHandoff>();
        var handoff = (HeldHandoff)(object)holding;
        handoff.Inner = fixture.Tracker;
        typeof(OperationWaitlistService).GetField("_tracker", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(fixture.Queue, holding);

        await registrationGate.WaitAsync();
        fixture.Tracker.CompleteOperation(blocker, success: true);
        await WaitForHoldAsync(fixture.Checker);
        // X on the waiting card while the start waits for its first service to register.
        fixture.Tracker.CancelOperation(removeAll.OperationId);
        registrationGate.Release();
        var aggregate = await fixture.Messages.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        fixture.Messages.Resume.TrySetResult();
        var wait = await handoff.Held.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(OperationStartStatus.Queued, removeAll.Status);
        Assert.True(aggregate.Canceled);
        Assert.Empty(fixture.Messages.Started);
        Assert.True(wait < TimeSpan.FromSeconds(5), $"RecordHandoff hold waited {wait}");
        Assert.True(await HoldReleasedAsync(fixture.Checker));
        Assert.False(RunKeepsScan(fixture.ScanId));
    }

    [Fact]
    public async Task AllServices_ACancelAfterTheFirstStepRegistersBeforeTheHandoffStopsTheRunAsync()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural);
        var blocker = OperationConflictCheckerTests.RegisterServiceRemoval(fixture.Tracker, "steam");
        var removeAll = (OperationStartResponse)((AcceptedResult)await fixture.Controller.RemoveAllCorruptedChunksAsync(
            CancellationToken.None, fixture.ScanId)).Value!;
        fixture.Messages.OnStarted = id =>
        {
            if (fixture.Messages.Started.Count == 1)
            {
                // X on the waiting card after the first service registered and before the queue linked the card to it.
                fixture.Tracker.CancelOperation(removeAll.OperationId);
            }
            fixture.Tracker.CompleteOperation(id, success: true);
        };
        var holding = DispatchProxy.Create<IUnifiedOperationTracker, HeldHandoff>();
        var handoff = (HeldHandoff)(object)holding;
        handoff.Inner = fixture.Tracker;
        typeof(OperationWaitlistService).GetField("_tracker", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(fixture.Queue, holding);

        fixture.Tracker.CompleteOperation(blocker, success: true);
        var aggregate = await fixture.Messages.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        fixture.Messages.Resume.TrySetResult();
        var wait = await handoff.Held.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(OperationStartStatus.Queued, removeAll.Status);
        Assert.True(aggregate.Canceled);
        Assert.Single(fixture.Messages.Started);
        Assert.True(wait < TimeSpan.FromSeconds(5), $"RecordHandoff hold waited {wait}");
        Assert.True(await HoldReleasedAsync(fixture.Checker));
        Assert.False(RunKeepsScan(fixture.ScanId));
    }

    [Fact]
    public async Task AllServices_ACancelOnAnEndedServiceStopsTheNextServiceAsync()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural);
        var firstStep = Guid.Empty;
        var lateCancel = new TaskCompletionSource<OperationCancelResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Messages.OnStarted = id =>
        {
            if (fixture.Messages.Started.Count == 1)
            {
                firstStep = id;
            }
            else
            {
                // X on the first service's card, received after that service ended and the next one registered.
                lateCancel.TrySetResult(fixture.Tracker.CancelOperation(firstStep));
            }
            fixture.Tracker.CompleteOperation(id, success: true);
        };

        RequireImmediateRemoval(await fixture.Controller.RemoveAllCorruptedChunksAsync(CancellationToken.None, fixture.ScanId));
        var aggregate = await fixture.Messages.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        fixture.Messages.Resume.TrySetResult();

        Assert.Equal(OperationCancelResult.Requested, await lateCancel.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(aggregate.Canceled);
        Assert.Equal(2, fixture.Messages.Started.Count);
        Assert.True(await HoldReleasedAsync(fixture.Checker));
        Assert.False(RunKeepsScan(fixture.ScanId));
    }

    [Fact]
    public async Task AllServices_ACancelBetweenTwoServicesStopsTheNextServiceAsync()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural);
        var registrationGate = CorruptionSnapshotGate();
        var lateCancel = new TaskCompletionSource<OperationCancelResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Messages.OnStarted = id =>
        {
            if (fixture.Messages.Started.Count == 1)
            {
                // The next service registers under this gate, so holding it keeps the run between its services.
                registrationGate.Wait();
                fixture.Tracker.CompleteOperation(id, success: true);
                // X on the first service's card, received after it ended and before the next service registered.
                lateCancel.TrySetResult(fixture.Tracker.CancelOperation(id));
                registrationGate.Release();
            }
            else
            {
                fixture.Tracker.CompleteOperation(id, success: true);
            }
        };

        RequireImmediateRemoval(await fixture.Controller.RemoveAllCorruptedChunksAsync(CancellationToken.None, fixture.ScanId));
        var aggregate = await fixture.Messages.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        fixture.Messages.Resume.TrySetResult();

        Assert.Equal(OperationCancelResult.KeptForNextStep, await lateCancel.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(aggregate.Canceled);
        Assert.Single(fixture.Messages.Started);
        Assert.True(await HoldReleasedAsync(fixture.Checker));
        Assert.False(RunKeepsScan(fixture.ScanId));
    }

    [Fact]
    public void ALateCancelOnAnOperationWithNoNextStepStillAnswersAlreadyFinished()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural);
        var removal = OperationConflictCheckerTests.RegisterServiceRemoval(fixture.Tracker, "steam");
        fixture.Tracker.CompleteOperation(removal, success: true);

        Assert.Equal(OperationCancelResult.AlreadyFinished, fixture.Tracker.CancelOperation(removal));
        var ended = fixture.Tracker.GetOperation(removal)!;
        Assert.Equal(OperationStatus.Completed, ended.Status);
        Assert.False(ended.Canceled);
    }

    [Fact]
    public async Task AllServices_AFailedServiceClosedAfterTheLastServiceIsReapedAsync()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural);
        var failedId = Guid.Empty;
        var lastId = Guid.Empty;
        fixture.Messages.OnStarted = id =>
        {
            if (fixture.Messages.Started.Count == 1)
            {
                failedId = id;
                fixture.Tracker.CompleteOperation(id, success: false, error: "the disk went away");
            }
            else
            {
                lastId = id;
                fixture.Tracker.CompleteOperation(id, success: true);
            }
        };

        RequireImmediateRemoval(await fixture.Controller.RemoveAllCorruptedChunksAsync(CancellationToken.None, fixture.ScanId));
        await fixture.Messages.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        fixture.Messages.Resume.TrySetResult();
        Assert.True(await HoldReleasedAsync(fixture.Checker));
        // A row is reaped only once its repair has ended.
        var repaired = false;
        for (var attempt = 0; attempt < 400 && !repaired; attempt++)
        {
            repaired = fixture.Tracker.GetOperation(failedId)?.Repairing == false
                && fixture.Tracker.GetOperation(lastId)?.Repairing == false;
            if (!repaired)
            {
                await Task.Delay(25);
            }
        }
        Assert.True(repaired);

        // The last card closes first, so its reap removes the link the failed service handed to it.
        Assert.True(fixture.Tracker.CloseRun(lastId));
        Assert.Null(fixture.Tracker.GetOperation(lastId));
        Assert.True(fixture.Tracker.CloseRun(failedId));
        Assert.Null(fixture.Tracker.GetOperation(failedId));
    }

    [Fact]
    public async Task AllServices_ASecondRequestJoinsTheWaitingRunWhereverItParkedAsync()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural);
        var blockers = new[] { "steam", "epicgames" }.ToDictionary(
            service => service,
            service => OperationConflictCheckerTests.RegisterServiceRemoval(fixture.Tracker, service));
        var first = (OperationStartResponse)((AcceptedResult)await fixture.Controller.RemoveAllCorruptedChunksAsync(
            CancellationToken.None, fixture.ScanId)).Value!;
        var firstBlocked = blockers.Single(blocker =>
            fixture.Tracker.GetOperation(first.OperationId)!.BlockedByName == $"Service removal: {blocker.Key}");
        var later = blockers.Single(blocker => blocker.Key != firstBlocked.Key);
        fixture.Tracker.CompleteOperation(firstBlocked.Value, success: true);
        await OperationConflictCheckerTests.WaitForBlockerAsync(fixture.Tracker, first.OperationId, $"Service removal: {later.Key}");

        // The service the first request left is busy again, so the next request parks on it.
        OperationConflictCheckerTests.RegisterServiceRemoval(fixture.Tracker, firstBlocked.Key);
        var second = (OperationStartResponse)((AcceptedResult)await fixture.Controller.RemoveAllCorruptedChunksAsync(
            CancellationToken.None, fixture.ScanId)).Value!;
        var oneService = (OperationStartResponse)((AcceptedResult)await fixture.Controller.RemoveAllCorruptedChunksAsync(
            CancellationToken.None, fixture.ScanId, firstBlocked.Key)).Value!;
        // With the first request gone, a request for every service parks on the service the one-service request
        // waits on, and must not join it.
        fixture.Tracker.CancelOperation(first.OperationId);
        await OperationConflictCheckerTests.WaitForStatusAsync(fixture.Tracker, first.OperationId, OperationStatus.Canceled);
        var everyService = (OperationStartResponse)((AcceptedResult)await fixture.Controller.RemoveAllCorruptedChunksAsync(
            CancellationToken.None, fixture.ScanId)).Value!;
        fixture.Tracker.CancelOperation(oneService.OperationId);
        fixture.Tracker.CancelOperation(everyService.OperationId);

        Assert.Equal(first.OperationId, second.OperationId);
        Assert.Equal(OperationStartStatus.Queued, second.Status);
        Assert.Equal(OperationStartStatus.Queued, oneService.Status);
        Assert.NotEqual(first.OperationId, oneService.OperationId);
        Assert.Equal(OperationStartStatus.Queued, everyService.Status);
        Assert.NotEqual(OperationStartStatus.AlreadyRunning, everyService.Status);
        Assert.NotEqual(oneService.OperationId, everyService.OperationId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AllServices_ARequestSentDuringARunRemovesOnlyWhatIsLeftAsync(bool everythingRemoved)
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural);
        var firstRunStep = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishFirstRun = new ManualResetEventSlim();
        fixture.Messages.OnStarted = id =>
        {
            firstRunStep.TrySetResult(id);
            finishFirstRun.Wait();
            fixture.Tracker.CompleteOperation(id, success: true);
        };
        var startedId = RequireImmediateRemoval(await fixture.Controller.RemoveAllCorruptedChunksAsync(CancellationToken.None, fixture.ScanId, "steam"));
        var step = await firstRunStep.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(startedId, step);
        // The first run holds steam until its summary is sent, so this request parks behind it.
        var second = (OperationStartResponse)((AcceptedResult)await fixture.Controller.RemoveAllCorruptedChunksAsync(
            CancellationToken.None, fixture.ScanId)).Value!;
        finishFirstRun.Set();
        await fixture.Messages.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await fixture.WaitForCompletedRepairAsync(step);
        // What the first run removed, and with everythingRemoved what a single-service removal took meanwhile.
        await fixture.Detection.ApplyRemovalSuccessAsync(fixture.ScanId,
            everythingRemoved ? ["default:steam", "default:epicgames"] : ["default:steam"]);
        fixture.Messages.Resume.TrySetResult();

        if (everythingRemoved)
        {
            await OperationConflictCheckerTests.WaitForStatusAsync(fixture.Tracker, second.OperationId, OperationStatus.Skipped);
            Assert.Equal(ScheduledRunReporter.NothingToDoStageKey, fixture.Tracker.GetOperation(second.OperationId)!.Message);
            Assert.Single(fixture.Messages.Started);
        }
        else
        {
            await OperationConflictCheckerTests.WaitForStatusAsync(fixture.Tracker, second.OperationId, OperationStatus.Completed);
            for (var attempt = 0; attempt < 400 && fixture.Messages.Completions.Count < 2; attempt++) await Task.Delay(25);
            Assert.Equal(2, fixture.Messages.Completions.Count);
            Assert.Equal(1, fixture.Messages.Completions.Last().Context!["serviceCount"]);
            Assert.Equal("Corruption removal: epicgames", fixture.Tracker.GetOperation(fixture.Messages.Started.Last())!.Name);
        }
        Assert.Equal(OperationStartStatus.Queued, second.Status);
    }

    // Two tabs remove one service's corruption at the same moment. One removal runs and the other waits
    // behind it, so the same chunks are not deleted twice.
    [Fact]
    public async Task TwoRemovalsForOneServiceSentTogetherStartOnce()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural, secondCallerBarrier: true);
        var runStarted = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishRun = new ManualResetEventSlim();
        fixture.Messages.OnStarted = id =>
        {
            runStarted.TrySetResult(id);
            finishRun.Wait();
            fixture.Tracker.CompleteOperation(id, success: true);
        };
        try
        {
            var answers = await Task.WhenAll(
                fixture.Controller.RemoveCorruptedChunksAsync("steam", CancellationToken.None, fixture.ScanId),
                fixture.Controller.RemoveCorruptedChunksAsync("steam", CancellationToken.None, fixture.ScanId));
            var started = await runStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

            fixture.Tracker.CancelOperation(AssertStartedOnce(fixture.Tracker, answers, OperationType.CorruptionRemoval));
            // The run goes on writing after its operation ends, so it finishes before the fixture deletes the folder.
            finishRun.Set();
            await fixture.WaitForCompletedRepairAsync(started);
        }
        finally
        {
            finishRun.Set();
            fixture.Messages.Resume.TrySetResult();
        }
    }

    // A one-service removal and Remove all for that service land together. Whichever is first runs; the
    // other waits instead of deleting the same chunks beside it.
    [Fact]
    public async Task OneServiceAndRemoveAllSentTogetherStartOnce()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural, secondCallerBarrier: true);
        var runStarted = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishRun = new ManualResetEventSlim();
        fixture.Messages.OnStarted = id =>
        {
            runStarted.TrySetResult(id);
            finishRun.Wait();
            fixture.Tracker.CompleteOperation(id, success: true);
        };
        try
        {
            var answers = await Task.WhenAll(
                fixture.Controller.RemoveCorruptedChunksAsync("steam", CancellationToken.None, fixture.ScanId),
                fixture.Controller.RemoveAllCorruptedChunksAsync(CancellationToken.None, fixture.ScanId, "steam"));
            var started = await runStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

            fixture.Tracker.CancelOperation(AssertStartedOnce(fixture.Tracker, answers, OperationType.CorruptionRemoval));
            // The run goes on writing after its operation ends, so it finishes before the fixture deletes the folder.
            finishRun.Set();
            await fixture.WaitForCompletedRepairAsync(started);
        }
        finally
        {
            finishRun.Set();
            fixture.Messages.Resume.TrySetResult();
        }
    }

    // Counted by status: a first run that already ended beside a promoted second one is also two rows
    // that are not waiting.
    internal static Guid AssertStartedOnce(UnifiedOperationTracker tracker, IActionResult[] answers, OperationType type)
    {
        Assert.Single(tracker.GetActiveOperations(type),
            operation => operation.Status == OperationStatus.Running);
        var waiting = Assert.Single(tracker.GetWaitingOperations(),
            operation => operation.Type == type);
        var parked = Assert.Single(answers
            .Select(answer => Assert.IsType<AcceptedResult>(answer).Value)
            .OfType<OperationStartResponse>());
        Assert.Equal(OperationStartStatus.Queued, parked.Status);
        Assert.Equal(waiting.Id, parked.OperationId);
        return waiting.Id;
    }

    // A removal that waited behind a run which removed every candidate has nothing left to do: its card
    // ends skipped, as Remove all's does, not failed.
    [Fact]
    public async Task ParkedRemovalEndsSkippedWhenTheFirstRemovedEverything()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural);
        var runStarted = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishRun = new ManualResetEventSlim();
        fixture.Messages.OnStarted = id =>
        {
            runStarted.TrySetResult(id);
            finishRun.Wait();
            fixture.Tracker.CompleteOperation(id, success: true);
        };
        try
        {
            var first = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(
                await fixture.Controller.RemoveCorruptedChunksAsync("steam", CancellationToken.None, fixture.ScanId)).Value);
            Assert.Equal(first.OperationId, await runStarted.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            var second = Assert.IsType<OperationStartResponse>(Assert.IsType<AcceptedResult>(
                await fixture.Controller.RemoveCorruptedChunksAsync("steam", CancellationToken.None, fixture.ScanId)).Value);
            Assert.Equal(OperationStartStatus.Queued, second.Status);
            // What the first run removed: every steam candidate.
            await fixture.Detection.ApplyRemovalSuccessAsync(fixture.ScanId, ["default:steam"]);
            finishRun.Set();
            fixture.Messages.Resume.TrySetResult();

            await OperationConflictCheckerTests.WaitForStatusAsync(fixture.Tracker, second.OperationId, OperationStatus.Skipped);
            Assert.Equal(ScheduledRunReporter.NothingToDoStageKey, fixture.Tracker.GetOperation(second.OperationId)!.Message);
            Assert.Single(fixture.Messages.Started);
        }
        finally
        {
            finishRun.Set();
            fixture.Messages.Resume.TrySetResult();
        }
    }

    // A request for a service whose removal already waits joins that waiting card, and the card removes every
    // candidate the scan found for the service.
    [Fact]
    public async Task ARequestJoinedToAParkedRemovalHasItsCandidatesRemoved()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural, datasourceCount: 2);
        var finishRun = new ManualResetEventSlim();
        var secondStarted = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = 0;
        fixture.Messages.OnStarted = id =>
        {
            if (Interlocked.Increment(ref starts) == 2) secondStarted.TrySetResult(id);
            finishRun.Wait();
            fixture.Tracker.CompleteOperation(id, success: true);
        };
        try
        {
            var first = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(
                await fixture.Controller.RemoveCorruptedChunksAsync("steam", CancellationToken.None, fixture.ScanId)).Value);
            var parked = Assert.IsType<OperationStartResponse>(Assert.IsType<AcceptedResult>(
                await fixture.Controller.RemoveCorruptedChunksAsync("steam", CancellationToken.None, fixture.ScanId)).Value);
            Assert.Equal(OperationStartStatus.Queued, parked.Status);
            var joined = Assert.IsType<OperationStartResponse>(Assert.IsType<AcceptedResult>(
                await fixture.Controller.RemoveCorruptedChunksAsync("steam", CancellationToken.None, fixture.ScanId)).Value);
            Assert.Equal(OperationStartStatus.Queued, joined.Status);
            Assert.Equal(parked.OperationId, joined.OperationId);
            finishRun.Set();
            fixture.Messages.Resume.TrySetResult();

            var promoted = await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var repair = Assert.Single(fixture.State.LoadOperationRepairs(), stored => stored.Id == promoted);
            Assert.Equal(["default", "secondary"], repair.Sources.Select(source => source.Datasource).Order(StringComparer.Ordinal));
            Assert.Equal(2, fixture.Messages.Started.Count);
            await fixture.WaitForCompletedRepairAsync(first.OperationId!.Value);
            await fixture.WaitForCompletedRepairAsync(promoted);
        }
        finally
        {
            finishRun.Set();
            fixture.Messages.Resume.TrySetResult();
        }
    }

    // A request on a newer scan that joins a removal parked on the older scan moves the card to the newer scan, so
    // the card does not fail on the scan the newer one replaced.
    [Fact]
    public async Task ARequestOnANewerScanJoinedToAParkedRemovalMovesItToTheNewerScan()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural, datasourceCount: 2);
        var finishRun = new ManualResetEventSlim();
        var secondStarted = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = 0;
        fixture.Messages.OnStarted = id =>
        {
            if (Interlocked.Increment(ref starts) == 2) secondStarted.TrySetResult(id);
            finishRun.Wait();
            fixture.Tracker.CompleteOperation(id, success: true);
        };
        try
        {
            var first = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(
                await fixture.Controller.RemoveCorruptedChunksAsync("steam", CancellationToken.None, fixture.ScanId)).Value);
            var parked = Assert.IsType<OperationStartResponse>(Assert.IsType<AcceptedResult>(
                await fixture.Controller.RemoveCorruptedChunksAsync("steam", CancellationToken.None, fixture.ScanId)).Value);
            Assert.Equal(OperationStartStatus.Queued, parked.Status);

            // A newer scan finishes while the card waits and lists the same files.
            var newerScanId = Guid.NewGuid();
            fixture.RetireScan(fixture.ScanId);
            fixture.AddScan(newerScanId, CorruptionDetectionMethod.Structural, LaterScanStartUtc);

            var joined = Assert.IsType<OperationStartResponse>(Assert.IsType<AcceptedResult>(
                await fixture.Controller.RemoveCorruptedChunksAsync("steam", CancellationToken.None, newerScanId)).Value);
            Assert.Equal(parked.OperationId, joined.OperationId);
            finishRun.Set();
            fixture.Messages.Resume.TrySetResult();

            var promoted = await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var repair = Assert.Single(fixture.State.LoadOperationRepairs(), stored => stored.Id == promoted);
            Assert.Equal(newerScanId, repair.Corruption!.ScanId);
            Assert.Equal(["default", "secondary"], repair.Sources.Select(source => source.Datasource).Order(StringComparer.Ordinal));
            Assert.Equal(2, fixture.Messages.Started.Count);
            await fixture.WaitForCompletedRepairAsync(first.OperationId!.Value);
            await fixture.WaitForCompletedRepairAsync(promoted);
        }
        finally
        {
            finishRun.Set();
            fixture.Messages.Resume.TrySetResult();
        }
    }

    // A request validated on a scan that a newer one replaced before it reached the waiting card joins that card
    // but leaves it on the newer scan: the card removes the newer scan's files and does not end stale.
    [Fact]
    public async Task AnOlderScanJoiningAParkedRemovalKeepsTheNewerScan()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural);
        var finishRun = new ManualResetEventSlim();
        var secondStarted = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = 0;
        fixture.Messages.OnStarted = id =>
        {
            if (Interlocked.Increment(ref starts) == 2) secondStarted.TrySetResult(id);
            finishRun.Wait();
            fixture.Tracker.CompleteOperation(id, success: true);
        };
        try
        {
            var first = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(
                await fixture.Controller.RemoveCorruptedChunksAsync("steam", CancellationToken.None, fixture.ScanId)).Value);
            // The newer scan is stored while the older one still reads as current: the moment the older
            // request passed its own check.
            var newerScanId = Guid.NewGuid();
            fixture.AddScan(newerScanId, CorruptionDetectionMethod.Structural, LaterScanStartUtc);
            var parked = Assert.IsType<OperationStartResponse>(Assert.IsType<AcceptedResult>(
                await fixture.Controller.RemoveCorruptedChunksAsync("steam", CancellationToken.None, newerScanId)).Value);
            Assert.Equal(OperationStartStatus.Queued, parked.Status);
            var joined = Assert.IsType<OperationStartResponse>(Assert.IsType<AcceptedResult>(
                await fixture.Controller.RemoveCorruptedChunksAsync("steam", CancellationToken.None, fixture.ScanId)).Value);
            Assert.Equal(parked.OperationId, joined.OperationId);
            fixture.RetireScan(fixture.ScanId);
            finishRun.Set();
            fixture.Messages.Resume.TrySetResult();

            await OperationConflictCheckerTests.WaitForStatusAsync(fixture.Tracker, parked.OperationId, OperationStatus.Completed);
            var promoted = await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var repair = Assert.Single(fixture.State.LoadOperationRepairs(), stored => stored.Id == promoted);
            Assert.Equal(newerScanId, repair.Corruption!.ScanId);
            await fixture.WaitForCompletedRepairAsync(first.OperationId!.Value);
            await fixture.WaitForCompletedRepairAsync(promoted);
        }
        finally
        {
            finishRun.Set();
            fixture.Messages.Resume.TrySetResult();
        }
    }

    // Each detection method keeps its own current scan. A request on the other method's scan does not join the
    // waiting card, so that card still removes its own scan's files and the request waits on a card of its own.
    [Fact]
    public async Task ARemovalOnTheOtherDetectionMethodWaitsOnItsOwnCard()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural);
        var repeatedMissScanId = Guid.NewGuid();
        fixture.AddScan(repeatedMissScanId, CorruptionDetectionMethod.RepeatedMiss, LaterScanStartUtc);
        var finishRun = new ManualResetEventSlim();
        var secondStarted = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = 0;
        fixture.Messages.OnStarted = id =>
        {
            if (Interlocked.Increment(ref starts) == 2) secondStarted.TrySetResult(id);
            finishRun.Wait();
            fixture.Tracker.CompleteOperation(id, success: true);
        };
        try
        {
            var first = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(
                await fixture.Controller.RemoveCorruptedChunksAsync("steam", CancellationToken.None, fixture.ScanId)).Value);
            var parked = Assert.IsType<OperationStartResponse>(Assert.IsType<AcceptedResult>(
                await fixture.Controller.RemoveCorruptedChunksAsync("steam", CancellationToken.None, fixture.ScanId)).Value);
            Assert.Equal(OperationStartStatus.Queued, parked.Status);
            var other = Assert.IsType<OperationStartResponse>(Assert.IsType<AcceptedResult>(
                await fixture.Controller.RemoveCorruptedChunksAsync("steam", CancellationToken.None, repeatedMissScanId)).Value);
            Assert.Equal(OperationStartStatus.Queued, other.Status);
            Assert.NotEqual(parked.OperationId, other.OperationId);
            // Only the structural card runs here; the other one is stopped while it waits.
            fixture.Tracker.CancelOperation(other.OperationId);
            await OperationConflictCheckerTests.WaitForStatusAsync(fixture.Tracker, other.OperationId, OperationStatus.Canceled);
            finishRun.Set();
            fixture.Messages.Resume.TrySetResult();

            await OperationConflictCheckerTests.WaitForStatusAsync(fixture.Tracker, parked.OperationId, OperationStatus.Completed);
            var promoted = await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var repair = Assert.Single(fixture.State.LoadOperationRepairs(), stored => stored.Id == promoted);
            Assert.Equal(fixture.ScanId, repair.Corruption!.ScanId);
            Assert.Equal(CorruptionDetectionMethod.Structural, repair.Corruption.DetectionMethod);
            await fixture.WaitForCompletedRepairAsync(first.OperationId!.Value);
            await fixture.WaitForCompletedRepairAsync(promoted);
        }
        finally
        {
            finishRun.Set();
            fixture.Messages.Resume.TrySetResult();
        }
    }

    // The route removes every candidate of the scan. A request still naming candidates is refused, never widened
    // to every candidate.
    [Fact]
    public async Task ARemovalStillNamingCandidateIdsIsRefused()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural);
        fixture.Controller.HttpContext.Request.QueryString =
            new Microsoft.AspNetCore.Http.QueryString($"?scanId={fixture.ScanId}&candidateIds=default:steam");

        var refusal = await Assert.ThrowsAsync<LancacheManager.Middleware.ValidationException>(() =>
            fixture.Controller.RemoveCorruptedChunksAsync("steam", CancellationToken.None, fixture.ScanId));

        Assert.Equal("errors.http.invalidParameters", refusal.StageKey);
        Assert.Empty(fixture.Messages.Started);
        Assert.Empty(fixture.Tracker.GetActiveOperations(OperationType.CorruptionRemoval));
    }

    private static readonly DateTime LaterScanStartUtc =
        DateTime.Parse("2026-07-12T00:01:00Z", null, System.Globalization.DateTimeStyles.AdjustToUniversal);

    // Two scans with different settings sent together: the second waits for the first, never a 409.
    [Fact]
    public async Task TwoDifferentScansSentTogetherParkTheSecond()
    {
        // The test child process waits on its pipe, so the first scan stays running while the second checks.
        // Teardown cancels both scans and waits for them to end.
        await using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural, transport: true, secondCallerBarrier: true);
        var answers = await Task.WhenAll(
            fixture.Controller.StartCorruptionDetectionAsync(threshold: 3),
            fixture.Controller.StartCorruptionDetectionAsync(threshold: 5));

        var parked = Assert.Single(answers
            .Select(answer => Assert.IsType<AcceptedResult>(answer).Value)
            .OfType<OperationStartResponse>());
        Assert.Equal(OperationStartStatus.Queued, parked.Status);
        Assert.NotEqual(OperationStartStatus.AlreadyRunning, parked.Status);
    }

    [Fact]
    public void RemoveAllCorruptionDeclaresBothAcceptedBodies()
    {
        var declared = typeof(CacheController)
            .GetMethod(nameof(CacheController.RemoveAllCorruptedChunksAsync))!
            .GetCustomAttributes<ProducesResponseTypeAttribute>()
            .ToList();

        Assert.Equal([typeof(MessageOnlyResponse)],
            declared.Where(attribute => attribute.StatusCode == 200).Select(attribute => attribute.Type));
        Assert.Equal(
            new[] { typeof(CacheOperationResponse), typeof(OperationStartResponse) }.OrderBy(type => type.Name),
            declared.Where(attribute => attribute.StatusCode == 202).Select(attribute => attribute.Type).OrderBy(type => type.Name));
    }

    [Fact]
    public async Task AllServices_AStartWhoseFirstServiceCannotRegisterReportsTheFailureAsync()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural);
        var registrationGate = CorruptionSnapshotGate();
        await registrationGate.WaitAsync();
        var request = fixture.Controller.RemoveAllCorruptedChunksAsync(CancellationToken.None, fixture.ScanId);
        await WaitForHoldAsync(fixture.Checker);
        await using (var db = await fixture.Contexts.CreateDbContextAsync())
        {
            // A newer scan replaced this one before the first service registered.
            (await db.CachedCorruptionScans.SingleAsync(scan => scan.ScanId == fixture.ScanId)).IsCurrent = false;
            await db.SaveChangesAsync();
        }
        fixture.Messages.Resume.TrySetResult();
        registrationGate.Release();

        await Assert.ThrowsAnyAsync<LancacheManager.Middleware.ApiException>(() => request);
        Assert.Empty(fixture.Messages.Started);
        Assert.True(await HoldReleasedAsync(fixture.Checker));
        Assert.False(RunKeepsScan(fixture.ScanId));
    }

    [Fact]
    public async Task AllServices_AWaitingRunWhoseServicesAllRefuseEndsItsWaitingCardAsync()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural, schemeOverride: DatasourceSchemeOverrideValues.Auto);
        fixture.Messages.Resume.TrySetResult();
        var blocker = OperationConflictCheckerTests.RegisterServiceRemoval(fixture.Tracker, "steam");
        var removeAll = (OperationStartResponse)((AcceptedResult)await fixture.Controller.RemoveAllCorruptedChunksAsync(
            CancellationToken.None, fixture.ScanId)).Value!;
        // The datasource loses the log that showed its key scheme while the request waits.
        File.Delete(Path.Combine(fixture.Datasources[0].LogPath, "access.log"));
        fixture.Tracker.CompleteOperation(blocker, success: true);

        await OperationConflictCheckerTests.WaitForStatusAsync(fixture.Tracker, removeAll.OperationId, OperationStatus.Failed);
        Assert.Equal("errors.corruption.keySchemeUnavailable", fixture.Tracker.GetOperation(removeAll.OperationId)!.Message);
        Assert.Empty(fixture.Messages.Started);
        // The click that stored the waiting id is released by the "all" completion that names it.
        var ended = await fixture.Messages.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(fixture.Messages.Completions);
        Assert.Equal("all", ended.Service);
        Assert.False(ended.Success);
        Assert.False(ended.Canceled);
        Assert.Equal("errors.corruption.keySchemeUnavailable", ended.StageKey);
        Assert.Equal(removeAll.OperationId, ended.OperationId);
        Assert.Equal(removeAll.OperationId.ToString("D"), ended.Context!["bulkOperationId"]);
        Assert.True(await HoldReleasedAsync(fixture.Checker));
        Assert.False(RunKeepsScan(fixture.ScanId));
        await WaitUntilAsync(() => !WaitingRemoveAllKeepsScan(fixture.ScanId));
    }

    [Fact]
    public async Task AllServices_AWaitingRunWhoseStartThrowsEndsOnALocaleKeyAsync()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural);
        fixture.Messages.Resume.TrySetResult();
        var blocker = OperationConflictCheckerTests.RegisterServiceRemoval(fixture.Tracker, "steam");
        var removeAll = (OperationStartResponse)((AcceptedResult)await fixture.Controller.RemoveAllCorruptedChunksAsync(
            CancellationToken.None, fixture.ScanId)).Value!;
        // A stored scan that lost its projection row fails the start with an exception that carries no key.
        using (var db = fixture.Contexts.CreateDbContext())
        {
            db.CachedCorruptionDetections.RemoveRange(db.CachedCorruptionDetections.Where(row =>
                row.ScanId == fixture.ScanId && row.ServiceName == "__scan_projection__"));
            db.SaveChanges();
        }
        fixture.Tracker.CompleteOperation(blocker, success: true);

        await OperationConflictCheckerTests.WaitForStatusAsync(fixture.Tracker, removeAll.OperationId, OperationStatus.Failed);
        var ended = await fixture.Messages.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("all", ended.Service);
        Assert.False(ended.Success);
        Assert.Equal("signalr.generic.failed", ended.StageKey);
        Assert.Equal(removeAll.OperationId, ended.OperationId);
        // The row keeps the exception text as its error detail.
        Assert.Equal("Stored v4 corruption scan omitted its projection row",
            Assert.Single(fixture.Tracker.GetRuns().Runs, run => run.OperationId == removeAll.OperationId).Error);
        Assert.True(await HoldReleasedAsync(fixture.Checker));
    }

    [Fact]
    public async Task AllServices_ALaterServiceThatCannotRegisterFailsTheSummaryAsync()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural, schemeOverride: DatasourceSchemeOverrideValues.Auto);
        fixture.Messages.OnStarted = id =>
        {
            if (fixture.Messages.Started.Count == 1)
                File.Delete(Path.Combine(fixture.Datasources[0].LogPath, "access.log"));
            fixture.Tracker.CompleteOperation(id, success: true);
        };

        var startedId = RequireImmediateRemoval(await fixture.Controller.RemoveAllCorruptedChunksAsync(CancellationToken.None, fixture.ScanId));
        var aggregate = await fixture.Messages.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        fixture.Messages.Resume.TrySetResult();
        Assert.True(await HoldReleasedAsync(fixture.Checker));

        Assert.Equal(startedId, Assert.Single(fixture.Messages.Started));
        Assert.False(aggregate.Success);
        Assert.Equal(1, aggregate.Context!["failedCount"]);
        Assert.Equal(2, aggregate.Context!["serviceCount"]);
        Assert.Equal("signalr.corruptionRemove.allCompleteWithFailuresStructural", aggregate.StageKey);
        Assert.Single(fixture.Messages.Started);
    }

    [Fact]
    public async Task AllServices_ALaterServiceThatThrowsCountsAsFailedInTheFullSummaryAsync()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural);
        fixture.Messages.OnStarted = id =>
        {
            if (fixture.Messages.Started.Count == 1)
            {
                // A newer scan replaces this one after the first service registered, so the next
                // service's registration throws instead of refusing.
                fixture.RetireScan(fixture.ScanId);
            }
            fixture.Tracker.CompleteOperation(id, success: true);
        };

        var startedId = RequireImmediateRemoval(await fixture.Controller.RemoveAllCorruptedChunksAsync(CancellationToken.None, fixture.ScanId));
        var aggregate = await fixture.Messages.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        fixture.Messages.Resume.TrySetResult();
        Assert.True(await HoldReleasedAsync(fixture.Checker));

        Assert.Equal(startedId, Assert.Single(fixture.Messages.Started));
        Assert.Single(fixture.Messages.Completions);
        Assert.Equal(startedId, aggregate.OperationId);
        Assert.Equal(startedId.ToString("D"), aggregate.Context!["bulkOperationId"]);
        Assert.Equal(1, aggregate.Context["failedCount"]);
        Assert.Equal(2, aggregate.Context["serviceCount"]);
        Assert.True(aggregate.Context.ContainsKey("files"));
        Assert.Equal("signalr.corruptionRemove.allCompleteWithFailuresStructural", aggregate.StageKey);
        // The service that threw never got a card, so the summary names it and its reason instead of
        // pointing at a red card.
        var row = Assert.Single(fixture.Tracker.GetRuns().Runs, run => run.OperationId == startedId);
        Assert.Equal(
            ["common.notifications.warnings.serviceNotStarted", "errors.corruption.scanStale"],
            row.Warnings.Select(warning => warning.StageKey).ToArray());
        var warning = row.Warnings[0];
        Assert.Equal("steam", warning.Context["service"]);
        Assert.Equal(1, warning.Context["failedCount"]);
        Assert.Equal(2, warning.Context["serviceCount"]);
    }

    [Fact]
    public async Task AllServices_AServiceThatCannotRegisterIsNamedOnAFailedLastCardAsync()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural);
        fixture.Messages.OnStarted = id =>
        {
            if (fixture.Messages.Started.Count == 1)
            {
                fixture.RetireScan(fixture.ScanId);
            }
            fixture.Tracker.CompleteOperation(id, success: false, error: "the disk went away");
        };

        var startedId = RequireImmediateRemoval(await fixture.Controller.RemoveAllCorruptedChunksAsync(CancellationToken.None, fixture.ScanId));
        var aggregate = await fixture.Messages.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        fixture.Messages.Resume.TrySetResult();
        Assert.True(await HoldReleasedAsync(fixture.Checker));

        Assert.Equal(2, aggregate.Context!["failedCount"]);
        // The red card is the first service's own failure; the second service has no card, so this one names it.
        var row = Assert.Single(fixture.Tracker.GetRuns().Runs, run => run.OperationId == startedId);
        Assert.Equal("failed", row.Status);
        Assert.Equal(
            ["common.notifications.warnings.serviceNotStarted", "errors.corruption.scanStale"],
            row.Warnings.Select(warning => warning.StageKey).ToArray());
        Assert.Equal("steam", row.Warnings[0].Context["service"]);
        Assert.Equal(2, row.Warnings[0].Context["failedCount"]);
    }

    [Fact]
    public async Task AllServices_EveryServiceThatCannotRegisterIsNamedAsync()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural, services: ["steam", "epicgames", "wsus"]);
        fixture.Messages.OnStarted = id =>
        {
            fixture.RetireScan(fixture.ScanId);
            fixture.Tracker.CompleteOperation(id, success: true);
        };

        var startedId = RequireImmediateRemoval(await fixture.Controller.RemoveAllCorruptedChunksAsync(CancellationToken.None, fixture.ScanId));
        var aggregate = await fixture.Messages.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        fixture.Messages.Resume.TrySetResult();
        Assert.True(await HoldReleasedAsync(fixture.Checker));

        Assert.Equal(2, aggregate.Context!["failedCount"]);
        Assert.Equal(3, aggregate.Context["serviceCount"]);
        var row = Assert.Single(fixture.Tracker.GetRuns().Runs, run => run.OperationId == startedId);
        Assert.Equal(
            ["common.notifications.warnings.servicesNotStarted", "errors.corruption.scanStale"],
            row.Warnings.Select(warning => warning.StageKey).ToArray());
        Assert.Equal(new List<string> { "steam", "wsus" }, row.Warnings[0].Context["services"]);
    }

    [Fact]
    public async Task AllServices_AServiceThatCannotRegisterIsNamedOnACanceledLastCardAsync()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural);
        var registrationGate = CorruptionSnapshotGate();
        var asyncWaiters = typeof(SemaphoreSlim).GetField("m_asyncHead", BindingFlags.Instance | BindingFlags.NonPublic)!;
        fixture.Messages.OnStarted = id =>
        {
            fixture.Tracker.CancelOperation(id);
            fixture.Tracker.CompleteOperation(id, success: false, canceled: true);
        };

        // The first service waits to register behind this gate, so the scan goes stale for it alone.
        await registrationGate.WaitAsync();
        var removal = fixture.Controller.RemoveAllCorruptedChunksAsync(CancellationToken.None, fixture.ScanId);
        await WaitForHoldAsync(fixture.Checker);
        for (var attempt = 0; attempt < 400 && asyncWaiters.GetValue(registrationGate) == null; attempt++)
        {
            await Task.Delay(25);
        }
        Assert.NotNull(asyncWaiters.GetValue(registrationGate));
        SetScanCurrent(fixture, current: false);
        registrationGate.Release();
        // Waiting ahead of the second service, which reaches the gate only after the first one gave up.
        await registrationGate.WaitAsync();
        SetScanCurrent(fixture, current: true);
        registrationGate.Release();

        var startedId = RequireImmediateRemoval(await removal);
        var aggregate = await fixture.Messages.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        fixture.Messages.Resume.TrySetResult();
        Assert.True(await HoldReleasedAsync(fixture.Checker));

        Assert.True(aggregate.Canceled);
        var row = Assert.Single(fixture.Tracker.GetRuns().Runs, run => run.OperationId == startedId);
        Assert.Equal("canceled", row.Status);
        Assert.Equal(
            ["common.notifications.warnings.serviceNotStarted", "errors.corruption.scanStale"],
            row.Warnings.Select(warning => warning.StageKey).ToArray());
        Assert.Equal("epicgames", row.Warnings[0].Context["service"]);
        Assert.True(row.Retained);
    }

    private static void SetScanCurrent(RemovalRun fixture, bool current)
    {
        using var db = fixture.Contexts.CreateDbContext();
        db.CachedCorruptionScans.Single(scan => scan.ScanId == fixture.ScanId).IsCurrent = current;
        db.SaveChanges();
    }

    [Fact]
    public async Task AllServices_AWaitingRunRefusesScanDeletionAsync()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural);
        fixture.Messages.OnStarted = id => fixture.Tracker.CompleteOperation(id, success: true);
        var blocker = OperationConflictCheckerTests.RegisterServiceRemoval(fixture.Tracker, "steam");
        var removeAll = (OperationStartResponse)((AcceptedResult)await fixture.Controller.RemoveAllCorruptedChunksAsync(
            CancellationToken.None, fixture.ScanId)).Value!;

        var refusal = await Assert.ThrowsAsync<LancacheManager.Middleware.ConflictException>(() =>
            fixture.Controller.DeleteCorruptionHistoryAsync(fixture.ScanId));
        fixture.Tracker.CompleteOperation(blocker, success: true);
        var aggregate = await fixture.Messages.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        fixture.Messages.Resume.TrySetResult();

        Assert.Equal("errors.corruption.deleteBlockedByRemoval", refusal.StageKey);
        Assert.Equal(OperationStartStatus.Queued, removeAll.Status);
        Assert.True(aggregate.Success);
        Assert.Equal(2, fixture.Messages.Started.Count);
        await WaitUntilAsync(() => !WaitingRemoveAllKeepsScan(fixture.ScanId));
    }

    [Fact]
    public async Task AllServices_ADeleteDuringTheStartRefusesTheHeldScanAsync()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural);
        fixture.Messages.OnStarted = id => fixture.Tracker.CompleteOperation(id, success: true);
        var registrationGate = CorruptionSnapshotGate();
        await registrationGate.WaitAsync();
        var request = fixture.Controller.RemoveAllCorruptedChunksAsync(CancellationToken.None, fixture.ScanId);
        await WaitUntilAsync(() => RunKeepsScan(fixture.ScanId));
        Assert.Empty(fixture.Messages.Started);
        var delete = fixture.Controller.DeleteCorruptionHistoryAsync(fixture.ScanId);
        registrationGate.Release();

        var refusal = await Assert.ThrowsAsync<LancacheManager.Middleware.ConflictException>(() => delete);
        var startedId = RequireImmediateRemoval(await request);
        var aggregate = await fixture.Messages.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        fixture.Messages.Resume.TrySetResult();

        Assert.Equal(startedId, fixture.Messages.Started.First());
        Assert.Equal("errors.corruption.deleteBlockedByRemoval", refusal.StageKey);
        Assert.True(aggregate.Success);
        Assert.True(await HoldReleasedAsync(fixture.Checker));
        Assert.False(RunKeepsScan(fixture.ScanId));
    }

    [Fact]
    public async Task AllServices_ADirectRunWhoseServicesAllRefuseAnswersTheRefusalAsync()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural, schemeOverride: DatasourceSchemeOverrideValues.Auto);
        fixture.Messages.Resume.TrySetResult();
        var queueGate = QueueGate(fixture.Queue);
        var blocker = OperationConflictCheckerTests.RegisterServiceRemoval(fixture.Tracker, "steam");
        await queueGate.WaitAsync();
        var request = fixture.Controller.RemoveAllCorruptedChunksAsync(CancellationToken.None, fixture.ScanId);
        // The request passed its own checks and waits to enqueue; the queue then finds steam free and starts it at once.
        var requestGate = (SemaphoreSlim)typeof(CacheController)
            .GetField("_waitingRemoveAllGate", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        await WaitUntilAsync(() => requestGate.CurrentCount == 0);
        File.Delete(Path.Combine(fixture.Datasources[0].LogPath, "access.log"));
        fixture.Tracker.CompleteOperation(blocker, success: true);
        queueGate.Release();

        var refusal = await Assert.ThrowsAsync<LancacheManager.Middleware.ValidationException>(() => request);
        Assert.Equal("errors.corruption.keySchemeUnavailable", refusal.StageKey);
        Assert.Empty(fixture.Messages.Started);
        Assert.Empty(fixture.Messages.Completions);
        Assert.True(await HoldReleasedAsync(fixture.Checker));
    }

    [Fact]
    public async Task AllServices_AReadOnlyFolderRefusesADirectRunWithItsKeyAsync()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural);
        fixture.Datasources[0].CacheWriteAccess = DirectoryWriteAccess.OwnershipOrModeDenied;

        var refusal = await Assert.ThrowsAsync<LancacheManager.Middleware.ValidationException>(() =>
            fixture.Controller.RemoveAllCorruptedChunksAsync(CancellationToken.None, fixture.ScanId));

        Assert.Equal("errors.corruption.datasourceNotWritable", refusal.StageKey);
    }

    [Fact]
    public async Task AllServices_AReadOnlyFolderFoundWhenTheQueueStartsTheRunShowsItsKeyAsync()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural);
        var blocker = OperationConflictCheckerTests.RegisterServiceRemoval(fixture.Tracker, "steam");
        var removeAll = (OperationStartResponse)((AcceptedResult)await fixture.Controller.RemoveAllCorruptedChunksAsync(
            CancellationToken.None, fixture.ScanId)).Value!;
        // The cache mount turns read-only while the request waits.
        fixture.Datasources[0].CacheWriteAccess = DirectoryWriteAccess.OwnershipOrModeDenied;
        fixture.Tracker.CompleteOperation(blocker, success: true);

        await OperationConflictCheckerTests.WaitForStatusAsync(fixture.Tracker, removeAll.OperationId, OperationStatus.Failed);
        Assert.Equal("errors.corruption.datasourceNotWritable", fixture.Tracker.GetOperation(removeAll.OperationId)!.Message);
        Assert.Empty(fixture.Messages.Started);
    }

    // The card words the key in the reader's language, with the values the run's failure reason carries.
    [Fact]
    public async Task AWaitingStartRefusedWithValuesEndsOnItsKeyAsync()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural);
        var blocker = OperationConflictCheckerTests.RegisterServiceRemoval(fixture.Tracker, "steam");
        var parked = await fixture.Queue.EnqueueAsync(
            OperationType.CorruptionRemoval,
            ConflictScope.Service("steam"),
            "Corruption Removal",
            () => Task.FromException<Guid?>(new LancacheManager.Middleware.ValidationException("The filled-in sentence")
            {
                StageKey = "errors.corruption.datasourceNotWritable",
                Context = new Dictionary<string, object?> { ["datasource"] = "default" }
            }),
            CancellationToken.None, new CorruptionRemovalRequestKey(CorruptionDetectionMethod.RepeatedMiss));
        fixture.Tracker.CompleteOperation(blocker, success: true);

        await OperationConflictCheckerTests.WaitForStatusAsync(fixture.Tracker, parked.OperationId, OperationStatus.Failed);
        var ended = fixture.Tracker.GetOperation(parked.OperationId)!;
        Assert.Equal("errors.corruption.datasourceNotWritable", ended.Message);
        Assert.Equal("errors.corruption.datasourceNotWritable", ended.FailureReason!.StageKey);
        Assert.Equal("default", ended.FailureReason.Context["datasource"]);
    }

    [Fact]
    public async Task AllServices_TwoRequestsAtOnceShareOneWaitingCardAsync()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural);
        var blocker = OperationConflictCheckerTests.RegisterServiceRemoval(fixture.Tracker, "steam");
        var queueGate = QueueGate(fixture.Queue);
        await queueGate.WaitAsync();
        var first = fixture.Controller.RemoveAllCorruptedChunksAsync(CancellationToken.None, fixture.ScanId);
        var second = fixture.Controller.RemoveAllCorruptedChunksAsync(CancellationToken.None, fixture.ScanId);
        // Both requests reach the waiting-card lookup before either card exists.
        await Task.Delay(300);
        queueGate.Release();
        var responses = (await Task.WhenAll(first, second))
            .Select(result => (OperationStartResponse)((AcceptedResult)result).Value!)
            .ToList();
        foreach (var response in responses) fixture.Tracker.CancelOperation(response.OperationId);
        fixture.Tracker.CancelOperation(blocker);

        Assert.Equal(responses[0].OperationId, responses[1].OperationId);
        Assert.All(responses, response => Assert.Equal(OperationStartStatus.Queued, response.Status));
    }

    [Fact]
    public async Task AllServices_ARequestDroppedWhileWaitingForTheCardLookupLeavesTheLookupFreeAsync()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural);
        var blocker = OperationConflictCheckerTests.RegisterServiceRemoval(fixture.Tracker, "steam");
        var requestGate = (SemaphoreSlim)typeof(CacheController)
            .GetField("_waitingRemoveAllGate", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        await requestGate.WaitAsync();
        using var dropped = new CancellationTokenSource();
        var request = fixture.Controller.RemoveAllCorruptedChunksAsync(dropped.Token, fixture.ScanId);
        // The request reaches the lookup and waits there; the browser then drops it.
        var waiters = typeof(SemaphoreSlim).GetField("m_asyncHead", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await WaitUntilAsync(() => waiters.GetValue(requestGate) != null);
        dropped.Cancel();
        // Released only after the request ended: a release that lands first hands the gate to the dropped request.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        requestGate.Release();

        Assert.Equal(1, requestGate.CurrentCount);
        fixture.Tracker.CancelOperation(blocker);
    }

    [Fact]
    public async Task AllServices_ACanceledGateWaitDropsTheUnrecordedClaimAsync()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural);
        var blocker = OperationConflictCheckerTests.RegisterServiceRemoval(fixture.Tracker, "steam");
        // A start that parks on the busy service publishes its claim before the waiter is recorded.
        // Canceling that waiting card must leave nothing for the delete below to refuse.
        var parked = (OperationStartResponse)((AcceptedResult)await fixture.Controller.RemoveAllCorruptedChunksAsync(
            CancellationToken.None, fixture.ScanId)).Value!;
        Assert.Equal(OperationStartStatus.Queued, parked.Status);
        fixture.Tracker.CancelOperation(parked.OperationId);
        await WaitUntilAsync(() => !WaitingRemoveAllKeepsScan(fixture.ScanId));

        var requestGate = (SemaphoreSlim)typeof(CacheController)
            .GetField("_waitingRemoveAllGate", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        await requestGate.WaitAsync();
        var released = false;
        try
        {
            using var dropped = new CancellationTokenSource();
            var request = fixture.Controller.RemoveAllCorruptedChunksAsync(dropped.Token, fixture.ScanId);
            var waiters = typeof(SemaphoreSlim).GetField("m_asyncHead", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await WaitUntilAsync(() => waiters.GetValue(requestGate) != null);
            dropped.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);

            Assert.False(RunKeepsScan(fixture.ScanId));
            Assert.False(WaitingRemoveAllKeepsScan(fixture.ScanId));
            requestGate.Release();
            released = true;

            // The refusal check has already passed. The in-memory store then rejects ExecuteDelete.
            var deleteFailure = await Record.ExceptionAsync(() =>
                fixture.Controller.DeleteCorruptionHistoryAsync(fixture.ScanId));
            Assert.True(deleteFailure is null or InvalidOperationException);
        }
        finally
        {
            if (!released && requestGate.CurrentCount == 0)
                requestGate.Release();
            fixture.Tracker.CancelOperation(blocker);
        }
    }

    [Fact]
    public async Task AllServices_ASecondRequestKeepsItsClaimUntilItRecordsAWaiterAsync()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural);
        fixture.Messages.OnStarted = id => fixture.Tracker.CompleteOperation(id, success: true);
        var blocker = OperationConflictCheckerTests.RegisterServiceRemoval(fixture.Tracker, "steam");
        var first = (OperationStartResponse)((AcceptedResult)await fixture.Controller.RemoveAllCorruptedChunksAsync(
            CancellationToken.None, fixture.ScanId)).Value!;
        Assert.Equal(OperationStartStatus.Queued, first.Status);
        Assert.False(RunKeepsScan(fixture.ScanId));

        var requestGate = (SemaphoreSlim)typeof(CacheController)
            .GetField("_waitingRemoveAllGate", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        await requestGate.WaitAsync();
        var released = false;
        try
        {
            var second = fixture.Controller.RemoveAllCorruptedChunksAsync(CancellationToken.None, fixture.ScanId);
            var waiters = typeof(SemaphoreSlim).GetField("m_asyncHead", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await WaitUntilAsync(() => waiters.GetValue(requestGate) != null);
            fixture.Tracker.CancelOperation(first.OperationId);
            await WaitUntilAsync(() => !WaitingRemoveAllKeepsScan(fixture.ScanId));

            var delete = fixture.Controller.DeleteCorruptionHistoryAsync(fixture.ScanId);
            requestGate.Release();
            released = true;
            var refusal = await Assert.ThrowsAsync<LancacheManager.Middleware.ConflictException>(() => delete);
            var secondResult = (OperationStartResponse)((AcceptedResult)await second).Value!;

            Assert.Equal("errors.corruption.deleteBlockedByRemoval", refusal.StageKey);
            Assert.Equal(OperationStartStatus.Queued, secondResult.Status);
            fixture.Tracker.CancelOperation(secondResult.OperationId);
            await WaitUntilAsync(() => !WaitingRemoveAllKeepsScan(fixture.ScanId));
            Assert.False(RunKeepsScan(fixture.ScanId));
        }
        finally
        {
            if (!released && requestGate.CurrentCount == 0)
                requestGate.Release();
            fixture.Tracker.CancelOperation(blocker);
            fixture.Messages.Resume.TrySetResult();
        }
    }

    [Fact]
    public async Task AllServices_AParkedRequestLeavesTheClaimTheRunPublishedAsync()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural);
        using var releaseRun = new ManualResetEventSlim(false);
        fixture.Messages.OnStarted = id =>
        {
            releaseRun.Wait();
            fixture.Tracker.CompleteOperation(id, success: true);
        };
        var blocker = OperationConflictCheckerTests.RegisterServiceRemoval(fixture.Tracker, "steam");
        var publication = (SemaphoreSlim)typeof(CacheController)
            .GetField("_removeAllRunPublication", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var pausing = DispatchProxy.Create<IOperationConflictChecker, HeldRunCheck>();
        var held = (HeldRunCheck)(object)pausing;
        held.Inner = fixture.Checker;
        held.BlockerId = blocker;
        held.Tracker = fixture.Tracker;
        held.Publication = publication;
        typeof(CacheController).GetField("_conflictChecker", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(fixture.Controller, pausing);
        var delaying = DispatchProxy.Create<IUnifiedOperationTracker, ParkedRemovalRead>();
        var read = (ParkedRemovalRead)(object)delaying;
        read.Inner = fixture.Tracker;
        held.ReleaseParkedRead = () => read.Release.Set();
        typeof(CacheController).GetField("_operationTracker", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(fixture.Controller, delaying);
        Task<IActionResult>? request = null;
        try
        {
            // The request blocks on its own thread at the waiting-card read. The test thread stays free
            // to end the blocker, so the promoted run can publish while that read still holds the claim.
            request = Task.Run(() => fixture.Controller.RemoveAllCorruptedChunksAsync(CancellationToken.None, fixture.ScanId));
            await read.AtRead.Task.WaitAsync(TimeSpan.FromSeconds(10));
            fixture.Tracker.CompleteOperation(blocker, success: true);
            await held.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var result = (OperationStartResponse)((AcceptedResult)await request.WaitAsync(TimeSpan.FromSeconds(10))).Value!;

            Assert.Equal(OperationStartStatus.Queued, result.Status);
            Assert.True(RunKeepsScan(fixture.ScanId));
            releaseRun.Set();
            await fixture.Messages.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            fixture.Messages.Resume.TrySetResult();
            await WaitUntilAsync(() => !RunKeepsScan(fixture.ScanId));
            fixture.Tracker.CancelOperation(result.OperationId);
        }
        finally
        {
            releaseRun.Set();
            read.Release.Set();
            fixture.Messages.Resume.TrySetResult();
            if (request != null)
            {
                try { await request.WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (Exception) when (request.IsCompleted) { }
            }
            fixture.Tracker.CancelOperation(blocker);
        }
    }

    [Fact]
    public async Task AllServices_AParkedRequestLeavesTheClaimWhileSelectionAwaitsAsync()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural);
        fixture.Messages.OnStarted = id => fixture.Tracker.CompleteOperation(id, success: true);
        var blocker = OperationConflictCheckerTests.RegisterServiceRemoval(fixture.Tracker, "steam");
        var delaying = DispatchProxy.Create<IUnifiedOperationTracker, ParkedRemovalRead>();
        var read = (ParkedRemovalRead)(object)delaying;
        read.Inner = fixture.Tracker;
        typeof(CacheController).GetField("_operationTracker", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(fixture.Controller, delaying);
        var contextField = typeof(CorruptionDetectionService).GetField(
            "_dbContextFactory", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var pausing = DispatchProxy.Create<IDbContextFactory<AppDbContext>, PausingSelection>();
        var selection = (PausingSelection)(object)pausing;
        selection.Inner = (IDbContextFactory<AppDbContext>)contextField.GetValue(fixture.Detection)!;
        selection.ReleaseParkedRead = () => read.Release.Set();
        contextField.SetValue(fixture.Detection, pausing);
        Task<IActionResult>? request = null;
        try
        {
            request = Task.Run(() => fixture.Controller.RemoveAllCorruptedChunksAsync(CancellationToken.None, fixture.ScanId));
            await read.AtRead.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // The first start has published and parked. The next selection open is the promoted start.
            selection.Arm();
            fixture.Tracker.CompleteOperation(blocker, success: true);
            await selection.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var result = (OperationStartResponse)((AcceptedResult)await request.WaitAsync(TimeSpan.FromSeconds(10))).Value!;

            Assert.Equal(OperationStartStatus.Queued, result.Status);
            Assert.True(RunKeepsScan(fixture.ScanId));
            var refusal = await Assert.ThrowsAsync<LancacheManager.Middleware.ConflictException>(() =>
                fixture.Controller.DeleteCorruptionHistoryAsync(fixture.ScanId));
            Assert.Equal("errors.corruption.deleteBlockedByRemoval", refusal.StageKey);
            Assert.True(RunKeepsScan(fixture.ScanId));

            selection.Release.TrySetResult(true);
            await fixture.Messages.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            fixture.Messages.Resume.TrySetResult();
            await WaitUntilAsync(() => !RunKeepsScan(fixture.ScanId));
            fixture.Tracker.CancelOperation(result.OperationId);
        }
        finally
        {
            read.Release.Set();
            selection.Release.TrySetResult(true);
            fixture.Messages.Resume.TrySetResult();
            if (request != null)
            {
                try { await request.WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (Exception) when (request.IsCompleted) { }
            }
            fixture.Tracker.CancelOperation(blocker);
        }
    }

    [Fact]
    public async Task AllServices_ASecondImmediateRequestSeesTheFirstAndDoesNotStartAsync()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural);
        using var releaseRun = new ManualResetEventSlim(false);
        fixture.Messages.OnStarted = id =>
        {
            if (fixture.Messages.Started.Count == 1)
                releaseRun.Wait();
            fixture.Tracker.CompleteOperation(id, success: true);
        };
        var pausing = DispatchProxy.Create<IOperationConflictChecker, PausingChecker>();
        var gate = (PausingChecker)(object)pausing;
        gate.Inner = fixture.Checker;
        typeof(CacheController).GetField("_conflictChecker", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(fixture.Controller, pausing);
        var requestGate = (SemaphoreSlim)typeof(CacheController)
            .GetField("_waitingRemoveAllGate", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        Task<IActionResult>? first = null;
        Task<IActionResult>? second = null;
        try
        {
            first = fixture.Controller.RemoveAllCorruptedChunksAsync(CancellationToken.None, fixture.ScanId);
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            second = fixture.Controller.RemoveAllCorruptedChunksAsync(CancellationToken.None, fixture.ScanId);
            var waiters = typeof(SemaphoreSlim).GetField("m_asyncHead", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await WaitUntilAsync(() => waiters.GetValue(requestGate) != null);
            Assert.Equal(1, gate.CheckCount);
            Assert.Empty(fixture.Messages.Started);

            gate.Release.TrySetResult(true);
            var secondResult = (OperationStartResponse)((AcceptedResult)await second.WaitAsync(TimeSpan.FromSeconds(10))).Value!;
            await WaitUntilAsync(() => fixture.Messages.Started.Count >= 1);
            Assert.Single(fixture.Messages.Started);
            Assert.True(secondResult.Status is OperationStartStatus.Queued or OperationStartStatus.AlreadyRunning);
            if (secondResult.Status == OperationStartStatus.Queued)
            {
                fixture.Tracker.CancelOperation(secondResult.OperationId);
                // The canceled waiting card ran nothing, so its own "all" completion releases the click that stored its id.
                await WaitUntilAsync(() => fixture.Messages.Completions.Any(complete =>
                    complete is { Service: "all", Canceled: true }
                    && complete.OperationId == secondResult.OperationId
                    && Equals(complete.Context?.GetValueOrDefault("bulkOperationId"), secondResult.OperationId.ToString("D"))));
            }
            releaseRun.Set();
            var firstId = RequireImmediateRemoval(await first.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(firstId, fixture.Messages.Started.First());
            await WaitUntilAsync(() => fixture.Messages.Completions.Any(complete =>
                Equals(complete.Context?.GetValueOrDefault("bulkOperationId"), firstId.ToString("D"))));
        }
        finally
        {
            gate.Release.TrySetResult(true);
            releaseRun.Set();
            fixture.Messages.Resume.TrySetResult();
            if (first != null)
            {
                try { await first.WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (Exception) when (first.IsCompleted) { }
            }
            if (second != null)
            {
                try { await second.WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (Exception) when (second.IsCompleted) { }
            }
        }
    }

    [Fact]
    public async Task AllServices_KeepTheScanFromADeleteBetweenTwoServicesAsync()
    {
        using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural);
        var registrationGate = CorruptionSnapshotGate();
        var firstStarted = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishFirst = new ManualResetEventSlim();
        fixture.Messages.OnStarted = id =>
        {
            if (fixture.Messages.Started.Count == 1)
            {
                // The next service registers under this gate, so holding it keeps the run between its services.
                registrationGate.Wait();
                firstStarted.TrySetResult(id);
                finishFirst.Wait();
            }
            fixture.Tracker.CompleteOperation(id, success: true);
        };
        var startedId = RequireImmediateRemoval(await fixture.Controller.RemoveAllCorruptedChunksAsync(CancellationToken.None, fixture.ScanId));
        var firstStep = await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(startedId, firstStep);
        // Waiting on the gate ahead of the next service, so it is checked while no step is registered.
        var delete = fixture.Controller.DeleteCorruptionHistoryAsync(fixture.ScanId);
        finishFirst.Set();
        await fixture.WaitForCompletedRepairAsync(firstStep);
        registrationGate.Release();

        var refusal = await Assert.ThrowsAsync<LancacheManager.Middleware.ConflictException>(() => delete);
        var aggregate = await fixture.Messages.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        fixture.Messages.Resume.TrySetResult();
        Assert.True(await HoldReleasedAsync(fixture.Checker));

        Assert.Equal("errors.corruption.deleteBlockedByRemoval", refusal.StageKey);
        Assert.True(aggregate.Success);
        Assert.Equal(2, fixture.Messages.Started.Count);
        Assert.False(RunKeepsScan(fixture.ScanId));
    }

    private static Guid RequireImmediateRemoval(IActionResult result)
    {
        var started = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(result).Value);
        Assert.Equal("Corruption removal started for all services", started.Message);
        var operationId = Assert.IsType<Guid>(started.OperationId);
        Assert.NotEqual(Guid.Empty, operationId);
        return operationId;
    }

    // The scans a Remove all run still needs; the scan-history delete refuses these.
    private static bool RunKeepsScan(Guid scanId) => ((System.Collections.IDictionary)typeof(CacheController)
        .GetField("_removeAllRunScans", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!)
        .Values.Cast<Guid>().Contains(scanId);

    private static bool WaitingRemoveAllKeepsScan(Guid scanId)
    {
        var requests = (System.Collections.IDictionary)typeof(CacheController)
            .GetField("_waitingRemoveAllRequests", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var prefix = $"{scanId}:";
        foreach (System.Collections.DictionaryEntry entry in requests)
        {
            if (entry.Key is string key && key.StartsWith(prefix, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static SemaphoreSlim QueueGate(OperationWaitlistService queue) => (SemaphoreSlim)typeof(OperationWaitlistService)
        .GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(queue)!;

    private static SemaphoreSlim CorruptionSnapshotGate() => (SemaphoreSlim)typeof(CacheController)
        .GetField("_corruptionSnapshotMutationGate", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;

    // An unmapped removal conflicts with every corruption removal step, so it parks behind the run.
    private static async Task<Guid> EnqueueUnmappedRemovalAsync(RemovalRun fixture)
    {
        var parked = await fixture.Queue.EnqueueAsync(
            OperationType.UnmappedFileRemoval,
            ConflictScope.Bulk(),
            "Unmapped File Removal",
            () => Task.FromResult<Guid?>(fixture.Tracker.RegisterOperation(
                OperationType.UnmappedFileRemoval, "Unmapped File Removal", new CancellationTokenSource())),
            CancellationToken.None, new UnmappedFileRemovalRequestKey(new UnmappedFilesLimits(MaxFiles: 1000, MaxBytes: 0)));
        Assert.Equal(OperationStartStatus.Queued, parked.Status);
        return parked.OperationId;
    }

    private static async Task WaitForHoldAsync(OperationConflictChecker checker)
    {
        for (var attempt = 0; attempt < 400; attempt++)
        {
            if (await checker.CheckAsync(OperationType.CacheFileCount, ConflictScope.Service("steam"), CancellationToken.None) != null)
            {
                return;
            }
            await Task.Delay(10);
        }
        throw new TimeoutException("The run never held its services.");
    }

    // Probed with a count, which no pending repair blocks, so only the run's hold can answer.
    private static async Task<bool> HoldReleasedAsync(OperationConflictChecker checker)
    {
        for (var attempt = 0; attempt < 400; attempt++)
        {
            if (await checker.CheckAsync(OperationType.CacheFileCount, ConflictScope.Service("steam"), CancellationToken.None) == null)
            {
                return true;
            }
            await Task.Delay(25);
        }
        return false;
    }

    [Theory]
    [InlineData(CorruptionDetectionMethod.Structural)]
    [InlineData(CorruptionDetectionMethod.RepeatedMiss)]
    public async Task ProcessCompletion_AccumulatesBothDatasourcesAndPublishesAcceptedProgress(CorruptionDetectionMethod method)
    {
        await using var fixture = new RemovalRun(method, transport: true, datasourceCount: 2);
        foreach (var datasource in fixture.Datasources)
        {
            fixture.State.SetLogSourcePositions(datasource.Name, new Dictionary<string, long>
            {
                ["access.log"] = 20,
                ["steam-access.log"] = 7
            });
            fixture.State.SetLogTotalLines(datasource.Name, 30);
        }
        fixture.State.SetLogSourcePositions("untouched", new Dictionary<string, long>
        {
            ["access.log"] = 40,
            ["steam-access.log"] = 9
        });
        fixture.State.SetLogTotalLines("untouched", 70);
        var run = fixture.RunAsync();
        var evidence = await fixture.Pipe!.ConnectAsync();
        Assert.Equal("default", evidence.Datasource);
        Assert.Equal("steam", Assert.Single(evidence.Candidates).Service);
        await fixture.Pipe.SendAsync(Live("first", 25, 3, 20));
        var first = await fixture.Messages.WaitProgressAsync("first");
        Assert.Equal(12.5, first.PercentComplete);
        Assert.Equal("steam", first.Service);
        Assert.Equal(method.ToWireString(), first.DetectionMethod);
        Assert.Equal(3, Assert.IsType<RemovalMetrics>(fixture.Tracker.GetOperation(first.OperationId)!.Metadata).FilesProcessed);
        await CompleteDatasourceAsync(fixture.Pipe, method, second: false);
        evidence = await fixture.Pipe.ConnectAsync();
        Assert.Equal("secondary", evidence.Datasource);
        await fixture.Pipe.SendAsync(Live("second", 40, 8, 30));
        var second = await fixture.Messages.WaitProgressAsync("second");
        Assert.Equal(70, second.PercentComplete);
        Assert.Equal(first.OperationId, second.OperationId);
        Assert.Equal(8, second.FilesProcessed);
        Assert.Equal(30, second.TotalFiles);
        await CompleteDatasourceAsync(fixture.Pipe, method, second: true);
        Assert.True(await run.WaitAsync(TimeSpan.FromSeconds(10)));
        var complete = Assert.Single(fixture.Messages.Completions);
        Assert.True(complete.Success);
        Assert.Equal(method == CorruptionDetectionMethod.Structural
            ? "signalr.corruptionRemove.completeStructural" : "signalr.corruptionRemove.complete", complete.StageKey);
        Assert.Equal(first.OperationId, complete.OperationId);
        Assert.Equal(2L, complete.Context!["count"]);
        Assert.Equal(method == CorruptionDetectionMethod.Structural ? 2L : 9L, complete.Context["files"]);
        if (method == CorruptionDetectionMethod.Structural)
            Assert.Equal(5120L, complete.Context["bytesFreed"]);
        else
        {
            Assert.Equal(14L, complete.Context["logLines"]);
            Assert.Equal(17L, complete.Context["downloads"]);
            Assert.Equal(22L, complete.Context["logEntries"]);
        }
        var firstPositions = fixture.State.GetLogSourcePositions("default");
        var secondPositions = fixture.State.GetLogSourcePositions("secondary");
        if (method == CorruptionDetectionMethod.Structural)
        {
            Assert.Equal(20, firstPositions["access.log"]);
            Assert.Equal(7, firstPositions["steam-access.log"]);
            Assert.Equal(27, fixture.State.GetLogPosition("default"));
            Assert.Equal(30, fixture.State.GetLogTotalLines("default"));
            Assert.Equal(20, secondPositions["access.log"]);
            Assert.Equal(7, secondPositions["steam-access.log"]);
            Assert.Equal(27, fixture.State.GetLogPosition("secondary"));
            Assert.Equal(30, fixture.State.GetLogTotalLines("secondary"));
        }
        else
        {
            Assert.Equal(18, firstPositions["access.log"]);
            Assert.Equal(7, firstPositions["steam-access.log"]);
            Assert.Equal(25, fixture.State.GetLogPosition("default"));
            Assert.Equal(27, fixture.State.GetLogTotalLines("default"));
            Assert.Equal(10, secondPositions["access.log"]);
            Assert.Equal(7, secondPositions["steam-access.log"]);
            Assert.Equal(17, fixture.State.GetLogPosition("secondary"));
            Assert.Equal(19, fixture.State.GetLogTotalLines("secondary"));
        }
        var untouchedPositions = fixture.State.GetLogSourcePositions("untouched");
        Assert.Equal(40, untouchedPositions["access.log"]);
        Assert.Equal(9, untouchedPositions["steam-access.log"]);
        Assert.Equal(49, fixture.State.GetLogPosition("untouched"));
        Assert.Equal(70, fixture.State.GetLogTotalLines("untouched"));
        Assert.DoesNotContain(fixture.Messages.Progress, progress => progress.Status == "completed");
    }

    [Theory]
    [InlineData(CorruptionDetectionMethod.Structural, OperationStatus.Completed, false)]
    [InlineData(CorruptionDetectionMethod.Structural, OperationStatus.Failed, false)]
    [InlineData(CorruptionDetectionMethod.Structural, OperationStatus.Canceled, false)]
    [InlineData(CorruptionDetectionMethod.RepeatedMiss, OperationStatus.Completed, false)]
    [InlineData(CorruptionDetectionMethod.RepeatedMiss, OperationStatus.Failed, false)]
    [InlineData(CorruptionDetectionMethod.RepeatedMiss, OperationStatus.Canceled, false)]
    [InlineData(CorruptionDetectionMethod.Structural, OperationStatus.Completed, true)]
    [InlineData(CorruptionDetectionMethod.Structural, OperationStatus.Failed, true)]
    [InlineData(CorruptionDetectionMethod.Structural, OperationStatus.Canceled, true)]
    [InlineData(CorruptionDetectionMethod.RepeatedMiss, OperationStatus.Completed, true)]
    [InlineData(CorruptionDetectionMethod.RepeatedMiss, OperationStatus.Failed, true)]
    [InlineData(CorruptionDetectionMethod.RepeatedMiss, OperationStatus.Canceled, true)]
    public async Task ExternalWinner_FreezesNonzeroContributionBeforeLateProcessOutput(
        CorruptionDetectionMethod method, OperationStatus outcome, bool completedCheckpoint)
    {
        await using var fixture = new RemovalRun(method, transport: true, datasourceCount: 2);
        var bulkType = typeof(CacheController).GetNestedType("BulkCorruptionRemovalState", BindingFlags.NonPublic)!;
        var bulk = Activator.CreateInstance(bulkType)!;
        bulkType.GetProperty("ServiceCount")!.SetValue(bulk, 2);
        bulkType.GetField("ServiceIndex")!.SetValue(bulk, 1);
        var run = fixture.RunAsync(bulk: bulk);
        await fixture.Pipe!.ConnectAsync();
        await CompleteDatasourceAsync(fixture.Pipe, method, second: false);
        await fixture.Pipe.ConnectAsync();
        await fixture.Pipe.SendAsync(Live("accepted", 40, 8, 30));
        var accepted = await fixture.Messages.WaitProgressAsync("accepted");
        Assert.Equal(1, accepted.Context!["serviceIndex"]);
        Assert.Equal(2, accepted.Context["serviceCount"]);
        var operation = fixture.Tracker.GetOperation(accepted.OperationId)!;
        var metrics = Assert.IsType<RemovalMetrics>(operation.Metadata);
        fixture.Tracker.CompleteOperation(operation.Id, outcome == OperationStatus.Completed,
            error: outcome == OperationStatus.Failed ? "external failure" : null,
            canceled: outcome == OperationStatus.Canceled);
        var completedAt = operation.CompletedAt;
        var message = operation.Message;
        bulkType.GetField("ServiceIndex")!.SetValue(bulk, 2);
        if (completedCheckpoint)
            await CompleteDatasourceAsync(fixture.Pipe, method, second: true);
        else
            await fixture.Pipe.SendAsync(Live("late", 90, 99, 100), 0);
        if (outcome == OperationStatus.Canceled)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
        else
            Assert.Equal(outcome == OperationStatus.Completed, await run.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(outcome, operation.Status);
        Assert.Equal(completedAt, operation.CompletedAt);
        Assert.Equal(message, operation.Message);
        Assert.Equal(70, operation.PercentComplete);
        Assert.Equal(8, metrics.FilesProcessed);
        Assert.Equal(30, metrics.TotalFiles);
        Assert.DoesNotContain(fixture.Messages.Progress, progress => progress.StageKey == "late");
        var totals = Assert.IsType<CorruptionRemovalCounts>(bulkType.GetProperty("Totals")!.GetValue(bulk));
        Assert.Equal(1L, totals.UrlsRemoved);
        Assert.Equal(method == CorruptionDetectionMethod.Structural ? 1L : 2L, totals.FilesDeleted);
        Assert.Equal(method == CorruptionDetectionMethod.Structural ? 1024L : 0L, totals.BytesFreed);
        if (method == CorruptionDetectionMethod.RepeatedMiss)
        {
            Assert.Equal(3L, totals.LogLinesRemoved);
            Assert.Equal(4L, totals.DownloadsDeleted);
            Assert.Equal(5L, totals.LogEntriesDeleted);
        }
        Assert.Equal(outcome == OperationStatus.Completed ? 1 : 0, bulkType.GetField("SucceededServices")!.GetValue(bulk));
        Assert.Equal(outcome == OperationStatus.Failed ? 1 : 0, bulkType.GetField("FailedServices")!.GetValue(bulk));
        Assert.Equal(outcome == OperationStatus.Canceled, bulkType.GetField("Canceled")!.GetValue(bulk));
        Assert.Empty(fixture.Messages.Completions);
    }

    [Theory]
    [InlineData(CorruptionDetectionMethod.Structural, false)]
    [InlineData(CorruptionDetectionMethod.RepeatedMiss, false)]
    [InlineData(CorruptionDetectionMethod.Structural, true)]
    [InlineData(CorruptionDetectionMethod.RepeatedMiss, true)]
    public async Task ProcessAggregate_CapturesNonzeroServiceContributionsAndFinalIdentity(
        CorruptionDetectionMethod method, bool failSecond)
    {
        await using var fixture = new RemovalRun(method, transport: true, datasourceCount: 2);
        var startedId = RequireImmediateRemoval(await fixture.Controller.RemoveAllCorruptedChunksAsync(CancellationToken.None, fixture.ScanId));
        Guid lastId = default;
        for (var serviceIndex = 1; serviceIndex <= 2; serviceIndex++)
        {
            await fixture.Pipe!.ConnectAsync();
            await fixture.Pipe.SendAsync(Live("service", 25, 3, 20));
            var progress = await fixture.Messages.WaitProgressAsync("service");
            lastId = progress.OperationId;
            if (serviceIndex == 1) Assert.Equal(startedId, lastId);
            Assert.Equal(serviceIndex, progress.Context!["serviceIndex"]);
            Assert.Equal(2, progress.Context["serviceCount"]);
            await CompleteDatasourceAsync(fixture.Pipe, method, second: false);
            await fixture.Pipe.ConnectAsync();
            if (failSecond && serviceIndex == 2)
                fixture.Tracker.CompleteOperation(lastId, false, error: "external failure");
            await CompleteDatasourceAsync(fixture.Pipe, method, second: true);
        }
        var aggregate = await fixture.Messages.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(fixture.Messages.Completions);
        Assert.Equal("all", aggregate.Service);
        Assert.Equal(lastId, aggregate.OperationId);
        Assert.Equal(!failSecond, aggregate.Success);
        Assert.Equal(method.ToWireString(), aggregate.DetectionMethod);
        Assert.Equal(failSecond ? 3L : 4L, aggregate.Context!["count"]);
        Assert.Equal(method == CorruptionDetectionMethod.Structural
            ? (failSecond ? "signalr.corruptionRemove.allCompleteWithFailuresStructural" : "signalr.corruptionRemove.allCompleteStructural")
            : (failSecond ? "signalr.corruptionRemove.allCompleteWithFailures" : "signalr.corruptionRemove.allComplete"), aggregate.StageKey);
        Assert.Equal(2, aggregate.Context["serviceCount"]);
        if (failSecond) Assert.Equal(1, aggregate.Context["failedCount"]);
        if (method == CorruptionDetectionMethod.Structural)
        {
            Assert.Equal(failSecond ? 3L : 4L, aggregate.Context["files"]);
            Assert.Equal(failSecond ? 6144L : 10240L, aggregate.Context["bytesFreed"]);
        }
        else
        {
            Assert.Equal(failSecond ? 11L : 18L, aggregate.Context["files"]);
            Assert.Equal(failSecond ? 17L : 28L, aggregate.Context["logLines"]);
            Assert.Equal(failSecond ? 21L : 34L, aggregate.Context["downloads"]);
            Assert.Equal(failSecond ? 27L : 44L, aggregate.Context["logEntries"]);
        }
        var captured = JsonSerializer.Serialize(aggregate);
        var next = fixture.Tracker.RegisterOperation(OperationType.CorruptionRemoval, "next", new CancellationTokenSource());
        fixture.Messages.Resume.TrySetResult();
        Assert.Equal(captured, JsonSerializer.Serialize(aggregate));
        Assert.False(fixture.Tracker.GetOperation(next)!.Status.IsTerminal());
        fixture.Tracker.CompleteOperation(next, false, canceled: true);
    }

    [Theory]
    [InlineData(CorruptionDetectionMethod.Structural)]
    [InlineData(CorruptionDetectionMethod.RepeatedMiss)]
    public async Task ProcessAggregate_AFailedFirstServiceTurnsTheSummaryCardAmber(CorruptionDetectionMethod method)
    {
        await using var fixture = new RemovalRun(method, transport: true, datasourceCount: 2);
        var startedId = RequireImmediateRemoval(await fixture.Controller.RemoveAllCorruptedChunksAsync(CancellationToken.None, fixture.ScanId));
        Guid firstId = default;
        Guid lastId = default;
        for (var serviceIndex = 1; serviceIndex <= 2; serviceIndex++)
        {
            await fixture.Pipe!.ConnectAsync();
            await fixture.Pipe.SendAsync(Live("service", 25, 3, 20));
            var progress = await fixture.Messages.WaitProgressAsync("service");
            lastId = progress.OperationId;
            if (serviceIndex == 1)
            {
                firstId = lastId;
                Assert.Equal(startedId, firstId);
            }
            await CompleteDatasourceAsync(fixture.Pipe, method, second: false);
            await fixture.Pipe.ConnectAsync();
            if (serviceIndex == 1)
                fixture.Tracker.CompleteOperation(lastId, false, error: "external failure");
            await CompleteDatasourceAsync(fixture.Pipe, method, second: true);
        }

        var aggregate = await fixture.Messages.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(lastId, aggregate.OperationId);
        Assert.False(aggregate.Success);
        // The failed first service keeps its own red card; the summary's card, the second service's, is amber.
        Assert.Equal("failed", Assert.Single(fixture.Tracker.GetRuns().Runs, run => run.OperationId == firstId).Status);
        var row = Assert.Single(fixture.Tracker.GetRuns().Runs, run => run.OperationId == lastId);
        Assert.Equal("completed", row.Status);
        var warning = Assert.Single(row.Warnings);
        Assert.Equal("common.notifications.warnings.servicesFailed", warning.StageKey);
        Assert.Equal(1, warning.Context["failedCount"]);
        Assert.Equal(2, warning.Context["serviceCount"]);
        Assert.True(row.Retained);
        // The record keeps the same warning, so a restart before the card is dismissed ends it amber too.
        var repair = await fixture.WaitForCompletedRepairAsync(lastId);
        Assert.Equal("common.notifications.warnings.servicesFailed", Assert.Single(repair.Warnings!).StageKey);
        fixture.Messages.Resume.TrySetResult();
    }

    [Fact]
    public async Task ACorruptionRemovalThatFailedOnOneDatasourceEndsAmberAsync()
    {
        await using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural, transport: true, datasourceCount: 2);
        var run = fixture.RunAsync();
        await fixture.Pipe!.ConnectAsync();
        await fixture.Pipe.SendAsync(Live("service", 25, 3, 20));
        var progress = await fixture.Messages.WaitProgressAsync("service");
        await fixture.Pipe.SendAsync(Completion(CorruptionDetectionMethod.Structural, second: false), 0);
        await fixture.Pipe.ConnectAsync();
        // The same failed checkpoint and exit code a removal child writes when its datasource cannot be cleaned.
        await fixture.Pipe.SendAsync("""{"status":"failed","stageKey":"failed","percentComplete":25,"filesProcessed":3,"totalFiles":20,"context":{"errorDetail":"disk unavailable"}}""", 7);

        Assert.True(await run.WaitAsync(TimeSpan.FromSeconds(10)));

        var row = Assert.Single(fixture.Tracker.GetRuns().Runs, item => item.OperationId == progress.OperationId);
        Assert.Equal("completed", row.Status);
        var warning = Assert.Single(row.Warnings);
        Assert.Equal("common.notifications.warnings.datasourcesFailed", warning.StageKey);
        Assert.Equal("secondary", warning.Context["datasources"]);
        var repair = await fixture.WaitForCompletedRepairAsync(progress.OperationId);
        Assert.Equal(OperationStatus.Completed, repair.Outcome);
        Assert.Equal("common.notifications.warnings.datasourcesFailed", Assert.Single(repair.Warnings!).StageKey);
        fixture.Messages.Resume.TrySetResult();
    }

    [Fact]
    public async Task AForceStopThatLandsDuringACorruptionRemovalsSaveEndsGreenWithItsCountsAsync()
    {
        await using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural, transport: true);
        var operationId = Guid.Empty;
        fixture.Messages.OnStarted = id => operationId = id;
        var cancellation = new OperationCancellationService(
            fixture.Tracker,
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            fixture.States,
            NullLogger<OperationCancellationService>.Instance);
        Task<bool>? stop = null;
        // The force stop starts inside the removal's own outcome save and waits for the repair gate behind it.
        fixture.State.OnRepairWrite = contents =>
        {
            if (stop is not null) return;
            var repairs = JsonSerializer.Deserialize<List<OperationRepair>>(contents)!;
            if (!repairs.Any(repair => repair.Id == operationId && repair.Outcome == OperationStatus.Completed)) return;
            stop = Task.Run(() => cancellation.ForceKillAsync(operationId));
            SpinWait.SpinUntil(() => fixture.Tracker.GetOperation(operationId)!.Canceled, TimeSpan.FromSeconds(10));
        };
        var run = fixture.RunAsync();
        await fixture.Pipe!.ConnectAsync();
        await fixture.Pipe.SendAsync(Live("running", 25, 3, 20));
        await fixture.Messages.WaitProgressAsync("running");
        await fixture.Pipe.SendAsync(Completion(CorruptionDetectionMethod.Structural, second: false), 0);

        // The force stop set the run's cancel mark, so the core reports the person's stop; the one-service caller ignores it.
        await Assert.ThrowsAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(await stop!.WaitAsync(TimeSpan.FromSeconds(10)));
        var complete = await fixture.Messages.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(complete.Success);
        Assert.False(complete.Canceled);
        Assert.Equal(1L, complete.Context!["count"]);
        Assert.Equal(1L, complete.Context["files"]);
        Assert.Equal(1024L, complete.Context["bytesFreed"]);
        Assert.Equal(OperationStatus.Completed, fixture.Tracker.GetOperation(operationId)!.Status);
        fixture.Messages.Resume.TrySetResult();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task XWhileACorruptionRemovalPreparesItsRepairEndsItCanceledAsync(bool removeAll)
    {
        await using var fixture = new RemovalRun(CorruptionDetectionMethod.Structural);
        // The repair owner admits one repair change at a time; holding its gate keeps the removal in its prepare step.
        var gate = (SemaphoreSlim)typeof(OperationStateService)
            .GetField("_admissionGate", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(fixture.States)!;
        await gate.WaitAsync();
        var gateHeld = true;
        try
        {
            var selection = await fixture.Detection.GetRemovalSelectionAsync(fixture.ScanId, "steam");
            var bulkType = typeof(CacheController).GetNestedType("BulkCorruptionRemovalState", BindingFlags.NonPublic)!;
            object? bulk = null;
            if (removeAll)
            {
                bulk = Activator.CreateInstance(bulkType)!;
                bulkType.GetProperty("ServiceCount")!.SetValue(bulk, 2);
                bulkType.GetField("ServiceIndex")!.SetValue(bulk, 1);
            }
            var registeredId = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
            Action<Guid> registered = id => registeredId.TrySetResult(id);
            var core = typeof(CacheController).GetMethod("RunCorruptionRemovalCoreAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var run = (Task<bool>)core.Invoke(fixture.Controller, [selection, fixture.Datasources, registered, bulk])!;
            var operationId = await registeredId.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotEqual(Guid.Empty, operationId);

            fixture.Tracker.CancelOperation(operationId);
            gate.Release();
            gateHeld = false;

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
            var operation = fixture.Tracker.GetOperation(operationId)!;
            Assert.Equal(OperationStatus.Canceled, operation.Status);
            Assert.True(operation.Canceled);
            if (removeAll)
            {
                Assert.True((bool)bulkType.GetField("Canceled")!.GetValue(bulk)!);
                Assert.Equal(operationId, bulkType.GetField("LastOperationId")!.GetValue(bulk));
            }
        }
        finally
        {
            if (gateHeld) gate.Release();
        }
    }

    [Theory]
    [InlineData(CorruptionDetectionMethod.Structural)]
    [InlineData(CorruptionDetectionMethod.RepeatedMiss)]
    public async Task RunningProcess_CancellationStopsTheChildAndCompletesOnce(CorruptionDetectionMethod method)
    {
        await using var fixture = new RemovalRun(method, transport: true);
        var run = fixture.RunAsync();
        await fixture.Pipe!.ConnectAsync();
        // The cache step holds no log lock and prepares no reopen for the logs it never touches.
        await Assert.ThrowsAsync<TimeoutException>(() => fixture.States
            .WaitForLogStepAsync(active: true, CancellationToken.None)
            .WaitAsync(TimeSpan.FromMilliseconds(200)));
        Assert.Empty(Directory.EnumerateFiles(fixture.OperationsDirectory, "nginx_log_check_*"));
        await fixture.Pipe.SendAsync(Live("running", 25, 3, 20));
        var progress = await fixture.Messages.WaitProgressAsync("running");
        fixture.Tracker.CancelOperation(progress.OperationId);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
        var complete = Assert.Single(fixture.Messages.Completions);
        Assert.True(complete.Canceled);
        Assert.Null(complete.Error);
        Assert.Equal(progress.OperationId, complete.OperationId);
        Assert.Single(fixture.Messages.Progress);
        await fixture.Pipe.WaitForExitAsync();
        var repair = await fixture.WaitForCompletedRepairAsync(progress.OperationId);
        Assert.Equal(OperationStatus.Canceled, repair.Outcome);
        var source = Assert.Single(repair.Sources);
        Assert.False(source.LogRewriteStarted);
        Assert.False(source.LogPositionsKept);
    }

    [Fact]
    public async Task RepeatedMissLogStep_WaitsBehindAnotherStepThenRewritesUnderTheLock()
    {
        await using var fixture = new RemovalRun(CorruptionDetectionMethod.RepeatedMiss, transport: true);
        var other = fixture.Tracker.RegisterOperation(
            OperationType.EvictionRemoval,
            "Other removal",
            new CancellationTokenSource());
        var run = fixture.RunAsync();
        await fixture.Pipe!.ConnectAsync();
        Assert.Equal("remove", fixture.Pipe.Command);
        var operationId = Assert.Single(fixture.Tracker.GetActiveOperations(OperationType.CorruptionRemoval)).Id;
        var held = await fixture.States.LockLogFilesAsync(
            other,
            OperationType.EvictionRemoval,
            LogFileLockKind.Rewrite,
            CancellationToken.None);
        await fixture.Pipe.SendAsync(Completion(CorruptionDetectionMethod.RepeatedMiss, second: false), 0);

        // The log step waits for the other job's step and names it on the card.
        await WaitUntilAsync(() => fixture.Tracker.GetOperation(operationId)?.BlockedByName == "Other removal");
        await held.DisposeAsync();
        await fixture.Pipe.ConnectAsync();
        Assert.Equal("remove-logs", fixture.Pipe.Command);
        await fixture.States.WaitForLogStepAsync(active: true, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        await fixture.Pipe.SendAsync(LogCompletion(second: false), 0);

        Assert.True(await run.WaitAsync(TimeSpan.FromSeconds(10)));
        var complete = Assert.Single(fixture.Messages.Completions);
        Assert.Equal(3L, complete.Context!["logLines"]);
        Assert.Equal(5L, complete.Context["logEntries"]);
        var repair = await fixture.WaitForCompletedRepairAsync(operationId);
        var source = Assert.Single(repair.Sources);
        Assert.True(source.NativeCompletionAccepted);
        Assert.True(source.LogRewriteStarted);
        Assert.True(source.LogPositionsKept);
        Assert.Equal(2L, source.CorruptionCounts!.FilesDeleted);
        Assert.Equal(3L, source.CorruptionCounts.LogLinesRemoved);
        Assert.Equal(4L, source.CorruptionCounts.DownloadsDeleted);
        Assert.Equal(5L, source.CorruptionCounts.LogEntriesDeleted);
        Assert.Equal(5UL, repair.Removal!.LogEntriesRemoved);
        Assert.False(File.Exists(CorruptionDetectionService.EvidenceFilePath(
            fixture.OperationsDirectory, operationId, "default")));
        fixture.Tracker.CompleteOperation(other, true);
    }

    [Fact]
    public async Task ForceStopInsideTheLogStep_IsRedoneFromTheKeptEvidence()
    {
        await using var fixture = new RemovalRun(CorruptionDetectionMethod.RepeatedMiss, transport: true);
        var run = fixture.RunAsync();
        await fixture.Pipe!.ConnectAsync();
        var operationId = Assert.Single(fixture.Tracker.GetActiveOperations(OperationType.CorruptionRemoval)).Id;
        await fixture.Pipe.SendAsync(Completion(CorruptionDetectionMethod.RepeatedMiss, second: false), 0);
        await fixture.Pipe.ConnectAsync();
        Assert.Equal("remove-logs", fixture.Pipe.Command);

        fixture.Tracker.ForceKillOperation(operationId);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));

        // The repair finishes the step that started, from the same evidence file.
        var evidence = await fixture.Pipe.ConnectAsync();
        Assert.Equal("remove-logs", fixture.Pipe.Command);
        Assert.Equal("default", evidence.Datasource);
        await fixture.Pipe.SendAsync(LogCompletion(second: false), 0);
        var repair = await fixture.WaitForCompletedRepairAsync(operationId);
        var source = Assert.Single(repair.Sources);
        Assert.True(source.LogRewriteStarted);
        Assert.True(source.LogPositionsKept);
        Assert.Equal(3L, source.CorruptionCounts!.LogLinesRemoved);
        Assert.Equal(5UL, repair.Removal!.LogEntriesRemoved);
        Assert.False(File.Exists(CorruptionDetectionService.EvidenceFilePath(
            fixture.OperationsDirectory, operationId, "default")));
    }

    [Fact]
    public async Task ARedoneLogStepStoppedForSilenceEndsTheRepairOnTheStopKey()
    {
        await using var fixture = new RemovalRun(CorruptionDetectionMethod.RepeatedMiss, transport: true);
        var owner = (CorruptionRepairOwner)fixture.States;
        owner.RetryAtOnce = true;
        owner.SilenceLimit = TimeSpan.FromSeconds(2);
        var run = fixture.RunAsync();
        await fixture.Pipe!.ConnectAsync();
        var operationId = Assert.Single(fixture.Tracker.GetActiveOperations(OperationType.CorruptionRemoval)).Id;
        await fixture.Pipe.SendAsync(Completion(CorruptionDetectionMethod.RepeatedMiss, second: false), 0);
        await fixture.Pipe.ConnectAsync();
        Assert.Equal("remove-logs", fixture.Pipe.Command);
        fixture.Tracker.ForceKillOperation(operationId);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));

        // Every attempt redoes the log step, whose child publishes its log result and then prints nothing,
        // so the silence limit stops it. The next child is accepted only after the attempt counted its failure.
        DateTime? retryAt = null;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            await fixture.Pipe.ConnectAsync();
            Assert.Equal("remove-logs", fixture.Pipe.Command);
            await fixture.Pipe.PublishAsync();
            if (attempt < 3)
            {
                var previous = retryAt;
                await WaitUntilAsync(() =>
                {
                    retryAt = fixture.States.GetPendingRepairs().Single(pending => pending.Id == operationId).RetryAtUtc;
                    return retryAt != previous;
                });
            }
        }

        await WaitUntilAsync(() => fixture.Tracker.GetOperation(operationId)?.RepairError is not null);
        Assert.Equal(RustProcessHelper.SilenceStopStageKey, fixture.Tracker.GetOperation(operationId)!.RepairError);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALogStepRedoneAfterTheLogLayoutChangedRunsWithTheLaunchSchemeAsync(bool mixed)
    {
        // `remove-logs` over files that hold no evidence line: nothing removed, no stem counted, no row
        // matched (cache_corruption.rs run_remove_logs; a stem is counted only when it lost a line,
        // log_purge.rs rewrite_matching_log_entries_outcome).
        const string noLineRemoved = """{"status":"completed","stageKey":"signalr.gameRemove.finalizing","context":{"service":"steam","logLines":0,"logLinesBySource":{},"logLinesBeforePositionBySource":{},"downloads":0,"logEntries":0},"percentComplete":100,"filesProcessed":1,"totalFiles":1}""";
        await using var fixture = new RemovalRun(CorruptionDetectionMethod.RepeatedMiss, transport: true);
        var datasource = Assert.Single(fixture.Datasources);
        // Read from the log files, as a datasource with no configured scheme is: access.log alone reads monolithic.
        datasource.SchemeOverride = DatasourceSchemeOverride.Auto;
        var run = fixture.RunAsync();
        await fixture.Pipe!.ConnectAsync();
        var operationId = Assert.Single(fixture.Tracker.GetActiveOperations(OperationType.CorruptionRemoval)).Id;
        await fixture.Pipe.SendAsync(Completion(CorruptionDetectionMethod.RepeatedMiss, second: false), 0);
        await fixture.Pipe.ConnectAsync();
        Assert.Equal("remove-logs", fixture.Pipe.Command);
        // While the log step runs, a per-service log appears beside access.log (both layouts) or the log
        // folder is emptied (no layout), and the job is force stopped inside its log step.
        if (mixed)
        {
            File.WriteAllText(Path.Combine(datasource.LogPath, "steam-access.log"), string.Empty);
        }
        else
        {
            File.Delete(Path.Combine(datasource.LogPath, "access.log"));
        }
        fixture.Tracker.ForceKillOperation(operationId);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));

        // The repair redoes the step from the kept evidence with the scheme stored when the job was prepared.
        await fixture.Pipe.ConnectAsync();
        Assert.Equal("remove-logs", fixture.Pipe.Command);
        await fixture.Pipe.SendAsync(noLineRemoved, 0);
        var repair = await fixture.WaitForCompletedRepairAsync(operationId);
        var source = Assert.Single(repair.Sources);
        Assert.Equal("monolithic", source.KeyScheme);
        Assert.True(source.LogRewriteStarted);
        Assert.True(source.LogPositionsKept);
        Assert.False(File.Exists(CorruptionDetectionService.EvidenceFilePath(
            fixture.OperationsDirectory, operationId, "default")));
    }

    [Fact]
    public async Task CancelDuringRemoveLogsIsStoredAsACancelAsync()
    {
        await using var fixture = new RemovalRun(CorruptionDetectionMethod.RepeatedMiss, transport: true);
        var run = fixture.RunAsync();
        await fixture.Pipe!.ConnectAsync();
        var operationId = Assert.Single(fixture.Tracker.GetActiveOperations(OperationType.CorruptionRemoval)).Id;
        await fixture.Pipe.SendAsync(Completion(CorruptionDetectionMethod.RepeatedMiss, second: false), 0);
        await fixture.Pipe.ConnectAsync();
        Assert.Equal("remove-logs", fixture.Pipe.Command);

        // The stopped child publishes no result for the log it was rewriting.
        fixture.Tracker.CancelOperation(operationId);
        var complete = await fixture.Messages.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(complete.Canceled, complete.Error);
        Assert.Null(complete.Error);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));

        // The repair finishes the step that started, from the same evidence file.
        await fixture.Pipe.ConnectAsync();
        Assert.Equal("remove-logs", fixture.Pipe.Command);
        await fixture.Pipe.SendAsync(LogCompletion(second: false), 0);
        var repair = await fixture.WaitForCompletedRepairAsync(operationId);
        Assert.Equal(OperationStatus.Canceled, repair.Outcome);
        var source = Assert.Single(repair.Sources);
        Assert.True(source.LogRewriteStarted);
        Assert.True(source.LogPositionsKept);
    }

    [Fact]
    public async Task FailureAfterTheCacheStep_RollsTheLogStepForwardOnce()
    {
        await using var fixture = new RemovalRun(CorruptionDetectionMethod.RepeatedMiss, transport: true);
        var run = fixture.RunAsync();
        await fixture.Pipe!.ConnectAsync();
        var operationId = Assert.Single(fixture.Tracker.GetActiveOperations(OperationType.CorruptionRemoval)).Id;
        // The acceptance write fails, so the job fails after `remove` and before its log step.
        fixture.State.FailNextRepairWrite = true;
        await fixture.Pipe.SendAsync(Completion(CorruptionDetectionMethod.RepeatedMiss, second: false), 0);
        Assert.False(await run.WaitAsync(TimeSpan.FromSeconds(10)));

        await fixture.Pipe.ConnectAsync();
        Assert.Equal("remove-logs", fixture.Pipe.Command);
        await fixture.Pipe.SendAsync(LogCompletion(second: false), 0);
        var repair = await fixture.WaitForCompletedRepairAsync(operationId);
        Assert.Equal(OperationStatus.Failed, repair.Outcome);
        var source = Assert.Single(repair.Sources);
        Assert.True(source.NativeCompletionAccepted);
        Assert.True(source.LogRewriteStarted);
        Assert.True(source.LogPositionsKept);
        Assert.Equal(1L, source.CorruptionCounts!.UrlsRemoved);
        Assert.Equal(2L, source.CorruptionCounts.FilesDeleted);
        Assert.Equal(3L, source.CorruptionCounts.LogLinesRemoved);
        Assert.Equal(5UL, repair.Removal!.LogEntriesRemoved);
        Assert.Equal("signalr.corruptionRemove.failed.generic", repair.Removal.StageKey);
    }

    [Theory]
    [InlineData(CorruptionDetectionMethod.Structural)]
    [InlineData(CorruptionDetectionMethod.RepeatedMiss)]
    public async Task ProcessFailure_PreservesStderrAndAcceptedFailureDetail(CorruptionDetectionMethod method)
    {
        await using var fixture = new RemovalRun(method, transport: true);
        var run = fixture.RunAsync();
        await fixture.Pipe!.ConnectAsync();
        await fixture.Pipe.SendAsync("""{"status":"failed","stageKey":"failed","percentComplete":25,"filesProcessed":3,"totalFiles":20,"context":{"errorDetail":"disk unavailable"}}""", 7);
        var progress = await fixture.Messages.WaitProgressAsync("failed");
        Assert.Equal("disk unavailable", Assert.IsType<JsonElement>(progress.Context!["errorDetail"]).GetString());
        Assert.False(await run.WaitAsync(TimeSpan.FromSeconds(10)));
        var complete = Assert.Single(fixture.Messages.Completions);
        Assert.False(complete.Success);
        Assert.False(complete.Canceled);
        // The ending is a key; the process's own text travels as its value.
        Assert.Equal("signalr.corruptionRemove.error.fatal", complete.StageKey);
        Assert.Contains("Commanded corruption process failure", Assert.IsType<string>(complete.Context!["errorDetail"]));
        // The saved record is what a restart redraws the card from: the same key, with the text as its value.
        var repair = await fixture.WaitForCompletedRepairAsync(complete.OperationId!.Value);
        Assert.Equal("signalr.corruptionRemove.error.fatal", repair.Error);
        Assert.Contains("Commanded corruption process failure", repair.FailureReason?.Context["errorDetail"]?.ToString());
        await fixture.Pipe.WaitForExitAsync();
    }

    [Fact]
    public async Task ChildThatNeverConnects_TimesOutAndTeardownKeepsThatTimeout()
    {
        var fixture = new RemovalRun(CorruptionDetectionMethod.Structural, transport: true);
        var run = fixture.RunAsync();
        await fixture.Pipe!.ConnectAsync();
        await fixture.Pipe.SendAsync(Completion(CorruptionDetectionMethod.Structural, second: false), 0);
        Assert.True(await run.WaitAsync(TimeSpan.FromSeconds(10)));
        await fixture.Pipe.WaitForExitAsync();

        // No second child starts, so the wait for one times out; teardown must not replace that timeout with its own error.
        await Assert.ThrowsAsync<TimeoutException>(fixture.Pipe.ConnectAsync);
        Assert.Null(await Record.ExceptionAsync(() => fixture.DisposeAsync().AsTask()));
    }

    private static string Live(string stage, double percent, int files, int total) =>
        JsonSerializer.Serialize(new { status = "running", stageKey = stage, percentComplete = percent, filesProcessed = files, totalFiles = total });

    private static string Completion(CorruptionDetectionMethod method, bool second) => method == CorruptionDetectionMethod.Structural
        ? second
            ? """{"status":"completed","percentComplete":100,"context":{"detectionMethod":"structural","count":1,"files":1,"alreadyMissing":0,"healed":0,"keyVerificationSkipped":0,"bytesFreed":4096}}"""
            : """{"status":"completed","percentComplete":100,"context":{"detectionMethod":"structural","count":1,"files":1,"alreadyMissing":0,"healed":0,"keyVerificationSkipped":0,"bytesFreed":1024}}"""
        : second
            ? """{"status":"completed","percentComplete":100,"context":{"count":1,"files":7}}"""
            : """{"status":"completed","percentComplete":100,"context":{"count":1,"files":2}}""";

    // The final checkpoint of `remove-logs`: the log counts and the removed lines per stem.
    private static string LogCompletion(bool second) => second
        ? """{"status":"completed","percentComplete":100,"context":{"logLines":11,"downloads":13,"logEntries":17,"logLinesBySource":{"access.log":10,"steam-access.log":1},"logLinesBeforePositionBySource":{"access.log":10,"steam-access.log":0}}}"""
        : """{"status":"completed","percentComplete":100,"context":{"logLines":3,"downloads":4,"logEntries":5,"logLinesBySource":{"access.log":2,"steam-access.log":1},"logLinesBeforePositionBySource":{"access.log":2,"steam-access.log":0}}}""";

    // Ends one datasource: its `remove` and, for a repeated-miss removal, the `remove-logs` after it.
    private static async Task CompleteDatasourceAsync(RemovalPipe pipe, CorruptionDetectionMethod method, bool second)
    {
        await pipe.SendAsync(Completion(method, second), 0);
        if (method == CorruptionDetectionMethod.RepeatedMiss)
        {
            await pipe.ConnectAsync();
            Assert.Equal("remove-logs", pipe.Command);
            await pipe.SendAsync(LogCompletion(second), 0);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 400 && !condition(); attempt++)
        {
            await Task.Delay(25);
        }
        Assert.True(condition());
    }

    internal sealed class RemovalRun : IDisposable, IAsyncDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "corruption-terminal-" + Guid.NewGuid().ToString("N"));
        public Guid ScanId { get; } = Guid.NewGuid();
        public UnifiedOperationTracker Tracker { get; }
        public CorruptionDetectionService Detection { get; }
        public CacheController Controller { get; }
        public OperationConflictChecker Checker { get; }
        public OperationWaitlistService Queue { get; }
        public TestDbContextFactory Contexts { get; }
        public RemovalMessages Messages { get; }
        public OperationStateService States => _operationStateService;
        public OperationRepairTests.FailingStateService State { get; }
        public string OperationsDirectory => Path.Combine(_root, "GetOperationsDirectory");
        public List<ResolvedDatasource> Datasources { get; }
        public RemovalPipe? Pipe { get; }
        private readonly List<Task> _runs = [];
        private readonly ServiceProvider _services;
        private readonly OperationStateService _operationStateService;
        private readonly HostLifetime _lifetime = new();
        private readonly string[] _scanServices;

        public RemovalRun(CorruptionDetectionMethod method, bool transport = false, int datasourceCount = 1,
            string schemeOverride = DatasourceSchemeOverrideValues.Monolithic, string[]? services = null,
            bool secondCallerBarrier = false)
        {
            Directory.CreateDirectory(_root);
            Directory.CreateDirectory(Path.Combine(_root, "cache"));
            Directory.CreateDirectory(Path.Combine(_root, "logs"));
            Directory.CreateDirectory(Path.Combine(_root, "GetOperationsDirectory"));
            var paths = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
            ((PathResolverProxy)(object)paths).Root = _root;
            var settings = new Dictionary<string, string?> { ["NginxLogRotation:Enabled"] = "false" };
            for (var index = 0; index < datasourceCount; index++)
            {
                var name = index == 0 ? "default" : "secondary";
                var cachePath = Path.Combine(_root, name, "cache");
                var logPath = Path.Combine(_root, name, "logs");
                Directory.CreateDirectory(cachePath);
                Directory.CreateDirectory(logPath);
                File.WriteAllText(Path.Combine(logPath, "access.log"), "[steam] fixture\n");
                settings[$"LanCache:DataSources:{index}:Name"] = name;
                settings[$"LanCache:DataSources:{index}:CachePath"] = cachePath;
                settings[$"LanCache:DataSources:{index}:LogPath"] = logPath;
                settings[$"LanCache:DataSources:{index}:Enabled"] = "true";
                settings[$"LanCache:DataSources:{index}:SchemeOverride"] = schemeOverride;
            }
            if (transport)
            {
                Pipe = new RemovalPipe(Path.Combine(_root, "GetOperationsDirectory"));
                var executable = Path.Combine(AppContext.BaseDirectory, "corruption-process",
                    OperatingSystem.IsWindows() ? "CorruptionProcess.exe" : "CorruptionProcess");
                Assert.True(File.Exists(executable), $"Built corruption process is missing: {executable}");
                var forwarded = DispatchProxy.Create<IPathResolver, RemovalPaths>();
                ((RemovalPaths)(object)forwarded).Inner = paths;
                ((RemovalPaths)(object)forwarded).Executable = executable;
                paths = forwarded;
            }
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            var sources = new DatasourceService(configuration, paths, NullLogger<DatasourceService>.Instance);
            Datasources = sources.GetDatasources().ToList();
            var capability = new DatasourceCapabilityService(sources);
            var contexts = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase("corruption-terminal-" + ScanId)
                .ConfigureWarnings(warnings => warnings.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
                .Options);
            Contexts = contexts;
            _scanServices = services ?? ["steam", "epicgames"];
            AddScan(ScanId, method, DateTime.Parse("2026-07-12T00:00:00Z", null, System.Globalization.DateTimeStyles.AdjustToUniversal));
            var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
            Tracker = new UnifiedOperationTracker(processManager, NullLogger<UnifiedOperationTracker>.Instance);
            var notifications = DispatchProxy.Create<ISignalRNotificationService, RemovalMessages>();
            Messages = (RemovalMessages)(object)notifications;
            Messages.Tracker = Tracker;
            var rust = new RustProcessHelper(NullLogger<RustProcessHelper>.Instance, processManager, paths, Tracker);
            State = OperationRepairTests.CreateFailingStateService(_root);
            // A removal's start resolves the cache service from a scope to mark the Cache Size figure, as in production.
            CacheManagementService? cache = null;
            _services = new ServiceCollection().AddSingleton(_ => cache!).BuildServiceProvider();
            var operationStateService = new CorruptionRepairOwner(
                NullLogger<OperationStateService>.Instance,
                configuration,
                State,
                _services.GetRequiredService<IServiceScopeFactory>(),
                _lifetime,
                processManager,
                Tracker);
            _operationStateService = operationStateService;
            _operationStateService.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
            var nginx = new NginxLogRotationService(NullLogger<NginxLogRotationService>.Instance,
                configuration, processManager, paths);
            Detection = new CorruptionDetectionService(NullLogger<CorruptionDetectionService>.Instance,
                configuration, paths, rust, notifications, sources, contexts, _operationStateService, Tracker, capability, CacheScanGateHarness.Idle(),
                nginx, State, new OperationConflictChecker(Tracker, _operationStateService, NullLogger<OperationConflictChecker>.Instance));
            operationStateService.Service = Detection;
            cache = new CacheManagementService(configuration, NullLogger<CacheManagementService>.Instance,
                paths, rust, nginx, sources, State, contexts, null!, Tracker, notifications,
                DispatchProxy.Create<ILancacheEnvFileReader, NullReturningProxy>(),
                DispatchProxy.Create<IOperationConflictChecker, NullReturningProxy>(), capability, CacheScanGateHarness.Idle(),
                _operationStateService, null!);
            Checker = new OperationConflictChecker(Tracker, _operationStateService, NullLogger<OperationConflictChecker>.Instance);
            // The queue and the controller share the barrier, so every check either of them makes meets the other.
            IOperationConflictChecker conflicts = secondCallerBarrier ? new SecondCallerBarrier(Checker) : Checker;
            Queue = new OperationWaitlistService(Tracker, conflicts, NullLogger<OperationWaitlistService>.Instance);
            Controller = new CacheController(cache, null!, Detection, NullLogger<CacheController>.Instance,
                paths, notifications, rust, nginx, Tracker, sources, contexts, null!,
                conflicts, Queue, capability, CacheScanGateHarness.Idle(), null!, _operationStateService, State, null!);
            // The removal route reads its query, as a request over HTTP does.
            Controller.ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() };
        }

        // Stores a scan holding one candidate per service and datasource, with the evidence its method records.
        public void AddScan(Guid scanId, CorruptionDetectionMethod method, DateTime startedAtUtc)
        {
            var services = _scanServices;
            var datasourceCount = Datasources.Count;
            using var db = Contexts.CreateDbContext();
            db.CachedCorruptionScans.Add(new CachedCorruptionScan
            {
                ScanId = scanId, ContractVersion = 4, IsCurrent = true,
                DetectionMode = method == CorruptionDetectionMethod.Structural ? CorruptionDetectionMode.Structural : CorruptionDetectionMode.RepeatedMiss,
                Threshold = 3, LookbackDays = 30, StartedAtUtc = startedAtUtc, CompletedAtUtc = startedAtUtc
            });
            var projection = new CachedCorruptionProjection
            {
                Settings = method == CorruptionDetectionMethod.Structural
                    ? new CorruptionScanSettings { MinimumStableAgeSeconds = 600, MaximumPrefixBytes = 65_535 }
                    : new CorruptionScanSettings { Threshold = 3, LookbackDays = 30 },
                Coverage = method == CorruptionDetectionMethod.Structural ? new CorruptionScanCoverage { FilesSeen = services.Length * datasourceCount, FilesChecked = services.Length * datasourceCount } : null,
                DetectionCounts = new Dictionary<string, long> { [method.ToWireString()] = services.Length * datasourceCount }
            };
            db.CachedCorruptionDetections.Add(new CachedCorruptionDetection
            {
                ScanId = scanId, ServiceName = "__scan_projection__", DatasourceName = "__aggregate__",
                CandidatesJson = JsonSerializer.Serialize(projection, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            });
            foreach (var service in services)
            foreach (var datasource in Datasources)
            {
                CorruptionEvidence evidence = method == CorruptionDetectionMethod.Structural
                    ? new StructuralCorruptionEvidence
                    {
                        Issues = [StructuralCorruptionIssue.EmptyCacheFile], CacheKeyEncoding = "hex",
                        CacheKeyMd5 = "d41d8cd98f00b204e9800998ecf8427e", CacheVersion = 5,
                        DetectedAtUtc = "2026-07-12T00:00:00Z"
                    }
                    : new RepeatedMissCorruptionEvidence
                    {
                        RawUrl = "/chunk", NormalizedUri = "/chunk", EvidenceCount = 3,
                        FirstSeen = "2026-07-12T00:00:00Z", LastSeen = "2026-07-12T00:00:00Z",
                        Observations = Enumerable.Range(0, 3).Select(_ => new CandidateObservation
                        {
                            RawUrl = "/chunk", Timestamp = "2026-07-12T00:00:00Z", ClientIp = "127.0.0.1",
                            Method = "GET", HttpStatus = 200, CacheStatus = "MISS"
                        }).ToList()
                    };
                db.CachedCorruptionDetections.Add(new CachedCorruptionDetection
                {
                    ScanId = scanId, ServiceName = service, DatasourceName = datasource.Name, CorruptedChunkCount = 1, RemovalAllowed = true,
                    CandidatesJson = CorruptionDetectionService.SerializeCandidates([new CorruptionCandidate
                    {
                        CandidateId = datasource.Name + ":" + service, Datasource = datasource.Name, Service = service,
                        ExactPaths = [Path.Combine(datasource.CachePath, service)], Evidence = evidence
                    }])
                });
            }
            db.SaveChanges();
        }

        public void RetireScan(Guid scanId)
        {
            using var db = Contexts.CreateDbContext();
            db.CachedCorruptionScans.Single(scan => scan.ScanId == scanId).IsCurrent = false;
            db.SaveChanges();
        }

        public async Task<bool> RunAsync(string service = "steam", object? bulk = null)
        {
            var selection = await Detection.GetRemovalSelectionAsync(ScanId, service);
            var core = typeof(CacheController).GetMethod("RunCorruptionRemovalCoreAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var run = (Task<bool>)core.Invoke(Controller, [selection, Datasources, null, bulk])!;
            _runs.Add(run);
            return await run;
        }

        public async Task<OperationRepair> WaitForCompletedRepairAsync(Guid operationId)
        {
            for (var attempt = 0; attempt < 400; attempt++)
            {
                var repair = State.LoadOperationRepairs().SingleOrDefault(repair => repair.Id == operationId);
                if (repair?.Phase == OperationRepairPhase.Completed)
                {
                    return repair;
                }
                await Task.Delay(25);
            }
            throw new TimeoutException($"Corruption removal repair {operationId} did not complete.");
        }

        // A scan's worker writes into the operations folder until it records its own ending, which comes after a
        // cancel returns. A waiting request canceled here can still be promoted by the scan's ending, so each pass
        // cancels again until no request waits and no scan runs.
        private async Task StopScansAsync()
        {
            for (var attempt = 0; attempt < 400; attempt++)
            {
                var waiting = Tracker.GetWaitingOperations().ToList();
                var scans = Tracker.GetActiveOperations(OperationType.CorruptionDetection).ToList();
                if (waiting.Count == 0 && scans.Count == 0)
                {
                    return;
                }
                foreach (var operation in waiting.Concat(scans))
                    Tracker.CancelOperation(operation.Id);
                await Task.Delay(25);
            }
            throw new TimeoutException("A corruption scan or waiting request did not end before teardown.");
        }

        public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

        public async ValueTask DisposeAsync()
        {
            Messages.Resume.TrySetResult();
            foreach (var operation in Tracker.GetActiveOperations(OperationType.CorruptionRemoval))
                Tracker.ForceKillOperation(operation.Id);
            if (Pipe != null) await Pipe.DisposeAsync();
            foreach (var run in _runs)
            {
                try { await run.WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (Exception) when (run.IsCompleted) { /* The test observes the operation outcome; teardown still drains it. */ }
            }
            await StopScansAsync();
            _lifetime.StopApplication();
            await _operationStateService.StopAsync(CancellationToken.None);
            await OperationRepairTests.WaitForRepairTasksAsync(_operationStateService);
            await _services.DisposeAsync();
            if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(_root)),
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The removal fixture directory is outside the temporary directory");
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class HostLifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource _started = new();
        private readonly CancellationTokenSource _stopping = new();
        private readonly CancellationTokenSource _stopped = new();

        public CancellationToken ApplicationStarted => _started.Token;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => _stopped.Token;
        public void StopApplication() => _stopping.Cancel();
    }

    private sealed class CorruptionRepairOwner : OperationStateService
    {
        public CorruptionRepairOwner(
            ILogger<OperationStateService> logger,
            IConfiguration configuration,
            StateService stateService,
            IServiceScopeFactory scopes,
            IHostApplicationLifetime applicationLifetime,
            ProcessManager processManager,
            IUnifiedOperationTracker operationTracker)
            : base(
                logger,
                configuration,
                stateService,
                scopes,
                applicationLifetime,
                processManager,
                operationTracker)
        {
        }

        public CorruptionDetectionService? Service { get; set; }

        // Set by a test whose repair fails every attempt: each retry runs at once on a clock that moves
        // to the retry time, so the repair fails out within the test.
        public bool RetryAtOnce { get; set; }

        private DateTime _now = DateTime.UtcNow;

        protected override DateTime UtcNow => RetryAtOnce ? _now : base.UtcNow;

        protected override Task WaitUntilAsync(DateTime retryAtUtc, CancellationToken stoppingToken)
        {
            if (!RetryAtOnce)
            {
                return base.WaitUntilAsync(retryAtUtc, stoppingToken);
            }

            _now = retryAtUtc > _now ? retryAtUtc : _now;
            return Task.CompletedTask;
        }

        // Set by a test whose repair children must be stopped for silence. This owner skips the dispatch,
        // which is where production sets the limit, so it sets the limit in its own flow the same way.
        public TimeSpan? SilenceLimit { get; set; }

        // Production hands the owner the dispatch's copy, whose scheme the dispatch clears for a folder that
        // no longer proves its layout. Clearing it on every source makes a redo that reads the copy fail.
        protected override async Task ApplyRepairAsync(OperationRepair repair, CancellationToken stoppingToken)
        {
            if (SilenceLimit is { } limit)
            {
                RustProcessHelper.ChildSilenceLimit.Value = limit;
            }

            var applied = JsonSerializer.Deserialize<OperationRepair>(JsonSerializer.Serialize(repair))!;
            foreach (var source in applied.Sources)
            {
                source.KeyScheme = null;
            }

            await (Service ?? throw new InvalidOperationException("The corruption detection service is not initialized."))
                .ResumeRepairAsync(applied, stoppingToken);
        }

        protected override Task RestoreOwnerAsync(OperationRepair repair, CancellationToken stoppingToken) =>
            (Service ?? throw new InvalidOperationException("The corruption detection service is not initialized."))
                .RestoreRepairAsync(repair, stoppingToken);
    }

    public class PausingChecker : DispatchProxy
    {
        public OperationConflictChecker Inner { get; set; } = null!;
        public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int CheckCount;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IOperationConflictChecker.CheckAsync))
            {
                return CheckAsync((OperationType)args![0]!, (ConflictScope)args[1]!, (CancellationToken)args[2]!);
            }

            return targetMethod.Invoke(Inner, args);
        }

        private async Task<OperationConflictResponse?> CheckAsync(
            OperationType type,
            ConflictScope scope,
            CancellationToken cancellationToken)
        {
            if (type == OperationType.CorruptionRemoval && Interlocked.Increment(ref CheckCount) == 1)
            {
                Entered.TrySetResult(true);
                await Release.Task;
            }

            return await Inner.CheckAsync(type, scope, cancellationToken);
        }
    }

    public class HeldRunCheck : DispatchProxy
    {
        public OperationConflictChecker Inner { get; set; } = null!;
        public IUnifiedOperationTracker Tracker { get; set; } = null!;
        public SemaphoreSlim Publication { get; set; } = null!;
        public Guid BlockerId { get; set; }
        public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action? ReleaseParkedRead { get; set; }
        private int _paused;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IOperationConflictChecker.CheckAsync))
            {
                return CheckAsync((OperationType)args![0]!, (ConflictScope)args[1]!, (CancellationToken)args[2]!);
            }

            return targetMethod.Invoke(Inner, args);
        }

        private async Task<OperationConflictResponse?> CheckAsync(
            OperationType type,
            ConflictScope scope,
            CancellationToken cancellationToken)
        {
            // The admission check is the one that already holds the publication lock, after the blocker ended.
            if (type == OperationType.CorruptionRemoval
                && Publication.CurrentCount == 0
                && Tracker.GetOperation(BlockerId)?.Status.IsTerminal() == true
                && Interlocked.Exchange(ref _paused, 1) == 0)
            {
                Entered.TrySetResult(true);
                ReleaseParkedRead?.Invoke();
                var waiters = typeof(SemaphoreSlim).GetField("m_asyncHead", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var arrived = false;
                for (var attempt = 0; attempt < 400 && !arrived; attempt++)
                {
                    arrived = waiters.GetValue(Publication) != null;
                    if (!arrived)
                    {
                        await Task.Delay(25);
                    }
                }
                Assert.True(arrived);
            }

            return await Inner.CheckAsync(type, scope, cancellationToken);
        }
    }

    public class ParkedRemovalRead : DispatchProxy
    {
        public IUnifiedOperationTracker Inner { get; set; } = null!;
        public TaskCompletionSource<bool> AtRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new(false);
        private int _reads;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IUnifiedOperationTracker.GetOperation))
            {
                var operation = (OperationInfo?)targetMethod.Invoke(Inner, args);
                if (operation is { Status: OperationStatus.Queued, Type: OperationType.CorruptionRemoval }
                    && Interlocked.Exchange(ref _reads, 1) == 0)
                {
                    AtRead.TrySetResult(true);
                    Assert.True(Release.Wait(TimeSpan.FromSeconds(10)));
                }

                return operation;
            }

            return targetMethod.Invoke(Inner, args);
        }
    }

    // Holds the queue's handoff until the operation it names has ended. It never throws: the queue's start pass
    // logs a throw to a null logger, where no test would see it, so Held reports how long each hold lasted.
    public class HeldHandoff : DispatchProxy
    {
        public IUnifiedOperationTracker Inner { get; set; } = null!;
        public TaskCompletionSource<TimeSpan?> Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IUnifiedOperationTracker.RecordHandoff))
            {
                var toOperationId = (Guid)args![1]!;
                var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Action<OperationInfo> onTerminal = operation =>
                {
                    if (operation.Id == toOperationId) ended.TrySetResult();
                };
                var waited = Stopwatch.StartNew();
                // Subscribed before the status read: the tracker takes its subscriber list under the lock where it
                // sets the terminal status, so an ending either shows in the read or reaches this handler.
                Inner.OperationTerminal += onTerminal;
                try
                {
                    if (Inner.GetOperation(toOperationId)?.Status.IsTerminal() == true) ended.TrySetResult();
                    Held.TrySetResult(ended.Task.Wait(TimeSpan.FromSeconds(10)) ? waited.Elapsed : null);
                }
                finally
                {
                    Inner.OperationTerminal -= onTerminal;
                }
            }

            return targetMethod.Invoke(Inner, args);
        }
    }

    public class PausingSelection : DispatchProxy
    {
        public IDbContextFactory<AppDbContext> Inner { get; set; } = null!;
        public Action? ReleaseParkedRead { get; set; }
        public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arm;
        private int _paused;

        public void Arm() => Interlocked.Exchange(ref _arm, 1);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IDbContextFactory<AppDbContext>.CreateDbContextAsync)
                && Volatile.Read(ref _arm) == 1)
            {
                return OpenAsync(targetMethod, args);
            }

            return targetMethod.Invoke(Inner, args);
        }

        // GetRemovalSelectionAsync is suspended on this open. The parked finally runs before it resumes.
        private async Task<AppDbContext> OpenAsync(MethodInfo targetMethod, object?[]? args)
        {
            if (Interlocked.Exchange(ref _paused, 1) == 0)
            {
                Entered.TrySetResult(true);
                ReleaseParkedRead?.Invoke();
                await Release.Task;
            }

            return await (Task<AppDbContext>)targetMethod.Invoke(Inner, args)!;
        }
    }

    public class RemovalMessages : DispatchProxy
    {
        public ConcurrentQueue<Guid> Started { get; } = new();
        public ConcurrentQueue<SignalRNotifications.CorruptionRemovalComplete> Completions { get; } = new();
        public TaskCompletionSource<SignalRNotifications.CorruptionRemovalComplete> Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action<Guid>? OnStarted { get; set; }
        public UnifiedOperationTracker? Tracker { get; set; }
        public ConcurrentQueue<SignalRNotifications.CorruptionRemovalProgress> Progress { get; } = new();
        public Channel<SignalRNotifications.CorruptionRemovalProgress> Progressed { get; } = Channel.CreateUnbounded<SignalRNotifications.CorruptionRemovalProgress>();

        public async Task<SignalRNotifications.CorruptionRemovalProgress> WaitProgressAsync(string stage)
        {
            while (true)
            {
                var progress = await Progressed.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
                if (progress.StageKey == stage) return progress;
            }
        }
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (args is { Length: >= 2 })
            {
                if (args[1] is SignalRNotifications.CorruptionRemovalProgress progress)
                {
                    var operation = Tracker?.GetOperation(progress.OperationId);
                    Assert.True(operation == null || !Monitor.IsEntered(operation));
                    Progress.Enqueue(progress);
                    Progressed.Writer.TryWrite(progress);
                }
                if (args[1] is SignalRNotifications.CorruptionRemovalStarted started)
                {
                    Started.Enqueue(started.OperationId);
                    OnStarted?.Invoke(started.OperationId);
                }
                if (args[1] is SignalRNotifications.CorruptionRemovalComplete complete)
                {
                    var operation = complete.OperationId.HasValue ? Tracker?.GetOperation(complete.OperationId.Value) : null;
                    Assert.True(operation == null || !Monitor.IsEntered(operation));
                    Completions.Enqueue(complete);
                    Completed.TrySetResult(complete);
                    return Resume.Task;
                }
            }
            if (targetMethod!.ReturnType == typeof(Task)) return Task.CompletedTask;
            return null;
        }
    }

    public class RemovalPaths : DispatchProxy
    {
        public IPathResolver Inner { get; set; } = null!;
        public string Executable { get; set; } = string.Empty;
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod!.Name == nameof(IPathResolver.GetRustCorruptionManagerPath)
                ? Executable : targetMethod.Invoke(Inner, args);
    }

    internal sealed class RemovalPipe : IAsyncDisposable
    {
        private readonly string _name = "corruption-" + Guid.NewGuid().ToString("N");
        private readonly string _directory;
        private readonly List<Process> _processes = [];
        private readonly NamedPipeServerStream _pipe;
        private StreamReader? _reader;
        private StreamWriter? _writer;

        public RemovalPipe(string directory)
        {
            _directory = directory;
            File.WriteAllText(Path.Combine(directory, "corruption-pipe"), _name);
            _pipe = new NamedPipeServerStream(_name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        }

        /// <summary>The command of the child that connected last.</summary>
        public string? Command { get; private set; }

        public async Task<CorruptionRemovalEvidence> ConnectAsync()
        {
            if (_reader != null)
            {
                _reader.Dispose();
                await _writer!.DisposeAsync();
                _reader = null;
                _writer = null;
                // On Unix, Disconnect closes only the accepted socket; disposing the stream would unlink the
                // socket path and close the listener, refusing a child that connects before the next wait.
                _pipe.Disconnect();
            }
            await _pipe.WaitForConnectionAsync().WaitAsync(TimeSpan.FromSeconds(30));
            _reader = new StreamReader(_pipe, leaveOpen: true);
            _writer = new StreamWriter(_pipe, leaveOpen: true) { AutoFlush = true };
            var line = await _reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
            using var connection = JsonDocument.Parse(line!);
            Command = connection.RootElement.GetProperty("command").GetString();
            var process = Process.GetProcessById(connection.RootElement.GetProperty("processId").GetInt32());
            _ = process.Handle;
            _processes.Add(process);
            var evidencePath = connection.RootElement.GetProperty("evidencePath").GetString()!;
            return JsonSerializer.Deserialize<CorruptionRemovalEvidence>(await File.ReadAllTextAsync(evidencePath))!;
        }

        public async Task SendAsync(string checkpoint, int? exitCode = null)
        {
            if (exitCode == 0)
            {
                await PublishAsync();
            }
            using var document = JsonDocument.Parse(checkpoint);
            await _writer!.WriteLineAsync(JsonSerializer.Serialize(new { Checkpoint = document.RootElement, ExitCode = exitCode }))
                .WaitAsync(TimeSpan.FromSeconds(10));
        }

        /// <summary>Writes the log result a child publishes for each prepared check, leaving every log file as it was.</summary>
        public async Task PublishAsync()
        {
            foreach (var checkPath in Directory.EnumerateFiles(_directory, "nginx_log_check_*.json"))
            {
                var check = JsonSerializer.Deserialize<NginxPublicationCheckFile>(
                    await File.ReadAllTextAsync(checkPath),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
                var result = new NginxPublicationResult(
                    check.Valid,
                    check.Files.Select(file => new NginxPublicationRecord(
                        file.TargetPath,
                        file.OriginalIdentity,
                        null,
                        file.OriginalIdentity,
                        Changed: false,
                        Deleted: false)).ToList());
                var resultPath = Path.Combine(
                    _directory,
                    Path.GetFileName(checkPath).Replace(
                        "nginx_log_check_",
                        "nginx_log_result_",
                        StringComparison.Ordinal));
                await File.WriteAllTextAsync(
                    resultPath,
                    JsonSerializer.Serialize(result, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            }
        }

        public async Task WaitForExitAsync()
        {
            foreach (var process in _processes)
            {
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                Assert.True(process.HasExited);
            }
        }

        public async ValueTask DisposeAsync()
        {
            _reader?.Dispose();
            if (_writer != null) await _writer.DisposeAsync();
            await _pipe.DisposeAsync();
            foreach (var process in _processes)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                process.Dispose();
            }
        }
    }

    private static CorruptionRemovalSelection Selection(
        CorruptionDetectionMethod method,
        CorruptionEvidence evidence)
    {
        var candidate = new CorruptionCandidate
        {
            CandidateId = "default:candidate",
            Datasource = "default",
            Service = "steam",
            ExactPaths = ["C:/cache/exact"],
            Evidence = evidence
        };
        return new CorruptionRemovalSelection
        {
            ScanId = Guid.NewGuid(),
            ScanStartedUtc = "2026-09-26T18:01:00Z",
            DetectionMethod = method,
            ContractVersion = 4,
            Threshold = 3,
            Service = "steam",
            CandidatesByDatasource = new Dictionary<string, IReadOnlyList<CorruptionCandidate>>
            {
                ["default"] = [candidate]
            }
        };
    }

    private static OperationInfo Operation(OperationType type, RemovalMetrics metadata) => new()
    {
        Id = Guid.NewGuid(),
        Type = type,
        Name = "Removal",
        Status = OperationStatus.Running,
        Metadata = metadata
    };

    private static string? RouteTemplate<TAttribute>(string methodName)
        where TAttribute : HttpMethodAttribute =>
        typeof(CacheController)
            .GetMethod(methodName)!
            .GetCustomAttributes(typeof(TAttribute), inherit: true)
            .Cast<TAttribute>()
            .Single()
            .Template;
}
