using Microsoft.Data.Sqlite;

namespace SemanticKnowledge.Sqlite;

internal sealed record SqliteCompiledFilter(string Sql, IReadOnlyList<SqliteParameter> Parameters);

internal static class SqliteFilterCompiler
{
    public static SqliteCompiledFilter Compile(KnowledgeFilter? filter)
    {
        if (filter is null) return new SqliteCompiledFilter("1=1", Array.Empty<SqliteParameter>());
        var parameters = new List<SqliteParameter>();
        var state = new ParameterState();
        return new SqliteCompiledFilter(CompileNode(filter, parameters, state), parameters);
    }

    private static string CompileNode(KnowledgeFilter filter, List<SqliteParameter> parameters, ParameterState state) => filter switch
    {
        KnowledgeAndFilter and => Join(and.Filters, "AND", parameters, state),
        KnowledgeOrFilter or => Join(or.Filters, "OR", parameters, state),
        KnowledgeNotFilter not => $"NOT ({CompileNode(not.Filter, parameters, state)})",
        KnowledgeComparisonFilter comparison => CompileComparison(comparison, parameters, state),
        _ => throw new NotSupportedException($"Unsupported filter type {filter.GetType().Name}.")
    };

    private static string Join(IReadOnlyList<KnowledgeFilter> filters, string op, List<SqliteParameter> parameters, ParameterState state)
    {
        if (filters.Count == 0) return op == "AND" ? "1=1" : "1=0";
        return "(" + string.Join($" {op} ", filters.Select(filter => CompileNode(filter, parameters, state))) + ")";
    }

    private static string CompileComparison(KnowledgeComparisonFilter filter, List<SqliteParameter> parameters, ParameterState state)
    {
        var fieldKey = KnowledgeSchemaBuilder.NormalizeKey(filter.FieldKey);
        if (filter.Operator == KnowledgeFilterOperator.TagContains)
        {
            var tag = filter.Value ?? throw new InvalidOperationException("TagContains requires a text value.");
            if (tag.Type != KnowledgeFieldType.Text || tag.Text is null) throw new InvalidOperationException("TagContains requires a text value.");
            var predicate = ScalarPredicate("t.tag", KnowledgeFilterOperator.Equal, tag, parameters, state);
            return $"EXISTS (SELECT 1 FROM sk_document_tags t WHERE t.document_id=d.id AND ({predicate}))";
        }
        if (fieldKey == KnowledgeSystemFields.Tags) throw new NotSupportedException("Use KnowledgeFilters.HasTag for tag filtering.");
        if (filter.Operator == KnowledgeFilterOperator.In)
        {
            var values = filter.Values ?? throw new InvalidOperationException("IN requires values.");
            if (values.Count == 0) return "1=0";
            // Equality expansion preserves typed null and mixed-type semantics of the in-memory evaluator.
            return "(" + string.Join(" OR ", values.Select(candidate => CompileComparison(filter with { Operator = KnowledgeFilterOperator.Equal, Value = candidate, Values = null }, parameters, state))) + ")";
        }
        if (filter.Operator == KnowledgeFilterOperator.NotEqual)
            return $"NOT ({CompileComparison(filter with { Operator = KnowledgeFilterOperator.Equal }, parameters, state)})";

        if (fieldKey is KnowledgeSystemFields.Title or KnowledgeSystemFields.Description)
        {
            var column = fieldKey == KnowledgeSystemFields.Title ? "d.title" : "d.description";
            if (filter.Operator == KnowledgeFilterOperator.IsNull) return $"{column} IS NULL";
            if (filter.Operator == KnowledgeFilterOperator.IsNotNull) return $"{column} IS NOT NULL";
            var expected = filter.Value ?? throw new InvalidOperationException("Comparison requires a value.");
            if (expected.Type != KnowledgeFieldType.Text) return "1=0";
            var predicate = ScalarPredicate(column, filter.Operator, expected, parameters, state);
            return $"COALESCE(({predicate}), 0)";
        }

        var fieldParameter = "$sk_f" + state.Next();
        parameters.Add(new SqliteParameter(fieldParameter, fieldKey));
        var scope = $"v.document_id=d.id AND v.field_key={fieldParameter}";
        // IsNull intentionally means absence of a custom field, independently of a present typed-null value.
        if (filter.Operator == KnowledgeFilterOperator.IsNull) return $"NOT EXISTS (SELECT 1 FROM sk_document_values v WHERE {scope})";
        if (filter.Operator == KnowledgeFilterOperator.IsNotNull) return $"EXISTS (SELECT 1 FROM sk_document_values v WHERE {scope})";
        var value = filter.Value ?? throw new InvalidOperationException($"Filter {filter.Operator} requires a value.");
        var predicateSql = ScalarPredicate("v." + ValueColumn(value.Type), filter.Operator, value, parameters, state);
        return $"EXISTS (SELECT 1 FROM sk_document_values v WHERE {scope} AND v.value_type={(int)value.Type} AND ({predicateSql}))";
    }

    private static string ScalarPredicate(string column, KnowledgeFilterOperator op, KnowledgeValue value, List<SqliteParameter> parameters, ParameterState state)
    {
        if (value.ToObject() is null) return op == KnowledgeFilterOperator.Equal ? $"{column} IS NULL" : "1=0";
        var parameter = Add(parameters, state, value);
        if (value.Type == KnowledgeFieldType.Text)
        {
            return $"UPPER({column}) COLLATE BINARY {Operator(op)} UPPER({parameter}) COLLATE BINARY";
        }
        if (value.Type == KnowledgeFieldType.Decimal)
            return $"{column} COLLATE BINARY {Operator(op)} {parameter} COLLATE BINARY";
        return $"{column} {Operator(op)} {parameter}";
    }

    private static string Add(List<SqliteParameter> parameters, ParameterState state, KnowledgeValue value)
    {
        var name = "$sk_p" + state.Next();
        var parameter = new SqliteParameter(name, value.ToObject() ?? DBNull.Value);
        if (value.Type == KnowledgeFieldType.Boolean && value.Boolean is { } boolean) parameter.Value = boolean ? 1 : 0;
        if (value.Type == KnowledgeFieldType.DateTimeOffset && value.DateTimeOffset is { } dateTime) parameter.Value = dateTime.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        if (value.Type == KnowledgeFieldType.Guid && value.Guid is { } guid) parameter.Value = guid.ToString("D");
        if (value.Type == KnowledgeFieldType.Decimal && value.Decimal is { } number) parameter.Value = KnowledgeDecimalEncoding.ToSortKey(number);
        parameters.Add(parameter);
        return name;
    }

    private static string ValueColumn(KnowledgeFieldType type) => type switch
    {
        KnowledgeFieldType.Text => "text_value", KnowledgeFieldType.Int64 => "int_value", KnowledgeFieldType.Decimal => "decimal_key",
        KnowledgeFieldType.Boolean => "bool_value", KnowledgeFieldType.DateTimeOffset => "datetime_value", KnowledgeFieldType.Guid => "guid_value",
        _ => throw new NotSupportedException($"Unsupported field type {type}.")
    };
    private static string Operator(KnowledgeFilterOperator op) => op switch
    {
        KnowledgeFilterOperator.Equal => "=", KnowledgeFilterOperator.LessThan => "<", KnowledgeFilterOperator.LessThanOrEqual => "<=",
        KnowledgeFilterOperator.GreaterThan => ">", KnowledgeFilterOperator.GreaterThanOrEqual => ">=",
        _ => throw new NotSupportedException($"Operator {op} is not valid for a scalar comparison.")
    };
    private sealed class ParameterState { private int _value; public int Next() => _value++; }
}
