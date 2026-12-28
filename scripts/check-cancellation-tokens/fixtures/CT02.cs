// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Threading;
using System.Threading.Tasks;

namespace Fixtures;

public class CT02Fixture
{
    public Task GoodLastParameterAsync(int delayMs, CancellationToken cancellationToken)
    {
        return Task.Delay(delayMs, cancellationToken);
    }

    public Task BadNotLastParameterAsync(CancellationToken cancellationToken, int delayMs) // expect: CT02
    {
        return Task.Delay(delayMs, cancellationToken);
    }
}
