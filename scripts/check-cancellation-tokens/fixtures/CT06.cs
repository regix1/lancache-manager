// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Threading;
using System.Threading.Tasks;

namespace Fixtures;

public class CT06Fixture
{
    public Task GoodForwardedAsync(CancellationToken cancellationToken)
    {
        return Task.Delay(1, cancellationToken);
    }

    public Task BadNoneAsync()
    {
        return Task.Delay(1, CancellationToken.None); // expect: CT06
    }
}
