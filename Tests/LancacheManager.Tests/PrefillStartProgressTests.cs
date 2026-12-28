using System.Reflection;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed class PrefillStartProgressTests
{
    [Fact]
    public void SetStartStepDoesNothingWithoutARecordAndUsesOldestRecordForTwoStarts()
    {
        using var doubles = new PrefillContainerOrchestrationTests();
        (_, IDbContextFactory<AppDbContext> database) = PrefillContainerOrchestrationTests.NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var gateway = new RecordingContainerGateway();
        using PrefillDaemonServiceBase daemon = PrefillContainerOrchestrationTests.BuildDaemon(
            PrefillPlatform.Steam,
            doubles.MakeDeps(database, sessions, PrefillContainerOrchestrationTests.Config(PersistenceMode.FullPersistence, false)),
            gateway);

        Guid userId = Guid.NewGuid();
        Guid otherUserId = Guid.NewGuid();

        // No record exists yet: SetStartStep does nothing and GetStart returns null step.
        daemon.SetStartStep(userId, SessionStartStep.StartingContainer);
        Assert.Equal((null, null), daemon.GetStart(userId));

        // Two starts for one user (e.g., two tabs): oldest record is updated and read.
        SessionStart first = daemon.BeginStart(userId);
        SessionStart second = daemon.BeginStart(userId);
        Assert.Equal((SessionStartStep.Preparing, null), daemon.GetStart(userId));
        Assert.Equal((null, null), daemon.GetStart(otherUserId));

        daemon.SetStartStep(userId, SessionStartStep.StartingContainer);
        Assert.Equal(SessionStartStep.StartingContainer, first.Step);
        Assert.Equal(SessionStartStep.Preparing, second.Step);
        Assert.Equal((SessionStartStep.StartingContainer, null), daemon.GetStart(userId));

        // Ending the oldest leaves the second start active.
        daemon.EndStart(first);
        Assert.Equal((SessionStartStep.Preparing, null), daemon.GetStart(userId));

        // While bytes are present, Preparing reads as DownloadingImage, while StartingContainer stays StartingContainer.
        FieldInfo downloadedBytesField = typeof(PrefillDaemonServiceBase)
            .GetField("_downloadedBytes", BindingFlags.Instance | BindingFlags.NonPublic)!;
        downloadedBytesField.SetValue(daemon, 4096L);
        Assert.Equal((SessionStartStep.DownloadingImage, 4096L), daemon.GetStart(userId));

        daemon.SetStartStep(userId, SessionStartStep.StartingContainer);
        Assert.Equal((SessionStartStep.StartingContainer, 4096L), daemon.GetStart(userId));

        daemon.EndStart(second);
        Assert.Equal((null, 4096L), daemon.GetStart(userId));
    }
}
