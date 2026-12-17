using LancacheManager.Infrastructure.Utilities;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// On a Windows dev host the app starts its PostgreSQL container before it connects. A docker CLI that answers its
/// `info` check and then never exits must not hold the startup: each docker command of the container start ends within
/// a time limit, as the `info` check does, and the start reports the command as failed.
/// </summary>
public sealed class WindowsPostgresDockerHangTests
{
    /// <summary>Twice the 30 s limit the startup's `docker info` check keeps.</summary>
    private static readonly TimeSpan StartupWindow = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task ADockerCommandThatNeverExitsDoesNotHoldTheStartupAsync()
    {
        var members = new (string Command, Func<string, ProcessCommandResult?> Answers)[]
        {
            ("inspect", _ => null),
            ("ps", arguments => arguments.StartsWith("inspect ", StringComparison.Ordinal)
                ? new ProcessCommandResult { ExitCode = 1, Error = "Error: No such object: lancache-postgres" }
                : null),
            ("start", arguments => arguments.StartsWith("inspect ", StringComparison.Ordinal)
                ? new ProcessCommandResult { ExitCode = 0, Output = "exited\n" }
                : null)
        };
        Assert.NotEmpty(members);

        // The command a member names never exits; a docker CLI blocked on a stuck daemon returns only when it is killed.
        Task<bool?>[] starts = members
            .Select(member => WindowsPostgresManager.TryStartContainerAsync(
                NullLogger.Instance,
                (arguments, cancellationToken) => member.Answers(arguments) is { } answer
                    ? Task.FromResult(answer)
                    // TaskCompletionSource.Task takes no token
                    : new TaskCompletionSource<ProcessCommandResult>().Task.WaitAsync(cancellationToken)))
            .ToArray();
        await Task.WhenAny(Task.WhenAll(starts), Task.Delay(StartupWindow));

        var wrong = new List<string>();
        for (int index = 0; index < members.Length; index++)
        {
            Task<bool?> start = starts[index];
            if (!start.IsCompleted)
            {
                wrong.Add($"with `docker {members[index].Command}` never exiting, the PostgreSQL container start was still"
                    + $" waiting {StartupWindow.TotalSeconds:0} s later, so the app's startup hangs for good");
            }
            else if (!start.IsCompletedSuccessfully || await start is not null)
            {
                wrong.Add($"with `docker {members[index].Command}` never exiting, the PostgreSQL container start ended"
                    + $" {(start.IsCompletedSuccessfully ? $"with {await start}" : $"with {start.Exception!.InnerException!.GetType().Name}")}"
                    + " instead of reporting the docker command as failed");
            }
        }

        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }
}
