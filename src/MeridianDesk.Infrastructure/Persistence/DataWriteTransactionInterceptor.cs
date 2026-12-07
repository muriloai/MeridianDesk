using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MeridianDesk.Infrastructure.Persistence;

internal sealed class DataWriteTransactionInterceptor : DbTransactionInterceptor
{
    public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData) =>
        Handle(eventData, committed: true);

    public override Task TransactionCommittedAsync(
        DbTransaction transaction,
        TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        Handle(eventData, committed: true);
        return Task.CompletedTask;
    }

    public override void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData) =>
        Handle(eventData, committed: false);

    public override Task TransactionRolledBackAsync(
        DbTransaction transaction,
        TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        Handle(eventData, committed: false);
        return Task.CompletedTask;
    }

    private static void Handle(TransactionEndEventData eventData, bool committed)
    {
        if (eventData.Context is MeridianDeskDbContext context)
            context.HandleDataTransactionEnded(eventData.TransactionId, committed);
    }

}
