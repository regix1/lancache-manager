using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// The fifteen minutes of an Epic sign-in are the time a person has to finish signing in. Once the account is saved
/// the sign-in is over, and reading a large library may take longer than what was left of them. Each case holds one
/// read of the library until the sign-in's time is up and then answers it, the way a slow server does.
/// </summary>
public sealed class EpicLibraryReadAfterTheSignInWindowTests
{
    private const string TwoGames =
        """[{"appName":"A","buildVersion":"1","catalogItemId":"ca","namespace":"na"},{"appName":"B","buildVersion":"1","catalogItemId":"cb","namespace":"nb"}]""";

    [Theory]
    [InlineData("the list of games")]
    [InlineData("a game's title")]
    [InlineData("the download paths")]
    public async Task ALibraryReadThatOutlastsTheSignInsTimeStillFinishesAsync(string slowRead)
    {
        using var rig = new EpicSignInMappingTests.Rig(own => own.Fixture.State);
        await using SlowSignIn signIn = await SlowSignIn.StartAsync(rig, slowRead);

        await signIn.WaitUntilItsTimeIsUpAsync();
        signIn.Answer();
        await rig.MappingEndsAsync();

        OperationRun run = Assert.Single(rig.Tracker.GetRuns().Runs);
        Assert.True(run.Status == "completed",
            $"the account was saved in time and {slowRead} came after the sign-in's time was up; the run ended "
            + $"{run.Status} with the message {run.Message} {run.Error}");
        Assert.DoesNotContain("attemptExpired", $"{run.Message} {run.Error} {run.FailureReason?.StageKey}", StringComparison.Ordinal);
        Assert.True(rig.Service.IsAuthenticated);
        Assert.NotNull(rig.Service.LastCollectionUtc);
        await using AppDbContext db = await rig.Databases.CreateDbContextAsync();
        Assert.Equal(["Title ca", "Title cb"], await db.EpicGameMappings.Select(game => game.Name).Order().ToListAsync());
    }

    /// <summary>The read no longer ends by itself with the sign-in's time, so the card's cancel has to keep working.</summary>
    [Fact]
    public async Task ACancelAfterTheSignInsTimeIsUpStillStopsTheLibraryReadAsync()
    {
        using var rig = new EpicSignInMappingTests.Rig(own => own.Fixture.State);
        await using SlowSignIn signIn = await SlowSignIn.StartAsync(rig, "a game's title");
        await signIn.WaitUntilItsTimeIsUpAsync();

        Assert.True(await rig.Service.CancelRefreshAsync(rig.Fixture.Owner, signIn.AttemptId));
        signIn.Answer();
        await rig.MappingEndsAsync();

        Assert.Equal("canceled", Assert.Single(rig.Tracker.GetRuns().Runs).Status);
        Assert.True(rig.Service.IsAuthenticated);
        Assert.Null(rig.Service.LastCollectionUtc);
    }

    /// <summary>A saved sign-in whose code came late, with one read of its library held back.</summary>
    private sealed class SlowSignIn : IAsyncDisposable
    {
        private readonly EpicSignInMappingTests.Rig _rig;
        private readonly DateTime _timeIsUp = DateTime.UtcNow.AddSeconds(5);
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private SlowSignIn(EpicSignInMappingTests.Rig rig, Guid attemptId)
        {
            _rig = rig;
            AttemptId = attemptId;
        }

        public Guid AttemptId { get; }

        public static async Task<SlowSignIn> StartAsync(EpicSignInMappingTests.Rig rig, string slowRead)
        {
            rig.Handler.Assets = TwoGames;
            Guid attemptId = (await rig.BeginAsync()).AttemptId;
            var signIn = new SlowSignIn(rig, attemptId);
            rig.Fixture.Epic.SetIntegrationLoginExpiry(
                rig.Fixture.Epic.ContinueIntegrationLogin(rig.Fixture.Owner, attemptId), signIn._timeIsUp);
            int lists = 0;
            rig.Handler.Before = async (request, _) =>
            {
                string path = request.RequestUri!.AbsolutePath;
                bool list = path.EndsWith("/launcher/api/public/assets/Windows", StringComparison.Ordinal);
                if (list) lists++;
                // The list is read twice: once for the titles and once more for the download paths.
                bool held = slowRead switch
                {
                    "the list of games" => list && lists == 1,
                    "the download paths" => list && lists == 2,
                    _ => path.StartsWith("/catalog/", StringComparison.Ordinal)
                        && request.RequestUri.Query.Contains("id=cb", StringComparison.Ordinal)
                };
                if (!held) return;
                signIn._reached.TrySetResult();
                await signIn._answer.Task;
            };
            await rig.SubmitAsync(attemptId);
            // WaitAsync: the gate's task takes no token.
            await signIn._reached.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(rig.Service.IsAuthenticated && DateTime.UtcNow < signIn._timeIsUp,
                "the sign-in was not saved before its time was up, so this case proves nothing");
            return signIn;
        }

        /// <summary>The sign-in's own timer has fired by the time the clock is a second past its end.</summary>
        public Task WaitUntilItsTimeIsUpAsync() => _rig.WaitUntilAsync(() => DateTime.UtcNow > _timeIsUp.AddSeconds(1));

        public void Answer() => _answer.TrySetResult();

        public ValueTask DisposeAsync()
        {
            Answer();
            return ValueTask.CompletedTask;
        }
    }
}
