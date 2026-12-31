using System.IO.Compression;
using System.Text;
using CloudInit.DataSources;

namespace CloudInit.Tests;

public class DataSourceTests : IDisposable
{
    readonly TestEnv _env = new();
    public void Dispose() => _env.Dispose();

    static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));
    static string GzB64(string s)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionMode.Compress)) gz.Write(Encoding.UTF8.GetBytes(s));
        return Convert.ToBase64String(ms.ToArray());
    }

    string Volume(string label)
    {
        var root = _env.File_("vol-" + label);
        Directory.CreateDirectory(root);
        _env.Volumes.Add(new VolumeInfo(label, root));
        return root;
    }

    [Fact]
    public void NoCloud_seed_directory()
    {
        _env.Seed("#cloud-config\nhostname: x\n", "instance-id: iid-abc\nlocal-hostname: web01\npublic-keys:\n  - ssh-ed25519 AAAA one\n");
        File.WriteAllText(Path.Combine(_env.Paths.SeedDir, "nocloud", "network-config"), "version: 2\nethernets: {eth0: {dhcp4: true}}\n");
        var ds = new NoCloudDataSource();
        Assert.True(ds.Detect(_env.DsContext()));
        var d = ds.Load(_env.DsContext())!;
        Assert.Equal("iid-abc", d.InstanceId);
        Assert.Equal("web01", d.LocalHostname);
        Assert.Equal(new[] { "ssh-ed25519 AAAA one" }, d.PublicKeys);
        Assert.StartsWith("#cloud-config", Encoding.UTF8.GetString(d.UserData!));
        Assert.Equal(2L, d.NetworkConfig!["version"]);
    }

    [Fact]
    public void NoCloud_cidata_volume_and_absence()
    {
        var ds = new NoCloudDataSource();
        Assert.False(ds.Detect(_env.DsContext()));
        var root = Volume("CIDATA");
        File.WriteAllText(Path.Combine(root, "meta-data"), "{\"instance-id\": \"iid-json\"}");
        Assert.True(ds.Detect(_env.DsContext()));
        Assert.Equal("iid-json", ds.Load(_env.DsContext())!.InstanceId);
    }

    [Fact]
    public void NoCloud_seed_url_from_smbios_serial()
    {
        _env.Dmi = new DmiInfo(Manufacturer: "QEMU", Serial: "ds=nocloud;s=http://seed/;h=fromserial");
        _env.Http.Add("http://seed/meta-data", "instance-id: iid-net\n");
        _env.Http.Add("http://seed/user-data", "#cloud-config\n");
        var d = new NoCloudDataSource().Load(_env.DsContext())!;
        Assert.Equal("iid-net", d.InstanceId);
        Assert.Equal("fromserial", d.LocalHostname);
    }

    const string OpenStackMeta = """
        {"uuid": "d8e02d56", "hostname": "vm1.novalocal", "name": "vm1", "availability_zone": "nova",
         "public_keys": {"mykey": "ssh-rsa AAAA mykey\n"}, "keys": [{"name": "k2", "type": "ssh", "data": "ssh-ed25519 BBBB k2"}]}
        """;

    [Fact]
    public void ConfigDrive()
    {
        var dir = Path.Combine(Volume("config-2"), "openstack", "latest");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "meta_data.json"), OpenStackMeta);
        File.WriteAllText(Path.Combine(dir, "user_data"), "#ps1\nWrite-Host hi\n");
        File.WriteAllText(Path.Combine(dir, "vendor_data.json"), "{\"cloud-init\": \"#cloud-config\\ntimezone: UTC\\n\"}");
        File.WriteAllText(Path.Combine(dir, "network_data.json"), "{\"links\": [], \"networks\": []}");
        var d = new ConfigDriveDataSource().Load(_env.DsContext())!;
        Assert.Equal("d8e02d56", d.InstanceId);
        Assert.Equal("vm1.novalocal", d.LocalHostname);
        Assert.Equal(new[] { "ssh-rsa AAAA mykey", "ssh-ed25519 BBBB k2" }, d.PublicKeys);
        Assert.Contains("timezone: UTC", Encoding.UTF8.GetString(d.VendorData!));
        Assert.Equal("openstack", d.NetworkFormat);
    }

    [Fact]
    public void OpenStack_http()
    {
        _env.Http.Add("http://169.254.169.254/openstack/latest/meta_data.json", OpenStackMeta);
        _env.Http.Add("http://169.254.169.254/openstack/latest/user_data", "#cloud-config\n");
        var d = new OpenStackDataSource().Load(_env.DsContext())!;
        Assert.Equal("nova", d.AvailabilityZone);
        Assert.NotNull(d.UserData);
        Assert.Null(d.VendorData);
    }

    [Fact]
    public void Ec2_uses_imdsv2_token()
    {
        const string R = "http://169.254.169.254/latest/";
        _env.Http.Add(R + "api/token", "TOKEN");
        _env.Http.Add(R + "meta-data/instance-id", "i-0abc");
        _env.Http.Add(R + "meta-data/placement/availability-zone", "us-east-1b");
        _env.Http.Add(R + "meta-data/local-hostname", "ip-10-0-0-5.ec2.internal");
        _env.Http.Add(R + "meta-data/public-keys/", "0=my-key\n");
        _env.Http.Add(R + "meta-data/public-keys/0/openssh-key", "ssh-rsa AAAA my-key\n");
        _env.Http.Add(R + "user-data", "<powershell>\nWrite-Host hi\n</powershell>");
        var d = new Ec2DataSource().Load(_env.DsContext())!;
        Assert.Equal("i-0abc", d.InstanceId);
        Assert.Equal("us-east-1", d.Region);
        Assert.Equal(new[] { "ssh-rsa AAAA my-key" }, d.PublicKeys);
        Assert.Equal("PUT", _env.Http.Requests[0].Method);
        Assert.Equal("TOKEN", _env.Http.Requests.Last().Headers!["X-aws-ec2-metadata-token"]);
    }

    [Fact]
    public void Azure_imds_user_data()
    {
        var json = "{\"compute\": {\"vmId\": \"vm-123\", \"name\": \"winvm\", \"location\": \"westeurope\", \"userData\": \"" + B64("#cloud-config\nhostname: az\n") +
                   "\", \"osProfile\": {\"computerName\": \"winvm01\"}, \"publicKeys\": [{\"keyData\": \"ssh-rsa AAAA az\", \"path\": \"/home/x\"}]}}";
        _env.Http.Add("http://169.254.169.254/metadata/instance?api-version=2021-02-01", json);
        var cfg = new Map { ["Azure"] = new Map { ["custom_data_path"] = _env.File_("missing.bin") } };
        var d = new AzureDataSource().Load(_env.DsContext(cfg))!;
        Assert.Equal("vm-123", d.InstanceId);
        Assert.Equal("winvm01", d.LocalHostname);
        Assert.Equal("westeurope", d.Region);
        Assert.Contains("hostname: az", Encoding.UTF8.GetString(d.UserData!));
        Assert.Equal("true", _env.Http.Requests[0].Headers!["Metadata"]);
        Assert.Equal(new[] { "ssh-rsa AAAA az" }, d.PublicKeys);
    }

    [Fact]
    public void Gce_keys_and_base64_user_data()
    {
        const string R = "http://169.254.169.254/computeMetadata/v1/";
        _env.Http.Add(R + "instance/id", "123456");
        _env.Http.Add(R + "instance/zone", "projects/1/zones/europe-west1-b");
        _env.Http.Add(R + "instance/hostname", "vm.c.proj.internal");
        _env.Http.Add(R + "instance/attributes/ssh-keys", "alice:ssh-rsa AAAA alice\n");
        _env.Http.Add(R + "project/attributes/ssh-keys", "bob:ssh-ed25519 BBBB bob\n");
        _env.Http.Add(R + "instance/attributes/user-data", B64("#cloud-config\n"));
        _env.Http.Add(R + "instance/attributes/user-data-encoding", "base64");
        var d = new GceDataSource().Load(_env.DsContext())!;
        Assert.Equal("123456", d.InstanceId);
        Assert.Equal("vm", d.LocalHostname);
        Assert.Equal("europe-west1", d.Region);
        Assert.Equal(new[] { "ssh-rsa AAAA alice", "ssh-ed25519 BBBB bob" }, d.PublicKeys);
        Assert.Equal("#cloud-config\n", Encoding.UTF8.GetString(d.UserData!));
        Assert.Equal("Google", _env.Http.Requests[0].Headers!["Metadata-Flavor"]);
    }

    DataSourceContext VMwareContext(Dictionary<string, string> guestinfo)
    {
        _env.Dmi = new DmiInfo(Manufacturer: "VMware, Inc.", Product: "VMware7,1", Uuid: "ABCD-1234");
        _env.Runner.Handler = c =>
        {
            var cmd = c.Args.Last();
            if (!cmd.StartsWith("info-get guestinfo.")) return null;
            return guestinfo.TryGetValue(cmd["info-get guestinfo.".Length..], out var v) ? new CommandResult(0, v + "\n", "") : new CommandResult(1, "", "No value found");
        };
        return new DataSourceContext
        {
            Http = _env.Http, Runner = _env.Runner, Log = _env.Log, Paths = _env.Paths,
            Dmi = new Lazy<DmiInfo>(() => _env.Dmi), FileExists = p => p.EndsWith("vmtoolsd.exe"), Volumes = () => _env.Volumes,
        };
    }

    [Fact]
    public void VMware_guestinfo_with_encodings_network_and_redaction()
    {
        var meta = "instance-id: vm-42\nlocal-hostname: sql01\nnetwork:\n  version: 2\n  ethernets:\n    nic0: {dhcp4: true}\npublic-keys-data: |\n  ssh-rsa AAAA a\n  ssh-rsa BBBB b\nredact: [userdata]\n";
        var ctx = VMwareContext(new()
        {
            ["metadata"] = B64(meta), ["metadata.encoding"] = "base64",
            ["userdata"] = GzB64("#cloud-config\nhostname: sql01\n"), ["userdata.encoding"] = "gzip+base64",
        });
        var ds = new VMwareDataSource();
        Assert.True(ds.Detect(ctx));
        var d = ds.Load(ctx)!;
        Assert.Equal("vm-42", d.InstanceId);
        Assert.Equal("sql01", d.LocalHostname);
        Assert.Equal(2, d.PublicKeys.Count);
        Assert.Contains("hostname: sql01", Encoding.UTF8.GetString(d.UserData!));
        Assert.Equal(2L, d.NetworkConfig!["version"]);
        Assert.Contains(_env.Runner.Calls, c => c.Args.Last() == "info-set guestinfo.userdata ---");
    }

    [Fact]
    public void VMware_falls_back_to_dmi_uuid_and_plain_text()
    {
        var d = new VMwareDataSource().Load(VMwareContext(new() { ["userdata"] = "#ps1\nWrite-Host hi" }))!;
        Assert.Equal("abcd-1234", d.InstanceId);
        Assert.StartsWith("#ps1", Encoding.UTF8.GetString(d.UserData!));
    }

    [Fact]
    public void VMware_ovf_environment()
    {
        var xml = "<?xml version=\"1.0\"?><Environment xmlns=\"http://schemas.dmtf.org/ovf/environment/1\" xmlns:oe=\"http://schemas.dmtf.org/ovf/environment/1\">" +
                  "<PropertySection><Property oe:key=\"instance-id\" oe:value=\"ovf-7\"/><Property oe:key=\"hostname\" oe:value=\"ovfhost\"/>" +
                  "<Property oe:key=\"user-data\" oe:value=\"" + B64("#cloud-config\n") + "\"/><Property oe:key=\"password\" oe:value=\"\"/></PropertySection></Environment>";
        var d = new VMwareDataSource().Load(VMwareContext(new() { ["ovfEnv"] = xml }))!;
        Assert.Equal("ovf-7", d.InstanceId);
        Assert.Equal("ovfhost", d.LocalHostname);
        Assert.Equal("#cloud-config\n", Encoding.UTF8.GetString(d.UserData!));
        Assert.Null(new VMwareDataSource().Load(VMwareContext(new())));
    }

    [Fact]
    public void Detection_follows_smbios()
    {
        DataSourceContext With(DmiInfo dmi) { _env.Dmi = dmi; return _env.DsContext(); }
        var aws = new DmiInfo(Manufacturer: "Amazon EC2", BiosVendor: "Amazon EC2", Uuid: "ec2abcde");
        Assert.True(new Ec2DataSource().Detect(With(aws)));
        Assert.False(new AzureDataSource().Detect(With(aws)));
        Assert.False(new GceDataSource().Detect(With(aws)));
        Assert.False(new OpenStackDataSource().Detect(With(aws)));
        Assert.True(new AzureDataSource().Detect(With(new DmiInfo(Manufacturer: "Microsoft Corporation", ChassisAssetTag: "7783-7084-3265-9085-8269-3286-77"))));
        Assert.True(new GceDataSource().Detect(With(new DmiInfo(Manufacturer: "Google", Product: "Google Compute Engine"))));
        Assert.True(new OpenStackDataSource().Detect(With(new DmiInfo(Manufacturer: "OpenStack Foundation", Product: "OpenStack Nova"))));
        Assert.False(new VMwareDataSource().Detect(With(new DmiInfo(Manufacturer: "VMware, Inc."))));
    }

    [Fact]
    public void Find_respects_order_local_only_and_a_forced_single_entry()
    {
        _env.Http.Add("http://169.254.169.254/openstack/latest/meta_data.json", OpenStackMeta);
        _env.Dmi = new DmiInfo(Manufacturer: "Amazon EC2");
        var all = DataSourceRegistry.All();
        Assert.Null(DataSourceRegistry.Find(all, DataSourceRegistry.DefaultOrder, _env.DsContext(), localOnly: true, TimeSpan.Zero));
        // SMBIOS says EC2, so OpenStack is not probed and the EC2 service does not answer.
        Assert.Null(DataSourceRegistry.Find(all, DataSourceRegistry.DefaultOrder, _env.DsContext(), localOnly: false, TimeSpan.Zero));
        // A single configured datasource is used without detection.
        var forced = DataSourceRegistry.Find(all, new[] { "OpenStack", "None" }, _env.DsContext(), localOnly: false, TimeSpan.Zero);
        Assert.Equal("OpenStack", forced!.DataSource);
    }

    [Fact]
    public void Instance_data_round_trips_through_the_cache()
    {
        var d = new InstanceData
        {
            DataSource = "NoCloud", InstanceId = "i-1", LocalHostname = "h", UserData = new byte[] { 0, 1, 255 },
            MetaData = new Map { ["a"] = new Map { ["b"] = 1L } }, PublicKeys = { "ssh-rsa A" }, NetworkConfig = new Map { ["version"] = 2L },
        };
        var r = InstanceData.FromJson(d.ToJson());
        Assert.Equal(d.UserData, r.UserData);
        Assert.Equal("h", r.LocalHostname);
        Assert.Equal(1L, r.MetaData.GetDict("a")!["b"]);
        Assert.Equal(d.PublicKeys, r.PublicKeys);
        Assert.Equal("redacted for non-administrators", d.ToInstanceDataView(false)["userdata"]);
    }
}
