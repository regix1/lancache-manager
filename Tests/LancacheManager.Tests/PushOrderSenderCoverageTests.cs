using System.Text.RegularExpressions;

namespace LancacheManager.Tests;

/// <summary>
/// <see cref="LaterPushBesideAStalledWindowTests"/> proves, one case per class, that a later push still reaches the
/// windows that keep reading while one stopped window holds an earlier push. Every class that starts its pushes
/// through <c>PushOrder.Send</c> keeps such a push order for every window, so each one needs its case there.
/// </summary>
public sealed partial class PushOrderSenderCoverageTests
{
    private const string CoverageFile = "Tests/LancacheManager.Tests/LaterPushBesideAStalledWindowTests.cs";

    [Fact]
    public void EveryClassThatSendsThroughPushOrderHasACaseInTheStalledWindowTest()
    {
        var root = EndpointAuthorizationHost.FindRepositoryRoot();
        var senders = Directory.EnumerateFiles(Path.Combine(root, "Api", "LancacheManager"), "*.cs", SearchOption.AllDirectories)
            .Where(file => !IsBuildOutput(file))
            .Select(file => (File: file, Source: File.ReadAllText(file)))
            .Where(source => SendCall().IsMatch(source.Source))
            .Select(source => (
                Class: DeclaredClass().Match(source.Source).Groups["name"].Value,
                File: Path.GetRelativePath(root, source.File).Replace('\\', '/')))
            .ToList();
        Assert.True(senders.Count > 0, "found no class that sends through PushOrder.Send, so the search is broken");

        var covered = CoveredClass().Matches(File.ReadAllText(Path.Combine(root, CoverageFile)))
            .Select(match => match.Groups["name"].Value)
            .ToHashSet(StringComparer.Ordinal);
        var uncovered = senders.Where(sender => !covered.Contains(sender.Class))
            .Select(sender => $"{sender.Class} ({sender.File})")
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.True(
            uncovered.Count == 0,
            "these classes start pushes through PushOrder.Send but have no case in " + CoverageFile
            + ", so a later push of theirs may wait behind a window that stopped reading with nothing to catch it: "
            + string.Join(", ", uncovered));
    }

    internal static bool IsBuildOutput(string file)
    {
        var parts = file.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return parts.Contains("bin") || parts.Contains("obj");
    }

    internal static List<string> ApiFilesMatching(Regex pattern)
    {
        string api = Path.Combine(EndpointAuthorizationHost.FindRepositoryRoot(), "Api", "LancacheManager");
        return Directory
            .EnumerateFiles(api, "*.cs", SearchOption.AllDirectories)
            .Where(file => !IsBuildOutput(file))
            .Where(file => File.ReadLines(file).Any(line => pattern.IsMatch(line)))
            .Select(file => Path.GetFileNameWithoutExtension(file))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    [GeneratedRegex(@"\bPushOrder\.Send\(")]
    private static partial Regex SendCall();

    [GeneratedRegex(@"^\s*(?:(?:public|internal|sealed|static|partial|abstract)\s+)*class\s+(?<name>\w+)", RegexOptions.Multiline)]
    private static partial Regex DeclaredClass();

    [GeneratedRegex(@"\[typeof\((?<name>\w+)\)\]")]
    private static partial Regex CoveredClass();
}
