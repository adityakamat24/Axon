using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="TaskListStore"/> (workstream C2a — tasks/lists/quick notes) over a temp-file <see
/// cref="AxonDatabase"/>, fully OFFLINE (no LLM, no network): the seeded 'tasks'/'grocery' lists, case-
/// insensitive list resolution + auto-creation, item add/check/uncheck/remove (including fuzzy-exact
/// matching + ambiguity), the habit-list reset, the overview snapshot shape/ordering, quick notes, and the
/// per-list/notes bounded-storage pruning. Mirrors <c>RemindersTests</c>' temp-db harness.
/// </summary>
public sealed class TaskListStoreTests
{
    private static string NewTempDbPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-tasks-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "axon.db");
    }

    private static void CleanUp(string dir)
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (IOException) { /* best-effort temp cleanup */ }
    }

    // ── Seeding ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Migration_Seeds_TasksAndGrocery_Idempotently()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using (var db1 = new AxonDatabase(path))
            {
                var store1 = new TaskListStore(db1);
                var lists = await store1.GetAllListsAsync();
                Assert.Equal(2, lists.Count);
                Assert.Contains(lists, l => l.Name == "tasks" && l.Kind == "todo");
                Assert.Contains(lists, l => l.Name == "grocery" && l.Kind == "grocery");
            }

            // Re-open the same file: migration must not duplicate the seeded rows.
            using var db2 = new AxonDatabase(path);
            var store2 = new TaskListStore(db2);
            var listsAgain = await store2.GetAllListsAsync();
            Assert.Equal(2, listsAgain.Count);
        }
        finally { CleanUp(dir); }
    }

    // ── List resolution ────────────────────────────────────────────────────────

    [Fact]
    public async Task ResolveOrCreateList_IsCaseInsensitive_AndDoesNotDuplicate()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);

            var lower = await store.ResolveOrCreateListAsync("grocery");
            var upper = await store.ResolveOrCreateListAsync("GROCERY");
            var mixed = await store.ResolveOrCreateListAsync("Grocery");

            Assert.Equal(lower.Id, upper.Id);
            Assert.Equal(lower.Id, mixed.Id);
            Assert.Equal(2, (await store.GetAllListsAsync()).Count); // still just the two seeded lists
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task ResolveOrCreateList_CreatesNewCustomList_WhenNamed()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);

            var habits = await store.ResolveOrCreateListAsync("habits");
            Assert.Equal("habits", habits.Name);
            Assert.Equal("custom", habits.Kind);
            Assert.Equal(3, (await store.GetAllListsAsync()).Count);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task ResolveOrCreateList_ShoppingAlias_InfersGroceryKind_ButKeepsItsOwnName()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);

            var shopping = await store.ResolveOrCreateListAsync("shopping");
            Assert.Equal("shopping", shopping.Name);
            Assert.Equal("grocery", shopping.Kind);
            Assert.NotEqual((await store.ResolveOrCreateListAsync("grocery")).Id, shopping.Id); // distinct list
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task ResolveOrCreateList_NullOrBlankName_DefaultsToTasks()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);

            var viaNull = await store.ResolveOrCreateListAsync(null);
            var viaBlank = await store.ResolveOrCreateListAsync("   ");
            Assert.Equal(TaskListStore.DefaultListName, viaNull.Name);
            Assert.Equal(viaNull.Id, viaBlank.Id);
        }
        finally { CleanUp(dir); }
    }

    // ── Add item ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task AddItem_NoListGiven_LandsOnDefaultTasksList()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);

            var (list, itemId) = await store.AddItemAsync("call mom", listName: null);
            Assert.Equal("tasks", list.Name);
            Assert.False(string.IsNullOrWhiteSpace(itemId));

            var overview = await store.GetOverviewAsync("tasks");
            Assert.Single(overview);
            Assert.Contains(overview[0].Items, i => i.Text == "call mom" && !i.Checked);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task AddItem_EmptyText_Throws()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);
            await Assert.ThrowsAsync<ArgumentException>(() => store.AddItemAsync("   ", null));
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task AddItem_CapsTextLength()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);
            string longText = new string('x', TaskListStore.MaxTextChars + 50);

            await store.AddItemAsync(longText, null);
            var overview = await store.GetOverviewAsync("tasks");
            Assert.Equal(TaskListStore.MaxTextChars, overview[0].Items[0].Text.Length);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task AddItem_PrunesOldestPastCap()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);

            int overCap = TaskListStore.MaxItemsPerList + 5;
            for (int i = 0; i < overCap; i++)
                await store.AddItemAsync($"item-{i:D4}", "bulk");

            var overview = await store.GetOverviewAsync("bulk");
            Assert.Single(overview);
            Assert.Equal(TaskListStore.MaxItemsPerList, overview[0].Items.Count);
            // The oldest 5 (item-0000..item-0004) were pruned; the newest survive.
            Assert.DoesNotContain(overview[0].Items, i => i.Text == "item-0000");
            Assert.Contains(overview[0].Items, i => i.Text == $"item-{overCap - 1:D4}");
        }
        finally { CleanUp(dir); }
    }

    // ── Check / uncheck (fuzzy-exact match) ─────────────────────────────────────

    [Fact]
    public async Task SetChecked_ExactMatch_TogglesItem()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);
            await store.AddItemAsync("buy stamps", null);

            var result = await store.SetCheckedAsync("buy stamps", null, checkedValue: true);
            Assert.Equal(TaskMatchOutcome.Ok, result.Outcome);
            Assert.Equal("buy stamps", result.ItemText);

            var overview = await store.GetOverviewAsync("tasks");
            Assert.True(overview[0].Items.Single().Checked);
            Assert.Equal(0, overview[0].Remaining);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task SetChecked_CaseInsensitive_Matches()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);
            await store.AddItemAsync("Buy Stamps", null);

            var result = await store.SetCheckedAsync("buy stamps", null, checkedValue: true);
            Assert.Equal(TaskMatchOutcome.Ok, result.Outcome);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task SetChecked_Uncheck_RevertsPreviouslyChecked()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);
            await store.AddItemAsync("buy stamps", null);
            await store.SetCheckedAsync("buy stamps", null, checkedValue: true);

            var result = await store.SetCheckedAsync("buy stamps", null, checkedValue: false);
            Assert.Equal(TaskMatchOutcome.Ok, result.Outcome);

            var overview = await store.GetOverviewAsync("tasks");
            Assert.False(overview[0].Items.Single().Checked);
            Assert.Equal(1, overview[0].Remaining);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task SetChecked_NotFound_WhenNoItemMatches()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);
            await store.AddItemAsync("buy stamps", null);

            var result = await store.SetCheckedAsync("call the dentist", null, checkedValue: true);
            Assert.Equal(TaskMatchOutcome.NotFound, result.Outcome);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task SetChecked_ListNotFound_WhenListDoesNotExist()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);

            var result = await store.SetCheckedAsync("anything", "no-such-list", checkedValue: true);
            Assert.Equal(TaskMatchOutcome.ListNotFound, result.Outcome);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task SetChecked_Ambiguous_WhenMultipleItemsMatchSubstring()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);
            await store.AddItemAsync("buy milk", "grocery");
            await store.AddItemAsync("buy milk chocolate", "grocery");

            var result = await store.SetCheckedAsync("milk", "grocery", checkedValue: true);
            Assert.Equal(TaskMatchOutcome.Ambiguous, result.Outcome);
            Assert.NotNull(result.Candidates);
            Assert.Equal(2, result.Candidates!.Count);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task SetChecked_PrefersExactMatch_OverSubstringAmbiguity()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);
            await store.AddItemAsync("milk", "grocery");
            await store.AddItemAsync("buy milk chocolate", "grocery");

            // "milk" matches the first item EXACTLY, so the exact match wins even though the second item
            // also contains "milk" as a substring.
            var result = await store.SetCheckedAsync("milk", "grocery", checkedValue: true);
            Assert.Equal(TaskMatchOutcome.Ok, result.Outcome);
            Assert.Equal("milk", result.ItemText);
        }
        finally { CleanUp(dir); }
    }

    // ── Remove ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task RemoveItem_DeletesMatchedItem()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);
            await store.AddItemAsync("buy stamps", null);

            var result = await store.RemoveItemAsync("buy stamps", null);
            Assert.Equal(TaskMatchOutcome.Ok, result.Outcome);

            var overview = await store.GetOverviewAsync("tasks");
            Assert.Empty(overview[0].Items);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task RemoveItem_NotFound_WhenNoMatch()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);
            var result = await store.RemoveItemAsync("nothing here", null);
            Assert.Equal(TaskMatchOutcome.NotFound, result.Outcome);
        }
        finally { CleanUp(dir); }
    }

    // ── Habit reset ───────────────────────────────────────────────────────────

    [Fact]
    public async Task ResetAll_UnchecksEveryItem_OnTheNamedList()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);
            await store.AddItemAsync("stretch", "habits");
            await store.AddItemAsync("meditate", "habits");
            await store.SetCheckedAsync("stretch", "habits", true);
            await store.SetCheckedAsync("meditate", "habits", true);

            int resetCount = await store.ResetAllAsync("habits");
            Assert.Equal(2, resetCount);

            var overview = await store.GetOverviewAsync("habits");
            Assert.All(overview[0].Items, i => Assert.False(i.Checked));
            Assert.Equal(2, overview[0].Remaining);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task ResetAll_UnknownList_ReturnsZero()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);
            Assert.Equal(0, await store.ResetAllAsync("no-such-list"));
        }
        finally { CleanUp(dir); }
    }

    // ── Overview ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task GetOverview_NoFilter_ReturnsAllLists_OldestCreatedFirst()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);

            var overview = await store.GetOverviewAsync(null);
            Assert.Equal(2, overview.Count);
            Assert.Equal("tasks", overview[0].Name);   // seeded first
            Assert.Equal("grocery", overview[1].Name); // seeded second
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task GetOverview_UnknownListFilter_ReturnsEmpty()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);
            var overview = await store.GetOverviewAsync("no-such-list");
            Assert.Empty(overview);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task GetOverview_Remaining_CountsOnlyUnchecked()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);
            await store.AddItemAsync("a", "tasks");
            await store.AddItemAsync("b", "tasks");
            await store.SetCheckedAsync("a", "tasks", true);

            var overview = await store.GetOverviewAsync("tasks");
            Assert.Equal(2, overview[0].Items.Count);
            Assert.Equal(1, overview[0].Remaining);
        }
        finally { CleanUp(dir); }
    }

    // ── Quick notes ───────────────────────────────────────────────────────────

    [Fact]
    public async Task AddNote_And_SearchRecent_ReturnsNewestFirst()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);
            await store.AddNoteAsync("first note");
            await store.AddNoteAsync("second note");

            var notes = await store.SearchNotesAsync(null);
            Assert.Equal(2, notes.Count);
            Assert.Equal("second note", notes[0].Text); // newest first
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task SearchNotes_FiltersByQuery_CaseInsensitive()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);
            await store.AddNoteAsync("remember the wifi password");
            await store.AddNoteAsync("buy a birthday gift");

            var notes = await store.SearchNotesAsync("WIFI");
            Assert.Single(notes);
            Assert.Equal("remember the wifi password", notes[0].Text);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task SearchNotes_NoMatch_ReturnsEmpty()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);
            await store.AddNoteAsync("buy a birthday gift");
            Assert.Empty(await store.SearchNotesAsync("nonexistent-term"));
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task AddNote_EmptyText_Throws()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);
            await Assert.ThrowsAsync<ArgumentException>(() => store.AddNoteAsync("   "));
        }
        finally { CleanUp(dir); }
    }
}
