namespace LancacheManager.Tests;

/// <summary>A test that runs a shell script as its child process, and the shipped image is Linux.</summary>
internal sealed class LinuxFactAttribute : FactAttribute
{
    public LinuxFactAttribute()
    {
        if (!OperatingSystem.IsLinux())
        {
            Skip = "The child is a shell script; runs on Linux only.";
        }
    }
}

/// <summary>A test case that runs a shell script as its child process, and the shipped image is Linux.</summary>
internal sealed class LinuxTheoryAttribute : TheoryAttribute
{
    public LinuxTheoryAttribute()
    {
        if (!OperatingSystem.IsLinux())
        {
            Skip = "The child is a shell script; runs on Linux only.";
        }
    }
}
