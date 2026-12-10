using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Reading api_key.txt at startup must fail when the existing path cannot be read instead of
/// silently generating a replacement key that clears all sessions and breaks ENC2 decryption.
/// An empty existing key file still generates a fresh key, and Decrypt propagates key-read errors
/// instead of returning null.
/// </summary>
public sealed class ApiKeyReadFailureTests : IDisposable
{
    private readonly string _root;

    public ApiKeyReadFailureTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "lm-api-key-read-" + Guid.NewGuid().ToString("N"));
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
    public void GetApiKey_WhenExistingKeyPathCannotBeRead_ThrowsAndDoesNotGenerateKey()
    {
        var keyPath = Path.Combine(_root, "api_key.txt");
        // Deterministic read failure on Linux (including as root) and Windows without chmod or open handles.
        Directory.CreateDirectory(keyPath);
        var logger = new CapturingLogger<ApiKeyService>();
        var service = CreateApiKeyService(keyPath, logger);

        var thrown = Record.Exception(() => service.GetApiKey());

        Assert.NotNull(thrown);
        Assert.True(
            thrown is IOException or UnauthorizedAccessException,
            $"expected IOException or UnauthorizedAccessException, got {thrown.GetType().Name}: {thrown.Message}");
        Assert.False(service.WasNewKeyGenerated, "a failed key read must never mark WasNewKeyGenerated");
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Error
            && entry.Message.Contains(keyPath, StringComparison.Ordinal));
    }

    [Fact]
    public void Decrypt_WhenExistingKeyPathCannotBeRead_PropagatesReadFailureInsteadOfReturningNull()
    {
        var keyPath = Path.Combine(_root, "api_key.txt");
        Directory.CreateDirectory(keyPath);
        var apiKeyService = CreateApiKeyService(keyPath, new CapturingLogger<ApiKeyService>());
        var encryption = new SecureStateEncryptionService(
            DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(_root, "dp-keys"))),
            apiKeyService,
            NullLogger<SecureStateEncryptionService>.Instance);

        var thrown = Record.Exception(() => encryption.Decrypt("ENC2:not-a-valid-payload"));

        Assert.NotNull(thrown);
        Assert.True(
            thrown is IOException or UnauthorizedAccessException,
            $"expected key read failure to propagate from Decrypt, got {thrown.GetType().Name}: {thrown.Message}");
        Assert.False(apiKeyService.WasNewKeyGenerated);
    }

    [Fact]
    public void GetApiKey_WhenExistingKeyFileIsEmpty_StillGeneratesAndSavesKey()
    {
        var keyPath = Path.Combine(_root, "api_key.txt");
        File.WriteAllText(keyPath, string.Empty);
        var service = CreateApiKeyService(keyPath, new CapturingLogger<ApiKeyService>());

        var key = service.GetApiKey();

        Assert.StartsWith("lm_", key, StringComparison.Ordinal);
        Assert.True(service.WasNewKeyGenerated);
        Assert.Equal(key, File.ReadAllText(keyPath).Trim());
    }

    private ApiKeyService CreateApiKeyService(string keyPath, CapturingLogger<ApiKeyService> logger)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Security:ApiKeyPath"] = keyPath
            })
            .Build();
        var pathResolver = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
        ((PathResolverProxy)(object)pathResolver).Root = _root;
        return new ApiKeyService(logger, configuration, pathResolver);
    }
}
