using FamilyLists.Core.Lists;
using FamilyLists.Core.Vault;

namespace FamilyLists.Core.Bills;

/// <summary>One notification: "Asha added to Groceries" / "Milk, Eggs". Tapping it opens the list.</summary>
public sealed record News(string Key, string Title, string Body, string ListId);

/// <summary>
/// Words what another member added (C-020), one piece of news per list. Copies don't count: a new month's items come
/// from last month, and a bill's items are told as the bill.
/// </summary>
public static class GroupNews
{
    private const int MostNamed = 6;

    /// <param name="since">When this person joined: older records are history, not news.</param>
    public static async Task<IReadOnlyList<News>> DescribeAsync(
        string who, IReadOnlyList<(string Type, string Id)> added, string currency, DateTimeOffset since, IListRepository lists, IBillRepository bills, CancellationToken ct = default)
    {
        var newLists = new Dictionary<string, ShoppingList>();
        var items = new List<ListItem>();
        var newBills = new List<Bill>();
        foreach (var (type, id) in added)
        {
            switch (type)
            {
                case RecordTypes.List when await lists.GetListAsync(id, ct) is { IsDeleted: false } list && list.CreatedAt > since:
                    newLists[id] = list;
                    break;
                case RecordTypes.Item when await lists.GetItemAsync(id, ct) is { IsDeleted: false, Source: ItemSource.Added } item && item.CreatedAt > since:
                    items.Add(item);
                    break;
                case RecordTypes.Bill when await bills.GetBillAsync(id, ct) is { IsDeleted: false } bill && bill.CreatedAt > since:
                    newBills.Add(bill);
                    break;
            }
        }

        var news = new List<News>();
        foreach (var bill in newBills)
        {
            if (await lists.GetListAsync(bill.ListId, ct) is { IsDeleted: false } list)
            {
                var text = string.Join(" · ", new[] { bill.StoreName, bill.Total is null ? null : Money.Format(bill.Total, currency) }.Where(t => !string.IsNullOrEmpty(t)));
                news.Add(new News("bill:" + bill.Id, $"{who} added a bill to {list.Name}", text, list.Id));
            }
        }

        foreach (var listId in newLists.Keys.Union(items.Select(i => i.ListId)))
        {
            if (await lists.GetListAsync(listId, ct) is not { IsDeleted: false } list)
            {
                continue;
            }

            var names = items.Where(i => i.ListId == listId).OrderBy(i => i.Position).Select(i => i.Name).ToList();
            var body = string.Join(", ", names.Take(MostNamed)) + (names.Count > MostNamed ? $" and {names.Count - MostNamed} more" : "");
            news.Add(new News("list:" + listId, newLists.ContainsKey(listId) ? $"{who} added a list: {list.Name}" : $"{who} added to {list.Name}", body, listId));
        }

        return news;
    }
}
