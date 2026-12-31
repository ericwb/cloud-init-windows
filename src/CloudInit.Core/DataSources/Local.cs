using System.Text;
using System.Xml.Linq;

namespace CloudInit.DataSources;

/// <summary>NoCloud: a seed directory, a volume labelled "cidata", or a seed URL.</summary>
public sealed class NoCloudDataSource : IDataSource
{
    public string Name => "NoCloud";
    public bool NeedsNetwork => false;

    static string SeedDir(DataSourceContext ctx) => Path.Combine(ctx.Paths.SeedDir, "nocloud");

    static string? VolumeRoot(DataSourceContext ctx) =>
        ctx.Volumes().FirstOrDefault(v => v.Label.Equals("cidata", StringComparison.OrdinalIgnoreCase))?.Root;

    /// <summary>Reads "ds=nocloud;s=URL;h=host;i=id" from the SMBIOS serial number or the datasource config.</summary>
    static Map SeedSettings(DataSourceContext ctx)
    {
        var settings = new Map();
        var serial = ctx.Dmi.Value.Serial;
        if (serial.StartsWith("ds=nocloud", StringComparison.OrdinalIgnoreCase))
            foreach (var part in serial.Split(';').Skip(1))
            {
                var kv = part.Split('=', 2);
                if (kv.Length != 2) continue;
                var key = kv[0] switch { "s" or "seedfrom" => "seedfrom", "h" or "local-hostname" => "local-hostname", "i" or "instance-id" => "instance-id", _ => kv[0] };
                settings[key] = kv[1];
            }
        foreach (var kv in ctx.ConfigFor("NoCloud")) settings[kv.Key] = kv.Value;
        return settings;
    }

    public bool Detect(DataSourceContext ctx) =>
        File.Exists(Path.Combine(SeedDir(ctx), "meta-data")) || File.Exists(Path.Combine(SeedDir(ctx), "user-data")) ||
        VolumeRoot(ctx) != null || SeedSettings(ctx).Has("seedfrom");

    public InstanceData? Load(DataSourceContext ctx)
    {
        Func<string, byte[]?>? read = null;
        var settings = SeedSettings(ctx);
        var seed = SeedDir(ctx);
        if (File.Exists(Path.Combine(seed, "meta-data")) || File.Exists(Path.Combine(seed, "user-data")))
            read = name => ReadFile(Path.Combine(seed, name));
        else if (VolumeRoot(ctx) is { } root)
            read = name => ReadFile(Path.Combine(root, name));
        else if (settings.GetStr("seedfrom") is { } url)
        {
            var b = url.EndsWith('/') ? url : url + "/";
            if (b.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                var dir = new Uri(b).LocalPath;
                read = name => ReadFile(Path.Combine(dir, name));
            }
            else
            {
                if (ctx.Probe(b + "meta-data").Status == 0) return null;
                read = name => ctx.Http.GetWithRetry(b + name) is { Ok: true } r ? r.Body : null;
            }
        }
        if (read == null) return null;

        var metaBytes = read("meta-data");
        var user = read("user-data");
        if (metaBytes == null && user == null) return null;
        var meta = metaBytes == null ? new Map() : DataUtil.ParseMap(Encoding.UTF8.GetString(metaBytes)) ?? new Map();
        foreach (var k in new[] { "instance-id", "local-hostname" })
            if (!meta.Has(k) && settings.Has(k)) meta[k] = settings[k];
        var data = new InstanceData
        {
            DataSource = Name, Platform = "nocloud",
            InstanceId = meta.GetStr("instance-id") ?? "nocloud",
            LocalHostname = meta.GetStr("local-hostname") ?? meta.GetStr("hostname"),
            MetaData = meta, UserData = user, VendorData = read("vendor-data"),
            PublicKeys = DataUtil.ParseKeys(meta.Get("public-keys") ?? meta.Get("public_keys")),
        };
        if (read("network-config") is { } net && DataUtil.ParseMap(Encoding.UTF8.GetString(net)) is { } netMap)
            data.NetworkConfig = netMap;
        return data;
    }

    static byte[]? ReadFile(string path) => File.Exists(path) ? File.ReadAllBytes(path) : null;
}

/// <summary>Shared reader for the OpenStack metadata layout, used by the config drive and the HTTP service.</summary>
public static class OpenStackMetadata
{
    public static InstanceData? Build(string dataSource, Func<string, byte[]?> read)
    {
        var raw = read("meta_data.json");
        if (raw == null) return null;
        var meta = JsonUtil.Parse(Encoding.UTF8.GetString(raw)) as Map ?? throw new FormatException("meta_data.json is not a JSON object");
        var keys = DataUtil.ParseKeys(meta.Get("public_keys"));
        foreach (var k in meta.GetList("keys") ?? new List<object?>())
            if (k is Map km && (km.GetStr("type") ?? "ssh") == "ssh" && km.GetStr("data") is { } d && !keys.Contains(d.Trim())) keys.Add(d.Trim());
        var hostname = meta.GetStr("hostname") ?? meta.GetStr("name");
        var data = new InstanceData
        {
            DataSource = dataSource, Platform = "openstack",
            InstanceId = meta.GetStr("uuid") ?? throw new FormatException("meta_data.json has no uuid"),
            LocalHostname = hostname,
            AvailabilityZone = meta.GetStr("availability_zone"),
            MetaData = meta, UserData = read("user_data"), PublicKeys = keys,
        };
        if (read("vendor_data.json") is { } vd) data.VendorData = ConvertVendorData(JsonUtil.Parse(Encoding.UTF8.GetString(vd)));
        if (read("network_data.json") is { } nd && JsonUtil.Parse(Encoding.UTF8.GetString(nd)) is Map net)
        {
            data.NetworkConfig = net;
            data.NetworkFormat = "openstack";
        }
        return data;
    }

    /// <summary>Mirrors cloud-init: a string is used as is, a list is joined, a dict contributes its "cloud-init" key.</summary>
    static byte[]? ConvertVendorData(object? v) => v switch
    {
        string s => Encoding.UTF8.GetBytes(s),
        List<object?> l => Encoding.UTF8.GetBytes(string.Join("\n", l.Select(Cfg.Str))),
        Map m when m.Has("cloud-init") => ConvertVendorData(m["cloud-init"]),
        _ => null,
    };
}

/// <summary>OpenStack config drive: a volume labelled "config-2".</summary>
public sealed class ConfigDriveDataSource : IDataSource
{
    public string Name => "ConfigDrive";
    public bool NeedsNetwork => false;

    static string? Root(DataSourceContext ctx) =>
        ctx.Volumes().FirstOrDefault(v => v.Label.Equals("config-2", StringComparison.OrdinalIgnoreCase))?.Root;

    public bool Detect(DataSourceContext ctx) => Root(ctx) != null;

    public InstanceData? Load(DataSourceContext ctx)
    {
        var root = Root(ctx);
        if (root == null) return null;
        var dir = Path.Combine(root, "openstack", "latest");
        return OpenStackMetadata.Build(Name, name =>
        {
            var p = Path.Combine(dir, name);
            return File.Exists(p) ? File.ReadAllBytes(p) : null;
        });
    }
}

/// <summary>VMware guestinfo (guestinfo.metadata / userdata / vendordata), falling back to the OVF environment.</summary>
public sealed class VMwareDataSource : IDataSource
{
    public string Name => "VMware";
    public bool NeedsNetwork => false;

    static IEnumerable<string> ToolCandidates()
    {
        foreach (var v in new[] { "ProgramFiles", "ProgramW6432" })
            if (Environment.GetEnvironmentVariable(v) is { Length: > 0 } pf)
                yield return Path.Combine(pf, "VMware", "VMware Tools", "vmtoolsd.exe");
        yield return @"C:\Program Files\VMware\VMware Tools\vmtoolsd.exe";
    }

    static string? Tool(DataSourceContext ctx) =>
        ctx.ConfigFor("VMware").GetStr("vmtoolsd_path") ?? ToolCandidates().FirstOrDefault(ctx.FileExists);

    public bool Detect(DataSourceContext ctx)
    {
        var dmi = ctx.Dmi.Value;
        var vmware = dmi.Manufacturer.Contains("VMware", StringComparison.OrdinalIgnoreCase) ||
                     dmi.Product.Contains("VMware", StringComparison.OrdinalIgnoreCase);
        return Tool(ctx) != null && (vmware || dmi.IsUnknown);
    }

    static string? GuestInfo(DataSourceContext ctx, string tool, string key)
    {
        var r = ctx.Runner.Run(tool, new[] { "--cmd", "info-get guestinfo." + key }, timeout: TimeSpan.FromSeconds(30));
        if (!r.Ok) return null;
        var v = r.StdOut.Trim();
        return v.Length == 0 || v == "---" ? null : v;
    }

    static byte[]? Payload(DataSourceContext ctx, string tool, string key)
    {
        var v = GuestInfo(ctx, tool, key);
        return v == null ? null : DataUtil.Decode(v, GuestInfo(ctx, tool, key + ".encoding"));
    }

    public InstanceData? Load(DataSourceContext ctx)
    {
        var tool = Tool(ctx);
        if (tool == null) return null;
        var metaRaw = Payload(ctx, tool, "metadata");
        var user = Payload(ctx, tool, "userdata");
        var vendor = Payload(ctx, tool, "vendordata");
        if (metaRaw == null && user == null && vendor == null) return LoadOvf(ctx, tool);

        var meta = metaRaw == null ? new Map() : DataUtil.ParseMap(Encoding.UTF8.GetString(metaRaw)) ?? new Map();
        var data = new InstanceData
        {
            DataSource = Name, Platform = "vmware",
            InstanceId = meta.GetStr("instance-id") ?? FallbackId(ctx),
            LocalHostname = meta.GetStr("local-hostname") ?? meta.GetStr("hostname"),
            MetaData = meta, UserData = user, VendorData = vendor,
            PublicKeys = DataUtil.ParseKeys(meta.Get("public-keys") ?? meta.Get("public_keys") ?? meta.Get("public-keys-data")),
        };
        var net = meta.Get("network");
        if (net is string ns)
            net = DataUtil.ParseMap(Encoding.UTF8.GetString(DataUtil.Decode(ns, meta.GetStr("network.encoding") ?? meta.GetStr("network-encoding"))));
        if (net is Map nm) data.NetworkConfig = nm;

        // Like cloud-init, blank the listed guestinfo keys so later guest users cannot read secrets.
        foreach (var key in Cfg.StrList(meta.Get("redact") ?? meta.Get("cleanup-guestinfo")))
        {
            ctx.Runner.Run(tool, new[] { "--cmd", $"info-set guestinfo.{key} ---" });
            ctx.Runner.Run(tool, new[] { "--cmd", $"info-set guestinfo.{key}.encoding " });
        }
        return data;
    }

    static string FallbackId(DataSourceContext ctx) =>
        ctx.Dmi.Value.Uuid.Length > 0 ? ctx.Dmi.Value.Uuid.ToLowerInvariant() : "iid-vmware";

    /// <summary>OVF properties: instance-id, hostname, user-data (base64), public-keys, password, seedfrom.</summary>
    InstanceData? LoadOvf(DataSourceContext ctx, string tool)
    {
        var xml = GuestInfo(ctx, tool, "ovfEnv");
        if (xml == null) return null;
        var props = new Map();
        foreach (var p in XDocument.Parse(xml).Descendants().Where(e => e.Name.LocalName == "Property"))
        {
            var key = p.Attributes().FirstOrDefault(a => a.Name.LocalName == "key")?.Value;
            var value = p.Attributes().FirstOrDefault(a => a.Name.LocalName == "value")?.Value;
            if (key != null && !string.IsNullOrEmpty(value)) props[key] = value;
        }
        if (props.Count == 0) return null;
        byte[]? user = null;
        if (props.GetStr("user-data") is { } ud)
        {
            try { user = Convert.FromBase64String(ud.Trim()); }
            catch (FormatException) { user = Encoding.UTF8.GetBytes(ud); }
        }
        return new InstanceData
        {
            DataSource = Name, Platform = "vmware-ovf",
            InstanceId = props.GetStr("instance-id") ?? FallbackId(ctx),
            LocalHostname = props.GetStr("hostname") ?? props.GetStr("local-hostname"),
            MetaData = props, UserData = user,
            PublicKeys = DataUtil.ParseKeys(props.Get("public-keys")),
        };
    }
}
