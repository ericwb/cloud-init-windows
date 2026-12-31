using System.Text.RegularExpressions;

namespace CloudInit.UserData;

/// <summary>Variable substitution for "## template: jinja" user-data. Only {{ dotted.path }} is supported.</summary>
public static class JinjaLite
{
    public const string Header = "## template: jinja";
    static readonly Regex Expr = new(@"\{\{\s*([A-Za-z_][\w\.\-]*)\s*\}\}", RegexOptions.Compiled);

    public static bool HasHeader(string text) => text.TrimStart().StartsWith(Header, StringComparison.OrdinalIgnoreCase);

    public static string StripHeader(string text)
    {
        var t = text.TrimStart();
        var nl = t.IndexOf('\n');
        return nl < 0 ? "" : t[(nl + 1)..];
    }

    public static string Render(string text, Map vars, ILog log)
    {
        if (text.Contains("{%", StringComparison.Ordinal))
            log.Warn("jinja: control statements ({% ... %}) are not supported and are left as is");
        return Expr.Replace(text, m =>
        {
            var value = Lookup(vars, m.Groups[1].Value);
            if (value != null) return Cfg.Str(value) ?? "";
            log.Warn($"jinja: undefined variable '{m.Groups[1].Value}'");
            return "CI_MISSING_JINJA_VAR/" + m.Groups[1].Value;
        });
    }

    static object? Lookup(Map vars, string path)
    {
        object? cur = vars;
        foreach (var seg in path.Split('.'))
        {
            if (cur is not Map m) return null;
            if (!m.TryGetValue(seg, out cur) && !m.TryGetValue(seg.Replace('_', '-'), out cur)) return null;
        }
        return cur is Map or List<object?> ? null : cur;
    }
}
