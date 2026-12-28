using FamilyLists.Core.Backup;
using FamilyLists.Core.Bills;
using FamilyLists.Core.Lists;
using FamilyLists.Core.Vault;
using static FamilyLists.Storage.Sqlite.SqlHelpers;

namespace FamilyLists.Storage.Sqlite;

/// <summary>A group's records exactly as stored, for the backup file.</summary>
public sealed class SqliteRecordStore(VaultDatabase db) : IRecordStore
{
    private static readonly (string Type, string Table)[] Tables =
    [
        (RecordTypes.List, "lists"), (RecordTypes.Month, "months"), (RecordTypes.Item, "items"),
        (RecordTypes.Bill, "bills"), (RecordTypes.BillLine, "bill_lines"),
    ];

    public Task<IReadOnlyList<BackupRecord>> ReadAllAsync(string familyId, CancellationToken cancellationToken = default) =>
        db.UseAsync<IReadOnlyList<BackupRecord>>(
            c => Tables.SelectMany(t => c.Query($"SELECT json FROM {t.Table} WHERE family_id = $f", r => new BackupRecord(t.Type, r.GetString(0)), ("$f", familyId))).ToList(),
            cancellationToken);

    public async Task WriteAllAsync(IReadOnlyList<BackupRecord> records, CancellationToken cancellationToken = default)
    {
        var lists = new SqliteListRepository(db);
        var bills = new SqliteBillRepository(db);
        await lists.SaveItemsAsync(records.Where(r => r.Type == RecordTypes.Item).Select(r => FromJson<ListItem>(r.Json)).ToList(), cancellationToken);
        foreach (var record in records)
        {
            await (record.Type switch
            {
                RecordTypes.List => lists.SaveListAsync(FromJson<ShoppingList>(record.Json), cancellationToken),
                RecordTypes.Month => lists.SaveMonthAsync(FromJson<MonthList>(record.Json), cancellationToken),
                RecordTypes.Bill => bills.SaveBillAsync(FromJson<Bill>(record.Json), cancellationToken),
                RecordTypes.BillLine => bills.SaveLineAsync(FromJson<BillLine>(record.Json), cancellationToken),
                _ => Task.CompletedTask,
            });
        }
    }
}
