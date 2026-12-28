// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System;
using System.Threading;

namespace Fixtures;

public sealed class CT08Fixture : IDisposable
{
    private CancellationTokenSource? _disposedField;
    private CancellationTokenSource? _leakedField;

    public void GoodUsingDeclaration(CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _ = cts.Token;
    }

    public void GoodUsingStatement()
    {
        using (var cts = new CancellationTokenSource())
        {
            _ = cts.Token;
        }
    }

    public void GoodFinallyDisposed(CancellationToken cancellationToken)
    {
        CancellationTokenSource? cts = null;
        try
        {
            cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _ = cts.Token;
        }
        finally
        {
            cts?.Dispose();
        }
    }

    public void GoodFieldDisposed()
    {
        _disposedField = new CancellationTokenSource();
    }

    public void BadUndisposedLocal()
    {
        var cts = new CancellationTokenSource(); // expect: CT08
        _ = cts.Token;
    }

    public void BadUndisposedLinked(CancellationToken cancellationToken)
    {
        CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); // expect: CT08
        _ = cts.Token;
    }

    public void BadUndisposedField()
    {
        _leakedField = new CancellationTokenSource(); // expect: CT08
        _ = _leakedField.Token;
    }

    public void Dispose()
    {
        _disposedField?.Dispose();
    }
}
