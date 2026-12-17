using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace LancacheManager.Tests;

// An unreadable repair file gives every datasource a full cache repair, which the start saves in its place. A
// start that stops while it puts the new file in place (the process is killed, or the rename fails) must leave
// that full repair owed to the next start.
public sealed class UnreadableRepairFileSwapStopTests : IDisposable
{
    private readonly string _root;

    public UnreadableRepairFileSwapStopTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "lm-unreadable-swap-stop-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task TheNextStartStillOwesTheFullRepairWhenTheStartStopsWhileReplacingTheFileAsync()
    {
        await using OperationRepairTests.DispatchHarness harness = await OperationRepairTests.DispatchHarness.CreateAsync(
            _root,
            start: false);
        string stateRoot = Path.Combine(harness.Root, "state");
        string path = OperationRepairTests.RepairFilePath(stateRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "not-json");

        // The process stops at the first step the state service takes while the repair file is missing from its
        // path, which is the moment between moving the unreadable file aside and moving the new one in.
        var stateLog = new CapturingLogger<StateService>();
        stateLog.OnLogged = _ =>
        {
            if (!File.Exists(path))
            {
                throw new IOException("The process stopped while the repair file was being replaced.");
            }
        };
        (IPathResolver Resolver, SecureStateEncryptionService Encryption, SteamAuthStorageService SteamAuthStorage) parts =
            OperationRepairTests.StateParts(stateRoot);
        var stoppingState = new StateService(stateLog, parts.Resolver, parts.Encryption, parts.SteamAuthStorage);
        await using (OperationRepairTests.RepairHarness first = await OperationRepairTests.RepairHarness.CreateAsync(
            stateRoot,
            start: false,
            stateService: stoppingState,
            registrations: services =>
            {
                services.AddScoped(_ => harness.CreateContext());
                services.AddSingleton(harness.Datasources);
                services.AddSingleton(harness.Capabilities);
            }))
        {
            await Record.ExceptionAsync(() => first.Owner.StartAsync(CancellationToken.None));
            stateLog.OnLogged = null;
        }

        await using OperationRepairTests.RepairHarness restarted = await OperationRepairTests.RepairHarness.CreateAsync(
            stateRoot,
            start: false,
            registrations: services =>
            {
                services.AddScoped(_ => harness.CreateContext());
                services.AddSingleton(harness.Datasources);
                services.AddSingleton(harness.Capabilities);
            });
        // Recovery waits for setup, so what the start loaded is still pending when the test looks.
        restarted.StateService.SetSetupCompleted(false);
        using IHost host = restarted.CreateHost();
        await host.StartAsync(CancellationToken.None);

        IReadOnlyList<OperationRepair> pending = restarted.Owner.GetPendingRepairs();
        Assert.True(
            pending.Any(repair => repair.CacheClearing is { FullRepair: true }
                && repair.Sources.Any(source => source.Datasource == "alpha")),
            "After a start that stopped while it replaced the unreadable repair file, the next start owes alpha no full"
            + $" cache repair: {pending.Count} pending repairs, so the repair the unreadable file promised is lost.");
    }
}
