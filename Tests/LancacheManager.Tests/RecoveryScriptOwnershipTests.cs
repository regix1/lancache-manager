using System.Diagnostics;
using System.Text.RegularExpressions;

namespace LancacheManager.Tests;

/// <summary>
/// The owner of an installation runs the password recovery script on the host, and as root in the container. The app's
/// own user owns the data folder, so that script must not lie there, and the start script, which runs as root, must not
/// follow a link the app's user put there. The shipped scripts run here with their folders moved under a temporary one
/// and stand-ins for the commands that need root or Docker.
/// </summary>
public sealed partial class RecoveryScriptOwnershipTests : IDisposable
{
    private const string ScriptName = "reset-main-admin-password.sh";
    private const string AppUser = "1234:1234";

    private static readonly string _repository = EndpointAuthorizationHost.FindRepositoryRoot();

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lcm-recovery-script-{Guid.NewGuid():N}");
    private readonly string _bin;
    private readonly string _ownerLog;

    public RecoveryScriptOwnershipTests()
    {
        _bin = Path.Combine(_root, "bin");
        _ownerLog = Path.Combine(_root, "owners.log");
        foreach (string folder in new[] { "bin", "data/security", "scripts", "app/rust-processor", "logs", "cache", "etc" })
        {
            Directory.CreateDirectory(Path.Combine(_root, folder));
        }
        File.WriteAllText(_ownerLog, string.Empty);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task TheScriptRootRunsInTheContainerIsNotTheAppUsersAsync()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string run = await ScriptDockerExecRunsAsync();
        await StartContainerAsync();

        string file = _root + run;
        Assert.True(File.Exists(file), $"the container has no {run}");
        var writable = new List<string>();
        for (string? path = file; path is not null && path != _root; path = Path.GetDirectoryName(path))
        {
            if (OwnerOf(path) == AppUser)
            {
                writable.Add(path[_root.Length..]);
            }
        }
        Assert.True(writable.Count == 0,
            $"root in the container runs {run}, which the app's own user can change: it owns {string.Join(", ", writable)}");
    }

    [Theory]
    [InlineData("data/scripts")]
    [InlineData("data/scripts/" + ScriptName)]
    public async Task AStartDoesNotFollowALinkTheAppUserLeftAsync(string link)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string outside = Path.Combine(_root, "etc");
        string account = Path.Combine(outside, "passwd");
        File.WriteAllText(account, "root:x:0:0");
        string left = Path.Combine(_root, link);
        Directory.CreateDirectory(Path.GetDirectoryName(left)!);
        File.CreateSymbolicLink(left, link.EndsWith(ScriptName, StringComparison.Ordinal) ? account : outside);

        await StartContainerAsync();

        List<string> given = Directory.EnumerateFileSystemEntries(outside).Prepend(outside)
            .Where(path => OwnerOf(path) == AppUser).Select(path => path[_root.Length..]).ToList();
        List<string> added = Directory.EnumerateFileSystemEntries(outside)
            .Where(path => path != account).Select(path => path[_root.Length..]).ToList();
        Assert.Equal("root:x:0:0", File.ReadAllText(account));
        Assert.True(given.Count == 0 && added.Count == 0,
            $"/{link} was a link to /etc: the start gave the app's user [{string.Join(", ", given)}] and wrote [{string.Join(", ", added)}]");
    }

    // A source installation runs the script from its own data folder with --local, and no container starts there.
    [Fact]
    public void NoTextTellsTheOwnerToRunACopyOfTheAppUser()
    {
        List<string> files =
        [
            .. Directory.EnumerateFiles(_repository, "README*.md"),
            .. Directory.EnumerateFiles(Path.Combine(_repository, "docs-site", "content"), "*.md", SearchOption.AllDirectories),
            .. Directory.EnumerateFiles(Path.Combine(_repository, "Web", "src", "i18n", "locales"), "*.json"),
            .. Directory.EnumerateFiles(Path.Combine(_repository, "Api", "LancacheManager", "Controllers"), "*.cs", SearchOption.AllDirectories)
        ];
        List<(string Place, string Text)> named = files.SelectMany(file => File.ReadLines(file)
                .Select((text, index) => (Place: $"{Path.GetRelativePath(_repository, file).Replace('\\', '/')}:{index + 1}", Text: text)))
            .Where(line => line.Text.Contains(ScriptName, StringComparison.Ordinal))
            .ToList();
        // Of the start script only what it prints is told to the owner.
        named.AddRange(File.ReadLines(Path.Combine(_repository, "entrypoint.sh"))
            .Select((text, index) => (Place: $"entrypoint.sh:{index + 1}", Text: text))
            .Where(line => line.Text.TrimStart().StartsWith("echo ", StringComparison.Ordinal)));
        List<string> wrong = named
            .Where(line => CopyOfTheAppUser().IsMatch(line.Text) && !line.Text.Contains("--local", StringComparison.Ordinal))
            .Select(line => line.Place)
            .ToList();

        Assert.NotEmpty(named);
        Assert.True(wrong.Count == 0,
            $"{wrong.Count} places tell the owner to run a script the app's own user can change: {string.Join(", ", wrong)}");
    }

    // What the script on the host starts in the container.
    private async Task<string> ScriptDockerExecRunsAsync()
    {
        string log = Path.Combine(_root, "docker.log");
        ExecutableFile.Write(Path.Combine(_bin, "docker"),
            $"#!/bin/sh\n[ \"$1\" = exec ] && printf '%s\\n' \"$@\" > '{log}'\nexit 0\n");
        await RunAsync(Path.Combine(_repository, "scripts", ScriptName));
        return File.ReadLines(log).First(argument => argument.StartsWith('/'));
    }

    private async Task StartContainerAsync()
    {
        File.Copy(Path.Combine(_repository, "scripts", ScriptName), Path.Combine(_root, "scripts", ScriptName));
        // The database is not part of this start.
        File.WriteAllText(Path.Combine(_root, "scripts", "postgres-setup.sh"), string.Empty);
        ExecutableFile.Write(Path.Combine(_bin, "id"), "#!/bin/sh\necho 0\n");
        ExecutableFile.Write(Path.Combine(_bin, "getent"), "#!/bin/sh\necho \"app:x:1234:1234::/:\"\n");
        ExecutableFile.Write(Path.Combine(_bin, "setpriv"), "#!/bin/sh\nexit 1\n");
        ExecutableFile.Write(Path.Combine(_bin, "gosu"), "#!/bin/sh\nshift\n[ \"$1\" = dotnet ] && exit 0\nexec \"$@\"\n");
        foreach (string unused in new[] { "groupadd", "groupmod", "useradd", "usermod", "setfacl", "update-ca-certificates" })
        {
            ExecutableFile.Write(Path.Combine(_bin, unused), "#!/bin/sh\nexit 0\n");
        }
        // As chown does, it follows a link it is given, unless it runs with -R or -h.
        ExecutableFile.Write(Path.Combine(_bin, "chown"), $$"""
            #!/bin/bash
            owner= deep=no follow=yes
            for argument; do
              case "$argument" in
                --no-dereference) follow=no ;;
                --*) ;;
                -*R*) deep=yes follow=no ;;
                -*h*) follow=no ;;
                -*) ;;
                *)
                  if [ -z "$owner" ]; then owner=$argument; continue; fi
                  if [ "$follow" = yes ]; then path=$(realpath -e "$argument") || exit 1; else path=$(realpath -s "$argument"); fi
                  printf '%s\t%s\t%s\n' "$owner" "$deep" "$path" >> '{{_ownerLog}}'
                  ;;
              esac
            done

            """.ReplaceLineEndings("\n"));

        string source = await File.ReadAllTextAsync(Path.Combine(_repository, "entrypoint.sh"));
        string start = Path.Combine(_root, "entrypoint.sh");
        ExecutableFile.Write(start, ContainerFolder().Replace(source, _root + "/"));
        await RunAsync(start);
        Assert.NotEmpty(await File.ReadAllTextAsync(_ownerLog));
    }

    // The last change of the file itself, or of a folder above it together with everything inside. Null for root.
    private string? OwnerOf(string path)
        => File.ReadLines(_ownerLog)
            .Select(line => line.Split('\t'))
            .LastOrDefault(change => change[2] == path
                || (change[1] == "yes" && path.StartsWith(change[2] + "/", StringComparison.Ordinal)))?[0];

    private async Task RunAsync(string script)
    {
        var start = new ProcessStartInfo("bash") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = _root };
        start.ArgumentList.Add(script);
        start.Environment["PATH"] = $"{_bin}:{Environment.GetEnvironmentVariable("PATH")}";
        start.Environment["PUID"] = "1234";
        start.Environment["PGID"] = "1234";
        // On the host.
        start.Environment.Remove("DOTNET_RUNNING_IN_CONTAINER");
        using Process process = Process.Start(start)!;
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        Assert.True(process.ExitCode == 0, $"{Path.GetFileName(script)} ended with {process.ExitCode}: {await output}{await error}");
    }

    // The folders of the container the start script names.
    [GeneratedRegex(@"(?<![\w./}$-])/(?=(?:data|scripts|app|logs|cache|usr/local/share/ca-certificates|var/run/docker\.sock)\b)")]
    private static partial Regex ContainerFolder();

    // The one in the data folder, also with the name another language gives that folder on the host.
    [GeneratedRegex(@"data[^\s/`""']*/scripts/reset-main-admin-password\.sh")]
    private static partial Regex CopyOfTheAppUser();
}
