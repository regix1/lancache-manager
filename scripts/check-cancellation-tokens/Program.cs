// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Diagnostics;
using System.Globalization;
using Microsoft.Build.Locator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;

namespace CheckCancellationTokens;

internal static class Program
{
    internal static readonly (string Folder, string ProjectFilePath, bool GroupBySubfolder)[] RequiredProjects =
    [
        ("Api/LancacheManager", "Api/LancacheManager/LancacheManager.csproj", true),
        ("Tests/LancacheManager.Tests", "Tests/LancacheManager.Tests/LancacheManager.Tests.csproj", false)
    ];

    internal static async Task<int> Main(string[] args)
    {
        bool selfTest = args.Contains("--self-test", StringComparer.Ordinal);
        bool writeBaseline = args.Contains("--write-baseline", StringComparer.Ordinal);

        foreach (string arg in args)
        {
            if (arg is not ("--self-test" or "--write-baseline"))
            {
                await Console.Error.WriteLineAsync($"Unknown argument '{arg}'. Supported options: --self-test, --write-baseline");
                return 1;
            }
        }

        string? repoRoot = FindRepoRoot();
        if (repoRoot is null)
        {
            await Console.Error.WriteLineAsync("Could not locate repository root containing lancache-manager.sln.");
            return 1;
        }

        using var shutdownCts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            shutdownCts.Cancel();
        };

        VisualStudioInstance instance = MSBuildLocator.RegisterDefaults();

        if (selfTest)
        {
            return await SelfTestRunner.RunAsync(repoRoot, instance.MSBuildPath, shutdownCts.Token);
        }

        return await RunSolutionCheckAsync(repoRoot, writeBaseline, shutdownCts.Token);
    }

    private static async Task<int> RunSolutionCheckAsync(
        string repoRoot,
        bool writeBaseline,
        CancellationToken cancellationToken)
    {
        Stopwatch stopwatch = Stopwatch.StartNew();

        string allowlistPath = Path.Combine(repoRoot, "scripts", "cancellation-allowlist.txt");
        HashSet<MemberRuleKey> allowlist = RecordFileParser.LoadAllowlist(allowlistPath, out List<string> allowlistErrors);
        if (allowlistErrors.Count > 0)
        {
            foreach (string error in allowlistErrors)
            {
                await Console.Error.WriteLineAsync($"Allowlist error: {error}");
            }

            return 1;
        }

        string solutionPath = Path.Combine(repoRoot, "lancache-manager.sln");
        if (!File.Exists(solutionPath))
        {
            await Console.Error.WriteLineAsync($"Solution file not found: {solutionPath}");
            return 1;
        }

        var workspaceFailures = new List<string>();
        using MSBuildWorkspace workspace = MSBuildWorkspace.Create(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["SkipRustBuild"] = "true"
            });

        workspace.RegisterWorkspaceFailedHandler(eventArgs =>
        {
            if (eventArgs.Diagnostic.Kind == WorkspaceDiagnosticKind.Failure)
            {
                lock (workspaceFailures)
                {
                    workspaceFailures.Add(eventArgs.Diagnostic.Message);
                }
            }
        });

        Solution solution = await workspace.OpenSolutionAsync(solutionPath, cancellationToken: cancellationToken);
        if (workspaceFailures.Count > 0)
        {
            await Console.Error.WriteLineAsync($"Workspace failed to load lancache-manager.sln ({workspaceFailures.Count} failure(s)):");
            foreach (string failure in workspaceFailures)
            {
                await Console.Error.WriteLineAsync($"  {failure}");
            }

            return 1;
        }

        var targetProjects = new List<Project>(RequiredProjects.Length);
        foreach ((string folder, string projectFilePath, _) in RequiredProjects)
        {
            Project? project = solution.Projects.FirstOrDefault(
                p => p.FilePath is not null
                    && string.Equals(
                        CancellationRules.ToRelativePath(p.FilePath, repoRoot),
                        projectFilePath,
                        StringComparison.OrdinalIgnoreCase));
            if (project is null)
            {
                await Console.Error.WriteLineAsync($"Required project '{folder}' ({projectFilePath}) is missing from lancache-manager.sln.");
                return 1;
            }

            targetProjects.Add(project);
        }

        var rawViolations = new List<Violation>();
        foreach (Project project in targetProjects)
        {
            Compilation? compilation = await project.GetCompilationAsync(cancellationToken);
            if (compilation is null)
            {
                await Console.Error.WriteLineAsync($"{project.Name}: failed to obtain compilation.");
                return 1;
            }

            List<Diagnostic> compileErrors = compilation
                .GetDiagnostics(cancellationToken)
                .Where(d => d.Severity == DiagnosticSeverity.Error)
                .ToList();

            if (compileErrors.Count > 0)
            {
                await Console.Error.WriteLineAsync($"{project.Name}: compilation failed with {compileErrors.Count} error(s):");
                foreach (Diagnostic error in compileErrors.Take(20))
                {
                    await Console.Error.WriteLineAsync($"  {error}");
                }

                return 1;
            }

            RuleRunResult sdkResult = await SdkAnalyzerRunner.RunProjectAnalyzersAsync(
                project,
                compilation,
                repoRoot,
                cancellationToken);
            if (sdkResult.Failures.Count > 0)
            {
                foreach (string failure in sdkResult.Failures)
                {
                    await Console.Error.WriteLineAsync(failure);
                }

                return 1;
            }

            rawViolations.AddRange(sdkResult.Violations);
            rawViolations.AddRange(CancellationRules.EvaluateCompilation(
                compilation,
                repoRoot,
                allowlist,
                includeAllTrees: false,
                cancellationToken));
        }

        List<Violation> violations = CancellationRules.DeduplicateAndFilter(rawViolations, allowlist);
        string baselinePath = Path.Combine(repoRoot, "scripts", "cancellation-baseline.txt");
        string reportPath = Path.Combine(repoRoot, ".claude", "cancellation-report.txt");

        if (writeBaseline)
        {
            RecordFileParser.WriteBaseline(baselinePath, violations);
            ReportWriter.WriteReport(reportPath, violations, new HashSet<int>());
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"Wrote baseline ({violations.Count} violations) to scripts/cancellation-baseline.txt in {stopwatch.Elapsed.TotalSeconds:F1}s."));
            return 0;
        }

        Dictionary<MemberRuleKey, int> baseline = RecordFileParser.LoadBaseline(baselinePath, out List<string> baselineErrors);
        if (baselineErrors.Count > 0)
        {
            foreach (string error in baselineErrors)
            {
                await Console.Error.WriteLineAsync($"Baseline error: {error}");
            }

            return 1;
        }

        var indicesByKey = new Dictionary<MemberRuleKey, List<int>>();
        for (int i = 0; i < violations.Count; i++)
        {
            Violation violation = violations[i];
            var key = new MemberRuleKey(violation.RuleId, violation.RelativePath, violation.Member);
            if (!indicesByKey.TryGetValue(key, out List<int>? list))
            {
                list = [];
                indicesByKey[key] = list;
            }

            list.Add(i);
        }

        var newIndices = new HashSet<int>();
        var aboveBaseline = new List<string>();
        var belowBaseline = new List<string>();

        var allKeys = new HashSet<MemberRuleKey>(indicesByKey.Keys);
        foreach (MemberRuleKey baselineKey in baseline.Keys)
        {
            allKeys.Add(baselineKey);
        }

        foreach (MemberRuleKey key in allKeys
                     .OrderBy(k => k.RuleId, StringComparer.Ordinal)
                     .ThenBy(k => k.RelativePath, StringComparer.Ordinal)
                     .ThenBy(k => k.Member, StringComparer.Ordinal))
        {
            int observedCount = indicesByKey.TryGetValue(key, out List<int>? indices) ? indices.Count : 0;
            baseline.TryGetValue(key, out int baselineCount);

            if (observedCount > baselineCount)
            {
                if (indices is not null)
                {
                    for (int idx = baselineCount; idx < indices.Count; idx++)
                    {
                        newIndices.Add(indices[idx]);
                    }
                }

                aboveBaseline.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"  NEW    {key.RuleId}  {key.RelativePath}  {key.Member}  (found {observedCount}, baseline {baselineCount})"));
            }
            else if (observedCount < baselineCount)
            {
                belowBaseline.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"  STALE  {key.RuleId}  {key.RelativePath}  {key.Member}  (found {observedCount}, baseline {baselineCount}) — run --write-baseline to update"));
            }
        }

        ReportWriter.WriteReport(reportPath, violations, newIndices);

        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Checked {targetProjects.Count} projects in {stopwatch.Elapsed.TotalSeconds:F1}s: {violations.Count} total violation(s), {newIndices.Count} new, {belowBaseline.Count} below baseline."));

        if (aboveBaseline.Count > 0 || belowBaseline.Count > 0)
        {
            if (aboveBaseline.Count > 0)
            {
                await Console.Error.WriteLineAsync($"Violations above baseline ({aboveBaseline.Count} member(s)):");
                foreach (string line in aboveBaseline)
                {
                    await Console.Error.WriteLineAsync(line);
                }
            }

            if (belowBaseline.Count > 0)
            {
                await Console.Error.WriteLineAsync($"Baseline counts higher than actual ({belowBaseline.Count} member(s)); run --write-baseline:");
                foreach (string line in belowBaseline)
                {
                    await Console.Error.WriteLineAsync(line);
                }
            }

            await Console.Error.WriteLineAsync("Full report written to .claude/cancellation-report.txt");
            return 1;
        }

        return 0;
    }

    private static string? FindRepoRoot()
    {
        foreach (string start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            DirectoryInfo? dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "lancache-manager.sln")))
                {
                    return dir.FullName;
                }

                dir = dir.Parent;
            }
        }

        return null;
    }
}
