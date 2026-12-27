using LancacheManager.Controllers;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// One person comes back from the sign-in service twice, from two tabs. For a new person one of the two sign-ins stores
/// the account, and the other one finds it stored, either when it looks the account up or only when it saves its own.
/// When every account is deleted meanwhile, neither may leave the installation to that person.
/// </summary>
// Ending sessions touches the process-wide shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class TwoSignInsOfOnePersonTests
{
    private const string Subject = "person";
    // Ends a test whose requests wait for each other for good. Nothing here takes near that long.
    private static readonly TimeSpan _limit = TimeSpan.FromMinutes(1);
    private static readonly string[] _steps = ["looks the account up", "saves the account", "saves its session"];
    // The two differ only in name, so the orders the second one begins would run everything twice.
    private static readonly List<bool[]> _orders =
        [.. SignInWhileItsAccountIsDeletedTests.Orders(_steps.Length, _steps.Length).Where(order => order[0])];
    // Neither sign-in, or the first or the second one, cannot save its session.
    private static readonly int?[] _failures = [null, 0, 1];

    /// <summary>The delete of every account lands between any two steps of the sign-ins.</summary>
    [Theory]
    [InlineData(LoginKind.GitHub)]
    [InlineData(LoginKind.CustomOidc)]
    public async Task TwoFirstSignInsLeaveTheInstallationToTheOwnerAsync(LoginKind kind)
    {
        var wrong = new List<string>();
        int runs = 0;
        foreach (bool[] order in _orders)
        {
            foreach (int? failing in _failures)
            {
                for (int deletedAt = 1; deletedAt < order.Length; deletedAt++)
                {
                    await using SignInModeScene scene = await SignInWhileItsAccountIsDeletedTests.InstallationAsync(kind, variable: null);
                    UserSession owner = await SignInWhileItsAccountIsDeletedTests.OwnerSessionAsync(scene);
                    SignInWhileItsAccountIsDeletedTests.Allow(scene, kind, Subject);
                    runs++;

                    // A sign-in whose account the other one just took back may end in an error. Only what is left counts.
                    (string ran, _) = await RunAsync(scene, kind, order, failing, deletedAt, async () =>
                    {
                        ActionResult<MessageResponse> deleted = await scene.Controller<AccountsController>(owner).WipeAccountsAsync();
                        Assert.IsType<OkObjectResult>(deleted.Result);
                        return "EVERY ACCOUNT IS DELETED";
                    });

                    var found = new List<string>();
                    (List<string> accounts, int sessions) = await scene.LeftoverAccountsAsync();
                    if (accounts.Count > 0)
                        found.Add($"the person's account is left with {sessions} live sessions and no main administrator");
                    if (!await SetupSignInMeetsTheFirstAdministratorTests.CreateOwnerAsync(scene))
                        found.Add("the owner cannot make the first administrator");
                    if (found.Count > 0)
                        wrong.Add($"[{ran}] {string.Join(" and ", found)}");
                }
            }
        }

        Assert.True(wrong.Count == 0, $"{kind}: wrong in {wrong.Count} of {runs} orders: {string.Join("; ", wrong)}");
    }

    /// <summary>
    /// A person who had an account before keeps it and is signed in, also when the installation loses its main
    /// administrator meanwhile. A failed session is the only sign-in that does not count.
    /// </summary>
    [Theory]
    [InlineData(LoginKind.GitHub)]
    [InlineData(LoginKind.CustomOidc)]
    public async Task APersonWithAnAccountKeepsItAsync(LoginKind kind)
    {
        var wrong = new List<string>();
        foreach (bool[] order in _orders)
        {
            foreach (int? failing in _failures)
            {
                for (int ownerGoneAt = 1; ownerGoneAt < order.Length; ownerGoneAt++)
                {
                    await using SignInModeScene scene = await SignInWhileItsAccountIsDeletedTests.InstallationAsync(kind, variable: null);
                    UserSession owner = await SignInWhileItsAccountIsDeletedTests.OwnerSessionAsync(scene);
                    ExternalSignInResult before = await SignInWhileItsAccountIsDeletedTests.AllowAndSignInAsync(scene, kind, Subject);

                    (string ran, List<string> found) = await RunAsync(scene, kind, order, failing, ownerGoneAt, async () =>
                    {
                        await scene.DeleteElsewhereAsync(Assert.IsType<Guid>(owner.AccountId));
                        await scene.Sessions.DeleteSessionAsync(owner.Id);
                        return "THE MAIN ADMINISTRATOR IS GONE";
                    });

                    (List<string> accounts, int sessions) = await scene.LeftoverAccountsAsync();
                    int expected = failing is null ? 3 : 2;
                    if (accounts.Count != 1 || await scene.Sessions.ValidateSessionAsync(before.RawToken) is null)
                        found.Add($"the person's account is not as before ({accounts.Count} accounts)");
                    if (sessions != expected)
                        found.Add($"{sessions} of {expected} sessions of the person are live");
                    if (found.Count > 0)
                        wrong.Add($"[{ran}] {string.Join(" and ", found)}");
                }
            }
        }

        Assert.True(wrong.Count == 0, $"{kind}: {string.Join("; ", wrong)}");
    }

    /// <summary>Both sign-ins of a new person end signed in to one account while there is a main administrator.</summary>
    [Theory]
    [InlineData(LoginKind.GitHub)]
    [InlineData(LoginKind.CustomOidc)]
    public async Task TwoFirstSignInsShareOneAccountAsync(LoginKind kind)
    {
        foreach (bool[] order in _orders)
        {
            await using SignInModeScene scene = await SignInWhileItsAccountIsDeletedTests.InstallationAsync(kind, variable: null);
            await SignInWhileItsAccountIsDeletedTests.OwnerSessionAsync(scene);
            SignInWhileItsAccountIsDeletedTests.Allow(scene, kind, Subject);

            (string ran, List<string> found) = await RunAsync(
                scene, kind, order, failing: null, order.Length, () => Task.FromResult("nothing else happens"));

            (List<string> accounts, int sessions) = await scene.LeftoverAccountsAsync();
            Assert.True(found.Count == 0 && accounts.Count == 2 && sessions == 3,
                $"[{ran}] {accounts.Count} accounts and {sessions} live sessions, the owner's included {string.Join(" and ", found)}");
        }
    }

    /// <summary>
    /// Runs the two sign-ins in this order of their steps, where true is the first one's next step.
    /// <paramref name="meanwhileAsync"/> runs before step number <paramref name="at"/> and says what it did. A sign-in
    /// that waits for the other one goes on together with it at the end. Returns what ran and what a sign-in threw that
    /// was not <paramref name="failing"/>.
    /// </summary>
    private static async Task<(string Ran, List<string> Found)> RunAsync(
        SignInModeScene scene, LoginKind kind, bool[] order, int? failing, int at, Func<Task<string>> meanwhileAsync)
    {
        SignInWhileItsAccountIsDeletedTests.SteppedRequest[] signIns =
        [
            .. new[] { 0, 1 }.Select(index => failing == index
                ? SignInWhileItsAccountIsDeletedTests.SignInRequest(
                    scene, kind, Subject, new ExternalSignInCleanupFailureTests.SessionSaveFault())
                : SignInWhileItsAccountIsDeletedTests.SignInRequest(scene, kind, Subject))
        ];
        var ran = new List<string>();
        int[] steps = [0, 0];
        bool[] waits = [false, false];
        for (int step = 0; step <= order.Length; step++)
        {
            if (step == at)
                ran.Add(await meanwhileAsync());
            if (step == order.Length)
                break;
            int next = order[step] ? 0 : 1;
            if (waits[next])
                continue;
            // The check of the person comes before the look-up, as a step of its own.
            waits[next] = steps[next] == 0 && !await signIns[next].StepAsync() || !await signIns[next].StepAsync();
            string did = waits[next] ? "waits" : _steps[steps[next]++];
            ran.Add($"{Name(next)} {did}{(failing == next && steps[next] == _steps.Length ? ", which fails" : string.Empty)}");
        }

        Exception?[] thrown = await Task.WhenAll(signIns.Select(signIn => Record.ExceptionAsync(signIn.FinishAsync))).WaitAsync(_limit);
        return (
            string.Join(", ", ran),
            [
                .. new[] { 0, 1 }
                    .Where(index => index != failing && thrown[index] is not null)
                    .Select(index => $"{Name(index)} threw {thrown[index]!.GetType().Name}: {thrown[index]!.Message}")
            ]);
    }

    private static string Name(int signIn) => signIn == 0 ? "the first sign-in" : "the second sign-in";
}
