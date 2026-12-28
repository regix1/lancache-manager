// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Infrastructure.Utilities;

/// <summary>
/// Tells a missing file from one the app may not look at.
/// </summary>
internal static class FilePresence
{
    // File.Exists answers no for a file in a folder the app may not enter, as it does for a missing one.
    // This throws there, so a file that is still there is not taken for a deleted one. No file the app asks
    // for has a name that is too long for the disk.
    public static bool IsThere(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or PathTooLongException)
        {
            return false;
        }
    }
}
