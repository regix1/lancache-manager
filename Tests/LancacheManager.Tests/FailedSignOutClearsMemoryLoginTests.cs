using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// A sign-out whose write or delete fails still drops the active login in memory so later work does not keep using it,
/// while keeping the owner so other accounts stay refused until the file is removed.
/// </summary>
public sealed class FailedSignOutClearsMemoryLoginTests
{
    [Fact]
    public async Task FailedDeleteOnReleaseForgetsLoginInMemoryAndKeepsOwnerAsync()
    {
        using var fixture = new IntegrationFixture();
        fixture.Seed();
        long versionBefore = fixture.Storage.IntegrationVersion;
        int removed = 0;
        fixture.Storage.ActiveLoginRemoved += () => removed++;

        await using (IntegrationLease lease = await fixture.Storage.BeginIntegrationReleaseAsync(fixture.Owner))
        {
            fixture.Storage.FailDelete = true;
            Assert.Throws<IOException>(() => fixture.Storage.CompleteIntegrationRelease(lease));
        }

        Assert.Equal(1, removed);
        Assert.False(fixture.Storage.HasSavedCredentials());
        Assert.False(fixture.Storage.ReadHasSavedCredentials());
        SteamAuthData auth = fixture.Storage.GetAuthData();
        Assert.Null(auth.RefreshToken);
        Assert.Equal(fixture.Owner.AccountId, auth.OwnerAccountId);
        Assert.Equal("key", auth.SteamApiKey);
        Assert.True(fixture.Storage.IntegrationVersion > versionBefore);
        (long Version, SteamAuthData Auth)? snapshot = fixture.Storage.GetCurrentIntegrationSnapshot();
        Assert.NotNull(snapshot);
        Assert.Null(snapshot.Value.Auth.RefreshToken);
        IntegrationCaller otherAccount = fixture.Other with { OwnsInstallation = false };
        Assert.Equal("owned-by-another-account", fixture.Storage.GetIntegrationAccess(otherAccount).OwnershipReason);
    }

    [Fact]
    public async Task FailedDeleteOnFreshStoreSystemReleaseForgetsLoginInMemoryAndKeepsOwnerAsync()
    {
        using var fixture = new IntegrationFixture();
        fixture.Seed();
        IntegrationFixture.FailingStorage restarted = new(
            (AuthCredentialFormatTests.TempDirPathResolver)CacheScanGateHarness.GetField(fixture, "_paths")!,
            (SecureStateEncryptionService)CacheScanGateHarness.GetField(fixture, "_encryption")!);
        int removed = 0;
        restarted.ActiveLoginRemoved += () => removed++;

        await using (IntegrationLease lease = await restarted.BeginIntegrationReleaseAsync())
        {
            restarted.FailDelete = true;
            Assert.Throws<IOException>(() => restarted.CompleteIntegrationRelease(lease));
        }

        Assert.Equal(1, removed);
        Assert.False(restarted.HasSavedCredentials());
        Assert.False(restarted.ReadHasSavedCredentials());
        SteamAuthData auth = restarted.GetAuthData();
        Assert.Null(auth.RefreshToken);
        Assert.Equal(fixture.Owner.AccountId, auth.OwnerAccountId);
        Assert.Equal("key", auth.SteamApiKey);
        IntegrationCaller otherAccount = fixture.Other with { OwnsInstallation = false };
        Assert.Equal("owned-by-another-account", restarted.GetIntegrationAccess(otherAccount).OwnershipReason);
    }

    [Fact]
    public async Task FailedWriteOnSteamClearReleaseForgetsLoginInMemoryAndKeepsOwnerAsync()
    {
        using var fixture = new IntegrationFixture();
        fixture.Seed();
        long versionBefore = fixture.Storage.IntegrationVersion;
        int removed = 0;
        fixture.Storage.ActiveLoginRemoved += () => removed++;

        await using (IntegrationLease lease = await fixture.Storage.BeginIntegrationReleaseAsync(fixture.Owner))
        {
            fixture.Storage.FailActiveWrite = true;
            Assert.Throws<IOException>(() => fixture.Storage.CompleteIntegrationRelease(lease, auth =>
            {
                auth.OwnerAccountId = null;
                auth.RefreshToken = null;
                auth.Username = null;
                auth.LastAuthenticated = null;
                auth.Mode = SteamAuthMode.Anonymous.ToWireString();
            }));
        }

        Assert.Equal(1, removed);
        Assert.False(fixture.Storage.HasSavedCredentials());
        Assert.False(fixture.Storage.ReadHasSavedCredentials());
        SteamAuthData auth = fixture.Storage.GetAuthData();
        Assert.Null(auth.RefreshToken);
        Assert.Null(auth.Username);
        Assert.Null(auth.LastAuthenticated);
        Assert.Equal(SteamAuthMode.Anonymous.ToWireString(), auth.Mode);
        Assert.Equal(fixture.Owner.AccountId, auth.OwnerAccountId);
        Assert.Equal("key", auth.SteamApiKey);
        Assert.True(fixture.Storage.IntegrationVersion > versionBefore);
        (long Version, SteamAuthData Auth)? snapshot = fixture.Storage.GetCurrentIntegrationSnapshot();
        Assert.NotNull(snapshot);
        Assert.Null(snapshot.Value.Auth.RefreshToken);
        IntegrationCaller otherAccount = fixture.Other with { OwnsInstallation = false };
        Assert.Equal("owned-by-another-account", fixture.Storage.GetIntegrationAccess(otherAccount).OwnershipReason);
    }
}
