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
