using System.Text;
using CloudInit.Net;

namespace CloudInit.Os;

/// <summary>Windows implementation. Shells out to PowerShell and the built-in command line tools.</summary>
public sealed class WindowsOs : IOperatingSystem
{
    const string AdminsSid = "S-1-5-32-544";
    const string SystemSid = "S-1-5-18";

    readonly ICommandRunner _run;
    readonly ILog _log;

    public WindowsOs(ICommandRunner runner, ILog log) { _run = runner; _log = log; }

    static readonly Dictionary<string, string> WellKnownGroups = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Administrators"] = AdminsSid, ["admin"] = AdminsSid, ["adm"] = AdminsSid, ["sudo"] = AdminsSid, ["wheel"] = AdminsSid,
        ["Users"] = "S-1-5-32-545",
        ["Remote Desktop Users"] = "S-1-5-32-555",
        ["Remote Management Users"] = "S-1-5-32-580",
    };

    /// <summary>Built-in groups are addressed by SID because their names are localised.</summary>
    static string GroupSelector(string group) =>
        WellKnownGroups.TryGetValue(group, out var sid) ? "-SID " + PowerShell.Q(sid) : "-Name " + PowerShell.Q(group);

    string Ps(string script, IDictionary<string, string>? env = null, TimeSpan? timeout = null)
    {
        var r = PowerShell.Run(_run, "$ErrorActionPreference='Stop'\n" + script, env, timeout);
        if (!r.Ok) throw new OsException($"PowerShell failed ({r.ExitCode}): {FirstLines(r.StdErr.Length > 0 ? r.StdErr : r.StdOut)}");
        return r.StdOut.Trim();
    }

    void Exec(string file, params string[] args)
    {
        var r = _run.Run(file, args);
        if (!r.Ok) throw new OsException($"{file} {string.Join(' ', args)} failed ({r.ExitCode}): {FirstLines(r.StdErr.Length > 0 ? r.StdErr : r.StdOut)}");
    }

    static string FirstLines(string s)
    {
        var lines = s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join(" | ", lines.Take(4));
    }

    static string SystemRoot => Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows";

    // ---- identity ----

    public string GetHostname() => Environment.MachineName;

    public bool SetHostname(string hostname, string? domain)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"$new = {PowerShell.Q(hostname)}");
        sb.AppendLine(@"$pending = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\ComputerName\ComputerName').ComputerName");
        sb.AppendLine(@"$active = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\ComputerName\ActiveComputerName').ComputerName");
        sb.AppendLine("$reboot = $false");
        sb.AppendLine("if ($pending -ine $new) { Rename-Computer -NewName $new -Force -WarningAction SilentlyContinue | Out-Null; $reboot = $true }");
        sb.AppendLine("elseif ($active -ine $new) { $reboot = $true }");
        if (!string.IsNullOrEmpty(domain))
        {
            sb.AppendLine(@"$tcp = 'HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters'");
            sb.AppendLine($"$dom = {PowerShell.Q(domain)}");
            sb.AppendLine("if ((Get-ItemProperty $tcp).'NV Domain' -ine $dom) { Set-ItemProperty $tcp -Name 'NV Domain' -Value $dom; $reboot = $true }");
        }
        sb.AppendLine("if ($reboot) { 'reboot' } else { 'unchanged' }");
        return Ps(sb.ToString()).EndsWith("reboot", StringComparison.Ordinal);
    }

    public string HostsFilePath => Path.Combine(SystemRoot, "System32", "drivers", "etc", "hosts");

    // ---- users and groups ----

    static IDictionary<string, string> Secret(string value) => new Dictionary<string, string> { ["CLOUDINIT_SECRET"] = value };
    const string SecurePw = "$pw = ConvertTo-SecureString $env:CLOUDINIT_SECRET -AsPlainText -Force\n";

    public bool UserExists(string name) =>
        Ps($"if (Get-LocalUser -Name {PowerShell.Q(name)} -ErrorAction SilentlyContinue) {{ 'yes' }} else {{ 'no' }}") == "yes";

    public void CreateUser(string name, string password, string? fullName, string? description)
    {
        var cmd = $"New-LocalUser -Name {PowerShell.Q(name)} -Password $pw -PasswordNeverExpires -AccountNeverExpires";
        if (!string.IsNullOrEmpty(fullName)) cmd += " -FullName " + PowerShell.Q(fullName);
        if (!string.IsNullOrEmpty(description)) cmd += " -Description " + PowerShell.Q(Truncate(description, 48));
        Ps(SecurePw + cmd + " | Out-Null", Secret(password));
    }

    public void SetUserPassword(string name, string password) =>
        Ps(SecurePw + $"Set-LocalUser -Name {PowerShell.Q(name)} -Password $pw", Secret(password));

    public void ExpireUserPassword(string name)
    {
        Ps($"Set-LocalUser -Name {PowerShell.Q(name)} -PasswordNeverExpires $false");
        Exec("net.exe", "user", name, "/logonpasswordchg:yes");
    }

    public void SetUserEnabled(string name, bool enabled) =>
        Ps($"{(enabled ? "Enable" : "Disable")}-LocalUser -Name {PowerShell.Q(name)}");

    public void SetUserExpiry(string name, DateTime expires) =>
        Ps($"Set-LocalUser -Name {PowerShell.Q(name)} -AccountExpires ([datetime]{PowerShell.Q(expires.ToString("yyyy-MM-dd"))})");

    public bool GroupExists(string name) =>
        Ps($"if (Get-LocalGroup {GroupSelector(name)} -ErrorAction SilentlyContinue) {{ 'yes' }} else {{ 'no' }}") == "yes";

    public void CreateGroup(string name) => Ps($"New-LocalGroup -Name {PowerShell.Q(name)} | Out-Null");

    public void AddUserToGroup(string user, string group) =>
        Ps($"try {{ Add-LocalGroupMember {GroupSelector(group)} -Member {PowerShell.Q(user)} }} " +
           "catch [Microsoft.PowerShell.Commands.MemberExistsException] { }");

    public bool IsAdministrator(string user) =>
        // Get-LocalGroupMember throws when the group holds orphaned or directory accounts, so fall back to ADSI.
        Ps($"$u = Get-LocalUser -Name {PowerShell.Q(user)} -ErrorAction SilentlyContinue\n" +
           "if (-not $u) { 'no' } else {\n" +
           "  $found = $false\n" +
           $"  try {{ $found = [bool](Get-LocalGroupMember -SID '{AdminsSid}' | Where-Object {{ $_.SID -eq $u.SID }}) }}\n" +
           "  catch {\n" +
           $"    $g = [ADSI](\"WinNT://./\" + (Get-LocalGroup -SID '{AdminsSid}').Name + \",group\")\n" +
           "    foreach ($m in $g.Invoke('Members')) {\n" +
           "      if ($m.GetType().InvokeMember('Name', 'GetProperty', $null, $m, $null) -ieq $u.Name) { $found = $true }\n" +
           "    }\n" +
           "  }\n" +
           "  if ($found) { 'yes' } else { 'no' }\n}") == "yes";

    public string EnsureUserProfile(string user)
    {
        var script =
            $"$u = Get-LocalUser -Name {PowerShell.Q(user)}\n" +
            "$sid = $u.SID.Value\n" +
            "$key = \"HKLM:\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\ProfileList\\$sid\"\n" +
            "if (-not (Test-Path $key)) {\n" +
            "  Add-Type -Namespace CloudInit -Name Native -MemberDefinition '[DllImport(\"userenv.dll\", CharSet=CharSet.Unicode, SetLastError=true)] public static extern int CreateProfile(string sid, string name, System.Text.StringBuilder path, uint size);'\n" +
            "  $sb = New-Object System.Text.StringBuilder 260\n" +
            "  $hr = [CloudInit.Native]::CreateProfile($sid, $u.Name, $sb, 260)\n" +
            "  if ($hr -ne 0 -and $hr -ne -2147024713) { throw \"CreateProfile failed with HRESULT $hr\" }\n" +
            "}\n" +
            "(Get-ItemProperty $key).ProfileImagePath";
        var dir = Ps(script).Split('\n').Last().Trim();
        if (dir.Length == 0) throw new OsException($"could not determine the profile directory of {user}");
        return dir;
    }

    // ---- ssh, services, ACLs ----

    public string SshConfigDir =>
        Path.Combine(Environment.GetEnvironmentVariable("ProgramData") ?? @"C:\ProgramData", "ssh");

    public void RestrictToAdmins(string path)
    {
        var inherit = Directory.Exists(path) ? "(OI)(CI)" : "";
        Exec("icacls.exe", path, "/inheritance:r", "/grant", $"*{SystemSid}:{inherit}F", "/grant", $"*{AdminsSid}:{inherit}F");
    }

    public void RestrictToUser(string path, string user)
    {
        var inherit = Directory.Exists(path) ? "(OI)(CI)" : "";
        Exec("icacls.exe", path, "/inheritance:r", "/grant", $"*{SystemSid}:{inherit}F", "/grant", $"*{AdminsSid}:{inherit}F",
            "/grant", $"{user}:{inherit}F");
    }

    public bool ServiceExists(string name) =>
        Ps($"if (Get-Service -Name {PowerShell.Q(name)} -ErrorAction SilentlyContinue) {{ 'yes' }} else {{ 'no' }}") == "yes";

    public void RestartService(string name) =>
        Ps($"Set-Service -Name {PowerShell.Q(name)} -StartupType Automatic\nRestart-Service -Name {PowerShell.Q(name)} -Force");

    public void InstallOpenSshServer() =>
        Ps("$cap = Get-WindowsCapability -Online -Name 'OpenSSH.Server*' | Select-Object -First 1\n" +
           "if ($cap -and $cap.State -ne 'Installed') { Add-WindowsCapability -Online -Name $cap.Name | Out-Null }\n" +
           "Set-Service -Name sshd -StartupType Automatic\n" +
           "Start-Service -Name sshd\n" +
           "if (-not (Get-NetFirewallRule -Name 'OpenSSH-Server-In-TCP' -ErrorAction SilentlyContinue)) {\n" +
           "  New-NetFirewallRule -Name 'OpenSSH-Server-In-TCP' -DisplayName 'OpenSSH Server (sshd)' -Enabled True -Direction Inbound -Protocol TCP -Action Allow -LocalPort 22 | Out-Null\n" +
           "}", timeout: TimeSpan.FromMinutes(20));

    // ---- system settings ----

    public void SetTimezone(string windowsTimeZoneId) => Exec("tzutil.exe", "/s", windowsTimeZoneId);

    public void ConfigureNtp(IReadOnlyList<string> servers, bool enabled)
    {
        if (!enabled)
        {
            Ps("Stop-Service w32time -Force -ErrorAction SilentlyContinue\nSet-Service w32time -StartupType Disabled");
            return;
        }
        Ps("Set-Service w32time -StartupType Automatic\nStart-Service w32time");
        if (servers.Count > 0)
            Exec("w32tm.exe", "/config", "/manualpeerlist:" + string.Join(' ', servers.Select(s => s + ",0x8")),
                "/syncfromflags:manual", "/reliable:no", "/update");
        Ps("Restart-Service w32time -Force");
        var r = _run.Run("w32tm.exe", new[] { "/resync", "/nowait" });
        if (!r.Ok) _log.Debug("w32tm /resync: " + FirstLines(r.StdErr + r.StdOut));
    }

    public void SetLocale(string locale) =>
        Ps($"Set-WinSystemLocale -SystemLocale {PowerShell.Q(locale)}\nSet-Culture -CultureInfo {PowerShell.Q(locale)}");

    public void SetKeyboardLayout(string languageTag) =>
        Ps($"Set-WinUserLanguageList -LanguageList {PowerShell.Q(languageTag)} -Force -WarningAction SilentlyContinue\n" +
           $"Set-WinDefaultInputMethodOverride -InputTip $null -ErrorAction SilentlyContinue");

    public void ImportCaCertificate(string pemPath) => Exec("certutil.exe", "-addstore", "-f", "Root", pemPath);

    public bool CommandExists(string name)
    {
        var exts = (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';', StringSplitOptions.RemoveEmptyEntries);
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                if (File.Exists(Path.Combine(dir, name))) return true;
                if (exts.Any(e => File.Exists(Path.Combine(dir, name + e)))) return true;
            }
            catch (ArgumentException) { /* malformed PATH entry */ }
        }
        return false;
    }

    public bool IsRebootPending() =>
        Ps("$keys = 'HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Component Based Servicing\\RebootPending'," +
           "'HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\WindowsUpdate\\Auto Update\\RebootRequired'\n" +
           "$p = $false\nforeach ($k in $keys) { if (Test-Path $k) { $p = $true } }\n" +
           "$sm = Get-ItemProperty 'HKLM:\\SYSTEM\\CurrentControlSet\\Control\\Session Manager' -Name PendingFileRenameOperations -ErrorAction SilentlyContinue\n" +
           "if ($sm -and $sm.PendingFileRenameOperations) { $p = $true }\n" +
           "if ($p) { 'yes' } else { 'no' }") == "yes";

    public bool IsSetupInProgress() =>
        Ps("$s = Get-ItemProperty 'HKLM:\\SYSTEM\\Setup'\n" +
           "if ($s.SystemSetupInProgress -eq 1 -or $s.OOBEInProgress -eq 1) { 'yes' } else { 'no' }") == "yes";

    // ---- disks ----

    public bool ExtendVolume(string driveLetter)
    {
        var l = PowerShell.Q(driveLetter.TrimEnd(':', '\\'));
        return Ps($"$p = Get-Partition -DriveLetter {l}\n" +
                  $"$max = (Get-PartitionSupportedSize -DriveLetter {l}).SizeMax\n" +
                  $"if ($max - $p.Size -gt 1MB) {{ Resize-Partition -DriveLetter {l} -Size $max; 'resized' }} else {{ 'unchanged' }}")
            .EndsWith("resized", StringComparison.Ordinal);
    }

    public bool SetupDisk(int disk, string tableType, IReadOnlyList<int>? layout, bool overwrite)
    {
        var style = tableType.Equals("mbr", StringComparison.OrdinalIgnoreCase) ? "MBR" : "GPT";
        var sb = new StringBuilder();
        sb.AppendLine($"$n = {disk}");
        sb.AppendLine("$d = Get-Disk -Number $n");
        sb.AppendLine("if ($d.IsOffline) { Set-Disk -Number $n -IsOffline $false }");
        sb.AppendLine("if ($d.IsReadOnly) { Set-Disk -Number $n -IsReadOnly $false }");
        sb.AppendLine("$d = Get-Disk -Number $n");
        sb.AppendLine("$skip = $false");
        sb.AppendLine("if ($d.PartitionStyle -ne 'RAW') {");
        sb.AppendLine("  $parts = @(Get-Partition -DiskNumber $n -ErrorAction SilentlyContinue | Where-Object { $_.Type -ne 'Reserved' })");
        sb.AppendLine($"  if ($parts.Count -gt 0 -and -not ${(overwrite ? "true" : "false")}) {{ $skip = $true }}");
        sb.AppendLine("  else { Clear-Disk -Number $n -RemoveData -RemoveOEM -Confirm:$false }");
        sb.AppendLine("}");
        sb.AppendLine("if ($skip) { 'skipped' } else {");
        sb.AppendLine($"  Initialize-Disk -Number $n -PartitionStyle {style}");
        if (layout == null || layout.Count == 0 || (layout.Count == 1 && layout[0] >= 100))
            sb.AppendLine("  New-Partition -DiskNumber $n -UseMaximumSize | Out-Null");
        else
        {
            sb.AppendLine("  $usable = (Get-Disk -Number $n).LargestFreeExtent");
            var total = 0;
            for (var i = 0; i < layout.Count; i++)
            {
                total += layout[i];
                if (i == layout.Count - 1 && total >= 100)
                    sb.AppendLine("  New-Partition -DiskNumber $n -UseMaximumSize | Out-Null");
                else
                    sb.AppendLine($"  New-Partition -DiskNumber $n -Size ([uint64]([math]::Floor($usable * {layout[i]} / 100 / 1MB)) * 1MB) | Out-Null");
            }
        }
        sb.AppendLine("  'created'");
        sb.AppendLine("}");
        return Ps(sb.ToString()).EndsWith("created", StringComparison.Ordinal);
    }

    /// <summary>PowerShell that leaves the target partition in $p. Partition N means the Nth non-reserved partition.</summary>
    static string SelectPartition(VolumeRef v)
    {
        if (v.Label != null)
            return $"$p = Get-Volume -FileSystemLabel {PowerShell.Q(v.Label)} | Select-Object -First 1 | Get-Partition\n";
        if (v.DriveLetter != null)
            return $"$p = Get-Partition -DriveLetter {PowerShell.Q(v.DriveLetter.TrimEnd(':', '\\'))}\n";
        var index = Math.Max((v.Partition ?? 1) - 1, 0);
        return $"$p = @(Get-Partition -DiskNumber {v.Disk ?? 0} | Where-Object {{ $_.Type -ne 'Reserved' }} | Sort-Object PartitionNumber)[{index}]\n" +
               $"if (-not $p) {{ throw 'partition {v} not found' }}\n";
    }

    public bool FormatVolume(VolumeRef volume, string fileSystem, string? label, bool overwrite)
    {
        var fmt = $"$p | Format-Volume -FileSystem {fileSystem} -Confirm:$false -Force";
        if (!string.IsNullOrEmpty(label)) fmt += " -NewFileSystemLabel " + PowerShell.Q(label);
        return Ps(SelectPartition(volume) +
                  "$v = $p | Get-Volume\n" +
                  $"if ($v.FileSystem -and -not ${(overwrite ? "true" : "false")}) {{ 'skipped' }} else {{ {fmt} | Out-Null; 'formatted' }}")
            .EndsWith("formatted", StringComparison.Ordinal);
    }

    public void MountVolume(VolumeRef volume, string mountPoint)
    {
        var mp = mountPoint.Trim();
        var script = SelectPartition(volume);
        if (mp.Length <= 3 && mp.Length >= 1 && char.IsLetter(mp[0]) && mp.TrimEnd('\\').TrimEnd(':').Length == 1)
        {
            var letter = char.ToUpperInvariant(mp[0]);
            script += $"if ($p.DriveLetter -ne '{letter}') {{ $p | Set-Partition -NewDriveLetter '{letter}' }}";
        }
        else
        {
            var q = PowerShell.Q(mp.TrimEnd('\\') + "\\");
            script += $"$path = {q}\n" +
                      "New-Item -ItemType Directory -Force -Path $path | Out-Null\n" +
                      "if ($p.AccessPaths -notcontains $path) { $p | Add-PartitionAccessPath -AccessPath $path }";
        }
        Ps(script);
    }

    public void SetPageFile(string path, long initialMb, long maximumMb) =>
        Ps("$cs = Get-CimInstance Win32_ComputerSystem\n" +
           "if ($cs.AutomaticManagedPagefile) { Set-CimInstance -InputObject $cs -Property @{AutomaticManagedPagefile=$false} }\n" +
           "Get-CimInstance Win32_PageFileSetting | Remove-CimInstance\n" +
           $"New-CimInstance -ClassName Win32_PageFileSetting -Property @{{Name={PowerShell.Q(path)}; InitialSize=[uint32]{initialMb}; MaximumSize=[uint32]{maximumMb}}} | Out-Null");

    // ---- network ----

    public void ApplyNetwork(NetworkState state)
    {
        var script = BuildNetworkScript(state);
        var r = PowerShell.Run(_run, "$ErrorActionPreference='Stop'\n" + script);
        foreach (var line in r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (line.StartsWith("WARN:", StringComparison.Ordinal)) _log.Warn("network: " + line[5..].Trim());
        if (!r.Ok) throw new OsException("applying network configuration failed: " + FirstLines(r.StdErr.Length > 0 ? r.StdErr : r.StdOut));
    }

    public static string BuildNetworkScript(NetworkState state)
    {
        var sb = new StringBuilder();
        sb.AppendLine("function Find-Adapter($mac, $name) {");
        sb.AppendLine("  $a = $null");
        sb.AppendLine("  if ($mac) { $m = $mac.Replace(':','-').ToUpper(); $a = Get-NetAdapter | Where-Object { $_.MacAddress -eq $m } | Select-Object -First 1 }");
        sb.AppendLine("  if (-not $a -and $name) { $a = Get-NetAdapter -Name $name -ErrorAction SilentlyContinue | Select-Object -First 1 }");
        sb.AppendLine("  $a");
        sb.AppendLine("}");
        foreach (var nic in state.Interfaces)
        {
            var mac = nic.Mac == null ? "$null" : PowerShell.Q(nic.Mac);
            var name = nic.Name == null ? "$null" : PowerShell.Q(nic.Name);
            var label = nic.Mac ?? nic.Name ?? "?";
            sb.AppendLine($"$a = Find-Adapter {mac} {name}");
            sb.AppendLine($"if (-not $a) {{ Write-Output 'WARN: no network adapter matches {label.Replace("'", "")}' }} else {{");
            sb.AppendLine("  $i = $a.ifIndex");
            if (!string.IsNullOrEmpty(nic.SetName))
                sb.AppendLine($"  if ($a.Name -ne {PowerShell.Q(nic.SetName)}) {{ Rename-NetAdapter -Name $a.Name -NewName {PowerShell.Q(nic.SetName)} }}");
            if (nic.Mtu is { } mtu)
                sb.AppendLine($"  Get-NetIPInterface -InterfaceIndex $i -ErrorAction SilentlyContinue | Set-NetIPInterface -NlMtuBytes {mtu}");
            foreach (var (family, v6) in new[] { ("IPv4", false), ("IPv6", true) })
            {
                var addrs = nic.Addresses.Where(a => a.Contains(':') == v6).ToList();
                var gw = v6 ? nic.Gateway6 : nic.Gateway4;
                var dhcp = v6 ? nic.Dhcp6 : nic.Dhcp4;
                var all = v6 ? "::/0" : "0.0.0.0/0";
                if (addrs.Count > 0)
                {
                    sb.AppendLine($"  Set-NetIPInterface -InterfaceIndex $i -AddressFamily {family} -Dhcp Disabled");
                    sb.AppendLine($"  Get-NetIPAddress -InterfaceIndex $i -AddressFamily {family} -ErrorAction SilentlyContinue | Where-Object {{ $_.PrefixOrigin -eq 'Manual' }} | Remove-NetIPAddress -Confirm:$false");
                    sb.AppendLine($"  Get-NetRoute -InterfaceIndex $i -DestinationPrefix '{all}' -ErrorAction SilentlyContinue | Remove-NetRoute -Confirm:$false");
                    for (var n = 0; n < addrs.Count; n++)
                    {
                        var parts = addrs[n].Split('/');
                        var cmd = $"  New-NetIPAddress -InterfaceIndex $i -AddressFamily {family} -IPAddress {PowerShell.Q(parts[0])} -PrefixLength {int.Parse(parts[1])}";
                        if (n == 0 && gw != null) cmd += " -DefaultGateway " + PowerShell.Q(gw);
                        sb.AppendLine(cmd + " | Out-Null");
                    }
                }
                else if (dhcp)
                {
                    sb.AppendLine($"  Get-NetIPAddress -InterfaceIndex $i -AddressFamily {family} -ErrorAction SilentlyContinue | Where-Object {{ $_.PrefixOrigin -eq 'Manual' }} | Remove-NetIPAddress -Confirm:$false");
                    sb.AppendLine($"  Set-NetIPInterface -InterfaceIndex $i -AddressFamily {family} -Dhcp Enabled");
                }
            }
            foreach (var r in nic.Routes)
            {
                var cmd = $"  New-NetRoute -InterfaceIndex $i -DestinationPrefix {PowerShell.Q(r.To)} -NextHop {PowerShell.Q(r.Via)}";
                if (r.Metric is { } m) cmd += $" -RouteMetric {m}";
                sb.AppendLine($"  if (-not (Get-NetRoute -InterfaceIndex $i -DestinationPrefix {PowerShell.Q(r.To)} -NextHop {PowerShell.Q(r.Via)} -ErrorAction SilentlyContinue)) {{ {cmd.Trim()} | Out-Null }}");
            }
            var dns = nic.Nameservers.Count > 0 ? nic.Nameservers : state.GlobalNameservers;
            if (dns.Count > 0)
                sb.AppendLine($"  Set-DnsClientServerAddress -InterfaceIndex $i -ServerAddresses {PowerShell.QList(dns)}");
            else if (nic.Dhcp4 && nic.Addresses.Count == 0)
                sb.AppendLine("  Set-DnsClientServerAddress -InterfaceIndex $i -ResetServerAddresses");
            if (nic.Search.Count > 0)
                sb.AppendLine($"  Set-DnsClient -InterfaceIndex $i -ConnectionSpecificSuffix {PowerShell.Q(nic.Search[0])}");
            sb.AppendLine("}");
        }
        var search = state.GlobalSearch.Concat(state.Interfaces.SelectMany(i => i.Search)).Distinct().ToList();
        if (search.Count > 0)
            sb.AppendLine($"Set-DnsClientGlobalSetting -SuffixSearchList {PowerShell.QList(search)}");
        return sb.ToString();
    }

    public void SetDns(IReadOnlyList<string> nameservers, IReadOnlyList<string> searchDomains)
    {
        var sb = new StringBuilder();
        if (nameservers.Count > 0)
            sb.AppendLine("Get-NetAdapter | Where-Object { $_.Status -eq 'Up' } | ForEach-Object { " +
                          $"Set-DnsClientServerAddress -InterfaceIndex $_.ifIndex -ServerAddresses {PowerShell.QList(nameservers)} }}");
        if (searchDomains.Count > 0)
            sb.AppendLine($"Set-DnsClientGlobalSetting -SuffixSearchList {PowerShell.QList(searchDomains)}");
        if (sb.Length > 0) Ps(sb.ToString());
    }

    // ---- power ----

    public void Shutdown(PowerAction action, int delaySeconds, string? message)
    {
        var args = new List<string> { action == PowerAction.Reboot ? "/r" : "/s", "/f", "/t", Math.Max(delaySeconds, 0).ToString() };
        if (!string.IsNullOrEmpty(message)) { args.Add("/c"); args.Add(Truncate(message, 500)); }
        Exec("shutdown.exe", args.ToArray());
    }

    static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
