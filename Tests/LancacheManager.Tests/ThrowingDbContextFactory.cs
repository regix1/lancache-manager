using LancacheManager.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

internal sealed class ThrowingDbContextFactory : IDbContextFactory<AppDbContext>
{
    private int _calls;

    public int Calls => Volatile.Read(ref _calls);

    public AppDbContext CreateDbContext()
    {
        Interlocked.Increment(ref _calls);
        throw new InvalidOperationException("context creation failed");
    }

    public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _calls);
        return Task.FromException<AppDbContext>(new InvalidOperationException("context creation failed"));
    }
}
