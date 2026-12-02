using Microsoft.Extensions.DependencyInjection;
using OnnxTextEmbeddings;
using SemanticKnowledge.Sqlite;

namespace SemanticKnowledge.Sqlite.Tests;

public sealed class EmbeddingReuseAuditTests
{
    [Theory]
    [InlineData(8388608L, 1)]
    [InlineData(0L, 2)]
    [InlineData(1L, 2)]
    public async Task Metadata_only_update_reuses_unchanged_text_within_configured_budget(long budget, int expectedCalls)
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(Path.GetTempPath(), $"embedding-reuse-{Guid.NewGuid():N}.db");
        try
        {
            var embeddings = new CountingEmbeddings();
            var services = new ServiceCollection();
            services.AddSemanticKnowledge(options =>
            {
                options.Embeddings.OutputDimensions = 4;
                options.Embeddings.DocumentCacheSizeBytes = budget;
            }).UseSqlite(path);
            services.AddSingleton<IKnowledgeEmbeddingProvider>(embeddings);
            await using var provider = services.BuildServiceProvider();
            var store = provider.GetRequiredService<ISemanticKnowledgeStore>();
            var kb = await store.GetOrCreateKnowledgeBaseAsync("Reuse", cancellationToken: ct);
            var collection = await store.GetOrCreateCollectionAsync(kb.Id, "Notes", cancellationToken: ct);
            var schema = new KnowledgeSchemaBuilder("reuse")
                .SetSemanticWeight(KnowledgeSystemFields.Title, 30)
                .SetSemanticWeight(KnowledgeSystemFields.Description, 20)
                .SetSemanticWeight(KnowledgeSystemFields.Tags, 20)
                .Text(KnowledgeSystemFields.Body, 30, SemanticMode.Chunked).Int64("revision").Build();
            await store.EnsureSchemaAsync(schema, ct);
            var input = new KnowledgeDocumentInput
            {
                Id = Guid.NewGuid(), KnowledgeBaseId = kb.Id, CollectionId = collection.Id, SchemaId = schema.Id,
                Title = "Stable title",
                Values = new Dictionary<string, KnowledgeValue>
                {
                    [KnowledgeSystemFields.Body] = KnowledgeValue.From("alpha unchanged body"),
                    ["revision"] = KnowledgeValue.From(1L)
                }
            };
            await store.UpsertDocumentAsync(input, ct);
            await store.UpsertDocumentAsync(input with
            {
                Values = new Dictionary<string, KnowledgeValue>
                {
                    [KnowledgeSystemFields.Body] = KnowledgeValue.From("alpha unchanged body"),
                    ["revision"] = KnowledgeValue.From(2L)
                }
            }, ct);
            Assert.Equal(expectedCalls, embeddings.Calls["alpha unchanged body"]);
            Assert.Equal(2L, (await store.GetDocumentAsync(input.Id!.Value, ct))!.Values["revision"].Int64);
            Assert.Single(await store.SearchAsync("alpha", new KnowledgeSearchRequest { KnowledgeBaseId = kb.Id }, ct));
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                try { File.Delete(path + suffix); } catch (IOException) { }
        }
    }

    private sealed class CountingEmbeddings : IKnowledgeEmbeddingProvider
    {
        private readonly TestEmbeddingProvider _inner = new();
        internal Dictionary<string, int> Calls { get; } = new(StringComparer.Ordinal);
        public Task<KnowledgeEmbeddingProviderInfo> GetInfoAsync(CancellationToken ct = default) => _inner.GetInfoAsync(ct);
        public Task<QueryEmbedding> EmbedQueryAsync(string text, CancellationToken ct = default) => _inner.EmbedQueryAsync(text, ct);
        public Task<int?> TryCountTokensAsync(string text, CancellationToken ct = default) => _inner.TryCountTokensAsync(text, ct);
        public Task<IReadOnlyList<TextEmbedding>> EmbedDocumentAsync(string text, CancellationToken ct = default)
        {
            Calls[text] = Calls.GetValueOrDefault(text) + 1;
            return _inner.EmbedDocumentAsync(text, ct);
        }
    }
}
