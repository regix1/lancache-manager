namespace CheckCancellationTokens;

internal sealed record Violation(
    string RuleId,
    string RelativePath,
    int Line,
    int Column,
    string Member,
    string What,
    string Instead,
    bool BypassAllowlist = false);

internal sealed record MemberRuleKey(
    string RuleId,
    string RelativePath,
    string Member);

internal sealed record ParsedRecordLine(
    string RuleId,
    string RelativePath,
    string Member,
    string Trailing,
    int LineNumber);

internal sealed record BaselineEntry(
    string RuleId,
    string RelativePath,
    string Member,
    int Count);

internal sealed record RuleRunResult(
    IReadOnlyList<Violation> Violations,
    IReadOnlyList<string> Failures);
