// The two parts' talk, and the fence's script. See the head of Program.cs.

using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace PfMusic;

// What the player writes in `now.json`: all the fence shows. `Version` counts the changes;
// `Done` is the number of the last command it carried out.
internal sealed record View(int Version, string? Folder, bool Scanning, int Songs, string? Notice, bool Cut,
    bool Song, string Title, string Sub, string Path, string? Cover, bool Open, bool Playing, double At, double All, long Done);

internal static partial class Program
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.General);
    static string NowPath => Path.Combine(dataDir, "now.json");
    static string CommandsPath => Path.Combine(dataDir, "commands.txt");
    static string FencePath => Path.Combine(dataDir, "fence.txt");
    static string PlayerPath => Path.Combine(dataDir, "player.txt");

    // `view` to `now.json`, whole: written beside it, then moved over it, so that the fence
    // never reads half of one.
    static void WriteView(View view)
    {
        try
        {
            File.WriteAllText(NowPath + ".part", JsonSerializer.Serialize(view, Json), new UTF8Encoding(false));
            File.Move(NowPath + ".part", NowPath, true);
        }
        catch (Exception) { }              // the fence had it open: the next change writes again
    }

    static View? ReadView()
    {
        try
        {
            using var read = new FileStream(NowPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<View>(read, Json);
        }
        catch (Exception) { return null; }
    }

    // The player, fifty times a second: what the fence asked (`ReadCommands`), that it is there
    // (`player.txt`, a fence looks whether it is fresh), and whether its fence still is.
    static long commandsWritten;          // when `commands.txt` was last written, as read
    static long beaten;                   // when `player.txt` was last written (awake time)
    static long fenceSeen;                // when the fence was last heard of (awake time); 0: never
    static long playerBegan;              // when the player began (awake time)
    static void Talk(object? _)
    {
        try
        {
            ReadCommands();
            long now = Awake();
            if (now - beaten >= 1000)
            {
                beaten = now;
                try { File.WriteAllText(PlayerPath, Environment.ProcessId.ToString(CultureInfo.InvariantCulture)); } catch (Exception) { }
            }
            FenceGone(now);
        }
        catch (Exception e) { Log("talk: " + e.Message); }
    }

    // `commands.txt`: lines `<number> <command>`, numbered on from what the player carried out.
    static void ReadCommands()
    {
        try
        {
            long written = File.GetLastWriteTimeUtc(CommandsPath).Ticks;
            if (written == commandsWritten) return;
            commandsWritten = written;
            string text;
            using (var read = new StreamReader(new FileStream(CommandsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite), new UTF8Encoding(false)))
                text = read.ReadToEnd();
            long carried = Interlocked.Read(ref done);
            foreach (var raw in text.Split('\n'))
            {
                string line = raw.Trim();
                int space = line.IndexOf(' ');
                if (space < 1 || !long.TryParse(line.AsSpan(0, space), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) || number <= carried) continue;
                carried = number;
                try { Act(line[(space + 1)..]); }
                catch (Exception e) { Log("command " + line + " failed: " + e.Message); }
            }
            Interlocked.Exchange(ref done, carried);
        }
        catch (Exception e) { Log("commands: " + e.Message); }
    }

    static void Act(string line)
    {
        if (line == "toggle") Toggle();
        else if (line == "next") Next();
        else if (line == "prev") Previous();
        else if (line.StartsWith("folder ", StringComparison.Ordinal)) _ = SetFolder(line[7..]);
        else if (line.StartsWith("seek:", StringComparison.Ordinal)
            && double.TryParse(line.AsSpan(5), NumberStyles.Float, CultureInfo.InvariantCulture, out var fraction)) Seek(fraction);
    }

    // How long this computer ran, in milliseconds: the time it spends asleep or in hibernation
    // is not counted, as it is in the tick count. Both parts count in this, so that a computer
    // that wakes is not taken for a fence that is gone, nor for a player that ended.
    static long Awake() =>
        QueryUnbiasedInterruptTime(out ulong ticks) ? (long)(ticks / 10_000) : Environment.TickCount64;

    [DllImport("kernel32.dll")]
    static extern bool QueryUnbiasedInterruptTime(out ulong ticks);

    // The fence says it is there each second (`fence.txt`). One that is not there yet may be on
    // its way (a fence starts its player before all else, so: 15 s); one that was heard of and
    // is not for `gone` seconds is gone -- its fence was deleted, or PecoFence ended -- and so
    // is its player. Right after the computer wakes, the fence's last sign is old by the clock;
    // it is not gone while it has not had `gone` seconds of running time to say it is there.
    static void FenceGone(long now)
    {
        DateTime written;
        try { written = File.GetLastWriteTimeUtc(FencePath); }
        catch (Exception) { written = DateTime.MinValue; }
        if ((DateTime.UtcNow - written).TotalSeconds < 3)
        {
            fenceSeen = now;
            return;
        }
        if (fenceSeen == 0 ? now - playerBegan < 15_000 : now - fenceSeen < gone * 1000L) return;
        SaveState();
        Log("player ends: " + (fenceSeen == 0 ? "no fence asked for it" : "its fence is gone"));
        Environment.Exit(0);
    }

    // The fence's script: shows what the player writes, sends it what the fence's buttons and
    // slider ask, says each second that the fence is there, and starts the player when none is on.
    static int RunFence(string[] args)
    {
        StreamWriter show;
        try
        {
            // UTF-8 whatever the console's code page is: PecoFence reads a fence's rows as UTF-8.
            show = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        }
        catch (Exception) { return 1; }
        // What this starts gets none of this process's handles, the fence's pipes above all:
        // PecoFence waits for those to close to see that its script ended.
        foreach (var which in new[] { -10, -11, -12 }) SetHandleInformation(GetStdHandle(which), 1, 0);

        // A player that is on carried its commands up to a number: new ones count on from there.
        var last = ReadView();
        if (last is not null) sent = last.Done;
        else try { File.WriteAllText(CommandsPath, ""); } catch (Exception) { }
        new Thread(() => ReadFenceInput()) { IsBackground = true }.Start();

        // Held in a field: a timer that nothing refers to is taken away by the collector, and the
        // fence would stop saying it is there while it is -- its player would go.
        beating = new Timer(_ => Beat(), null, 0, 1000);
        Beat();

        long offSince = 0;                 // when the player was first seen off (awake time); 0: it is on
        bool launched = true;
        if (!PlayerOn())
        {
            string? exe = PlayerExe();
            launched = exe is not null && LaunchPlayer(exe, args);
            offSince = Awake();
        }
        string shown = "";
        while (true)
        {
            var view = ReadView();
            KeepTitle(view);
            // Right after the computer wakes, the player's last sign is old by the clock while
            // it is there: a player seen off has three seconds to say it is on.
            long now = Awake();
            if (PlayerOn()) offSince = 0;
            else if (offSince == 0) offSince = now;
            bool on = offSince == 0 || now - offSince < 3000;
            string text = view is not null && on ? Block(Render(view))
                : launched ? Block(Plain(Words.Get("opening"), "gray"))
                : Block(Plain(Words.Get("noPlayer"), "red"));
            if (text != shown)
            {
                shown = text;
                try { show.Write(text); } catch (Exception) { }
            }
            // No player on for ten seconds (it ended, or could not begin): another.
            if (!on && now - offSince >= 10_000)
            {
                offSince = now;
                string? exe = PlayerExe();
                launched = exe is not null && LaunchPlayer(exe, args);
            }
            Thread.Sleep(100);
        }
    }

    static string Block(string rows) => "~~~\n" + rows + "| hidden=true pane=1\n";

    static Timer? beating;               // the fence's "I am here", once a second

    static void Beat()
    {
        try { File.WriteAllText(FencePath, Environment.ProcessId.ToString(CultureInfo.InvariantCulture)); } catch (Exception) { }
    }

    // Whether a player wrote `player.txt` in the last three seconds.
    static bool PlayerOn()
    {
        try { return (DateTime.UtcNow - File.GetLastWriteTimeUtc(PlayerPath)).TotalSeconds < 3; }
        catch (Exception) { return false; }
    }

    // Rolled up, the fence is only its title bar, and then it says what is on (paused or
    // playing); open, it says what it always said. PecoFence keeps a fence's title and its
    // rolled state in its configuration (`config.json`), and takes a new title from
    // `pecofence-cli fence rename`. The state is read from the file (`FenceState`), the title
    // is changed only when it should change: at a roll, at a song change while rolled, at an
    // unroll. `title.txt` keeps the fence's own title for a script started while rolled.
    static string baseTitle = "";         // the fence's own title, shown while it is open
    static string titleSent = "";         // the title this fence last gave it
    static long configStamp;              // `config.json` as last read: its write time and length
    static bool infoKnown, infoRolled;    // ... and whether the fence was rolled up
    static string infoTitle = "";         // ... and what its title was

    static string ConfigPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PecoFence", "config.json");

    static bool FenceState()
    {
        try
        {
            var file = new FileInfo(ConfigPath);
            if (!file.Exists) return false;
            long stamp = file.LastWriteTimeUtc.Ticks ^ file.Length;
            if (stamp != configStamp)
            {
                string text;
                using (var stream = new FileStream(ConfigPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                    text = reader.ReadToEnd();
                using var doc = JsonDocument.Parse(text);
                bool found = false;
                if (doc.RootElement.TryGetProperty("layouts", out var layouts) && layouts.ValueKind == JsonValueKind.Array)
                {
                    foreach (var layout in layouts.EnumerateArray())
                    {
                        if (!layout.TryGetProperty("fences", out var fences) || fences.ValueKind != JsonValueKind.Array) continue;
                        foreach (var fence in fences.EnumerateArray())
                        {
                            if (!fence.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String || id.GetString() != fenceId) continue;
                            infoRolled = fence.TryGetProperty("rolledUp", out var rolled) && rolled.ValueKind == JsonValueKind.True;
                            infoTitle = fence.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String ? title.GetString() ?? "" : "";
                            found = true;
                        }
                    }
                }
                infoKnown = found;
                configStamp = stamp;
            }
            return infoKnown;
        }
        catch (Exception) { return false; }
    }

    static void KeepTitle(View? view)
    {
        if (fenceId.Length == 0 || !FenceState() || infoTitle.Length == 0) return;
        if (baseTitle.Length == 0)
        {
            try { baseTitle = File.ReadAllText(Path.Combine(dataDir, "title.txt"), Encoding.UTF8).Trim(); } catch (Exception) { }
            if (baseTitle.Length == 0) baseTitle = Words.Get("title");
        }
        bool song = view is { Song: true } && view.Title.Length > 0;
        string want;
        if (!infoRolled)
        {
            // Not the song title we gave it: renamed by hand, or seen open for the first time.
            if (infoTitle != titleSent && !(song && infoTitle == view!.Title)) SetBaseTitle(infoTitle);
            want = baseTitle;
        }
        else want = song ? view!.Title : baseTitle;
        if (infoTitle != want) Rename(want);
    }

    static void SetBaseTitle(string title)
    {
        baseTitle = title;
        try { File.WriteAllText(Path.Combine(dataDir, "title.txt"), title, new UTF8Encoding(false)); } catch (Exception) { }
    }

    static void Rename(string title)
    {
        try
        {
            string cli = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "pecofence-cli.exe");
            var start = new ProcessStartInfo
            {
                FileName = File.Exists(cli) ? cli : "pecofence-cli.exe",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add("fence");
            start.ArgumentList.Add("rename");
            start.ArgumentList.Add(fenceId);
            start.ArgumentList.Add(title);
            using var p = Process.Start(start);
            if (p is null) return;
            p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            if (!p.WaitForExit(5000)) { try { p.Kill(); } catch (Exception) { } Log("rename: no answer"); return; }
            if (p.ExitCode == 0) { titleSent = title; Log("title: " + title); }
            else Log("rename failed (" + p.ExitCode + "): " + title);
        }
        catch (Exception e) { Log("rename: " + e.Message); }
    }

    static readonly object Sending = new();
    static long sent;                     // the number of the last command sent

    // What the fence's buttons and slider send, one line each; the end of the input is the end
    // of the fence.
    static void ReadFenceInput()
    {
        var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        string? line;
        while ((line = input.ReadLine()) is not null)
        {
            line = line.Trim();
            try
            {
                if (line == "pick") ChooseFolder();
                else Send(line);
            }
            catch (Exception e) { Log("action " + line + " failed: " + e.Message); }
        }
        Environment.Exit(0);              // nothing more is said for this fence
    }

    static void Send(string line)
    {
        if (line.Length == 0) return;
        lock (Sending)
        {
            try { File.AppendAllText(CommandsPath, ++sent + " " + line + "\n", new UTF8Encoding(false)); }
            catch (Exception e) { Log("cannot send " + line + ": " + e.Message); }
        }
    }

    // The folder dialog of this fence; a folder that is chosen is the player's to play.
    static void ChooseFolder()
    {
        string? start = ReadView()?.Folder;
        string? chosen = FolderDialog.Pick(Words.Get("dialogTitle"), start);
        if (chosen is not null) Send("folder " + chosen);
    }

    // The player of this fence runs under a name of the fence's own -- Windows keeps one media
    // session for a program name, so two fences playing at once need two names -- out of a
    // folder of the data folder: the program under that name, and its other files linked to the
    // program's (copied where a link cannot be). A file that changed is put there again.
    static string? PlayerExe()
    {
        string dir = Path.Combine(dataDir, "player");
        string exe = Path.Combine(dir, "PfMusic-" + fenceTag + ".exe");
        try
        {
            Directory.CreateDirectory(dir);
            foreach (var name in new[] { "PfMusic.exe", "PfMusic.dll", "PfMusic.deps.json", "PfMusic.runtimeconfig.json", "WinRT.Runtime.dll", "Microsoft.Windows.SDK.NET.dll" })
            {
                string from = Path.Combine(homeDir, name);
                string to = name == "PfMusic.exe" ? exe : Path.Combine(dir, name);
                if (!File.Exists(from))
                {
                    Log("there is no " + from);
                    return null;
                }
                if (Alike(from, to)) continue;
                try { File.Delete(to); } catch (Exception) { }
                if (name != "PfMusic.exe" && CreateHardLink(to, from, IntPtr.Zero)) continue;
                File.Copy(from, to, true);
            }
            return exe;
        }
        catch (Exception e)
        {
            Log("cannot make the player's files: " + e.Message);
            return null;
        }
    }

    static bool Alike(string from, string to)
    {
        try
        {
            var a = new FileInfo(from);
            var b = new FileInfo(to);
            return b.Exists && a.Length == b.Length && a.LastWriteTimeUtc == b.LastWriteTimeUtc;
        }
        catch (Exception) { return false; }
    }

    // Starts the player outside this process's job. PecoFence puts the script it runs, and
    // everything that script starts, in a job that is ended when the fence is refreshed, the
    // fence deleted or PecoFence closed. Windows' own process launcher (WMI's
    // Win32_Process.Create, asked through PowerShell) starts the player as a child of WmiPrvSE
    // instead, outside that job: the music goes on through a fence refresh and a restart of
    // PecoFence, and the player ends by itself `gone` seconds after the fence stops saying it
    // is there. Where that does not work the player is started here, inside the job: playing,
    // but not surviving a refresh.
    static bool LaunchPlayer(string exe, string[] args)
    {
        var command = new StringBuilder("\"" + exe + "\" --player");
        foreach (var arg in args)
            if (arg != "--player") command.Append(" \"").Append(arg.Replace("\"", "")).Append('"');
        command.Append(" --home \"").Append(homeDir.TrimEnd('\\', '/')).Append("\" --data \"").Append(dataDir.TrimEnd('\\', '/')).Append('"');   // no slash before a closing quote: Windows reads that as part of the quote
        if (language.Length > 0) command.Append(" --language \"").Append(language.Replace("\"", "")).Append('"');
        if (LaunchApart(command.ToString()))
        {
            Log("fence starts the player " + exe + " (apart from the fence's job)");
            return true;
        }
        var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
        if (CreateProcessW(null, command, IntPtr.Zero, IntPtr.Zero, false, 0x08000200, IntPtr.Zero, homeDir, ref startup, out var process))
        {
            CloseHandle(process.Thread);
            CloseHandle(process.Process);
            Log("fence starts the player " + exe);
            return true;
        }
        Log("cannot start the player: " + Marshal.GetLastWin32Error());
        return false;
    }

    // Win32_Process.Create with ShowWindow 0: the player is a console program, and without that
    // its window would show. The command line goes to PowerShell as one string inside a script
    // that is encoded whole, so that no shell reads its quotes again.
    static bool LaunchApart(string command)
    {
        try
        {
            string ps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
            if (!File.Exists(ps)) return false;
            string script =
                "$c = '" + command.Replace("'", "''") + "'; " +
                "$st = New-CimInstance -ClassName Win32_ProcessStartup -Property @{ ShowWindow = [uint16]0 } -ClientOnly; " +
                "$r = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{ CommandLine = $c; ProcessStartupInformation = $st }; " +
                "if ($r.ReturnValue -eq 0) { exit 0 } else { exit 1 }";
            var line = new StringBuilder("\"" + ps + "\" -NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
            var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
            if (!CreateProcessW(null, line, IntPtr.Zero, IntPtr.Zero, false, 0x08000200, IntPtr.Zero, Path.GetTempPath(), ref startup, out var process))
            {
                Log("cannot start the launcher: " + Marshal.GetLastWin32Error());
                return false;
            }
            uint waited = WaitForSingleObject(process.Process, 15000);
            uint code = uint.MaxValue;
            bool ended = waited == 0 && GetExitCodeProcess(process.Process, out code);
            CloseHandle(process.Thread);
            CloseHandle(process.Process);
            if (ended && code == 0) return true;
            Log("the launcher did not start the player (" + (ended ? "exit " + code : "no answer in 15 s") + ")");
            return false;
        }
        catch (Exception e)
        {
            Log("launcher: " + e.Message);
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct StartupInfo
    {
        public int Size;
        public string? Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public short ShowWindow, Reserved2;
        public IntPtr Reserved2Pointer, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ProcessInfo { public IntPtr Process, Thread; public int ProcessId, ThreadId; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcessW(string? application, StringBuilder command, IntPtr processAttributes, IntPtr threadAttributes,
        bool inheritHandles, uint flags, IntPtr environment, string? folder, ref StartupInfo startup, out ProcessInfo process);

    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetExitCodeProcess(IntPtr process, out uint code);

    [DllImport("kernel32.dll")]
    static extern IntPtr GetStdHandle(int which);

    [DllImport("kernel32.dll")]
    static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateHardLink(string file, string existing, IntPtr reserved);

    // What the fence shows for `view`: whole each time, a `~~~` line first, which makes
    // PecoFence drop what was there.
    static string Render(View view)
    {
        var text = new StringBuilder();
        if (view.Folder is null)
        {
            text.AppendLine(Plain(Words.Get("noFolder"), "gray"));
            text.AppendLine(Cells(Cell(Words.Get("pick"), ("action", "pick"))));
        }
        else if (view.Scanning)
        {
            text.AppendLine(Plain(Words.Get("reading"), "gray"));
        }
        else if (view.Songs == 0)
        {
            bool problem = view.Notice is not null;
            text.AppendLine(Plain(view.Notice ?? Words.Get("noMusic"), problem ? "red" : "gray"));
            text.AppendLine(Cells(Cell(Words.Get("pick"), ("action", "pick"), ("tooltip", Words.Get("dialogTitle"))), Cell(Words.Get("open"), ("open", view.Folder))));
        }
        else if (!view.Song)
        {
            text.AppendLine(Plain(Words.Get("reading"), "gray"));
        }
        else
        {
            double at = view.Open ? view.At : 0, all = view.Open ? view.All : 0;
            if (double.IsNaN(at) || at < 0) at = 0;
            if (double.IsNaN(all) || double.IsInfinity(all) || all < 0) all = 0;

            // The song: its cover and its title; under that, in grey, the artist or the folder
            // (while it opens: that it opens), and at the end where it is and how long it is.
            // The time has a cell of a set width, so that the grey text is not cut differently
            // from one second to the next; the progress has its own row.
            var top = new List<string>();
            if (view.Cover is not null) top.Add(Cell("", ("image", view.Cover), ("height", "56"), ("width", "56")));
            top.Add(Cell(view.Title, ("fill", "true"), ("bold", "true"), ("tooltip", view.Path)));
            text.AppendLine(Cells([.. top]));
            string sub = all <= 0 ? Words.Get("opening") : view.Sub;
            string soFar = Clock(at), whole = all > 0 ? Clock(all) : "-:--";
            var grey = new List<(string Key, string Value)> { ("fill", "true"), ("color", "gray") };
            if (sub.Length > 0) grey.Add(("tooltip", sub));
            text.AppendLine(Cells(
                Cell(sub, [.. grey]),
                Cell(soFar + " / " + whole, ("width", soFar.Length > 5 || whole.Length > 5 ? "96" : "84"), ("align", "right"))));

            // How far: the progress, over the whole row.
            string part = (all > 0 ? Math.Clamp(at / all, 0, 1) : 0).ToString("F4", CultureInfo.InvariantCulture);
            text.AppendLine(Cells(Cell("", ("slider", part), ("action", "seek"), ("tooltip", Words.Get("seek")))));

            // The buttons: back, play or pause, on; then, at the right, the folder and another folder.
            var buttons = new List<string>
            {
                Cell(SkipBack, ("action", "prev"), ("tooltip", Words.Get("prev"))),
                Cell(view.Playing ? PauseIcon : PlayIcon, ("action", "toggle"), ("tooltip", Words.Get("toggle"))),
                Cell(SkipForward, ("action", "next"), ("tooltip", Words.Get("next"))),
                Cell("", ("fill", "true")),
            };
            if (view.Folder.Length <= 150) buttons.Add(Cell(FolderIcon, ("open", view.Folder), ("tooltip", Words.Get("open"))));
            buttons.Add(Cell(EditIcon, ("action", "pick"), ("tooltip", Words.Get("dialogTitle"))));
            text.AppendLine(Cells([.. buttons]));
        }
        // From here the rows scroll; those above stay.
        if (view.Notice is not null && view.Song) text.AppendLine(Plain(view.Notice, "red"));
        if (view.Cut && view.Song) text.AppendLine(Plain(Words.Get("cut"), "gray"));
        return text.ToString();
    }
}
