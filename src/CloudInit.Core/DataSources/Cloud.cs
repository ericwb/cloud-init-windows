using System.Text;

namespace CloudInit.DataSources;

/// <summary>OpenStack metadata service.</summary>
public sealed class OpenStackDataSource : IDataSource
{
    public string Name => "OpenStack";
    public bool NeedsNetwork => true;
    static readonly string[] Tags = { "OpenTelekomCloud", "SAP CCloud VM", "HUAWEICLOUD", "OpenStack Nova", "OpenStack Compute" };

    public bool Detect(DataSourceContext ctx)
    {
        var d = ctx.Dmi.Value;
        return d.IsUnknown || d.Product.StartsWith("OpenStack", StringComparison.OrdinalIgnoreCase) ||
               d.Manufacturer.Contains("OpenStack", StringComparison.OrdinalIgnoreCase) || Tags.Contains(d.ChassisAssetTag);
    }

    public InstanceData? Load(DataSourceContext ctx)
    {
        var b = (ctx.ConfigFor(Name).GetStr("metadata_url") ?? "http://169.254.169.254").TrimEnd('/') + "/openstack/latest/";
        var first = ctx.Probe(b + "meta_data.json");
        if (!first.Ok) return null;
        return OpenStackMetadata.Build(Name, name =>
            name == "meta_data.json" ? first.Body : ctx.Http.GetWithRetry(b + name) is { Ok: true } r ? r.Body : null);
    }
}

/// <summary>Amazon EC2 instance metadata service, IMDSv2 with a v1 fallback.</summary>
public sealed class Ec2DataSource : IDataSource
{
    public string Name => "Ec2";
    public bool NeedsNetwork => true;

    public bool Detect(DataSourceContext ctx)
    {
        var d = ctx.Dmi.Value;
        return d.IsUnknown || d.BiosVendor.Contains("Amazon", StringComparison.OrdinalIgnoreCase) ||
               d.Manufacturer.Contains("Amazon", StringComparison.OrdinalIgnoreCase) ||
               d.BiosVersion.Contains("amazon", StringComparison.OrdinalIgnoreCase) ||
               d.Uuid.StartsWith("ec2", StringComparison.OrdinalIgnoreCase) || d.Serial.StartsWith("ec2", StringComparison.OrdinalIgnoreCase);
    }

    public InstanceData? Load(DataSourceContext ctx)
    {
        var root = (ctx.ConfigFor(Name).GetStr("metadata_url") ?? "http://169.254.169.254").TrimEnd('/');
        var headers = new Dictionary<string, string>();
        var tok = ctx.Probe(root + "/latest/api/token", new Dictionary<string, string> { ["X-aws-ec2-metadata-token-ttl-seconds"] = "21600" }, "PUT");
        if (tok.Status == 0) return null;
        if (tok.Ok) headers["X-aws-ec2-metadata-token"] = tok.Text.Trim();

        string? Meta(string path) => ctx.Http.GetWithRetry($"{root}/latest/meta-data/{path}", headers) is { Ok: true } r ? r.Text.Trim() : null;

        var id = Meta("instance-id");
        if (id == null) return null;
        var az = Meta("placement/availability-zone");
        var meta = new Map { ["instance-id"] = id, ["availability-zone"] = az };
        foreach (var k in new[] { "local-hostname", "hostname", "local-ipv4", "public-ipv4", "instance-type", "ami-id" })
            if (Meta(k) is { } v) meta[k] = v;

        var keys = new List<string>();
        foreach (var line in (Meta("public-keys/") ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var index = line.Split('=')[0].Trim();
            if (Meta($"public-keys/{index}/openssh-key") is { Length: > 0 } key) keys.Add(key);
        }
        var user = ctx.Http.GetWithRetry($"{root}/latest/user-data", headers);
        return new InstanceData
        {
            DataSource = Name, Platform = "ec2", InstanceId = id,
            LocalHostname = meta.GetStr("local-hostname") ?? meta.GetStr("hostname"),
            AvailabilityZone = az, Region = az is { Length: > 1 } ? az[..^1] : null,
            MetaData = meta, PublicKeys = keys, UserData = user.Ok && user.Body.Length > 0 ? user.Body : null,
        };
    }
}

/// <summary>Azure instance metadata service. Custom data comes from the provisioning agent's CustomData.bin.</summary>
public sealed class AzureDataSource : IDataSource
{
    public string Name => "Azure";
    public bool NeedsNetwork => true;
    const string AssetTag = "7783-7084-3265-9085-8269-3286-77";

    public bool Detect(DataSourceContext ctx) => ctx.Dmi.Value.IsUnknown || ctx.Dmi.Value.ChassisAssetTag == AssetTag;

    public InstanceData? Load(DataSourceContext ctx)
    {
        var cfg = ctx.ConfigFor(Name);
        var root = (cfg.GetStr("metadata_url") ?? "http://169.254.169.254").TrimEnd('/');
        var headers = new Dictionary<string, string> { ["Metadata"] = "true" };
        var r = ctx.Probe($"{root}/metadata/instance?api-version=2021-02-01", headers);
        if (!r.Ok || JsonUtil.Parse(r.Text) is not Map meta) return null;
        var compute = meta.GetDict("compute") ?? new Map();
        var id = compute.GetStr("vmId");
        if (id == null) return null;

        byte[]? user = null;
        var customPath = cfg.GetStr("custom_data_path") ?? @"C:\AzureData\CustomData.bin";
        if (File.Exists(customPath)) user = File.ReadAllBytes(customPath);
        if ((user == null || user.Length == 0) && compute.GetStr("userData") is { Length: > 0 } ud)
            user = Convert.FromBase64String(ud);

        return new InstanceData
        {
            DataSource = Name, Platform = "azure", InstanceId = id,
            LocalHostname = compute.GetDict("osProfile").GetStr("computerName") ?? compute.GetStr("name"),
            Region = compute.GetStr("location"), AvailabilityZone = compute.GetStr("zone"),
            MetaData = meta, UserData = user is { Length: > 0 } ? user : null,
            PublicKeys = DataUtil.ParseKeys(compute.Get("publicKeys")),
        };
    }
}

/// <summary>Google Compute Engine metadata server.</summary>
public sealed class GceDataSource : IDataSource
{
    public string Name => "GCE";
    public bool NeedsNetwork => true;

    public bool Detect(DataSourceContext ctx)
    {
        var d = ctx.Dmi.Value;
        return d.IsUnknown || d.Product.Contains("Google", StringComparison.OrdinalIgnoreCase) ||
               d.Manufacturer.Contains("Google", StringComparison.OrdinalIgnoreCase);
    }

    public InstanceData? Load(DataSourceContext ctx)
    {
        var root = (ctx.ConfigFor(Name).GetStr("metadata_url") ?? "http://169.254.169.254").TrimEnd('/') + "/computeMetadata/v1/";
        var headers = new Dictionary<string, string> { ["Metadata-Flavor"] = "Google" };
        var first = ctx.Probe(root + "instance/id", headers);
        if (!first.Ok) return null;

        byte[]? Raw(string path) => ctx.Http.GetWithRetry(root + path, headers) is { Ok: true } r ? r.Body : null;
        string? Text(string path) => Raw(path) is { } b ? Encoding.UTF8.GetString(b).Trim() : null;

        var zone = Text("instance/zone")?.Split('/').Last();
        var hostname = Text("instance/hostname");
        var meta = new Map { ["instance-id"] = first.Text.Trim(), ["local-hostname"] = hostname, ["zone"] = zone };

        var keys = new List<string>();
        void AddKeys(string? text)
        {
            foreach (var line in (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                // Lines are "username:ssh-rsa AAAA... comment".
                var i = line.IndexOf(':');
                var key = i > 0 && !line[..i].Contains(' ') ? line[(i + 1)..].Trim() : line;
                if (key.Length > 0 && !keys.Contains(key)) keys.Add(key);
            }
        }
        AddKeys(Text("instance/attributes/ssh-keys"));
        if (!(Cfg.Bool(Text("instance/attributes/block-project-ssh-keys")) ?? false))
            AddKeys(Text("project/attributes/ssh-keys"));

        var user = Raw("instance/attributes/user-data");
        if (user != null && Text("instance/attributes/user-data-encoding") == "base64")
            user = Convert.FromBase64String(Encoding.UTF8.GetString(user).Trim());

        return new InstanceData
        {
            DataSource = Name, Platform = "gce", InstanceId = first.Text.Trim(),
            LocalHostname = hostname?.Split('.')[0],
            AvailabilityZone = zone, Region = zone != null && zone.LastIndexOf('-') is > 0 and var i ? zone[..i] : null,
            MetaData = meta, PublicKeys = keys, UserData = user is { Length: > 0 } ? user : null,
        };
    }
}
