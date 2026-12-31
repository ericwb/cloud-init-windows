using System.Net;

namespace CloudInit.Net;

public sealed record NetRoute(string To, string Via, int? Metric = null);

public sealed class NetInterface
{
    public string? Name { get; set; }
    public string? Mac { get; set; }
    public string? SetName { get; set; }
    public bool Dhcp4 { get; set; }
    public bool Dhcp6 { get; set; }
    /// <summary>Static addresses in CIDR form.</summary>
    public List<string> Addresses { get; } = new();
    public string? Gateway4 { get; set; }
    public string? Gateway6 { get; set; }
    public List<string> Nameservers { get; } = new();
    public List<string> Search { get; } = new();
    public int? Mtu { get; set; }
    public List<NetRoute> Routes { get; } = new();
}

public sealed class NetworkState
{
    public bool Disabled { get; set; }
    public List<NetInterface> Interfaces { get; } = new();
    public List<string> GlobalNameservers { get; } = new();
    public List<string> GlobalSearch { get; } = new();
    public List<string> Warnings { get; } = new();
}

/// <summary>Parses cloud-init network config v1 and v2 and OpenStack network_data.json.</summary>
public static class NetworkConfig
{
    public static NetworkState Parse(Map cfg)
    {
        if (cfg.GetDict("network") is { } inner) cfg = inner;
        var state = new NetworkState();
        if (Cfg.Str(cfg.Get("config")) == "disabled") { state.Disabled = true; return state; }
        var version = Cfg.Int(cfg.Get("version")) ?? (cfg.Has("ethernets") ? 2 : 1);
        if (version == 2) ParseV2(cfg, state); else ParseV1(cfg, state);
        return state;
    }

    static void ParseV1(Map cfg, NetworkState state)
    {
        foreach (var item in cfg.GetList("config") ?? new List<object?>())
        {
            if (item is not Map e) continue;
            var type = e.GetStr("type") ?? "";
            switch (type)
            {
                case "physical":
                    var nic = new NetInterface { Name = e.GetStr("name"), Mac = NormalizeMac(e.GetStr("mac_address")), Mtu = (int?)Cfg.Int(e.Get("mtu")) };
                    foreach (var s in e.GetList("subnets") ?? new List<object?>())
                        if (s is Map sub) ParseV1Subnet(sub, nic);
                    state.Interfaces.Add(nic);
                    break;
                case "nameserver":
                    state.GlobalNameservers.AddRange(Cfg.StrList(e.Get("address")));
                    state.GlobalSearch.AddRange(Cfg.StrList(e.Get("search")));
                    break;
                case "route":
                    state.Warnings.Add("network v1: top-level route entries are not supported; put routes under a subnet");
                    break;
                default:
                    state.Warnings.Add($"network v1: interface type '{type}' is not supported on Windows");
                    break;
            }
        }
    }

    static void ParseV1Subnet(Map sub, NetInterface nic)
    {
        var type = sub.GetStr("type") ?? "";
        if (type is "dhcp" or "dhcp4") { nic.Dhcp4 = true; }
        else if (type is "dhcp6" or "ipv6_dhcpv6-stateful" or "ipv6_dhcpv6-stateless" or "ipv6_slaac") { nic.Dhcp6 = true; }
        else if (type is "static" or "static6")
        {
            var addr = sub.GetStr("address");
            if (addr != null)
            {
                if (!addr.Contains('/'))
                {
                    var mask = sub.GetStr("netmask");
                    var v6 = addr.Contains(':');
                    addr += "/" + (mask == null ? (v6 ? 64 : 24) : PrefixLength(mask));
                }
                nic.Addresses.Add(addr);
            }
            var gw = sub.GetStr("gateway");
            if (gw != null) { if (gw.Contains(':')) nic.Gateway6 = gw; else nic.Gateway4 = gw; }
        }
        AddUnique(nic.Nameservers, Cfg.StrList(sub.Get("dns_nameservers")));
        AddUnique(nic.Search, Cfg.StrList(sub.Get("dns_search")));
        foreach (var r in sub.GetList("routes") ?? new List<object?>())
        {
            if (r is not Map rm) continue;
            var dest = rm.GetStr("network") ?? rm.GetStr("destination");
            var via = rm.GetStr("gateway");
            if (dest == null || via == null) continue;
            if (!dest.Contains('/')) dest += "/" + PrefixLength(rm.GetStr("netmask") ?? (dest.Contains(':') ? "128" : "255.255.255.255"));
            AddRoute(nic, dest, via, (int?)Cfg.Int(rm.Get("metric")));
        }
    }

    static void ParseV2(Map cfg, NetworkState state)
    {
        foreach (var kind in new[] { "bonds", "bridges", "vlans", "wifis", "tunnels" })
            if (cfg.Has(kind)) state.Warnings.Add($"network v2: '{kind}' is not supported on Windows");
        foreach (var kv in cfg.GetDict("ethernets") ?? new Map())
        {
            if (kv.Value is not Map e) continue;
            var match = e.GetDict("match");
            var nic = new NetInterface
            {
                Name = match.GetStr("name") ?? (match == null ? kv.Key : null),
                Mac = NormalizeMac(match.GetStr("macaddress")),
                SetName = e.GetStr("set-name"),
                Dhcp4 = e.GetBool("dhcp4", false),
                Dhcp6 = e.GetBool("dhcp6", false),
                Mtu = (int?)Cfg.Int(e.Get("mtu")),
                Gateway4 = e.GetStr("gateway4"),
                Gateway6 = e.GetStr("gateway6"),
            };
            if (nic.Name != null && nic.Name.IndexOfAny(new[] { '*', '?' }) >= 0) nic.Name = null;
            if (nic.Name == null && nic.Mac == null) nic.Name = kv.Key;
            foreach (var a in Cfg.StrList(e.Get("addresses"))) nic.Addresses.Add(a.Contains('/') ? a : a + (a.Contains(':') ? "/64" : "/24"));
            var ns = e.GetDict("nameservers");
            AddUnique(nic.Nameservers, Cfg.StrList(ns.Get("addresses")));
            AddUnique(nic.Search, Cfg.StrList(ns.Get("search")));
            foreach (var r in e.GetList("routes") ?? new List<object?>())
            {
                if (r is not Map rm) continue;
                var to = rm.GetStr("to");
                var via = rm.GetStr("via");
                if (to == null || via == null) continue;
                if (to == "default") to = via.Contains(':') ? "::/0" : "0.0.0.0/0";
                AddRoute(nic, to, via, (int?)Cfg.Int(rm.Get("metric")));
            }
            state.Interfaces.Add(nic);
        }
    }

    /// <summary>Converts OpenStack network_data.json (links, networks, services).</summary>
    public static NetworkState ParseOpenStack(Map data)
    {
        var state = new NetworkState();
        var byId = new Dictionary<string, NetInterface>();
        foreach (var l in data.GetList("links") ?? new List<object?>())
        {
            if (l is not Map link) continue;
            var id = link.GetStr("id") ?? "";
            var type = link.GetStr("type") ?? "phy";
            if (type is "bond" or "vlan") { state.Warnings.Add($"OpenStack link type '{type}' is not supported on Windows"); continue; }
            var nic = new NetInterface { Mac = NormalizeMac(link.GetStr("ethernet_mac_address")), Mtu = (int?)Cfg.Int(link.Get("mtu")) };
            byId[id] = nic;
            state.Interfaces.Add(nic);
        }
        foreach (var n in data.GetList("networks") ?? new List<object?>())
        {
            if (n is not Map net) continue;
            if (!byId.TryGetValue(net.GetStr("link") ?? "", out var nic)) continue;
            var type = net.GetStr("type") ?? "";
            if (type is "ipv4_dhcp" or "dhcp4" or "dhcp") nic.Dhcp4 = true;
            else if (type.StartsWith("ipv6_", StringComparison.Ordinal) || type == "dhcp6") nic.Dhcp6 = true;
            else if (net.GetStr("ip_address") is { } ip)
            {
                var v6 = ip.Contains(':');
                nic.Addresses.Add(ip + "/" + PrefixLength(net.GetStr("netmask") ?? (v6 ? "64" : "24")));
                if (net.GetStr("gateway") is { } gw) { if (v6) nic.Gateway6 = gw; else nic.Gateway4 = gw; }
            }
            foreach (var r in net.GetList("routes") ?? new List<object?>())
            {
                if (r is not Map rm || rm.GetStr("gateway") is not { } via || rm.GetStr("network") is not { } dest) continue;
                AddRoute(nic, dest + "/" + PrefixLength(rm.GetStr("netmask") ?? "0"), via, null);
            }
            AddUnique(nic.Nameservers, Cfg.StrList(net.Get("dns_nameservers")));
            foreach (var s in net.GetList("services") ?? new List<object?>())
                if (s is Map sm && sm.GetStr("type") == "dns" && sm.GetStr("address") is { } a) AddUnique(nic.Nameservers, new[] { a });
        }
        foreach (var s in data.GetList("services") ?? new List<object?>())
            if (s is Map sm && sm.GetStr("type") == "dns" && sm.GetStr("address") is { } a) AddUnique(state.GlobalNameservers, new[] { a });
        return state;
    }

    static void AddRoute(NetInterface nic, string to, string via, int? metric)
    {
        // A default route is the gateway; keep it there so it is applied with the address.
        if (to is "0.0.0.0/0" && nic.Gateway4 == null) { nic.Gateway4 = via; return; }
        if (to is "::/0" && nic.Gateway6 == null) { nic.Gateway6 = via; return; }
        nic.Routes.Add(new NetRoute(to, via, metric));
    }

    static void AddUnique(List<string> target, IEnumerable<string> items)
    {
        foreach (var i in items) if (!target.Contains(i)) target.Add(i);
    }

    public static string? NormalizeMac(string? mac) => string.IsNullOrWhiteSpace(mac) ? null : mac.Trim().Replace('-', ':').ToLowerInvariant();

    /// <summary>Accepts a prefix length ("24") or a dotted/IPv6 netmask ("255.255.255.0").</summary>
    public static int PrefixLength(string mask)
    {
        if (int.TryParse(mask, out var n)) return n;
        if (!IPAddress.TryParse(mask, out var ip)) throw new FormatException($"invalid netmask '{mask}'");
        var bits = 0;
        foreach (var b in ip.GetAddressBytes())
            for (var i = 7; i >= 0; i--)
            {
                if ((b & (1 << i)) == 0) return bits;
                bits++;
            }
        return bits;
    }
}
