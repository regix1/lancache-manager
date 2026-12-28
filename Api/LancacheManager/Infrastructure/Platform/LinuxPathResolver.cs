// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Services;

namespace LancacheManager.Infrastructure.Platform;

/// <summary>
/// Linux-specific path resolver that finds the correct project directories
/// </summary>
public class LinuxPathResolver : PathResolverBase
{
    private readonly string _basePath;

    public LinuxPathResolver(ILogger<LinuxPathResolver> logger) : base(logger)
    {
        // In Docker/production, use root directory
        // In development, find the project root
        if (Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true")
        {
            _basePath = "/";
        }
        else
        {
            _basePath = FindProjectRoot();
        }
    }

    protected override string BasePath => _basePath;

    protected override string RustExecutableExtension => "";

    /// <summary>
    /// Resolves a relative path to an absolute path based on the operating system
    /// </summary>
    public override string ResolvePath(string relativePath)
    {
        if (string.IsNullOrEmpty(relativePath))
            return string.Empty;

        // If already absolute, normalize separators and return
        if (Path.IsPathRooted(relativePath))
        {
            return NormalizePath(relativePath);
        }

        // For relative paths, combine with base path (root for Linux)
        var fullPath = relativePath.StartsWith("/") ? relativePath : Path.Combine(_basePath, relativePath);
        return NormalizePath(fullPath);
    }

    /// <summary>
    /// Normalizes path separators for the current platform (Linux)
    /// </summary>
    public override string NormalizePath(string path)
    {
        if (string.IsNullOrEmpty(path))
            return string.Empty;

        // Replace all separators with Linux forward slash
        var normalized = path.Replace('\\', '/');

        // Remove duplicate separators
        while (normalized.Contains("//"))
        {
            normalized = normalized.Replace("//", "/");
        }

        return normalized;
    }

    /// <summary>
    /// Determines write access for a directory.
    /// On Linux a read-only mount is detected from /proc/mounts first (a deliberate, expected state),
    /// then actual permissions are probed to catch ownership/mode denials (e.g. PUID/PGID mismatch).
    /// </summary>
    public override DirectoryWriteAccess GetDirectoryWriteAccess(string directoryPath)
    {
        try
        {
            // Check if directory exists
            if (!Directory.Exists(directoryPath))
            {
                _logger.LogDebug("Directory does not exist: {Path}", directoryPath);
                return DirectoryWriteAccess.DirectoryMissing;
            }

            // Check /proc/mounts for read-only mount flag (Linux-specific optimization).
            // A read-only mount is a deliberate configuration, not an ownership problem.
            // IMPORTANT: Only short-circuit on READ-ONLY mounts. For read-write mounts,
            // we MUST still probe actual permissions to catch PUID/PGID mismatches.
            var isReadOnlyMount = CheckReadOnlyMount(directoryPath);
            if (isReadOnlyMount.HasValue && isReadOnlyMount.Value)
            {
                // Mount is definitely read-only - no need to test further
                _logger.LogDebug("Directory is mounted read-only (from /proc/mounts): {Path}", directoryPath);
                return DirectoryWriteAccess.ReadOnlyMount;
            }

            // Mount is read-write (or unknown) - probe actual write permissions.
            return EvaluateWriteAccess(directoryPath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error testing write access to directory: {Path}", directoryPath);
            return DirectoryWriteAccess.Indeterminate;
        }
    }

    /// <summary>
    /// Checks if the Docker socket is available for container communication.
    /// Required for nginx log rotation after log/cache manipulation operations.
    /// </summary>
    public override bool IsDockerSocketAvailable()
    {
        try
        {
            // Check if docker socket exists at the standard location
            if (File.Exists("/var/run/docker.sock"))
            {
                _logger.LogDebug("Docker socket found at /var/run/docker.sock");
                return true;
            }

            _logger.LogDebug("Docker socket not found at /var/run/docker.sock");
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error checking Docker socket availability");
            return false;
        }
    }

    /// <summary>
    /// Finds the project root directory by looking for the Api and Web folders
    /// </summary>
    private string FindProjectRoot()
    {
        var currentDir = Directory.GetCurrentDirectory();

        // Quick check: if we're in Api/LancacheManager, go up two levels
        if (currentDir.EndsWith("/Api/LancacheManager", StringComparison.OrdinalIgnoreCase))
        {
            var projectRoot = Directory.GetParent(currentDir)?.Parent?.FullName;
            if (projectRoot != null && IsValidProjectRoot(projectRoot))
            {
                return projectRoot;
            }
        }

        // Quick check: if we're in the Api directory, go up one level
        if (currentDir.EndsWith("/Api", StringComparison.OrdinalIgnoreCase))
        {
            var projectRoot = Directory.GetParent(currentDir)?.FullName;
            if (projectRoot != null && IsValidProjectRoot(projectRoot))
            {
                return projectRoot;
            }
        }

        // Search up the directory tree
        var dir = new DirectoryInfo(currentDir);
        while (dir != null)
        {
            if (IsValidProjectRoot(dir.FullName))
            {
                return dir.FullName;
            }

            // Handle bin directory cases (for development builds)
            if (dir.Name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                dir.FullName.Contains("/bin/", StringComparison.OrdinalIgnoreCase))
            {
                var parent = dir.Parent;
                while (parent != null)
                {
                    if (IsValidProjectRoot(parent.FullName))
                    {
                        return parent.FullName;
                    }
                    parent = parent.Parent;
                }
            }

            dir = dir.Parent;
        }

        // If we can't find the project root, throw an exception
        throw new DirectoryNotFoundException($"Could not find project root directory from: {currentDir}");
    }

    /// <summary>
    /// Validates that a directory is the project root by checking for expected subdirectories
    /// </summary>
    private bool IsValidProjectRoot(string path)
    {
        try
        {
            return Directory.Exists(Path.Combine(path, "Api")) &&
                   Directory.Exists(Path.Combine(path, "Web"));
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Checks if directory is mounted read-only by reading /proc/mounts
    /// </summary>
    private bool? CheckReadOnlyMount(string directoryPath)
    {
        try
        {
            if (!File.Exists("/proc/mounts"))
            {
                return null;
            }

            var fullPath = Path.GetFullPath(directoryPath);
            var mounts = File.ReadAllLines("/proc/mounts");

            if (FindMount(fullPath, mounts) is { } mount)
            {
                // Check if 'ro' is in the mount options
                bool isReadOnly = mount.Options.Split(',').Contains("ro");
                _logger.LogDebug("Mount options for {Path}: {Options} (read-only: {IsReadOnly})",
                    directoryPath, mount.Options, isReadOnly);
                return isReadOnly;
            }

            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to check Linux mount options for {Path}", directoryPath);
            return null;
        }
    }

    /// <summary>
    /// The nearest mount above a full path, or the mount at the path itself, from the lines of
    /// /proc/mounts. Null when no line holds one.
    /// </summary>
    internal static (string MountPoint, string Options)? FindMount(string fullPath, IEnumerable<string> mountLines)
    {
        (string MountPoint, string Options)? nearest = null;
        foreach (string line in mountLines)
        {
            string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4) continue;

            string mountPoint = DecodeMountPath(parts[1]);
            if (CacheManagementService.IsSameOrNestedCachePath(fullPath, mountPoint)
                && (nearest is null || mountPoint.Length >= nearest.Value.MountPoint.Length))
            {
                nearest = (mountPoint, parts[3]);
            }
        }

        return nearest;
    }

    /// <summary>
    /// A path as /proc/mounts writes it, turned back into the path on the disk. The kernel writes a
    /// space, a tab, a line break and a backslash as octal codes; the backslash is decoded last, so
    /// one that belongs to the path never starts a code.
    /// </summary>
    internal static string DecodeMountPath(string mountPath)
        => mountPath
            .Replace("\\040", " ")
            .Replace("\\011", "\t")
            .Replace("\\012", "\n")
            .Replace("\\134", "\\");
}
