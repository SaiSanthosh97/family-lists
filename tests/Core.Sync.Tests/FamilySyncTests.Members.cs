using FamilyLists.Core.Backup;
using FamilyLists.Core.Bills;
using FamilyLists.Core.Families;
using FamilyLists.Core.Lists;
using FamilyLists.Core.Vault;

namespace FamilyLists.Core.Sync.Tests;

/// <summary>Members who invite, rename and remove each other, lost admins, missed key changes and restored backups (C-014 to C-019).</summary>
public sealed partial class FamilySyncTests
{
    private async Task<(Phone Mom, Phone Dad, Family Family)> FamilyOfTwoAsync()
    {
        var mom = NewPhone("Mom");
        var dad = NewPhone("Dad");
        var family = await mom.Sync.CreateFamilyAsync("Our home");
        await mom.SyncAsync();
        await dad.Sync.JoinInPersonAsync(await mom.Sync.CreateInPersonInviteAsync(family.Id));
        await Rounds(mom, dad);
        return (mom, dad, family);
    }

    private static Task<ShoppingList> AddAsync(Phone phone, string familyId, string name) => phone.Lists.CreateListAsync(familyId, name, ListKind.Todo);

    private async Task<(Phone Mom, Phone Dad, Phone Grandpa, Family Family)> FamilyOfThreeAsync()
    {
        var (mom, dad, family) = await FamilyOfTwoAsync();
        var grandpa = NewPhone("Grandpa");
        await grandpa.Sync.JoinInPersonAsync(await mom.Sync.CreateInPersonInviteAsync(family.Id));
        await Rounds(grandpa, mom, dad, grandpa);
        return (mom, dad, grandpa, family);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_member_can_invite_without_any_admin_around(bool inPerson)
    {
        var (mom, dad, grandpa, family) = await FamilyOfThreeAsync();
        var ticket = await AddAsync(mom, family.Id, "Hotel booking");
        await Rounds(mom, dad, grandpa);
        _clock.Advance(TimeSpan.FromDays(3)); // Mom's app is gone

        var newMom = NewPhone("Mom");
        if (inPerson)
        {
            await newMom.Sync.JoinInPersonAsync(await dad.Sync.CreateInPersonInviteAsync(family.Id));
        }
        else
        {
            var invite = await dad.Sync.CreateRemoteInviteAsync(family.Id);
            var code = await newMom.Sync.RequestRemoteJoinAsync(invite);
            await dad.SyncAsync();
            var pending = Assert.Single(await dad.Sync.PendingJoinsAsync(family.Id));
            Assert.Equal(code, pending.SafetyCode);
            await dad.Sync.ApproveJoinAsync(family.Id, pending.Member.MemberId);
        }

        await Rounds(newMom, dad, grandpa);
        Assert.NotNull(await newMom.Lists.GetListAsync(ticket.Id));
        Assert.True((await grandpa.Families.GetAsync(family.Id))!.IsActiveMember(newMom.Id));

        // Her lists reach everyone.
        var hers = await AddAsync(newMom, family.Id, "Bus ticket");
        await Rounds(newMom, dad, grandpa);
        Assert.NotNull(await grandpa.Lists.GetListAsync(hers.Id));

        // Dad removes the lost phone, becomes admin and makes her admin again.
        await dad.Sync.RemoveMemberAsync(family.Id, mom.Id);
        await Rounds(dad, grandpa, newMom);
        Assert.Equal(2, (await newMom.Families.GetAsync(family.Id))!.KeyEpoch);
        var dads = (await dad.Families.GetAsync(family.Id))!;
        dads.SetRole(newMom.Id, MemberRole.Admin, dad.Id);
        dad.Session.Stamp(dads);
        await dad.Families.SaveAsync(dads);
        await dad.Events.PublishAsync(new VaultChange(family.Id, RecordTypes.Family, family.Id));
        await Rounds(dad, grandpa, newMom);
        Assert.All(new[] { dad, grandpa, newMom }, p => Assert.True(p.Families.GetAsync(family.Id).Result!.IsAdmin(newMom.Id), p.Name));
        Assert.Empty(dad.Failures.Concat(grandpa.Failures).Concat(newMom.Failures));
    }

    [Fact]
    public async Task Two_members_inviting_at_the_same_moment_keep_both_people()
    {
        var (mom, dad, grandpa, family) = await FamilyOfThreeAsync();
        var aunt = NewPhone("Aunt");
        var uncle = NewPhone("Uncle");
        await aunt.Sync.JoinInPersonAsync(await dad.Sync.CreateInPersonInviteAsync(family.Id));
        await uncle.Sync.JoinInPersonAsync(await grandpa.Sync.CreateInPersonInviteAsync(family.Id));

        // Both fetch before either has published the new list.
        await Task.WhenAll(dad.SyncAsync(), grandpa.SyncAsync());
        await Rounds(mom, dad, grandpa, aunt, uncle);
        await Rounds(mom, dad, grandpa, aunt, uncle);

        foreach (var phone in new[] { mom, dad, grandpa, aunt, uncle })
        {
            Assert.Equal(5, (await phone.Families.GetAsync(family.Id))!.ActiveMembers.Count());
        }
    }

    [Fact]
    public async Task A_phone_that_missed_the_admins_last_change_still_accepts_a_members_invite()
    {
        var (mom, dad, grandpa, family) = await FamilyOfThreeAsync();
        var renamed = (await mom.Families.GetAsync(family.Id))!;
        renamed.Rename("Sharmas", mom.Id);
        mom.Session.Stamp(renamed);
        await mom.Families.SaveAsync(renamed);
        await mom.Events.PublishAsync(new VaultChange(family.Id, RecordTypes.Family, family.Id));
        await Rounds(mom, dad);
        _clock.Advance(TimeSpan.FromDays(2)); // Grandpa's phone was off; Mom's is gone

        var aunt = NewPhone("Aunt");
        await aunt.Sync.JoinInPersonAsync(await dad.Sync.CreateInPersonInviteAsync(family.Id));
        await Rounds(aunt, dad, grandpa);

        var grandpas = (await grandpa.Families.GetAsync(family.Id))!;
        Assert.Equal("Sharmas", grandpas.Name);
        Assert.True(grandpas.IsActiveMember(aunt.Id));
    }

    private async Task<Phone> RestoreAsync(string name, byte[] backup)
    {
        using var opened = await BackupFormat.OpenAsync(new MemoryStream(backup), "correct horse");
        var phone = new Phone(name, _clock, _relay, null, opened.Manifest);
        _phones.Add(phone);
        await phone.Backup.ImportAsync(opened);
        return phone;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_backup_older_than_the_family_key_catches_up_with_an_invite(bool inPerson)
    {
        var (mom, dad, grandpa, family) = await FamilyOfThreeAsync();
        var backup = await grandpa.BackUpAsync("correct horse");
        await mom.Sync.RemoveMemberAsync(family.Id, dad.Id); // new key and topic
        await mom.SyncAsync();
        var ticket = await AddAsync(mom, family.Id, "Hotel booking");
        await mom.SyncAsync();
        _clock.Advance(TimeSpan.FromDays(70)); // so long ago that nobody listens on the old topic any more

        var restored = await RestoreAsync("Grandpa", backup);
        await Rounds(restored, mom);
        Assert.Null(await restored.Lists.GetListAsync(ticket.Id));

        if (inPerson)
        {
            await restored.Sync.JoinInPersonAsync(await mom.Sync.CreateInPersonInviteAsync(family.Id));
        }
        else
        {
            var invite = await mom.Sync.CreateRemoteInviteAsync(family.Id);
            await restored.Sync.RequestRemoteJoinAsync(invite);
            await mom.SyncAsync();
            await mom.Sync.ApproveJoinAsync(family.Id, Assert.Single(await mom.Sync.PendingJoinsAsync(family.Id)).Member.MemberId);
        }

        await Rounds(restored, mom);
        await Rounds(restored, mom);
        Assert.NotNull(await restored.Lists.GetListAsync(ticket.Id));
        Assert.False((await restored.Families.GetAsync(family.Id))!.IsActiveMember(dad.Id));
        Assert.Equal(2, (await mom.Families.GetAsync(family.Id))!.ActiveMembers.Count());
    }

    [Fact]
    public async Task Any_member_can_rename_the_family_but_not_choose_admins()
    {
        var (mom, dad, grandpa, family) = await FamilyOfThreeAsync();
        async Task PublishAsync(Phone phone, Action<Family> change)
        {
            var mine = (await phone.Families.GetAsync(family.Id))!;
            change(mine);
            phone.Session.Stamp(mine);
            await phone.Families.SaveAsync(mine);
            await phone.Events.PublishAsync(new VaultChange(family.Id, RecordTypes.Family, family.Id));
            await Rounds(phone, mom, grandpa);
        }

        await PublishAsync(dad, f => f.Rename("Our family", dad.Id));
        Assert.Equal("Our family", (await mom.Families.GetAsync(family.Id))!.Name);
        Assert.Equal("Our family", (await grandpa.Families.GetAsync(family.Id))!.Name);

        // A modified app that slips a new admin into a rename: refused as a whole.
        await PublishAsync(dad, f =>
        {
            f.Name = "Hijacked";
            f.Find(grandpa.Id)!.Role = MemberRole.Admin;
        });
        Assert.Equal("Our family", (await mom.Families.GetAsync(family.Id))!.Name);
        Assert.False((await mom.Families.GetAsync(family.Id))!.IsAdmin(grandpa.Id));
    }

    [Fact]
    public async Task Removing_the_only_admin_costs_nobody_else_any_data()
    {
        var (mom, dad, grandpa, family) = await FamilyOfThreeAsync();
        var ticket = await AddAsync(mom, family.Id, "Hotel booking");
        await Rounds(mom, dad, grandpa);

        await dad.Sync.RemoveMemberAsync(family.Id, mom.Id);
        await Rounds(dad, grandpa, mom);

        foreach (var phone in new[] { dad, grandpa })
        {
            var now = (await phone.Families.GetAsync(family.Id))!;
            Assert.Equal((2, 2, true), (now.KeyEpoch, now.ActiveMembers.Count(), now.IsAdmin(dad.Id)));
            Assert.False((await phone.Lists.GetListAsync(ticket.Id))!.IsDeleted);
        }

        Assert.True(await mom.Sync.IsRemovedAsync(family.Id)); // she gets nothing new but keeps what she had
        Assert.NotNull(await mom.Lists.GetListAsync(ticket.Id));
        Assert.Contains("Dad removed Mom from Our home", grandpa.Notices);

        // The family goes on: tickets sync, and Mom's new phone gets her old ticket back.
        _clock.Advance(TimeSpan.FromDays(1));
        var bus = await AddAsync(grandpa, family.Id, "Bus ticket");
        var newMom = NewPhone("Mom");
        await newMom.Sync.JoinInPersonAsync(await grandpa.Sync.CreateInPersonInviteAsync(family.Id));
        await Rounds(newMom, grandpa, dad);
        await Rounds(newMom, grandpa, dad);
        Assert.NotNull(await dad.Lists.GetListAsync(bus.Id));
        Assert.Null(await mom.Lists.GetListAsync(bus.Id));
        Assert.Empty(dad.Failures.Concat(grandpa.Failures).Concat(newMom.Failures));
    }

    [Fact]
    public async Task A_member_removes_an_ordinary_member_and_stays_a_member()
    {
        var (mom, dad, grandpa, family) = await FamilyOfThreeAsync();
        await dad.Sync.RemoveMemberAsync(family.Id, grandpa.Id);
        await Rounds(dad, mom, grandpa);
        var moms = (await mom.Families.GetAsync(family.Id))!;
        Assert.Equal((2, false, false, true), (moms.KeyEpoch, moms.IsActiveMember(grandpa.Id), moms.IsAdmin(dad.Id), moms.IsAdmin(mom.Id)));
        Assert.True(await grandpa.Sync.IsRemovedAsync(family.Id));

        var ticket = await AddAsync(mom, family.Id, "Bus ticket");
        await Rounds(mom, dad, grandpa);
        Assert.NotNull(await dad.Lists.GetListAsync(ticket.Id));
        Assert.Null(await grandpa.Lists.GetListAsync(ticket.Id));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(20)]
    public async Task A_phone_that_was_off_during_removals_catches_up_by_itself(int days)
    {
        var (mom, dad, grandpa, family) = await FamilyOfThreeAsync();
        await dad.Sync.RemoveMemberAsync(family.Id, mom.Id); // Grandpa's phone is off from here
        await dad.SyncAsync();
        var aunt = NewPhone("Aunt");
        await aunt.Sync.JoinInPersonAsync(await dad.Sync.CreateInPersonInviteAsync(family.Id));
        await Rounds(aunt, dad);
        var hers = await AddAsync(aunt, family.Id, "Bus ticket");
        await Rounds(aunt, dad);
        var cousin = NewPhone("Cousin");
        await cousin.Sync.JoinInPersonAsync(await dad.Sync.CreateInPersonInviteAsync(family.Id));
        await Rounds(cousin, dad, aunt);
        await aunt.Sync.RemoveMemberAsync(family.Id, cousin.Id); // a second key change, by someone Grandpa never met
        await Rounds(aunt, dad);
        _clock.Advance(TimeSpan.FromDays(days));

        var his = await AddAsync(grandpa, family.Id, "Event ticket"); // added before he is back in touch
        await Rounds(grandpa, dad, aunt);
        await Rounds(grandpa, dad, aunt);

        var grandpas = (await grandpa.Families.GetAsync(family.Id))!;
        Assert.Equal(3, grandpas.KeyEpoch);
        Assert.Equal(new[] { aunt.Id, dad.Id, grandpa.Id }.Order(), grandpas.ActiveMembers.Select(m => m.MemberId).Order());
        Assert.NotNull(await grandpa.Lists.GetListAsync(hers.Id));
        Assert.NotNull(await aunt.Lists.GetListAsync(his.Id));
        Assert.Empty(grandpa.Failures.Concat(dad.Failures).Concat(aunt.Failures));
    }

    [Fact]
    public async Task A_phone_nobody_answered_keeps_asking()
    {
        var (mom, dad, grandpa, family) = await FamilyOfThreeAsync();
        await dad.Sync.RemoveMemberAsync(family.Id, mom.Id);
        _clock.Advance(TimeSpan.FromDays(1));
        for (var hours = 0; hours < 48; hours += 6) // Grandpa is on, Dad is off
        {
            await grandpa.SyncAsync();
            _clock.Advance(TimeSpan.FromHours(6));
        }

        await Rounds(dad, grandpa);
        await Rounds(dad, grandpa);
        Assert.Equal(2, (await grandpa.Families.GetAsync(family.Id))!.KeyEpoch);
    }

    [Fact]
    public async Task Two_removals_at_the_same_moment_end_in_one_family()
    {
        for (var attempt = 0; attempt < 4; attempt++) // which key wins is random
        {
            var (mom, dad, grandpa, family) = await FamilyOfThreeAsync();
            var phones = new List<Phone> { mom, dad, grandpa };
            foreach (var name in new[] { "Aunt", "Uncle" })
            {
                var phone = NewPhone(name);
                await phone.Sync.JoinInPersonAsync(await mom.Sync.CreateInPersonInviteAsync(family.Id));
                phones.Add(phone);
                await Rounds([.. phones]);
            }

            var (aunt, uncle) = (phones[3], phones[4]);
            _relay.Delayed = true;
            await dad.Sync.RemoveMemberAsync(family.Id, mom.Id);
            await grandpa.Sync.RemoveMemberAsync(family.Id, uncle.Id);
            _relay.Delayed = false;
            var fromDad = await AddAsync(dad, family.Id, "Bus ticket");
            var fromGrandpa = await AddAsync(grandpa, family.Id, "Event ticket");
            await Rounds(dad, grandpa, aunt, mom, uncle);
            await Rounds(dad, grandpa, aunt, mom, uncle);

            var states = new List<(int, string)>();
            foreach (var phone in new[] { dad, grandpa, aunt })
            {
                var f = (await phone.Families.GetAsync(family.Id))!;
                states.Add((f.KeyEpoch, f.RelayTopic));
                Assert.False(f.IsActiveMember(mom.Id));
                Assert.False(f.IsActiveMember(uncle.Id));
                Assert.Contains(f.ActiveMembers, m => m.Role == MemberRole.Admin);
                Assert.NotNull(await phone.Lists.GetListAsync(fromDad.Id));
                Assert.NotNull(await phone.Lists.GetListAsync(fromGrandpa.Id));
            }

            Assert.Single(states.Distinct());
            Assert.True(states[0].Item1 >= 3); // the winning key had been given to one of the removed people
        }
    }

    [Theory]
    [InlineData(8)]
    [InlineData(9)]
    public async Task Removing_works_in_a_large_family(int size)
    {
        var (mom, dad, family) = await FamilyOfTwoAsync();
        var phones = new List<Phone> { mom, dad };
        for (var i = 3; i <= size; i++)
        {
            var phone = NewPhone($"Family member {i}");
            await phone.Sync.JoinInPersonAsync(await mom.Sync.CreateInPersonInviteAsync(family.Id));
            phones.Add(phone);
            await Rounds(phone, mom);
        }

        await dad.SyncAsync();
        Assert.Empty(phones.SelectMany(p => p.Failures).Select(f => f.Message));
        await dad.Sync.RemoveMemberAsync(family.Id, phones[^1].Id);
        foreach (var phone in phones[..^1])
        {
            await phone.SyncAsync();
            Assert.Equal(2, (await phone.Families.GetAsync(family.Id))!.KeyEpoch);
        }

        await phones[^1].SyncAsync();
        Assert.True(await phones[^1].Sync.IsRemovedAsync(family.Id));
        Assert.Empty(phones.SelectMany(p => p.Failures).Select(f => f.Message));
    }

    [Fact]
    public async Task Removing_someone_without_internet_changes_nothing()
    {
        var (mom, dad, grandpa, family) = await FamilyOfThreeAsync();
        _relay.Offline = true;
        await Assert.ThrowsAnyAsync<Exception>(() => dad.Sync.RemoveMemberAsync(family.Id, grandpa.Id));
        var dads = (await dad.Families.GetAsync(family.Id))!;
        Assert.Equal((1, true), (dads.KeyEpoch, dads.IsActiveMember(grandpa.Id)));

        _relay.Offline = false;
        await dad.Sync.RemoveMemberAsync(family.Id, grandpa.Id);
        await Rounds(dad, mom, grandpa);
        Assert.Equal(2, (await mom.Families.GetAsync(family.Id))!.KeyEpoch);
        Assert.True(await grandpa.Sync.IsRemovedAsync(family.Id));
    }

    [Fact]
    public async Task One_member_cannot_make_themselves_admin()
    {
        var (mom, dad, family) = await FamilyOfTwoAsync();
        // A modified app that simply claims it: refused by everyone else.
        var forged = (await dad.Families.GetAsync(family.Id))!;
        forged.Find(dad.Id)!.Role = MemberRole.Admin;
        dad.Session.Stamp(forged);
        await dad.Families.SaveAsync(forged);
        await dad.Events.PublishAsync(new VaultChange(family.Id, RecordTypes.Family, family.Id));
        await Rounds(dad, mom);
        Assert.False((await mom.Families.GetAsync(family.Id))!.IsAdmin(dad.Id));
    }

    [Fact]
    public async Task A_restored_phone_is_the_same_admin_with_its_lists_and_keeps_syncing()
    {
        var (mom, dad, family) = await FamilyOfTwoAsync();
        var (groceries, _) = await GroceriesAsync(mom, family.Id);
        await Rounds(mom, dad);
        _relay.Offline = true;
        var unsent = await AddAsync(mom, family.Id, "Chores"); // not delivered yet when the backup is made
        var backup = await mom.BackUpAsync("correct horse");
        _relay.Offline = false;

        for (var time = 1; time <= 2; time++) // the same backup can be used again later
        {
            _clock.Advance(TimeSpan.FromDays(1));
            var again = await RestoreAsync("Mom", backup);
            Assert.Equal(["Milk", "Basmati rice 5kg", "Bananas"], await again.NamesAsync(groceries.Id, Nov));
            await Rounds(again, dad);
            Assert.True((await again.Families.GetAsync(family.Id))!.IsAdmin(again.Id));
            Assert.NotNull(await dad.Lists.GetListAsync(unsent.Id));

            var added = await AddAsync(again, family.Id, $"List {time}");
            await Rounds(again, dad);
            Assert.NotNull(await dad.Lists.GetListAsync(added.Id)); // not mistaken for a replay
            Assert.Empty(again.Failures);
        }
    }

    [Fact]
    public async Task Others_hear_once_about_what_someone_added()
    {
        var (mom, dad, family) = await FamilyOfTwoAsync();
        var (list, month) = await GroceriesAsync(mom, family.Id);
        await Rounds(mom, dad);
        Assert.Equal(["Mom: lst mon itm itm itm"], dad.Added);
        Assert.Empty(mom.Added); // her own list isn't news to her

        await dad.Lists.SetBoughtAsync((await dad.ItemAsync(list.Id, Nov, "Milk")).Id, true);
        await Rounds(dad, mom);
        Assert.Empty(mom.Added); // nor is a tick
        await dad.Lists.AddItemAsync(list.Id, month.Id, "Eggs");
        await Rounds(dad, mom);
        Assert.Equal(["Dad: itm"], mom.Added);
        Assert.Single(dad.Added);
    }

    [Fact]
    public async Task A_member_who_is_not_admin_cannot_change_the_currency()
    {
        var (mom, dad, family) = await FamilyOfTwoAsync();
        var forged = (await dad.Families.GetAsync(family.Id))!;
        forged.Currency = "USD";
        dad.Session.Stamp(forged);
        await dad.Families.SaveAsync(forged);
        await dad.Events.PublishAsync(new VaultChange(family.Id, RecordTypes.Family, family.Id));
        await Rounds(dad, mom);
        Assert.Equal("INR", (await mom.Families.GetAsync(family.Id))!.Currency);
    }

    [Fact]
    public async Task News_says_what_was_added_and_where()
    {
        var (mom, dad, family) = await FamilyOfTwoAsync();
        var news = new List<News>();
        dad.Sync.Added += a => news.AddRange(GroupNews.DescribeAsync(a.Who, a.Records.Select(r => (r.Type, r.Id)).ToList(), "INR", _clock.UtcNow - TimeSpan.FromDays(1), dad.ListRepo, dad.BillRepo).GetAwaiter().GetResult());

        var (list, month) = await GroceriesAsync(mom, family.Id);
        await Rounds(mom, dad);
        Assert.Equal(("Mom added a list: Groceries", "Milk, Basmati rice 5kg, Bananas", list.Id), (news[0].Title, news[0].Body, news[0].ListId));
        Assert.Single(news);

        await mom.Lists.AddItemAsync(list.Id, month.Id, "Eggs");
        await Rounds(mom, dad);
        Assert.Equal(("Mom added to Groceries", "Eggs"), (news[1].Title, news[1].Body));

        var draft = new Receipts.ReceiptDraft("FreshMart", null, null, null, null, 60m, [new("MILK", "Milk", 1, 60, 60), new("SOAP", "Soap", 1, 30, 30)]);
        var bill = await mom.Bills.CreateDraftAsync(month.Id, draft);
        var lines = await mom.Bills.LinesAsync(bill.Id);
        await mom.Bills.ConfirmAsync(bill.Id, new BillEdit("FreshMart", null, null, null, null, 90m), lines.Select(l => new LineEdit(l.Name, l.Qty, l.UnitPrice, l.LineTotal, l.Action, l.ItemId)).ToList());
        await Rounds(mom, dad);
        Assert.StartsWith("Mom added a bill to Groceries", news[2].Title, StringComparison.Ordinal);
        Assert.Contains("FreshMart", news[2].Body, StringComparison.Ordinal);
        Assert.Equal(3, news.Count); // the bill's own items aren't told separately

        await mom.Lists.StartMonthAsync(list.Id, Dec);
        await Rounds(mom, dad);
        Assert.Equal(3, news.Count); // nor are last month's items, copied forward
    }
}
