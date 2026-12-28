// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace CheckCancellationTokens;

internal static class SdkAnalyzerRunner
{
    private const string Ca1068Id = "CA1068";
    private const string Ca2016Id = "CA2016";

    internal static async Task<RuleRunResult> RunProjectAnalyzersAsync(
        Project project,
        Compilation compilation,
        string repoRoot,
        CancellationToken cancellationToken)
    {
        var failures = new List<string>();
        var analyzers = new List<DiagnosticAnalyzer>();

        foreach (AnalyzerReference reference in project.AnalyzerReferences)
        {
            if (reference is UnresolvedAnalyzerReference unresolved)
            {
                failures.Add($"{project.Name}: unresolved analyzer reference '{unresolved.FullPath}'");
                continue;
            }

            if (reference is AnalyzerFileReference fileReference)
            {
                // Only the .NET analyzers carry CA1068/CA2016. Newer SDKs ship code-style and Razor
                // analyzers built against a later Roslyn than this tool references, so they cannot load here.
                if (!fileReference.FullPath.EndsWith("NetAnalyzers.dll", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                fileReference.AnalyzerLoadFailed += (_, eventArgs) =>
                {
                    lock (failures)
                    {
                        failures.Add($"{project.Name}: analyzer load failed for '{fileReference.FullPath}': {eventArgs.Message}");
                    }
                };
            }

            ImmutableArray<DiagnosticAnalyzer> loaded = reference.GetAnalyzers(LanguageNames.CSharp);
            foreach (DiagnosticAnalyzer analyzer in loaded)
            {
                if (SupportsTargetRule(analyzer))
                {
                    analyzers.Add(analyzer);
                }
            }
        }

        if (failures.Count > 0)
        {
            return new RuleRunResult([], failures);
        }

        return await ExecuteAnalyzersAsync(
            project.Name,
            compilation,
            analyzers,
            project.AnalyzerOptions,
            repoRoot,
            includeAllTrees: false,
            cancellationToken);
    }

    internal static async Task<RuleRunResult> RunFixtureAnalyzersAsync(
        Compilation compilation,
        string sdkRootPath,
        string repoRoot,
        CancellationToken cancellationToken)
    {
        string analyzersDirectory = Path.Combine(sdkRootPath, "Sdks", "Microsoft.NET.Sdk", "analyzers");
        if (!Directory.Exists(analyzersDirectory))
        {
            return new RuleRunResult(
                [],
                [$"fixtures: SDK analyzers directory not found at '{analyzersDirectory}' (needed for {Ca1068Id}/{Ca2016Id})"]);
        }

        string[] analyzerDlls = Directory.GetFiles(analyzersDirectory, "*NetAnalyzers.dll");
        if (analyzerDlls.Length == 0)
        {
            return new RuleRunResult(
                [],
                [$"fixtures: no *NetAnalyzers.dll found in '{analyzersDirectory}' (needed for {Ca1068Id}/{Ca2016Id})"]);
        }

        var loader = new SdkAnalyzerAssemblyLoader();
        loader.AddDependencyLocation(analyzersDirectory);

        var failures = new List<string>();
        var analyzers = new List<DiagnosticAnalyzer>();

        foreach (string dllPath in analyzerDlls)
        {
            var fileReference = new AnalyzerFileReference(dllPath, loader);
            fileReference.AnalyzerLoadFailed += (_, eventArgs) =>
            {
                lock (failures)
                {
                    failures.Add($"fixtures: analyzer load failed for '{dllPath}': {eventArgs.Message}");
                }
            };

            ImmutableArray<DiagnosticAnalyzer> loaded = fileReference.GetAnalyzers(LanguageNames.CSharp);
            foreach (DiagnosticAnalyzer analyzer in loaded)
            {
                if (SupportsTargetRule(analyzer))
                {
                    analyzers.Add(analyzer);
                }
            }
        }

        if (failures.Count > 0)
        {
            return new RuleRunResult([], failures);
        }

        return await ExecuteAnalyzersAsync(
            "fixtures",
            compilation,
            analyzers,
            analyzerOptions: null,
            repoRoot,
            includeAllTrees: true,
            cancellationToken);
    }

    private static async Task<RuleRunResult> ExecuteAnalyzersAsync(
        string projectName,
        Compilation compilation,
        List<DiagnosticAnalyzer> analyzers,
        AnalyzerOptions? analyzerOptions,
        string repoRoot,
        bool includeAllTrees,
        CancellationToken cancellationToken)
    {
        var failures = new List<string>();
        List<DiagnosticAnalyzer> distinctAnalyzers = analyzers
            .GroupBy(analyzer => analyzer.GetType())
            .Select(group => group.First())
            .ToList();

        bool hasCa1068 = distinctAnalyzers.Any(a => a.SupportedDiagnostics.Any(d => d.Id == Ca1068Id));
        bool hasCa2016 = distinctAnalyzers.Any(a => a.SupportedDiagnostics.Any(d => d.Id == Ca2016Id));

        if (!hasCa1068 || !hasCa2016)
        {
            var missing = new List<string>(2);
            if (!hasCa1068)
            {
                missing.Add(Ca1068Id);
            }

            if (!hasCa2016)
            {
                missing.Add(Ca2016Id);
            }

            failures.Add($"{projectName}: missing required SDK analyzer(s): {string.Join(", ", missing)}");
            return new RuleRunResult([], failures);
        }

        var forcedOptions = new Dictionary<string, ReportDiagnostic>(compilation.Options.SpecificDiagnosticOptions)
        {
            [Ca1068Id] = ReportDiagnostic.Warn,
            [Ca2016Id] = ReportDiagnostic.Warn
        };

        Compilation forcedCompilation = compilation.WithOptions(
            compilation.Options.WithSpecificDiagnosticOptions(forcedOptions));

        CompilationWithAnalyzers withAnalyzers = analyzerOptions is null
            ? forcedCompilation.WithAnalyzers([.. distinctAnalyzers])
            : forcedCompilation.WithAnalyzers([.. distinctAnalyzers], analyzerOptions);

        ImmutableArray<Diagnostic> diagnostics = await withAnalyzers.GetAnalyzerDiagnosticsAsync(cancellationToken);

        var violations = new List<Violation>();
        foreach (Diagnostic diagnostic in diagnostics)
        {
            if (diagnostic.Id == "AD0001")
            {
                failures.Add($"{projectName}: analyzer exception ({diagnostic.Id}): {NormalizeMessage(diagnostic.GetMessage(CultureInfo.InvariantCulture))}");
                continue;
            }

            if (diagnostic.Id is not (Ca1068Id or Ca2016Id))
            {
                continue;
            }

            if (!diagnostic.Location.IsInSource || diagnostic.Location.SourceTree is null)
            {
                continue;
            }

            SyntaxTree tree = diagnostic.Location.SourceTree;
            string relativePath = CancellationRules.ToRelativePath(tree.FilePath, repoRoot);
            if (!includeAllTrees && !CancellationRules.IsCheckedProjectSourcePath(relativePath))
            {
                continue;
            }

            FileLinePositionSpan span = diagnostic.Location.GetLineSpan();
            SyntaxNode root = await tree.GetRootAsync(cancellationToken);
            SyntaxNode node = root.FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true);
            string member = CancellationRules.GetMemberKey(node);

            string ruleId = diagnostic.Id == Ca1068Id ? "CT02" : "CT04";
            string instead = diagnostic.Id == Ca1068Id
                ? "move 'cancellationToken' to the last parameter position"
                : "forward the in-scope CancellationToken to this call";

            violations.Add(new Violation(
                ruleId,
                relativePath,
                span.StartLinePosition.Line + 1,
                span.StartLinePosition.Character + 1,
                member,
                NormalizeMessage(diagnostic.GetMessage(CultureInfo.InvariantCulture)),
                instead));
        }

        return new RuleRunResult(violations, failures);
    }

    private static bool SupportsTargetRule(DiagnosticAnalyzer analyzer)
    {
        foreach (DiagnosticDescriptor descriptor in analyzer.SupportedDiagnostics)
        {
            if (descriptor.Id is Ca1068Id or Ca2016Id)
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizeMessage(string message)
    {
        string singleLine = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        while (singleLine.Contains("  ", StringComparison.Ordinal))
        {
            singleLine = singleLine.Replace("  ", " ", StringComparison.Ordinal);
        }

        return singleLine;
    }

    private sealed class SdkAnalyzerAssemblyLoader : IAnalyzerAssemblyLoader
    {
        private readonly HashSet<string> _directories = new(StringComparer.OrdinalIgnoreCase);
        private bool _resolverAttached;

        public void AddDependencyLocation(string fullPath)
        {
            string? directory = Directory.Exists(fullPath) ? fullPath : Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory))
            {
                _directories.Add(directory);
            }

            if (!_resolverAttached)
            {
                AssemblyLoadContext.Default.Resolving += ResolveDependency;
                _resolverAttached = true;
            }
        }

        public Assembly LoadFromPath(string fullPath)
        {
            AddDependencyLocation(fullPath);
            return AssemblyLoadContext.Default.LoadFromAssemblyPath(fullPath);
        }

        private Assembly? ResolveDependency(AssemblyLoadContext context, AssemblyName name)
        {
            if (string.IsNullOrEmpty(name.Name))
            {
                return null;
            }

            foreach (string directory in _directories)
            {
                string candidate = Path.Combine(directory, name.Name + ".dll");
                if (File.Exists(candidate))
                {
                    return context.LoadFromAssemblyPath(candidate);
                }
            }

            return null;
        }
    }
}
