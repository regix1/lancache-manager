using System.Reflection;
using LancacheManager.Core.Services;

namespace LancacheManager.Tests;

internal static class DaemonTestMethods
{
    internal static async Task InvokePrivateHandlerAsync(
        PrefillDaemonServiceBase daemon,
        string methodName,
        params object?[] args)
    {
        var method = typeof(PrefillDaemonServiceBase).GetMethod(
            methodName,
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException(
                $"{methodName} not found on {nameof(PrefillDaemonServiceBase)}");
        // Reflection binds no optional parameter, so each one the caller leaves out gets its declared default.
        await (Task)method.Invoke(daemon,
            [.. args, .. method.GetParameters().Skip(args.Length).Select(parameter => parameter.DefaultValue)])!;
    }
}
