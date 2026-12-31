using System.IO.Compression;
using System.Text;
using CloudInit.Net;
using CloudInit.Os;
using CloudInit.UserData;

namespace CloudInit.Tests;

public class YamlTests
{
    [Fact]
    public void Scalars_follow_yaml_1_1_like_pyyaml()
    {
        var m = YamlUtil.LoadMap("a: yes\nb: 'yes'\nc: 0644\nd: 12\ne: 1.5\nf: ~\ng: hello\nh: \"0644\"\ni: 0x1F\n");
        Assert.Equal(true, m["a"]);
        Assert.Equal("yes", m["b"]);
        Assert.Equal(420L, m["c"]);
        Assert.Equal(12L, m["d"]);
        Assert.Equal(1.5, m["e"]);
        Assert.Null(m["f"]);
        Assert.Equal("hello", m["g"]);
        Assert.Equal("0644", m["h"]);
        Assert.Equal(31L, m["i"]);
    }

    [Fact]
    public void Binary_tag_and_nesting()
    {
        var m = YamlUtil.LoadMap("files:\n  - content: !!binary |\n      aGVsbG8=\n    path: x\n");
        var f = (Map)m.GetList("files")![0]!;
        Assert.Equal("hello", Encoding.UTF8.GetString((byte[])f["content"]!));
    }

    [Fact]
    public void Empty_document_is_empty_map_and_list_root_is_rejected()
    {
        Assert.Empty(YamlUtil.LoadMap("#cloud-config\n"));
        Assert.Throws<FormatException>(() => YamlUtil.LoadMap("- a\n- b\n"));
    }
}

public class MergerTests
{
    static Map Y(string s) => YamlUtil.LoadMap(s);

    [Fact]
    public void Default_recurses_dicts_and_replaces_lists_and_scalars()
    {
        var r = ConfigMerger.MergeDefault(Y("a: {x: 1, y: 2}\nl: [1, 2]\ns: old\nkeep: k"), Y("a: {y: 3, z: 4}\nl: [3]\ns: new"));
        Assert.Equal(new Map { ["x"] = 1L, ["y"] = 3L, ["z"] = 4L }, r.GetDict("a"));
        Assert.Equal(new List<object?> { 3L }, r.GetList("l"));
        Assert.Equal("new", r["s"]);
        Assert.Equal("k", r["keep"]);
    }

    [Fact]
    public void Append_options()
    {
        var m = new ConfigMerger("list(append)+dict(recurse_array)+str(append)");
        var r = m.Merge(Y("runcmd: [a]\ns: foo"), Y("runcmd: [b]\ns: bar"));
        Assert.Equal(new List<object?> { "a", "b" }, r.GetList("runcmd"));
        Assert.Equal("foobar", r["s"]);
    }

    [Fact]
    public void Inputs_are_not_modified()
    {
        var a = Y("d: {x: 1}");
        ConfigMerger.MergeDefault(a, Y("d: {y: 2}"));
        Assert.Single(a.GetDict("d")!);
    }

    [Fact]
    public void Allow_delete_removes_keys()
    {
        var r = new ConfigMerger("dict(allow_delete)").Merge(Y("a: 1\nb: 2"), Y("a: ~"));
        Assert.False(r.ContainsKey("a"));
    }
}

public class UserDataTests
{
    static UserDataProcessor P(FakeHttp? http = null, MemoryLog? log = null, Map? vars = null) => new(http ?? new FakeHttp(), log ?? new MemoryLog(), vars);
    static byte[] B(string s) => Encoding.UTF8.GetBytes(s);

    [Fact]
    public void Cloud_config()
    {
        var r = P().Process(B("#cloud-config\nhostname: web01\nruncmd:\n  - echo hi\n"));
        Assert.Equal("web01", r.CloudConfig["hostname"]);
        Assert.Empty(r.Scripts);
    }

    [Theory]
    [InlineData("#ps1_sysnative\nWrite-Host hi\n", ".ps1")]
    [InlineData("#ps1\nWrite-Host hi\n", ".ps1")]
    [InlineData("rem cmd\necho hi\n", ".cmd")]
    [InlineData("#!/usr/bin/env pwsh\nWrite-Host hi\n", ".ps1")]
    [InlineData("#!/usr/bin/python3\nprint(1)\n", ".py")]
    [InlineData("#!/bin/bash\necho hi\n", ".sh")]
    public void Scripts_get_an_extension_for_their_interpreter(string text, string ext)
    {
        var r = P().Process(B(text));
        Assert.Equal(ext, Path.GetExtension(Assert.Single(r.Scripts).FileName));
    }

    [Fact]
    public void Gzip_is_decompressed()
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionMode.Compress)) gz.Write(B("#cloud-config\nfqdn: a.example.com\n"));
        Assert.Equal("a.example.com", P().Process(ms.ToArray()).CloudConfig["fqdn"]);
    }

    const string Multipart = """
        Content-Type: multipart/mixed; boundary="===B==="
        MIME-Version: 1.0

        --===B===
        Content-Type: text/cloud-config; charset="us-ascii"
        Content-Disposition: attachment; filename="a.cfg"

        #cloud-config
        packages: [git]
        runcmd: [one]

        --===B===
        Content-Type: text/x-shellscript
        Content-Transfer-Encoding: base64
        Content-Disposition: attachment; filename="setup.ps1"

        I3BzMQpXcml0ZS1Ib3N0IGhp

        --===B===
        Content-Type: text/cloud-config
        X-Merge-Type: list(append)+dict(recurse_array)+str()

        #cloud-config
        runcmd: [two]

        --===B===
        Content-Type: text/cloud-boothook

        #cloud-boothook
        rem cmd
        echo boot

        --===B===
        Content-Type: text/x-shellscript-per-boot

        #ps1
        Write-Host every boot
        --===B===--
        """;

    [Fact]
    public void Mime_multipart_with_merge_header_scripts_and_boothook()
    {
        var r = P().Process(B(Multipart));
        Assert.Equal(new List<object?> { "git" }, r.CloudConfig.GetList("packages"));
        Assert.Equal(new List<object?> { "one", "two" }, r.CloudConfig.GetList("runcmd"));
        Assert.Equal(2, r.Scripts.Count);
        Assert.Equal("setup.ps1", r.Scripts[0].FileName);
        Assert.Equal("#ps1\nWrite-Host hi", Encoding.UTF8.GetString(r.Scripts[0].Content));
        Assert.Equal(ScriptFrequency.PerBoot, r.Scripts[1].Frequency);
        var hook = Assert.Single(r.BootHooks);
        Assert.Equal(".cmd", Path.GetExtension(hook.FileName));
        Assert.StartsWith("rem cmd", Encoding.UTF8.GetString(hook.Content));
    }

    [Fact]
    public void Boothook_without_an_interpreter_line_defaults_to_batch_and_parts_are_numbered_by_leaf()
    {
        var r = P().Process(B("#cloud-config-archive\n- |\n  #cloud-boothook\n  echo hook\n- |\n  #cloud-boothook\n  #ps1\n  Write-Host hook\n"));
        Assert.Equal(new[] { "part-001.cmd", "part-002.ps1" }, r.BootHooks.Select(h => h.FileName));
        Assert.Equal("echo hook\n", Encoding.UTF8.GetString(r.BootHooks[0].Content));
    }

    [Fact]
    public void Cloud_config_archive()
    {
        var text = "#cloud-config-archive\n- type: text/cloud-config\n  content: |\n    hostname: a\n- |\n  #ps1\n  Write-Host x\n- content: \"rem cmd\\necho y\"\n  filename: y.cmd\n";
        var r = P().Process(B(text));
        Assert.Equal("a", r.CloudConfig["hostname"]);
        Assert.Equal(2, r.Scripts.Count);
        Assert.Equal("y.cmd", r.Scripts[1].FileName);
    }

    [Fact]
    public void Include_fetches_urls_and_reports_failures()
    {
        var http = new FakeHttp();
        http.Add("http://cfg/a", "#cloud-config\ntimezone: UTC\n");
        var log = new MemoryLog();
        var r = P(http, log).Process(B("#include\nhttp://cfg/a\n# comment\nhttp://cfg/missing\n"));
        Assert.Equal("UTC", r.CloudConfig["timezone"]);
        Assert.Contains(log.Warnings, w => w.Contains("http://cfg/missing"));
    }

    [Fact]
    public void Ec2_style_tags()
    {
        var r = P().Process(B("<script>\necho a\n</script>\n<powershell>\nWrite-Host b\n</powershell>\n<persist>true</persist>"));
        Assert.Equal(new[] { ".cmd", ".ps1" }, r.Scripts.Select(s => Path.GetExtension(s.FileName)));
        Assert.All(r.Scripts, s => Assert.Equal(ScriptFrequency.PerBoot, s.Frequency));
    }

    [Fact]
    public void Jinja_variables_are_substituted()
    {
        var vars = new Map { ["v1"] = new Map { ["local_hostname"] = "web01" }, ["ds"] = new Map { ["meta_data"] = new Map { ["instance-id"] = "i-1" } } };
        var log = new MemoryLog();
        var r = P(log: log, vars: vars).Process(B("## template: jinja\n#cloud-config\nfqdn: {{ v1.local_hostname }}.example.com\nid: {{ds.meta_data.instance_id}}\nx: {{ nope }}\n"));
        Assert.Equal("web01.example.com", r.CloudConfig["fqdn"]);
        Assert.Equal("i-1", r.CloudConfig["id"]);
        Assert.Equal("CI_MISSING_JINJA_VAR/nope", r.CloudConfig["x"]);
        Assert.Single(log.Warnings);
    }

    [Fact]
    public void Invalid_yaml_and_unknown_content_are_reported_not_thrown()
    {
        var log = new MemoryLog();
        var r = P(log: log).Process(B("#cloud-config\na: [unclosed\n"));
        Assert.Empty(r.CloudConfig);
        Assert.Single(log.Errors);
        P(log: log).Process(B("just some text"));
        Assert.Contains(log.Warnings, w => w.Contains("unrecognised"));
    }
}

public class NetworkTests
{
    [Fact]
    public void V1_static_and_dhcp()
    {
        var s = NetworkConfig.Parse(YamlUtil.LoadMap("""
            version: 1
            config:
              - type: physical
                name: eth0
                mac_address: "00:50:56:AA:BB:CC"
                mtu: 9000
                subnets:
                  - type: static
                    address: 10.0.0.5
                    netmask: 255.255.255.0
                    gateway: 10.0.0.1
                    dns_nameservers: [10.0.0.2]
                    dns_search: [example.com]
                    routes:
                      - network: 192.168.0.0
                        netmask: 255.255.0.0
                        gateway: 10.0.0.254
              - type: physical
                name: eth1
                subnets: [{type: dhcp}]
              - type: nameserver
                address: [1.1.1.1]
              - type: bond
                name: bond0
            """));
        Assert.Equal(2, s.Interfaces.Count);
        var a = s.Interfaces[0];
        Assert.Equal("00:50:56:aa:bb:cc", a.Mac);
        Assert.Equal(new[] { "10.0.0.5/24" }, a.Addresses);
        Assert.Equal("10.0.0.1", a.Gateway4);
        Assert.Equal(9000, a.Mtu);
        Assert.Equal(new NetRoute("192.168.0.0/16", "10.0.0.254"), Assert.Single(a.Routes));
        Assert.True(s.Interfaces[1].Dhcp4);
        Assert.Equal(new[] { "1.1.1.1" }, s.GlobalNameservers);
        Assert.Contains(s.Warnings, w => w.Contains("bond"));
    }

    [Fact]
    public void V2_with_match_and_wrapped_in_network_key()
    {
        var s = NetworkConfig.Parse(YamlUtil.LoadMap("""
            network:
              version: 2
              ethernets:
                nic0:
                  match: {macaddress: "00-50-56-aa-bb-cc"}
                  set-name: lan
                  addresses: [10.1.1.10/24, "fd00::10/64"]
                  gateway4: 10.1.1.1
                  nameservers: {addresses: [8.8.8.8], search: [corp.local]}
                  routes: [{to: default, via: "fd00::1"}, {to: 172.16.0.0/12, via: 10.1.1.254, metric: 50}]
                eth1: {dhcp4: true}
            """));
        var a = s.Interfaces[0];
        Assert.Equal("00:50:56:aa:bb:cc", a.Mac);
        Assert.Null(a.Name);
        Assert.Equal("lan", a.SetName);
        Assert.Equal("fd00::1", a.Gateway6);
        Assert.Equal(new NetRoute("172.16.0.0/12", "10.1.1.254", 50), Assert.Single(a.Routes));
        Assert.Equal("eth1", s.Interfaces[1].Name);
        Assert.True(s.Interfaces[1].Dhcp4);
    }

    [Fact]
    public void Disabled_and_prefix_lengths()
    {
        Assert.True(NetworkConfig.Parse(YamlUtil.LoadMap("network: {config: disabled}")).Disabled);
        Assert.Equal(20, NetworkConfig.PrefixLength("255.255.240.0"));
        Assert.Equal(64, NetworkConfig.PrefixLength("64"));
        Assert.Throws<FormatException>(() => NetworkConfig.PrefixLength("nonsense"));
    }

    [Fact]
    public void OpenStack_network_data()
    {
        var json = """
            {"links":[{"id":"tap1","ethernet_mac_address":"fa:16:3e:00:00:01","mtu":1450,"type":"ovs"},
                      {"id":"tap2","ethernet_mac_address":"fa:16:3e:00:00:02","type":"ovs"}],
             "networks":[{"id":"n1","link":"tap1","type":"ipv4","ip_address":"192.168.1.10","netmask":"255.255.255.0",
                          "routes":[{"network":"0.0.0.0","netmask":"0.0.0.0","gateway":"192.168.1.1"}]},
                         {"id":"n2","link":"tap2","type":"ipv4_dhcp"}],
             "services":[{"type":"dns","address":"9.9.9.9"}]}
            """;
        var s = NetworkConfig.ParseOpenStack((Map)JsonUtil.Parse(json)!);
        Assert.Equal(new[] { "192.168.1.10/24" }, s.Interfaces[0].Addresses);
        Assert.Equal("192.168.1.1", s.Interfaces[0].Gateway4);
        Assert.Equal(1450, s.Interfaces[0].Mtu);
        Assert.True(s.Interfaces[1].Dhcp4);
        Assert.Equal(new[] { "9.9.9.9" }, s.GlobalNameservers);
    }

    [Fact]
    public void Network_script_contains_the_expected_cmdlets()
    {
        var s = new NetworkState();
        var nic = new NetInterface { Mac = "00:50:56:aa:bb:cc", Gateway4 = "10.0.0.1", Mtu = 9000, SetName = "lan" };
        nic.Addresses.Add("10.0.0.5/24");
        nic.Nameservers.Add("10.0.0.2");
        nic.Search.Add("example.com");
        nic.Routes.Add(new NetRoute("192.168.0.0/16", "10.0.0.254", 10));
        s.Interfaces.Add(nic);
        s.Interfaces.Add(new NetInterface { Name = "Ethernet1", Dhcp4 = true });
        var ps = WindowsOs.BuildNetworkScript(s);
        Assert.Contains("Find-Adapter '00:50:56:aa:bb:cc' $null", ps);
        Assert.Contains("New-NetIPAddress -InterfaceIndex $i -AddressFamily IPv4 -IPAddress '10.0.0.5' -PrefixLength 24 -DefaultGateway '10.0.0.1'", ps);
        Assert.Contains("Set-NetIPInterface -InterfaceIndex $i -AddressFamily IPv4 -Dhcp Disabled", ps);
        Assert.Contains("-NlMtuBytes 9000", ps);
        Assert.Contains("Rename-NetAdapter -Name $a.Name -NewName 'lan'", ps);
        Assert.Contains("New-NetRoute -InterfaceIndex $i -DestinationPrefix '192.168.0.0/16' -NextHop '10.0.0.254' -RouteMetric 10", ps);
        Assert.Contains("Set-DnsClientServerAddress -InterfaceIndex $i -ServerAddresses @('10.0.0.2')", ps);
        Assert.Contains("Find-Adapter $null 'Ethernet1'", ps);
        Assert.Contains("-AddressFamily IPv4 -Dhcp Enabled", ps);
        Assert.Contains("Set-DnsClientGlobalSetting -SuffixSearchList @('example.com')", ps);
    }
}
