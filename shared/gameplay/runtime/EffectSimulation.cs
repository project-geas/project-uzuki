// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Wol.Engine.Imaging;
using Wol.Engine.World;

namespace Wol.Games.Saga.Runtime;

/// <summary>
/// One resolved particle billboard for a frame of <see cref="EffectSimulation"/>, ready for any host renderer to draw.
/// </summary>
public readonly record struct EffectSprite(
    EffectDefinition.Picture Picture,
    string Blend,
    Vector3 LocalPosition,
    Vector3 Scale,
    float TurnDegrees,
    float Red,
    float Green,
    float Blue,
    float Alpha,
    Vector2 Centre = default,
    bool Flat = false);

/// <summary>
/// One particle drawn as a model for a frame of <see cref="EffectSimulation"/> (sefDrawParticleList's model pass,
/// svRotMatrixScale and svDrawModel): the model's actor asset, the blend of its line, its place in the effect, its size
/// along each of its axes, its turn about each axis in degrees, the order they are turned in (the rotation track's
/// flags: 0x2000 X, Y, Z; 0x4000 Y, Z, X; else Y, X, Z), the turn of the unit its line is placed on (the line's local
/// frame, sefCalcLocalMatrix: a model stands as its unit stands), and the colour and alpha it is drawn with.
/// </summary>
public readonly record struct EffectModelParticle(
    string Actor,
    string Blend,
    Vector3 LocalPosition,
    Vector3 Scale,
    Vector3 TurnDegrees,
    int Order,
    Matrix4x4 Frame,
    Vector4 Colour);

/// <summary>
/// The light a line of an effect casts for a frame (sefAddLightActor): where it stands in the effect, its colour as its
/// track keys it (128 a full light) and how far it reaches, in units of the scene.
/// </summary>
public readonly record struct EffectLight(Vector3 LocalPosition, Vector3 Colour, float Reach);

/// <summary>
/// Pure retail particle scheduler and simulator (<c>EffectDefinition</c> slots, lines, retail LCG <c>+0x3039</c>,
/// emission intervals, lifetimes, gravity, tracks, and worn picture selection), with zero rendering-backend references.
/// </summary>
public sealed class EffectSimulation
{

    public EffectDefinition? Definition { get; set; }
    public Vector3 Size { get; set; } = Vector3.One;

    /// <summary>
    /// The place a track counts its points from (sefGetPoint): given the number the track's first prefix names, the
    /// transform of the user, of the unit it reaches or of a point on either, in the effect's own space; null when the
    /// number names the effect's own place.
    /// </summary>
    public Func<int, Matrix4x4?>? Anchor { get; set; }

    /// <summary>
    /// The size, in units of the scene, of a unit a track counts a point from an anchor in. The battle's longplay puts
    /// Shion's blast (c_so01: ten above the unit it reaches) at the middle of the unit, so a battle counts these points
    /// in tenths; the effect's own places are hundredths.
    /// </summary>
    public float AnchorUnit { get; set; } = EffectDefinition.Hundredth;

    /// <summary>
    /// The effect's own turn (the matrix sefGetSpeed applies to a direction of mode 1): the battle's axes for a battle
    /// effect; none for an effect drawn in its own frame.
    /// </summary>
    public Matrix4x4 Turn { get; set; } = Matrix4x4.Identity;

    public bool Shown { get; set; }
    public int Flags { get; set; }
    public int Particles => _lines.Sum(running => running.Count);
    public int Frames => _frame;
    /// <summary>Whether the effect has played out (sefIsDeadSchduler): it began, every line started and none is left.</summary>
    public bool Ended => _running && _lines.Count == 0 && Definition != null && _started.Count == Definition.Slots.Sum(slot => slot.Lines.Count);
    public IReadOnlyList<EffectSprite> Sprites => _sprites;
    /// <summary>The particles drawn as models this frame.</summary>
    public IReadOnlyList<EffectModelParticle> ModelParticles => _models;
    /// <summary>The lights the lines cast this frame, in the order the lines run.</summary>
    public IReadOnlyList<EffectLight> Lights => _lights;

    private readonly List<Running> _lines = new();
    private readonly List<EffectDefinition.Line> _started = new();
    private readonly List<EffectSprite> _sprites = new();
    private readonly List<EffectModelParticle> _models = new();
    private readonly List<EffectLight> _lights = new();
    private int _frame;
    private uint _random = 12345;
    private bool _running;

    /// <summary>Advances the effect by one frame and populates <see cref="Sprites"/>.</summary>
    public void Step()
    {
        _sprites.Clear();
        _models.Clear();
        _lights.Clear();
        if (!Shown || Definition == null) return;
        if (!_running)
        {
            _running = true;
            _frame = 0;
        }
        _frame++;

        // The retail scheduler counts its frames from 0 and counts one only after its step (sefExecScheduler), and a
        // slot and its lines start when that count reaches their starts (sefExecEffectData): a line starting at frame
        // 72 starts in the 73rd step.
        int counted = _frame - 1;
        foreach (EffectDefinition.Slot slot in Definition.Slots)
        {
            if (counted < slot.Start) continue;
            foreach (EffectDefinition.Line line in slot.Lines)
            {
                if (counted < slot.Start + line.Start) continue;
                if (_started.Contains(line)) continue;
                _started.Add(line);
                _lines.Add(new Running(this, line, line.Parent >= 0 && line.Parent < slot.Lines.Count ? slot.Lines[line.Parent] : null));
            }
        }
        // The lines run in the order they started (sefExecScheduler), so a line's parent makes its particles before the
        // line looks for them: kos_bw01's bursts on the unit F·GSHOT reaches hang off a parent whose particles live one
        // step, and stepped the other way round they found none (longplay 1463 s), and the first light to reach a unit
        // is the earliest line's.
        var ended = new List<Running>();
        foreach (var running in _lines)
            if (!running.Tick(_sprites)) ended.Add(running);
        foreach (var running in ended) _lines.Remove(running);
    }

    /// <summary>
    /// Transforms the current frame's sprites into portable world-space billboards for
    /// <see cref="IPortableFieldPresentation.SetEffectBillboards"/>. A sprite whose picture is centred off its particle
    /// (its line's size track) stands that far from it along the camera's right and up, turned by the sprite's roll and
    /// stretched by its scale, as sefDrawParticle builds the quad's corners round the particle in the camera's rolled,
    /// scaled axes: the lines of c_so07 hang rays off Shion's case in every direction their rolls give, not all upward.
    /// </summary>
    /// <param name="worldTransform">The effect's own frame in the scene.</param>
    /// <param name="camera">The camera the billboards face; without one, the scene's own x and y stand for its right and up.</param>
    public void FillPortableBillboards(Matrix4x4 worldTransform, List<PortableBillboard> output, PortableCameraView? camera = null)
    {
        output.Clear();
        Vector3 right = camera?.Right ?? Vector3.UnitX, up = camera?.Up ?? Vector3.UnitY;
        foreach (var sprite in _sprites)
        {
            if (sprite.Flat) continue;
            var worldPos = Vector3.Transform(sprite.LocalPosition, worldTransform);
            if (sprite.Centre != Vector2.Zero)
            {
                float angle = sprite.TurnDegrees * MathF.PI / 180f, cos = MathF.Cos(angle), sin = MathF.Sin(angle);
                worldPos += (right * cos + up * sin) * (sprite.Centre.X * sprite.Scale.X)
                          + (up * cos - right * sin) * (sprite.Centre.Y * sprite.Scale.Y);
            }
            float pixelSize = sprite.Picture.Width > 0 ? sprite.Picture.Size.X / sprite.Picture.Width : 0.01f;
            output.Add(new PortableBillboard(
                sprite.Picture.File,
                sprite.Blend,
                worldPos,
                pixelSize,
                sprite.Scale,
                sprite.TurnDegrees,
                new Vector4(sprite.Red, sprite.Green, sprite.Blue, sprite.Alpha)));
        }
    }

    /// <summary>The quads the effect draws on the screen this frame.</summary>
    private readonly List<PortableScreenQuad> _screenQuads = new();

    /// <summary>The pictures the effect has given the screen: the engine keeps one once a quad of a drawing uses it.</summary>
    private readonly HashSet<string> _screenPictures = new(StringComparer.Ordinal);

    /// <summary>
    /// Draws the frame's sprites drawn on the screen (sefDrawParticle2D) as quads named <paramref name="group"/>, on a
    /// screen <paramref name="screen"/> wide and high whose layer is half that: each particle's point counts from the
    /// middle of a 512 by 448 frame, in pixels, that the screen shows <paramref name="screen"/> wide, and its picture,
    /// centred on it, is as many of those pixels as it has, scaled. <paramref name="all"/> draws every sprite so, as an
    /// effect made without a place does (sefDrawEffect2D); otherwise only the lines drawn flat are.
    /// </summary>
    /// <param name="load">The picture of a sprite, by its file.</param>
    public void ShowScreen(IPortableFieldPresentation field, string group, Vector2 screen, bool all, Func<string, RasterImage> load)
    {
        _screenQuads.Clear();
        float wide = screen.X / 512f;
        Dictionary<string, RasterImage>? fresh = null;
        foreach (var sprite in _sprites)
        {
            if (!all && !sprite.Flat || sprite.Picture.File.Length == 0 || sprite.Picture.Width <= 0) continue;
            var point = sprite.LocalPosition / EffectDefinition.Hundredth;
            float width = sprite.Picture.Width * sprite.Scale.X * wide, height = sprite.Picture.Height * sprite.Scale.Y;
            float x = screen.X / 2f + point.X * wide, y = screen.Y / 2f + point.Y;
            _screenQuads.Add(new PortableScreenQuad(sprite.Picture.File,
                new Vector2((x - width / 2f) / 2f, (y - height / 2f) / 2f), new Vector2(width / 2f, height / 2f),
                Tint: new Vector4(sprite.Red, sprite.Green, sprite.Blue, sprite.Alpha), Blend: sprite.Blend,
                RotationRadians: sprite.TurnDegrees * MathF.PI / 180f, Smooth: true));
            if (_screenPictures.Add(sprite.Picture.File)) (fresh ??= new Dictionary<string, RasterImage>(StringComparer.Ordinal))[sprite.Picture.File] = load(sprite.Picture.File);
        }
        if (_screenQuads.Count > 0) field.ShowScreenQuads(group, _screenQuads, fresh, Vector2.Zero);
        else HideScreen(field, group);
    }

    /// <summary>Takes away the quads the effect draws on the screen, if it has drawn any.</summary>
    public void HideScreen(IPortableFieldPresentation field, string group)
    {
        if (_screenPictures.Count > 0) field.HideScreenQuads(group);
    }

    /// <summary>The actors the particles drawn as models wear, by the model and blend they were made for.</summary>
    private readonly Dictionary<string, List<string>> _modelActors = new(StringComparer.Ordinal);

    /// <summary>
    /// Draws the particles that wear a model (sefDrawParticleList's model pass): each takes an actor of its model and
    /// blend, made the first time, and stands where the particle is, scaled along each axis and turned about each by its
    /// line's tracks in the order the rotation track names (svRotMatrixScale), in the effect's own frame; it is drawn in
    /// the particle's colour and alpha (svDrawModel). Actors no particle wears this frame are hidden.
    /// svDrawModel lights every particle's model with the studio's light (xglStudioGetLight2's matrices, which SGsInitEnv
    /// copies), whatever its blend: the add/subtract matrix 0x40d530 is the same copy as 0x40d4f0 and nothing else
    /// writes it: the particle's colour, in 128ths, takes the place of the light matrix's fourth row, which scales what the
    /// lights cast on it, so its directional lights are that much brighter and its ambient is left as the studio's. Its
    /// faces turned from the lights stay as dark as the ambient: Blaster's glyph rings are dark bands with lit edges
    /// (longplay 1202.4 s), not a flat tint of their picture.
    /// </summary>
    /// <param name="field">The scene the actors stand in.</param>
    /// <param name="worldTransform">The effect's own frame in the scene.</param>
    /// <param name="model">The scene's model of an actor asset in a blend, loaded the first time; -1 when there is none.</param>
    /// <param name="group">The name the effect's actors are named after, unique to it.</param>
    /// <param name="studio">The studio's light that lights particles' models, or none to draw them in their colour.</param>
    public void ShowModels(IPortableFieldPresentation field, Matrix4x4 worldTransform, Func<string, string, int> model, string group, PortableVertexLight? studio = null)
    {
        var worn = new Dictionary<string, int>(StringComparer.Ordinal);
        var turnWorld = worldTransform with { M41 = 0f, M42 = 0f, M43 = 0f };
        foreach (var particle in _models)
        {
            // A model scaled to nothing along an axis covers nothing: it is left hidden rather than given no volume.
            if (MathF.Abs(particle.Scale.X) < 1e-4f || MathF.Abs(particle.Scale.Y) < 1e-4f || MathF.Abs(particle.Scale.Z) < 1e-4f) continue;
            string key = particle.Actor + "|" + particle.Blend;
            int index = worn.GetValueOrDefault(key);
            if (!_modelActors.TryGetValue(key, out var pool)) _modelActors[key] = pool = new List<string>();
            if (index >= pool.Count)
            {
                int loaded = model(particle.Actor, particle.Blend);
                string id = $"{group}_model{_modelActors.Values.Sum(list => list.Count)}";
                if (loaded < 0 || !field.AddActor(id, loaded, Vector3.Zero)) continue;
                pool.Add(id);
            }
            worn[key] = index + 1;
            string actor = pool[index];
            const float Degree = MathF.PI / 180f;
            var (x, y, z) = (Matrix4x4.CreateRotationX(particle.TurnDegrees.X * Degree), Matrix4x4.CreateRotationY(particle.TurnDegrees.Y * Degree), Matrix4x4.CreateRotationZ(particle.TurnDegrees.Z * Degree));
            var turn = particle.Order switch { 0x2000 => x * y * z, 0x4000 => y * z * x, _ => y * x * z };
            field.SetActorBasisTransform(actor, Vector3.Transform(particle.LocalPosition, worldTransform), Matrix4x4.CreateScale(particle.Scale) * turn * particle.Frame * turnWorld);
            if (studio != null)
            {
                var shade = new Vector3(particle.Colour.X, particle.Colour.Y, particle.Colour.Z);
                field.SetActorVertexLight(actor, studio with { Colours = studio.Colours.Select(colour => colour * shade).ToArray() });
                field.SetActorColour(actor, new Vector4(1f, 1f, 1f, particle.Colour.W));
            }
            else field.SetActorColour(actor, particle.Colour);
            field.SetActorVisible(actor, true);
        }
        foreach (var (key, pool) in _modelActors)
            for (int index = worn.GetValueOrDefault(key); index < pool.Count; index++) field.SetActorVisible(pool[index], false);
    }

    /// <summary>Takes the actors of the particles drawn as models out of the scene.</summary>
    public void RemoveModels(IPortableFieldPresentation field)
    {
        foreach (var pool in _modelActors.Values)
            foreach (string actor in pool) field.RemoveActor(actor);
        _modelActors.Clear();
    }

    public void Clear()
    {
        _lines.Clear();
        _sprites.Clear();
        _models.Clear();
    }

    public void Rewind()
    {
        Clear();
        _started.Clear();
        _running = false;
        _frame = 0;
    }

    private uint Draw()
    {
        // The retail's generator (sefRandf and its kin): times 0x41c64e6d, plus 0x3039.
        _random = _random * 0x41c64e6du + 0x3039;
        return (_random >> 16) & 0x7fff;
    }

    private sealed class Running
    {
        public EffectSimulation Sim { get; }
        public EffectDefinition.Line Line { get; }
        private int _tick;
        private int _counter;
        private readonly List<Particle> _particles = new();
        private readonly int _end;
        private readonly EffectDefinition.Line? _parent;

        public int Count => _particles.Count;

        /// <summary>
        /// Whether the line is drawn on the screen rather than in the scene: sefDrawParticleList keeps a line whose
        /// position or direction counts from place 3 for the 2D pass (sefDrawParticle2D), where its points are the
        /// frame's pixels from its middle, wherever the effect stands. A unit's death in a battle (def007) washes the
        /// whole screen in its turning colours so (longplay 2110.5 to 2111.3 s).
        /// </summary>
        public bool Flat { get; }

        public Running(EffectSimulation sim, EffectDefinition.Line line, EffectDefinition.Line? parent)
        {
            Sim = sim;
            Line = line;
            _parent = parent;
            _end = line.End == 0 ? -1 : line.End - line.Start;
            Flat = Kind(line.Position) == 3 || Kind(line.Direction) == 3;
        }

        public bool Tick(List<EffectSprite> output)
        {
            _tick++;
            // Past its end a line stops at once if it makes no particles, or else at the first step that finds none of
            // them left from the step before (sefExecLineData reads the count its last step kept), one step after the
            // last of them died.
            if (_end >= 0 && _tick > _end && (Line.Count == 0 || _particles.Count == 0)) return false;
            // The retail counts the places of an effect in hundredths of a unit, as it counts the speeds of its particles.
            Vector3 at = new(Line.Position.Value(_tick, 0), Line.Position.Value(_tick, 1), Line.Position.Value(_tick, 2));
            Vector3 aim = new(Line.Target.Value(_tick, 0), Line.Target.Value(_tick, 1), Line.Target.Value(_tick, 2));
            Vector3 position = Placed(Line.Position, at * EffectDefinition.Hundredth);
            Vector3 target = Placed(Line.Target, aim * EffectDefinition.Hundredth);
            // The line lights the units near it while any of its colour is keyed (sefExecLineLocalData). The light stands at
            // the place its own track keys (sefExecLineData puts it at the line's +0xb0 by sefGetPosition, which
            // sefAddLightActor lights from), not where the particles start: Lightning Blast's glow stands on Shion
            // (point 0x100) and lights her back orange as she fires (longplay 948.7 s).
            if (Line.PointLight.Keys.Count > 0)
            {
                var colour = new Vector3(MathF.Truncate(Line.PointLight.Value(_tick, 0)), MathF.Truncate(Line.PointLight.Value(_tick, 1)), MathF.Truncate(Line.PointLight.Value(_tick, 2)));
                if (colour != Vector3.Zero)
                {
                    Vector3 lightAt = new(Line.Light.Value(_tick, 0), Line.Light.Value(_tick, 1), Line.Light.Value(_tick, 2));
                    Vector3 shining = Placed(Line.Light, lightAt * EffectDefinition.Hundredth);
                    // sefAddLightActor counts the reach in hundredths of a metre wherever the light stands ($gp-0x7820).
                    float reach = MathF.Truncate(Line.PointLight.Value(_tick, 3)) * EffectDefinition.Hundredth;
                    Sim._lights.Add(new EffectLight(shining, colour, reach));
                }
            }
            Vector3 direction = new(Line.Direction.Value(_tick, 0), Line.Direction.Value(_tick, 1), Line.Direction.Value(_tick, 2));
            int made = (int)Line.Particles.Value(_tick);
            int interval = (int)Line.Interval.Value(_tick);
            // A line makes its particles from its start to its end; those it made live out their lives after it.
            // A line whose parent line runs makes them once for each of that line's living particles, and none while it
            // has none (sefExecLineGlobalData); its points of kind 4 stand on that particle (sefGetPoint).
            if ((_end < 0 || _tick <= _end) && interval > 0 && _counter % interval == 0 && made > 0)
            {
                Running? parents = _parent != null ? Sim._lines.FirstOrDefault(running => running.Line == _parent) : null;
                IEnumerable<Particle?> from = parents != null ? parents._particles.ToArray() : new Particle?[] { null };
                foreach (Particle? parent in from)
                    for (int i = 0; i < made; i++)
                    {
                        // Each particle is born, and aimed, somewhere in its line's volumes.
                        Vector3 born = parent != null && Kind(Line.Position) == 4 ? parent.Position + (at + Spread(Line.Volume)) * EffectDefinition.Hundredth
                            : Placed(Line.Position, (at + Spread(Line.Volume)) * EffectDefinition.Hundredth);
                        Vector3 aimed = parent != null && Kind(Line.Target) == 4 ? parent.Position + (aim + Spread(Line.TargetVolume)) * EffectDefinition.Hundredth
                            : Placed(Line.Target, (aim + Spread(Line.TargetVolume)) * EffectDefinition.Hundredth);
                        Make(born, aimed, direction, parent);
                    }
            }
            _counter++;
            if (_counter > 0x3ff) _counter = 1;
            for (int i = _particles.Count - 1; i >= 0; i--)
                if (!_particles[i].Tick(output)) _particles.RemoveAt(i);
            return true;
        }

        /// <summary>
        /// A point in a volume (sefGetOfsRange), by the shape its track's first prefix names and the sizes it keys now:
        /// 0 anywhere in a ball, 1 on a sphere, 2 in a box, 3 and 4 in its upper and lower half, 5 on a ring tilted by
        /// its second and third sizes, 6 in a disc as high as its second size.
        /// </summary>
        private Vector3 Spread(EffectDefinition.Track volume)
        {
            if (volume.Keys.Count == 0) return Vector3.Zero;
            float a = volume.Value(_tick, 0), b = volume.Value(_tick, 1), c = volume.Value(_tick, 2);
            if (a == 0f && b == 0f && c == 0f) return Vector3.Zero;
            float Unit() => Sim.Draw() / 32768f;
            float Signed() => Unit() * 2f - 1f;
            Vector3 Sphere()
            {
                var v = new Vector3(Signed(), Signed(), Signed());
                return v.LengthSquared() < 0.000001f ? Vector3.UnitY : Vector3.Normalize(v);
            }
            Vector3 Circle(float radius)
            {
                float angle = Unit() * MathF.Tau;
                return new Vector3(MathF.Cos(angle) * radius, 0f, MathF.Sin(angle) * radius);
            }
            int shape = volume.Prefix.Count > 0 ? volume.Prefix[0] : 0;
            return shape switch
            {
                0 => Sphere() * (Unit() * a),
                1 => Sphere() * a,
                2 => new Vector3(Signed() * a, Signed() * b, Signed() * c) * 0.5f,
                3 => new Vector3(Signed() * a * 0.5f, Unit() * b * 0.5f, Signed() * c * 0.5f),
                4 => new Vector3(Signed() * a * 0.5f, -Unit() * b * 0.5f, Signed() * c * 0.5f),
                5 => Vector3.Transform(Circle(a), Matrix4x4.CreateRotationX(b * MathF.PI / 180f) * Matrix4x4.CreateRotationZ(c * MathF.PI / 180f)),
                6 => Circle(Unit() * a) + new Vector3(0f, Unit() * b, 0f),
                _ => Vector3.Zero,
            };
        }

        /// <summary>The kind of place a track's first prefix names, or -1 for none.</summary>
        private static int Kind(EffectDefinition.Track track) => track.Prefix.Count > 0 ? track.Prefix[0] : -1;

        /// <summary>The turn of the place a track's first prefix names, without its size: none for the effect's own frame.</summary>
        private Matrix4x4 Frame(EffectDefinition.Track track)
        {
            if (Flat || track.Prefix.Count == 0 || Sim.Anchor?.Invoke(track.Prefix[0]) is not { } from) return Matrix4x4.Identity;
            if (!Matrix4x4.Decompose(from, out _, out Quaternion turn, out _)) return Matrix4x4.Identity;
            return Matrix4x4.CreateFromQuaternion(turn);
        }

        /// <summary>A track's point, counted from the place the track's first prefix names.</summary>
        private Vector3 Placed(EffectDefinition.Track track, Vector3 point) =>
            !Flat && track.Prefix.Count > 0 && Sim.Anchor?.Invoke(track.Prefix[0]) is { } from
                ? Vector3.Transform(point / EffectDefinition.Hundredth * Sim.AnchorUnit, from)
                : point;

        private void Make(Vector3 position, Vector3 target, Vector3 direction, Particle? parent)
        {
            int life = Line.Life;
            if (Line.Extra > 0) life += (int)(Sim.Draw() % (uint)Line.Extra);
            // sefCreateParticle: a line that turns its particles starts each one turned by a random amount, its
            // rotation's second to fourth prefixes in degrees about x, y and z, centred on none; then each particle
            // moves that much faster than its line's speed by a random share of the speed's first prefix, in
            // hundredths (sefGetSpeed adds the two).
            Vector3 turned = Vector3.Zero;
            if (Line.Rotation.Prefix.Count >= 4)
            {
                float Range(int range) => Sim.Draw() / 32768f * range - range * 0.5f;
                turned = new Vector3(Range(Line.Rotation.Prefix[1]), Range(Line.Rotation.Prefix[2]), Range(Line.Rotation.Prefix[3]));
            }
            int extra = Line.Speed.Prefix.Count > 0 ? Line.Speed.Prefix[0] : 0;
            float more = Sim.Draw() / 32768f * extra * 0.01f;
            _particles.Add(new Particle(this, position, target, direction, more, life, turned, Frame(Line.Position), parent));
        }
    }

    private sealed class Particle
    {
        private readonly Running _running;
        private Vector3 _position;
        private readonly Vector3 _target;
        private readonly Vector3 _direction;
        /// <summary>
        /// The share of speed the particle was born with beyond its line's (the particle's +0x150, sefCreateParticle).
        /// </summary>
        private readonly float _more;
        /// <summary>
        /// The particle's own velocity beyond its keyed speed (+0x110): gravity pulls it down a frame at a time, and once
        /// the particle has landed it alone moves it.
        /// </summary>
        private Vector3 _drift;
        /// <summary>Whether the particle has struck its line's floor (+0x163); a landed particle no longer takes its keyed speed.</summary>
        private bool _landed;
        private int _age;
        private readonly int _life;
        private readonly Vector3 _turned;
        private readonly Matrix4x4 _frame;
        private readonly Particle? _parent;
        private Vector3 _velocity;

        /// <summary>Where the particle stands now.</summary>
        public Vector3 Position => _position;

        public Particle(Running running, Vector3 position, Vector3 target, Vector3 direction, float more, int life, Vector3 turned, Matrix4x4 frame, Particle? parent)
        {
            _running = running;
            _parent = parent;
            _turned = turned;
            _frame = frame;
            _position = position;
            _target = target;
            _direction = direction;
            _more = more;
            _life = life;
        }

        public bool Tick(List<EffectSprite> output)
        {
            // The line's speed is keyed by the particle's age as its step begins, the first step at age 0, and the share it
            // was born with is added (sefGetSpeed): a line keyed to stop stops each particle that many steps after its
            // birth, as the trap words' banner (ef10105c) settles beside the screen's centre.
            float speed = _running.Line.Speed.Value(_age) * 0.01f + _more;
            _age++;
            if (_life < _age) return false;
            EffectDefinition.Line line = _running.Line;
            Vector3 effect = _running.Sim.Size;
            Vector3 scale = line.Scale.Keys.Count > 0
                ? new Vector3(line.Scale.Value(_age, 0) / 64f * effect.X, line.Scale.Value(_age, 1) / 64f * effect.Y, 1f)
                : new Vector3(effect.X, effect.Y, 1f);
            // A picture rolls by its turn about z (sefDrawParticle reads the third of the particle's turns).
            float turn = _turned.Z + line.Rotation.Value(_age, 2);
            float red = line.Colour.Value(_age, 0) / 128f;
            float green = line.Colour.Value(_age, 1) / 128f;
            float blue = line.Colour.Value(_age, 2) / 128f;
            // The GS counts alpha in 128ths (ALPHA's FIX), so a line keyed past 128 adds or takes away more than its
            // colour: that much more colour, at full alpha. A mixed line is at most opaque.
            float alpha = line.Alpha.Value(_age) / 128f;
            if (alpha > 1f)
            {
                if (line.Blend is "add" or "subtract") { red *= alpha; green *= alpha; blue *= alpha; }
                alpha = 1f;
            }
            Vector2 centre = line.Size.Keys.Count > 0
                ? new Vector2(line.Size.Value(_age, 0), line.Size.Value(_age, 1)) * EffectDefinition.Hundredth
                : Vector2.Zero;
            // sefMoveParticle: the keyed speed (none once landed), then the drift with this frame's gravity in it. A line
            // with a collision has a floor (its height, in hundredths): a particle that falls to it stands on it, the
            // first time keeps its keyed speed in its drift, and bounces up with the collision's share (hundredths) of
            // its drift.
            _velocity = _landed ? Vector3.Zero : Direction() * speed;
            _position += _velocity;
            _drift.Y -= line.Gravity * 0.001f;
            _position += _drift;
            float floor = line.Height * 0.01f;
            if (line.Collision != 0 && _position.Y <= floor)
            {
                if (!_landed) _drift += _velocity;
                _landed = true;
                _position.Y = floor;
                _drift *= line.Collision * 0.01f;
                if (_drift.Y < 0f) _drift.Y = -_drift.Y;
            }
            int worn = Worn();
            EffectDefinition? definition = _running.Sim.Definition;
            if (definition != null && definition.Pictures.TryGetValue(worn, out var picture))
                output.Add(new EffectSprite(picture, line.Blend, _position, scale, turn, red, green, blue, alpha, centre, _running.Flat));
            else if (definition != null && definition.Models.TryGetValue(worn, out var model))
            {
                // A model keeps its size along its depth too, and turns about all three axes (sefCalcRotChange: the
                // rotation track's degrees, in the order its flags name).
                float deep = line.Scale.Keys.Count > 0 ? line.Scale.Value(_age, 2) / 64f * effect.Z : effect.Z;
                var turns = _turned + new Vector3(line.Rotation.Value(_age, 0), line.Rotation.Value(_age, 1), line.Rotation.Value(_age, 2));
                int order = line.Rotation.Prefix.Count > 0 ? line.Rotation.Prefix[0] & 0x6000 : 0;
                _running.Sim._models.Add(new EffectModelParticle(model, line.Blend, _position, scale with { Z = deep }, turns, order, _frame, new Vector4(red, green, blue, alpha)));
            }
            return true;
        }

        private Vector3 Direction()
        {
            int mode = _running.Line.Direction.Prefix.Count > 0 ? _running.Line.Direction.Prefix[0] & 0x0fff : 0;
            // Every mode bends the line's direction toward z by the line's value track in 512ths (MMathSpecialVectorSub).
            // The lines key their directions at any length (0,0,64 as often as 0,1,0) at the same speeds, so the
            // direction is taken a unit long first.
            float bend = _running.Line.Value.Keys.Count > 0 ? MathF.Truncate(_running.Line.Value.Value(_age)) / 512f : 0f;
            Vector3 keyed = _direction.LengthSquared() < 0.000001f ? Vector3.Zero : Vector3.Normalize(_direction);
            Vector3 along = keyed + (Vector3.UnitZ - keyed) * bend;
            // Modes 0 and 2 go along it as it is, and 3 ten times as fast (sefGetSpeed).
            if (mode == 0 || mode == 2) return along;
            if (mode == 3) return along * 10f;
            // Mode 1 turns it by the effect's own matrix.
            if (mode == 1) return Vector3.TransformNormal(along, _running.Sim.Turn);
            // From mode 5 a particle is aimed (sefGetSpeed): its line's bent direction is turned so that z points from
            // the particle to its target (sefGetVecMatrix, sefGetDirMatrix: yaw and pitch of the way back,
            // sefGetDirVector: z negated). A direction straight along z goes to the target; the others spread about it,
            // as the opening's fires climb. Mode 4 turns it the same way by the velocity of the particle of its parent
            // line it was made from (the particle's +0x158, which sefExecLineLocalData makes current each step), and
            // goes along it as it is without one.
            Vector3 back = _position - _target;
            if (mode == 4)
            {
                if (_parent == null || _parent._velocity.LengthSquared() < 0.000001f) return along;
                back = _parent._velocity;
            }
            float yaw = MathF.Atan2(back.X, back.Z);
            float pitch = MathF.Atan2(back.Y, MathF.Sqrt(back.X * back.X + back.Z * back.Z));
            Matrix4x4 aim = Matrix4x4.CreateRotationX(-pitch) * Matrix4x4.CreateRotationY(yaw);
            return Vector3.TransformNormal(new Vector3(along.X, along.Y, -along.Z), aim);
        }

        /// <summary>The reference of the picture or model the particle wears now, or -1 for none.</summary>
        private int Worn()
        {
            IReadOnlyList<EffectDefinition.Worn> worn = _running.Line.Worn;
            if (worn.Count == 0) return -1;
            int index = 0, time = 0;
            for (int guard = 0; guard < 64; guard++)
            {
                if (index >= worn.Count) index = worn.Count - 1;
                time += worn[index].Time;
                if (_age < time) break;
                int jump = worn[index].Jump;
                if (jump == -2) break;
                index = jump >= 0 ? jump : index + 1;
            }
            if (index >= worn.Count) index = worn.Count - 1;
            if (index < 0) index = 0;
            return worn[index].Picture;
        }
    }
}
