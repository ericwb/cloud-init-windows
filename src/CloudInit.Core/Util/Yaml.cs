using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace CloudInit.Util;

/// <summary>Loads YAML/JSON into plain objects: Map, List&lt;object?&gt;, string, long, double, bool, byte[], null.</summary>
public static class YamlUtil
{
    static readonly Regex IntRe = new(@"^[-+]?(0|[1-9][0-9_]*)$", RegexOptions.Compiled);
    static readonly Regex OctRe = new(@"^0o?[0-7]+$", RegexOptions.Compiled);
    static readonly Regex HexRe = new(@"^0x[0-9a-fA-F]+$", RegexOptions.Compiled);
    static readonly Regex FloatRe = new(@"^[-+]?(\.[0-9]+|[0-9]+(\.[0-9]*)?)([eE][-+]?[0-9]+)?$", RegexOptions.Compiled);

    public static object? Load(string text)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(text));
        if (stream.Documents.Count == 0) return null;
        return Convert(stream.Documents[0].RootNode);
    }

    /// <summary>Loads a document that must be a mapping; returns an empty map for empty documents.</summary>
    public static Map LoadMap(string text)
    {
        var o = Load(text);
        return o switch
        {
            null => new Map(),
            Map m => m,
            _ => throw new FormatException("expected a YAML mapping at the top level, got " + o.GetType().Name),
        };
    }

    static object? Convert(YamlNode node)
    {
        switch (node)
        {
            case YamlMappingNode map:
                var d = new Map();
                foreach (var kv in map.Children)
                {
                    var key = kv.Key is YamlScalarNode ks ? ks.Value ?? "" : kv.Key.ToString();
                    d[key] = Convert(kv.Value);
                }
                return d;
            case YamlSequenceNode seq:
                return seq.Children.Select(Convert).ToList();
            case YamlScalarNode s:
                return Scalar(s);
            default:
                return null;
        }
    }

    static object? Scalar(YamlScalarNode s)
    {
        var v = s.Value ?? "";
        var tag = s.Tag.IsEmpty ? "" : s.Tag.Value;
        if (tag.EndsWith(":binary", StringComparison.Ordinal) || tag == "!!binary")
            return System.Convert.FromBase64String(Regex.Replace(v, @"\s+", ""));
        if (tag.EndsWith(":str", StringComparison.Ordinal)) return v;
        if (s.Style != ScalarStyle.Plain) return v;
        return InferPlain(v);
    }

    public static object? InferPlain(string v)
    {
        switch (v)
        {
            case "" or "~" or "null" or "Null" or "NULL": return null;
            case "true" or "True" or "TRUE" or "yes" or "Yes" or "YES" or "on" or "On" or "ON": return true;
            case "false" or "False" or "FALSE" or "no" or "No" or "NO" or "off" or "Off" or "OFF": return false;
        }
        if (IntRe.IsMatch(v) && long.TryParse(v.Replace("_", ""), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l)) return l;
        if (HexRe.IsMatch(v)) return System.Convert.ToInt64(v[2..], 16);
        if (OctRe.IsMatch(v)) return System.Convert.ToInt64(v.TrimStart('0').TrimStart('o') is { Length: > 0 } o ? o : "0", 8);
        if (FloatRe.IsMatch(v) && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var f)) return f;
        return v;
    }
}

public static class JsonUtil
{
    public static object? Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return ToPlain(doc.RootElement);
    }

    public static object? ToPlain(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Object => e.EnumerateObject().ToDictionary(p => p.Name, p => ToPlain(p.Value)),
        JsonValueKind.Array => e.EnumerateArray().Select(ToPlain).ToList(),
        JsonValueKind.String => e.GetString(),
        JsonValueKind.Number => e.TryGetInt64(out var l) ? l : (object)e.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

    public static string Serialize(object? value) => JsonSerializer.Serialize(Normalize(value), Pretty);

    // System.Text.Json cannot serialise object-typed byte[] members usefully; make them base64 strings.
    static object? Normalize(object? v) => v switch
    {
        Map m => m.ToDictionary(k => k.Key, k => Normalize(k.Value)),
        List<object?> l => l.Select(Normalize).ToList(),
        byte[] b => System.Convert.ToBase64String(b),
        _ => v,
    };
}

/// <summary>Typed accessors over loosely typed config values.</summary>
public static class Cfg
{
    public static object? Get(this Map? d, string key) => d != null && d.TryGetValue(key, out var v) ? v : null;

    public static bool Has(this Map? d, string key) => d != null && d.ContainsKey(key);

    public static Map? Dict(object? o) => o as Map;

    public static List<object?>? List(object? o) => o as List<object?>;

    public static string? Str(object? o) => o switch
    {
        null => null,
        string s => s,
        bool b => b ? "true" : "false",
        byte[] bytes => System.Text.Encoding.UTF8.GetString(bytes),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => o.ToString(),
    };

    public static bool? Bool(object? o) => o switch
    {
        null => null,
        bool b => b,
        long l => l != 0,
        string s => s.Trim().ToLowerInvariant() switch
        {
            "true" or "yes" or "on" or "1" => true,
            "false" or "no" or "off" or "0" => false,
            _ => null,
        },
        _ => null,
    };

    public static long? Int(object? o) => o switch
    {
        long l => l,
        double d => (long)d,
        string s when long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) => l,
        _ => null,
    };

    /// <summary>A scalar becomes a one-item list; a list becomes its items as strings; null becomes empty.</summary>
    public static List<string> StrList(object? o) => o switch
    {
        null => new List<string>(),
        List<object?> l => l.Where(x => x != null).Select(x => Str(x)!).ToList(),
        _ => new List<string> { Str(o)! },
    };

    public static string? GetStr(this Map? d, string key) => Str(d.Get(key));
    public static bool GetBool(this Map? d, string key, bool dflt) => Bool(d.Get(key)) ?? dflt;
    public static Map? GetDict(this Map? d, string key) => Dict(d.Get(key));
    public static List<object?>? GetList(this Map? d, string key) => List(d.Get(key));

    public static object? DeepCopy(object? o) => o switch
    {
        Map m => m.ToDictionary(k => k.Key, k => DeepCopy(k.Value)),
        List<object?> l => l.Select(DeepCopy).ToList(),
        _ => o,
    };
}
