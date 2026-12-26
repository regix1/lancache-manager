using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Docker answers only after the app started, and nobody uses a prefill container. The check that runs every minute then
/// does what the start could not: a running always-on container shows as running again, and under full persistence a gone
/// one is made again.
/// </summary>
public sealed partial class PrefillContainerOrchestrationTests
{
    [Theory]
    [InlineData(PersistenceMode.KillOnRestart, DockerUnreachable, true)]
    [InlineData(PersistenceMode.KillOnRestart, ListsRefused, true)]
    [InlineData(PersistenceMode.KillOnRestart, ListsSilent, true)]
    [InlineData(PersistenceMode.KeepAcrossRestart, DockerUnreachable, true)]
    [InlineData(PersistenceMode.KeepAcrossRestart, ListsRefused, true)]
    [InlineData(PersistenceMode.KeepAcrossRestart, ListsSilent, true)]
    [InlineData(PersistenceMode.FullPersistence, DockerUnreachable, true)]
    [InlineData(PersistenceMode.FullPersistence, ListsRefused, true)]
    [InlineData(PersistenceMode.FullPersistence, ListsSilent, true)]
    [InlineData(PersistenceMode.KillOnRestart, DockerUnreachable, false)]
    [InlineData(PersistenceMode.KeepAcrossRestart, DockerUnreachable, false)]
    [InlineData(PersistenceMode.FullPersistence, DockerUnreachable, false)]
    [InlineData(PersistenceMode.FullPersistence, ListsRefused, false)]
    [InlineData(PersistenceMode.FullPersistence, ListsSilent, false)]
    public async Task TheMinuteCheckAfterALateDocker_BringsTheAlwaysOnContainerBackAsync(
        PersistenceMode mode, string failure, bool containerRuns)
    {
        EarlierRun run = await LeaveEarlierRunAsync(mode, containerRuns);
        using TestSteamDaemon daemon = run.Daemon;
        using ServiceProvider services = new ServiceCollection().AddSingleton<SteamDaemonService>(daemon).BuildServiceProvider();
        using var checks = new PersistentContainerImageService(NullLogger<PersistentContainerImageService>.Instance,
            new ConfigurationBuilder().Build(), services.GetRequiredService<IServiceScopeFactory>());
        BreakDocker(run.Gateway, failure);
        await daemon.StartAsync(CancellationToken.None).WaitAsync(LateDockerLimit);
        // A check while Docker still fails changes nothing and does not use up the later one.
        await checks.RunOnceAsync(CancellationToken.None).WaitAsync(LateDockerLimit);
        Assert.Null(daemon.GetActivePersistentSession());
        Assert.True(run.Gateway.ContainsContainer(run.PageContainer.Id));
        RepairDocker(run.Gateway);

        await checks.RunOnceAsync(CancellationToken.None).WaitAsync(LateDockerLimit);

        DaemonSession? alwaysOn = daemon.GetActivePersistentSession();
        bool expected = containerRuns || mode == PersistenceMode.FullPersistence;
        Assert.True(expected == alwaysOn is not null,
            $"the always-on container reads as {(alwaysOn is null ? "stopped" : "running")} after the check");
        if (alwaysOn is not null)
        {
            Assert.True(run.Gateway.ContainsContainer(alwaysOn.ContainerId));
            Assert.Equal(PrefillSessionStatus.Active, (await GetRowAsync(run.Options, alwaysOn.Id))!.Status);
        }
        if (containerRuns) Assert.Equal(run.AlwaysOnSessionId, alwaysOn!.Id);
        Assert.Equal(expected && !containerRuns ? 1 : 0, run.Gateway.CountOf("Create:"));
        await AssertPageContainerCleanedAsync(run);
    }
}
