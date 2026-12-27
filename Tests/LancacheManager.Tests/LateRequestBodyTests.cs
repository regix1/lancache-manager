using System.Net;
using System.Net.Http.Json;
using System.Text;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// The app reads who sent a request from its headers, and the body can take hours after that. Somebody who holds a
/// session of the main administrator sends the headers of a change and holds the body back. Once the owner ended that
/// session or made a new API key, the rest of the body must not finish the change.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class LateRequestBodyTests
{
    // Ends a test whose request is never answered. Nothing here takes near that long.
    private static readonly TimeSpan _limit = TimeSpan.FromMinutes(1);

    public enum Meanwhile
    {
        Nothing,
        SessionRevoked,
        KeyReplaced
    }

    [Theory]
    [InlineData(Meanwhile.SessionRevoked)]
    [InlineData(Meanwhile.KeyReplaced)]
    [InlineData(Meanwhile.Nothing)]
    public async Task AnAccountIsMadeOnlyForALiveSessionAsync(Meanwhile meanwhile)
    {
        var watch = new RequestWatch();
        using var host = new EndpointAuthorizationHost(testServices: watch.Register);
        using HttpClient visitor = await host.CreateAdminClientAsync();
        Guid session = await AccountHolderRouteAccessTests.SessionIdAsync(visitor);
        using HttpClient owner = await host.CreateAdminClientAsync();
        string name = $"late-{Guid.NewGuid():N}";

        using HttpResponseMessage answer = await SendLateAsync(
            visitor,
            watch,
            HttpMethod.Post,
            "/api/accounts",
            JsonContent.Create(new CreateAccountRequest { Username = name, Password = "Late-Request-9" }),
            async () =>
            {
                if (meanwhile == Meanwhile.SessionRevoked)
                {
                    await RevokeAsync(host, session);
                }
                else if (meanwhile == Meanwhile.KeyReplaced)
                {
                    using HttpResponseMessage replaced = await owner.PostAsync("/api/api-keys/regenerate", null);
                    Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
                }
            });

        await using AppDbContext context = await UsernameCaseTests.NewContextAsync(host);
        int made = await context.UserAccounts.Where(account => account.Username == name).ExecuteDeleteAsync();
        (HttpStatusCode status, int accounts) = meanwhile == Meanwhile.Nothing ? (HttpStatusCode.Created, 1) : (HttpStatusCode.Unauthorized, 0);
        Assert.True(answer.StatusCode == status && made == accounts,
            $"{meanwhile} while the body was held back: the request is answered {(int)answer.StatusCode}, and {made} accounts are made");
    }

    /// <summary>
    /// The request passes every check while its session is live and comes as far as saving the account. Then the owner
    /// makes a new API key, which deletes every other account, and the save comes last.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnAccountSavedAfterAKeyChangeIsNotLeftAsync(bool keyReplaced)
    {
        string name = $"late-{Guid.NewGuid():N}";
        HttpClient? visitor = null;
        HttpStatusCode answered = default;
        var create = new SignInWhileItsAccountIsDeletedTests.SteppedRequest(async _ =>
        {
            using HttpResponseMessage answer = await visitor!.PostAsJsonAsync(
                "/api/accounts", new CreateAccountRequest { Username = name, Password = "Late-Request-9" });
            answered = answer.StatusCode;
        });
        var saves = new SignInWhileItsAccountIsDeletedTests.StopAroundSaves(create)
        {
            Before = saving => saving.ChangeTracker.Entries<UserAccount>()
                .Any(entry => entry.State == EntityState.Added && entry.Entity.Username == name)
        };
        using var host = new EndpointAuthorizationHost(testServices: services =>
            services.ConfigureDbContext<AppDbContext>(options => options.AddInterceptors(saves)));
        using HttpClient signedIn = await host.CreateAdminClientAsync();
        visitor = signedIn;
        using HttpClient owner = await host.CreateAdminClientAsync();

        Assert.True(await create.StepAsync(besideAnother: false));
        Assert.Equal(default, answered);
        Task<HttpResponseMessage>? change = keyReplaced ? owner.PostAsync("/api/api-keys/regenerate", null) : null;
        // The time only ends the wait for a key change that itself waits for the held save. It deletes the account then.
        bool changedFirst = change is not null && await Task.WhenAny(change, Task.Delay(TimeSpan.FromSeconds(10))) == change;
        await create.FinishAsync().WaitAsync(_limit);
        if (change is not null)
        {
            using HttpResponseMessage replaced = await change.WaitAsync(_limit);
            Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
        }

        await using AppDbContext context = await UsernameCaseTests.NewContextAsync(host);
        int left = await context.UserAccounts.Where(account => account.Username == name).ExecuteDeleteAsync();
        Assert.True(left == (keyReplaced ? 0 : 1) && (changedFirst ? (int)answered >= 400 : answered == HttpStatusCode.Created),
            $"{(keyReplaced ? "key replaced" : "nothing happened")} before the account was saved: the request is answered {(int)answered}, and {left} accounts are left");
    }

    /// <summary>
    /// The sign-in settings are saved without a sign-in policy, because the first setup has no account yet. Once there is
    /// a main administrator, the request also needs that account's session.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheSignInSettingsChangeOnlyForALiveSessionAsync(bool sessionEnds)
    {
        var watch = new RequestWatch();
        using var host = new EndpointAuthorizationHost(testServices: watch.Register);
        using HttpClient visitor = await host.CreateAdminClientAsync();
        Guid session = await AccountHolderRouteAccessTests.SessionIdAsync(visitor);
        // The host starts without the address of its database, and in that state no main administrator is asked for.
        host.Application.Services.GetRequiredService<IConfiguration>()["Runtime:DatabaseSetupPending"] = "false";
        StateService state = host.Application.Services.GetRequiredService<StateService>();
        Assert.Equal(AccountMode.ApiKeyPassword, state.GetState().Access.Mode);

        using HttpResponseMessage answer = await SendLateAsync(
            visitor,
            watch,
            HttpMethod.Post,
            "/api/auth/setup",
            JsonContent.Create(new AccessSetupRequest
            {
                Mode = AccountMode.Password,
                ApiKey = host.Application.Services.GetRequiredService<ApiKeyService>().GetApiKey()
            }),
            () => sessionEnds ? RevokeAsync(host, session) : Task.CompletedTask);

        AccountMode? mode = state.GetState().Access.Mode;
        Assert.True(sessionEnds
                ? (int)answer.StatusCode >= 400 && mode == AccountMode.ApiKeyPassword
                : answer.StatusCode == HttpStatusCode.OK && mode == AccountMode.Password,
            $"{(sessionEnds ? "session ended while the body was held back" : "live session")}: the request is answered {(int)answer.StatusCode}, and the sign-in mode is {mode}");
    }

    /// <summary>
    /// The routes that need a sign-in, from the app's own route list. Each request comes as far as its action with a live
    /// session, however slow its body is, and is refused when the session ended meanwhile. No action runs here, so what
    /// the body says does not matter.
    /// </summary>
    [Fact]
    public async Task EveryChangeWithABodyIsRefusedOnceItsSessionEndedAsync()
    {
        var watch = new RequestWatch();
        using var host = new EndpointAuthorizationHost(testServices: watch.Register);
        using HttpClient client = await host.CreateAdminClientAsync();
        Guid session = await AccountHolderRouteAccessTests.SessionIdAsync(client);
        ApiDescription[] routes = host.Application.Services.GetRequiredService<IApiDescriptionGroupCollectionProvider>()
            .ApiDescriptionGroups.Items
            .SelectMany(group => group.Items)
            .Where(route => route.ActionDescriptor is ControllerActionDescriptor
                && !HttpMethods.IsGet(route.HttpMethod!)
                && !route.ActionDescriptor.EndpointMetadata.OfType<IAllowAnonymous>().Any()
                && route.ParameterDescriptions.Any(parameter => parameter.Source.Id is "Body" or "Form" or "FormFile"))
            .ToArray();
        Assert.Contains(routes, route => route.RelativePath == "api/accounts");

        watch.StopsBeforeTheAction = true;
        var acted = new List<string>();
        var refused = new List<string>();
        foreach (ApiDescription route in routes)
        {
            string name = $"{route.HttpMethod} /{route.RelativePath}";
            int live = await SendAsync(route, () => Task.CompletedTask);
            if (live != StatusCodes.Status418ImATeapot)
                refused.Add($"{name} ({live})");
            int late = await SendAsync(route, () => SetRevokedAsync(true));
            if (late != StatusCodes.Status401Unauthorized)
                acted.Add(late == StatusCodes.Status418ImATeapot ? name : $"{name} (answered {late})");
            await SetRevokedAsync(false);
        }

        Assert.True(refused.Count == 0, "refused although the session is live: " + string.Join(", ", refused));
        Assert.True(acted.Count == 0,
            $"{acted.Count} of {routes.Length} changes go on after their session ended: {string.Join(", ", acted)}");

        async Task<int> SendAsync(ApiDescription route, Func<Task> meanwhileAsync)
        {
            using HttpContent body = route.ParameterDescriptions.Any(parameter => parameter.Source.Id == "Body")
                ? new StringContent("{}", Encoding.UTF8, "application/json")
                : new MultipartFormDataContent { { new StringContent("value"), "field" } };
            using HttpResponseMessage answer = await SendLateAsync(
                client, watch, new HttpMethod(route.HttpMethod!), GetRoutesStartNothingTests.Urls(route).First(), body, meanwhileAsync);
            return (int)answer.StatusCode;
        }

        async Task SetRevokedAsync(bool revoked)
        {
            await using AppDbContext context = await UsernameCaseTests.NewContextAsync(host);
            Assert.Equal(1, await context.UserSessions
                .Where(row => row.Id == session)
                .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.IsRevoked, revoked)));
        }
    }

    /// <summary>The form for an external database takes the API key in a header, without any session.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADatabaseFormWithAReplacedKeyIsRefusedAsync(bool keyReplaced)
    {
        var watch = new RequestWatch();
        using var host = new EndpointAuthorizationHost(testServices: watch.Register);
        ApiKeyService keys = host.Application.Services.GetRequiredService<ApiKeyService>();
        using HttpClient visitor = SlowClient(host);
        visitor.DefaultRequestHeaders.Add("X-Api-Key", keys.GetApiKey());

        // Nothing listens on this port, so with the present key the form is refused for its database.
        using HttpResponseMessage answer = await SendLateAsync(
            visitor,
            watch,
            HttpMethod.Post,
            "/api/setup/external",
            JsonContent.Create(new SetExternalDbCredentialsRequest
            {
                Host = "127.0.0.1",
                Port = 1,
                Database = "lancache",
                Username = "lancache",
                Password = "a-password-nobody-guesses"
            }),
            () =>
            {
                if (keyReplaced)
                    keys.RegenerateApiKey();
                return Task.CompletedTask;
            });

        Assert.True(keyReplaced
                ? answer.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                : answer.StatusCode == HttpStatusCode.BadRequest,
            $"{(keyReplaced ? "key replaced while the body was held back" : "present key")}: the form is answered {(int)answer.StatusCode}");
    }

    /// <summary>
    /// A sign-in takes its right from the password, so it goes on when the session this browser held ends meanwhile, and
    /// the new session signs out again. A guest changes their own settings.
    /// </summary>
    [Fact]
    public async Task ASignInASignOutAndAGuestGoOnAsync()
    {
        var watch = new RequestWatch();
        using var host = new EndpointAuthorizationHost(testServices: watch.Register);
        using HttpClient browser = await host.CreateAdminClientAsync();
        Guid session = await AccountHolderRouteAccessTests.SessionIdAsync(browser);
        (string username, string password) = await host.NewAccountAsync();
        var login = new LoginRequest
        {
            ApiKey = host.Application.Services.GetRequiredService<ApiKeyService>().GetApiKey(),
            Username = username,
            Password = password
        };

        using HttpResponseMessage signedIn = await SendLateAsync(
            browser,
            watch,
            HttpMethod.Post,
            "/api/auth/login",
            JsonContent.Create(login),
            () => RevokeAsync(host, session));
        Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
        await EndpointAuthorizationHost.PrimeAntiforgeryAsync(browser);
        using HttpResponseMessage signedOut = await browser.PostAsync("/api/auth/logout", null);
        Assert.Equal(HttpStatusCode.OK, signedOut.StatusCode);

        using HttpClient guest = await host.CreateGuestClientAsync();
        using HttpResponseMessage changed = await guest.PatchAsJsonAsync("/api/user-preferences/selectedtheme", "dark-default");
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
    }

    /// <summary>With sign-in off every browser shares one session, and a slow change works.</summary>
    [Fact]
    public async Task AChangeWithSignInOffGoesOnAsync()
    {
        var watch = new RequestWatch();
        using var host = new EndpointAuthorizationHost(authenticationEnabled: false, testServices: watch.Register);
        using HttpClient browser = SlowClient(host);
        await EndpointAuthorizationHost.PrimeAntiforgeryAsync(browser);

        using HttpResponseMessage changed = await SendLateAsync(
            browser,
            watch,
            HttpMethod.Patch,
            "/api/user-preferences/selectedtheme",
            JsonContent.Create("dark-default"),
            () => Task.CompletedTask);

        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
    }

    /// <summary>A browser that follows no redirect, because following one needs the whole body first.</summary>
    private static HttpClient SlowClient(EndpointAuthorizationHost host)
        => host.Application.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    internal static async Task RevokeAsync(EndpointAuthorizationHost host, Guid sessionId)
    {
        using IServiceScope scope = host.Application.Services.CreateScope();
        Assert.True(await scope.ServiceProvider.GetRequiredService<SessionService>().RevokeSessionAsync(sessionId));
    }

    /// <summary>
    /// Sends the headers and the first half of the body, runs <paramref name="meanwhileAsync"/> once the app has accepted
    /// the caller and waits for the body, and then sends the rest.
    /// </summary>
    private static async Task<HttpResponseMessage> SendLateAsync(
        HttpClient client, RequestWatch watch, HttpMethod method, string route, HttpContent body, Func<Task> meanwhileAsync)
    {
        var rest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var request = new HttpRequestMessage(method, route)
        {
            Content = new HeldBody(await body.ReadAsByteArrayAsync(), rest.Task)
        };
        request.Content.Headers.ContentType = body.Headers.ContentType;
        Task accepted = watch.NextAcceptedAsync();
        Task<HttpResponseMessage> answer = client.SendAsync(request);
        // A caller who is refused at once is answered before the app looks at the body.
        if (await Task.WhenAny(accepted, answer).WaitAsync(_limit) == accepted)
            await meanwhileAsync();
        rest.SetResult();
        return await answer.WaitAsync(_limit);
    }

    /// <summary>A body whose second half waits for <paramref name="rest"/>.</summary>
    private sealed class HeldBody(byte[] bytes, Task rest) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            int half = bytes.Length / 2;
            await stream.WriteAsync(bytes.AsMemory(0, half));
            await stream.FlushAsync();
            await rest;
            await stream.WriteAsync(bytes.AsMemory(half));
        }

        protected override bool TryComputeLength(out long length)
        {
            length = bytes.Length;
            return true;
        }
    }

    /// <summary>
    /// Runs before every other filter that comes after the authorization, so it tells when the app has accepted a caller
    /// and before it reads the body. While <see cref="StopsBeforeTheAction"/> is set, a body the route cannot use is no
    /// reason to refuse a request, and each request that would run its action is answered 418 instead.
    /// </summary>
    private sealed class RequestWatch : IResourceFilter, IActionFilter, IOrderedFilter
    {
        private volatile TaskCompletionSource _accepted = new();

        public int Order => int.MinValue;

        public bool StopsBeforeTheAction { get; set; }

        public void Register(IServiceCollection services) => services.Configure<MvcOptions>(options =>
        {
            options.Filters.Add(this);
            options.Filters.Add(new LastFilter(this));
        });

        public Task NextAcceptedAsync()
        {
            _accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _accepted.Task;
        }

        public void OnResourceExecuting(ResourceExecutingContext context) => _accepted.TrySetResult();

        public void OnResourceExecuted(ResourceExecutedContext context)
        {
        }

        public void OnActionExecuting(ActionExecutingContext context)
        {
            if (!StopsBeforeTheAction)
                return;
            context.ModelState.Clear();
            context.ActionArguments.Clear();
        }

        public void OnActionExecuted(ActionExecutedContext context)
        {
        }

        private sealed class LastFilter(RequestWatch watch) : IActionFilter, IOrderedFilter
        {
            public int Order => int.MaxValue;

            public void OnActionExecuting(ActionExecutingContext context)
            {
                if (watch.StopsBeforeTheAction)
                    context.Result = new StatusCodeResult(StatusCodes.Status418ImATeapot);
            }

            public void OnActionExecuted(ActionExecutedContext context)
            {
            }
        }
    }
}
