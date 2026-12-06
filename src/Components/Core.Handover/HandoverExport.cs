using System.IO.Compression;
using System.Text;
using System.Text.Json;
using FamilyLists.Core.Bills;
using FamilyLists.Core.Common;
using FamilyLists.Core.Families;
using FamilyLists.Core.Lists;
using FamilyLists.Core.Security;
using FamilyLists.Core.Sync;
using FamilyLists.Core.Vault;

namespace FamilyLists.Core.Handover;

// The hand-over contract, the same records as the receiving app's HandoverBundle (HomeTracker.Platform.Migration.
// Handover): a zip with "bundle.json" and "files/<id>", sealed with RecipientBox to the receiving app's one-time key,
// label "handover/v1". Format 1; never change it.

public sealed record HandoverBundle(
    int Format,
    string App,
    string Dialect,
    HandoverIdentity Identity,
    List<HandoverGroup> Groups,
    List<HandoverRecord> Records,
    List<HandoverFile> Files,
    string? CurrentGroupId);

public sealed record HandoverIdentity(string MemberId, string DisplayName, string Signing, string Agreement);

public sealed record HandoverGroup(string Family, Dictionary<string, string> Keys, long LastSequence, List<string> Changes, bool Removed);

public sealed record HandoverRecord(string Type, string FamilyId, string Id, string Json);

public sealed record HandoverFile(string Id, string FamilyId, string Kind, string Entry);

/// <summary>
/// Packs everything Family Lists has on this phone for the app it became part of: this phone's identity (its member id
/// and keys, which the group pins, so nobody joins again), every group with its keys and message numbering, every list,
/// month, item, bill and bill line (deleted lists too, so they can still be brought back), and the bill photos.
/// </summary>
public sealed class HandoverExport(
    VaultSession session,
    IFamilyRepository families,
    ISettingsStore settings,
    ISyncStore store,
    IListRepository lists,
    IBillRepository bills,
    BillService billService)
{
    public const int Format = 1;
    public const string SealLabel = "handover/v1";

    /// <summary>The zip, sealed so only the receiving app's one-time key opens it.</summary>
    public async Task<byte[]> ExportSealedAsync(byte[] receiverPublicKey, string? currentFamilyId, CancellationToken ct = default) =>
        RecipientBox.Seal(receiverPublicKey, await ExportZipAsync(currentFamilyId, ct), SealLabel);

    public async Task<byte[]> ExportZipAsync(string? currentFamilyId, CancellationToken ct = default)
    {
        var (signing, agreement) = session.DeviceKeys.ExportPrivate();
        var bundle = new HandoverBundle(
            Format,
            "familylists",
            "fl",
            new HandoverIdentity(session.MemberId, session.DisplayName, Convert.ToBase64String(signing), Convert.ToBase64String(agreement)),
            [],
            [],
            [],
            currentFamilyId);

        using var zipStream = new MemoryStream();
        using (var zip = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var family in await families.ListAsync(ct))
            {
                var keys = new Dictionary<string, string>();
                foreach (var (epoch, wrapped) in await families.GetAllKeysAsync(family.Id, ct))
                {
                    if (session.KeyRing.Unprotect(wrapped, $"family/{family.Id}/{epoch}") is { } key)
                    {
                        keys[epoch.ToString(System.Globalization.CultureInfo.InvariantCulture)] = Convert.ToBase64String(key);
                    }
                }

                var seq = long.TryParse(await settings.GetAsync($"family.{family.Id}.seq", ct), out var n) ? n : 0;
                var removed = await settings.GetAsync($"family.{family.Id}.removed", ct) == "1";
                var changes = (await store.ListChangesAsync(family.Id, ct)).Select(Json).ToList();
                bundle.Groups.Add(new HandoverGroup(Json(family), keys, seq, changes, removed));
                if (removed)
                {
                    continue;
                }

                foreach (var list in (await lists.ListsAsync(family.Id, ct)).Concat(await lists.DeletedListsAsync(family.Id, ct)))
                {
                    bundle.Records.Add(new HandoverRecord(RecordTypes.List, family.Id, list.Id, Json(list)));
                    foreach (var month in await lists.MonthsAsync(list.Id, ct))
                    {
                        bundle.Records.Add(new HandoverRecord(RecordTypes.Month, family.Id, month.Id, Json(month)));
                    }

                    foreach (var item in await lists.AllItemsAsync(list.Id, ct))
                    {
                        bundle.Records.Add(new HandoverRecord(RecordTypes.Item, family.Id, item.Id, Json(item)));
                    }

                    foreach (var bill in await bills.BillsOfListAsync(list.Id, ct))
                    {
                        bundle.Records.Add(new HandoverRecord(RecordTypes.Bill, family.Id, bill.Id, Json(bill)));
                        foreach (var line in await bills.LinesAsync(bill.Id, ct))
                        {
                            bundle.Records.Add(new HandoverRecord(RecordTypes.BillLine, family.Id, line.Id, Json(line)));
                        }

                        // A bill photo stays on the phone that took it: only this phone's own come over.
                        if (bill.PhotoId is { } photoId && bill.PhotoOn == session.MemberId && await billService.PhotoAsync(bill, ct) is { } photo)
                        {
                            var entry = "files/" + photoId;
                            await using (var s = zip.CreateEntry(entry, CompressionLevel.NoCompression).Open())
                            {
                                await s.WriteAsync(photo, ct);
                            }

                            bundle.Files.Add(new HandoverFile(photoId, family.Id, "bill-photo", entry));
                        }
                    }
                }
            }

            await using var json = zip.CreateEntry("bundle.json").Open();
            await json.WriteAsync(Encoding.UTF8.GetBytes(Json(bundle)), ct);
        }

        return zipStream.ToArray();
    }

    private static string Json<T>(T value) => JsonSerializer.Serialize(value, JsonDefaults.Options);
}
