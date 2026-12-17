using System.Runtime.CompilerServices;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// The exclusions read names a service whose last prefill run recorded no address, unless the ingest has read that
/// run's tagged request and has not committed its address yet. The ingest commits the address and drops the pending
/// probe together. A read that saw the run before that commit and the probes after it would name a service whose
/// run is measured, so the read must see both tables as of one moment.
/// </summary>
public sealed class ExclusionsReadSnapshotTests : IDisposable
{
    private static readonly DateTime Start = new(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "exclusions-snapshot-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task AnAddressCommittedBetweenTheRunReadAndTheProbeReadNamesNoServiceAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        var runId = Guid.NewGuid();
        await using (var seed = new AppDbContext(database.Options))
        {
            seed.PrefillSessions.Add(new PrefillSession
            {
                SessionId = "steam-session",
                Platform = PrefillPlatform.Steam,
                CreatedAtUtc = Start.AddDays(-3),
                LastLoginAtUtc = Start.AddDays(-3),
                ExpiresAtUtc = Start.AddDays(3)
            });
            seed.PrefillRuns.Add(new PrefillRun
            {
                Id = runId,
                SessionId = "steam-session",
                DaemonInstanceId = Guid.NewGuid().ToString(),
                OptionsJson = "{}",
                SnapshotJson = JsonSerializer.Serialize(new DaemonRunSnapshot
                {
                    OperationId = runId.ToString(),
                    DaemonInstanceId = "daemon",
                    State = "completed",
                    BytesTransferred = 5000
                }),
                ClientAddressesJson = "[]",
                StartedAtUtc = Start,
                CompletedAtUtc = Start.AddHours(1)
            });
            seed.PrefillAddressProbes.Add(new PrefillAddressProbe { Token = runId, ClientIp = "172.22.0.1", Datasource = "alpha" });
            await seed.SaveChangesAsync();
        }

        var committed = false;
        var ingestCommit = new CleanupCommandGate
        {
            ReaderFinished = async (command, cancellationToken) =>
            {
                if (committed || !command.CommandText.Contains("\"PrefillRuns\"", StringComparison.Ordinal))
                {
                    return;
                }
                committed = true;
                await using var ingest = new AppDbContext(database.Options);
                await ingest.PrefillRuns.Where(run => run.Id == runId)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(run => run.ClientAddressesJson, "[\"172.22.0.1\"]"), cancellationToken);
                await ingest.PrefillAddressProbes.Where(probe => probe.Token == runId).ExecuteDeleteAsync(cancellationToken);
            }
        };
        var controller = (StatsController)RuntimeHelpers.GetUninitializedObject(typeof(StatsController));
        CacheScanGateHarness.SetField(controller, "_context", new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>(database.Options).AddInterceptors(ingestCommit).Options));
        CacheScanGateHarness.SetField(controller, "_stateRepository", CacheScanGateHarness.CreateProxy<IStateService>((method, args) => method.Name switch
        {
            nameof(IStateService.GetStatsExcludedOnlyClientIps) => new List<string>(),
            nameof(IStateService.GetExcludedClientRules) => new List<ClientExclusionRule>(),
            nameof(IStateService.GetPrefillMarkingCursorUtc) => (DateTime?)Start.AddHours(3),
            _ => throw new NotSupportedException(method.Name)
        }));
        CacheScanGateHarness.SetField(controller, "_capabilityService", new DatasourceCapabilityService(Datasources()));
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        var result = await controller.GetExcludedClients(CancellationToken.None);

        Assert.True(committed, "The ingest commit never ran between the reads, so the test proves nothing");
        Assert.Empty(Assert.IsType<StatsExclusionsResponse>(Assert.IsType<OkObjectResult>(result.Result).Value)
            .UnmeasuredPrefillPlatforms);
    }

    private DatasourceService Datasources()
    {
        var cache = Path.Combine(_root, "cache", "alpha");
        var logs = Path.Combine(_root, "logs", "alpha");
        Directory.CreateDirectory(cache);
        Directory.CreateDirectory(logs);
        return CacheScanGateHarness.DatasourceServiceWith(("alpha", cache, logs, true, "auto"));
    }
}
