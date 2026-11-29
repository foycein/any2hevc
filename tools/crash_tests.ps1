param(
    [Parameter(Mandatory)] [ValidateSet('encode', 'copyback', 'swap', 'swap-aside', 'pull', 'close', 'sidecar')] [string]$Test,
    [string]$Exe = "", # default: ..\publish\any2hevc.exe
    [string]$Root = "C:\any2hevc-test",
    [string]$Bin = "", # default: ..\ffmpeg
    # A settings.json from a test run that was set up once (AI model downloaded, encoder, watch mode on).
    [string]$Settings = (Join-Path $Root "data4\settings.json"),
    # The library as a network share (\\localhost\C$\...), like his NAS: its files are worked on from local copies.
    [switch]$Unc
)
# Crash tests of the published exe on a copy of the generated test clips (never his library). $Root\pristine holds
# the clips as tools\make_test_clips.py made them; each test copies them to "$Root\crash library" and starts from there:
#   encode      kill the app while ffmpeg writes the converted file (with -Unc: on the local disk)
#   copyback    freeze + kill the app the moment a converted file is written into the library (with -Unc: the copy back)
#   swap        freeze + kill the app the moment it writes a swap journal (before any move)
#   swap-aside  freeze + kill the app the moment an original lands in the safety net (between the two moves)
#   pull        take a file's folder out of the library while its quality search runs
#   close       after the backlog (converted with no AI), press Subtitles and quit the app (Stop now, then Exit) while
#               speech-to-text runs: ffmpeg, whisper and the AI must all go
#   sidecar     after the backlog, press Subtitles; freeze + kill the app the moment it writes the journal of the subtitle
#               files next to a video (Bazarr's, about to be deleted)
# Then start it again, let it finish (and the Subtitles press, if it was still on), and check: nothing lost or doubled,
# no temp files or local copies, no journals left, and a subtitle file next to a video is gone only if its video now
# carries that language's subtitles.
$ErrorActionPreference = 'Stop'
# Windows PowerShell 5.1 has no $PSScriptRoot yet in parameter defaults.
if (-not $Exe) { $Exe = Join-Path $PSScriptRoot "..\publish\any2hevc.exe" }
if (-not $Bin) { $Bin = Join-Path $PSScriptRoot "..\ffmpeg" }
$Exe = [IO.Path]::GetFullPath($Exe) # compared with running processes' paths
Add-Type -TypeDefinition @'
using System; using System.IO; using System.Runtime.InteropServices;
public static class Trap {
    [DllImport("ntdll.dll")] static extern int NtSuspendProcess(IntPtr h);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    static FileSystemWatcher _w;
    public static volatile string Hit;
    static void Trip(int pid, string what) {
        if (Hit != null) return;
        var h = OpenProcess(0x0800, false, pid); NtSuspendProcess(h); CloseHandle(h); // PROCESS_SUSPEND_RESUME
        Hit = what;
    }
    // A second test in the same PowerShell session gets this same type: the last test's watcher and hit go first.
    static void Reset() { if (_w != null) _w.Dispose(); _w = null; Hit = null; }
    public static void OnJournal(int pid, string folder) {
        Reset();
        Directory.CreateDirectory(folder);
        _w = new FileSystemWatcher(folder, "*.json");
        _w.Created += (s, e) => Trip(pid, "journal created: " + e.Name);
        _w.EnableRaisingEvents = true;
    }
    public static void OnTemp(int pid, string lib) {
        Reset();
        // Written to, not just made: every job starts by making and dropping an empty file under such a name (can its
        // folder be changed?), which never gets data.
        _w = new FileSystemWatcher(lib, "*any2hevc-tmp*") { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.Size | NotifyFilters.LastWrite };
        _w.Changed += (s, e) => Trip(pid, "converted file being written: " + e.FullPath);
        _w.EnableRaisingEvents = true;
    }
    public static void OnAside(int pid, string lib) {
        Reset();
        _w = new FileSystemWatcher(lib) { IncludeSubdirectories = true, InternalBufferSize = 65536 };
        FileSystemEventHandler h = (s, e) => {
            if (e.FullPath.IndexOf(".any2hevc-safety", StringComparison.OrdinalIgnoreCase) >= 0 && File.Exists(e.FullPath) && !e.FullPath.EndsWith(".plexignore"))
                Trip(pid, "original set aside: " + e.FullPath);
        };
        _w.Created += h; _w.Renamed += (s, e) => h(s, e);
        _w.EnableRaisingEvents = true;
    }
}
'@
$lib = Join-Path $Root "crash library"; $data = Join-Path $Root "crash-data"; $pulled = Join-Path $Root "pulled"
$out = Join-Path $Root "crash-$Test.txt"; Remove-Item $out -ErrorAction SilentlyContinue
$probe = Join-Path $Bin "ffprobe.exe"
function Say($s) { $l = "{0:HH:mm:ss.fff} {1}" -f (Get-Date), $s; Write-Host $l; Add-Content -Encoding utf8 $out $l } # Write-Host: not a function's return value

function Reset-Lib {
    robocopy (Join-Path $Root "pristine") $lib /MIR /NFL /NDL /NJH /NJS /NP | Out-Null
    foreach ($d in $data, $pulled) { if (Test-Path $d) { Remove-Item $d -Recurse -Force } }
    New-Item -ItemType Directory $data | Out-Null
    $s = Get-Content $Settings -Raw | ConvertFrom-Json
    $s.Folders = @(if ($Unc) { "\\localhost\" + $lib.Substring(0, 1) + "$" + $lib.Substring(2) } else { $lib })
    $s.SafetyNetUsed = 0; $s.QueueWasRunning = $false
    [IO.File]::WriteAllText((Join-Path $data "settings.json"), ($s | ConvertTo-Json -Depth 5), (New-Object Text.UTF8Encoding $false))
}
# Files of jobs' local copies, on every disk.
function Staged { @(Get-PSDrive -PSProvider FileSystem | ForEach-Object { Join-Path $_.Root ".any2hevc-copies" } | Where-Object { Test-Path $_ } |
    ForEach-Object { Get-ChildItem -LiteralPath $_ -Recurse -File -Force -ErrorAction SilentlyContinue }) }
function Start-App { $env:ANY2HEVC_DATA = $data; $p = Start-Process $Exe -WindowStyle Minimized -PassThru; Say "app started, pid $($p.Id)"; $p }
function Get-Kids($id) { @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$id" | ForEach-Object { [pscustomobject]@{ Id = $_.ProcessId; Name = $_.Name } }) }
# No children: $kids is $null, which Where-Object still runs once for.
function Left($kids) { $l = @($kids | Where-Object { $_ -and (Get-Process -Id $_.Id -ErrorAction SilentlyContinue) }); if ($l) { ($l | ForEach-Object Name) -join ', ' } else { 'none' } }
function Log-Lines { if (Test-Path "$data\log.txt") { @(Get-Content "$data\log.txt" -Encoding utf8) } else { @() } }
function Wait-Until([scriptblock]$cond, [int]$sec, [string]$what) {
    $t = [Diagnostics.Stopwatch]::StartNew()
    while ($t.Elapsed.TotalSeconds -lt $sec) { if (& $cond) { return $true }; Start-Sleep -Milliseconds 100 }
    Say "TIMEOUT waiting for: $what"; $false
}
function Snapshot($label) {
    Say "--- $label"
    Get-ChildItem -LiteralPath $lib -Recurse -File -Force | Sort-Object FullName | ForEach-Object { Say ("    {0}  {1:N1} MB" -f $_.FullName.Substring($lib.Length + 1), ($_.Length / 1MB)) }
    if (Test-Path $pulled) { Get-ChildItem -LiteralPath $pulled -Recurse -File -Force | ForEach-Object { Say "    (pulled away) $($_.FullName.Substring($pulled.Length + 1))" } }
    if (Test-Path "$data\swaps") {
        Get-ChildItem "$data\swaps" -Recurse -File | ForEach-Object {
            $text = try { ([IO.File]::ReadAllText($_.FullName)) -replace '\s+', ' ' } catch { "(can't read it yet: $($_.Exception.InnerException.Message))" } # the frozen app may hold it open
            Say "    journal $($_.Name) ($($_.Length) bytes): $text"
        }
    }
}
function Stop-Gracefully($p) {
    # As he would: Stop now (the current files keep their originals), then Exit. Exit alone asks first while converting.
    $env:ANY2HEVC_DATA = $data
    $kids = Get-Kids $p.Id
    $stops = ((Log-Lines) -match 'Stopped').Count
    Start-Process $Exe -ArgumentList "--stop-now" -Wait
    $null = Wait-Until { ((Log-Lines) -match 'Stopped').Count -gt $stops -or ((Log-Lines)[-1] -match 'Queue finished|Watching') } 30 "the queue to stop"
    Start-Sleep 2
    Start-Process $Exe -ArgumentList "--exit" -Wait
    if (-not $p.WaitForExit(120000)) { Say "app did not exit within 2 min"; return }
    Start-Sleep 2
    $left = @($kids | Where-Object { $_ -and (Get-Process -Id $_.Id -ErrorAction SilentlyContinue) })
    Say "app exited (code $($p.ExitCode)); its child processes before: $(($kids | ForEach-Object Name) -join ', '); still running: $(if ($left) { ($left | ForEach-Object Name) -join ', ' } else { 'none' })"
}
function Wait-Finished($p, [int]$sec = 1500) {
    # Done when this start's queue has finished (the log lines before it are the first start's) and no converted file is being written.
    $before = ((Log-Lines) -match 'Queue finished').Count
    $null = Wait-Until {
        $tmp = @(Get-ChildItem -LiteralPath $lib -Recurse -File -Force -Filter "*any2hevc-tmp*" -ErrorAction SilentlyContinue)
        $p.HasExited -or ($tmp.Count -eq 0 -and ((Log-Lines) -match 'Queue finished').Count -gt $before)
    } $sec "the queue to finish"
}
function Press-Subtitles { $env:ANY2HEVC_DATA = $data; Start-Process $Exe -ArgumentList "--subtitles" -Wait; Say "pressed Subtitles" }
function Sweep-On { try { [bool]((Get-Content (Join-Path $data "settings.json") -Raw | ConvertFrom-Json).SubtitleSweep) } catch { $false } }
function Check-End {
    Say "=== checks"
    $files = @(Get-ChildItem -LiteralPath $lib -Recurse -File -Force | Where-Object { $_.FullName -notmatch '\\\.any2hevc-safety\\' })
    $videos = @($files | Where-Object { $_.Extension -in '.mkv', '.mp4', '.avi', '.ts', '.m2ts' })
    $tmp = @(Get-ChildItem -LiteralPath $Root -Recurse -File -Force -Filter "*any2hevc-tmp*" -ErrorAction SilentlyContinue)
    $dupes = @($videos | Group-Object { Join-Path $_.DirectoryName $_.BaseName } | Where-Object Count -gt 1)
    $notOurs = @($videos | Where-Object { -not ((& $probe -v error -show_entries format_tags -of json -- $_.FullName | ConvertFrom-Json).format.tags.ANY2HEVC) })
    $journals = @(Get-ChildItem "$data\swaps" -Recurse -File -ErrorAction SilentlyContinue)
    $safety = @(Get-ChildItem -LiteralPath (Join-Path $lib ".any2hevc-safety") -Recurse -File -Force -ErrorAction SilentlyContinue | Where-Object Name -ne ".plexignore")
    $disc = (Get-FileHash -LiteralPath (Join-Path $lib "Movies\Disc Rip (2005)\VIDEO_TS\VTS_01_1.VOB")).Hash -eq (Get-FileHash -LiteralPath (Join-Path $Root "pristine\Movies\Disc Rip (2005)\VIDEO_TS\VTS_01_1.VOB")).Hash
    # Every video of the clips but the release's sample (deleted as a download leftover).
    $want = @(Get-ChildItem -LiteralPath (Join-Path $Root "pristine") -Recurse -File | Where-Object { $_.Extension -in '.mkv', '.mp4', '.avi', '.ts', '.m2ts' -and $_.FullName -notmatch '\\Sample\\' }).Count
    Say "converted videos in the library: $($videos.Count) (expected $want): $(($videos | ForEach-Object Name) -join ', ')"
    Say "not converted by us: $(if ($notOurs) { ($notOurs | ForEach-Object Name) -join ', ' } else { 'none' })"
    Say "same file twice (original and converted side by side): $(if ($dupes) { ($dupes | ForEach-Object Name) -join ', ' } else { 'none' })"
    Say "temp files anywhere under ${Root}: $(if ($tmp) { ($tmp | ForEach-Object FullName) -join ', ' } else { 'none' })"
    Say "swap journals left: $($journals.Count)"
    Say "originals kept in the safety net: $($safety.Count) (expected $want)"
    # A subtitle file next to a video may go only once its video carries a text track of that language.
    $lostSubs = @()
    foreach ($side in @(Get-ChildItem -LiteralPath (Join-Path $Root "pristine") -Recurse -File -Include *.srt, *.ass, *.ssa, *.vtt)) {
        $rel = $side.FullName.Substring((Join-Path $Root "pristine").Length + 1)
        if (Test-Path -LiteralPath (Join-Path $lib $rel)) { Say "subtitle file next to its video, still there: $rel"; continue }
        $lang = if ($side.BaseName -match '\.(ar|ara|arabic)$') { 'ara' } elseif ($side.BaseName -match '\.(en|eng|english)$') { 'eng' } else { '?' }
        $video = @($videos | Where-Object { $side.BaseName -like ($_.BaseName + '.*') } | Select-Object -First 1)
        $has = $video -and @((& $probe -v error -show_entries "stream=codec_name:stream_tags=language" -select_streams s -of json -- $video[0].FullName | ConvertFrom-Json).streams |
            Where-Object { $_.tags.language -eq $lang -and $_.codec_name -in 'subrip', 'ass', 'ssa', 'webvtt', 'mov_text' }).Count -gt 0
        Say "subtitle file next to its video, deleted: $rel; its video has a text track in '$lang': $has"
        if (-not $has -and $lang -ne '?') { $lostSubs += $rel } # another episode's file goes too, once its video's own track is in
    }
    Say "DVD folder untouched: $disc"
    $staged = Staged
    Say "local copies left on any disk: $(if ($staged) { ($staged | ForEach-Object FullName) -join ', ' } else { 'none' })"
    # The app's own work folders on the system disk (Staging.TempRoot: %TEMP%\any2hevc\<first 8 hex of SHA-256 of the data folder>).
    $hash = [BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash([Text.Encoding]::UTF8.GetBytes($data.ToUpperInvariant()))) -replace '-', ''
    $workRoot = Join-Path ([IO.Path]::GetTempPath()) ("any2hevc\" + $hash.Substring(0, 8))
    $work = @(Get-ChildItem -LiteralPath $workRoot -Force -ErrorAction SilentlyContinue)
    Say "work folders left in ${workRoot}: $(if ($work) { ($work | ForEach-Object Name) -join ', ' } else { 'none' })"
    $ok = $videos.Count -eq $want -and -not $notOurs -and -not $dupes -and -not $tmp -and $journals.Count -eq 0 -and $safety.Count -eq $want -and $disc -and -not $staged -and -not $work -and -not $lostSubs
    Say "RESULT ${Test}: $(if ($ok) { 'PASS' } else { 'FAIL' })"
}

Get-Process any2hevc -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $Exe } | ForEach-Object { Say "an earlier test copy is still running (pid $($_.Id)): stopping it"; $_ | Stop-Process -Force }
Reset-Lib
$p = Start-App
switch ($Test) {
    'encode' {
        $null = Wait-Until { @($(if ($Unc) { Staged | Where-Object Name -like 'new.any2hevc-tmp*' } else { Get-ChildItem -LiteralPath $lib -Recurse -File -Force -Filter "*any2hevc-tmp*" -ErrorAction SilentlyContinue }) |
            Where-Object Length -gt 3MB).Count -gt 0 } 900 "a converted file being written"
        Snapshot "while encoding"
        Staged | ForEach-Object { Say ("    (local copy) {0}  {1:N1} MB" -f $_.FullName, ($_.Length / 1MB)) }
        $kids = Get-Kids $p.Id
        Stop-Process -Id $p.Id -Force
        Say "killed the app; its child processes were: $(($kids | ForEach-Object { "$($_.Name) $($_.Id)" }) -join ', ')"
        Start-Sleep 2; Say "of those, still running after the kill: $(Left $kids)"
    }
    { $_ -in 'copyback', 'swap', 'swap-aside' } {
        switch ($Test) { 'swap' { [Trap]::OnJournal($p.Id, (Join-Path $data "swaps")) } 'copyback' { [Trap]::OnTemp($p.Id, $lib) } default { [Trap]::OnAside($p.Id, $lib) } }
        $null = Wait-Until { [Trap]::Hit -ne $null } 1200 "the swap moment"
        Say "froze the app at: $([Trap]::Hit)"
        Snapshot "frozen mid-swap"
        $kids = Get-Kids $p.Id
        Stop-Process -Id $p.Id -Force
        Say "killed the frozen app; its child processes were: $(($kids | ForEach-Object { "$($_.Name) $($_.Id)" }) -join ', ')"
        Start-Sleep 2; Say "of those, still running after the kill: $(Left $kids)"
    }
    'pull' {
        $folder = Join-Path $lib "Movies\Bright Lights (2021)"
        $null = Wait-Until { ((Log-Lines) -match 'Bright Lights \(2021\)\.mkv: hevc').Count -gt 0 } 900 "the Bright Lights job to start"
        $null = Wait-Until { ((Log-Lines) -match '^\S+ \S+\s+CQ \d+: VMAF').Count -gt 0 } 600 "its quality search"
        New-Item -ItemType Directory $pulled -Force | Out-Null
        $moved = Wait-Until { try { Move-Item -LiteralPath $folder -Destination $pulled -ErrorAction Stop; $true } catch { $false } } 300 "the folder to be free to move"
        Say "took the folder out of the library: $moved"
        Snapshot "folder pulled away"
        $null = Wait-Until { $p.HasExited -or ((Log-Lines) -match 'Queue finished|Stopped').Count -gt 0 } 1500 "the queue to end without it"
        Say "app still running after losing the folder: $(-not $p.HasExited)"
        (Log-Lines) | Where-Object { $_ -match 'Bright Lights' } | Select-Object -Last 6 | ForEach-Object { Say "    log: $_" }
        Move-Item -LiteralPath (Join-Path $pulled "Bright Lights (2021)") -Destination (Join-Path $lib "Movies")
        Say "put the folder back"
        Stop-Gracefully $p
    }
    'sidecar' {
        Wait-Finished $p
        [Trap]::OnJournal($p.Id, (Join-Path $data "swaps\subs"))
        Press-Subtitles
        $null = Wait-Until { [Trap]::Hit -ne $null } 2400 "the journal of a subtitle file next to its video"
        Say "froze the app at: $([Trap]::Hit)"
        Snapshot "frozen as a subtitle file next to its video is about to go"
        $kids = Get-Kids $p.Id
        Stop-Process -Id $p.Id -Force
        Say "killed the frozen app; its child processes were: $(($kids | ForEach-Object { "$($_.Name) $($_.Id)" }) -join ', ')"
        Start-Sleep 2; Say "of those, still running after the kill: $(Left $kids)"
    }
    'close' {
        Wait-Finished $p
        Press-Subtitles
        $null = Wait-Until { @(Get-Kids $p.Id | Where-Object Name -match 'whisper').Count -gt 0 } 1500 "speech-to-text to run"
        Say "running now: $((Get-Kids $p.Id | ForEach-Object { "$($_.Name) $($_.Id)" }) -join ', ')"
        Stop-Gracefully $p
        $names = 'ffmpeg', 'ffprobe', 'llama-server', 'whisper-cli'
        Say "any of $($names -join '/') still running anywhere: $(@(Get-Process -Name $names -ErrorAction SilentlyContinue | ForEach-Object { "$($_.Name) $($_.Id) $($_.Path)" }) -join '; ')"
    }
}
Start-Sleep 3
Snapshot "after the app is gone"
$sweep = Sweep-On; $ends = ((Log-Lines) -match 'Subtitles finished|Subtitles stopped').Count
Say "the Subtitles press still on at the restart: $sweep"
$p = Start-App
# The press ends only once no file waits to be converted either.
if ($sweep) { $null = Wait-Until { $p.HasExited -or ((Log-Lines) -match 'Subtitles finished|Subtitles stopped').Count -gt $ends } 2400 "the Subtitles press to end" }
else { Wait-Finished $p }
(Log-Lines) | Select-String -Pattern 'interrupt|journal|unfinished|recover|finished after|put back|undone|leftover|temp|Subtitles|subtitle file' | Select-Object -Last 16 | ForEach-Object { Say "    log: $($_.Line)" }
Stop-Gracefully $p
Snapshot "final"
Check-End
