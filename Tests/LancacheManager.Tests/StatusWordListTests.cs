using System.Text.Json;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Models;

namespace LancacheManager.Tests;

public sealed class StatusWordListTests
{
    private static readonly string[] AllowedSections = ["words", "ownWords"];

    // Pins DaemonSessionHealth to the shared status word list in Web/scripts/status-words.json
    // so adding a new status word outside the fixed list fails both the .NET and frontend gates.
    [Fact]
    public void EveryDaemonSessionHealthMemberIsInTheStatusWordList()
    {
        AssertEnumMembersInStatusWordList<DaemonSessionHealth>(nameof(DaemonSessionHealth));
    }

    // Pins OperationStatus to the shared status word list in Web/scripts/status-words.json
    // so adding a new status word outside the fixed list fails both the .NET and frontend gates.
    [Fact]
    public void EveryOperationStatusMemberIsInTheStatusWordList()
    {
        AssertEnumMembersInStatusWordList<OperationStatus>(nameof(OperationStatus));
    }

    private static void AssertEnumMembersInStatusWordList<TEnum>(string enumName)
        where TEnum : struct, Enum
    {
        var allowed = ReadAllowedWords();
        var members = Enum.GetNames<TEnum>();

        Assert.NotEmpty(allowed);
        Assert.NotEmpty(members);

        var unexpected = members
            .Where(name => !allowed.Contains(name))
            .ToArray();

        Assert.True(
            unexpected.Length == 0,
            $"{enumName} contains status word(s) outside Web/scripts/status-words.json: {string.Join(", ", unexpected)}");
    }

    private static HashSet<string> ReadAllowedWords()
    {
        var listPath = Path.Combine(
            EndpointAuthorizationHost.FindRepositoryRoot(),
            "Web",
            "scripts",
            "status-words.json");
        using var document = JsonDocument.Parse(File.ReadAllText(listPath));

        var allowed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var section in AllowedSections)
        {
            foreach (var item in document.RootElement.GetProperty(section).EnumerateArray())
            {
                var word = item.GetString();
                if (!string.IsNullOrWhiteSpace(word))
                {
                    allowed.Add(word);
                }
            }
        }

        return allowed;
    }
}
