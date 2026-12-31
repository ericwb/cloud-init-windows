using System.Text;
using System.Text.RegularExpressions;
using CloudInit.DataSources;

namespace CloudInit.Modules;

/// <summary>write_files, and write_files_deferred for entries marked "defer: true".</summary>
public sealed class WriteFilesModule : ModuleBase
{
    readonly bool _deferred;
    public WriteFilesModule(bool deferred) => _deferred = deferred;
    public override string Name => _deferred ? "write_files_deferred" : "write_files";
    public override IReadOnlyList<string> ConfigKeys => new[] { "write_files" };

    public override void Run(ModuleContext ctx)
    {
        var errors = new List<string>();
        foreach (var item in ctx.Config.GetList("write_files") ?? new List<object?>())
        {
            if (item is not Map f) continue;
            if (f.GetBool("defer", false) != _deferred) continue;
            var path = f.GetStr("path");
            if (string.IsNullOrWhiteSpace(path)) { ctx.Log.Warn("write_files: entry without a path, skipping"); continue; }
            path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path));
            try
            {
                var content = Content(ctx, f);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (f.GetBool("append", false))
                {
                    using var fs = new FileStream(path, FileMode.Append, FileAccess.Write);
                    fs.Write(content);
                }
                else File.WriteAllBytes(path, content);
                if (f.Has("permissions") || f.Has("owner"))
                    ctx.Log.Debug($"write_files: owner/permissions are not applied on Windows ({path})");
                ctx.Log.Info($"write_files: wrote {path} ({content.Length} bytes)");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or ModuleException or InvalidDataException)
            {
                errors.Add($"{path}: {e.Message}");
            }
        }
        if (errors.Count > 0) throw new ModuleException(string.Join("; ", errors));
    }

    static byte[] Content(ModuleContext ctx, Map f)
    {
        byte[] raw;
        if (f.GetDict("source") is { } src && src.GetStr("uri") is { } uri)
        {
            var headers = (src.GetDict("headers") ?? new Map()).ToDictionary(k => k.Key, k => Cfg.Str(k.Value) ?? "");
            var r = ctx.Http.GetWithRetry(uri, headers, timeout: TimeSpan.FromSeconds(60));
            if (!r.Ok)
            {
                if (!f.Has("content")) throw new ModuleException($"cannot fetch {uri}: {(r.Status == 0 ? r.Error : "HTTP " + r.Status)}");
                ctx.Log.Warn($"write_files: cannot fetch {uri}, using inline content");
                raw = Inline(f);
            }
            else return r.Body;
        }
        else raw = Inline(f);
        return Decode(raw, f.GetStr("encoding"));
    }

    static byte[] Inline(Map f) => f.Get("content") switch
    {
        byte[] b => b,
        null => Array.Empty<byte>(),
        var o => Encoding.UTF8.GetBytes(Cfg.Str(o) ?? ""),
    };

    public static byte[] Decode(byte[] raw, string? encoding)
    {
        switch ((encoding ?? "").Trim().ToLowerInvariant())
        {
            case "b64" or "base64":
                return Convert.FromBase64String(Encoding.ASCII.GetString(raw).Trim());
            case "gz" or "gzip":
                return DataUtil.Gunzip(raw);
            case "gz+b64" or "gz+base64" or "gzip+b64" or "gzip+base64":
                return DataUtil.Gunzip(Convert.FromBase64String(Encoding.ASCII.GetString(raw).Trim()));
            default:
                return raw;
        }
    }
}

/// <summary>set_hostname (once per instance) and update_hostname (every boot).</summary>
public sealed class HostnameModule : ModuleBase
{
    readonly bool _everyBoot;
    public HostnameModule(bool everyBoot) => _everyBoot = everyBoot;
    public override string Name => _everyBoot ? "update_hostname" : "set_hostname";
    public override Frequency Frequency => _everyBoot ? Frequency.PerBoot : Frequency.PerInstance;

    /// <summary>Resolves the short hostname and DNS domain from config and metadata.</summary>
    public static (string? Host, string? Domain) Resolve(Map cfg, InstanceData instance)
    {
        var host = cfg.GetStr("hostname");
        var fqdn = cfg.GetStr("fqdn");
        if (host == null && fqdn == null) host = instance.LocalHostname;
        if (host == null && fqdn != null) host = fqdn.Split('.')[0];
        if (host == null) return (null, null);
        if (fqdn == null && host.Contains('.')) fqdn = host;
        host = host.Split('.')[0];
        string? domain = null;
        if (fqdn != null && fqdn.Contains('.')) domain = fqdn[(fqdn.IndexOf('.') + 1)..];
        return (host, domain);
    }

    public override void Run(ModuleContext ctx)
    {
        if (ctx.Config.GetBool("preserve_hostname", false)) { ctx.Log.Debug($"{Name}: preserve_hostname is set"); return; }
        var (host, domain) = Resolve(ctx.Config, ctx.Instance);
        if (string.IsNullOrWhiteSpace(host)) { ctx.Log.Debug($"{Name}: no hostname in config or metadata"); return; }
        host = Regex.Replace(host, @"[^A-Za-z0-9-]", "-").Trim('-');
        if (host.Length > 15)
        {
            ctx.Log.Warn($"{Name}: '{host}' is longer than the 15-character Windows computer name limit, truncating");
            host = host[..15].TrimEnd('-');
        }
        if (host.Length == 0 || host.All(char.IsDigit)) throw new ModuleException($"'{host}' is not a valid Windows computer name");
        if (domain == null && host.Equals(ctx.Os.GetHostname(), StringComparison.OrdinalIgnoreCase)) return;
        if (ctx.Os.SetHostname(host, domain))
        {
            ctx.Log.Info($"{Name}: computer name set to {host}{(domain == null ? "" : "." + domain)}, reboot required");
            ctx.RequestReboot("computer name changed to " + host);
        }
    }
}

/// <summary>update_etc_hosts: keeps a managed block mapping the hostname to 127.0.0.1.</summary>
public sealed class UpdateEtcHostsModule : ModuleBase
{
    public const string Begin = "# cloud-init managed begin", End = "# cloud-init managed end";
    public override string Name => "update_etc_hosts";
    public override Frequency Frequency => Frequency.PerBoot;
    public override IReadOnlyList<string> ConfigKeys => new[] { "manage_etc_hosts" };

    public override void Run(ModuleContext ctx)
    {
        var manage = ctx.Config.Get("manage_etc_hosts");
        var mode = Cfg.Str(manage)?.ToLowerInvariant();
        if (!(Cfg.Bool(manage) ?? false) && mode is not ("localhost" or "template")) return;
        var (host, domain) = HostnameModule.Resolve(ctx.Config, ctx.Instance);
        host ??= ctx.Os.GetHostname();
        var names = domain == null ? host : $"{host}.{domain} {host}";
        var path = ctx.Os.HostsFilePath;
        var lines = File.Exists(path) ? File.ReadAllLines(path).ToList() : new List<string>();
        var start = lines.IndexOf(Begin);
        var end = lines.IndexOf(End);
        if (start >= 0 && end > start) lines.RemoveRange(start, end - start + 1);
        while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        lines.AddRange(new[] { Begin, "127.0.0.1 " + names, "::1 " + names, End });
        File.WriteAllLines(path, lines);
    }
}

public sealed class TimezoneModule : ModuleBase
{
    public override string Name => "timezone";
    public override IReadOnlyList<string> ConfigKeys => new[] { "timezone" };

    /// <summary>Maps an IANA name (Europe/Berlin) to a Windows id (W. Europe Standard Time). Windows ids pass through.</summary>
    public static string ToWindowsId(string tz)
    {
        if (tz is "UTC" or "Etc/UTC" or "Etc/Zulu" or "Zulu" or "Etc/GMT") return "UTC";
        return TimeZoneInfo.TryConvertIanaIdToWindowsId(tz, out var win) ? win : tz;
    }

    public override void Run(ModuleContext ctx)
    {
        var tz = ctx.Config.GetStr("timezone");
        if (string.IsNullOrWhiteSpace(tz)) return;
        ctx.Os.SetTimezone(ToWindowsId(tz));
    }
}

public sealed class NtpModule : ModuleBase
{
    public override string Name => "ntp";
    public override IReadOnlyList<string> ConfigKeys => new[] { "ntp" };

    public override void Run(ModuleContext ctx)
    {
        var ntp = ctx.Config.GetDict("ntp") ?? new Map();
        var enabled = ntp.GetBool("enabled", true);
        var servers = Cfg.StrList(ntp.Get("servers")).Concat(Cfg.StrList(ntp.Get("pools"))).Distinct().ToList();
        foreach (var k in new[] { "ntp_client", "config", "peers", "allow" })
            if (ntp.Has(k)) ctx.Log.Debug($"ntp: '{k}' is not used on Windows (the Windows Time service is always the client)");
        ctx.Os.ConfigureNtp(servers, enabled);
    }
}

public sealed class LocaleModule : ModuleBase
{
    public override string Name => "locale";
    public override IReadOnlyList<string> ConfigKeys => new[] { "locale" };

    /// <summary>"en_US.UTF-8" becomes "en-US". Returns null for C/POSIX.</summary>
    public static string? ToWindowsLocale(string locale)
    {
        var l = locale.Split('.')[0].Split('@')[0].Replace('_', '-').Trim();
        return l.Length == 0 || l is "C" or "POSIX" ? null : l;
    }

    public override void Run(ModuleContext ctx)
    {
        var value = ctx.Config.Get("locale");
        if (value is null or false) return;
        var locale = ToWindowsLocale(Cfg.Str(value) ?? "");
        if (locale == null) { ctx.Log.Debug("locale: C/POSIX has no Windows equivalent, skipping"); return; }
        ctx.Os.SetLocale(locale);
    }
}

public sealed class KeyboardModule : ModuleBase
{
    public override string Name => "keyboard";
    public override IReadOnlyList<string> ConfigKeys => new[] { "keyboard" };

    static readonly Dictionary<string, string> Layouts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["us"] = "en-US", ["gb"] = "en-GB", ["uk"] = "en-GB", ["de"] = "de-DE", ["fr"] = "fr-FR", ["es"] = "es-ES", ["it"] = "it-IT",
        ["pt"] = "pt-PT", ["br"] = "pt-BR", ["nl"] = "nl-NL", ["se"] = "sv-SE", ["no"] = "nb-NO", ["dk"] = "da-DK", ["fi"] = "fi-FI",
        ["pl"] = "pl-PL", ["cz"] = "cs-CZ", ["ch"] = "de-CH", ["at"] = "de-AT", ["be"] = "nl-BE", ["ru"] = "ru-RU", ["ua"] = "uk-UA",
        ["jp"] = "ja-JP", ["kr"] = "ko-KR", ["cn"] = "zh-CN", ["tr"] = "tr-TR", ["hu"] = "hu-HU", ["ca"] = "fr-CA", ["ie"] = "en-IE",
        ["in"] = "en-IN", ["au"] = "en-AU", ["latam"] = "es-MX",
    };

    public static string ToLanguageTag(string layout) => Layouts.TryGetValue(layout, out var tag) ? tag : layout;

    public override void Run(ModuleContext ctx)
    {
        var layout = ctx.Config.GetDict("keyboard").GetStr("layout");
        if (string.IsNullOrWhiteSpace(layout)) return;
        ctx.Os.SetKeyboardLayout(ToLanguageTag(layout));
    }
}

public sealed class CaCertsModule : ModuleBase
{
    public override string Name => "ca_certs";
    public override IReadOnlyList<string> ConfigKeys => new[] { "ca_certs", "ca-certs" };

    public override void Run(ModuleContext ctx)
    {
        var cfg = ctx.Config.GetDict("ca_certs") ?? ctx.Config.GetDict("ca-certs") ?? new Map();
        if (cfg.GetBool("remove_defaults", false) || cfg.GetBool("remove-defaults", false))
            ctx.Log.Warn("ca_certs: remove_defaults is not supported on Windows, ignoring");
        var dir = Path.Combine(ctx.Paths.InstanceDir(ctx.InstanceId), "ca-certs");
        var n = 0;
        foreach (var pem in Cfg.StrList(cfg.Get("trusted")))
        {
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, $"cloud-init-ca-cert-{++n}.crt");
            File.WriteAllText(file, pem.Trim() + "\n");
            ctx.Os.ImportCaCertificate(file);
        }
        ctx.Log.Info($"ca_certs: imported {n} certificate(s) into the machine Root store");
    }
}

public sealed class ResolvConfModule : ModuleBase
{
    public override string Name => "resolv_conf";
    public override IReadOnlyList<string> ConfigKeys => new[] { "manage_resolv_conf", "resolv_conf" };

    public override void Run(ModuleContext ctx)
    {
        if (!ctx.Config.GetBool("manage_resolv_conf", false)) return;
        var rc = ctx.Config.GetDict("resolv_conf") ?? new Map();
        var search = Cfg.StrList(rc.Get("searchdomains"));
        if (rc.GetStr("domain") is { } d && !search.Contains(d)) search.Insert(0, d);
        ctx.Os.SetDns(Cfg.StrList(rc.Get("nameservers")), search);
    }
}
