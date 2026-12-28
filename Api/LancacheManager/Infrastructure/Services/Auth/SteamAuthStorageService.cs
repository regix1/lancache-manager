// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Infrastructure.Services;

/// <summary>
/// Service for managing Steam authentication credentials in a separate encrypted file
/// Uses Microsoft ASP.NET Core Data Protection API with API key as part of encryption
/// </summary>
public class SteamAuthStorageService : AuthFileStorageServiceBase<SteamAuthData, PersistedSteamAuthData>
{
    public SteamAuthStorageService(
        ILogger<SteamAuthStorageService> logger,
        IPathResolver pathResolver,
        SecureStateEncryptionService encryption,
        IDbContextFactory<AppDbContext>? contexts = null)
        : base(logger, pathResolver, encryption, contexts)
    {
    }

    protected override string AuthDirectoryName => "steam_auth";

    protected override string AuthDataLabel => "Steam";

    protected override PersistedSteamAuthData ClearStoredLogin(PersistedSteamAuthData persisted)
        => new() { Mode = "anonymous", SteamApiKey = persisted.SteamApiKey };

    protected override bool IsStoredUnencrypted(PersistedSteamAuthData persisted)
        => Encryption.IsUnencrypted(persisted.RefreshToken)
            || Encryption.IsUnencrypted(persisted.SteamApiKey);

    /// <summary>
    /// Steam is the one integration that keeps going when only part of its configuration is
    /// unreadable: the refresh token and the Web API key are independent, so losing one is no
    /// reason to make the user redo the other. The file is only discarded when both are unreadable.
    /// </summary>
    protected override SteamAuthData? DecryptPersisted(PersistedSteamAuthData persisted)
    {
        var decryptedRefreshToken = Encryption.Decrypt(persisted.RefreshToken);
        var refreshTokenDecryptFailed = decryptedRefreshToken == null
            && !string.IsNullOrEmpty(persisted.RefreshToken);

        var decryptedApiKey = Encryption.Decrypt(persisted.SteamApiKey);
        var apiKeyDecryptFailed = decryptedApiKey == null && !string.IsNullOrEmpty(persisted.SteamApiKey);

        if (refreshTokenDecryptFailed)
        {
            Logger.LogWarning("Failed to decrypt Steam refresh token - you may need to re-authenticate with Steam.");
        }

        if (apiKeyDecryptFailed)
        {
            Logger.LogWarning("Failed to decrypt Steam Web API key - you may need to reconfigure your API key.");
        }

        if (refreshTokenDecryptFailed && apiKeyDecryptFailed)
        {
            Logger.LogWarning("Failed to decrypt all Steam auth data - clearing invalid credentials file.");
            return null;
        }

        return new SteamAuthData
        {
            OwnerAccountId = persisted.OwnerAccountId,
            Mode = persisted.Mode,
            Username = persisted.Username,
            RefreshToken = decryptedRefreshToken,
            LastAuthenticated = persisted.LastAuthenticated,
            SteamApiKey = decryptedApiKey
        };
    }

    protected override PersistedSteamAuthData EncryptForStorage(SteamAuthData data)
    {
        return new PersistedSteamAuthData
        {
            OwnerAccountId = data.OwnerAccountId,
            Mode = data.Mode,
            Username = data.Username,
            RefreshToken = Encryption.Encrypt(data.RefreshToken),
            LastAuthenticated = data.LastAuthenticated,
            SteamApiKey = Encryption.Encrypt(data.SteamApiKey)
        };
    }

    protected override bool HasCredentials(SteamAuthData data) => !string.IsNullOrEmpty(data.RefreshToken);

    protected override PersistedSteamAuthData EncryptSavedLogin(SteamAuthData data)
    {
        var persisted = EncryptForStorage(data);
        persisted.SteamApiKey = null;
        return persisted;
    }

    protected override SteamAuthData? DecryptSavedLogin(PersistedSteamAuthData persisted)
    {
        return DecryptPersisted(new PersistedSteamAuthData
        {
            OwnerAccountId = persisted.OwnerAccountId,
            Mode = persisted.Mode,
            Username = persisted.Username,
            RefreshToken = persisted.RefreshToken,
            LastAuthenticated = persisted.LastAuthenticated
        });
    }

    protected override bool IsSavedUnencrypted(PersistedSteamAuthData persisted)
        => Encryption.IsUnencrypted(persisted.RefreshToken);

    protected override bool NeedsSavedReEncryption(PersistedSteamAuthData persisted, SteamAuthData decrypted)
        => Encryption.NeedsReEncryption(persisted.RefreshToken) && !string.IsNullOrEmpty(decrypted.RefreshToken);

    protected override void MergeCredentials(SteamAuthData auth, SteamAuthData current)
        => auth.SteamApiKey = current.SteamApiKey;

    protected override Guid? GetOwnerAccountId(SteamAuthData data) => data.OwnerAccountId;

    protected override Guid? GetOwnerAccountId(PersistedSteamAuthData persisted) => persisted.OwnerAccountId;

    protected override void SetOwnerAccountId(SteamAuthData data, Guid accountId) => data.OwnerAccountId = accountId;

    /// <summary>
    /// Only rewrite when everything decrypted. Because Steam survives a partial failure, a save in
    /// that state would drop the unreadable secret for good, and it may still decrypt on a later
    /// start, for example once a missing API key is restored.
    /// </summary>
    protected override bool NeedsReEncryption(PersistedSteamAuthData persisted, SteamAuthData decrypted)
    {
        var storedUnderOldKey = Encryption.NeedsReEncryption(persisted.RefreshToken)
            || Encryption.NeedsReEncryption(persisted.SteamApiKey);
        if (!storedUnderOldKey)
        {
            return false;
        }

        var refreshTokenMissing = !string.IsNullOrEmpty(persisted.RefreshToken)
            && string.IsNullOrEmpty(decrypted.RefreshToken);
        var apiKeyMissing = !string.IsNullOrEmpty(persisted.SteamApiKey)
            && string.IsNullOrEmpty(decrypted.SteamApiKey);

        return !refreshTokenMissing && !apiKeyMissing;
    }

    /// <summary>
    /// Saves the Steam Web API key, or removes it when <paramref name="apiKey"/> is null. A damaged login file is replaced
    /// by one that belongs to <paramref name="accountId"/>, the main administrator's account while sign-in is on.
    /// </summary>
    public void SetSteamApiKey(string? apiKey, Guid? accountId, long? expectedReleaseVersion = null)
    {
        lock (SyncRoot)
        {
            ReplaceDamagedFile(accountId);
            UpdateAuthData(auth => auth.SteamApiKey = apiKey, saveSavedLogin: false, expectedReleaseVersion);
        }
    }

    /// <summary>
    /// Migrates Steam auth data from old state.json to new separate file
    /// NOTE: GuardData is NOT migrated - modern Steam auth uses refresh tokens only
    /// </summary>
    public void MigrateFromStateJson(SteamAuthState? oldAuthState)
    {
        if (oldAuthState == null)
        {
            return;
        }

        lock (SyncRoot)
        {
            try
            {
                if (File.Exists(AuthFilePath))
                {
                    return;
                }

                if (string.IsNullOrEmpty(oldAuthState.RefreshToken) && oldAuthState.Mode == SteamAuthMode.Anonymous)
                {
                    return;
                }

                Logger.LogInformation("Migrating Steam auth data from state.json to separate encrypted file");

                var newData = new SteamAuthData
                {
                    Mode = oldAuthState.Mode.ToWireString(),
                    Username = oldAuthState.Username,
                    RefreshToken = oldAuthState.RefreshToken,
                    LastAuthenticated = oldAuthState.LastAuthenticated
                };

                SaveAuthData(newData);
                Logger.LogInformation("Successfully migrated Steam auth data to separate file (refresh token only)");
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Failed to migrate Steam auth data from state.json");
            }
        }
    }
}
