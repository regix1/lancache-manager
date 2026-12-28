// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Fixtures;

public class CT06TestPathNoTokenFixture
{
    public Task TestWithoutTokenAsync()
    {
        return Task.Delay(1, CancellationToken.None);
    }

    public async Task TestWithTokenDeclaredLaterAsync()
    {
        await Task.Delay(1, CancellationToken.None);
        CancellationToken laterToken = default;
        await Task.Delay(1, laterToken);
    }

    public Task TestWithParameterAsync(CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        return Task.Delay(1, CancellationToken.None); // expect: CT06
    }

    public Task TestWithLocalAsync()
    {
        CancellationToken localToken = default;
        _ = localToken;
        return Task.Delay(1, CancellationToken.None); // expect: CT06
    }

    public Task TestWithLambdaParameterAsync()
    {
        Func<CancellationToken, Task> callback = cancellationToken =>
            Task.Delay(1, CancellationToken.None); // expect: CT06
        return callback(default);
    }

    public async Task TestWithStaticLambdaAsync(CancellationToken cancellationToken)
    {
        Func<Task> callback = static () => Task.Delay(1, CancellationToken.None);
        await Task.Delay(1, cancellationToken);
        await callback();
    }
}

public class CT06TestPathFieldFixture
{
    private readonly CancellationToken _token = default;

    public Task TestWithFieldInScopeAsync()
    {
        _ = _token;
        return Task.Delay(1, CancellationToken.None); // expect: CT06
    }

    public static Task StaticMethodWithInstanceFieldAsync()
    {
        return Task.Delay(1, CancellationToken.None);
    }
}

public class CT06TestPathPropertyFixture
{
    private CancellationToken TestToken { get; } = default;

    public Task TestWithPropertyInScopeAsync()
    {
        _ = TestToken;
        return Task.Delay(1, CancellationToken.None); // expect: CT06
    }
}
