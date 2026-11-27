namespace SuaveApi.Helpers;

/// <summary>
/// Dapper's dynamic query results (Dapper.SqlMapper.DapperRow) have no real CLR properties for
/// System.Text.Json's reflection-based serializer to find, so returning them directly from
/// Results.Json() would silently serialize every row as an empty "{}" object. Casting each row to
/// IDictionary&lt;string, object&gt; (which DapperRow implements) and copying it into a plain
/// Dictionary makes it serialize correctly, with the exact snake_case column names script.js expects.
/// </summary>
public static class JsonHelpers
{
    public static List<Dictionary<string, object?>> ToDictList(IEnumerable<dynamic> rows)
    {
        var list = new List<Dictionary<string, object?>>();
        foreach (var row in rows)
        {
            var dict = (IDictionary<string, object>)row;
            list.Add(dict.ToDictionary(kv => kv.Key, kv => (object?)kv.Value));
        }
        return list;
    }
}
