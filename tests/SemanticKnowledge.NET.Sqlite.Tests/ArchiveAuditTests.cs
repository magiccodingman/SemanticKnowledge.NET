using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace SemanticKnowledge.Sqlite.Tests;

public sealed class ArchiveAuditTests
{
    [Theory]
    [InlineData("document-count")]
    [InlineData("schema-count")]
    [InlineData("collection-count")]
    [InlineData("duplicate-document")]
    [InlineData("wrong-type")]
    [InlineData("missing-collection")]
    [InlineData("collection-cycle")]
    [InlineData("truncated-json")]
    [InlineData("missing-required-value")]
    public async Task Structural_archive_errors_are_rejected_before_imported_canonical_writes(string corruption)
    {
        var ct = TestContext.Current.CancellationToken;
        var sourcePath = Path.Combine(Path.GetTempPath(), $"archive-audit-source-{Guid.NewGuid():N}.db");
        var targetPath = Path.Combine(Path.GetTempPath(), $"archive-audit-target-{Guid.NewGuid():N}.db");
        try
        {
            await using var source = Build(sourcePath);
            var store = source.GetRequiredService<ISemanticKnowledgeStore>();
            var kb = await store.GetOrCreateKnowledgeBaseAsync("Portable", cancellationToken: ct);
            var schema = new KnowledgeSchemaBuilder("archive-audit")
                .SetSemanticWeight(KnowledgeSystemFields.Title, 50)
                .SetSemanticWeight(KnowledgeSystemFields.Description, 30)
                .SetSemanticWeight(KnowledgeSystemFields.Tags, 20)
                .Int64("revision", required: true).Build();
            await store.EnsureSchemaAsync(schema, ct);
            var collection = await store.GetOrCreateCollectionAsync(kb.Id, "Pages", defaultSchemaId: schema.Id, cancellationToken: ct);
            await store.UpsertDocumentAsync(new KnowledgeDocumentInput
            {
                KnowledgeBaseId = kb.Id, CollectionId = collection.Id, SchemaId = schema.Id, Title = "Valid document",
                Values = new Dictionary<string, KnowledgeValue> { ["revision"] = KnowledgeValue.From(1L) }
            }, ct);
            using var valid = new MemoryStream();
            await source.GetRequiredService<IKnowledgeArchiveService>().ExportKnowledgeBaseAsync(kb.Id, valid, ct);
            using var broken = Corrupt(valid.ToArray(), corruption);

            await using var target = Build(targetPath);
            var targetStore = target.GetRequiredService<ISemanticKnowledgeStore>();
            await targetStore.InitializeAsync(ct);
            await Assert.ThrowsAsync<InvalidDataException>(() => target.GetRequiredService<IKnowledgeArchiveService>().ImportAsync(broken, ct));
            Assert.Null(await target.GetRequiredService<IKnowledgeArchiveStorage>().GetKnowledgeBaseAsync(kb.Id, ct));
            Assert.Empty(await target.GetRequiredService<IKnowledgeStorageProvider>().GetDocumentsAsync(kb.Id, ct));
            Assert.Empty(await target.GetRequiredService<IKnowledgeStorageProvider>().GetCollectionsAsync(kb.Id, ct));

            // A successful retry still imports the untouched valid source with stable IDs.
            valid.Position = 0;
            var imported = await target.GetRequiredService<IKnowledgeArchiveService>().ImportAsync(valid, ct);
            Assert.Equal(1, imported.DocumentCount);
            Assert.Single(await target.GetRequiredService<IKnowledgeStorageProvider>().GetDocumentsAsync(kb.Id, ct));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var path in new[] { sourcePath, targetPath })
                foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix);
        }
    }

    private static ServiceProvider Build(string path)
    {
        var services = new ServiceCollection();
        services.AddSemanticKnowledge(options => options.LexicalOnly = true).UseSqlite(path);
        return services.BuildServiceProvider();
    }

    private static MemoryStream Corrupt(byte[] bytes, string corruption)
    {
        using var input = new MemoryStream(bytes);
        using var source = new ZipArchive(input, ZipArchiveMode.Read);
        var result = new MemoryStream();
        using (var target = new ZipArchive(result, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var entry in source.Entries)
            {
                using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
                var text = reader.ReadToEnd();
                if (entry.FullName == "manifest.json")
                {
                    var manifest = JsonNode.Parse(text)!;
                    if (corruption == "document-count") manifest["documentCount"] = 2;
                    if (corruption == "schema-count") manifest["schemaCount"] = 2;
                    if (corruption == "collection-count") manifest["collectionCount"] = 2;
                    if (corruption == "duplicate-document") manifest["documentCount"] = 2;
                    text = manifest.ToJsonString();
                }
                if (entry.FullName == "collections.json" && corruption == "collection-cycle")
                {
                    var collections = JsonNode.Parse(text)!;
                    collections[0]!["parentCollectionId"] = collections[0]!["id"]!.GetValue<string>();
                    text = collections.ToJsonString();
                }
                if (entry.FullName == "documents.jsonl")
                {
                    var document = JsonNode.Parse(text)!;
                    if (corruption == "wrong-type") document["values"]![0]!["type"] = (int)KnowledgeFieldType.Text;
                    if (corruption == "missing-collection") document["collectionId"] = Guid.NewGuid().ToString();
                    if (corruption == "missing-required-value") document["values"] = new JsonArray();
                    text = document.ToJsonString() + "\n";
                    if (corruption == "duplicate-document") text += text;
                    if (corruption == "truncated-json") text += "{ broken";
                }
                using var writer = new StreamWriter(target.CreateEntry(entry.FullName).Open(), new UTF8Encoding(false));
                writer.Write(text);
            }
        }
        result.Position = 0;
        return result;
    }
}
