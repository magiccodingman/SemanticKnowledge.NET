namespace SemanticKnowledge.Tests;

public sealed class StorageAuditDecimalEncodingTests
{
    [Fact]
    public void Canonical_decimal_round_trips_and_ordinal_keys_preserve_full_numeric_order()
    {
        decimal[] values = [decimal.MinValue, -9007199254740993m, -1234567890.123456789m, -1m, -0.0000000000000000000000000001m, 0m, 0.0000000000000000000000000001m, 1m, 1234567890.123456789m, 9007199254740993m, decimal.MaxValue];
        foreach (var value in values)
        {
            Assert.Equal(value, KnowledgeDecimalEncoding.Parse(KnowledgeDecimalEncoding.ToCanonicalText(value)));
            Assert.Equal(58, KnowledgeDecimalEncoding.ToSortKey(value).Length);
        }
        Assert.Equal(values, values.OrderBy(KnowledgeDecimalEncoding.ToSortKey, StringComparer.Ordinal).ToArray());
        Assert.Equal(KnowledgeDecimalEncoding.ToSortKey(1m), KnowledgeDecimalEncoding.ToSortKey(1.0000000000000000000000000000m));
        Assert.Equal(KnowledgeDecimalEncoding.ToSortKey(0m), KnowledgeDecimalEncoding.ToSortKey(new decimal(0, 0, 0, true, 28)));
    }
}
