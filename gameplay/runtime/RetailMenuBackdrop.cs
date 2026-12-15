// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Numerics;
using Wol.Engine.Imaging;
using Wol.Engine.World;

namespace Wol.Games.Saga.Runtime;

/// <summary>
/// The menus' background (MenuBg), as the battle's result screen shows it: sixteen dark grey bars, 0.8 apart, lie
/// across a black screen at a slant, each in two halves that slide in from either side and settle. Each bar is a box
/// 7 long and 0.8 thick, turned −0.425 about x and 2.784 about z and seen from 7.056 away with a 40° field; its top,
/// front, bottom and end show at 0xb0, 0x80, 0x50 and 0x40 of the base colour (0x1b, 0x1b, 0x19), over a 64-by-8
/// picture of random greys (0x80 to 0xb0) that streaks along it. A half starts after 0 to 7 frames, 9 to 11 short of
/// its place, and closes 0.3 of the way each frame.
/// </summary>
public sealed class RetailMenuBackdrop
{
    /// <summary>The name the bars' picture is drawn under.</summary>
    public const string PictureName = "menu_backdrop";

    private const float TurnX = -0.42479878f, TurnZ = 2.7841938f, Distance = 7.055951f, Field = 40f;
    /// <summary>How much farther than the camera's near plane the background stands, in front of the scene.</summary>
    private const float PastNear = 1.25f;
    private const float Length = 7f, Half = 0.4f, Thickness = 0.8f, Spacing = 0.8f, Closing = 0.7f, Settled = 0.001f;

    /// <summary>A bar: where its halves meet along it, its height, its halves' depths, how far short they start, after how many frames, and where on the picture it reads.</summary>
    private readonly record struct Bar(float Meet, float Height, float Depth, float Step, float Short, int Delay, float Row);

    private readonly Bar[] _bars = new Bar[16];
    private readonly List<PortableScreenPolygon> _polygons = new();
    private readonly HashSet<string> _given = new(StringComparer.Ordinal);

    /// <summary>
    /// The bars' picture: 64 by 8 random greys, magnified <see cref="Magnified"/> times as the GS reads it (TEX1 0x60:
    /// bilinear, the picture repeating), since the screen's polygons read their pictures by the nearest texel.
    /// </summary>
    public RasterImage Picture { get; }

    private const int Magnified = 8;

    /// <summary>A fresh background, its greys, places and delays drawn from <paramref name="dice"/> (the retail's own generator, xglSRand and the VU's, not the battle's rolls).</summary>
    public RetailMenuBackdrop(Random dice)
    {
        var greys = new int[64 * 8];
        for (int texel = 0; texel < greys.Length; texel++) greys[texel] = 0x80 + (dice.Next(4) << 4);
        const int Wide = 64 * Magnified, High = 8 * Magnified;
        var pixels = new byte[Wide * High * 4];
        for (int y = 0; y < High; y++)
            for (int x = 0; x < Wide; x++)
            {
                // The point's place among the texel centres, and its share of each neighbour.
                float u = (x + 0.5f) / Magnified - 0.5f, v = (y + 0.5f) / Magnified - 0.5f;
                int u0 = (int)MathF.Floor(u), v0 = (int)MathF.Floor(v);
                float fu = u - u0, fv = v - v0;
                int Grey(int tu, int tv) => greys[((tv % 8 + 8) % 8) * 64 + (tu % 64 + 64) % 64];
                float grey = (Grey(u0, v0) * (1f - fu) + Grey(u0 + 1, v0) * fu) * (1f - fv) + (Grey(u0, v0 + 1) * (1f - fu) + Grey(u0 + 1, v0 + 1) * fu) * fv;
                int at = (y * Wide + x) * 4;
                pixels[at] = pixels[at + 1] = pixels[at + 2] = (byte)MathF.Round(grey);
                pixels[at + 3] = 255;
            }
        Picture = new RasterImage(Wide, High, RasterFormat.Rgba8, pixels);
        // The retail's random floats run from −0.5 to 0.5 once centred.
        float Centred() => dice.NextSingle() - 0.5f;
        for (int bar = 0; bar < _bars.Length; bar++)
        {
            int row = dice.Next(64);
            _bars[bar] = new Bar(2f * Centred(), (8 - bar) * Spacing, Centred() * 0.5f, Centred() * 0.5f, 2f * dice.NextSingle() + 9f, dice.Next(8), row / 16f);
        }
    }

    /// <summary>
    /// Shows the background as it stands <paramref name="frame"/> frames after it began on <paramref name="field"/>'s
    /// screen, in front of its scene, just past its camera's <paramref name="near"/> plane (the battle camera's is 0.2;
    /// a field's comes from its stage's Camera.setClipRange); the screen's 320-by-224 layer seen at 4:3. Behind the bars the
    /// scene shows darkened by <paramref name="cover"/> (1: black). In front of the bars stand <paramref name="front"/>,
    /// drawn with <paramref name="frontPictures"/>.
    /// </summary>
    public void Show(IPortableFieldPresentation field, int frame, float near = 0.2f, float cover = 1f, IReadOnlyList<PortableScreenPolygon>? front = null, IReadOnlyDictionary<string, RasterImage>? frontPictures = null)
    {
        float Depth = near * PastNear;
        _polygons.Clear();
        var black = new Vector4(0f, 0f, 0f, cover);
        _polygons.Add(new PortableScreenPolygon(new[] { new Vector2(0f, 0f), new Vector2(320f, 0f), new Vector2(0f, 224f), new Vector2(320f, 224f) },
            new[] { black, black, black, black }, Depth: Depth));
        float focal = 112f / MathF.Tan(Field * MathF.PI / 360f), across = focal * 320f / (224f * 4f / 3f);
        var turn = Matrix4x4.CreateRotationZ(TurnZ) * Matrix4x4.CreateRotationX(TurnX);
        var faces = new List<(float Far, PortableScreenPolygon Polygon)>();
        Span<Vector3> seen = stackalloc Vector3[8];
        foreach (var bar in _bars)
        {
            int steps = frame - Lead - bar.Delay;
            float left = bar.Short;
            for (int step = 0; step < steps && left > 0f; step++) left = left * Closing < Settled ? 0f : left * Closing;
            foreach (float side in stackalloc[] { 1f, -1f })
            {
                var place = Matrix4x4.CreateTranslation(0f, bar.Height, bar.Depth + (side < 0f ? bar.Step : 0f)) * turn;
                bool shown = true;
                for (int corner = 0; corner < 8; corner++)
                {
                    // Corners 0 to 7: (0 or 7, ±0.4, −0.8 or 0), the 0 end where the halves meet.
                    bool far = (corner & 1) != 0;
                    float y = corner is 0 or 1 or 2 or 3 ? Half : -Half, z = corner is 0 or 1 or 6 or 7 ? -Thickness : 0f;
                    float x = far ? (bar.Meet + Length) * side : bar.Meet + left * side;
                    var at = Vector3.Transform(new Vector3(x, y, z), place);
                    float away = Distance - at.Z;
                    // The retail drops a half with any corner behind the eye or off the GS's drawing range.
                    if (away <= 0.01f) { shown = false; break; }
                    seen[corner] = new Vector3(160f + at.X * across / away, 112f - at.Y * focal / away, away);
                    if (MathF.Abs(seen[corner].X - 160f) > 1280f || MathF.Abs(seen[corner].Y - 112f) > 1024f) { shown = false; break; }
                }
                if (!shown) continue;
                float row = (bar.Row + (side < 0f ? 1f : 0f)) / 8f;
                var uvs = new[] { new Vector2(0f, row), new Vector2(63f / 64f, row), new Vector2(0f, row + 2f / 8f), new Vector2(63f / 64f, row + 2f / 8f) };
                foreach (var (level, a, b, c, d) in Faces)
                {
                    var colour = new Vector4((level * 0x1b >> 7) / 128f, (level * 0x1b >> 7) / 128f, (level * 0x19 >> 7) / 128f, 1f);
                    var polygon = new PortableScreenPolygon(new[] { Flat(seen[a]), Flat(seen[b]), Flat(seen[c]), Flat(seen[d]) },
                        new[] { colour, colour, colour, colour }, uvs, PictureName, Depth: Depth);
                    faces.Add(((seen[a].Z + seen[b].Z + seen[c].Z + seen[d].Z) / 4f, polygon));
                }
            }
        }
        // The retail depth-tests the bars; drawn in the screen's list order, the farther faces go first.
        faces.Sort((p, q) => q.Far.CompareTo(p.Far));
        foreach (var face in faces) _polygons.Add(face.Polygon);
        // What the screen shows in front of the bars, after them in the same list: the screen's polygons are ordered only
        // within one list, and none of them hides another by depth.
        if (front != null) _polygons.AddRange(front);
        Dictionary<string, RasterImage>? fresh = null;
        if (!_given.Contains(PictureName)) (fresh ??= new(StringComparer.Ordinal))[PictureName] = Picture;
        if (frontPictures != null)
            foreach (var (name, picture) in frontPictures)
                if (!_given.Contains(name)) (fresh ??= new(StringComparer.Ordinal))[name] = picture;
        field.ShowScreenPolygons(Key, _polygons, fresh);
        if (fresh != null) _given.UnionWith(fresh.Keys);
    }

    /// <summary>Takes the background off <paramref name="field"/>.</summary>
    public static void Hide(IPortableFieldPresentation field) => field.HideScreenPolygons(Key);

    private const string Key = "menu_backdrop";

    /// <summary>
    /// The frames before the bars' first move, counted from the screen's first frame: one for the task's first pass,
    /// and five more the longplay shows (its lower left fills 12% at frame 10, half at 16 and wholly by 30, which the
    /// 60 Hz moves follow when they start five frames later; at 30 Hz they fill far too slowly).
    /// </summary>
    private const int Lead = 6;

    /// <summary>The faces drawn (the top, the front, the bottom, the meeting end): their level and corners in strip order.</summary>
    private static readonly (int Level, int A, int B, int C, int D)[] Faces = { (0xb0, 1, 3, 0, 2), (0x80, 3, 5, 2, 4), (0x50, 5, 7, 4, 6), (0x40, 0, 2, 6, 4) };

    private static Vector2 Flat(Vector3 point) => new(point.X, point.Y);
}
