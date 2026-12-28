// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Globalization;

namespace CheckCancellationTokens;

internal static class RecordFileParser
{
    internal static readonly HashSet<string> ValidRuleIds = new(StringComparer.Ordinal)
    {
        "CT01",
        "CT02",
        "CT04",
        "CT05",
        "CT06",
        "CT07",
        "CT08",
        "CT09",
        "CT10",
        "CT11"
    };

    internal static ParsedRecordLine? TrySplitLine(string line, int lineNumber, out string? error)
    {
        error = null;
        string trimmed = line.Trim();
        if (trimmed.Length == 0 || trimmed[0] == '#')
        {
            return null;
        }

        string[] parts = trimmed.Split((char[]?)null, 4, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 3)
        {
            error = $"line {lineNumber}: expected 'CTnn  relative/path.cs  Type.Member  <value>'";
            return null;
        }

        string ruleId = parts[0];
        string relativePath = parts[1];
        string member = parts[2];

        if (!ValidRuleIds.Contains(ruleId))
        {
            error = $"line {lineNumber}: unknown rule id '{ruleId}'";
            return null;
        }

        string trailing = parts.Length == 4 ? parts[3] : string.Empty;
        string normalizedPath = relativePath.Replace('\\', '/');
        return new ParsedRecordLine(ruleId, normalizedPath, member, trailing, lineNumber);
    }

    internal static HashSet<MemberRuleKey> LoadAllowlist(string path, out List<string> errors)
    {
        var entries = new HashSet<MemberRuleKey>();
        errors = [];

        if (!File.Exists(path))
        {
            errors.Add($"Allowlist file not found: {path}");
            return entries;
        }

        string[] lines = File.ReadAllLines(path);
        for (int i = 0; i < lines.Length; i++)
        {
            ParsedRecordLine? parsed = TrySplitLine(lines[i], i + 1, out string? parseError);
            if (parseError is not null)
            {
                errors.Add($"{path}: {parseError}");
                continue;
            }

            if (parsed is null)
            {
                continue;
            }

            if (parsed.Trailing.Length == 0)
            {
                errors.Add($"{path}: line {parsed.LineNumber}: allowlist entry for {parsed.RuleId} {parsed.RelativePath} {parsed.Member} is missing a reason");
                continue;
            }

            entries.Add(new MemberRuleKey(parsed.RuleId, parsed.RelativePath, parsed.Member));
        }

        return entries;
    }

    internal static Dictionary<MemberRuleKey, int> LoadBaseline(string path, out List<string> errors)
    {
        var entries = new Dictionary<MemberRuleKey, int>();
        errors = [];

        if (!File.Exists(path))
        {
            return entries;
        }

        string[] lines = File.ReadAllLines(path);
        for (int i = 0; i < lines.Length; i++)
        {
            ParsedRecordLine? parsed = TrySplitLine(lines[i], i + 1, out string? parseError);
            if (parseError is not null)
            {
                errors.Add($"{path}: {parseError}");
                continue;
            }

            if (parsed is null)
            {
                continue;
            }

            if (!int.TryParse(parsed.Trailing, NumberStyles.None, CultureInfo.InvariantCulture, out int count) || count <= 0)
            {
                errors.Add($"{path}: line {parsed.LineNumber}: baseline count must be a positive integer, got '{parsed.Trailing}'");
                continue;
            }

            var key = new MemberRuleKey(parsed.RuleId, parsed.RelativePath, parsed.Member);
            if (!entries.TryAdd(key, count))
            {
                errors.Add($"{path}: line {parsed.LineNumber}: duplicate baseline entry for {parsed.RuleId} {parsed.RelativePath} {parsed.Member}");
            }
        }

        return entries;
    }

    internal static void WriteBaseline(string path, IReadOnlyList<Violation> violations)
    {
        var counts = new Dictionary<MemberRuleKey, int>();
        foreach (Violation violation in violations)
        {
            var key = new MemberRuleKey(violation.RuleId, violation.RelativePath, violation.Member);
            counts.TryGetValue(key, out int current);
            counts[key] = current + 1;
        }

        List<BaselineEntry> sorted = counts
            .Select(pair => new BaselineEntry(pair.Key.RuleId, pair.Key.RelativePath, pair.Key.Member, pair.Value))
            .OrderBy(entry => entry.RuleId, StringComparer.Ordinal)
            .ThenBy(entry => entry.RelativePath, StringComparer.Ordinal)
            .ThenBy(entry => entry.Member, StringComparer.Ordinal)
            .ToList();

        var lines = new List<string>(sorted.Count + 2)
        {
            "# Cancellation token baseline (written by --write-baseline)",
            "# Format: CTnn  relative/path.cs  Type.Member  count"
        };

        foreach (BaselineEntry entry in sorted)
        {
            lines.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"{entry.RuleId}  {entry.RelativePath}  {entry.Member}  {entry.Count}"));
        }

        string? parentDir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        File.WriteAllText(path, string.Join('\n', lines) + "\n");
    }
}
