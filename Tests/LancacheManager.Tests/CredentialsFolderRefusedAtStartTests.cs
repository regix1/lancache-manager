using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// Saved database credentials in a folder the app cannot enter stop the start, as an unreadable credentials file does.
/// Going on would bring the app up as a new install, and the setup page would then write over the saved file. An
/// install that has no credentials file yet still starts.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class CredentialsFolderRefusedAtStartTests
{
    [Fact]
    public void SavedCredentialsInARefusedFolderStopTheStartAndStayAsTheyWere()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        const string saved = """{"username":"saved_user","password":"saved_password","host":"db.internal","port":6432,"database":"saved_db"}""";
        string root = Path.Combine(Path.GetTempPath(), $"lm-refused-creds-folder-{Guid.NewGuid():N}");
        string folder = Path.Combine(root, "data", "config");
        string credentialsPath = Path.Combine(folder, "postgres-credentials.json");

        try
        {
            Directory.CreateDirectory(folder);
            Assert.Null(Record.Exception(() => StartAndStop(root)));

            File.WriteAllText(credentialsPath, saved);
            RefusedFolder.Refuse(folder, credentialsPath);

            Exception? stop = Record.Exception(() => StartAndStop(root));
            RefusedFolder.Open(folder);

            Assert.True(stop is not null,
                "the app started as if no database credentials were ever saved, although the folder that holds them could not be entered");
            Assert.True(stop.ToString().Contains(credentialsPath, StringComparison.Ordinal),
                $"the start stopped for another reason than the credentials file: {stop}");
            Assert.Equal(saved, File.ReadAllText(credentialsPath));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static void StartAndStop(string root)
    {
        var stops = new GameLoginOfADeletedAccountTests.StopsOfTheApp();
        new EndpointAuthorizationHost(
            temporaryRoot: root,
            keepTemporaryRoot: true,
            testServices: services => services.AddHostedService(_ => stops)).Dispose();
        stops.WaitForBoth();
    }
}
