using System.Text.Json;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// A bulk removal's warning names the services that never started as a list of keys. The warning is stored on the
/// repair record and in schedule history with the default serializer and read back after a restart; the browser
/// must still receive that value as an array of strings, which it labels one by one.
/// </summary>
public sealed class RunWarningServicesRoundTripTests
{
    [Fact]
    public void AStoredWarningsServicesList_ReachesTheBrowserAsAnArrayOfStrings()
    {
        var warning = new RunWarning(
            "common.notifications.warnings.servicesNotStarted",
            new Dictionary<string, object?>
            {
                ["failedCount"] = 2,
                ["serviceCount"] = 3,
                ["services"] = new List<string> { "wsus", "epicgames" }
            });

        var stored = JsonSerializer.Serialize(warning);
        var restored = JsonSerializer.Deserialize<RunWarning>(stored);
        var sent = JsonSerializer.SerializeToElement(restored, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var services = sent.GetProperty("context").GetProperty("services");
        Assert.Equal(JsonValueKind.Array, services.ValueKind);
        Assert.Equal(
            new List<string?> { "wsus", "epicgames" },
            services.EnumerateArray().Select(item => item.GetString()).ToList());
    }
}
