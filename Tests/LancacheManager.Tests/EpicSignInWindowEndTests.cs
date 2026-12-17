namespace LancacheManager.Tests;

/// <summary>
/// An Epic sign-in is saved as soon as its code is accepted, and its games are mapped afterwards. The sign-in
/// window is the app's own limit: when it ends while the mapping is still reading the library, nobody canceled
/// anything, so the run must not end gray as a person's cancel does.
/// </summary>
public sealed class EpicSignInWindowEndTests
{
    [Fact]
    public async Task ASignInWindowThatEndsDuringTheMappingDoesNotEndTheRunAsCanceledAsync()
    {
        using var rig = new EpicSignInMappingTests.Rig();
        var start = await rig.BeginAsync();
        var login = rig.Fixture.Epic.ContinueIntegrationLogin(rig.Fixture.Owner, start.AttemptId);
        // A code sent late in the window: the window's own timer ends three seconds from now.
        var windowEnd = DateTime.UtcNow.AddSeconds(3);
        rig.Fixture.Epic.SetIntegrationLoginExpiry(login, windowEnd);
        DateTime? libraryReadAt = null;
        // The library read answers only once the window is over. A window that still bounds the read stops it
        // when its timer fires; a mapping the window no longer bounds gets its answer and goes on.
        rig.Handler.Before = (request, cancellationToken) =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/assets/Windows", StringComparison.Ordinal))
            {
                return Task.CompletedTask;
            }
            libraryReadAt ??= DateTime.UtcNow;
            var untilTheWindowIsOver = windowEnd - DateTime.UtcNow + TimeSpan.FromMilliseconds(500);
            return Task.Delay(untilTheWindowIsOver > TimeSpan.Zero ? untilTheWindowIsOver : TimeSpan.Zero, cancellationToken);
        };

        await rig.SubmitAsync(start.AttemptId);
        await rig.MappingEndsAsync();

        Assert.True(libraryReadAt < windowEnd && rig.Service.IsAuthenticated,
            "the sign-in was not saved and reading its library before the window ended, so this case proves nothing");
        var run = Assert.Single(rig.Tracker.GetRuns().Runs);
        Assert.True(run.Status != "canceled",
            $"an Epic sign-in whose window ran out while its mapping read the library ended {run.Status}, shown gray "
            + "as if a person had canceled it, although nobody canceled anything");
    }
}
