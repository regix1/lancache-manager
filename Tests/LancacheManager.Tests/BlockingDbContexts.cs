using LancacheManager.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// A database context source that pauses its first asynchronous create, which suites use to hold a
/// write open while they probe what waits behind it.
/// </summary>
internal sealed class BlockingDbContexts : IDbContextFactory<AppDbContext>
{
    private readonly IDbContextFactory<AppDbContext> _inner;
    private int _asyncCreateCount;

    public BlockingDbContexts(DbContextOptions<AppDbContext> options)
        : this(new TestDbContextFactory(options))
    {
    }

    public BlockingDbContexts(IDbContextFactory<AppDbContext> inner)
    {
        _inner = inner;
    }

    public TaskCompletionSource<bool> FirstCreateStarted { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource<bool> ReleaseFirstCreate { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int AsyncCreateCount => Volatile.Read(ref _asyncCreateCount);

    public AppDbContext CreateDbContext() => _inner.CreateDbContext();

    public async Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Increment(ref _asyncCreateCount) == 1)
        {
            FirstCreateStarted.TrySetResult(true);
            // TaskCompletionSource.Task takes no token
            await ReleaseFirstCreate.Task.WaitAsync(cancellationToken);
        }

        return await _inner.CreateDbContextAsync(cancellationToken);
    }
}
