using System.Diagnostics;
using System.Runtime.Versioning;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// The Log Removal card reads the per-datasource log counts. When the log count child stalls on a log mount and the
/// person closes the page, the request must end and must end the child, whether the page closes before the child
/// starts or while it runs, so each reload does not leave another child running. The stand-in child is a shell
/// script; the shipped image is Linux.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class ServiceCountsClosedPageTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [LinuxFact]
    public async Task ClosingThePage_EndsTheCountRequestAndItsChildAsync()
    {
        var wrong = new List<string>();
        foreach (var closeWhileRunning in new[] { false, true })
        {
            using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture();
            var root = Path.GetDirectoryName(fixture.AlphaLogPath)!;
            var pidFile = Path.Combine(root, "child.pid");
            // The path resolver stand-in names the log manager binary after the method that resolves it.
            var child = Path.Combine(root, nameof(IPathResolver.GetRustLogManagerPath));
            File.WriteAllText(child, $"#!/bin/sh\necho $$ > '{pidFile}'\nexec sleep 600\n");
            File.SetUnixFileMode(child, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            using var page = new CancellationTokenSource();
            fixture.Controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { RequestAborted = page.Token }
            };
            if (!closeWhileRunning)
            {
                await page.CancelAsync();
            }

            var request = CallWithRequestToken(fixture.Controller, page.Token);
            var pid = await ReadChildPidAsync(pidFile, request);
            try
            {
                if (closeWhileRunning)
                {
                    await page.CancelAsync();
                }

                var ended = await Task.WhenAny(request, Task.Delay(Bound)) == request;
                var childGone = pid == null || await ExitedAsync(pid.Value);
                if (!ended || !childGone)
                {
                    wrong.Add($"page closed {(closeWhileRunning ? "while the child ran" : "before the child started")}: "
                        + $"request {(ended ? "ended" : "still waiting")}, child {(childGone ? "ended" : "still running")}");
                }
            }
            finally
            {
                // A request still running starts the next datasource's child once this one ends, so each child it
                // starts is ended until the request returns.
                for (var datasource = 0; datasource < 4 && !request.IsCompleted; datasource++)
                {
                    if (await ReadChildPidAsync(pidFile, request) is { } running && Directory.Exists($"/proc/{running}"))
                    {
                        using var leftover = Process.GetProcessById(running);
                        leftover.Kill();
                        await leftover.WaitForExitAsync();
                    }
                    await Task.WhenAny(request, Task.Delay(TimeSpan.FromSeconds(2)));
                }
            }
        }

        Assert.True(wrong.Count == 0,
            $"the log count GET kept going after the page closed, {Bound.TotalSeconds:0} s later: " + string.Join("; ", wrong));
    }

    // Calls the action the way ASP.NET does, with the request's abort token for any token parameter it declares.
    private static Task CallWithRequestToken(LogsController controller, CancellationToken cancellationToken)
    {
        var action = typeof(LogsController).GetMethod(nameof(LogsController.GetServiceCountsByDatasourceAsync))!;
        var arguments = action.GetParameters()
            .Select(parameter => parameter.ParameterType == typeof(CancellationToken) ? (object)cancellationToken : null)
            .ToArray();
        return (Task)action.Invoke(controller, arguments)!;
    }

    // The child writes its process id first, so a request that ends before starting it reads none.
    private static async Task<int?> ReadChildPidAsync(string pidFile, Task request)
    {
        var waited = Stopwatch.StartNew();
        while (waited.Elapsed < Bound && !request.IsCompleted)
        {
            if (File.Exists(pidFile) && int.TryParse((await File.ReadAllTextAsync(pidFile)).Trim(), out var pid))
            {
                return pid;
            }
            await Task.Delay(20);
        }

        return File.Exists(pidFile) && int.TryParse((await File.ReadAllTextAsync(pidFile)).Trim(), out var late) ? late : null;
    }

    private static async Task<bool> ExitedAsync(int pid)
    {
        var waited = Stopwatch.StartNew();
        while (waited.Elapsed < Bound)
        {
            if (!Directory.Exists($"/proc/{pid}"))
            {
                return true;
            }
            await Task.Delay(20);
        }

        return false;
    }
}
