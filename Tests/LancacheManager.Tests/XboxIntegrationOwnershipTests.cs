using System.Net;
using System.Reflection;
using System.Text;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.Xbox;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public partial class XboxScheduledRefreshProgressTests
{
    public sealed class XboxIntegrationOwnershipTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task DurableOwnerBlocksOtherAccountsWithoutStartingADeviceRequest(bool usable)
        {
            using var auth = new StubDeviceCodeHandler();
            using var harness = new Harness(authHandler: auth);
            var owner = new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true);
            var other = new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true);
            harness.AuthStorage.SaveAuthData(new XboxAuthData { OwnerAccountId = owner.AccountId, RefreshToken = usable ? "original" : null });
            var path = Path.Combine(harness.AuthStorage.GetAuthDirectory(), "credentials.json");
            var before = File.ReadAllBytes(path);
            await Assert.ThrowsAsync<ForbiddenException>(() => harness.Service.StartLoginAsync(null, caller: other, recover: true));
            await Assert.ThrowsAsync<ForbiddenException>(() => harness.Service.LogoutAsync(other));
            Assert.Equal("owned-by-another-account", harness.Service.GetAuthStatus(other).OwnershipReason);
            Assert.False(harness.Service.GetAuthStatus().LoginInProgress);
            Assert.Equal(0, auth.DeviceRequests);
            Assert.Empty(harness.Tracker.GetActiveOperations(OperationType.XboxMapping));
            Assert.Equal(before, File.ReadAllBytes(path));
        }

        [Fact]
        public async Task PendingAttemptCannotBeCanceledByAnotherSessionOrWithoutItsId()
        {
            using var auth = new StubDeviceCodeHandler();
            using var harness = new Harness(authHandler: auth);
            var owner = new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true);
            var start = await harness.Service.StartLoginAsync(null, caller: owner);
            var other = owner with { SessionId = Guid.NewGuid() };
            Assert.Throws<ForbiddenException>(() => harness.Service.CancelLogin(other, start.AttemptId));
            Assert.Throws<ConflictException>(() => harness.Service.CancelLogin(owner, null));
            await Assert.ThrowsAsync<ConflictException>(() => harness.Service.StartLoginAsync(null, caller: other));
            Assert.Equal(start.AttemptId, harness.Service.GetAuthStatus(owner).AttemptId);
            Assert.Equal(1, auth.DeviceRequests);
            harness.Service.CancelLogin(owner, start.AttemptId);
            await WaitForAsync(() => !harness.Service.GetAuthStatus().LoginInProgress);
        }

        [Fact]
        public async Task CanceledHarvestCannotCommitOrRetireTheNextAttempt()
        {
            using var auth = new StubDeviceCodeHandler
            {
                TokenBody = """{"access_token":"access","refresh_token":"replacement"}""",
                CompleteHarvest = true,
                HoldFirstAccountCheck = true
            };
            using var harness = new Harness(authHandler: auth);
            var owner = new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true);
            using var signer = XblRequestSigner.CreateNew();
            harness.AuthStorage.SaveAuthData(new XboxAuthData
            {
                OwnerAccountId = owner.AccountId, RefreshToken = "original",
                DeviceKeyPkcs8 = signer.ExportPkcs8Base64()
            });
            var first = await harness.Service.StartLoginAsync(null, caller: owner);
            await auth.FirstHarvestReached.WaitAsync(TimeSpan.FromSeconds(10));
            harness.Service.CancelLogin(owner, first.AttemptId);
            var next = await harness.Service.StartLoginAsync(null, caller: owner);
            Assert.Throws<ConflictException>(() => harness.Service.CancelLogin(owner, first.AttemptId));
            Assert.Equal(next.AttemptId, harness.Service.GetAuthStatus(owner).AttemptId);
            Assert.Equal("original", harness.AuthStorage.GetAuthData().RefreshToken);
            auth.ReleaseFirstHarvest();
            await WaitForAsync(() => !harness.Service.GetAuthStatus().LoginInProgress);
            Assert.Equal("replacement", harness.AuthStorage.GetAuthData().RefreshToken);
            Assert.Equal(owner.AccountId, harness.AuthStorage.GetAuthData().OwnerAccountId);
            var terminals = harness.Notifications.XboxLifecycleEvents().Where(e => e.IsTerminal).ToList();
            var terminal = Assert.Single(terminals);
            Assert.Equal(OperationStatus.Completed, terminal.Status);

            await WaitForAsync(() => harness.Service.GetAuthStatus(owner, first.AttemptId).LoginEnding is not null);
            var firstEnding = harness.Service.GetAuthStatus(owner, first.AttemptId).LoginEnding;
            Assert.Equal(OperationStatus.Canceled, firstEnding!.Status);
            Assert.Equal("signalr.xbox.mapping.canceled", firstEnding.StageKey);
            Assert.Equal(OperationStatus.Completed, harness.Service.GetAuthStatus(owner, next.AttemptId).LoginEnding!.Status);
            Assert.Null(harness.Service.GetAuthStatus(owner with { SessionId = Guid.NewGuid() }, next.AttemptId).LoginEnding);
            Assert.Null(harness.Service.GetAuthStatus(owner).LoginEnding);
        }

        [Fact]
        public async Task ACancelDuringTheBannerPassAfterTheSaveLeavesTheSignInCompleted()
        {
            using var catalog = new HeldSecondCatalogHandler();
            using var auth = new StubDeviceCodeHandler
            {
                TokenBody = """{"access_token":"access","refresh_token":"replacement"}""",
                CompleteHarvest = true
            };
            using var harness = new Harness(catalog, auth);
            var owner = new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true);
            var start = await StartSignInHeldInBannerPassAsync(harness, catalog, owner);

            // The card's X reaches the sign-in's reporter, which is what this calls.
            var reporter = typeof(XboxCatalogMappingService)
                .GetField("_loginReporter", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(harness.Service)!;
            reporter.GetType().GetMethod("RequestCancellation")!.Invoke(reporter, null);
            catalog.Release();
            await WaitForAsync(() => !harness.Service.GetAuthStatus().LoginInProgress);

            Assert.Equal(OperationStatus.Completed, harness.Service.GetAuthStatus(owner, start.AttemptId).LoginEnding!.Status);
        }

        [Fact]
        public async Task ACancelDuringTheBannerPassAfterTheSaveEndsTheCardCompletedWithABannerWarning()
        {
            using var catalog = new HeldSecondCatalogHandler();
            using var auth = new StubDeviceCodeHandler
            {
                TokenBody = """{"access_token":"access","refresh_token":"replacement"}""",
                CompleteHarvest = true
            };
            using var harness = new Harness(catalog, auth);
            var owner = new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true);
            var start = await StartSignInHeldInBannerPassAsync(harness, catalog, owner);

            var reporter = typeof(XboxCatalogMappingService)
                .GetField("_loginReporter", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(harness.Service)!;
            reporter.GetType().GetMethod("RequestCancellation")!.Invoke(reporter, null);
            catalog.Release();
            await harness.Notifications.TerminalRecorded.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await WaitForAsync(() => !harness.Service.GetAuthStatus().LoginInProgress);

            // The account was saved before the cancel, so the sign-in succeeded; only the banners are left undone.
            var terminal = Assert.Single(harness.Notifications.XboxLifecycleEvents(), e => e.IsTerminal);
            Assert.Equal(OperationStatus.Completed, terminal.Status);
            var warning = Assert.Single(harness.Tracker.GetOperation(terminal.OperationId)!.Warnings);
            Assert.Equal("common.notifications.warnings.xboxBannersNotRefreshed", warning.StageKey);
            Assert.Equal(OperationStatus.Completed, harness.Service.GetAuthStatus(owner, start.AttemptId).LoginEnding!.Status);
        }

        [Fact]
        public async Task AStatusReadDuringTheBannerPassFindsTheSavedSignInCompleted()
        {
            using var catalog = new HeldSecondCatalogHandler();
            using var auth = new StubDeviceCodeHandler
            {
                TokenBody = """{"access_token":"access","refresh_token":"replacement"}""",
                CompleteHarvest = true
            };
            using var harness = new Harness(catalog, auth);
            var owner = new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true);
            var start = await StartSignInHeldInBannerPassAsync(harness, catalog, owner);

            var status = harness.Service.GetAuthStatus(owner, start.AttemptId);
            Assert.True(status.IsAuthenticated);
            Assert.Equal(OperationStatus.Completed, status.LoginEnding!.Status);

            catalog.Release();
            await WaitForAsync(() => !harness.Service.GetAuthStatus().LoginInProgress);

            var after = harness.Service.GetAuthStatus(owner, start.AttemptId);
            Assert.True(after.IsAuthenticated);
            Assert.Equal(OperationStatus.Completed, after.LoginEnding!.Status);
        }

        [Fact]
        public async Task ForceStopWhileTheXboxStartedSendIsHeldEndsAsACancelAsync()
        {
            using var auth = new StubDeviceCodeHandler
            {
                TokenBody = """{"access_token":"access","refresh_token":"replacement"}""",
                CompleteHarvest = true
            };
            using var harness = new Harness(authHandler: auth);
            var owner = new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true);
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            // The Started send runs on the sign-in's own background thread, so holding it holds only that send, as a
            // congested client's write does.
            harness.Notifications.OnNotify = eventName =>
            {
                if (eventName != SignalREvents.XboxMappingStarted) return;
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            };
            var cancellation = new OperationCancellationService(harness.Tracker,
                new ProcessManager(NullLogger<ProcessManager>.Instance), OperationConflictTestServices.Owner,
                NullLogger<OperationCancellationService>.Instance);
            var start = await harness.Service.StartLoginAsync(null, caller: owner);

            try
            {
                Assert.True(entered.Wait(TimeSpan.FromSeconds(15)));
                var operation = Assert.Single(harness.Tracker.GetActiveOperations(OperationType.XboxMapping));
                Assert.True(await cancellation.ForceKillAsync(operation.Id, owner));
            }
            finally
            {
                release.Set();
            }

            await WaitForAsync(() => harness.Service.GetAuthStatus(owner, start.AttemptId).LoginEnding is not null);
            var ending = harness.Service.GetAuthStatus(owner, start.AttemptId).LoginEnding;
            Assert.Equal(OperationStatus.Canceled, ending!.Status);
            Assert.Equal("signalr.xbox.mapping.canceled", ending.StageKey);
            var terminal = Assert.Single(harness.Notifications.XboxLifecycleEvents(), e => e.IsTerminal);
            Assert.Equal(OperationStatus.Canceled, terminal.Status);
        }

        private static async Task<XboxDeviceCodeChallenge> StartSignInHeldInBannerPassAsync(
            Harness harness, HeldSecondCatalogHandler catalog, IntegrationCaller owner)
        {
            await using (var db = await harness.DbFactory.CreateDbContextAsync())
            {
                db.XboxGameMappings.Add(new XboxGameMapping { ProductId = "9NBLGGH4R315", Title = "First", ImageUrl = null });
                db.XboxGameMappings.Add(new XboxGameMapping { ProductId = "9NBLGGH4R316", Title = "Second", ImageUrl = null });
                await db.SaveChangesAsync();
            }

            var start = await harness.Service.StartLoginAsync(null, caller: owner);
            await catalog.SecondReached.WaitAsync(TimeSpan.FromSeconds(15));
            return start;
        }

        /// <summary>
        /// Answers every banner lookup with art and holds the second one, so the first mapping has its banner stored when
        /// a cancel lands during the second: the pass then ends in a save that the cancel interrupts.
        /// </summary>
        private sealed class HeldSecondCatalogHandler : HttpMessageHandler
        {
            private const string Body = """
                {"Products":[{"ProductId":"9NBLGGH4R315","LocalizedProperties":[{"ProductTitle":"Test Title",
                "Images":[{"Uri":"//store-images.example/banner.jpg","ImagePurpose":"Poster"}]}]}]}
                """;
            private readonly TaskCompletionSource _secondReached = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _requests;

            public Task SecondReached => _secondReached.Task;

            public void Release() => _released.TrySetResult();

            protected override async Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (Interlocked.Increment(ref _requests) == 2)
                {
                    _secondReached.TrySetResult();
                    // TaskCompletionSource.Task takes no token
                    await _released.Task.WaitAsync(cancellationToken);
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(Body, Encoding.UTF8, "application/json")
                };
            }

            protected override void Dispose(bool disposing)
            {
                _released.TrySetResult();
                base.Dispose(disposing);
            }
        }

        [Fact]
        public async Task ASharedModeSignInsEndingIsReadableByAnyoneInSharedModeAsync()
        {
            using var auth = new StubDeviceCodeHandler();
            using var harness = new Harness(authHandler: auth);
            var shared = new IntegrationCaller(null, null, false);
            var start = await harness.Service.StartLoginAsync(null, caller: shared);
            harness.Service.CancelLogin(shared, start.AttemptId);
            await WaitForAsync(() => !harness.Service.GetAuthStatus().LoginInProgress);
            await WaitForAsync(() => harness.Service.GetAuthStatus(shared, start.AttemptId).LoginEnding is not null);
            Assert.Equal(OperationStatus.Canceled, harness.Service.GetAuthStatus(shared, start.AttemptId).LoginEnding!.Status);
        }

        [Fact]
        public async Task SharedModeCanUseAndReleaseTheActiveOwnerWithoutReadingSavedAccounts()
        {
            using var auth = new StubDeviceCodeHandler();
            using var harness = new Harness(authHandler: auth);
            var owner = new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true);
            var shared = new IntegrationCaller(null, null, false);
            harness.AuthStorage.SaveAuthData(new XboxAuthData { OwnerAccountId = owner.AccountId, RefreshToken = "active" });
            var path = Path.Combine(harness.AuthStorage.GetAuthDirectory(), "credentials.json");
            var before = File.ReadAllBytes(path);
            Assert.True(harness.Service.GetAuthStatus(shared).CanSignIn);
            await using (var lease = await harness.AuthStorage.AcquireIntegrationLoginAsync(shared))
                Assert.Equal("active", harness.AuthStorage.GetIntegrationLogin(lease).RefreshToken);
            Assert.Equal(before, File.ReadAllBytes(path));
            Assert.True(harness.Service.GetAuthStatus(owner).CanManage);
            var start = await harness.Service.StartLoginAsync(null, caller: shared);
            harness.Service.CancelLogin(shared, start.AttemptId);
            await WaitForAsync(() => !harness.Service.GetAuthStatus().LoginInProgress);
            await harness.Service.LogoutAsync(shared);
            Assert.Null(harness.AuthStorage.GetAuthData().OwnerAccountId);
            Assert.Equal("active", harness.AuthStorage.GetSavedLogin(owner.AccountId!.Value).RefreshToken);
            Assert.Equal("integration-sign-in-required", harness.AuthStorage.GetIntegrationLoginReason(shared));
        }

        [Fact]
        public async Task SharedReplacementBecomesOwnerlessAndRequiresRecoveryWhenAuthenticationReturns()
        {
            using var auth = new StubDeviceCodeHandler
            {
                TokenBody = """{"access_token":"access","refresh_token":"shared"}""", CompleteHarvest = true
            };
            using var harness = new Harness(authHandler: auth);
            var owner = new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true);
            harness.AuthStorage.SaveAuthData(new XboxAuthData { OwnerAccountId = owner.AccountId, RefreshToken = "original" });
            await harness.Service.StartLoginAsync(null, caller: new(null, null, false));
            await WaitForAsync(() => !harness.Service.GetAuthStatus().LoginInProgress);
            Assert.Null(harness.AuthStorage.GetAuthData().OwnerAccountId);
            Assert.Equal("shared", harness.AuthStorage.GetAuthData().RefreshToken);
            Assert.Equal("original", harness.AuthStorage.GetSavedLogin(owner.AccountId!.Value).RefreshToken);
            Assert.Equal("reauthentication-required", harness.Service.GetAuthStatus(owner).OwnershipReason);
        }

        [Fact]
        public async Task OwnerlessRecoveryIsExplicitAndCanceledRecoveryPreservesCredentials()
        {
            using var auth = new StubDeviceCodeHandler();
            using var harness = new Harness(authHandler: auth);
            harness.AuthStorage.SaveAuthData(new XboxAuthData { RefreshToken = "legacy" });
            var main = new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true, true);
            await Assert.ThrowsAsync<ConflictException>(() => harness.Service.StartLoginAsync(null, caller: main));
            var start = await harness.Service.StartLoginAsync(null, caller: main, recover: true);
            harness.Service.CancelLogin(main, start.AttemptId);
            await WaitForAsync(() => !harness.Service.GetAuthStatus().LoginInProgress);
            Assert.Null(harness.AuthStorage.GetAuthData().OwnerAccountId);
            Assert.Equal("legacy", harness.AuthStorage.GetAuthData().RefreshToken);
        }

        [Theory]
        [InlineData(HttpStatusCode.ServiceUnavailable, "invalid_grant", false)]
        [InlineData(HttpStatusCode.BadRequest, "invalid_scope", false)]
        [InlineData(HttpStatusCode.BadRequest, "invalid_grant", true)]
        public async Task ReconnectPreservesOwnershipExceptForDefiniteRejection(HttpStatusCode status, string error, bool cleared)
        {
            using var auth = new TokenHandler(status, "{\"error\":\"" + error + "\"}");
            using var harness = new Harness(authHandler: auth);
            var account = Guid.NewGuid();
            harness.AuthStorage.SaveAuthData(new XboxAuthData { OwnerAccountId = account, RefreshToken = "original" });
            await Reconnect(harness.Service);
            Assert.Equal(cleared, harness.AuthStorage.GetAuthData().OwnerAccountId is null);
            Assert.Equal(cleared, harness.AuthStorage.GetSavedLogin(account).RefreshToken is null);
            Assert.Single(harness.Notifications.EventsFor("XboxAuthStatusChanged"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task LateRefreshCannotRestoreReleasedCredentials(bool scheduled)
        {
            using var auth = new TokenHandler(HttpStatusCode.OK, """{"access_token":"access","refresh_token":"late"}""") { Hold = true };
            using var harness = new Harness(authHandler: auth);
            using var signer = XblRequestSigner.CreateNew();
            harness.AuthStorage.SaveAuthData(new XboxAuthData
            {
                OwnerAccountId = Guid.NewGuid(), RefreshToken = "original", DeviceKeyPkcs8 = signer.ExportPkcs8Base64()
            });
            StateTestMethods.SignIn(harness.Service);
            var pending = scheduled ? harness.Service.RefreshNowAsync() : Reconnect(harness.Service);
            await auth.Reached.Task.WaitAsync(TimeSpan.FromSeconds(3));
            // The sign-out waits for the answer, which is kept first; a refresh whose login it removed ends as canceled.
            Task signOut = harness.Service.LogoutAsync();
            auth.Release.TrySetResult();
            Exception? ended = await Record.ExceptionAsync(() => pending.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.True(ended is null || (scheduled && ended is OperationCanceledException), $"it ended with {ended}");
            await signOut.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Null(harness.AuthStorage.GetAuthData().OwnerAccountId);
            Assert.Null(harness.AuthStorage.GetAuthData().RefreshToken);
            Assert.False(harness.Service.IsAuthenticated);
            // The token requests only: the handler refuses every other address before it counts.
            Assert.Equal(1, auth.Calls);
        }

        private static Task Reconnect(XboxCatalogMappingService service) => (Task)typeof(XboxCatalogMappingService)
            .GetMethod("TryAutoReconnectAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(service, null)!;

        private sealed class TokenHandler(HttpStatusCode status, string body) : HttpMessageHandler
        {
            public bool Hold { get; init; }
            public int Calls { get; private set; }
            public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Assert.Equal(XboxAuthConstants.TokenUrl, request.RequestUri!.ToString());
                Calls++;
                Reached.TrySetResult();
                if (Hold) await Release.Task;
                return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            }
        }
    }
}
