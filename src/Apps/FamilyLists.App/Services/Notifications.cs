using FamilyLists.Core.Bills;
using FamilyLists.Core.Lists;
using FamilyLists.Core.Sync;
using FamilyLists.Device.Reminders;

namespace FamilyLists.App.Services;

/// <summary>
/// Notifications: "Asha added to Groceries" once a sync has stored it (C-020, only while the app isn't on screen,
/// where the lists update by themselves), and expenses that are due (C-021).
/// </summary>
public sealed class Notifications(VaultHost host, SyncScheduler scheduler)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public void Start()
    {
        ListReminders.Initialize("Expenses due", "The day before and the morning an expense is due", Resource.Drawable.notification_icon, "An expense is due", async () =>
        {
            if (await host.EnsureOpenAsync())
            {
                await ReplanAsync();
            }
        });
        ListReminders.AddNewsChannel("Added by others", "When someone in your group adds something to a list");
        host.Added += added => _ = ShowAsync(added);
        host.Changed += change =>
        {
            if (change.Type is Core.Vault.RecordTypes.Item or Core.Vault.RecordTypes.Month or Core.Vault.RecordTypes.List or Core.Vault.RecordTypes.Family)
            {
                PlanSoon();
            }
        };
    }

    private CancellationTokenSource? _soon;

    /// <summary>One sync can change many items: plan once they've settled.</summary>
    private void PlanSoon()
    {
        _soon?.Cancel();
        var cts = _soon = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), cts.Token);
                await ReplanAsync();
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    public async Task ReplanAsync()
    {
        if (!host.IsOpen)
        {
            return;
        }

        await _gate.WaitAsync();
        try
        {
            var s = host.Services;
            var all = new List<ScheduledReminder>();
            foreach (var group in await s.Families.ListAsync())
            {
                if (await s.Sync.IsRemovedAsync(group.Id))
                {
                    continue;
                }

                foreach (var list in (await s.Lists.ListsAsync(group.Id)).Where(l => l.Kind == ListKind.Expenses))
                {
                    var months = new List<(string, IReadOnlyList<ListItem>)>();
                    foreach (var month in (await s.Lists.MonthsAsync(list.Id)).OrderBy(m => m.Period, StringComparer.Ordinal).TakeLast(3))
                    {
                        months.Add((month.Period, await s.Lists.ItemsAsync(list.Id, month.Id)));
                    }

                    all.AddRange(ExpenseReminders.Plan(list, months, s.Session.Now, TimeZoneInfo.Local).Select(r => new ScheduledReminder(
                        r.Key, r.FireAt, (r.DayBefore ? "Due tomorrow: " : "Due today: ") + string.Join(", ", r.Names),
                        r.Total > 0 ? $"{r.ListName} · {Display.Money(r.Total, group.Currency)}" : r.ListName, r.ListId)));
                }
            }

            ListReminders.ScheduleAll(all);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Android.Util.Log.Warn("FamilyLists", $"Planning reminders failed: {ex.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ShowAsync(RecordsAdded added)
    {
        try
        {
            var s = host.Services;
            if (scheduler.IsForeground || await s.Families.GetAsync(added.FamilyId) is not { } group || group.Find(s.Session.MemberId) is not { } me)
            {
                return;
            }

            var news = await GroupNews.DescribeAsync(
                added.Who, added.Records.Select(r => (r.Type, r.Id)).ToList(), group.Currency, me.JoinedAt, s.ListRepository, s.BillRepository);
            foreach (var one in news)
            {
                ListReminders.ShowNews(one.Key, one.Title, one.Body, one.ListId, "Something was added to a list");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Android.Util.Log.Warn("FamilyLists", $"Showing news failed: {ex.Message}");
        }
    }
}
