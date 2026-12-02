using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// After a whole-file load failure of <c>state.json</c>, <c>cache_operations.json</c>, or
/// <c>operation_history.json</c>, the first save moves the unreadable file aside to
/// <c>&lt;path&gt;.unreadable-&lt;UTC&gt;</c> with its original bytes intact, logs one warning naming both paths,
/// writes the new state normally, and does not create a second <c>.unreadable-*</c> file on later saves.
/// </summary>
public sealed class UnreadableStateSetAsideTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lm-state-set-aside-" + Guid.NewGuid().ToString("N"));

    public UnreadableStateSetAsideTests()
    {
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
    public void FirstSaveAfterUnreadableLoad_MovesOriginalFileAsideOnceWithWarningAndWritesNewContent()
    {
        var failures = new List<string>();
        CheckStateFileSetAside(failures);
        CheckCacheOperationsSetAside(failures);
        CheckOperationHistorySetAside(failures);

        Assert.True(failures.Count == 0,
            "saving after a whole-file load failure overwrote the unreadable file instead of setting it aside once: "
            + string.Join("; ", failures));
    }

    private void CheckStateFileSetAside(List<string> failures)
    {
        var folder = Path.Combine(_root, "state-case");
        var (service, logger, stateDir, _) = CreateService(folder);
        var statePath = Path.Combine(stateDir, "state.json");
        const string damagedBytes = "<<<unparseable-whole-state-json";
        File.WriteAllText(statePath, damagedBytes);

        _ = service.GetState();
        if (File.ReadAllText(statePath) != damagedBytes)
        {
            failures.Add("state.json was rewritten during failed GetState() load before any save");
            return;
        }

        service.UpdateState(state => state.TopGameCount = 37);

        VerifySetAsideOnce(
            label: "state.json",
            filePath: statePath,
            expectedDamagedBytes: damagedBytes,
            logger: logger,
            secondSave: () => service.UpdateState(state => state.TopGameCount = 38),
            verifyReloaded: () =>
            {
                var (reloaded, _, _, _) = CreateService(folder);
                return reloaded.GetState().TopGameCount == 38;
            },
            failures: failures);
    }

    private void CheckCacheOperationsSetAside(List<string> failures)
    {
        var folder = Path.Combine(_root, "cache-ops-case");
        var (service, logger, _, opsDir) = CreateService(folder);
        Directory.CreateDirectory(opsDir);
        var cacheOpsPath = Path.Combine(opsDir, "cache_operations.json");
        const string damagedBytes = "{\"notAnArray\":true";
        File.WriteAllText(cacheOpsPath, damagedBytes);

        Assert.Empty(service.GetCacheClearOperations());

        var firstId = Guid.NewGuid();
        service.UpdateCacheClearOperations(ops => ops.Add(new CacheClearOperation
        {
            Id = firstId,
            Status = OperationStatus.Running,
            Message = "clearing",
            StartTime = DateTime.UtcNow
        }));

        var secondId = Guid.NewGuid();
        VerifySetAsideOnce(
            label: "cache_operations.json",
            filePath: cacheOpsPath,
            expectedDamagedBytes: damagedBytes,
            logger: logger,
            secondSave: () => service.UpdateCacheClearOperations(ops => ops.Add(new CacheClearOperation
            {
                Id = secondId,
                Status = OperationStatus.Running,
                Message = "clearing-2",
                StartTime = DateTime.UtcNow
            })),
            verifyReloaded: () =>
            {
                var (reloaded, _, _, _) = CreateService(folder);
                var ids = reloaded.GetCacheClearOperations().Select(o => o.Id).ToHashSet();
                return ids.Contains(firstId) && ids.Contains(secondId);
            },
            failures: failures);
    }

    private void CheckOperationHistorySetAside(List<string> failures)
    {
        var folder = Path.Combine(_root, "op-history-case");
        var (service, logger, _, opsDir) = CreateService(folder);
        Directory.CreateDirectory(opsDir);
        var historyPath = Path.Combine(opsDir, "operation_history.json");
        const string damagedBytes = "<<<broken-operation-history";
        File.WriteAllText(historyPath, damagedBytes);

        Assert.Empty(service.GetOperationStates());

        var firstId = Guid.NewGuid();
        service.UpdateOperationStates(states => states.Add(new OperationState
        {
            Id = firstId,
            Type = OperationType.LogProcessing,
            Status = OperationStatus.Completed,
            Message = "done",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        }));

        var secondId = Guid.NewGuid();
        VerifySetAsideOnce(
            label: "operation_history.json",
            filePath: historyPath,
            expectedDamagedBytes: damagedBytes,
            logger: logger,
            secondSave: () => service.UpdateOperationStates(states => states.Add(new OperationState
            {
                Id = secondId,
                Type = OperationType.LogProcessing,
                Status = OperationStatus.Completed,
                Message = "done-2",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            })),
            verifyReloaded: () =>
            {
                var (reloaded, _, _, _) = CreateService(folder);
                var ids = reloaded.GetOperationStates().Select(o => o.Id).ToHashSet();
                return ids.Contains(firstId) && ids.Contains(secondId);
            },
            failures: failures);
    }

    private static void VerifySetAsideOnce(
        string label,
        string filePath,
        string expectedDamagedBytes,
        CapturingLogger<StateService> logger,
        Action secondSave,
        Func<bool> verifyReloaded,
        List<string> failures)
    {
        var dir = Path.GetDirectoryName(filePath)!;
        var pattern = Path.GetFileName(filePath) + ".unreadable-*";
        var backupsAfterFirstSave = Directory.GetFiles(dir, pattern);
        if (backupsAfterFirstSave.Length != 1)
        {
            failures.Add($"{label}: expected 1 `{pattern}` file after first save, found {backupsAfterFirstSave.Length}");
            return;
        }

        var movedTo = backupsAfterFirstSave[0];
        if (File.ReadAllText(movedTo) != expectedDamagedBytes)
        {
            failures.Add($"{label}: `{Path.GetFileName(movedTo)}` did not preserve the original unreadable bytes");
        }

        var warningCount = logger.Entries.Count(entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains(filePath, StringComparison.Ordinal)
            && entry.Message.Contains(movedTo, StringComparison.Ordinal));
        if (warningCount != 1)
        {
            failures.Add($"{label}: expected 1 warning naming both `{filePath}` and `{movedTo}`, found {warningCount}");
        }

        secondSave();
        var backupsAfterSecondSave = Directory.GetFiles(dir, pattern);
        if (backupsAfterSecondSave.Length != 1)
        {
            failures.Add($"{label}: expected flag cleared after first set-aside (1 backup), found {backupsAfterSecondSave.Length} after second save");
        }

        if (!verifyReloaded())
        {
            failures.Add($"{label}: saved content after set-aside did not round-trip on reload");
        }
    }

    private static (StateService Service, CapturingLogger<StateService> Logger, string StateDir, string OperationsDir) CreateService(string root)
    {
        Directory.CreateDirectory(root);
        var configuration = new ConfigurationBuilder().Build();
        var pathResolver = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
        ((PathResolverProxy)(object)pathResolver).Root = root;

        var keyRing = DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(root, "dp-keys")));
        var apiKeyService = new ApiKeyService(NullLogger<ApiKeyService>.Instance, configuration, pathResolver);
        var encryption = new SecureStateEncryptionService(
            keyRing, apiKeyService, NullLogger<SecureStateEncryptionService>.Instance);
        var steamAuth = new SteamAuthStorageService(NullLogger<SteamAuthStorageService>.Instance, pathResolver, encryption);
        var logger = new CapturingLogger<StateService>();
        var service = new StateService(logger, pathResolver, encryption, steamAuth);
        return (service, logger, pathResolver.GetStateDirectory(), pathResolver.GetOperationsDirectory());
    }
}
