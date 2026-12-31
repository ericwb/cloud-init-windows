namespace CloudInit.UserData;

/// <summary>
/// cloud-init's config merging. The default ("list()+dict()+str()") recurses into dicts and lets the
/// newer value win for everything else. Options: list(append|prepend|no_replace), dict(replace|
/// recurse_array|recurse_str|allow_delete), str(append).
/// </summary>
public sealed class ConfigMerger
{
    readonly HashSet<string> _list = new(), _dict = new(), _str = new();

    public ConfigMerger(object? spec = null)
    {
        switch (spec)
        {
            case string s:
                foreach (var part in s.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var open = part.IndexOf('(');
                    var name = open < 0 ? part : part[..open];
                    var opts = open < 0 ? "" : part[(open + 1)..].TrimEnd(')');
                    Add(name, opts.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                }
                break;
            case List<object?> l:
                foreach (var item in l)
                    if (item is Map m) Add(m.GetStr("name") ?? "", Cfg.StrList(m.Get("settings")));
                break;
        }
    }

    void Add(string name, IEnumerable<string> opts)
    {
        var target = name.Trim().ToLowerInvariant() switch { "list" => _list, "dict" => _dict, "str" => _str, _ => null };
        if (target != null) foreach (var o in opts) target.Add(o.ToLowerInvariant());
    }

    /// <summary>The merge spec a config document asks for, from its merge_how or merge_type key.</summary>
    public static object? SpecOf(Map cfg) => cfg.Get("merge_how") ?? cfg.Get("merge_type");

    /// <summary>Returns a new map; neither input is modified.</summary>
    public Map Merge(Map older, Map newer) => (Map)MergeValue(Cfg.DeepCopy(older), Cfg.DeepCopy(newer), true)!;

    public static Map MergeDefault(Map older, Map newer) => new ConfigMerger().Merge(older, newer);

    object? MergeValue(object? older, object? newer, bool top)
    {
        if (older is Map om && newer is Map nm)
        {
            if (!top && _dict.Contains("replace")) return nm;
            foreach (var kv in nm)
            {
                if (!om.TryGetValue(kv.Key, out var existing)) { om[kv.Key] = kv.Value; continue; }
                if (kv.Value == null && _dict.Contains("allow_delete")) { om.Remove(kv.Key); continue; }
                om[kv.Key] = existing switch
                {
                    Map when kv.Value is Map => MergeValue(existing, kv.Value, false),
                    List<object?> when kv.Value is List<object?> && (_dict.Contains("recurse_array") || _dict.Contains("recurse_list") || _list.Count > 0)
                        => MergeValue(existing, kv.Value, false),
                    string when kv.Value is string && (_dict.Contains("recurse_str") || _str.Count > 0) => MergeValue(existing, kv.Value, false),
                    _ => kv.Value,
                };
            }
            return om;
        }
        if (older is List<object?> ol && newer is List<object?> nl)
        {
            if (_list.Contains("append")) { ol.AddRange(nl); return ol; }
            if (_list.Contains("prepend")) { nl.AddRange(ol); return nl; }
            if (_list.Contains("no_replace")) return ol;
            return nl;
        }
        if (older is string os && newer is string ns)
            return _str.Contains("append") ? os + ns : ns;
        return newer;
    }
}
