# Filtering

Filters are a provider-neutral AST compiled into parameterized backend SQL. Filtering occurs inside SQLite/PostgreSQL/SQL Server before final semantic result selection.

```csharp
var filter = KnowledgeFilters.And(
    KnowledgeFilters.Gte("level", KnowledgeValue.From(5L)),
    KnowledgeFilters.Eq("alive", KnowledgeValue.From(true)),
    KnowledgeFilters.HasTag("npc"));

var hits = await store.SearchAsync("dangerous spellcaster", new KnowledgeSearchRequest
{
    KnowledgeBaseId = kb.Id,
    Filter = filter,
    Top = 20
});
```

Supported leaf operations include equality/inequality, numeric/date ordering, `In`, null checks, and tag containment. Boolean composition supports AND, OR, and NOT.

Typed filter helpers are available when your application defines a typed schema model. They inspect member-access expression trees and translate them to field keys; they never invoke `Expression.Compile()`.

Do not interpolate field names or values into provider SQL yourself. Dynamic logical field keys are data and are handled through the stable EAV schema and parameterized provider compilers.

## Consistent value and missing-field semantics

All three providers apply these rules before candidate selection; the same rules apply to `PostWhere` in memory:

| Case | Result |
| --- | --- |
| Missing custom field compared with `Eq`, `In`, or an ordering operator | False |
| Missing custom field compared with `Ne` | True |
| `Ne(field, value)` | The Boolean complement of `Eq(field, value)` |
| `In(field)` with no values | False, including custom fields |
| Value types differ | Equality/order is false; inequality is true |
| Present typed-null value compared with an equal typed-null value | Equal |
| An ordering comparison with a typed-null operand | False |
| `IsNull` / `IsNotNull` on a custom field | Field absent / field present |
| Empty `And()` / `Or()` | True / false |

A present text field containing null is still a present field. Use `Eq(field, KnowledgeValue.From((string?)null))` to test that value explicitly. `In` follows equality semantics, including typed nulls and mixed value types. Tags use `HasTag`; scalar tag comparisons are rejected consistently.

Text and tag comparisons ignore ASCII case. SQL uses explicit binary comparison after the backend's uppercase operation so default accent-insensitive database collations cannot broaden equality. In-memory text comparisons use `OrdinalIgnoreCase`. Non-ASCII case folding and text ordering can still differ by backend/locale; SQLite's built-in uppercase operation is ASCII-only. For portable identifiers requiring exact Unicode matching, normalize the application identifier to a stable ASCII key at ingestion and filter that key. Do not use a postfilter to compensate for an eligibility predicate that already discarded candidates.

SQLite and SQL Server decimal predicates compare the exact canonical decimal sort key maintained by the provider. PostgreSQL uses native `numeric`.
