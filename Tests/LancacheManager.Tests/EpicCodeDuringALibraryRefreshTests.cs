using LancacheManager.Middleware;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// The stored Epic login belongs to one account while its library refresh runs, and another person signs in. The code
/// that person pastes is taken, wherever the refresh is and whichever of the refresh and the sign-in began first.
/// </summary>
public sealed class EpicCodeDuringALibraryRefreshTests
{
    private const string OwnedAssets = "/launcher/api/public/assets/Windows";
    private const string GameDetails = "/catalog/api/shared/namespace/";

    private static readonly TimeSpan _limit = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task APastedCodeSignsInWhileALibraryRefreshRunsAsync()
    {
        var refused = new List<string>();
        foreach (string request in new[] { OwnedAssets, GameDetails })
        {
            // Epic's answer is given up with the refresh, or it is on its way and still arrives.
            foreach (bool answerStillArrives in new[] { false, true })
            {
                if (await PasteCodeAsync(request, answerStillArrives) is { } refusal)
                {
                    refused.Add($"(the refresh reads {request}, its answer still arrives: {answerStillArrives}) {refusal}");
                }
            }
        }

        Assert.True(refused.Count == 0,
            $"{refused.Count} of 4 pasted Epic codes were refused while a library refresh ran: {string.Join("; ", refused)}");
    }

    /// <summary>A refresh that starts after the sign-in began gives way by itself.</summary>
    [Fact]
    public async Task ARefreshThatStartsDuringASignInLeavesItsCodeAcceptedAsync()
    {
        using var rig = new EpicSignInMappingTests.Rig();
        await rig.SignInAsync();
        await rig.MappingEndsAsync();
        IntegrationCaller person = rig.Fixture.Other;
        EpicLoginUrlResponse signIn = await rig.Service.GetAuthorizationUrl(person, recover: true).WaitAsync(_limit);

        Assert.True(rig.Service.TryStartRefresh());
        await rig.WaitUntilAsync(() => rig.ProcessingFlag == 0);
        await rig.Service.OnAuthCodeReceivedAsync("code", caller: person, attemptId: signIn.AttemptId).WaitAsync(_limit);

        await AssertSignedInAsync(rig, person);
    }

    /// <summary>The refusal of the pasted code, or null when the person is signed in.</summary>
    private static async Task<string?> PasteCodeAsync(string heldRequest, bool answerStillArrives)
    {
        using var rig = new EpicSignInMappingTests.Rig();
        await rig.SignInAsync();
        await rig.MappingEndsAsync();

        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Handler.Before = async (message, cancellationToken) =>
        {
            if (message.RequestUri!.AbsolutePath.StartsWith(heldRequest, StringComparison.Ordinal) && reached.TrySetResult())
            {
                // TaskCompletionSource.Task takes no token
                await (answerStillArrives ? answer.Task : answer.Task.WaitAsync(cancellationToken));
            }
        };

        IntegrationCaller person = rig.Fixture.Other;
        Assert.True(rig.Service.TryStartRefresh());
        await reached.Task.WaitAsync(_limit);
        EpicLoginUrlResponse signIn = await rig.Service.GetAuthorizationUrl(person, recover: true).WaitAsync(_limit);
        try
        {
            Task pasted = rig.Service.OnAuthCodeReceivedAsync("code", caller: person, attemptId: signIn.AttemptId);
            if (answerStillArrives)
            {
                answer.TrySetResult();
            }
            await pasted.WaitAsync(_limit);
        }
        catch (ConflictException refusal)
        {
            return refusal.StageKey;
        }
        finally
        {
            answer.TrySetResult();
        }

        await AssertSignedInAsync(rig, person);
        return null;
    }

    private static async Task AssertSignedInAsync(EpicSignInMappingTests.Rig rig, IntegrationCaller person)
    {
        await rig.MappingEndsAsync();
        Assert.True(rig.Service.IsAuthenticated);
        Assert.Equal(person.AccountId, rig.Fixture.Epic.GetAuthData().OwnerAccountId);
        Assert.Equal(0, rig.ProcessingFlag);
    }
}
