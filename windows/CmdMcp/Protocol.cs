using System.Globalization;
using System.Text.Json;

namespace CmdMcp;

/// <summary>Report a tool failure as isError.</summary>
internal sealed class ToolError(string message) : Exception(message);

internal enum Kind { Str, Int, StrictInt, Bool, StrictBool, StrList, StrictIntList, StrMap, EventList }

internal sealed record ArgSpec(string Name, Kind Kind, bool Required = false);

/// <summary>Validate tool arguments against the schema.</summary>
internal sealed class Args
{
    private readonly Dictionary<string, object?> _values = new();
    public bool Has(string name) => _values.TryGetValue(name, out var v) && v is not null;
    public string? Str(string name) => _values.GetValueOrDefault(name) as string;
    public long? Int(string name) => _values.GetValueOrDefault(name) as long?;
    public bool Bool(string name, bool dflt) => _values.GetValueOrDefault(name) is bool b ? b : dflt;
    public List<string>? StrList(string name) => _values.GetValueOrDefault(name) as List<string>;
    public List<long>? IntList(string name) => _values.GetValueOrDefault(name) as List<long>;
    public Dictionary<string, string>? StrMap(string name) => _values.GetValueOrDefault(name) as Dictionary<string, string>;
    public List<Dictionary<string, long>>? Events(string name) => _values.GetValueOrDefault(name) as List<Dictionary<string, long>>;

    public static Args Validate(string tool, IReadOnlyList<ArgSpec> specs, JsonElement? arguments)
    {
        var result = new Args();
        var errors = new List<string>();
        JsonElement obj = arguments ?? default;
        bool isObject = arguments is { ValueKind: JsonValueKind.Object };
        foreach (var spec in specs)
        {
            if (!isObject || !obj.TryGetProperty(spec.Name, out var value))
            {
                if (spec.Required)
                    errors.Add($"{spec.Name}\n  Field required [type=missing, input_value={Describe(isObject ? obj : default)}, input_type=dict]");
                continue;
            }
            if (value.ValueKind == JsonValueKind.Null && !spec.Required) continue; // All optional parameters accept null.
            string? problem = Coerce(spec, value, out var converted);
            if (problem is not null) errors.Add($"{spec.Name}\n  {problem} [input_value={Describe(value)}, input_type={TypeName(value)}]");
            else result._values[spec.Name] = converted;
        }
        if (errors.Count > 0)
            throw new ToolError($"{errors.Count} validation error{(errors.Count == 1 ? "" : "s")} for {tool}Arguments\n{string.Join("\n", errors)}");
        return result;
    }

    private static string? Coerce(ArgSpec spec, JsonElement v, out object? value)
    {
        value = null;
        switch (spec.Kind)
        {
            case Kind.Str:
                if (v.ValueKind != JsonValueKind.String) return "Input should be a valid string";
                value = v.GetString(); return null;
            case Kind.Int:
                return LaxInt(v, out value);
            case Kind.StrictInt:
                if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt64(out long si)) return "Input should be a valid integer";
                value = si; return null;
            case Kind.Bool:
                if (v.ValueKind is JsonValueKind.True or JsonValueKind.False) { value = v.GetBoolean(); return null; }
                if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long bi) && bi is 0 or 1) { value = bi == 1; return null; }
                if (v.ValueKind == JsonValueKind.String && ParseBoolWord(v.GetString()!, out bool bw)) { value = bw; return null; }
                return "Input should be a valid boolean";
            case Kind.StrictBool:
                if (v.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return "Input should be a valid boolean";
                value = v.GetBoolean(); return null;
            case Kind.StrList:
            {
                if (v.ValueKind != JsonValueKind.Array) return "Input should be a valid list";
                var list = new List<string>();
                int i = 0;
                foreach (var item in v.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String) return $"[index {i}] Input should be a valid string";
                    list.Add(item.GetString()!); i++;
                }
                value = list; return null;
            }
            case Kind.StrictIntList:
            {
                if (v.ValueKind != JsonValueKind.Array) return "Input should be a valid list";
                var list = new List<long>();
                int i = 0;
                foreach (var item in v.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt64(out long n)) return $"[index {i}] Input should be a valid integer";
                    list.Add(n); i++;
                }
                value = list; return null;
            }
            case Kind.StrMap:
            {
                if (v.ValueKind != JsonValueKind.Object) return "Input should be a valid dictionary";
                var map = new Dictionary<string, string>();
                foreach (var p in v.EnumerateObject())
                {
                    if (p.Value.ValueKind != JsonValueKind.String) return $"[key {p.Name}] Input should be a valid string";
                    map[p.Name] = p.Value.GetString()!;
                }
                value = map; return null;
            }
            case Kind.EventList:
            {
                if (v.ValueKind != JsonValueKind.Array) return "Input should be a valid list";
                var list = new List<Dictionary<string, long>>();
                int i = 0;
                foreach (var item in v.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) return $"[index {i}] Input should be a valid dictionary";
                    var map = new Dictionary<string, long>();
                    foreach (var p in item.EnumerateObject())
                    {
                        string? problem = LaxInt(p.Value, out var n);
                        if (problem is not null) return $"[index {i}] {problem}";
                        map[p.Name] = (long)n!;
                    }
                    list.Add(map); i++;
                }
                value = list; return null;
            }
        }
        return "Unsupported";
    }

    private static string? LaxInt(JsonElement v, out object? value)
    {
        value = null;
        switch (v.ValueKind)
        {
            case JsonValueKind.Number:
                if (v.TryGetInt64(out long n)) { value = n; return null; }
                if (v.TryGetDouble(out double d) && d == Math.Floor(d) && Math.Abs(d) < 9e15) { value = (long)d; return null; }
                return "Input should be a valid integer, got a number with a fractional part";
            case JsonValueKind.True: value = 1L; return null;
            case JsonValueKind.False: value = 0L; return null;
            case JsonValueKind.String:
                if (long.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long s)) { value = s; return null; }
                return "Input should be a valid integer, unable to parse string as an integer";
        }
        return "Input should be a valid integer";
    }

    private static bool ParseBoolWord(string s, out bool value)
    {
        switch (s.ToLowerInvariant())
        {
            case "true" or "t" or "yes" or "y" or "on" or "1": value = true; return true;
            case "false" or "f" or "no" or "n" or "off" or "0": value = false; return true;
        }
        value = false; return false;
    }

    private static string TypeName(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.String => "str", JsonValueKind.Number => v.TryGetInt64(out _) ? "int" : "float",
        JsonValueKind.True or JsonValueKind.False => "bool", JsonValueKind.Array => "list",
        JsonValueKind.Object => "dict", _ => "NoneType",
    };

    private static string Describe(JsonElement v)
    {
        if (v.ValueKind == JsonValueKind.Undefined) return "{}";
        string raw = v.GetRawText();
        return raw.Length > 60 ? raw[..57] + "..." : raw;
    }
}
