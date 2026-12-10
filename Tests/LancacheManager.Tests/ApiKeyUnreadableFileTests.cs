using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// An api_key.txt that is there but cannot be read (an I/O error on the data mount, a volume whose owner
/// changed) is not a first start. Startup reads the key, and when it is told a new one was made it clears
/// every session, and every secret saved under the old key stops decrypting. So a key file that exists and
/// fails to read must never be replaced by a new key: startup stops instead.
///
/// The read failure is a key file path that is a link to itself: it exists, and every open of it fails with
/// "too many levels of symbolic links" on every attempt. Creating a link needs no privilege off Windows, and the
/// suite runs there.
/// </summary>
public sealed class ApiKeyUnreadableFileTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lm-api-key-unreadable-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void AKeyFileThatExistsButCannotBeReadIsNeverReplacedByANewKey()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Directory.CreateDirectory(_root);
        var keyPath = Path.Combine(_root, "api_key.txt");
        File.CreateSymbolicLink(keyPath, keyPath);
        Assert.True(File.Exists(keyPath), "the key file does not read as present, so this case proves nothing");
        Assert.ThrowsAny<IOException>(() => File.ReadAllText(keyPath));

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Security:ApiKeyPath"] = keyPath })
            .Build();
        var paths = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
        ((PathResolverProxy)(object)paths).Root = _root;
        var apiKeys = new ApiKeyService(NullLogger<ApiKeyService>.Instance, configuration, paths);

        var startup = Record.Exception(() => apiKeys.GetApiKey());

        Assert.False(
            apiKeys.WasNewKeyGenerated,
            "the key file exists but could not be read, and startup was told a new key was generated, so it clears "
            + "every session and the secrets saved under the old key no longer decrypt");
        Assert.True(
            startup is not null,
            "the key file exists but could not be read, and startup went on with a key that is not the saved one");
    }
}
