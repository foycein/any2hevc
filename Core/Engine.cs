using System.Reflection;
using Any2Hevc.Ai;

namespace Any2Hevc;

/// <summary>What Sonarr/Radarr/Plex (or anything else) can tell or be told about library files.</summary>
public interface IMetadataProvider
{
    /// <summary>The original language (ISO 639-2) of the movie or series the file belongs to, or null.</summary>
    Task<string?> OriginalLanguageAsync(string path, CancellationToken ct);
    /// <summary>The file at <paramref name="oldPath"/> was replaced by <paramref name="newPath"/> (maybe the same path).</summary>
    Task FileChangedAsync(string oldPath, string newPath, CancellationToken ct);
}

/// <summary>Something only the user can decide or fix; shown in the "needs you" list until it's dealt with.</summary>
public sealed record Attention(string Key, string Text, DateTime When);

/// <summary>
/// The library engine: scans the folders, watches them for new files, runs the encode queue (several files at
/// once on a GPU), keeps the history, tidies junk and the safety net, and keeps the numbers the dashboard shows.
/// Create it on the UI thread: its events and state changes all happen there.
/// </summary>
public sealed class Engine : IDisposable
{
    readonly SynchronizationContext? _ctx;
    public AppSettings Settings { get; }
    public History History { get; }
    public IMetadataProvider? Metadata { get; set; }
    /// <summary>The built-in AI (may be still downloading, or off).</summary>
    public IAdvisor? Advisor { get; set; }
    /// <summary>What the subtitle workshop can use right now (the AI parts only once it's ready).</summary>
    public Func<Subs.SubtitleTools>? SubtitleTools { get; set; }
    public string LogPath { get; set; } = Path.Combine(AppSettings.DataDir, "log.txt");
    /// <summary>App version, for the safety net (each new version gets its own).</summary>
    // With its commit ("2.0.0+7ad7121…"): the safety net's 20 copies are per build, and every build says 2.0.0.
    public string Version { get; init; } = typeof(Engine).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0";
    internal Func<string, long?> FreeSpace { get; init; } = Tools.FreeSpace;
    internal TimeSpan EncoderGrace { get; init; } = TimeSpan.FromMinutes(5);
    /// <summary>Without watch mode (whose tick tries again), the next try of an encoder test that failed or hung.</summary>
    internal TimeSpan EncoderRetry { get; init; } = TimeSpan.FromSeconds(15);
    bool _disposed;
    DateTime? _encoderFailed; // when the chosen GPU encoder first failed its test, since it last worked
    int _retryArmed; // 1 while RetryEncoder's next try waits: one chain of tries at a time
    bool _startAfterScan; // his Start given while the library is read (see CarryOn)
    readonly Dictionary<string, long> _roomHeld = new(StringComparer.OrdinalIgnoreCase); // see Transcoder.HoldRoom
    internal Func<EncoderKind, Task<EncoderKind?>> ResolveEncoder { get; init; } = Encoders.ResolveAsync;
    /// <summary>Tests: a job's own work in place of the transcoder's (the engine's rules around it run as they are).</summary>
    internal Func<Transcoder, Job, CancellationToken, Task> JobWork { get; init; } = (t, job, ct) => t.ProcessAsync(job, ct);
    /// <summary>Tests: whether a sweep worker may take a file now (else: the AI awake, or spare room on the card for it).</summary>
    internal Func<bool>? SweepRoom { get; init; }
    /// <summary>A sweep worker's wait for the AI or spare room, between looks.</summary>
    internal TimeSpan SweepWait { get; init; } = TimeSpan.FromSeconds(15);
    /// <summary>Tests: the subtitle files next to a video, in place of <see cref="Library.Sidecars"/>.</summary>
    internal Func<string, IReadOnlyList<Sidecar>> FindSidecars { get; init; } = Library.Sidecars;
    /// <summary>The sweep's workers, beyond "Files at once": they hold no encoder place, so conversions never wait for one.</summary>
    const int SweepWorkers = 2;
    // This sweep's results, by file (null: complete): not queued again until the next press. Kept with its flag
    // (AppSettings.SubtitleSweepResults), so a restart in the middle doesn't do them again either.
    readonly Dictionary<string, string?> _swept = new(StringComparer.OrdinalIgnoreCase);
    CancellationTokenSource _sweepStop = new(); // cancelled (then replaced) by StopSubtitleSweep: its running jobs stop
    int _press, _walks; // each press's number (its stop bumps it too), and the looks at the sweep's files still going
    List<string> _foldersAway = new(); // library folders the scan or the last re-check couldn't reach: their files aren't listed
    volatile string? _sweepWaiting; // what the sweep's workers wait for, for the dashboard
    AiHost? _aiHost; // the app's AI, as its subtitle tools hand it over (see SweepWaitsFor)

    public List<Job> Jobs { get; } = new();
    public List<Attention> NeedsYou { get; } = new();
    /// <summary>Swaps in progress (see <see cref="SwapJournal"/>): next to the history.</summary>
    public string JournalFolder => Path.Combine(History.Folder, "swaps");

    /// <summary>A job's row changed.</summary>
    public event Action<Job>? JobChanged;
    /// <summary>A working job's progress: status text and fraction (negative while unknown).</summary>
    public event Action<Job, string, double>? Progress;
    /// <summary>The whole list was rebuilt (scan, revert).</summary>
    public event Action? ListReset;
    /// <summary>A job was added at the top (watch mode).</summary>
    public event Action<Job>? JobAdded;
    /// <summary>Running / scanning / watching / counts changed.</summary>
    public event Action? StateChanged;
    public event Action<string>? Logged;
    /// <summary>The queue ended: files encoded (a converted file's subtitles done aren't: see <see cref="Subtitled"/>), failed,
    /// and whether it was stopped.</summary>
    public event Action<int, int, bool>? QueueEnded;
    /// <summary>A short plain-English line about what is being decided for a job (the dashboard's status line).</summary>
    public event Action<Job, string>? Insight;

    public bool Running { get; private set; }
    public bool Scanning { get; private set; }
    public bool Busy { get; private set; }
    public bool StopAfterCurrent { get; private set; }
    /// <summary>Set by Stop (or a setup problem) so watch mode doesn't restart the queue until a new file arrives.</summary>
    public bool AutoRunHeld { get; private set; }
    public bool ScannedOnce { get; private set; }
    /// <summary>The encoder the running queue uses.</summary>
    public EncoderKind? ActiveEncoder { get; private set; }
    /// <summary>Queues that got past their encoder's test: the chat's Start tells one that ended at once from one that never began.</summary>
    public int QueuesBegun { get; private set; }
    public string Status { get; private set; } = "";
    /// <summary>At a queue's end (<see cref="QueueEnded"/>): its converted files whose subtitles alone were done, each once.
    /// Counted apart from the files encoded: a sweep that re-encodes nothing would say "2,000 encoded".</summary>
    public int Subtitled { get; private set; }
    /// <summary>The queue runs with a file to convert (converting, or waiting its turn), not only subtitle work: the
    /// dashboard, the tray and Exit say "converting" only then.</summary>
    public bool Converting => Running && Jobs.Any(j => !j.SubtitlesOnly && j.State is JobState.Pending or JobState.Working);
    /// <summary>Files waiting while no queue runs, subtitle work too: a stop's (Start or a new file in watch mode carries them
    /// on), or those queued for his Start (the owed ones the switch queues without watch mode).</summary>
    public int HeldFiles => Running ? 0 : Jobs.Count(j => j.State == JobState.Pending);

    CancellationTokenSource? _cts;
    readonly PauseGate _pause = new();
    /// <summary>The running jobs are frozen where they are until <see cref="Resume"/>. Never kept across starts.</summary>
    public bool Paused => _pause.Paused;
    internal PauseGate Gate => _pause; // tests

    public Engine(AppSettings settings, History history)
    {
        Settings = settings;
        History = history;
        _ctx = SynchronizationContext.Current;
        // A press still on after a restart (an update, a crash): what it did isn't done again, and its notes stand.
        if (settings.SubtitleSweep && settings.SubtitleSweepResults is { } results)
            foreach (var (path, note) in results)
            {
                _swept[path] = note;
                if (note is not (null or SkippedByYou)) NotComplete(path, note);
            }
    }

    void Post(Action a)
    {
        if (_ctx is null || SynchronizationContext.Current == _ctx) a();
        else _ctx.Post(_ => a(), null);
    }

    public void Log(string line)
    {
        var stamped = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {line}";
        try
        {
            lock (this)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                File.AppendAllText(LogPath, stamped + Environment.NewLine);
                // Keep the log under ~20 MB: the oldest half goes.
                var fi = new FileInfo(LogPath);
                if (fi.Length > 20L << 20)
                {
                    var text = File.ReadAllText(LogPath);
                    File.WriteAllText(LogPath, text[(text.Length / 2)..]);
                }
            }
        }
        catch { }
        Post(() => Logged?.Invoke(stamped));
    }

    void SetStatus(string text)
    {
        Status = text;
        StateChanged?.Invoke();
    }

    public void Notify(string key, string text)
    {
        if (NeedsYou.Any(a => a.Key == key && a.Text == text)) return;
        NeedsYou.RemoveAll(a => a.Key == key);
        NeedsYou.Add(new Attention(key, text, DateTime.Now));
        StateChanged?.Invoke();
    }

    public void Dismiss(string key)
    {
        if (NeedsYou.RemoveAll(a => a.Key == key) > 0) StateChanged?.Invoke();
    }

    string? _aiNoted; // the AI's problem its note last showed: dismissed with OK, it comes back only with another

    /// <summary>
    /// The AI's "needs you" note, from its state and status: no disk space for its model. It says what to fix, not when the
    /// set-up is tried next, and a try doesn't take it away: each try (every 5 to 80 min) brought it back after his OK, with its
    /// new time. Gone once that isn't why anymore.
    /// </summary>
    public void NoteAi(AiState state, string status)
    {
        if (state is AiState.Preparing or AiState.Downloading) return; // a try of the set-up: its end tells
        var problem = state == AiState.Failed && status.Contains("space") ? status.Split("; trying again at")[0] : null;
        if (problem == _aiNoted) return;
        _aiNoted = problem;
        if (problem is null) Dismiss("ai");
        else Notify("ai", problem);
    }

    // ---------- scan ----------

    public async Task ScanAsync()
    {
        if (Running || Scanning || Busy) return;
        if (Settings.Folders.Count == 0)
        {
            Notify("folders", "Add your library folders (Settings, or drag them onto the window).");
            return;
        }
        Dismiss("folders");
        Scanning = true;
        Jobs.Clear();
        ListReset?.Invoke();
        var s = Settings.Clone();
        bool scanned = false;
        // Taken before this scan writes a record: a fresh install's first read is the backlog, none of it new, and so is a folder
        // just added or reached by another path.
        var readFolders = History.ReadBefore(s.Folders);
        try
        {
            SetStatus("Finding video files…");
            _foldersAway = s.Folders.Where(f => !Directory.Exists(f)).ToList(); // a press waits for them (EndSweepIfDone)
            foreach (var f in _foldersAway)
            {
                Log($"Folder not reachable: {f}");
                Notify("unreachable:" + f, $"Can't reach {f}. Is the drive or server on?");
            }
            foreach (var f in s.Folders.Where(Directory.Exists)) Dismiss("unreachable:" + f);
            // Settings from before the folder check can still list one (C:\, a phone's DCIM): it's skipped, and he's told why.
            foreach (var f in s.Folders)
                if (Library.WhyNotALibrary(f) is { } why) Notify("refused:" + f, $"{f} is skipped. {why}");

            // Nothing is running: swaps cut off last time are finished or undone first, then leftovers of interrupted
            // jobs are safe to remove; so is junk.
            await Task.Run(() =>
            {
                Staging.Clean();
                RecoverSwaps(s);
                SidecarJournal.RecoverAll(JournalFolder, History, Log);
                SafetyNet.PurgeDue(History, s, Log, DateTime.UtcNow);
                Library.Clean(s, includeTemp: true, Log, keptTemp: f => Post(() =>
                    Notify("kept:" + f, $"Found an unfinished converted file with no original next to it, kept it: {f}")));
            });

            var walked = new List<string>(); // the folders listed to their end: read now
            var listed = await Task.Run(() => Library.VideoFiles(s, walked)
                .Select(v => (Job: new Job { Path = v.File.FullName, Root = v.Root }, v.File))
                .DistinctBy(x => Tools.Canonical(x.Job.Path), StringComparer.OrdinalIgnoreCase) // Z:\x and \\tower\x are one file
                .ToList());
            var jobs = listed.Select(x => x.Job).ToList();

            int read = 0;
            // Reading a file's header mostly waits on its disk or the NAS, not the CPU.
            await Parallel.ForEachAsync(listed, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(8, Environment.ProcessorCount * 2) }, async (x, ct) =>
            {
                var job = x.Job;
                try
                {
                    var rec = History.Get(job.Path, new FileInfo(job.Path));
                    if (rec?.Media is null || rec.Media.ProbeVersion < MediaInfo.CurrentProbeVersion)
                    {
                        var media = await MediaInfo.ProbeAsync(job.Path, ct);
                        // No record for this version (arrived while the app was closed, or upgraded): new. A probe bump isn't.
                        rec = rec is null ? History.Put(job.Path, new FileRecord { Media = media, New = !media.EncodedByUs && readFolders.Any(f => Tools.IsUnder(job.Path, f)) }) : Refresh(job.Path, rec, media);
                    }
                    job.Media = rec.Media;
                    Classify(job, rec, s);
                    if (job.State == JobState.Done && rec.Media is { EncodedByUs: true } && !rec.SubtitlesInPlace && rec.PlaceAttempts < 3)
                        CheckSubtitlePlace(job, rec);
                }
                catch (Exception ex)
                {
                    job.State = JobState.Failed;
                    job.Status = "Can't read: " + ex.Message;
                    if (ex is EmptyFileException) job.Blank = FileStamp.Of(job.Path);
                    // Listed by its folder's first read: that folder's backlog, not new once it can be read (the NAS back, say).
                    // As listed (its drive may be away now). Not an empty one: it waits for a new download, which is new.
                    else if (!readFolders.Any(f => Tools.IsUnder(job.Path, f)) && History.Get(job.Path, x.File) is null)
                        History.Put(job.Path, new FileRecord { New = false }, new FileStamp(x.File.Length, x.File.LastWriteTimeUtc));
                }
                int n = Interlocked.Increment(ref read);
                if (n % 10 == 0) Post(() => SetStatus($"Reading files {n} / {jobs.Count}…"));
            });
            // shortcut: a folder or subfolder whose own listing is refused (access denied: skipped without a word) counts as read,
            // so its files are new once they can be listed. Record them too if that shows up.
            History.MarkRead(walked, s.Folders);
            History.Save();

            // Queue order: biggest files first, they save the most.
            Jobs.AddRange(jobs.OrderBy(j => j.State == JobState.Pending ? 0 : 1).ThenByDescending(j => j.Media?.Size ?? 0));
            ListReset?.Invoke();
            SetStatus($"Found {Jobs.Count} video files.");
            Log($"Scan: {Jobs.Count} files, {Jobs.Count(j => j.State == JobState.Pending)} to encode");
            var dupes = Problems.Find(Jobs).Where(p => p.Kind == Problems.Duplicate).ToList();
            if (dupes.Count > 0)
            {
                foreach (var d in dupes) Log("Duplicate: " + d.Text);
                Notify("duplicates", $"{dupes.Count} movie(s)/episode(s) have two copies, which wastes space. Ask the AI \"which files are duplicates?\" (nothing is deleted).");
            }
            else Dismiss("duplicates");
            ScannedOnce = true;
            // Only the Subtitles button's sweep (pressed meanwhile, or still on after a restart) and the new files the AI still
            // owes their subtitles: the backlog never wakes the AI by itself.
            if (Settings.SubtitleSweep) await QueueSweepAsync(forScan: true);
            if (Advisor is { Available: true }) QueueOwed();
            scanned = true;
        }
        catch (Exception ex)
        {
            SetStatus("Scan failed: " + ex.Message);
            Log(Status);
        }
        finally
        {
            Scanning = false;
            StateChanged?.Invoke();
            if (scanned) EndSweepIfDone(); // a sweep left on, with nothing left to do, ends here
            // His Start given meanwhile (CarryOn): without watch mode nothing else runs it now. Unattended: a stop since holds.
            if (_startAfterScan) { _startAfterScan = false; if (!_disposed) _ = RunAsync(unattended: true); }
        }
    }

    /// <summary>
    /// Finishes or undoes swaps a crash, power cut or lost network left half done (see SwapJournal): all of them at the
    /// start, or (<paramref name="only"/>) those of jobs that aren't running.
    /// </summary>
    void RecoverSwaps(AppSettings s, Func<SwapJournal, bool>? only = null)
    {
        foreach (var (file, j) in SwapJournal.ReadAll(JournalFolder).ToList())
        {
            if (only is not null && (j is null || !only(j))) continue;
            if (j is null)
            {
                // Nothing moves before its journal is on disk, so a blank one was cut off before anything moved.
                if (IsBlank(file))
                {
                    SwapJournal.Delete(file);
                    Log($"Removed swap journal {Path.GetFileName(file)}: cut off while being written, before anything moved");
                }
                else Log($"Unreadable swap journal {file}: kept for a look");
                continue;
            }
            try
            {
                var result = j.Recover(Log, done => RecordRecovered(done, s));
                if (result == SwapJournal.Result.Unreachable) continue; // the drive or NAS is off: next time
                if (result == SwapJournal.Result.NeedsYou)
                {
                    Log($"Swap of {j.Original} was interrupted and the files don't add up: nothing touched. New file: {j.Temp} / {j.Final}, original kept at {j.Aside ?? j.Original}");
                    Post(() => Notify("swap:" + j.Original, $"An interrupted conversion of {Path.GetFileName(j.Original)} needs a look: nothing was deleted. Details are in the log."));
                    continue;
                }
                SwapJournal.Delete(file);
            }
            catch (Exception ex)
            {
                Log($"Could not finish the interrupted swap of {j.Original} yet: {ex.Message} (will try again)");
            }
        }
        History.Save();
    }

    /// <summary>Empty, or only zeros (a power cut can keep a file's length but not its data). False if it can't be read.</summary>
    static bool IsBlank(string file)
    {
        try { return File.ReadAllText(file).Trim('\0', ' ', '\r', '\n', '\t').Length == 0; }
        catch { return false; }
    }

    void RecordRecovered(SwapJournal j, AppSettings s)
    {
        if (History.Peek(j.Final) is { Outcome: Outcome.Done } known && known.NewSize == j.TempSize) return; // recorded before it stopped
        var rec = new FileRecord
        {
            Outcome = Outcome.Done, Note = "Converted (finished after an interruption)", OriginalSize = j.OriginalSize, NewSize = j.TempSize,
            OriginalPath = j.Original, FinishedUtc = j.StartedUtc,
            BackupPath = j.Mode == SwapJournal.Backup ? j.Aside : null,
            SafetyPath = j.Mode == SwapJournal.Safety ? j.Aside : null,
            SafetyUntilUtc = j.Mode == SwapJournal.Safety ? SafetyNet.Until(DateTime.UtcNow, s) : null,
        };
        if (!j.Final.Equals(j.Original, StringComparison.OrdinalIgnoreCase)) History.Remove(j.Original);
        History.Put(j.Final, rec);
    }

    /// <summary>
    /// A file converted before its subtitles' place in the file was checked (ffmpeg could write them long after their
    /// time, where players that read in order miss them): looked at once, in a few small reads, and if they're late it's
    /// queued to be written again with them in place (nothing is re-encoded).
    /// </summary>
    void CheckSubtitlePlace(Job job, FileRecord rec)
    {
        if (!OursHere(rec)) return; // output-folder mode's record of the untouched source: its subtitles' place is its copy's
        var behind = MkvLayout.SubtitlesBehind(job.Path);
        if (behind is null) return; // can't tell now: looked at again next time
        if (behind <= MkvLayout.MaxBehind)
        {
            rec.SubtitlesInPlace = true;
            return;
        }
        Log($"{Path.GetFileName(job.Path)}: its subtitles are written up to {behind:0} s after their time, so players miss them: they will be put back in place (nothing is re-encoded)");
        job.SubtitlesOnly = job.SubtitlesLate = true;
        job.OriginalSize = rec.OriginalSize;
        job.State = JobState.Pending;
        job.Status = "Waiting to put its subtitles back in place";
        job.Attempts = 0;
    }

    /// <summary>A record from an older probe: probed again, results kept.</summary>
    FileRecord Refresh(string path, FileRecord rec, MediaInfo media)
    {
        rec.Media = media;
        return History.Put(path, rec);
    }

    public static void Classify(Job job, FileRecord rec, AppSettings s)
    {
        // Files once skipped for saving too little are converted now too, like everything else; and so are those whose
        // swap was refused because their folder couldn't be changed (before jobs checked that first), and those whose
        // check ran out of memory (one runaway ffmpeg used up the PC's), and HDR10 films with black bars whose metadata the
        // card's crop dropped (e844f25): not their fault.
        if (rec.Outcome == Outcome.NotWorthIt || rec.Outcome == Outcome.Failed && rec.Note is { } n &&
            (n.StartsWith("Access to the path", StringComparison.Ordinal) && n.EndsWith("is denied.", StringComparison.Ordinal) && Library.IsOurTemp(n) ||
             n.Contains("Cannot allocate memory", StringComparison.Ordinal) ||
             n is "HDR mastering-display metadata was lost" or "HDR light-level metadata was lost" && rec.Crop is not null))
        {
            rec.Outcome = null;
            rec.Note = null;
            rec.Quality = null;
            rec.Vmaf = null;
            rec.Crop = null;
        }
        job.Outcome = rec.Outcome;
        job.Status = rec.Note ?? "";
        job.Quality = rec.Quality;
        job.Vmaf = rec.Vmaf;
        job.FullVmaf = rec.FullVmaf;
        job.Crop = rec.Crop;
        job.NewSize = rec.NewSize;
        job.OriginalSize = rec.Outcome == Outcome.Done ? rec.OriginalSize : null;
        job.SafetyPath = rec.SafetyPath;
        job.Tweaks.LookAgain = rec.LookAgain;
        // A new file goes first, however it's queued: found at a start, read again, or back once its drive or NAS is.
        job.Arrived |= rec.New;
        // Records from before finish times were kept: the encoded file's own timestamp is when it was written.
        // (Not in output-folder mode, where the record is the untouched source: there Size != NewSize.)
        job.Finished = rec.FinishedUtc?.ToLocalTime()
            ?? (rec.Outcome == Outcome.Done && rec.Size == rec.NewSize ? rec.ModifiedUtc.ToLocalTime() : null);
        job.State = rec.Outcome switch
        {
            Outcome.Done => JobState.Done,
            Outcome.Failed => JobState.Failed,
            Outcome.UserSkipped => JobState.Skipped,
            _ => JobState.Pending,
        };
        // Our encode from older rules, recorded as done: it's redone under the new rules (when wanted).
        if (rec.Outcome == Outcome.Done && rec.Media is { EncodedByUs: true } md && md.RulesVersion < Transcoder.RulesVersion && s.RedoOldEncodes)
        {
            job.State = JobState.Pending;
            job.Outcome = null;
            job.Status = "Older encode: redoing with the new rules";
        }
        string? why = null;
        try { if (job.State == JobState.Pending) why = Transcoder.SkipReason(rec.Media!, s); }
        catch (TimeoutException ex) { (job.State, job.Status) = (JobState.Failed, ex.Message); } // no outcome: the 10-minute re-check reads it again
        // Ours, but not converted in this history (Sonarr/Radarr renamed it, a new history, a crash between its move and its
        // record): recorded as converted, so the Subtitles button takes it too. Not in output-folder mode: the library stays as it is.
        if (why is "Already re-encoded" or "Already re-encoded (older rules)" && s.Handling != OriginalHandling.WriteToOutputFolder)
        {
            (rec.Outcome, rec.Note, rec.NewSize) = (Outcome.Done, why, rec.Size);
            Classify(job, rec, s);
            return;
        }
        if (why is not null)
        {
            job.State = JobState.Skipped;
            job.Status = why;
            if (rec.Media!.EncodedByUs) job.Finished ??= rec.ModifiedUtc.ToLocalTime(); // ours, but not in this history
        }
    }

    // ---------- watch mode ----------

    readonly List<FileSystemWatcher> _watchers = new();
    /// <summary>Files seen arriving: last observed size and time, and since when they have been unchanged.</summary>
    readonly Dictionary<string, (long Size, DateTime Modified, DateTime Since)> _arrivals = new(StringComparer.OrdinalIgnoreCase);
    Timer? _watchTimer;
    DateTime _lastSweep, _lastRearm;
    bool _watchBusy;
    readonly HashSet<string> _leftovers = new(StringComparer.OrdinalIgnoreCase); // cut-off subtitle jobs' new files
    /// <summary>A new file must stay unchanged this long (and not be open for writing) before it's encoded.</summary>
    public static TimeSpan Settle { get; set; } = TimeSpan.FromMinutes(1);
    /// <summary>Full re-check of the folders, for events the watchers miss (common on network shares).</summary>
    public static TimeSpan SweepEvery { get; set; } = TimeSpan.FromMinutes(10);
    public bool Watching => _watchers.Count > 0 || _watchTimer is not null;

    /// <summary>The taskbar's "Turn on/off watch mode", as the launch's command (the jump list writes it, Program passes it on).</summary>
    public const string CmdWatchOn = "watch-on", CmdWatchOff = "watch-off";

    /// <summary>
    /// The app's start: reads the library, then watch mode carries on, or a queue a crash or power cut cut off. A launch's
    /// "Turn on/off watch mode" (<paramref name="launch"/>: the command the app was started with, or null) counts from the
    /// launch, as if saved: a stop given during the scan holds, and watch mode turned off starts no backlog (applied after
    /// the scan, its first tick had started it). Ends once the queue runs, not at its end (the jump list is redrawn then).
    /// </summary>
    public async Task StartUpAsync(string? launch)
    {
        bool? watch = launch == CmdWatchOn ? true : launch == CmdWatchOff ? false : null;
        if (watch is { } w && w != Settings.WatchMode) { Settings.WatchMode = w; Settings.Save(); }
        if (Settings.Folders.Count > 0) await ScanAsync();
        if (Settings.WatchMode) await SetWatchingAsync(true);
        // A queue a crash or power cut cut off carries on, and so does a subtitle sweep not finished (the scan queued it).
        else if (Settings.QueueWasRunning || Settings.SubtitleSweep) _ = RunAsync(unattended: true);
    }

    public async Task SetWatchingAsync(bool on)
    {
        // Turned on by him, it lifts a stop; restored as the app starts, a stop he gave during its scan holds.
        bool turnedOn = on && !Settings.WatchMode;
        Settings.WatchMode = on;
        Settings.Save();
        if (!on)
        {
            // Its tick was the "tried again in a moment" of an encoder test that hung or failed: from now on, RetryEncoder's.
            if (Watching && !Running && !AutoRunHeld && NeedsYou.Any(a => a.Key == "setup")) RetryEncoder();
            if (Watching) Log("Watch mode off.");
            StopWatching();
            StateChanged?.Invoke();
            return;
        }
        if (!ScannedOnce && Settings.Folders.Count > 0) await ScanAsync();
        StartWatching();
        if (turnedOn) AutoRunHeld = false;
        StateChanged?.Invoke();
        await WatchTickAsync();
    }

    public void StartWatching()
    {
        StopWatching();
        // Only folders the library check allows: settings from version 1 may hold others (the user folder, C:\).
        foreach (var folder in Settings.Folders.Where(f => Directory.Exists(f) && Library.WhyNotALibrary(f) is null))
            if (Watch(folder) is { } w) _watchers.Add(w);
        _lastSweep = DateTime.UtcNow;
        _watchTimer = new Timer(_ => Post(() => _ = WatchTickAsync()), null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
        Log($"Watching {_watchers.Count} folder(s) for new files.");
    }

    FileSystemWatcher? Watch(string folder)
    {
        try
        {
            var w = new FileSystemWatcher(folder)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite,
            };
            w.Created += (_, e) => Post(() => NoteArrival(e.FullPath));
            w.Changed += (_, e) => Post(() => NoteArrival(e.FullPath));
            w.Renamed += (_, e) => Post(() => NoteArrival(e.FullPath));
            w.Error += (_, e) => Post(() =>
            {
                Log($"Watcher error on {folder} ({e.GetException().Message}); re-checking the folders.");
                _lastSweep = DateTime.MinValue;
            });
            w.EnableRaisingEvents = true;
            return w;
        }
        catch (Exception ex)
        {
            Log($"Can't watch {folder}: {ex.Message}");
            return null;
        }
    }

    public void StopWatching()
    {
        _watchTimer?.Dispose();
        _watchTimer = null;
        foreach (var w in _watchers) w.Dispose();
        _watchers.Clear();
        _arrivals.Clear();
    }

    void NoteArrival(string path)
    {
        if (!Library.IsLibraryVideo(path, Library.ExcludedFolders(Settings))) return;
        if (Jobs.Any(j => j.State == JobState.Working && (j.Path.Equals(path, StringComparison.OrdinalIgnoreCase) ||
                                                         path.StartsWith(Path.ChangeExtension(j.Path, null) + ".any2hevc", StringComparison.OrdinalIgnoreCase))))
            return;
        // Any change restarts the settle clock.
        _arrivals[path] = (-1, default, DateTime.UtcNow);
    }

    DateTime _lastPurge;

    /// <summary>Every 15 s: queues arrivals that have settled, and starts the queue if it isn't running.</summary>
    public async Task WatchTickAsync()
    {
        if (!Settings.WatchMode || Scanning || _watchBusy || Busy) return;
        _watchBusy = true;
        try
        {
            if (DateTime.UtcNow - _lastSweep > SweepEvery) await SweepAsync();
            if (DateTime.UtcNow - _lastPurge > TimeSpan.FromHours(1))
            {
                _lastPurge = DateTime.UtcNow;
                var s = Settings.Clone();
                await Task.Run(() => SafetyNet.PurgeDue(History, s, Log, DateTime.UtcNow));
            }

            var now = DateTime.UtcNow;
            var ready = new List<string>();
            foreach (var (path, seen) in _arrivals.ToList())
            {
                var fi = new FileInfo(path);
                if (!fi.Exists) _arrivals.Remove(path);
                else if (fi.Length != seen.Size || fi.LastWriteTimeUtc != seen.Modified)
                    _arrivals[path] = (fi.Length, fi.LastWriteTimeUtc, now);
                else if (now - seen.Since >= Settle)
                {
                    if (IsBeingWritten(path)) _arrivals[path] = (fi.Length, fi.LastWriteTimeUtc, now);
                    else
                    {
                        _arrivals.Remove(path);
                        ready.Add(path);
                    }
                }
            }
            foreach (var path in ready) await AddArrivalAsync(path);

            if (!Running && !AutoRunHeld && Jobs.Any(j => j.State == JobState.Pending))
                _ = RunAsync(unattended: true);
            else if (ready.Count > 0 && !Running) EndSweepIfDone(); // a press that waited for them, none of them for it
        }
        catch (Exception ex)
        {
            Log("Watch: " + ex.Message);
        }
        finally
        {
            _watchBusy = false;
        }
    }

    /// <summary>
    /// Notes every video that isn't in the list yet, or changed since it was listed; queues again the ones that failed
    /// because their drive or NAS was away; and watches again the folders that are back.
    /// </summary>
    internal async Task SweepAsync()
    {
        _lastSweep = DateTime.UtcNow;
        var s = Settings.Clone();
        var known = new HashSet<string>(Jobs.Select(j => j.Path).Concat(Jobs.Select(j => j.NewPath).OfType<string>()),
            StringComparer.OrdinalIgnoreCase);
        // Failed without a result, e.g. missing when its turn came because its drive or NAS was away.
        var away = Jobs.Where(j => j.State == JobState.Failed && j.Outcome is null).ToLookup(j => j.Path, StringComparer.OrdinalIgnoreCase);
        // Read as only zeros: not read again every time until it changes (downloaded again).
        var blank = new Dictionary<string, FileStamp>(StringComparer.OrdinalIgnoreCase);
        foreach (var j in Jobs) if (j.Blank is { } b) blank[j.Path] = b;
        // A swap the NAS cut off is finished or undone now, not only at the next start: a safety-net original would stay
        // hidden for the rest of the run. Only for jobs that are away: theirs ended, none of them runs.
        var working = Jobs.Where(j => j.State == JobState.Working).Select(j => j.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Ended(SwapJournal j) => away.Contains(j.Original) && !working.Contains(j.Original);
        if (away.Count > 0 && SwapJournal.ReadAll(JournalFolder).Any(x => x.Journal is { } j && Ended(j)))
            await Task.Run(() => RecoverSwaps(s, Ended));
        // Not again straight after a try: a share that fails each time would otherwise force a full re-check every 15 s.
        var dead = _watchers.Where(w => !w.EnableRaisingEvents && DateTime.UtcNow - _lastRearm >= TimeSpan.FromMinutes(5)).ToList();
        if (dead.Count > 0) _lastRearm = DateTime.UtcNow;
        var timer = _watchTimer;
        var unwatched = timer is null ? new List<string>()
            : s.Folders.Where(f => !_watchers.Any(w => w.Path.Equals(f, StringComparison.OrdinalIgnoreCase))).ToList();
        var added = await Task.Run(() =>
        {
            // An error (NAS reboot, sleep, drive unplugged) stops a watcher for good, and a folder away at the start has none.
            foreach (var w in dead) try { w.EnableRaisingEvents = true; } catch { }
            return unwatched.Where(f => Directory.Exists(f) && Library.WhyNotALibrary(f) is null).Select(Watch).OfType<FileSystemWatcher>().ToList();
        });
        // Handed over before the walk, which can throw (a NAS dropping again): they'd be left running, unlisted.
        if (_watchTimer != timer) added.ForEach(w => w.Dispose()); // watch mode was switched off (or restarted) meanwhile
        else _watchers.AddRange(added);
        _foldersAway = await Task.Run(() => s.Folders.Where(f => !Directory.Exists(f)).ToList()); // one back: its files arrive below
        // Its folder couldn't be changed, or had no room: queued again only once it can (else the queue would start and "fail"
        // every re-check). And a sweep file whose drive or NAS let it down: its press waits for it.
        var waiting = away.SelectMany(g => g).Where(j => j.Status == WriteDeniedStatus || j.Room is not null || AwaitsItsDrive(j)).ToList();
        // Booked until a start holds its room (Transcoder.HoldRoom): queued again for the room it had then and not started yet
        // (a stop, a pause, busy workers), or taken by a worker whose start hasn't held it (its folder test, the lookups and the
        // AI's language guess come first). Read as the walk goes, under the room's lock: one that starts meanwhile counts once.
        // shortcut: not the files a stop sent back to the queue (their need isn't known here); they're refused once at most.
        // And the files waiting for room, at nothing while they wait: one he queues again as the walk goes (Skip, then Queue
        // again) counts as the others do.
        var queued = Jobs.Where(j => j.State is JobState.Pending or JobState.Failed && j.Room is not null || j.State == JobState.Working).Select(j => (Job: j, j.Room)).ToList();
        var kept = queued.Where(q => q.Job.State == JobState.Pending).Select(q => q.Job).ToList(); // booked by an earlier re-check
        // Queued here with no room test of their own (back from a NAS drop, a folder that can be changed now, read again):
        // what their starts will hold is booked with the files waiting for room, in the queue's order, and by the next re-checks.
        (string Folder, long Needed) Asks(Job j, long size) =>
            (!j.SubtitlesOnly && s.Handling == OriginalHandling.WriteToOutputFolder ? s.OutputFolder : Path.GetDirectoryName(j.Path)!,
             (long)(size * 1.1) + Transcoder.RoomMargin);
        var booked = new HashSet<Job>();
        var walked = new List<string>(); // the folders listed to their end: read now
        var (found, back, unread, gone) = await Task.Run(async () =>
        {
            if (!Running) Library.Clean(s, includeTemp: false, Log);
            // Not under the lock: on a NAS that's away each delete can take the network's time limit, and a job's end waits on it.
            List<string> left;
            lock (_leftovers) left = _leftovers.ToList();
            var deleted = left.Where(t => { try { File.Delete(t); return true; } catch { return false; } }).ToList();
            lock (_leftovers) _leftovers.ExceptWith(deleted);
            var found = new List<string>();
            var back = new List<(Job Job, FileRecord Rec)>();
            var unread = new List<(string Path, FileRecord Rec)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // Room as the jobs' start counts it (Transcoder.HoldRoom): less what the running jobs hold, and what the files
            // queued again here will take. Else each re-check queued them all, to be refused again at once.
            var taken = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            // HoldRoom holds the bytes; its margin is asked once on top of all that's held, not per file.
            void Book((string Folder, long Needed) r)
            {
                var root = Path.GetPathRoot(r.Folder) ?? r.Folder;
                taken[root] = taken.GetValueOrDefault(root) + r.Needed - Transcoder.RoomMargin;
            }
            // In the queue's order (NextJob: arrivals first, then the biggest), a file booked by an earlier re-check counts only
            // against the files it starts before (in the walk's order, a small one booked first kept out a bigger one that starts
            // first and fits), and only if its start still has the room then: a bigger file queued here ahead of it may have
            // taken it (its start is refused, and the files after it get that room).
            var ahead = new HashSet<Job>();
            bool Fits((string Folder, long Needed) r, bool book = true)
            {
                if (FreeSpace(r.Folder) is not long free) return true;
                var root = Path.GetPathRoot(r.Folder) ?? r.Folder;
                long held;
                lock (_roomHeld)
                    held = _roomHeld.GetValueOrDefault(root) + taken.GetValueOrDefault(root) + queued.Sum(q =>
                        (q.Job.State == JobState.Pending && ahead.Contains(q.Job) ? q.Room : q.Job.State == JobState.Working ? q.Job.Booked : null) is { } b &&
                        root.Equals(Path.GetPathRoot(b.Folder) ?? b.Folder, StringComparison.OrdinalIgnoreCase) ? b.Needed - Transcoder.RoomMargin : 0);
                if (free - held < r.Needed) return false;
                if (book) Book(r);
                return true;
            }
            var tests = new List<(Job Job, FileRecord? Rec, long Size)>(); // tested and booked after the walk, in the queue's order
            var readFolders = History.ReadBefore(s.Folders);
            foreach (var (_, f) in Library.VideoFiles(s, walked))
            {
                if (away.Contains(f.FullName)) seen.Add(f.FullName);
                var stamp = new FileStamp(f.Length, f.LastWriteTimeUtc);
                if (blank.TryGetValue(f.FullName, out var b) && b == stamp) continue; // only zeros when read: not read again until it changes
                // Its folder's first listing (added while converting, or back after the start): what it holds is its backlog, as at a
                // start's first read. Those files come below as arrivals, which keep that.
                if (!readFolders.Any(r => Tools.IsUnder(f.FullName, r)) && History.Get(f.FullName, f) is null)
                    History.Put(f.FullName, new FileRecord { New = false }, stamp);
                var rec = known.Contains(f.FullName) ? History.Get(f.FullName, f) : null;
                if (rec is null) found.Add(f.FullName);
                else if (rec.Media?.ProbeVersion >= MediaInfo.CurrentProbeVersion)
                    tests.AddRange(away[f.FullName].Where(j => j.Status != WriteDeniedStatus || WriteDenied(j) is null).Select(j => (j, rec, f.Length)));
                else if (away.Contains(f.FullName)) unread.Add((f.FullName, rec)); // the scan couldn't read it (the NAS dropped?)
            }
            // Read now, as the scan would have: after a NAS drop during the scan this can be most of the library. Booked only once
            // read: one that stays unreadable (a damaged file he skipped) kept the files waiting for room out of room they fit in.
            await Parallel.ForEachAsync(unread, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(8, Environment.ProcessorCount * 2) }, async (u, ct) =>
            {
                try
                {
                    var rec = Refresh(u.Path, u.Rec, await MediaInfo.ProbeAsync(u.Path, ct));
                    lock (tests) tests.AddRange(away[u.Path].Select(j => (j, rec, rec.Media!.Size)));
                }
                catch { /* still can't be read: the next re-check tries again */ }
            });
            // The files booked by an earlier re-check go in the same pass (no record), ahead of a waiting file of their size. Read
            // live, not booked here: one that starts meanwhile counts once (its start holds the room).
            if (tests.Count > 0) tests.InsertRange(0, kept.Select(j => (j, (FileRecord?)null, j.Media!.Size)));
            // A tie goes to the file with no room test of its own: its room isn't promised to a waiting one as well.
            foreach (var (j, rec, size) in tests.OrderByDescending(t => t.Job.Arrived).ThenByDescending(t => t.Size).ThenBy(t => t.Job.Room is not null).ToList())
                if (j.State == JobState.Pending) { if (j.Room is { } k && Fits(k, book: false)) ahead.Add(j); } // booked, or queued again by him as the walk went
                else if (rec is null || j is not { State: JobState.Failed, Outcome: null }) continue; // a worker has it (its booking counts), or he skipped it
                else if (j.Room is { } r) { if (Fits(r)) back.Add((j, rec)); } // read once: a worker may take it meanwhile
                else
                {
                    back.Add((j, rec));
                    if (Fits(Asks(j, size))) booked.Add(j);
                }
            // Upgraded under a new name, or deleted (its NAS answering): no longer waiting for him.
            var gone = waiting.Where(j => !seen.Contains(j.Path) && Directory.Exists(j.Root) && !File.Exists(j.Path)).ToList();
            return (found, back, unread, gone);
        });
        foreach (var j in gone.Where(j => j.State == JobState.Failed && (j.Status == WriteDeniedStatus || j.Room is not null || AwaitsItsDrive(j))))
        {
            j.Status = "File no longer exists";
            j.Room = null;
            // Its press doesn't wait for it any more (its NAS is back without it): the next press.
            if (j.Sweep) { BackToDone(j); j.Status = History.Peek(j.Path)?.Note ?? ""; }
            JobChanged?.Invoke(j);
        }
        bool listedFirst = History.MarkRead(walked, s.Folders); // a folder's first listing: its files recorded in the walk
        // Not after reads that all failed: nothing changed, and his history is many MB.
        if (listedFirst || unread.Any(u => u.Rec.Media?.ProbeVersion >= MediaInfo.CurrentProbeVersion)) History.Save();
        // Back unchanged: listed as the scan had it, in one go (a whole NAS backlog can come back at once). Not while
        // a swap it was cut off in is unfinished: the next start finishes or undoes that first (see SwapJournal).
        var swapping = SwapJournal.ReadAll(JournalFolder).Select(x => x.Journal?.Original).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var revived = back.Where(b => b.Job.State == JobState.Failed && b.Job.Outcome is null && !swapping.Contains(b.Job.Path)).ToList();
        int changeable = revived.Count(b => b.Job.Status == WriteDeniedStatus);
        foreach (var (job, rec) in revived)
        {
            job.Media = rec.Media;
            // A converted file's subtitle job goes on as one (as a scan would see it, it waited for the next start).
            if (job.SubtitlesOnly) (job.State, job.Status) = (JobState.Pending, job.SubtitlesLate ? "Waiting to put its subtitles back in place" : "Waiting for its subtitles");
            else Classify(job, rec, Settings);
            if (job.State != JobState.Pending) job.Room = null; // else kept, booked by the next re-checks until its start holds it
            else if (booked.Contains(job)) job.Room ??= Asks(job, job.Media!.Size); // likewise: what its start will hold
            try { if (job.TempPath is { } temp) File.Delete(temp); } catch { } // the cut-off try's new file
        }
        if (revived.Count > 0)
        {
            if (changeable > 0) Log($"Folders this PC can change now: {changeable} file(s) back in the queue");
            if (revived.Count > changeable) Log($"Reachable again: {revived.Count - changeable} file(s) back in the queue");
            ListReset?.Invoke();
        }
        NoteWriteDenied(); // also after rows left some other way (a new scan, Skip): else a stale note would stay
        foreach (var key in NeedsYou.Select(a => a.Key).Where(k => k.StartsWith("room:")).ToList())
            if (!Jobs.Any(j => j.State == JobState.Failed && j.Outcome is null && j.Room is { } r && key == "room:" + Path.GetPathRoot(r.Folder))) Dismiss(key);
        foreach (var path in found) NoteArrival(path);
        if (!Running) EndSweepIfDone(); // a press that waited only for files gone since (or skipped) ends here
    }

    /// <summary>True while another program has the file open for writing (a download or copy still going).</summary>
    static bool IsBeingWritten(string path)
    {
        try
        {
            using var _ = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>Lists a settled new file (or a replaced one, e.g. an upgraded release) and queues it if it needs encoding.</summary>
    public async Task AddArrivalAsync(string path)
    {
        var fi = new FileInfo(path);
        var canonical = Tools.Canonical(path);
        bool Same(Job j) => j.Path.Equals(path, StringComparison.OrdinalIgnoreCase) || path.Equals(j.NewPath, StringComparison.OrdinalIgnoreCase) ||
                            Tools.Canonical(j.Path).Equals(canonical, StringComparison.OrdinalIgnoreCase) ||
                            (j.NewPath is { } np && Tools.Canonical(np).Equals(canonical, StringComparison.OrdinalIgnoreCase));
        var rec = History.Get(path, fi);
        // Known and unchanged; this includes the HEVC files this app just swapped in.
        if (rec is not null && Jobs.Any(Same)) return;
        // Never under a folder the library check refuses, even if old settings list it.
        var root = Settings.Folders.Where(f => Tools.IsUnder(path, f) && Library.WhyNotALibrary(f) is null).MaxBy(f => f.Length);
        if (root is null) return;

        var job = new Job { Path = path, Root = root, Arrived = true };
        try
        {
            if (rec?.Media is null || rec.Media.ProbeVersion < MediaInfo.CurrentProbeVersion)
            {
                var media = await MediaInfo.ProbeAsync(path, CancellationToken.None);
                // No record for this version: new, unless it's ours or its folder was never read (a fresh install, a new path).
                // Asked before the record is written (a history from before the folders were kept counts its records).
                rec = History.Put(path, new FileRecord
                {
                    Media = media, New = rec is null ? History.ReadBefore(Settings.Folders).Any(f => Tools.IsUnder(path, f)) && !media.EncodedByUs : rec.New,
                });
            }
            job.Media = rec.Media;
            Classify(job, rec, Settings);
            History.Save(); // not after a failed read: nothing changed, and his history is many MB
        }
        catch (Exception ex)
        {
            job.State = JobState.Failed;
            job.Status = "Can't read: " + ex.Message;
            if (ex is EmptyFileException) job.Blank = FileStamp.Of(path);
        }

        // A replaced file takes over its old row.
        if (Jobs.FirstOrDefault(Same) is { } old)
        {
            if (old.State == JobState.Working) return;
            Jobs.Remove(old);
            ListReset?.Invoke();
        }
        Jobs.Insert(0, job);
        JobAdded?.Invoke(job);
        if (job.State == JobState.Pending) AutoRunHeld = false;
        Log($"New file: {Path.GetRelativePath(root, path)} ({(job.State == JobState.Pending ? "queued" : job.Status)})");
        // A converted file listed while a press is on (its folder back, a new name): the press's look never saw it.
        if (job.State == JobState.Done && Settings.SubtitleSweep) QueueSweep(new[] { job });
        StateChanged?.Invoke();
    }

    // ---------- encode queue ----------

    /// <summary>
    /// Encodes pending files until none are left, several at once on a GPU. The next file is picked each time
    /// round, so files found by watch mode while it runs join the queue.
    /// </summary>
    /// <param name="unattended">Started by watch mode or on startup: problems go to the "needs you" list.</param>
    public async Task RunAsync(bool unattended = false)
    {
        if (Running || Busy || unattended && AutoRunHeld) return; // a stop he gave before (during the start's scan, say) holds
        var queue = Jobs.Where(j => j.State == JobState.Pending).ToList();
        if (queue.Count == 0)
        {
            if (!unattended) SetStatus("Nothing to encode right now.");
            EndSweepIfDone(); // pressed with nothing to do, or still on after a restart with everything done
            return;
        }
        string? problem = Settings.Handling switch
        {
            OriginalHandling.MoveToBackup when Settings.BackupFolder.Length == 0 => "Choose a backup folder for the originals (Settings).",
            OriginalHandling.WriteToOutputFolder when Settings.OutputFolder.Length == 0 => "Choose an output folder (Settings).",
            _ => null,
        };
        Running = true; // claimed before the first await, so a second caller can't start a second queue
        _cts = new CancellationTokenSource(); // and before it: a stop while the encoder is checked is kept
        StopAfterCurrent = false;
        AutoRunHeld = false;
        StateChanged?.Invoke();
        EncoderKind? enc = null;
        bool hung = false, refused = false;
        if (problem is null)
        {
            while (true)
            {
                hung = refused = false;
                try { enc = await ResolveEncoder(Settings.Encoder).WaitAsync(_cts.Token); }
                catch (OperationCanceledException) { } // stopped meanwhile
                catch (TimeoutException) { hung = true; } // a driver being updated, say: not cached, tried again next time
                // Automatic that found a GPU encoder before (at an earlier start too: a passing test is kept for the session, so
                // that's when it fails) and now finds a lesser one: the same driver restart, not a slower PC.
                bool down = Settings.Encoder == EncoderKind.Auto && Settings.AutoFound is { } was && Encoders.IsHardware(was) &&
                            enc is { } now && Encoders.Rank(now) > Encoders.Rank(was);
                if (enc is not null && !down)
                {
                    _encoderFailed = null;
                    if (Settings.Encoder == EncoderKind.Auto) Settings.AutoFound = enc; // saved as the queue starts
                }
                else if (!hung && !_cts.IsCancellationRequested)
                {
                    // Failing at once is also what a driver restarting (an update) looks like: tried again for 5 min first.
                    _encoderFailed ??= DateTime.UtcNow;
                    hung = refused = DateTime.UtcNow - _encoderFailed.Value < EncoderGrace;
                    if (down && hung) enc = null;
                    else if (down) { Settings.AutoFound = enc; _encoderFailed = null; } // still less after 5 min: what this PC has now
                }
                if (!hung || !Paused) break;
                // Paused while it hung: still paused (a new file waits, as in any pause); tried again when he resumes.
                try { await _pause.WaitAsync(_cts.Token); } catch (OperationCanceledException) { break; }
                if (StopAfterCurrent) break;
            }
            if (_cts.IsCancellationRequested || StopAfterCurrent)
            {
                _pause.Resume();
                Running = false;
                StopAfterCurrent = false;
                Settings.QueueWasRunning = false; // as at any queue's end: set after a crash, an update's --exit waits for it
                Settings.Save();
                SetStatus("Stopped.");
                Log(Status);
                Subtitled = 0;
                QueueEnded?.Invoke(0, 0, true);
                StateChanged?.Invoke();
                return;
            }
            if (hung) problem = $"The graphics card's encoder {(refused ? "failed" : "didn't answer")} its test (its driver may be busy or updating). It's tried again in a moment.";
            else if (enc is null)
                problem = $"{Encoders.DisplayName(Settings.Encoder)} isn't available on this PC (no such GPU, or its driver is missing). " +
                          "Choose Automatic or x265 in Settings.";
        }
        if (problem is not null)
        {
            // A setting only he can change; a hung test is tried again by watch mode, or here without it (a stop holds).
            AutoRunHeld = !hung;
            _pause.Resume(); // paused while the encoder was checked: nothing will run
            Running = false;
            SetStatus("Can't encode: " + problem); // the chat's Start answers with it (else the last status, "Queue finished." say)
            Log(Status);
            Notify("setup", problem);
            StateChanged?.Invoke();
            if (hung && !Settings.WatchMode) RetryEncoder();
            return;
        }
        Dismiss("setup");

        ActiveEncoder = enc;
        QueuesBegun++;
        Settings.QueueWasRunning = true;
        Settings.Save();
        if (Settings.KeepAwake) Tools.KeepAwake(true);
        int workers = Workers(enc!.Value);
        var files = queue.Where(j => !j.SubtitlesOnly).ToList(); // a converted file's subtitles aren't a file to convert
        Log($"Starting: {files.Count} files, {Tools.Size(files.Sum(j => j.Media!.Size))}, {Encoders.DisplayName(enc!.Value)}" +
            (workers > 1 ? $", {workers} at a time" : "") + (queue.Count > files.Count ? $", {queue.Count - files.Count} for their subtitles" : ""));
        SetStatus(Paused ? "Paused." : "Encoding…"); // paused while the encoder was checked
        int encoded = 0, failed = 0, working = 0, sweeping = 0;
        // By file: one done again in this queue (its AI back after a pass without it) counts once.
        var subtitled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tasks = new List<Task>();
        // Told by the job itself: its subtitle flags are cleared by the time it returns, and one whose file changed is converted.
        void Finished(Job job, bool subtitlesOnly)
        {
            if (!subtitlesOnly) encoded++;
            else lock (subtitled) subtitled.Add(job.NewPath ?? job.Path);
        }
        async Task<JobState> One(Job job, CancellationToken ct)
        {
            try { return await ProcessOneAsync(job, enc.Value, ct, subtitlesOnly => Finished(job, subtitlesOnly)); }
            catch (Exception ex)
            {
                // Outside its own catches (its file gone while it was read again, or a stop then): never left
                // Working, where nothing would take it again and it would show "Starting…" for the whole run.
                Log($"{Path.GetFileName(job.Path)}: {ex.Message}");
                if (job.State == JobState.Working)
                {
                    bool stop = ex is OperationCanceledException && _cts.IsCancellationRequested;
                    job.State = stop ? JobState.Pending : JobState.Failed;
                    job.Outcome = null; // not the file's fault: a re-check queues it again
                    job.Status = stop ? "Stopped" : ex.Message;
                }
                JobChanged?.Invoke(job);
                return job.State;
            }
        }
        async Task Work()
        {
            PauseGate.Current = _pause; // this worker's tools and AI requests wait while paused
            try
            {
                // One more than "Files at once" (lowered meanwhile) stops after its file.
                while (!_cts.IsCancellationRequested && !StopAfterCurrent && working <= Workers(enc.Value))
                {
                    try { await _pause.WaitAsync(_cts.Token); } catch (OperationCanceledException) { break; } // no new file while paused
                    if (StopAfterCurrent) break;
                    var job = NextJob(sweep: false);
                    if (job is null) break;
                    var result = await One(job, _cts.Token);
                    if (result == JobState.Failed && job.Status != WriteDeniedStatus && job.Room is null) failed++; // those wait: NoteWriteDenied, the room note
                }
            }
            finally { Interlocked.Decrement(ref working); }
        }
        // The sweep's lane: a file is taken only once its AI can answer in spare room, so no film is copied from the NAS to wait.
        async Task Sweep()
        {
            PauseGate.Current = _pause;
            try
            {
                while (!_cts.IsCancellationRequested && !StopAfterCurrent)
                {
                    try { await _pause.WaitAsync(_cts.Token); } catch (OperationCanceledException) { break; }
                    if (StopAfterCurrent || !Jobs.Any(j => j.Sweep && j.State == JobState.Pending)) break;
                    var waits = SweepWaitsFor();
                    // Told as it changes: with nothing to convert, the dashboard's headline and the tray show it (no job event comes).
                    if (waits != _sweepWaiting) { _sweepWaiting = waits; StateChanged?.Invoke(); }
                    bool wait = waits is not null;
                    if (!wait && NextJob(sweep: true) is { } job)
                    {
                        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, _sweepStop.Token);
                        await One(job, stop.Token);
                        wait = job is { Sweep: true, State: JobState.Pending }; // back for the AI: looked at again after a wait
                    }
                    if (wait)
                        try { await Task.Delay(SweepWait, _cts.Token); } catch (OperationCanceledException) { break; }
                }
            }
            finally { Interlocked.Decrement(ref sweeping); }
        }
        // Topped up every 2 s: "Files at once" raised while the queue runs applies at once, not days later.
        void Hire()
        {
            // Only with a file to convert: while the sweep's lane waits, this runs every 2 s.
            bool convert = Jobs.Any(j => j.State == JobState.Pending && !j.Sweep);
            for (int n = Workers(enc.Value) - working; n > 0 && convert && !_cts.IsCancellationRequested && !StopAfterCurrent; n--)
            {
                Interlocked.Increment(ref working);
                tasks.Add(Work());
            }
            // And the sweep's: a converted file that joined it meanwhile is taken, though its conversion's worker has ended.
            for (int n = SweepWorkers - sweeping; n > 0 && !_cts.IsCancellationRequested && !StopAfterCurrent &&
                                                   Jobs.Any(j => j.Sweep && j.State == JobState.Pending); n--)
            {
                Interlocked.Increment(ref sweeping);
                tasks.Add(Sweep());
            }
        }
        try
        {
            Hire();
            while (working + sweeping > 0)
            {
                await Task.WhenAny(Task.WhenAll(tasks), Task.Delay(2000));
                Hire();
            }
            await Task.WhenAll(tasks);
        }
        finally
        {
            _pause.Resume(); // a pause ends with its queue
            Tools.KeepAwake(false);
            bool stopped = _cts.IsCancellationRequested || StopAfterCurrent;
            Running = false;
            ActiveEncoder = null;
            // Only a crash leaves this set: then the next start carries on by itself.
            Settings.QueueWasRunning = false;
            Settings.Save();
            SetStatus(_cts.IsCancellationRequested ? "Stopped." : StopAfterCurrent ? "Stopped after the current file." : "Queue finished.");
            Log(Status);
            StopAfterCurrent = false;
            _sweepWaiting = null;
            if (!stopped) EndSweepIfDone();
            Subtitled = subtitled.Count;
            QueueEnded?.Invoke(encoded, failed, stopped);
        }

        // Subtitles put in a file change it too: Plex reads its tracks again.
        if ((encoded > 0 || subtitled.Count > 0) && Metadata is null && Settings.RefreshPlex && Settings.PlexToken.Length > 0)
        {
            try
            {
                await Plex.RefreshAllAsync(Settings.PlexUrl, Settings.PlexToken);
                Log("Asked Plex to rescan its libraries.");
            }
            catch (Exception ex)
            {
                Log("Plex rescan failed: " + ex.Message);
            }
        }
    }

    /// <summary>Files converted at once: "Files at once", or automatic (2 on NVIDIA, whose encoders run side by side).</summary>
    int Workers(EncoderKind enc) => Settings.ParallelJobs > 0 ? Settings.ParallelJobs : enc == EncoderKind.Nvenc ? 2 : 1;

    /// <summary>Newly arrived files first, then the biggest: they save the most. The sweep's files go to its own lane.</summary>
    Job? NextJob(bool sweep)
    {
        Job? job;
        lock (_roomHeld) // the re-check reads its state and booking together, under this lock; picked under it too: two lanes
        {
            job = Jobs.Where(j => j.State == JobState.Pending && j.Sweep == sweep)
                .OrderByDescending(j => j.Arrived).ThenByDescending(j => j.Media!.Size).FirstOrDefault();
            if (job is null) return null;
            job.State = JobState.Working; // claimed at once: the other workers skip it
            (job.Booked, job.Room) = (job.Room, null); // booked until its start holds the room (Transcoder.HoldRoom)
        }
        job.Status = "Starting…";
        return job;
    }

    /// <param name="finished">Called once it's done: true for a converted file's subtitles alone, false for a file converted.</param>
    async Task<JobState> ProcessOneAsync(Job job, EncoderKind enc, CancellationToken ct, Action<bool>? finished = null)
    {
        JobChanged?.Invoke(job);
        if (!File.Exists(job.Path))
        {
            // A sweep file gone while its library is there (deleted, or upgraded under a new name): the next press. Its drive
            // or NAS away: its press waits for it (AwaitsItsDrive), and a re-check queues it again once it's back. A late
            // repair the press's look passed by is the press's file from here (see LetDown below).
            if (job.SubtitlesLate && Settings.SubtitleSweep) (job.SubtitlesLate, job.Sweep) = (false, true);
            if (job.Sweep && Directory.Exists(job.Root))
            {
                BackToDone(job);
                job.Status = History.Peek(job.Path)?.Note ?? "";
                JobChanged?.Invoke(job);
                return JobState.Skipped;
            }
            job.State = JobState.Failed;
            job.Outcome = null; // its drive or NAS away? A re-check queues it again once it's back (a subtitle job too)
            job.Status = "File no longer exists";
            JobChanged?.Invoke(job);
            return job.State;
        }
        if (Settings.Handling != OriginalHandling.WriteToOutputFolder && await Task.Run(() => WriteDenied(job)) is { } denied)
        {
            // Not the file's fault, so not recorded: the 10-minute re-check queues it again once its folder can be changed.
            Log($"{Path.GetFileName(job.Path)}: can't change files in its folder ({denied})");
            job.State = JobState.Failed;
            job.Outcome = null;
            job.Status = WriteDeniedStatus;
            NoteWriteDenied();
            JobChanged?.Invoke(job);
            return job.State;
        }
        // Read weeks ago? If it changed since (an upgrade, a repack), it's read again and decided again.
        var fi = new FileInfo(job.Path);
        var known = History.Peek(job.Path);
        if (job.Media is null || fi.Length != job.Media.Size || (known is not null && known.ModifiedUtc != fi.LastWriteTimeUtc && !job.SubtitlesOnly))
        {
            bool lane = job.Sweep;
            try
            {
                var rec = History.Get(job.Path, fi);
                if (rec is null)
                {
                    var media = await MediaInfo.ProbeAsync(job.Path, ct);
                    rec = History.Put(job.Path, new FileRecord { Media = media, New = !media.EncodedByUs }); // another version now (an upgrade, a re-grab): new
                }
                rec.Media ??= await MediaInfo.ProbeAsync(job.Path, ct);
                job.Media = rec.Media;
                job.Plan = null;
                job.OriginalLanguage = null;
                job.DriveFailures = 0; // its tries start over: a sweep's are never its conversion's
                Classify(job, rec, Settings);
                job.SubtitlesOnly = job.SubtitlesLate = job.Sweep = false; // a different file now: not the one converted before
                History.Save();
                Log($"{Path.GetFileName(job.Path)} changed since the scan: read again ({(job.State == JobState.Pending ? "still to convert" : job.Status)})");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                job.State = JobState.Failed;
                job.Status = "Can't read: " + ex.Message;
            }
            // To convert: a conversion's worker takes it (the sweep's lane holds no encoder place). Done is only how it was found
            // (ours already): nothing this run made, so not counted as one.
            if (job.State != JobState.Pending || lane)
            {
                JobChanged?.Invoke(job);
                return job.State == JobState.Done ? JobState.Skipped : job.State;
            }
            job.State = JobState.Working;
        }
        var started = DateTime.UtcNow;
        job.Attempts++;
        // This try's own. A converted file's subtitle job gets its original's hash from the record: the new file never matches.
        (job.SubtitlesComplete, job.SubtitlesNote, job.Sidecars, job.OsHash) = (false, null, null, job.SubtitlesOnly ? History.Peek(job.Path)?.OsHash : null);
        bool subtitlesJob = job.SubtitlesOnly, sweep = job.Sweep, late = job.SubtitlesLate; // the record below clears them
        // Decided once, at its start, his switch read now: the sweep's files, and new ones with "AI for new files" on. The
        // backlog's conversions never wake it (no AI, no speech, no language guess, no tune, look or advice).
        job.MayUseAi = sweep || !job.SubtitlesLate && Settings.AiForNewFiles && History.Peek(job.Path) is { New: true };
        var tools = SubtitleTools?.Invoke();
        var settings = Settings.Clone();
        var transcoder = new Transcoder(settings, job.Tweaks.ForceX265 ? EncoderKind.X265 : enc, Log,
            (text, frac) => Post(() => ShowProgress(job, text, frac)), text => Post(() => Insight?.Invoke(job, text)))
        {
            // A file the AI saw damage in asks it at its look, whatever it can do now (it's waited for there): the backlog's
            // only that.
            Advisor = !job.MayUseAi ? job.Tweaks.LookAgain && Advisor is { } a ? new LookOnly(a) : null
                    : Advisor is { Available: true } || job.Tweaks.LookAgain ? Advisor : null,
            SubTools = job.MayUseAi || tools is null ? tools : new Subs.SubtitleTools
            {
                Glossaries = tools.Glossaries, Online = tools.Online, Nvidia = tools.Nvidia, AllowSpeech = tools.AllowSpeech, Clean = tools.Clean,
            },
            JournalFolder = JournalFolder,
            FreeSpace = FreeSpace,
            RoomHeld = _roomHeld,
            // Kept at once: a stop, a crash or a restart during the next try doesn't forget it.
            SawDamage = j => { if (History.Peek(j.Path) is { } r) { r.LookAgain = true; History.Save(); } },
            AiOn = () => Advisor is not null, // read live: an AI there now (it may still have to wake)
        };
        var host = transcoder.SubTools?.Ai?.Host;
        int missed = host?.Missed ?? 0;
        bool hadAi = job.MayUseAi && (Advisor is { Available: true } || transcoder.SubTools?.Ai is not null);
        // Dolby Vision 5 is rebuilt as HDR10, which no check can hold against the original: that original is always
        // kept for the safety net's days, without taking one of its places. Claimed last: nothing above may keep a place.
        bool dv5 = !job.SubtitlesOnly && Settings.Handling == OriginalHandling.Delete && job.Media?.IsDolbyVisionOnly == true;
        bool claimed = !job.SubtitlesOnly && !dv5 && SafetyNet.Claim(Settings, Version); // subtitle-only jobs keep no copy
        job.UseSafetyNet = claimed || dv5;
        try
        {
            if (Metadata is not null && job.OriginalLanguage is null)
            {
                try { job.OriginalLanguage = await Metadata.OriginalLanguageAsync(job.Path, ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested) { Log("  original language lookup failed: " + ex.Message); } // its own time limit too
            }
            AiHost.Waiting = text => Post(() => ShowProgress(job, text, -1)); // the wake below and the guess may wait for the AI
            // A new file's AI comes at once (fewer files convert for those minutes); the sweep's only in spare room on the card.
            // Set here, in the job's own flow: they reach its work's Task.Run, never another job's.
            AiHost.Urgent = job.MayUseAi && !sweep;
            VramGate.SpareOnly = sweep;
            // The AI's work: subtitles to make and check, or dubs whose language Sonarr or Radarr didn't know (the guess below).
            bool subs = Settings.SubtitleLanguages.Count > 0;
            bool aiWork = job.MayUseAi && job.SubtitlesOnly && !job.SubtitlesLate && (subs || job.OriginalLanguage is null);
            // Its first question comes after a copy from the NAS, one per worker (12: twelve films). An AI not proven since
            // the start or a failed wake is woken first, once for them all, so a wake that fails again costs no copy; kept
            // awake to the job's end, or it would sleep during the copy (2 min with no question) and be woken twice. Not a
            // proven one: it wakes at the first question.
            using var early = aiWork && subs && host is { CanWake: true, Proven: false } ? await host.LeaseAsync(true, ct) : null;
            await GuessOriginalLanguageAsync(job, ct);
            // While it can't answer (a wake failed, until its next try) the work waits for it, with no copy made and no try
            // used; the app queues it again once it can. So does a new file's whose "AI for new files" was turned off since.
            if (aiWork && (!hadAi || host is { CanWake: false }) || job.SubtitlesOnly && !job.SubtitlesLate && !job.MayUseAi)
            {
                Log($"{Path.GetFileName(job.Path)}: its subtitles wait for the AI (it can't answer now)");
                job.Status = "Its subtitles wait for the AI";
                if (sweep && Settings.SubtitleSweep) job.State = JobState.Pending; // the sweep's lane waits for it
                else
                {
                    BackToDone(job);
                    // Queued as a new file's, its switch turned off since (during a press, say): a press that's on does it.
                    if (!job.MayUseAi && Settings.SubtitleSweep) QueueSweep(new[] { job });
                }
                JobChanged?.Invoke(job);
                return job.State == JobState.Pending ? JobState.Pending : JobState.Skipped;
            }
            // Only dubs to drop, and its language still unknown (the AI unsure, or its guess not the main track's): every
            // language stays, so a copy from the NAS would change nothing. A try, as that job's end would count.
            if (aiWork && !subs && job.OriginalLanguage is null)
            {
                Log($"{Path.GetFileName(job.Path)}: its original language is still unknown: all its audio languages stay");
                if (sweep) Swept(job.Path, complete: false, note: null);
                else if (History.Peek(job.Path) is { } r) { r.SubtitleAttempts++; History.Save(); }
                BackToDone(job);
                job.Status = "Original language unknown: all its audio languages kept";
                JobChanged?.Invoke(job);
                return JobState.Skipped;
            }
            await Task.Run(() => JobWork(transcoder, job, ct), CancellationToken.None);
            Dismiss("open:" + job.Path);
            Dismiss("drive:" + job.Path);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            job.State = JobState.Pending;
            job.Outcome = null;
            job.Status = "Stopped";
            job.Quality = null;
            job.Vmaf = null;
            job.Crop = null;
            Log("  stopped");
        }
        catch (OperationCanceledException ex)
        {
            // A time limit of its own (a web lookup's), not a stop: not the file's fault. A re-check queues it again;
            // straight away, it would copy its file again and time out again, over and over.
            job.State = JobState.Failed;
            job.Outcome = null;
            job.Status = "Timed out: " + ex.Message;
            Log("  timed out: " + ex.Message);
        }
        catch (FileChangedException ex)
        {
            // Not a failure of the file: it's a different file now. Done again once it settles (watch mode or next scan).
            job.State = JobState.Failed;
            job.Outcome = null;
            job.Status = ex.Message;
            job.Attempts = 0;
            Log("  " + ex.Message);
            if (ex.InUse)
                Notify("open:" + job.Path, $"{Path.GetFileName(job.Path)} has been open in another program for {Transcoder.OpenWaitLimit.TotalHours:0} hours, " +
                                           "so it can't be replaced. Close that program and it will be converted again.");
        }
        catch (NoRoomException ex)
        {
            // A full share: not the file's fault, and no strike. Queued again only once there's room, else every re-check
            // would copy its film from the NAS again to be refused at the end, until its 3 strikes failed it for good.
            job.State = JobState.Failed;
            job.Outcome = null;
            job.Attempts = 0;
            job.Room = (ex.Folder, ex.Needed);
            job.Status = "Waiting for room: " + ex.Message;
            Log("  waiting for room: " + ex.Message);
            Notify("room:" + Path.GetPathRoot(ex.Folder), $"{Path.GetPathRoot(ex.Folder)} is full: a converted file needs {Tools.Size(ex.Needed)} " +
                                                          "there. Free some space on it and the files waiting for room are converted by themselves.");
        }
        catch (Exception ex) when (DriveFailed(ex, job))
        {
            // Not the file's fault: the next re-check queues it again once it's back. Not forever: a disk failing
            // every read would loop.
            job.State = JobState.Failed;
            job.Attempts = 0;
            if (job.SubtitlesOnly && !sweep || ++job.DriveFailures < 3) // other subtitle work is retried later anyway
            {
                job.Outcome = null;
                job.Status = "Not reachable: " + ex.Message;
                Log("  not reachable: " + ex.Message);
            }
            else if (sweep)
            {
                // Its press goes on without it (else it would wait for it forever): tried again at the next press.
                job.Outcome = Outcome.Failed;
                job.Status = "its drive or network failed 3 times";
                Log($"  {job.Status}: {ex.Message}");
            }
            else
            {
                job.Outcome = Outcome.Failed;
                job.Status = "Its drive or network failed 3 times while converting: " + ex.Message;
                Log("  failed: " + job.Status);
                Notify("drive:" + job.Path, $"{Path.GetFileName(job.Path)} couldn't be read to the end 3 times (its drive or network kept failing). " +
                                            "Check that drive or the server, then right-click the file > Queue again.");
            }
        }
        catch (Exception ex)
        {
            job.State = JobState.Failed;
            job.Outcome = Outcome.Failed;
            job.Status = ex.Message;
            Log("  failed: " + ex.Message);
        }
        if (job.State == JobState.Working)
        {
            // Never leave it Pending, or the loop would pick it again forever.
            job.State = JobState.Failed;
            job.Outcome = Outcome.Failed;
            job.Status = "Finished without a result";
        }
        if (job.State != JobState.Done && claimed) SafetyNet.Release(Settings);
        // Without the AI all along, or a wake of it failed meanwhile (its questions went unanswered).
        bool withoutAi = !hadAi || host is not null && host.Missed != missed;
        // A late-subtitle repair queued before the press (its look passed it by) that its drive, NAS or share let down: the press's
        // file now, held as its own until a re-check queues it again (its blocks go in place with its subtitles).
        if (late && Settings.SubtitleSweep && LetDown(job)) (job.SubtitlesLate, job.Sweep, sweep) = (false, true, true);
        if (job.SubtitlesOnly && job.State != JobState.Done && job.Room is null) // waiting for room: as a conversion does
        {
            // The file itself is fine (converted earlier): only the subtitle work didn't happen. Try again another time.
            Log("  subtitles not completed: " + job.Status);
            // Only the file's own failure is a try: not a stop (an update's restart), its drive or NAS away, the file
            // changed, or the AI away. After three, its subtitles (or their place) would never be tried again.
            if (!sweep && job.Outcome == Outcome.Failed && !(withoutAi && !job.SubtitlesLate) && History.Peek(job.Path) is { } r)
            {
                if (job.SubtitlesLate) r.PlaceAttempts++;
                else r.SubtitleAttempts++;
                History.Save();
            }
            // Its new file, if the NAS dropped while it was copied back: deleted by a re-check once the NAS is back.
            if (job.TempPath is { } t) lock (_leftovers) _leftovers.Add(t);
            // The sweep has no try limit: the file's own failure is its result this time (tried again at the next press).
            // Stopped with the queue (an update's restart), or by "Stop subtitles" with the button pressed again meanwhile (the
            // new press's look passed it by, running), it carries on in the press that's on. Its drive or NAS let it down: the
            // press waits for it, and a re-check queues it again once it's back.
            if (sweep && job.Outcome == Outcome.Failed) Swept(job.Path, complete: false, note: job.Status);
            if (sweep && Settings.SubtitleSweep && (job.State == JobState.Pending || AwaitsItsDrive(job)))
            {
                JobChanged?.Invoke(job);
                return job.State;
            }
            BackToDone(job);
            JobChanged?.Invoke(job);
            if (late && Settings.SubtitleSweep) QueueSweep(new[] { job }); // a late repair stopped or failed: the press takes it
            return JobState.Skipped;
        }
        if (job.State == JobState.Failed && job.Outcome == Outcome.Failed && job.Attempts == 1 && !ct.IsCancellationRequested && await AdviseAsync(job, ct))
        {
            // The AI found a safe fix: once more, straight away.
            job.State = JobState.Working;
            return await ProcessOneAsync(job, enc, ct, finished);
        }
        if (job.State == JobState.Done) job.Finished = DateTime.Now;
        bool recorded = Record(job, (DateTime.UtcNow - started).TotalSeconds, withoutAi);
        if (job.JournalPath is not null)
        {
            if (recorded) SwapJournal.Delete(job.JournalPath); // the history has it now; if not, the next start records it from the journal
            job.JournalPath = null;
        }
        if (recorded) SidecarJournal.Finish(job, Log); // its subtitle files went in: deleted only now
        JobChanged?.Invoke(job);
        StateChanged?.Invoke();

        if (job.State == JobState.Done && Metadata is not null && job.NewPath is not null)
        {
            try { await Metadata.FileChangedAsync(job.Path, job.NewPath, CancellationToken.None); }
            catch (Exception ex) { Log("  could not tell Sonarr/Radarr/Plex: " + ex.Message); }
        }
        var result = job.State;
        if (result != JobState.Done) return result;
        finished?.Invoke(subtitlesJob);
        // The sweep's result for this press; its AI away meanwhile (a wake failed), done again in this sweep once it can answer.
        if (sweep)
        {
            if (!withoutAi || job.SubtitlesComplete) Swept(job.NewPath ?? job.Path, job.SubtitlesComplete, job.SubtitlesNote);
            else if (Settings.SubtitleSweep) QueueSweep(new[] { job });
        }
        else if (!subtitlesJob)
        {
            // A new file converted while its AI couldn't answer (still starting, or a wake failed: the app's own call, once it
            // can wake again, finds this job still running) comes back for its subtitles; any other joins a sweep that's on.
            if (Owed(job, withoutAi)) { if (Advisor is { Available: true }) QueueOwed(new[] { job }); }
            else if (Settings.SubtitleSweep && !job.MayUseAi) QueueSweep(new[] { job });
        }
        else if (late && Settings.SubtitleSweep) QueueSweep(new[] { job }); // its subtitles put in place (no AI), queued before the press
        return result;
    }

    /// <summary>A new file's conversion whose subtitles the AI couldn't make (it couldn't answer): owed them once it can.</summary>
    static bool Owed(Job job, bool withoutAi) => job.MayUseAi && !job.Sweep && withoutAi && !job.SubtitlesComplete;

    internal const string WriteDeniedStatus = "Can't change files in its folder: this PC may read it but not write to it";

    /// <summary>
    /// Why this PC can't change files in the job's folder (null when it can), found in a moment instead of at the swap
    /// hours later.
    /// </summary>
    static string? WriteDenied(Job job) => Library.WriteDenied(Tools.TempFor(job.Path));

    int _writeDeniedShown; // the count the note last showed: dismissed with OK, it comes back only with a new count

    /// <summary>One "needs you" note for every file whose folder can't be changed, counted from the list; gone with the last.</summary>
    void NoteWriteDenied()
    {
        int left = Jobs.Count(j => j.State == JobState.Failed && j.Status == WriteDeniedStatus);
        if (left == _writeDeniedShown) return;
        _writeDeniedShown = left;
        if (left == 0) Dismiss("write");
        else Notify("write", $"{left} file(s) can't be converted: this PC may read their folders but not change them. On a NAS that's its " +
                             "folder permissions (on Unraid, folders Radarr or Sonarr make are often writable only by their own user: Tools > " +
                             "Docker Safe New Perms for the share, and in Radarr/Sonarr Settings > Media Management > Permissions: Set " +
                             "Permissions on, chmod Folder 777). They're converted by themselves once that's fixed.");
    }

    /// <summary>
    /// Without Sonarr/Radarr knowing the title, the AI recognises it from its name and says its original language;
    /// used only when it's sure and the file really has audio in that language.
    /// </summary>
    async Task GuessOriginalLanguageAsync(Job job, CancellationToken ct)
    {
        if (!job.MayUseAi || job.OriginalLanguage is not null || Advisor is not { Available: true } || job.Media is null || !Settings.OriginalAudioOnly) return;
        var langs = job.Media.Audio.Select(a => a.Lang).Distinct().ToList();
        if (langs.Count < 2) return; // nothing to choose between
        var tracks = job.Media.Audio.Select((a, i) => $"{i + 1}. {a.Lang}: {a.Codec} {a.Channels}ch" + (a.Default ? ", default" : "") +
                                                      (a.Dub ? ", marked as a dub" : "") + (a.Title.Length > 0 ? $", titled \"{a.Title}\"" : ""));
        var guess = await Advisor.GuessOriginalLanguageAsync(Path.GetRelativePath(job.Root, job.Path), tracks, ct);
        if (guess is not { Confidence: >= 0.8 } g || !langs.Contains(g.Language)) return;
        // Other tracks get deleted on this guess, so the file has to agree: the guessed language is its main track
        // (first or default, where discs and releases put the original), or every other language is marked a dub.
        var main = job.Media.Audio.FirstOrDefault(a => a.Default) ?? job.Media.Audio[0];
        bool agrees = Languages.Same(main.Lang, g.Language) || Languages.Same(job.Media.Audio[0].Lang, g.Language) ||
                      job.Media.Audio.Where(a => !Languages.Same(a.Lang, g.Language)).All(a => a.Dub);
        if (agrees)
        {
            job.OriginalLanguage = g.Language;
            Log($"  AI: original language {Languages.Name(g.Language)} (confidence {g.Confidence:P0}, matches the file's main track)");
        }
        else Log($"  AI thinks the original language is {Languages.Name(g.Language)}, but the file's main track is {Languages.Name(main.Lang)}: all languages kept");
    }

    /// <summary>After a failure, the AI reads the error and may pick one safe fix to retry with.</summary>
    async Task<bool> AdviseAsync(Job job, CancellationToken ct)
    {
        if (!job.MayUseAi || Advisor is not { Ready: true } || job.Media is null) return false;
        if (job.Status.Contains("already exists") || job.Status.Contains("kept as it is") || job.Status.StartsWith("Choose")) return false;
        var tail = TailOfLog(job, 30);
        var fix = await Advisor.AdviseAsync(job.Status, job.Media, Path.GetFileName(job.Path), tail, ct);
        if (fix is not { Retry: true }) return false;
        switch (fix.Fix)
        {
            case "cpu_decode": job.Tweaks.NoGpuDecode = true; break;
            case "no_crop": job.Tweaks.NoCrop = true; break;
            case "no_fake4k": job.Tweaks.NoFake4K = true; break;
            case "x265": job.Tweaks.ForceX265 = true; break;
            default: return false;
        }
        Log($"  AI: {fix.Explanation} Trying again ({fix.Fix}).");
        Insight?.Invoke(job, fix.Explanation + " Trying again.");
        job.Outcome = null;
        job.Status = "Trying again: " + fix.Explanation;
        return true;
    }

    string TailOfLog(Job job, int lines)
    {
        try
        {
            var all = File.ReadLines(LogPath).Reverse().Take(400).Reverse().ToList();
            int start = all.FindLastIndex(l => l.Contains(Path.GetFileName(job.Path)));
            return string.Join("\n", (start >= 0 ? all.Skip(start) : all).TakeLast(lines));
        }
        catch { return ""; }
    }

    void ShowProgress(Job job, string text, double frac)
    {
        if (job.State != JobState.Working) return;
        job.Status = text;
        Progress?.Invoke(job, text, frac);
    }

    /// <summary>
    /// Its drive or NAS let it down (gone, or reading cut off part way and back by now): not the file's fault.
    /// shortcut: Windows network errors outside ffmpeg (a blip during the swap's rename) still count as failures; add their codes if they show up.
    /// </summary>
    internal static bool DriveFailed(Exception ex, Job job) =>
        ex is NetworkCopyException || !File.Exists(job.Path) || !Directory.Exists(job.Root) ||
        // A local disk filled by another program (a game update) under its new file: done again where there's room.
        ex.Message.Contains("No space left on device", StringComparison.OrdinalIgnoreCase) ||
        ex.Message.Contains("not enough space on the disk", StringComparison.OrdinalIgnoreCase) ||
        // One line per stderr line: joined, "...thread with return code -22 (Invalid argument)" would read as a read error.
        Transcoder.ReadError(ex.Message.Replace(" | ", "\n")) is { } e && !e.Contains("Invalid data found", StringComparison.OrdinalIgnoreCase); // that's damage in the file

    /// <summary>Saves the job's result so the file is never redone (or retried, if it failed) on later scans. False if it couldn't.</summary>
    bool Record(Job job, double seconds, bool withoutAi = false)
    {
        if (job.Outcome is null) return false;
        try
        {
            var prior = History.Peek(job.Path); // read before a new name's record replaces it
            var rec = new FileRecord
            {
                Media = job.Media, Outcome = job.Outcome, Note = job.Status, Quality = job.Quality, Vmaf = job.Vmaf, Crop = job.Crop,
                FullVmaf = job.FullVmaf, LookAgain = job.Outcome != Outcome.Done && job.Tweaks.LookAgain,
                // Converted, a new file no longer is, unless its AI still owes it its subtitles. A failed or skipped one stays new
                // (tried again with its AI), and a repair of a converted file's subtitle place changes nothing of that.
                New = job.Outcome != Outcome.Done || job.SubtitlesOnly && !job.MayUseAi ? prior?.New == true : Owed(job, withoutAi),
                Sidecars = prior?.Sidecars, OsHash = job.OsHash ?? prior?.OsHash,
            };
            var path = job.Path;
            if (job.Outcome == Outcome.Done)
            {
                rec.OriginalSize = job.Media!.Size;
                rec.NewSize = job.NewSize;
                rec.FinishedUtc = job.Finished?.ToUniversalTime();
                rec.OriginalPath = job.Path;
                rec.BackupPath = job.BackupPath;
                rec.Seconds = seconds;
                if (job.SafetyPath is not null && !job.SubtitlesOnly)
                {
                    rec.SafetyPath = job.SafetyPath;
                    rec.SafetyUntilUtc = SafetyNet.Until(DateTime.UtcNow, Settings);
                }
                path = job.NewPath!;
                if (!path.Equals(job.Path, StringComparison.OrdinalIgnoreCase)) History.Remove(job.Path);
                // The new file's own probe, so a rescan knows it's ours and done.
                if (job.NewMedia is not null) rec.Media = job.NewMedia;
                rec.SubtitlesInPlace = job.NewMedia is not null; // the check it passed looks at that
                rec.MissingSubs = job.Plan?.MissingSubtitles is { Count: > 0 } missing ? missing.ToList() : null;
                rec.SubtitlesChecked = job.SubtitlesComplete ? FileRecord.CheckVersion : 0; // else the sweep does it again
                // The subtitle files next to it that went in or were judged: one downloaded again, the same, is only deleted.
                // Only a complete run's: an unsure one's are kept and judged again (a check restored below would arm the delete).
                if (job.SubtitlesComplete && job.Sidecars is { Count: > 0 } used)
                    rec.Sidecars = (rec.Sidecars ?? new()).Concat(used.Select(s => new SidecarSeen(Path.GetFileName(s.Path), s.Hash))).Distinct().ToList();
                if (job.SubtitlesOnly)
                {
                    // Keep what the first conversion recorded (sizes, original, safety net); only the subtitles changed.
                    var before = History.Peek(path);
                    if (before is not null)
                    {
                        rec.OriginalSize = before.OriginalSize;
                        rec.OriginalPath = before.OriginalPath;
                        rec.BackupPath = before.BackupPath;
                        rec.SafetyPath = before.SafetyPath;
                        rec.SafetyUntilUtc = before.SafetyUntilUtc;
                        rec.FinishedUtc = before.FinishedUtc;
                        rec.Seconds = before.Seconds;
                        rec.Quality = before.Quality;
                        rec.Vmaf = before.Vmaf;
                        rec.FullVmaf = before.FullVmaf;
                        // A try only with the AI there to make what's missing; the sweep has no try limit.
                        rec.SubtitleAttempts = before.SubtitleAttempts + (job.Sweep || withoutAi || rec.MissingSubs is null && !AudioUndecided(rec) ? 0 : 1);
                        rec.PlaceAttempts = before.PlaceAttempts;
                        rec.SubtitlesInPlace |= before.SubtitlesInPlace;
                        // Their place put right, or its dubs dropped, keeps its check; the sweep's own result replaces it.
                        if (!job.SubtitlesComplete && !job.Sweep) rec.SubtitlesChecked = before.SubtitlesChecked;
                    }
                    job.SubtitlesOnly = job.SubtitlesLate = job.Sweep = false;
                }
            }
            History.Put(path, rec, job.Outcome == Outcome.Done ? job.SwappedIn : null); // the drive may be gone right after the swap
            History.Save();
            return true;
        }
        catch (Exception ex)
        {
            Log("  could not save history: " + ex.Message);
            return false;
        }
    }

    /// <summary>The Subtitles button: every converted file's subtitles are made, fixed and checked, the AI in spare room only;
    /// files still to convert are converted first. Saved, so it goes on after a restart; ends by itself.</summary>
    public async Task StartSubtitleSweepAsync()
    {
        Settings.SubtitleSweep = true;
        Settings.SubtitleSweepResults = null;
        Settings.Save();
        lock (_swept) _swept.Clear(); // a new press: what wasn't complete last time is tried again
        Interlocked.Increment(ref _press);
        Log("Subtitles: every converted file's subtitles will be made and checked (files still to convert are converted first)");
        CarryOn(); // a held queue may start: its files are converted first
        if (Scanning) return; // the scan's end queues the sweep and runs the queue
        bool held = AutoRunHeld; // a stop still unwinding: CarryOn leaves it
        if (!ScannedOnce) await ScanAsync(); // likewise
        else
        {
            if (Advisor is { Available: true }) QueueOwed(); // the sweep leaves them out: done at once, as the scan's end does
            await QueueSweepAsync();
        }
        if (AutoRunHeld && !held) return; // "Stop now" or "Stop after the current files" while its files were looked at holds
        await RunAsync();
    }

    /// <summary>The button pressed again: waiting sweep files go back to done, running ones stop untouched.</summary>
    public void StopSubtitleSweep()
    {
        Settings.SubtitleSweep = false;
        Settings.SubtitleSweepResults = null;
        Settings.Save();
        Interlocked.Increment(ref _press); // a look at its files still going queues none of them
        Interlocked.Exchange(ref _sweepStop, new CancellationTokenSource()).Cancel(); // as a stop does: no try used
        int n = 0;
        foreach (var j in Jobs.Where(j => j.Sweep && j.State != JobState.Working))
        {
            BackToDone(j);
            j.Status = History.Peek(j.Path)?.Note ?? "";
            JobChanged?.Invoke(j);
            n++;
        }
        Log($"Subtitles stopped{(n > 0 ? $": {n} file(s) left as they are" : "")}");
        StateChanged?.Invoke();
    }

    /// <summary>Queues the converted files the sweep still has to do; how many.</summary>
    public int QueueSweep() => QueueSweep(null);

    /// <summary>For the dashboard: sweep files done and in all, and what the sweep waits for (null: nothing).</summary>
    public (int Done, int Total, string? Waiting) SweepProgress
    {
        get
        {
            if (!Settings.SubtitleSweep) return (0, 0, null);
            int done, left = Jobs.Count(j => j.Sweep && j.State is JobState.Pending or JobState.Working);
            var held = Jobs.Where(AwaitsItsDrive).ToList(); // its NAS, drive or share let them down: it waits for them
            lock (_swept) done = _swept.Count;
            // Stopped: the lane's last wait was cleared at the queue's end, and nothing converts meanwhile.
            var waiting = !Running && AutoRunHeld
                    ? Settings.WatchMode ? "stopped: carries on when a new file arrives, or press Start" : "stopped: press Start to carry on"
                : left > 0 ? _sweepWaiting
                // A file to convert: not a new file's owed subtitles or a late repair (subtitle work, not "the other files").
                : Converting ? "converting the other files first"
                // Nothing else goes on: what it waits for (else its line reads as a press just started, or one done).
                : held.FirstOrDefault() is { } h ? "waiting for " + (h.Room is { } r ? "room on " + Path.GetPathRoot(r.Folder) : h.Root)
                : _foldersAway.FirstOrDefault() is { } f ? "waiting for " + f : null;
            return (done, done + left + held.Count, waiting);
        }
    }

    /// <summary>What a running queue waits for while no file is worked on and none waits to convert: the sweep's lane, for
    /// spare room on the card or the AI (hours, maybe). The tray shows it as waiting, not as a file converting. Else null.</summary>
    public string? WaitingFor
    {
        get
        {
            if (!Running || Converting || Jobs.Any(j => j.State == JobState.Working)) return null;
            var (done, total, wait) = SweepProgress;
            return total > done ? wait : null; // the sweep's files left
        }
    }

    /// <summary>For the dashboard, the tray and Exit: what a running queue with nothing to convert does (its subtitle work, or
    /// what the sweep's lane waits for). Null while it has a file to convert, or doesn't run.</summary>
    public string? SubtitlesState
    {
        get
        {
            if (!Running || Converting) return null;
            if (WaitingFor is { } wait) return "Subtitles: " + wait;
            // Only while subtitle work is there: not the moments after the last conversion (Sonarr, Radarr and Plex told, or
            // the AI's advice on its failure), which stay "Converting".
            return Jobs.Any(j => j.SubtitlesOnly && j.State is JobState.Pending or JobState.Working) ? "Working on subtitles" : null;
        }
    }

    /// <summary>
    /// "AI for new files" switched (the dashboard, the jump list; Settings sets it as it's ticked, so it passes what it
    /// <paramref name="was"/>): saved and logged. Turned on, the new files still owed their subtitles are queued now, as when
    /// the AI can answer again: else they'd wait for the next start, scan or press, days maybe.
    /// </summary>
    public void SetAiForNewFiles(bool on, bool? was = null)
    {
        if ((was ?? Settings.AiForNewFiles) == on) return;
        Settings.AiForNewFiles = on;
        Settings.Save();
        Log(on ? "AI for new files on." : "AI for new files off.");
        if (on && Advisor is { Available: true }) AiCanWake();
        StateChanged?.Invoke();
    }

    /// <summary>The AI can answer now: the new files it owes their subtitles are queued, and so is what a sweep that's on still
    /// has to do; run unless he stopped it.</summary>
    public void AiCanWake() => _ = AiCanWakeAsync();

    internal async Task AiCanWakeAsync()
    {
        int n = QueueOwed() + (Settings.SubtitleSweep && ScannedOnce && !Scanning ? await QueueSweepAsync() : 0);
        if (n > 0 && (Settings.WatchMode || Settings.SubtitleSweep) && !Running && !AutoRunHeld) _ = RunAsync(unattended: true);
    }

    /// <summary>Converted files' rows (with their converted file's path), not queued for their subtitles already. None in
    /// output-folder mode, which leaves the library as it is: a file of ours in it is from another mode, done once he's back in it.</summary>
    List<(Job Row, string Path)> Converted(IEnumerable<Job>? only) => Settings.Handling == OriginalHandling.WriteToOutputFolder ? new() :
        (only ?? Jobs).Where(j => j.State == JobState.Done && !j.SubtitlesOnly).Select(j => (j, j.NewPath ?? j.Path)).ToList();

    /// <summary>Its record, if the converted file is as recorded (else the scan reads it again first) and ours.</summary>
    FileRecord? Current(string path) =>
        History.Peek(path) is { Outcome: Outcome.Done } rec && OursHere(rec) && File.Exists(path) && History.Get(path, new FileInfo(path)) is not null ? rec : null;

    /// <summary>The record's probe is of ours, and of the file at its path (its size). Not output-folder mode's record of a file
    /// it converted, which stays after he leaves that mode: the untouched source's, with its copy's probe. Its job would only
    /// find it changed since the scan, read it again and end, at every press and start.</summary>
    static bool OursHere(FileRecord rec) => rec.Media is { EncodedByUs: true } m && m.Size == rec.Size;

    /// <summary>The sweep's files among <paramref name="only"/> (all rows when null): see <see cref="QueueSweep()"/>.</summary>
    internal int QueueSweep(IEnumerable<Job>? only) => Enqueue(PickSweep(SweepRows(only)), sweep: true);

    /// <summary>The same, its files looked at off the window's thread (a whole library on a NAS: tens of seconds, in which
    /// "Stop subtitles" or a queue's end can come).</summary>
    /// <param name="forScan">The scan's look: a press given meanwhile left its own to it (StartSubtitleSweepAsync).</param>
    async Task<int> QueueSweepAsync(bool forScan = false)
    {
        while (true)
        {
            var rows = SweepRows(null);
            int press = Volatile.Read(ref _press);
            Interlocked.Increment(ref _walks); // the press doesn't end meanwhile (EndSweepIfDone): its files aren't queued yet
            List<(Job Row, string Path, FileRecord Rec)> picked;
            try { picked = await Task.Run(() => PickSweep(rows)); }
            finally { Interlocked.Decrement(ref _walks); }
            if (!Settings.SubtitleSweep) return 0; // stopped meanwhile: none of this press's
            if (press == Volatile.Read(ref _press))
            {
                int n = Enqueue(picked, sweep: true);
                if (n == 0 && !Running) EndSweepIfDone(); // a queue that ended meanwhile left the press's end to this
                return n;
            }
            // Stopped and pressed again meanwhile: the new press looks for itself, or during a scan left that to this one, which
            // looks again (its results start over, so what this look passed by as done in the old press is its again).
            if (!forScan) return 0;
        }
    }

    List<(Job Row, string Path)> SweepRows(IEnumerable<Job>? only)
    {
        lock (_swept) return Converted(only).Where(r => !_swept.ContainsKey(r.Path)).ToList(); // done in this press: the next press
    }

    /// <summary>Our MKVs not checked at this check's version, or with a subtitle file next to them not seen before. One whose
    /// subtitle files were all seen before (Bazarr downloaded one again, the same) only has those deleted.</summary>
    List<(Job Row, string Path, FileRecord Rec)> PickSweep(List<(Job Row, string Path)> rows)
    {
        var picked = new List<(Job, string, FileRecord)>();
        foreach (var (row, path) in rows)
            try
            {
                if (!path.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase) || Current(path) is not { Media.EncodedByUs: true } rec) continue;
                // A new file whose AI still owes its subtitles: QueueOwed's, at once when the AI can answer, not by size in spare room.
                if (Settings.AiForNewFiles && rec is { New: true, SubtitleAttempts: < 3 }) continue;
                if (rec.SubtitlesChecked < FileRecord.CheckVersion) { picked.Add((row, path, rec)); continue; }
                // Only those the workshop takes: a forced one, or one in another language, is never judged, so never "seen".
                var sidecars = FindSidecars(path).Where(c => Subs.Workshop.Takes(c, Settings.SubtitleLanguages)).ToList();
                if (sidecars.Count == 0) continue;
                if (sidecars.All(c => rec.Sidecars?.Any(k => k.Hash == c.Hash) == true)) SidecarJournal.DeleteKnown(path, rec, Log);
                else picked.Add((row, path, rec));
            }
            catch (Exception ex) { Log($"{Path.GetFileName(path)}: not looked at for its subtitles ({ex.Message})"); } // its drive away: the next press
        return picked;
    }

    /// <summary>
    /// New files converted while their AI couldn't answer, with "AI for new files" on: queued for their subtitles now it can,
    /// ahead of the backlog. How many.
    /// </summary>
    internal int QueueOwed(IEnumerable<Job>? only = null)
    {
        if (!Settings.AiForNewFiles) return 0;
        var owed = new List<(Job, string, FileRecord)>();
        foreach (var (row, path) in Converted(only))
            // Given up after three failures of its own (as before): the sweep still does it, with no limit.
            if (History.Peek(path) is { New: true, SubtitleAttempts: < 3 } && Current(path) is { } rec) owed.Add((row, path, rec));
        return Enqueue(owed, sweep: false);
    }

    /// <summary>Converted files back in the queue for their subtitles (nothing is re-encoded); how many.</summary>
    int Enqueue(List<(Job Row, string Path, FileRecord Rec)> picked, bool sweep)
    {
        int n = 0;
        foreach (var (done, path, rec) in picked)
        {
            if (done.State != JobState.Done || done.SubtitlesOnly) continue; // changed while its file was looked at
            // The row now stands for the converted file (it may have a new name), not the original.
            var job = path.Equals(done.Path, StringComparison.OrdinalIgnoreCase) ? done : new Job
            {
                Path = path, Root = done.Root, Finished = done.Finished, NewSize = done.NewSize, Quality = done.Quality, QualityName = done.QualityName,
                Vmaf = done.Vmaf, FullVmaf = done.FullVmaf, OriginalLanguage = done.OriginalLanguage, Content = done.Content,
            };
            if (job != done)
            {
                int i = Jobs.IndexOf(done);
                if (i < 0) continue; // replaced meanwhile: queued already
                Jobs[i] = job;
            }
            (job.SubtitlesOnly, job.SubtitlesLate, job.Sweep, job.Arrived) = (true, false, sweep, !sweep); // a new file's: at once
            job.Media = rec.Media;
            job.OriginalSize = rec.OriginalSize;
            job.State = JobState.Pending;
            job.Status = "Waiting for its subtitles";
            job.Attempts = 0;
            job.DriveFailures = 0; // its conversion's are over: a press's file gets three tries of its own
            n++;
        }
        if (n > 0)
        {
            Log(sweep ? $"Subtitles: {n} converted file(s) queued" : $"AI ready: {n} new file(s) will get their subtitles");
            ListReset?.Invoke();
            StateChanged?.Invoke();
        }
        return n;
    }

    /// <summary>A sweep file's result for this press (not queued again until the next); not complete, he's told.</summary>
    void Swept(string path, bool complete, string? note)
    {
        note ??= "its subtitles aren't complete";
        lock (_swept) _swept[path] = complete ? null : note;
        SaveSwept();
        if (complete) Dismiss("sweep:" + path);
        else NotComplete(path, note);
    }

    void NotComplete(string path, string note) =>
        Notify("sweep:" + path, $"{Path.GetFileName(path)}: {note}; tried again at the next subtitle sweep");

    const string SkippedByYou = "skipped by you";

    /// <summary>The press's results kept with its flag: a restart (an update, a crash) doesn't do them again in the same press.</summary>
    void SaveSwept()
    {
        if (!Settings.SubtitleSweep) return; // over or stopped: nothing carries on
        lock (_swept) Settings.SubtitleSweepResults = new(_swept); // a copy: never changed while it's saved
        Settings.Save();
    }

    /// <summary>A sweep file its drive or NAS let down, or waiting for room on its share: its press waits for it, and a
    /// re-check queues it again once it can.</summary>
    static bool AwaitsItsDrive(Job j) => j.Sweep && LetDown(j);

    /// <summary>Failed for its drive or NAS (away at its turn, its copy cut off), or waiting for room on its share.</summary>
    static bool LetDown(Job j) => j is { State: JobState.Failed, Outcome: null } &&
        (j.Room is not null || j.Status == "File no longer exists" || j.Status.StartsWith("Not reachable: ", StringComparison.Ordinal));

    /// <summary>A converted file's subtitle job ends: its row is the converted file again.</summary>
    static void BackToDone(Job j) =>
        (j.State, j.Outcome, j.SubtitlesOnly, j.SubtitlesLate, j.Sweep, j.Room) = (JobState.Done, Outcome.Done, false, false, false, null);

    /// <summary>
    /// The sweep's end: it's on, the library read, and no file is left to convert or to sweep. One line says how it went, and
    /// the AI sleeps.
    /// </summary>
    void EndSweepIfDone()
    {
        // Nor while a library folder is away, or files arrive (one back, say): their files aren't listed yet.
        if (!Settings.SubtitleSweep || Scanning || !ScannedOnce || _walks > 0 || _foldersAway.Count > 0 || _arrivals.Count > 0 ||
            Jobs.Any(j => j.State is JobState.Pending or JobState.Working || AwaitsItsDrive(j))) return;
        Settings.SubtitleSweep = false;
        Settings.SubtitleSweepResults = null;
        Settings.Save();
        // The rest (a job that ended outside its own catches): the next press, not a re-check reviving it once the sweep is over.
        foreach (var j in Jobs.Where(j => j.Sweep).ToList())
        {
            BackToDone(j);
            j.Status = History.Peek(j.Path)?.Note ?? "";
            JobChanged?.Invoke(j);
        }
        List<string?> results;
        lock (_swept) results = _swept.Values.ToList();
        var notDone = results.OfType<string>().GroupBy(n => n).OrderByDescending(g => g.Count()).ToList();
        int kept = Jobs.Count(j => j is { State: JobState.Failed, Outcome: Outcome.Failed });
        Log($"Subtitles finished: {results.Count(r => r is null)} file(s) complete" +
            (notDone.Count > 0 ? $", {notDone.Sum(g => g.Count())} not ({string.Join("; ", notDone.Take(3).Select(g => $"{g.Count()}: {g.Key}"))}" +
                                 (notDone.Count > 3 ? "; …" : "") + "), tried again at the next press" : "") +
            (kept > 0 ? $"; {kept} file(s) kept as they are weren't swept" : ""));
        try { (_aiHost ?? SubtitleTools?.Invoke().Ai?.Host)?.SleepNow(); } catch { }
        StateChanged?.Invoke();
    }

    /// <summary>What the sweep's workers wait for (null: one may take a file now): the AI awake for it, or spare room on the card.</summary>
    string? SweepWaitsFor()
    {
        if (SweepRoom is { } room) return room() ? null : "waiting for spare room on the card";
        if (Advisor is not { Available: true }) return "waiting for the AI";
        try { _aiHost ??= SubtitleTools?.Invoke().Ai?.Host; } catch { } // learned once: the app's factory makes new tools each call
        // Awake only for the chat, or about to step aside for a file's tool, it won't answer a sweep's file: none is copied to wait.
        return _aiHost is not { } host || host.SpareRoomNow ? null : "waiting for spare room on the card";
    }

    /// <summary>The backlog's AI: only the look at a file it saw damage in (as a conversion with the AI has it).</summary>
    sealed class LookOnly(IAdvisor ai) : IAdvisor
    {
        public bool Ready => false; // no tune, no first look
        public Task<ContentTune?> TuneAsync(IReadOnlyList<byte[]> frames, MediaInfo m, CancellationToken ct) => Task.FromResult<ContentTune?>(null);
        public Task<VisualVerdict?> VisualCheckAsync(IReadOnlyList<byte[]> pairs, CancellationToken ct) => Task.FromResult<VisualVerdict?>(null);
        public Task<VisualVerdict?> LookAgainAsync(IReadOnlyList<byte[]> pairs, CancellationToken ct) => ai.LookAgainAsync(pairs, ct);
        public Task<FailureFix?> AdviseAsync(string error, MediaInfo m, string file, string logTail, CancellationToken ct) => Task.FromResult<FailureFix?>(null);
        public Task<(string Language, double Confidence)?> GuessOriginalLanguageAsync(string file, IEnumerable<string> audioTracks, CancellationToken ct) =>
            Task.FromResult<(string, double)?>(null);
    }

    /// <summary>Several audio languages left in a converted file: its original language wasn't known then.</summary>
    bool AudioUndecided(FileRecord rec) => Settings.OriginalAudioOnly && rec.Media is { } m &&
        m.Audio.Select(a => Languages.Normalize(a.Lang)).Where(l => l != Languages.Undetermined).Distinct().Count() > 1;

    /// <summary>Freezes the running jobs at once, their tools too, and starts nothing new; Resume carries on right there.</summary>
    public void Pause()
    {
        if (!Running || Paused) return;
        _pause.Pause();
        Log("Paused.");
        SetStatus("Paused.");
    }

    public void Resume()
    {
        if (!Paused) return;
        _pause.Resume();
        Log("Resumed.");
        SetStatus("Encoding…");
    }

    /// <summary>
    /// Without watch mode (whose tick tries again), the next try of an encoder test that failed or hung. A try due while the
    /// library is read again (its list is empty until the end), or backups are deleted or reverted (Busy), waits for that to
    /// end; a revert holds the queue (its originals aren't converted again by themselves).
    /// </summary>
    void RetryEncoder()
    {
        // One try waits already (his Start's, or watch mode's turned off): arming again would add a second chain of tries.
        if (Interlocked.Exchange(ref _retryArmed, 1) == 1) return;
        _ = Task.Delay(EncoderRetry).ContinueWith(_ => Post(() =>
        {
            Volatile.Write(ref _retryArmed, 0);
            if (_disposed || Settings.WatchMode) return;
            if (Scanning || Busy) RetryEncoder();
            else _ = RunAsync(unattended: true); // a stop or a revert (AutoRunHeld) or an empty list ends it there
        }));
    }

    public void RequestStopAfterCurrent()
    {
        Hold(); // also between watch mode's tries of a failing encoder test: it stays stopped
        if (Running)
        {
            Resume(); // the current files have to run to finish
            StopAfterCurrent = true;
        }
        StateChanged?.Invoke();
    }

    /// <summary>
    /// Start: an earlier stop is called off ("stop after the current files" while it runs, or a stop given while nothing
    /// ran, e.g. during the start-up scan), and the queue carries on. Given while the library is read ("Scan if needed,
    /// then convert"), the scan's end runs the queue, with or without watch mode.
    /// </summary>
    public void CarryOn()
    {
        if (Running && !StopAfterCurrent) return;
        StopAfterCurrent = AutoRunHeld = false;
        _startAfterScan |= Scanning;
        StateChanged?.Invoke();
    }

    public void StopNow()
    {
        Hold();
        if (Running) _cts?.Cancel();
        else StateChanged?.Invoke();
    }

    /// <summary>Stopped: nothing starts by itself, and a crash's carry-on is called off (no queue's end would clear it).</summary>
    void Hold()
    {
        AutoRunHeld = true;
        if (Running || !Settings.QueueWasRunning) return;
        Settings.QueueWasRunning = false;
        Settings.Save();
    }

    /// <summary>
    /// Stop for a quit: <paramref name="quit"/> runs once nothing runs any more, at once if nothing does now (the queue may
    /// have ended while he was asked, and then no queue's end comes).
    /// </summary>
    public void StopThen(Action quit)
    {
        int once = 0;
        void Quit() { if (Interlocked.Exchange(ref once, 1) == 0) quit(); }
        QueueEnded += (_, _, _) => Quit();
        StopNow();
        if (!Running && !Busy) Quit();
    }

    public void Skip(IEnumerable<Job> jobs)
    {
        bool swept = false;
        foreach (var j in jobs.Where(j => j.State is JobState.Pending or JobState.Failed))
        {
            // A converted file's subtitles: dropped back to done, its record as it is (not "skipped" over the converted file).
            if (j.SubtitlesOnly)
            {
                if (j.Sweep)
                {
                    lock (_swept) _swept[j.Path] = SkippedByYou; // not queued again in this press
                    swept = true;
                }
                BackToDone(j);
                j.Status = History.Peek(j.Path)?.Note ?? "";
                JobChanged?.Invoke(j);
                continue;
            }
            j.State = JobState.Skipped;
            j.Outcome = Outcome.UserSkipped;
            j.Status = "Skipped by you";
            Record(j, 0);
            JobChanged?.Invoke(j);
        }
        if (swept)
        {
            SaveSwept(); // once, however many: a restart doesn't undo his skips
            if (!Running) EndSweepIfDone(); // the files a press still waited for (their drive away), skipped
        }
        StateChanged?.Invoke();
    }

    public void Retry(IEnumerable<Job> jobs)
    {
        foreach (var j in jobs.Where(j => j.Outcome is Outcome.Failed or Outcome.NotWorthIt or Outcome.UserSkipped))
        {
            if (j.Media is null || !File.Exists(j.Path)) continue;
            j.DriveFailures = 0; // he checked the drive: three new tries
            try { if (j.TempPath is { } temp) File.Delete(temp); } catch { } // a cut-off try's new file
            bool isNew = History.Peek(j.Path)?.New == true; // a new file's tries keep its AI
            // Decided on its stored record: one of ours that can't be redone is recorded there as converted, at its own size.
            Classify(j, History.Put(j.Path, new FileRecord { Media = j.Media, LookAgain = j.Tweaks.LookAgain, New = isNew }), Settings);
            JobChanged?.Invoke(j);
        }
        History.Save();
        StateChanged?.Invoke();
    }

    // ---------- revert and backups (backup mode) ----------

    public Task<Revert.Plan> PrepareRevertAsync(bool forDelete)
    {
        var s = Settings.Clone();
        return Task.Run(() => Revert.Prepare(History, s, forDelete));
    }

    /// <summary>Puts every original in the plan back. The list is cleared (scan to rebuild it).</summary>
    public async Task<(int Done, int Failed)> RevertAsync(Revert.Plan plan, Action<int, int, string>? progress = null)
    {
        if (Running || Scanning || Busy) return (0, 0);
        Busy = true;
        Hold(); // its originals aren't converted again by themselves: an encoder test's next try, or a crash's carry-on, ends here
        StateChanged?.Invoke();
        int done = 0, failed = 0;
        try
        {
            if (Settings.WatchMode) await SetWatchingAsync(false);
            var backupRoot = Settings.BackupFolder;
            Log($"Revert: {plan.Items.Count} files");
            foreach (var x in plan.Skipped) Log("  left alone: " + x);
            for (int i = 0; i < plan.Items.Count; i++)
            {
                var item = plan.Items[i];
                progress?.Invoke(i, plan.Items.Count, Path.GetFileName(item.Original));
                try
                {
                    await Task.Run(() => Revert.Run(item, backupRoot));
                    History.Remove(item.Converted);
                    // Back where it was, not a new file: without a record the next read would give its conversion the AI. Read anew then.
                    try { History.Put(item.Original, new FileRecord { New = false }); } catch (IOException) { } // its drive gone meanwhile
                    done++;
                    Log($"  restored {item.Original}");
                }
                catch (Exception ex)
                {
                    failed++;
                    Log($"  could not revert {Path.GetFileName(item.Converted)}: {ex.Message} (converted file kept)");
                }
            }
            History.Save();
            Jobs.Clear();
            ScannedOnce = false;
            ListReset?.Invoke();
        }
        finally
        {
            Busy = false;
            StateChanged?.Invoke();
        }
        return (done, failed);
    }

    public async Task<(int Done, int Failed, long Freed)> DeleteBackupsAsync(Revert.Plan plan, Action<int, int, string>? progress = null)
    {
        if (Running || Scanning || Busy) return (0, 0, 0);
        Busy = true;
        StateChanged?.Invoke();
        int done = 0, failed = 0;
        long freed = 0;
        try
        {
            var backupRoot = Settings.BackupFolder;
            Log($"Delete backups: {plan.Items.Count} files, {Tools.Size(plan.Items.Sum(i => i.OriginalSize))}");
            foreach (var x in plan.Skipped) Log("  left alone: " + x);
            for (int i = 0; i < plan.Items.Count; i++)
            {
                var item = plan.Items[i];
                progress?.Invoke(i, plan.Items.Count, Path.GetFileName(item.Backup));
                try
                {
                    await Task.Run(() => Revert.DeleteBackup(item, backupRoot));
                    done++;
                    freed += item.OriginalSize;
                    Log($"  deleted {item.Backup}");
                }
                catch (Exception ex)
                {
                    failed++;
                    Log($"  could not delete {item.Backup}: {ex.Message}");
                }
            }
        }
        finally
        {
            Busy = false;
            StateChanged?.Invoke();
        }
        return (done, failed, freed);
    }

    // ---------- numbers for the dashboard ----------

    public sealed record Totals(int Files, int Pending, long PendingBytes, int Done, long Saved, long PredictedSaving, TimeSpan? TimeLeft);

    public Totals GetTotals()
    {
        var pending = Jobs.Where(j => j.State is JobState.Pending or JobState.Working && !j.SubtitlesOnly).ToList(); // files to convert
        long pendingBytes = pending.Sum(j => j.Media?.Size ?? 0);
        var (done, saved) = History.Savings();
        var finished = History.Done().Select(d => d.Record).Where(r => r.OriginalSize > 0 && r.NewSize > 0).ToList();
        double ratio = finished.Count > 0 ? finished.Sum(r => (double)r.NewSize!.Value) / finished.Sum(r => (double)r.OriginalSize!.Value) : 0.6;
        var timed = finished.Where(r => r.Seconds > 0).OrderByDescending(r => r.FinishedUtc).Take(30).ToList();
        TimeSpan? left = null;
        if (timed.Count > 0 && pendingBytes > 0)
        {
            double bytesPerSecond = timed.Sum(r => (double)r.OriginalSize!.Value) / timed.Sum(r => r.Seconds!.Value);
            left = TimeSpan.FromSeconds(pendingBytes / bytesPerSecond / Workers(ActiveEncoder ?? EncoderKind.X265));
        }
        return new Totals(Jobs.Count, pending.Count, pendingBytes, done, saved, (long)(pendingBytes * (1 - Math.Min(1, ratio))), left);
    }

    /// <summary>Space saved per day (local dates), oldest first, for the savings graph.</summary>
    public List<(DateTime Day, long Saved)> SavingsByDay(int days = 30)
    {
        var from = DateTime.Today.AddDays(1 - days);
        var byDay = History.Done().Select(d => d.Record)
            .Where(r => r.FinishedUtc is not null && r.OriginalSize is not null && r.NewSize is not null)
            .GroupBy(r => r.FinishedUtc!.Value.ToLocalTime().Date)
            .ToDictionary(g => g.Key, g => g.Sum(r => r.OriginalSize!.Value - r.NewSize!.Value));
        return Enumerable.Range(0, days).Select(i => from.AddDays(i)).Select(d => (d, byDay.GetValueOrDefault(d))).ToList();
    }

    public void Dispose()
    {
        _disposed = true;
        StopWatching();
        _cts?.Cancel();
    }
}
