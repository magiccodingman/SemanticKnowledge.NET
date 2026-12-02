using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace SemanticKnowledge.Sqlite.Tests;

public sealed class StorageAuditRegressionTests
{
    [Fact]
    public async Task Exact_decimals_survive_storage_filters_and_reopen()
    {
        var path = NewPath(); var ct = TestContext.Current.CancellationToken;
        var saved = new List<(Guid Id, decimal Value)>();
        try
        {
            await using (var provider = Build(path))
            {
                var (store, kb, collection, schema) = await SeedAsync(provider, ct);
                decimal[] values = [decimal.MinValue, -0.0000000000000000000000000001m, 0m, 0.0000000000000000000000000001m, 1234567890.123456789m, 9007199254740993m, decimal.MaxValue];
                foreach (var amount in values)
                {
                    var id = await store.UpsertDocumentAsync(Input(kb.Id, collection.Id, schema.Id, "decimal entry", amount), ct);
                    saved.Add((id, amount));
                    Assert.Equal(amount, (await store.GetDocumentAsync(id, ct))!.Values["amount"].Decimal!.Value);
                    var hits = await store.SearchAsync(KnowledgeSearchQuery.Create(kb.Id, "decimal").Lexical(KnowledgeSearchField.Title())
                        .Where(KnowledgeFilters.Eq("amount", KnowledgeValue.From(amount))).Take(20), ct);
                    Assert.Equal(id, Assert.Single(hits).DocumentId);
                }
                var positive = await store.SearchAsync(KnowledgeSearchQuery.Create(kb.Id, "decimal").Lexical(KnowledgeSearchField.Title())
                    .Where(KnowledgeFilters.Gt("amount", KnowledgeValue.From(0m))).Take(20), ct);
                Assert.Equal(values.Count(value => value > 0), positive.Count);
                var metadata = await provider.GetRequiredService<IKnowledgeStorageProvider>().GetDocumentMetadataAsync(saved[0].Id, ct);
                Assert.NotNull(metadata); Assert.Empty(metadata.Values);
                var synchronizationRows = await provider.GetRequiredService<IKnowledgeStorageProvider>().GetSynchronizationDocumentsAsync(kb.Id, collection.Id, ct);
                Assert.Equal(saved.Count, synchronizationRows.Count);
                Assert.All(synchronizationRows, row =>
                {
                    Assert.Equal(kb.Id, row.KnowledgeBaseId); Assert.Equal(collection.Id, row.CollectionId);
                    Assert.NotNull(row.SourceHash); Assert.Empty(row.Values); Assert.Empty(row.Tags);
                });
            }
            await using var reopened = Build(path);
            foreach (var row in saved)
                Assert.Equal(row.Value, (await reopened.GetRequiredService<ISemanticKnowledgeStore>().GetDocumentAsync(row.Id, ct))!.Values["amount"].Decimal!.Value);
        }
        finally { Cleanup(path); }
    }

    [Fact]
    public async Task Existing_real_decimal_rows_are_migrated_without_claiming_lost_precision()
    {
        var path = NewPath(); var ct = TestContext.Current.CancellationToken; Guid id;
        try
        {
            await using (var provider = Build(path))
            {
                var (store, kb, collection, schema) = await SeedAsync(provider, ct);
                id = await store.UpsertDocumentAsync(Input(kb.Id, collection.Id, schema.Id, "legacy", 0.125m), ct);
            }
            await using (var connection = new SqliteConnection($"Data Source={path}"))
            {
                await connection.OpenAsync(ct);
                await using var command = connection.CreateCommand();
                command.CommandText = "UPDATE sk_document_values SET decimal_value=0.125 WHERE field_key='amount'; DROP INDEX ix_sk_values_decimal_exact; ALTER TABLE sk_document_values DROP COLUMN decimal_text; ALTER TABLE sk_document_values DROP COLUMN decimal_key;";
                await command.ExecuteNonQueryAsync(ct);
            }
            await using var reopened = Build(path);
            Assert.Equal(0.125m, (await reopened.GetRequiredService<ISemanticKnowledgeStore>().GetDocumentAsync(id, ct))!.Values["amount"].Decimal!.Value);
        }
        finally { Cleanup(path); }
    }

    [Fact]
    public async Task Failed_lexical_update_rolls_back_canonical_update_and_delete()
    {
        var path = NewPath(); var ct = TestContext.Current.CancellationToken;
        try
        {
            await using var provider = Build(path);
            var (store, kb, collection, schema) = await SeedAsync(provider, ct);
            var original = Input(kb.Id, collection.Id, schema.Id, "original", 1m);
            var id = await store.UpsertDocumentAsync(original, ct);
            await using (var connection = new SqliteConnection($"Data Source={path}"))
            {
                await connection.OpenAsync(ct); await using var command = connection.CreateCommand();
                command.CommandText = "DROP TABLE sk_lexical_sources_fts";
                await command.ExecuteNonQueryAsync(ct);
            }
            await Assert.ThrowsAsync<SqliteException>(() => store.UpsertDocumentAsync(original with { Id = id, Title = "replacement" }, ct));
            Assert.Equal("original", (await store.GetDocumentAsync(id, ct))!.Title);
            await Assert.ThrowsAsync<SqliteException>(() => store.DeleteDocumentAsync(id, ct));
            Assert.Equal("original", (await store.GetDocumentAsync(id, ct))!.Title);
        }
        finally { Cleanup(path); }
    }

    [Fact]
    public async Task Catalog_identity_is_atomic_and_existing_external_lookup_keeps_parent()
    {
        var path = NewPath(); var ct = TestContext.Current.CancellationToken;
        try
        {
            await using var provider = Build(path);
            var store = provider.GetRequiredService<ISemanticKnowledgeStore>();
            await store.InitializeAsync(ct);
            var bases = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => store.GetOrCreateKnowledgeBaseAsync("shared", cancellationToken: ct), ct)));
            var kb = bases[0]; Assert.All(bases, row => Assert.Equal(kb.Id, row.Id));
            var parents = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => store.GetOrCreateCollectionAsync(kb.Id, "parent", cancellationToken: ct), ct)));
            var parent = parents[0]; Assert.All(parents, row => Assert.Equal(parent.Id, row.Id));
            var child = await store.GetOrCreateCollectionAsync(kb.Id, "child", parent.Id, externalId: "child-key", cancellationToken: ct);
            await provider.GetRequiredService<IKnowledgeCatalog>().UpsertCollectionAsync(child with { Tags = ["retained"] }, ct);
            var found = await store.GetOrCreateCollectionAsync(kb.Id, "ignored", externalId: "child-key", cancellationToken: ct);
            Assert.Equal(child.Id, found.Id); Assert.Equal(parent.Id, found.ParentCollectionId);
            Assert.Equal("retained", Assert.Single(found.Tags));
        }
        finally { Cleanup(path); }
    }

    [Fact]
    public async Task Ownership_is_validated_and_reset_preserves_unrelated_tables()
    {
        var path = NewPath(); var ct = TestContext.Current.CancellationToken;
        try
        {
            await using var provider = Build(path);
            var (store, kb, collection, schema) = await SeedAsync(provider, ct);
            var other = await store.GetOrCreateKnowledgeBaseAsync("other", cancellationToken: ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.UpsertDocumentAsync(Input(other.Id, collection.Id, schema.Id, "invalid", 1m), ct));
            await provider.GetRequiredService<IKnowledgeCatalog>().UpsertKnowledgeBaseAsync(kb with { Tags = ["tagged"] }, ct);
            await using (var connection = new SqliteConnection($"Data Source={path}"))
            {
                await connection.OpenAsync(ct); await using var command = connection.CreateCommand();
                command.CommandText = "CREATE TABLE user_sentinel(value TEXT); INSERT INTO user_sentinel VALUES('keep')";
                await command.ExecuteNonQueryAsync(ct);
            }
            await store.ResetAsync(ct);
            await using var inspect = new SqliteConnection($"Data Source={path}");
            await inspect.OpenAsync(ct); await using var verify = inspect.CreateCommand();
            verify.CommandText = "SELECT value FROM user_sentinel";
            Assert.Equal("keep", await verify.ExecuteScalarAsync(ct));
            verify.CommandText = "SELECT count(*) FROM sqlite_master WHERE name IN ('sk_knowledge_base_tags','sk_store_metadata','sk_lexical_index_state','sk_collection_snapshot_baseline')";
            Assert.Equal(0L, await verify.ExecuteScalarAsync(ct));
        }
        finally { Cleanup(path); }
    }

    [Fact]
    public async Task Concurrent_read_never_combines_different_document_generations()
    {
        var path = NewPath(); var ct = TestContext.Current.CancellationToken;
        try
        {
            await using var provider = Build(path);
            var (store, kb, collection, schema) = await SeedAsync(provider, ct);
            KnowledgeDocumentInput Version(int version, Guid? id = null) => new()
            {
                Id = id, KnowledgeBaseId = kb.Id, CollectionId = collection.Id, SchemaId = schema.Id,
                Title = version.ToString(System.Globalization.CultureInfo.InvariantCulture), Tags = [version.ToString(System.Globalization.CultureInfo.InvariantCulture)],
                Values = new Dictionary<string, KnowledgeValue> { ["amount"] = KnowledgeValue.From((decimal)version) }
            };
            var id = await store.UpsertDocumentAsync(Version(0), ct);
            await Task.WhenAll(
                Task.Run(async () => { for (var version = 1; version <= 40; version++) await store.UpsertDocumentAsync(Version(version, id), ct); }, ct),
                Task.Run(async () => { for (var read = 0; read < 120; read++) { var document = (await store.GetDocumentAsync(id, ct))!; Assert.Equal(document.Title, Assert.Single(document.Tags)); Assert.Equal(decimal.Parse(document.Title, System.Globalization.CultureInfo.InvariantCulture), document.Values["amount"].Decimal!.Value); } }, ct));
        }
        finally { Cleanup(path); }
    }


    [Fact]
    public async Task Conditional_lexical_replay_preserves_newer_documents_and_collection_metadata()
    {
        var path = NewPath(); var ct = TestContext.Current.CancellationToken;
        try
        {
            await using var provider = Build(path);
            var (store, kb, collection, schema) = await SeedAsync(provider, ct);
            var storage = provider.GetRequiredService<IKnowledgeStorageProvider>();
            var replay = Assert.IsAssignableFrom<IKnowledgeAtomicLexicalRebuildStorage>(storage);
            var id = await store.UpsertDocumentAsync(Input(kb.Id, collection.Id, schema.Id, "olderword", 1m), ct);
            var oldDocument = (await storage.GetDocumentAsync(id, ct))!;
            await store.UpsertDocumentAsync(Input(kb.Id, collection.Id, schema.Id, "newerword", 2m) with { Id = id }, ct);
            // This is the deterministic interleaving of a paused initializer and a completed atomic writer.
            Assert.False(await replay.TryReplaceDocumentLexicalAsync(oldDocument, [], ct));
            var hits = await store.SearchAsync(KnowledgeSearchQuery.Create(kb.Id, "newerword").Lexical(KnowledgeSearchField.Title()), ct);
            Assert.Equal(id, Assert.Single(hits).DocumentId);

            var oldCollection = Assert.Single(await storage.GetCollectionsAsync(kb.Id, ct));
            await provider.GetRequiredService<IKnowledgeCatalog>().UpsertCollectionAsync(oldCollection with { Title = "new collection", Tags = ["new tag"] }, ct);
            Assert.False(await replay.TryReplaceCollectionLexicalAsync(oldCollection, [], ct));
            var currentCollection = Assert.Single(await storage.GetCollectionsAsync(kb.Id, ct));
            Assert.True(await replay.TryReplaceCollectionLexicalAsync(currentCollection, [], ct));

            await store.DeleteDocumentAsync(id, ct);
            Assert.False(await replay.TryReplaceDocumentLexicalAsync(oldDocument, [], ct));
        }
        finally { Cleanup(path); }
    }

    private static async Task<(ISemanticKnowledgeStore Store, KnowledgeBaseRecord KnowledgeBase, KnowledgeCollectionRecord Collection, KnowledgeSchemaDefinition Schema)> SeedAsync(ServiceProvider provider, CancellationToken ct)
    {
        var store = provider.GetRequiredService<ISemanticKnowledgeStore>();
        var kb = await store.GetOrCreateKnowledgeBaseAsync("audit", cancellationToken: ct);
        var collection = await store.GetOrCreateCollectionAsync(kb.Id, "documents", cancellationToken: ct);
        var schema = new KnowledgeSchemaBuilder("audit").SetSemanticWeight("title", 100).SetSemanticWeight("description", 0).SetSemanticWeight("tags", 0).Decimal("amount").Build();
        await store.EnsureSchemaAsync(schema, ct); return (store, kb, collection, schema);
    }
    private static KnowledgeDocumentInput Input(Guid kb, Guid collection, Guid schema, string title, decimal amount) => new() { KnowledgeBaseId = kb, CollectionId = collection, SchemaId = schema, Title = title, Values = new Dictionary<string, KnowledgeValue> { ["amount"] = KnowledgeValue.From(amount) } };
    private static ServiceProvider Build(string path) { var services = new ServiceCollection(); services.AddSemanticKnowledge(options => options.LexicalOnly = true).UseSqlite(path); return services.BuildServiceProvider(); }
    private static string NewPath() => Path.Combine(Path.GetTempPath(), $"storage-audit-{Guid.NewGuid():N}.db");
    private static void Cleanup(string path) { SqliteConnection.ClearAllPools(); foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix); }
}
