using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace LancacheManager.Tests;

internal sealed class InsertGate<TRow>(Func<Task>? onSaving = null, Action? onSaved = null) : SaveChangesInterceptor
    where TRow : class
{
    private bool _added;

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData saving,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        _added = saving.Context?.ChangeTracker.Entries<TRow>().Any(entry => entry.State == EntityState.Added) == true;
        if (_added && onSaving is not null)
        {
            await onSaving();
        }

        return result;
    }

    public override ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData saved,
        int result,
        CancellationToken cancellationToken = default)
    {
        if (_added)
        {
            _added = false;
            onSaved?.Invoke();
        }

        return base.SavedChangesAsync(saved, result, cancellationToken);
    }
}
