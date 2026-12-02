using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Ringside;

/// <summary>
/// Antigravity (Google's coding agent) usage from its own command line tool: "agy usage" prints the
/// limits of the account it is signed in to, one tab-separated line per pool and window. Ringside
/// runs it every two minutes in the background (no model turn, no cost) and never sees a login:
/// agy does the asking with its own sign-in.
/// </summary>
public sealed class AntigravitySource
{
    public const string Name = "Antigravity";
    internal const string SourceText = "From Antigravity's own \"agy usage\" command, asked every two minutes with its own sign-in.";
    /// <summary>The Claude and GPT models' pool, shown as one row beside the Gemini limits.</summary>
    public const string OtherPoolLabel = "Claude";

    public static readonly TimeSpan Every = TimeSpan.FromMinutes(2);
    static readonly TimeSpan RunLimit = TimeSpan.FromSeconds(30);

    /// <summary>One line of "agy usage": which pool, how long its window is, how much is used, when it resets.</summary>
    public sealed record Line(bool Gemini, int Minutes, double Used, DateTimeOffset? ResetsAt);

    public sealed record Answer(IReadOnlyList<Line> Lines, DateTimeOffset AsOf);

    readonly string? _agy;
    readonly object _gate = new();
    Answer? _latest;
    string? _failure;
    DateTimeOffset _asked = DateTimeOffset.MinValue;
    bool _running;

    /// <summary>For tests: never runs agy; answers come from <see cref="Offer"/>.</summary>
    internal bool Quiet { get; set; }

    internal void Offer(Answer? answer, string? failure = null)
    {
        lock (_gate) { _latest = answer ?? _latest; _failure = failure; }
    }

    public AntigravitySource(string? agyPath = null)
    {
        _agy = agyPath ?? Find();
    }

    /// <summary>agy, where its installer puts it (~/.local/bin) or on the PATH. Null when not installed.</summary>
    static string? Find()
    {
        var local = Path.Combine(Paths.Home, ".local", "bin", OperatingSystem.IsWindows() ? "agy.exe" : "agy");
        if (File.Exists(local)) return local;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (dir.Length == 0) continue;
            var p = Path.Combine(dir, OperatingSystem.IsWindows() ? "agy.exe" : "agy");
            if (File.Exists(p)) return p;
        }
        return null;
    }

    public bool Installed => _agy is not null;

    /// <summary>Asks again on the next read, unless it asked within the last ten seconds.</summary>
    public void AskSoon(DateTimeOffset now)
    {
        lock (_gate)
            if (now - _asked > TimeSpan.FromSeconds(10)) _asked = DateTimeOffset.MinValue;
    }

    public Snapshot Read(DateTimeOffset now)
    {
        Poll(now);
        Answer? a;
        string? failure;
        lock (_gate) { a = _latest; failure = _failure; }
        if (a is null)
            return Snapshot.Empty(Name, !Installed ? "No agy command on " + Paths.ThisComputer
                : failure ?? "Asking Antigravity", SourceText);
        return Build(a, now, failure);
    }

    void Poll(DateTimeOffset now)
    {
        lock (_gate)
        {
            if (Quiet || _agy is null || _running || now - _asked < Every) return;
            _asked = now;
            _running = true;
        }
        Task.Run(Run);
    }

    void Run()
    {
        string? failure = null;
        Answer? answer = null;
        try
        {
            var (output, error, ok) = Ask(_agy!);
            var lines = Parse(output);
            if (lines.Count > 0) answer = new Answer(lines, DateTimeOffset.Now);
            else failure = "agy usage gave no reading" + (ok ? "; signed out?" : "") +
                           (string.IsNullOrWhiteSpace(error) ? "" : " (" + Short(error) + ")");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException
                                      or System.ComponentModel.Win32Exception)
        {
            failure = "agy would not start";
        }
        finally
        {
            lock (_gate)
            {
                if (answer is not null) _latest = answer;
                _failure = failure;
                _running = false;
            }
        }
    }

    static string Short(string text)
    {
        var one = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return one.Length <= 80 ? one : one[..80] + "...";
    }

    static (string Output, string Error, bool Ok) Ask(string agy)
    {
        var psi = new ProcessStartInfo(agy)
        {
            WorkingDirectory = Paths.Home,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("usage");
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("no process");
        p.StandardInput.Close();
        var output = p.StandardOutput.ReadToEndAsync();
        var error = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit((int)RunLimit.TotalMilliseconds))
        {
            try { p.Kill(entireProcessTree: true); } catch (Exception) { }
            return ("", "timed out", false);
        }
        return (output.Result, error.Result, p.ExitCode == 0);
    }

    /// <summary>
    /// The lines of "agy usage", such as "Gemini Models\tFive Hour Limit Remaining\t87%\t2026-12-02T18:01:31Z".
    /// The percent is what is left. A pool with no window running has a 1970 reset, or a reset that
    /// moves with the clock while nothing is used; either way it has no reset worth showing.
    /// </summary>
    public static List<Line> Parse(string? output)
    {
        var lines = new List<Line>();
        if (string.IsNullOrEmpty(output)) return lines;
        foreach (var raw in output.Split('\n'))
        {
            var parts = raw.Split('\t').Select(x => x.Trim()).ToArray();
            if (parts.Length < 4 || !parts[2].EndsWith('%')) continue;
            if (!double.TryParse(parts[2].TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out var left)) continue;
            string pool = parts[0].ToLowerInvariant(), window = parts[1].ToLowerInvariant();
            int minutes = window.StartsWith("five hour") ? 300 : window.StartsWith("weekly") ? 10080 : 0;
            if (minutes == 0) continue;
            bool gemini = pool.StartsWith("gemini");
            if (!gemini && !pool.StartsWith("claude")) continue;
            double used = Math.Clamp(100 - left, 0, 100);
            DateTimeOffset? resets = null;
            if (used > 0 && !parts[3].StartsWith("1970") &&
                DateTimeOffset.TryParse(parts[3], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var r))
                resets = r;
            lines.Add(new Line(gemini, minutes, used, resets));
        }
        return lines;
    }

    /// <summary>
    /// The Gemini pool's two windows, which the gauge goes by, and one row for the Claude and GPT pool
    /// (its fuller window), shown beside them but never the gauge and never an alert.
    /// </summary>
    public static Snapshot Build(Answer a, DateTimeOffset now, string? failure = null)
    {
        LimitWindow Window(Line l, string label, bool aside)
        {
            bool lapsed = l.ResetsAt is { } x && now >= x;
            return new LimitWindow(label, lapsed ? 0 : l.Used, l.ResetsAt,
                l.ResetsAt is null ? ResetKind.None : ResetKind.Exact, lapsed) { Aside = aside };
        }

        var windows = a.Lines.Where(l => l.Gemini).OrderBy(l => l.Minutes)
            .Select(l => Window(l, CodexSource.Label(l.Minutes), false)).ToList();
        var other = a.Lines.Where(l => !l.Gemini)
            .Select(l => Window(l, OtherPoolLabel, true))
            .OrderByDescending(w => w.Percent).ThenByDescending(w => w.ResetsAt ?? DateTimeOffset.MinValue)
            .FirstOrDefault();
        if (other is not null) windows.Add(other);
        // A failed ask keeps the last answer on show, marked by its age and the reason.
        return new Snapshot(Name, null, windows, a.AsOf, TimeSpan.FromMinutes(15), failure, SourceText);
    }
}
