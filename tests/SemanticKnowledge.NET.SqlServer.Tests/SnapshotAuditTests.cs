using Microsoft.Extensions.DependencyInjection;
using OnnxTextEmbeddings;
using SemanticKnowledge.SqlServer;

namespace SemanticKnowledge.SqlServer.Tests;

public sealed class SnapshotAuditTests
{
    [Fact]
    public async Task Snapshot_preserves_concurrent_local_writes_and_publishes_multiple_exact_value_pages()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var root = CreateProvider();
        var store = root.GetRequiredService<ISemanticKnowledgeStore>();
        var storage = root.GetRequiredService<IKnowledgeStorageProvider>();
        var sync = root.GetRequiredService<IKnowledgeSynchronizationService>();
        await store.InitializeAsync(ct);
        var kb = await store.GetOrCreateKnowledgeBaseAsync("Snapshot audit", cancellationToken: ct);
        var schema = Schema();
        await store.EnsureSchemaAsync(schema, ct);
        var collection = await store.GetOrCreateCollectionAsync(kb.Id, "Pages", defaultSchemaId: schema.Id, cancellationToken: ct);
        var amount = 1234567890.123456789m;
        var instant = new DateTimeOffset(2026, 11, 30, 10, 0, 0, TimeSpan.FromHours(-5));
        Guid localId = Guid.Empty;

        async IAsyncEnumerable<ExternalKnowledgeDocumentInput> Incoming(bool updateLocal)
        {
            for (var index = 0; index < 130; index++)
            {
                yield return new ExternalKnowledgeDocumentInput
                {
                    ExternalId = "page-" + index, Title = "page " + index,
                    Values = new Dictionary<string, KnowledgeValue>
                    {
                        ["amount"] = KnowledgeValue.From(amount),
                        ["occurred"] = KnowledgeValue.From(instant)
                    }
                };
                if (index == 0)
                {
                    localId = await store.UpsertDocumentAsync(new KnowledgeDocumentInput
                    {
                        Id = updateLocal ? localId : null,
                        KnowledgeBaseId = kb.Id, CollectionId = collection.Id, SchemaId = schema.Id,
                        Title = updateLocal ? "localupdatedmarker" : "localcreatedmarker"
                    }, ct);
                }
            }
        }

        var first = await sync.SyncCollectionSnapshotAsync(kb.Id, collection.Id, schema.Id, "first", Incoming(false), cancellationToken: ct);
        Assert.Equal(130, first.Inserted);
        Assert.Equal(0, first.Deleted);
        Assert.NotNull(await store.GetDocumentAsync(localId, ct));
        Assert.Contains(await SearchEventuallyAsync(store, KnowledgeSearchQuery.Create(kb.Id, "localcreatedmarker").Lexical(KnowledgeSearchField.Title()), ct),
            hit => hit.DocumentId == localId);
        var second = await sync.SyncCollectionSnapshotAsync(kb.Id, collection.Id, schema.Id, "second", Incoming(true), cancellationToken: ct);
        Assert.Equal(130, second.Unchanged);
        Assert.Equal(0, second.Deleted);
        Assert.Equal("localupdatedmarker", (await store.GetDocumentAsync(localId, ct))!.Title);
        Assert.Contains(await SearchEventuallyAsync(store, KnowledgeSearchQuery.Create(kb.Id, "localupdatedmarker").Lexical(KnowledgeSearchField.Title()), ct),
            hit => hit.DocumentId == localId);

        var documents = await storage.GetDocumentsAsync(kb.Id, ct);
        Assert.Equal(131, documents.Count);
        Assert.All(documents.Where(document => !string.IsNullOrWhiteSpace(document.ExternalId)), document =>
        {
            Assert.Equal(amount, document.Values["amount"].Decimal);
            Assert.Equal(instant, document.Values["occurred"].DateTimeOffset);
        });
        await store.ResetAsync(ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Snapshot_rejects_external_changes_without_overwriting_canonical_or_lexical_state(bool insertNewDocument)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var root = CreateProvider();
        var store = root.GetRequiredService<ISemanticKnowledgeStore>();
        var storage = root.GetRequiredService<IKnowledgeStorageProvider>();
        var sync = root.GetRequiredService<IKnowledgeSynchronizationService>();
        await store.InitializeAsync(ct);
        var kb = await store.GetOrCreateKnowledgeBaseAsync("Snapshot conflict", cancellationToken: ct);
        var schema = Schema();
        await store.EnsureSchemaAsync(schema, ct);
        var collection = await store.GetOrCreateCollectionAsync(kb.Id, "Pages", defaultSchemaId: schema.Id, cancellationToken: ct);
        async IAsyncEnumerable<ExternalKnowledgeDocumentInput> Initial()
        {
            yield return new ExternalKnowledgeDocumentInput { ExternalId = "a", Title = "oldmarker" };
            await Task.Yield();
        }
        await sync.SyncCollectionSnapshotAsync(kb.Id, collection.Id, schema.Id, "published", Initial(), cancellationToken: ct);
        var original = Assert.Single(await storage.GetDocumentsAsync(kb.Id, ct));
        Guid concurrentId = Guid.Empty;
        async IAsyncEnumerable<ExternalKnowledgeDocumentInput> Conflicting()
        {
            yield return new ExternalKnowledgeDocumentInput { ExternalId = "a", Title = "oldmarker" };
            concurrentId = await store.UpsertDocumentAsync(new KnowledgeDocumentInput
            {
                Id = insertNewDocument ? null : original.Id,
                ExternalId = insertNewDocument ? "concurrent" : "a",
                KnowledgeBaseId = kb.Id, CollectionId = collection.Id, SchemaId = schema.Id, Title = "concurrentmarker"
            }, ct);
        }
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => sync.SyncCollectionSnapshotAsync(
            kb.Id, collection.Id, schema.Id, "rejected", Conflicting(), cancellationToken: ct));
        Assert.Contains("changed after snapshot staging began", error.Message, StringComparison.Ordinal);
        Assert.Equal("concurrentmarker", (await store.GetDocumentAsync(concurrentId, ct))!.Title);
        Assert.Contains(await SearchEventuallyAsync(store, KnowledgeSearchQuery.Create(kb.Id, "concurrentmarker").Lexical(KnowledgeSearchField.Title()), ct),
            hit => hit.DocumentId == concurrentId);
        var state = await sync.GetCollectionSnapshotStateAsync(collection.Id, ct);
        Assert.Equal("published", state!.SourceRevision);
        Assert.Null(state.StagingSnapshotId);
        await store.ResetAsync(ct);
    }

    [Fact]
    public async Task Concurrent_snapshots_cannot_claim_the_same_new_document_id_in_different_collections()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var root = CreateProvider();
        var store = root.GetRequiredService<ISemanticKnowledgeStore>();
        await store.InitializeAsync(ct);
        var kb = await store.GetOrCreateKnowledgeBaseAsync("Snapshot ID race", cancellationToken: ct);
        var schema = Schema();
        await store.EnsureSchemaAsync(schema, ct);
        var firstCollection = await store.GetOrCreateCollectionAsync(kb.Id, "First", defaultSchemaId: schema.Id, cancellationToken: ct);
        var secondCollection = await store.GetOrCreateCollectionAsync(kb.Id, "Second", defaultSchemaId: schema.Id, cancellationToken: ct);
        var snapshots = root.GetRequiredService<IKnowledgeCollectionSnapshotProvider>();
        var first = await snapshots.BeginCollectionSnapshotAsync(kb.Id, firstCollection.Id, schema.Id, "first", ct);
        var second = await snapshots.BeginCollectionSnapshotAsync(kb.Id, secondCollection.Id, schema.Id, "second", ct);
        var sharedId = Guid.NewGuid();
        foreach (var snapshot in new[] { first, second })
            await snapshots.StageCollectionSnapshotDocumentAsync(snapshot, new KnowledgePreparedSnapshotDocument
            {
                Document = new KnowledgeDocumentRecord
                {
                    Id = sharedId, ExternalId = "claimed", KnowledgeBaseId = kb.Id,
                    CollectionId = snapshot.CollectionId, SchemaId = schema.Id, Title = snapshot.SourceRevision
                }
            }, ct);

        var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<(KnowledgeCollectionSnapshotHandle Snapshot, Exception? Failure)> PublishAsync(KnowledgeCollectionSnapshotHandle snapshot)
        {
            await start.Task;
            try
            {
                await snapshots.PublishCollectionSnapshotAsync(snapshot, ct);
                return (snapshot, null);
            }
            catch (Exception failure) { return (snapshot, failure); }
        }
        var publishing = new[] { PublishAsync(first), PublishAsync(second) };
        start.SetResult(true);
        var results = await Task.WhenAll(publishing);
        var winner = Assert.Single(results.Where(result => result.Failure is null)).Snapshot;
        var loser = Assert.Single(results.Where(result => result.Failure is not null)).Snapshot;
        var document = await store.GetDocumentAsync(sharedId, ct);
        Assert.Equal(winner.CollectionId, document!.CollectionId);
        Assert.Equal(winner.SourceRevision, document.Title);
        await snapshots.AbortCollectionSnapshotAsync(loser, ct);
        Assert.Null((await snapshots.GetCollectionSnapshotStateAsync(loser.CollectionId, ct))!.ActiveSnapshotId);
        await store.ResetAsync(ct);
    }

    private static ServiceProvider CreateProvider()
    {
        var connectionString = Environment.GetEnvironmentVariable("SEMANTIC_KNOWLEDGE_SQLSERVER");
        Assert.False(string.IsNullOrWhiteSpace(connectionString));
        var services = new ServiceCollection();
        services.AddSemanticKnowledge(options => options.Embeddings.OutputDimensions = 4)
            .UseSqlServer(options => { options.ConnectionString = connectionString!; options.Schema = "SKAudit" + Guid.NewGuid().ToString("N")[..12]; });
        services.AddSingleton<IKnowledgeEmbeddingProvider, Provider>();
        return services.BuildServiceProvider();
    }

    private static KnowledgeSchemaDefinition Schema() => new KnowledgeSchemaBuilder("snapshot-audit")
        .SetSemanticWeight(KnowledgeSystemFields.Title, 50)
        .SetSemanticWeight(KnowledgeSystemFields.Description, 30)
        .SetSemanticWeight(KnowledgeSystemFields.Tags, 20)
        .Decimal("amount").DateTimeOffset("occurred").Build();

    private static async Task<IReadOnlyList<KnowledgeSearchHit>> SearchEventuallyAsync(ISemanticKnowledgeStore store, KnowledgeSearchQuery query, CancellationToken cancellationToken)
    {
        IReadOnlyList<KnowledgeSearchHit> last = [];
        for (var attempt = 0; attempt < 30; attempt++)
        {
            last = await store.SearchAsync(query, cancellationToken);
            if (last.Count > 0) return last;
            await Task.Delay(100, cancellationToken);
        }
        return last;
    }

    private sealed class Provider : IKnowledgeEmbeddingProvider
    {
        private static readonly EmbeddingIdentity Identity=new(){ModelId="snapshot-test",SourceRevision="v1",EmbeddingSpaceFingerprint="snapshot-test-space",IsNormalized=true};
        public Task<KnowledgeEmbeddingProviderInfo> GetInfoAsync(CancellationToken cancellationToken=default)=>Task.FromResult(new KnowledgeEmbeddingProviderInfo{Provider="test",ModelId=Identity.ModelId,SourceRevision=Identity.SourceRevision,EmbeddingSpaceFingerprint=Identity.EmbeddingSpaceFingerprint,NativeDimensions=4,OutputDimensions=4,IsNormalized=true,SupportsTokenCounting=true,SupportsChunkedDocuments=true});
        public Task<QueryEmbedding> EmbedQueryAsync(string text,CancellationToken cancellationToken=default){var n=Count(text);return Task.FromResult(new QueryEmbedding{Vector=EmbeddingVector.FromFloat32(Vector(text),EmbeddingVectorFormat.Float32),Identity=Identity,SourceTokenCount=n,InputTokenCount=n});}
        public Task<IReadOnlyList<TextEmbedding>> EmbedDocumentAsync(string text,CancellationToken cancellationToken=default){var n=Count(text);IReadOnlyList<TextEmbedding> result=[new TextEmbedding{Vector=EmbeddingVector.FromFloat32(Vector(text),EmbeddingVectorFormat.Int8),Identity=Identity,Source=new EmbeddingSource{DocumentTokenCount=n,CharacterRange=new Utf16TextRange(0,text.Length),TokenRange=new TokenRange(0,n),TokenCount=n,TokenCapacity=n},Chunk=new EmbeddingChunkInfo{Index=0,Count=1,BoundaryKind=ChunkBoundaryKind.WholeDocument,InputTokenCount=n},Text=text}];return Task.FromResult(result);}
        public Task<int?> TryCountTokensAsync(string text,CancellationToken cancellationToken=default)=>Task.FromResult<int?>(Count(text));
        private static int Count(string text)=>Math.Max(1,text.Split(' ',StringSplitOptions.RemoveEmptyEntries).Length);
        private static float[] Vector(string text)=>text.Contains("gamma",StringComparison.OrdinalIgnoreCase)?[0f,1f,0f,0f]:text.Contains("beta",StringComparison.OrdinalIgnoreCase)?[0f,0f,1f,0f]:[1f,0f,0f,0f];
    }
}
