// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Infrastructure.Services;

/// <summary>
/// Epic Games authentication credentials for Integrations / game mapping. The refresh token is
/// the only secret, so it alone decides whether a credentials file is still usable.
/// </summary>
public class EpicAuthStorageService : AuthFileStorageServiceBase<EpicAuthData, PersistedEpicAuthData>
{
    public EpicAuthStorageService(
        ILogger<EpicAuthStorageService> logger,
        IPathResolver pathResolver,
        SecureStateEncryptionService encryption,
        IDbContextFactory<AppDbContext>? contexts = null)
        : base(logger, pathResolver, encryption, contexts)
    {
    }

    protected override string AuthDirectoryName => "epic_auth";

    protected override string AuthDataLabel => "Epic";

    protected override EpicAuthData? DecryptPersisted(PersistedEpicAuthData persisted)
    {
        var decryptedRefreshToken = Encryption.Decrypt(persisted.RefreshToken);
        var refreshTokenDecryptFailed = decryptedRefreshToken == null
            && !string.IsNullOrEmpty(persisted.RefreshToken);

        if (refreshTokenDecryptFailed)
        {
            Logger.LogWarning(
                "Failed to decrypt {AuthDataLabel} refresh token - clearing invalid credentials file.",
                AuthDataLabel);

            return null;
        }

        return new EpicAuthData
        {
            OwnerAccountId = persisted.OwnerAccountId,
            RefreshToken = decryptedRefreshToken,
            DisplayName = persisted.DisplayName,
            AccountId = persisted.AccountId,
            LastAuthenticated = persisted.LastAuthenticated,
            GamesDiscovered = persisted.GamesDiscovered
        };
    }

    protected override PersistedEpicAuthData EncryptForStorage(EpicAuthData data)
    {
        return new PersistedEpicAuthData
        {
            OwnerAccountId = data.OwnerAccountId,
            RefreshToken = Encryption.Encrypt(data.RefreshToken),
            DisplayName = data.DisplayName,
            AccountId = data.AccountId,
            LastAuthenticated = data.LastAuthenticated,
            GamesDiscovered = data.GamesDiscovered
        };
    }

    protected override bool HasCredentials(EpicAuthData data) => !string.IsNullOrEmpty(data.RefreshToken);

    protected override Guid? GetOwnerAccountId(EpicAuthData data) => data.OwnerAccountId;

    protected override Guid? GetOwnerAccountId(PersistedEpicAuthData persisted) => persisted.OwnerAccountId;

    protected override void SetOwnerAccountId(EpicAuthData data, Guid accountId) => data.OwnerAccountId = accountId;

    protected override bool IsStoredUnencrypted(PersistedEpicAuthData persisted)
        => Encryption.IsUnencrypted(persisted.RefreshToken);

    // The refresh token is the only secret, and a file whose token failed to decrypt was already
    // discarded, so reaching here means it decrypted.
    protected override bool NeedsReEncryption(PersistedEpicAuthData persisted, EpicAuthData decrypted)
        => Encryption.NeedsReEncryption(persisted.RefreshToken);
}
