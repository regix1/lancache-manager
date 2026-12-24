namespace LancacheManager.Tests;

/// <summary>
/// A postgres-credentials.json file that exists but cannot be read must stop startup instead of
/// falling through to setup-only mode, leaving the file untouched so the next start can read it.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class UnreadableCredentialsFileStartTests
{
    [Fact]
    public void AnUnreadableCredentialsFileStopsStartAndStaysInPlace()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string root = Path.Combine(Path.GetTempPath(), $"lm-unreadable-creds-{Guid.NewGuid():N}");
        string configDirectory = Path.Combine(root, "data", "config");
        string credentialsPath = Path.Combine(configDirectory, "postgres-credentials.json");

        try
        {
            Directory.CreateDirectory(configDirectory);
            File.CreateSymbolicLink(credentialsPath, credentialsPath);
            Assert.True(File.Exists(credentialsPath), "the credentials file does not read as present, so this case proves nothing");
            Assert.ThrowsAny<IOException>(() => File.ReadAllText(credentialsPath));

            Assert.ThrowsAny<IOException>(() => new EndpointAuthorizationHost(
                temporaryRoot: root,
                keepTemporaryRoot: true));

            Assert.True(File.Exists(credentialsPath), "the unreadable credentials file was removed during the failed start");
            Assert.Equal(credentialsPath, new FileInfo(credentialsPath).LinkTarget);
            Assert.ThrowsAny<IOException>(() => File.ReadAllText(credentialsPath));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
