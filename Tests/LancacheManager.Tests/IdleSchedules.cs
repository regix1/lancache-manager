using LancacheManager.Infrastructure.Services.Base;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>Schedules whose run does nothing, for tests of the settings around a run.</summary>
internal sealed class IdleScheduledService(string key, TimeSpan interval)
    : ScheduledBackgroundService(NullLogger.Instance, new ConfigurationBuilder().Build())
{
    public override string ServiceKey => key;
    protected override string ServiceName => key;
    protected override TimeSpan Interval => interval;
    protected override TimeSpan StartupDelay => TimeSpan.Zero;
    public override bool DefaultRunOnStartup => false;

    protected override Task ExecuteWorkAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

internal sealed class IdleConfigurableService(string key, TimeSpan interval)
    : ConfigurableScheduledService(NullLogger.Instance, interval)
{
    public string ScheduleServiceKey => key;
    protected override string ServiceName => key;
    protected override TimeSpan StartupDelay => TimeSpan.Zero;
    public override bool DefaultRunOnStartup => false;

    protected override Task ExecuteWorkAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
