using System.Linq.Expressions;
using MeridianDesk.Core.Contexts;

namespace MeridianDesk.Infrastructure.Contexts;

public static class OwnerContextQueryExtensions
{
    public static IQueryable<T> InContext<T>(this IQueryable<T> query, OwnerContext context) where T : IOwnedRecord =>
        context.Kind switch
        {
            OwnerContextKind.All when context.IncludeLocal => query,
            OwnerContextKind.All => query.Where(BuildNotLocalPredicate<T>()),
            OwnerContextKind.Local => query.Where(BuildOwnerPredicate<T>(null)),
            OwnerContextKind.Account => query.Where(BuildOwnerPredicate<T>(context.AccountId)),
            _ => query.Where(_ => false)
        };

    private static Expression<Func<T, bool>> BuildOwnerPredicate<T>(Guid? id) where T : IOwnedRecord
    {
        var row = Expression.Parameter(typeof(T), "row");
        var owner = Expression.Property(row, nameof(IOwnedRecord.OwnerAccountId));
        return Expression.Lambda<Func<T, bool>>(Expression.Equal(owner, Expression.Constant(id, typeof(Guid?))), row);
    }

    private static Expression<Func<T, bool>> BuildNotLocalPredicate<T>() where T : IOwnedRecord
    {
        var row = Expression.Parameter(typeof(T), "row");
        var owner = Expression.Property(row, nameof(IOwnedRecord.OwnerAccountId));
        return Expression.Lambda<Func<T, bool>>(Expression.NotEqual(owner, Expression.Constant(null, typeof(Guid?))), row);
    }
}
