// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Fixtures;

public class CT10Fixture
{
    public async Task GoodWithCommentAboveAsync(Task uncancelableTask, CancellationToken cancellationToken)
    {
        // External API does not accept a CancellationToken
        await uncancelableTask.WaitAsync(cancellationToken);
    }

    public async Task GoodWithInlineCommentAsync(Task<int> uncancelableTask, CancellationToken cancellationToken)
    {
        int value = await uncancelableTask.WaitAsync(cancellationToken); // External API ignores token
        _ = value;
    }

    public async Task GoodSemaphoreWaitAsync(SemaphoreSlim gate, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
    }

    public async Task GoodTimeoutOnlyWaitAsync(Task task)
    {
        await task.WaitAsync(TimeSpan.FromSeconds(1));
    }

    public async Task BadNoCommentAsync(Task uncancelableTask, CancellationToken cancellationToken)
    {
        await uncancelableTask.WaitAsync(cancellationToken); // expect: CT10
    }
}
