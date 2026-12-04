using MeridianDesk.Core.Contexts;
using MeridianDesk.Core.Notes;
using MeridianDesk.Infrastructure.Contexts;

namespace MeridianDesk.Tests;

[TestClass]
public sealed class OwnerContextTests
{
    [TestMethod]
    public void ContextMembershipSeparatesLocalAccountAndAll()
    {
        var accountId = Guid.NewGuid();
        Assert.IsTrue(OwnerContext.Local.Includes(null));
        Assert.IsFalse(OwnerContext.Local.Includes(accountId));
        Assert.IsTrue(OwnerContext.ForAccount(accountId).Includes(accountId));
        Assert.IsFalse(OwnerContext.ForAccount(accountId).Includes(null));
        Assert.IsTrue(OwnerContext.All.Includes(null));
        Assert.IsTrue(OwnerContext.All.Includes(accountId));
        Assert.IsFalse(OwnerContext.Unavailable.Includes(null));
    }

    [TestMethod]
    public void QueryScopeFiltersWithoutMutatingOwnership()
    {
        var accountId = Guid.NewGuid();
        var records = new[]
        {
            new NoteItem { OwnerAccountId = null, Title = "local" },
            new NoteItem { OwnerAccountId = accountId, Title = "account" }
        }.AsQueryable();

        Assert.AreEqual("local", records.InContext(OwnerContext.Local).Single().Title);
        Assert.AreEqual("account", records.InContext(OwnerContext.ForAccount(accountId)).Single().Title);
        Assert.AreEqual(2, records.InContext(OwnerContext.All).Count());
        Assert.AreEqual("account", records.InContext(new OwnerContext(OwnerContextKind.All, IncludeLocal: false)).Single().Title);
        Assert.AreEqual(0, records.InContext(OwnerContext.Unavailable).Count());
    }
}
