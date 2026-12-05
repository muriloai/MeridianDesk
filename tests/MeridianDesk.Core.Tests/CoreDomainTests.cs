using System.Globalization;
using System.Reflection;
using System.Resources;
using System.Text.RegularExpressions;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Contexts;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Resources;
using MeridianDesk.Core.Sync;
using MeridianDesk.Core.Vault;

namespace MeridianDesk.Core.Tests;

[TestClass]
public sealed partial class CoreDomainTests
{
    [GeneratedRegex(@"\{(\d+)(?:[^}]*)\}")]
    private static partial Regex FormatPlaceholderRegex();

    [TestMethod]
    public void CoreTestsAssembly_HasNoWpfOrNativeSqlCipherDependencies()
    {
        var referenced = typeof(CoreDomainTests).Assembly
            .GetReferencedAssemblies()
            .Select(a => a.Name)
            .ToArray();

        CollectionAssert.DoesNotContain(referenced, "PresentationFramework");
        CollectionAssert.DoesNotContain(referenced, "WindowsBase");
        CollectionAssert.DoesNotContain(referenced, "MeridianDesk.Infrastructure");
        CollectionAssert.DoesNotContain(referenced, "MeridianDesk.App");
        Assert.IsFalse(File.Exists(Path.Combine(AppContext.BaseDirectory, "e_sqlcipher.dll")));
    }

    [TestMethod]
    public void DomainPrimitives_SplitInstallmentsAndDates_PreserveExactTotals()
    {
        var installments = DomainPrimitives.SplitInstallments(10_000, 3);
        CollectionAssert.AreEqual(new long[] { 3334, 3333, 3333 }, installments.ToArray());
        Assert.AreEqual(10_000, installments.Sum());

        Assert.AreEqual(new DateOnly(2025, 2, 28), DomainPrimitives.ResolveBirthdayForYear(2, 29, 2025));
        Assert.AreEqual(new DateOnly(2024, 2, 29), DomainPrimitives.ResolveBirthdayForYear(2, 29, 2024));
    }

    [TestMethod]
    public void OwnerContext_SeparatesLocalAccountAndAll()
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
    public async Task SessionLockCoordinators_ReleaseBothLocksInReverseOrderOnVerifyFailure()
    {
        var locks = new SessionLockCoordinators();
        var accountId = Guid.NewGuid();
        var recordId = Guid.NewGuid();
        var call = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            locks.AcquireVerifiedAsync(
                _ =>
                {
                    call++;
                    if (call == 2)
                        throw new InvalidOperationException("verify failed");
                    return Task.FromResult(new MutationLockPlan<int>(
                        new HashSet<Guid> { accountId },
                        [(TransferRecordKind.Note, recordId)],
                        1));
                },
                (a, b) => a.Snapshot == b.Snapshot,
                "changed"));

        await using (await locks.Accounts.AcquireAsync([accountId]).WaitAsync(TimeSpan.FromSeconds(1)))
        await using (await locks.Records.AcquireAsync(TransferRecordKind.Note, recordId).WaitAsync(TimeSpan.FromSeconds(1)))
        {
        }
    }

    [TestMethod]
    public async Task ActionExecutionGate_DeduplicatesConcurrentRunsAndAllowsSubsequentRun()
    {
        var gate = new ActionExecutionGate();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runs = 0;

        var first = gate.TryRunAsync("export", async () =>
        {
            Interlocked.Increment(ref runs);
            entered.TrySetResult();
            await release.Task;
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.IsFalse(await gate.TryRunAsync("export", () => { Interlocked.Increment(ref runs); return Task.CompletedTask; }));
        release.TrySetResult();
        Assert.IsTrue(await first);
        Assert.AreEqual(1, runs);

        Assert.IsTrue(await gate.TryRunAsync("export", () => { Interlocked.Increment(ref runs); return Task.CompletedTask; }));
        Assert.AreEqual(2, runs);
    }

    [TestMethod]
    public void VaultCrypto_CreateAndUnprotectMetadata_RoundTripsAndRejectsWrongPassword()
    {
        var masterKey = VaultCrypto.GenerateMasterKey();
        var (metadata, recoveryKey) = VaultCrypto.CreateVaultMetadata(
            masterKey, "SenhaForte123", schemaVersion: 1, DateTimeOffset.UtcNow, Argon2Parameters.FastForTests);

        var restored = VaultCrypto.TryUnprotectWithPassword(metadata, "SenhaForte123");
        Assert.IsNotNull(restored);
        CollectionAssert.AreEqual(masterKey, restored);

        var recovered = VaultCrypto.TryUnprotectWithRecoveryKey(metadata, recoveryKey);
        Assert.IsNotNull(recovered);
        CollectionAssert.AreEqual(masterKey, recovered);

        Assert.IsNull(VaultCrypto.TryUnprotectWithPassword(metadata, "SenhaErrada"));
    }

    [TestMethod]
    public void ResxResources_AllKeysMatchInEnglishAndPortuguese()
    {
        var enCulture = CultureInfo.GetCultureInfo("en");
        var ptCulture = CultureInfo.GetCultureInfo("pt-BR");
        var properties = typeof(Strings)
            .GetProperties(BindingFlags.Public | BindingFlags.Static)
            .Where(p => p.PropertyType == typeof(string) && p.Name != nameof(Strings.Culture))
            .ToList();

        var manager = Strings.ResourceManager;
        var neutralAttr = typeof(Strings).Assembly.GetCustomAttribute<NeutralResourcesLanguageAttribute>();
        Assert.AreEqual("en", neutralAttr?.CultureName);

        foreach (var prop in properties)
        {
            var enValue = manager.GetString(prop.Name, enCulture);
            var ptValue = manager.GetString(prop.Name, ptCulture);
            Assert.IsFalse(string.IsNullOrWhiteSpace(enValue), $"Missing en for {prop.Name}");
            Assert.IsFalse(string.IsNullOrWhiteSpace(ptValue), $"Missing pt-BR for {prop.Name}");

            var enPh = FormatPlaceholderRegex().Matches(enValue!).Select(m => m.Groups[1].Value).Distinct().OrderBy(x => x).ToArray();
            var ptPh = FormatPlaceholderRegex().Matches(ptValue!).Select(m => m.Groups[1].Value).Distinct().OrderBy(x => x).ToArray();
            CollectionAssert.AreEqual(enPh, ptPh, $"Placeholder mismatch on {prop.Name}");
        }
    }
}
