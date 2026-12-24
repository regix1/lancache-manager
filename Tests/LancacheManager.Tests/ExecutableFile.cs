using System.Diagnostics;

namespace LancacheManager.Tests;

internal static class ExecutableFile
{
    /// <summary>
    /// Writes a script that a test on Linux starts. The bytes go through a child shell, so this process never holds the
    /// file open for writing. When it does, a process that another test starts at that moment inherits the open handle
    /// until its own program loads, and Linux refuses to start the script in that time with "Text file busy".
    /// </summary>
    public static void Write(string path, string script)
    {
        using Process writer = Process.Start(new ProcessStartInfo("/bin/sh")
        {
            ArgumentList = { "-c", "cat > \"$0\" && chmod 700 \"$0\"", path },
            UseShellExecute = false,
            RedirectStandardInput = true
        })!;
        writer.StandardInput.Write(script);
        writer.StandardInput.Close();
        writer.WaitForExit();
        Assert.True(writer.ExitCode == 0, $"writing {path} exited with {writer.ExitCode}");
    }
}
