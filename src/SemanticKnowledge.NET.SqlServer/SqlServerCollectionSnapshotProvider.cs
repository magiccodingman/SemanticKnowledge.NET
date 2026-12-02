using System.Runtime.CompilerServices;
using Microsoft.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlTypes;
using OnnxTextEmbeddings;

namespace SemanticKnowledge.SqlServer;

internal sealed class SqlServerCollectionSnapshotProvider(SemanticKnowledgeSqlServerOptions options) : IKnowledgeCollectionSnapshotProvider
{
    private const string LexicalTable = "sk_lexical_sources";
    private const string StateTable = "sk_collection_snapshot_state";
    private const string StagingTable = "sk_collection_snapshot_documents";
    private const string BaselineTable = "sk_collection_snapshot_baseline";

    public async Task<KnowledgeCollectionSnapshotState?> GetCollectionSnapshotStateAsync(Guid collectionId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false); await EnsureSchemaAsync(connection, cancellationToken).ConfigureAwait(false);
        await using var command = new SqlCommand($"SELECT active_snapshot_id,source_revision,published_at,staging_snapshot_id,staging_source_revision FROM {Q(StateTable)} WHERE collection_id=@collection", connection); command.Parameters.AddWithValue("@collection", collectionId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false); return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadState(collectionId, reader) : null;
    }

    public async Task<KnowledgeCollectionSnapshotHandle> BeginCollectionSnapshotAsync(Guid knowledgeBaseId, Guid collectionId, Guid schemaId, string sourceRevision, CancellationToken cancellationToken = default)
    {
        if (knowledgeBaseId == Guid.Empty || collectionId == Guid.Empty || schemaId == Guid.Empty) throw new ArgumentException("KnowledgeBaseId, CollectionId and SchemaId are required.");
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceRevision);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false); await EnsureSchemaAsync(connection, cancellationToken).ConfigureAwait(false); await ValidateCollectionAsync(connection, knowledgeBaseId, collectionId, schemaId, cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await LockCollectionAsync(connection, transaction, collectionId, cancellationToken).ConfigureAwait(false);
        var state = await ReadStateAsync(connection, transaction, collectionId, cancellationToken).ConfigureAwait(false);
        if (state?.StagingSnapshotId is not null && !string.Equals(state.StagingSourceRevision, sourceRevision, StringComparison.Ordinal)) throw new InvalidOperationException($"Collection {collectionId} already has staged snapshot {state.StagingSnapshotId} for source revision '{state.StagingSourceRevision}'.");
        await DeletePendingLexicalAsync(connection, transaction, collectionId, cancellationToken).ConfigureAwait(false);
        if (state?.StagingSnapshotId is { } previous)
        {
            await DeleteSnapshotRowsAsync(connection, transaction, previous, cancellationToken).ConfigureAwait(false);
        }
        var snapshotId = Guid.NewGuid();
        await using (var command = new SqlCommand($"""
            UPDATE {Q(StateTable)} SET staging_snapshot_id=@snapshot,staging_source_revision=@revision,staging_schema_id=@schema,staging_started_at=@started WHERE collection_id=@collection;
            IF @@ROWCOUNT=0 INSERT INTO {Q(StateTable)}(collection_id,staging_snapshot_id,staging_source_revision,staging_schema_id,staging_started_at) VALUES(@collection,@snapshot,@revision,@schema,@started);
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("@collection", collectionId); command.Parameters.AddWithValue("@snapshot", snapshotId); command.Parameters.AddWithValue("@revision", sourceRevision); command.Parameters.AddWithValue("@schema", schemaId); command.Parameters.AddWithValue("@started", DateTimeOffset.UtcNow); await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        await CaptureBaselineAsync(connection, transaction, collectionId, snapshotId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new KnowledgeCollectionSnapshotHandle { SnapshotId = snapshotId, KnowledgeBaseId = knowledgeBaseId, CollectionId = collectionId, SchemaId = schemaId, SourceRevision = sourceRevision };
    }

    public async Task StageCollectionSnapshotDocumentAsync(KnowledgeCollectionSnapshotHandle snapshot, KnowledgePreparedSnapshotDocument prepared, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(prepared);
        ValidatePrepared(snapshot, prepared.Document);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await EnsureSchemaAsync(connection, cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await LockCollectionAsync(connection, transaction, snapshot.CollectionId, cancellationToken).ConfigureAwait(false);
        await EnsureStagingHandleAsync(connection, transaction, snapshot, cancellationToken).ConfigureAwait(false);
        await InsertStageRowAsync(connection, transaction, snapshot, prepared.Document, false, KnowledgeSnapshotPayloadSerializer.Serialize(prepared), cancellationToken).ConfigureAwait(false);
        await StageLexicalAsync(connection, transaction, prepared.LexicalSources, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task StageExistingCollectionSnapshotDocumentAsync(KnowledgeCollectionSnapshotHandle snapshot, Guid documentId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await EnsureSchemaAsync(connection, cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await LockCollectionAsync(connection, transaction, snapshot.CollectionId, cancellationToken).ConfigureAwait(false);
        await EnsureStagingHandleAsync(connection, transaction, snapshot, cancellationToken).ConfigureAwait(false);
        var existing = await ReadDocumentIdentityAsync(connection, transaction, documentId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Cannot stage missing document {documentId}.");
        if (existing.CollectionId != snapshot.CollectionId || existing.KnowledgeBaseId != snapshot.KnowledgeBaseId)
            throw new InvalidOperationException($"Document {documentId} does not belong to snapshot Collection {snapshot.CollectionId}.");
        // Local records remain live and are never replaced by external-source publication.
        if (string.IsNullOrWhiteSpace(existing.ExternalId)) return;
        await InsertStageRowAsync(connection, transaction, snapshot, existing, true, null, cancellationToken).ConfigureAwait(false);
        await CopyExistingLexicalAsync(connection, transaction, documentId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<KnowledgeCollectionSnapshotState> PublishCollectionSnapshotAsync(KnowledgeCollectionSnapshotHandle snapshot, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false); await EnsureSchemaAsync(connection, cancellationToken).ConfigureAwait(false); 
        if (await LexicalTableExistsAsync(connection, null, cancellationToken).ConfigureAwait(false)) await WaitForFullTextIndexAsync(connection, cancellationToken).ConfigureAwait(false);
        var metadata = await ReadVectorMetadataAsync(connection, cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await LockCollectionAsync(connection, transaction, snapshot.CollectionId, cancellationToken).ConfigureAwait(false);
        await EnsureStagingHandleAsync(connection, transaction, snapshot, cancellationToken).ConfigureAwait(false);
        await ValidateBaselineAsync(connection, transaction, snapshot, cancellationToken).ConfigureAwait(false);
        foreach (var id in await GetDeletedDocumentIdsAsync(connection, transaction, snapshot, cancellationToken).ConfigureAwait(false)) await DeleteLiveDocumentAsync(connection, transaction, metadata.VectorTable, id, cancellationToken).ConfigureAwait(false);
        await foreach (var payload in ReadChangedPayloadsAsync(connection, transaction, snapshot.SnapshotId, cancellationToken).ConfigureAwait(false)) await UpsertLivePreparedAsync(connection, transaction, metadata, snapshot.SnapshotId, KnowledgeSnapshotPayloadSerializer.Deserialize(payload), cancellationToken).ConfigureAwait(false);
        if (await LexicalTableExistsAsync(connection, transaction, cancellationToken).ConfigureAwait(false))
        {
            await ExecuteAsync(connection, transaction, $"DELETE FROM {Q(LexicalTable)} WHERE collection_id=@collection AND entity_kind=@kind AND item_id IN (SELECT document_id FROM {Q(BaselineTable)} WHERE snapshot_id=@snapshot)", cancellationToken, ("@collection", snapshot.CollectionId), ("@kind", (int)SemanticEntityKind.Document), ("@snapshot", snapshot.SnapshotId)).ConfigureAwait(false);
            await ExecuteAsync(connection, transaction, $"UPDATE {Q(LexicalTable)} SET entity_kind=@documentKind WHERE collection_id=@collection AND entity_kind=@pendingKind", cancellationToken, ("@documentKind", (int)SemanticEntityKind.Document), ("@collection", snapshot.CollectionId), ("@pendingKind", KnowledgeCollectionSnapshotStorage.PendingLexicalEntityKind)).ConfigureAwait(false);
        }
        var publishedAt = DateTimeOffset.UtcNow;
        await using (var command = new SqlCommand($"UPDATE {Q(StateTable)} SET active_snapshot_id=staging_snapshot_id,source_revision=staging_source_revision,published_at=@published,staging_snapshot_id=NULL,staging_source_revision=NULL,staging_schema_id=NULL,staging_started_at=NULL WHERE collection_id=@collection AND staging_snapshot_id=@snapshot", connection, transaction))
        {
            command.Parameters.AddWithValue("@published", publishedAt); command.Parameters.AddWithValue("@collection", snapshot.CollectionId); command.Parameters.AddWithValue("@snapshot", snapshot.SnapshotId); if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1) throw new InvalidOperationException("The staged Collection snapshot changed before it could be published.");
        }
        await DeleteSnapshotRowsAsync(connection, transaction, snapshot.SnapshotId, cancellationToken).ConfigureAwait(false); await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new KnowledgeCollectionSnapshotState { CollectionId = snapshot.CollectionId, ActiveSnapshotId = snapshot.SnapshotId, SourceRevision = snapshot.SourceRevision, PublishedAt = publishedAt };
    }

    public async Task AbortCollectionSnapshotAsync(KnowledgeCollectionSnapshotHandle snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await EnsureSchemaAsync(connection, cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await LockCollectionAsync(connection, transaction, snapshot.CollectionId, cancellationToken).ConfigureAwait(false);
        var state = await ReadStateAsync(connection, transaction, snapshot.CollectionId, cancellationToken).ConfigureAwait(false);
        if (state?.StagingSnapshotId != snapshot.SnapshotId) return;
        await DeletePendingLexicalAsync(connection, transaction, snapshot.CollectionId, cancellationToken).ConfigureAwait(false);
        await DeleteSnapshotRowsAsync(connection, transaction, snapshot.SnapshotId, cancellationToken).ConfigureAwait(false);
        await using var command = new SqlCommand($"UPDATE {Q(StateTable)} SET staging_snapshot_id=NULL,staging_source_revision=NULL,staging_schema_id=NULL,staging_started_at=NULL WHERE collection_id=@collection AND staging_snapshot_id=@snapshot", connection, transaction);
        command.Parameters.AddWithValue("@collection", snapshot.CollectionId);
        command.Parameters.AddWithValue("@snapshot", snapshot.SnapshotId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken) { var connection = new SqlConnection(options.ConnectionString); await connection.OpenAsync(cancellationToken).ConfigureAwait(false); return connection; }
    private async Task EnsureSchemaAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand($"""
            IF OBJECT_ID(N'{Q(StateTable)}',N'U') IS NULL CREATE TABLE {Q(StateTable)}(collection_id uniqueidentifier NOT NULL PRIMARY KEY,active_snapshot_id uniqueidentifier NULL,source_revision nvarchar(2048) NULL,published_at datetimeoffset NULL,staging_snapshot_id uniqueidentifier NULL,staging_source_revision nvarchar(2048) NULL,staging_schema_id uniqueidentifier NULL,staging_started_at datetimeoffset NULL);
            IF OBJECT_ID(N'{Q(StagingTable)}',N'U') IS NULL CREATE TABLE {Q(StagingTable)}(snapshot_id uniqueidentifier NOT NULL,document_id uniqueidentifier NOT NULL,external_id nvarchar(1024) NULL,source_hash varchar(128) NULL,reuse_existing bit NOT NULL,payload_json nvarchar(max) NULL,CONSTRAINT pk_sk_mssql_snapshot_documents PRIMARY KEY(snapshot_id,document_id));
            IF OBJECT_ID(N'{Q(BaselineTable)}',N'U') IS NULL CREATE TABLE {Q(BaselineTable)}(
                snapshot_id uniqueidentifier NOT NULL,document_id uniqueidentifier NOT NULL,
                knowledge_base_id uniqueidentifier NOT NULL,collection_id uniqueidentifier NOT NULL,schema_id uniqueidentifier NOT NULL,
                external_id nvarchar(1024) NOT NULL,source_hash varchar(128) NULL,
                CONSTRAINT pk_sk_mssql_snapshot_baseline PRIMARY KEY(snapshot_id,document_id));
            IF COL_LENGTH(N'{Q(StagingTable)}',N'source_hash') < 128
                ALTER TABLE {Q(StagingTable)} ALTER COLUMN source_hash varchar(128) NULL;
            IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE name=N'ux_sk_mssql_snapshot_external' AND object_id=OBJECT_ID(N'{Q(StagingTable)}')) CREATE UNIQUE INDEX ux_sk_mssql_snapshot_external ON {Q(StagingTable)}(snapshot_id,external_id) WHERE external_id IS NOT NULL;
            """, connection); await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
    private async Task ValidateCollectionAsync(SqlConnection connection, Guid kb, Guid collection, Guid schema, CancellationToken cancellationToken)
    {
        await using var c = new SqlCommand($"SELECT COUNT(*) FROM {Q("sk_collections")} WHERE id=@collection AND knowledge_base_id=@kb", connection); c.Parameters.AddWithValue("@collection", collection); c.Parameters.AddWithValue("@kb", kb); if (Convert.ToInt32(await c.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 1) throw new InvalidOperationException($"Collection {collection} does not belong to KnowledgeBase {kb}.");
        await using var s = new SqlCommand($"SELECT COUNT(*) FROM {Q("sk_schemas")} WHERE id=@schema", connection); s.Parameters.AddWithValue("@schema", schema); if (Convert.ToInt32(await s.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 1) throw new InvalidOperationException($"Schema {schema} is not registered.");
    }
    private async Task<KnowledgeCollectionSnapshotState?> ReadStateAsync(SqlConnection connection, SqlTransaction transaction, Guid collectionId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand($"SELECT active_snapshot_id,source_revision,published_at,staging_snapshot_id,staging_source_revision FROM {Q(StateTable)} WHERE collection_id=@collection", connection, transaction); command.Parameters.AddWithValue("@collection", collectionId); await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false); return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadState(collectionId, reader) : null;
    }
    private static KnowledgeCollectionSnapshotState ReadState(Guid id, SqlDataReader r) => new() { CollectionId=id,ActiveSnapshotId=r.IsDBNull(0)?null:r.GetGuid(0),SourceRevision=r.IsDBNull(1)?null:r.GetString(1),PublishedAt=r.IsDBNull(2)?null:r.GetFieldValue<DateTimeOffset>(2),StagingSnapshotId=r.IsDBNull(3)?null:r.GetGuid(3),StagingSourceRevision=r.IsDBNull(4)?null:r.GetString(4) };
    private async Task EnsureStagingHandleAsync(SqlConnection connection, SqlTransaction transaction, KnowledgeCollectionSnapshotHandle snapshot, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand($"SELECT COUNT(*) FROM {Q(StateTable)} WHERE collection_id=@collection AND staging_snapshot_id=@snapshot AND staging_schema_id=@schema", connection, transaction);
        command.Parameters.AddWithValue("@collection", snapshot.CollectionId);
        command.Parameters.AddWithValue("@snapshot", snapshot.SnapshotId);
        command.Parameters.AddWithValue("@schema", snapshot.SchemaId);
        if (Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 1)
            throw new InvalidOperationException("The Collection snapshot handle is no longer the active staging snapshot.");
    }

    private static void ValidatePrepared(KnowledgeCollectionSnapshotHandle snapshot, KnowledgeDocumentRecord document) { if (document.KnowledgeBaseId!=snapshot.KnowledgeBaseId||document.CollectionId!=snapshot.CollectionId||document.SchemaId!=snapshot.SchemaId) throw new InvalidOperationException("Prepared snapshot document identity does not match the snapshot handle."); if (string.IsNullOrWhiteSpace(document.ExternalId)) throw new InvalidOperationException("Atomic source synchronization requires ExternalId for staged source documents."); SqlServerKnowledgeStorageProvider.ValidateExternalId(document.ExternalId); }
    private async Task InsertStageRowAsync(SqlConnection connection, SqlTransaction transaction, KnowledgeCollectionSnapshotHandle snapshot, KnowledgeDocumentRecord document, bool reuse, string? payload, CancellationToken cancellationToken) { await using var command = new SqlCommand($"INSERT INTO {Q(StagingTable)}(snapshot_id,document_id,external_id,source_hash,reuse_existing,payload_json) VALUES(@snapshot,@document,@external,@hash,@reuse,@payload)", connection, transaction); command.Parameters.AddWithValue("@snapshot", snapshot.SnapshotId); command.Parameters.AddWithValue("@document", document.Id); command.Parameters.AddWithValue("@external", (object?)document.ExternalId??DBNull.Value); command.Parameters.AddWithValue("@hash", (object?)document.SourceHash??DBNull.Value); command.Parameters.AddWithValue("@reuse", reuse); command.Parameters.AddWithValue("@payload", (object?)payload??DBNull.Value); await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false); }

    private async Task StageLexicalAsync(SqlConnection connection, SqlTransaction transaction, IReadOnlyList<LexicalSourceRecord> sources, CancellationToken cancellationToken)
    {
        if (!await LexicalTableExistsAsync(connection, transaction, cancellationToken).ConfigureAwait(false)) return;
        foreach (var source in sources) { await using var command = new SqlCommand($"INSERT INTO {Q(LexicalTable)}(source_id,item_id,entity_kind,knowledge_base_id,collection_id,document_id,field_id,field_key,text_value) VALUES(@source,@item,@kind,@kb,@collection,@document,@fieldId,@fieldKey,@text)", connection, transaction); command.Parameters.AddWithValue("@source", Guid.NewGuid()); command.Parameters.AddWithValue("@item", source.ItemId); command.Parameters.AddWithValue("@kind", KnowledgeCollectionSnapshotStorage.PendingLexicalEntityKind); command.Parameters.AddWithValue("@kb", source.KnowledgeBaseId); command.Parameters.AddWithValue("@collection", source.CollectionId); command.Parameters.AddWithValue("@document", (object?)source.DocumentId??DBNull.Value); command.Parameters.AddWithValue("@fieldId", source.FieldId); command.Parameters.AddWithValue("@fieldKey", source.FieldKey); command.Parameters.AddWithValue("@text", source.Text); await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false); }
    }
    private async Task CopyExistingLexicalAsync(SqlConnection connection, SqlTransaction transaction, Guid documentId, CancellationToken cancellationToken)
    {
        if (!await LexicalTableExistsAsync(connection, transaction, cancellationToken).ConfigureAwait(false)) return;
        var rows=new List<(Guid Item,Guid Kb,Guid Collection,Guid? Document,Guid FieldId,string Field,string Text)>(); await using(var select=new SqlCommand($"SELECT item_id,knowledge_base_id,collection_id,document_id,field_id,field_key,text_value FROM {Q(LexicalTable)} WHERE item_id=@item AND entity_kind=@kind",connection,transaction)){select.Parameters.AddWithValue("@item",documentId);select.Parameters.AddWithValue("@kind",(int)SemanticEntityKind.Document);await using var reader=await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);while(await reader.ReadAsync(cancellationToken).ConfigureAwait(false))rows.Add((reader.GetGuid(0),reader.GetGuid(1),reader.GetGuid(2),reader.IsDBNull(3)?null:reader.GetGuid(3),reader.GetGuid(4),reader.GetString(5),reader.GetString(6)));}
        foreach(var row in rows){await using var command=new SqlCommand($"INSERT INTO {Q(LexicalTable)}(source_id,item_id,entity_kind,knowledge_base_id,collection_id,document_id,field_id,field_key,text_value) VALUES(@source,@item,@kind,@kb,@collection,@document,@fieldId,@fieldKey,@text)",connection,transaction);command.Parameters.AddWithValue("@source",Guid.NewGuid());command.Parameters.AddWithValue("@item",row.Item);command.Parameters.AddWithValue("@kind",KnowledgeCollectionSnapshotStorage.PendingLexicalEntityKind);command.Parameters.AddWithValue("@kb",row.Kb);command.Parameters.AddWithValue("@collection",row.Collection);command.Parameters.AddWithValue("@document",(object?)row.Document??DBNull.Value);command.Parameters.AddWithValue("@fieldId",row.FieldId);command.Parameters.AddWithValue("@fieldKey",row.Field);command.Parameters.AddWithValue("@text",row.Text);await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);}
    }
    private async Task DeletePendingLexicalAsync(SqlConnection connection, SqlTransaction transaction, Guid collectionId, CancellationToken cancellationToken){if(await LexicalTableExistsAsync(connection,transaction,cancellationToken).ConfigureAwait(false))await ExecuteAsync(connection,transaction,$"DELETE FROM {Q(LexicalTable)} WHERE collection_id=@collection AND entity_kind=@kind",cancellationToken,("@collection",collectionId),("@kind",KnowledgeCollectionSnapshotStorage.PendingLexicalEntityKind)).ConfigureAwait(false);}
    private async Task<bool> LexicalTableExistsAsync(SqlConnection connection, SqlTransaction? transaction, CancellationToken cancellationToken){await using var command=new SqlCommand($"SELECT CASE WHEN OBJECT_ID(N'{Q(LexicalTable)}',N'U') IS NULL THEN 0 ELSE 1 END",connection,transaction);return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))==1;}
    private async Task WaitForFullTextIndexAsync(SqlConnection connection,CancellationToken cancellationToken)
    {
        var deadline=DateTime.UtcNow.AddSeconds(90); while(true){await using var command=new SqlCommand($"SELECT CONVERT(int,COALESCE(OBJECTPROPERTYEX(OBJECT_ID(N'{Q(LexicalTable)}'),'TableFullTextPendingChanges'),0)),CONVERT(int,COALESCE(OBJECTPROPERTYEX(OBJECT_ID(N'{Q(LexicalTable)}'),'TableFullTextPopulateStatus'),0))",connection);await using var reader=await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);await reader.ReadAsync(cancellationToken).ConfigureAwait(false);var pending=reader.GetInt32(0);var status=reader.GetInt32(1);if(pending==0&&status==0)return;if(DateTime.UtcNow>=deadline)throw new TimeoutException($"SQL Server Full-Text Search did not finish indexing the pending Collection snapshot within 90 seconds (pending={pending}, status={status}).");await Task.Delay(TimeSpan.FromMilliseconds(100),cancellationToken).ConfigureAwait(false);}
    }

    private async Task<KnowledgeDocumentRecord?> ReadDocumentIdentityAsync(SqlConnection connection,SqlTransaction transaction,Guid id,CancellationToken cancellationToken){await using var command=new SqlCommand($"SELECT external_id,knowledge_base_id,collection_id,schema_id,title,description,source_hash FROM {Q("sk_documents")} WHERE id=@id",connection,transaction);command.Parameters.AddWithValue("@id",id);await using var reader=await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);if(!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))return null;return new KnowledgeDocumentRecord{Id=id,ExternalId=reader.IsDBNull(0)?null:reader.GetString(0),KnowledgeBaseId=reader.GetGuid(1),CollectionId=reader.GetGuid(2),SchemaId=reader.GetGuid(3),Title=reader.GetString(4),Description=reader.GetString(5),SourceHash=reader.IsDBNull(6)?null:reader.GetString(6)};}
    private async Task<IReadOnlyList<Guid>> GetDeletedDocumentIdsAsync(SqlConnection connection, SqlTransaction transaction, KnowledgeCollectionSnapshotHandle snapshot, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand($"SELECT b.document_id FROM {Q(BaselineTable)} b WHERE b.snapshot_id=@snapshot AND NOT EXISTS(SELECT 1 FROM {Q(StagingTable)} s WHERE s.snapshot_id=b.snapshot_id AND s.document_id=b.document_id)", connection, transaction);
        command.Parameters.AddWithValue("@snapshot", snapshot.SnapshotId);
        var ids = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) ids.Add(reader.GetGuid(0));
        return ids;
    }

    private async IAsyncEnumerable<string> ReadChangedPayloadsAsync(SqlConnection connection, SqlTransaction transaction, Guid snapshotId, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Guid? after = null;
        while (true)
        {
            var batch = new List<(Guid Id, string Payload)>(128);
            await using (var command = new SqlCommand(
                $"SELECT TOP (128) document_id,payload_json FROM {Q(StagingTable)} WHERE snapshot_id=@snapshot AND reuse_existing=0" +
                (after.HasValue ? " AND document_id>@after" : "") + " ORDER BY document_id", connection, transaction))
            {
                command.Parameters.AddWithValue("@snapshot", snapshotId);
                if (after is { } last) command.Parameters.AddWithValue("@after", last);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    batch.Add((reader.GetGuid(0), reader.GetString(1)));
            }
            if (batch.Count == 0) yield break;
            // Close the reader before live writes; memory is bounded to one keyset page.
            foreach (var row in batch) { after = row.Id; yield return row.Payload; }
        }
    }

    private async Task DeleteLiveDocumentAsync(SqlConnection connection,SqlTransaction transaction,string vectorTable,Guid id,CancellationToken cancellationToken){await ExecuteAsync(connection,transaction,$"DELETE FROM {Q("sk_semantic_sources")} WHERE item_id=@id AND entity_kind=@kind",cancellationToken,("@id",id),("@kind",(int)SemanticEntityKind.Document)).ConfigureAwait(false);await ExecuteAsync(connection,transaction,$"DELETE FROM {Q(vectorTable)} WHERE item_id=@id AND item_kind='document'",cancellationToken,("@id",id)).ConfigureAwait(false);await ExecuteAsync(connection,transaction,$"DELETE FROM {Q("sk_document_tags")} WHERE document_id=@id;DELETE FROM {Q("sk_document_values")} WHERE document_id=@id;DELETE FROM {Q("sk_documents")} WHERE id=@id",cancellationToken,("@id",id)).ConfigureAwait(false);}
    private async Task UpsertLivePreparedAsync(SqlConnection connection, SqlTransaction transaction, VectorMetadata metadata, Guid snapshotId, KnowledgePreparedSnapshotDocument prepared, CancellationToken cancellationToken)
    {
        var document = prepared.Document;
        SqlServerKnowledgeStorageProvider.ValidateExternalId(document.ExternalId);
        // Acquire the canonical ID before touching derived rows. A new ID that another Collection
        // inserts concurrently must fail rather than be taken over by this snapshot.
        await using (var command = new SqlCommand($"UPDATE {Q("sk_documents")} SET external_id=@external,schema_id=@schema,title=@title,description=@description,source_hash=@hash WHERE id=@id AND knowledge_base_id=@kb AND collection_id=@collection AND EXISTS(SELECT 1 FROM {Q(BaselineTable)} b WHERE b.snapshot_id=@snapshot AND b.document_id=@id); IF @@ROWCOUNT=0 INSERT INTO {Q("sk_documents")}(id,external_id,knowledge_base_id,collection_id,schema_id,title,description,source_hash) VALUES(@id,@external,@kb,@collection,@schema,@title,@description,@hash);", connection, transaction))
        {
            command.Parameters.AddWithValue("@snapshot", snapshotId);
            command.Parameters.AddWithValue("@id", document.Id);
            command.Parameters.AddWithValue("@external", (object?)document.ExternalId ?? DBNull.Value);
            command.Parameters.AddWithValue("@kb", document.KnowledgeBaseId);
            command.Parameters.AddWithValue("@collection", document.CollectionId);
            command.Parameters.AddWithValue("@schema", document.SchemaId);
            command.Parameters.AddWithValue("@title", document.Title);
            command.Parameters.AddWithValue("@description", document.Description);
            command.Parameters.AddWithValue("@hash", (object?)document.SourceHash ?? DBNull.Value);
            if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
                throw new InvalidOperationException("A staged document ID was concurrently claimed or moved. No snapshot changes were published.");
        }
        await ExecuteAsync(connection, transaction, $"DELETE FROM {Q("sk_semantic_sources")} WHERE item_id=@id AND entity_kind=@kind", cancellationToken,
            ("@id", document.Id), ("@kind", (int)SemanticEntityKind.Document)).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(metadata.VectorTable))
            await ExecuteAsync(connection, transaction, $"DELETE FROM {Q(metadata.VectorTable)} WHERE item_id=@id AND item_kind='document'", cancellationToken,
                ("@id", document.Id)).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, $"DELETE FROM {Q("sk_document_tags")} WHERE document_id=@id", cancellationToken,
            ("@id", document.Id)).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, $"DELETE FROM {Q("sk_document_values")} WHERE document_id=@id", cancellationToken,
            ("@id", document.Id)).ConfigureAwait(false);
        foreach (var tag in document.Tags)
            await ExecuteAsync(connection, transaction, $"INSERT INTO {Q("sk_document_tags")}(document_id,tag) VALUES(@id,@tag)", cancellationToken,
                ("@id", document.Id), ("@tag", tag)).ConfigureAwait(false);
        foreach (var pair in document.Values)
            await InsertValueAsync(connection, transaction, document.Id, pair.Key, pair.Value, cancellationToken).ConfigureAwait(false);
        foreach (var source in prepared.SemanticSources)
            await InsertSemanticAsync(connection, transaction, metadata, source, cancellationToken).ConfigureAwait(false);
    }

    private async Task InsertSemanticAsync(SqlConnection connection,SqlTransaction transaction,VectorMetadata metadata,SemanticSourceRecord source,CancellationToken cancellationToken)
    {
        var json=EmbeddingSerializer.SerializeJson(source.Embedding);await using(var command=new SqlCommand($"INSERT INTO {Q("sk_semantic_sources")}(id,item_id,entity_kind,knowledge_base_id,collection_id,document_id,field_id,field_key,field_weight,fingerprint,token_count,char_start,char_length,record_json) VALUES(@id,@item,@kind,@kb,@collection,@document,@field,@key,@weight,@fingerprint,@tokens,@start,@length,@json)",connection,transaction)){command.Parameters.AddWithValue("@id",source.Id);command.Parameters.AddWithValue("@item",source.ItemId);command.Parameters.AddWithValue("@kind",(int)source.EntityKind);command.Parameters.AddWithValue("@kb",source.KnowledgeBaseId);command.Parameters.AddWithValue("@collection",source.CollectionId);command.Parameters.AddWithValue("@document",(object?)source.DocumentId??DBNull.Value);command.Parameters.AddWithValue("@field",source.FieldId);command.Parameters.AddWithValue("@key",source.FieldKey);command.Parameters.AddWithValue("@weight",source.ScorerWeight);command.Parameters.AddWithValue("@fingerprint",source.Embedding.Identity.EmbeddingSpaceFingerprint);command.Parameters.AddWithValue("@tokens",source.Embedding.Source.TokenCount);command.Parameters.AddWithValue("@start",source.Embedding.Source.CharacterRange.Start);command.Parameters.AddWithValue("@length",source.Embedding.Source.CharacterRange.Length);command.Parameters.AddWithValue("@json",json);await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);}
        await using var vector=new SqlCommand($"INSERT INTO {Q(metadata.VectorTable)}(item_id,item_kind,field_name,fingerprint,knowledge_base_id,collection_id,embedding,record_json,field_weight) VALUES(@item,'document',@field,@fingerprint,@kb,@collection,@embedding,@json,@weight)",connection,transaction);vector.Parameters.AddWithValue("@item",source.ItemId);vector.Parameters.AddWithValue("@field",source.FieldKey);vector.Parameters.AddWithValue("@fingerprint",source.Embedding.Identity.EmbeddingSpaceFingerprint);vector.Parameters.AddWithValue("@kb",source.KnowledgeBaseId);vector.Parameters.AddWithValue("@collection",source.CollectionId);vector.Parameters.Add(new SqlParameter("@embedding",SqlDbTypeExtensions.Vector){Value=new SqlVector<float>(source.Embedding.Vector.ToFloat32())});vector.Parameters.AddWithValue("@json",json);vector.Parameters.AddWithValue("@weight",source.ScorerWeight);await vector.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
    private async Task InsertValueAsync(SqlConnection connection, SqlTransaction transaction, Guid documentId, string key, KnowledgeValue value, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand($"INSERT INTO {Q("sk_document_values")}(document_id,field_key,value_type,text_value,int_value,decimal_value,bool_value,datetime_value,guid_value,decimal_text,decimal_key) VALUES(@doc,@key,@type,@text,@int,NULL,@bool,@datetime,@guid,@decimalText,@decimalKey)", connection, transaction);
        command.Parameters.AddWithValue("@doc", documentId);
        command.Parameters.AddWithValue("@key", key);
        command.Parameters.AddWithValue("@type", (int)value.Type);
        command.Parameters.AddWithValue("@text", (object?)value.Text ?? DBNull.Value);
        command.Parameters.AddWithValue("@int", (object?)value.Int64 ?? DBNull.Value);
        command.Parameters.AddWithValue("@bool", (object?)value.Boolean ?? DBNull.Value);
        command.Parameters.AddWithValue("@datetime", (object?)value.DateTimeOffset ?? DBNull.Value);
        command.Parameters.AddWithValue("@guid", (object?)value.Guid ?? DBNull.Value);
        command.Parameters.AddWithValue("@decimalText", value.Decimal is { } decimalValue ? KnowledgeDecimalEncoding.ToCanonicalText(decimalValue) : DBNull.Value);
        command.Parameters.AddWithValue("@decimalKey", value.Decimal is { } sortValue ? KnowledgeDecimalEncoding.ToSortKey(sortValue) : DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<VectorMetadata> ReadVectorMetadataAsync(SqlConnection connection,CancellationToken cancellationToken){await using var command=new SqlCommand($"SELECT active_vector_table FROM {Q("sk_store_metadata")} WHERE singleton=1",connection);var table=Convert.ToString(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),System.Globalization.CultureInfo.InvariantCulture);if(string.IsNullOrWhiteSpace(table))throw new InvalidOperationException("SemanticKnowledge SQL Server metadata is missing.");return new VectorMetadata(table);}
    private async Task ExecuteAsync(SqlConnection connection,SqlTransaction transaction,string sql,CancellationToken cancellationToken,params (string Name,object Value)[] parameters){await using var command=new SqlCommand(sql,connection,transaction);foreach(var parameter in parameters)command.Parameters.AddWithValue(parameter.Name,parameter.Value);await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);}
    private string Q(string table)=>$"{QI(options.Schema)}.{QI(table)}";private static string QI(string id)=>$"[{id.Replace("]","]]",StringComparison.Ordinal)}]";private sealed record VectorMetadata(string VectorTable);
    private async Task LockCollectionAsync(SqlConnection connection, SqlTransaction transaction, Guid collectionId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand($"SELECT id FROM {Q("sk_collections")} WITH (UPDLOCK,HOLDLOCK) WHERE id=@collection", connection, transaction);
        command.Parameters.AddWithValue("@collection", collectionId);
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null or DBNull)
            throw new InvalidOperationException($"Collection {collectionId} no longer exists.");
    }

    private async Task<Dictionary<Guid, SnapshotDocumentIdentity>> ReadExternalIdentitiesAsync(SqlConnection connection, SqlTransaction transaction, Guid collectionId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand($"SELECT id,knowledge_base_id,collection_id,schema_id,external_id,source_hash FROM {Q("sk_documents")} WHERE collection_id=@collection", connection, transaction);
        command.Parameters.AddWithValue("@collection", collectionId);
        var result = new Dictionary<Guid, SnapshotDocumentIdentity>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var externalId = reader.IsDBNull(4) ? null : reader.GetString(4);
            if (string.IsNullOrWhiteSpace(externalId)) continue;
            var identity = new SnapshotDocumentIdentity(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetGuid(3), externalId, reader.IsDBNull(5) ? null : reader.GetString(5));
            result.Add(identity.Id, identity);
        }
        return result;
    }

    private async Task CaptureBaselineAsync(SqlConnection connection, SqlTransaction transaction, Guid collectionId, Guid snapshotId, CancellationToken cancellationToken)
    {
        var current = await ReadExternalIdentitiesAsync(connection, transaction, collectionId, cancellationToken).ConfigureAwait(false);
        foreach (var batch in current.Keys.Chunk(128))
        {
            var names = Enumerable.Range(0, batch.Length).Select(index => "@baseline" + index).ToArray();
            await using var command = new SqlCommand($"INSERT INTO {Q(BaselineTable)}(snapshot_id,document_id,knowledge_base_id,collection_id,schema_id,external_id,source_hash) SELECT @snapshot,id,knowledge_base_id,collection_id,schema_id,external_id,source_hash FROM {Q("sk_documents")} WHERE id IN ({string.Join(',', names)})", connection, transaction);
            command.Parameters.AddWithValue("@snapshot", snapshotId);
            for (var index = 0; index < batch.Length; index++)
                command.Parameters.AddWithValue(names[index], batch[index]);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ValidateBaselineAsync(SqlConnection connection, SqlTransaction transaction, KnowledgeCollectionSnapshotHandle snapshot, CancellationToken cancellationToken)
    {
        var current = await ReadExternalIdentitiesAsync(connection, transaction, snapshot.CollectionId, cancellationToken).ConfigureAwait(false);
        var baseline = new Dictionary<Guid, SnapshotDocumentIdentity>();
        await using (var command = new SqlCommand($"SELECT document_id,knowledge_base_id,collection_id,schema_id,external_id,source_hash FROM {Q(BaselineTable)} WHERE snapshot_id=@snapshot", connection, transaction))
        {
            command.Parameters.AddWithValue("@snapshot", snapshot.SnapshotId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var identity = new SnapshotDocumentIdentity(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetGuid(3), reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5));
                baseline.Add(identity.Id, identity);
            }
        }
        if (current.Count != baseline.Count || baseline.Any(pair => !current.TryGetValue(pair.Key, out var live) || live != pair.Value))
            throw new InvalidOperationException($"Collection {snapshot.CollectionId} changed after snapshot staging began. No snapshot changes were published; retry synchronization.");
        await using var ownership = new SqlCommand($"SELECT COUNT(*) FROM {Q("sk_documents")} d JOIN {Q(StagingTable)} s ON s.document_id=d.id WHERE s.snapshot_id=@snapshot AND (d.collection_id<>@collection OR d.knowledge_base_id<>@kb OR NOT EXISTS (SELECT 1 FROM {Q(BaselineTable)} b WHERE b.snapshot_id=@snapshot AND b.document_id=d.id))", connection, transaction);
        ownership.Parameters.AddWithValue("@snapshot", snapshot.SnapshotId);
        ownership.Parameters.AddWithValue("@collection", snapshot.CollectionId);
        ownership.Parameters.AddWithValue("@kb", snapshot.KnowledgeBaseId);
        if (Convert.ToInt32(await ownership.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0)
            throw new InvalidOperationException("A staged document ID belongs to a local document, another Collection, or another KnowledgeBase.");
    }

    private async Task DeleteSnapshotRowsAsync(SqlConnection connection, SqlTransaction transaction, Guid snapshotId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand($"DELETE FROM {Q(StagingTable)} WHERE snapshot_id=@snapshot; DELETE FROM {Q(BaselineTable)} WHERE snapshot_id=@snapshot;", connection, transaction);
        command.Parameters.AddWithValue("@snapshot", snapshotId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private sealed record SnapshotDocumentIdentity(Guid Id, Guid KnowledgeBaseId, Guid CollectionId, Guid SchemaId, string ExternalId, string? SourceHash);


}
