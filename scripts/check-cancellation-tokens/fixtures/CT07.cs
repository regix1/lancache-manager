// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Fixtures;

public class CT07Fixture
{
    public async Task GoodLinkedCancelAfterAsync(CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        await Task.Delay(1, cts.Token);
    }

    public void GoodParameterless()
    {
        using var cts = new CancellationTokenSource();
        _ = cts.Token;
    }

    public async Task BadTimeoutConstructorAsync(CancellationToken cancellationToken)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5)); // expect: CT07
        await Task.Delay(1, cancellationToken);
        _ = cts.Token;
    }

    public void BadMillisecondConstructor()
    {
        using CancellationTokenSource cts = new(5000); // expect: CT07
        _ = cts.Token;
    }
}
