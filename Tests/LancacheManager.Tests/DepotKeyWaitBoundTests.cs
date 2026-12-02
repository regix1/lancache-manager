using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Security;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace LancacheManager.Tests;

/// <summary>
/// A depot mapping write that cannot take its lock because another connection holds it (a stalled or orphaned import)
/// has to give up within a short time and say why, instead of waiting with no limit while the card sits at 35%.
/// Each test holds the lock from a second connection in an open transaction, the way such a holder does.
/// </summary>
[Collection(nameof(DepotOwnerLockCollection))]
public sealed class DepotKeyWaitBoundTests
{
    /// <summary>How long each test lets a write wait behind the held key: twice the 10 s a write may wait for it, so a
    /// write that gives up on time ends well inside it.</summary>
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task AnImportWhoseDepotKeyIsHeldEndsSoonWithATypedFailure()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var files = new DepotOwnerLockTests.PicsFiles(database.Options);
        var holder = await DepotOwnerLockTests.HoldKeyAsync(database);

        var import = Task.Run(() => files.ImportAsync(DepotOwnerLockTests.Snapshot(1000, 7, "Snapshot name"), CancellationToken.None));
        var ended = await EndsWithinTheBoundAsync(import, holder);

        Assert.True(ended, $"the depot import was still waiting for the depot-owner key after {Bound.TotalSeconds} s, with no message");
        var failure = await Record.ExceptionAsync(() => import);
        Assert.True(IsLockBusy(failure),
            $"the depot import ended without saying another write holds the depot key: {failure?.GetType().Name}: {failure?.Message}");
    }

    [Fact]
    public async Task AMappingWriteWhoseDepotKeyIsHeldEndsSoon()
    {
        await using var database = await TestDatabase.CreateAsync();
        var service = DepotOwnerLockTests.NewService(database.Options);
        var holder = await DepotOwnerLockTests.HoldKeyAsync(database);

        var write = Task.Run(async () =>
        {
            await using var context = database.Factory.CreateDbContext();
            return await service.EnsureDepotMappingExistsAsync(context, 5, 1000, "Prefill game");
        });

        Assert.True(await EndsWithinTheBoundAsync(write, holder),
            $"the prefill depot mapping write was still waiting for the depot-owner key after {Bound.TotalSeconds} s");
    }

    [Fact]
    public async Task APrefillRecordWhoseAppKeyIsHeldEndsSoon()
    {
        await using var database = await TestDatabase.CreateAsync();
        var service = DepotOwnerLockTests.NewService(database.Options);
        const long appId = 100;
        var holder = await DepotOwnerLockTests.HoldKeyAsync(database, unchecked((long)0x4C434D0000000000UL | (uint)appId));

        var record = Task.Run(() => service.RecordSteamCacheAsync(appId, "Prefill game", 1, null, [DepotOwnerLockTests.Depot(1000)]));

        Assert.True(await EndsWithinTheBoundAsync(record, holder),
            $"the prefill record was still waiting for its app key after {Bound.TotalSeconds} s");
    }

    [Fact]
    public async Task ADepotMappingResetWhoseDepotKeyIsHeldEndsSoon()
    {
        await using var database = await TestDatabase.CreateAsync();
        var notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        await using var serviceContext = await database.Factory.CreateDbContextAsync();
        await using var app = DatabaseResetSessionsClearedTests.NewApp();
        var (service, _, operationId) = DatabaseResetSessionsClearedTests.NewReset(database, serviceContext, app, notifications);
        var holder = await DepotOwnerLockTests.HoldKeyAsync(database);

        var reset = Task.Run(() => DatabaseResetSessionsClearedTests.RunResetAsync(
            service, operationId, ["SteamDepotMappings"], CancellationToken.None));

        Assert.True(await EndsWithinTheBoundAsync(reset, holder),
            $"the depot mapping reset was still waiting for the depot-owner key after {Bound.TotalSeconds} s");
    }

    /// <summary>
    /// The startup account reset takes its own session key. Another connection holding it (an earlier start that never
    /// let go) must make the reset end soon with the busy failure, leave that holder its key, and release nothing it
    /// does not hold without a cleanup failure.
    /// </summary>
    [Fact]
    public async Task AnAccountResetWhoseKeyIsHeldEndsSoonAndLeavesTheHolderItsKey()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var files = new IntegrationFixture();
        await using var holder = await DepotOwnerLockTests.OpenSecondPoolAsync(database);
        await ExecuteAsync(holder, $"SELECT pg_advisory_lock({AccountResetKey})");
        var log = new CapturingLogger<AccountResetService>();

        var reset = Task.Run(() => AccountResetTests.RunAsync(database, files, logger: log));
        var ended = await Task.WhenAny(reset, Task.Delay(Bound)) == reset;
        var stillHeld = (bool)(await ScalarAsync(holder,
            $"SELECT EXISTS (SELECT 1 FROM pg_locks WHERE locktype = 'advisory' AND granted AND pid = pg_backend_pid() " +
            $"AND ((classid::bigint << 32) | objid::bigint) = {AccountResetKey})"))!;
        await ExecuteAsync(holder, $"SELECT pg_advisory_unlock({AccountResetKey})");
        var failure = await Record.ExceptionAsync(() => reset.WaitAsync(TimeSpan.FromSeconds(60)));

        Assert.True(ended, $"the startup account reset was still waiting for its key after {Bound.TotalSeconds} s");
        Assert.True(IsLockBusy(failure),
            $"the account reset ended without saying another start holds its key: {failure?.GetType().Name}: {failure?.Message}");
        Assert.True(stillHeld, "the account reset took the key from the connection that held it");
        var cleanup = log.Entries.Where(entry => entry.Level >= LogLevel.Error).Select(entry => entry.Message).ToList();
        Assert.True(cleanup.Count == 0, $"the account reset's release failed after the busy key: {string.Join("; ", cleanup)}");
    }

    /// <summary>
    /// A scheduled depot crawl that reaches its import while another connection holds the depot key ends its card on the
    /// busy key, which tells the user another depot mapping write is running, not on the generic failure. The card is
    /// the crawl's run in the operation tracker: a failed run's ending is its terminal row there.
    /// </summary>
    [Fact]
    public async Task ACrawlWhoseImportFindsTheDepotKeyHeldEndsItsCardOnTheBusyKeyAsync()
    {
        await using var harness = await SteamKit2AppListRefusalTests.Harness.CreateAsync();
        var tracker = (IUnifiedOperationTracker)CacheScanGateHarness.GetField(harness.Service, "_operationTracker")!;
        var holder = await DepotOwnerLockTests.HoldKeyAsync(harness.Database);

        var tick = Task.Run(() => harness.Service.RunScheduledTickAsync(CancellationToken.None));
        var ended = await EndsWithinTheBoundAsync(tick, holder);
        var crawls = tracker.GetRuns().Runs.Where(run => run.OperationType == "depotMapping").ToList();
        var keys = crawls
            .SelectMany(run => new[] { run.Message, run.Error, run.FailureReason?.StageKey })
            .OfType<string>()
            .ToList();
        var cards = string.Join(" | ", crawls.Select(run => $"{run.Status} {run.Message} {run.Error} {run.FailureReason?.StageKey}"));

        Assert.True(ended,
            $"the depot crawl's import was still waiting for the depot key after {Bound.TotalSeconds} s, its card at importing " +
            $"(once the key was let go the card read: {cards})");
        Assert.True(keys.Contains("signalr.depotMapping.mappingWriteBusy") && !keys.Contains("signalr.depotMapping.failed"),
            $"the crawl's card did not end on signalr.depotMapping.mappingWriteBusy: {cards}");
    }

    /// <summary>
    /// Prefill's mapping writer records each depot of an app in turn. Behind a held depot key it gives up once, after
    /// about one wait, not once per depot: three depots that each waited their full time would take longer than the test
    /// allows.
    /// </summary>
    [Fact]
    public async Task APrefillMappingWriteOfSeveralDepotsBehindAHeldKeyEndsAfterOneWait()
    {
        await using var database = await TestDatabase.CreateAsync();
        var service = DepotOwnerLockTests.NewService(database.Options);
        List<DepotManifestProgressInfo> depots = [DepotOwnerLockTests.Depot(1000), DepotOwnerLockTests.Depot(1001), DepotOwnerLockTests.Depot(1002)];
        var holder = await DepotOwnerLockTests.HoldKeyAsync(database);

        var recordMappings = typeof(PrefillCacheService).GetMethod("RecordDepotMappingsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var arguments = recordMappings.GetParameters().Select(parameter =>
            parameter.ParameterType == typeof(long) ? 100L
            : parameter.ParameterType == typeof(string) ? "Prefill game"
            : parameter.ParameterType.IsAssignableFrom(depots.GetType()) ? depots
            : parameter.HasDefaultValue ? parameter.DefaultValue
            : parameter.ParameterType.IsValueType ? Activator.CreateInstance(parameter.ParameterType)
            : null).ToArray();
        var write = Task.Run(() => (Task)recordMappings.Invoke(service, arguments)!);

        Assert.True(await EndsWithinTheBoundAsync(write, holder),
            $"prefill's mapping write of {depots.Count} depots was still waiting for the depot-owner key after {Bound.TotalSeconds} s");
    }

    // The account reset's session key, as the reset computes it on the test schema.
    private const string AccountResetKey = "hashtextextended(current_database() || ':' || current_schema() || ':account-reset', 0)";

    internal static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<object?> ScalarAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }

    /// <summary>Reports whether the task ended within the bound while the key was held, then lets the holder go and
    /// waits for the task, so no write outlives its test database.</summary>
    internal static async Task<bool> EndsWithinTheBoundAsync(Task task, DepotOwnerLockTests.KeyHolder holder)
    {
        bool ended;
        await using (holder)
        {
            ended = await Task.WhenAny(task, Task.Delay(Bound)) == task;
        }

        await Record.ExceptionAsync(() => task.WaitAsync(TimeSpan.FromSeconds(60)));
        return ended;
    }

    /// <summary>Whether the failure, or an exception it wraps, is the typed failure that another holder has the key.</summary>
    private static bool IsLockBusy(Exception? failure)
    {
        for (var current = failure; current is not null; current = current.InnerException)
        {
            if (current.GetType().Name == "LockBusyException") return true;
            if (current is AggregateException aggregate && aggregate.InnerExceptions.Any(IsLockBusy)) return true;
        }

        return false;
    }
}
