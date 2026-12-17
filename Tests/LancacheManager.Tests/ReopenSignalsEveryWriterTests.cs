using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// At the end of a log rewrite every nginx writer of the rewritten logs is told to reopen them. A writer that is not
/// told keeps appending to the replaced file, and the lines it writes there are never imported. One writer whose
/// reopen fails or does not answer must not stop the writers after it from being told.
/// </summary>
public sealed class ReopenSignalsEveryWriterTests
{
    private const string ReopenLabel = "docker nginx verified reopen";

    /// <summary>The writer-signal limit (NginxLogRotationService's 30 s) with room for the run around it.</summary>
    private static readonly TimeSpan AnswerWindow = TimeSpan.FromSeconds(45);

    [Fact]
    public async Task AFailedReopenOfOneWriterStillTellsTheOtherWritersAsync()
    {
        var failures = new (string What, bool Hangs)[]
        {
            ("exits with an error", false),
            ("does not answer", true)
        };

        var wrong = new List<string>();
        foreach ((string what, bool hangs) in failures)
        {
            var service = new NginxLogRotationServiceTests.TestNginxLogRotationService(
                NullLogger<NginxLogRotationService>.Instance,
                new ConfigurationBuilder().Build(),
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                new NginxLogRotationServiceTests.TestPathResolver(NullLogger.Instance),
                TimeProvider.System)
            {
                Hangs = command => hangs && SignalsWriter(command, "alpha"),
                OnCommand = command => SignalsWriter(command, "alpha")
                    ? new ProcessCommandResult { ExitCode = 1, Error = "kill: Operation not permitted" }
                    : new ProcessCommandResult { ExitCode = 0 }
            };
            await using var check = new NginxReopenCheck(
                Array.Empty<string>(),
                Array.Empty<string>(),
                new Dictionary<string, NginxFileIdentity>(),
                new[]
                {
                    new NginxWriterIdentity(NginxWriterKind.Docker, "alpha", 71, "start"),
                    new NginxWriterIdentity(NginxWriterKind.Docker, "beta", 72, "start")
                },
                NginxReopenRequirement.Required,
                Array.Empty<NginxHeldProof>(),
                null,
                null,
                expectsPublication: false);

            LogRotationResult result = await service.CompleteReopenCheckAsync(check, physicalChange: true)
                .WaitAsync(AnswerWindow);

            if (!service.Commands.Any(command => SignalsWriter(command, "beta")))
            {
                wrong.Add($"when the reopen of nginx writer 'alpha' {what} at the end of a log rewrite, writer 'beta' was"
                    + " never told to reopen its logs, so it keeps writing to the replaced file and those lines are"
                    + " never imported");
            }

            if (result.Success || result.ErrorMessage?.Contains("'alpha'", StringComparison.Ordinal) != true)
            {
                wrong.Add($"when the reopen of nginx writer 'alpha' {what}, the rewrite answered '{result.ErrorMessage}'"
                    + " instead of naming writer 'alpha' as not reopened");
            }
        }

        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    private static bool SignalsWriter(NginxLogRotationServiceTests.CommandInvocation command, string writer) =>
        command.Label == ReopenLabel && command.Arguments.StartsWith($"exec {writer} ", StringComparison.Ordinal);
}
