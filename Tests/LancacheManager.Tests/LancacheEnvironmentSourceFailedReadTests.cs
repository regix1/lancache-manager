using System.Reflection;
using Docker.DotNet;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.StatusCheck;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A Docker read that fails for a reason other than a cancel is not the containers' env, so it
/// must not be kept for the minute an answer is kept: once the short failure window ends, the
/// next Status Check lookup reads Docker again once Docker answers.
/// </summary>
public class LancacheEnvironmentSourceFailedReadTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    /// <summary>
    /// The engine replies to the container list with text that is not JSON, so the list read fails.
    /// </summary>
    private const string FailedList = "list";

    /// <summary>
    /// The engine lists one container whose inspect path also ends in <c>/containers/json</c>, so
    /// the inspect reply is the list array and the inspect read fails while the list read works.
    /// </summary>
    private const string FailedInspect = "inspect";

    [Theory]
    [InlineData(FailedList)]
    [InlineData(FailedInspect)]
    public async Task FailedDockerRead_IsNotKept_AndTheNextLookupReadsDockerOnceItAnswers(string failedCall)
    {
        await using LancacheEnvironmentSourceCancelTests.FakeDockerEngine docker =
            await LancacheEnvironmentSourceCancelTests.FakeDockerEngine.StartAsync();
        string workingList = docker.ContainersListJson;
        docker.ContainersListJson = failedCall == FailedList
            ? "this reply is not JSON"
            : """[{"Id":"containers","Names":["/lancache-dns"],"Image":"lancachenet/lancache-dns:latest","State":"running"}]""";
        docker.Answer = true;

        var source = new LancacheEnvironmentSource(
            NullLogger<LancacheEnvironmentSource>.Instance,
            DispatchProxy.Create<ILancacheEnvFileReader, NullReturningProxy>());
        typeof(LancacheEnvironmentSource)
            .GetField("_dockerClient", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(source, new DockerClientConfiguration(docker.Address).CreateClient());

        EnvValueResult failed = await source.GetValueAsync("DISABLE_STEAM", CancellationToken.None).WaitAsync(Bound);
        Assert.True(
            failed.Source == EnvValueSource.EnvFile,
            $"the failed read must fall back to the .env file (engine read: {docker.Received})");

        // The failed read is kept only for a short window; end that window.
        typeof(LancacheEnvironmentSource)
            .GetField("_cachedDockerEnvExpiresAtUtc", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(source, DateTime.MinValue);

        docker.ContainersListJson = workingList;
        EnvValueResult next = await source.GetValueAsync("DISABLE_STEAM", CancellationToken.None).WaitAsync(Bound);

        Assert.True(
            next.Source == EnvValueSource.DockerInspect && next.Value == "true",
            $"after a failed {failedCall} read, the next lookup in the same minute must read Docker again, "
            + $"but it answered {next.Source} '{next.Value}' (engine read: {docker.Received})");
    }

    [Fact]
    public async Task FailedInspectOfOneContainer_KeepsTheOtherContainersSettingsAndUsesTheShortWindowAsync()
    {
        await using LancacheEnvironmentSourceCancelTests.FakeDockerEngine docker =
            await LancacheEnvironmentSourceCancelTests.FakeDockerEngine.StartAsync();
        string workingList = docker.ContainersListJson;
        docker.ContainersListJson =
            """[{"Id":"containers","Names":["/lancache"],"Image":"lancachenet/monolithic:latest","State":"running"},{"Id":"dns1","Names":["/lancache-dns"],"Image":"lancachenet/lancache-dns:latest","State":"running"}]""";
        docker.Answer = true;

        var source = new LancacheEnvironmentSource(
            NullLogger<LancacheEnvironmentSource>.Instance,
            DispatchProxy.Create<ILancacheEnvFileReader, NullReturningProxy>());
        typeof(LancacheEnvironmentSource)
            .GetField("_dockerClient", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(source, new DockerClientConfiguration(docker.Address).CreateClient());

        DateTime before = DateTime.UtcNow;
        EnvValueResult first = await source.GetValueAsync("DISABLE_STEAM", CancellationToken.None).WaitAsync(Bound);
        Assert.True(
            first.Source == EnvValueSource.DockerInspect && first.Value == "true",
            $"the second container's settings must still be returned when the first container's inspect fails (got {first.Source} '{first.Value}', engine read: {docker.Received})");

        FieldInfo expiresField = typeof(LancacheEnvironmentSource)
            .GetField("_cachedDockerEnvExpiresAtUtc", BindingFlags.NonPublic | BindingFlags.Instance)!;
        DateTime expiresAtUtc = (DateTime)expiresField.GetValue(source)!;
        Assert.True(
            expiresAtUtc <= before.AddSeconds(45),
            $"a partial read must use the short failure window instead of the full minute (expires {expiresAtUtc:O}, read started {before:O})");

        int requestsAfterFirst = docker.Requests.Count;
        expiresField.SetValue(source, DateTime.MinValue);
        docker.ContainersListJson = workingList;
        EnvValueResult next = await source.GetValueAsync("DISABLE_STEAM", CancellationToken.None).WaitAsync(Bound);

        Assert.True(next.Source == EnvValueSource.DockerInspect && next.Value == "true");
        Assert.True(
            docker.Requests.Count > requestsAfterFirst,
            $"the lookup after the short window must read Docker again (engine read: {docker.Received})");
    }
}
