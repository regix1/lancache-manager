using LancacheManager.Infrastructure.Utilities;

namespace LancacheManager.Tests;

/// <summary>
/// A file replaced in one step leaves no temp file behind, whether the replace worked or not.
/// </summary>
public sealed class AtomicFileTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lm-atomic-file-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task AReplaceThatIsRefusedLeavesNoTempFileAsync()
    {
        string path = Path.Combine(_root, "saved.json");
        Directory.CreateDirectory(path);

        Exception? error = await Record.ExceptionAsync(() => AtomicFile.ReplaceFileAsync(path, "new"));

        Assert.True(error is IOException or UnauthorizedAccessException, $"the refused move ended with {error}");
        Assert.True(Directory.Exists(path));
        Assert.False(File.Exists(path + ".tmp"), "the refused replace left its temp file behind");
    }

    [Fact]
    public async Task AReplaceCreatesTheFolderAndLeavesOnlyTheNewFileAsync()
    {
        string path = Path.Combine(_root, "state", "saved.json");

        await AtomicFile.ReplaceFileAsync(path, "first");
        await AtomicFile.ReplaceFileAsync(path, "second");

        Assert.Equal("second", await File.ReadAllTextAsync(path));
        Assert.Equal(path, Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!)));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
