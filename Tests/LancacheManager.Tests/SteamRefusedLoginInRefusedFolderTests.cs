using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Hubs;
using SteamKit2;

namespace LancacheManager.Tests;

public sealed class SteamRefusedLoginInRefusedFolderTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void RefusedLoginInRefusedFolderEndsWaitAndReportsAutoLogout(bool atLogon, bool failOnlyFileWrites)
    {
        if (!failOnlyFileWrites && OperatingSystem.IsWindows())
        {
            return;
        }

        using var fixture = new SteamSessionPolicyTests.Fixture();
        ISignalRNotificationService notifications =
            DispatchProxy.Create<ISignalRNotificationService, DepotImportTests.RecordingNotifications>();
        SteamLoginOperationLifetimeTests.SetPrivateField(fixture.Service, "_notifications", notifications);

        var loggedOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SteamLoginOperationLifetimeTests.SetPrivateField(fixture.Service, "_loggedOnTcs", loggedOn);
        SteamLoginOperationLifetimeTests.SetPrivateField(fixture.Service, "_connectedTcs", connected);

        string authDirectory = fixture.Storage.GetAuthDirectory();
        string credentialsPath = fixture.Storage.GetCredentialsFilePath();
        bool folderRefused = false;
        try
        {
            if (failOnlyFileWrites)
            {
                fixture.Storage.FailDelete = true;
                fixture.Storage.FailActiveWrite = true;
            }
            else
            {
                RefusedFolder.Refuse(authDirectory, credentialsPath);
                folderRefused = true;
            }

            Exception? thrown = Record.Exception(() =>
            {
                if (atLogon)
                {
                    fixture.LoggedOn(EResult.Expired);
                }
                else
                {
                    fixture.LoggedOff(EResult.Expired);
                }
            });

            Assert.Null(thrown);
            TaskCompletionSource wait = atLogon ? loggedOn : connected;
            Assert.True(wait.Task.IsFaulted);
            SteamLogonException error = Assert.IsType<SteamLogonException>(wait.Task.Exception!.InnerException);
            Assert.Equal("SessionExpired", error.ErrorType);
            Assert.Contains(
                ((DepotImportTests.RecordingNotifications)(object)notifications).Snapshots,
                sent => sent.Event == SignalREvents.SteamAutoLogout);
            Assert.Equal(error.Message, fixture.Service.GetProgress().ErrorMessage);
            Assert.Equal("token", fixture.Storage.GetAuthData().RefreshToken);
        }
        finally
        {
            if (folderRefused)
            {
                RefusedFolder.Open(authDirectory);
            }
            fixture.Storage.FailDelete = false;
            fixture.Storage.FailActiveWrite = false;
        }

        // Once the folder accepts writes again, the next refusal clears both the active and saved login.
        if (atLogon)
        {
            fixture.LoggedOn(EResult.Expired);
        }
        else
        {
            fixture.LoggedOff(EResult.Expired);
        }
        Assert.False(fixture.Service.IsSteamAuthenticated);
        Assert.Null(fixture.Storage.GetSavedLogin(fixture.Owner).RefreshToken);
        Assert.Equal("other-token", fixture.Storage.GetSavedLogin(fixture.OtherOwner).RefreshToken);
    }
}
