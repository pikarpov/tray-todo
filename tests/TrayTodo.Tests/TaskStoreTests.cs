using System.IO;
using TrayTodo;
using Xunit;

namespace TrayTodo.Tests;

/// <summary>Load / save / rollover rules of <see cref="TaskStore"/>, against a temp file and a fake clock.</summary>
public sealed class TaskStoreTests : IDisposable
{
    static readonly DateOnly Day1 = new(2026, 11, 30);
    static readonly DateOnly Day2 = new(2026, 12, 1);

    readonly string _file = Path.Combine(Path.GetTempPath(), $"traytodo-test-{Guid.NewGuid():N}.md");
    DateOnly _today = Day2;

    TaskStore NewStore() => new(_file, () => _today);

    void WriteFile(string text) => File.WriteAllText(_file, text.Replace("\r\n", "\n"));

    public void Dispose()
    {
        if (File.Exists(_file)) File.Delete(_file);
    }

    static string[] Texts(IEnumerable<TaskItem> items) => items.Select(i => i.Text).ToArray();

    [Fact]
    public void Load_ParsesOpenAndDoneTasks_IncludingUppercaseX()
    {
        WriteFile("# 2026-12-01\n- [ ] open\n- [x] done\n- [X] also done\n");
        var store = NewStore();
        store.Load();

        Assert.Equal(new[] { "open", "done", "also done" }, Texts(store.TodayItems));
        Assert.Equal(new[] { false, true, true }, store.TodayItems.Select(i => i.Done).ToArray());
    }

    [Fact]
    public void Load_IgnoresLinesBeforeAnyHeadingAndBlankTasks()
    {
        WriteFile("- [ ] orphan\n# 2026-12-01   \n- [ ] real\n- [ ] \n- [ ]    \nsome note\n");
        var store = NewStore();
        store.Load();

        Assert.Equal(new[] { "real" }, Texts(store.TodayItems));
    }

    [Fact]
    public void Load_MissingFile_GivesEmptyStore()
    {
        var store = NewStore();
        Assert.False(store.Load());
        Assert.Empty(store.TodayItems);
        Assert.Empty(store.History());
    }

    [Fact]
    public void Load_CarriesUncheckedPastTasksToToday_AndKeepsCheckedOnTheirDay()
    {
        WriteFile("# 2026-11-29\n- [ ] older open\n- [x] older done\n\n# 2026-11-30\n- [ ] open\n- [x] done\n");
        var store = NewStore();

        Assert.True(store.Load());
        Assert.Equal(new[] { "older open", "open" }, Texts(store.TodayItems));
        Assert.All(store.TodayItems, i => Assert.False(i.Done));

        var history = store.History();
        Assert.Equal(new[] { Day1, Day1.AddDays(-1) }, history.Select(h => h.Day).ToArray()); // newest first
        Assert.Equal(new[] { "done" }, Texts(history[0].Items));
        Assert.Equal(new[] { "older done" }, Texts(history[1].Items));
    }

    [Fact]
    public void Load_FutureDatedTasksMergeIntoToday()
    {
        WriteFile("# 2026-12-05\n- [ ] from the future\n");
        var store = NewStore();
        store.Load();

        Assert.Equal(new[] { "from the future" }, Texts(store.TodayItems));
    }

    [Fact]
    public void Rollover_SameDay_DoesNothing()
    {
        WriteFile("# 2026-12-01\n- [ ] a\n");
        var store = NewStore();
        store.Load();

        Assert.False(store.Rollover());
        Assert.Equal(new[] { "a" }, Texts(store.TodayItems));
    }

    [Fact]
    public void Rollover_NewDay_MovesOpenTasksAndArchivesDoneOnes()
    {
        _today = Day1;
        WriteFile("# 2026-11-30\n- [ ] open\n- [x] done\n");
        var store = NewStore();
        store.Load();

        _today = Day2; // midnight passes
        Assert.True(store.Rollover());

        Assert.Equal(Day2, store.Today);
        Assert.Equal(new[] { "open" }, Texts(store.TodayItems));
        var history = store.History();
        Assert.Single(history);
        Assert.Equal(Day1, history[0].Day);
        Assert.Equal(new[] { "done" }, Texts(history[0].Items));
    }

    [Fact]
    public void Rollover_NewDay_DropsBlankLines()
    {
        _today = Day1;
        var store = NewStore();
        store.Load();
        store.TodayItems.Add(new TaskItem { Text = "x", Done = true });
        store.TodayItems.Add(new TaskItem()); // the blank "Add a task" line

        _today = Day2;
        store.Rollover();

        Assert.Empty(store.TodayItems);
        Assert.Equal(new[] { "x" }, Texts(store.History()[0].Items));
    }

    [Fact]
    public void SaveThenLoad_RoundTrips()
    {
        WriteFile("# 2026-12-01\n- [ ] one\n- [x] two\n\n# 2026-11-30\n- [x] three\n");
        var first = NewStore();
        first.Load();
        first.TodayItems.Add(new TaskItem { Text = "  four  " });
        first.TodayItems.Add(new TaskItem()); // blank line is not saved
        first.Save();

        var second = NewStore();
        second.Load();

        Assert.Equal(new[] { "one", "two", "four" }, Texts(second.TodayItems));
        Assert.Equal(new[] { false, true, false }, second.TodayItems.Select(i => i.Done).ToArray());
        Assert.Equal(new[] { "three" }, Texts(second.History().Single().Items));
    }

    [Fact]
    public void Save_WritesNewestDayFirst()
    {
        WriteFile("# 2026-11-29\n- [x] b\n# 2026-11-30\n- [x] c\n# 2026-12-01\n- [ ] a\n");
        var store = NewStore();
        store.Load();
        store.Save();

        var headings = File.ReadAllLines(_file).Where(l => l.StartsWith("# ")).ToArray();
        Assert.Equal(new[] { "# 2026-12-01", "# 2026-11-30", "# 2026-11-29" }, headings);
    }

    [Fact]
    public void ReadOnlyStore_NeverWrites()
    {
        var store = new TaskStore(_file, () => _today) { ReadOnly = true };
        store.TodayItems.Add(new TaskItem { Text = "x" });
        store.Save();

        Assert.False(File.Exists(_file));
    }

    [Fact]
    public void RemoveFromHistory_DropsEmptyDays()
    {
        WriteFile("# 2026-11-30\n- [x] only\n");
        var store = NewStore();
        store.Load();
        var (day, items) = store.History().Single();

        store.RemoveFromHistory(day, items[0]);

        Assert.Empty(store.History());
    }

    [Fact]
    public void ChangedOnDisk_DetectsExternalEdits()
    {
        WriteFile("# 2026-12-01\n- [ ] a\n");
        var store = NewStore();
        store.Load();
        Assert.False(store.ChangedOnDisk());

        File.AppendAllText(_file, "- [ ] b\n");
        File.SetLastWriteTimeUtc(_file, DateTime.UtcNow.AddMinutes(1));
        Assert.True(store.ChangedOnDisk());
    }

    [Fact]
    public void CarriedTasks_RememberTheDayTheyWereFirstOn()
    {
        WriteFile("# 2026-11-29\n- [ ] oldest\n\n# 2026-11-30\n- [ ] older\n- [ ] kept <!-- since 2026-11-20 -->\n");
        var store = NewStore();
        store.Load();

        Assert.Equal(new[] { "oldest", "older", "kept" }, Texts(store.TodayItems));
        Assert.Equal(new DateOnly?[] { new(2026, 11, 29), Day1, new(2026, 11, 20) },
            store.TodayItems.Select(i => i.Since).ToArray());
    }

    [Fact]
    public void Since_IsSavedAsAHiddenComment_AndReadBack()
    {
        var store = NewStore();
        store.TodayItems.Add(new TaskItem { Text = "carried", Since = Day1 });
        store.TodayItems.Add(new TaskItem { Text = "new" });
        store.Save();

        Assert.Contains("- [ ] carried <!-- since 2026-11-30 -->\n- [ ] new\n", File.ReadAllText(_file));
        var back = NewStore();
        back.Load();
        Assert.Equal(new DateOnly?[] { Day1, null }, back.TodayItems.Select(i => i.Since).ToArray());
        Assert.Equal(new[] { "carried", "new" }, Texts(back.TodayItems));
    }

    [Fact]
    public void Since_OnlyAnExactTrailingCommentCounts()
    {
        WriteFile("# 2026-12-01\n- [ ] about <!-- since --> comments\n- [ ] bad <!-- since 2026-13-45 -->\n- [ ] today <!-- since 2026-12-01 -->\n");
        var store = NewStore();
        store.Load();

        Assert.Equal(new[] { "about <!-- since --> comments", "bad <!-- since 2026-13-45 -->", "today" }, Texts(store.TodayItems));
        Assert.All(store.TodayItems, i => Assert.Null(i.Since)); // a "since" of today is no carry-over
    }

    [Fact]
    public void Rollover_KeepsTheOriginalSince()
    {
        _today = Day1;
        var store = NewStore();
        store.Load();
        store.TodayItems.Add(new TaskItem { Text = "a" });
        _today = Day2;
        store.Rollover();
        _today = new DateOnly(2026, 12, 2);
        store.Rollover();

        Assert.Equal(Day1, store.TodayItems.Single().Since);
    }
}
