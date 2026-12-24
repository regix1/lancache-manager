using System.Security.Cryptography;
using System.Text.Json;

namespace LancacheManager.Infrastructure.Utilities;

public static class StoredVersion
{
    /// <summary>
    /// Lowercase hex SHA-256 of the value serialized as JSON with default options, so identical
    /// stored values always produce the same version text.
    /// </summary>
    public static string Of<T>(T value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value))).ToLowerInvariant();
}
