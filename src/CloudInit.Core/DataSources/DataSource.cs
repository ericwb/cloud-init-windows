using System.IO.Compression;
using System.Text;

namespace CloudInit.DataSources;

/// <summary>What a datasource found: identity, metadata, user-data, vendor-data and network config.</summary>
public sealed class InstanceData
{
    public string DataSource { get; set; } = "None";
    public string InstanceId { get; set; } = "iid-datasource-none";
    public string? LocalHostname { get; set; }
    public string? Platform { get; set; }
    public string? Region { get; set; }
    public string? AvailabilityZone { get; set; }
    public Map MetaData { get; set; } = new();
    public byte[]? UserData { get; set; }
    public byte[]? VendorData { get; set; }
    /// <summary>Network config in cloud-init v1/v2 form, or OpenStack network_data.json when NetworkFormat is "openstack".</summary>
    public Map? NetworkConfig { get; set; }
    public string NetworkFormat { get; set; } = "cloud-init";
    public List<string> PublicKeys { get; set; } = new();

    public string ToJson() => JsonUtil.Serialize(new Map
    {
        ["datasource"] = DataSource, ["instance_id"] = InstanceId, ["local_hostname"] = LocalHostname,
        ["platform"] = Platform, ["region"] = Region, ["availability_zone"] = AvailabilityZone,
        ["meta_data"] = MetaData,
        ["user_data"] = UserData == null ? null : Convert.ToBase64String(UserData),
        ["vendor_data"] = VendorData == null ? null : Convert.ToBase64String(VendorData),
        ["network_config"] = NetworkConfig, ["network_format"] = NetworkFormat,
        ["public_keys"] = PublicKeys.Cast<object?>().ToList(),
    });

    public static InstanceData FromJson(string json)
    {
        var m = JsonUtil.Parse(json) as Map ?? throw new FormatException("instance cache is not a JSON object");
        return new InstanceData
        {
            DataSource = m.GetStr("datasource") ?? "None",
            InstanceId = m.GetStr("instance_id") ?? "iid-datasource-none",
            LocalHostname = m.GetStr("local_hostname"),
            Platform = m.GetStr("platform"), Region = m.GetStr("region"), AvailabilityZone = m.GetStr("availability_zone"),
            MetaData = m.GetDict("meta_data") ?? new Map(),
            UserData = m.GetStr("user_data") is { } u ? Convert.FromBase64String(u) : null,
            VendorData = m.GetStr("vendor_data") is { } v ? Convert.FromBase64String(v) : null,
            NetworkConfig = m.GetDict("network_config"),
            NetworkFormat = m.GetStr("network_format") ?? "cloud-init",
            PublicKeys = Cfg.StrList(m.Get("public_keys")),
        };
    }

    /// <summary>The standardised view used by `cloud-init query` and jinja templates.</summary>
    public Map ToInstanceDataView(bool includeSensitive) => new()
    {
        ["v1"] = new Map
        {
            ["cloud_name"] = (Platform ?? DataSource).ToLowerInvariant(), ["platform"] = Platform ?? DataSource.ToLowerInvariant(),
            ["instance_id"] = InstanceId, ["local_hostname"] = LocalHostname,
            ["region"] = Region, ["availability_zone"] = AvailabilityZone,
            ["public_ssh_keys"] = PublicKeys.Cast<object?>().ToList(),
            ["distro"] = "windows",
        },
        ["ds"] = new Map { ["meta_data"] = includeSensitive ? MetaData : Redact(MetaData) },
        ["userdata"] = includeSensitive ? (UserData == null ? null : Encoding.UTF8.GetString(UserData)) : "redacted for non-administrators",
        ["datasource"] = DataSource,
    };

    static Map Redact(Map m) => m.ToDictionary(k => k.Key,
        k => k.Key.Contains("pass", StringComparison.OrdinalIgnoreCase) || k.Key.Contains("secret", StringComparison.OrdinalIgnoreCase)
            ? "redacted" : k.Value is Map inner ? Redact(inner) : k.Value);
}

public sealed record VolumeInfo(string Label, string Root);

/// <summary>SMBIOS identity, used the way ds-identify uses /sys/class/dmi.</summary>
public sealed record DmiInfo(string Manufacturer = "", string Product = "", string BiosVendor = "", string BiosVersion = "",
    string Serial = "", string Uuid = "", string ChassisAssetTag = "")
{
    public bool IsUnknown => Manufacturer.Length == 0 && Product.Length == 0 && BiosVendor.Length == 0;

    /// <summary>Queries SMBIOS through WMI, retrying because WMI can be slow to come up early in boot.</summary>
    public static DmiInfo Query(ICommandRunner runner, int tries = 3)
    {
        for (var i = 0; i < tries; i++)
        {
            var dmi = QueryOnce(runner);
            if (!dmi.IsUnknown) return dmi;
            if (i + 1 < tries) Thread.Sleep(TimeSpan.FromSeconds(5));
        }
        return new DmiInfo();
    }

    static DmiInfo QueryOnce(ICommandRunner runner)
    {
        var r = PowerShell.Run(runner,
            "$cs = Get-CimInstance Win32_ComputerSystem; $b = Get-CimInstance Win32_BIOS\n" +
            "$p = Get-CimInstance Win32_ComputerSystemProduct; $e = Get-CimInstance Win32_SystemEnclosure | Select-Object -First 1\n" +
            "@{Manufacturer=\"$($cs.Manufacturer)\"; Product=\"$($cs.Model)\"; BiosVendor=\"$($b.Manufacturer)\"; BiosVersion=\"$($b.SMBIOSBIOSVersion)\";" +
            " Serial=\"$($b.SerialNumber)\"; Uuid=\"$($p.UUID)\"; ChassisAssetTag=\"$($e.SMBIOSAssetTag)\"} | ConvertTo-Json -Compress",
            timeout: TimeSpan.FromSeconds(60));
        if (!r.Ok) return new DmiInfo();
        try
        {
            var m = JsonUtil.Parse(r.StdOut.Trim()) as Map ?? new Map();
            return new DmiInfo(m.GetStr("Manufacturer") ?? "", m.GetStr("Product") ?? "", m.GetStr("BiosVendor") ?? "",
                m.GetStr("BiosVersion") ?? "", m.GetStr("Serial") ?? "", m.GetStr("Uuid") ?? "", m.GetStr("ChassisAssetTag") ?? "");
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or FormatException) { return new DmiInfo(); }
    }
}

public sealed class DataSourceContext
{
    public required IHttp Http { get; init; }
    public required ICommandRunner Runner { get; init; }
    public required ILog Log { get; init; }
    public required CloudPaths Paths { get; init; }
    /// <summary>The "datasource" section of the system config, keyed by datasource name.</summary>
    public Map Config { get; init; } = new();
    public Func<IEnumerable<VolumeInfo>> Volumes { get; init; } = DefaultVolumes;
    public Lazy<DmiInfo> Dmi { get; init; } = new(() => new DmiInfo());
    /// <summary>How long to wait for a metadata service to answer at all.</summary>
    public TimeSpan MaxWait { get; set; } = TimeSpan.Zero;
    public Func<string, bool> FileExists { get; init; } = File.Exists;

    public Map ConfigFor(string name) => Config.GetDict(name) ?? new Map();

    public static IEnumerable<VolumeInfo> DefaultVolumes()
    {
        foreach (var d in DriveInfo.GetDrives())
        {
            string label;
            try { if (!d.IsReady) continue; label = d.VolumeLabel ?? ""; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            yield return new VolumeInfo(label, d.RootDirectory.FullName);
        }
    }

    /// <summary>GET that keeps trying while the service is unreachable, up to MaxWait.</summary>
    public HttpResult Probe(string url, IDictionary<string, string>? headers = null, string method = "GET")
    {
        var deadline = DateTime.UtcNow + MaxWait;
        while (true)
        {
            var r = Http.Send(method, url, headers, null, TimeSpan.FromSeconds(5));
            if (r.Status != 0 || DateTime.UtcNow >= deadline) return r;
            Thread.Sleep(TimeSpan.FromSeconds(2));
        }
    }
}

public interface IDataSource
{
    string Name { get; }
    /// <summary>False for datasources that read disks or hypervisor channels and can run before networking.</summary>
    bool NeedsNetwork { get; }
    /// <summary>Cheap check for whether this platform could be present.</summary>
    bool Detect(DataSourceContext ctx);
    InstanceData? Load(DataSourceContext ctx);
}

public static class DataSourceRegistry
{
    public static readonly string[] DefaultOrder = { "NoCloud", "ConfigDrive", "VMware", "OpenStack", "Azure", "GCE", "Ec2", "None" };

    public static IReadOnlyList<IDataSource> All() => new IDataSource[]
    {
        new NoCloudDataSource(), new ConfigDriveDataSource(), new VMwareDataSource(),
        new OpenStackDataSource(), new AzureDataSource(), new GceDataSource(), new Ec2DataSource(),
    };

    /// <summary>Tries datasources in configured order and returns the first that loads.</summary>
    public static InstanceData? Find(IEnumerable<IDataSource> sources, IReadOnlyList<string> order, DataSourceContext ctx,
        bool localOnly, TimeSpan maxWait)
    {
        var real = order.Where(n => !n.Equals("None", StringComparison.OrdinalIgnoreCase)).ToList();
        var forced = real.Count == 1;
        var byName = sources.ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var name in real)
        {
            if (!byName.TryGetValue(name, out var ds)) { ctx.Log.Warn($"unknown datasource '{name}' in datasource_list"); continue; }
            if (localOnly && ds.NeedsNetwork) continue;
            try
            {
                var detected = forced || ds.Detect(ctx);
                if (!detected) { ctx.Log.Debug($"datasource {ds.Name}: not detected"); continue; }
                // Only wait for a metadata service when the platform was positively identified.
                ctx.MaxWait = forced || !ctx.Dmi.Value.IsUnknown ? maxWait : TimeSpan.Zero;
                var data = ds.Load(ctx);
                if (data != null) { ctx.Log.Info($"datasource {ds.Name}: instance-id {data.InstanceId}"); return data; }
                ctx.Log.Debug($"datasource {ds.Name}: no data");
            }
            catch (Exception e) when (e is IOException or FormatException or UnauthorizedAccessException or InvalidOperationException
                                          or System.Text.Json.JsonException or YamlDotNet.Core.YamlException or System.Xml.XmlException)
            {
                ctx.Log.Warn($"datasource {ds.Name} failed: {e.Message}");
            }
        }
        return null;
    }
}

public static class DataUtil
{
    /// <summary>Decodes guestinfo-style payloads: "base64"/"b64" or "gzip+base64"/"gz+b64".</summary>
    public static byte[] Decode(string value, string? encoding)
    {
        var enc = (encoding ?? "").Trim().ToLowerInvariant();
        switch (enc)
        {
            case "base64" or "b64":
                return Convert.FromBase64String(value.Trim());
            case "gzip+base64" or "gz+b64" or "gz+base64" or "gzip+b64":
                return Gunzip(Convert.FromBase64String(value.Trim()));
            default:
                return Encoding.UTF8.GetBytes(value);
        }
    }

    public static bool IsGzip(byte[] data) => data.Length > 2 && data[0] == 0x1f && data[1] == 0x8b;

    public static byte[] Gunzip(byte[] data)
    {
        using var gz = new GZipStream(new MemoryStream(data), CompressionMode.Decompress);
        using var ms = new MemoryStream();
        gz.CopyTo(ms);
        return ms.ToArray();
    }

    /// <summary>Parses YAML or JSON text into a map; returns null for anything else.</summary>
    public static Map? ParseMap(string text)
    {
        var t = text.TrimStart();
        if (t.StartsWith('{')) return JsonUtil.Parse(t) as Map;
        return YamlUtil.Load(text) as Map;
    }

    /// <summary>Accepts keys as a list, a map of name to key, or newline-separated text.</summary>
    public static List<string> ParseKeys(object? value)
    {
        IEnumerable<string> raw = value switch
        {
            null => Array.Empty<string>(),
            string s => s.Split('\n'),
            Map m => m.Values.SelectMany(v => v is Map inner ? Cfg.StrList(inner.Get("openssh-key")) : Cfg.StrList(v)).SelectMany(s => s.Split('\n')),
            List<object?> l => l.SelectMany(i => i is Map im ? Cfg.StrList(im.Get("data") ?? im.Get("keyData")) : Cfg.StrList(i)).SelectMany(s => s.Split('\n')),
            _ => Array.Empty<string>(),
        };
        return raw.Select(k => k.Trim()).Where(k => k.Length > 0 && !k.StartsWith('#')).Distinct().ToList();
    }
}
