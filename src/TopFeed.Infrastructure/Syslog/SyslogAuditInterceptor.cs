using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TopFeed.Infrastructure.Persistence;

namespace TopFeed.Infrastructure.Syslog;

/// <summary>
/// Hands every audit entry and every alert that is raised or resolved to the <see cref="SyslogQueue"/>, wherever in
/// TopFeed it is saved. Only what is really stored is sent: after the save, or after the commit of the transaction
/// around it, and nothing when either fails.
/// </summary>
public sealed class SyslogAuditInterceptor(SyslogQueue queue) : SaveChangesInterceptor, IDbTransactionInterceptor
{
    private readonly ConditionalWeakTable<DbContext, List<Action>> _pending = new();

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Collect(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Collect(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        Saved(eventData.Context);
        return result;
    }

    public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        Saved(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData) => Drop(eventData.Context);

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        Drop(eventData.Context);
        return Task.CompletedTask;
    }

    void IDbTransactionInterceptor.TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData) => Send(eventData.Context);

    Task IDbTransactionInterceptor.TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken)
    {
        Send(eventData.Context);
        return Task.CompletedTask;
    }

    void IDbTransactionInterceptor.TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData) => Drop(eventData.Context);

    Task IDbTransactionInterceptor.TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken)
    {
        Drop(eventData.Context);
        return Task.CompletedTask;
    }

    private void Collect(DbContext? context)
    {
        if (context is null) return;
        var found = new List<Action>();
        foreach (var e in context.ChangeTracker.Entries<ConfigAuditEntity>())
            if (e.State == EntityState.Added) { var a = e.Entity; found.Add(() => queue.Audit(a)); }
        foreach (var e in context.ChangeTracker.Entries<AlertEntity>())
        {
            var a = e.Entity;
            // New ones as they show up: not those that go into the one-time baseline report or are held back by the circuit breaker.
            if (e.State == EntityState.Added && a.Status == "open" && !a.Baseline) found.Add(() => queue.Alert(a, resolved: false));
            else if (e.State == EntityState.Modified && e.Property(x => x.Status) is { IsModified: true } status && !Equals(status.OriginalValue, status.CurrentValue))
            {
                if (a.Status == "open") found.Add(() => queue.Alert(a, resolved: false));
                else if (a.Status == "resolved") found.Add(() => queue.Alert(a, resolved: true));
            }
        }
        if (found.Count == 0) return;
        lock (_pending) _pending.GetOrCreateValue(context).AddRange(found);
    }

    /// <summary>Inside a transaction the messages wait for its commit.</summary>
    private void Saved(DbContext? context)
    {
        if (context?.Database.CurrentTransaction is null) Send(context);
    }

    private void Send(DbContext? context)
    {
        if (context is null) return;
        List<Action>? actions;
        lock (_pending)
        {
            if (!_pending.TryGetValue(context, out actions)) return;
            _pending.Remove(context);
        }
        foreach (var a in actions) a();
    }

    private void Drop(DbContext? context)
    {
        if (context is null) return;
        lock (_pending) _pending.Remove(context);
    }
}
