using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed partial class PrefillContainerOrchestrationTests
{
    // The person's "clear stored logins" request goes away while the clear lists the stopped persistent
    // containers. That is the request's cancel, not a failed list: the clear ends canceled, warns about
    // nothing, and does not go on to remove the auth volume.
    [Fact]
    public async Task ACallerCancelDuringTheAuthVolumeContainerListEndsTheClearCanceledAsync()
    {
        (DbContextOptions<AppDbContext> _, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessionService = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var gateway = new RecordingContainerGateway();
        var logger = new global::LancacheManager.Tests.CapturingLogger<SteamDaemonService>();
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessionService, Config(PersistenceMode.KeepAcrossRestart, steamEnabled: true)), gateway, logger: logger);
        await daemon.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);

        using var request = new CancellationTokenSource();
        await request.CancelAsync();
        // Docker answers a call whose caller has gone away with the caller's cancel.
        gateway.FailNextListContainers(new OperationCanceledException(request.Token));
        int listsBefore = gateway.CountOf("List");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => daemon.ClearPersistentAuthVolumeAsync(request.Token).WaitAsync(TestTimeout));

        Assert.True(gateway.CountOf("List") > listsBefore, "the clear never reached its container list");
        Assert.Equal(0, gateway.CountOf("RemoveVolume:"));
        LogEntry[] cancelsLoggedAsFailures = logger.Entries
            .Where(entry => entry.Level >= LogLevel.Warning && entry.Exception is OperationCanceledException)
            .ToArray();
        Assert.True(
            cancelsLoggedAsFailures.Length == 0,
            "the request's cancel during the auth volume clear was logged as a failure: "
            + string.Join(" | ", cancelsLoggedAsFailures.Select(entry => $"{entry.Level}: {entry.Message}")));
    }
}
