using System.Buffers.Binary;
using System.Globalization;
using System.Reflection;
using System.Resources;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Contexts;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.People;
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

    [TestMethod]
    public void CurrencyFormatting_And_Parsing_SupportsUsdAndBrl()
    {
        Assert.Contains("$", DomainPrimitives.FormatCurrency(12345, "USD"));
        Assert.Contains("123.45", DomainPrimitives.FormatCurrency(12345, "USD"));
        Assert.Contains("R$", DomainPrimitives.FormatCurrency(12345, "BRL"));
        Assert.Contains("123,45", DomainPrimitives.FormatCurrency(12345, "BRL"));

        Assert.IsTrue(DomainPrimitives.TryParseCurrencyToCents("$1,234.56", out var usd) && usd == 123456);
        Assert.IsTrue(DomainPrimitives.TryParseCurrencyToCents("R$ 1.234,56", out var brl) && brl == 123456);
        Assert.IsTrue(DomainPrimitives.TryParseCurrencyToCents("EUR 99.90", out var eur) && eur == 9990);
    }

    [TestMethod]
    public void CountryCallingCodeCatalog_SearchMatchesNameIsoAndDialCode()
    {
        var byName = CountryCallingCodeCatalog.Search("brazil");
        Assert.IsTrue(byName.Any(c => c.IsoCode == "BR" && c.DialCode == "+55"));

        var byDial = CountryCallingCodeCatalog.Search("55");
        Assert.IsTrue(byDial.Any(c => c.IsoCode == "BR" && c.DialCode == "+55"));

        var byPlusDial = CountryCallingCodeCatalog.Search("+351");
        Assert.IsTrue(byPlusDial.Any(c => c.IsoCode == "PT"));

        var (normalizedUs, needsUsFix) = PhoneNormalizer.Normalize("(415) 555-2671", "+1");
        Assert.AreEqual("+14155552671", normalizedUs);
        Assert.IsTrue(needsUsFix);

        var (normalizedBr, needsBrFix) = PhoneNormalizer.Normalize("11 99888-7766", "+55");
        Assert.AreEqual("+5511998887766", normalizedBr);
        Assert.IsTrue(needsBrFix);
    }

    [TestMethod]
    public void MdVaultHeader_PersistsCurrencyAndPhoneCountryInPublicHeader()
    {
        var masterKey = VaultCrypto.GenerateMasterKey();
        var now = new DateTimeOffset(2026, 12, 7, 11, 0, 0, TimeSpan.Zero);
        var (header, _) = VaultCrypto.CreateVaultHeader(
            masterKey,
            "StrongPass123",
            schemaVersion: 1,
            seriesLabel: "v1.0",
            minAppVersion: "0.1.0",
            uiLanguage: "pt-BR",
            nowUtc: now,
            kdf: Argon2Parameters.FastForTests,
            currencyCode: "BRL",
            defaultPhoneCountryCode: "+55");

        var slot = MdVaultHeader.EncodeSlot(header);
        var parsed = MdVaultHeader.TryParseSlot(slot);
        Assert.IsNotNull(parsed);
        Assert.AreEqual("pt-BR", parsed.UiLanguage);
        Assert.AreEqual("BRL", parsed.CurrencyCode);
        Assert.AreEqual("+55", parsed.DefaultPhoneCountryCode);
    }

    [TestMethod]
    public void MdVaultHeader_RejectsInvalidIdentityVersionsDatesAndTruncatedFields()
    {
        var masterKey = VaultCrypto.GenerateMasterKey();
        var now = new DateTimeOffset(2026, 12, 7, 11, 0, 0, TimeSpan.Zero);
        var (header, _) = VaultCrypto.CreateVaultHeader(
            masterKey,
            "StrongPass123",
            schemaVersion: 1,
            seriesLabel: "v1.0",
            minAppVersion: "1.0.0",
            uiLanguage: "pt-BR",
            nowUtc: now,
            kdf: Argon2Parameters.FastForTests);
        var validSlot = MdVaultHeader.EncodeSlot(header);

        Assert.IsNotNull(MdVaultHeader.TryParseSlot(validSlot));
        Assert.IsNull(MdVaultHeader.TryParseSlot(MutateInt32(validSlot, 20, 0)));
        Assert.IsNull(MdVaultHeader.TryParseSlot(MutateUInt64(validSlot, 12, 0)));
        Assert.IsNull(MdVaultHeader.TryParseSlot(MutateBytes(validSlot, 24, new byte[16])));
        Assert.IsNull(MdVaultHeader.TryParseSlot(MutateInt64(validSlot, 40, now.AddSeconds(1).ToUnixTimeMilliseconds())));

        var futureFormatSlot = MutateUInt16(validSlot, 8, (ushort)(MdVaultHeader.CurrentContainerFormatVersion + 1));
        Assert.AreEqual((ushort)(MdVaultHeader.CurrentContainerFormatVersion + 1), MdVaultHeader.TryParseSlot(futureFormatSlot)?.ContainerFormatVersion);

        Assert.Throws<InvalidDataException>(() => MdVaultHeader.EncodeSlot(header with { SchemaVersion = 0 }));
        Assert.Throws<InvalidDataException>(() => MdVaultHeader.EncodeSlot(header with { VaultId = Guid.Empty }));
        Assert.Throws<InvalidDataException>(() => MdVaultHeader.EncodeSlot(header with { MinAppVersion = "one.point.zero" }));
        Assert.Throws<InvalidDataException>(() => MdVaultHeader.EncodeSlot(header with { SeriesLabel = new string('é', 8) }));
        Assert.IsGreaterThan(0, MdVaultHeader.CompareAppVersions("1.0.0-rc.1", "1.0.0-rc.2"));
        Assert.IsGreaterThan(0, MdVaultHeader.CompareAppVersions("1.0.0-rc.2", "1.0.0"));
    }

    [TestMethod]
    public void MdVaultHeader_RejectsConflictingValidSlotsInsteadOfChangingVaultIdentity()
    {
        var masterKey = VaultCrypto.GenerateMasterKey();
        var now = new DateTimeOffset(2026, 12, 7, 11, 0, 0, TimeSpan.Zero);
        var (header, _) = VaultCrypto.CreateVaultHeader(
            masterKey,
            "StrongPass123",
            schemaVersion: 1,
            seriesLabel: "v1.0",
            minAppVersion: "1.0.0",
            uiLanguage: "en",
            nowUtc: now,
            kdf: Argon2Parameters.FastForTests);
        var firstSlot = MdVaultHeader.EncodeSlot(header);
        var secondSlot = MutateBytes(firstSlot, 24, Guid.NewGuid().ToByteArray());
        var path = Path.Combine(Path.GetTempPath(), $"md_header_conflict_{Guid.NewGuid():N}.mdvault");
        try
        {
            File.WriteAllBytes(path, firstSlot.Concat(secondSlot).ToArray());
            Assert.IsNull(MdVaultHeader.TryRead(path));
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    private static byte[] MutateInt32(byte[] slot, int offset, int value)
    {
        var copy = slot.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(copy.AsSpan(offset, sizeof(int)), value);
        RecomputeSlotHash(copy);
        return copy;
    }

    private static byte[] MutateInt64(byte[] slot, int offset, long value)
    {
        var copy = slot.ToArray();
        BinaryPrimitives.WriteInt64LittleEndian(copy.AsSpan(offset, sizeof(long)), value);
        RecomputeSlotHash(copy);
        return copy;
    }

    private static byte[] MutateUInt16(byte[] slot, int offset, ushort value)
    {
        var copy = slot.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(copy.AsSpan(offset, sizeof(ushort)), value);
        RecomputeSlotHash(copy);
        return copy;
    }

    private static byte[] MutateUInt64(byte[] slot, int offset, ulong value)
    {
        var copy = slot.ToArray();
        BinaryPrimitives.WriteUInt64LittleEndian(copy.AsSpan(offset, sizeof(ulong)), value);
        RecomputeSlotHash(copy);
        return copy;
    }

    private static byte[] MutateBytes(byte[] slot, int offset, byte[] value)
    {
        var copy = slot.ToArray();
        value.CopyTo(copy, offset);
        RecomputeSlotHash(copy);
        return copy;
    }

    private static void RecomputeSlotHash(byte[] slot) =>
        SHA256.HashData(slot.AsSpan(0, 2016), slot.AsSpan(2016, 32));
}
