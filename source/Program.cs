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
    static int current = -1;                  // in `songs`: the song on
    static int hIndex = -1;                   // where in `history` we are
    static string? notice;                    // a line under the buttons
    static int failures;
    static int epoch;                         // one load at a time: an older one gives way
    static int prefetches;                    // the same for the decks that open songs ahead
    static bool prefetching;                  // a deck is opening the next song now
    static Song? refused;                     // the song a deck would not open ahead
    static bool playing;                      // started, and not paused
    static long lastScreen;
    static long begun;                        // the start of this program, in tick counts
    static long holdUntil;                    // no song decoded elsewhere is opened before then (`HoldUntil`)
    static int retried;                       // a song that would not play just after the start was put on once more

    // The players, made when there is a song to put in one: a fence without a folder is not in
    // Windows' list of players. `active` plays; `waiting` has the song that comes next open in
    // it, as a song takes seconds to open the first time.
    static Deck? active, waiting;
    static int decksMade;
    static int coverNumber;
    static string baseDir = "", dataDir = "", fenceTag = "0";
    static bool muted, autoPlay;
    static StreamWriter? output;
    static Timer? saving;
    static Timer? watching;

    // A song: its file, and what it is called: the file's name (its underscores read as spaces)
    // until its tags were read.
    sealed class Song(string path)
    {
        public readonly string Path = path;
        public readonly string Name = System.IO.Path.GetFileNameWithoutExtension(path);
        public string Title = System.IO.Path.GetFileNameWithoutExtension(path).Replace('_', ' ');
        public string Sub = "";
        public Tags? Tags;                // what the file says of itself
        public bool Described;            // its tags and cover were looked for once
        public string? Cover;             // the file the fence shows as its cover
    }

    sealed record Tags(string Title, string Artist, string Album);

    // Windows' player with a song in it.
    sealed class Deck(int number)
    {
        public readonly int Number = number;  // which player (1, 2), for the log
        public readonly MediaPlayer Player = new MediaPlayer
        {
            AudioCategory = MediaPlayerAudioCategory.Media,
            Volume = muted ? 0.0 : 1.0,
            AutoPlay = false,
        };
        public Song? Song;                // what is in it (null: nothing)
        public int Load;                  // the load, or the opening ahead, that put it there
        public bool Open;                 // it is open: its length is known, and it starts at once
        public double Start;              // where to begin it once it is open
        public MediaPlaybackState State;  // as `Watch` saw it last
        public long PausedSince;          // when `Watch` first saw it paused (tick count); 0: not
        public bool ToldPlaying;          // its song's details were told to Windows since it began to play
        public long FailedAt;             // when its song last failed (tick count)

        public Deck() : this(++decksMade) { }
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
        begun = Environment.TickCount64;
        holdUntil = HoldUntil();
        Log("begins" + (holdUntil > begun ? " (right after another run: such songs wait)" : ""));
        if (folder is not null) _ = Open(folder, autoPlay, true);
        else Screen();                                 // nothing chosen yet: the fence says so
        new Thread(ReadInput) { IsBackground = true }.Start();
        saving = new Timer(_ => SaveState(), null, 5000, 5000);
        watching = new Timer(Watch, null, 200, 200);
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
        Log("ends");
        Environment.Exit(0);
    }

    // The deck that plays, and the other one, both made. The media session (what makes the
    // media keys and the media box show this song) belongs to the deck that plays only.
    static Deck Playing()
    {
        lock (Gate)
        {
            waiting ??= NewDeck();
            return active ??= NewDeck();
        }
    }

    // A player with its events. Made under the lock: two loads asking at once would make four.
    static Deck NewDeck()
    {
        var deck = new Deck();
        var player = deck.Player;
        var commands = player.CommandManager;
        commands.IsEnabled = false;                 // on for the deck that plays (`Show`)
        commands.NextBehavior.EnablingRule = MediaCommandEnablingRule.Always;
        commands.PreviousBehavior.EnablingRule = MediaCommandEnablingRule.Always;
        // Not on the thread the media session calls on: what they do may end that session.
        commands.NextReceived += (_, _) => Task.Run(Next);
        commands.PreviousReceived += (_, _) => Task.Run(Previous);
        var session = player.PlaybackSession;
        session.NaturalDurationChanged += (_, _) => Opened(deck);
        session.PositionChanged += (_, _) =>
        {
            if (ReferenceEquals(deck, active) && Environment.TickCount64 - lastScreen >= 1000) Screen();
        };
        player.MediaOpened += (_, _) => Opened(deck);
        player.MediaEnded += (_, _) => { if (ReferenceEquals(deck, active)) Task.Run(Next); };
        player.MediaFailed += (_, e) =>
        {
            // One failure comes as two events: the song, and what is left of it when it goes.
            long now = Environment.TickCount64;
            if (now - deck.FailedAt < 1500) return;
            deck.FailedAt = now;
            if (!ReferenceEquals(deck, active))
            {
                refused = deck.Song;                 // the song opened ahead is no good
                Empty(deck);
                return;
            }
            string why = e.ErrorMessage;
            try { why += $" [{e.Error}]"; } catch (Exception) { }
            // A song that fails seconds after this program began, just after another one of it
            // ended, ran into what `HoldUntil` tells of (over by now): the same song once more,
            // from where it was, and nothing in the fence about it.
            int index;
            bool go;
            lock (Gate) { index = current; go = playing; }
            if (index >= 0 && now - begun < 20_000 && Interlocked.Exchange(ref retried, 1) == 0)
            {
                double at = deck.Player.PlaybackSession.Position.TotalSeconds;
                Log(deck.Song?.Path + " would not play just after the start (" + why + "); put on once more");
                Task.Run(() => Load(index, go, double.IsNaN(at) || at < 0 ? 0 : at));
                return;
            }
            Failed(why);
        };
        return deck;
    }

    // The decoder of an .ogg, .oga, .opus or .weba file is not in this program: Windows runs it
    // in a process of its own (the Store's "Web Media Extensions"). When this program ends with
    // such a song open, that decoder goes five seconds later, and takes whatever has such a song
    // open then, playing or paused. PecoFence does just that when it starts the fence's script
    // again at once (the fence is refreshed, or PecoFence starts again): the first song would
    // stop with a decoding error. So, when this program began right after another one of it
    // ended -- its state file, written all the while a song is open, says so -- the first of
    // such songs waits until that is over. Tick counts, 0 when there is nothing to wait for.
    static long HoldUntil()
    {
        try
        {
            var written = File.GetLastWriteTimeUtc(Path.Combine(dataDir, "state.txt"));
            if ((DateTime.UtcNow - written).TotalSeconds < 7) return begun + 7000;
        }
        catch (Exception) { }
        return 0;
    }

    static bool Elsewhere(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".ogg" or ".oga" or ".opus" or ".weba";

    // Before such a song is opened: what is left of that wait, when this program began in one.
    static async Task WaitOut(string path)
    {
        if (!Elsewhere(path)) return;
        long left = holdUntil - Environment.TickCount64;
        if (left > 0) await Task.Delay((int)left);
    }

    // Looks at the two players five times a second: a player's state-change event does not come
    // in this projection, so a change is seen here. It keeps `playing` true to what the player
    // does (the media keys pause and go on without this program being told), shows the change,
    // and, once the song on plays, has the next song opened in the other player.
    static void Watch(object? _)
    {
        try
        {
            Deck? on = active, next = waiting;
            if (on is not null) Look(on);
            if (next is not null) Look(next);
            if (on is { Open: true, State: MediaPlaybackState.Playing } && next is { Song: null } && !prefetching)
                _ = OpenAhead();
        }
        catch (Exception e) { Log("watch: " + e.Message); }
    }

    static void Look(Deck deck)
    {
        if (deck.Song is null) return;
        var state = deck.Player.PlaybackSession.PlaybackState;
        long now = Environment.TickCount64;
        bool changed = state != deck.State;
        if (changed)
        {
            deck.State = state;
            deck.PausedSince = 0;
            Log($"player {deck.Number}: {state}");
        }
        if (!ReferenceEquals(deck, active)) return;
        lock (Gate)
        {
            if (state == MediaPlaybackState.Playing)
            {
                changed |= !playing;                   // gone on with from outside
                playing = true;
            }
            else if (state == MediaPlaybackState.Paused && playing)
            {
                // Paused for good: the media keys, or another program, paused it. (A song that
                // begins passes through Paused for a moment.)
                if (deck.PausedSince == 0) deck.PausedSince = now;
                else if (now - deck.PausedSince > 1000)
                {
                    playing = false;
                    changed = true;
                }
            }
            else deck.PausedSince = 0;
        }
        // A song that begins has Windows take what its file says of itself again, which leaves
        // out what was told of it before that moment (a cover read fast): it is told once more.
        if (state == MediaPlaybackState.Playing && deck.Song is { Described: true } && !deck.ToldPlaying)
        {
            deck.ToldPlaying = true;
            _ = TellWindows(deck);
        }
        if (changed) Screen();
    }

    // `deck`'s song is open: it begins where it was told to (not in its last seconds, which
    // would end at once). From here its place is written down (`SaveState`).
    static void Opened(Deck deck)
    {
        deck.Open = true;
        if (deck.Start > 1)
        {
            double all = deck.Player.NaturalDuration.TotalSeconds;
            if (!(deck.Start > all - 3)) deck.Player.Position = TimeSpan.FromSeconds(deck.Start);
            deck.Start = 0;
            TellTime(deck);
        }
        SaveState();
        if (ReferenceEquals(deck, active)) Screen();
    }

    // `deck` has nothing in it, and finds out nothing more about what it had.
    static void Empty(Deck deck)
    {
        deck.Song = null;
        deck.Open = false;
        deck.Start = 0;
        deck.Load = 0;
        deck.State = MediaPlaybackState.None;
        deck.PausedSince = 0;
        deck.ToldPlaying = false;
        try { deck.Player.Source = null; } catch (Exception) { }
    }

    // Reads `path` and puts a song on: played at once, or (`resume`) paused where it stopped
    // the time before.
    static async Task Open(string path, bool play, bool resume)
    {
        lock (Gate)
        {
            epoch++;
            prefetches++;
            current = -1;
            hIndex = -1;
            bag.Clear();
            history.Clear();
            notice = null;
            failures = 0;
            playing = false;
            scanning = true;
        }
        try { active?.Player.Pause(); } catch (Exception) { }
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

    // Puts `songs[index]` on and begins `at` seconds in. The song that was to come next is
    // usually open in the other deck by then, and the decks change places: it starts at once.
    // Else it goes into the deck that plays, which takes a few seconds; Windows is told the
    // song's name at once, and what more there is to show of it (its tags, a cover) follows in
    // `Describe`.
    static async Task Load(int index, bool play, double at)
    {
        Song song;
        int mine;
        Deck? ready;
        lock (Gate)
        {
            if (index < 0 || index >= songs.Count) return;
            mine = ++epoch;
            prefetches++;                             // what a deck was opening ahead is off
            current = index;
            song = songs[index];
            if (!song.Described) song.Sub = Subtitle("", "", song.Path);
            playing = play;
            if (play) Remember(index);
            ready = waiting is { Open: true } ahead && ReferenceEquals(ahead.Song, song) ? ahead : null;
        }
        if (ready is not null)
        {
            ChangeOver(ready, play, at);
            return;
        }
        var deck = Playing();
        // Two songs opening at once take the longer for it: what the other player was opening
        // ahead, and is not what is wanted now, is dropped.
        if (waiting is { Open: false, Song: not null } busy) Empty(busy);
        deck.Song = song;                          // the fence shows it from here on
        deck.Load = mine;
        deck.Open = false;
        deck.Start = at;
        deck.State = MediaPlaybackState.None;
        deck.PausedSince = 0;
        deck.ToldPlaying = false;
        Screen();
        try
        {
            await WaitOut(song.Path);
            if (mine != epoch) return;                 // another song was asked for meanwhile
            var file = await StorageFile.GetFileFromPathAsync(song.Path);
            if (mine != epoch) return;                 // another song was asked for meanwhile
            var item = new MediaPlaybackItem(MediaSource.CreateFromStorageFile(file));
            var properties = item.GetDisplayProperties();
            properties.Type = MediaPlaybackType.Music;
            properties.MusicProperties.Title = song.Title;
            properties.MusicProperties.Artist = song.Tags?.Artist ?? "";
            properties.MusicProperties.AlbumTitle = song.Tags?.Album ?? "";
            item.ApplyDisplayProperties(properties);
            if (mine != epoch) return;
            lock (Gate) { play = playing; }            // paused while the song loaded: it stays paused
            deck.Player.CommandManager.IsEnabled = true;
            deck.Player.Source = item;
            if (play) deck.Player.Play();
            if (!song.Described) _ = Describe(deck, file, song);
        }
        catch (Exception e)
        {
            if (mine != epoch) return;
            Skip(song, e);
            return;
        }
        Screen();
    }

    // `deck`, with its song open, becomes the one that plays; the other one is emptied and
    // opens the song after.
    static void ChangeOver(Deck deck, bool play, double at)
    {
        Deck? old;
        lock (Gate)
        {
            old = active;
            active = deck;
            waiting = old;
            failures = 0;
        }
        var player = deck.Player;
        deck.PausedSince = 0;
        player.CommandManager.IsEnabled = true;        // its media session begins
        if (at > 1) player.Position = TimeSpan.FromSeconds(at);
        if (play) player.Play();
        else player.Pause();
        if (!play) TellTime(deck);
        if (old is not null)
        {
            old.Player.CommandManager.IsEnabled = false;   // ... and the other's ended
            Empty(old);
        }
        if (deck.Song is { Described: true }) _ = TellWindows(deck);
        Screen();                                      // the next song is opened ahead once this plays
    }

    // Opens the song that comes next in the deck that is not playing, so that it starts at
    // once when asked for: what `Pick` would choose now, when that can be told (the round has
    // songs left). Nothing happens when that song is on its way there, or open, already.
    static async Task OpenAhead()
    {
        int index, ticket;
        Deck? deck;
        lock (Gate)
        {
            deck = waiting;
            if (deck is null || prefetching) return;
            index = Peek();
            if (index < 0 || ReferenceEquals(songs[index], refused)) return;
            if (ReferenceEquals(deck.Song, songs[index])) return;    // on its way there, or open
            prefetching = true;
            ticket = ++prefetches;
        }
        var song = songs[index];
        try
        {
            await WaitOut(song.Path);
            if (ticket != prefetches || !ReferenceEquals(deck, waiting)) return;
            var file = await StorageFile.GetFileFromPathAsync(song.Path);
            if (ticket != prefetches || !ReferenceEquals(deck, waiting)) return;
            var item = new MediaPlaybackItem(MediaSource.CreateFromStorageFile(file));
            var properties = item.GetDisplayProperties();
            properties.Type = MediaPlaybackType.Music;
            properties.MusicProperties.Title = song.Title;
            properties.MusicProperties.Artist = song.Tags?.Artist ?? "";
            properties.MusicProperties.AlbumTitle = song.Tags?.Album ?? "";
            item.ApplyDisplayProperties(properties);
            if (ticket != prefetches || !ReferenceEquals(deck, waiting)) return;
            deck.Song = song;
            deck.Load = ticket;
            deck.Open = false;
            deck.Start = 0;
            deck.State = MediaPlaybackState.None;
            deck.Player.Source = item;                 // opens it, and plays nothing
            if (!song.Described) _ = Describe(deck, file, song);
        }
        catch (Exception e)
        {
            Log("cannot open " + song.Path + " ahead: " + e.Message);
            Empty(deck);
        }
        finally
        {
            lock (Gate) prefetching = false;
        }
    }

    // What more there is to show of `song` than its name: the tags, and a cover. They come
    // while the song plays already (or is open ahead). The run gives way when the deck is given
    // another song meanwhile (`deck.Load`).
    static async Task Describe(Deck deck, StorageFile file, Song song)
    {
        int ticket = deck.Load;
        Tags tags;
        try
        {
            var music = await file.Properties.GetMusicPropertiesAsync();
            tags = new Tags(string.IsNullOrWhiteSpace(music.Title) ? song.Title : music.Title.Trim(),
                music.Artist?.Trim() ?? "", music.Album?.Trim() ?? "");
        }
        catch (Exception) { tags = new Tags(song.Name, "", ""); }    // no tags to read: the file's name says it
        if (deck.Load != ticket) return;

        // A picture file in the song's folder, else a picture inside the song (a file without
        // one gives Windows' note icon instead, which is no cover).
        StorageFile? picture = null;
        try
        {
            foreach (var candidate in PictureCandidates(song.Path))
            {
                if (!File.Exists(candidate)) continue;
                picture = await StorageFile.GetFileFromPathAsync(candidate);
                break;
            }
        }
        catch (Exception e) { Log("cannot read the picture next to " + song.Path + ": " + e.Message); }
        string? shown = picture?.Path;
        if (picture is null)
        {
            try
            {
                StorageItemThumbnail? thumb = await file.GetThumbnailAsync(ThumbnailMode.MusicView, 256);
                using (thumb)
                {
                    if (thumb is not null && thumb.Type == ThumbnailType.Image) shown = await KeepCover(thumb);
                }
            }
            catch (Exception e) { Log("cannot read a picture out of " + song.Path + ": " + e.Message); }
        }
        if (deck.Load != ticket) return;

        lock (Gate)
        {
            song.Tags = tags;
            song.Title = tags.Title;
            song.Sub = Subtitle(tags.Artist, tags.Album, song.Path);
            song.Described = true;
            song.Cover = shown;
        }
        if (!ReferenceEquals(deck, active)) return;
        await TellWindows(deck);
        Screen();
    }

    // The tags and the cover of the song in the playing deck, to Windows' media session: a song
    // that plays takes no more from its item, but from the player's own media controls.
    static async Task TellWindows(Deck deck)
    {
        var song = deck.Song;
        if (song?.Tags is not { } tags) return;
        try
        {
            var update = deck.Player.SystemMediaTransportControls.DisplayUpdater;
            update.Type = MediaPlaybackType.Music;
            update.MusicProperties.Title = tags.Title;
            update.MusicProperties.Artist = tags.Artist;
            update.MusicProperties.AlbumTitle = tags.Album;
            update.Thumbnail = song.Cover is null ? null : RandomAccessStreamReference.CreateFromFile(await StorageFile.GetFileFromPathAsync(song.Cover));
            update.Update();
            Log("told Windows: '" + tags.Title + "', cover " + (song.Cover is null ? "none" : song.Cover));
        }
        catch (Exception e) { Log("cannot tell Windows more about " + song.Path + ": " + e.Message); }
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
    // The cover on screen stays; the ones before it go.
    static async Task<string> KeepCover(StorageItemThumbnail thumb)
    {
        string? shown;
        int number;
        lock (Gate)
        {
            shown = active?.Song?.Cover;
            number = ++coverNumber % 10;
        }
        foreach (var old in Directory.GetFiles(baseDir, "cover-" + fenceTag + "-*"))
            if (!string.Equals(old, shown, StringComparison.OrdinalIgnoreCase)) File.Delete(old);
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

    // What `Pick` would choose now, or -1 when that depends on a round that is not drawn yet.
    // With `Gate` held.
    static int Peek()
    {
        bag.RemoveAll(i => i >= songs.Count || i == current);
        return bag.Count > 0 ? bag[^1] : -1;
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
        var deck = active;
        if (deck?.Song is null) return;
        bool live;
        lock (Gate)
        {
            live = playing;
            playing = !live;                           // `Watch` puts it right if the player does not follow
        }
        if (live)
        {
            deck.Player.Pause();
            if (deck.Open) TellTime(deck);           // not open yet: there is no place to tell
        }
        else deck.Player.Play();                     // no song in it yet: the one on its way begins as `playing` says
        Screen();
    }

    static void Seek(double fraction)
    {
        var deck = active;
        if (deck is null) return;
        double all = deck.Player.PlaybackSession.NaturalDuration.TotalSeconds;
        if (double.IsNaN(all) || all <= 0) return;
        deck.Player.Position = TimeSpan.FromSeconds(Math.Clamp(fraction, 0, 1) * all);
        TellTime(deck);
        Screen();
    }

    // Where the song in the playing deck is, to Windows' media session. The player reports that
    // by itself while the song plays, but not after a seek of ours in a paused one: Windows'
    // media flyout, and anything else that reads the session, would tell where it was before.
    static void TellTime(Deck deck)
    {
        try
        {
            var time = new SystemMediaTransportControlsTimelineProperties
            {
                StartTime = TimeSpan.Zero,
                EndTime = deck.Player.PlaybackSession.NaturalDuration,
                Position = deck.Player.Position,        // Windows notes when this was told
            };
            deck.Player.SystemMediaTransportControls.UpdateTimelineProperties(time);
        }
        catch (Exception e) { Log("cannot tell Windows where the song is: " + e.Message); }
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
            var deck = active;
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
            else if (deck?.Song is not { } song)
            {
                text.AppendLine(Plain(Words.Get("reading"), "gray"));
            }
            else
            {
                var session = deck.Player.PlaybackSession;
                // Not open yet: nothing to tell (the player may hold the song before still).
                double at = deck.Open ? session.Position.TotalSeconds : 0;
                double all = deck.Open ? session.NaturalDuration.TotalSeconds : 0;
                if (double.IsNaN(at) || at < 0) at = 0;
                if (double.IsNaN(all) || double.IsInfinity(all) || all < 0) all = 0;
                bool live = playing;

                // The song: its cover and its title; under that, in grey, the artist or the
                // folder (while it opens: that it opens), and at the end where it is and how
                // long it is. The time has a cell of a set width, so that the grey text is not
                // cut differently from one second to the next; the progress has its own row.
                var top = new List<string>();
                if (song.Cover is not null) top.Add(Cell("", ("image", song.Cover), ("height", "56"), ("width", "56")));
                top.Add(Cell(song.Title, ("fill", "true"), ("bold", "true"), ("tooltip", song.Path)));
                text.AppendLine(Cells([.. top]));
                string sub = all <= 0 ? Words.Get("opening") : song.Sub;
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
    // As that hand may write it: with the other kind of slash, in quotes. Windows' file interface
    // takes backslashes only.
    static string? ReadFolder()
    {
        try
        {
            foreach (var line in File.ReadLines(Path.Combine(baseDir, "settings.txt")))
                if (line.StartsWith("folder=", StringComparison.OrdinalIgnoreCase) && line[7..].Trim().Length > 0)
                    return Path.GetFullPath(line[7..].Trim().Trim('"').Replace('/', Path.DirectorySeparatorChar));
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

    // state.txt, in the fence's data folder: the song and the place to go on from. Written
    // every five seconds while a song is open (and when one is opened): the file's age says
    // whether a run of this program ended a moment ago (`HoldUntil`).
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
        var deck = active;
        string? track;
        lock (Gate) track = current >= 0 && current < songs.Count ? songs[current].Path : null;
        if (deck is null || track is null || !deck.Open) return;    // nothing open: what is written is still right
        double at = deck.Player.PlaybackSession.Position.TotalSeconds;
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
                File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff ", CultureInfo.InvariantCulture) + line + Environment.NewLine, new UTF8Encoding(false));
            }
        }
        catch (Exception) { }
    }
}
