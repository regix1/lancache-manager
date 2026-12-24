using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using LancacheManager.Core.Services;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Core.Services.UserPreferencesService;

namespace LancacheManager.Tests;

/// <summary>
/// An account that signs in has no stored preferences, and the page shows it the defaults, with 24-hour times.
/// The first setting it changes stores a row; every setting it did not touch must read as it did before.
/// </summary>
public sealed class FirstPreferenceKeepsTheClockFaceTests
{
    [Fact]
    public async Task TheFirstSettingAnAccountChangesMovesNoOtherSettingAsync()
    {
        await using UserPreferencesControllerTests.PreferencesDatabase database =
            await UserPreferencesControllerTests.PreferencesDatabase.CreateAsync();
        var service = new UserPreferencesService(NullLogger<UserPreferencesService>.Instance, database.Factory);

        PreferenceKey[] keys = Enum.GetValues<PreferenceKey>().Where(key => key != PreferenceKey.Unknown).ToArray();
        Assert.NotEmpty(keys);

        var wrong = new List<string>();
        foreach (PreferenceKey key in keys)
        {
            Guid sessionId = await database.AddSessionAsync(SessionType.Admin);
            Assert.Null(service.GetPreferences(sessionId));

            UserPreferencesDto? announced = await service.UpdatePreferenceAsync(sessionId, key, ChangedValue(key));

            Assert.NotNull(announced);
            wrong.AddRange(MovedSettings(announced, key).Select(moved => $"{key} first, as announced to the page: {moved}"));
            UserPreferencesDto? stored = service.GetPreferences(sessionId);
            Assert.NotNull(stored);
            wrong.AddRange(MovedSettings(stored, key).Select(moved => $"{key} first, after a reload: {moved}"));
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    [Fact]
    public async Task ARequestThatLeavesTheClockFaceOutKeeps24HourTimesAsync()
    {
        await using UserPreferencesControllerTests.PreferencesDatabase database =
            await UserPreferencesControllerTests.PreferencesDatabase.CreateAsync();
        var service = new UserPreferencesService(NullLogger<UserPreferencesService>.Instance, database.Factory);

        // The bodies as an outside program sends them to PUT /api/user-preferences and PATCH .../clock.
        UserPreferencesDto preferences = JsonSerializer.Deserialize<UserPreferencesDto>(
            """{"sharpCorners":true}""", JsonSerializerOptions.Web)!;
        ClockPreferences clock = JsonSerializer.Deserialize<ClockPreferences>(
            """{"useLocalTimezone":true}""", JsonSerializerOptions.Web)!;
        Guid fullSave = await database.AddSessionAsync(SessionType.Admin);
        Guid clockSave = await database.AddSessionAsync(SessionType.Admin);

        await service.SavePreferencesAsync(fullSave, preferences);
        await service.UpdateClockPreferencesAsync(clockSave, clock);

        var wrong = new List<string>();
        foreach ((string request, Guid sessionId) in new[] { ("a full save", fullSave), ("a clock save", clockSave) })
        {
            UserPreferencesDto? stored = service.GetPreferences(sessionId);
            Assert.NotNull(stored);
            if (!stored.Use24HourFormat)
            {
                wrong.Add($"{request} that names no 12-hour or 24-hour choice switched the times to the 12-hour clock");
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    private static List<string> MovedSettings(UserPreferencesDto after, PreferenceKey changed)
    {
        JsonObject shownBefore = JsonSerializer.SerializeToNode(UserPreferencesDto.Default())!.AsObject();
        JsonObject shownAfter = JsonSerializer.SerializeToNode(after)!.AsObject();
        return shownBefore
            .Where(setting => setting.Key != changed.ToString() && !JsonNode.DeepEquals(setting.Value, shownAfter[setting.Key]))
            .Select(setting => $"{setting.Key} went from {setting.Value?.ToJsonString() ?? "null"} to {shownAfter[setting.Key]?.ToJsonString() ?? "null"}")
            .ToList();
    }

    private static JsonElement ChangedValue(PreferenceKey key)
    {
        PropertyInfo setting = typeof(UserPreferencesDto).GetProperty(key.ToString())
            ?? throw new InvalidOperationException($"The preferences have no {key}.");
        object? shown = setting.GetValue(UserPreferencesDto.Default());
        return shown is bool flag
            ? JsonSerializer.SerializeToElement(!flag)
            : key switch
            {
                PreferenceKey.SelectedTheme => JsonSerializer.SerializeToElement("light-default"),
                PreferenceKey.RefreshRate => JsonSerializer.SerializeToElement("STANDARD"),
                PreferenceKey.RefreshRateLocked => JsonSerializer.SerializeToElement(true),
                PreferenceKey.AllowedTimeFormats => JsonSerializer.SerializeToElement(new[] { "server-24h" }),
                _ => JsonSerializer.SerializeToElement(4)
            };
    }
}
