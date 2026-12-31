using System.Diagnostics;
using System.Text;

namespace CloudInit.Util;

public sealed record CommandResult(int ExitCode, string StdOut, string StdErr)
{
    public bool Ok => ExitCode == 0;
}

public interface ICommandRunner
{
    CommandResult Run(string file, IEnumerable<string> args, IDictionary<string, string>? env = null,
        string? stdin = null, TimeSpan? timeout = null);
}

public sealed class ProcessCommandRunner : ICommandRunner
{
    public CommandResult Run(string file, IEnumerable<string> args, IDictionary<string, string>? env = null,
        string? stdin = null, TimeSpan? timeout = null)
    {
        var psi = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdin != null,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (env != null) foreach (var kv in env) psi.Environment[kv.Key] = kv.Value;
        try
        {
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("process did not start");
            var so = p.StandardOutput.ReadToEndAsync();
            var se = p.StandardError.ReadToEndAsync();
            if (stdin != null) { p.StandardInput.Write(stdin); p.StandardInput.Close(); }
            var limit = timeout ?? TimeSpan.FromHours(1);
            if (!p.WaitForExit((int)Math.Min(limit.TotalMilliseconds, int.MaxValue)))
            {
                try { p.Kill(true); } catch (Exception) { /* already gone */ }
                return new CommandResult(-1, "", $"timed out after {limit.TotalSeconds:0}s: {file}");
            }
            p.WaitForExit();
            return new CommandResult(p.ExitCode, so.Result, se.Result);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return new CommandResult(-1, "", $"cannot run {file}: {e.Message}");
        }
    }
}

/// <summary>Runs Windows PowerShell scripts. Secrets go through environment variables, never the command line.</summary>
public static class PowerShell
{
    public const string Exe = "powershell.exe";

    public static string[] Args(string script) => new[]
    {
        "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand",
        Convert.ToBase64String(Encoding.Unicode.GetBytes("$ProgressPreference='SilentlyContinue'\n" + script)),
    };

    public static CommandResult Run(ICommandRunner runner, string script, IDictionary<string, string>? env = null,
        TimeSpan? timeout = null) => runner.Run(Exe, Args(script), env, null, timeout);

    /// <summary>Decodes the script from an argument list built by <see cref="Args"/> (used by tests and logs).</summary>
    public static string? Decode(IEnumerable<string> args)
    {
        var a = args.ToList();
        var i = a.IndexOf("-EncodedCommand");
        if (i < 0 || i + 1 >= a.Count) return null;
        var s = Encoding.Unicode.GetString(Convert.FromBase64String(a[i + 1]));
        var nl = s.IndexOf('\n');
        return nl >= 0 ? s[(nl + 1)..] : s;
    }

    /// <summary>A single-quoted PowerShell literal.</summary>
    public static string Q(string value) => "'" + value.Replace("'", "''") + "'";

    public static string QList(IEnumerable<string> values) => "@(" + string.Join(",", values.Select(Q)) + ")";
}
