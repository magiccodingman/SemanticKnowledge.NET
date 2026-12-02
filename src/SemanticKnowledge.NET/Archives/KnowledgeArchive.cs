using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace SemanticKnowledge;

/// <summary>Provider SPI used by the logical archive/catalog services for canonical records and streaming document IDs.</summary>
public interface IKnowledgeArchiveStorage
{
    Task<KnowledgeBaseRecord?> GetKnowledgeBaseAsync(Guid knowledgeBaseId, CancellationToken cancellationToken = default);
    Task UpsertKnowledgeBaseAsync(KnowledgeBaseRecord knowledgeBase, CancellationToken cancellationToken = default);
    Task UpsertCollectionAsync(KnowledgeCollectionRecord collection, CancellationToken cancellationToken = default);
    IAsyncEnumerable<Guid> StreamDocumentIdsAsync(Guid knowledgeBaseId, CancellationToken cancellationToken = default);
}

public interface IKnowledgeArchiveService
{
    Task<KnowledgeArchiveExportResult> ExportKnowledgeBaseAsync(Guid knowledgeBaseId, Stream destination, CancellationToken cancellationToken = default);
    /// <summary>
    /// Validates and stages the complete archive before applying canonical records.
    /// Application is an idempotent merge, not an all-or-nothing database transaction:
    /// cancellation, model failures, or destination write failures can leave earlier records applied.
    /// Retrying the same validated archive resumes by upserting its stable IDs.
    /// </summary>
    Task<KnowledgeArchiveImportResult> ImportAsync(Stream source, CancellationToken cancellationToken = default);
}

internal sealed class KnowledgeArchiveService(
    SemanticKnowledgeOptions options,
    ISemanticKnowledgeStore store,
    IKnowledgeStorageProvider storage,
    IKnowledgeArchiveStorage archiveStorage,
    IKnowledgeCatalog catalog,
    IKnowledgeEmbeddingProvider embeddings) : IKnowledgeArchiveService
{
    private const int FormatVersion = 1;

    public async Task<KnowledgeArchiveExportResult> ExportKnowledgeBaseAsync(Guid knowledgeBaseId, Stream destination, CancellationToken cancellationToken = default)
    {
        if (knowledgeBaseId == Guid.Empty) throw new ArgumentException("KnowledgeBase ID cannot be empty.", nameof(knowledgeBaseId));
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite) throw new ArgumentException("Destination stream must be writable.", nameof(destination));

        var capabilities = await store.InitializeAsync(cancellationToken).ConfigureAwait(false);
        var knowledgeBase = await archiveStorage.GetKnowledgeBaseAsync(knowledgeBaseId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"KnowledgeBase {knowledgeBaseId} was not found.");
        var collections = await storage.GetCollectionsAsync(knowledgeBaseId, cancellationToken).ConfigureAwait(false);
        var schemaIds = new HashSet<Guid>(collections.Where(collection => collection.DefaultSchemaId.HasValue).Select(collection => collection.DefaultSchemaId!.Value));
        var profile = options.LexicalOnly ? null : await embeddings.GetInfoAsync(cancellationToken).ConfigureAwait(false);
        var documentCount = 0;

        using var zip = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true);
        await WriteJsonEntryAsync(zip, "knowledge-base.json", ArchiveKnowledgeBase.From(knowledgeBase), KnowledgeArchiveJsonContext.Default.ArchiveKnowledgeBase, cancellationToken).ConfigureAwait(false);
        await WriteJsonEntryAsync(zip, "collections.json", collections.Select(ArchiveCollection.From).ToArray(), KnowledgeArchiveJsonContext.Default.ArchiveCollectionArray, cancellationToken).ConfigureAwait(false);
        // Optional informational metadata, never required to import canonical records.
        if (profile is not null)
            await WriteJsonEntryAsync(zip, "embedding-profile.json", new ArchiveEmbeddingProfile(profile.Provider, profile.ModelId, profile.SourceRevision, profile.EmbeddingSpaceFingerprint, profile.NativeDimensions, profile.OutputDimensions), KnowledgeArchiveJsonContext.Default.ArchiveEmbeddingProfile, cancellationToken).ConfigureAwait(false);

        var documentsEntry = zip.CreateEntry("documents.jsonl", CompressionLevel.Optimal);
        await using (var documentsStream = documentsEntry.Open())
        {
            await foreach (var documentId in archiveStorage.StreamDocumentIdsAsync(knowledgeBaseId, cancellationToken).WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                var document = await storage.GetDocumentAsync(documentId, cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException($"Document {documentId} disappeared while the archive was being exported.");
                schemaIds.Add(document.SchemaId);
                var payload = JsonSerializer.SerializeToUtf8Bytes(ArchiveDocument.From(document), KnowledgeArchiveJsonContext.Default.ArchiveDocument);
                await documentsStream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
                await documentsStream.WriteAsync("\n"u8.ToArray(), cancellationToken).ConfigureAwait(false);
                documentCount++;
            }
        }

        var schemas = new List<ArchiveSchema>(schemaIds.Count);
        foreach (var schemaId in schemaIds.Order())
        {
            var schema = await storage.GetSchemaAsync(schemaId, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Archive source references missing schema {schemaId}.");
            schemas.Add(ArchiveSchema.From(schema));
        }
        await WriteJsonEntryAsync(zip, "schemas.json", schemas.ToArray(), KnowledgeArchiveJsonContext.Default.ArchiveSchemaArray, cancellationToken).ConfigureAwait(false);

        var manifest = new KnowledgeArchiveManifest(
            FormatVersion,
            DateTimeOffset.UtcNow,
            options.DatabaseVersion,
            capabilities.Provider,
            knowledgeBaseId,
            schemas.Count,
            collections.Count,
            documentCount,
            EmbeddingsIncluded: false);
        await WriteJsonEntryAsync(zip, "manifest.json", manifest, KnowledgeArchiveJsonContext.Default.KnowledgeArchiveManifest, cancellationToken).ConfigureAwait(false);
        return new KnowledgeArchiveExportResult(knowledgeBaseId, schemas.Count, collections.Count, documentCount);
    }

    public async Task<KnowledgeArchiveImportResult> ImportAsync(Stream source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.CanRead) throw new ArgumentException("Source stream must be readable.", nameof(source));
        using var zip = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.GroupBy(entry => entry.FullName, StringComparer.Ordinal).Any(group => group.Count() != 1))
            throw new InvalidDataException("Archive contains duplicate entry names.");

        var manifest = await ReadJsonEntryAsync(zip, "manifest.json", KnowledgeArchiveJsonContext.Default.KnowledgeArchiveManifest, cancellationToken).ConfigureAwait(false);
        if (manifest.FormatVersion != FormatVersion)
            throw new InvalidDataException($"Unsupported SemanticKnowledge archive format {manifest.FormatVersion}. This version supports format {FormatVersion}.");
        if (manifest.LogicalDatabaseVersion != options.DatabaseVersion)
            throw new InvalidDataException($"Archive logical database version is {manifest.LogicalDatabaseVersion}, but this store is configured for {options.DatabaseVersion}. Import into a store configured for the archive version first, then reopen it with the registered logical migrations.");
        if (manifest.EmbeddingsIncluded)
            throw new InvalidDataException("Archive format v1 imports canonical data only; embedded vector payloads are not accepted.");
        if (manifest.KnowledgeBaseId == Guid.Empty || manifest.SchemaCount < 0 || manifest.CollectionCount < 0 || manifest.DocumentCount < 0)
            throw new InvalidDataException("Archive manifest contains an empty KnowledgeBase ID or a negative count.");

        var knowledgeBase = await ReadJsonEntryAsync(zip, "knowledge-base.json", KnowledgeArchiveJsonContext.Default.ArchiveKnowledgeBase, cancellationToken).ConfigureAwait(false);
        var schemas = await ReadJsonEntryAsync(zip, "schemas.json", KnowledgeArchiveJsonContext.Default.ArchiveSchemaArray, cancellationToken).ConfigureAwait(false);
        var collections = await ReadJsonEntryAsync(zip, "collections.json", KnowledgeArchiveJsonContext.Default.ArchiveCollectionArray, cancellationToken).ConfigureAwait(false);
        if (knowledgeBase.Id != manifest.KnowledgeBaseId || string.IsNullOrWhiteSpace(knowledgeBase.Title) || knowledgeBase.Description is null || knowledgeBase.Tags is null || knowledgeBase.Tags.Any(tag => tag is null))
            throw new InvalidDataException("Archive KnowledgeBase identity or metadata is invalid.");
        if (schemas.Length != manifest.SchemaCount || collections.Length != manifest.CollectionCount)
            throw new InvalidDataException("Archive schema or Collection counts do not match the manifest.");

        var schemaMap = ValidateArchiveSchemas(schemas);
        var collectionMap = ValidateArchiveCollections(collections, manifest.KnowledgeBaseId, schemaMap);

        // Spool only validated JSONL. This bounds memory and ensures the applied bytes are exactly
        // those checked even if the caller's input stream is backed by a concurrently modified file.
        var temporaryPath = Path.Combine(Path.GetTempPath(), $"semantic-knowledge-import-{Guid.NewGuid():N}.jsonl");
        await using var validated = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            64 * 1024, FileOptions.Asynchronous | FileOptions.DeleteOnClose | FileOptions.SequentialScan);
        var ids = new HashSet<Guid>();
        var externalIds = new HashSet<(Guid CollectionId, string ExternalId)>();
        var documentCount = 0;
        var documentsEntry = zip.GetEntry("documents.jsonl") ?? throw new InvalidDataException("Archive is missing documents.jsonl.");
        await using (var documentsStream = documentsEntry.Open())
        using (var reader = new StreamReader(documentsStream, Encoding.UTF8, true, 16 * 1024, leaveOpen: false))
        await using (var writer = new StreamWriter(validated, new UTF8Encoding(false), 16 * 1024, leaveOpen: true))
        {
            while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                ArchiveDocument document;
                try
                {
                    document = JsonSerializer.Deserialize(line, KnowledgeArchiveJsonContext.Default.ArchiveDocument)
                        ?? throw new InvalidDataException($"documents.jsonl record {documentCount + 1} is null.");
                }
                catch (JsonException exception)
                {
                    throw new InvalidDataException($"documents.jsonl record {documentCount + 1} is invalid JSON.", exception);
                }
                ValidateArchiveDocument(document, manifest.KnowledgeBaseId, schemaMap, collectionMap);
                if (!ids.Add(document.Id)) throw new InvalidDataException($"Document ID {document.Id} is duplicated.");
                if (!string.IsNullOrWhiteSpace(document.ExternalId) && !externalIds.Add((document.CollectionId, document.ExternalId)))
                    throw new InvalidDataException($"ExternalId '{document.ExternalId}' is duplicated in Collection {document.CollectionId}.");
                await writer.WriteLineAsync(JsonSerializer.Serialize(document, KnowledgeArchiveJsonContext.Default.ArchiveDocument).AsMemory(), cancellationToken).ConfigureAwait(false);
                documentCount++;
            }
            await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        if (documentCount != manifest.DocumentCount)
            throw new InvalidDataException($"Archive manifest declares {manifest.DocumentCount} documents but contains {documentCount}.");

        // No imported canonical record has been written before complete structural validation.
        await store.InitializeAsync(cancellationToken).ConfigureAwait(false);
        var existingCollections = await storage.GetCollectionsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        foreach (var collection in collections)
            if (existingCollections.Any(existing => existing.Id == collection.Id && existing.KnowledgeBaseId != manifest.KnowledgeBaseId))
                throw new InvalidDataException($"Collection {collection.Id} already belongs to another KnowledgeBase.");
        var mergedParents = existingCollections.Where(item => item.KnowledgeBaseId == manifest.KnowledgeBaseId)
            .ToDictionary(item => item.Id, item => item.ParentCollectionId);
        foreach (var collection in collections) mergedParents[collection.Id] = collection.ParentCollectionId;
        ValidateParentGraph(mergedParents);

        validated.Position = 0;
        using (var reader = new StreamReader(validated, Encoding.UTF8, false, 16 * 1024, leaveOpen: true))
        {
            while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                var document = JsonSerializer.Deserialize(line, KnowledgeArchiveJsonContext.Default.ArchiveDocument)!;
                var existing = await storage.GetDocumentAsync(document.Id, cancellationToken).ConfigureAwait(false);
                if (existing is not null && existing.KnowledgeBaseId != manifest.KnowledgeBaseId)
                    throw new InvalidDataException($"Document {document.Id} already belongs to another KnowledgeBase.");
            }
        }

        // Operational failures during this merge can leave an applied prefix. Stable IDs make retry safe.
        await archiveStorage.UpsertKnowledgeBaseAsync(knowledgeBase.ToRecord(), cancellationToken).ConfigureAwait(false);
        foreach (var schema in schemas)
            await store.EnsureSchemaAsync(schemaMap[schema.Id], cancellationToken).ConfigureAwait(false);
        await ImportCollectionsAsync(collections, manifest.KnowledgeBaseId, cancellationToken).ConfigureAwait(false);
        validated.Position = 0;
        using (var reader = new StreamReader(validated, Encoding.UTF8, false, 16 * 1024, leaveOpen: true))
        {
            while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                var document = JsonSerializer.Deserialize(line, KnowledgeArchiveJsonContext.Default.ArchiveDocument)!;
                await store.UpsertDocumentAsync(document.ToInput(), cancellationToken).ConfigureAwait(false);
            }
        }
        return new KnowledgeArchiveImportResult(manifest.KnowledgeBaseId, schemas.Length, collections.Length, documentCount);
    }


    private static Dictionary<Guid, KnowledgeSchemaDefinition> ValidateArchiveSchemas(ArchiveSchema[] schemas)
    {
        var result = new Dictionary<Guid, KnowledgeSchemaDefinition>();
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fieldIds = new HashSet<Guid>();
        foreach (var archived in schemas)
        {
            if (archived is null || archived.DisplayName is null || archived.Fields is null || archived.Fields.Any(field => field is null || field.DisplayName is null))
                throw new InvalidDataException("Archive schema or schema fields are null.");
            KnowledgeSchemaDefinition schema;
            try
            {
                schema = archived.ToDefinition();
                schema.Validate();
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
            {
                throw new InvalidDataException($"Archive schema '{archived.Key}' is invalid.", exception);
            }
            if (!result.TryAdd(schema.Id, schema) || !keys.Add(schema.Key))
                throw new InvalidDataException("Archive schema IDs and keys must be unique.");
            foreach (var field in schema.Fields)
            {
                if (string.IsNullOrWhiteSpace(field.Key) || !Enum.IsDefined(field.Type) || !Enum.IsDefined(field.SemanticMode) || !fieldIds.Add(field.Id))
                    throw new InvalidDataException($"Archive field '{field.Key}' has an invalid type, mode, key, or duplicate ID.");
            }
        }
        return result;
    }

    private static Dictionary<Guid, ArchiveCollection> ValidateArchiveCollections(ArchiveCollection[] collections, Guid knowledgeBaseId, IReadOnlyDictionary<Guid, KnowledgeSchemaDefinition> schemas)
    {
        var result = new Dictionary<Guid, ArchiveCollection>();
        var externalIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var collection in collections)
        {
            if (collection is null || collection.Id == Guid.Empty || collection.KnowledgeBaseId != knowledgeBaseId ||
                string.IsNullOrWhiteSpace(collection.Title) || collection.Description is null || collection.Tags is null || collection.Tags.Any(tag => tag is null))
                throw new InvalidDataException("Archive Collection identity or metadata is invalid.");
            if (!result.TryAdd(collection.Id, collection))
                throw new InvalidDataException($"Collection ID {collection.Id} is duplicated.");
            if (collection.DefaultSchemaId is { } schemaId && !schemas.ContainsKey(schemaId))
                throw new InvalidDataException($"Collection {collection.Id} references missing schema {schemaId}.");
            if (!string.IsNullOrWhiteSpace(collection.ExternalId) && !externalIds.Add(collection.ExternalId))
                throw new InvalidDataException($"Collection ExternalId '{collection.ExternalId}' is duplicated.");
        }
        ValidateParentGraph(result.ToDictionary(pair => pair.Key, pair => pair.Value.ParentCollectionId));
        return result;
    }

    private static void ValidateParentGraph(IReadOnlyDictionary<Guid, Guid?> parents)
    {
        var completed = new HashSet<Guid>();
        foreach (var id in parents.Keys)
        {
            var path = new HashSet<Guid>();
            Guid? current = id;
            while (current is { } node && !completed.Contains(node))
            {
                if (!parents.TryGetValue(node, out var parent))
                    throw new InvalidDataException("Collection hierarchy has a missing or foreign KnowledgeBase parent.");
                if (!path.Add(node)) throw new InvalidDataException("Collection hierarchy contains a cycle.");
                current = parent;
            }
            completed.UnionWith(path);
        }
    }

    private static void ValidateArchiveDocument(ArchiveDocument document, Guid knowledgeBaseId,
        IReadOnlyDictionary<Guid, KnowledgeSchemaDefinition> schemas, IReadOnlyDictionary<Guid, ArchiveCollection> collections)
    {
        if (document.Id == Guid.Empty || document.KnowledgeBaseId != knowledgeBaseId || !collections.ContainsKey(document.CollectionId) ||
            !schemas.TryGetValue(document.SchemaId, out var schema) || string.IsNullOrWhiteSpace(document.Title) ||
            document.Description is null || document.Tags is null || document.Tags.Any(tag => tag is null) || document.Values is null)
            throw new InvalidDataException($"Document {document.Id} has invalid identity, metadata, Collection, or schema.");
        var values = new Dictionary<string, KnowledgeValue>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in document.Values)
        {
            if (value is null || string.IsNullOrWhiteSpace(value.Key))
                throw new InvalidDataException($"Document {document.Id} has a null value or empty field key.");
            var field = schema.Fields.SingleOrDefault(field => string.Equals(field.Key, value.Key.Trim(), StringComparison.OrdinalIgnoreCase));
            if (field is null || field.Type != value.Type)
                throw new InvalidDataException($"Document {document.Id} field '{value.Key}' is unknown or has the wrong type.");
            if ((value.Type != KnowledgeFieldType.Text && value.Text is not null) ||
                (value.Type != KnowledgeFieldType.Int64 && value.Int64 is not null) ||
                (value.Type != KnowledgeFieldType.Decimal && value.Decimal is not null) ||
                (value.Type != KnowledgeFieldType.Boolean && value.Boolean is not null) ||
                (value.Type != KnowledgeFieldType.DateTimeOffset && value.DateTimeOffset is not null) ||
                (value.Type != KnowledgeFieldType.Guid && value.Guid is not null))
                throw new InvalidDataException($"Document {document.Id} field '{value.Key}' contains data for a different type.");
            if (!values.TryAdd(value.Key.Trim(), value.ToKnowledgeValue()))
                throw new InvalidDataException($"Document {document.Id} field '{value.Key}' is duplicated.");
        }
        foreach (var field in schema.Fields.Where(field => field.Required && !field.System))
            if (!values.ContainsKey(field.Key)) throw new InvalidDataException($"Document {document.Id} is missing required field '{field.Key}'.");
    }

    private async Task ImportCollectionsAsync(ArchiveCollection[] collections, Guid knowledgeBaseId, CancellationToken cancellationToken)
    {
        var remaining = collections.ToDictionary(collection => collection.Id);
        var imported = new HashSet<Guid>();
        while (remaining.Count > 0)
        {
            var ready = remaining.Values
                .Where(collection => collection.KnowledgeBaseId == knowledgeBaseId && (collection.ParentCollectionId is null || imported.Contains(collection.ParentCollectionId.Value)))
                .OrderBy(collection => collection.ParentCollectionId.HasValue)
                .ThenBy(collection => collection.Title, StringComparer.Ordinal)
                .ToArray();
            if (ready.Length == 0)
                throw new InvalidDataException("Collection hierarchy contains a cycle, a missing parent, or a Collection from another KnowledgeBase.");

            foreach (var archivedCollection in ready)
            {
                var collection = archivedCollection.ToRecord();
                await catalog.UpsertCollectionAsync(collection, cancellationToken).ConfigureAwait(false);
                remaining.Remove(collection.Id);
                imported.Add(collection.Id);
            }
        }
    }

    private static async Task WriteJsonEntryAsync<T>(ZipArchive zip, string name, T value, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        await using var stream = entry.Open();
        await JsonSerializer.SerializeAsync(stream, value, typeInfo, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<T> ReadJsonEntryAsync<T>(ZipArchive zip, string name, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken)
    {
        var entry = zip.GetEntry(name) ?? throw new InvalidDataException($"Archive is missing {name}.");
        await using var stream = entry.Open();
        return await JsonSerializer.DeserializeAsync(stream, typeInfo, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException($"Archive entry {name} deserialized to null.");
    }
}
