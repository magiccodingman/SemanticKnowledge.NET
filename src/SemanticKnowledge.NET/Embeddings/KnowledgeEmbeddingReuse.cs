using System.Security.Cryptography;
using System.Text;
using OnnxTextEmbeddings;

namespace SemanticKnowledge;

/// <summary>
/// Bounded per-store reuse of unchanged field text. Serialized entries prevent callers mutating cached vectors.
/// Entries are isolated by the provider's current embedding-space identity and dimensions.
/// </summary>
internal sealed class KnowledgeEmbeddingReuse(SemanticKnowledgeOptions options, IKnowledgeEmbeddingProvider embeddings)
{
    private sealed record Entry(string Key, string[] Records, long Bytes);
    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<Entry> _lru = new();
    private long _bytes;

    internal async Task<IReadOnlyList<TextEmbedding>> EmbedDocumentAsync(string text, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var budget = options.Embeddings.DocumentCacheSizeBytes;
        if (budget == 0) Clear();
        if (budget == 0 || (long)text.Length * 2 > budget)
            return await embeddings.EmbedDocumentAsync(text, cancellationToken).ConfigureAwait(false);

        var info = await embeddings.GetInfoAsync(cancellationToken).ConfigureAwait(false);
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        var key = $"{info.OutputDimensions}:{info.EmbeddingSpaceFingerprint}:{digest}";
        string[]? cached = null;
        lock (_gate)
        {
            Trim(budget);
            if (_entries.TryGetValue(key, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                cached = node.Value.Records;
            }
        }
        if (cached is not null)
            return cached.Select(record => EmbeddingSerializer.DeserializeJson(record)).ToArray();

        var records = await embeddings.EmbedDocumentAsync(text, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var serialized = new List<string>();
        // Stop preparing cache payloads as soon as this entry cannot fit, rather than duplicating a large corpus.
        var size = checked(256L + key.Length * 2L);
        foreach (var record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var json = EmbeddingSerializer.SerializeJson(record);
            size = checked(size + 32L + json.Length * 2L);
            if (size > budget) return records;
            serialized.Add(json);
        }
        lock (_gate)
        {
            if (_entries.ContainsKey(key)) return records;
            Trim(budget - size);
            var node = _lru.AddFirst(new Entry(key, serialized.ToArray(), size));
            _entries.Add(key, node);
            _bytes += size;
        }
        return records;
    }

    internal void Clear()
    {
        lock (_gate) { _entries.Clear(); _lru.Clear(); _bytes = 0; }
    }

    private void Trim(long target)
    {
        while (_bytes > target && _lru.Last is { } oldest)
        {
            _entries.Remove(oldest.Value.Key);
            _bytes -= oldest.Value.Bytes;
            _lru.RemoveLast();
        }
    }
}
