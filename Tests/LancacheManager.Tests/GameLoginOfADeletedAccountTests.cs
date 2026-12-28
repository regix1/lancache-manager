using System.Collections.Concurrent;
using System.Net;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.EpicMapping;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Core.Services.Xbox;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Middleware;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using SteamKit2;
using SteamKit2.Internal;
using static LancacheManager.Tests.SignInWhileItsAccountIsDeletedTests;
using UserAccount = LancacheManager.Models.UserAccount;

namespace LancacheManager.Tests;

/// <summary>
/// A person signs in to Steam, Epic or Xbox while their account is deleted. Whatever fails on the way, the app does not
/// use that login afterwards and hands it to nobody, also after the next start. A login without an owner and one whose
/// owner exists stay in use, also after a start whose database cannot say whether the owner exists.
/// </summary>
/// <remarks>
/// The whole app runs, on a database of its own, because a login is used by services that start with it. Nothing leaves
/// the process: every web request is answered here, and Steam's connection ends at <see cref="SteamWithoutANetwork"/>.
/// </remarks>
// The host changes the working folder and the environment, and ending sessions touches the process-wide shared session.
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class GameLoginOfADeletedAccountTests
{
    private const string SteamSaved = "steam-saved";
    private const string SteamSession = "steam-session";
    private const string EpicSaved = "epic-saved";
    private const string EpicInMemory = "epic-in-memory";
    private const string XboxSaved = "xbox-saved";

    private static readonly IntegrationCaller _anybody = new(null, null, false);
    private static readonly TimeSpan _limit = TimeSpan.FromSeconds(30);

    public enum Deletion
    {
        OneAccount,
        EveryAccount,
        SwitchToNoSignIn
    }

    public enum Owner
    {
        Exists,
        ExistsWithSignInOff,
        NoneWithSignInOff
    }

    public enum SessionEnd
    {
        SignOut,
        Revoke,
        Replace,
        DisableAccount
    }

    public enum RowFault
    {
        Revoked,
        Expired,
        AccountDisabled,
        SessionDeleted
    }

    /// <summary>
    /// The logins are stored after the delete cleared the stored ones and before the account's row goes. The disk then
    /// refuses the second clear.
    /// </summary>
    [Theory]
    [InlineData(Deletion.OneAccount)]
    [InlineData(Deletion.EveryAccount)]
    [InlineData(Deletion.SwitchToNoSignIn)]
    public async Task ALoginTheDeleteCouldNotClearIsNotUsedAnymoreAsync(Deletion deletion)
    {
        await using Installation app = await Installation.CreateAsync();
        app.Start(signInOn: true);
        Person person = await app.PersonAsync(deletion);
        bool stored = false;
        app.BeforeTheRowsGo = async () =>
        {
            await app.SignInToAllAsync(person.Session, person.Caller);
            app.RefuseTheClear(person.Account);
            stored = true;
        };

        await app.DeleteAsync(deletion, person);

        Assert.True(stored, "no login was stored during the delete, so the case proves nothing");
        app.Sent.Clear();
        var wrong = new List<string>();
        Add("the app goes on using", await app.LoginsTheAppUsesAsync());
        if (deletion == Deletion.SwitchToNoSignIn)
            Add("a caller and a container get", await app.LoginsHandedOutAsync(_anybody));

        // The first start still finds a disk that refuses, the second one a disk that works.
        foreach (string start in new[] { "after a start with the disk still refusing", "after the next start" })
        {
            app.Stop();
            app.Start(signInOn: deletion != Deletion.SwitchToNoSignIn);
            Add($"{start} the app uses", await app.LoginsTheAppUsesAsync());
            if (deletion == Deletion.SwitchToNoSignIn)
                Add($"{start} a caller and a container get", await app.LoginsHandedOutAsync(_anybody));
            app.AllowTheClear(person.Account);
        }

        Assert.True(wrong.Count == 0, $"{deletion}: the account is gone, but {string.Join("; ", wrong)}");

        void Add(string what, List<string> found)
        {
            if (found.Count > 0)
                wrong.Add($"{what} {string.Join(", ", found)}");
        }
    }

    [Theory]
    [InlineData(Owner.Exists)]
    [InlineData(Owner.ExistsWithSignInOff)]
    [InlineData(Owner.NoneWithSignInOff)]
    public async Task ALoginThatMayBeUsedStaysInUseAsync(Owner owner)
    {
        await using Installation app = await Installation.CreateAsync();
        app.Start(signInOn: owner != Owner.NoneWithSignInOff);
        Person? person = owner == Owner.NoneWithSignInOff ? null : await app.PersonAsync(Deletion.EveryAccount);
        await app.SignInToAllAsync(person?.Session, person?.Caller ?? _anybody);
        // The saved mode turns sign-in off and keeps the accounts, as after a temporary mode of the environment ended.
        if (owner == Owner.ExistsWithSignInOff)
            app.Get<StateService>().UpdateAccess(access => access.Mode = AccountMode.Unauthenticated);
        app.Sent.Clear();

        string[] saved = [EpicSaved, SteamSaved, XboxSaved];
        string[][] used = [[EpicInMemory, SteamSaved, SteamSession, XboxSaved], [EpicInMemory, SteamSaved, XboxSaved]];
        foreach (bool unanswered in new[] { true, false })
        {
            app.AccountsUnanswered = unanswered;
            // The second time Steam's session is gone, because the first one ended in a new logon.
            Assert.Equal(unanswered ? used[0] : used[1], await app.LoginsTheAppUsesAsync());
            if (owner != Owner.Exists)
                Assert.Equal(saved, await app.LoginsHandedOutAsync(_anybody));
        }
        app.Stop();

        // With sign-in on this start ends without the answer, and it must not take the logins with it.
        app.AccountsUnanswered = true;
        if (Record.Exception(() => app.Start(signInOn: owner == Owner.Exists)) is null)
            Assert.Equal(saved, await app.LoginsTheAppUsesAsync());
        app.Stop();
        app.AccountsUnanswered = false;
        app.Start(signInOn: owner == Owner.Exists);

        Assert.Equal(saved, await app.LoginsTheAppUsesAsync());
        if (owner != Owner.Exists)
            Assert.Equal(saved, await app.LoginsHandedOutAsync(_anybody));
    }

    /// <summary>
    /// The sign-in stands after one of its reads of the accounts while the whole delete runs. Each read has a run of its
    /// own, until the sign-in has no further one.
    /// </summary>
    [Theory]
    [InlineData(Deletion.OneAccount)]
    [InlineData(Deletion.EveryAccount)]
    [InlineData(Deletion.SwitchToNoSignIn)]
    public async Task ASteamSignInThatOutlivesItsAccountIsRefusedAsync(Deletion deletion)
    {
        await using Installation app = await Installation.CreateAsync();
        app.Start(signInOn: true);

        var wrong = new List<string>();
        for (int read = 1; ; read++)
        {
            Person person = await app.PersonAsync(deletion);
            bool signedIn = false, over = false;
            var signIn = new SteppedRequest(async steps =>
            {
                app.HeldAtAccountReads = steps;
                signedIn = await app.SignInToSteamAsync(person.Session);
                over = true;
            });
            for (int step = 0; step < read; step++)
                await signIn.StepAsync(besideAnother: false);
            if (over)
            {
                Assert.True(read > 1, "the sign-in read no account, so the case proves nothing");
                Assert.True(signedIn && app.LoginFilesOf(person.Account).Count > 0, "a sign-in beside no delete does not work");
                break;
            }

            Task delete = Task.Run(() => app.DeleteAsync(deletion, person));
            // A delete that waits for the sign-in goes on together with it; one that does not has ended long before.
            bool deletedFirst = await Task.WhenAny(delete, Task.Delay(TimeSpan.FromSeconds(5))) == delete;
            await signIn.FinishAsync();
            await delete.WaitAsync(_limit);

            List<string> left = app.LoginFilesOf(person.Account);
            if (left.Count > 0)
                wrong.Add($"held after its account read {read}, it stored {string.Join(", ", left)}");
            if (deletedFirst && signedIn)
                wrong.Add($"held after its account read {read}, it was answered as signed in");
            await app.ResetAsync();
        }

        Assert.True(wrong.Count == 0, $"{deletion}: a Steam sign-in outlived its account: {string.Join("; ", wrong)}");
    }

    /// <summary>
    /// Steam's answer comes after the delete, whose second clear the disk refused. The sign-in was let in before the
    /// delete began, or after its first clear.
    /// </summary>
    [Theory]
    [InlineData(Deletion.OneAccount)]
    [InlineData(Deletion.EveryAccount)]
    [InlineData(Deletion.SwitchToNoSignIn)]
    public async Task ASteamSignInLetInBeforeTheDeleteStoresNothingAsync(Deletion deletion)
    {
        await using Installation app = await Installation.CreateAsync();
        app.Start(signInOn: true);

        var wrong = new List<string>();
        foreach (bool beforeTheDelete in new[] { true, false })
        {
            Person person = await app.PersonAsync(deletion);
            var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<bool>? signIn = null;
            async Task LetInAsync()
            {
                var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                app.Steam.BeforeTheAnswer = () =>
                {
                    asked.TrySetResult();
                    return answer.Task;
                };
                signIn = Task.Run(() => app.SignInToSteamAsync(person.Session));
                await asked.Task.WaitAsync(_limit);
            }
            if (beforeTheDelete)
                await LetInAsync();
            app.BeforeTheRowsGo = async () =>
            {
                if (!beforeTheDelete)
                    await LetInAsync();
                app.RefuseTheClear(person.Account);
            };

            await app.DeleteAsync(deletion, person);
            answer.TrySetResult();
            Assert.NotNull(signIn);
            bool signedIn = await signIn.WaitAsync(_limit);

            string when = beforeTheDelete ? "let in before the delete" : "let in after the first clear";
            List<string> left = app.LoginFilesOf(person.Account);
            if (left.Count > 0)
                wrong.Add($"{when}, it stored {string.Join(", ", left)}");
            if (signedIn)
                wrong.Add($"{when}, it was answered as signed in");
            app.Steam.BeforeTheAnswer = null;
            app.AllowTheClear(person.Account);
            await app.ResetAsync();
        }

        Assert.True(wrong.Count == 0, $"{deletion}: a Steam sign-in outlived its account: {string.Join("; ", wrong)}");
    }

    /// <summary>Every store of game logins lets a sign-in of a present account in and refuses one whose account is gone.</summary>
    [Fact]
    public async Task EveryStoreRefusesASignInWhoseAccountIsGoneAsync()
    {
        await using Installation app = await Installation.CreateAsync();
        app.Start(signInOn: true);
        Person person = await app.PersonAsync(Deletion.EveryAccount);
        var stores = new Dictionary<Type, Func<Task>>
        {
            [typeof(SteamAuthStorageService)] = () => app.Get<SteamAuthStorageService>().BeginIntegrationLoginAsync(person.Caller),
            [typeof(EpicAuthStorageService)] = () => app.Get<EpicAuthStorageService>().BeginIntegrationLoginAsync(person.Caller),
            [typeof(XboxAuthStorageService)] = () => app.Get<XboxAuthStorageService>().BeginIntegrationLoginAsync(person.Caller)
        };
        Assert.Equal(
            typeof(SteamAuthStorageService).Assembly.GetTypes()
                .Where(type => type is { IsAbstract: false, BaseType.IsGenericType: true }
                    && type.BaseType.GetGenericTypeDefinition() == typeof(AuthFileStorageServiceBase<,>))
                .Select(type => type.Name).Order(),
            stores.Keys.Select(type => type.Name).Order());

        foreach (Func<Task> begin in stores.Values)
            await begin();
        await app.DeleteAsync(Deletion.EveryAccount, person);
        var letIn = new List<string>();
        foreach ((Type store, Func<Task> begin) in stores)
        {
            if (await Record.ExceptionAsync(begin) is not ApiException)
                letIn.Add(store.Name);
        }

        Assert.True(letIn.Count == 0, $"a sign-in whose account is gone is let in by {string.Join(", ", letIn)}");
    }

    [Theory]
    [InlineData(SessionEnd.SignOut)]
    [InlineData(SessionEnd.Revoke)]
    [InlineData(SessionEnd.Replace)]
    [InlineData(SessionEnd.DisableAccount)]
    public async Task EndingASessionCancelsAPendingXboxSignInAsync(SessionEnd end)
    {
        await using Installation app = await Installation.CreateAsync();
        app.Start(signInOn: true);
        Person person = await app.PersonAsync(Deletion.OneAccount);
        IntegrationCaller other = await app.OtherCallerAsync(person);
        XboxStub xboxStub = new();
        app.OverrideHttp = xboxStub.HandleAsync;
        XboxCatalogMappingService xbox = app.Get<XboxCatalogMappingService>();

        XboxDeviceCodeChallenge challenge = await xbox.StartLoginAsync(person.Caller);
        await xboxStub.PendingReturned.Task.WaitAsync(_limit);

        await app.EndSessionAsync(end, person);

        await OperationRepairTests.WaitForAsync(() =>
            xbox.GetAuthStatus(person.Caller, challenge.AttemptId).LoginEnding is not null);
        Assert.True(app.Get<XboxAuthStorageService>().GetIntegrationAccess(other).CanSignIn);
        IntegrationLoginEnding ending = xbox.GetAuthStatus(person.Caller, challenge.AttemptId).LoginEnding!;
        Assert.Equal(OperationStatus.Canceled, ending.Status);

        xboxStub.Approve();
        await OperationRepairTests.WaitForAsync(() => !xbox.GetAuthStatus().LoginInProgress);

        Assert.Empty(app.LoginFilesOf(person.Account));
        Assert.False(xbox.IsAuthenticated);
        Assert.Equal(OperationStatus.Canceled, xbox.GetAuthStatus(person.Caller, challenge.AttemptId).LoginEnding!.Status);
    }

    [Theory]
    [InlineData(SessionEnd.SignOut)]
    [InlineData(SessionEnd.Revoke)]
    [InlineData(SessionEnd.Replace)]
    [InlineData(SessionEnd.DisableAccount)]
    public async Task EndingASessionCancelsAPendingSteamSignInAsync(SessionEnd end)
    {
        await using Installation app = await Installation.CreateAsync();
        app.Start(signInOn: true);
        Person person = await app.PersonAsync(Deletion.OneAccount);
        IntegrationCaller other = await app.OtherCallerAsync(person);
        TaskCompletionSource waitingForPhone = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource phoneAnswer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Steam.BeforeTheAnswerCancelable = cancellationToken =>
        {
            waitingForPhone.TrySetResult();
            // TaskCompletionSource.Task takes no token
            return phoneAnswer.Task.WaitAsync(cancellationToken);
        };
        await app.Steam.ConnectAsync();

        Task<bool> signIn = Task.Run(() => app.SignInToSteamAsync(person.Session));
        await waitingForPhone.Task.WaitAsync(_limit);

        await app.EndSessionAsync(end, person);

        bool signedIn = await signIn.WaitAsync(TimeSpan.FromSeconds(10));
        phoneAnswer.TrySetResult();
        Assert.False(signedIn);
        Assert.True(app.Steam.GetIntegrationAccess(other).CanSignIn);
        Assert.Empty(app.LoginFilesOf(person.Account));
        IntegrationLoginEnding? ending = app.Steam.GetIntegrationLoginEnding(
            person.Caller, FindLastSteamAttempt(app, person.Caller));
        Assert.NotNull(ending);
        Assert.Equal(OperationStatus.Canceled, ending.Status);
    }

    [Theory]
    [InlineData(SessionEnd.SignOut)]
    [InlineData(SessionEnd.Revoke)]
    [InlineData(SessionEnd.Replace)]
    [InlineData(SessionEnd.DisableAccount)]
    public async Task EndingASessionCancelsAPendingEpicSignInAsync(SessionEnd end)
    {
        await using Installation app = await Installation.CreateAsync();
        app.Start(signInOn: true);
        Person person = await app.PersonAsync(Deletion.OneAccount);
        IntegrationCaller other = await app.OtherCallerAsync(person);
        EpicMappingService epic = app.Get<EpicMappingService>();

        EpicLoginUrlResponse start = await epic.GetAuthorizationUrl(person.Caller);
        await app.EndSessionAsync(end, person);

        Assert.True(epic.GetIntegrationAccess(other).CanSignIn);
        IntegrationLoginEnding? ending = epic.GetAuthStatus(person.Caller, start.AttemptId).LoginEnding;
        Assert.NotNull(ending);
        Assert.Equal(OperationStatus.Canceled, ending.Status);
        Assert.Equal("errors.integration.signInCanceled", ending.StageKey);

        await Assert.ThrowsAsync<ConflictException>(() => epic.OnAuthCodeReceivedAsync("code", person.Caller, start.AttemptId));
        Assert.Empty(app.LoginFilesOf(person.Account));
        Assert.Equal(OperationStatus.Canceled, epic.GetAuthStatus(person.Caller, start.AttemptId).LoginEnding!.Status);
    }

    [Theory]
    [InlineData(Deletion.OneAccount)]
    [InlineData(Deletion.EveryAccount)]
    [InlineData(Deletion.SwitchToNoSignIn)]
    public async Task DeletingOrWipingAnAccountCancelsAPendingSteamSignInAndLetsAnotherStartAsync(Deletion deletion)
    {
        await using Installation app = await Installation.CreateAsync();
        app.Start(signInOn: true);
        Person person = await app.PersonAsync(deletion);
        TaskCompletionSource asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Steam.BeforeTheAnswer = () =>
        {
            asked.TrySetResult();
            return answer.Task;
        };
        await app.Steam.ConnectAsync();
        Task<bool> signIn = Task.Run(() => app.SignInToSteamAsync(person.Session));
        await asked.Task.WaitAsync(_limit);
        Guid attemptId = app.Steam.GetIntegrationAccess(person.Caller).AttemptId!.Value;

        await app.DeleteAsync(deletion, person);

        IntegrationCaller other = deletion == Deletion.OneAccount
            ? new IntegrationCaller(person.Deleter.AccountId, person.Deleter.Id, true, true)
            : _anybody;
        Assert.True(app.Steam.GetIntegrationAccess(other).CanSignIn);
        IntegrationLoginEnding? duringEnding = app.Steam.GetIntegrationLoginEnding(person.Caller, attemptId);
        Assert.NotNull(duringEnding);
        Assert.Equal(OperationStatus.Canceled, duringEnding.Status);
        IntegrationLogin replacement = await app.Get<SteamAuthStorageService>().BeginIntegrationLoginAsync(
            deletion == Deletion.EveryAccount ? await app.NewAdminCallerAsync() : other);
        Assert.NotEqual(attemptId, replacement.AttemptId);

        answer.TrySetResult();
        Assert.False(await signIn.WaitAsync(_limit));
        Assert.Empty(app.LoginFilesOf(person.Account));
        Assert.Equal(OperationStatus.Canceled, app.Steam.GetIntegrationLoginEnding(person.Caller, attemptId)!.Status);
    }

    [Theory]
    [InlineData(Deletion.OneAccount)]
    [InlineData(Deletion.EveryAccount)]
    [InlineData(Deletion.SwitchToNoSignIn)]
    public async Task DeletingOrWipingAnAccountCancelsAPendingXboxSignInAndLetsAnotherStartAsync(Deletion deletion)
    {
        await using Installation app = await Installation.CreateAsync();
        app.Start(signInOn: true);
        Person person = await app.PersonAsync(deletion);
        XboxStub xboxStub = new();
        app.OverrideHttp = xboxStub.HandleAsync;
        XboxCatalogMappingService xbox = app.Get<XboxCatalogMappingService>();
        XboxDeviceCodeChallenge challenge = await xbox.StartLoginAsync(person.Caller);
        await xboxStub.PendingReturned.Task.WaitAsync(_limit);

        await app.DeleteAsync(deletion, person);

        IntegrationCaller other = deletion switch
        {
            Deletion.OneAccount => new IntegrationCaller(person.Deleter.AccountId, person.Deleter.Id, true, true),
            Deletion.EveryAccount => await app.NewAdminCallerAsync(),
            _ => _anybody
        };
        Assert.True(app.Get<XboxAuthStorageService>().GetIntegrationAccess(other).CanSignIn);
        IntegrationLogin replacement = await app.Get<XboxAuthStorageService>().BeginIntegrationLoginAsync(other);
        Assert.NotEqual(challenge.AttemptId, replacement.AttemptId);

        await OperationRepairTests.WaitForAsync(() =>
            xbox.GetAuthStatus(person.Caller, challenge.AttemptId).LoginEnding is not null);
        Assert.Equal(OperationStatus.Canceled, xbox.GetAuthStatus(person.Caller, challenge.AttemptId).LoginEnding!.Status);
        await OperationRepairTests.WaitForAsync(() => !xbox.GetAuthStatus().LoginInProgress);
        xboxStub.Approve();
        Assert.Empty(app.LoginFilesOf(person.Account));
        Assert.False(xbox.IsAuthenticated);
    }

    [Theory]
    [InlineData(RowFault.Revoked)]
    [InlineData(RowFault.Expired)]
    [InlineData(RowFault.AccountDisabled)]
    [InlineData(RowFault.SessionDeleted)]
    public async Task ARowChangedBeforeSteamSaveRefusesTheLoginAsync(RowFault fault)
    {
        await using Installation app = await Installation.CreateAsync();
        app.Start(signInOn: true);
        Person person = await app.PersonAsync(Deletion.OneAccount);
        app.Steam.BeforeTheAnswer = () => app.ApplyRowFaultAsync(person, fault);
        await app.Steam.ConnectAsync();

        bool signedIn = await app.SignInToSteamAsync(person.Session);

        Assert.False(signedIn);
        Assert.Empty(app.LoginFilesOf(person.Account));
    }

    [Theory]
    [InlineData(RowFault.Revoked)]
    [InlineData(RowFault.Expired)]
    [InlineData(RowFault.AccountDisabled)]
    [InlineData(RowFault.SessionDeleted)]
    public async Task ARowChangedBeforeEpicSaveRefusesTheLoginAsync(RowFault fault)
    {
        await using Installation app = await Installation.CreateAsync();
        app.Start(signInOn: true);
        Person person = await app.PersonAsync(Deletion.OneAccount);
        bool faulted = false;
        app.OverrideHttp = async (request, cancellationToken) =>
        {
            string body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            if (!faulted && body.Contains("grant_type=authorization_code", StringComparison.Ordinal))
            {
                faulted = true;
                await app.ApplyRowFaultAsync(person, fault);
            }
            return null;
        };
        EpicMappingService epic = app.Get<EpicMappingService>();
        EpicLoginUrlResponse start = await epic.GetAuthorizationUrl(person.Caller);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            epic.OnAuthCodeReceivedAsync("code", person.Caller, start.AttemptId));

        Assert.True(faulted);
        Assert.Empty(app.LoginFilesOf(person.Account));
        IntegrationLoginEnding? ending = epic.GetAuthStatus(person.Caller, start.AttemptId).LoginEnding;
        Assert.NotNull(ending);
        Assert.Equal(OperationStatus.Canceled, ending.Status);
    }

    [Theory]
    [InlineData(RowFault.Revoked)]
    [InlineData(RowFault.Expired)]
    [InlineData(RowFault.AccountDisabled)]
    [InlineData(RowFault.SessionDeleted)]
    public async Task ARowChangedBeforeXboxSaveRefusesTheLoginAsync(RowFault fault)
    {
        await using Installation app = await Installation.CreateAsync();
        app.Start(signInOn: true);
        Person person = await app.PersonAsync(Deletion.OneAccount);
        XboxStub xboxStub = new() { Approved = true };
        bool faulted = false;
        app.OverrideHttp = async (request, cancellationToken) =>
        {
            if (!faulted && request.RequestUri!.ToString() == XboxAuthConstants.XstsAuthUrl)
            {
                faulted = true;
                await app.ApplyRowFaultAsync(person, fault);
            }
            return await xboxStub.HandleAsync(request, cancellationToken);
        };
        XboxCatalogMappingService xbox = app.Get<XboxCatalogMappingService>();
        XboxDeviceCodeChallenge challenge = await xbox.StartLoginAsync(person.Caller);

        await OperationRepairTests.WaitForAsync(() =>
            xbox.GetAuthStatus(person.Caller, challenge.AttemptId).LoginEnding is not null && !xbox.GetAuthStatus().LoginInProgress);

        Assert.True(faulted);
        Assert.Empty(app.LoginFilesOf(person.Account));
        Assert.False(xbox.IsAuthenticated);
        Assert.Equal(OperationStatus.Canceled, xbox.GetAuthStatus(person.Caller, challenge.AttemptId).LoginEnding!.Status);
    }

    [Fact]
    public async Task EndingAnotherSessionOfTheSameAccountLeavesPendingSignInsRunningAsync()
    {
        await using Installation app = await Installation.CreateAsync();
        app.Start(signInOn: true);
        Person person = await app.PersonAsync(Deletion.OneAccount);
        UserSession otherSession = await app.AdditionalSessionAsync(person.Account);
        XboxStub xboxStub = new();
        app.OverrideHttp = xboxStub.HandleAsync;
        XboxCatalogMappingService xbox = app.Get<XboxCatalogMappingService>();
        EpicMappingService epic = app.Get<EpicMappingService>();

        XboxDeviceCodeChallenge xboxStart = await xbox.StartLoginAsync(person.Caller);
        await xboxStub.PendingReturned.Task.WaitAsync(_limit);
        await app.RevokeSessionAsync(otherSession.Id, signedOut: true, replaced: false);
        xboxStub.Approve();
        await OperationRepairTests.WaitForAsync(() => xbox.IsAuthenticated);
        Assert.Equal(OperationStatus.Completed, xbox.GetAuthStatus(person.Caller, xboxStart.AttemptId).LoginEnding!.Status);

        app.OverrideHttp = null;
        EpicLoginUrlResponse epicStart = await epic.GetAuthorizationUrl(person.Caller);
        await app.RevokeSessionAsync(otherSession.Id, signedOut: true, replaced: false);
        await epic.OnAuthCodeReceivedAsync("code", person.Caller, epicStart.AttemptId);
        await OperationRepairTests.WaitForAsync(() => DepotImportTests.Get<IntegrationLogin?>(epic, "_processingLogin") is null);
        Assert.True(epic.IsAuthenticated);

        TaskCompletionSource waitingForPhone = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource phoneAnswer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Steam.BeforeTheAnswerCancelable = cancellationToken =>
        {
            waitingForPhone.TrySetResult();
            // TaskCompletionSource.Task takes no token
            return phoneAnswer.Task.WaitAsync(cancellationToken);
        };
        await app.Steam.ConnectAsync();
        Task<bool> steamSignIn = Task.Run(() => app.SignInToSteamAsync(person.Session));
        await waitingForPhone.Task.WaitAsync(_limit);
        await app.RevokeSessionAsync(otherSession.Id, signedOut: true, replaced: false);
        phoneAnswer.TrySetResult();
        Assert.True(await steamSignIn.WaitAsync(_limit));
    }

    [Fact]
    public async Task ChangingPasswordInTheSameSessionLeavesPendingSignInRunningAsync()
    {
        await using Installation app = await Installation.CreateAsync();
        app.Start(signInOn: true);
        Person person = await app.PersonAsync(Deletion.OneAccount);
        await app.SetPasswordAsync(person.Account, "OldPassword!1");
        UserSession otherSession = await app.AdditionalSessionAsync(person.Account);
        XboxStub xboxStub = new();
        app.OverrideHttp = xboxStub.HandleAsync;
        XboxCatalogMappingService xbox = app.Get<XboxCatalogMappingService>();
        XboxDeviceCodeChallenge start = await xbox.StartLoginAsync(person.Caller);
        await xboxStub.PendingReturned.Task.WaitAsync(_limit);

        await app.ChangePasswordAsync(person.Session, "OldPassword!1", "NewPassword!2");

        Assert.True((await app.SessionRowAsync(otherSession.Id))!.IsRevoked);
        Assert.False((await app.SessionRowAsync(person.Session.Id))!.IsRevoked);
        Assert.Null(xbox.GetAuthStatus(person.Caller, start.AttemptId).LoginEnding);
        xboxStub.Approve();
        await OperationRepairTests.WaitForAsync(() => xbox.IsAuthenticated);
        Assert.Equal(OperationStatus.Completed, xbox.GetAuthStatus(person.Caller, start.AttemptId).LoginEnding!.Status);
    }

    [Fact]
    public async Task SignInWithAuthenticationOffIsNotTouchedBySessionRevokeAsync()
    {
        await using Installation app = await Installation.CreateAsync();
        app.Start(signInOn: false);
        UserAccount strayAccount = SignInModeScene.Account(Guid.NewGuid(), "stray", SessionType.Admin, mainAdmin: false);
        UserSession straySession = await app.CreateSessionForAccountAsync(strayAccount);
        XboxStub xboxStub = new();
        app.OverrideHttp = xboxStub.HandleAsync;
        XboxCatalogMappingService xbox = app.Get<XboxCatalogMappingService>();
        XboxDeviceCodeChallenge start = await xbox.StartLoginAsync(_anybody);
        await xboxStub.PendingReturned.Task.WaitAsync(_limit);

        await app.RevokeSessionAsync(straySession.Id, signedOut: true, replaced: false);

        Assert.Null(xbox.GetAuthStatus(_anybody, start.AttemptId).LoginEnding);
        xboxStub.Approve();
        await OperationRepairTests.WaitForAsync(() => xbox.IsAuthenticated);
        Assert.Equal(OperationStatus.Completed, xbox.GetAuthStatus(_anybody, start.AttemptId).LoginEnding!.Status);
    }

    [Fact]
    public async Task RevokingASessionOrDisablingAnAccountKeepsSavedGameLoginsAsync()
    {
        await using Installation app = await Installation.CreateAsync();
        app.Start(signInOn: true);
        Person person = await app.PersonAsync(Deletion.OneAccount);
        await app.SignInToAllAsync(person.Session, person.Caller);
        int filesBefore = app.LoginFilesOf(person.Account).Count;
        Assert.True(filesBefore >= 3);

        await app.RevokeSessionAsync(person.Session.Id, signedOut: true, replaced: false);
        await app.DisableAccountAsync(person);

        Assert.Equal(filesBefore, app.LoginFilesOf(person.Account).Count);
        Assert.True(app.Get<EpicMappingService>().IsAuthenticated);
        Assert.True(app.Get<XboxAuthStorageService>().HasSavedCredentials());
        Assert.False(string.IsNullOrEmpty(app.Get<SteamAuthStorageService>().GetAuthData().RefreshToken));
    }

    private static Guid FindLastSteamAttempt(Installation app, IntegrationCaller caller)
    {
        var endings = (System.Collections.IDictionary)typeof(AuthFileStorageServiceBase<SteamAuthData, PersistedSteamAuthData>)
            .GetField("_loginEndings", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(app.Get<SteamAuthStorageService>())!;
        return endings.Keys.Cast<Guid>()
            .Single(id => app.Steam.GetIntegrationLoginEnding(caller, id) is not null);
    }

    private sealed class XboxStub
    {
        private readonly TaskCompletionSource _pendingReturned = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _approved;

        public bool Approved
        {
            get => Volatile.Read(ref _approved) == 1;
            init => _approved = value ? 1 : 0;
        }

        public TaskCompletionSource PendingReturned => _pendingReturned;

        public void Approve() => Volatile.Write(ref _approved, 1);

        public Task<HttpResponseMessage?> HandleAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri!.ToString();
            if (url == XboxAuthConstants.DeviceCodeUrl)
            {
                return Task.FromResult<HttpResponseMessage?>(StubHttpMessageHandler.JsonResponse(
                    """{"user_code":"ABCD-EFGH","device_code":"DEV","verification_uri":"https://microsoft.com/link","interval":1,"expires_in":900}"""));
            }
            if (url == XboxAuthConstants.TokenUrl)
            {
                if (!Approved)
                {
                    _pendingReturned.TrySetResult();
                    return Task.FromResult<HttpResponseMessage?>(StubHttpMessageHandler.JsonResponse("""{"error":"authorization_pending"}"""));
                }
                return Task.FromResult<HttpResponseMessage?>(StubHttpMessageHandler.JsonResponse(
                    $$"""{"access_token":"xbox-access","refresh_token":"{{XboxSaved}}"}"""));
            }
            if (url is XboxAuthConstants.UserAuthUrl or XboxAuthConstants.DeviceAuthUrl)
            {
                return Task.FromResult<HttpResponseMessage?>(StubHttpMessageHandler.JsonResponse("""{"Token":"xbl-token"}"""));
            }
            if (url == XboxAuthConstants.XstsAuthUrl)
            {
                return Task.FromResult<HttpResponseMessage?>(StubHttpMessageHandler.JsonResponse(
                    """{"Token":"xsts-token","DisplayClaims":{"xui":[{"uhs":"uhs","xid":"xuid"}]}}"""));
            }
            if (url.StartsWith(XboxAuthConstants.ProfileBaseUrl, StringComparison.Ordinal))
            {
                return Task.FromResult<HttpResponseMessage?>(StubHttpMessageHandler.JsonResponse(
                    """{"profileUsers":[{"settings":[{"id":"Gamertag","value":"Test Gamer"}]}]}"""));
            }
            if (url.StartsWith(XboxAuthConstants.TitleHubBaseUrl, StringComparison.Ordinal))
            {
                return Task.FromResult<HttpResponseMessage?>(StubHttpMessageHandler.JsonResponse("""{"titles":[]}"""));
            }
            return Task.FromResult<HttpResponseMessage?>(null);
        }
    }

    /// <summary>The account that signs in to the games, and the session of whoever deletes it.</summary>
    private sealed record Person(Guid Account, UserSession Session, IntegrationCaller Caller, UserSession Deleter);

    /// <summary>An installation whose app can be stopped and started again on the same data folder and database.</summary>
    private sealed class Installation : IAsyncDisposable
    {
        private readonly TestDatabase _database;
        private readonly string _connection;
        private readonly string _root = Path.Combine(Path.GetTempPath(), $"lm-deleted-account-login-{Guid.NewGuid():N}");
        private readonly AsyncLocal<SteppedRequest?> _held = new();
        private readonly RecordingCommandInterceptor _commands;
        private readonly CleanupCommandGate _steps;
        private EndpointAuthorizationHost? _host;
        private StopsOfTheApp? _stops;

        private Installation(TestDatabase database, string connection)
        {
            _database = database;
            _connection = connection;
            _commands = new RecordingCommandInterceptor
            {
                OnExecuting = command =>
                {
                    if (AccountsUnanswered && command.CommandText.Contains("\"UserAccounts\"", StringComparison.Ordinal))
                        throw GuestRightsFollowTheSettingsTests.Lost();
                }
            };
            _steps = new CleanupCommandGate
            {
                ReaderStarting = (command, _) => RowsGoAsync(command.CommandText),
                NonQueryStarting = (command, _) => RowsGoAsync(command.CommandText),
                ReaderFinished = (command, _) => _held.Value is { } request
                    && command.CommandText.Contains("FROM \"UserAccounts\"", StringComparison.Ordinal)
                        ? request.StopAsync()
                        : Task.CompletedTask
            };
        }

        /// <summary>Every login that left in a web request or in a logon to Steam, in the order they left.</summary>
        public ConcurrentQueue<string> Sent { get; } = [];

        /// <summary>While set, the database fails every command about the accounts.</summary>
        public bool AccountsUnanswered { get; set; }

        /// <summary>Runs once, right before the next delete of account rows is sent.</summary>
        public Func<Task>? BeforeTheRowsGo { get; set; }

        /// <summary>Answers outbound HTTP requests before the default stub when it returns a response.</summary>
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage?>>? OverrideHttp { get; set; }

        /// <summary>Stops the request that sets this after each of its own reads of the accounts.</summary>
        public SteppedRequest HeldAtAccountReads { set => _held.Value = value; }

        public SteamWithoutANetwork Steam => (SteamWithoutANetwork)Get<SteamKit2Service>();

        public static async Task<Installation> CreateAsync()
        {
            TestDatabase database = await TestDatabase.CreateAsync();
            await using var context = new AppDbContext(database.ScratchOptions());
            var app = new Installation(database, context.Database.GetConnectionString()!);
            await context.Database.MigrateAsync();
            return app;
        }

        public void Start(bool signInOn)
        {
            Sent.Clear();
            var stops = new StopsOfTheApp();
            _host = new EndpointAuthorizationHost(
                authenticationEnabled: signInOn,
                databaseConnection: _connection,
                temporaryRoot: _root,
                keepTemporaryRoot: true,
                testServices: services =>
                {
                    services.ConfigureAll<HttpClientFactoryOptions>(options => options.HttpMessageHandlerBuilderActions.Add(
                        client => client.PrimaryHandler = new StubHttpMessageHandler(AnswerAsync)));
                    // One retry at once in place of the shipped three, which wait for seconds.
                    services.ConfigureDbContext<AppDbContext>(options => options
                        .UseNpgsql(npgsql => npgsql.EnableRetryOnFailure(1, TimeSpan.FromMilliseconds(1), null))
                        .AddInterceptors(_commands, _steps));
                    services.AddSingleton<SteamKit2Service>(app => ActivatorUtilities.CreateInstance<SteamWithoutANetwork>(app));
                    services.AddHostedService(_ => stops);
                });
            _stops = stops;
            Steam.LoginUsed = Sent.Enqueue;
        }

        public void Stop()
        {
            if (_host is null)
                return;
            _host.Dispose();
            _host = null;
            _stops!.WaitForBoth();
        }

        public T Get<T>() where T : notnull => _host!.Application.Services.GetRequiredService<T>();

        /// <summary>
        /// The main administrator, signed in. For the delete of one account the person is a second administrator, because
        /// the main one's account cannot be deleted by itself.
        /// </summary>
        public async Task<Person> PersonAsync(Deletion deletion)
        {
            UserSession owner = await SignedInAsync(SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true));
            if (deletion != Deletion.OneAccount)
                return new Person(owner.AccountId!.Value, owner, new IntegrationCaller(owner.AccountId, owner.Id, true, true), owner);
            UserSession second = await SignedInAsync(SignInModeScene.Account(Guid.NewGuid(), "second", SessionType.Admin, mainAdmin: false));
            return new Person(second.AccountId!.Value, second, new IntegrationCaller(second.AccountId, second.Id, true), owner);
        }

        private async Task<UserSession> SignedInAsync(UserAccount account)
        {
            await using (AppDbContext context = await Get<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
            {
                context.UserAccounts.Add(account);
                await context.SaveChangesAsync();
            }
            using IServiceScope scope = _host!.Application.Services.CreateScope();
            return (await scope.ServiceProvider.GetRequiredService<SessionService>()
                .CreateAccountSessionAsync(new DefaultHttpContext(), account)).Session;
        }

        public Task<UserSession> CreateSessionForAccountAsync(UserAccount account) => SignedInAsync(account);

        public async Task<UserSession> AdditionalSessionAsync(Guid accountId)
        {
            await using AppDbContext context = await Get<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
            UserAccount account = await context.UserAccounts.SingleAsync(a => a.Id == accountId);
            using IServiceScope scope = _host!.Application.Services.CreateScope();
            return (await scope.ServiceProvider.GetRequiredService<SessionService>()
                .CreateAccountSessionAsync(new DefaultHttpContext(), account)).Session;
        }

        public async Task<IntegrationCaller> OtherCallerAsync(Person person)
        {
            UserSession other = await SignedInAsync(SignInModeScene.Account(Guid.NewGuid(), $"other-{Guid.NewGuid():N}", SessionType.Admin, mainAdmin: false));
            return new IntegrationCaller(other.AccountId, other.Id, true);
        }

        public async Task<IntegrationCaller> NewAdminCallerAsync()
        {
            UserSession created = await SignedInAsync(SignInModeScene.Account(Guid.NewGuid(), $"fresh-{Guid.NewGuid():N}", SessionType.Admin, mainAdmin: true));
            return new IntegrationCaller(created.AccountId, created.Id, true, true);
        }

        public async Task RevokeSessionAsync(Guid sessionId, bool signedOut, bool replaced)
        {
            using IServiceScope scope = _host!.Application.Services.CreateScope();
            Assert.True(await scope.ServiceProvider.GetRequiredService<SessionService>()
                .RevokeSessionAsync(sessionId, signedOut, replaced));
        }

        public async Task DisableAccountAsync(Person person)
        {
            using IServiceScope scope = _host!.Application.Services.CreateScope();
            ActionResult? answer = (await Controller<AccountsController>(scope, person.Deleter)
                .SetDisabledAsync(person.Account, new SetAccountDisabledRequest { Disabled = true })).Result;
            Assert.True(answer is OkObjectResult, $"disabling was answered {FullDiskDeleteRoutesTests.Describe(answer)}");
        }

        public async Task EndSessionAsync(SessionEnd end, Person person)
        {
            switch (end)
            {
                case SessionEnd.SignOut:
                    await RevokeSessionAsync(person.Session.Id, signedOut: true, replaced: false);
                    break;
                case SessionEnd.Revoke:
                    await RevokeSessionAsync(person.Session.Id, signedOut: false, replaced: false);
                    break;
                case SessionEnd.Replace:
                    await RevokeSessionAsync(person.Session.Id, signedOut: false, replaced: true);
                    break;
                case SessionEnd.DisableAccount:
                    await DisableAccountAsync(person);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(end), end, null);
            }
        }

        public async Task ApplyRowFaultAsync(Person person, RowFault fault)
        {
            await using AppDbContext context = await Get<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
            switch (fault)
            {
                case RowFault.Revoked:
                    await context.UserSessions.Where(s => s.Id == person.Session.Id)
                        .ExecuteUpdateAsync(s => s.SetProperty(row => row.IsRevoked, true));
                    break;
                case RowFault.Expired:
                    await context.UserSessions.Where(s => s.Id == person.Session.Id)
                        .ExecuteUpdateAsync(s => s.SetProperty(row => row.ExpiresAtUtc, DateTime.UtcNow.AddMinutes(-5)));
                    break;
                case RowFault.AccountDisabled:
                    await context.UserAccounts.Where(a => a.Id == person.Account)
                        .ExecuteUpdateAsync(a => a.SetProperty(row => row.IsDisabled, true));
                    break;
                case RowFault.SessionDeleted:
                    await context.UserSessions.Where(s => s.Id == person.Session.Id).ExecuteDeleteAsync();
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(fault), fault, null);
            }
        }

        public async Task SetPasswordAsync(Guid accountId, string password)
        {
            await using AppDbContext context = await Get<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
            UserAccount account = await context.UserAccounts.SingleAsync(a => a.Id == accountId);
            PasswordHasher<UserAccount> hasher = new();
            account.PasswordHash = hasher.HashPassword(account, password);
            await context.SaveChangesAsync();
        }

        public async Task ChangePasswordAsync(UserSession session, string currentPassword, string newPassword)
        {
            using IServiceScope scope = _host!.Application.Services.CreateScope();
            ActionResult? answer = (await Controller<AuthController>(scope, session).ChangePasswordAsync(
                new ChangePasswordRequest { CurrentPassword = currentPassword, NewPassword = newPassword })).Result;
            Assert.True(answer is OkObjectResult, $"changing password was answered {FullDiskDeleteRoutesTests.Describe(answer)}");
        }

        public async Task<UserSession?> SessionRowAsync(Guid sessionId)
        {
            await using AppDbContext context = await Get<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
            return await context.UserSessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId);
        }

        public async Task DeleteAsync(Deletion deletion, Person person)
        {
            using IServiceScope scope = _host!.Application.Services.CreateScope();
            ActionResult? answer = deletion switch
            {
                Deletion.OneAccount => (await Controller<AccountsController>(scope, person.Deleter).DeleteAccountAsync(person.Account)).Result,
                Deletion.EveryAccount => (await Controller<AccountsController>(scope, person.Deleter).WipeAccountsAsync()).Result,
                _ => (await Controller<AccessController>(scope, person.Deleter).SetUpAsync(
                    UnauthenticatedModeWipesAccountsTests.ConfirmingAccountWipe(new AccessSetupRequest
                    {
                        Mode = AccountMode.Unauthenticated,
                        AcknowledgeUnauthenticated = true,
                        ApiKey = Get<ApiKeyService>().GetApiKey()
                    }, accountCount: 1))).Result
            };
            Assert.True(answer is OkObjectResult, $"the delete was answered {FullDiskDeleteRoutesTests.Describe(answer)}");
            await using AppDbContext context = await Get<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
            Assert.False(await context.UserAccounts.AnyAsync(account => account.Id == person.Account), "the account is still there");
        }

        private static T Controller<T>(IServiceScope scope, UserSession? session) where T : ControllerBase
        {
            T controller = ActivatorUtilities.CreateInstance<T>(scope.ServiceProvider);
            var request = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            if (session is not null)
                request.Items["Session"] = session;
            controller.ControllerContext = new ControllerContext { HttpContext = request };
            return controller;
        }

        /// <summary>The Steam sign-in route, from after the session check on. True when it answers as signed in.</summary>
        public async Task<bool> SignInToSteamAsync(UserSession? session)
        {
            await Steam.ConnectAsync();
            using IServiceScope scope = _host!.Application.Services.CreateScope();
            try
            {
                return await Controller<SteamAuthController>(scope, session).LoginAsync(
                    new SteamLoginRequest { Username = "steam-user", Password = "password", AllowMobileConfirmation = false },
                    CancellationToken.None) is OkObjectResult;
            }
            catch (ApiException)
            {
                return false;
            }
        }

        /// <summary>Signs in to all three: Steam with its session logged on, and Epic with its token in memory.</summary>
        public async Task SignInToAllAsync(UserSession? session, IntegrationCaller caller)
        {
            Assert.True(await SignInToSteamAsync(session), "the Steam sign-in was refused");
            XboxAuthStorageService xbox = Get<XboxAuthStorageService>();
            Assert.True(xbox.CompleteIntegrationLogin(await xbox.BeginIntegrationLoginAsync(caller), new XboxAuthData
            {
                OwnerAccountId = caller.AccountId,
                RefreshToken = XboxSaved,
                DeviceKeyPkcs8 = "device-key"
            }));
            EpicMappingService epic = Get<EpicMappingService>();
            await epic.OnAuthCodeReceivedAsync("code", caller, (await epic.GetAuthorizationUrl(caller)).AttemptId);
            await OperationRepairTests.WaitForAsync(() => DepotImportTests.Get<IntegrationLogin?>(epic, "_processingLogin") is null);
        }

        /// <summary>
        /// Runs what the app does with the logins by itself, and returns those that left it since the start or the last call.
        /// </summary>
        public async Task<List<string>> LoginsTheAppUsesAsync()
        {
            EpicMappingService epic = Get<EpicMappingService>();
            // The runs end in an error, because every server answers that it is busy.
            await Record.ExceptionAsync(() => (Task)DepotImportTests.Invoke(epic, "ExecuteWorkAsync", CancellationToken.None)!);
            await Record.ExceptionAsync(() => epic.RefreshImagesAsync());
            await Record.ExceptionAsync(() => Get<XboxCatalogMappingService>().RefreshNowAsync());
            await Steam.WorkByItselfAsync();
            List<string> used = [.. Sent.Distinct().Order(StringComparer.Ordinal)];
            Sent.Clear();
            return used;
        }

        /// <summary>The logins the stores give for the request of <paramref name="caller"/>, as for a prefill container.</summary>
        public async Task<List<string>> LoginsHandedOutAsync(IntegrationCaller caller)
        {
            var given = new List<string>();
            await AddAsync(Get<EpicAuthStorageService>(), login => login.RefreshToken);
            await AddAsync(Get<SteamAuthStorageService>(), login => login.RefreshToken);
            await AddAsync(Get<XboxAuthStorageService>(), login => login.RefreshToken);
            return given;

            async Task AddAsync<TLogin, TStored>(AuthFileStorageServiceBase<TLogin, TStored> store, Func<TLogin, string?> token)
                where TLogin : class, new()
                where TStored : class, new()
            {
                try
                {
                    await using IntegrationLease lease = await store.AcquireIntegrationLoginAsync(caller);
                    if (token(store.GetIntegrationLogin(lease)) is { Length: > 0 } login)
                        given.Add(login);
                }
                catch (ApiException)
                {
                    // Refused, so nothing is handed out.
                }
            }
        }

        private string[] Folders =>
        [
            Get<SteamAuthStorageService>().GetAuthDirectory(),
            Get<EpicAuthStorageService>().GetAuthDirectory(),
            Get<XboxAuthStorageService>().GetAuthDirectory()
        ];

        /// <summary>The files that hold a login of the account. Every stored login is encrypted, with this mark in front.</summary>
        public List<string> LoginFilesOf(Guid account)
            => [.. Folders.SelectMany(folder => Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                .Where(file => File.ReadAllText(file) is { } text
                    && text.Contains(account.ToString(), StringComparison.OrdinalIgnoreCase)
                    && text.Contains("\"ENC2:", StringComparison.Ordinal))
                .Select(file => Path.GetRelativePath(Path.GetDirectoryName(folder)!, file)))];

        // A folder in the place of a file that the clear deletes, one for the clear of every account and one for a single
        // account's. The clear fails on it, on each system and for each user, and a save of a login does not touch it.
        private IEnumerable<string> Blocks(Guid account)
            => (_blocked ??= Folders).SelectMany(folder => new[]
            {
                Path.Combine(folder, "credentials.json.damaged"),
                Path.Combine(folder, $"{account:N}.replaced")
            });

        private string[]? _blocked;

        public void RefuseTheClear(Guid account)
        {
            foreach (string block in Blocks(account))
                Directory.CreateDirectory(block);
        }

        public void AllowTheClear(Guid account)
        {
            foreach (string block in Blocks(account).Where(Directory.Exists))
                Directory.Delete(block);
        }

        /// <summary>The installation without accounts, sessions and logins again, with sign-in on.</summary>
        public async Task ResetAsync()
        {
            BeforeTheRowsGo = null;
            await using (AppDbContext context = await Get<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
            {
                await context.UserSessions.ExecuteDeleteAsync();
                await context.UserAccounts.ExecuteDeleteAsync();
            }
            await AccessService.ClearGameLoginsAsync(_host!.Application.Services, accountIds: null, CancellationToken.None);
            Get<StateService>().UpdateAccess(access =>
            {
                access.Mode = AccountMode.ApiKeyPassword;
                access.SetupVersion = AccessSettings.RequiredSetupVersion;
            });
            SignInModeScene.ResetSharedSession();
        }

        private Task RowsGoAsync(string command)
        {
            if (BeforeTheRowsGo is not { } step || !command.Contains("DELETE FROM \"UserAccounts\"", StringComparison.Ordinal))
                return Task.CompletedTask;
            BeforeTheRowsGo = null;
            return step();
        }

        // Epic takes the code of a sign-in. Every other request is answered as by a busy server, which ends no login.
        private async Task<HttpResponseMessage> AnswerAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (OverrideHttp is { } custom && await custom(request, cancellationToken) is { } response)
                return response;
            string body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            if (body.Contains("grant_type=authorization_code", StringComparison.Ordinal))
            {
                return StubHttpMessageHandler.JsonResponse(
                    $$"""{"access_token":"{{EpicInMemory}}","refresh_token":"{{EpicSaved}}","expires_at":"{{DateTime.UtcNow.AddHours(1):O}}","refresh_expires":28800,"expires_in":3600,"displayName":"epic-user","account_id":"epic-account"}""");
            }
            if (body.Contains("refresh_token=", StringComparison.Ordinal))
                Sent.Enqueue(StubHttpMessageHandler.SentRefreshToken(body));
            if (request.Headers.Authorization is { Scheme: "Bearer" or "bearer", Parameter: { } token })
                Sent.Enqueue(token);
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        }

        public async ValueTask DisposeAsync()
        {
            Stop();
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
            await HistoryImportSource.DropSourceAsync(_connection);
            await _database.DisposeAsync();
        }
    }

    /// <summary>
    /// Tells when the app has ended both of its stops. The disposal of the host stops it, and so does the app's own
    /// app.Run() at the same time. Each stop writes into data/operations, and the disposal waits only for its own.
    /// </summary>
    internal sealed class StopsOfTheApp : IHostedLifecycleService
    {
        private readonly TaskCompletionSource _bothEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _started;
        private int _ended;

        /// <summary>Called after the host is disposed, before its folder is deleted. An app that never started has no stop.</summary>
        public void WaitForBoth()
        {
            if (_started)
                Assert.True(_bothEnded.Task.Wait(_limit), "the app did not end its own stop");
        }

        public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StartedAsync(CancellationToken cancellationToken)
        {
            _started = true;
            return Task.CompletedTask;
        }

        public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        // Called at the end of each stop, after every service of the app has stopped.
        public Task StoppedAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _ended) == 2)
                _bothEnded.TrySetResult();
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// The app's Steam service on a client that is connected to nothing. It takes every password, and it tells which
    /// saved login a logon carries.
    /// </summary>
    private sealed class SteamWithoutANetwork(
        ILogger<SteamKit2Service> logger,
        IServiceScopeFactory scopes,
        SteamService steamService,
        PicsDataService depotMap,
        StateService stateService,
        IHttpClientFactory httpClients,
        ISignalRNotificationService notifications,
        SteamWebApiService steamWebApiService,
        SteamAuthStorageService steamAuthRepository,
        IUnifiedOperationTracker operationTracker,
        PrefillCacheService prefillCache)
        : SteamKit2Service(logger, scopes, steamService, depotMap, stateService, httpClients,
            notifications, steamWebApiService, steamAuthRepository, operationTracker, prefillCache), IDebugNetworkListener
    {
        private readonly SteamAuthStorageService _store = steamAuthRepository;
        private readonly TaskCompletionSource _begun = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile TaskCompletionSource? _asked;

        /// <summary>Told each login the service uses by itself.</summary>
        public Action<string>? LoginUsed { get; set; }

        /// <summary>Awaited before Steam takes the password.</summary>
        public Func<Task>? BeforeTheAnswer { get; set; }

        /// <summary>Awaited before Steam takes the password, observing the sign-in's cancellation token.</summary>
        public Func<CancellationToken, Task>? BeforeTheAnswerCancelable { get; set; }

        protected override async Task InitializeAsync(CancellationToken cancellationToken)
        {
            await base.InitializeAsync(cancellationToken);
            Connect();
            _begun.TrySetResult();
        }

        /// <summary>Gives the service a new client once its own start has made one.</summary>
        public async Task<SteamClient> ConnectAsync()
        {
            await _begun.Task.WaitAsync(_limit);
            return Connect();
        }

        private SteamClient Connect()
        {
            SteamClient client = SteamSignInRefusalTests.AttachConnectedClient(this);
            client.DebugNetworkListener = this;
            DepotImportTests.Set(this, "_steamUser", client.GetHandler<SteamUser>()!);
            DepotImportTests.Set(this, "_steamApps", client.GetHandler<SteamApps>()!);
            // The client belongs to the login that is stored now, and a sign-in keeps it too.
            DepotImportTests.Set(this, "_sessionAuthVersion", _store.IntegrationVersion);
            DepotImportTests.Set(this, "_initialized", false);
            return client;
        }

        /// <summary>Looks for new depots twice: in the session that is there now, and with the next logon.</summary>
        public async Task WorkByItselfAsync()
        {
            await _begun.Task.WaitAsync(_limit);
            await CheckForDepotsAsync(DepotImportTests.Get<SteamClient>(this, "_steamClient"));
            await CheckForDepotsAsync(await ConnectAsync());
        }

        /// <summary>The check for new depots, until it sends a logon or asks Steam in the present session.</summary>
        private async Task CheckForDepotsAsync(SteamClient client)
        {
            var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _asked = asked;
            using var ended = new CancellationTokenSource();
            Task check = Task.Run(() => CheckChangesAsync(1, ended.Token));
            DateTime until = DateTime.UtcNow.Add(_limit);
            // A session that is dropped here gets a new client or a new connection, which would go to the real Steam, so
            // the check ends then.
            while (!asked.Task.IsCompleted && !check.IsCompleted && DateTime.UtcNow < until && client.IsConnected
                && ReferenceEquals(client, DepotImportTests.Get<SteamClient>(this, "_steamClient")))
            {
                await Task.Delay(10);
            }
            await ended.CancelAsync();
            await Record.ExceptionAsync(() => check);
            _asked = null;
        }

        internal override async Task<CredentialsAuthPollOutcome> PollCredentialsAuthAsync(
            string username, string password, string? twoFactorCode, string? emailCode,
            bool allowMobileConfirmation, CancellationToken cancellationToken)
        {
            if (BeforeTheAnswerCancelable is { } cancelable)
                await cancelable(cancellationToken);
            if (BeforeTheAnswer is { } step)
                await step();
            return new CredentialsAuthPollOutcome { Success = true, AccountName = username, RefreshToken = SteamSaved };
        }

        public void OnIncomingNetworkMessage(EMsg msgType, byte[] message)
        {
        }

        public void OnOutgoingNetworkMessage(EMsg msgType, byte[] message)
        {
            if (_asked is { } byItself)
            {
                // Only the logon of a sign-in is taken, so the present session is always one of a person's login.
                string? login = msgType switch
                {
                    EMsg.ClientLogon => new ClientMsgProtobuf<CMsgClientLogon>(new PacketClientMsgProtobuf(msgType, message)).Body.access_token,
                    EMsg.ClientPICSChangesSinceRequest => SteamSession,
                    _ => null
                };
                if (login is null)
                    return;
                if (login.Length > 0)
                    LoginUsed?.Invoke(login);
                byItself.TrySetResult();
                return;
            }
            if (msgType != EMsg.ClientLogon)
                return;
            SteamClient client = DepotImportTests.Get<SteamClient>(this, "_steamClient");
            DepotImportTests.Set(client, "<SteamID>k__BackingField", new SteamID(1, EUniverse.Public, EAccountType.Individual));
            DepotImportTests.Set(this, "_isLoggedOn", true);
            DepotImportTests.Get<TaskCompletionSource>(this, "_loggedOnTcs").TrySetResult();
        }
    }
}
