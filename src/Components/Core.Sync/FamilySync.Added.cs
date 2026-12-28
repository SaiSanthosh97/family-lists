namespace FamilyLists.Core.Sync;

/// <summary>One record another member added.</summary>
public sealed record AddedRecord(string Type, string Id);

/// <summary>Everything new from one member in one sync.</summary>
public sealed record RecordsAdded(string FamilyId, string MemberId, string Who, IReadOnlyList<AddedRecord> Records);

/// <summary>
/// "Asha added 3 things" (C-020). Told once, at the end of a sync, when everything that arrived has been stored; so
/// what the notification talks about is already in the list. Sync only says which records are new; the app words it.
/// </summary>
public sealed partial class FamilySync
{
    /// <summary>Someone else's new records have arrived and are stored on this phone.</summary>
    public event Action<RecordsAdded>? Added;

    private void AnnounceAdded(Cycle ctx)
    {
        foreach (var group in ctx.New.Where(n => n.Author != Me).GroupBy(n => n.Author))
        {
            Added?.Invoke(new RecordsAdded(
                ctx.Family.Id, group.Key, ctx.Family.Find(group.Key)?.DisplayName ?? "Someone", [.. group.Select(n => new AddedRecord(n.Type, n.Id))]));
        }

        ctx.New.Clear();
    }
}
