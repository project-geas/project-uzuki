// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Numerics;

namespace Wol.Games.Saga.Runtime;

/// <summary>
/// An effect of the retail game, as the installation holds it: the slots it runs, the lines they make, the tracks
/// that drive them and the pictures the particles wear.
/// </summary>
/// <remarks>
/// The retail reads the tracks of a line with two counters: the tracks of the whole effect are read with the frame
/// counter of the line, and the tracks of the particles are read with the age of the particle. The values between the
/// keys are mixed in a straight line, and the value before the first key and after the last one is carried on.
/// </remarks>
public sealed class EffectDefinition
{
    /// <summary>
    /// A hundredth of a unit of the place: the unit the retail counts the small distances of an effect in — the
    /// speed of a particle, the place its picture is put, the size of a picture itself.
    /// </summary>
    public const float Hundredth = 0.01f;

    /// <summary>The effect's name, as the retail names it ("eve116").</summary>
    public string Name { get; }

    /// <summary>The slots of the effect, in the order the scheduler record names them.</summary>
    public IReadOnlyList<Slot> Slots { get; }

    /// <summary>The pictures the particles wear, by the chunk they are in the file of the effect.</summary>
    public IReadOnlyDictionary<int, Picture> Pictures { get; }

    /// <summary>The models the particles are drawn as in place of a picture, by the reference worn pictures name them by: the actor asset of each.</summary>
    public IReadOnlyDictionary<int, string> Models { get; }

    /// <summary>
    /// A camera the effect drives the battle's camera by (sdvSelectCamera, sdvProgressPrm): its chance in hundredths and
    /// the keys of its eye, its target and its lens, as the retail keeps them. An eye or target key: frame; path (high
    /// byte) and curve (low byte) of the move to the next key; three values and the kind of the point (0 fixed, 0x100
    /// the user and 0x200 the unit it reaches, plus a null point, 0x211 the reached unit's damage point, 0x20/0x21
    /// between them); three values and the kind of its offset (1 a shift, 2 a length, a rise and a turn). A lens key:
    /// frame, a word, the field of view and the bank, in degrees. A shake key: frame, the angles it shakes (0x1 the
    /// pitch, 0x10 the turn, 0x100 the roll; none when negative), its size in half degrees, its period in quarter turns
    /// (0 flips each step), the steps it holds and the steps it dies down over. The camera steps thirty times a second.
    /// </summary>
    public sealed record Camera(int Weight, IReadOnlyList<int[]> Eye, IReadOnlyList<int[]> Target, IReadOnlyList<int[]> Lens, IReadOnlyList<int[]> Shake);

    /// <summary>The cameras the effect offers, in their five places (null for an empty one); none for most effects.</summary>
    public IReadOnlyList<Camera?> Cameras { get; }

    /// <summary>
    /// The frames the effect runs for (sefIsFinishEffect): until the last of its lines has stopped making particles and
    /// the last of those has lived its life, at the retail's 30 frames a second.
    /// </summary>
    public int Frames => Slots.SelectMany(slot => slot.Lines.Select(line => slot.Start + line.End + line.Life)).DefaultIfEmpty(0).Max();

    /// <summary>A slot of the effect: the frame it starts at and the lines it makes.</summary>
    public sealed class Slot
    {
        /// <summary>The frame the slot starts at.</summary>
        public int Start { get; init; }
        /// <summary>The lines the slot makes, in the order the command list names them.</summary>
        public IReadOnlyList<Line> Lines { get; init; } = Array.Empty<Line>();
    }

    /// <summary>A line of the effect: the frames it runs for and the tracks that drive the particles of it.</summary>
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
        public int Parent { get; init; } = -1;
        /// <summary>The gravity of the line, as the retail counts it.</summary>
        public int Gravity { get; init; }
        /// <summary>The collision of the line, as the retail counts it.</summary>
        public int Collision { get; init; }
        /// <summary>The height of the ground of the line, as the retail counts it.</summary>
        public int Height { get; init; }
        /// <summary>The track of the place the particles start at.</summary>
        public Track Position { get; init; } = new();
        /// <summary>The track of the volume the particles start in.</summary>
        public Track Volume { get; init; } = new();
        /// <summary>The track of the place the particles go to.</summary>
        public Track Target { get; init; } = new();
        /// <summary>The track of the volume the particles go to.</summary>
        public Track TargetVolume { get; init; } = new();
        /// <summary>The track of the direction the particles go in.</summary>
        public Track Direction { get; init; } = new();
        /// <summary>The track of the speed the particles go at.</summary>
        public Track Speed { get; init; } = new();
        /// <summary>The track of the light the particles cast.</summary>
        public Track Light { get; init; } = new();
        /// <summary>The track of how many particles the line makes at a time.</summary>
        public Track Particles { get; init; } = new();
        /// <summary>The track of how many frames lie between two emissions.</summary>
        public Track Interval { get; init; } = new();
        /// <summary>The number of frames a particle of the line lives.</summary>
        public int Life { get; init; }
        /// <summary>The number of frames a particle of the line may live longer.</summary>
        public int Extra { get; init; }
        /// <summary>The track of how big the particles of the line are.</summary>
        public Track Scale { get; init; } = new();
        /// <summary>The track of how the particles of the line are turned.</summary>
        public Track Rotation { get; init; } = new();
        /// <summary>The track of the colour of the particles of the line.</summary>
        public Track Colour { get; init; } = new();
        /// <summary>The track of how opaque the particles of the line are.</summary>
        public Track Alpha { get; init; } = new();
        /// <summary>
        /// The blend the particles of the line are drawn with, as the engine names it ("mix", "add" or "subtract").
        /// </summary>
        public string Blend { get; init; } = "mix";
        /// <summary>
        /// The track of where the picture of the particles of the line is put, in hundredths of a unit of the place.
        /// </summary>
        public Track Size { get; init; } = new();
        /// <summary>The track of the value the particles of the line carry.</summary>
        public Track Value { get; init; } = new();
        /// <summary>
        /// The track of the light the line casts on the units near it (sefAddLightActor): its red, green and blue, and
        /// its reach, in the units of the line's places.
        /// </summary>
        public Track PointLight { get; init; } = new();
        /// <summary>The pictures the particles of the line wear, and how long each of them is worn.</summary>
        public IReadOnlyList<Worn> Worn { get; init; } = Array.Empty<Worn>();
    }

    /// <summary>A picture the particles of a line wear.</summary>
    public sealed class Worn
    {
        /// <summary>The frames the picture is worn for.</summary>
        public int Time { get; init; }
        /// <summary>The chunk of the picture in the file of the effect.</summary>
        public int Picture { get; init; }
        /// <summary>The record the picture gives way to: -1 for the next one, -2 to stop, or the record to hold at.</summary>
        public int Jump { get; init; } = -1;
    }

    /// <summary>
    /// A track of a line: the keys it holds, each a frame and a value, and the numbers the retail keeps beside it.
    /// </summary>
    public sealed class Track
    {
        /// <summary>The numbers the retail keeps before the keys of the track.</summary>
        public IReadOnlyList<int> Prefix { get; init; } = Array.Empty<int>();
        /// <summary>The keys of the track: a frame and a value, or a frame and three values.</summary>
        public IReadOnlyList<Key> Keys { get; init; } = Array.Empty<Key>();

        /// <summary>
        /// The value the track holds at a frame: the value of the key before it and the value of the key after it,
        /// mixed in a straight line. A key that jumps sends the track back to the key it names once its frame is
        /// reached, and the track runs on from there, so the keys between them repeat every span between their frames
        /// (the field's WARNING, ef10101, fades every 20 frames and turns about every 59). A track with no keys holds
        /// nothing.
        /// </summary>
        /// <param name="frame">The frame the value is read at.</param>
        /// <param name="component">The number of the value of the key, for the tracks that hold three of them.</param>
        public float Value(int frame, int component = 0)
        {
            if (Keys.Count == 0) return 0;
            int index = 0, shift = 0;
            for (int guard = 0; guard < 64; guard++)
            {
                int local = frame - shift;
                int jump = Keys[index].Jump;
                if (jump >= 0 && jump < index)
                {
                    // Reached, the key starts the track over from the key it names: as many whole repeats as the
                    // frame has run past it.
                    int period = Keys[index].Frame - Keys[jump].Frame;
                    if (period <= 0) return Part(Keys[index], component);
                    shift += period * ((local - Keys[index].Frame) / period + 1);
                    index = jump;
                    continue;
                }
                int next = jump > index ? jump : index + 1;
                if (next >= Keys.Count) return Part(Keys[index], component);
                if (local < Keys[next].Frame)
                {
                    int span = Keys[next].Frame - Keys[index].Frame;
                    float mix = span == 0 ? 0 : (float)(local - Keys[index].Frame) / span;
                    float from = Part(Keys[index], component);
                    return from + (Part(Keys[next], component) - from) * mix;
                }
                index = next;
            }
            return Part(Keys[index], component);
        }

        /// <summary>The value of a key, for the tracks that hold three of them.</summary>
        private static float Part(Key key, int component)
        {
            if (key.Value.Length == 0) return 0;
            return key.Value[Math.Min(component, key.Value.Length - 1)];
        }
    }

    /// <summary>A key of a track: the frame it holds and the value it gives.</summary>
    public sealed record Key(int Frame, int[] Value, int Jump);

    /// <summary>A picture of an effect, with the colours of its pixels.</summary>
    public sealed class Picture
    {
        /// <summary>The chunk of the picture in the file of the effect.</summary>
        public int Id { get; init; }
        /// <summary>The chunk of the colour table of the picture.</summary>
        public int Colours { get; init; }
        /// <summary>The width of the picture, in pixels.</summary>
        public int Width { get; init; }
        /// <summary>The height of the picture, in pixels.</summary>
        public int Height { get; init; }
        /// <summary>
        /// The size of the picture in the place of the scene: the retail counts the pictures of an effect in hundredths
        /// of a unit of the place, a hundredth for every pixel of the picture.
        /// </summary>
        public Vector2 Size { get; init; } = Vector2.One;
        /// <summary>The texture asset name, as the installation holds it.</summary>
        public string File { get; init; } = "";
    }

    private EffectDefinition(string name, IReadOnlyList<Slot> slots, IReadOnlyDictionary<int, Picture> pictures, IReadOnlyDictionary<int, string> models, IReadOnlyList<Camera?> cameras)
    {
        Name = name;
        Slots = slots;
        Pictures = pictures;
        Models = models;
        Cameras = cameras;
    }

    /// <summary>Reads an effect from the installation's own document of it.</summary>
    /// <param name="document">The document the installation holds of the effect.</param>
    public static EffectDefinition Read(JsonObject document)
    {
        var pictures = new Dictionary<int, Picture>();
        if (document["pictures"] is JsonArray listed)
            foreach (var entry in listed.AsArray())
            {
                var picture = entry!.AsObject();
                int id = (int)picture["id"]!;
                pictures[id] = new Picture
                {
                    Id = id,
                    Colours = (int)picture["colours"]!,
                    Width = (int)picture["width"]!,
                    Height = (int)picture["height"]!,
                    Size = picture["size"] is JsonArray size
                        ? new Vector2((float)size[0]!, (float)size[1]!)
                        : new Vector2((int)picture["width"]! * Hundredth, (int)picture["height"]! * Hundredth),
                    File = (string)picture["file"]!,
                };
            }
        var slots = new List<Slot>();
        if (document["slots"] is JsonArray held)
            foreach (var entry in held.AsArray())
            {
                var slot = entry!.AsObject();
                var lines = new List<Line>();
                foreach (var line in slot["lines"]!.AsArray()) lines.Add(ReadLine(line!.AsObject()));
                slots.Add(new Slot { Start = (int)slot["start"]!, Lines = lines });
            }
        var models = new Dictionary<int, string>();
        if (document["models"] is JsonArray worn3d)
            foreach (var entry in worn3d) models[(int)entry!["id"]!] = (string)entry["actor"]!;
        var cameras = new List<Camera?>();
        static IReadOnlyList<int[]> Keys(JsonNode? keys) =>
            keys is JsonArray list ? list.Select(key => key!.AsArray().Select(value => (int)value!).ToArray()).ToList() : new List<int[]>();
        if (document["cameras"] is JsonArray offered)
            foreach (var entry in offered)
                cameras.Add(entry is JsonObject camera ? new Camera((int)camera["weight"]!, Keys(camera["eye"]), Keys(camera["target"]), Keys(camera["lens"]), Keys(camera["shake"])) : null);
        return new EffectDefinition((string)document["name"]!, slots, pictures, models, cameras);
    }

    /// <summary>Reads a line of an effect from the installation's own document of it.</summary>
    private static Line ReadLine(JsonObject line) => new()
    {
        Start = (int)line["start"]!,
        End = (int)line["end"]!,
        Count = (int)line["count"]!,
        Flags = (int)line["flags"]!,
        Parent = (int)line["parent"]!,
        Gravity = (int)line["gravity"]!,
        Collision = (int)line["collision"]!,
        Height = (int)line["height"]!,
        Position = ReadTrack(line["position"]!.AsObject()),
        Volume = ReadTrack(line["volume"]!.AsObject()),
        Target = ReadTrack(line["target"]!.AsObject()),
        TargetVolume = ReadTrack(line["targetVolume"]!.AsObject()),
        Direction = ReadTrack(line["direction"]!.AsObject()),
        Speed = ReadTrack(line["speed"]!.AsObject()),
        Light = ReadTrack(line["light"]!.AsObject()),
        Particles = ReadTrack(line["particles"]!.AsObject()),
        Interval = ReadTrack(line["interval"]!.AsObject()),
        Life = (int)line["life"]!,
        Extra = (int)line["extra"]!,
        Scale = ReadTrack(line["scale"]!.AsObject()),
        Rotation = ReadTrack(line["rotation"]!.AsObject()),
        Colour = ReadTrack(line["colour"]!.AsObject()),
        Alpha = ReadTrack(line["alpha"]!.AsObject()),
        Blend = line["blend"] is JsonValue blend ? blend.GetValue<string>() : "mix",
        Size = ReadTrack(line["size"]!.AsObject()),
        Value = ReadTrack(line["value"]!.AsObject()),
        PointLight = ReadTrack(line["pointLight"]!.AsObject(), reach: true),
        Worn = ReadWorn(line["worn"]!.AsArray()),
    };

    /// <summary>Reads a track of a line from the installation's own document of it.</summary>
    /// <param name="reach">
    /// Whether the track is a light's (sefLerpIVector2): the fourth half of each of its keys, which the document keeps
    /// as the key's jump, is then the light's reach, negated, and becomes the key's fourth value.
    /// </param>
    private static Track ReadTrack(JsonObject track, bool reach = false)
    {
        var prefix = new List<int>();
        if (track["prefix"] is JsonArray numbers)
            foreach (var number in numbers.AsArray()) prefix.Add((int)number!);
        var keys = new List<Key>();
        if (track["keys"] is JsonArray held)
            foreach (var entry in held.AsArray())
            {
                var key = entry!.AsObject();
                var value = new List<int>();
                foreach (var part in key["value"]!.AsArray()) value.Add((int)part!);
                if (reach) { value.Add(-(int)key["jump"]!); keys.Add(new Key((int)key["frame"]!, value.ToArray(), -1)); }
                else keys.Add(new Key((int)key["frame"]!, value.ToArray(), (int)key["jump"]!));
            }
        return new Track { Prefix = prefix, Keys = keys };
    }

    /// <summary>Reads the pictures the particles of a line wear from the installation's own document of it.</summary>
    private static IReadOnlyList<Worn> ReadWorn(JsonArray worn)
    {
        var list = new List<Worn>();
        foreach (var entry in worn.AsArray())
        {
            var picture = entry!.AsObject();
            list.Add(new Worn
            {
                Time = (int)picture["time"]!,
                Picture = (int)picture["image"]!,
                Jump = (int)picture["jump"]!,
            });
        }
        return list;
    }
}

