namespace LancacheManager.Tests;

/// <summary>
/// A folder the app cannot enter for a moment, with everything in it kept for when it opens again.
///
/// The refused folder is a link to itself: every open below it fails with "too many levels of symbolic links", root
/// included, and File.Exists answers false for every file in it, as it does for a folder the app has no rights on.
/// Creating a link needs no privilege off Windows, and the suite runs there.
/// </summary>
internal static class RefusedFolder
{
    /// <summary>Refuses the folder and checks that the file in it is refused and does not read as missing.</summary>
    internal static void Refuse(string folder, string fileInIt)
    {
        Directory.Move(folder, folder + ".moved");
        Directory.CreateSymbolicLink(folder, folder);

        Assert.False(File.Exists(fileInIt), "the refused file reads as present, so this case proves nothing");
        Exception? refusal = Record.Exception(() => File.ReadAllText(fileInIt));
        Assert.False(refusal is null or FileNotFoundException or DirectoryNotFoundException,
            $"the folder reads as missing instead of refused ({refusal?.GetType().Name}), so this case proves nothing");
    }

    internal static void Open(string folder)
    {
        File.Delete(folder);
        Directory.Move(folder + ".moved", folder);
    }
}
