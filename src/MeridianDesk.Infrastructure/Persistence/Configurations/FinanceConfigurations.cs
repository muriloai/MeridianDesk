using MeridianDesk.Core.Finance;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Infrastructure.Persistence.Configurations;

internal static class FinanceConfigurations
{
    public static void ApplyFinanceConfigurations(this ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<PaymentAccount>(e => e.HasKey(x => x.Id));
        modelBuilder.Entity<Purchase>(e => e.HasKey(x => x.Id));

        modelBuilder.Entity<FinancialObligation>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.StableKey).IsUnique();
            e.HasIndex(x => new { x.PaymentAccountId, x.DueDate });
        });

        modelBuilder.Entity<BalanceSnapshot>(e => e.HasKey(x => x.Id));
        modelBuilder.Entity<ExpectedIncome>(e => e.HasKey(x => x.Id));
        modelBuilder.Entity<SettlementEntry>(e => e.HasKey(x => x.Id));
    }
}
