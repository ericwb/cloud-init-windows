using System.Text;
using System.Text.RegularExpressions;
using CloudInit.DataSources;

namespace CloudInit.UserData;

public enum ScriptFrequency { PerInstance, PerBoot, PerOnce }

public sealed record ScriptPart(string FileName, byte[] Content, ScriptFrequency Frequency = ScriptFrequency.PerInstance);

public sealed class ProcessedData
{
    public Map CloudConfig { get; set; } = new();
    public List<ScriptPart> Scripts { get; } = new();
    public List<ScriptPart> BootHooks { get; } = new();
}

/// <summary>Turns raw user-data or vendor-data into a merged cloud-config plus scripts and boothooks.</summary>
public sealed class UserDataProcessor
{
    const int MaxDepth = 10;
    readonly IHttp _http;
    readonly ILog _log;
    readonly Map _jinjaVars;
    readonly HashSet<string> _included = new();
    int _partNumber;

    public UserDataProcessor(IHttp http, ILog log, Map? jinjaVars = null)
    {
        _http = http;
        _log = log;
        _jinjaVars = jinjaVars ?? new Map();
    }

    public ProcessedData Process(byte[]? raw)
    {
        var result = new ProcessedData();
        if (raw is { Length: > 0 }) HandleBlob(result, raw, null, null, null, 0);
        return result;
    }

    void HandleBlob(ProcessedData result, byte[] raw, string? contentType, string? fileName, object? mergeSpec, int depth)
    {
        if (depth > MaxDepth) { _log.Warn("user-data: nesting too deep, ignoring part"); return; }
        if (DataUtil.IsGzip(raw))
        {
            try { raw = DataUtil.Gunzip(raw); }
            catch (InvalidDataException e) { _log.Warn("user-data: cannot decompress gzip part: " + e.Message); return; }
        }
        var text = Encoding.UTF8.GetString(raw).TrimStart('\uFEFF');

        if (contentType == null && Mime.LooksLikeMime(text))
        {
            HandleMime(result, Mime.Parse(text), depth + 1);
            return;
        }

        if (JinjaLite.HasHeader(text) || contentType == "text/jinja2")
        {
            text = JinjaLite.Render(JinjaLite.HasHeader(text) ? JinjaLite.StripHeader(text) : text, _jinjaVars, _log);
            raw = Encoding.UTF8.GetBytes(text);
            if (contentType == "text/jinja2") contentType = null;
        }

        var kind = Classify(contentType, text);
        // Containers (archives, includes) are not parts themselves; only leaves are numbered.
        if (kind is not ("cloud-config-archive" or "include")) _partNumber++;
        switch (kind)
        {
            case "cloud-config":
                AddCloudConfig(result, text, mergeSpec);
                break;
            case "cloud-config-archive":
                HandleArchive(result, text, depth);
                break;
            case "include":
                HandleInclude(result, text, depth);
                break;
            case "boothook":
                // The marker line is not valid batch or PowerShell, so drop it; the rest decides the interpreter.
                var hook = FirstLine(text).StartsWith("#cloud-boothook", StringComparison.OrdinalIgnoreCase)
                    ? text.TrimStart()[(text.TrimStart().IndexOf('\n') + 1)..] : text;
                result.BootHooks.Add(new ScriptPart(ScriptName(fileName, hook, ".cmd"), Encoding.UTF8.GetBytes(hook), ScriptFrequency.PerBoot));
                break;
            case "script":
            case "script-per-boot":
            case "script-per-once":
                var freq = kind == "script-per-boot" ? ScriptFrequency.PerBoot : kind == "script-per-once" ? ScriptFrequency.PerOnce : ScriptFrequency.PerInstance;
                var dflt = contentType switch { "text/x-powershell" => ".ps1", "text/x-cmd" => ".cmd", _ => "" };
                result.Scripts.Add(new ScriptPart(ScriptName(fileName, text, dflt), raw, freq));
                break;
            case "ec2-tags":
                HandleEc2Tags(result, text);
                break;
            case "unsupported":
                _log.Warn($"user-data: part type '{contentType ?? FirstLine(text)}' is not supported on Windows, ignoring");
                break;
            default:
                _log.Warn($"user-data: unrecognised part starting with '{Truncate(FirstLine(text), 40)}', ignoring");
                break;
        }
    }

    void HandleMime(ProcessedData result, MimePart part, int depth)
    {
        if (part.IsMultipart)
        {
            foreach (var p in part.Parts) HandleMime(result, p, depth + 1);
            return;
        }
        if (part.Body.Length == 0) return;
        HandleBlob(result, part.Body, part.ContentType, part.FileName, part.HeaderValue("X-Merge-Type") ?? part.HeaderValue("Merge-Type"), depth);
    }

    static string FirstLine(string text)
    {
        var t = text.TrimStart();
        var nl = t.IndexOf('\n');
        return (nl < 0 ? t : t[..nl]).TrimEnd('\r').Trim();
    }

    static string Truncate(string s, int n) => s.Length <= n ? s : s[..n];

    /// <summary>Decides how to handle a part from its declared MIME type, falling back to its first line.</summary>
    public static string Classify(string? contentType, string text)
    {
        switch (contentType)
        {
            case "text/cloud-config": return "cloud-config";
            case "text/cloud-config-archive": return "cloud-config-archive";
            case "text/x-include-url" or "text/x-include-once-url": return "include";
            case "text/cloud-boothook": return "boothook";
            case "text/x-shellscript" or "text/x-powershell" or "text/x-cmd": return "script";
            case "text/x-shellscript-per-boot": return "script-per-boot";
            case "text/x-shellscript-per-instance": return "script";
            case "text/x-shellscript-per-once": return "script-per-once";
            case "text/part-handler" or "text/upstart-job": return "unsupported";
        }
        var first = FirstLine(text);
        var lower = first.ToLowerInvariant();
        if (lower.StartsWith("#cloud-config-archive")) return "cloud-config-archive";
        if (lower.StartsWith("#cloud-config")) return "cloud-config";
        if (lower.StartsWith("#cloud-boothook")) return "boothook";
        if (lower.StartsWith("#include")) return "include";
        if (lower.StartsWith("#part-handler") || lower.StartsWith("#upstart-job")) return "unsupported";
        if (lower.StartsWith("#ps1") || lower.StartsWith("rem cmd") || lower.StartsWith("#!")) return "script";
        if (lower.StartsWith("<powershell>") || lower.StartsWith("<script>") || lower.StartsWith("<persist>")) return "ec2-tags";
        return "unknown";
    }

    void AddCloudConfig(ProcessedData result, string text, object? mergeSpec)
    {
        Map cfg;
        try { cfg = YamlUtil.LoadMap(text); }
        catch (Exception e) when (e is YamlDotNet.Core.YamlException or FormatException)
        {
            _log.Error("user-data: invalid cloud-config YAML: " + e.Message);
            return;
        }
        var spec = ConfigMerger.SpecOf(cfg) ?? mergeSpec;
        cfg.Remove("merge_how");
        cfg.Remove("merge_type");
        result.CloudConfig = new ConfigMerger(spec).Merge(result.CloudConfig, cfg);
    }

    void HandleArchive(ProcessedData result, string text, int depth)
    {
        object? doc;
        try { doc = YamlUtil.Load(text); }
        catch (YamlDotNet.Core.YamlException e) { _log.Error("user-data: invalid cloud-config-archive: " + e.Message); return; }
        if (doc is not List<object?> items) { _log.Warn("user-data: cloud-config-archive must be a list"); return; }
        foreach (var item in items)
        {
            switch (item)
            {
                case string s:
                    HandleBlob(result, Encoding.UTF8.GetBytes(s), null, null, null, depth + 1);
                    break;
                case Map m when m.Get("content") != null:
                    var content = m["content"] is byte[] b ? b : Encoding.UTF8.GetBytes(Cfg.Str(m["content"]) ?? "");
                    HandleBlob(result, content, m.GetStr("type")?.ToLowerInvariant(), m.GetStr("filename"), ConfigMerger.SpecOf(m), depth + 1);
                    break;
            }
        }
    }

    void HandleInclude(ProcessedData result, string text, int depth)
    {
        var once = FirstLine(text).StartsWith("#include-once", StringComparison.OrdinalIgnoreCase);
        foreach (var line in text.Split('\n').Select(l => l.Trim()))
        {
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (once && !_included.Add(line)) continue;
            byte[] body;
            if (line.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                var path = new Uri(line).LocalPath;
                if (!File.Exists(path)) { _log.Warn($"user-data: #include file not found: {path}"); continue; }
                body = File.ReadAllBytes(path);
            }
            else
            {
                var r = _http.GetWithRetry(line, tries: 3, timeout: TimeSpan.FromSeconds(30));
                if (!r.Ok) { _log.Warn($"user-data: #include {line} failed: {(r.Status == 0 ? r.Error : "HTTP " + r.Status)}"); continue; }
                body = r.Body;
            }
            HandleBlob(result, body, null, null, null, depth + 1);
        }
    }

    /// <summary>EC2Launch style: &lt;script&gt; is a batch script, &lt;powershell&gt; is PowerShell, &lt;persist&gt; runs them every boot.</summary>
    void HandleEc2Tags(ProcessedData result, string text)
    {
        var persist = Regex.IsMatch(text, @"<persist>\s*true\s*</persist>", RegexOptions.IgnoreCase);
        var freq = persist ? ScriptFrequency.PerBoot : ScriptFrequency.PerInstance;
        var n = 0;
        foreach (Match m in Regex.Matches(text, @"<(script|powershell)>(.*?)</\1>", RegexOptions.Singleline | RegexOptions.IgnoreCase))
        {
            var ps = m.Groups[1].Value.Equals("powershell", StringComparison.OrdinalIgnoreCase);
            var name = $"part-{_partNumber:000}-{++n}{(ps ? ".ps1" : ".cmd")}";
            result.Scripts.Add(new ScriptPart(name, Encoding.UTF8.GetBytes(m.Groups[2].Value.Trim() + "\r\n"), freq));
        }
    }

    /// <summary>A safe file name whose extension tells the script runner which interpreter to use.</summary>
    string ScriptName(string? fileName, string text, string defaultExtension = "")
    {
        var ext = ScriptExtension(text);
        if (ext.Length == 0) ext = defaultExtension;
        var name = string.IsNullOrWhiteSpace(fileName) ? $"part-{_partNumber:000}" : Regex.Replace(Path.GetFileName(fileName), @"[^A-Za-z0-9._-]", "_");
        var known = new[] { ".ps1", ".cmd", ".bat", ".py", ".sh", ".exe" };
        if (ext.Length > 0 && !known.Contains(Path.GetExtension(name).ToLowerInvariant())) name += ext;
        return name;
    }

    public static string ScriptExtension(string text)
    {
        var first = FirstLine(text).ToLowerInvariant();
        if (first.StartsWith("#ps1")) return ".ps1";
        if (first.StartsWith("rem cmd") || first.StartsWith("@echo")) return ".cmd";
        if (!first.StartsWith("#!")) return "";
        if (first.Contains("pwsh") || first.Contains("powershell")) return ".ps1";
        if (first.Contains("python")) return ".py";
        if (first.Contains("cmd")) return ".cmd";
        return ".sh";
    }
}
