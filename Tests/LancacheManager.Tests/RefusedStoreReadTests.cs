using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A stored file that exists but whose read the file system refused once (an I/O error on the data mount) is not a
/// broken file: the next read tries it again, and nothing empty is kept in its place for a later save to write.
///
/// The refused read is a file that is a link to itself: it exists, and every open of it fails with "too many levels
/// of symbolic links". Creating a link needs no privilege off Windows, and the suite runs there.
/// </summary>
public sealed class RefusedStoreReadTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lm-refused-store-read-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void AnOperationHistoryThatFailedOneReadIsReadAgainAndNeverOverwrittenWithAnEmptyList()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string historyPath = Path.Combine(_root, nameof(IPathResolver.GetOperationsDirectory), "operation_history.json");
        Directory.CreateDirectory(Path.GetDirectoryName(historyPath)!);
        var saved = Guid.NewGuid();
        StateTestMethods.CreateStateService(_root).UpdateOperationStates(states =>
            states.Add(new OperationState { Id = saved, Type = OperationType.CacheClearing }));
        Assert.True(File.Exists(historyPath), "the operation history was not saved, so this case proves nothing");
        string asidePath = historyPath + ".saved";
        File.Move(historyPath, asidePath);
        File.CreateSymbolicLink(historyPath, historyPath);

        StateService service = StateTestMethods.CreateStateService(_root);
        _ = Record.Exception(() => service.GetOperationStates());
        File.Delete(historyPath);
        File.Move(asidePath, historyPath);

        Assert.True(service.GetOperationStates().Any(state => state.Id == saved),
            "the operation history is readable again, and the app still answers with an empty history because one "
            + "failed read left it in place until a restart");

        service.UpdateOperationStates(states =>
            states.Add(new OperationState { Id = Guid.NewGuid(), Type = OperationType.CacheClearing }));
        Assert.True(StateTestMethods.CreateStateService(_root).GetOperationStates().Any(state => state.Id == saved),
            "the next save after one failed read wrote a history without the saved operations over the file");
    }

    [Fact]
    public void ASavedLoginWhoseKeyFileFailedOneReadIsKept()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Directory.CreateDirectory(_root);
        var paths = new AuthCredentialFormatTests.TempDirPathResolver(_root);
        string keysDirectory = Path.Combine(_root, "keys");
        NewEpicStorage(paths, keysDirectory).SaveAuthData(new EpicAuthData { RefreshToken = "refresh", DisplayName = "owner" });
        string credentialsPath = Path.Combine(paths.GetSecurityDirectory(), "epic_auth", "credentials.json");
        Assert.True(File.Exists(credentialsPath), "the login was not saved, so this case proves nothing");
        foreach (string keyFile in Directory.GetFiles(keysDirectory))
        {
            File.Delete(keyFile);
            File.CreateSymbolicLink(keyFile, keyFile);
        }

        _ = Record.Exception(() => NewEpicStorage(paths, keysDirectory).GetAuthData());

        Assert.True(File.Exists(credentialsPath),
            "the encryption key file could not be read once, and the saved Epic login was deleted as if it could "
            + "not be decrypted");
    }

    // A new key ring each time, so the read of the key files happens again instead of coming from memory.
    private static EpicAuthStorageService NewEpicStorage(IPathResolver paths, string keysDirectory)
    {
        var keys = new ApiKeyService(NullLogger<ApiKeyService>.Instance, new ConfigurationBuilder().Build(), paths);
        var encryption = new SecureStateEncryptionService(
            DataProtectionProvider.Create(new DirectoryInfo(keysDirectory)), keys,
            NullLogger<SecureStateEncryptionService>.Instance);
        return new EpicAuthStorageService(NullLogger<EpicAuthStorageService>.Instance, paths, encryption);
    }
}
