using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// The downloadable API reference (docs-site/assets/api-reference.txt, generated from the app's OpenAPI document)
/// lists every route the OpenAPI document describes, so a reader of the reference sees each endpoint the app serves.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class ApiReferenceRouteListTests
{
    [Fact]
    public async Task TheDownloadableApiReferenceListsEveryDescribedRouteAsync()
    {
        // Found before the host starts: the host moves the working directory into its own throwaway tree, which
        // also has Api and Web folders.
        var referencePath = Path.Combine(EndpointAuthorizationHost.FindRepositoryRoot(), "docs-site", "assets", "api-reference.txt");
        using var host = new EndpointAuthorizationHost();
        using var client = host.Application.CreateClient();
        await host.AssertIsolationAsync(client);

        // The OpenAPI document is built from these descriptions, so they are the routes the reference is made from.
        var described = host.Application.Services.GetRequiredService<IApiDescriptionGroupCollectionProvider>()
            .ApiDescriptionGroups.Items
            .SelectMany(group => group.Items)
            .Where(description => description.HttpMethod is not null && description.RelativePath is not null)
            .Select(description => $"{description.HttpMethod!.ToUpperInvariant()} /{Parameterless(description.RelativePath!)}")
            .Distinct(StringComparer.Ordinal)
            .ToList();
        Assert.NotEmpty(described);

        var listed = File.ReadLines(referencePath)
            .Where(line => line.StartsWith("### ", StringComparison.Ordinal))
            .Select(line => Parameterless(line[4..].Trim()))
            .ToHashSet(StringComparer.Ordinal);

        var missing = described.Where(route => !listed.Contains(route)).OrderBy(route => route, StringComparer.Ordinal).ToList();
        Assert.True(missing.Count == 0,
            $"The downloadable API reference lacks {missing.Count} of the {described.Count} routes the app describes: "
            + string.Join(", ", missing));
    }

    // Route parameters compare by name only: "{id:guid}", "{id?}" and "{*path}" read as "{id}" and "{path}".
    private static string Parameterless(string route) =>
        Regex.Replace(route, @"\{\*{0,2}([^}:=?]+)[^}]*\}", "{$1}");
}
