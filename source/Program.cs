// PfMusic: a music player for a PecoFence script fence.
//
// PecoFence runs MusicPlayer.cmd, which runs this program, and shows what it prints as the rows
// of a fence. A click on a button, or the progress slider let go, comes back as a line on
// standard input (`next`, `toggle`, `prev`, `pick`, `seek:0.3700`). The sound goes through
// Windows' own player (Windows.Media.Playback), so Windows holds a system media session for it:
// the media keys and the media box at the top-left of the screen show the song and control it,
// as for any other player.

using System.Globalization;
using System.Text;
using Windows.Media;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Search;
using Windows.Storage.Streams;

namespace PfMusic;

internal static class Program
{
    // What Windows plays by itself, and with the "Web Media Extensions" (.ogg, .oga, .opus).
    static readonly string[] Sound = [".mp3", ".m4a", ".m4b", ".aac", ".wav", ".flac", ".ogg", ".oga", ".opus", ".wma", ".weba", ".mka"];
    static readonly string[] Picture = [".jpg", ".jpeg", ".png", ".webp"];
    // A picture with such a name in a song's folder stands for the folder's music.
    static readonly string[] CoverName = ["cover", "folder", "front", "album", "artwork"];
    const int MaxSongs = 5000;       // a larger folder is read in part
    const int MaxFolders = 600;
    const int MaxDepth = 16;
    const int MaxFailures = 10;      // songs that would not play in a row: then it stops trying
    const int HistoryLength = 400;

    // Segoe Fluent Icons (Segoe MDL2 Assets on Windows 10): a cell of only such a character is
    // drawn in that font.
    const string SkipBack = "\uE892", PlayIcon = "\uE768", PauseIcon = "\uE769", SkipForward = "\uE893", FolderIcon = "\uE8B7", EditIcon = "\uE70F";

    static readonly object Gate = new();      // guards the fields below it
    static readonly List<Song> songs = [];
    static readonly List<int> bag = [];       // the round of the shuffle still to play
    static readonly List<int> history = [];   // what played, oldest first
    static string? folder;                    // the music folder
    static bool cut;                          // the folder was read in part
    static bool scanning;                     // the folder is being read
    static int current = -1;                  // in `songs`: the song put in the player
    static int hIndex = -1;                   // where in `history` we are
    static string? notice;                    // a line under the buttons
    static int failures;
    static string? cover;                     // the picture the fence shows
    static int coverNumber;
    static int epoch;                         // one load at a time: an older one gives way
    static bool playing;                      // started, and not paused
    static long lastScreen;

    static MediaPlayer? player;
    static double pendingStart;               // where to begin once the song is open
    static string baseDir = "", dataDir = "", fenceTag = "0";
    static bool muted, autoPlay;
    static StreamWriter? output;
    static Timer? saving;

    sealed class Song(string path)
    {
        public readonly string Path = path;
        public readonly string Name = System.IO.Path.GetFileNameWithoutExtension(path);
        public string Title = System.IO.Path.GetFileNameWithoutExtension(path);
        public string Sub = "";
    }

    static int Main(string[] args)
    {
        foreach (var arg in args)
        {
            if (arg == "--muted") muted = true;       // a try without sound
            if (arg == "--play") autoPlay = true;     // starts playing at once
        }
        // UTF-8 whatever the console's code page is: PecoFence reads a fence's rows as UTF-8.
        try
        {
            output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        }
        catch (Exception)
        {
            return 1;
        }
        Words.Set(Environment.GetEnvironmentVariable("PECOFENCE_LANGUAGE"));
        baseDir = AppContext.BaseDirectory;
        dataDir = Environment.GetEnvironmentVariable("PECOFENCE_DATA") is { Length: > 0 } place
            ? place
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PfMusic");
        try { Directory.CreateDirectory(dataDir); } catch (Exception) { }
        if (Environment.GetEnvironmentVariable("PECOFENCE_FENCE") is { Length: > 0 } id)
            fenceTag = id.Replace("-", "")[..6];

        folder = ReadFolder();
        if (folder is not null) _ = Open(folder, autoPlay, true);
        else Screen();                                 // nothing chosen yet: the fence says so
        new Thread(ReadInput) { IsBackground = true }.Start();
        saving = new Timer(_ => SaveState(), null, 5000, 5000);
        Thread.Sleep(Timeout.Infinite);
        return 0;
    }

    // What the fence's buttons and slider send, one line each; the end of the input is the end
    // of the fence.
    static void ReadInput()
    {
        var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        string? line;
        while ((line = input.ReadLine()) is not null)
        {
            line = line.Trim();
            try
            {
                switch (line)
                {
                    case "toggle": Toggle(); break;
                    case "next": Next(); break;
                    case "prev": Previous(); break;
                    case "pick": _ = ChooseFolder(); break;
                    default:
                        if (line.StartsWith("seek:", StringComparison.Ordinal)
                            && double.TryParse(line.AsSpan(5), NumberStyles.Float, CultureInfo.InvariantCulture, out var fraction))
                            Seek(fraction);
                        break;
                }
            }
            catch (Exception e) { Log("action " + line + " failed: " + e.Message); }
        }
        SaveState();
        Environment.Exit(0);
    }

    // Windows' player, with its media session. Made when there is a song to put in it, so that
    // a fence without a folder is not in Windows' list of players.
    static MediaPlayer Engine()
    {
        // Made under the lock: two loads asking at once would make two, and two sessions.
        lock (Gate)
        {
            if (player is not null) return player;
            var made = new MediaPlayer { AudioCategory = MediaPlayerAudioCategory.Media, Volume = muted ? 0.0 : 1.0 };
            var commands = made.CommandManager;
            commands.IsEnabled = true;                 // this is what makes it a system media session
            commands.NextBehavior.EnablingRule = MediaCommandEnablingRule.Always;
            commands.PreviousBehavior.EnablingRule = MediaCommandEnablingRule.Always;
            commands.NextReceived += (_, _) => Next();
            commands.PreviousReceived += (_, _) => Previous();
            var session = made.PlaybackSession;
            // This projection passes the state as an object: it is a boxed MediaPlaybackState.
            session.PlaybackStateChanged += (_, boxed) =>
            {
                var state = (MediaPlaybackState)boxed;
                lock (Gate)
                {
                    if (state == MediaPlaybackState.Playing) playing = true;
                    if (state == MediaPlaybackState.Paused) playing = false;
                }
                Screen();
            };
            session.NaturalDurationChanged += (_, _) => Screen();
            session.PositionChanged += (_, _) => { if (Environment.TickCount64 - lastScreen >= 1000) Screen(); };
            made.MediaOpened += (_, _) =>
            {
                if (pendingStart > 1)
                {
                    // Where it was told to begin, when that did not take; not the last seconds of
                    // the song, which would end at once.
                    double all = made.NaturalDuration.TotalSeconds;
                    if (made.PlaybackSession.Position.TotalSeconds < 1 && !(pendingStart > all - 3))
                        made.Position = TimeSpan.FromSeconds(pendingStart);
                    pendingStart = 0;
                }
                Screen();
            };
            made.MediaEnded += (_, _) => Next();
            made.MediaFailed += (_, e) => Failed(e.ErrorMessage);
            return player = made;
        }
    }

    // Reads `path` and puts a song in the player: played at once, or (`resume`) paused where it
    // stopped the time before.
    static async Task Open(string path, bool play, bool resume)
    {
        lock (Gate)
        {
            epoch++;
            current = -1;
            hIndex = -1;
            bag.Clear();
            history.Clear();
            notice = null;
            failures = 0;
            cover = null;
            playing = false;
            scanning = true;
        }
        Screen();
        List<Song> found;
        bool part;
        try { (found, part) = Scan(path); }
        catch (Exception e)
        {
            Log("cannot read " + path + ": " + e.Message);
            lock (Gate)
            {
                songs.Clear();
                scanning = false;
                notice = Words.Get("unreadable");
            }
            Screen();
            return;
        }
        lock (Gate)
        {
            songs.Clear();
            songs.AddRange(found);
            cut = part;
            scanning = false;
        }
        Screen();
        if (found.Count == 0) return;

        int start = -1;
        double at = 0;
        if (resume)
        {
            (string? last, double position) = ReadState();
            start = found.FindIndex(song => string.Equals(song.Path, last, StringComparison.OrdinalIgnoreCase));
            at = position;
        }
        if (start < 0) start = Random.Shared.Next(found.Count);
        await Load(start, play, at);
    }

    // Every song in `root` and in the folders below it, by path.
    static (List<Song>, bool) Scan(string root)
    {
        var found = new List<Song>();
        var pending = new Queue<(string Path, int Depth)>();
        pending.Enqueue((root, 0));
        int folders = 0, read = 0;
        while (pending.Count > 0)
        {
            var (dir, depth) = pending.Dequeue();
            if (++folders > MaxFolders) return (InOrder(found), true);
            string[] entries;
            try { entries = Directory.GetFileSystemEntries(dir); }
            catch (Exception e) { Log("cannot read " + dir + ": " + e.Message); continue; }
            read++;
            foreach (var entry in entries)
            {
                try
                {
                    if (Directory.Exists(entry))
                    {
                        if (depth < MaxDepth) pending.Enqueue((entry, depth + 1));
                    }
                    else if (Sound.Contains(Path.GetExtension(entry), StringComparer.OrdinalIgnoreCase))
                    {
                        found.Add(new Song(entry));
                        if (found.Count >= MaxSongs) return (InOrder(found), true);
                    }
                }
                catch (Exception) { }
            }
        }
        if (read == 0) throw new UnauthorizedAccessException(root);
        return (InOrder(found), false);

        static List<Song> InOrder(List<Song> list)
        {
            list.Sort((a, b) => string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase));
            return list;
        }
    }

    // Puts `songs[index]` in the player and begins `at` seconds in.
    static async Task Load(int index, bool play, double at)
    {
        Song song;
        int mine;
        lock (Gate)
        {
            if (index < 0 || index >= songs.Count) return;
            mine = ++epoch;
            current = index;
            song = songs[index];
            cover = null;
            playing = play;
            if (play) Remember(index);
        }
        var engine = Engine();
        Screen();
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(song.Path);
            var item = new MediaPlaybackItem(MediaSource.CreateFromStorageFile(file));
            var picture = await Describe(file, item, song);
            if (mine != epoch) return;                 // another song was asked for meanwhile
            lock (Gate)
            {
                cover = picture;
                failures = 0;
                play = playing;                     // paused while the song loaded: it stays paused
            }
            pendingStart = at;
            engine.Source = item;
            if (at > 1) engine.Position = TimeSpan.FromSeconds(at);
            if (play) engine.Play();
        }
        catch (Exception e)
        {
            if (mine != epoch) return;
            Skip(song, e);
            return;
        }
        Screen();
    }

    // What Windows shows of the song: its title, artist, album and cover, put into `item`.
    // Returns the file the fence shows as the cover, or null when there is none.
    static async Task<string?> Describe(StorageFile file, MediaPlaybackItem item, Song song)
    {
        string title = song.Name, artist = "", album = "";
        try
        {
            var music = await file.Properties.GetMusicPropertiesAsync();
            if (!string.IsNullOrWhiteSpace(music.Title)) title = music.Title.Trim();
            artist = music.Artist?.Trim() ?? "";
            album = music.Album?.Trim() ?? "";
        }
        catch (Exception) { }                          // no tags to read: the file's name says it

        // A picture file in the song's folder, else a picture inside the song (a file without
        // one gives Windows' note icon instead, which is no cover).
        StorageFile? picture = null;
        foreach (var candidate in PictureCandidates(song.Path))
        {
            if (!File.Exists(candidate)) continue;
            picture = await StorageFile.GetFileFromPathAsync(candidate);
            break;
        }
        string? shown = picture?.Path;
        if (picture is null)
        {
            StorageItemThumbnail? thumb = await file.GetThumbnailAsync(ThumbnailMode.MusicView, 256);
            using (thumb)
            {
                if (thumb is not null && thumb.Type == ThumbnailType.Image) shown = await KeepCover(thumb);
            }
        }

        var properties = item.GetDisplayProperties();
        properties.Type = MediaPlaybackType.Music;
        properties.MusicProperties.Title = title;
        properties.MusicProperties.Artist = artist;
        properties.MusicProperties.AlbumTitle = album;
        if (shown is not null)
            properties.Thumbnail = RandomAccessStreamReference.CreateFromFile(await StorageFile.GetFileFromPathAsync(shown));
        item.ApplyDisplayProperties(properties);

        lock (Gate)
        {
            song.Title = title;
            song.Sub = Subtitle(artist, album, song.Path);
        }
        return shown;
    }

    // The line under the title: artist and album, else the song's folder inside the music folder.
    static string Subtitle(string artist, string album, string path)
    {
        if (artist.Length > 0 || album.Length > 0)
            return artist.Length > 0 && album.Length > 0 ? artist + " — " + album : artist + album;
        string? dir = Path.GetDirectoryName(path);
        string? root = folder?.TrimEnd('\\', '/');
        if (dir is null || root is null || string.Equals(dir, root, StringComparison.OrdinalIgnoreCase)) return "";
        return dir.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            ? dir[(root.Length + 1)..]
            : dir;
    }

    // Where a cover may be: a picture named like the song, then the usual cover names.
    static IEnumerable<string> PictureCandidates(string path)
    {
        string dir = Path.GetDirectoryName(path) ?? "";
        string stem = Path.GetFileNameWithoutExtension(path);
        foreach (var ext in Picture) yield return Path.Combine(dir, stem + ext);
        foreach (var name in CoverName)
            foreach (var ext in Picture) yield return Path.Combine(dir, name + ext);
    }

    // Keeps a song's own picture as a file, a row of the fence showing a picture by its path.
    // The cover on screen stays until this is called again.
    static async Task<string> KeepCover(StorageItemThumbnail thumb)
    {
        string? before;
        int number;
        lock (Gate)
        {
            before = cover;
            number = ++coverNumber % 10;
        }
        foreach (var old in Directory.GetFiles(baseDir, "cover-" + fenceTag + "-*"))
            if (!string.Equals(old, before, StringComparison.OrdinalIgnoreCase)) File.Delete(old);
        string path = Path.Combine(baseDir, "cover-" + fenceTag + "-" + number + Kind(thumb.ContentType));
        using (var write = File.Create(path))
            await thumb.AsStreamForRead().CopyToAsync(write);    // the thumbnail is the stream
        return path;

        static string Kind(string type) => type switch
        {
            "image/jpeg" => ".jpg",
            "image/bmp" => ".bmp",
            "image/webp" => ".webp",
            _ => ".png",
        };
    }

    // The next song of the shuffle: none twice before all have played, and a round does not
    // start with the song just played. With `Gate` held.
    static int Pick()
    {
        int count = songs.Count;
        if (count <= 1) return count == 0 ? -1 : 0;
        bag.RemoveAll(i => i >= count || i == current);
        if (bag.Count == 0)
        {
            var fresh = Enumerable.Range(0, count).ToList();
            for (int i = fresh.Count - 1; i > 0; i--)
            {
                int j = Random.Shared.Next(i + 1);
                (fresh[i], fresh[j]) = (fresh[j], fresh[i]);
            }
            bag.AddRange(fresh.Where(i => i != current));
        }
        int pick = bag[^1];
        bag.RemoveAt(bag.Count - 1);
        return pick;
    }

    // `index` is played from here: the end of the history; what came after the place we were at
    // is dropped. With `Gate` held.
    static void Remember(int index)
    {
        if (hIndex >= 0 && hIndex + 1 < history.Count) history.RemoveRange(hIndex + 1, history.Count - hIndex - 1);
        history.Add(index);
        if (history.Count > HistoryLength) history.RemoveRange(0, history.Count - HistoryLength);
        hIndex = history.Count - 1;
    }

    static void Next()
    {
        int next;
        lock (Gate) next = Pick();
        if (next >= 0) _ = Load(next, true, 0);
    }

    static void Previous()
    {
        int index;
        bool play;
        lock (Gate)
        {
            play = playing;
            index = hIndex > 0 ? history[--hIndex] : current;    // nothing before: the song starts again
        }
        if (index >= 0) _ = Load(index, play, 0);
    }

    static void Toggle()
    {
        bool live;
        lock (Gate) live = playing;
        if (player is null) return;
        if (live) player.Pause();
        else player.Play();
    }

    static void Seek(double fraction)
    {
        if (player is null) return;
        double all = player.PlaybackSession.NaturalDuration.TotalSeconds;
        if (double.IsNaN(all) || all <= 0) return;
        player.Position = TimeSpan.FromSeconds(Math.Clamp(fraction, 0, 1) * all);
        Screen();
    }

    // `song` would not play: said in the fence, written to the log, and on to another.
    static void Skip(Song song, Exception error)
    {
        int next;
        bool go;
        lock (Gate)
        {
            failures++;
            notice = Words.Get("failed") + " " + song.Name;
            go = playing && failures < MaxFailures;
            playing = go;
            next = Pick();
        }
        Log("cannot play " + song.Path + ": " + error.Message);
        if (go) _ = Load(next, true, 0);
        else Screen();
    }

    static void Failed(string message)
    {
        Song? song;
        lock (Gate) song = current >= 0 && current < songs.Count ? songs[current] : null;
        if (song is not null) Skip(song, new Exception(message));
    }

    // The folder dialog; a folder that is chosen is remembered and played at once.
    static async Task ChooseFolder()
    {
        string? start;
        lock (Gate) start = folder;
        string? chosen = FolderDialog.Pick(Words.Get("dialogTitle"), start);
        if (chosen is null) return;
        WriteFolder(chosen);
        lock (Gate) folder = chosen;
        await Open(chosen, true, false);
    }

    // What the fence shows, whole each time: a `~~~` line makes PecoFence drop what was there.
    static void Screen()
    {
        if (output is null) return;
        var text = new StringBuilder("~~~\n");
        lock (Gate)
        {
            lastScreen = Environment.TickCount64;
            if (folder is null)
            {
                text.AppendLine(Plain(Words.Get("noFolder"), "gray"));
                text.AppendLine(Cells(Cell(Words.Get("pick"), ("action", "pick"))));
            }
            else if (scanning)
            {
                text.AppendLine(Plain(Words.Get("reading"), "gray"));
            }
            else if (songs.Count == 0)
            {
                bool problem = notice is not null;
                text.AppendLine(Plain(notice ?? Words.Get("noMusic"), problem ? "red" : "gray"));
                text.AppendLine(Cells(Cell(Words.Get("pick"), ("action", "pick"), ("tooltip", Words.Get("dialogTitle"))), Cell(Words.Get("open"), ("open", folder))));
            }
            else if (current < 0)
            {
                text.AppendLine(Plain(Words.Get("reading"), "gray"));
            }
            else
            {
                Song song = songs[current];
                var session = player?.PlaybackSession;
                double at = session?.Position.TotalSeconds ?? 0, all = session?.NaturalDuration.TotalSeconds ?? 0;
                if (double.IsNaN(at) || at < 0) at = 0;
                if (double.IsNaN(all) || double.IsInfinity(all) || all < 0) all = 0;
                bool live = playing;

                // The song: its cover, its title, and under that the artist or the folder.
                var top = new List<string>();
                if (cover is not null) top.Add(Cell("", ("image", cover), ("height", "56"), ("width", "56")));
                top.Add(Cell(song.Title, ("fill", "true"), ("bold", "true")));
                if (song.Sub.Length > 0) top.Add(Cell(song.Sub, ("fill", "true"), ("under", "true"), ("color", "gray")));
                text.AppendLine(Cells([.. top]));

                // How far: the time, the progress, the length.
                string part = (all > 0 ? Math.Clamp(at / all, 0, 1) : 0).ToString("F4", CultureInfo.InvariantCulture);
                text.AppendLine(Cells(
                    Cell(Clock(at), ("width", "44")),
                    Cell("", ("slider", part), ("action", "seek"), ("tooltip", Words.Get("seek"))),
                    Cell(all > 0 ? Clock(all) : "-:--", ("width", "44"), ("align", "right"))));

                // The buttons: back, play or pause, on; then, at the right, the folder and another folder.
                var buttons = new List<string>
                {
                    Cell(SkipBack, ("action", "prev"), ("tooltip", Words.Get("prev"))),
                    Cell(live ? PauseIcon : PlayIcon, ("action", "toggle"), ("tooltip", Words.Get("toggle"))),
                    Cell(SkipForward, ("action", "next"), ("tooltip", Words.Get("next"))),
                    Cell("", ("fill", "true")),
                };
                if (folder.Length <= 150) buttons.Add(Cell(FolderIcon, ("open", folder), ("tooltip", Words.Get("open"))));
                buttons.Add(Cell(EditIcon, ("action", "pick"), ("tooltip", Words.Get("dialogTitle"))));
                text.AppendLine(Cells([.. buttons]));
            }
            // From here the rows scroll; those above stay.
            text.AppendLine("| hidden=true pane=1");
            if (notice is not null && current >= 0) text.AppendLine(Plain(notice, "red"));
            if (cut && current >= 0) text.AppendLine(Plain(Words.Get("cut"), "gray"));
        }
        try { output.Write(text.ToString()); } catch (Exception) { }
    }

    // A cell of a row of cells: its text, then, after one `|`, its `key="value"` pairs one
    // space apart (what follows the `|` must be pairs only, or the whole cell is its text).
    static string Cell(string text, params (string Key, string Value)[] pairs)
    {
        var cell = new StringBuilder(Clean(text));
        if (pairs.Length == 0) return cell.ToString();
        cell.Append(" | ");
        for (int i = 0; i < pairs.Length; i++)
        {
            if (i > 0) cell.Append(' ');
            cell.Append(pairs[i].Key).Append("=\"").Append(pairs[i].Value.Replace("\"", "''").Replace('\n', ' ')).Append('"');
        }
        return cell.ToString();
    }

    // A row of cells (`:: a :: b | key="value"`) within what PecoFence shows of a line (300
    // characters): while it is longer, the longest text is cut by a character.
    static string Cells(params string[] cells)
    {
        const int Most = 292;
        var parts = new (string Text, string Tail)[cells.Length];
        for (int i = 0; i < cells.Length; i++)
        {
            int at = cells[i].IndexOf(" | ", StringComparison.Ordinal);
            parts[i] = at < 0 ? (cells[i], "") : (cells[i][..at], cells[i][at..]);
        }
        int Length() => 3 + parts.Sum(part => part.Text.Length + part.Tail.Length) + 4 * (parts.Length - 1);
        while (Length() > Most)
        {
            int longest = -1;
            for (int i = 0; i < parts.Length; i++)
                if (parts[i].Text.Length > 0 && (longest < 0 || parts[i].Text.Length > parts[longest].Text.Length)) longest = i;
            if (longest < 0) break;                   // only parameters left
            var part = parts[longest];
            parts[longest] = (part.Text[..^1], part.Tail);
        }
        return ":: " + string.Join(" :: ", parts.Select(part => part.Text + part.Tail));
    }

    // A row of text, with `color=` unless `color` is null.
    static string Plain(string text, string? color)
    {
        text = Clean(text);
        // Text a fence would read as something else: a row of cells, a to-do, a separator.
        if (text.StartsWith("::", StringComparison.Ordinal) || text.StartsWith("[ ]", StringComparison.Ordinal)
            || text.StartsWith("[x]", StringComparison.OrdinalIgnoreCase) || text == "---")
            text = "\u200B" + text;
        return text + (color is null ? "" : " | color=\"" + color + "\"");
    }

    // Text that comes from files (names, tags): a fence reads `|` as the start of a row's
    // parameters, a line break as another row, and `"` closes a quoted value.
    static string Clean(string text)
    {
        var clean = new StringBuilder(text.Length);
        foreach (char c in text.Trim())
        {
            clean.Append(c == '|' ? '¦' : c == '"' || c == '\'' ? '\u2019' : char.IsControl(c) ? ' ' : c);
        }
        return clean.Length <= 200 ? clean.ToString() : clean.ToString(0, 199) + "…";
    }

    static string Clock(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0) seconds = 0;
        var time = TimeSpan.FromSeconds(seconds);
        return time.Hours > 0 ? time.Hours + ":" + time.Minutes.ToString("D2", CultureInfo.InvariantCulture) + ":" + time.Seconds.ToString("D2", CultureInfo.InvariantCulture)
            : time.Minutes + ":" + time.Seconds.ToString("D2", CultureInfo.InvariantCulture);
    }

    // settings.txt, next to the program: `folder=` and the path, for a hand that wants to change it.
    static string? ReadFolder()
    {
        try
        {
            foreach (var line in File.ReadLines(Path.Combine(baseDir, "settings.txt")))
                if (line.StartsWith("folder=", StringComparison.OrdinalIgnoreCase) && line[7..].Trim().Length > 0)
                    return line[7..].Trim();
        }
        catch (Exception) { }
        return null;
    }

    static void WriteFolder(string path)
    {
        try
        {
            File.WriteAllText(Path.Combine(baseDir, "settings.txt"),
                Words.Get("settings") + "\r\nfolder=" + path + "\r\n", new UTF8Encoding(false));
        }
        catch (Exception e) { Log("cannot write settings.txt: " + e.Message); }
    }

    // state.txt, in the fence's data folder: the song and the place to go on from.
    static (string? Track, double Position) ReadState()
    {
        try
        {
            string? track = null;
            double position = 0;
            foreach (var line in File.ReadLines(Path.Combine(dataDir, "state.txt")))
            {
                if (line.StartsWith("track=", StringComparison.Ordinal)) track = line[6..];
                if (line.StartsWith("position=", StringComparison.Ordinal)) double.TryParse(line[9..], NumberStyles.Float, CultureInfo.InvariantCulture, out position);
            }
            return (track, position);
        }
        catch (Exception) { return (null, 0); }
    }

    static void SaveState()
    {
        string? track;
        double at;
        lock (Gate)
        {
            track = current >= 0 && current < songs.Count ? songs[current].Path : null;
            at = player?.PlaybackSession.Position.TotalSeconds ?? 0;
        }
        if (track is null) return;
        if (double.IsNaN(at) || at < 0) at = 0;
        try
        {
            File.WriteAllText(Path.Combine(dataDir, "state.txt"),
                "track=" + track + "\nposition=" + at.ToString("F1", CultureInfo.InvariantCulture) + "\n", new UTF8Encoding(false));
        }
        catch (Exception) { }
    }

    // player.log, in the fence's data folder: what went wrong.
    static readonly object LogGate = new();
    static void Log(string line)
    {
        try
        {
            lock (LogGate)
            {
                string path = Path.Combine(dataDir, "player.log");
                if (File.Exists(path) && new FileInfo(path).Length > 256 * 1024) File.Delete(path);
                File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ", CultureInfo.InvariantCulture) + line + Environment.NewLine, new UTF8Encoding(false));
            }
        }
        catch (Exception) { }
    }
}
