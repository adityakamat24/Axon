using Axon.Core;
using Axon.Skills;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="SqliteSkillRegistry"/> (AXON_PRD.md §10) over a temp-file <see cref="AxonDatabase"/>:
/// upsert→get round-trips every field (including the scope lists/bools); a same-id upsert UPDATES in
/// place rather than duplicating; a new-id upsert whose name is already taken is rejected with a clear
/// error; <see cref="SqliteSkillRegistry.SearchAsync"/> ranks a matching skill above an unrelated one,
/// honors the <c>k</c> cap, and returns empty over an empty registry / non-matching query; and a second
/// <see cref="AxonDatabase"/> over the same file keeps the persisted skills (migration idempotency).
/// Fully offline — no LLM, no network.
/// </summary>
public sealed class SqliteSkillRegistryTests
{
    private static string NewTempDbPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-skills-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "axon.db");
    }

    private static void CleanUp(string dir)
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort temp cleanup; a lingering WAL handle is not a test failure.
        }
    }

    /// <summary>Builds a skill record with a non-trivial scope so the round-trip exercises every field.</summary>
    private static SkillRecord MakeSkill(
        string id,
        string name,
        string description,
        bool requiresConfirmation = true,
        bool spendsMoney = false,
        bool touchesUntrusted = true)
    {
        var scope = new CapabilityScope(
            RequiresConfirmation: requiresConfirmation,
            SpendsMoney: spendsMoney,
            FsRead: new[] { @"C:\in\one", @"C:\in\two" },
            FsWrite: new[] { @"C:\out\workspace" },
            NetHosts: new[] { "api.example.com", "cdn.example.org" },
            TouchesUntrustedContent: touchesUntrusted);

        return new SkillRecord(
            Id: id,
            Name: name,
            Description: description,
            IoSignature: "{in:{n:number}} -> {out:{doubled:number}}",
            Scope: scope,
            CodeBody: "param()\nWrite-Output '{\"ok\":true}'\nexit 0\n",
            Version: 1,
            ContentHash: "sha256:" + id,
            LastVerified: new DateTime(2026, 6, 1, 12, 30, 45, DateTimeKind.Utc),
            EmbeddingModelId: SqliteSkillRegistry.LexicalModelId,
            EmbeddingDim: SqliteSkillRegistry.LexicalDim);
    }

    [Fact]
    public async Task UpsertThenGet_RoundTripsAllFields_IncludingScope()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var registry = new SqliteSkillRegistry(db);

            var skill = MakeSkill("id-1", "double_number", "Doubles the number on stdin.");
            await registry.UpsertAsync(skill);

            var got = await registry.GetAsync("id-1");
            Assert.NotNull(got);
            Assert.Equal(skill.Id, got!.Id);
            Assert.Equal(skill.Name, got.Name);
            Assert.Equal(skill.Description, got.Description);
            Assert.Equal(skill.IoSignature, got.IoSignature);
            Assert.Equal(skill.CodeBody, got.CodeBody);
            Assert.Equal(skill.Version, got.Version);
            Assert.Equal(skill.ContentHash, got.ContentHash);
            Assert.Equal(skill.LastVerified, got.LastVerified);
            Assert.Equal(SqliteSkillRegistry.LexicalModelId, got.EmbeddingModelId);
            Assert.Equal(SqliteSkillRegistry.LexicalDim, got.EmbeddingDim);

            // Scope: every list + bool must survive the JSON round-trip exactly.
            Assert.Equal(skill.Scope.RequiresConfirmation, got.Scope.RequiresConfirmation);
            Assert.Equal(skill.Scope.SpendsMoney, got.Scope.SpendsMoney);
            Assert.Equal(skill.Scope.TouchesUntrustedContent, got.Scope.TouchesUntrustedContent);
            Assert.Equal(skill.Scope.FsRead, got.Scope.FsRead);
            Assert.Equal(skill.Scope.FsWrite, got.Scope.FsWrite);
            Assert.Equal(skill.Scope.NetHosts, got.Scope.NetHosts);
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task GetAsync_UnknownId_ReturnsNull()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var registry = new SqliteSkillRegistry(db);

            Assert.Null(await registry.GetAsync("does-not-exist"));
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task UpsertSameId_Updates_DoesNotDuplicate()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var registry = new SqliteSkillRegistry(db);

            await registry.UpsertAsync(MakeSkill("id-1", "double_number", "v1 description"));

            // Same id, mutated fields (incl. a different name, which is allowed because it's the same row).
            var updated = MakeSkill("id-1", "double_value", "v2 description", spendsMoney: true) with { Version = 2 };
            await registry.UpsertAsync(updated);

            var got = await registry.GetAsync("id-1");
            Assert.NotNull(got);
            Assert.Equal("double_value", got!.Name);
            Assert.Equal("v2 description", got.Description);
            Assert.Equal(2, got.Version);
            Assert.True(got.Scope.SpendsMoney);

            // Exactly one row total — the upsert updated, it did not insert a second skill.
            Assert.Single(await registry.GetAllAsync());
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task Upsert_NewIdWithTakenName_IsRejected()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var registry = new SqliteSkillRegistry(db);

            await registry.UpsertAsync(MakeSkill("id-1", "double_number", "first"));

            var collision = MakeSkill("id-2", "double_number", "second, different id, same name");
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => registry.UpsertAsync(collision));
            Assert.Contains("double_number", ex.Message, StringComparison.Ordinal);

            // The collision must not have been persisted.
            Assert.Null(await registry.GetAsync("id-2"));
            Assert.Single(await registry.GetAllAsync());
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task SearchAsync_RanksMatchingSkillAboveUnrelated()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var registry = new SqliteSkillRegistry(db);

            await registry.UpsertAsync(MakeSkill(
                "id-img", "convert_png_to_jpg", "Convert PNG images to JPG files."));
            await registry.UpsertAsync(MakeSkill(
                "id-misc", "fetch_weather", "Look up the current weather for a city."));

            var results = await registry.SearchAsync("convert png images to jpg", k: 5);

            Assert.NotEmpty(results);
            Assert.Equal("convert_png_to_jpg", results[0].Name);
            // The unrelated weather skill shares no query terms, so it must not appear at all.
            Assert.DoesNotContain(results, r => r.Name == "fetch_weather");
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task SearchAsync_RespectsKCap()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var registry = new SqliteSkillRegistry(db);

            // Three skills that all share the term "convert" so each scores > 0 against the query.
            await registry.UpsertAsync(MakeSkill("id-a", "convert_png_to_jpg", "Convert png to jpg."));
            await registry.UpsertAsync(MakeSkill("id-b", "convert_jpg_to_png", "Convert jpg to png."));
            await registry.UpsertAsync(MakeSkill("id-c", "convert_csv_to_json", "Convert csv to json."));

            var results = await registry.SearchAsync("convert", k: 2);
            Assert.Equal(2, results.Count);
            Assert.All(results, r => Assert.Contains("convert", r.Name, StringComparison.Ordinal));
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task SearchAsync_EmptyRegistry_ReturnsEmpty()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var registry = new SqliteSkillRegistry(db);

            var results = await registry.SearchAsync("anything at all", k: 5);
            Assert.Empty(results);
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task SearchAsync_NoMatchingTerms_ReturnsEmpty()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var registry = new SqliteSkillRegistry(db);

            await registry.UpsertAsync(MakeSkill("id-1", "convert_png_to_jpg", "Convert png to jpg."));

            var results = await registry.SearchAsync("totally unrelated query phrase", k: 5);
            Assert.Empty(results);
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task Migration_IsIdempotent_PersistsSkillsAcrossReopen()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            // First database instance: persist a skill, then dispose it.
            using (var db1 = new AxonDatabase(path))
            {
                var registry1 = new SqliteSkillRegistry(db1);
                await registry1.UpsertAsync(MakeSkill("id-1", "double_number", "Doubles the number."));
            }

            // Second instance over the SAME file: re-running Migrate must not drop the skills table or its rows.
            using var db2 = new AxonDatabase(path);
            var registry2 = new SqliteSkillRegistry(db2);

            var got = await registry2.GetAsync("id-1");
            Assert.NotNull(got);
            Assert.Equal("double_number", got!.Name);
            Assert.Single(await registry2.GetAllAsync());
        }
        finally
        {
            CleanUp(dir);
        }
    }
}
