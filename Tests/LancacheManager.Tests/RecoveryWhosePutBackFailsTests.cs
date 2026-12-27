using System.Data.Common;
using System.Text.RegularExpressions;
using LancacheManager.Controllers;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// The owner replaces the API key while somebody sets the owner's password with the old one. The request is refused, and
/// the password it brought must not open the account, also when the database fails exactly the write that would bring
/// the stored password back.
/// </summary>
// Ending sessions touches the process-wide shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class RecoveryWhosePutBackFailsTests
{
    /// <summary>
    /// The key is replaced at every stop of the recovery up to the save of its session, so both places that bring the
    /// old password back are reached: right after the new one is saved, and later while the sessions are ended.
    /// </summary>
    [Fact]
    public async Task ARefusedRecoveryLeavesNoPasswordOfTheVisitorAsync()
    {
        var wrong = new List<string>();
        await RecoveryWithAReplacedKeyTests.ReplaceAtEveryStopAsync(atLeast: 5, async stop =>
        {
            await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
            UserAccount owner = await KeyChangeEndsOldSignInsTests.SeedOwnerAsync(scene);
            UserSession session = await KeyChangeEndsOldSignInsTests.SessionAsync(scene, owner);
            Assert.True(scene.App.GetRequiredService<AccountClaimWindow>().OpenRecovery());
            int failed = 0;

            RecoveryWithAReplacedKeyTests.HeldRequest held = await RecoveryWithAReplacedKeyTests.HoldAsync(
                scene,
                session,
                stop,
                "INSERT INTO \"UserSessions\"",
                async (contexts, hasher, oldKey) =>
                    (await scene.Controller<AccountSetupController>(null, contexts, hasher).RecoverMainAdminPasswordAsync(
                        new AccountCredentialsRequest
                        {
                            Username = owner.Username,
                            Password = RecoveryWithAReplacedKeyTests.NewPassword,
                            ApiKey = oldKey
                        },
                        ActivatorUtilities.CreateInstance<SessionService>(scene.App, contexts),
                        scene.App.GetRequiredService<AccountLockout>())).Result,
                fault: FailWritesOf(owner.PasswordHash, () => failed++));

            UserAccount stored = await RecoveryWithAReplacedKeyTests.OwnerAsync(scene);
            bool visitorOpens = RecoveryWithAReplacedKeyTests.Opens(stored, RecoveryWithAReplacedKeyTests.NewPassword);
            if (held.KeyReplacedAt is null)
            {
                if (held.Status != StatusCodes.Status200OK || !visitorOpens)
                    wrong.Add($"with the present key the recovery does not set the password (answered {held.Status})");
            }
            else
            {
                RecoveryWithAReplacedKeyTests.AddIfNotRefused(wrong, held);
                if (visitorOpens)
                {
                    bool ownerOpens = RecoveryWithAReplacedKeyTests.Opens(stored, KeyChangeEndsOldSignInsTests.Password);
                    wrong.Add($"key replaced {held.KeyReplacedAt}, {failed} writes of the old password failed, answered {held.Status}: "
                        + $"the password sent with the old key opens the account, the owner's own {(ownerOpens ? "does too" : "does not")}");
                }
            }
            return held.KeyReplacedAt is not null;
        });
        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    /// <summary>An owner who only used single sign-on so far has no password, which the refused request must leave so.</summary>
    [Fact]
    public async Task ARefusedFirstPasswordIsNotLeftToTheVisitorAsync()
    {
        var wrong = new List<string>();
        await RecoveryWithAReplacedKeyTests.ReplaceAtEveryStopAsync(atLeast: 4, async stop =>
        {
            await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
            UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
            owner.PasswordHash = string.Empty;
            await scene.SeedAsync(owner);
            UserSession session = await KeyChangeEndsOldSignInsTests.SessionAsync(scene, owner);
            int failed = 0;

            RecoveryWithAReplacedKeyTests.HeldRequest held = await RecoveryWithAReplacedKeyTests.HoldAsync(
                scene,
                session,
                stop,
                "UPDATE \"UserAccounts\"",
                async (contexts, hasher, oldKey) =>
                    (await scene.Controller<AccountSetupController>(session, contexts, hasher).SetMainAdminPasswordAsync(
                        new AccountCredentialsRequest
                        {
                            Username = "visitor",
                            Password = RecoveryWithAReplacedKeyTests.NewPassword,
                            ApiKey = oldKey
                        },
                        scene.App.GetRequiredService<AccountLockout>())).Result,
                fault: FailWritesOf(string.Empty, () => failed++));

            UserAccount stored = await RecoveryWithAReplacedKeyTests.OwnerAsync(scene);
            bool visitorOpens = RecoveryWithAReplacedKeyTests.Opens(stored, RecoveryWithAReplacedKeyTests.NewPassword);
            if (held.KeyReplacedAt is null)
            {
                if (held.Status != StatusCodes.Status200OK || !visitorOpens)
                    wrong.Add($"with the present key the first password is not set (answered {held.Status})");
            }
            else
            {
                RecoveryWithAReplacedKeyTests.AddIfNotRefused(wrong, held);
                if (visitorOpens)
                {
                    wrong.Add($"key replaced {held.KeyReplacedAt}, {failed} writes of the empty password failed, answered {held.Status}: "
                        + $"the password sent with the old key opens the account, whose name is now \"{stored.Username}\"");
                }
            }
            return held.KeyReplacedAt is not null;
        });
        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    /// <summary>Fails each command that sets a password to <paramref name="hash"/>; one that only compares with it runs.</summary>
    private static CleanupCommandGate FailWritesOf(string hash, Action failed)
    {
        Task Check(DbCommand command)
        {
            Match set = Regex.Match(
                command.CommandText,
                "UPDATE \"UserAccounts\"(?:(?!WHERE).)*?\"PasswordHash\" = (@\\w+)",
                RegexOptions.Singleline);
            if (set.Success && command.Parameters[set.Groups[1].Value].Value is string value && value == hash)
            {
                failed();
                throw new TimeoutException("simulated database timeout");
            }
            return Task.CompletedTask;
        }

        return new CleanupCommandGate
        {
            ReaderStarting = (command, _) => Check(command),
            NonQueryStarting = (command, _) => Check(command)
        };
    }
}
