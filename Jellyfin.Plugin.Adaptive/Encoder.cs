using System.Diagnostics;
using System.Globalization;
using System.Text;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Adaptive;

// Runs ffmpeg ahead of the player. Two kinds of job per item:
//  enc  - the lower rungs and audio, kept in the cache
//  copy - the original video, stream copied, read at a capped rate and thrown away later
// Each job writes into its own folder and finished segments are renamed into place, so a
// restarted job never rewrites a file someone is reading.
public sealed class Encoder : IDisposable
{
    private const int Ahead = 4;
    private static readonly TimeSpan Idle = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);

    private readonly IMediaEncoder _media;
    private readonly Cache _cache;
    private readonly ILogger<Encoder> _logger;
    private readonly Dictionary<string, Job> _jobs = [];
    private readonly Timer _reaper;
    private readonly Timer _mover;

    public Encoder(IMediaEncoder media, Cache cache, ILogger<Encoder> logger)
    {
        _media = media;
        _cache = cache;
        _logger = logger;
        _reaper = new Timer(_ => Reap(), null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
        _mover = new Timer(_ => MoveAll(), null, TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(250));
    }

    public bool IsBusy(Guid itemId)
    {
        lock (_jobs)
        {
            return _jobs.Values.Any(j => j.ItemId == itemId);
        }
    }

    public async Task<string?> Segment(Guid itemId, Ladder ladder, string rung, int n, CancellationToken ct)
    {
        var dir = _cache.ItemDir(itemId);
        var file = Path.Combine(dir, rung, n + ".ts");
        var copy = rung == "orig";
        var key = itemId.ToString("N") + (copy ? "/copy" : "/enc");

        var deadline = DateTime.UtcNow + Wait;
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(file))
            {
                Touch(key);
                if (copy)
                {
                    Trim(Path.Combine(dir, rung), n);
                }

                return file;
            }

            lock (_jobs)
            {
                _jobs.TryGetValue(key, out var job);
                if (job is null || job.Exited || n < job.Start || n > Progress(dir, rung, job.Start) + Ahead)
                {
                    job?.Kill();
                    _jobs[key] = Start(itemId, ladder, dir, n, copy);
                }

                _jobs[key].LastUsed = DateTime.UtcNow;
            }

            await Task.Delay(200, ct).ConfigureAwait(false);
        }

        _logger.LogWarning("Timed out waiting for {Rung}/{N} of {ItemId}", rung, n, itemId);
        return null;
    }

    public void Dispose()
    {
        _reaper.Dispose();
        _mover.Dispose();
        lock (_jobs)
        {
            foreach (var job in _jobs.Values)
            {
                job.Kill();
            }

            _jobs.Clear();
        }
    }

    // The muxer is done with a segment once it has opened the next one.
    private static void Move(Job job, bool all)
    {
        lock (job)
        {
            foreach (var o in job.Outputs)
            {
                var k = job.Next[o];
                while (File.Exists(Path.Combine(job.Temp, o, k + ".ts"))
                    && (all || File.Exists(Path.Combine(job.Temp, o, (k + 1) + ".ts"))))
                {
                    File.Move(Path.Combine(job.Temp, o, k + ".ts"), Path.Combine(job.Dir, o, k + ".ts"), true);
                    k++;
                }

                job.Next[o] = k;
            }
        }
    }

    private static int Progress(string dir, string rung, int from)
    {
        var n = from;
        while (File.Exists(Path.Combine(dir, rung, n + ".ts")))
        {
            n++;
        }

        return n;
    }

    private static void Trim(string dir, int n)
    {
        for (var i = n - 30; i >= 0 && File.Exists(Path.Combine(dir, i + ".ts")); i--)
        {
            File.Delete(Path.Combine(dir, i + ".ts"));
        }
    }

    private Job Start(Guid itemId, Ladder ladder, string dir, int n, bool copy)
    {
        var outputs = copy ? new[] { "orig" } : ladder.Encoded.Select(r => r.Name).Append("aac").Concat(ladder.CanCopyAudio ? ["copy"] : []).ToArray();
        var temp = Path.Combine(dir, ".job-" + Guid.NewGuid().ToString("N")[..8]);
        foreach (var o in outputs)
        {
            Directory.CreateDirectory(Path.Combine(dir, o));
            Directory.CreateDirectory(Path.Combine(temp, o));
        }

        var args = Args(ladder, temp, n, copy);
        _logger.LogInformation("Starting {Kind} job for {ItemId} at segment {N}", copy ? "copy" : "enc", itemId, n);
        _logger.LogDebug("ffmpeg {Args}", args);

        var process = new Process
        {
            StartInfo = new ProcessStartInfo(_media.EncoderPath, args)
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardInput = true,
            },
            EnableRaisingEvents = true,
        };

        var job = new Job(itemId, n, process) { Dir = dir, Temp = temp, Outputs = outputs, Next = outputs.ToDictionary(o => o, _ => n) };
        var errors = new StringBuilder();
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null && errors.Length < 4000)
            {
                errors.AppendLine(e.Data);
            }
        };
        process.Exited += (_, _) =>
        {
            Move(job, all: process.ExitCode == 0);
            job.Exited = true;
            try
            {
                Directory.Delete(temp, true);
            }
            catch (IOException)
            {
            }

            if (process.ExitCode != 0 && !job.Killed)
            {
                _logger.LogError("ffmpeg failed for {ItemId} ({Code}): {Errors}", itemId, process.ExitCode, errors);
            }
        };

        process.Start();
        process.BeginErrorReadLine();
        if (!copy)
        {
            try
            {
                process.PriorityClass = ProcessPriorityClass.BelowNormal;
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
        }

        return job;
    }

    private static string Args(Ladder l, string dir, int n, bool copy)
    {
        var start = l.Starts[n];
        string Times(double offset) => string.Join(',', l.Starts.Skip(n + 1).Select(s => (s - offset - 0.005).ToString("0.000", CultureInfo.InvariantCulture)));

        // segment_times counts from where the output starts, force_key_frames uses source timestamps.
        var cuts = Times(start);
        var keys = Times(0);
        string Segment(string name) => $" -f segment -segment_times {cuts} -segment_start_number {n} -segment_format mpegts \"{Path.Combine(dir, name, "%d.ts")}\"";

        var sb = new StringBuilder("-hide_banner -v error -nostdin -copyts");
        if (copy)
        {
            sb.Append(" -readrate 2 -readrate_initial_burst 60");
        }

        if (n > 0)
        {
            // Without seek2any the demuxer lands on an earlier cue point instead of our keyframe.
            sb.Append(CultureInfo.InvariantCulture, $" -seek2any 1 -ss {start:0.000}");
        }

        sb.Append(" -i \"").Append(l.Path).Append('"');

        if (copy)
        {
            return sb.Append(" -map 0:v:0 -c:v copy -an").Append(Segment("orig")).ToString();
        }

        var rungs = l.Encoded.ToList();
        sb.Append(" -filter_complex \"[0:v:0]format=yuv420p,split=").Append(rungs.Count);
        sb.Append(string.Concat(rungs.Select(r => $"[s{r.Name}]")));
        foreach (var r in rungs)
        {
            sb.Append(CultureInfo.InvariantCulture, $";[s{r.Name}]scale=-2:{r.Height}[v{r.Name}]");
        }

        sb.Append('"');

        foreach (var r in rungs)
        {
            var b = r.Bitrate;
            sb.Append(CultureInfo.InvariantCulture, $" -map [v{r.Name}] -an");
            sb.Append(l.Hevc
                ? $" -c:v libx265 -preset superfast -x265-params log-level=error:open-gop=0:scenecut=0"
                : $" -c:v libx264 -preset veryfast -sc_threshold 0");
            sb.Append(CultureInfo.InvariantCulture, $" -b:v {b} -maxrate {b * 11 / 10} -bufsize {b * 2} -force_key_frames {keys}");
            sb.Append(Segment(r.Name));
        }

        sb.Append(CultureInfo.InvariantCulture, $" -map 0:{l.AudioIndex} -vn -c:a aac -b:a 192k -ac 2").Append(Segment("aac"));
        if (l.CanCopyAudio)
        {
            sb.Append(CultureInfo.InvariantCulture, $" -map 0:{l.AudioIndex} -vn -c:a copy").Append(Segment("copy"));
        }

        return sb.ToString();
    }

    private void MoveAll()
    {
        List<Job> jobs;
        lock (_jobs)
        {
            jobs = _jobs.Values.Where(j => !j.Exited).ToList();
        }

        foreach (var job in jobs)
        {
            try
            {
                Move(job, all: false);
            }
            catch (IOException e)
            {
                _logger.LogDebug(e, "Moving segments of {ItemId}", job.ItemId);
            }
        }
    }

    private void Touch(string key)
    {
        lock (_jobs)
        {
            if (_jobs.TryGetValue(key, out var job))
            {
                job.LastUsed = DateTime.UtcNow;
            }
        }
    }

    private void Reap()
    {
        lock (_jobs)
        {
            foreach (var (key, job) in _jobs.Where(j => DateTime.UtcNow - j.Value.LastUsed > Idle).ToList())
            {
                job.Kill();
                job.Process.Dispose();
                _jobs.Remove(key);
                if (key.EndsWith("/copy", StringComparison.Ordinal))
                {
                    var orig = Path.Combine(_cache.ItemDir(job.ItemId), "orig");
                    try
                    {
                        Directory.Delete(orig, true);
                    }
                    catch (IOException e)
                    {
                        _logger.LogDebug(e, "Could not clear {Dir}", orig);
                    }
                }
            }
        }
    }

    private sealed class Job(Guid itemId, int start, Process process)
    {
        public Guid ItemId { get; } = itemId;

        public Process Process { get; } = process;

        public required string Dir { get; init; }

        public required string Temp { get; init; }

        public required string[] Outputs { get; init; }

        // Next segment to move, per output.
        public required Dictionary<string, int> Next { get; init; }

        public int Start { get; } = start;

        public DateTime LastUsed { get; set; } = DateTime.UtcNow;

        public bool Exited { get; set; }

        public bool Killed { get; private set; }

        public void Kill()
        {
            Killed = true;
            try
            {
                if (!Process.HasExited)
                {
                    Process.Kill();
                }
            }
            catch (InvalidOperationException)
            {
            }
        }
    }
}
