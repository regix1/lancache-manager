// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

namespace Fixtures;

public class CT01Fixture : BackgroundService
{
    public Task GoodNamedAsync(CancellationToken cancellationToken)
    {
        return Task.Delay(1, cancellationToken);
    }

    public Task GoodDiscardAsync(CancellationToken _)
    {
        return Task.CompletedTask;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        return Task.Delay(1, stoppingToken);
    }

    public Task BadShortNameAsync(CancellationToken ct) // expect: CT01
    {
        return Task.Delay(1, ct);
    }

    public Task BadTokenNameAsync(CancellationToken token) // expect: CT01
    {
        return Task.Delay(1, token);
    }

    public CT01Fixture(CancellationToken ct) // expect: CT01
    {
        _ = ct;
    }

    public delegate Task BadDelegate(CancellationToken ct); // expect: CT01

    public Task BadLambdaAndLocalFunctionAsync(CancellationToken cancellationToken)
    {
        Func<CancellationToken, Task> badLambda = (CancellationToken ct) => Task.Delay(1, ct); // expect: CT01
        Func<CancellationToken, Task> goodDiscardLambda = (CancellationToken _) => Task.CompletedTask;

        Task LocalBadAsync(CancellationToken token) => Task.Delay(1, token); // expect: CT01

        _ = badLambda;
        _ = goodDiscardLambda;
        return LocalBadAsync(cancellationToken);
    }
}

public class CT01ExternalInterfaceFixture : IAsyncEnumerable<int>
{
    public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default)
    {
        return System.Linq.AsyncEnumerable.Empty<int>().GetAsyncEnumerator(cancellationToken);
    }
}
