using LancacheManager.Middleware;
using LancacheManager.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// On a first start (no api_key.txt) the newly generated key must be saved before it is handed out.
/// A key that only lives in memory is printed at startup as if it were on disk, and the next start
/// generates a different one, which signs everyone out and loses every secret encrypted with it.
/// </summary>
public sealed class ApiKeyFirstSaveFailureTests : IDisposable
{
    private readonly string _root;

    public ApiKeyFirstSaveFailureTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "lm-api-key-first-save-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [LinuxFact]
    public void GetApiKey_WhenNewKeyCannotBeSaved_HandsOutNoKeyTheNextStartWouldNotRead()
    {
        // Deterministic save failure without chmod or an open handle: api_key.txt is a link to a
        // file inside a folder that does not exist. Reading it reports the file as missing (first
        // start), and creating it fails because the link's target folder is absent.
        var keyPath = Path.Combine(_root, "api_key.txt");
        File.CreateSymbolicLink(keyPath, Path.Combine(_root, "absent-folder", "api_key.txt"));
        Assert.Throws<FileNotFoundException>(() => File.ReadAllText(keyPath));

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Security:ApiKeyPath"] = keyPath })
            .Build();
        var firstStart = new ApiKeyService(NullLogger<ApiKeyService>.Instance, configuration, pathResolver: null!);

        string? handedOut = null;
        var thrown = Record.Exception(() => handedOut = firstStart.GetApiKey());
        if (thrown is not null)
        {
            Assert.IsType<ServiceUnavailableException>(thrown);
            return;
        }

        var nextStart = new ApiKeyService(NullLogger<ApiKeyService>.Instance, configuration, pathResolver: null!);
        string? readOnNextStart = null;
        Record.Exception(() => readOnNextStart = nextStart.GetApiKey());
        Assert.True(
            handedOut == readOnNextStart,
            "the first start handed out an API key it could not save, and the next start reads a different key "
            + $"(first start key ends '{handedOut?[^4..]}', next start key ends '{readOnNextStart?[^4..]}')");
    }
}
