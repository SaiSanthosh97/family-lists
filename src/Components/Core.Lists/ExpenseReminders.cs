namespace FamilyLists.Core.Lists;

/// <summary>Everything of one list that is due on one day, told together.</summary>
/// <param name="DayBefore">True for "due tomorrow", false for "due today".</param>
public sealed record ExpenseReminder(string Key, DateTimeOffset FireAt, string ListId, string ListName, bool DayBefore, IReadOnlyList<string> Names, decimal Total);

/// <summary>
/// Plans reminders for expenses with a due day (C-021): at nine in the morning the day before and on the day, for
/// what isn't paid yet. If a month hasn't been started, the latest month before it tells what to expect, so rent due
/// on the 1st is not missed.
/// </summary>
public static class ExpenseReminders
{
    public const int Hour = 9;

    /// <param name="months">The list's months with their items, oldest first.</param>
    public static IReadOnlyList<ExpenseReminder> Plan(ShoppingList list, IReadOnlyList<(string Period, IReadOnlyList<ListItem> Items)> months, DateTimeOffset now, TimeZoneInfo zone)
    {
        var plan = new List<ExpenseReminder>();
        var local = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        foreach (var period in new[] { Period.Of(local), Period.Shift(Period.Of(local), 1) })
        {
            var month = months.LastOrDefault(m => string.CompareOrdinal(m.Period, period) <= 0);
            if (month.Items is null)
            {
                continue;
            }

            var started = month.Period == period;
            var open = month.Items.Where(i => !i.IsDeleted && (!started || (i.Included && !i.Bought)) && i.DueDay is not null);
            foreach (var day in open.GroupBy(i => Expenses.DueDate(i, period)!.Value))
            {
                foreach (var before in new[] { true, false })
                {
                    var at = day.Key.AddDays(before ? -1 : 0).ToDateTime(new TimeOnly(Hour, 0));
                    var fire = new DateTimeOffset(at, zone.GetUtcOffset(at));
                    if (fire > now)
                    {
                        plan.Add(new ExpenseReminder(
                            $"due:{list.Id}:{day.Key:yyyyMMdd}:{(before ? 1 : 0)}", fire, list.Id, list.Name, before,
                            day.OrderBy(i => i.Position).Select(i => i.Name).ToList(), day.Sum(i => i.Price ?? 0)));
                    }
                }
            }
        }

        return plan.OrderBy(r => r.FireAt).ToList();
    }
}
