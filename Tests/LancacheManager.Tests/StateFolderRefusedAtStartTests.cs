using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A folder the app cannot enter at a start is not a new install. Each file <see cref="StateService"/> keeps holds
/// what it held once the folder opens again, also after the next save, while an install with no file or no folder
/// still starts with the defaults.
///
/// The refused folder is a link to itself: every open below it fails with "too many levels of symbolic links", and
/// File.Exists answers false for every file in it, as it does for a folder the app has no rights on. Creating a link
/// needs no privilege off Windows, and the suite runs there.
/// </summary>
public sealed class StateFolderRefusedAtStartTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lm-state-folder-refused-" + Guid.NewGuid().ToString("N"));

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
    public void AFolderRefusedAtTheStartKeepsWhatItHoldsThroughTheNextSave(string target)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        StateService noFile = NewService("no-file", target, out string emptyFolder);
        Assert.Null(Record.Exception(() => Read(noFile, target)));
        StateService noFolder = NewService("no-folder", target, out string missingFolder);
        Directory.Delete(missingFolder, recursive: true);
        Assert.Null(Record.Exception(() => Read(noFolder, target)));
        Assert.True(Directory.Exists(emptyFolder));

        Guid saved = Guid.NewGuid();
        Save(NewService("used", target, out string folder), target, saved);
        string[] fileNames = Directory.GetFiles(folder).Select(path => Path.GetFileName(path)).ToArray();
        Assert.True(Holds(NewService("used", target, out _), target, saved),
            $"{target}: the first save did not reach the disk, so this case proves nothing");

        StateService started = NewService("used", target, out _);
        string movedFolder = folder + ".moved";
        Directory.Move(folder, movedFolder);
        Directory.CreateSymbolicLink(folder, folder);
        string refusedFile = Path.Combine(folder, Assert.Single(fileNames));
        Assert.False(File.Exists(refusedFile), "the refused file reads as present, so this case proves nothing");
        Exception? refusal = Record.Exception(() => File.ReadAllText(refusedFile));
        Assert.False(refusal is null or FileNotFoundException or DirectoryNotFoundException,
            $"the folder reads as missing instead of refused ({refusal?.GetType().Name}), so this case proves nothing");

        _ = Record.Exception(() => Read(started, target));
        File.Delete(folder);
        Directory.Move(movedFolder, folder);
        Save(started, target, Guid.NewGuid());

        Assert.True(
            Holds(NewService("used", target, out _), target, saved),
            $"{target}: the folder could not be entered at the start, and once it opened again the next save wrote "
            + "a new install's defaults over what the file held");
    }

    private StateService NewService(string install, string target, out string folder)
    {
        (IPathResolver resolver, SecureStateEncryptionService encryption, SteamAuthStorageService steamAuth) =
            OperationRepairTests.StateParts(Path.Combine(_root, install));
        folder = target == "state" ? resolver.GetStateDirectory() : resolver.GetOperationsDirectory();
        Directory.CreateDirectory(folder);
        return new StateService(NullLogger<StateService>.Instance, resolver, encryption, steamAuth);
    }

    private static void Read(StateService service, string target)
    {
        switch (target)
        {
            case "state":
                _ = service.GetState();
                break;
            case "cache-operations":
                _ = service.GetCacheClearOperations();
                break;
            case "operation-history":
                _ = service.GetOperationStates();
                break;
            default:
                _ = service.LoadOperationRepairs();
                break;
        }
    }

    private static void Save(StateService service, string target, Guid id)
    {
        switch (target)
        {
            case "state":
                service.UpdateState(state => state.AllowedTimeFormats = [.. state.AllowedTimeFormats, id.ToString()]);
                break;
            case "cache-operations":
                service.UpdateCacheClearOperations(operations => operations.Add(new CacheClearOperation
                {
                    Id = id,
                    Status = OperationStatus.Running,
                    Message = "clearing",
                    StartTime = DateTime.UtcNow
                }));
                break;
            case "operation-history":
                service.UpdateOperationStates(operations => operations.Add(new OperationState
                {
                    Id = id,
                    Type = OperationType.LogProcessing,
                    Status = OperationStatus.Completed,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                }));
                break;
            default:
                OperationRepair repair = OperationRepairTests.NewLogProcessingRepair();
                repair.Id = id;
                service.SaveOperationRepairs([.. service.LoadOperationRepairs(), repair]);
                break;
        }
    }

    private static bool Holds(StateService service, string target, Guid id) => target switch
    {
        "state" => service.GetState().AllowedTimeFormats.Contains(id.ToString()),
        "cache-operations" => service.GetCacheClearOperations().Any(operation => operation.Id == id),
        "operation-history" => service.GetOperationStates().Any(operation => operation.Id == id),
        _ => service.LoadOperationRepairs().Any(repair => repair.Id == id)
    };
}
