using System.Data.Common;
using LancacheManager.Controllers;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class AccountConcurrentSaveTests
{
    private const string OldPassword = "Seeded-Walrus-7";
    private const string OwnerPassword = "Chosen-Badger-3";
    private const string OtherPassword = "Picked-Heron-5";

    [Theory]
    [InlineData(0, true)]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(1, false)]
    public async Task TwoSavesFromTheSameTimeLandOnlyOnceAsync(int starter, bool starterWritesFirst)
    {
        await using Installed at = await Installed.CreateAsync();
        AccountResponse opened = await at.ReadAsync();
        AccountEditor[] editors =
        [
            new(at, at.Owner, new EditAccountRequest { Username = "member", Password = OwnerPassword, ExpectedUpdatedAtUtc = opened.CreatedAtUtc }),
            new(at, at.Member, new EditAccountRequest { Username = "renamed", ExpectedUpdatedAtUtc = opened.CreatedAtUtc })
        ];

        (AccountEditor Editor, IActionResult Answer)[] answers = await Editor.SaveBothAsync(
            editors[starter], editors[1 - starter], starterWritesFirst, editor => editor.SaveAsync(at.MemberId))
            .WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(answers[0].Answer is OkObjectResult && answers[1].Answer is ConflictObjectResult { Value: ChangedElsewhereResponse<AccountResponse> },
            $"answered {Editor.Describe(answers[0].Answer)} and {Editor.Describe(answers[1].Answer)}");
    }

    [Fact]
    public async Task APasswordSavedFromBeforeARenameIsRefusedAsync()
    {
        await using Installed at = await Installed.CreateAsync();
        AccountResponse opened = await at.ReadAsync();
        AccountResponse renamed = await at.SavedAsync(new EditAccountRequest { Username = "renamed", ExpectedUpdatedAtUtc = opened.CreatedAtUtc });

        IActionResult refused = await at.EditAsync(new EditAccountRequest { Username = "member", Password = OwnerPassword, ExpectedUpdatedAtUtc = opened.CreatedAtUtc });

        Assert.Equal("renamed", (await at.ReadAsync()).Username);
        AccountResponse current = Editor.CurrentOf<AccountResponse>(refused);
        Assert.Equal("renamed", current.Username);
        Assert.Equal(renamed.UpdatedAtUtc, current.UpdatedAtUtc);
        Assert.True(await at.HasPasswordAsync(OldPassword));
    }

    [Fact]
    public async Task ACreatedAccountKeepsMicrosecondTimesAcrossEditsAsync()
    {
        await using Installed at = await Installed.CreateAsync();
        ActionResult<AccountResponse> createdAnswer = await at.Scene.Controller<AccountsController>(at.Owner)
            .CreateAccountAsync(new CreateAccountRequest { Username = "created", Password = OldPassword });
        CreatedResult created = Assert.IsType<CreatedResult>(createdAnswer.Result);
        AccountResponse made = Assert.IsType<AccountResponse>(created.Value);
        Assert.Equal(0, made.CreatedAtUtc.Ticks % TimeSpan.TicksPerMicrosecond);

        ActionResult<AccountResponse> firstEditAnswer = await at.Scene.Controller<AccountsController>(at.Owner)
            .EditAccountAsync(made.Id, new EditAccountRequest { Username = "created-renamed", ExpectedUpdatedAtUtc = made.CreatedAtUtc });
        AccountResponse firstEdited = Assert.IsType<AccountResponse>(Assert.IsType<OkObjectResult>(firstEditAnswer.Result).Value);
        Assert.True(firstEdited.UpdatedAtUtc.HasValue);
        DateTime updatedAt = firstEdited.UpdatedAtUtc.Value;
        Assert.Equal(0, updatedAt.Ticks % TimeSpan.TicksPerMicrosecond);

        ActionResult<AccountResponse> secondEditAnswer = await at.Scene.Controller<AccountsController>(at.Owner)
            .EditAccountAsync(made.Id, new EditAccountRequest { Username = "created-again", ExpectedUpdatedAtUtc = updatedAt });
        AccountResponse secondEdited = Assert.IsType<AccountResponse>(Assert.IsType<OkObjectResult>(secondEditAnswer.Result).Value);
        Assert.True(secondEdited.UpdatedAtUtc.HasValue);
        Assert.Equal(0, secondEdited.UpdatedAtUtc.Value.Ticks % TimeSpan.TicksPerMicrosecond);
    }

    [Fact]
    public async Task ALostAnswerGoesOnAndAnotherPasswordDoesNotAsync()
    {
        await using Installed at = await Installed.CreateAsync();
        AccountResponse opened = await at.ReadAsync();
        await at.SavedAsync(new EditAccountRequest { Username = "renamed", Password = OwnerPassword, ExpectedUpdatedAtUtc = opened.CreatedAtUtc });
        await at.SavedAsync(new EditAccountRequest { Username = "renamed", Password = OwnerPassword, ExpectedUpdatedAtUtc = opened.CreatedAtUtc });
        await at.SavedAsync(new EditAccountRequest { Username = "renamed", ExpectedUpdatedAtUtc = opened.CreatedAtUtc });
        Assert.IsType<ConflictObjectResult>(await at.EditAsync(
            new EditAccountRequest { Username = "renamed", Password = OtherPassword, ExpectedUpdatedAtUtc = opened.CreatedAtUtc }));
    }

    /// <summary>
    /// The name or the password changed and the time did not. A form opened before is refused with the
    /// newer account, and saving again from there works.
    /// </summary>
    [Theory]
    [InlineData("name")]
    [InlineData("password")]
    public async Task ASaveFromBeforeAChangeWithoutANewTimeIsRefusedAsync(string changed)
    {
        await using Installed at = await Installed.CreateAsync();
        AccountResponse opened = await at.ReadAsync();
        await at.ChangeKeepingTheTimeAsync(changed);

        IActionResult refused = await at.EditAsync(new EditAccountRequest
        {
            Username = "edited",
            ExpectedUpdatedAtUtc = opened.CreatedAtUtc,
            ExpectedFingerprint = opened.Fingerprint
        });

        AccountResponse current = Editor.CurrentOf<AccountResponse>(refused);
        Assert.Equal(changed == "name" ? "renamed" : "member", current.Username);
        Assert.Equal((opened.CreatedAtUtc, opened.UpdatedAtUtc), (current.CreatedAtUtc, current.UpdatedAtUtc));
        Assert.NotEqual(opened.Fingerprint, current.Fingerprint);
        AccountResponse saved = await at.SavedAsync(new EditAccountRequest
        {
            Username = "edited",
            ExpectedUpdatedAtUtc = current.CreatedAtUtc,
            ExpectedFingerprint = current.Fingerprint
        });
        Assert.Equal("edited", saved.Username);
        Assert.Equal((await at.ReadAsync()).Fingerprint, saved.Fingerprint);
        Assert.True(await at.HasPasswordAsync(changed == "password" ? OtherPassword : OldPassword));
    }

    [Theory]
    [InlineData("name")]
    [InlineData("password")]
    public async Task ASaveWithoutAFingerprintIsCheckedByTheTimeAloneAsync(string changed)
    {
        await using Installed at = await Installed.CreateAsync();
        AccountResponse opened = await at.ReadAsync();
        await at.ChangeKeepingTheTimeAsync(changed);

        AccountResponse saved = await at.SavedAsync(new EditAccountRequest { Username = "edited", ExpectedUpdatedAtUtc = opened.CreatedAtUtc });

        Assert.Equal("edited", saved.Username);
    }

    [Fact]
    public async Task ALostAnswerSentAgainWithTheOldFingerprintGoesOnAsync()
    {
        await using Installed at = await Installed.CreateAsync();
        AccountResponse opened = await at.ReadAsync();
        var request = new EditAccountRequest
        {
            Username = "renamed",
            Password = OwnerPassword,
            ExpectedUpdatedAtUtc = opened.CreatedAtUtc,
            ExpectedFingerprint = opened.Fingerprint
        };

        await at.SavedAsync(request);
        await at.SavedAsync(request);

        Assert.True(await at.HasPasswordAsync(OwnerPassword));
    }

    [Fact]
    public async Task TheFingerprintNamesOneAccountAndTheAnswerHoldsNoHashAsync()
    {
        await using Installed at = await Installed.CreateAsync();
        AccountResponse member = await at.ReadAsync();
        ActionResult<AccountResponse> read = await at.Scene.Controller<AccountsController>(at.Owner).GetAccountAsync(at.Owner.AccountId!.Value);
        AccountResponse owner = Assert.IsType<AccountResponse>(Assert.IsType<OkObjectResult>(read.Result).Value);

        Assert.Matches("^[0-9a-f]{64}$", member.Fingerprint);
        Assert.NotEqual(owner.Fingerprint, member.Fingerprint);
        string hash = await AccountLoginTests.StoredHashAsync(at.Scene.Database, at.MemberId);
        Assert.DoesNotContain(
            typeof(AccountResponse).GetProperties(),
            property => Equals(property.GetValue(member), hash));
    }

    [Fact]
    public async Task ASaveWithoutExpectedTimeOverwritesAsync()
    {
        await using Installed at = await Installed.CreateAsync();
        AccountResponse opened = await at.ReadAsync();
        await at.SavedAsync(new EditAccountRequest { Username = "renamed", Password = OwnerPassword, ExpectedUpdatedAtUtc = opened.CreatedAtUtc });

        AccountResponse overwritten = await at.SavedAsync(new EditAccountRequest { Username = "again", Password = OtherPassword });

        Assert.Equal("again", overwritten.Username);
        Assert.Equal("again", (await at.ReadAsync()).Username);
        Assert.True(await at.HasPasswordAsync(OtherPassword));
    }

    [Fact]
    public async Task ASignInDoesNotMoveTheTimeAsync()
    {
        await using Installed at = await Installed.CreateAsync();
        AccountResponse opened = await at.ReadAsync();

        ActionResult<LoginResponse> signedIn = await at.Scene.Controller<AuthController>(null).LoginAsync(new LoginRequest
        {
            ApiKey = at.Scene.ApiKey.GetApiKey(),
            Username = "member",
            Password = OldPassword
        });
        Assert.IsType<OkObjectResult>(signedIn.Result);

        AccountResponse edited = await at.SavedAsync(new EditAccountRequest { Username = "renamed", ExpectedUpdatedAtUtc = opened.CreatedAtUtc });
        Assert.Equal("renamed", edited.Username);
    }

    [Fact]
    public async Task TheOwnPasswordChangeMovesTheTimeAsync()
    {
        await using Installed at = await Installed.CreateAsync();
        AccountResponse opened = await at.ReadAsync();
        ActionResult<MessageResponse> changed = await at.Scene.Controller<AuthController>(at.Member)
            .ChangePasswordAsync(new ChangePasswordRequest { CurrentPassword = OldPassword, NewPassword = OtherPassword });
        Assert.IsType<OkObjectResult>(changed.Result);
        Assert.IsType<ConflictObjectResult>(await at.EditAsync(
            new EditAccountRequest { Username = "member", Password = OwnerPassword, ExpectedUpdatedAtUtc = opened.CreatedAtUtc }));
        Assert.True(await at.HasPasswordAsync(OtherPassword));
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("switch")]
    public async Task AWriteBesideADeleteLandsBeforeItAsync(string write)
    {
        await using Installed at = await Installed.CreateAsync();
        TaskCompletionSource atUpdate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource mayUpdate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task HoldUpdateAsync(DbCommand command, CancellationToken cancellationToken)
        {
            if (command.CommandText.Contains("UPDATE \"UserAccounts\"", StringComparison.Ordinal))
            {
                atUpdate.TrySetResult();
                // TaskCompletionSource.Task takes no token
                await mayUpdate.Task.WaitAsync(cancellationToken);
            }
        }

        AccountsController writer = at.Scene.Controller<AccountsController>(at.Owner, at.Contexts(HoldUpdateAsync));
        Task<ActionResult<AccountResponse>> written = write == "edit"
            ? writer.EditAccountAsync(at.MemberId, new EditAccountRequest { Username = "renamed" })
            : writer.SetDisabledAsync(at.MemberId, new SetAccountDisabledRequest { Disabled = true });
        await Task.WhenAny(atUpdate.Task, written);
        Task<ActionResult<MessageResponse>> deleted = at.Scene.Controller<AccountsController>(at.Owner).DeleteAccountAsync(at.MemberId);
        // Passes after the full second; a delete that does not wait ends long before it.
        await Task.WhenAny(deleted, Task.Delay(TimeSpan.FromSeconds(1)));
        bool deleteWaited = !deleted.IsCompleted;
        mayUpdate.TrySetResult();

        Exception? thrown = await Record.ExceptionAsync(() => written);
        ActionResult<MessageResponse> answer = await deleted;
        Assert.True(thrown is null, $"the {write} beside the delete threw {thrown?.GetType().Name}");
        Assert.True(deleteWaited, "the delete did not wait");
        Assert.IsType<OkObjectResult>((await written).Result);
        Assert.IsType<OkObjectResult>(answer.Result);
        Assert.IsType<NotFoundObjectResult>(await at.EditAsync(new EditAccountRequest { Username = "renamed" }));
    }

    private sealed class AccountEditor : Editor
    {
        private readonly AccountsController _controller;
        private readonly EditAccountRequest _request;

        public AccountEditor(Installed at, UserSession caller, EditAccountRequest request)
        {
            _request = request;
            TestDbContextFactory contexts = at.Contexts((command, _) =>
                command.CommandText.Contains("UPDATE \"UserAccounts\"", StringComparison.Ordinal)
                    ? HeldAsync(() => Task.FromResult(true))
                    : Task.CompletedTask);
            _controller = at.Scene.Controller<AccountsController>(caller, CacheScanGateHarness.CreateProxy<IDbContextFactory<AppDbContext>>(
                (method, args) => Reading(method, contexts, args)));
        }

        public async Task<IActionResult> SaveAsync(Guid id) => (await _controller.EditAccountAsync(id, _request)).Result!;
    }

    private sealed class Installed : IAsyncDisposable
    {
        public required SignInModeScene Scene { get; init; }
        public required UserSession Owner { get; init; }
        public required UserSession Member { get; init; }
        public Guid MemberId => Member.AccountId!.Value;

        public static async Task<Installed> CreateAsync()
        {
            SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
            UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
            UserAccount member = SignInModeScene.Account(Guid.NewGuid(), "member", SessionType.User, mainAdmin: false);
            member.PasswordHash = new PasswordHasher<UserAccount>().HashPassword(member, OldPassword);
            await scene.SeedAsync(owner, member);
            (_, UserSession ownerSession) = await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner);
            (_, UserSession memberSession) = await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), member);
            return new Installed { Scene = scene, Owner = ownerSession, Member = memberSession };
        }

        public TestDbContextFactory Contexts(Func<DbCommand, CancellationToken, Task> starting) => new(
            new DbContextOptionsBuilder<AppDbContext>(Scene.Database.Options)
                .AddInterceptors(new CleanupCommandGate { ReaderStarting = starting, NonQueryStarting = starting })
                .Options);

        public async Task<AccountResponse> ReadAsync()
        {
            ActionResult<AccountResponse> read = await Scene.Controller<AccountsController>(Owner).GetAccountAsync(MemberId);
            return Assert.IsType<AccountResponse>(Assert.IsType<OkObjectResult>(read.Result).Value);
        }

        public async Task<IActionResult> EditAsync(EditAccountRequest request)
            => (await Scene.Controller<AccountsController>(Owner).EditAccountAsync(MemberId, request)).Result!;

        public async Task<AccountResponse> SavedAsync(EditAccountRequest request)
            => Assert.IsType<AccountResponse>(Assert.IsType<OkObjectResult>(await EditAsync(request)).Value);

        /// <summary>Changes the member's name or password in the database and leaves its times.</summary>
        public async Task ChangeKeepingTheTimeAsync(string changed)
        {
            await using AppDbContext context = await Scene.Database.Factory.CreateDbContextAsync();
            UserAccount stored = await context.UserAccounts.SingleAsync(account => account.Id == MemberId);
            if (changed == "name")
                stored.Username = "renamed";
            else
                stored.PasswordHash = new PasswordHasher<UserAccount>().HashPassword(stored, OtherPassword);
            await context.SaveChangesAsync();
        }

        public async Task<bool> HasPasswordAsync(string password)
        {
            await using AppDbContext context = await Scene.Database.Factory.CreateDbContextAsync();
            UserAccount stored = await context.UserAccounts.SingleAsync(account => account.Id == MemberId);
            return new PasswordHasher<UserAccount>().VerifyHashedPassword(stored, stored.PasswordHash, password) != PasswordVerificationResult.Failed;
        }

        public ValueTask DisposeAsync() => Scene.DisposeAsync();
    }
}
