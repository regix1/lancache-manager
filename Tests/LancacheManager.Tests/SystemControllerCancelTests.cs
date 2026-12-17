using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed class SystemControllerCancelTests
{
    [Fact]
    public async Task IsRsyncAvailableAsync_CanceledToken_ThrowsOperationCanceledExceptionAsync()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        using var owner = new CacheClearingRsyncAvailabilityTests();
        (CacheClearingService cacheClearingService, _) = owner.CreateService((_, cancellationToken) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
        });

        var controller = new SystemController(
            stateService: null!,
            new ConfigurationBuilder().Build(),
            NullLogger<SystemController>.Instance,
            pathResolver: null!,
            cacheClearingService: cacheClearingService,
            steamKit2Service: null!,
            datasourceService: null!,
            notifications: null!,
            userPreferencesService: null!,
            capabilityService: null!,
            nginxLogRotationService: null!,
            cacheManagementService: null!,
            dbContextFactory: null!,
            claimWindow: null!);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => controller.IsRsyncAvailableAsync(cts.Token));
    }
}
