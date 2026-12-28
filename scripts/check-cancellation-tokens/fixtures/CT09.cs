// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Fixtures;

public class CT09Fixture
{
    public async Task GoodRethrowAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(1, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
    }

    public async Task GoodWhenFilterAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(1, cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
    }

    public async Task BadTaskCanceledExceptionAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(1, cancellationToken);
        }
        catch (TaskCanceledException) // expect: CT09
        {
            throw;
        }
    }

    public async Task BadSwallowedOperationCanceledExceptionAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(1, cancellationToken);
        }
        catch (OperationCanceledException) // expect: CT09
        {
        }
    }
}
