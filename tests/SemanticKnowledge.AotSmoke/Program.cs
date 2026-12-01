using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using SemanticKnowledge;
using SemanticKnowledge.Sqlite;

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
var ct = timeout.Token;
var path = Path.Combine(Path.GetTempPath(), $"semantic-knowledge-aot-{Guid.NewGuid():N}.db");
try
{
    var services = new ServiceCollection();
    services.AddSemanticKnowledge(options => options.LexicalOnly = true).UseSqlite(path);
    await using var provider = services.BuildServiceProvider();
    var store = provider.GetRequiredService<ISemanticKnowledgeStore>();
    var sync = provider.GetRequiredService<IKnowledgeSynchronizationService>();
    var kb = await store.GetOrCreateKnowledgeBaseAsync("AOT fixture", cancellationToken: ct);
    var collection = await store.GetOrCreateCollectionAsync(kb.Id, "Documents", cancellationToken: ct);
    var schema = new KnowledgeSchemaBuilder("aot-document")
        .SetSemanticWeight(KnowledgeSystemFields.Title, 30)
        .SetSemanticWeight(KnowledgeSystemFields.Description, 20)
        .SetSemanticWeight(KnowledgeSystemFields.Tags, 20)
        .Text(KnowledgeSystemFields.Body, 30, SemanticMode.Chunked)
        .Decimal("amount").Build();
    await store.EnsureSchemaAsync(schema, ct);
    var local = await store.UpsertDocumentAsync(new KnowledgeDocumentInput
    {
        KnowledgeBaseId = kb.Id, CollectionId = collection.Id, SchemaId = schema.Id,
        Title = "Local AOT document", Tags = ["native"],
        Values = new Dictionary<string, KnowledgeValue>
        {
            ["amount"] = KnowledgeValue.From(decimal.MaxValue),
            [KnowledgeSystemFields.Body] = KnowledgeValue.From("local surviving payload")
        }
    }, ct);
    var loaded = await store.GetDocumentAsync(local, ct);
    Require(loaded?.Values["amount"].Decimal == decimal.MaxValue, "Exact decimal roundtrip");
    var source = new ExternalKnowledgeDocumentInput
    {
        ExternalId = "source-1", Title = "Snapshot needle",
        Values = new Dictionary<string, KnowledgeValue>
        {
            ["amount"] = KnowledgeValue.From(decimal.MinValue),
            [KnowledgeSystemFields.Body] = KnowledgeValue.From("published external content")
        }
    };
    var result = await sync.SyncCollectionSnapshotAsync(kb.Id, collection.Id, schema.Id, "aot-revision", Stream(source), cancellationToken: ct);
    Require(result.Inserted == 1, "Snapshot insertion");
    Require(await store.GetDocumentAsync(local, ct) is not null, "Local document survives publication");
    var hits = await store.SearchAsync(KnowledgeSearchQuery.Create(kb.Id, "needle").Lexical(), ct);
    Require(hits.Count == 1, "Lexical snapshot search");
    var external = await store.GetDocumentAsync(hits[0].DocumentId, ct);
    Require(external?.Values["amount"].Decimal == decimal.MinValue, "Snapshot exact decimal");
    await store.DeleteDocumentAsync(external!.Id, ct);
    Require((await store.SearchAsync(KnowledgeSearchQuery.Create(kb.Id, "needle").Lexical(), ct)).Count == 0, "Atomic deletion");
    await store.ResetAsync(ct);
    Require(await store.GetDocumentAsync(local, ct) is null, "Complete reset");
    Console.WriteLine("Native AOT lifecycle passed: write/read, decimals, snapshot, lexical search, delete, reset.");
    return 0;
}
finally
{
    SqliteConnection.ClearAllPools();
    foreach (var suffix in new[] { "", "-wal", "-shm" })
        try { File.Delete(path + suffix); } catch (IOException) { }
}

static void Require(bool passed, string operation)
{
    if (!passed) throw new InvalidOperationException($"Native AOT smoke failed: {operation}.");
}

static async IAsyncEnumerable<ExternalKnowledgeDocumentInput> Stream(ExternalKnowledgeDocumentInput input)
{
    yield return input;
    await Task.CompletedTask;
}
