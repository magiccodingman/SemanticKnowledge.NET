using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace SemanticKnowledge.Sqlite.Tests;

public sealed class CatalogAuditTests
{
    [Fact]
    public async Task Catalog_rejects_cycles_foreign_parents_and_knowledge_base_moves_without_changing_graph()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(Path.GetTempPath(), $"catalog-audit-{Guid.NewGuid():N}.db");
        try
        {
            var services = new ServiceCollection();
            services.AddSemanticKnowledge(options => options.LexicalOnly = true).UseSqlite(path);
            await using var provider = services.BuildServiceProvider();
            var store = provider.GetRequiredService<ISemanticKnowledgeStore>();
            var catalog = provider.GetRequiredService<IKnowledgeCatalog>();
            var storage = provider.GetRequiredService<IKnowledgeStorageProvider>();
            var first = await store.GetOrCreateKnowledgeBaseAsync("First", cancellationToken: ct);
            var second = await store.GetOrCreateKnowledgeBaseAsync("Second", cancellationToken: ct);
            var parent = await store.GetOrCreateCollectionAsync(first.Id, "Parent", cancellationToken: ct);
            var child = await store.GetOrCreateCollectionAsync(first.Id, "Child", parent.Id, cancellationToken: ct);
            var foreign = await store.GetOrCreateCollectionAsync(second.Id, "Foreign", cancellationToken: ct);

            await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.UpsertCollectionAsync(parent with { ParentCollectionId = parent.Id }, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.UpsertCollectionAsync(parent with { ParentCollectionId = child.Id }, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.UpsertCollectionAsync(child with { ParentCollectionId = foreign.Id }, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.UpsertCollectionAsync(child with { KnowledgeBaseId = second.Id, ParentCollectionId = null }, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.UpsertCollectionAsync(child with { DefaultSchemaId = Guid.NewGuid() }, ct));
            var unchanged = await storage.GetCollectionsAsync(first.Id, ct);
            Assert.Null(unchanged.Single(item => item.Id == parent.Id).ParentCollectionId);
            Assert.Equal(parent.Id, unchanged.Single(item => item.Id == child.Id).ParentCollectionId);

            var normalized = await catalog.UpsertCollectionAsync(child with { Tags = [" audit ", "AUDIT", ""] }, ct);
            Assert.Single(normalized.Tags);
            Assert.Equal("audit", normalized.Tags[0]);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix);
        }
    }

    [Fact]
    public async Task Catalog_detects_existing_corrupt_hierarchy_before_unrelated_update()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(Path.GetTempPath(), $"catalog-corruption-{Guid.NewGuid():N}.db");
        try
        {
            var services = new ServiceCollection();
            services.AddSemanticKnowledge(options => options.LexicalOnly = true).UseSqlite(path);
            await using var provider = services.BuildServiceProvider();
            var store = provider.GetRequiredService<ISemanticKnowledgeStore>();
            var kb = await store.GetOrCreateKnowledgeBaseAsync("Knowledge", cancellationToken: ct);
            var corrupt = await store.GetOrCreateCollectionAsync(kb.Id, "Corrupt", cancellationToken: ct);
            var other = await store.GetOrCreateCollectionAsync(kb.Id, "Other", cancellationToken: ct);
            await using (var connection = new SqliteConnection($"Data Source={path}"))
            {
                await connection.OpenAsync(ct);
                await using var command = connection.CreateCommand();
                command.CommandText = "UPDATE sk_collections SET parent_collection_id=id WHERE id=$id";
                command.Parameters.AddWithValue("$id", corrupt.Id.ToString("D"));
                await command.ExecuteNonQueryAsync(ct);
            }
            var catalog = provider.GetRequiredService<IKnowledgeCatalog>();
            await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.UpsertCollectionAsync(other with { Title = "Should not commit" }, ct));
            Assert.Equal("Other", (await provider.GetRequiredService<IKnowledgeStorageProvider>().GetCollectionsAsync(kb.Id, ct)).Single(item => item.Id == other.Id).Title);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix);
        }
    }
}
