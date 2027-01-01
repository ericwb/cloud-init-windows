using System.Text;
using CloudInit.DataSources;
using CloudInit.Engine;
using CloudInit.Modules;
using CloudInit.Net;
using CloudInit.Os;

namespace CloudInit.Tests;

public sealed class FakeRunner : ICommandRunner
{
    public sealed record Call(string File, List<string> Args, IDictionary<string, string>? Env)
    {
        public string? Script => PowerShell.Decode(Args);
        public string Line => File + " " + string.Join(' ', Args);
    }

    public List<Call> Calls { get; } = new();
    public Func<Call, CommandResult?>? Handler { get; set; }

    public CommandResult Run(string file, IEnumerable<string> args, IDictionary<string, string>? env = null, string? stdin = null, TimeSpan? timeout = null)
    {
        var call = new Call(file, args.ToList(), env);
        Calls.Add(call);
        return Handler?.Invoke(call) ?? new CommandResult(0, "", "");
    }

    public IEnumerable<string> Lines => Calls.Select(c => c.Line);
    public IEnumerable<string> Scripts => Calls.Select(c => c.Script).Where(s => s != null)!;
}

public sealed class FakeHttp : IHttp
{
    public Dictionary<string, (int Status, string Body)> Routes { get; } = new();
    public List<(string Method, string Url, IDictionary<string, string>? Headers, string Body)> Requests { get; } = new();

    public void Add(string url, string body, int status = 200) => Routes[url] = (status, body);

    public HttpResult Send(string method, string url, IDictionary<string, string>? headers = null, byte[]? body = null, TimeSpan? timeout = null)
    {
        Requests.Add((method, url, headers, body == null ? "" : Encoding.UTF8.GetString(body)));
        return Routes.TryGetValue(url, out var r) ? new HttpResult(r.Status, Encoding.UTF8.GetBytes(r.Body)) : new HttpResult(404, Array.Empty<byte>());
    }
}

public sealed class FakeOs : IOperatingSystem
{
    readonly string _dir;
    public List<string> Calls { get; } = new();
    public HashSet<string> Users { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, HashSet<string>> Groups { get; } = new(StringComparer.OrdinalIgnoreCase) { ["Administrators"] = new(StringComparer.OrdinalIgnoreCase) };
    public Dictionary<string, string> PasswordsSet { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Commands { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Services { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string Hostname { get; set; } = "WIN-OLD";
    public bool RebootPending { get; set; }
    public bool HostnameNeedsReboot { get; set; } = true;
    public NetworkState? AppliedNetwork { get; private set; }

    public FakeOs(string dir)
    {
        _dir = dir;
        Directory.CreateDirectory(dir);
        File.WriteAllText(HostsFilePath, "127.0.0.1 localhost\n");
    }

    void Log(string s) => Calls.Add(s);

    public string GetHostname() => Hostname;
    public bool SetHostname(string hostname, string? domain)
    {
        Log($"SetHostname({hostname},{domain})");
        var changed = !hostname.Equals(Hostname, StringComparison.OrdinalIgnoreCase);
        Hostname = hostname;
        return changed && HostnameNeedsReboot;
    }
    public string HostsFilePath => Path.Combine(_dir, "hosts");

    public bool UserExists(string name) => Users.Contains(name);
    public void CreateUser(string name, string password, string? fullName, string? description)
    {
        Log($"CreateUser({name})");
        Users.Add(name);
        PasswordsSet[name] = password;
    }
    public void SetUserPassword(string name, string password) { Log($"SetUserPassword({name})"); PasswordsSet[name] = password; }
    public void ExpireUserPassword(string name) => Log($"ExpireUserPassword({name})");
    public void SetUserEnabled(string name, bool enabled) => Log($"SetUserEnabled({name},{enabled})");
    public void SetUserExpiry(string name, DateTime expires) => Log($"SetUserExpiry({name},{expires:yyyy-MM-dd})");
    public bool GroupExists(string name) => Groups.ContainsKey(name);
    public void CreateGroup(string name) { Log($"CreateGroup({name})"); Groups[name] = new(StringComparer.OrdinalIgnoreCase); }
    public void AddUserToGroup(string user, string group) { Log($"AddUserToGroup({user},{group})"); Groups[group].Add(user); }
    public bool IsAdministrator(string user) => Groups["Administrators"].Contains(user);
    public string EnsureUserProfile(string user)
    {
        var d = Path.Combine(_dir, "Users", user);
        Directory.CreateDirectory(d);
        return d;
    }

    public string SshConfigDir => Path.Combine(_dir, "ssh");
    public void RestrictToAdmins(string path) => Log($"RestrictToAdmins({Path.GetFileName(path)})");
    public void RestrictToUser(string path, string user) => Log($"RestrictToUser({Path.GetFileName(path)},{user})");
    public bool ServiceExists(string name) => Services.Contains(name);
    public void RestartService(string name) => Log($"RestartService({name})");
    public void InstallOpenSshServer() { Log("InstallOpenSshServer()"); Directory.CreateDirectory(SshConfigDir); Services.Add("sshd"); }

    public void SetTimezone(string id) => Log($"SetTimezone({id})");
    public void ConfigureNtp(IReadOnlyList<string> servers, bool enabled) => Log($"ConfigureNtp({string.Join(',', servers)},{enabled})");
    public void SetLocale(string locale) => Log($"SetLocale({locale})");
    public void SetKeyboardLayout(string tag) => Log($"SetKeyboardLayout({tag})");
    public void ImportCaCertificate(string pemPath) => Log($"ImportCaCertificate({Path.GetFileName(pemPath)})");

    public bool CommandExists(string name) => Commands.Contains(name);
    public bool IsRebootPending() => RebootPending;
    public bool IsSetupInProgress() => false;

    public bool ExtendVolume(string driveLetter) { Log($"ExtendVolume({driveLetter})"); return true; }
    public bool SetupDisk(int disk, string tableType, IReadOnlyList<int>? layout, bool overwrite)
    {
        Log($"SetupDisk({disk},{tableType},{(layout == null ? "full" : string.Join('/', layout))},{overwrite})");
        return true;
    }
    public bool FormatVolume(VolumeRef volume, string fileSystem, string? label, bool overwrite)
    {
        Log($"FormatVolume({volume},{fileSystem},{label},{overwrite})");
        return true;
    }
    public void MountVolume(VolumeRef volume, string mountPoint) => Log($"MountVolume({volume},{mountPoint})");
    public void SetPageFile(string path, long initialMb, long maximumMb) => Log($"SetPageFile({initialMb},{maximumMb})");

    public bool FailNetwork { get; set; }
    public void ApplyNetwork(NetworkState state)
    {
        Log("ApplyNetwork()");
        if (FailNetwork) throw new OsException("network setup failed");
        AppliedNetwork = state;
    }
    public void SetDns(IReadOnlyList<string> ns, IReadOnlyList<string> search) => Log($"SetDns({string.Join(',', ns)};{string.Join(',', search)})");

    public void Shutdown(PowerAction action, int delaySeconds, string? message) => Log($"Shutdown({action},{delaySeconds})");
}

/// <summary>A throwaway cloud-init root with fakes wired into an engine.</summary>
public sealed class TestEnv : IDisposable
{
    public string Dir { get; } = Path.Combine(Path.GetTempPath(), "ci-test-" + Guid.NewGuid().ToString("N")[..12]);
    public CloudPaths Paths { get; }
    public MemoryLog Log { get; } = new();
    public FakeOs Os { get; }
    public FakeRunner Runner { get; } = new();
    public FakeHttp Http { get; } = new();
    public CloudInitEngine Engine { get; }
    public List<string> Output { get; } = new();
    public List<VolumeInfo> Volumes { get; } = new();
    public DmiInfo Dmi { get; set; } = new();

    public TestEnv()
    {
        Directory.CreateDirectory(Dir);
        Paths = new CloudPaths(Path.Combine(Dir, "root"));
        Paths.EnsureBaseDirs();
        File.WriteAllText(Paths.SecuredMarker, "test");
        Os = new FakeOs(Path.Combine(Dir, "os"));
        Engine = new CloudInitEngine(Paths, Log, Os, Runner, Http)
        {
            Volumes = () => Volumes,
            Dmi = () => Dmi,
            FileExists = _ => false,
            Console = Output.Add,
        };
    }

    public void Seed(string userData, string metaData = "instance-id: iid-1\nlocal-hostname: web01\n")
    {
        var seed = Path.Combine(Paths.SeedDir, "nocloud");
        Directory.CreateDirectory(seed);
        File.WriteAllText(Path.Combine(seed, "meta-data"), metaData);
        File.WriteAllText(Path.Combine(seed, "user-data"), userData);
    }

    public ModuleContext Context(string cloudConfig, InstanceData? instance = null) => new()
    {
        Config = CloudInit.UserData.ConfigMerger.MergeDefault(ModuleRegistry.DefaultConfig(), YamlUtil.LoadMap(cloudConfig)),
        Instance = instance ?? new InstanceData { InstanceId = "iid-1", DataSource = "NoCloud" },
        Os = Os, Runner = Runner, Http = Http, Log = Log, Paths = Paths, Output = Output.Add,
    };

    public DataSourceContext DsContext(Map? config = null) => new()
    {
        Http = Http, Runner = Runner, Log = Log, Paths = Paths, Config = config ?? new Map(),
        Volumes = () => Volumes, Dmi = new Lazy<DmiInfo>(() => Dmi), FileExists = _ => false,
    };

    public string File_(params string[] parts) => Path.Combine(new[] { Dir }.Concat(parts).ToArray());

    public void Dispose()
    {
        try { Directory.Delete(Dir, true); } catch (IOException) { /* best effort */ }
    }
}
