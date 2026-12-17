using System.Reflection;
using System.Runtime.CompilerServices;
using LancacheManager.Configuration;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A log position reset lists each series on the log mount before it resets anything, and that read
/// takes the request token. A request that already ended starts no read and resets nothing.
/// </summary>
public sealed class RustLogProcessorServiceCancelTests : IDisposable
{
    private const long KeptPosition = 42;

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lcm-reset-cancel-{Guid.NewGuid():N}");

    [Fact]
    public async Task ACanceledResetOfEveryDatasourceResetsNothingAsync()
    {
        (RustLogProcessorService processor, StateService state) = CreateProcessor();
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processor.ResetLogPosition(canceled.Token));

        Assert.Equal(KeptPosition, state.GetLogPosition("alpha"));
    }

    [Fact]
    public async Task ACanceledResetOfOneDatasourceResetsNothingAsync()
    {
        (RustLogProcessorService processor, StateService state) = CreateProcessor();
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processor.ResetLogPosition("alpha", canceled.Token));

        Assert.Equal(KeptPosition, state.GetLogPosition("alpha"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private (RustLogProcessorService Processor, StateService State) CreateProcessor()
    {
        string cachePath = Path.Combine(_root, "cache");
        string logPath = Path.Combine(_root, "logs");
        Directory.CreateDirectory(cachePath);
        Directory.CreateDirectory(logPath);
        IConfigurationRoot configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LanCache:DataSources:0:Name"] = "alpha",
                ["LanCache:DataSources:0:CachePath"] = cachePath,
                ["LanCache:DataSources:0:LogPath"] = logPath,
                ["LanCache:DataSources:0:Enabled"] = "true",
                ["LanCache:DataSources:0:SchemeOverride"] = DatasourceSchemeOverrideValues.Monolithic
            })
            .Build();
        IPathResolver pathResolver = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
        ((PathResolverProxy)(object)pathResolver).Root = _root;
        StateService state = StateTestMethods.CreateStateService(Path.Combine(_root, "state"));
        state.SetLogPosition("alpha", KeptPosition);

        var processor = (RustLogProcessorService)RuntimeHelpers.GetUninitializedObject(typeof(RustLogProcessorService));
        SetField(processor, "_datasourceService", new DatasourceService(configuration, pathResolver, NullLogger<DatasourceService>.Instance));
        SetField(processor, "_pathResolver", pathResolver);
        SetField(processor, "_stateService", state);
        SetField(processor, "_logger", NullLogger<RustLogProcessorService>.Instance);
        return (processor, state);
    }

    private static void SetField(RustLogProcessorService processor, string name, object value) =>
        (typeof(RustLogProcessorService).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"RustLogProcessorService no longer has a field {name}."))
            .SetValue(processor, value);
}
