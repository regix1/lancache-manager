using System.Reflection;
using LancacheManager.Controllers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;

namespace LancacheManager.Tests;

/// <summary>
/// An action that changes data, starts an operation or signs in must not stop when the browser goes away, so it
/// binds no request token. Only the actions that already followed the request's abort, and the posts that only
/// read, may take one.
/// </summary>
public sealed class WriteActionRequestTokenTests
{
    private static readonly HashSet<string> WriteVerbs = new(StringComparer.OrdinalIgnoreCase) { "POST", "PUT", "PATCH", "DELETE" };

    // Each of these stopped with the request before it took a token parameter, or changes nothing. A saved-login
    // sign-in has no time limit of its own and holds the session's login lock, so the request going away is what
    // ends one nobody answers.
    private static readonly HashSet<string> MayTakeTheRequestToken = new(StringComparer.Ordinal)
    {
        "PersistentPrefillController.StartLoginAsync",
        "DaemonControllerBase.StartPrefillAsync",
        "ScheduleController.TriggerRunAsync",
        "ScheduleController.TriggerAllAsync",
        "ScheduledPrefillConfigController.RunService",
        "StatsController.UpdateEvictionSettingsAsync",
        "DaemonControllerBase.GetCacheStatusAsync",
        "DownloadsController.GetBatchEventsAsync",
        "DownloadsController.GetByIdsAsync",
        "DataMigrationController.ValidateConnectionAsync",
        "ClientHostnamesController.ResolveAddressesAsync",
        "SteamApiKeysController.TestKeyAsync",
        "StatusCheckController.TestDomainAsync"
    };

    [Fact]
    public void AWriteActionTakesNoRequestToken()
    {
        List<string> bound = typeof(CacheController).Assembly.GetTypes()
            .Where(type => typeof(ControllerBase).IsAssignableFrom(type))
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(method => method.GetCustomAttributes<HttpMethodAttribute>()
                .Any(attribute => attribute.HttpMethods.Any(WriteVerbs.Contains)))
            .Where(method => method.GetParameters().Any(parameter => parameter.ParameterType == typeof(CancellationToken)))
            .Select(method => $"{ControllerName(method.DeclaringType!)}.{method.Name}")
            .Where(name => !MayTakeTheRequestToken.Contains(name))
            .Distinct()
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();

        Assert.True(bound.Count == 0,
            "these actions change data but stop when the browser goes away, because they bind the request token: "
            + string.Join(", ", bound));
    }

    private static string ControllerName(Type type)
    {
        int arity = type.Name.IndexOf('`');
        return arity < 0 ? type.Name : type.Name[..arity];
    }
}
