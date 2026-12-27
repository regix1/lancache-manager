using LancacheManager.Security;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace LancacheManager.Tests;

/// <summary>
/// A page on another port of the same host can read the request token from its cookie and send it in the field of an
/// ordinary form, which the browser sends with the person's cookies. It cannot add a header. So on every POST route
/// that takes no JSON the token counts only in the header.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class RequestTokenInAFormTests
{
    [Fact]
    public async Task ATokenInAFormFieldChangesNothingAsync()
    {
        // Once the owner is signed in, a request stops after the token check and before the action, so no route does
        // its work here.
        var stop = new StopBeforeTheAction();
        using var host = new EndpointAuthorizationHost(testServices: services =>
            services.Configure<MvcOptions>(options => options.Filters.Add(stop)));
        using HttpClient owner = await host.CreateAdminClientAsync();
        stop.Active = true;
        string token = owner.DefaultRequestHeaders.GetValues(AntiforgeryToken.HeaderName).Single();
        owner.DefaultRequestHeaders.Remove(AntiforgeryToken.HeaderName);
        string field = host.Application.Services.GetRequiredService<IOptions<AntiforgeryOptions>>().Value.FormFieldName;
        string[] routes = host.Application.Services.GetRequiredService<IApiDescriptionGroupCollectionProvider>()
            .ApiDescriptionGroups.Items
            .SelectMany(group => group.Items)
            .Where(route => string.Equals(route.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase)
                && route.ActionDescriptor is ControllerActionDescriptor
                && !route.ActionDescriptor.FilterDescriptors.Any(entry => entry.Filter is IgnoreAntiforgeryTokenAttribute)
                && !route.ParameterDescriptions.Any(parameter => parameter.Source.Id == "Body"))
            .Select(route => GetRoutesStartNothingTests.Urls(route).First())
            .Distinct()
            .Order()
            .ToArray();
        Assert.Contains("api/accounts/wipe", routes);

        var accepted = new List<string>();
        var refused = new List<string>();
        foreach (string route in routes)
        {
            // A form of this kind reaches every route here, the theme upload included.
            using (var form = new MultipartFormDataContent { { new StringContent(token), field } })
            using (HttpResponseMessage answer = await owner.PostAsync(route, form))
            {
                if (Passed(answer))
                    accepted.Add($"/{route}");
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, route)
            {
                Content = new MultipartFormDataContent { { new StringContent("no token"), "other" } }
            };
            request.Headers.Add(AntiforgeryToken.HeaderName, token);
            using HttpResponseMessage own = await owner.SendAsync(request);
            if (!Passed(own))
                refused.Add($"/{route} ({(int)own.StatusCode})");
        }

        Assert.True(refused.Count == 0, "refused although the token came in the header: " + string.Join(", ", refused));
        Assert.True(
            accepted.Count == 0,
            $"{accepted.Count} of {routes.Length} routes accept the token from a form field: " + string.Join(", ", accepted));
    }

    /// <summary>Whether the request came as far as the action.</summary>
    private static bool Passed(HttpResponseMessage answer) => (int)answer.StatusCode == StatusCodes.Status418ImATeapot;

    /// <summary>Answers in place of the action. Resource filters run after every authorization filter.</summary>
    private sealed class StopBeforeTheAction : IResourceFilter
    {
        public bool Active { get; set; }

        public void OnResourceExecuting(ResourceExecutingContext context)
        {
            if (Active)
                context.Result = new StatusCodeResult(StatusCodes.Status418ImATeapot);
        }

        public void OnResourceExecuted(ResourceExecutedContext context)
        {
        }
    }
}
