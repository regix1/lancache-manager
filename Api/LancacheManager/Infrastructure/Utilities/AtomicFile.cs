// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Infrastructure.Utilities;

/// <summary>
/// Reads saved files and replaces them in one step.
/// </summary>
public static class AtomicFile
{
    /// <summary>
    /// The text of a saved file, or null when the file or its folder is not there. A folder the app may not
    /// enter throws, where File.Exists answers false as for a missing file, so saved content is not taken for
    /// missing and written over by a later save.
    /// </summary>
    public static string? ReadIfPresent(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// Writes <paramref name="contents"/> beside <paramref name="path"/> and moves it over that file, so a
    /// stop or a full disk during the write leaves the file saved before. Creates the folder when it is
    /// missing. A write that fails deletes its temp file and throws. Two writes of one path share the
    /// temp file, so callers hold the lock of the file they write.
    /// </summary>
    public static async Task ReplaceFileAsync(string path, string contents)
    {
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            Directory.CreateDirectory(directory);

        string tempFile = path + ".tmp";
        try
        {
            await File.WriteAllTextAsync(tempFile, contents);
            using (FileStream stream = File.OpenWrite(tempFile))
            {
                stream.Flush(true);
            }
            File.Move(tempFile, path, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(tempFile);
            }
            catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException)
            {
                // The caller gets the write's own error, not this one.
            }
            throw;
        }
    }
}
