using System.Runtime.CompilerServices;
using Microsoft.Data.SqlClient;

namespace SemanticKnowledge.SqlServer;

internal sealed class SqlServerArchiveStorage(SemanticKnowledgeSqlServerOptions options) : IKnowledgeArchiveStorage
{
    public async Task<KnowledgeBaseRecord?> GetKnowledgeBaseAsync(Guid knowledgeBaseId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        string? externalId; string title; string description;
        await using (var command = new SqlCommand($"SELECT external_id,title,description FROM {Q("sk_knowledge_bases")} WHERE id=@id", connection))
        {
            command.Parameters.AddWithValue("@id", knowledgeBaseId); await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false); if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
            externalId = reader.IsDBNull(0) ? null : reader.GetString(0); title = reader.GetString(1); description = reader.GetString(2);
        }
        var tags = new List<string>();
        await using (var command = new SqlCommand($"SELECT tag FROM {Q("sk_knowledge_base_tags")} WHERE knowledge_base_id=@id ORDER BY tag", connection))
        { command.Parameters.AddWithValue("@id", knowledgeBaseId); await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false); while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) tags.Add(reader.GetString(0)); }
        return new KnowledgeBaseRecord { Id = knowledgeBaseId, ExternalId = externalId, Title = title, Description = description, Tags = tags };
    }

    public async Task UpsertKnowledgeBaseAsync(KnowledgeBaseRecord knowledgeBase, CancellationToken cancellationToken = default)
    {
        ValidateKnowledgeBase(knowledgeBase); await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false); await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (var command = new SqlCommand($"UPDATE {Q("sk_knowledge_bases")} SET external_id=@external,title=@title,description=@description WHERE id=@id; IF @@ROWCOUNT=0 INSERT INTO {Q("sk_knowledge_bases")}(id,external_id,title,description) VALUES(@id,@external,@title,@description);", connection, transaction))
        { command.Parameters.AddWithValue("@id", knowledgeBase.Id); command.Parameters.AddWithValue("@external", (object?)knowledgeBase.ExternalId ?? DBNull.Value); command.Parameters.AddWithValue("@title", knowledgeBase.Title); command.Parameters.AddWithValue("@description", knowledgeBase.Description); await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false); }
        await using (var delete = new SqlCommand($"DELETE FROM {Q("sk_knowledge_base_tags")} WHERE knowledge_base_id=@id", connection, transaction)) { delete.Parameters.AddWithValue("@id", knowledgeBase.Id); await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false); }
        foreach (var tag in NormalizeTags(knowledgeBase.Tags)) { await using var command = new SqlCommand($"INSERT INTO {Q("sk_knowledge_base_tags")}(knowledge_base_id,tag) VALUES(@id,@tag)", connection, transaction); command.Parameters.AddWithValue("@id", knowledgeBase.Id); command.Parameters.AddWithValue("@tag", tag); await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false); }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpsertCollectionAsync(KnowledgeCollectionRecord collection, CancellationToken cancellationToken = default)
    {
        ValidateCollection(collection); await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false); await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await ValidateCollectionOwnershipAsync(connection, transaction, collection, cancellationToken).ConfigureAwait(false);
        await using (var command = new SqlCommand($"UPDATE {Q("sk_collections")} SET knowledge_base_id=@kb,parent_collection_id=@parent,default_schema_id=@schema,external_id=@external,title=@title,description=@description WHERE id=@id; IF @@ROWCOUNT=0 INSERT INTO {Q("sk_collections")}(id,knowledge_base_id,parent_collection_id,default_schema_id,external_id,title,description) VALUES(@id,@kb,@parent,@schema,@external,@title,@description);", connection, transaction))
        { command.Parameters.AddWithValue("@id", collection.Id); command.Parameters.AddWithValue("@kb", collection.KnowledgeBaseId); command.Parameters.AddWithValue("@parent", (object?)collection.ParentCollectionId ?? DBNull.Value); command.Parameters.AddWithValue("@schema", (object?)collection.DefaultSchemaId ?? DBNull.Value); command.Parameters.AddWithValue("@external", (object?)collection.ExternalId ?? DBNull.Value); command.Parameters.AddWithValue("@title", collection.Title); command.Parameters.AddWithValue("@description", collection.Description); await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false); }
        await using (var delete = new SqlCommand($"DELETE FROM {Q("sk_collection_tags")} WHERE collection_id=@id", connection, transaction)) { delete.Parameters.AddWithValue("@id", collection.Id); await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false); }
        foreach (var tag in NormalizeTags(collection.Tags)) { await using var command = new SqlCommand($"INSERT INTO {Q("sk_collection_tags")}(collection_id,tag) VALUES(@id,@tag)", connection, transaction); command.Parameters.AddWithValue("@id", collection.Id); command.Parameters.AddWithValue("@tag", tag); await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false); }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<Guid> StreamDocumentIdsAsync(Guid knowledgeBaseId, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false); await using var command = new SqlCommand($"SELECT id FROM {Q("sk_documents")} WHERE knowledge_base_id=@kb ORDER BY id", connection); command.Parameters.AddWithValue("@kb", knowledgeBaseId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false); while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) yield return reader.GetGuid(0);
    }


    private async Task ValidateCollectionOwnershipAsync(SqlConnection connection, SqlTransaction transaction, KnowledgeCollectionRecord collection, CancellationToken cancellationToken)
    {
        // A KnowledgeBase row serializes hierarchy changes across provider instances/processes.
        await using var knowledgeBase = new SqlCommand($"SELECT id FROM {Q("sk_knowledge_bases")} WITH (UPDLOCK,HOLDLOCK) WHERE id=@kb", connection, transaction);
        knowledgeBase.Parameters.AddWithValue("@kb", collection.KnowledgeBaseId);
        if (await knowledgeBase.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null or DBNull)
            throw new InvalidOperationException($"KnowledgeBase {collection.KnowledgeBaseId} does not exist.");

        await using var existing = new SqlCommand($"SELECT knowledge_base_id FROM {Q("sk_collections")} WITH (UPDLOCK,HOLDLOCK) WHERE id=@id", connection, transaction);
        existing.Parameters.AddWithValue("@id", collection.Id);
        var existingKnowledgeBase = await existing.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (existingKnowledgeBase is not null and not DBNull &&
            (Guid)existingKnowledgeBase != collection.KnowledgeBaseId)
            throw new InvalidOperationException("An existing Collection cannot move to another KnowledgeBase. Create a new Collection and explicitly migrate its documents.");

        if (collection.DefaultSchemaId is { } schemaId)
        {
            await using var schema = new SqlCommand($"SELECT COUNT(*) FROM {Q("sk_schemas")} WHERE id=@schema", connection, transaction);
            schema.Parameters.AddWithValue("@schema", schemaId);
            if (Convert.ToInt32(await schema.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 1)
                throw new InvalidOperationException($"Schema {schemaId} is not registered.");
        }

        var parents = new Dictionary<Guid, Guid?>();
        await using (var graph = new SqlCommand($"SELECT id,parent_collection_id FROM {Q("sk_collections")} WHERE knowledge_base_id=@kb", connection, transaction))
        {
            graph.Parameters.AddWithValue("@kb", collection.KnowledgeBaseId);
            await using var reader = await graph.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                parents.Add(reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetGuid(1));
        }
        parents[collection.Id] = collection.ParentCollectionId;
        var completed = new HashSet<Guid>();
        foreach (var id in parents.Keys)
        {
            var path = new HashSet<Guid>();
            Guid? current = id;
            while (current is { } node && !completed.Contains(node))
            {
                if (!parents.TryGetValue(node, out var parent))
                    throw new InvalidOperationException("A Collection parent is missing or belongs to another KnowledgeBase.");
                if (!path.Add(node))
                    throw new InvalidOperationException("The Collection hierarchy contains a cycle.");
                current = parent;
            }
            completed.UnionWith(path);
        }
    }

    private async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(options.ConnectionString); await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var table = Q("sk_knowledge_base_tags");
        await using var command = new SqlCommand($"IF OBJECT_ID(N'{table}',N'U') IS NULL CREATE TABLE {table}(knowledge_base_id uniqueidentifier NOT NULL,tag nvarchar(450) NOT NULL,PRIMARY KEY(knowledge_base_id,tag)); DELETE t FROM {table} t WHERE NOT EXISTS (SELECT 1 FROM {Q("sk_knowledge_bases")} kb WHERE kb.id=t.knowledge_base_id);", connection); await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }
    private string Q(string table) => $"{QI(options.Schema)}.{QI(table)}";
    private static string QI(string identifier) => $"[{identifier.Replace("]", "]]", StringComparison.Ordinal)}]";
    private static IReadOnlyList<string> NormalizeTags(IEnumerable<string> tags) => tags.Where(tag => !string.IsNullOrWhiteSpace(tag)).Select(tag => tag.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    private static void ValidateKnowledgeBase(KnowledgeBaseRecord value) { if (value.Id == Guid.Empty) throw new InvalidDataException("KnowledgeBase ID cannot be empty."); ArgumentException.ThrowIfNullOrWhiteSpace(value.Title); SqlServerKnowledgeStorageProvider.ValidateExternalId(value.ExternalId); }
    private static void ValidateCollection(KnowledgeCollectionRecord value) { if (value.Id == Guid.Empty || value.KnowledgeBaseId == Guid.Empty) throw new InvalidDataException("Collection and KnowledgeBase IDs cannot be empty."); ArgumentException.ThrowIfNullOrWhiteSpace(value.Title); SqlServerKnowledgeStorageProvider.ValidateExternalId(value.ExternalId); }
}
