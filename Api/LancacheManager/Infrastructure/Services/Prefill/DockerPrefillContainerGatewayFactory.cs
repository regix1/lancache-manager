// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Interfaces;

namespace LancacheManager.Infrastructure.Services;

/// <summary>
/// Default <see cref="IPrefillContainerGatewayFactory"/> handing each prefill daemon service its own
/// <see cref="DockerPrefillContainerGateway"/> instance.
/// </summary>
public sealed class DockerPrefillContainerGatewayFactory : IPrefillContainerGatewayFactory
{
    public IPrefillContainerGateway Create() => new DockerPrefillContainerGateway();
}
