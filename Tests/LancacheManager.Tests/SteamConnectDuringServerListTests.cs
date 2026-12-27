using System.Reflection;
using LancacheManager.Core.Services.SteamKit2;
using Microsoft.Extensions.Logging;
using SteamKit2;
using SteamKit2.Internal;

namespace LancacheManager.Tests;

public sealed class SteamConnectDuringServerListTests
{
    [Fact]
    public async Task ConnectThatFinishesAfterServerListTimeoutReturnsWithoutSecondWaitAsync()
    {
        var logger = new CapturingLogger<SteamKit2Service>();
        using var harness = new SteamKit2ServiceMappingCancelTests.ServiceHarness(logger);
        var serverList = new SteamSilentServerTests.LocalServerList([]);
        var listReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        serverList.Ready = listReady.Task;
        SteamConfiguration configuration = SteamConfiguration.Create(config => config
            .WithDirectoryFetch(false)
            .WithProtocolTypes(ProtocolTypes.Tcp)
            .WithServerListProvider(serverList));
        var client = new SteamClient(configuration);
        FieldInfo isConnectedField = typeof(CMClient)
            .GetField("<IsConnected>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!;
        SteamLoginOperationLifetimeTests.SetPrivateField(harness.Service, "_steamClient", client);

        int connectedDuringTimeout = 0;
        logger.OnLogged = entry =>
        {
            if (entry.Level != LogLevel.Warning)
            {
                return;
            }
            TaskCompletionSource? current = SteamLoginOperationLifetimeTests.GetPrivateField<TaskCompletionSource?>(
                harness.Service, "_connectedTcs");
            if (current is { Task.IsCanceled: true } && Interlocked.Exchange(ref connectedDuringTimeout, 1) == 0)
            {
                isConnectedField.SetValue(client, true);
            }
        };

        try
        {
            Task connectTask = Task.Run(() => (Task)SteamSessionPolicyTests.Invoke(
                harness.Service, "ConnectToSteamAsync", TimeSpan.FromSeconds(4), CancellationToken.None)!);

            Exception? failure = await Record.ExceptionAsync(() => connectTask.WaitAsync(TimeSpan.FromSeconds(10)));

            Assert.Null(failure);
            Assert.Equal(1, Volatile.Read(ref connectedDuringTimeout));
            Assert.Equal(1, logger.Entries.Count(entry => entry.Level == LogLevel.Warning));
            Assert.True(SteamLoginOperationLifetimeTests.GetPrivateField<TaskCompletionSource>(
                harness.Service, "_connectedTcs").Task.IsCompletedSuccessfully);
        }
        finally
        {
            listReady.SetResult();
            client.Disconnect();
        }
    }
}
