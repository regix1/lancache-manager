using System.ComponentModel;
using System.Text.RegularExpressions;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Rotation = LancacheManager.Tests.NginxLogRotationServiceTests;

namespace LancacheManager.Tests;

/// <summary>
/// After a log step replaces the log files, every nginx writer is told to reopen them. When the system refuses to
/// start the signal command for one writer (docker or sh cannot be started), the writers after it must still be
/// told, or they keep writing into the replaced file. This holds for each path that signals the writers.
/// </summary>
public sealed class NginxWriterSignalStartFailureTests
{
    private const string SignalLabel = "docker nginx verified reopen";

    private static readonly Dictionary<string, Func<Task<string?>>> SignalPaths = new(StringComparer.Ordinal)
    {
        [nameof(NginxLogRotationService.CompleteReopenCheckAsync)] = SignalAfterALogStepAsync,
        [nameof(NginxLogRotationService.ReopenNginxLogsAsync)] = SignalOnAReopenAsync
    };

    [Fact]
    public async Task EveryWriterAfterOneWhoseSignalCannotStartIsStillSignaledAsync()
    {
        List<string> callers = CallersOf("Infrastructure/Services/Logs/NginxLogRotationService.cs", "SignalWritersAsync(");
        Assert.NotEmpty(callers);

        var wrong = new List<string>();
        foreach (string caller in callers)
        {
            if (!SignalPaths.TryGetValue(caller, out Func<Task<string?>>? signal))
            {
                wrong.Add($"{caller}: signals the writers, and this test does not drive it");
                continue;
            }

            if (await signal() is { } outcome)
            {
                wrong.Add($"{caller}: {outcome}");
            }
        }

        Assert.True(
            wrong.Count == 0,
            "the signal command for writer 'alpha' could not start, and the writer after it was not told to reopen"
            + " the replaced log file, or the failure was not named:\n" + string.Join("\n", wrong));
    }

    /// <summary>
    /// The methods of <paramref name="apiFile"/> (a path under <c>Api/LancacheManager</c>) whose body contains
    /// <paramref name="call"/>, found in its source.
    /// </summary>
    internal static List<string> CallersOf(string apiFile, string call)
    {
        string file = Path.Combine(EndpointAuthorizationHost.FindRepositoryRoot(), "Api", "LancacheManager", apiFile);
        string[] lines = File.ReadAllLines(file);
        var callers = new List<string>();
        string? member = null;
        foreach (string line in lines)
        {
            Match declaration = StalledLogMountRouteTests.MethodDeclaration.Match(line);
            if (declaration.Success)
            {
                member = declaration.Groups[1].Value;
                continue;
            }

            if (line.Contains(call, StringComparison.Ordinal) && member is not null
                && !callers.Contains(member))
            {
                callers.Add(member);
            }
        }

        return callers;
    }

    private static async Task<string?> SignalAfterALogStepAsync()
    {
        Rotation.TestNginxLogRotationService service = NewService("auto");
        await using var check = new NginxReopenCheck(
            Array.Empty<string>(),
            Array.Empty<string>(),
            new Dictionary<string, NginxFileIdentity>(),
            new[]
            {
                new NginxWriterIdentity(NginxWriterKind.Docker, "alpha", 71, "alpha-start"),
                new NginxWriterIdentity(NginxWriterKind.Docker, "beta", 72, "beta-start")
            },
            NginxReopenRequirement.Required,
            Array.Empty<NginxHeldProof>(),
            null,
            null,
            expectsPublication: false);

        LogRotationResult result;
        try
        {
            result = await service.CompleteReopenCheckAsync(check, physicalChange: true);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return Describe(service, $"threw {error.GetType().Name}: {error.Message}");
        }

        return Describe(service, result);
    }

    private static async Task<string?> SignalOnAReopenAsync()
    {
        Rotation.TestNginxLogRotationService service = NewService("alpha,beta");
        LogRotationResult result;
        try
        {
            result = await service.ReopenNginxLogsAsync(CancellationToken.None);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return Describe(service, $"threw {error.GetType().Name}: {error.Message}");
        }

        return Describe(service, result);
    }

    private static Rotation.TestNginxLogRotationService NewService(string containerNames)
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NginxLogRotation:Enabled"] = "true",
                ["NginxLogRotation:ContainerName"] = containerNames
            })
            .Build();
        return new Rotation.TestNginxLogRotationService(
            NullLogger<NginxLogRotationService>.Instance,
            configuration,
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new Rotation.TestPathResolver(NullLogger.Instance),
            TimeProvider.System)
        {
            OnCommand = Answer
        };
    }

    // Both writers answer every lookup; only the start of alpha's signal command is refused by the system, which
    // Process.Start reports by throwing instead of returning an exit code.
    private static ProcessCommandResult Answer(Rotation.CommandInvocation command) => command.Label switch
    {
        "docker nginx writer identity" when IsFor(command, "alpha") =>
            new ProcessCommandResult { ExitCode = 0, Output = "71|alpha-start\nnginx-master-scan-ok\n" },
        "docker nginx writer identity" when IsFor(command, "beta") =>
            new ProcessCommandResult { ExitCode = 0, Output = "72|beta-start\nnginx-master-scan-ok\n" },
        "docker nginx writer ownership" => new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" },
        SignalLabel when IsFor(command, "alpha") =>
            throw new Win32Exception(2, "An error occurred trying to start process 'docker': No such file or directory"),
        SignalLabel => new ProcessCommandResult { ExitCode = 0 },
        _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
    };

    private static bool IsFor(Rotation.CommandInvocation command, string container) =>
        command.Arguments.StartsWith($"exec {container} ", StringComparison.Ordinal);

    private static string? Describe(Rotation.TestNginxLogRotationService service, LogRotationResult result)
    {
        if (!BetaWasSignaled(service))
        {
            return $"writer 'beta' was never told to reopen; the result was \"{result.ErrorMessage}\"";
        }

        return result.ErrorMessage?.Contains("alpha", StringComparison.Ordinal) == true
            ? null
            : $"writer 'beta' was told to reopen, but the result does not name writer 'alpha': \"{result.ErrorMessage}\"";
    }

    private static string Describe(Rotation.TestNginxLogRotationService service, string thrown) =>
        BetaWasSignaled(service)
            ? $"writer 'beta' was told to reopen, but the call {thrown}"
            : $"writer 'beta' was never told to reopen; the call {thrown}";

    private static bool BetaWasSignaled(Rotation.TestNginxLogRotationService service)
    {
        lock (service.Commands)
        {
            return service.Commands.Any(command => command.Label == SignalLabel && IsFor(command, "beta"));
        }
    }
}
