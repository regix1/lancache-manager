using System.Threading;
using System.Threading.Tasks;

namespace Fixtures;

public class CT04Fixture
{
    public async Task GoodForwardedAsync(int delayMs, CancellationToken cancellationToken)
    {
        await Task.Delay(delayMs, cancellationToken);
        await OptionalWorkAsync(delayMs, cancellationToken);
    }

    public async Task BadMissingForwardAsync(int delayMs, CancellationToken cancellationToken)
    {
        await Task.Delay(delayMs); // expect: CT04
    }

    public async Task BadInsideNonLastTokenAsync(CancellationToken cancellationToken, int delayMs) // expect: CT02
    {
        await Task.Delay(delayMs); // expect: CT04
        await OptionalWorkAsync(delayMs); // expect: CT04
        await Task.Delay(delayMs, cancellationToken);
    }

    private static Task OptionalWorkAsync(int delayMs, CancellationToken cancellationToken = default)
    {
        return Task.Delay(delayMs, cancellationToken);
    }
}
