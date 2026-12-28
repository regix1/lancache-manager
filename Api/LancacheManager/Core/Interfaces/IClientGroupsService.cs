// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Models;

namespace LancacheManager.Core.Interfaces;

/// <summary>
/// Service interface for client group management.
/// Extends ICrudRepository for compatibility with CrudControllerBase.
/// </summary>
public interface IClientGroupsService : ICrudRepository<ClientGroup, long>
{
    // Entity-specific methods (GetAll/GetById/Create/Update are inherited from ICrudRepository)
    Task<ClientGroup?> GetByNicknameAsync(string nickname, CancellationToken cancellationToken = default);
    Task DeleteAsync(long id, CancellationToken cancellationToken = default);
    Task<List<string>> SetMembersAsync(long groupId, IReadOnlyList<string> clientIps, CancellationToken cancellationToken = default);
    Task<Dictionary<string, ClientGroupAssignment>> GetIpMappingAsync(CancellationToken cancellationToken = default);
}
