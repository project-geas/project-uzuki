// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json.Nodes;

namespace Wol.Games.Saga.Installation;

/// <summary>
/// An effect of the retail game, as the file of the disc holds it: the lines it runs, the tracks that drive them and
/// the pictures its particles are drawn with.
/// </summary>
/// <remarks>
/// The file is a container of chunks, and the chunk of the script holds a table of sixteen-bit words. Every reference
/// in that table is the index of a word of it, so the effect is read by following those indexes: the scheduler record
/// names the lines, a line names its tracks, and a track names its keys.
/// </remarks>
public sealed class RetailEffect
{
    /// <summary>The size of the header of a chunk of the retail's own files.</summary>
    private const int Header = 0x40;

    /// <summary>The kind of the chunk that holds the script of an effect.</summary>
    private const int ScriptKind = 5;

    /// <summary>The kind of the chunk that holds a picture of an effect.</summary>
    private const int PictureKind = 4;

    /// <summary>The other kind of the chunk that holds a picture of an effect.</summary>
    private const int PackedPictureKind = 7;

    /// <summary>The kind of the chunk that holds the colours of a picture.</summary>
    private const int ColourKind = 3;

    /// <summary>The kind of the chunk that holds a model a particle is drawn as (a .lex).</summary>
    private const int ModelKind = 6;

    /// <summary>The kind of the chunk that holds the texture sheet of such a model (a .xtx).</summary>
    private const int SheetKind = 9;

    /// <summary>The number the retail's table of the effects names a picture by when it names none.</summary>
    private const int None = 0xffff;

    /// <summary>
    /// A hundredth of a unit of the place of the scene: the unit the retail counts the distances of an effect in.
    /// </summary>
    private const float Hundredth = 0.01f;

    /// <summary>The frame that ends a list of keys, of pictures or of commands.</summary>
    private const int End = 0x400;

    /// <summary>The opcode that runs one scheduler record.</summary>
    private const int Effect = 60;

    /// <summary>The opcode that runs one of a list of scheduler records.</summary>
    private const int Effect2 = 61;

    /// <summary>The opcode that runs two scheduler records.</summary>
    private const int Effect3 = 62;

    /// <summary>The shape of the keys of a track.</summary>
    private enum Shape
    {
        /// <summary>The track holds a single number, and no keys.</summary>
        Number,
        /// <summary>The keys of the track are a frame, a value and a jump.</summary>
        Key3,
        /// <summary>The keys of the track are a frame, three values and a jump.</summary>
        Key5,
        /// <summary>The track holds the pictures the particles of the line wear.</summary>
        Animation,
    }

    /// <summary>
    /// The tracks the whole effect shares, with the number of the words each of them keeps before its keys: the place
    /// the particles start at, the volume they start in, the place they go to, the volume they go to, the direction
    /// they go in, their speed, the light they cast, how many of them are made at a time, how many frames lie between
    /// two of them, and the pictures they wear.
    /// </summary>
    private static readonly (int Prefix, Shape Shape)[] Globals =
    {
        (4, Shape.Key5), (2, Shape.Key5), (4, Shape.Key5), (2, Shape.Key5), (4, Shape.Key5),
        (2, Shape.Key3), (4, Shape.Key5), (0, Shape.Key3), (0, Shape.Key3), (0, Shape.Animation),
    };

    /// <summary>
    /// The tracks the particles of a line share, with the number of the words each of them keeps before its keys: the
    /// life of a particle, the frames it may live longer, its size, its turn, its colour, how opaque it is, how large
    /// it is, the value it carries and the light it casts.
    /// </summary>
    private static readonly (int Prefix, Shape Shape)[] Locals =
    {
        (1, Shape.Number), (1, Shape.Number), (4, Shape.Key5), (4, Shape.Key5), (0, Shape.Key5),
        (2, Shape.Key3), (0, Shape.Key5), (0, Shape.Key3), (0, Shape.Key5),
    };

    /// <summary>The effect's name, as the retail names it ("ef10001").</summary>
    public string Name { get; }

    /// <summary>The slots of the effect, in the order the scheduler record names them.</summary>
    public IReadOnlyList<Slot> Slots { get; }

    /// <summary>The pictures the particles of the effect are drawn with.</summary>
    public IReadOnlyList<Picture> Pictures { get; }

    /// <summary>The models the particles of the effect are drawn as.</summary>
    public IReadOnlyList<Model> Models { get; }

    /// <summary>
    /// A slot of the effect: the frame it starts at and the lines it makes.
    /// </summary>
    public sealed class Slot
    {
        /// <summary>The frame the slot starts at.</summary>
        public int Start { get; init; }
        /// <summary>The lines the slot makes, in the order the command list names them.</summary>
        public IReadOnlyList<Line> Lines { get; init; } = Array.Empty<Line>();
    }

    /// <summary>
    /// A line of the effect: the frames it runs for, the tracks that drive it and the pictures its particles wear.
    /// </summary>
    public sealed class Line
    {
        /// <summary>The frame the line starts at, counted from the frame its slot started.</summary>
        public int Start { get; init; }
        /// <summary>The frame the line ends at, counted from the frame its slot started.</summary>
        public int End { get; init; }
        /// <summary>Whether the line goes on while it has particles.</summary>
        public int Count { get; init; }
        /// <summary>The flags the scheduler record gives the line.</summary>
        public int Flags { get; init; }
        /// <summary>
        /// The line of the same slot whose particles this one starts from (the scheduler record's fourth word), or -1:
        /// such a line makes its particles once for each living particle of that one, where it stands and along its
        /// way (sefExecLineGlobalData, sefGetPoint and sefGetSpeed's mode 4).
        /// </summary>
        public int Parent { get; set; } = -1;
        /// <summary>The gravity of the line, as the retail counts it.</summary>
        public int Gravity { get; init; }
        /// <summary>The collision of the line, as the retail counts it.</summary>
        public int Collision { get; init; }
        /// <summary>The height of the ground of the line, as the retail counts it.</summary>
        public int Height { get; init; }
        /// <summary>The track of the place the particles start at.</summary>
        public Track Position { get; set; } = new();
        /// <summary>The track of the volume the particles start in.</summary>
        public Track Volume { get; set; } = new();
        /// <summary>The track of the place the particles go to.</summary>
        public Track Target { get; set; } = new();
        /// <summary>The track of the volume the particles go to.</summary>
        public Track TargetVolume { get; set; } = new();
        /// <summary>The track of the direction the particles go in.</summary>
        public Track Direction { get; set; } = new();
        /// <summary>The track of the speed the particles go at.</summary>
        public Track Speed { get; set; } = new();
        /// <summary>The track of the light the particles cast.</summary>
        public Track Light { get; set; } = new();
        /// <summary>The track of how many particles the line makes at a time.</summary>
        public Track Particles { get; set; } = new();
        /// <summary>The track of how many frames lie between two emissions.</summary>
        public Track Interval { get; set; } = new();
        /// <summary>The number of frames a particle of the line lives.</summary>
        public int Life { get; set; }
        /// <summary>The number of frames a particle of the line may live longer.</summary>
        public int Extra { get; set; }
        /// <summary>The track of how big the particles of the line are, in sixty-fourths.</summary>
        public Track Scale { get; set; } = new();
        /// <summary>The track of how the particles of the line are turned.</summary>
        public Track Rotation { get; set; } = new();
        /// <summary>The track of the colour of the particles of the line.</summary>
        public Track Colour { get; set; } = new();
        /// <summary>The track of the opacity of the particles of the line.</summary>
        public Track Alpha { get; set; } = new();
        /// <summary>
        /// The blend the particles of the line are drawn with, as the engine names it ("mix", "add" or "subtract").
        /// </summary>
        public string Blend { get; set; } = "mix";
        /// <summary>
        /// The track of where the picture of the particles of the line is put, in hundredths of a unit of the place.
        /// </summary>
        public Track Size { get; set; } = new();
        /// <summary>The track of the value the particles of the line carry.</summary>
        public Track Value { get; set; } = new();
        /// <summary>The track of the light a particle of the line casts.</summary>
        public Track PointLight { get; set; } = new();
        /// <summary>The pictures the particles of the line wear, and how long each of them is worn.</summary>
        public IReadOnlyList<Worn> Worn { get; set; } = Array.Empty<Worn>();
    }

    /// <summary>A picture the particles of a line wear.</summary>
    public sealed class Worn
    {
        /// <summary>The frames the picture is worn for.</summary>
        public int Time { get; init; }
        /// <summary>The reference the script names the picture by.</summary>
        public int Picture { get; init; }
        /// <summary>The reference the script names the colour table of the picture by.</summary>
        public int Colours { get; init; }
        /// <summary>The chunk of the picture in the file of the effect, when the reference names one of it.</summary>
        public int Image { get; set; } = None;
        /// <summary>The chunk of the colour table in the file of the effect, when the reference names one of it.</summary>
        public int Table { get; set; } = None;
        /// <summary>The record the picture gives way to: -1 for the next one, -2 to stop, or the record to hold at.</summary>
        public int Jump { get; init; } = -1;
    }

    /// <summary>
    /// A track of a line: the keys it holds, each a frame and a value, and the numbers the retail keeps beside it.
    /// </summary>
    /// <remarks>
    /// The retail reads the frames and the values of a key as signed sixteen-bit words, so a value of 65508 is
    /// minus twenty-eight.
    /// </remarks>
    public sealed class Track
    {
        /// <summary>The numbers the retail keeps before the keys of the track.</summary>
        public IReadOnlyList<int> Prefix { get; init; } = Array.Empty<int>();
        /// <summary>The keys of the track: a frame and a value, or a frame and three values.</summary>
        public IReadOnlyList<Key> Keys { get; init; } = Array.Empty<Key>();
        /// <summary>The pictures the track holds, when it is the track of them.</summary>
        public IReadOnlyList<Worn> Animation { get; init; } = Array.Empty<Worn>();
    }

    /// <summary>A key of a track: the frame it holds and the value it gives.</summary>
    public sealed record Key(int Frame, int[] Value, int Jump);

    /// <summary>
    /// A model a particle is drawn as in place of a picture (sefDrawParticleList's third pass, svDrawModel): a worn
    /// reference that names a model chunk, with the reference of its colours naming the model's texture sheet.
    /// </summary>
    public sealed class Model
    {
        /// <summary>The reference the worn pictures name the model by. Its sheet is the first the effect puts on it.</summary>
        public int Id { get; init; }
        /// <summary>
        /// The actor asset the installation holds the model as: a model of a bank is held once for every effect that
        /// wears it, under the bank's list, its chunk and its sheet's chunk; a model of the effect's own file under the effect.
        /// </summary>
        public string Asset { get; init; } = "";
        /// <summary>The model's file (.lex), as the chunk holds it.</summary>
        public byte[] Lex { get; init; } = Array.Empty<byte>();
        /// <summary>The model's texture sheet (.xtx), or null when the reference of its colours names none.</summary>
        public byte[]? Sheet { get; init; }
    }

    /// <summary>A picture of an effect, with the colours of its pixels.</summary>
    public sealed class Picture
    {
        /// <summary>The chunk of the picture in the file of the effect.</summary>
        public int Id { get; init; }
        /// <summary>The chunk of the colour table of the picture.</summary>
        public int Colours { get; init; }
        /// <summary>The width of the picture.</summary>
        public int Width { get; init; }
        /// <summary>The height of the picture.</summary>
        public int Height { get; init; }
        /// <summary>
        /// The size of the picture in the place of the scene. The retail counts the small distances of an effect in
        /// hundredths of a unit of the place — the speed of a particle, the place its picture is put — and it counts
        /// the pictures of an effect the same way: a picture of sixty-four pixels is sixty-four hundredths of a unit,
        /// so a puff of smoke about as wide as a character.
        /// </summary>
        public Vector2 Size => new(Width * Hundredth, Height * Hundredth);
        /// <summary>The pixels of the picture, four bytes each.</summary>
        public byte[] Pixels { get; init; } = Array.Empty<byte>();
    }

    /// <summary>
    /// A camera an effect may drive the battle's camera by (the scheduler record's camera table; sdvSelectCamera,
    /// sdvProgressPrm): the chance of it in hundredths, and the keys of its eye, of the point it looks at and of its
    /// lens, each key the words the retail keeps for it — the eye's and the target's twelve (frame; path and curve;
    /// three values and the kind of the point; three values and the kind of its offset), the lens's four (frame, a
    /// word, the field of view in degrees, the bank in degrees), the shake's six (frame, the angles it shakes, its
    /// size, its period, the steps it holds and the steps it dies down over). Each list ends before its key at frame
    /// 0x400.
    /// </summary>
    public sealed record Camera(int Weight, IReadOnlyList<int[]> Eye, IReadOnlyList<int[]> Target, IReadOnlyList<int[]> Lens, IReadOnlyList<int[]> Shake);

    /// <summary>
    /// The cameras the effect's record offers, five places (a place may hold none): a roll of a hundred picks the first
    /// place whose share it falls in, and a boss's effect takes the fifth when it holds one.
    /// </summary>
    public IReadOnlyList<Camera?> Cameras { get; }

    private RetailEffect(string name, IReadOnlyList<Slot> slots, IReadOnlyList<Picture> pictures, IReadOnlyList<Model> models, IReadOnlyList<Camera?> cameras)
    {
        Name = name;
        Slots = slots;
        Pictures = pictures;
        Models = models;
        Cameras = cameras;
    }

    /// <summary>The scheduler record the script runs: the first command's, or the variant's place in an EFFECT2 list.</summary>
    private static int Record(ushort[] words, int variant)
    {
        if (words.Length < 10) return -1;
        int record = words[8] switch
        {
            Effect => words[9],
            // The list's length, then its records.
            Effect2 => variant < words[9] && 10 + variant < words.Length ? words[10 + variant] : -1,
            Effect3 => words[10],
            _ => -1,
        };
        return record < words.Length ? record : -1;
    }

    /// <summary>The cameras of the record's camera table (its second word), none when it has no table.</summary>
    private static IReadOnlyList<Camera?> ReadCameras(ushort[] words, int variant)
    {
        int record = Record(words, variant);
        if (record < 0 || record + 1 >= words.Length || words[record + 1] == None) return Array.Empty<Camera?>();
        int table = words[record + 1];
        var cameras = new Camera?[5];
        for (int place = 0; place < 5 && table + 2 * place + 1 < words.Length; place++)
        {
            int at = words[table + 2 * place];
            if (at == None || at + 4 >= words.Length) continue;
            IReadOnlyList<int[]> Keys(int track, int length)
            {
                var keys = new List<int[]>();
                int key = words[at + track];
                if (key == None) return keys;
                for (; key + length <= words.Length && (short)words[key] is >= 0 and < 0x400; key += length)
                {
                    var values = new int[length];
                    for (int i = 0; i < length; i++) values[i] = (short)words[key + i];
                    keys.Add(values);
                }
                return keys;
            }
            cameras[place] = new Camera(words[table + 2 * place + 1], Keys(0, 12), Keys(1, 12), Keys(2, 4), Keys(3, 6));
        }
        return cameras;
    }

    /// <summary>
    /// Reads an effect from the bytes of its file: the slots it runs, the lines they make and the pictures the
    /// particles of the lines wear.
    /// </summary>
    /// <param name="data">The bytes of the file of the effect.</param>
    /// <param name="name">The effect's name, as the retail names it ("ef10001").</param>
    /// <param name="banks">
    /// The banks of pictures the game loads, by the number of their list (sresDataMapping, <see cref="ListOf"/>): a
    /// picture the effect's own file does not hold is looked up in the bank of the list its reference chooses, and
    /// kept under its whole reference.
    /// </param>
    /// <param name="variant">
    /// Which of the effects a shared file holds: a script that opens on a list of scheduler records runs the record
    /// at this place in the list (the retail's effects 2600 to 2611 all run def001.esd, the first its record 0).
    /// </param>
    /// <summary>The list of the common bank (default.esp), of the effect's own pack, of the other bank and of the field's (cf_def.esp).</summary>
    public const int CommonList = 0, OwnList = 2, OtherList = 14, FieldList = 15;

    /// <summary>
    /// The effects that dim the battle while they play (scSetAmbient as a script's EFFECT starts one, and
    /// sdvSetAmbStateSub): those srsAnalyzeEftNo counts as kind 14, and 2853, but none of 2300 to 2481. srsAnalyzeEftNo
    /// counts by ranges: 2600 to 2661 kind 0, 2800 to 2999 kind 2, 600 to 999 kind 15, 1000 to 1999 kind 16, 2000 to 2218
    /// kind 14; then the twelve characters' rows of the table at 0x411208 (the character and four ranges: its techniques
    /// kind 2, its specials and its combos kind 14, its decorations kind 2); then the 161 rows of the table at 0x4112e0
    /// (a number and a range: kind 11 below number 0x97 or from effect 2680, else 14). Anything else is kind 14.
    /// </summary>
    public static IEnumerable<int> Dimming(RetailExecutable executable)
    {
        var characters = new short[12][];
        for (int row = 0; row < 12; row++)
        {
            characters[row] = new short[9];
            byte[] words = executable.Data(0x411208 + (uint)row * 18, 18);
            for (int i = 0; i < 9; i++) characters[row][i] = BitConverter.ToInt16(words, i * 2);
        }
        var others = new short[161][];
        for (int row = 0; row < 161; row++)
        {
            others[row] = new short[3];
            byte[] words = executable.Data(0x4112e0 + (uint)row * 6, 6);
            for (int i = 0; i < 3; i++) others[row][i] = BitConverter.ToInt16(words, i * 2);
        }
        int Kind(int effect)
        {
            if (effect - 1 >= 0xbff || effect >= 0xbe2) return 14;
            if (effect is >= 2600 and <= 2661) return 0;
            if (effect is >= 2800 and <= 2999) return 2;
            if (effect is >= 600 and <= 999) return 15;
            if (effect is >= 2200 and <= 2217) return 14;
            if (effect is >= 1000 and <= 1999) return 16;
            if (effect is >= 2000 and <= 2218) return 14;
            foreach (short[] row in characters)
            {
                if (effect >= row[1] && effect <= row[2]) return 2;
                if (effect >= row[3] && effect <= row[4]) return 14;
                if (effect >= row[5] && effect <= row[6]) return 14;
                if (effect >= row[7] && effect <= row[8]) return 2;
            }
            foreach (short[] row in others)
                if (effect >= row[1] && effect <= row[2])
                    return row[0] < 0x97 || effect >= 0xa78 ? 11 : 14;
            return 14;
        }
        for (int effect = 1; effect < 0xc00; effect++)
            if ((Kind(effect) == 14 || effect == 2853) && effect is not (>= 2300 and <= 2481)) yield return effect;
    }

    /// <summary>
    /// The list a picture's reference looks in, by the flags of its high byte (svGetImageListItem): 0x100 the common
    /// bank, 0x200, 0x400 and 0x1000 the effect's own pack, 0x800 the field's bank, and none of them the other bank.
    /// The low byte is the picture's number in it.
    /// </summary>
    public static int ListOf(int reference) =>
        (reference & 0x100) != 0 ? CommonList
        : (reference & 0x600) != 0 ? OwnList
        : (reference & 0x800) != 0 ? FieldList
        : (reference & 0x1000) != 0 ? OwnList
        : OtherList;

    public static RetailEffect Read(byte[] data, string name, IReadOnlyDictionary<int, byte[]>? banks = null, int variant = 0)
    {
        ushort[] words = Array.Empty<ushort>();
        var pictures = new Dictionary<int, (int Width, int Height, int Bits, byte[] Data)>();
        var colours = new Dictionary<int, byte[]>();
        var lexes = new Dictionary<int, byte[]>();
        var sheets = new Dictionary<int, byte[]>();
        foreach (Chunk chunk in Chunks(data))
        {
            switch (chunk.Kind)
            {
                case ScriptKind:
                    words = chunk.Data.Length / 2 == 0 ? Array.Empty<ushort>() : ToWords(chunk.Data);
                    break;
                case PictureKind:
                case PackedPictureKind:
                    pictures[chunk.Id] = (chunk.Width, chunk.Height, chunk.Bits, chunk.Data);
                    break;
                case ColourKind:
                    colours[chunk.Id] = chunk.Data;
                    break;
                case ModelKind:
                    lexes[chunk.Id] = chunk.Data;
                    break;
                case SheetKind:
                    sheets[chunk.Id] = Sheet(chunk.Data);
                    break;
            }
        }
        var slots = ReadSlots(words, variant);
        var banked = new Dictionary<int, (Dictionary<int, (int Width, int Height, int Bits, byte[] Data)> Pictures, Dictionary<int, byte[]> Colours, Dictionary<int, byte[]> Lexes, Dictionary<int, byte[]> Sheets)>();
        var worn3d = new List<Model>();
        var modelled = new HashSet<int>();
        // The pictures the particles wear are the ones the script names by a reference to the file of the effect, or
        // to a bank the battle loads.
        var drawn = new List<Picture>();
        var seen = new HashSet<int>();
        foreach (Slot slot in slots)
            foreach (Line line in slot.Lines)
                foreach (Worn worn in line.Worn)
                {
                    // A reference that names a model of the effect's own file draws the particle as that model.
                    if (worn.Image != None && lexes.TryGetValue(worn.Image, out var ownLex))
                    {
                        if (modelled.Add(worn.Image))
                            worn3d.Add(new Model { Id = worn.Image, Asset = $"effect/{name}/model{worn.Image}-{worn.Table}", Lex = ownLex, Sheet = worn.Table != None ? sheets.GetValueOrDefault(worn.Table) : null });
                        continue;
                    }
                    if (!(worn.Image != None && worn.Table != None && pictures.ContainsKey(worn.Image) && colours.ContainsKey(worn.Table))
                        && ListOf(worn.Picture) == ListOf(worn.Colours) && banks != null && banks.TryGetValue(ListOf(worn.Picture), out var bank))
                    {
                        if (!banked.TryGetValue(ListOf(worn.Picture), out var held))
                        {
                            held = (new(), new(), new(), new());
                            foreach (Chunk chunk in Chunks(bank))
                                if (chunk.Kind is PictureKind or PackedPictureKind) held.Pictures[chunk.Id] = (chunk.Width, chunk.Height, chunk.Bits, chunk.Data);
                                else if (chunk.Kind == ColourKind) held.Colours[chunk.Id] = chunk.Data;
                                else if (chunk.Kind == ModelKind) held.Lexes[chunk.Id] = chunk.Data;
                                else if (chunk.Kind == SheetKind) held.Sheets[chunk.Id] = Sheet(chunk.Data);
                            banked[ListOf(worn.Picture)] = held;
                        }
                        // A bank's model: the same chunk is the same model in every effect that wears it.
                        if (held.Lexes.TryGetValue(worn.Picture & 0xff, out var bankLex))
                        {
                            worn.Image = worn.Picture;
                            worn.Table = worn.Colours;
                            if (modelled.Add(worn.Image))
                                worn3d.Add(new Model { Id = worn.Image, Asset = $"effect/bank{ListOf(worn.Picture)}/model{worn.Picture & 0xff}-{worn.Colours & 0xff}", Lex = bankLex, Sheet = held.Sheets.GetValueOrDefault(worn.Colours & 0xff) });
                            continue;
                        }
                        if (held.Pictures.TryGetValue(worn.Picture & 0xff, out var shown) && held.Colours.TryGetValue(worn.Colours & 0xff, out var tinted))
                        {
                            worn.Image = worn.Picture;
                            worn.Table = worn.Colours;
                            if (seen.Add(worn.Image * 0x10000 + worn.Table))
                                drawn.Add(new Picture { Id = worn.Image, Colours = worn.Table, Width = shown.Width, Height = shown.Height, Pixels = Pixels(shown, tinted) });
                        }
                        continue;
                    }
                    if (worn.Image == None || worn.Table == None) continue;
                    if (!pictures.TryGetValue(worn.Image, out var image)) continue;
                    if (!colours.TryGetValue(worn.Table, out var table)) continue;
                    int key = worn.Image * 0x10000 + worn.Table;
                    if (!seen.Add(key)) continue;
                    drawn.Add(new Picture
                    {
                        Id = worn.Image,
                        Colours = worn.Table,
                        Width = image.Width,
                        Height = image.Height,
                        Pixels = Pixels(image, table),
                    });
                }
        return new RetailEffect(name, slots, drawn, worn3d, ReadCameras(words, variant));
    }

    /// <summary>The name the installation holds a picture of the effect under.</summary>
    /// <param name="picture">The picture the particles of the effect wear.</param>
    public string PictureFile(Picture picture) => $"effect/{Name}/{picture.Id}-{picture.Colours}";

    /// <summary>
    /// The slots of the effect: the scheduler record names them, and each of them names the lines it makes.
    /// </summary>
    /// <param name="words">The table of words of the script.</param>
    private static IReadOnlyList<Slot> ReadSlots(ushort[] words, int variant)
    {
        var slots = new List<Slot>();
        int record = Record(words, variant);
        if (record < 0) return slots;
        // The scheduler record: four timelines and a list of the slots of the effect.
        int at = record + 4;
        while (at + 3 <= words.Length)
        {
            if (words[at] == None && words[at + 1] == None) break;
            int category = words[at];
            int commands = words[at + 1];
            at += 3;
            if (commands == None || commands >= words.Length) continue;
            var lines = new List<Line>();
            // The command list: a record of six words for every line the slot makes. A line's parent names the record
            // of another, which the slot keeps among its lines only if it has a header.
            var kept = new Dictionary<int, int>();
            var links = new List<int>();
            int command = commands;
            for (int index = 0; command + 6 <= words.Length; index++, command += 6)
            {
                int start = words[command], end = words[command + 1], header = words[command + 2];
                int link = (short)words[command + 3], count = words[command + 4], flags = words[command + 5];
                if (start == End) break;
                if (header == None || header >= words.Length) continue;
                kept[index] = lines.Count;
                links.Add(link);
                lines.Add(ReadLine(words, header, start, end, count, flags));
            }
            for (int i = 0; i < lines.Count; i++)
                if (links[i] >= 0 && kept.TryGetValue(links[i], out int parent) && parent != i)
                    lines[i].Parent = parent;
            // The start of a slot is the frame it begins at, which the retail keeps in the low bits of its category.
            slots.Add(new Slot { Start = category & 0x3ff, Lines = lines });
        }
        return slots;
    }

    /// <summary>
    /// A line of an effect: the frames it runs for and the tracks that drive the particles of it.
    /// </summary>
    /// <param name="words">The table of words of the script.</param>
    /// <param name="header">The index of the line header in the table.</param>
    /// <param name="start">The frame the line starts at.</param>
    /// <param name="end">The frame the line ends at.</param>
    /// <param name="count">Whether the line goes on while it has particles.</param>
    /// <param name="flags">The flags the scheduler record gives the line.</param>
    private static Line ReadLine(ushort[] words, int header, int start, int end, int count, int flags)
    {
        int globals = words[header], locals = words[header + 1];
        var line = new Line
        {
            Start = start,
            End = end,
            Count = count,
            Flags = flags,
            // The retail reads the gravity as a signed word: 65535 lifts the particles.
            Gravity = (short)words[header + 2],
            Collision = words[header + 3],
            Height = words[header + 4],
        };
        // The tracks of the whole effect and the tracks of the particles of the line. The first two words of the
        // local table are plain numbers, not the addresses of tracks: they are the life of a particle and the number
        // of frames it may live longer.
        var global = new Track[Globals.Length];
        var local = new Track[Locals.Length];
        for (int i = 0; i < global.Length && globals + i < words.Length; i++)
            global[i] = ReadTrack(words, words[globals + i], Globals[i]);
        for (int i = 2; i < local.Length && locals + i < words.Length; i++)
            local[i] = ReadTrack(words, words[locals + i], Locals[i]);
        line.Position = global[0];
        line.Volume = global[1];
        line.Target = global[2];
        line.TargetVolume = global[3];
        line.Direction = global[4];
        line.Speed = global[5];
        line.Light = global[6];
        line.Particles = global[7];
        line.Interval = global[8];
        line.Life = locals + 0 < words.Length ? words[locals] : 0;
        line.Extra = locals + 1 < words.Length ? words[locals + 1] : 0;
        line.Scale = local[2];
        line.Rotation = local[3];
        line.Colour = local[4];
        line.Alpha = local[5];
        // The first word of the track of the alpha names the way the particles of the line are blended into the frame.
        line.Blend = Blend(local[5].Prefix.Count > 0 ? local[5].Prefix[0] & 0xff : 0);
        line.Size = local[6];
        line.Value = local[7];
        line.PointLight = local[8];
        // The pictures the particles wear: the track of them holds records of four words, and the list of them ends
        // with a record of three words whose time is the end of the list.
        line.Worn = global[9].Animation;
        return line;
    }

    /// <summary>
    /// The chunk of the file of the effect a reference names, when the reference names one of it. The high bits of a
    /// reference choose the list of pictures it is looked up in, and the low byte is the chunk of that list.
    /// </summary>
    /// <param name="reference">The reference the script names a picture by.</param>
    private static int Own(int reference)
    {
        // The bit that chooses the list of the pictures of the battle images holds no picture of the effect itself.
        if ((reference & 0x100) != 0) return None;
        return reference & 0xff;
    }

    /// <summary>
    /// A track of a line: the numbers the retail keeps before it and the keys it holds.
    /// </summary>
    /// <param name="words">The table of words of the script.</param>
    /// <param name="at">The index of the track in the table, or 0xffff when the line has none.</param>
    /// <param name="track">The shape of the track and the number of the words it keeps before its keys.</param>
    private static Track ReadTrack(ushort[] words, int at, (int Prefix, Shape Shape) track)
    {
        if (at == None || at >= words.Length) return new Track();
        var prefix = new List<int>();
        for (int i = 0; i < track.Prefix && at + i < words.Length; i++) prefix.Add(words[at + i]);
        var keys = new List<Key>();
        var animation = new List<Worn>();
        int key = at + track.Prefix;
        switch (track.Shape)
        {
            case Shape.Number:
                break;
            case Shape.Key3:
                while (key + 3 <= words.Length)
                {
                    if (words[key] == End) break;
                    keys.Add(new Key((short)words[key], new[] { (int)(short)words[key + 1] }, (short)words[key + 2]));
                    key += 3;
                }
                break;
            case Shape.Key5:
                while (key + 5 <= words.Length)
                {
                    if (words[key] == End) break;
                    keys.Add(new Key((short)words[key], new[] { (int)(short)words[key + 1], (int)(short)words[key + 2], (int)(short)words[key + 3] }, (short)words[key + 4]));
                    key += 5;
                }
                break;
            case Shape.Animation:
                while (key + 4 <= words.Length)
                {
                    int time = words[key];
                    if (time == End) break;
                    animation.Add(new Worn
                    {
                        Time = time,
                        Picture = words[key + 1],
                        Colours = words[key + 2],
                        Image = Own(words[key + 1]),
                        Table = Own(words[key + 2]),
                        Jump = (sbyte)(words[key + 3] & 0xff),
                    });
                    key += 4;
                }
                break;
        }
        return new Track { Prefix = prefix, Keys = keys, Animation = animation };
    }

    /// <summary>
    /// The translated effect, as the port reads it: the slots of the effect, the lines they make and the tracks that
    /// drive them.
    /// </summary>
    public JsonObject Document()
    {
        var slots = new JsonArray();
        foreach (Slot slot in Slots)
        {
            var lines = new JsonArray();
            foreach (Line line in slot.Lines) lines.Add(LineDocument(line));
            slots.Add(new JsonObject
            {
                ["start"] = slot.Start,
                ["lines"] = lines,
            });
        }
        var pictures = new JsonArray();
        foreach (Picture picture in Pictures)
            pictures.Add(new JsonObject
            {
                ["id"] = picture.Id,
                ["colours"] = picture.Colours,
                ["width"] = picture.Width,
                ["height"] = picture.Height,
                ["size"] = new JsonArray(picture.Size.X, picture.Size.Y),
                ["file"] = PictureFile(picture),
            });
        var models = new JsonArray();
        foreach (Model model in Models) models.Add(new JsonObject { ["id"] = model.Id, ["actor"] = model.Asset });
        static JsonArray Keys(IReadOnlyList<int[]> keys) => new(keys.Select(key => (JsonNode)new JsonArray(key.Select(value => (JsonNode)value).ToArray())).ToArray());
        var cameras = new JsonArray();
        foreach (Camera? camera in Cameras)
            cameras.Add(camera == null ? null : new JsonObject
            {
                ["weight"] = camera.Weight,
                ["eye"] = Keys(camera.Eye),
                ["target"] = Keys(camera.Target),
                ["lens"] = Keys(camera.Lens),
                ["shake"] = Keys(camera.Shake),
            });
        return new JsonObject
        {
            ["schema"] = 1,
            ["name"] = Name,
            ["slots"] = slots,
            ["pictures"] = pictures,
            ["models"] = models,
            ["cameras"] = cameras,
        };
    }

    /// <summary>A texture sheet as its chunk holds it, cut to the size its own header gives when the chunk is padded.</summary>
    private static byte[] Sheet(byte[] data)
    {
        int size = data.Length >= 8 ? BitConverter.ToInt32(data, 4) : 0;
        return size > 0 && size < data.Length ? data[..size] : data;
    }

    /// <summary>
    /// The blend the retail draws the particles of a line with. The first word of the track of the alpha names it: the
    /// retail keeps a table of four ways of blending a picture into the frame, and the game names three of them — the
    /// plain blend, the additive one and the subtractive one, in the order the engine's own vocabulary names them.
    /// </summary>
    /// <param name="number">The number the track of the alpha names.</param>
    private static string Blend(int number) => number switch { 1 => "add", 2 => "subtract", _ => "mix" };

    /// <summary>A line of the effect, as the port reads it.</summary>
    private static JsonObject LineDocument(Line line) => new()
    {
        ["start"] = line.Start,
        ["end"] = line.End,
        ["count"] = line.Count,
        ["flags"] = line.Flags,
        ["parent"] = line.Parent,
        ["gravity"] = line.Gravity,
        ["collision"] = line.Collision,
        ["height"] = line.Height,
        ["position"] = TrackDocument(line.Position),
        ["volume"] = TrackDocument(line.Volume),
        ["target"] = TrackDocument(line.Target),
        ["targetVolume"] = TrackDocument(line.TargetVolume),
        ["direction"] = TrackDocument(line.Direction),
        ["speed"] = TrackDocument(line.Speed),
        ["light"] = TrackDocument(line.Light),
        ["particles"] = TrackDocument(line.Particles),
        ["interval"] = TrackDocument(line.Interval),
        ["life"] = line.Life,
        ["extra"] = line.Extra,
        ["scale"] = TrackDocument(line.Scale),
        ["rotation"] = TrackDocument(line.Rotation),
        ["colour"] = TrackDocument(line.Colour),
        ["alpha"] = TrackDocument(line.Alpha),
        ["blend"] = line.Blend,
        ["size"] = TrackDocument(line.Size),
        ["value"] = TrackDocument(line.Value),
        ["pointLight"] = TrackDocument(line.PointLight),
        ["worn"] = new JsonArray(line.Worn.Select(worn => (JsonNode)new JsonObject
        {
            ["time"] = worn.Time,
            ["picture"] = worn.Picture,
            ["colours"] = worn.Colours,
            ["image"] = worn.Image,
            ["table"] = worn.Table,
            ["jump"] = worn.Jump,
        }).ToArray()),
    };

    /// <summary>A track of a line, as the port reads it.</summary>
    private static JsonObject TrackDocument(Track track)
    {
        var keys = new JsonArray();
        foreach (Key key in track.Keys)
            keys.Add(new JsonObject
            {
                ["frame"] = key.Frame,
                ["value"] = new JsonArray(key.Value.Select(value => (JsonNode)value).ToArray()),
                ["jump"] = key.Jump,
            });
        return new JsonObject
        {
            ["prefix"] = new JsonArray(track.Prefix.Select(number => (JsonNode)number).ToArray()),
            ["keys"] = keys,
        };
    }

    private static ushort[] ToWords(byte[] data)
    {
        var words = new ushort[data.Length / 2];
        for (int i = 0; i < words.Length; i++) words[i] = (ushort)(data[i * 2] | (data[i * 2 + 1] << 8));
        return words;
    }

    private static IEnumerable<Chunk> Chunks(byte[] data)
    {
        int at = 0;
        while (at + Header <= data.Length)
        {
            int size = BitConverter.ToInt32(data, at);
            int storage = BitConverter.ToInt32(data, at + 4);
            int kind = BitConverter.ToInt16(data, at + 8);
            int id = BitConverter.ToUInt16(data, at + 10);
            int width = BitConverter.ToInt16(data, at + 12);
            int height = BitConverter.ToUInt16(data, at + 14);
            int bits = BitConverter.ToInt16(data, at + 16);
            string name = System.Text.Encoding.Latin1.GetString(data, at + 20, 44).TrimEnd('\0');
            int length = Math.Min(storage, data.Length - at - Header);
            var payload = new byte[Math.Max(0, length)];
            Array.Copy(data, at + Header, payload, 0, payload.Length);
            yield return new Chunk
            {
                Kind = kind,
                Id = id,
                Width = width,
                Height = height,
                Bits = bits,
                Name = name,
                Data = payload,
            };
            // The header of the file and the header of a pack are stepped over, and the end of the file ends the walk.
            if (kind is 1 or 2) at += Header;
            else if (kind == 0 || size == 0) break;
            else at += size;
        }
    }

    private sealed class Chunk
    {
        public int Kind { get; init; }
        public int Id { get; init; }
        public int Width { get; init; }
        public int Height { get; init; }
        public int Bits { get; init; }
        public string Name { get; init; } = "";
        public byte[] Data { get; init; } = Array.Empty<byte>();
    }

    /// <summary>The pixels of a picture, in the colours of its table.</summary>
    private static byte[] Pixels((int Width, int Height, int Bits, byte[] Data) image, byte[] table)
    {
        var pixels = new byte[Math.Max(0, image.Width * image.Height * 4)];
        var colours = new byte[256 * 4];
        for (int i = 0; i < 256 && i * 4 + 3 < table.Length; i++)
        {
            // The eight-bit tables of the retail are held in the order of the GS: inside every group of thirty two
            // the eighth to the fifteenth entry and the sixteenth to the twenty third are swapped.
            // A sixteen-colour table is held as it is.
            int at = i, within = i & 0x1f;
            if (image.Bits == 8 && within >= 8 && within < 16) at = i + 8;
            else if (image.Bits == 8 && within >= 16 && within < 24) at = i - 8;
            if (at * 4 + 3 >= table.Length) continue;
            colours[i * 4] = table[at * 4];
            colours[i * 4 + 1] = table[at * 4 + 1];
            colours[i * 4 + 2] = table[at * 4 + 2];
            // The alpha of the retail runs from nothing to solid at its middle.
            colours[i * 4 + 3] = (byte)Math.Min(255, table[at * 4 + 3] * 2);
        }
        int stride = image.Width * image.Bits / 8;
        for (int row = 0; row < image.Height; row++)
        {
            for (int column = 0; column < image.Width; column++)
            {
                int index;
                if (image.Bits == 4)
                {
                    int at = row * stride + column / 2;
                    if (at >= image.Data.Length) continue;
                    index = (column % 2) == 0 ? image.Data[at] & 0x0f : image.Data[at] >> 4;
                }
                else
                {
                    int at = row * stride + column;
                    if (at >= image.Data.Length) continue;
                    index = image.Data[at];
                }
                int to = (row * image.Width + column) * 4;
                pixels[to] = colours[index * 4];
                pixels[to + 1] = colours[index * 4 + 1];
                pixels[to + 2] = colours[index * 4 + 2];
                pixels[to + 3] = colours[index * 4 + 3];
            }
        }
        return pixels;
    }
}
