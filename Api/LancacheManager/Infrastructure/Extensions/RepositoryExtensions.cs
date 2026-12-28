// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Text;
using LancacheManager.Core.Interfaces;
using LancacheManager.Middleware;

namespace LancacheManager.Infrastructure.Extensions;

/// <summary>
/// Extension methods for repository operations
/// </summary>
public static class RepositoryExtensions
{
    /// <summary>
    /// Gets an entity by ID or throws NotFoundException if not found.
    /// </summary>
    public static async Task<TEntity> GetByIdOrThrowAsync<TEntity, TKey>(
        this ICrudRepository<TEntity, TKey> repository,
        TKey id,
        string entityName,
        CancellationToken cancellationToken = default) where TEntity : class
    {
        return await repository.GetByIdAsync(id, cancellationToken)
            ?? throw new NotFoundException(entityName);
    }

    /// <summary>
    /// Gets an entity by ID or throws NotFoundException with an auto-detected entity name.
    /// </summary>
    public static async Task<TEntity> GetByIdOrThrowAsync<TEntity, TKey>(
        this ICrudRepository<TEntity, TKey> repository,
        TKey id,
        CancellationToken cancellationToken = default) where TEntity : class
    {
        TEntity? entity = await repository.GetByIdAsync(id, cancellationToken);
        if (entity != null)
        {
            return entity;
        }

        var entityName = GetTypeName(typeof(TEntity));
        throw new NotFoundException(entityName);
    }

    private static string GetTypeName(Type type)
    {
        var name = type.Name;

        if (name.EndsWith("Entity", StringComparison.Ordinal))
        {
            name = name[..^6];
        }

        if (name.EndsWith("Model", StringComparison.Ordinal))
        {
            name = name[..^5];
        }

        var builder = new StringBuilder(name.Length + 8);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (i > 0 && char.IsUpper(c))
            {
                builder.Append(' ');
            }
            builder.Append(c);
        }

        return builder.ToString();
    }
}
