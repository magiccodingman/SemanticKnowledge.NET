using Microsoft.Extensions.DependencyInjection;
using OnnxTextEmbeddings;
using SemanticKnowledge.Sqlite;

namespace SemanticKnowledge.Sqlite.Tests;

public sealed class SyncAuditTests
{
    [Fact]
    public async Task Synchronization_applies_boundary_changes_and_schema_changes()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = TempPath();
        try
        {
            await using var services = Build(path);
            var store = services.GetRequiredService<ISemanticKnowledgeStore>();
            var sync = services.GetRequiredService<IKnowledgeSynchronizationService>();
            var kb = await store.GetOrCreateKnowledgeBaseAsync("Audit", cancellationToken: ct);
            var collection = await store.GetOrCreateCollectionAsync(kb.Id, "Documents", cancellationToken: ct);
            var schema = await store.EnsureSchemaAsync(KnowledgeSchemaBuilder.CreateDefaultDocument(), ct);
            var first = new ExternalKnowledgeDocumentInput { ExternalId = "one", Title = "Alpha", Description = "Beta\nGamma" };
            await sync.SyncCollectionAsync(kb.Id, collection.Id, schema.Id, Stream(first), cancellationToken: ct);
            var changed = first with { Title = "Alpha\nBeta", Description = "Gamma" };
            var result = await sync.SyncCollectionAsync(kb.Id, collection.Id, schema.Id, Stream(changed), cancellationToken: ct);
            Assert.Equal(1, result.Updated);
            var storage = services.GetRequiredService<IKnowledgeStorageProvider>();
            var document = Assert.Single(await storage.GetDocumentsInCollectionAsync(kb.Id, collection.Id, ct));
            Assert.Equal(changed.Title, document.Title);
            var replacement = await store.EnsureSchemaAsync(KnowledgeSchemaBuilder.CreateDefaultDocument("other"), ct);
            result = await sync.SyncCollectionAsync(kb.Id, collection.Id, replacement.Id, Stream(changed), cancellationToken: ct);
            Assert.Equal(1, result.Updated);
            Assert.Equal(replacement.Id, (await store.GetDocumentAsync(document.Id, ct))!.SchemaId);
        }
        finally { Delete(path); }
    }

    [Fact]
    public async Task Repeated_normalized_input_is_unchanged()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = TempPath();
        try
        {
            await using var services = Build(path);
            var store = services.GetRequiredService<ISemanticKnowledgeStore>();
            var sync = services.GetRequiredService<IKnowledgeSynchronizationService>();
            var kb = await store.GetOrCreateKnowledgeBaseAsync("Audit", cancellationToken: ct);
            var collection = await store.GetOrCreateCollectionAsync(kb.Id, "Documents", cancellationToken: ct);
            var schema = await store.EnsureSchemaAsync(KnowledgeSchemaBuilder.CreateDefaultDocument(), ct);
            var input = new ExternalKnowledgeDocumentInput
            {
                ExternalId = "one", Title = "Example", Tags = [" backup ", "backup"],
                Values = new Dictionary<string, KnowledgeValue> { [" BODY "] = KnowledgeValue.From("needle") }
            };
            await sync.SyncCollectionAsync(kb.Id, collection.Id, schema.Id, Stream(input), cancellationToken: ct);
            var result = await sync.SyncCollectionAsync(kb.Id, collection.Id, schema.Id, Stream(input), cancellationToken: ct);
            Assert.Equal(1, result.Unchanged);
            Assert.Equal(0, result.Updated);
        }
        finally { Delete(path); }
    }

    [Fact]
    public async Task Unchanged_retry_repairs_a_decorated_provider_lexical_failure()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = TempPath();
        FaultingLexical? fault = null;
        try
        {
            await using var services = Build(path, provider => fault = new FaultingLexical(provider));
            var store = services.GetRequiredService<ISemanticKnowledgeStore>();
            var sync = services.GetRequiredService<IKnowledgeSynchronizationService>();
            var kb = await store.GetOrCreateKnowledgeBaseAsync("Audit", cancellationToken: ct);
            var collection = await store.GetOrCreateCollectionAsync(kb.Id, "Documents", cancellationToken: ct);
            var schema = await store.EnsureSchemaAsync(KnowledgeSchemaBuilder.CreateDefaultDocument(), ct);
            var old = new ExternalKnowledgeDocumentInput { ExternalId = "one", Title = "oldterm" };
            await sync.SyncCollectionAsync(kb.Id, collection.Id, schema.Id, Stream(old), cancellationToken: ct);
            var changed = old with { Title = "newterm" };
            fault!.FailNextDocument = true;
            await Assert.ThrowsAsync<IOException>(() => sync.SyncCollectionAsync(kb.Id, collection.Id, schema.Id, Stream(changed), cancellationToken: ct));
            var retry = await sync.SyncCollectionAsync(kb.Id, collection.Id, schema.Id, Stream(changed), cancellationToken: ct);
            Assert.Equal(1, retry.Unchanged);
            Assert.Single(await store.SearchAsync(KnowledgeSearchQuery.Create(kb.Id, "newterm").Lexical(), ct));
            Assert.Empty(await store.SearchAsync(KnowledgeSearchQuery.Create(kb.Id, "oldterm").Lexical(), ct));
        }
        finally { Delete(path); }
    }

    private static ServiceProvider Build(string path, Func<IKnowledgeAdvancedSearchProvider, IKnowledgeAdvancedSearchProvider>? decorate = null)
    {
        var services = new ServiceCollection();
        services.AddSemanticKnowledge(options => options.LexicalOnly = true).UseSqlite(path);
        if (decorate is not null)
        {
            var descriptor = services.Single(item => item.ServiceType == typeof(IKnowledgeAdvancedSearchProvider));
            services.Remove(descriptor);
            services.AddSingleton<IKnowledgeAdvancedSearchProvider>(provider =>
            {
                var inner = descriptor.ImplementationInstance as IKnowledgeAdvancedSearchProvider
                    ?? descriptor.ImplementationFactory?.Invoke(provider) as IKnowledgeAdvancedSearchProvider
                    ?? (IKnowledgeAdvancedSearchProvider)ActivatorUtilities.CreateInstance(provider, descriptor.ImplementationType!);
                return decorate(inner);
            });
        }
        return services.BuildServiceProvider();
    }

    private sealed class FaultingLexical(IKnowledgeAdvancedSearchProvider inner) : IKnowledgeAdvancedSearchProvider
    {
        public bool FailNextDocument { get; set; }
        public string ProviderName => inner.ProviderName;
        public bool LexicalSearchAvailable => inner.LexicalSearchAvailable;
        public Task<bool> InitializeAsync(CancellationToken ct = default) => inner.InitializeAsync(ct);
        public Task UpsertSourcesAsync(Guid id, SemanticEntityKind kind, IReadOnlyList<LexicalSourceRecord> sources, CancellationToken ct = default)
        {
            if (kind == SemanticEntityKind.Document && FailNextDocument)
            {
                FailNextDocument = false;
                throw new IOException("Injected lexical failure after canonical commit.");
            }
            return inner.UpsertSourcesAsync(id, kind, sources, ct);
        }
        public Task DeleteSourcesAsync(Guid id, SemanticEntityKind kind, CancellationToken ct = default) => inner.DeleteSourcesAsync(id, kind, ct);
        public Task ResetAsync(CancellationToken ct = default) => inner.ResetAsync(ct);
        public Task<IReadOnlyList<KnowledgeAdvancedSearchCandidate>> SearchAsync(KnowledgeSearchQuery query, QueryEmbedding? embedding, CancellationToken ct = default) => inner.SearchAsync(query, embedding, ct);
    }

    private static async IAsyncEnumerable<ExternalKnowledgeDocumentInput> Stream(ExternalKnowledgeDocumentInput input)
    {
        yield return input;
        await Task.CompletedTask;
    }
    private static string TempPath() => Path.Combine(Path.GetTempPath(), $"sync-audit-{Guid.NewGuid():N}.db");
    private static void Delete(string path)
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            try { File.Delete(path + suffix); } catch (IOException) { }
    }
}
