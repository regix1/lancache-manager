using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Models;

namespace LancacheManager.Infrastructure.Services;

public sealed class PersistentContainerImageService : ScheduledBackgroundService
{
    private readonly IServiceScopeFactory _scopes;

    public PersistentContainerImageService(
        ILogger<PersistentContainerImageService> logger,
        IConfiguration configuration,
        IServiceScopeFactory scopes)
        : base(logger, configuration)
    {
        _scopes = scopes;
    }

    protected override string ServiceName => "PersistentContainerImage";

    protected override TimeSpan Interval => TimeSpan.FromMinutes(1);

    public override string ServiceKey => "persistentContainerImage";

    protected override Task ExecuteWorkAsync(CancellationToken cancellationToken)
        => RunOnceAsync(cancellationToken);

    internal async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        using var scope = _scopes.CreateScope();
        var services = scope.ServiceProvider;
        var tasks = Enum.GetValues<PrefillPlatform>()
            .Select(platform => ProcessPlatformAsync(services, platform, cancellationToken))
            .ToArray();
        await Task.WhenAll(tasks);
    }

    private async Task ProcessPlatformAsync(
        IServiceProvider services,
        PrefillPlatform platform,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var daemon = PrefillDaemonServiceBase.ResolveDaemon(services, platform);
            if (daemon is not null)
            {
                await daemon.ReconcilePersistentImageAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Persistent container image reconciliation failed for platform {Platform}",
                platform);
        }
    }
}
