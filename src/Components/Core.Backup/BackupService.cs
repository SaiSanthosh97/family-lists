using System.Globalization;
using System.Text.Json;
using FamilyLists.Core.Bills;
using FamilyLists.Core.Common;
using FamilyLists.Core.Families;
using FamilyLists.Core.Security;
using FamilyLists.Core.Sync;
using FamilyLists.Core.Vault;

namespace FamilyLists.Core.Backup;

/// <summary>Reads and writes a group's records as stored (implemented in Storage.Sqlite).</summary>
public interface IRecordStore
{
    /// <summary>Every record of the group, deleted ones and unconfirmed bills included.</summary>
    Task<IReadOnlyList<BackupRecord>> ReadAllAsync(string familyId, CancellationToken cancellationToken = default);

    Task WriteAllAsync(IReadOnlyList<BackupRecord> records, CancellationToken cancellationToken = default);
}

/// <summary>
/// Export: gathers this phone's whole vault (all families, keys, records, change logs and bill photos) into one
/// encrypted file. The Anthropic API key stays out of it. Import: writes an opened backup into a freshly created vault on a new phone, re-encrypting every
/// secret under the new phone's key ring.
/// </summary>
public sealed class BackupService(
    VaultSession session,
    IFamilyRepository families,
    IRecordStore records,
    BillService bills,
    ISyncStore sync,
    ISettingsStore settings,
    DeviceIdentityStore identity)
{
    public const string LastBackupKey = "backup.last";

    /// <summary>
    /// Restored phones skip ahead in their message numbering, in case messages were sent after the backup: family
    /// phones ignore numbers they have already seen. At least the time in seconds, so restoring the same backup a
    /// second time skips past the first.
    /// </summary>
    public const long SeqSafetyGap = 100_000;

    public async Task ExportAsync(Stream output, string password, int iterations = BackupKey.DefaultIterations, CancellationToken cancellationToken = default)
    {
        if (password.Length < BackupKey.MinPasswordLength)
        {
            throw new ArgumentException("The backup password is too short.", nameof(password));
        }

        var device = await identity.LoadAsync(cancellationToken) ?? throw new InvalidOperationException("No device identity on this phone.");
        var manifest = new BackupManifest
        {
            CreatedAt = session.Now,
            MemberId = device.MemberId,
            DisplayName = device.DisplayName,
            SigningPrivateKey = device.SigningPrivateKey,
            AgreementPrivateKey = device.AgreementPrivateKey,
        };

        var photos = new Dictionary<string, Bill>();
        foreach (var family in await families.ListAsync(cancellationToken))
        {
            var keys = new Dictionary<int, byte[]>();
            foreach (var (epoch, wrapped) in await families.GetAllKeysAsync(family.Id, cancellationToken))
            {
                if (session.KeyRing.Unprotect(wrapped, $"family/{family.Id}/{epoch}") is { } key)
                {
                    keys[epoch] = key;
                }
            }

            var all = await records.ReadAllAsync(family.Id, cancellationToken);
            foreach (var bill in PhotoBills(all))
            {
                photos[bill.PhotoId!] = bill;
            }

            manifest.Families.Add(new FamilyBackup
            {
                Family = family,
                Keys = keys,
                Records = [.. all],
                Changes = [.. await sync.ListChangesAsync(family.Id, cancellationToken)],
                MySeq = long.TryParse(await settings.GetAsync($"family.{family.Id}.seq", cancellationToken), out var seq) ? seq : 0,
                Removed = await settings.GetAsync($"family.{family.Id}.removed", cancellationToken) == "1",
                Outbox = [.. (await sync.OutboxAsync(family.Id, cancellationToken)).Select(i => new PendingChange(i.Kind, i.Payload))],
            });
        }

        await BackupFormat.WriteAsync(output, manifest, photos.Keys, id => bills.PhotoAsync(photos[id], cancellationToken), password, iterations, cancellationToken);

        // Only call it a backup once it has been opened again with the password.
        output.Position = 0;
        using (var check = await BackupFormat.OpenAsync(output, password, cancellationToken))
        {
            if (check.Manifest.Families.Count != manifest.Families.Count)
            {
                throw new InvalidDataException("The backup couldn't be read back.");
            }
        }

        await settings.SetAsync(LastBackupKey, session.Now.ToString("O", CultureInfo.InvariantCulture), cancellationToken);
    }

    public async Task<DateTimeOffset?> LastBackupAsync(CancellationToken cancellationToken = default) =>
        DateTimeOffset.TryParse(await settings.GetAsync(LastBackupKey, cancellationToken), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t : null;

    /// <summary>
    /// Writes a backup into this (new, empty) vault. The session must already use the backup's member id and keys
    /// (the bootstrapper creates it from the manifest), so the restored phone continues as the same family member.
    /// </summary>
    public async Task ImportAsync(OpenedBackup backup, CancellationToken cancellationToken = default)
    {
        foreach (var part in backup.Manifest.Families)
        {
            var family = part.Family;
            foreach (var (epoch, key) in part.Keys)
            {
                await families.SaveKeyAsync(family.Id, epoch, session.KeyRing.Protect(key, $"family/{family.Id}/{epoch}"), cancellationToken);
            }

            await families.SaveAsync(family, cancellationToken);
            await records.WriteAllAsync(part.Records, cancellationToken);
            foreach (var bill in PhotoBills(part.Records))
            {
                if (await backup.ReadFileAsync(bill.PhotoId!) is { } photo)
                {
                    await bills.StorePhotoAsync(bill.FamilyId, bill.PhotoId!, photo, cancellationToken);
                }
            }

            foreach (var change in part.Changes)
            {
                await sync.SaveChangeAsync(change, cancellationToken);
            }

            await settings.SetAsync($"family.{family.Id}.seq", Math.Max(part.MySeq + SeqSafetyGap, session.Now.ToUnixTimeSeconds()).ToString(CultureInfo.InvariantCulture), cancellationToken);
            foreach (var item in part.Outbox)
            {
                await sync.EnqueueAsync(family.Id, item.Kind, item.Payload, cancellationToken);
            }

            if (part.Removed)
            {
                await settings.SetAsync($"family.{family.Id}.removed", "1", cancellationToken);
            }
        }
    }

    private static IEnumerable<Bill> PhotoBills(IEnumerable<BackupRecord> all) =>
        all.Where(r => r.Type == RecordTypes.Bill)
            .Select(r => JsonSerializer.Deserialize<Bill>(r.Json, JsonDefaults.Options)!)
            .Where(b => b.PhotoId is not null && !b.IsDeleted);
}
