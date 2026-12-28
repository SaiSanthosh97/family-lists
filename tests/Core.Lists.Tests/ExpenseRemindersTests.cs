using FamilyLists.Core.Lists;

namespace FamilyLists.Core.Lists.Tests;

public class ExpenseRemindersTests
{
    private static readonly TimeZoneInfo India = TimeZoneInfo.CreateCustomTimeZone("IN", TimeSpan.FromHours(5.5), "IN", "IN");
    private static readonly ShoppingList Home = new() { Id = "l", FamilyId = "f", Name = "Home expenses", Kind = ListKind.Expenses };

    private static DateTimeOffset At(int month, int day, int hour) => new(2026, month, day, hour, 0, 0, TimeSpan.FromHours(5.5));

    private static ListItem Item(string name, decimal price, int? due, bool paid = false, bool included = true) =>
        new() { Id = name, FamilyId = "f", ListId = "l", Name = name, Price = price, DueDay = due, Bought = paid, Included = included };

    [Fact]
    public void Unpaid_expenses_are_told_the_day_before_and_on_the_day()
    {
        var plan = ExpenseReminders.Plan(Home, [("2026-11", [Item("Rent", 15000, 20), Item("Internet", 999, 20), Item("School", 500, 25, paid: true), Item("Gym", 100, 25, included: false), Item("Milk", 50, null)])], At(11, 18, 10), India);
        var november = plan.Where(r => r.FireAt < At(12, 1, 0)).ToList();
        Assert.Equal([(At(11, 19, 9), true), (At(11, 20, 9), false)], november.Select(r => (r.FireAt, r.DayBefore)));
        Assert.All(november, r => Assert.Equal((15999m, "Rent, Internet"), (r.Total, string.Join(", ", r.Names))));
    }

    [Fact]
    public void A_month_nobody_started_yet_uses_the_last_one()
    {
        var plan = ExpenseReminders.Plan(Home, [("2026-10", [Item("Rent", 15000, 1, paid: true)])], At(11, 30, 8), India);
        Assert.Equal([At(11, 30, 9), At(12, 1, 9)], plan.Select(r => r.FireAt)); // due on 1 December
        Assert.Equal(2, plan.Select(r => r.Key).Distinct().Count());
    }

    [Fact]
    public void Past_times_and_short_months_are_handled()
    {
        var plan = ExpenseReminders.Plan(Home, [("2026-11", [Item("Card", 10, 31)])], At(11, 30, 10), India);
        Assert.Equal([At(12, 30, 9), At(12, 31, 9)], plan.Select(r => r.FireAt)); // 30 November has passed; next is 31 December
        Assert.Empty(ExpenseReminders.Plan(Home, [], At(11, 30, 10), India));
    }
}
