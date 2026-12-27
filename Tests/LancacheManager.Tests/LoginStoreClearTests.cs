using LancacheManager.Infrastructure.Services;
using LancacheManager.Middleware;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// What a clear of the stored game logins leaves behind: nothing on the disk when it covers every account, and in
/// memory never the login it removed, also when the disk refuses.
/// </summary>
public sealed class LoginStoreClearTests
{
    [Fact]
    public async Task AClearOfEveryAccountLeavesNoFileAsync()
    {
        using var fixture = new IntegrationFixture();
        string path = fixture.Storage.GetCredentialsFilePath();
        fixture.Seed();
        // An account the database does not hold, for example from before the app was pointed at another one
        Guid unknownAccount = Guid.NewGuid();
        fixture.Storage.SaveSavedLogin(unknownAccount, fixture.Credentials());
        File.Copy(fixture.SavedPath(unknownAccount), fixture.SavedPath(unknownAccount) + ".tmp");
        File.WriteAllText(Path.Combine(fixture.Storage.GetAuthDirectory(), $"{Guid.NewGuid():N}.replaced"), string.Empty);
        File.Copy(path, path + ".tmp");
        File.WriteAllText(path + ".damaged", "{");
        File.WriteAllText(path, "{");
        IReadOnlySet<Guid>? everyAccount = null;

        Exception? refusal = await Record.ExceptionAsync(
            () => fixture.FreshStorage().ClearAccountLoginsAsync(everyAccount!, CancellationToken.None));

        string[] left = Directory.GetFiles(fixture.Storage.GetAuthDirectory(), "*", SearchOption.AllDirectories);
        Assert.True(left.Length == 0, $"left on the disk: {string.Join(", ", left.Select(Path.GetFileName))} ({refusal?.Message})");
        Assert.Null(refusal);
    }

    [Fact]
    public async Task ASignOutOfAnotherAccountLeavesTheDamagedFileAsync()
    {
        using var fixture = new IntegrationFixture();
        fixture.Seed();
        string damaged = fixture.Storage.GetCredentialsFilePath() + ".damaged";
        File.WriteAllText(damaged, "{");

        await using (IntegrationLease release = await fixture.Storage.BeginIntegrationReleaseAsync(fixture.Owner))
        {
            fixture.Storage.CompleteIntegrationRelease(release);
        }

        Assert.False(File.Exists(fixture.Storage.GetCredentialsFilePath()));
        Assert.True(File.Exists(damaged), "the sign-out of one account deleted a login file that can be another's");
    }

    [Fact]
    public async Task ALoginHeldOnlyInMemoryRefusesALateWriteOnceItsAccountIsDeletedAsync()
    {
        using var fixture = new IntegrationFixture();
        fixture.Seed();
        File.Delete(fixture.Storage.GetCredentialsFilePath());
        long signedIn = fixture.Storage.IntegrationReleaseVersion;

        await fixture.Storage.ClearAccountLoginsAsync(
            new HashSet<Guid> { fixture.Owner.AccountId!.Value }, CancellationToken.None);

        Assert.Throws<ConflictException>(
            () => fixture.Storage.UpdateAuthData(_ => { }, expectedReleaseVersion: signedIn));
    }

    [Fact]
    public async Task ASignOutTheDiskRefusesStillEndsTheLoginInMemoryAsync()
    {
        using var fixture = new IntegrationFixture();
        fixture.Seed();
        int ended = 0;
        fixture.Storage.ActiveLoginRemoved += () => ended++;
        fixture.Storage.FailDelete = true;

        await using (IntegrationLease release = await fixture.Storage.BeginIntegrationReleaseAsync())
        {
            Assert.Throws<IOException>(() => fixture.Storage.CompleteIntegrationRelease(release));
        }

        Assert.Equal(1, ended);
    }
}
