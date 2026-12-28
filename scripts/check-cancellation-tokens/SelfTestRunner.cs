// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace CheckCancellationTokens;

internal static class SelfTestRunner
{
    private static readonly string[] RequiredFixtures =
    [
        "CT01.cs",
        "CT02.cs",
        "CT04.cs",
        "CT05.cs",
        "CT06.cs",
        "CT06TestPath.cs",
        "CT07.cs",
        "CT08.cs",
        "CT09.cs",
        "CT10.cs",
        "CT11.cs"
    ];

    internal static async Task<int> RunAsync(
        string repoRoot,
        string sdkRootPath,
        CancellationToken cancellationToken)
    {
        string fixturesDir = Path.Combine(repoRoot, "scripts", "check-cancellation-tokens", "fixtures");
        if (!Directory.Exists(fixturesDir))
        {
            await Console.Error.WriteLineAsync($"Self-test failed: fixtures directory not found at '{fixturesDir}'.");
            return 1;
        }

        foreach (string requiredFile in RequiredFixtures)
        {
            string requiredPath = Path.Combine(fixturesDir, requiredFile);
            if (!File.Exists(requiredPath))
            {
                await Console.Error.WriteLineAsync($"Self-test failed: required fixture missing: '{requiredPath}'.");
                return 1;
            }
        }

        string[] fixtureFiles = Directory.GetFiles(fixturesDir, "*.cs")
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();

        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        var syntaxTrees = new List<SyntaxTree>(fixtureFiles.Length);
        var expectedCounts = new Dictionary<(string RelativePath, int Line, string RuleId), int>();
        var fixtureAllowlist = new HashSet<MemberRuleKey>();

        foreach (string filePath in fixtureFiles)
        {
            string source = await File.ReadAllTextAsync(filePath, cancellationToken);
            string fileName = Path.GetFileName(filePath);
            string treePath = string.Equals(fileName, "CT06TestPath.cs", StringComparison.Ordinal)
                ? Path.Combine(repoRoot, Program.RequiredProjects[1].Folder, fileName)
                : filePath;
            string relativePath = CancellationRules.ToRelativePath(treePath, repoRoot);
            syntaxTrees.Add(CSharpSyntaxTree.ParseText(source, parseOptions, path: treePath, cancellationToken: cancellationToken));

            string[] lines = source.Split('\n');
            int fileExpected = 0;
            for (int i = 0; i < lines.Length; i++)
            {
                string lineText = lines[i].TrimEnd('\r');
                int expectIndex = lineText.IndexOf("// expect:", StringComparison.OrdinalIgnoreCase);
                if (expectIndex >= 0)
                {
                    string markerText = lineText[(expectIndex + "// expect:".Length)..].Trim();
                    string[] tokens = markerText.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                    foreach (string ruleId in tokens)
                    {
                        if (!RecordFileParser.ValidRuleIds.Contains(ruleId))
                        {
                            await Console.Error.WriteLineAsync(
                                $"Self-test failed: invalid rule '{ruleId}' in {relativePath}:{i + 1}");
                            return 1;
                        }

                        (string, int, string) key = (relativePath, i + 1, ruleId);
                        expectedCounts.TryGetValue(key, out int count);
                        expectedCounts[key] = count + 1;
                        fileExpected++;
                    }
                }

                int allowIndex = lineText.IndexOf("// self-test-allowlist:", StringComparison.OrdinalIgnoreCase);
                if (allowIndex >= 0)
                {
                    string allowSpec = lineText[(allowIndex + "// self-test-allowlist:".Length)..].Trim();
                    string[] parts = allowSpec.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2 && RecordFileParser.ValidRuleIds.Contains(parts[0]))
                    {
                        fixtureAllowlist.Add(new MemberRuleKey(parts[0], relativePath, parts[1]));
                    }
                }
            }

            if (fileExpected == 0)
            {
                await Console.Error.WriteLineAsync($"Self-test failed: fixture {relativePath} has no '// expect:' markers.");
                return 1;
            }
        }

        List<MetadataReference> references = LoadProcessReferences();
        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName: "CancellationTokenFixtures",
            syntaxTrees: syntaxTrees,
            references: references,
            options: new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable));

        List<Diagnostic> compileErrors = compilation
            .GetDiagnostics(cancellationToken)
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToList();

        if (compileErrors.Count > 0)
        {
            await Console.Error.WriteLineAsync($"Self-test failed: fixtures have {compileErrors.Count} compile error(s):");
            foreach (Diagnostic error in compileErrors.Take(20))
            {
                await Console.Error.WriteLineAsync($"  {error}");
            }

            return 1;
        }

        RuleRunResult sdkResult = await SdkAnalyzerRunner.RunFixtureAnalyzersAsync(
            compilation,
            sdkRootPath,
            repoRoot,
            cancellationToken);
        if (sdkResult.Failures.Count > 0)
        {
            foreach (string failure in sdkResult.Failures)
            {
                await Console.Error.WriteLineAsync($"Self-test failed: {failure}");
            }

            return 1;
        }

        List<Violation> customViolations = CancellationRules.EvaluateCompilation(
            compilation,
            repoRoot,
            fixtureAllowlist,
            includeAllTrees: true,
            cancellationToken);

        List<Violation> reportedViolations = CancellationRules.DeduplicateAndFilter(
            sdkResult.Violations.Concat(customViolations),
            fixtureAllowlist);

        var reportedCounts = new Dictionary<(string RelativePath, int Line, string RuleId), int>();
        foreach (Violation violation in reportedViolations)
        {
            (string, int, string) key = (violation.RelativePath, violation.Line, violation.RuleId);
            reportedCounts.TryGetValue(key, out int count);
            reportedCounts[key] = count + 1;
        }

        var mismatches = new List<string>();
        foreach (KeyValuePair<(string RelativePath, int Line, string RuleId), int> expected in expectedCounts
                     .OrderBy(e => e.Key.RelativePath, StringComparer.Ordinal)
                     .ThenBy(e => e.Key.Line)
                     .ThenBy(e => e.Key.RuleId, StringComparer.Ordinal))
        {
            reportedCounts.TryGetValue(expected.Key, out int observed);
            if (observed < expected.Value)
            {
                mismatches.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"MISSING   {expected.Key.RelativePath}:{expected.Key.Line}  {expected.Key.RuleId} (expected {expected.Value}, got {observed})"));
            }
        }

        foreach (KeyValuePair<(string RelativePath, int Line, string RuleId), int> reported in reportedCounts
                     .OrderBy(a => a.Key.RelativePath, StringComparer.Ordinal)
                     .ThenBy(a => a.Key.Line)
                     .ThenBy(a => a.Key.RuleId, StringComparer.Ordinal))
        {
            expectedCounts.TryGetValue(reported.Key, out int expected);
            if (reported.Value > expected)
            {
                Violation sample = reportedViolations.First(v =>
                    v.RelativePath == reported.Key.RelativePath
                    && v.Line == reported.Key.Line
                    && v.RuleId == reported.Key.RuleId);
                mismatches.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"UNEXPECTED {reported.Key.RelativePath}:{reported.Key.Line}  {reported.Key.RuleId} ({sample.What})"));
            }
        }

        if (mismatches.Count > 0)
        {
            await Console.Error.WriteLineAsync($"Self-test failed with {mismatches.Count} mismatch(es):");
            foreach (string mismatch in mismatches)
            {
                await Console.Error.WriteLineAsync($"  {mismatch}");
            }

            return 1;
        }

        int totalExpected = expectedCounts.Values.Sum();
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Self-test passed: {fixtureFiles.Length} fixtures, {totalExpected} expected violations matched."));
        return 0;
    }

    private static List<MetadataReference> LoadProcessReferences()
    {
        var references = new List<MetadataReference>();
        if (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is string tpa)
        {
            foreach (string assemblyPath in tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                if (File.Exists(assemblyPath))
                {
                    references.Add(MetadataReference.CreateFromFile(assemblyPath));
                }
            }
        }

        return references;
    }
}
