// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Globalization;

namespace CheckCancellationTokens;

internal static class ReportWriter
{
    internal static void WriteReport(
        string reportPath,
        IReadOnlyList<Violation> sortedViolations,
        IReadOnlySet<int> newIndices)
    {
        string? directory = Path.GetDirectoryName(reportPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var lines = new List<string>(sortedViolations.Count + 32);
        var byRule = new Dictionary<string, int>(StringComparer.Ordinal);
        var byFolder = new Dictionary<string, int>(StringComparer.Ordinal);

        for (int i = 0; i < sortedViolations.Count; i++)
        {
            Violation violation = sortedViolations[i];
            string marker = newIndices.Contains(i) ? "  NEW" : string.Empty;
            lines.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"{violation.RelativePath}:{violation.Line}:{violation.Column}  {violation.RuleId}  {violation.What}  {violation.Instead}{marker}"));

            byRule.TryGetValue(violation.RuleId, out int ruleCount);
            byRule[violation.RuleId] = ruleCount + 1;

            string folder = GetTopFolder(violation.RelativePath);
            byFolder.TryGetValue(folder, out int folderCount);
            byFolder[folder] = folderCount + 1;
        }

        if (lines.Count > 0)
        {
            lines.Add(string.Empty);
        }

        lines.Add("Counts by rule:");
        foreach (string ruleId in RecordFileParser.ValidRuleIds.OrderBy(id => id, StringComparer.Ordinal))
        {
            byRule.TryGetValue(ruleId, out int count);
            lines.Add(string.Create(CultureInfo.InvariantCulture, $"  {ruleId}  {count}"));
        }

        lines.Add(string.Create(CultureInfo.InvariantCulture, $"  Total  {sortedViolations.Count}"));
        lines.Add(string.Empty);
        lines.Add("Counts by folder:");
        foreach (KeyValuePair<string, int> pair in byFolder.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            lines.Add(string.Create(CultureInfo.InvariantCulture, $"  {pair.Key}  {pair.Value}"));
        }

        File.WriteAllText(reportPath, string.Join('\n', lines) + "\n");
    }

    private static string GetTopFolder(string relativePath)
    {
        foreach ((string folder, _, bool groupBySubfolder) in Program.RequiredProjects)
        {
            string prefix = folder + "/";
            if (relativePath.StartsWith(prefix, StringComparison.Ordinal))
            {
                if (!groupBySubfolder)
                {
                    return folder;
                }

                string rest = relativePath[prefix.Length..];
                int slash = rest.IndexOf('/');
                return slash >= 0 ? prefix + rest[..slash] : folder;
            }
        }

        int firstSlash = relativePath.IndexOf('/');
        return firstSlash >= 0 ? relativePath[..firstSlash] : relativePath;
    }
}
