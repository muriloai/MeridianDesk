using System.Linq.Expressions;
using MeridianDesk.Core.Contexts;

namespace MeridianDesk.Infrastructure.Contexts;

public static class OwnerContextQueryExtensions
{
    public static IQueryable<T> InContext<T>(this IQueryable<T> query, OwnerContext context) where T : IOwnedRecord =>
        context.Kind switch
        {
            OwnerContextKind.All when context.IncludeLocal => query,
            OwnerContextKind.All => query.Where(x => x.OwnerAccountId != null),
            OwnerContextKind.Local => query.Where(x => x.OwnerAccountId == null),
            OwnerContextKind.Account => query.Where(BuildOwnerPredicate<T>(context.AccountId)),
            _ => query.Where(_ => false)
        };

    private static Expression<Func<T, bool>> BuildOwnerPredicate<T>(Guid? id) where T : IOwnedRecord => x => x.OwnerAccountId == id;
}
