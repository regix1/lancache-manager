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
