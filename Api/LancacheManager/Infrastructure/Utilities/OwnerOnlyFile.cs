// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Infrastructure.Utilities;

/// <summary>
/// Writes files that hold a secret (the API key, the recovery token, the setup configuration).
/// </summary>
public static class OwnerOnlyFile
{
    /// <summary>
    /// Writes <paramref name="contents"/> to <paramref name="path"/> with owner-only (0600)
    /// permissions applied BEFORE the bytes are written, so the secret never has a world-readable
    /// window on POSIX. On Windows UnixCreateMode is unsupported (throws), so there it is a plain
    /// write - ACLs are managed separately. An existing file keeps its mode, so callers that rewrite
    /// a file in place or move this into place re-apply SetUnixFileMode(0600) afterwards.
    /// </summary>
    public static void Write(string path, string contents)
    {
        if (!OperatingSystem.IsWindows())
        {
            var streamOptions = new FileStreamOptions
            {
                Mode = FileMode.Create,
                Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            };
            using var stream = new FileStream(path, streamOptions);
            using var writer = new StreamWriter(stream);
            writer.Write(contents);
        }
        else
        {
            File.WriteAllText(path, contents);
        }
    }
}
