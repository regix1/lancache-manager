using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// Once the main login file is saved, a refused account copy folder and refused replacement marker must not report the
/// sign-in as failed.
/// </summary>
public sealed class LoginSaveWithRefusedCopyTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SignInCompletesWhenSavedCopyWriteDeleteAndMarkerAreRefusedAsync(bool overAnOldLogin)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var fixture = new IntegrationFixture();
        if (overAnOldLogin)
        {
            fixture.Seed();
        }

        Guid account = fixture.Owner.AccountId!.Value;
        string savedPath = fixture.SavedPath(account);
        string savedFolder = Path.GetDirectoryName(savedPath)!;
        string markerPath = Path.Combine(fixture.Storage.GetAuthDirectory(), $"{account:N}.replaced");
        Directory.CreateDirectory(savedFolder);
        IntegrationLogin login = await fixture.Storage.BeginIntegrationLoginAsync(fixture.Owner);

        RefusedFolder.Refuse(savedFolder, savedPath);
        Directory.CreateDirectory(markerPath);
        int committedCount = 0;
        try
        {
            bool completed = fixture.Storage.CompleteIntegrationLogin(
                login, fixture.Credentials("new-token"), () => committedCount++);

            Assert.True(completed);
            Assert.Equal(1, committedCount);
            Assert.Null(fixture.Storage.GetIntegrationAccess(fixture.Owner).AttemptId);
            Assert.Equal("new-token", fixture.Storage.GetAuthData().RefreshToken);
            Assert.Equal("new-token", fixture.FreshStorage().GetAuthData().RefreshToken);
        }
        finally
        {
            Directory.Delete(markerPath);
            RefusedFolder.Open(savedFolder);
        }
    }
}
