using System.Security.Cryptography;
using System.Text;
using CloudInit.DataSources;
using CloudInit.Os;

namespace CloudInit.Modules;

public enum Frequency { PerInstance, PerBoot, PerOnce }

public sealed record PowerRequest(PowerAction Action, int DelaySeconds, string? Message);

/// <summary>Everything a module can see and do.</summary>
public sealed class ModuleContext
{
    public required Map Config { get; init; }
    public required InstanceData Instance { get; init; }
    public required IOperatingSystem Os { get; init; }
    public required ICommandRunner Runner { get; init; }
    public required IHttp Http { get; init; }
    public required ILog Log { get; init; }
    public required CloudPaths Paths { get; init; }
    /// <summary>Receives script and command output (the cloud-init-output.log equivalent).</summary>
    public Action<string> Output { get; init; } = _ => { };

    public bool RebootRequested { get; private set; }
    public string? RebootReason { get; private set; }
    public PowerRequest? Power { get; set; }

    public void RequestReboot(string reason)
    {
        RebootRequested = true;
        RebootReason ??= reason;
    }

    public Map SystemInfo => Config.GetDict("system_info") ?? new Map();
    public string Shell => (SystemInfo.GetStr("shell") ?? "cmd").ToLowerInvariant();
    public string InstanceId => Instance.InstanceId;

    public IDictionary<string, string> ScriptEnv => new Dictionary<string, string>
    {
        ["INSTANCE_ID"] = Instance.InstanceId,
        ["CLOUD_INIT_DATASOURCE"] = Instance.DataSource,
    };
}

public interface IModule
{
    string Name { get; }
    Frequency Frequency { get; }
    /// <summary>The module is skipped unless one of these keys is in the config. Empty means always run.</summary>
    IReadOnlyList<string> ConfigKeys { get; }
    void Run(ModuleContext ctx);
}

public abstract class ModuleBase : IModule
{
    public abstract string Name { get; }
    public virtual Frequency Frequency => Frequency.PerInstance;
    public virtual IReadOnlyList<string> ConfigKeys => Array.Empty<string>();
    public abstract void Run(ModuleContext ctx);
}

public sealed class ModuleException : Exception
{
    public ModuleException(string message) : base(message) { }
}

public static class Passwords
{
    const string Lower = "abcdefghijkmnopqrstuvwxyz", Upper = "ABCDEFGHJKLMNPQRSTUVWXYZ", Digits = "23456789", Symbols = "!#%+-=?@_";

    /// <summary>A random password that satisfies the default Windows complexity policy.</summary>
    public static string Generate(int length = 20)
    {
        var all = Lower + Upper + Digits + Symbols;
        var chars = new List<char>
        {
            Pick(Lower), Pick(Upper), Pick(Digits), Pick(Symbols),
        };
        while (chars.Count < length) chars.Add(Pick(all));
        for (var i = chars.Count - 1; i > 0; i--)
        {
            var j = RandomNumberGenerator.GetInt32(i + 1);
            (chars[i], chars[j]) = (chars[j], chars[i]);
        }
        return new string(chars.ToArray());
    }

    static char Pick(string set) => set[RandomNumberGenerator.GetInt32(set.Length)];
}

/// <summary>Builds a script from a bootcmd/runcmd list. Strings are shell lines; lists are argument vectors.</summary>
public static class ShellScript
{
    public static (string Content, string Extension) Build(IEnumerable<object?> items, string shell)
    {
        var ps = shell is "powershell" or "pwsh";
        var sb = new StringBuilder();
        if (!ps) sb.Append("@echo off\r\n");
        foreach (var item in items)
        {
            switch (item)
            {
                case null:
                    break;
                case List<object?> argv:
                    var args = argv.Select(a => Cfg.Str(a) ?? "").ToList();
                    if (args.Count == 0) break;
                    sb.Append(ps ? "& " + string.Join(' ', args.Select(PowerShell.Q)) : string.Join(' ', args.Select(BatchQuote))).Append("\r\n");
                    break;
                default:
                    sb.Append(Cfg.Str(item)).Append("\r\n");
                    break;
            }
        }
        return (sb.ToString(), ps ? ".ps1" : ".cmd");
    }

    public static string BatchQuote(string arg)
    {
        arg = arg.Replace("%", "%%");
        if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '&', '|', '<', '>', '^', '(', ')', '"', ';', ',' }) < 0) return arg;
        return "\"" + arg.Replace("\"", "\\\"") + "\"";
    }
}

/// <summary>Runs script files with the interpreter their extension or first line asks for.</summary>
public static class ScriptRunner
{
    public const int RebootExitCode = 1001;

    static string PowerShellArch(string firstLine)
    {
        var root = Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows";
        // A 64-bit agent reaches 32-bit PowerShell through SysWOW64.
        return firstLine.StartsWith("#ps1_x86", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(root, "SysWOW64", "WindowsPowerShell", "v1.0", "powershell.exe")
            : PowerShell.Exe;
    }

    public static (string File, List<string> Args)? Resolve(string path)
    {
        var first = "";
        try
        {
            using var reader = new StreamReader(path);
            first = (reader.ReadLine() ?? "").Trim().TrimStart('\uFEFF');
        }
        catch (IOException) { /* decided by extension below */ }

        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".ps1":
                return (PowerShellArch(first), new List<string> { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", path });
            case ".cmd" or ".bat":
                return ("cmd.exe", new List<string> { "/d", "/c", path });
            case ".exe" or ".com":
                return (path, new List<string>());
            case ".py":
                return ("python.exe", new List<string> { path });
            case ".sh":
                return ("bash.exe", new List<string> { path });
        }
        if (first.StartsWith("#!", StringComparison.Ordinal))
        {
            if (first.Contains("python")) return ("python.exe", new List<string> { path });
            if (first.Contains("bash") || first.EndsWith("/sh", StringComparison.Ordinal)) return ("bash.exe", new List<string> { path });
        }
        return null;
    }

    /// <summary>Runs one script. Returns its exit code, or null when no interpreter is known for it.</summary>
    public static int? RunFile(ModuleContext ctx, string path)
    {
        var cmd = Resolve(path);
        if (cmd == null)
        {
            ctx.Log.Warn($"do not know how to run {path}; use a .ps1, .cmd, .bat, .exe, .py or .sh extension");
            return null;
        }
        ctx.Log.Info($"running {path}");
        var r = ctx.Runner.Run(cmd.Value.File, cmd.Value.Args, ctx.ScriptEnv);
        if (r.StdOut.Length > 0) ctx.Output(r.StdOut);
        if (r.StdErr.Length > 0) ctx.Output(r.StdErr);
        if (r.ExitCode == RebootExitCode)
        {
            ctx.RequestReboot($"script {Path.GetFileName(path)} exited with {RebootExitCode}");
            return 0;
        }
        return r.ExitCode;
    }

    /// <summary>Runs scripts from all supplied directories in name order. Throws if any failed.</summary>
    public static void RunDirectory(ModuleContext ctx, params string[] dirs)
    {
        var files = dirs.Where(Directory.Exists).SelectMany(dir => Directory.GetFiles(dir));
        var failed = new List<string>();
        foreach (var file in files.OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal))
        {
            var code = RunFile(ctx, file);
            if (code is not (0 or null)) failed.Add($"{Path.GetFileName(file)} (exit {code})");
        }
        if (failed.Count > 0) throw new ModuleException("scripts failed: " + string.Join(", ", failed));
    }
}
