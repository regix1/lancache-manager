using System.Data.Common;
using LancacheManager.Controllers;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// What the owner has stays theirs when two other requests meet, or when a variable is gone: the password while two
/// recoveries run with a key that is replaced, the installation while two new people sign in and every account is
/// deleted, and the list of allowed people when the address of the same service is typed on the page.
/// </summary>
// Ending sessions touches the process-wide shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class OwnerKeepsTheInstallationTests
{
    // Ends a test whose requests wait for each other for good. Nothing here takes near that long.
    private static readonly TimeSpan _limit = TimeSpan.FromMinutes(1);
    private static readonly string[] _recoverySteps = ["reads the account", "saves its password"];

    /// <summary>
    /// Two recoveries with one key run in every order of their steps. Each is held after its password is saved, the
    /// key is replaced, and then they go on, either one first. A recovery may also wait until the other one is done; it
    /// is then still waiting when the key is replaced. With the present key a recovery that is answered well has set
    /// the password.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TwoRecoveriesLeaveTheOwnersPasswordAsync(bool keyReplaced)
    {
        string[] passwords = ["a password of the first visitor", "a password of the second visitor"];
        var wrong = new List<string>();
        // The two differ only in name, so the orders the second one begins would run everything twice.
        List<bool[]> orders =
        [
            .. SignInWhileItsAccountIsDeletedTests.Orders(_recoverySteps.Length, _recoverySteps.Length).Where(order => order[0])
        ];
        Assert.Equal(3, orders.Count);
        foreach (bool[] order in orders)
        {
            foreach (int goesOnFirst in new[] { 0, 1 })
            {
                await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
                UserAccount owner = await KeyChangeEndsOldSignInsTests.SeedOwnerAsync(scene);
                UserSession session = await KeyChangeEndsOldSignInsTests.SessionAsync(scene, owner);
                Assert.True(scene.App.GetRequiredService<AccountClaimWindow>().OpenRecovery());
                string key = scene.ApiKey.GetApiKey();
                var answers = new int?[2];
                SignInWhileItsAccountIsDeletedTests.SteppedRequest[] recoveries =
                [
                    .. passwords.Select((password, index) => RecoveryRequest(
                        scene,
                        new AccountCredentialsRequest { Username = owner.Username, Password = password, ApiKey = key },
                        status => answers[index] = status))
                ];

                var ran = new List<string>();
                int[] steps = [0, 0];
                bool[] waits = [false, false];
                foreach (int next in order.Select(firstIsNext => firstIsNext ? 0 : 1))
                {
                    if (waits[next])
                        continue;
                    waits[next] = !await recoveries[next].StepAsync();
                    ran.Add($"{Name(next)} {(waits[next] ? "waits" : _recoverySteps[steps[next]++])}");
                }

                var change = new KeyChangeEndsOldSignInsTests.KeyChange(scene, KeyChangeEndsOldSignInsTests.Step.SignedIn, session);
                if (keyReplaced)
                {
                    await change.AtAsync(KeyChangeEndsOldSignInsTests.Step.SignedIn);
                    ran.Add("the key is replaced");
                }
                foreach (int next in new[] { goesOnFirst, 1 - goesOnFirst })
                {
                    await recoveries[next].StepAsync();
                    ran.Add($"{Name(next)} goes on");
                }
                await Task.WhenAll(recoveries.Select(recovery => recovery.FinishAsync())).WaitAsync(_limit);
                if (keyReplaced)
                    await change.FinishAsync().WaitAsync(_limit);

                UserAccount stored = await RecoveryWithAReplacedKeyTests.OwnerAsync(scene);
                var found = new List<string>();
                if (keyReplaced)
                {
                    found.AddRange(new[] { 0, 1 }
                        .Where(index => answers[index] is not >= StatusCodes.Status400BadRequest)
                        .Select(index => $"{Name(index)} is answered {answers[index]}"));
                    if (!RecoveryWithAReplacedKeyTests.Opens(stored, KeyChangeEndsOldSignInsTests.Password))
                    {
                        int opens = Array.FindIndex(passwords, password => RecoveryWithAReplacedKeyTests.Opens(stored, password));
                        found.Add($"the owner's password is gone, the one that opens is {(opens < 0 ? "none of them" : $"from {Name(opens)}")}");
                    }
                }
                else if (!passwords.Where((_, index) => answers[index] == StatusCodes.Status200OK)
                    .Any(password => RecoveryWithAReplacedKeyTests.Opens(stored, password)))
                {
                    found.Add($"no recovery that was answered well set the password (answered {answers[0]} and {answers[1]})");
                }
                if (found.Count > 0)
                    wrong.Add($"[{string.Join(", ", ran)}] {string.Join(" and ", found)}");
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    /// <summary>
    /// Two people who are allowed to sign in and have no account yet come back from the service while the main
    /// administrator deletes every account. The delete has read the accounts when the second person signs in to the end
    /// and the first one's account is saved. The first sign-in then goes on at each later moment at which the delete
    /// has read the accounts again, and once after the delete is done. It may take its own account back there, which
    /// must not keep the delete from removing the other one.
    /// </summary>
    [Theory]
    [InlineData(LoginKind.GitHub)]
    [InlineData(LoginKind.CustomOidc)]
    public async Task TwoFirstSignInsLeaveTheInstallationToTheOwnerAsync(LoginKind kind)
    {
        var wrong = new List<string>();
        bool lastRun = false;
        for (int laterRead = 1; !lastRun; laterRead++)
        {
            Assert.True(laterRead < 50, "the delete never came to its end");
            await using SignInModeScene scene = await SignInWhileItsAccountIsDeletedTests.InstallationAsync(kind, variable: null);
            UserSession owner = await SignInWhileItsAccountIsDeletedTests.OwnerSessionAsync(scene);
            SignInWhileItsAccountIsDeletedTests.SteppedRequest[] signIns =
            [
                .. new[] { "first-person", "second-person" }.Select(subject =>
                {
                    SignInWhileItsAccountIsDeletedTests.Allow(scene, kind, subject);
                    return SignInWhileItsAccountIsDeletedTests.SignInRequest(scene, kind, subject);
                })
            ];
            ActionResult<MessageResponse>? deleted = null;
            bool deleteEnded = false;
            var delete = new SignInWhileItsAccountIsDeletedTests.SteppedRequest(async steps =>
            {
                var access = new AccessService(
                    scene.State,
                    scene.App.GetRequiredService<IConfiguration>(),
                    scene.WatchAccountLoads(_ => steps.StopAsync()).Contexts);
                deleted = await scene.Controller<AccountsController>(owner, access).WipeAccountsAsync();
                deleteEnded = true;
            });

            await delete.StepAsync();
            // Its check, its look-up and the save of its account.
            for (int step = 0; step < 3 && await signIns[0].StepAsync(); step++)
            {
            }
            await Task.WhenAny(signIns[1].FinishAsync(), Task.Delay(TimeSpan.FromSeconds(5)));
            for (int read = 0; read < laterRead && !lastRun; read++)
                lastRun = !await delete.StepAsync() || deleteEnded;
            await signIns[0].StepAsync();

            var found = new List<string>();
            if (await Record.ExceptionAsync(() => Task.WhenAll([delete.FinishAsync(), .. signIns.Select(signIn => signIn.FinishAsync())])
                .WaitAsync(_limit)) is { } failure)
            {
                found.Add($"a request threw {failure.GetType().Name}: {failure.Message}");
            }
            if (deleted?.Result is not OkObjectResult)
                found.Add($"the delete was answered {FullDiskDeleteRoutesTests.Describe(deleted?.Result)}");
            if ((await scene.LeftoverAccountsAsync()).Usernames is { Count: > 0 } left)
                found.Add($"{left.Count} accounts are left and no main administrator");
            if (!await SetupSignInMeetsTheFirstAdministratorTests.CreateOwnerAsync(scene))
                found.Add("the owner cannot make the first administrator");
            if (found.Count > 0)
            {
                wrong.Add($"the first sign-in goes on {(lastRun ? "after the delete" : $"at later read {laterRead} of the accounts")}: "
                    + string.Join(" and ", found));
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    /// <summary>
    /// Release 1.10.7 took the address of the service from a variable, which is gone after the update. The
    /// administrator types the address on the page, which shows no list, so the save names none. The service names
    /// another issuer in its tokens than its address. The sign-in that finishes the save shows whether it is still the
    /// service the list was saved for.
    /// </summary>
    [Theory]
    [InlineData(SignInWhileItsAccountIsDeletedTests.Address, AllowedUsersAfterTheUpdateTests.PublicName, true)]
    [InlineData(AllowedUsersAfterTheUpdateTests.Elsewhere, AllowedUsersAfterTheUpdateTests.Elsewhere, false)]
    public async Task TheListOutlivesTheAddressTypedForAVariableThatIsGoneAsync(string typed, string issuer, bool sameService)
    {
        (SignInModeScene scene, UserAccount owner, UserAccount person) =
            await AllowedUsersAfterTheUpdateTests.InstallationOf1107Async(addressTyped: false, AllowedUsersAfterTheUpdateTests.PublicName);
        await using SignInModeScene release = scene;
        string? personCookie = $"LancacheManager.Session={await AllowedUsersAfterTheUpdateTests.SessionTokenAsync(scene, person)}";
        var noVariables = new Dictionary<string, string?>();
        await using SignInModeScene updated = scene.Restart(noVariables);
        await updated.StartAsync();
        (string token, UserSession administrator) =
            await updated.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner, SignInMethod.External);

        ActionResult<AccessSetupResponse> saved = await updated.Controller<AccessController>(administrator).SetUpAsync(
            new AccessSetupRequest
            {
                Mode = AccountMode.Oidc,
                ApiKey = updated.ApiKey.GetApiKey(),
                Login = new LoginSetupRequest
                {
                    Kind = LoginKind.CustomOidc,
                    Authority = typed,
                    ClientId = "client",
                    ClientSecret = "secret"
                }
            });
        Assert.IsType<OkObjectResult>(saved.Result);
        var wrong = new List<string>();
        if ((await AllowedUsersAfterTheUpdateTests.ComeBackAsync(
            updated, issuer, AllowedUsersAfterTheUpdateTests.Owner, $"LancacheManager.Session={token}", administrator)).Refused is { } unfinished)
        {
            wrong.Add($"the administrator's test sign-in is refused: {unfinished}");
        }

        (string? refused, personCookie) = await AllowedUsersAfterTheUpdateTests.ComeBackAsync(
            updated, issuer, AllowedUsersAfterTheUpdateTests.Person, personCookie);
        if (refused is null != sameService)
            wrong.Add($"the ID on the list is {(sameService ? $"refused: {refused}" : "let in")}");
        await using SignInModeScene restarted = updated.Restart(noVariables);
        await restarted.StartAsync();
        string? later = (await AllowedUsersAfterTheUpdateTests.ComeBackAsync(
            restarted, issuer, AllowedUsersAfterTheUpdateTests.Person, personCookie)).Refused;
        if (later is null != sameService)
            wrong.Add($"the ID on the list is {(sameService ? $"refused: {later}" : "let in")} after another restart");
        if (sameService && (await restarted.LeftoverAccountsAsync()).Usernames.Count != 2)
            wrong.Add("the person signs in to a second account");
        Assert.True(wrong.Count == 0,
            $"the address of {(sameService ? "the same" : "another")} service was typed after its variable was gone: {string.Join("; ", wrong)}");
    }

    private static string Name(int recovery) => recovery == 0 ? "the first recovery" : "the second recovery";

    /// <summary>
    /// The recovery, which stops right after it read the account and right after its new password is written, and then
    /// the status it is answered with. The key change also deletes the sessions a recovery may be working on, and what
    /// the recovery throws then is an error answer.
    /// </summary>
    private static SignInWhileItsAccountIsDeletedTests.SteppedRequest RecoveryRequest(
        SignInModeScene scene, AccountCredentialsRequest request, Action<int?> answered)
        => new(async steps =>
        {
            bool readSeen = false, saveSeen = false;
            async Task FinishedAsync(DbCommand command)
            {
                if (!readSeen && command.CommandText.Contains("FROM \"UserAccounts\"", StringComparison.Ordinal))
                {
                    readSeen = true;
                    await steps.StopAsync();
                }
                else if (!saveSeen && command.CommandText.Contains("UPDATE \"UserAccounts\"", StringComparison.Ordinal))
                {
                    saveSeen = true;
                    await steps.StopAsync();
                }
            }

            TestDbContextFactory contexts = SignInWhileItsAccountIsDeletedTests.Stopping(scene, new CleanupCommandGate
            {
                ReaderFinished = (command, _) => FinishedAsync(command),
                NonQueryFinished = (command, _) => FinishedAsync(command)
            });
            ActionResult<MessageResponse>? answer = null;
            Exception? thrown = await Record.ExceptionAsync(async () =>
                answer = await scene.Controller<AccountSetupController>(null, contexts).RecoverMainAdminPasswordAsync(
                    request,
                    ActivatorUtilities.CreateInstance<SessionService>(scene.App, contexts),
                    scene.App.GetRequiredService<AccountLockout>()));
            answered(thrown is null
                ? (answer?.Result as IStatusCodeActionResult)?.StatusCode
                : StatusCodes.Status500InternalServerError);
        });
}
