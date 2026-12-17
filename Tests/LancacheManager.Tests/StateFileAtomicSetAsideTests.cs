using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LancacheManager.Tests;

/// <summary>
/// Every unreadable state or operation file writer in <see cref="StateService"/> copies the damaged
/// file aside before replacing the live path in one rename, so the live path is never absent on disk
/// and a process stop during the set-aside warning log leaves the replacement file intact on restart.
/// </summary>
public sealed class StateFileAtomicSetAsideTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lm-state-atomic-set-aside-" + Guid.NewGuid().ToString("N"));

    public StateFileAtomicSetAsideTests()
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

    [Theory]
    [InlineData("state")]
    [InlineData("cache-operations")]
    [InlineData("operation-history")]
    [InlineData("operation-repairs")]
    public void StopDuringSetAsideWarningLog_LeavesReplacementFileOnDiskAndBackupIntact(string target)
    {
        string folder = Path.Combine(_root, target);
        (IPathResolver resolver, SecureStateEncryptionService encryption, SteamAuthStorageService steamAuth) =
            OperationRepairTests.StateParts(folder);
        string filePath = target switch
        {
            "state" => Path.Combine(resolver.GetStateDirectory(), "state.json"),
            "cache-operations" => Path.Combine(resolver.GetOperationsDirectory(), "cache_operations.json"),
            "operation-history" => Path.Combine(resolver.GetOperationsDirectory(), "operation_history.json"),
            _ => Path.Combine(resolver.GetOperationsDirectory(), "operation_repairs.json")
        };
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        const string DamagedBytes = "<<<unreadable-state-bytes";
        File.WriteAllText(filePath, DamagedBytes);

        var logger = new CapturingLogger<StateService>();
        var service = new StateService(logger, resolver, encryption, steamAuth);

        Guid itemId = Guid.NewGuid();
        if (target == "state")
        {
            _ = service.GetState();
        }
        else if (target == "cache-operations")
        {
            Assert.Empty(service.GetCacheClearOperations());
        }
        else if (target == "operation-history")
        {
            Assert.Empty(service.GetOperationStates());
        }
        else
        {
            Assert.ThrowsAny<Exception>(() => service.LoadOperationRepairs());
        }

        bool sawMissingDuringLog = false;
        bool stoppedAtWarning = false;
        logger.OnLogged = entry =>
        {
            if (!File.Exists(filePath))
            {
                sawMissingDuringLog = true;
            }

            if (!stoppedAtWarning
                && entry.Level == LogLevel.Warning
                && entry.Message.Contains(filePath, StringComparison.Ordinal))
            {
                stoppedAtWarning = true;
                throw new IOException("Simulated process stop during set-aside warning log.");
            }
        };

        Record.Exception(() =>
        {
            if (target == "state")
            {
                service.UpdateState(state => state.TopGameCount = 41);
            }
            else if (target == "cache-operations")
            {
                service.UpdateCacheClearOperations(ops => ops.Add(new CacheClearOperation
                {
                    Id = itemId,
                    Status = OperationStatus.Running,
                    Message = "clearing",
                    StartTime = DateTime.UtcNow
                }));
            }
            else if (target == "operation-history")
            {
                service.UpdateOperationStates(states => states.Add(new OperationState
                {
                    Id = itemId,
                    Type = OperationType.LogProcessing,
                    Status = OperationStatus.Completed,
                    Message = "done",
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                }));
            }
            else
            {
                OperationRepair repair = OperationRepairTests.NewLogProcessingRepair();
                itemId = repair.Id;
                service.SaveOperationRepairs([repair], setAsideUnreadable: true);
            }
        });

        Assert.False(sawMissingDuringLog, $"{target}: live file disappeared before or during logging");
        Assert.True(stoppedAtWarning, $"{target}: set-aside warning log was never reached");
        Assert.True(File.Exists(filePath), $"{target}: live file is missing after stop during warning log");

        string backup = Assert.Single(Directory.GetFiles(
            Path.GetDirectoryName(filePath)!,
            Path.GetFileName(filePath) + ".unreadable-*"));
        Assert.Equal(DamagedBytes, File.ReadAllText(backup));

        (IPathResolver reloadResolver, SecureStateEncryptionService reloadEncryption, SteamAuthStorageService reloadSteamAuth) =
            OperationRepairTests.StateParts(folder);
        var reloaded = new StateService(new CapturingLogger<StateService>(), reloadResolver, reloadEncryption, reloadSteamAuth);
        if (target == "state")
        {
            Assert.Equal(41, reloaded.GetState().TopGameCount);
        }
        else if (target == "cache-operations")
        {
            Assert.Equal(itemId, Assert.Single(reloaded.GetCacheClearOperations()).Id);
        }
        else if (target == "operation-history")
        {
            Assert.Equal(itemId, Assert.Single(reloaded.GetOperationStates()).Id);
        }
        else
        {
            Assert.Equal(itemId, Assert.Single(reloaded.LoadOperationRepairs()).Id);
        }
    }
}
