using System.Text;

// Protocol 4 ("00 DD") helpers. Pure logic: no WPF / WinRT dependencies.
// Derived from the decompiled JBL Headphones app (Live 680NC / General4Control).
// See AGENTS.md for the full reference table.
static class P4
{
    // ---- Tag IDs (DeviceInfoFeature5). Sent little-endian on the wire. ----
    public const ushort
        BatteryLeft  = 0x000D, // StatusLevelSize1: bit7 = flag, bits0-6 = level (percent)
        BatteryRight = 0x000E,
        Anc          = 0x0018,
        AmbientAware = 0x0019,
        TalkThru     = 0x001A,
        SpatialMode  = 0x0021, // head-tracking fixed/tracking (not used by the buttons)
        SpatialScene = 0x0022, // Spatial Sound: Movie=1 Music=2 Game=3
        Sidetone     = 0x0023, // VoiceAware: Low=1 Mid=2 High=3
        HiRes        = 0x0028,
        SoundEffect  = 0x0029,
        HostType     = 0x002F, // app handshake: value 01
        AmbientSoundControl = 0x0049,
        EqInfoQuery  = 0x0E01, // SET with 1 byte = EQ category; device answers with EqInfo
        EqInfo       = 0x0E02, // full EQ blob (category, state, bands, name)
        EqSequence   = 0x0E03, // list of EQ blobs (inferred id, see AGENTS.md)
        SmartSwitch  = 0x100F, // 4 x uint16 LE: aac, sbc, latency, latency2
        AudioCodec   = 0x2D46;

    // ---- Header command IDs ----
    public const ushort CmdGet = 1, CmdSet = 2, CmdNotify = 3;

    /// StatusLevelSize1 value byte: (flag << 7) | (level & 0x7F).
    public static byte Level(bool on, int level) => (byte)((on ? 0x80 : 0) | (level & 0x7F));

    public static string Hex(byte[] b) => BitConverter.ToString(b).Replace('-', ' ');

    /// Builds one or more frames: 00 DD | cmd(2 LE) | count | index | size(2 LE) | payload chunk.
    public static List<byte[]> Frames(ushort cmd, byte[] payload, int chunk = 497)
    {
        chunk = Math.Max(1, chunk);
        var list = new List<byte[]>();
        int count = Math.Max(1, (payload.Length + chunk - 1) / chunk);
        for (int i = 0; i < count; i++)
        {
            int off = i * chunk, len = Math.Min(chunk, payload.Length - off);
            var f = new byte[8 + len];
            f[0] = 0x00; f[1] = 0xDD;
            f[2] = (byte)cmd; f[3] = (byte)(cmd >> 8);
            f[4] = (byte)count; f[5] = (byte)i;
            f[6] = (byte)len; f[7] = (byte)(len >> 8);
            Array.Copy(payload, off, f, 8, len);
            list.Add(f);
        }
        return list;
    }

    /// One TLV: tag(2 LE) | len(2 LE) | value.
    public static byte[] Tlv(ushort tag, params byte[] value)
    {
        var b = new byte[4 + value.Length];
        b[0] = (byte)tag; b[1] = (byte)(tag >> 8);
        b[2] = (byte)value.Length; b[3] = (byte)(value.Length >> 8);
        Array.Copy(value, 0, b, 4, value.Length);
        return b;
    }

    /// GET request (00 DD 01 00): payload is just the list of tag IDs (2 bytes each, LE).
    public static List<byte[]> Get(params ushort[] tags)
    {
        var p = new byte[tags.Length * 2];
        for (int i = 0; i < tags.Length; i++) { p[i * 2] = (byte)tags[i]; p[i * 2 + 1] = (byte)(tags[i] >> 8); }
        return Frames(CmdGet, p);
    }

    /// SET request (00 DD 02 00) with a single TLV.
    public static List<byte[]> Set(ushort tag, params byte[] value) => Frames(CmdSet, Tlv(tag, value));

    // ---- Receiving ----

    public sealed record Message(ushort Cmd, int Status, List<(ushort Tag, byte[] Value)> Tlvs, string Note);

    /// Reassembles multi-packet responses the same way the app does.
    /// Feed() returns null while waiting for more packets or for non-00DD data.
    public sealed class Reassembler
    {
        readonly SortedDictionary<int, byte[]> parts = new();

        public Message? Feed(byte[] d)
        {
            if (d.Length < 8 || d[0] != 0x00 || d[1] != 0xDD) return null;
            ushort cmd = (ushort)(d[2] | d[3] << 8);
            int count = d[4], idx = d[5], size = d[6] | d[7] << 8;
            if (size != d.Length - 8)
                return new Message(cmd, -1, new(), $"length mismatch: header says {size}, packet has {d.Length - 8}");
            var payload = d[8..];

            if (cmd == CmdSet) // SET response carries only a status code
                return new Message(cmd, payload.Length >= 2 ? payload[0] | payload[1] << 8 : -1, new(), "");
            if (cmd != CmdGet && cmd != CmdNotify)
                return new Message(cmd, -1, new(), $"unhandled command id 0x{cmd:X4}");

            if (count <= 1) parts.Clear();
            if (idx == 0) // first packet starts with a 2-byte status code
            {
                if (payload.Length < 2) return new Message(cmd, -1, new(), "first packet too short");
                int status = payload[0] | payload[1] << 8;
                payload = payload[2..];
                if (status != 0) { parts.Clear(); return new Message(cmd, status, new(), ""); }
            }
            parts[idx] = payload;
            if (parts.Count != count && !(count == 0 && parts.Count == 1)) return null; // wait for the rest

            var all = parts.Values.SelectMany(x => x).ToArray();
            parts.Clear();
            return new Message(cmd, 0, ParseTlvs(all), "");
        }
    }

    public static List<(ushort Tag, byte[] Value)> ParseTlvs(byte[] p)
    {
        var list = new List<(ushort, byte[])>();
        int i = 0;
        while (i + 4 <= p.Length)
        {
            ushort tag = (ushort)(p[i] | p[i + 1] << 8);
            int len = p[i + 2] | p[i + 3] << 8;
            if (i + 4 + len > p.Length) break; // truncated
            list.Add((tag, p[(i + 4)..(i + 4 + len)]));
            i += 4 + len;
        }
        return list;
    }

    // ---- EQ ----

    public sealed class EqEntry
    {
        public int Category;
        public int State;
        public int Bands;
        public int? Index;        // position in an EQSequence, if it came from one
        public bool Selected;     // selected flag in an EQSequence
        public string Name = "";
        public byte[] Raw = Array.Empty<byte>(); // exact EqInfo value bytes, replayed verbatim by Apply
        public string Display =>
            $"{(Index is int i ? $"#{i} " : "")}{CategoryName(Category)} (cat {Category}, {Bands} bands)" +
            $"{(Name.Length > 0 ? $" '{Name}'" : "")}{(Selected ? " *" : "")}";
    }

    /// Parses an EqInfo value: id, state, bandCount, calib(f32), sampleRate(u32), leftGain(f32),
    /// rightGain(f32), bandCount x 13 bytes, optional UTF-8 name.
    public static EqEntry? ParseEqInfo(byte[] v)
    {
        if (v.Length < 19) return null;
        int bands = v[2], end = 19 + 13 * bands;
        if (v.Length < end) return null;
        var name = v.Length > end ? Encoding.UTF8.GetString(v, end, v.Length - end).TrimEnd('\0') : "";
        return new EqEntry { Category = v[0], State = v[1], Bands = bands, Name = name, Raw = v };
    }

    /// EqSequence value: repeated [index(1), selected(1), len(2 LE), EqInfo blob].
    public static List<EqEntry> ParseEqSequence(byte[] v)
    {
        var list = new List<EqEntry>();
        int i = 0;
        while (i + 4 <= v.Length)
        {
            int index = v[i], selected = v[i + 1], len = v[i + 2] | v[i + 3] << 8;
            int start = i + 4;
            if (start + len > v.Length) break;
            var e = ParseEqInfo(v[start..(start + len)]);
            if (e != null) { e.Index = index; e.Selected = selected == 1; list.Add(e); }
            i = start + len;
        }
        return list;
    }

    static readonly Dictionary<int, string> Categories = new()
    {
        [0] = "Off", [1] = "Jazz", [2] = "Vocal", [3] = "Bass", [4] = "Rock", [5] = "Piano", [6] = "Club",
        [7] = "Studio", [8] = "Extreme Bass", [9] = "Extreme Bass 2", [10] = "Diablo", [11] = "Rock 2",
        [13] = "Pop", [14] = "Classical", [15] = "Electronic", [16] = "Podcast", [17] = "Flat",
        [80] = "Bass Boost", [81] = "Bass Cut", [82] = "High-End Boost", [83] = "Long Session", [84] = "FPS",
        [85] = "Clarity", [86] = "Cinematic", [87] = "MOBA", [88] = "RPG",
        [128] = "JBL Signature", [129] = "Relaxing", [130] = "Energetic", [131] = "Party Extreme", [132] = "Movie",
        [144] = "Natural", [145] = "Bright", [146] = "Powerful",
        [193] = "Custom EQ", [201] = "PersonifEQ", [202] = "Design EQ", [255] = "Current EQ",
    };
    public static string CategoryName(int c) => Categories.TryGetValue(c, out var n) ? n : $"cat {c}";

    // ---- Decoding for the log ----

    static readonly Dictionary<ushort, string> Names = new()
    {
        [BatteryLeft] = "Battery L", [BatteryRight] = "Battery R", [Anc] = "ANC", [AmbientAware] = "AmbientAware",
        [TalkThru] = "TalkThru", [SpatialMode] = "SpatialMode", [SpatialScene] = "SpatialScene", [Sidetone] = "VoiceAware",
        [HiRes] = "HiRes", [SoundEffect] = "SoundEffect", [AmbientSoundControl] = "AmbientSoundControl",
        [EqInfo] = "EqInfo", [EqSequence] = "EqSequence", [SmartSwitch] = "SmartSwitch", [AudioCodec] = "AudioCodec",
    };
    static readonly HashSet<ushort> StatusLevel = new()
    {
        BatteryLeft, BatteryRight, Anc, AmbientAware, TalkThru, SpatialMode, SpatialScene, Sidetone, HiRes, SoundEffect,
        AmbientSoundControl,
    };

    public static string Describe(ushort tag, byte[] v)
    {
        var name = Names.TryGetValue(tag, out var n) ? n : "tag";
        var head = $"{name} (0x{tag:X4})";
        if (v.Length == 1 && StatusLevel.Contains(tag))
        {
            int flag = v[0] >> 7, level = v[0] & 0x7F;
            var extra = tag switch
            {
                BatteryLeft or BatteryRight => $" => {level}%",
                SpatialScene => $" => {(flag == 1 ? "on" : "off")}, scene {level} ({SceneName(level)})",
                Sidetone => $" => {(flag == 1 ? "on" : "off")}, level {level} ({VoiceAwareName(level)})",
                _ => "",
            };
            return $"{head}: {v[0]:X2} flag={flag} level={level}{extra}";
        }
        if (tag == SmartSwitch && v.Length == 8)
            return $"{head}: aac={v[0] | v[1] << 8} sbc={v[2] | v[3] << 8} latency={v[4] | v[5] << 8} latency2={v[6] | v[7] << 8}";
        if (tag == EqInfo && ParseEqInfo(v) is { } e) return $"{head}: {e.Display}";
        if (tag == EqSequence) return $"{head}: {ParseEqSequence(v).Count} item(s)";
        return $"{head}: len={v.Length} {Hex(v)}";
    }

    public static string SceneName(int level) => level switch { 1 => "Movie", 2 => "Music", 3 => "Game", _ => "?" };
    public static string VoiceAwareName(int level) => level switch { 0 => "Off", 1 => "Low", 2 => "Mid", 3 => "High", _ => "?" };
}
