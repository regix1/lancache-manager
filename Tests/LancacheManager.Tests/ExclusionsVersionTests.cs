using System.Reflection;
using System.Runtime.CompilerServices;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The exclusions read answers a version, the hash of the stored rules. A save that carries the version it read
/// is refused once another save changed the rules since, so two people editing the Clients page cannot overwrite
/// each other without notice. A save with no version is stored as before, for older pages.
/// </summary>
public sealed class ExclusionsVersionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "exclusions-version-" + Guid.NewGuid().ToString("N"));

    public ExclusionsVersionTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task ASaveCarryingAVersionAnotherSaveReplacedIsRefusedAndStoresNothingAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        var state = StateTestMethods.CreateStateService(_root);
        var read = await ReadAsync(database, state);

        Assert.IsType<OkObjectResult>(await SaveAsync(state, read.Version, "10.0.0.1"));
        var refused = Assert.IsType<ConflictObjectResult>(await SaveAsync(state, read.Version, "10.0.0.2"));

        Assert.Equal("errors.conflict.exclusionsChanged", Assert.IsType<OperationConflictResponse>(refused.Value).StageKey);
        Assert.Equal(["10.0.0.1"], (await ReadAsync(database, state)).Rules.Select(rule => rule.Ip));
    }

    [Fact]
    public async Task ASaveCarryingTheVersionItReadStoresAndAnswersTheVersionTheNextReadAnswersAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        var state = StateTestMethods.CreateStateService(_root);
        var read = await ReadAsync(database, state);

        var saved = Assert.IsType<StatsExclusionsResponse>(
            Assert.IsType<OkObjectResult>(await SaveAsync(state, read.Version, "10.0.0.1")).Value);

        Assert.NotEqual(read.Version, saved.Version);
        var reread = await ReadAsync(database, state);
        Assert.Equal(saved.Version, reread.Version);
        Assert.Equal(["10.0.0.1"], reread.Rules.Select(rule => rule.Ip));
    }

    [Fact]
    public async Task ASaveWithNoVersionIsStoredWithNoCheckAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        var state = StateTestMethods.CreateStateService(_root);
        Assert.IsType<OkObjectResult>(await SaveAsync(state, version: null, "10.0.0.1"));

        Assert.IsType<OkObjectResult>(await SaveAsync(state, version: null, "10.0.0.2"));

        Assert.Equal(["10.0.0.2"], (await ReadAsync(database, state)).Rules.Select(rule => rule.Ip));
    }

    [Fact]
    public async Task TwoReadsOfTheSameRulesAnswerTheSameVersionAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        var state = StateTestMethods.CreateStateService(_root);
        Assert.IsType<OkObjectResult>(await SaveAsync(state, version: null, "10.0.0.1"));

        var first = await ReadAsync(database, state);
        var second = await ReadAsync(database, state);

        Assert.NotEmpty(first.Version);
        Assert.Equal(first.Version, second.Version);
    }

    [Fact]
    public async Task TwoSavesSentAtOnceWithOneVersionStoreOneAndRefuseTheOtherAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        var stored = StateTestMethods.CreateStateService(_root);
        var firstStoreEntered = new ManualResetEventSlim();
        var releaseFirstStore = new ManualResetEventSlim();
        var firstStore = 1;
        // The first save's store waits until the second save has had its turn, so both saves hold the version
        // they read while neither has stored yet.
        var state = CacheScanGateHarness.CreateProxy<IStateService>((method, args) =>
        {
            if (method.Name == nameof(IStateService.SetExcludedClientRules) && Interlocked.Exchange(ref firstStore, 0) == 1)
            {
                firstStoreEntered.Set();
                releaseFirstStore.Wait(TimeSpan.FromSeconds(10));
            }
            return method.Invoke(stored, args);
        });
        var read = await ReadAsync(database, state);

        var one = Task.Run(() => SaveAsync(state, read.Version, "10.0.0.1"));
        Assert.True(firstStoreEntered.Wait(TimeSpan.FromSeconds(10)));
        var two = Task.Run(() => SaveAsync(state, read.Version, "10.0.0.2"));
        await Task.WhenAny(two, Task.Delay(TimeSpan.FromMilliseconds(500)));
        releaseFirstStore.Set();
        var answers = await Task.WhenAll(one, two);

        Assert.Single(answers.OfType<OkObjectResult>());
        Assert.Single(answers.OfType<ConflictObjectResult>());
    }

    private async Task<StatsExclusionsResponse> ReadAsync(TestDatabase database, IStateService state)
    {
        var controller = Controller(state);
        CacheScanGateHarness.SetField(controller, "_context", new AppDbContext(database.Options));
        var result = await controller.GetExcludedClients(CancellationToken.None);
        return Assert.IsType<StatsExclusionsResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
    }

    private async Task<ActionResult?> SaveAsync(IStateService state, string? version, string ip)
        => (await Controller(state).UpdateExcludedClientsAsync(new UpdateStatsExclusionsRequest
        {
            Rules = [new ClientExclusionRule { Ip = ip, Mode = ClientExclusionModes.Hide }],
            Version = version
        })).Result;

    private StatsController Controller(IStateService state)
    {
        var controller = (StatsController)RuntimeHelpers.GetUninitializedObject(typeof(StatsController));
        var paths = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
        ((PathResolverProxy)(object)paths).Root = _root;
        CacheScanGateHarness.SetField(controller, "_stateRepository", state);
        CacheScanGateHarness.SetField(controller, "_capabilityService", new DatasourceCapabilityService(
            new DatasourceService(new ConfigurationBuilder().Build(), paths, NullLogger<DatasourceService>.Instance)));
        CacheScanGateHarness.SetField(controller, "_notifications",
            DispatchProxy.Create<ISignalRNotificationService, RecordingNotifications>());
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        return controller;
    }
}
