using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using SemanticKnowledge.PostgreSql;

namespace SemanticKnowledge.PostgreSql.Tests;

public sealed class StorageAuditRegressionTests
{
    [Fact]
    public async Task Non_utc_timestamp_filters_and_owned_reset_preserve_unrelated_objects()
    {
        var ct = TestContext.Current.CancellationToken;
        var connectionString = Environment.GetEnvironmentVariable("SEMANTIC_KNOWLEDGE_POSTGRES");
        Assert.False(string.IsNullOrWhiteSpace(connectionString));
        var schemaName = $"sk_storage_audit_{Guid.NewGuid():N}";
        var services = new ServiceCollection();
        services.AddSemanticKnowledge(options => options.LexicalOnly = true)
            .UsePostgreSql(options => { options.ConnectionString = connectionString!; options.Schema = schemaName; });
        await using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<ISemanticKnowledgeStore>();
        try
        {
            var kb = await store.GetOrCreateKnowledgeBaseAsync("audit", cancellationToken: ct);
            var collection = await store.GetOrCreateCollectionAsync(kb.Id, "clocks", cancellationToken: ct);
            var schema = new KnowledgeSchemaBuilder("clock").SetSemanticWeight("title", 100).SetSemanticWeight("description", 0).SetSemanticWeight("tags", 0).DateTimeOffset("at").Build();
            await store.EnsureSchemaAsync(schema, ct);
            var timestamp = new DateTimeOffset(2026, 11, 30, 10, 0, 0, TimeSpan.FromHours(-5));
            var id = await store.UpsertDocumentAsync(new KnowledgeDocumentInput
            {
                KnowledgeBaseId = kb.Id, CollectionId = collection.Id, SchemaId = schema.Id, Title = "clock entry",
                Values = new Dictionary<string, KnowledgeValue> { ["at"] = KnowledgeValue.From(timestamp) }
            }, ct);
            Assert.Equal(timestamp.UtcDateTime, (await store.GetDocumentAsync(id, ct))!.Values["at"].DateTimeOffset!.Value.UtcDateTime);
            Assert.Equal(id, Assert.Single(await store.SearchAsync(KnowledgeSearchQuery.Create(kb.Id, "clock").Lexical(KnowledgeSearchField.Title())
                .Where(KnowledgeFilters.Eq("at", KnowledgeValue.From(timestamp))), ct)).DocumentId);
            await provider.GetRequiredService<IKnowledgeCatalog>().UpsertKnowledgeBaseAsync(kb with { Tags = ["tag"] }, ct);
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(ct);
                await using var command = new NpgsqlCommand($"CREATE TABLE {schemaName}.user_sentinel(value text); INSERT INTO {schemaName}.user_sentinel VALUES('keep')", connection);
                await command.ExecuteNonQueryAsync(ct);
            }
            await store.ResetAsync(ct);
            await using var inspect = new NpgsqlConnection(connectionString); await inspect.OpenAsync(ct);
            await using var verify = new NpgsqlCommand($"SELECT value FROM {schemaName}.user_sentinel", inspect);
            Assert.Equal("keep", await verify.ExecuteScalarAsync(ct));
            verify.CommandText = "SELECT count(*) FROM pg_catalog.pg_tables WHERE schemaname=@schema AND tablename IN ('sk_store_metadata','sk_knowledge_base_tags','sk_lexical_index_state','sk_collection_snapshot_baseline')";
            verify.Parameters.AddWithValue("schema", schemaName);
            Assert.Equal(0L, await verify.ExecuteScalarAsync(ct));
        }
        finally
        {
            await using var cleanup = new NpgsqlConnection(connectionString); await cleanup.OpenAsync(CancellationToken.None);
            await using var command = new NpgsqlCommand($"DROP SCHEMA IF EXISTS {schemaName} CASCADE", cleanup);
            await command.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }
}
