// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Security.Cryptography;
using System.Text;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;

namespace LancacheManager.Security;

public class ApiKeyService
{
    private readonly ILogger<ApiKeyService> _logger;
    private readonly IPathResolver _pathResolver;
    private readonly string _apiKeyPath;
    private readonly string _sessionsToClearPath;
    private string? _apiKey;
    private readonly object _keyLock = new object();

    /// <summary>
    /// True if a new API key was generated during this startup (i.e. api_key.txt did not exist), or an
    /// earlier start generated one and stopped before it cleared the sessions from before that key.
    /// Used by startup code to invalidate all existing sessions.
    /// </summary>
    public bool WasNewKeyGenerated { get; private set; }

    public ApiKeyService(ILogger<ApiKeyService> logger, IConfiguration configuration, IPathResolver pathResolver)
    {
        _logger = logger;
        _pathResolver = pathResolver;

        // Get the API key path from configuration or use default
        var configPath = configuration["Security:ApiKeyPath"];
        if (!string.IsNullOrEmpty(configPath))
        {
            _apiKeyPath = Path.GetFullPath(configPath);
        }
        else
        {
            // Use the path resolver to get the security directory
            _apiKeyPath = Path.Combine(_pathResolver.GetSecurityDirectory(), "api_key.txt");
        }

        // Written before a new key and removed once the sessions from before that key are cleared, so a start
        // that stops in between leaves the clear to the next start.
        _sessionsToClearPath = _apiKeyPath + ".sessions-to-clear";

        // Ensure data directory exists
        var dir = Path.GetDirectoryName(_apiKeyPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            _logger.LogInformation("Creating data directory: {Directory}", dir);
            Directory.CreateDirectory(dir);
        }
    }

    public string GetApiKey()
    {
        lock (_keyLock)
        {
            if (!string.IsNullOrEmpty(_apiKey))
            {
                return _apiKey;
            }

            try
            {
                _apiKey = File.ReadAllText(_apiKeyPath).Trim();
                if (!string.IsNullOrEmpty(_apiKey))
                {
                    WasNewKeyGenerated = File.Exists(_sessionsToClearPath);
                    return _apiKey;
                }
            }
            catch (FileNotFoundException)
            {
                // First start: key file does not exist yet; generate a new key below.
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Failed to read existing API key from {Path}; refusing to generate a replacement key",
                    _apiKeyPath);
                throw;
            }

            // Generate new API key (file did not exist or was empty). It is handed out only once it is on disk:
            // a key the next start cannot read signs everyone out and loses every secret encrypted with it.
            var newKey = GenerateApiKey();
            try
            {
                OwnerOnlyFile.Write(_sessionsToClearPath, string.Empty);
                OwnerOnlyFile.Write(_apiKeyPath, newKey);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to save API key to {Path}", _apiKeyPath);
                // Startup loads the key first (Program.cs), so this stops the app before it prints or uses the key.
                throw new ServiceUnavailableException(
                    "The new API key could not be saved. Check the server logs and the permissions on the data directory.");
            }

            _apiKey = newKey;
            WasNewKeyGenerated = true;
            try
            {
                RestrictKeyFileToOwner();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to set permissions on new API key at {Path}", _apiKeyPath);
            }
            _logger.LogInformation("Generated and saved new API key to {Path}", _apiKeyPath);

            return _apiKey;
        }
    }

    /// <summary>
    /// Removes the record that sessions from before <paramref name="clearedKey"/> still have to be cleared. Called
    /// once that clear has finished. A key saved since then keeps the record, because the clear it owes is still
    /// to run.
    /// </summary>
    public void MarkOldSessionsCleared(string clearedKey)
    {
        lock (_keyLock)
        {
            if (_apiKey == clearedKey)
            {
                File.Delete(_sessionsToClearPath);
            }
        }
    }

    public bool ValidateApiKey(string? apiKey)
    {
        if (string.IsNullOrEmpty(apiKey))
        {
            return false;
        }

        var validKey = GetApiKey();

        // Use constant-time comparison to prevent timing attacks
        // CryptographicOperations.FixedTimeEquals compares byte arrays in constant time
        var apiKeyBytes = Encoding.UTF8.GetBytes(apiKey);
        var validKeyBytes = Encoding.UTF8.GetBytes(validKey);

        // If lengths differ, still perform comparison to maintain constant time
        // but ensure we return false
        if (apiKeyBytes.Length != validKeyBytes.Length)
        {
            // Compare with self to maintain constant time, then return false
            CryptographicOperations.FixedTimeEquals(validKeyBytes, validKeyBytes);
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(apiKeyBytes, validKeyBytes);
    }

    /// <summary>
    /// What a sign-in on its way through an outside service keeps of the key it showed, so the key itself never
    /// travels with it.
    /// </summary>
    public static string HashOf(string apiKey) => StoredVersion.Of(apiKey);

    /// <summary>
    /// Whether the key a sign-in showed is still the key. A sign-in that had to show none passes. A sign-in asks this
    /// again once its session is stored: the key is replaced before the sessions are cleared, so either this answers
    /// false or the clear finds the session.
    /// </summary>
    public bool IsCurrentKey(string? shownKeyHash)
        => shownKeyHash is null || shownKeyHash == HashOf(GetApiKey());

    /// <summary>
    /// Replaces the key for a caller who proved itself with <paramref name="shownKey"/> alone. Returns null when that
    /// key was replaced since it was checked, so of two changes at once with one key only the first succeeds.
    /// </summary>
    public (string oldKey, string newKey)? RegenerateApiKey(string shownKey)
    {
        lock (_keyLock)
        {
            return ValidateApiKey(shownKey) ? RegenerateApiKey() : null;
        }
    }

    public (string oldKey, string newKey) RegenerateApiKey()
    {
        lock (_keyLock)
        {
            var oldKey = GetApiKey();

            string newKey;
            do
            {
                newKey = GenerateApiKey();
            }
            while (newKey == oldKey);

            var tempPath = _apiKeyPath + ".tmp";
            // A clear an earlier start or rotation still owes stays on record whether or not this save succeeds.
            var clearAlreadyOwed = File.Exists(_sessionsToClearPath);
            try
            {
                // Written before the key, as for a first key, so a process that stops before the rotation
                // clears the old sessions leaves that clear to the next start.
                OwnerOnlyFile.Write(_sessionsToClearPath, string.Empty);
                OwnerOnlyFile.Write(tempPath, newKey);
                using (var stream = File.OpenWrite(tempPath))
                {
                    stream.Flush(true);
                }
                File.Move(tempPath, _apiKeyPath, true);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to save regenerated API key to {Path}", _apiKeyPath);
                // The old key still works, so a record this attempt wrote would make the next start sign everyone out.
                if (!clearAlreadyOwed)
                {
                    try
                    {
                        File.Delete(_sessionsToClearPath);
                    }
                    catch (Exception deleteEx)
                    {
                        _logger.LogWarning(deleteEx, "Failed to remove the record of sessions to clear at {Path}", _sessionsToClearPath);
                    }
                }
                throw new ServiceUnavailableException(
                    "The new API key could not be saved, so the old key still works. Check the server logs and the permissions on the data directory.")
                {
                    StageKey = "management.auth.errors.keySaveFailed"
                };
            }

            _apiKey = newKey;
            try
            {
                RestrictKeyFileToOwner();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to set permissions on regenerated API key at {Path}", _apiKeyPath);
            }
            _logger.LogInformation("Generated and saved regenerated API key to {Path}", _apiKeyPath);

            return (oldKey, newKey);
        }
    }

    /// <summary>
    /// Cuts the key file down to the account that runs the app. Anyone who can read it is an admin
    /// on this installation, and the container's umask decides otherwise by default. Windows has no
    /// one-call equivalent, so there the file keeps the permissions it inherits from the data
    /// directory.
    /// </summary>
    private void RestrictKeyFileToOwner()
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(_apiKeyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private string GenerateApiKey()
    {
        // Generate a secure random API key
        var bytes = new byte[32];
        using (var rng = RandomNumberGenerator.Create())
        {
            rng.GetBytes(bytes);
        }

        // Convert to base64 and make URL-safe
        var key = Convert.ToBase64String(bytes)
            .Replace("+", "-")
            .Replace("/", "_")
            .Replace("=", "");

        return $"lm_{key}"; // Prefix to identify as LancacheManager key
    }


    /// <summary>
    /// Writes the startup banner. The full key is printed only when <paramref name="revealKey"/> is
    /// true: the first start, when the file did not exist, a start after one that made the key but
    /// stopped before clearing the old sessions, and after a rotation. Later restarts
    /// print the file path and a short hint, so a log scrape is not enough to use the recovery
    /// endpoints that accept this key.
    /// </summary>
    public void DisplayApiKey(bool revealKey)
    {
        var apiKey = GetApiKey();

        // Get PUID/PGID from environment (set by entrypoint.sh)
        var puid = Environment.GetEnvironmentVariable("LANCACHE_PUID") ?? "N/A";
        var pgid = Environment.GetEnvironmentVariable("LANCACHE_PGID") ?? "N/A";

        Console.WriteLine("");
        Console.WriteLine("┌────────────────────────────────────────────────────────────────────────────┐");
        Console.WriteLine("│                            LANCACHE MANAGER                                │");
        Console.WriteLine("└────────────────────────────────────────────────────────────────────────────┘");
        Console.WriteLine("");
        Console.WriteLine($"  Running as UID: {puid} / GID: {pgid}");
        Console.WriteLine("");
        Console.WriteLine("  API KEY (installation ownership, recovery, Metrics, and API documentation)");
        if (revealKey)
        {
            Console.WriteLine($"  {apiKey}");
        }
        else
        {
            Console.WriteLine("  Printed only when the key is first created or rotated.");
            Console.WriteLine($"  Hint: {MaskedApiKey(apiKey)}");
        }

        Console.WriteLine("");
        Console.WriteLine($"  File: {_apiKeyPath}");
        Console.WriteLine("");
        Console.WriteLine("  Choose sign-in requirements during setup or under Users > Access and Security.");
        Console.WriteLine("  API-key sign-in modes require this key together with a password or SSO.");
        Console.WriteLine("");
        Console.WriteLine("────────────────────────────────────────────────────────────────────────────");
    }

    private static string MaskedApiKey(string apiKey)
    {
        const int tail = 4;
        return apiKey.Length <= tail + 3 ? "lm_…" : $"lm_…{apiKey[^tail..]}";
    }
}
