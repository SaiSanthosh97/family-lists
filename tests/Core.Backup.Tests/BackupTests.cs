using FamilyLists.Core.Backup;
using FamilyLists.Core.Bills;
using FamilyLists.Core.Common;
using FamilyLists.Core.Families;
using FamilyLists.Core.Lists;
using FamilyLists.Core.Receipts;
using FamilyLists.Core.Security;
using FamilyLists.Core.Sync;
using FamilyLists.Core.Vault;
using FamilyLists.Storage.Sqlite;

namespace FamilyLists.Core.Backup.Tests;

public sealed class BackupTests : IDisposable
{
    private const string Password = "correct horse";

    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 11, 17, 9, 0, 0, TimeSpan.Zero));
    private readonly List<string> _folders = [];

    private string NewFolder()
    {
        var folder = Path.Combine(Path.GetTempPath(), "fl-boot-" + Guid.NewGuid().ToString("N"));
        _folders.Add(folder);
        return folder;
    }

    /// <summary>The services the app would build on an opened vault (only what these tests need).</summary>
    private sealed record Services(ListService Lists, BillService Bills, BackupService Backup, SqliteFamilyRepository Families);

    private static Services Wire(OpenedVault vault)
    {
        var db = vault.Database;
        var settings = new SqliteSettings(db);
        var listRepo = new SqliteListRepository(db);
        var events = new VaultEvents([]);
        var lists = new ListService(vault.Session, listRepo, events);
        var bills = new BillService(vault.Session, new SqliteBillRepository(db), listRepo, lists, events, new FileVault(vault.FilesFolder), new SqliteFileKeyStore(db));
        var families = new SqliteFamilyRepository(db);
        var backup = new BackupService(vault.Session, families, new SqliteRecordStore(db), bills, new SqliteSyncStore(db), settings, new DeviceIdentityStore(settings, vault.Session.KeyRing));
        return new Services(lists, bills, backup, families);
    }

    [Fact]
    public async Task Backup_restores_everything_on_a_new_phone_as_the_same_member()
    {
        var oldVault = await new VaultBootstrapper(NewFolder(), new InMemoryKeyVault(), _clock).CreateAsync("Asha");
        var oldPhone = Wire(oldVault);
        var family = Family.Create("Our home", new Member
        {
            MemberId = oldVault.Session.MemberId,
            DisplayName = "Asha",
            SigningPublicKey = oldVault.Session.DeviceKeys.Public.Signing,
            AgreementPublicKey = oldVault.Session.DeviceKeys.Public.Agreement,
        }, _clock.UtcNow);
        oldVault.Session.Stamp(family);
        await oldPhone.Families.SaveAsync(family);
        var familyKey = AeadBox.NewKey();
        await oldPhone.Families.SaveKeyAsync(family.Id, 1, oldVault.Session.KeyRing.Protect(familyKey, $"family/{family.Id}/1"));

        var groceries = await oldPhone.Lists.CreateListAsync(family.Id, "Groceries", ListKind.Monthly);
        var month = await oldPhone.Lists.StartMonthAsync(groceries.Id, "2026-11");
        await oldPhone.Lists.AddItemAsync(groceries.Id, month.Id, "Zebra biscuits");
        var draft = await oldPhone.Bills.CreateDraftAsync(month.Id, new ReceiptDraft("FreshMart", null, null, null, null, 50m, [new("BISCUIT", "Zebra biscuits", 1, 50, 50)]), photo: [1, 2, 3]);
        var deleted = await oldPhone.Lists.CreateListAsync(family.Id, "Old chores", ListKind.Todo);
        await oldPhone.Lists.DeleteListAsync(deleted.Id);

        using var backupFile = new MemoryStream();
        await oldPhone.Backup.ExportAsync(backupFile, Password, iterations: 1000);
        Assert.NotNull(await oldPhone.Backup.LastBackupAsync());
        Assert.DoesNotContain("Zebra", System.Text.Encoding.UTF8.GetString(backupFile.ToArray()));
        var oldMember = oldVault.Session.MemberId;
        oldVault.Dispose();

        backupFile.Position = 0;
        using var restored = await new VaultBootstrapper(NewFolder(), new InMemoryKeyVault(), _clock).RestoreAsync(backupFile, Password);
        var newPhone = Wire(restored);

        Assert.Equal(oldMember, restored.Session.MemberId);
        Assert.Equal("Zebra biscuits", Assert.Single(await newPhone.Lists.ItemsAsync(groceries.Id, month.Id)).Name);
        Assert.Equal("Old chores", Assert.Single(await newPhone.Lists.DeletedListsAsync(family.Id)).Name);
        var bill = Assert.Single(await newPhone.Bills.BillsOfMonthAsync(month.Id));
        Assert.Equal((draft.Id, BillStatus.Draft), (bill.Id, bill.Status)); // still waiting to be checked
        Assert.Single(await newPhone.Bills.LinesAsync(bill.Id));
        Assert.Equal([1, 2, 3], await newPhone.Bills.PhotoAsync(bill));
        Assert.Equal(familyKey, restored.Session.KeyRing.Unprotect((await newPhone.Families.GetKeyAsync(family.Id, 1))!, $"family/{family.Id}/1"));
        Assert.Equal(_clock.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture),
            await new SqliteSettings(restored.Database).GetAsync($"family.{family.Id}.seq"));
    }

    [Fact]
    public async Task A_wrong_password_or_a_random_file_is_refused()
    {
        var vault = await new VaultBootstrapper(NewFolder(), new InMemoryKeyVault(), _clock).CreateAsync("Rahul");
        var phone = Wire(vault);
        using var backupFile = new MemoryStream();
        await phone.Backup.ExportAsync(backupFile, Password, iterations: 1000);
        vault.Dispose();

        backupFile.Position = 0;
        await Assert.ThrowsAsync<WrongBackupPasswordException>(() => BackupFormat.OpenAsync(backupFile, "another password"));
        await Assert.ThrowsAsync<InvalidDataException>(() => BackupFormat.OpenAsync(new MemoryStream([1, 2, 3, 4]), "another password"));
    }

    [Fact]
    public async Task A_failed_restore_leaves_the_existing_vault_alone()
    {
        var boot = new VaultBootstrapper(NewFolder(), new InMemoryKeyVault(), _clock);
        (await boot.CreateAsync("Rahul")).Dispose();
        await Assert.ThrowsAsync<InvalidDataException>(() => boot.RestoreAsync(new MemoryStream([1, 2, 3, 4]), Password));
        using var still = await boot.UnlockAsync();
        Assert.Equal("Rahul", still!.Session.DisplayName);
    }

    [Fact]
    public async Task A_short_password_or_a_cut_off_file_is_refused()
    {
        using var vault = await new VaultBootstrapper(NewFolder(), new InMemoryKeyVault(), _clock).CreateAsync("Rahul");
        var phone = Wire(vault);
        using var file = new MemoryStream();
        await Assert.ThrowsAsync<ArgumentException>(() => phone.Backup.ExportAsync(file, "short", iterations: 1000));
        await phone.Backup.ExportAsync(file, Password, iterations: 1000);
        var cut = file.ToArray()[..^40];
        await Assert.ThrowsAsync<InvalidDataException>(() => BackupFormat.OpenAsync(new MemoryStream(cut), Password));
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var folder in _folders.Where(Directory.Exists))
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
