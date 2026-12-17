using System.Reflection;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// Every model helper that turns stored or received text into one of the app's enums promises a declared value
/// (or null, or Unknown) for text it does not recognize. <c>Enum.TryParse</c> also accepts a number and a
/// comma list of names, and hands back whatever value they add up to, declared or not, so a daemon progress
/// line or a state file holding "5" would carry a state no switch in the app knows.
/// </summary>
public sealed class EnumWireParsersReturnDeclaredValuesTests
{
    [Fact]
    public void EveryEnumParserAnswersANumberOrACommaListWithADeclaredValue()
    {
        MethodInfo[] parsers = typeof(PrefillProgressStateExtensions).Assembly
            .GetTypes()
            .Where(type => type.Namespace?.StartsWith("LancacheManager.Models", StringComparison.Ordinal) == true)
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Where(method => method.GetParameters() is [{ ParameterType: var parameter }] && parameter == typeof(string))
            .Where(method => ParsedEnum(method.ReturnType) is not null)
            .ToArray();

        Assert.Contains(
            parsers,
            method => method.DeclaringType == typeof(PrefillProgressStateExtensions)
                && method.Name == nameof(PrefillProgressStateExtensions.ParseOrUnknown));

        var problems = new List<string>();
        foreach (MethodInfo parser in parsers)
        {
            Type enumType = ParsedEnum(parser.ReturnType)!;
            long undeclared = Enum.GetValues(enumType).Cast<object>().Max(value => Convert.ToInt64(value)) + 1;
            string[] inputs = [undeclared.ToString(), string.Join(",", Enum.GetNames(enumType))];
            foreach (string input in inputs)
            {
                object? parsed;
                try
                {
                    parsed = parser.Invoke(null, [input]);
                }
                catch (TargetInvocationException)
                {
                    // A parser that refuses text it does not know hands no undeclared value onward.
                    continue;
                }

                if (parsed is not null && !Enum.IsDefined(enumType, parsed))
                {
                    problems.Add(
                        $"{parser.DeclaringType!.Name}.{parser.Name}(\"{input}\") returned {enumType.Name} value "
                        + $"{Convert.ToInt64(parsed)}, which is no declared {enumType.Name}");
                }
            }
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    private static Type? ParsedEnum(Type returnType)
    {
        Type type = Nullable.GetUnderlyingType(returnType) ?? returnType;
        return type.IsEnum ? type : null;
    }
}
