using System.Globalization;
using System.IO;
using TrayTodo;
using Xunit;

namespace TrayTodo.Tests;

/// <summary>Repeating tasks: the rule itself, how it is saved, and how rollover brings tasks back.</summary>
public sealed class RepeatTests : IDisposable
{
    // 2026-11-30 is a Monday.
    static readonly DateOnly Mon = new(2026, 11, 30), Tue = Mon.AddDays(1), Wed = Mon.AddDays(2),
        Thu = Mon.AddDays(3), Fri = Mon.AddDays(4), Sat = Mon.AddDays(5), NextMon = Mon.AddDays(7);

    static readonly int MonWedFri = Repeat.Bit(DayOfWeek.Monday) | Repeat.Bit(DayOfWeek.Wednesday) | Repeat.Bit(DayOfWeek.Friday);

    readonly string _file = Path.Combine(Path.GetTempPath(), $"traytodo-test-{Guid.NewGuid():N}.md");
    DateOnly _today = Mon;

    TaskStore NewStore() => new(_file, () => _today);

    public void Dispose()
    {
        if (File.Exists(_file)) File.Delete(_file);
    }

    static string[] Texts(IEnumerable<TaskItem> items) => items.Select(i => i.Text).ToArray();

    // ---------- the rule ----------

    [Fact]
    public void DueOnItsDaysUntilTheLastDayIncluded()
    {
        var r = new Repeat(MonWedFri, Fri);
        Assert.Equal(new[] { true, false, true, false, true, false },
            new[] { Mon, Tue, Wed, Thu, Fri, Sat }.Select(r.DueOn).ToArray());
        Assert.False(r.DueOn(NextMon));
        Assert.True(r.EndedBy(Sat));
        Assert.Equal(Wed, r.Next(Tue));
        Assert.Null(r.Next(Sat));
    }

    [Theory]
    [InlineData(Repeat.EveryDay, null, "repeat daily")]
    [InlineData(Repeat.Weekdays, null, "repeat mon,tue,wed,thu,fri")]
    [InlineData(0b0101010, "2026-12-20", "repeat mon,wed,fri until 2026-12-20")]
    public void FormatsAndParsesBack(int days, string? until, string text)
    {
        var r = new Repeat(days, until == null ? null : DateOnly.Parse(until, CultureInfo.InvariantCulture));
        Assert.Equal(text, r.Format());
        Assert.Equal(r, Repeat.Parse(text));
    }

    [Theory]
    [InlineData("repeat")]
    [InlineData("repeat someday")]
    [InlineData("repeat mon until")]
    [InlineData("repeat mon until 2026-13-01")]
    [InlineData("repeat mon after 2026-12-01")]
    [InlineData("since 2026-12-01")]
    public void RejectsAnythingElse(string text) => Assert.Null(Repeat.Parse(text));

    [Fact]
    public void Describe_NamesCommonSetsAndListsDaysInTheCalendarsOrder()
    {
        var us = CultureInfo.GetCultureInfo("en-US"); // weeks start on Sunday
        Assert.Equal("Every day", new Repeat(Repeat.EveryDay).Describe(us));
        Assert.Equal("Repeats every day", new Repeat(Repeat.EveryDay).Sentence(us));
        Assert.Equal("Repeats on weekdays until Sun, Dec 20",
            new Repeat(Repeat.Weekdays, new DateOnly(2026, 12, 20)).Sentence(us));
        Assert.Equal("Repeats on Mon, Wed", new Repeat(Repeat.Bit(DayOfWeek.Monday) | Repeat.Bit(DayOfWeek.Wednesday)).Sentence(us));
        Assert.Equal("Weekdays", new Repeat(Repeat.Weekdays).Describe(us));
        Assert.Equal("Weekends", new Repeat(Repeat.Weekend).Describe(us));
        Assert.Equal("Sun, Wed until Sun, Dec 20",
            new Repeat(Repeat.Bit(DayOfWeek.Wednesday) | Repeat.Bit(DayOfWeek.Sunday), new DateOnly(2026, 12, 20)).Describe(us));
        var gb = CultureInfo.GetCultureInfo("en-GB"); // weeks start on Monday
        Assert.Equal("Wed, Sun", new Repeat(Repeat.Bit(DayOfWeek.Wednesday) | Repeat.Bit(DayOfWeek.Sunday)).Describe(gb));
    }

    // ---------- the store ----------

    [Fact]
    public void FinishedRepeatingTask_LeavesADoneCopyInHistory_AndComesBackUnchecked()
    {
        var store = NewStore();
        store.Load();
        var study = new TaskItem { Text = "study", Repeat = new Repeat(Repeat.EveryDay), Done = true };
        store.TodayItems.Add(study);
        _today = Tue;
        store.Rollover();

        Assert.Same(study, store.TodayItems.Single());
        Assert.False(study.Done);
        Assert.Null(study.Since);
        var (day, items) = store.History().Single();
        Assert.Equal(Mon, day);
        Assert.True(items.Single().Done);
        Assert.False(items.Single().Repeats); // history is a record of that day, not another repeat
    }

    [Fact]
    public void MissedDays_DontPileUpOrShowAsCarried()
    {
        var store = NewStore();
        store.Load();
        store.TodayItems.Add(new TaskItem { Text = "study", Repeat = new Repeat(Repeat.EveryDay) });
        store.TodayItems.Add(new TaskItem { Text = "one-off" });
        _today = Thu; // away Tuesday and Wednesday
        store.Rollover();

        Assert.Equal(new[] { "study", "one-off" }, Texts(store.TodayItems));
        Assert.Null(store.TodayItems[0].Since);
        Assert.Equal(Mon, store.TodayItems[1].Since);
        Assert.Empty(store.History());
    }

    [Fact]
    public void OffDays_TheTaskWaits_SavedUnderRepeating_AndReturnsOnItsDay()
    {
        var store = NewStore();
        store.Load();
        store.TodayItems.Add(new TaskItem { Text = "study", Repeat = new Repeat(MonWedFri) });
        _today = Tue;
        store.Rollover();
        Assert.Empty(store.TodayItems);
        Assert.Equal(new[] { "study" }, Texts(store.WaitingItems));

        store.Save();
        Assert.Equal("# Repeating\n- [ ] study <!-- repeat mon,wed,fri -->\n\n", File.ReadAllText(_file));

        _today = Wed;
        var back = NewStore();
        back.Load();
        Assert.Equal(new[] { "study" }, Texts(back.TodayItems));
        Assert.Empty(back.WaitingItems);
    }

    [Fact]
    public void AfterItsLastDay_TheTaskIsGone_ButItsHistoryStays()
    {
        var store = NewStore();
        store.Load();
        store.TodayItems.Add(new TaskItem { Text = "study", Repeat = new Repeat(Repeat.EveryDay, Tue), Done = true });
        _today = Tue;
        store.Rollover();
        Assert.Equal(new[] { "study" }, Texts(store.TodayItems)); // the last day is included

        _today = Wed;
        store.Rollover();
        Assert.Empty(store.TodayItems);
        Assert.Empty(store.WaitingItems);
        Assert.Equal(Mon, store.History().Single().Day);
    }

    [Fact]
    public void RepeatingTasksComeBackFirst_ThenCarriedOnes_InTheirOrder()
    {
        var store = NewStore();
        store.Load();
        store.TodayItems.Add(new TaskItem { Text = "a" });
        store.TodayItems.Add(new TaskItem { Text = "fri", Repeat = new Repeat(Repeat.Bit(DayOfWeek.Friday)) });
        store.TodayItems.Add(new TaskItem { Text = "daily", Repeat = new Repeat(Repeat.EveryDay) });
        _today = Tue;
        store.Rollover();
        Assert.Equal(new[] { "daily", "a" }, Texts(store.TodayItems));
        store.TodayItems.Add(new TaskItem { Text = "b" });
        _today = Fri;
        store.Rollover();
        Assert.Equal(new[] { "fri", "daily", "a", "b" }, Texts(store.TodayItems));
    }

    [Fact]
    public void Save_WritesTheRuleAsAHiddenComment_AndLoadReadsItBack()
    {
        var store = NewStore();
        store.TodayItems.Add(new TaskItem { Text = "study", Repeat = new Repeat(MonWedFri, new DateOnly(2026, 12, 20)), Done = true });
        store.Save();
        Assert.Equal("# 2026-11-30\n- [x] study <!-- repeat mon,wed,fri until 2026-12-20 -->\n\n", File.ReadAllText(_file));

        var back = NewStore();
        back.Load();
        var item = back.TodayItems.Single();
        Assert.Equal("study", item.Text);
        Assert.True(item.Done);
        Assert.Equal(new Repeat(MonWedFri, new DateOnly(2026, 12, 20)), item.Repeat);
    }

    [Fact]
    public void HandEdits_OtherCommentsStayText_AndAOneOffUnderRepeatingGoesToToday()
    {
        File.WriteAllText(_file,
            "# 2026-11-30\n- [ ] notes <!-- repeat whenever -->\n- [ ] both <!-- since 2026-11-01 --> <!-- repeat daily -->\n\n" +
            "# Repeating\n- [ ] stray\n- [x] sat <!-- repeat sat -->\n");
        var store = NewStore();
        store.Load();

        Assert.Equal(new[] { "notes <!-- repeat whenever -->", "both", "stray" }, Texts(store.TodayItems));
        Assert.True(store.TodayItems[1].Repeats);
        Assert.Null(store.TodayItems[1].Since); // a repeating task is never "carried"
        var sat = store.WaitingItems.Single();
        Assert.False(sat.Done);
    }
}
