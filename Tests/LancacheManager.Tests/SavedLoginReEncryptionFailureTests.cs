using System.Text.Json;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A saved login encrypted under the legacy key remains usable when rewriting it with the current key fails,
/// and a later start retries the rewrite once writes succeed.
/// </summary>
public sealed class SavedLoginReEncryptionFailureTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        $"lcm-saved-reencrypt-{Guid.NewGuid():N}");

    [Fact]
    public void SavedLoginReEncryptionFailure_KeepsReadableLoginAndRetriesOnNextStart()
    {
        Directory.CreateDirectory(_root);
        var configuration = new ConfigurationBuilder().Build();
        (LancacheManager.Core.Interfaces.IPathResolver resolver, _, _) = OperationRepairTests.StateParts(_root);
        IDataProtectionProvider protection = DataProtectionProvider.Create(
            new DirectoryInfo(Path.Combine(_root, "dp-keys")));
        var apiKeys = new ApiKeyService(NullLogger<ApiKeyService>.Instance, configuration, resolver);
        var encryption = new SecureStateEncryptionService(
            protection,
            apiKeys,
            NullLogger<SecureStateEncryptionService>.Instance);

        Guid accountId = Guid.NewGuid();
        var storage = new IntegrationFixture.FailingStorage(resolver, encryption)
        {
            FailSavedWrite = true
        };
        string savedDirectory = Path.Combine(storage.GetAuthDirectory(), "saved");
        Directory.CreateDirectory(savedDirectory);
        string savedPath = Path.Combine(savedDirectory, $"{accountId:N}.json");
        IDataProtector legacyProtector = protection.CreateProtector("LancacheManager.SteamAuth.v1");
        var legacy = new PersistedSteamAuthData
        {
            OwnerAccountId = accountId,
            Mode = "authenticated",
            Username = "steam-owner",
            RefreshToken = "ENC:" + legacyProtector.Protect("legacy-refresh-token")
        };
        File.WriteAllText(savedPath, JsonSerializer.Serialize(legacy));

        SteamAuthData loaded = storage.GetSavedLogin(accountId);

        Assert.Equal(1, storage.Writes);
        Assert.Equal("legacy-refresh-token", loaded.RefreshToken);
        Assert.True(storage.HasSavedLogin(accountId));
        Assert.Equal("ENC:", ReadRefreshTokenPrefix(savedPath));

        SteamAuthData cached = storage.GetSavedLogin(accountId);
        Assert.Equal("legacy-refresh-token", cached.RefreshToken);

        var restarted = new SteamAuthStorageService(
            NullLogger<SteamAuthStorageService>.Instance,
            resolver,
            encryption);
        SteamAuthData afterRestart = restarted.GetSavedLogin(accountId);
        Assert.Equal("legacy-refresh-token", afterRestart.RefreshToken);
        Assert.Equal("ENC2:", ReadRefreshTokenPrefix(savedPath));
    }

    private static string ReadRefreshTokenPrefix(string path)
    {
        PersistedSteamAuthData stored = JsonSerializer.Deserialize<PersistedSteamAuthData>(File.ReadAllText(path))!;
        int colon = stored.RefreshToken!.IndexOf(':', StringComparison.Ordinal);
        return stored.RefreshToken[..(colon + 1)];
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
