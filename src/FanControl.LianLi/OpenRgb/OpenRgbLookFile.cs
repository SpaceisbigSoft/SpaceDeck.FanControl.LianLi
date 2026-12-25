#if ENABLE_LIGHTING
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Logging;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Transport;

namespace FanControl.LianLi.OpenRgb;

/// <summary>
/// Keeps the screen ring looks saved through OpenRGB (SAVEMODE, its "Save to device"), one per cooler
/// by its <c>LianLi/{index}</c> id, in a small JSON file beside <c>remembered-controllers.json</c>, so
/// the plugin shows them again at the next start instead of L-Connect's. A file that is missing, locked,
/// corrupt or not what this writes is logged and taken as holding no look, and L-Connect's replay then
/// sets the ring as it would without OpenRGB. Written whole to a temporary file and then swapped in,
/// as <c>RememberedControllerFile</c> is, so a power cut mid-write leaves the previous file.
/// Any program on this PC can send SAVEMODE, as often as it likes, and the file may be the SYSTEM
/// profile's, so a save that changes nothing writes nothing, the file is written at most once every
/// <see cref="MinimumWriteGapMilliseconds"/> (a save that comes sooner is kept and written once the gap
/// is over, or before that by <see cref="Load"/>, or by <see cref="Flush"/> when the server stops), and a save
/// is logged at most once every <see cref="MinimumLineGapMilliseconds"/>, the next line counting those left out.
/// </summary>
internal sealed class OpenRgbLookFile {
    /// <summary>The file's name, in the plugin's own folder.</summary>
    public const string FileName = "openrgb-looks.json";

    /// <summary>The least time between two writes of the file.</summary>
    public const int MinimumWriteGapMilliseconds = 2000;

    /// <summary>The least time between two log lines about saving or forgetting a look.</summary>
    public const int MinimumLineGapMilliseconds = 60000;

    // Bumped when the layout changes; a file of another version is not read.
    private const int FormatVersion = 1;

    // A handful of coolers' looks are a few hundred bytes; anything near this is not this file.
    private const long MaximumBytes = 64 * 1024;

    private readonly object _gate = new object();
    private readonly string _directory;
    private readonly string _path;
    private readonly IDeviceCallClock _clock;
    private readonly Action<int, Action>? _later;

    // Under _gate. The looks as this keeps them - the file's as last read, with every save and removal
    // since - or null until the file is first read; the text the file holds as far as this knows; when
    // the file was last written; and when a line was last logged, with the lines left out since.
    // The file held something that could not be read just now, so nothing is written over it.
    private SortedDictionary<string, Galahad2RingLook>? _looks;
    private bool _unread;

    // Under _gate. What was saved, or removed (null), while the file could not be read: done to it once it can.
    private readonly Dictionary<string, Galahad2RingLook?> _waiting = new Dictionary<string, Galahad2RingLook?>(StringComparer.Ordinal);
    private string? _written;
    private long? _lastWriteMilliseconds;
    private long? _lastLineMilliseconds;
    private int _linesLeftOut;

    // Under _gate. Whether a write of the looks kept is on its way (_later).
    private bool _lateWriteAsked;

    /// <summary>
    /// Keep the looks in a file in <paramref name="directory"/>, timing writes and log lines by
    /// <paramref name="clock"/>. <paramref name="later"/> runs an action after a number of milliseconds, for
    /// the save that came too soon after a write; without it such a save waits for the next one, a load or a flush.
    /// </summary>
    public OpenRgbLookFile(string directory, IDeviceCallClock clock, Action<int, Action>? later = null) {
        _directory = directory ?? throw new ArgumentNullException(nameof(directory));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _path = Path.Combine(directory, FileName);
        _later = later;
    }

    /// <summary>The file beside the plugin's log, under the local application data of the account that runs FanControl.</summary>
    public static OpenRgbLookFile Machine => new OpenRgbLookFile(
        PluginDataFolder.Current,
        StopwatchDeviceCallClock.Instance,
        RunLater);

    /// <summary>The file the looks are kept in.</summary>
    public string FilePath => _path;

    /// <summary>
    /// Every saved look, by cooler id, read from the file again after writing any save still kept; empty
    /// when there is none or the file cannot be used (logged). A look not in the file yet, because the
    /// file could not be written or read, is among them.
    /// </summary>
    public IReadOnlyDictionary<string, Galahad2RingLook> Load(ILog log) {
        if (log is null) {
            throw new ArgumentNullException(nameof(log));
        }

        lock (_gate) {
            WriteKept(log, paced: false);
            return new Dictionary<string, Galahad2RingLook>(ReadAgain(log, paced: false), StringComparer.Ordinal);
        }
    }

    /// <summary>Keep <paramref name="look"/> as cooler <paramref name="id"/>'s, beside the others; a failure is logged.</summary>
    public void Save(string id, Galahad2RingLook look, ILog log) {
        if (id is null) {
            throw new ArgumentNullException(nameof(id));
        }

        if (look is null) {
            throw new ArgumentNullException(nameof(look));
        }

        if (log is null) {
            throw new ArgumentNullException(nameof(log));
        }

        lock (_gate) {
            SortedDictionary<string, Galahad2RingLook> looks = Looks(log);
            looks[id] = look;
            if (_unread) {
                _waiting[id] = look;
            }

            WriteWhenDue(looks, log, "the screen ring's " + look.Mode + " look for " + id + " is saved in ", "the screen ring's look for " + id + " could not be saved to ");
        }
    }

    /// <summary>
    /// Forget cooler <paramref name="id"/>'s look, keeping the others, so L-Connect's is replayed for it
    /// at the next start; nothing is written when none is saved for it, and a failure is logged.
    /// </summary>
    public void Remove(string id, ILog log) {
        if (id is null) {
            throw new ArgumentNullException(nameof(id));
        }

        if (log is null) {
            throw new ArgumentNullException(nameof(log));
        }

        lock (_gate) {
            SortedDictionary<string, Galahad2RingLook> looks = Looks(log);
            if (_unread) {
                _ = looks.Remove(id);
                _waiting[id] = null;
                Note(log, "OpenRGB: the screen ring's look for " + id + " could not be forgotten in " + _path + ": it could not be read just now, and is tried again later");
                return;
            }

            if (!looks.Remove(id)) {
                Note(log, "OpenRGB: no screen ring look was saved for " + id + "; L-Connect's look is replayed at the next start");
                return;
            }

            WriteWhenDue(looks, log, "the screen ring's look for " + id + " is forgotten, so L-Connect's is replayed at the next start: ", "the screen ring's look for " + id + " could not be forgotten in ");
        }
    }

    /// <summary>Write any save still kept, however recently the file was written; a failure is logged.</summary>
    public void Flush(ILog log) {
        if (log is null) {
            throw new ArgumentNullException(nameof(log));
        }

        lock (_gate) {
            WriteKept(log, paced: false);
        }
    }

    /// <summary>
    /// Run <paramref name="action"/> on a thread of the pool after <paramref name="milliseconds"/>. An
    /// exception stays in the task, so it never ends FanControl's process.
    /// </summary>
    internal static void RunLater(int milliseconds, Action action)
        => _ = Task.Delay(milliseconds).ContinueWith(_ => action(), TaskScheduler.Default);

    /// <summary>The text this writes for <paramref name="looks"/>.</summary>
    internal static string Format(IEnumerable<KeyValuePair<string, Galahad2RingLook>> looks) {
        var json = new StringBuilder();
        json.Append("{\"version\":").Append(FormatVersion.ToString(CultureInfo.InvariantCulture)).Append(",\"rings\":[");
        bool first = true;
        foreach (KeyValuePair<string, Galahad2RingLook> entry in looks) {
            json.Append(first ? string.Empty : ",");
            first = false;
            Galahad2RingLook look = entry.Value;
            json.Append("{\"id\":").Append(Quote(entry.Key))
                .Append(",\"mode\":").Append(Quote(look.Mode.ToString()))
                .Append(",\"speed\":").Append(look.Speed.ToString(CultureInfo.InvariantCulture))
                .Append(",\"brightness\":").Append(look.Brightness.ToString(CultureInfo.InvariantCulture))
                .Append(",\"direction\":").Append(look.Direction.ToString(CultureInfo.InvariantCulture))
                .Append(",\"colors\":[")
                .Append(string.Join(",", look.Colors.Select(c => string.Format(CultureInfo.InvariantCulture, "[{0},{1},{2}]", c.R, c.G, c.B))))
                .Append("]}");
        }

        return json.Append("]}").ToString();
    }

    /// <summary>The looks in a parsed file; anything this does not write throws <see cref="FormatException"/>.</summary>
    internal static IReadOnlyDictionary<string, Galahad2RingLook> Parse(JsonValue root) {
        if (root.Member("version")?.AsInt() != FormatVersion) {
            throw new FormatException("not a version " + FormatVersion + " file");
        }

        var looks = new Dictionary<string, Galahad2RingLook>(StringComparer.Ordinal);
        foreach (JsonValue entry in root.Member("rings")?.Elements ?? Array.Empty<JsonValue>()) {
            string id = entry.Member("id")?.AsString() ?? throw new FormatException("a look without its cooler's id");
            if (!Enum.TryParse(entry.Member("mode")?.AsString(), out Galahad2RingMode mode) || !Enum.IsDefined(typeof(Galahad2RingMode), mode)) {
                throw new FormatException("a look of a mode the ring does not have");
            }

            var colors = new List<RgbColor>();
            foreach (JsonValue color in entry.Member("colors")?.Elements ?? Array.Empty<JsonValue>()) {
                IReadOnlyList<JsonValue> rgb = color.Elements;
                if (rgb.Count != 3) {
                    throw new FormatException("a colour that is not R, G, B");
                }

                colors.Add(new RgbColor(Channel(rgb[0]), Channel(rgb[1]), Channel(rgb[2])));
            }

            try {
                looks[id] = new Galahad2RingLook(mode, Level(entry, "speed"), Level(entry, "brightness"), Level(entry, "direction"), colors);
            } catch (ArgumentException ex) {
                throw new FormatException("a look the ring cannot show: " + ex.Message, ex);
            }
        }

        return looks;
    }

    // Caller holds _gate. The looks as this keeps them, reading the file the first time.
    private SortedDictionary<string, Galahad2RingLook> Looks(ILog log) => _unread || _looks is null ? ReadAgain(log, paced: true) : _looks;

    // Caller holds _gate. The looks after reading the file: what it holds, with whatever was changed while it
    // could not be read. What is known already stays when the file cannot be read now, or lacks a save that
    // could not be written.
    private SortedDictionary<string, Galahad2RingLook> ReadAgain(ILog log, bool paced) {
        bool known = !_unread && _looks != null;
        bool unsaved = known && Format(_looks!) != _written; // _looks is not null where known
        IReadOnlyDictionary<string, Galahad2RingLook> read = Read(log, paced);
        if (known && (_unread || unsaved)) {
            _unread = false;
            return _looks!;
        }

        if (_unread) {
            return _looks ??= new SortedDictionary<string, Galahad2RingLook>(StringComparer.Ordinal);
        }

        SortedDictionary<string, Galahad2RingLook> looks = Remember(read);
        foreach (KeyValuePair<string, Galahad2RingLook?> change in _waiting) {
            if (change.Value is Galahad2RingLook look) {
                looks[change.Key] = look;
            } else {
                _ = looks.Remove(change.Key);
            }
        }

        _waiting.Clear();
        return looks;
    }

    // Caller holds _gate. What was read is what the file holds now.
    private SortedDictionary<string, Galahad2RingLook> Remember(IReadOnlyDictionary<string, Galahad2RingLook> read) {
        var looks = new SortedDictionary<string, Galahad2RingLook>(read.ToDictionary(e => e.Key, e => e.Value), StringComparer.Ordinal);
        _looks = looks;
        _written = Format(looks);
        return looks;
    }

    // Caller holds _gate. Write the looks unless the file holds them already, or was written too
    // recently, in which case they are kept for a later write.
    private void WriteWhenDue(SortedDictionary<string, Galahad2RingLook> looks, ILog log, string written, string failed) {
        string text = Format(looks);
        if (text == _written) {
            return;
        }

        if (_unread) {
            // Another program holds the file: written now, it would lose what it holds of other coolers.
            Note(log, "OpenRGB: " + failed + _path + ": it could not be read just now, so it is left as it is and tried again later");
            return;
        }

        long now = _clock.NowMilliseconds;
        if (_lastWriteMilliseconds is long last && now - last < MinimumWriteGapMilliseconds) {
            // FanControl may be ended without a Close, so what is kept does not wait for the next save.
            if (_later != null && !_lateWriteAsked) {
                _lateWriteAsked = true;
                _later((int)(last + MinimumWriteGapMilliseconds - now), () => WriteLate(log));
            }

            return;
        }

        Write(text, now, log, written, failed);
    }

    // The write gap after a save that came too soon is over.
    private void WriteLate(ILog log) {
        lock (_gate) {
            _lateWriteAsked = false;
            WriteKept(log, paced: true);
        }
    }

    // Caller holds _gate. Write the looks kept since the last write, if any; its line is logged however
    // recent the last one is unless paced, which a write that any program's saves can bring about is.
    private void WriteKept(ILog log, bool paced) {
        if (_unread && _waiting.Count > 0) {
            _ = ReadAgain(log, paced: true);
        }

        if (_looks is null || _unread) {
            return;
        }

        string text = Format(_looks);
        if (text == _written) {
            return;
        }

        if (!paced) {
            _lastLineMilliseconds = null;
        }

        Write(text, _clock.NowMilliseconds, log, "the screen ring looks saved meanwhile are written to ", "the screen ring looks saved meanwhile could not be written to ");
    }

    // Caller holds _gate. The whole file to a temporary one, then swapped in; each message ends with the path.
    private void Write(string text, long now, ILog log, string written, string failed) {
        _lastWriteMilliseconds = now;
        string temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try {
            Directory.CreateDirectory(_directory);

            // FanControl may run as SYSTEM or elevated, so a link put here would have it write somewhere
            // else: neither the folder nor the file may be one, and the temporary file must be new.
            RefuseLink(_directory);
            if (File.Exists(_path)) {
                RefuseLink(_path);
            }

            byte[] bytes = new UTF8Encoding(false).GetBytes(text);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                stream.Write(bytes, 0, bytes.Length);
            }

            if (File.Exists(_path)) {
                File.Replace(temporary, _path, null);
            } else {
                File.Move(temporary, _path);
            }

            _written = text;
            Note(log, "OpenRGB: " + written + _path);
        } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) {
            Note(log, "OpenRGB: " + failed + _path + ": " + ex.Message);
            DeleteTemporary(temporary, log);
        }
    }

    private static void RefuseLink(string path) {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) == FileAttributes.ReparsePoint) {
            throw new IOException(path + " is a link, so nothing is written through it");
        }
    }

    // Each write has a temporary file of its own name, so one a failed swap left is not written over later.
    private void DeleteTemporary(string temporary, ILog log) {
        try {
            File.Delete(temporary);
        } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) {
            Note(log, "OpenRGB: " + temporary + " could not be deleted: " + ex.Message);
        }
    }

    // Caller holds _gate. A line about a save, unless one was logged too recently; the next one logged
    // says how many were left out.
    private void Note(ILog log, string line) {
        long now = _clock.NowMilliseconds;
        if (_lastLineMilliseconds is long last && now - last < MinimumLineGapMilliseconds) {
            _linesLeftOut++;
            return;
        }

        _lastLineMilliseconds = now;
        log.Write(_linesLeftOut == 0
            ? line
            : line + " (" + _linesLeftOut.ToString(CultureInfo.InvariantCulture) + " earlier line(s) about saved looks left out)");
        _linesLeftOut = 0;
    }

    // Caller holds _gate.
    private IReadOnlyDictionary<string, Galahad2RingLook> Read(ILog log, bool paced) {
        _unread = false;
        try {
            if (!File.Exists(_path)) {
                return new Dictionary<string, Galahad2RingLook>();
            }

            if (new FileInfo(_path).Length > MaximumBytes) {
                throw new FormatException("the file is larger than " + MaximumBytes + " bytes");
            }

            return Parse(JsonValue.Parse(File.ReadAllText(_path, Encoding.UTF8)));
        } catch (Exception ex) when (ex is FormatException || ex is IOException || ex is UnauthorizedAccessException) {
            // A file that is not one of ours is replaced by the next save; one held for now is not.
            _unread = !(ex is FormatException);
            string line = "OpenRGB: no saved screen ring look read from " + _path + " (" + ex.Message + "); L-Connect's look is replayed instead";

            // A save any program can ask for, as often as it likes, reads again until it succeeds.
            if (paced) {
                Note(log, line);
            } else {
                log.Write(line);
            }

            return new Dictionary<string, Galahad2RingLook>();
        }
    }

    private static int Level(JsonValue entry, string name)
        => entry.Member(name)?.AsInt() ?? throw new FormatException("a look without its " + name);

    private static byte Channel(JsonValue value) {
        int? channel = value.AsInt();
        if (channel is null || channel < 0 || channel > 255) {
            throw new FormatException("a colour channel outside 0 to 255");
        }

        return (byte)channel.Value;
    }

    // A JSON string; the ids and mode names are plain ASCII, so only quotes and backslashes are escaped.
    private static string Quote(string text) => "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
}
#endif
