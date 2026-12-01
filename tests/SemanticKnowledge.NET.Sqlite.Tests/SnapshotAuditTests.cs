using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace SemanticKnowledge.Sqlite.Tests;

public sealed class SnapshotAuditTests
{
    [Fact]
    public async Task Snapshot_preserves_local_document_created_during_ingestion_and_its_lexical_rows()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        Guid localId = Guid.Empty;
        async IAsyncEnumerable<ExternalKnowledgeDocumentInput> Incoming()
        {
            yield return Page("external-a", "externalmarker");
            localId = await fixture.Store.UpsertDocumentAsync(new KnowledgeDocumentInput
            {
                KnowledgeBaseId = fixture.Kb.Id, CollectionId = fixture.Collection.Id, SchemaId = fixture.Schema.Id,
                Title = "localmarker"
            }, ct);
            yield return Page("external-b", "secondmarker");
        }
        var result = await fixture.Sync.SyncCollectionSnapshotAsync(fixture.Kb.Id, fixture.Collection.Id, fixture.Schema.Id, "one", Incoming(), cancellationToken: ct);
        Assert.Equal(0, result.Deleted);
        Assert.NotNull(await fixture.Store.GetDocumentAsync(localId, ct));
        var hits = await fixture.Store.SearchAsync(KnowledgeSearchQuery.Create(fixture.Kb.Id, "localmarker").Lexical(KnowledgeSearchField.Title()), ct);
        Assert.Contains(hits, hit => hit.DocumentId == localId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Snapshot_rejects_external_changes_after_begin_without_overwriting_them(bool insertNewDocument)
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        await fixture.Sync.SyncCollectionSnapshotAsync(fixture.Kb.Id, fixture.Collection.Id, fixture.Schema.Id, "published", Pages(Page("a", "oldmarker")), cancellationToken: ct);
        var original = Assert.Single(await fixture.Storage.GetDocumentsAsync(fixture.Kb.Id, ct));
        Guid concurrentId = Guid.Empty;
        async IAsyncEnumerable<ExternalKnowledgeDocumentInput> Incoming()
        {
            yield return Page("a", "oldmarker");
            concurrentId = await fixture.Store.UpsertDocumentAsync(new KnowledgeDocumentInput
            {
                Id = insertNewDocument ? null : original.Id,
                ExternalId = insertNewDocument ? "concurrent" : "a",
                KnowledgeBaseId = fixture.Kb.Id, CollectionId = fixture.Collection.Id, SchemaId = fixture.Schema.Id,
                Title = "concurrentmarker"
            }, ct);
        }
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Sync.SyncCollectionSnapshotAsync(
            fixture.Kb.Id, fixture.Collection.Id, fixture.Schema.Id, "rejected", Incoming(), cancellationToken: ct));
        Assert.Contains("changed after snapshot staging began", error.Message, StringComparison.Ordinal);
        Assert.Equal("concurrentmarker", (await fixture.Store.GetDocumentAsync(concurrentId, ct))!.Title);
        Assert.Contains(await fixture.Store.SearchAsync(KnowledgeSearchQuery.Create(fixture.Kb.Id, "concurrentmarker").Lexical(KnowledgeSearchField.Title()), ct), hit => hit.DocumentId == concurrentId);
        var state = await fixture.Sync.GetCollectionSnapshotStateAsync(fixture.Collection.Id, ct);
        Assert.Equal("published", state!.SourceRevision);
        Assert.Null(state.StagingSnapshotId);
        await using var connection = new SqliteConnection($"Data Source={fixture.Path}");
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sk_collection_snapshot_baseline";
        Assert.Equal(0L, await command.ExecuteScalarAsync(ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Independent_writer_can_delete_or_move_an_external_document_during_staging(bool move)
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var kbId = fixture.Kb.Id;
        var sourceId = fixture.Collection.Id;
        var schemaId = fixture.Schema.Id;
        var destination = await fixture.Store.GetOrCreateCollectionAsync(kbId, "Destination", cancellationToken: ct);
        await fixture.Sync.SyncCollectionSnapshotAsync(kbId, sourceId, schemaId, "first",
            Pages(Page("a", "previousmarker")), cancellationToken: ct);
        var original = Assert.Single(await fixture.Storage.GetDocumentsAsync(kbId, ct));

        var services = new ServiceCollection();
        services.AddSemanticKnowledge(options => options.LexicalOnly = true).UseSqlite(fixture.Path);
        await using var writerProvider = services.BuildServiceProvider();
        var writer = writerProvider.GetRequiredService<ISemanticKnowledgeStore>();
        await writer.InitializeAsync(ct);

        async IAsyncEnumerable<ExternalKnowledgeDocumentInput> Incoming()
        {
            // The synchronizer requests the next item after preparing this staging row.
            yield return Page("a", "stagedmarker");
            if (move)
            {
                await writer.UpsertDocumentAsync(new KnowledgeDocumentInput
                {
                    Id = original.Id,
                    ExternalId = original.ExternalId,
                    KnowledgeBaseId = kbId,
                    CollectionId = destination.Id,
                    SchemaId = schemaId,
                    Title = "movedmarker"
                }, ct);
            }
            else
            {
                await writer.DeleteDocumentAsync(original.Id, ct);
            }
        }

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Sync.SyncCollectionSnapshotAsync(kbId, sourceId, schemaId, "second", Incoming(), cancellationToken: ct));
        Assert.Contains("changed after snapshot staging began", error.Message, StringComparison.Ordinal);

        var state = await fixture.Sync.GetCollectionSnapshotStateAsync(sourceId, ct);
        Assert.Equal("first", state!.SourceRevision);
        Assert.Null(state.StagingSnapshotId);
        var current = await fixture.Store.GetDocumentAsync(original.Id, ct);
        if (move)
        {
            Assert.NotNull(current);
            Assert.Equal(destination.Id, current.CollectionId);
            var hits = await fixture.Store.SearchAsync(KnowledgeSearchQuery.Create(kbId, "movedmarker").Lexical(), ct);
            Assert.Equal(original.Id, Assert.Single(hits).DocumentId);
        }
        else
        {
            Assert.Null(current);
        }

        foreach (var marker in new[] { "previousmarker", "stagedmarker" })
            Assert.Empty(await fixture.Store.SearchAsync(KnowledgeSearchQuery.Create(kbId, marker).Lexical(), ct));
    }

    [Fact]
    public async Task Snapshot_publication_spans_multiple_payload_pages_and_preserves_exact_values()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var amount = 1234567890.123456789m;
        var instant = new DateTimeOffset(2026, 11, 30, 10, 0, 0, TimeSpan.FromHours(-5));
        async IAsyncEnumerable<ExternalKnowledgeDocumentInput> Incoming()
        {
            for (var index = 0; index < 260; index++)
            {
                yield return new ExternalKnowledgeDocumentInput
                {
                    ExternalId = "page-" + index, Title = "marker " + index,
                    Values = new Dictionary<string, KnowledgeValue>
                    {
                        ["amount"] = KnowledgeValue.From(amount),
                        ["occurred"] = KnowledgeValue.From(instant)
                    }
                };
                await Task.Yield();
            }
        }
        var result = await fixture.Sync.SyncCollectionSnapshotAsync(fixture.Kb.Id, fixture.Collection.Id, fixture.Schema.Id, "many", Incoming(), cancellationToken: ct);
        Assert.Equal(260, result.Inserted);
        var documents = await fixture.Storage.GetDocumentsAsync(fixture.Kb.Id, ct);
        Assert.Equal(260, documents.Count);
        Assert.All(documents, document =>
        {
            Assert.Equal(amount, document.Values["amount"].Decimal);
            Assert.Equal(instant, document.Values["occurred"].DateTimeOffset);
        });
    }

    [Fact]
    public async Task Replaced_staging_handle_cannot_add_lexical_rows_to_new_snapshot()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var snapshots = fixture.Provider.GetRequiredService<IKnowledgeCollectionSnapshotProvider>();
        var old = await snapshots.BeginCollectionSnapshotAsync(fixture.Kb.Id, fixture.Collection.Id, fixture.Schema.Id, "retry", ct);
        var current = await snapshots.BeginCollectionSnapshotAsync(fixture.Kb.Id, fixture.Collection.Id, fixture.Schema.Id, "retry", ct);
        var prepared = new KnowledgePreparedSnapshotDocument
        {
            Document = new KnowledgeDocumentRecord { Id = Guid.NewGuid(), ExternalId = "stale", KnowledgeBaseId = fixture.Kb.Id,
                CollectionId = fixture.Collection.Id, SchemaId = fixture.Schema.Id, Title = "stalemarker" }
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => snapshots.StageCollectionSnapshotDocumentAsync(old, prepared, ct));
        await snapshots.PublishCollectionSnapshotAsync(current, ct);
        Assert.Empty(await fixture.Storage.GetDocumentsAsync(fixture.Kb.Id, ct));
    }

    [Fact]
    public async Task Explicit_snapshot_document_id_cannot_replace_a_live_local_document()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var localId = await fixture.Store.UpsertDocumentAsync(new KnowledgeDocumentInput
        {
            KnowledgeBaseId = fixture.Kb.Id, CollectionId = fixture.Collection.Id, SchemaId = fixture.Schema.Id,
            Title = "localcollisionmarker"
        }, ct);
        var snapshots = fixture.Provider.GetRequiredService<IKnowledgeCollectionSnapshotProvider>();
        var snapshot = await snapshots.BeginCollectionSnapshotAsync(fixture.Kb.Id, fixture.Collection.Id, fixture.Schema.Id, "collision", ct);
        await snapshots.StageCollectionSnapshotDocumentAsync(snapshot, new KnowledgePreparedSnapshotDocument
        {
            Document = new KnowledgeDocumentRecord
            {
                Id = localId, ExternalId = "external-collision", KnowledgeBaseId = fixture.Kb.Id,
                CollectionId = fixture.Collection.Id, SchemaId = fixture.Schema.Id, Title = "unexpectedreplacement"
            }
        }, ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => snapshots.PublishCollectionSnapshotAsync(snapshot, ct));
        Assert.Equal("localcollisionmarker", (await fixture.Store.GetDocumentAsync(localId, ct))!.Title);
        Assert.Contains(await fixture.Store.SearchAsync(KnowledgeSearchQuery.Create(fixture.Kb.Id, "localcollisionmarker").Lexical(KnowledgeSearchField.Title()), ct),
            hit => hit.DocumentId == localId);
        await snapshots.AbortCollectionSnapshotAsync(snapshot, ct);
    }

    [Fact]
    public async Task Concurrent_snapshots_cannot_claim_the_same_new_document_id_in_different_collections()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await Fixture.CreateAsync();
        var root = fixture.Provider;
        var store = fixture.Store;
        var kb = fixture.Kb;
        var schema = fixture.Schema;
        var firstCollection = fixture.Collection;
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
        var winner = Assert.Single(results, result => result.Failure is null).Snapshot;
        var loser = Assert.Single(results, result => result.Failure is not null).Snapshot;
        var document = await store.GetDocumentAsync(sharedId, ct);
        Assert.Equal(winner.CollectionId, document!.CollectionId);
        Assert.Equal(winner.SourceRevision, document.Title);
        await snapshots.AbortCollectionSnapshotAsync(loser, ct);
        Assert.Null((await snapshots.GetCollectionSnapshotStateAsync(loser.CollectionId, ct))!.ActiveSnapshotId);
    }

    private static ExternalKnowledgeDocumentInput Page(string id, string title) => new() { ExternalId = id, Title = title };
    private static async IAsyncEnumerable<ExternalKnowledgeDocumentInput> Pages(params ExternalKnowledgeDocumentInput[] pages)
    {
        foreach (var page in pages) { yield return page; await Task.Yield(); }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public required string Path { get; init; }
        public required ServiceProvider Provider { get; init; }
        public required ISemanticKnowledgeStore Store { get; init; }
        public required IKnowledgeStorageProvider Storage { get; init; }
        public required IKnowledgeSynchronizationService Sync { get; init; }
        public required KnowledgeBaseRecord Kb { get; init; }
        public required KnowledgeCollectionRecord Collection { get; init; }
        public required KnowledgeSchemaDefinition Schema { get; init; }
        public static async Task<Fixture> CreateAsync()
        {
            var ct = TestContext.Current.CancellationToken;
            var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"snapshot-audit-{Guid.NewGuid():N}.db");
            var services = new ServiceCollection();
            services.AddSemanticKnowledge(options => options.LexicalOnly = true).UseSqlite(path);
            var provider = services.BuildServiceProvider();
            var store = provider.GetRequiredService<ISemanticKnowledgeStore>();
            await store.InitializeAsync(ct);
            var kb = await store.GetOrCreateKnowledgeBaseAsync("Snapshot Audit", cancellationToken: ct);
            var schema = new KnowledgeSchemaBuilder("snapshot-audit")
                .SetSemanticWeight(KnowledgeSystemFields.Title, 50)
                .SetSemanticWeight(KnowledgeSystemFields.Description, 30)
                .SetSemanticWeight(KnowledgeSystemFields.Tags, 20)
                .Decimal("amount").DateTimeOffset("occurred").Build();
            await store.EnsureSchemaAsync(schema, ct);
            var collection = await store.GetOrCreateCollectionAsync(kb.Id, "Pages", defaultSchemaId: schema.Id, cancellationToken: ct);
            return new Fixture { Path = path, Provider = provider, Store = store, Storage = provider.GetRequiredService<IKnowledgeStorageProvider>(),
                Sync = provider.GetRequiredService<IKnowledgeSynchronizationService>(), Kb = kb, Collection = collection, Schema = schema };
        }
        public async ValueTask DisposeAsync()
        {
            await Provider.DisposeAsync();
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(Path + suffix);
        }
    }
}
