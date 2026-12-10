using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Middleware;
using LancacheManager.Security;
using Microsoft.Extensions.Configuration;

namespace LancacheManager.Tests;

/// <summary>
/// A rotation writes the new key to a file beside api_key.txt and then moves it into place. Anyone
/// who can read that file holds the new admin key, so it has to be readable only by the account
/// running the app from the moment it is created, not from a later permission change.
///
/// A folder sitting where api_key.txt goes makes the move fail every time, so the written file stays
/// on disk with the permissions it was created with. Linux only, like the mode check in
/// <see cref="ApiKeyFileModeTests"/>: that is where the app ships and where the mode means anything.
/// </summary>
public sealed class ApiKeyRotationTempFileModeTests : IDisposable
{
    private const UnixFileMode GroupOrOthers =
        UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    private readonly string _root;

    public ApiKeyRotationTempFileModeTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "lm-api-key-rotation-" + Guid.NewGuid().ToString("N"));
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
    public void ARotationNeverLeavesTheNewKeyReadableByOtherAccounts()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var keyPath = Path.Combine(_root, "api_key.txt");

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Security:ApiKeyPath"] = keyPath
            })
            .Build();
        var pathResolver = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
        ((PathResolverProxy)(object)pathResolver).Root = _root;
        var apiKeyService = new ApiKeyService(new CapturingLogger<ApiKeyService>(), configuration, pathResolver);
        // Load an initial key first (matching startup), then put a directory at keyPath so the move fails.
        apiKeyService.GetApiKey();
        File.Delete(keyPath);
        Directory.CreateDirectory(keyPath);

        Assert.Throws<ServiceUnavailableException>(() => apiKeyService.RegenerateApiKey());

        var tempFiles = Directory.GetFiles(_root);
        Assert.NotEmpty(tempFiles);
        var exposed = new List<string>();
        foreach (var file in tempFiles)
        {
            var mode = File.GetUnixFileMode(file);
            if ((mode & GroupOrOthers) != 0)
            {
                exposed.Add($"{Path.GetFileName(file)} ({mode})");
            }
        }

        Assert.True(
            exposed.Count == 0,
            "A rotation left the new key in a file other accounts can open: " + string.Join(", ", exposed));
    }
}
