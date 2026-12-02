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
    private string? _apiKey;
    private readonly object _keyLock = new object();

    /// <summary>
    /// True if a new API key was generated during this startup (i.e. api_key.txt did not exist).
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

            if (File.Exists(_apiKeyPath))
            {
                try
                {
                    _apiKey = File.ReadAllText(_apiKeyPath).Trim();
                    if (!string.IsNullOrEmpty(_apiKey))
                    {
                        return _apiKey;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to read API key from {Path}", _apiKeyPath);
                }
            }

            // Generate new API key (file didn't exist or was unreadable)
            _apiKey = GenerateApiKey();
            WasNewKeyGenerated = true;

            try
            {
                OwnerOnlyFile.Write(_apiKeyPath, _apiKey);
                RestrictKeyFileToOwner();
                _logger.LogInformation("Generated and saved new API key to {Path}", _apiKeyPath);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to save API key to {Path}", _apiKeyPath);
            }

            return _apiKey;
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
            try
            {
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
    /// true: the first start, when the file did not exist, and after a rotation. Later restarts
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
