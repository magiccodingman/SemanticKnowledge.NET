namespace SemanticKnowledge.Tests;

public sealed class FilterAuditTests
{
    [Fact]
    public void Missing_typed_null_and_empty_sets_follow_one_boolean_truth_table()
    {
        var document = new KnowledgeDocumentRecord
        {
            Id = Guid.NewGuid(), KnowledgeBaseId = Guid.NewGuid(), CollectionId = Guid.NewGuid(), SchemaId = Guid.NewGuid(),
            Title = "Active", Tags = ["Approved"],
            Values = new Dictionary<string, KnowledgeValue> { ["status"] = KnowledgeValue.From("Active"), ["null_text"] = KnowledgeValue.From((string?)null) }
        };
        (KnowledgeFilter Filter, bool Expected)[] cases =
        [
            (KnowledgeFilters.Eq("status", KnowledgeValue.From("active")), true),
            (KnowledgeFilters.HasTag("approved"), true),
            (KnowledgeFilters.Eq("missing", KnowledgeValue.From("x")), false),
            (KnowledgeFilters.Ne("missing", KnowledgeValue.From("x")), true),
            (KnowledgeFilters.Not(KnowledgeFilters.Eq("missing", KnowledgeValue.From("x"))), true),
            (KnowledgeFilters.In("status"), false),
            (KnowledgeFilters.In("missing"), false),
            (KnowledgeFilters.In("status", KnowledgeValue.From(1L), KnowledgeValue.From("ACTIVE")), true),
            (KnowledgeFilters.IsNull("missing"), true),
            (KnowledgeFilters.IsNull("null_text"), false),
            (KnowledgeFilters.IsNotNull("null_text"), true),
            (KnowledgeFilters.Eq("null_text", KnowledgeValue.From((string?)null)), true),
            (KnowledgeFilters.Ne("null_text", KnowledgeValue.From("x")), true),
            (KnowledgeFilters.Lt("null_text", KnowledgeValue.From("x")), false),
            (KnowledgeFilters.Gt("status", KnowledgeValue.From((string?)null)), false),
            (KnowledgeFilters.Eq("status", KnowledgeValue.From(1L)), false),
            (KnowledgeFilters.Ne("status", KnowledgeValue.From(1L)), true),
            (KnowledgeFilters.And(), true),
            (KnowledgeFilters.Or(), false)
        ];
        foreach (var item in cases) Assert.Equal(item.Expected, KnowledgeFilterEvaluator.Matches(item.Filter, document));
    }
}
