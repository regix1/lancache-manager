using System;
using System.Threading;

namespace Fixtures;

public class CT11Fixture
{
    public void GoodDuration(CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
    }

    public void BadDateTimeSubtraction(DateTime expiresAt, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(expiresAt - DateTime.UtcNow); // expect: CT11
    }

    public void BadDateTimeOffsetSubtraction(DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(expiresAt - DateTimeOffset.UtcNow); // expect: CT11
    }

    public void BadLocalDateTimeSubtraction(DateTime expiresAt, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        TimeSpan remaining = expiresAt - DateTime.UtcNow;
        cts.CancelAfter(remaining); // expect: CT11
    }
}
