// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Wol.Engine.Imaging;
using Wol.Engine.World;

namespace Wol.Games.Saga.Runtime;

/// <summary>
/// The U.M.N.'s backdrop (tskUmnBgCubeMain): the cube <c>endou/umn/cube.lex</c> grown 7.5 times about its centre, seen
/// through the U.M.N.'s camera (4 units back from the centre on the mail screen, beside the Procurator in its talk). It starts at a random
/// turn about each axis (xglFRand) and turns 0.001 radians further about each every frame, turned about x, then y, then
/// z. It is lit by an ambient light of 1 and three parallel lights of 0.8 (the table at 0xa11e60: the ambient at
/// 0xa11e60, the three colours at 0xa11e80, 0xa11e90 and 0xa11ea0, the directions at 0xa11eb0, 0xa11ec0 and 0xa11ed0).
/// The directions are taken as the table holds them, (1, 1, 0.5), (-1, 1, 0) and (0, 1, -1), and not made unit vectors:
/// the actors' own table holds unit vectors, which the renderer makes unit itself, while this one is written out as the
/// lights are meant to weigh. The longplay's backdrop measures at the weight these give: its blue field stands at
/// (13, 59, 110), which is the cube's own picture (3, 31, 58) at the light of about 1.9, where unit vectors would leave
/// it at 1.55 and the field at (4, 46, 86).
/// <para>
/// The cube's material draws it a second time over the first (nmlPacketAddReflectParam): with the picture the material
/// reflects, a window of the cube's own sheet half as wide as the cube's own picture and with a palette of its own,
/// which is added over the cube in the material's share of it (0.35, the share the material names; the model's fitted
/// share is for a pass that reflects the picture it draws with, which this one does not). Its texture coordinates are
/// the cube's own, folded into that window, so the picture repeats twice as often over the cube as the cube's own does:
/// the longplay's backdrop shows its bright patches scattered over the blue field (3432 s), where our cube showed none.
/// <para>
/// The console sampled its textures bilinearly, and the engine's screen polygons now sample their picture with a
/// filter the game asks for, as its screen quads already do (PortableScreenPolygon's Smooth). The cube's own picture
/// and the reflected window are drawn as textured pieces and sampled per pixel, as the console sampled them: the
/// field is smooth and stands at (11, 63, 117), where the longplay's stands at (14, 57, 110) (3487 s).
/// </para>
/// <para>
/// The dots the longplay's field carries are the lamp the material reflects: the reflected picture is a lamp on a
/// dark ground, and the console sampled it per pixel, so each lamp came out as a soft filled ball (3487 s). Sampled
/// at the corners of a piece, as the game once did, the lamp was smaller than a piece, so the corners that fell
/// inside it were few and our dots were rings around a dull centre where the longplay's are filled. The engine
/// samples the reflected picture now, so the balls are filled as the console's are.
/// </para>
/// <para>
/// The U.M.N. opens over a still of the field (endPrintDirectFrameCopy), which UmnInterface2Main draws over the cube as
/// a fan from the screen's centre to its corners and fades out: the centre's alpha starts at 0x80 and loses 8 a frame,
/// the corners' lose 2, so the field clears from the middle outward. The field stays drawn under the screen here, so the
/// cube is drawn over it with each corner as opaque as the still would be clear there.
/// </para>
/// </summary>
public sealed class RetailUmnCube
{
    private const float Grown = 7.5f, Turning = 0.001f, Ambient = 1f, Parallel = 0.8f;

    /// <summary>How far ahead of the eye a corner must lie to be drawn: the cube's sides pass beside the eye and are cut there.</summary>
    private const float Nearest = 0.05f;


    private static readonly Vector3[] Lights = { new(1f, 1f, 0.5f), new(-1f, 1f, 0f), new(0f, 1f, -1f) };

    private readonly RetailMenuFormation.Surface[] _surfaces;
    private readonly Dictionary<string, RasterImage> _pictures = new(StringComparer.Ordinal);
    private readonly List<PortableScreenPolygon> _polygons = new();
    private readonly HashSet<string> _given = new(StringComparer.Ordinal);
    private Vector3 _turn;

    /// <summary>The still's alpha at the fan's centre and corners (0x80 opaque), and what each loses a frame.</summary>
    private const int StillAlpha = 0x80, CentreFade = 8, CornerFade = 2;

    private const string Key = "umn_cube";

    public RetailUmnCube(RetailMenuFormation.Surface[] surfaces, IReadOnlyDictionary<string, RasterImage> loaded, Func<string, bool> installed, Func<string, RasterImage> loadImage, Random dice)
    {
        _surfaces = surfaces;
        foreach (string picture in surfaces.SelectMany(surface => new[] { surface.Picture, surface.Reflection }).Where(picture => picture.Length > 0).Distinct())
            if (loaded.TryGetValue(picture, out var image)) _pictures[picture] = image;
            else if (installed(picture)) _pictures[picture] = loadImage(picture);
        _turn = new Vector3(dice.NextSingle(), dice.NextSingle(), dice.NextSingle());
    }

    /// <summary>
    /// A camera the cube is seen through: its view, its field across the 448-line screen's height, the screen point its
    /// picture is centred on and the window it is cut to (left, top, right, bottom in the 512-by-448 frame; none for
    /// the whole screen), and the depth its pieces are drawn at.
    /// </summary>
    public readonly record struct Sight(Matrix4x4 View, float FieldOfView, Vector2 Centre, Vector4? Window, float Depth);

    /// <summary>
    /// Shows the cube on <paramref name="field"/>'s screen <paramref name="frames"/> frames after the U.M.N. opened,
    /// through each of <paramref name="sights"/> in turn (the U.M.N.'s camera, then the talk's close-ups), each
    /// sight's pieces farthest first; each call turns it a frame on.
    /// </summary>
    public void Show(IPortableFieldPresentation field, int frames, IReadOnlyList<Sight> sights)
    {
        _polygons.Clear();
        // The still's alpha after this frame's step at the fan's centre and at its corners, as shares of opaque.
        float centre = Math.Max(0, StillAlpha - CentreFade * (frames + 1)) / (float)StillAlpha;
        float corner = Math.Max(0, StillAlpha - CornerFade * (frames + 1)) / (float)StillAlpha;
        var turn = Matrix4x4.CreateRotationX(_turn.X) * Matrix4x4.CreateRotationY(_turn.Y) * Matrix4x4.CreateRotationZ(_turn.Z);
        _turn += new Vector3(Turning);
        foreach (var sight in sights) See(sight);
        void See(Sight sight)
        {
            var view = sight.View;
            float depth = sight.Depth;
            float focal = 224f / MathF.Tan(sight.FieldOfView / 2f), across = focal * 512f / (448f * 4f / 3f);
            var pieces = new List<(float Far, PortableScreenPolygon Polygon)>();
            var lamps = new List<PortableScreenPolygon>();
            var cut = new Corner[3];
            var kept = new List<Corner>(8);
            foreach (var surface in _surfaces)
            {
                if (surface.Picture.Length > 0 && !_pictures.ContainsKey(surface.Picture)) continue;
                // The picture the material reflects, and the scale its window takes of the cube's own: the reflected
                // window is half as wide as the cube's own picture, so the picture repeats twice as often over the cube.
                string reflection = string.Empty;
                var scale = Vector2.Zero;
                if (surface.Reflection.Length > 0 && surface.ReflectionStrength > 0f
                    && _pictures.TryGetValue(surface.Reflection, out var lamp) && _pictures.TryGetValue(surface.Picture, out var drawn))
                {
                    reflection = surface.Reflection;
                    scale = new Vector2((float)drawn.Width / lamp.Width, (float)drawn.Height / lamp.Height);
                }
                for (int first = 0; first + 2 < surface.Points.Length; first += 3)
                {
                    // Each corner stands in the camera's view: x right, y up, −z ahead.
                    Corner At(int corner) => new(Vector3.Transform(Vector3.Transform(surface.Points[corner], turn) * Grown, view), surface.Uvs.Length > corner ? surface.Uvs[corner] : Vector2.Zero,
                        Lit(Vector3.TransformNormal(surface.Normals[corner], turn), surface.Diffuse));
                    Corner a = At(first), b = At(first + 1), c = At(first + 2);
                    // Only the cube's inner side shows: a face turned toward the eye is dropped, so the near walls let the
                    // far ones through (longplay 3431 s). The faces are small (an eighth of a side), so the screen's even
                    // mapping of their pictures stays close to the GS's perspective one.
                    var outward = Vector3.Cross(b.At - a.At, c.At - a.At);
                    if (Vector3.Dot(outward, Vector3.TransformNormal(Vector3.TransformNormal(surface.Normals[first], turn), view)) < 0f) outward = -outward;
                    if (Vector3.Dot(outward, -a.At) > 0f) continue;
                    Piece(a, b, c);

                    // The cube's own texture coordinates, folded into the reflected window: the picture repeats over
                    // the cube as often as the window takes of it.
                    Vector2 Folded(Vector2 uv)
                    {
                        float u = uv.X * scale.X, v = uv.Y * scale.Y;
                        return new Vector2(u - MathF.Floor(u), v - MathF.Floor(v));
                    }

                    void Piece(Corner p, Corner q, Corner r)
                    {
                        // Cut the piece where it passes the eye's nearest plane, then fan what is left into triangles.
                        kept.Clear();
                        cut[0] = p; cut[1] = q; cut[2] = r;
                        for (int k = 0; k < 3; k++)
                        {
                            Corner from = cut[k], to = cut[(k + 1) % 3];
                            float awayFrom = -from.At.Z, awayTo = -to.At.Z;
                            if (awayFrom >= Nearest) kept.Add(from);
                            if ((awayFrom >= Nearest) != (awayTo >= Nearest)) kept.Add(Corner.Lerp(from, to, (awayFrom - Nearest) / (awayFrom - awayTo)));
                        }
                        // Then onto the 512-by-448 frame, cut to the sight's window.
                        float far = 0f;
                        var flat = new List<Corner>(kept.Count + 4);
                        foreach (var k in kept)
                        {
                            far -= k.At.Z;
                            flat.Add(k with { At = new Vector3(sight.Centre.X + across * k.At.X / -k.At.Z, sight.Centre.Y - focal * k.At.Y / -k.At.Z, 0f) });
                        }
                        if (sight.Window is { } window)
                            foreach (var (axis, edge, keepAbove) in new[] { (0, window.X, true), (1, window.Y, true), (0, window.Z, false), (1, window.W, false) })
                            {
                                if (flat.Count == 0) break;
                                var inside = new List<Corner>(flat.Count + 1);
                                for (int k = 0; k < flat.Count; k++)
                                {
                                    Corner from = flat[k], to = flat[(k + 1) % flat.Count];
                                    float a = axis == 0 ? from.At.X : from.At.Y, b = axis == 0 ? to.At.X : to.At.Y;
                                    bool inFrom = keepAbove ? a >= edge : a <= edge, inTo = keepAbove ? b >= edge : b <= edge;
                                    if (inFrom) inside.Add(from);
                                    if (inFrom != inTo) inside.Add(Corner.Lerp(from, to, (edge - a) / (b - a)));
                                }
                                flat = inside;
                            }
                        for (int k = 1; k + 1 < flat.Count; k++)
                        {
                            Corner x = flat[0], y = flat[k], z = flat[k + 1];
                            static Vector2 Seen(Vector3 at) => new(at.X * 320f / 512f, at.Y / 2f);
                            var points = new[] { Seen(x.At), Seen(y.At), Seen(z.At) };
                            var colours = new[] { Shown(x.Colour, points[0]), Shown(y.Colour, points[1]), Shown(z.Colour, points[2]) };
                            var polygon = surface.Picture.Length > 0
                                ? new PortableScreenPolygon(points, colours, new[] { x.Uv, y.Uv, z.Uv }, surface.Picture, Depth: depth, Smooth: true)
                                : new PortableScreenPolygon(points, colours, Depth: depth);
                            pieces.Add((far, polygon));
                            if (reflection.Length > 0)
                            {
                                // The reflected picture, added over the cube: the cube's own texture coordinates, folded
                                // into the window the material's clamp names, and the material's share of the picture.
                                // The console sampled its textures bilinearly and the engine samples a screen polygon's
                                // picture as the polygon asks, so the piece carries the reflected picture itself and the
                                // engine samples it per pixel: the lamp's glow comes out as the console's soft ball
                                // (3487 s) rather than the rings our own corner sampling left around a dull centre.
                                float share = surface.ReflectionStrength;
                                var lit = new[] { new Vector4(share, share, share, Shown(x.Colour, points[0]).W),
                                    new Vector4(share, share, share, Shown(y.Colour, points[1]).W),
                                    new Vector4(share, share, share, Shown(z.Colour, points[2]).W) };
                                lamps.Add(new PortableScreenPolygon(points, lit, new[] { Folded(x.Uv), Folded(y.Uv), Folded(z.Uv) }, reflection, Blend: "add", Depth: depth, Smooth: true));
                            }
                        }
                    }
                }
            }
            // The retail depth-tests the cube; drawn in the screen's list order, the farther pieces go first.
            pieces.Sort((p, q) => q.Far.CompareTo(p.Far));
            foreach (var piece in pieces) _polygons.Add(piece.Polygon);
            // The reflected picture is added over the cube, and over the closer sight's cube with it.
            foreach (var lamp in lamps) _polygons.Add(lamp);
        }
        Dictionary<string, RasterImage>? fresh = null;
        foreach (var (name, picture) in _pictures)
            if (!_given.Contains(name)) (fresh ??= new(StringComparer.Ordinal))[name] = picture;
        field.ShowScreenPolygons(Key, _polygons, fresh);
        if (fresh != null) _given.UnionWith(fresh.Keys);

        // A corner's light, as opaque as the still is clear at its place on the 320-by-224 screen: the fan shades the
        // still from its centre's alpha to its corners' along each ray out to the screen's edge.
        Vector4 Shown(Vector4 light, Vector2 at)
        {
            float outward = Math.Min(1f, Math.Max(MathF.Abs(at.X - 160f) / 160f, MathF.Abs(at.Y - 112f) / 112f));
            return light with { W = 1f - (centre + (corner - centre) * outward) };
        }

    }

    /// <summary>Takes the cube off <paramref name="field"/>.</summary>
    public static void Hide(IPortableFieldPresentation field) => field.HideScreenPolygons(Key);

    /// <summary>The light at a corner, which the screen's polygons multiply the texel by; the GS lets it brighten to 255/128.</summary>
    private static Vector4 Lit(Vector3 normal, Vector3 diffuse)
    {
        var facing = normal.LengthSquared() > 0f ? Vector3.Normalize(normal) : Vector3.Zero;
        float parallel = Lights.Sum(direction => Parallel * MathF.Max(0f, Vector3.Dot(facing, direction)));
        return new Vector4(Vector3.Min(new Vector3(Ambient) + diffuse * parallel, new Vector3(255f / 128f)), 1f);
    }

    /// <summary>A corner of a piece: where it stands about the cube's centre, its texture coordinate and its light.</summary>
    private readonly record struct Corner(Vector3 At, Vector2 Uv, Vector4 Colour)
    {
        public static Corner Lerp(Corner p, Corner q, float t) => new(Vector3.Lerp(p.At, q.At, t), Vector2.Lerp(p.Uv, q.Uv, t), Vector4.Lerp(p.Colour, q.Colour, t));
    }
}
