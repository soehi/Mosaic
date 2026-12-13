using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Mosaic.Desktop.MemoryBaseline;

/// <summary>
/// Launches a published Mosaic.Desktop.exe against a fresh data root and samples
/// its Working Set over a fixed observation window. BCL only.
/// </summary>
internal static class Program
{
    private const string LocalRunRoot = @"D:\Code\Mosaic\";
    private const int CloseTimeoutMs = 15_000;
    private const int KillTimeoutMs = 5_000;

    private static int Main(string[] args)
    {
        Options options;
        try
        {
            options = Options.Parse(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            Console.Error.WriteLine("usage: Mosaic.Desktop.MemoryBaseline --exe <path> --data-root <path> --duration 300 --interval 1 --out <json>");
            return 2;
        }

        try
        {
            PrepareDataRoot(options.DataRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Console.Error.WriteLine($"error: cannot prepare data root '{options.DataRoot}': {ex.Message}");
            return 2;
        }

        string exeSha256;
        try
        {
            exeSha256 = ComputeSha256(options.ExePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"error: cannot hash exe '{options.ExePath}': {ex.Message}");
            return 2;
        }

        var commit = TryReadGitCommit(options.ExePath);

        int stopped = StopStrayLocalRunInstances();
        if (stopped > 0)
        {
            Console.WriteLine($"preflight: closed {stopped} stray local-run Mosaic.Desktop process(es).");
        }

        var startInfo = new ProcessStartInfo(options.ExePath)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(options.ExePath) ?? options.ExePath,
        };
        startInfo.ArgumentList.Add("--data-root");
        startInfo.ArgumentList.Add(options.DataRoot);

        Process process;
        try
        {
            process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Process.Start returned null.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Console.Error.WriteLine($"error: cannot start '{options.ExePath}': {ex.Message}");
            return 2;
        }

        using (process)
        {
            var samples = new List<Sample>();
            var stopwatch = Stopwatch.StartNew();
            var duration = TimeSpan.FromSeconds(options.DurationSeconds);

            while (true)
            {
                if (process.HasExited)
                {
                    break;
                }

                try
                {
                    process.Refresh();
                    samples.Add(new Sample(stopwatch.Elapsed.TotalSeconds, process.WorkingSet64));
                }
                catch (InvalidOperationException)
                {
                    // Process exited between the HasExited check and the sample.
                    break;
                }

                if (stopwatch.Elapsed >= duration)
                {
                    break;
                }

                var remaining = duration - stopwatch.Elapsed;
                var wait = TimeSpan.FromSeconds(Math.Min(options.IntervalSeconds, remaining.TotalSeconds));
                var waitMs = Math.Max(1, (int)Math.Ceiling(wait.TotalMilliseconds));
                if (process.WaitForExit(waitMs))
                {
                    break;
                }
            }

            var earlyExit = process.HasExited && stopwatch.Elapsed < duration;
            var shutdownTimedOut = false;
            var observed = stopwatch.Elapsed.TotalSeconds;

            if (!process.HasExited)
            {
                // Observation window elapsed: request a normal close first.
                _ = process.CloseMainWindow();
                if (!process.WaitForExit(CloseTimeoutMs))
                {
                    shutdownTimedOut = true;
                    try
                    {
                        process.Kill(entireProcessTree: false);
                    }
                    catch (InvalidOperationException)
                    {
                        // Process exited between the timeout check and Kill.
                    }

                    process.WaitForExit(KillTimeoutMs);
                }
            }

            var exitCode = process.HasExited ? process.ExitCode : int.MinValue;

            long peak = 0;
            long average = 0;
            long? stable60 = null;
            long? stable300 = null;
            if (samples.Count > 0)
            {
                peak = samples.Max(s => s.WorkingSetBytes);
                average = (long)samples.Average(s => (double)s.WorkingSetBytes);
                if (!earlyExit && observed >= 60)
                {
                    stable60 = samples.MinBy(s => Math.Abs(s.ElapsedSeconds - 60))!.WorkingSetBytes;
                }

                if (!earlyExit)
                {
                    stable300 = samples.MinBy(s => Math.Abs(s.ElapsedSeconds - options.DurationSeconds))!.WorkingSetBytes;
                }
            }

            var result = new Measurement(
                Commit: commit,
                ExeSha256: exeSha256,
                DataRoot: options.DataRoot,
                Samples: samples.Count,
                PeakWorkingSetBytes: peak,
                Stable60Bytes: stable60,
                Stable300Bytes: stable300,
                AverageBytes: average,
                ExitCode: exitCode);

            var json = JsonSerializer.Serialize(result, SerializerOptions);
            try
            {
                var outDirectory = Path.GetDirectoryName(options.OutPath);
                if (!string.IsNullOrEmpty(outDirectory))
                {
                    Directory.CreateDirectory(outDirectory);
                }

                File.WriteAllText(options.OutPath, json + Environment.NewLine, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"error: cannot write '{options.OutPath}': {ex.Message}");
                PrintSummary(result, options, observed, shutdownTimedOut, json);
                return 5;
            }

            PrintSummary(result, options, observed, shutdownTimedOut, json);

            if (earlyExit)
            {
                Console.Error.WriteLine($"error: Mosaic.Desktop exited before the {options.DurationSeconds}s window completed (after {observed:F1}s).");
                return 3;
            }

            if (shutdownTimedOut)
            {
                Console.Error.WriteLine("error: Mosaic.Desktop did not exit within the close timeout and was killed.");
                return 4;
            }

            return 0;
        }
    }

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private static void PrepareDataRoot(string dataRoot)
    {
        if (!Path.IsPathFullyQualified(dataRoot))
        {
            throw new ArgumentException($"data root must be an absolute path: {dataRoot}");
        }

        if (Directory.Exists(dataRoot))
        {
            if (Directory.EnumerateFileSystemEntries(dataRoot).Any())
            {
                throw new ArgumentException($"data root is not fresh (already contains files): {dataRoot}");
            }
        }
        else
        {
            Directory.CreateDirectory(dataRoot);
        }
    }

    private static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static string? TryReadGitCommit(string exePath)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(exePath));
        while (!string.IsNullOrEmpty(directory))
        {
            if (Directory.Exists(Path.Combine(directory, ".git")))
            {
                try
                {
                    var startInfo = new ProcessStartInfo("git")
                    {
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        WorkingDirectory = directory,
                    };
                    startInfo.ArgumentList.Add("rev-parse");
                    startInfo.ArgumentList.Add("HEAD");
                    using var git = Process.Start(startInfo);
                    if (git is null)
                    {
                        return null;
                    }

                    var stdout = git.StandardOutput.ReadToEnd().Trim();
                    _ = git.StandardError.ReadToEnd();
                    git.WaitForExit(5_000);
                    return git.HasExited && git.ExitCode == 0 && stdout.Length > 0 ? stdout : null;
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
                {
                    return null;
                }
            }

            directory = Path.GetDirectoryName(directory);
        }

        return null;
    }

    /// <summary>
    /// Closes Mosaic.Desktop processes whose executable lives under the local
    /// artifact tree. Never touches the installed copy under %LocalAppData%.
    /// Runs before the measured process starts, so every match is a stray
    /// instance (all local-run instances share the same exe path).
    /// </summary>
    private static int StopStrayLocalRunInstances()
    {
        var closed = 0;
        foreach (var candidate in Process.GetProcessesByName("Mosaic.Desktop"))
        {
            using (candidate)
            {
                string? path;
                try
                {
                    path = candidate.MainModule?.FileName;
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    continue;
                }

                if (path is null)
                {
                    continue;
                }

                var fullPath = Path.GetFullPath(path);
                if (!fullPath.StartsWith(LocalRunRoot, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                _ = candidate.CloseMainWindow();
                if (!candidate.WaitForExit(5_000))
                {
                    candidate.Kill(entireProcessTree: false);
                    candidate.WaitForExit(KillTimeoutMs);
                }

                closed++;
            }
        }

        return closed;
    }

    private static void PrintSummary(Measurement result, Options options, double observedSeconds, bool shutdownTimedOut, string json)
    {
        Console.WriteLine("Mosaic desktop memory baseline");
        Console.WriteLine($"exe:            {options.ExePath}");
        Console.WriteLine($"exe sha256:     {result.ExeSha256}");
        Console.WriteLine($"commit:         {result.Commit ?? "(unknown)"}");
        Console.WriteLine($"data root:      {result.DataRoot}");
        Console.WriteLine($"window:         {options.DurationSeconds}s, interval {options.IntervalSeconds}s (observed {observedSeconds:F1}s)");
        Console.WriteLine($"samples:        {result.Samples}");
        Console.WriteLine($"peak:           {FormatBytes(result.PeakWorkingSetBytes)}");
        Console.WriteLine($"stable 60s:     {FormatNullableBytes(result.Stable60Bytes)}");
        Console.WriteLine($"stable {options.DurationSeconds}s:     {FormatNullableBytes(result.Stable300Bytes)}");
        Console.WriteLine($"average:        {FormatBytes(result.AverageBytes)}");
        Console.WriteLine($"exit code:      {result.ExitCode}{(shutdownTimedOut ? " (killed after close timeout)" : string.Empty)}");
        Console.WriteLine($"json:           {options.OutPath}");
        Console.WriteLine(json);
    }

    private static string FormatBytes(long bytes) =>
        string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024d / 1024d:F1} MiB ({bytes} bytes)");

    private static string FormatNullableBytes(long? bytes) =>
        bytes is null ? "(n/a)" : FormatBytes(bytes.Value);

    private readonly record struct Sample(double ElapsedSeconds, long WorkingSetBytes);

    private sealed record Measurement(
        string? Commit,
        string ExeSha256,
        string DataRoot,
        int Samples,
        long PeakWorkingSetBytes,
        long? Stable60Bytes,
        long? Stable300Bytes,
        long AverageBytes,
        int ExitCode);

    private sealed record Options(string ExePath, string DataRoot, int DurationSeconds, double IntervalSeconds, string OutPath)
    {
        public static Options Parse(string[] args)
        {
            string? exe = null;
            string? dataRoot = null;
            string? outPath = null;
            var duration = 300;
            var interval = 1d;

            for (var i = 0; i < args.Length; i++)
            {
                var name = args[i];
                string NextValue()
                {
                    if (i + 1 >= args.Length)
                    {
                        throw new ArgumentException($"missing value for {name}");
                    }

                    return args[++i];
                }

                switch (name)
                {
                    case "--exe":
                        exe = NextValue();
                        break;
                    case "--data-root":
                        dataRoot = NextValue();
                        break;
                    case "--duration":
                        if (!int.TryParse(NextValue(), NumberStyles.Integer, CultureInfo.InvariantCulture, out duration) || duration <= 0)
                        {
                            throw new ArgumentException("--duration must be a positive integer number of seconds");
                        }

                        break;
                    case "--interval":
                        if (!double.TryParse(NextValue(), NumberStyles.Float, CultureInfo.InvariantCulture, out interval) || interval <= 0)
                        {
                            throw new ArgumentException("--interval must be a positive number of seconds");
                        }

                        break;
                    case "--out":
                        outPath = NextValue();
                        break;
                    default:
                        throw new ArgumentException($"unknown argument: {name}");
                }
            }

            if (string.IsNullOrWhiteSpace(exe))
            {
                throw new ArgumentException("--exe is required");
            }

            if (string.IsNullOrWhiteSpace(dataRoot))
            {
                throw new ArgumentException("--data-root is required");
            }

            if (string.IsNullOrWhiteSpace(outPath))
            {
                throw new ArgumentException("--out is required");
            }

            var exePath = Path.GetFullPath(exe);
            if (!File.Exists(exePath))
            {
                throw new ArgumentException($"exe not found: {exePath}");
            }

            if (interval > duration)
            {
                throw new ArgumentException("--interval must not exceed --duration");
            }

            return new Options(
                exePath,
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataRoot)),
                duration,
                interval,
                Path.GetFullPath(outPath));
        }
    }
}
