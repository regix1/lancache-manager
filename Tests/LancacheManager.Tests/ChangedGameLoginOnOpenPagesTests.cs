using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.EpicMapping;
using LancacheManager.Core.Services.Xbox;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// The Epic and Xbox cards of the Integrations page draw the status answer the page read last. An open page
/// reads it again only when an event arrives that the page listens to, so every change of a sign-in has to be
/// announced once the new status can be read. The status itself has to follow the stored login: an account's
/// login that is deleted with the account is no longer signed in.
/// </summary>
// Ending sessions touches the process-wide shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class ChangedGameLoginOnOpenPagesTests
{
    private const string Epic = "Epic";
    private const string Xbox = "Xbox";
    private const string SignOut = "a sign-out";
    private const string AccountDelete = "the delete of the account that signed in";
    private const string EveryAccountDelete = "the delete of every account";
    private const string AcceptedAtStart = "a start that signs in with the saved login";
    private const string RefusedAtStart = "a start whose saved login is refused";
    private const string RefusedAtPrefillStart = "a prefill start whose saved login is refused";
    private const string RefusedAtBannerRefresh = "a banner refresh whose saved login is refused";

    // The sign-out of Epic is covered by SavedSettingAnnouncementTests.
    [Theory]
    [InlineData(Xbox, SignOut)]
    [InlineData(Epic, AccountDelete)]
    [InlineData(Xbox, AccountDelete)]
    [InlineData(Epic, AcceptedAtStart)]
    [InlineData(Xbox, AcceptedAtStart)]
    [InlineData(Epic, RefusedAtStart)]
    [InlineData(Xbox, RefusedAtStart)]
    [InlineData(Epic, RefusedAtPrefillStart)]
    [InlineData(Epic, RefusedAtBannerRefresh)]
    public async Task AnotherOpenPageShowsTheStatusAfterTheSignInChangedAsync(string store, string change)
    {
        await using LoginScene scene = await LoginScene.CreateAsync(store);
        if (change is not (AcceptedAtStart or RefusedAtStart)) await scene.ReconnectAsync();
        HashSet<string> pageEvents = EventsThePageReadsTheStatusOn(store);
        string before = scene.StatusForTheOwner();
        string shown = before;
        scene.Notifications.OnInvoked = (method, args) =>
        {
            if (method.Name is nameof(ISignalRNotificationService.NotifyAdminAsync) or nameof(ISignalRNotificationService.NotifyAllAsync)
                && pageEvents.Contains((string)args[0]!))
            {
                shown = scene.StatusForTheOwner();
            }
        };

        await scene.ChangeAsync(change);

        // The deleted login leaves the status a process without a sign-in answers, whether or not this one follows it.
        string now = scene.StatusForTheOwner(neverSignedIn: change == AccountDelete);
        Assert.True(now != before, $"{change} did not change the {store} status, so the test proves nothing");
        Assert.True(shown == now,
            $"After {change}, another open page still shows the {store} status {shown}; the status now is {now}");
    }

    [Theory]
    [InlineData(Epic, AccountDelete)]
    [InlineData(Epic, EveryAccountDelete)]
    [InlineData(Xbox, AccountDelete)]
    [InlineData(Xbox, EveryAccountDelete)]
    public async Task DeletingTheAccountThatSignedInLeavesTheCardSignedOutAsync(string store, string deletion)
    {
        await using LoginScene scene = await LoginScene.CreateAsync(store);
        await scene.ReconnectAsync();
        Assert.True(scene.IsSignedIn, $"{store} is not signed in before the delete, so the test proves nothing");

        await scene.ChangeAsync(deletion);

        Assert.True(scene.StoredRefreshToken is null, "the account's login is still stored, so the test proves nothing");
        string now = scene.StatusForTheOwner();
        Assert.True(now == scene.StatusForTheOwner(neverSignedIn: true),
            $"After {deletion}, the {store} card reads the status {now}, which still shows the deleted account's sign-in");
    }

    /// <summary>The events on which the page's own code for this store reads the status again.</summary>
    private static HashSet<string> EventsThePageReadsTheStatusOn(string store)
    {
        string source = Path.Combine(EndpointAuthorizationHost.FindRepositoryRoot(), "Web", "src");
        HashSet<string> events = Directory.EnumerateFiles(source, "*.ts*", SearchOption.AllDirectories)
            .Select(File.ReadAllText)
            .Where(text => text.Contains($"use{store}MappingAuth", StringComparison.Ordinal))
            .SelectMany(text => Regex.Matches(text, @"\bon\(\s*'(\w+)'"))
            .Select(match => match.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);
        Assert.True(events.Count > 0, $"no event the {store} page listens to was found, so the test proves nothing");
        return events;
    }

    /// <summary>
    /// An installation whose member account holds the login of one store, and the process that signs in with it.
    /// The page belongs to the owner, another account.
    /// </summary>
    private sealed class LoginScene : IAsyncDisposable
    {
        private readonly SignInModeScene _installation;
        private readonly SignedOutProcesses _processes;
        private readonly string _store;
        private readonly UserSession _ownerSession;
        private readonly IntegrationCaller _member;
        private readonly EpicMappingService _epic;
        private readonly XboxCatalogMappingService _xbox;
        private bool _refuseTheSavedLogin;

        private LoginScene(SignInModeScene installation, string store, UserSession ownerSession, Guid memberId)
        {
            _installation = installation;
            _store = store;
            _ownerSession = ownerSession;
            _member = new IntegrationCaller(memberId, Guid.NewGuid(), true);
            ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
            Notifications = (RecordingNotificationProxy)(object)notifications;
            _processes = new SignedOutProcesses(
                installation.Database.Factory, new StubHttpMessageHandler((_, _) => Task.FromResult(TokenAnswer())), notifications);
            _epic = _processes.EpicOver(installation.Logins.Epic);
            _xbox = _processes.XboxOver(installation.Logins.Xbox);
        }

        public RecordingNotificationProxy Notifications { get; }

        public bool IsSignedIn => _store == Epic ? _epic.IsAuthenticated : _xbox.IsAuthenticated;

        public string? StoredRefreshToken => _store == Epic
            ? _installation.Logins.Epic.GetAuthData().RefreshToken
            : _installation.Logins.Xbox.GetAuthData().RefreshToken;

        public static async Task<LoginScene> CreateAsync(string store)
        {
            SignInModeScene installation = await SignInModeScene.SignedInInstallationAsync();
            (UserSession ownerSession, Guid memberId) = await AccountDeletionEdgesTests.SeedOwnerAndMemberAsync(installation);
            installation.Logins.Xbox.SaveAuthData(new XboxAuthData
            {
                OwnerAccountId = memberId,
                RefreshToken = "xbox",
                DeviceKeyPkcs8 = "device-key",
                DisplayName = "member",
                GamesDiscovered = 3
            });
            return new LoginScene(installation, store, ownerSession, memberId);
        }

        /// <summary>
        /// The status answer the owner's page reads. With <paramref name="neverSignedIn"/>, the answer of a new process
        /// that has signed nobody in, over the same stored login.
        /// </summary>
        public string StatusForTheOwner(bool neverSignedIn = false)
        {
            var owner = new IntegrationCaller(_ownerSession.AccountId, _ownerSession.Id, true, true);
            if (_store == Epic)
            {
                EpicMappingService epic = neverSignedIn ? _processes.EpicOver(_installation.Logins.Epic) : _epic;
                return JsonSerializer.Serialize(epic.GetAuthStatus(owner));
            }
            XboxCatalogMappingService xbox = neverSignedIn ? _processes.XboxOver(_installation.Logins.Xbox) : _xbox;
            return JsonSerializer.Serialize(xbox.GetAuthStatus(owner));
        }

        /// <summary>The sign-in with the saved login that a start of the app runs.</summary>
        public Task ReconnectAsync()
        {
            object process = _store == Epic ? _epic : _xbox;
            MethodInfo reconnect = process.GetType().GetMethod("TryAutoReconnectAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            return (Task)reconnect.Invoke(process, _store == Epic ? [CancellationToken.None] : null)!;
        }

        public async Task ChangeAsync(string change)
        {
            _refuseTheSavedLogin = change is RefusedAtStart or RefusedAtPrefillStart or RefusedAtBannerRefresh;
            switch (change)
            {
                case SignOut:
                    await _xbox.LogoutAsync(_member);
                    break;
                case AccountDelete:
                    ActionResult<MessageResponse> deleted = await _installation.Controller<AccountsController>(_ownerSession)
                        .DeleteAccountAsync(_member.AccountId!.Value);
                    Assert.IsType<OkObjectResult>(deleted.Result);
                    break;
                case EveryAccountDelete:
                    ActionResult<MessageResponse> wiped = await _installation.Controller<AccountsController>(_ownerSession)
                        .WipeAccountsAsync();
                    Assert.IsType<OkObjectResult>(wiped.Result);
                    break;
                case AcceptedAtStart or RefusedAtStart:
                    await ReconnectAsync();
                    break;
                case RefusedAtPrefillStart:
                    await Assert.ThrowsAsync<ValidationException>(() => _epic.CreatePrefillRefreshTokenAsync(_member.AccountId));
                    break;
                case RefusedAtBannerRefresh:
                    await Assert.ThrowsAsync<ValidationException>(() => _epic.RefreshImagesAsync());
                    break;
            }
        }

        // The access token has already run out, so a banner refresh asks for a new one first.
        private HttpResponseMessage TokenAnswer() => _refuseTheSavedLogin
            ? new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"error":"invalid_grant"}""", Encoding.UTF8, "application/json")
            }
            : StubHttpMessageHandler.JsonResponse(
                """{"access_token":"access","refresh_token":"renewed","expires_at":"2000-01-01T00:00:00Z","expires_in":3600,"refresh_expires":3600,"account_id":"epic-account","displayName":"member"}""");

        public async ValueTask DisposeAsync()
        {
            _processes.Dispose();
            await _installation.DisposeAsync();
        }
    }
}
