using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace OpenPuckWeblessSettings.Services;

public sealed record DetectedProcess(int Id, string Filename, string? ExecutablePath)
{
    public override string ToString() => $"{Filename} · PID {Id}" + (ExecutablePath is null ? " · path unavailable" : $" · {ExecutablePath}");
}
public sealed record ProcessSnapshot(IReadOnlyList<DetectedProcess> Processes, int? ForegroundProcessId, bool ForegroundKnown = true);
public interface IProcessSnapshotProvider
{
    bool IsSupported { get; }
    Task<ProcessSnapshot> CaptureAsync(CancellationToken cancellationToken);
}

public sealed class WindowsProcessSnapshotProvider : IProcessSnapshotProvider
{
    public bool IsSupported => OperatingSystem.IsWindows();
    public Task<ProcessSnapshot> CaptureAsync(CancellationToken cancellationToken) => Task.Run(() =>
    {
        if (!IsSupported) throw new PlatformNotSupportedException("Automatic game detection is available on Windows.");
        using var current = Process.GetCurrentProcess();
        var session = current.SessionId;
        var window = GetForegroundWindow();
        uint foregroundId = 0;
        var foregroundKnown = window != IntPtr.Zero && GetWindowThreadProcessId(window, out foregroundId) != 0;
        var processes = new List<DetectedProcess>();
        var all = Process.GetProcesses();
        try
        {
            foreach (var process in all)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (process.SessionId != session) continue;
                    var name = process.ProcessName;
                    var path = TryGetPath(process.Id);
                    var filename = path is null ? name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name : name + ".exe" : Path.GetFileName(path);
                    processes.Add(new(process.Id, filename, path));
                }
                catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                    // Processes may exit or deny access while the snapshot is being collected.
                }
            }
        }
        finally { foreach (var process in all) process.Dispose(); }
        return new ProcessSnapshot(processes, foregroundId == 0 ? null : (int)foregroundId, foregroundKnown);
    }, cancellationToken);

    private static string? TryGetPath(int id)
    {
        using var handle = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, id);
        if (handle.IsInvalid) return null;
        var buffer = new StringBuilder(32768);
        var length = buffer.Capacity;
        return QueryFullProcessImageName(handle, 0, buffer, ref length) ? buffer.ToString() : null;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "QueryFullProcessImageNameW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle handle, uint flags, StringBuilder filename, ref int length);
}

public sealed record ExecutableRuleMatch(ExecutableRule Rule, IReadOnlyList<DetectedProcess> Processes);
public sealed record RuleEvaluation(ExecutableRule? Winner, IReadOnlyList<ExecutableRuleMatch> Matches);

public static class ExecutableRuleEvaluator
{
    public static void Validate(ExecutableRule rule)
    {
        if (!Enum.IsDefined(rule.Trigger) || !Enum.IsDefined(rule.MatchType) || string.IsNullOrWhiteSpace(rule.MatchValue))
            throw new InvalidDataException("Choose a trigger, match type, and non-empty executable match.");
        if (rule.MatchType == ExecutableMatchType.ExactPath)
        {
            if (NormalizePath(rule.MatchValue) is null) throw new InvalidDataException("An exact-path rule needs an absolute Windows executable path, without wildcards.");
        }
        else if (rule.MatchValue.IndexOfAny(['/', '\\', ':']) >= 0 ||
                 rule.MatchType != ExecutableMatchType.FilenameWildcard && rule.MatchValue.IndexOfAny(['*', '?']) >= 0)
            throw new InvalidDataException("Name rules accept filenames only. Choose Filename wildcard to use * or ?.");
    }

    public static RuleEvaluation Evaluate(IEnumerable<ExecutableRule> rules, ProcessSnapshot snapshot)
    {
        var matches = new List<ExecutableRuleMatch>();
        foreach (var rule in rules.Where(rule => rule.Enabled).OrderByDescending(rule => rule.Trigger == ProcessRuleTrigger.Focused))
        {
            var processes = snapshot.Processes.Where(process =>
                (rule.Trigger == ProcessRuleTrigger.Running || snapshot.ForegroundKnown && process.Id == snapshot.ForegroundProcessId) && Matches(rule, process)).ToArray();
            if (processes.Length > 0) matches.Add(new(rule, processes));
        }
        return new(matches.FirstOrDefault()?.Rule, matches);
    }

    public static bool Matches(ExecutableRule rule, DetectedProcess process)
    {
        var value = rule.MatchValue.Trim();
        return rule.MatchType switch
        {
            ExecutableMatchType.ExactPath => process.ExecutablePath is not null && NormalizePath(value) is { } expected &&
                string.Equals(expected, NormalizePath(process.ExecutablePath), StringComparison.OrdinalIgnoreCase),
            ExecutableMatchType.ExactFilename => string.Equals(value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? value : value + ".exe", process.Filename, StringComparison.OrdinalIgnoreCase),
            ExecutableMatchType.NameContains => process.Filename.Contains(value, StringComparison.OrdinalIgnoreCase),
            ExecutableMatchType.FilenameWildcard => WildcardMatches(value, process.Filename),
            _ => false
        };
    }

    // Normalize Windows paths without touching the filesystem, including when tests run on Linux/macOS.
    public static string? NormalizePath(string path)
    {
        var value = path.Trim().Replace('/', '\\');
        if (value.StartsWith("\\\\?\\UNC\\", StringComparison.OrdinalIgnoreCase)) value = "\\\\" + value[8..];
        else if (value.StartsWith("\\\\?\\", StringComparison.Ordinal)) value = value[4..];
        if (value.IndexOfAny(['<', '>', '"', '|', '*', '?', '\0']) >= 0) return null;
        string root;
        string remainder;
        if (value.Length >= 3 && char.IsAsciiLetter(value[0]) && value[1] == ':' && value[2] == '\\')
        {
            root = value[..3]; remainder = value[3..];
        }
        else if (value.StartsWith("\\\\", StringComparison.Ordinal))
        {
            var pieces = value[2..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (pieces.Length < 3 || pieces[0] is "." or ".." || pieces[1] is "." or "..") return null;
            root = "\\\\" + pieces[0] + "\\" + pieces[1] + "\\";
            remainder = string.Join('\\', pieces.Skip(2));
        }
        else return null;
        var segments = new List<string>();
        foreach (var segment in remainder.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".") continue;
            if (segment == "..") { if (segments.Count == 0) return null; segments.RemoveAt(segments.Count - 1); }
            else { if (segment.Contains(':')) return null; segments.Add(segment); }
        }
        return segments.Count == 0 ? null : root + string.Join('\\', segments);
    }

    private static bool WildcardMatches(string pattern, string filename)
    {
        var p = 0; var f = 0; var star = -1; var checkpoint = 0;
        while (f < filename.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || char.ToUpperInvariant(pattern[p]) == char.ToUpperInvariant(filename[f]))) { p++; f++; }
            else if (p < pattern.Length && pattern[p] == '*') { star = p++; checkpoint = f; }
            else if (star >= 0) { p = star + 1; f = ++checkpoint; }
            else return false;
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }
}

public sealed class StableRuleSelection
{
    private (Guid? Rule, Guid Profile)? _previous;
    public bool Observe(Guid? rule, Guid profile)
    {
        var current = (rule, profile);
        var stable = _previous == current;
        _previous = current;
        return stable;
    }
    public void Reset() => _previous = null;
}
