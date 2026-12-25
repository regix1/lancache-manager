using LancacheManager.Configuration;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Platform;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A logs folder this app may not write because of its ownership or mode gets the PUID/PGID advice from every log
/// action that refuses it, while a logs folder mounted read-only on purpose keeps the remove-:ro text.
/// </summary>
public sealed class OwnershipDeniedLogsFolderRefusalTests
{
    private const string Advice = "incorrect PUID/PGID settings";
    private const string DeniedKey = "errors.corruption.datasourceNotWritable";
    private const string ReadOnlyMountKey = "errors.logs.directoryReadOnly";
    private const string UncheckedKey = "errors.corruption.datasourceUnchecked";

    [Fact]
    public async Task TheLogRoutesGiveAnOwnershipDeniedLogsFolderTheOwnershipAdviceAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture();
        fixture.Datasources.GetDatasource("alpha")!.LogsWriteAccess = DirectoryWriteAccess.OwnershipOrModeDenied;

        var removal = Assert.IsType<BadRequestObjectResult>(
            await fixture.Controller.RemoveServiceLogsFromDatasourceAsync("alpha", "steam"));
        var delete = Assert.IsType<BadRequestObjectResult>(
            await fixture.Controller.DeleteLogFileAsync("alpha"));

        foreach (var refused in new[] { removal, delete })
        {
            var error = Assert.IsType<ErrorResponse>(refused.Value);
            Assert.Equal(DeniedKey, error.StageKey);
            Assert.Contains(Advice, error.Error, StringComparison.Ordinal);
        }
    }

    [LinuxFact]
    public async Task ALogsFolderClosedSinceTheLastProbeIsNotReportedAsAMissingLogAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture();
        string logs = fixture.AlphaLogPath;
        string aside = logs + "-aside";
        string accessLog = Path.Combine(logs, "access.log");
        await File.WriteAllTextAsync(accessLog, "one\n", CancellationToken.None);
        fixture.Datasources.GetDatasource("alpha")!.LogsWriteAccess = DirectoryWriteAccess.Writable;

        Directory.Move(logs, aside);
        try
        {
            RefusedFileLink.Create(logs);
            Assert.False(File.Exists(accessLog), "the log can still be looked at, so this case proves nothing");

            BadRequestObjectResult refused = Assert.IsType<BadRequestObjectResult>(
                await fixture.Controller.DeleteLogFileAsync("alpha"));

            ErrorResponse error = Assert.IsType<ErrorResponse>(refused.Value);
            Assert.Equal(DeniedKey, error.StageKey);
            Assert.Contains(Advice, error.Error, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(logs);
            Directory.Move(aside, logs);
        }
        Assert.Equal("one\n", await File.ReadAllTextAsync(accessLog, CancellationToken.None));
    }

    [Fact]
    public async Task TheLogRoutesNameALogsFolderTheProbeCouldNotCheckAsUncheckedAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture();
        fixture.Datasources.GetDatasource("alpha")!.LogsWriteAccess = DirectoryWriteAccess.Indeterminate;

        var removal = Assert.IsType<BadRequestObjectResult>(
            await fixture.Controller.RemoveServiceLogsFromDatasourceAsync("alpha", "steam"));
        var delete = Assert.IsType<BadRequestObjectResult>(
            await fixture.Controller.DeleteLogFileAsync("alpha"));

        foreach (var refused in new[] { removal, delete })
        {
            var error = Assert.IsType<ErrorResponse>(refused.Value);
            Assert.Equal(UncheckedKey, error.StageKey);
            Assert.DoesNotContain(Advice, error.Error, StringComparison.Ordinal);
            Assert.DoesNotContain("read-only", error.Error, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task TheServiceLogRemovalGivesOnlyAnOwnershipDeniedLogsFolderTheOwnershipAdviceAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "lm-denied-logs-" + Guid.NewGuid().ToString("N"));
        var logs = Path.Combine(root, "alpha-logs");
        Directory.CreateDirectory(logs);
        Directory.CreateDirectory(Path.Combine(root, "alpha-cache"));
        try
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["LanCache:DataSources:0:Name"] = "alpha",
                    ["LanCache:DataSources:0:CachePath"] = Path.Combine(root, "alpha-cache"),
                    ["LanCache:DataSources:0:LogPath"] = logs,
                    ["LanCache:DataSources:0:Enabled"] = "true",
                    ["LanCache:DataSources:0:SchemeOverride"] = DatasourceSchemeOverrideValues.Monolithic
                })
                .Build();
            var paths = new AuthCredentialFormatTests.TempDirPathResolver(root);
            var datasources = new DatasourceService(configuration, paths, NullLogger<DatasourceService>.Instance);
            // The refusal is decided before any other part of the removal runs, so nothing else is needed.
            var removal = new RustLogRemovalService(
                NullLogger<RustLogRemovalService>.Instance,
                paths,
                notifications: null!,
                cacheManagementService: null!,
                rustProcessHelper: null!,
                nginxLogRotationService: null!,
                dbContextFactory: null!,
                datasourceService: datasources,
                operationTracker: null!,
                stateService: null!,
                operationStateService: null!,
                conflictChecker: null!);

            datasources.GetDatasource("alpha")!.LogsWriteAccess = DirectoryWriteAccess.OwnershipOrModeDenied;
            var denied = await Assert.ThrowsAsync<ValidationException>(
                () => removal.StartRemovalForDatasourceInBackgroundAsync("steam", "alpha").WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(DeniedKey, denied.StageKey);
            Assert.Contains(Advice, denied.Message, StringComparison.Ordinal);

            datasources.GetDatasource("alpha")!.LogsWriteAccess = DirectoryWriteAccess.ReadOnlyMount;
            var mounted = await Assert.ThrowsAsync<ValidationException>(
                () => removal.StartRemovalForDatasourceInBackgroundAsync("steam", "alpha").WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(ReadOnlyMountKey, mounted.StageKey);
            Assert.DoesNotContain(Advice, mounted.Message, StringComparison.Ordinal);

            datasources.GetDatasource("alpha")!.LogsWriteAccess = DirectoryWriteAccess.Indeterminate;
            var notChecked = await Assert.ThrowsAsync<ValidationException>(
                () => removal.StartRemovalForDatasourceInBackgroundAsync("steam", "alpha").WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(UncheckedKey, notChecked.StageKey);
            Assert.DoesNotContain(Advice, notChecked.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("read-only", notChecked.Message, StringComparison.Ordinal);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // A temp folder that will not delete is not worth failing a test over.
            }
        }
    }
}
