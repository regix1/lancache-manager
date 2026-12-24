using SteamKit2;

namespace LancacheManager.Tests;

/// <summary>
/// Steam ended the saved sign-in: the person signed out all devices or changed the password. Steam then refuses the
/// next logon with one of several answers, and each of them must remove the saved sign-in, or every later scan sends
/// the same refused login again while the Steam card says signed in.
/// </summary>
public sealed class SteamSavedLoginEndedTests
{
    [Theory]
    [InlineData(EResult.AccessDenied)]
    [InlineData(EResult.Revoked)]
    [InlineData(EResult.InvalidSignature)]
    public void ALogonRefusedBecauseSteamEndedTheSavedSignIn_SignsThatAccountOut(EResult refusal)
    {
        using var fixture = new SteamSessionPolicyTests.Fixture();

        fixture.LoggedOn(refusal);

        Assert.False(fixture.Service.IsSteamAuthenticated,
            $"Steam refused the saved sign-in with {refusal}, yet the Steam card still says signed in and the next scan sends the same login again");
        Assert.Null(fixture.Storage.GetSavedLogin(fixture.Owner)?.RefreshToken);
        Assert.Equal("other-token", fixture.Storage.GetSavedLogin(fixture.OtherOwner)?.RefreshToken);
        Assert.Equal("api-key", fixture.Storage.GetAuthData().SteamApiKey);
    }
}
