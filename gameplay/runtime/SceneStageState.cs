// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Wol.Engine.Display;
using Wol.Engine.Imaging;
using Wol.Engine.Media;
using Wol.Engine.World;
using Wol.Games.Saga.Installation;

namespace Wol.Games.Saga.Runtime;

/// <summary>
/// A realtime scene of the game: the map it shows, the characters it holds, the camera it looks with and the light it
/// is lit by.
/// <para>
/// The scene's script places the characters. It loads a model into a peer, binds a character to that peer, and writes
/// where the character stands into the peer's own fields; the stage draws the model where the script says. The script
/// also says how big a character is, and the stage draws it at that size. The script places the camera and the light,
/// and the stage follows.
/// </para>
/// <para>
/// The camera's smooth moves along a spline are read: the script gives the camera the points it passes and the times
/// it passes them at, and the stage carries the camera along them as the script's clock runs.
/// </para>
/// </summary>
public sealed class SceneStageState
{
    /// <summary>The camera's field of view, in degrees, as the retail's own camera has it before the script sets it.</summary>
    private const float DefaultField = 40f;

    private IPortableFieldPresentation _portableField = null!;
    private IScreenOverlay? _overlay;
    private Func<string, RasterImage>? _loadRasterImage;
    private Action<int, Vector3, Vector3>? _onPointLight;
    private Action? _onClearPointLights;
    private readonly List<PortableBillboard> _billboardScratch = new();
    private int _effectCounter;
    private float _cameraNear = 0.05f;
    private float _cameraFar = 10000f;
    /// <summary>The channel the scene's message window box is drawn on, distinct from the field's own window.</summary>
    private const string SceneWindowChannel = "scene_window";
    /// <summary>
    /// The scene's message window box: the retail's translucent slate the scene's letters sit on. The retail reads
    /// (72, 90, 118) over the tutorial room's white floor, so, as the field's box, it is a near-opaque fill of the
    /// same slate rather than a translucent one the white would wash out.
    /// </summary>
    private static readonly Rgba32 SceneWindowFill = new(23, 43, 73, 204);
    private bool _sceneWindowOpen;
    /// <summary>The actor the map's sky is drawn in.</summary>
    private const string SkyActor = "sky";
    /// <summary>The actor the place's own map's ground is drawn in.</summary>
    private const string GroundActor = "0";
    /// <summary>The pictures the scene's models are drawn with, by the name a model gives them.</summary>
    private readonly Dictionary<string, RasterImage> _textures = new(StringComparer.Ordinal);
    /// <summary>The models the scene has loaded, by the name the disc holds them under.</summary>
    private readonly Dictionary<string, int> _models = new();
    /// <summary>The surfaces of each model, by the group of the retail's model they belong to.</summary>
    private readonly Dictionary<string, Dictionary<int, int[]>> _modelGroups = new();

    /// <summary>The sphere of each model the scene has loaded (<see cref="RetailAsset.Bounds"/>), by its name.</summary>
    private readonly Dictionary<string, Vector4> _modelBounds = new();

    /// <summary>The share of its highlights each actor was last given, so an unchanged share is not given again.</summary>
    private readonly Dictionary<string, float> _highlights = new();

    /// <summary>
    /// The retail's highlight fade (nmlModelCalcSpecularClip): a model's size on the screen, its GS depth times its
    /// radius over the tangent of half the field of view, below 62582 shows no highlight, above 147523 all of it, and
    /// between them a share that grows evenly.
    /// </summary>
    internal const float HighlightNone = 62582f, HighlightFull = 147523f;

    /// <summary>
    /// The GS depth of a point one metre in front of the camera, over <see cref="HighlightNone"/>. xglCameraViewScreen
    /// gives the GS depth as (zmax + zmin)/2 − (zmax − zmin)/2 · z/w over 0..0xffffff, from the default clip range
    /// (0.01 to 99000, xglCameraClipRangeDefault); the frustum itself is built on VU0 and not read, and the longplay
    /// says it takes the near plane to z/w = 0, the GS depth then 0xffffff/2 · 0.01 / distance. Place 10's field
    /// (3110 s), its camera brought down to the floor, draws Shion's body without highlights 4.7 m away, her tights
    /// dark brown and her jacket's purple dull, where 0xffffff · 0.01 would leave her a third of them; SCE01002's wider
    /// shot (1012 s) keeps her hair's highlight 1.78 m away.
    /// </summary>
    internal const float HighlightScale = 0xffffff / 2f * 0.01f / HighlightNone;
    /// <summary>The actor each peer holds its model in, by the peer the script keeps it in.</summary>
    private readonly Dictionary<object, string> _peers = new();

    /// <summary>
    /// The model id of the retail's screen unit (obj/aobj000/acc_037, a model with nothing to draw): MAP_createUnit
    /// gives it an update and a draw of its own (0x3217b8, 0x3211a0) that show a picture or a small movie on a quad.
    /// </summary>
    private const int ScreenModel = 0x6025;

    /// <summary>The screen units the script made, by the actor each is drawn in.</summary>
    private readonly Dictionary<string, Screen> _screens = new(StringComparer.Ordinal);

    /// <summary>
    /// A screen unit, as its four slots of arguments set it up (the unit's words at 0x1a0, 0x1b0, 0x1c0 and 0x1d0). Slot
    /// 0 gives the quad's centre and size in the unit's own space; slot 1 the source, 2NNNN for small movie NNNN; slot 2
    /// the quad's alpha (0x80 whole), the frames played before it is first drawn, and the updates each frame holds (a
    /// negative count plays the movie round again); slot 3 the depth of the quad's top and bottom edges. The quad is
    /// drawn with the source's whole picture, its vertices at the GS's neutral colour.
    /// </summary>
    private sealed class Screen
    {
        public Screen(string unit) => Unit = unit;
        public string Unit { get; }
        public Vector4 Area;
        public int Source, Alpha = 0x80, Skip, Step = 1;
        public float TopDepth, BottomDepth;
        public byte[]? Data;
        public Ps2IpuMovie? Movie;
        public string Actor = "", Texture = "";
        public Vector3[] Corners = Array.Empty<Vector3>();
        public int Wait;
        public bool Held, Failed;

        /// <summary>One slot, as <c>setArgs(slot, a, b, c, d)</c> writes it: the API's float form passes its numbers' bits.</summary>
        public void Set(int[] words)
        {
            if (words.Length < 5) return;
            switch (words[0])
            {
                case 0: Area = new Vector4(Float(words[1]), Float(words[2]), Float(words[3]), Float(words[4])); break;
                case 1: Source = words[1]; break;
                case 2: Alpha = words[1] & 0xff; Skip = words[2]; Step = words[4]; break;
                case 3: TopDepth = Float(words[1]); BottomDepth = Float(words[2]); break;
            }
        }

        private static float Float(int bits) => BitConverter.Int32BitsToSingle(bits);
    }
    /// <summary>The peer of each character's face, by the actor the character is drawn in.</summary>
    private readonly Dictionary<string, object> _facePeers = new();
    /// <summary>The peer each character's model is in, by the character the script keeps.</summary>
    private readonly Dictionary<object, object> _bound = new();
    /// <summary>The peer of the model the script loaded last, which the next character binds itself to.</summary>
    private object? _loaded;
    /// <summary>The rig each character is drawn through, by the actor it is drawn in.</summary>
    private readonly Dictionary<string, RetailRigState> _rigs = new();
    /// <summary>The face each character is drawn with, by the actor the character is drawn in.</summary>
    private readonly Dictionary<string, CharacterFace> _faces = new();
    /// <summary>The place the scene shows, as the installation holds it.</summary>
    private FieldPlace? _place;
    /// <summary>The skeleton of each character the installation holds, by the name of the model.</summary>
    private readonly Dictionary<string, RetailJoint> _skeletons = new();
    /// <summary>The motions of the scene, as the installation holds them.</summary>
    private RetailMotion.Pack? _motions;
    /// <summary>The colour of each light of the scene, by the light's own number.</summary>
    private readonly Dictionary<int, Vector4> _lightColours = new();
    /// <summary>The direction of each light of the scene, by the light's own number.</summary>
    private readonly Dictionary<int, Vector3> _lightDirections = new();
    private Vector4 _stageColour = Vector4.One;
    /// <summary>
    /// One camera of the retail's eight-camera studio (<c>0x465e10</c>): its number, place, angles, field of view,
    /// active splines, mode (<c>Camera.start</c>) and follow target.
    /// </summary>
    public sealed class StudioCamera
    {
        public int Id { get; }
        public Vector3 Position { get; set; }
        public Vector3 Rotation { get; set; }
        public Vector3 View { get; set; }
        public bool HasView { get; set; }
        public float Field { get; set; } = DefaultField;
        public float Roll { get; set; }
        public int Mode { get; set; }
        public object? Target { get; set; }
        internal CameraMove? TransMove { get; set; }
        internal CameraMove? RotateMove { get; set; }
        internal CameraMove? ViewMove { get; set; }
        internal CameraMove? FovMove { get; set; }

        public StudioCamera(int id) => Id = id;
    }

    private readonly Dictionary<int, StudioCamera> _cameras = new();
    private readonly Dictionary<object, StudioCamera> _cameraScripts = new(ReferenceEqualityComparer.Instance);
    private StudioCamera _activeCamera = new(0);
    private int _actors;
    private RetailCatalog? _catalog;

    /// <summary>The number of the camera the scene is currently drawn with.</summary>
    public int ActiveCameraId => _activeCamera.Id;

    /// <summary>The studio camera a script camera object refers to, or null when unknown.</summary>
    public StudioCamera? CameraOf(object? script) => script != null && _cameraScripts.TryGetValue(script, out var camera) ? camera : null;

    /// <summary>The map the scene shows, as the retail names it ("MC_VOK23").</summary>
    public string Map { get; private set; } = "";

    /// <summary>
    /// The render level the stage's map is drawn with, as the script asks for it. The retail's own word is a set of
    /// shading flags of its model library — the specular is one of them — and the engine's materials know no such word,
    /// so the level is carried and not acted on.
    /// </summary>
    public int RenderLevel { get; private set; }

    /// <summary>Audio callbacks wired by the session host for cutscene BGM and SFX playback.</summary>
    public Action<int, int>? OnSequencePlay { get; set; }
    public Action<int, int>? OnSequenceStop { get; set; }
    public Action<int, int>? OnEffectPlay { get; set; }
    public Action<int>? OnEffectStop { get; set; }

    /// <summary>The last sound effect id started by <c>Sound.effectPlay</c> during this cutscene.</summary>
    public int LastSoundEffect { get; private set; }
    public int SceneMovieId { get; private set; } = -1;
    public int SceneMovieFrames { get; private set; }

    /// <summary>The characters the scene holds: the model each is drawn with and the actor it is drawn in.</summary>
    public IReadOnlyList<Character> Characters => _characters;

    /// <summary>The rig a character of the scene is drawn through, by the actor it is drawn in.</summary>
    /// <param name="actor">The actor the character is drawn in.</param>
    public RetailRigState? RigOf(string actor) => _rigs.GetValueOrDefault(actor);

    /// <summary>A character of the scene: the model it is drawn with, where it stands, which way it faces and how big it is.</summary>
    public sealed record Character(string Model, string Actor, Vector3 Position, Vector3 Rotation, Vector3 Scale, bool Visible, Motion? Playing)
    {
        /// <summary>The groups of the model's own that the script has hidden, counted from the model's first group.</summary>
        public IReadOnlyList<int> Hidden { get; init; } = [];

        /// <summary>
        /// The render level the script asks the character to be drawn with, as the retail's own word. The retail hands
        /// the word to its model library, which shades the character with it; the engine's materials know no such word,
        /// so the level is carried and not acted on.
        /// </summary>
        public int RenderLevel { get; init; }

        /// <summary>
        /// The filter the character is drawn with (<c>Chr.setFilter</c>, 0x300250): the number 2 is the retail's own
        /// Gunosys filter (the object at 0x30b8c0) and the number 3 its Stealth filter (0x30b918); zero when the
        /// character is drawn whole.
        /// </summary>
        public int Filter { get; init; }

        /// <summary>
        /// The filter's four numbers (<c>Chr.setFilterParam</c>, 0x300368): the retail writes the first four numbers
        /// of the array the script gives into the character, at 0x9c0 to 0x9cc of its own block. The first of them is
        /// the transparency the character is drawn by.
        /// </summary>
        public Vector4 FilterParams { get; init; } = new Vector4(1f, 0f, 0f, 0f);

        /// <summary>
        /// The retail's own flags of the character's shape (<c>Chr.setSymmetryY</c>, 0x300468, and
        /// <c>Chr.ignoreShape</c>, 0x301380): the symmetry about its middle (the bit 0x10) and the ignored shape
        /// (0x400) of the word at 0x9a0 of the character's own block.
        /// </summary>
        public int ShapeFlags { get; init; }

        /// <summary>
        /// The two numbers the character's hair is stopped with (<c>Chr.hairStop</c>, 0x301010): the retail writes
        /// them into the character's own hair words, at 0x754 and 0x758 of its block.
        /// </summary>
        public (int First, int Second) HairStop { get; init; }

        /// <summary>
        /// The offset the character's place in the drawing order is moved by (<c>Chr.setSortOffset</c>, 0x3004e8):
        /// the retail keeps it in the character's own block, at 0x9e0 of it.
        /// </summary>
        public float SortOffset { get; init; }

        /// <summary>
        /// The scale the character's shadow is cut by (<c>Chr.shadow_clip_scale</c>, 0x300ed8): the retail keeps it
        /// in the character's own block, at 0x670 of it.
        /// </summary>
        public float ShadowClipScale { get; init; }

        /// <summary>
        /// The hand the character holds its weapon with (<c>Chr.setHand</c>, 0x2fef50): the retail hands the number
        /// to its own actor, which writes the hand into the model (ACT_setHand at 0x30b830).
        /// </summary>
        public int Hand { get; init; }
    }

    /// <summary>
    /// A motion a character plays: the motion the script names by its id, the frames of it that play, how fast it
    /// plays and whether it plays again when it ends.
    /// </summary>
    public sealed record Motion(int Id, int Start, int End, float Speed, bool Loop);

    /// <summary>
    /// An effect of the scene: the one the script makes, where it stands, how big it is and whether it is shown.
    /// The retail draws it with its own effect library; the game keeps what the script says of it.
    /// </summary>
    public sealed class Effect
    {
        /// <summary>The effect the script names by its id.</summary>
        public int Id { get; set; }
        /// <summary>Where it stands.</summary>
        public Vector3 Position { get; set; }
        /// <summary>Which way it faces, in radians, as the retail keeps the turn of an effect.</summary>
        public Vector3 Rotation { get; set; }
        /// <summary>How big it is.</summary>
        public Vector3 Size { get; set; } = Vector3.One;
        /// <summary>Whether the script has shown it.</summary>
        public bool Shown { get; set; }
        /// <summary>The retail's own flags of an effect: the clip, the loop, the motion and the attachment.</summary>
        public int Flags { get; set; }
        public object? Caster { get; set; }
        public object? Target { get; set; }
        public bool Called { get; set; }
        /// <summary>Portable billboard group id in <see cref="IPortableFieldPresentation"/>.</summary>
        public string GroupId { get; init; } = "";
        /// <summary>Godot-free particle simulation driving this effect.</summary>
        public EffectSimulation Sim { get; init; } = new();
    }

    /// <summary>The retail's flag of an effect that is clipped to what is behind it.</summary>
    private const int EffectClip = 0x10;
    /// <summary>The retail's flag of an effect that plays again when it ends.</summary>
    private const int EffectForceLoop = 0x20;
    /// <summary>The retail's flag of an effect that is not attached to what it is drawn with.</summary>
    private const int EffectNoAttach = 0x400;
    /// <summary>The retail's flag of an effect that moves.</summary>
    private const int EffectMotion = 0x80;

    private readonly List<Character> _characters = new();

    /// <summary>The gaze of each character, by the script's own object for it.</summary>
    private readonly Dictionary<object, Gaze> _gazes = new();

    /// <summary>The effects the script makes, by the script's own object for each.</summary>
    private readonly Dictionary<object, Effect> _effects = new();

    /// <summary>The signal each character was given, by the script's own object for it.</summary>
    private readonly Dictionary<object, int> _signals = new();
    /// <summary>The flags each character holds (<c>Chr.setFlags</c>/<c>getFlags</c>).</summary>
    private readonly Dictionary<object, int> _flags = new();
    /// <summary>The motion flags each character holds (<c>Chr.setMotionFlags</c>, 0x3001d0).</summary>
    private readonly Dictionary<object, int> _motionFlags = new();
    /// <summary>The pivot offset each unit holds (<c>Unit.setPivot</c>, 0x304568).</summary>
    private readonly Dictionary<object, Vector3> _pivots = new();
    private readonly Dictionary<object, object> _parents = new();
    /// <summary>The bone of its parent's rig each held character rides.</summary>
    private readonly Dictionary<object, int> _held = new(ReferenceEqualityComparer.Instance);
    /// <summary>
    /// The units held by Unit.setParent (0x303df8) and the number each was given: without bit 0x8000 the joint of the
    /// holder's skeleton itself, with it one of the holder's accessories (ACT_jointGetAccessories). A held unit stands
    /// where the script puts it in that joint's own space.
    /// </summary>
    private readonly Dictionary<object, int> _heldUnits = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object, byte[]> _args = new();
    /// <summary>
    /// The characters whose motions stand still (<c>Chr.setMotNoUpdate(1)</c>, 0x3011b0, sets character flag 0x400).
    /// The retail's 2 is not a pause: it sets 0x100 at +0x9a0 instead, which keeps the character's joints computed
    /// while it is off the screen (ACT_updateMotionSub leaves JNT flag 0x200 off), and 0 clears both.
    /// </summary>
    private readonly Dictionary<object, bool> _motNoUpdate = new();
    private readonly Dictionary<int, Vector4> _windParams = new();
    private readonly List<ActorSpline> _splines = new();
    /// <summary>
    /// The maps the scene has drawn, by name: the first is the place's own, and <c>Runtime.setLocation</c> changes to
    /// others (MapChange2), which stay loaded, hidden, while another is drawn.
    /// </summary>
    private readonly Dictionary<string, StageMap> _stageMaps = new();

    /// <summary>A map the scene draws: the actors of its ground and its sky, its ground's groups and its ground's shade.</summary>
    /// <param name="Ground">The actor the map's ground is drawn in.</param>
    /// <param name="Sky">The actor the map's sky is drawn in, or null where it has none.</param>
    /// <param name="Groups">The surfaces of the ground's model that draw each group of the retail's map.</param>
    /// <param name="Shade">The value the ground typically shows (<see cref="RetailFog.Shade"/>), which fog is fitted to.</param>
    private sealed record StageMap(string Ground, string? Sky, Dictionary<int, int[]> Groups, float Shade);

    /// <summary>
    /// A spline a script builds: the points it gives as (time, x, y, z) records, as a camera's move holds them.
    /// </summary>
    private sealed class StageSpline
    {
        public float[] Points = [];
        /// <summary>The frame the spline holds its last value from: the time of its last record.</summary>
        public int Last => Points.Length >= 4 ? (int)Points[Points.Length / 4 * 4 - 4] : 0;
    }

    private enum SplineTarget { Position, Rotation, Scale }

    private sealed class ActorSpline(object script, SplineTarget target, StageSpline spline, bool loop)
    {
        public object Script { get; } = script;
        public SplineTarget Target { get; } = target;
        public StageSpline Spline { get; } = spline;
        public bool Loop { get; } = loop;
        public int Elapsed { get; set; }
    }
    private readonly Dictionary<int, (Vector3 Colour, Vector3 Position)> _pointLights = new();
    private readonly Dictionary<object, string> _resourceNames = new(ReferenceEqualityComparer.Instance);
    private RetailMotion.CameraMotion? _playCamera;
    private bool _playRunning;
    private float _playFrame, _playEnd, _playSpeed = 1f;
    private Vector3 _fadeColour = Vector3.Zero;
    /// <summary>The 30 Hz steps a scene takes to come in from black.</summary>
    private const int SceneFadeIn = 30;
    private float _fadeFrom, _fadeTo, _fadeAlpha;
    private int _fadeElapsed, _fadeDuration;

    /// <summary>
    /// The face of a character: the actor it is drawn in and the rig its own bones move in. The face hangs on the head
    /// of the character and turns with it.
    /// </summary>
    private sealed record CharacterFace(string Actor, RetailRigState Rig, string Model)
    {
        /// <summary>
        /// The tick until which the face speaks: the end of the last lip motion the script played on it. The retail's
        /// lip motions come from the scene's FLS packs, which the disc does not hold; the face moves its jaw with the
        /// voice while one would play.
        /// </summary>
        public long Speaking { get; set; } = -1;
    }

    /// <summary>
    /// The bone of a face that opens its mouth (the mouth's inside and chin follow it) and the bone of the lower teeth
    /// that hangs from it, in the faces Shion and Allen speak with. A face built another way (KOS-MOS's) keeps its jaw.
    /// </summary>
    private const int FaceJaw = 13, FaceLowerTeeth = 15;

    /// <summary>
    /// How far the jaw opens at the voice's loudest, in radians, and the loudness (RMS of 16-bit samples over a tick)
    /// at which it opens that far: fitted to the longplay, where Shion's mouth opens on the voice's bursts ("Hey,
    /// Allen...", 1018.5 to 1019.2 s).
    /// </summary>
    private const float JawOpen = 0.14f, JawLoudness = 6000f;

    /// <summary>The voice's loudness on each tick since it started, and the tick it started on; empty for none.</summary>
    private readonly HashSet<string> _shadowActors = new(StringComparer.Ordinal);
    private float[] _voiceLoudness = [];
    private long _voiceTick;

    /// <summary>The script's clock as the stage last advanced to it.</summary>
    private long _tick;

    /// <summary>
    /// Shows a place of the game: the map it names, and the pictures the map is drawn with. The characters the scene's
    /// script loads are added as it loads them.
    /// </summary>
    /// <param name="content">The installed content the map comes from.</param>
    /// <param name="place">The place the scene runs in; null when the installation holds no place for it.</param>
    public void Show(
        RetailCatalog catalog,
        FieldPlace? place,
        IPortableFieldPresentation portableField,
        IScreenOverlay? overlay,
        Func<string, RasterImage> loadRasterImage,
        Action<int, Vector3, Vector3>? onPointLight = null,
        Action? onClearPointLights = null)
    {
        _catalog = catalog;
        _place = place;
        _portableField = portableField;
        _overlay = overlay;
        _loadRasterImage = loadRasterImage;
        _onPointLight = onPointLight;
        _onClearPointLights = onClearPointLights;
        Map = place?.Map ?? "";
        _textures.Clear();
        _peers.Clear(); _screens.Clear(); _facePeers.Clear(); _bound.Clear(); _models.Clear(); _modelBounds.Clear(); _highlights.Clear(); _modelGroups.Clear(); _characters.Clear();
        _rigs.Clear(); _faces.Clear(); _skeletons.Clear();
        _gazes.Clear(); _effects.Clear(); _signals.Clear(); _flags.Clear(); _motionFlags.Clear(); _pivots.Clear();
        _parents.Clear(); _held.Clear(); _heldUnits.Clear(); _args.Clear(); _motNoUpdate.Clear(); _windParams.Clear(); _splines.Clear();
        _stageMaps.Clear();
        _resourceNames.Clear();
        _shadowActors.Clear();
        _playCamera = null; _playRunning = false; _playFrame = 0f; _playEnd = 0f; _playSpeed = 1f;
        ResetGlobalPointLights();
        // A scene comes in from black: the retail's scene runner fades the screen in as the scene starts
        // (sceneObserver: nmlModelSetFadeIn with the fade's time, which it keeps at 30 frames, and its colour black), as
        // the longplay brings SCE01002 in over a second at 988.9 s. A script's own setFade takes over from it.
        _fadeColour = Vector3.Zero;
        _fadeAlpha = 1f; _fadeFrom = 1f; _fadeTo = 0f; _fadeElapsed = 0; _fadeDuration = SceneFadeIn;
        _motions = null;
        _lightColours.Clear(); _lightDirections.Clear();
        _loaded = null; _actors = 0;
        _stageColour = Vector4.One;
        _cameras.Clear();
        _cameraScripts.Clear();
        _activeCamera = new StudioCamera(0);
        _cameras[0] = _activeCamera;
        _cameraNear = 0.05f;
        _cameraFar = 10000f;

        if (place?.Stage is { Length: > 0 } stage && catalog.MotionPack(stage) is { } motions)
            _motions = new RetailMotion.Pack(motions);

        var models = new List<PortableModel>();
        var objects = new List<PortableSceneObject>();
        if (Map.Length > 0)
        {
            var built = MapModels(Map, "map/");
            models.Add(built.Ground);
            objects.Add(new PortableSceneObject(GroundActor, 0, Vector3.Zero, Vector3.Zero, Vector3.One, true));
            if (built.Sky is { } skyModel)
            {
                models.Add(skyModel);
                objects.Add(new PortableSceneObject(SkyActor, 1, Vector3.Zero, Vector3.Zero, Vector3.One, true));
            }
            _stageMaps[Map] = new StageMap(GroundActor, built.Sky != null ? SkyActor : null, built.Groups, built.Shade);
        }
        var document = new PortableFieldDocument { Models = models, Objects = objects };
        if (!_portableField.LoadField(document, _textures)) throw new InvalidOperationException($"The engine refused the map {Map}.");
        _portableField.ControlEnabled = false;
        _portableField.PrepareEnvironment();
        _portableField.SetDepthFog(new Rgba32(0, 0, 0, 255), 100000f, 200000f);
        _fog = null;
        _portableField.SetCameraPerspective(DefaultField, _cameraNear, _cameraFar);
        Defocus = new DefocusState();
        ApplyCamera();
        ApplyLighting();
        ApplyFade();
    }

    /// <summary>The screen's own effects: the depth of field and the washes the scene's script asks for.</summary>
    public DefocusState? Defocus { get; private set; }

    /// <summary>
    /// Binds the natives of a scene's script to the stage: the models it loads, the characters it places, the camera it
    /// moves and the light it lights the scene with.
    /// </summary>
    /// <param name="natives">The natives the script's calls are bound in.</param>
    public void Bind(Dictionary<string, Action<SceneScript, NativeCall>?> natives)
    {
        // The screen's own effects: the depth of field and the washes the script asks for. The state is made here so the
        // natives bind whether Bind runs before or after Show; Show makes a fresh one for the map it loads.
        Defocus ??= new DefocusState();
        if (Defocus != null)
        {
            natives["xeno/util/Runtime.setDefocus(II[I)V"] = (_, call) => Defocus.Set(call.Ints[0], call.Ints[1], call.References[0] as int[]);
            natives["xeno/util/Runtime.setDefocusQuick(IIII)V"] = (_, call) => Defocus.Quick(call.Ints[0], call.Ints[1], call.Ints[2], call.Ints[3]);
            natives["xeno/util/Runtime.setDefocusParam(III)V"] = (_, call) => Defocus.Number(call.Ints[0], call.Ints[1], call.Ints[2]);
        }
        // The voice the script starts plays where the caller binds it; the stage notes its loudness, which the speaking
        // faces' jaws follow.
        foreach (string signature in new[] { "xeno/Sound.streamPlay(IIII)V", "xeno/Sound.streamPlay(II)V" })
        {
            var playing = natives.GetValueOrDefault(signature);
            natives[signature] = (scene, call) => { playing?.Invoke(scene, call); Voice(call.Ints[0], call.Ints[1]); };
        }
        // The peer of an object is the object itself: the game keeps a character in the script that made it.
        // A MAPUnit peer holds the map's sky, which scene scripts turn and move.
        natives["xeno/util/Toolkit.getPeer(Ljava/lang/Object;)Ljava/lang/Object;"] = (_, call) =>
        {
            var target = call.References[0];
            if (target is ScriptObject obj && obj.Class.Is("xeno/MAPUnit") && _portableField.HasActor(SkyActor))
                _peers[obj] = SkyActor;
            call.Reference = target;
        };
        // A model the script loads is a character of the scene, standing where the script puts it.
        natives["xeno/util/Toolkit.loadResource(Ljava/lang/Object;I)V"] = (_, call) => Load(call.References[0], call.Ints[0]);
        // A motion pack is not a model: the retail binds the pack it was given to the character, and the motions it
        // holds are not read yet.
        natives["xeno/util/Toolkit.loadResource(Ljava/lang/Object;Ljava/lang/Object;I)V"] = static (_, _) => { };
        natives["xeno/util/Toolkit.loadResource(Ljava/lang/String;)Ljava/lang/Object;"] = (scene, call) =>
        {
            var resource = scene.Create(scene.Class("xeno/Unit"));
            if (call.References[0] is string name && name.Length > 0)
                _resourceNames[resource] = name;
            call.Reference = resource;
        };
        // The peer of a character's child: the face the character's model carries is a model of its own, and the
        // child the script binds to it plays the face's motions. A character without a face of its own gives the peer
        // of the model that was loaded last.
        natives["xeno/Chr.childGetPeer(II)Ljava/lang/Object;"] = (_, call) => call.Reference = FacePeer(call.This) ?? _loaded ?? call.This;
        natives["xeno/Chr.setPeer(Ljava/lang/Object;)V"] = (_, call) => Bind(call.This, call.References[0]);
        // Where a character stands and which way it faces: the peer writes it into its own fields.
        natives["xeno/Chr.setTranslate()V"] = (_, call) => Move(call.This);
        natives["xeno/Chr.setRotate()V"] = (_, call) => Turn(call.This);
        // How big a character or a unit of the scene is drawn: the retail writes the three values into the actor,
        // whose own matrix is built of them after its turn, so the whole of it is drawn at that size.
        natives["xeno/Chr.setScale(FFF)V"] = (_, call) => Scale(call.This, call.Floats[0], call.Floats[1], call.Floats[2]);
        natives["xeno/Unit.setScale(FFF)V"] = (_, call) => Scale(call.This, call.Floats[0], call.Floats[1], call.Floats[2]);
        natives["xeno/Chr.setVisible(Z)V"] = (_, call) => Show(call.This, call.Ints[0] != 0);
        natives["xeno/Unit.setVisible(Z)V"] = (_, call) => Show(call.This, call.Ints[0] != 0);
        // The shadow a character casts and the flags of its motion are not drawn yet.
        natives["xeno/Chr.setShadow(II)V"] = (_, call) => SetActorShadow(call.This, call.Ints[0] != 0 || call.Ints[1] != 0);
        natives["xeno/Chr.shadow_map_id(I)V"] = (_, call) => SetActorShadow(call.This, call.Ints[0] >= 0);
        natives["xeno/Chr.shadow_map_reset()V"] = (_, call) => SetActorShadow(call.This, false);
        natives["xeno/Sound.effectPlay(III)V"] = (_, call) => { LastSoundEffect = call.Ints[0]; OnEffectPlay?.Invoke(call.Ints[0], call.Ints[1]); };
        natives["xeno/Sound.effectStop(I)V"] = (_, call) => { if (LastSoundEffect == call.Ints[0]) LastSoundEffect = 0; OnEffectStop?.Invoke(call.Ints[0]); };
        natives["xeno/Sound.sequencePlay(II)V"] = (_, call) => OnSequencePlay?.Invoke(call.Ints[0], call.Ints[1]);
        natives["xeno/Sound.sequencePlay(I)V"] = (_, call) => OnSequencePlay?.Invoke(call.Ints[0], 127);
        natives["xeno/Sound.sequenceStop(II)V"] = (_, call) => OnSequenceStop?.Invoke(call.Ints[0], call.Ints[1]);
        natives["xeno/Sound.sequenceStop(I)V"] = (_, call) => OnSequenceStop?.Invoke(call.Ints[0], 0);
        natives["xeno/Chr.shadow_clip_scale(F)V"] = static (_, _) => { };
        natives["xeno/Chr.setMotionFlags(IZ)V"] = (_, call) => SetMotionFlags(call.This, call.Ints[0], call.Ints[1] != 0);
        natives["xeno/Chr.setMotNoUpdate(I)V"] = (_, call) =>
        {
            if (call.This == null || call.Ints[0] is not (0 or 1 or 2)) return;
            _motNoUpdate[call.This] = call.Ints[0] == 1;
        };
        natives["xeno/Chr.setCollision(Z)V"] = static (_, _) => { };
        // The filter a character is drawn with (the retail's Java_xeno_Chr_setFilter__I, 0x300250): the retail's
        // characters keep their flags in the word at the start of their own block, and the filter clears their bit
        // 0x800 of it. The number 2 is the retail's own Gunosys filter (the object at 0x30b8c0) and the number 3 its
        // Stealth filter (0x30b918); the number 0 takes the filter away and the number 1 keeps the one the character
        // has. The retail answers -1 for the numbers 0 and 1 and 4 for the numbers 2 and 3.
        natives["xeno/Chr.setFilter(I)I"] = (_, call) =>
        {
            string actor = ActorOf(call.This);
            if (actor.Length == 0) { call.Int = 0; return; }
            // The retail clears the bit 0x800 of the character's flags, whatever number the filter is given.
            ClearFilterFlag(call.This);
            switch (call.Ints[0])
            {
                case 0: SetFilter(actor, 0); call.Int = -1; break;
                case 1: call.Int = -1; break;
                case 2: SetFilter(actor, 2); call.Int = 4; break;
                case 3: SetFilter(actor, 3); call.Int = 4; break;
            }
        };
        // The filter's four numbers (the retail's Java_xeno_Chr_setFilterParam__aF, 0x300368): the retail writes the
        // first four numbers of the array the script gives into the character, at 0x9c0 to 0x9cc of its own block,
        // and the first of them is the transparency the character is drawn by.
        natives["xeno/Chr.setFilterParam([F)V"] = (_, call) =>
        {
            string actor = ActorOf(call.This);
            if (actor.Length == 0 || call.References[0] is not float[] numbers) return;
            SetFilterParams(actor, numbers);
        };
        // The retail's own flags of a character's shape: the symmetry about its middle (the bit 0x10 of the word
        // at 0x9a0 of the character's own block) and the ignored shape (0x400). The retail's setSymmetryY
        // (Java_xeno_Chr_setSymmetryY__I, 0x300468) and its ignoreShape (Java_xeno_Chr_ignoreShape__I, 0x301380)
        // set the bit and clear it when they are given zero.
        natives["xeno/Chr.setSymmetryY(I)V"] = (_, call) => Words(call.This, character => character with
        {
            ShapeFlags = call.Ints[0] != 0 ? character.ShapeFlags | 0x10 : character.ShapeFlags & ~0x10
        });
        natives["xeno/Chr.ignoreShape(I)V"] = (_, call) => Words(call.This, character => character with
        {
            ShapeFlags = call.Ints[0] != 0 ? character.ShapeFlags | 0x400 : character.ShapeFlags & ~0x400
        });
        // The two numbers the character's hair is stopped with (Java_xeno_Chr_hairStop__II, 0x301010): the retail
        // writes them into the character's own hair words, at 0x754 and 0x758 of its block.
        natives["xeno/Chr.hairStop(II)V"] = (_, call) => Words(call.This, character => character with
        {
            HairStop = (call.Ints[0], call.Ints[1])
        });
        // The offset the character's place in the drawing order is moved by (Java_xeno_Chr_setSortOffset__F, 0x3004e8):
        // the retail keeps it in the character's own block, at 0x9e0 of it.
        natives["xeno/Chr.setSortOffset(F)V"] = (_, call) => Words(call.This, character => character with
        {
            SortOffset = call.Floats[0]
        });
        // The scale the character's shadow is cut by (Java_xeno_Chr_shadow_clip_scale__F, 0x300ed8): the retail keeps
        // it in the character's own block, at 0x670 of it.
        natives["xeno/Chr.shadow_clip_scale(F)V"] = (_, call) => Words(call.This, character => character with
        {
            ShadowClipScale = call.Floats[0]
        });
        // The hand the character holds its weapon with (Java_xeno_Chr_setHand__I, 0x2fef50): the retail hands the
        // number to its own actor, which writes the hand into the model (ACT_setHand at 0x30b830).
        natives["xeno/Chr.setHand(I)V"] = (_, call) => Words(call.This, character => character with
        {
            Hand = call.Ints[0]
        });
        // The retail's own setRotCNSParam (Java_xeno_Chr_setRotCNSParam__IFFFFF, 0x2ffcc8) looks its class field up
        // and does nothing else, so the game does nothing with it either.
        natives["xeno/Chr.setRotCNSParam(IFFFFF)V"] = static (_, _) => { };
        natives["xeno/Chr.rotCNS(IFFF)V"] = (_, call) => FacePoint(call.This, new Vector3(call.Floats[0], call.Floats[1], call.Floats[2]));
        natives["xeno/Unit.setShadow(II)V"] = (_, call) => SetActorShadow(call.This, call.Ints[0] != 0 || call.Ints[1] != 0);
        natives["xeno/Unit.shadow_map_id(I)V"] = (_, call) => SetActorShadow(call.This, call.Ints[0] >= 0);
        // The same filter for a unit (the retail's Java_xeno_Unit_setFilter__I, 0x304928): the retail keeps the
        // filter of a unit in its own block, at 0x2e8 of it, where the number 2 is the Gunosys filter and the number
        // 3 the Stealth one; any other number takes the filter away. The retail answers 3 for the number 2 and 4 for
        // the number 3.
        natives["xeno/Unit.setFilter(I)I"] = (_, call) =>
        {
            string actor = ActorOf(call.This);
            if (actor.Length == 0) { call.Int = 0; return; }
            switch (call.Ints[0])
            {
                case 2: SetFilter(actor, 2); call.Int = 3; break;
                case 3: SetFilter(actor, 3); call.Int = 4; break;
                default: SetFilter(actor, 0); break;
            }
        };
        // The filter's four numbers for a unit (the retail's Java_xeno_Unit_setFilterParam__aF, 0x3049d0): the retail
        // copies them into the unit's own block, at 0x2f0 of it, in the order the array holds them.
        natives["xeno/Unit.setFilterParam([F)V"] = (_, call) =>
        {
            string actor = ActorOf(call.This);
            if (actor.Length == 0 || call.References[0] is not float[] numbers) return;
            SetFilterParams(actor, numbers);
        };
        natives["xeno/Unit.setMonitorPrio(I)V"] = static (_, _) => { };
        natives["xeno/Unit.setAxis(FFFF)V"] = (_, call) =>
        {
            string actor = ActorOf(call.This);
            if (actor.Length == 0 || !_portableField.HasActor(actor)) return;
            var axis = new Vector3(call.Floats[0], call.Floats[1], call.Floats[2]);
            if (axis.LengthSquared() > 1e-6f)
            {
                var euler = AxisAngleToEulerYxz(Vector3.Normalize(axis), DegToRad(call.Floats[3]));
                Facing(actor, new Vector3(RadToDeg(euler.X), RadToDeg(euler.Y), RadToDeg(euler.Z)));
            }
        };
        natives["xeno/Unit.rotYCNS(Ljava/lang/Object;IFFF)V"] = (_, call) => FaceTarget(call.This, call.References[0], new Vector3(call.Floats[0], call.Floats[1], call.Floats[2]));
        natives["xeno/Unit.transCNS(Ljava/lang/Object;IFFF)V"] = (_, call) => FollowTarget(call.This, call.References[0], new Vector3(call.Floats[0], call.Floats[1], call.Floats[2]));
        natives["xeno/Stage.clrBackBuffer()V"] = static (_, _) => { };
        natives["xeno/PlayControl.create()Lxeno/PlayControl;"] = (scene, call) => call.Reference = scene.Create(scene.Class("xeno/PlayControl"));
        natives["xeno/PlayControl.init(II)V"] = (_, _) =>
        {
            _playFrame = _playCamera?.StartFrame ?? 0f;
            _playEnd = _playCamera?.EndFrame ?? 0f;
            _playSpeed = 1f;
        };
        natives["xeno/PlayControl.init(IIIIF)V"] = (_, call) =>
        {
            _playFrame = call.Ints[2];
            _playEnd = call.Ints[3];
            _playSpeed = call.Floats[0] > 0f ? call.Floats[0] : 1f;
        };
        natives["xeno/PlayControl.loadCamera(Ljava/lang/Object;)V"] = (_, call) => LoadPlayCamera(call.References[0]);
        natives["xeno/PlayControl.start()V"] = (_, _) => { _playRunning = true; SamplePlayCamera(advance: false); };
        natives["xeno/PlayControl.stop()V"] = (_, _) => _playRunning = false;
        natives["xeno/Movie.init(I)V"] = (_, call) => { SceneMovieId = call.Ints[0]; SceneMovieFrames = 0; };
        natives["xeno/Movie.update()V"] = (_, _) => { if (SceneMovieId >= 0) SceneMovieFrames++; };
        natives["xeno/Scene.stop()V"] = static (_, _) => { };
        natives["xeno/util/Runtime.progressEffect(I)V"] = static (_, _) => { };
        natives["xeno/util/Runtime.mpeg2AfterCrossFade(I)V"] = static (_, _) => { };
        natives["xeno/util/Input.getButton()I"] = static (_, call) => call.Int = 0;
        natives["xeno/vm/Thread.create()Lxeno/vm/Thread;"] = (scene, call) => call.Reference = scene.Create(scene.Class("xeno/vm/Thread"));
        natives["xeno/vm/Thread.setTarget(Ljava/lang/Object;Ljava/lang/String;)V"] = static (_, _) => { };
        // The render level a character is drawn with: the retail keeps the word in the actor it draws and hands it to
        // its model library, which shades the character with it.
        natives["xeno/Chr.renderCommand(I)V"] = (_, call) => Level(call.This, call.Ints[0]);
        natives["xeno/Unit.renderCommand(I)V"] = (_, call) => Level(call.This, call.Ints[0]);
        natives["xeno/Unit.setPivot(FFF)V"] = (_, call) => SetPivot(call.This, new Vector3(call.Floats[0], call.Floats[1], call.Floats[2]));
        // A unit held by a character rides a joint of its skeleton (Unit.setParent, 0x303df8): SCE01002 hangs Allen's
        // headset from his joint 48.
        natives["xeno/Unit.setParent(Ljava/lang/Object;I)V"] = (_, call) =>
        {
            if (call.This == null || call.References[0] == null) return;
            _parents[call.This] = call.References[0]!;
            _heldUnits[call.This] = call.Ints[0];
        };
        // A character held by another rides a bone of it: the number names the bone of its rig in its low byte
        // (SCE010B00 hangs Shion's weapon box from her bone 0x18 with 0x8018).
        natives["xeno/Chr.setParent(Lxeno/Chr;III)V"] = (_, call) =>
        {
            if (call.This == null || call.References[0] == null) return;
            _parents[call.This] = call.References[0]!;
            _held[call.This] = call.Ints[0] & 0xff;
        };
        natives["xeno/Unit.setArgs(IIIII)V"] = (_, call) =>
        {
            SetArguments(call.This, call.Ints);
            if (_screens.TryGetValue(ActorOf(call.This), out var screen)) screen.Set(call.Ints);
        };
        natives["xeno/Unit.setArgs(III)V"] = (_, call) => SetArgument(call.This, call.Ints[0], call.Ints[1], call.Ints[2]);
        natives["xeno/Chr.setArgs(III)V"] = (_, call) => SetArgument(call.This, call.Ints[0], call.Ints[1], call.Ints[2]);
        natives["xeno/Unit.getArgs(II)I"] = (_, call) => call.Int = GetArgument(call.This, call.Ints[0], call.Ints[1]);
        natives["xeno/Chr.getArgs(II)I"] = (_, call) => call.Int = GetArgument(call.This, call.Ints[0], call.Ints[1]);
        // A part of a character is shown or hidden: the retail's model is drawn in groups, and the script names the
        // group it wants shown or hidden — the front hair of a character, or the ornament that stands in its place.
        natives["xeno/Chr.setVisible(IZ)V"] = (_, call) => Part(call.This, call.Ints[0], call.Ints[1] != 0);
        natives["xeno/Unit.setVisible(IZ)V"] = (_, call) => Part(call.This, call.Ints[0], call.Ints[1] != 0);
        natives["xeno/Chr.setFlags(I)V"] = (_, call) => { if (call.This != null) _flags[call.This] = call.Ints[0]; };
        natives["xeno/Chr.getFlags()I"] = (_, call) => call.Int = call.This != null && _flags.TryGetValue(call.This, out int flags) ? flags : 0;
        // The motion a character plays: the motion the script names, the frames of it that play and how fast. The
        // retail's short form plays the whole motion; its long form plays the frames the script gives.
        natives["xeno/Chr.mtn(IIFZ)V"] = (_, call) => Play(call.This, new Motion(call.Ints[0], -1, -1, call.Floats[0], call.Ints[2] != 0));
        natives["xeno/Chr.mtn(IIIIIFZ)V"] = (_, call) => Play(call.This, new Motion(call.Ints[0], call.Ints[1], call.Ints[2], call.Floats[0], call.Ints[5] != 0));
        // A script that waits on a character's motion goes on once it has played through; a character with no rig, or
        // no motion of its own, holds no one up.
        natives[SceneScript.MotionPlaying] = (_, call) => call.Int = _rigs.TryGetValue(ActorOf(call.This), out var playing) && playing.Playing ? 1 : 0;
        natives["xeno/Unit.mtn(IIFZ)V"] = (_, call) => Play(call.This, new Motion(call.Ints[0], -1, -1, call.Floats[0], call.Ints[2] != 0));
        natives["xeno/Unit.mtn(IIIIIFZ)V"] = (_, call) => Play(call.This, new Motion(call.Ints[0], call.Ints[1], call.Ints[2], call.Floats[0], call.Ints[5] != 0));
        natives["xeno/Chr.stop()V"] = (_, call) => ClearAction(call.This);
        natives["xeno/Unit.stop()V"] = (_, call) => ClearAction(call.This);
        natives["xeno/util/Spline.create()Lxeno/util/Spline;"] = (_, call) => call.Reference = new StageSpline();
        natives["xeno/util/Spline.setCtrlVertex([FIII)V"] = (_, call) => SetVertex(call);
        natives["xeno/Chr.move(IFFZ)V"] = (_, call) => StepActor(call.This, call.Ints[0], call.Floats[0], call.Floats[1], call.Ints[1] != 0);
        natives["xeno/Unit.move(IFFZ)V"] = (_, call) => StepActor(call.This, call.Ints[0], call.Floats[0], call.Floats[1], call.Ints[1] != 0);
        natives["xeno/Chr.move(Lxeno/util/Spline;IZ)V"] = (_, call) => StartSpline(call.This, SplineTarget.Position, call.References[0], call.Ints[0], call.Ints[1] != 0);
        natives["xeno/Unit.move(Lxeno/util/Spline;IZ)V"] = (_, call) => StartSpline(call.This, SplineTarget.Position, call.References[0], call.Ints[0], call.Ints[1] != 0);
        natives["xeno/Chr.rotate(Lxeno/util/Spline;IZ)V"] = (_, call) => StartSpline(call.This, SplineTarget.Rotation, call.References[0], call.Ints[0], call.Ints[1] != 0);
        natives["xeno/Unit.rotate(Lxeno/util/Spline;IZ)V"] = (_, call) => StartSpline(call.This, SplineTarget.Rotation, call.References[0], call.Ints[0], call.Ints[1] != 0);
        natives["xeno/Chr.scale(Lxeno/util/Spline;IZ)V"] = (_, call) => StartSpline(call.This, SplineTarget.Scale, call.References[0], call.Ints[0], call.Ints[1] != 0);
        natives["xeno/Unit.scale(Lxeno/util/Spline;IZ)V"] = (_, call) => StartSpline(call.This, SplineTarget.Scale, call.References[0], call.Ints[0], call.Ints[1] != 0);
        natives["xeno/Chr.rotY(IFZ)V"] = (_, call) => RotateAxis(call.This, 1, call.Floats[0], call.Ints[1] != 0);
        natives["xeno/Chr.rotZ(IFZ)V"] = (_, call) => RotateAxis(call.This, 2, call.Floats[0], call.Ints[1] != 0);
        natives["xeno/Unit.rotX(IFZ)V"] = (_, call) => RotateAxis(call.This, 0, call.Floats[0], call.Ints[1] != 0);
        natives["xeno/Unit.rotY(IFZ)V"] = (_, call) => RotateAxis(call.This, 1, call.Floats[0], call.Ints[1] != 0);
        natives["xeno/Unit.rotZ(IFZ)V"] = (_, call) => RotateAxis(call.This, 2, call.Floats[0], call.Ints[1] != 0);
        natives["xeno/Unit.sclX(IFZ)V"] = (_, call) => ScaleAxis(call.This, 0, call.Floats[0], call.Ints[1] != 0);
        natives["xeno/Unit.sclY(IFZ)V"] = (_, call) => ScaleAxis(call.This, 1, call.Floats[0], call.Ints[1] != 0);
        natives["xeno/Unit.sclZ(IFZ)V"] = (_, call) => ScaleAxis(call.This, 2, call.Floats[0], call.Ints[1] != 0);
        // Where a unit stands and which way it faces.
        natives["xeno/Unit.setTranslate()V"] = (_, call) => Move(call.This);
        natives["xeno/Unit.setRotate()V"] = (_, call) => Turn(call.This);
        // The turn and the place of a character or a unit, read back into the script's own fields: the retail keeps
        // them in degrees, and the script reads them in degrees.
        natives["xeno/Chr.getRotate()V"] = (scene, call) => ReadRotate(scene, call.This);
        natives["xeno/Unit.getRotate()V"] = (scene, call) => ReadRotate(scene, call.This);
        natives["xeno/Chr.getTranslate()V"] = (scene, call) => ReadTranslate(scene, call.This);
        natives["xeno/Unit.getTranslate()V"] = (scene, call) => ReadTranslate(scene, call.This);
        // A character or a unit the script starts: the retail chooses how it is carried forward, and the path it
        // names is the retail's own: a character and a unit are started differently.
        natives["xeno/Chr.start(ILjava/lang/Object;)V"] = (scene, call) => Start(scene, call.This, call.Ints[0], character: true);
        natives["xeno/Unit.start(ILjava/lang/Object;)V"] = (scene, call) => Start(scene, call.This, call.Ints[0], character: false);
        // The signal a character or a unit is given: the retail keeps it in the actor of its own.
        natives["xeno/Chr.signal(I)V"] = (_, call) => Signal(call.This, call.Ints[0]);
        natives["xeno/Unit.signal(I)V"] = (_, call) => Signal(call.This, call.Ints[0]);
        natives["xeno/Chr.getSignal()I"] = (_, call) => call.Int = SignalOf(call.This);
        natives["xeno/Unit.getSignal()I"] = (_, call) => call.Int = SignalOf(call.This);
        // Where a character looks: the point it looks at, what it looks at and how fast each of them turns.
        natives["xeno/Chr.look_default()V"] = (_, call) => LookDefault(call.This);
        natives["xeno/Chr.look_speed(F)V"] = (_, call) => LookSpeed(call.This, call.Floats[0]);
        natives["xeno/Chr.look_eye_speed(F)V"] = (_, call) => EyeSpeed(call.This, call.Floats[0]);
        natives["xeno/Chr.look_eye_set(FF)V"] = (_, call) => EyeSet(call.This, call.Floats[0], call.Floats[1]);
        natives["xeno/Chr.look_point(FFF)V"] = (_, call) => LookPoint(call.This, call.Floats[0], call.Floats[1], call.Floats[2]);
        natives["xeno/Chr.look_char(Ljava/lang/Object;)V"] = (_, call) => LookObject(call.This, GazeTarget.Character, call.References[0]);
        natives["xeno/Chr.look_unit(Ljava/lang/Object;)V"] = (_, call) => LookObject(call.This, GazeTarget.Unit, call.References[0]);
        natives["xeno/Chr.look_camera()V"] = (_, call) => LookCamera(call.This);
        // The effects of the scene: the script makes them, places them and shows them.
        natives["xeno/Effect.disp(Z)V"] = (_, call) => Disp(call.This, call.Ints[0] != 0);
        natives["xeno/Effect.setTranslate()V"] = (_, call) => EffectTranslate(call.This);
        natives["xeno/Effect.setTransOffset(FFF)V"] = (_, call) => EffectTransOffset(call.This, call.Floats[0], call.Floats[1], call.Floats[2]);
        natives["xeno/Effect.setRotate()V"] = (_, call) => EffectRotate(call.This);
        natives["xeno/Effect.setScale(FFF)V"] = (_, call) => EffectScale(call.This, call.Floats[0], call.Floats[1], call.Floats[2]);
        natives["xeno/Effect.setClip(Z)Z"] = (_, call) => call.Int = EffectClip1(call.This, call.Ints[0] != 0);
        natives["xeno/Effect.setForceLoop(Z)V"] = (_, call) => EffectFlag(call.This, EffectForceLoop, call.Ints[0] != 0);
        natives["xeno/Effect.setMotion(Z)V"] = (_, call) => EffectFlag(call.This, EffectMotion, call.Ints[0] != 0);
        natives["xeno/Effect.noAttach(Z)V"] = (_, call) => EffectFlag(call.This, EffectNoAttach, call.Ints[0] != 0);
        natives["xeno/Effect.clearEffect()V"] = (_, call) => ClearEffect(call.This);
        natives["xeno/Effect.call(I)V"] = (_, call) => EffectOf(call.This).Called = true;
        natives["xeno/Effect.setCaster(Lxeno/Chr;)V"] = (_, call) => EffectOf(call.This).Caster = call.References[0];
        natives["xeno/Effect.setCaster(Lxeno/Unit;)V"] = (_, call) => EffectOf(call.This).Caster = call.References[0];
        natives["xeno/Effect.setTarget(Lxeno/Chr;)V"] = (_, call) => EffectOf(call.This).Target = call.References[0];
        natives["xeno/util/Runtime.setWindParam(IFFFF)V"] = (_, call) => _windParams[call.Ints[0]] = new Vector4(call.Floats[0], call.Floats[1], call.Floats[2], call.Floats[3]);
        // The camera: the retail's studio holds eight cameras (0..7), each with its own place, angles, field of view,
        // splines and mode; Camera.change makes one of them the camera the scene is drawn with.
        natives["xeno/Camera.create(I)Lxeno/Camera;"] = (scene, call) => CreateCamera(scene, call);
        natives["xeno/Camera.setTranslate(FFF)V"] = (_, call) => Camera(call.This, call.Floats[0], call.Floats[1], call.Floats[2]);
        natives["xeno/Camera.getTranslateX()F"] = (_, call) => call.Float = ResolveCamera(call.This).Position.X;
        natives["xeno/Camera.getTranslateY()F"] = (_, call) => call.Float = ResolveCamera(call.This).Position.Y;
        natives["xeno/Camera.getTranslateZ()F"] = (_, call) => call.Float = ResolveCamera(call.This).Position.Z;
        natives["xeno/Camera.setRotate(FFF)V"] = (_, call) => Turn(call.This, call.Floats[0], call.Floats[1], call.Floats[2]);
        natives["xeno/Camera.getRotateX()F"] = (_, call) => call.Float = ResolveCamera(call.This).Rotation.X;
        natives["xeno/Camera.getRotateY()F"] = (_, call) => call.Float = ResolveCamera(call.This).Rotation.Y;
        natives["xeno/Camera.getRotateZ()F"] = (_, call) => call.Float = ResolveCamera(call.This).Rotation.Z;
        natives["xeno/Camera.setFov(F)V"] = (_, call) => View(call.This, call.Floats[0]);
        natives["xeno/Camera.getFov()F"] = (_, call) => call.Float = ResolveCamera(call.This).Field;
        natives["xeno/Camera.setRoll(F)V"] = (_, call) => { var studio = ResolveCamera(call.This); studio.Roll = call.Floats[0]; if (ReferenceEquals(studio, _activeCamera)) ApplyCamera(); };
        natives["xeno/Camera.setView(FFF)V"] = (_, call) => { var studio = ResolveCamera(call.This); studio.View = new(call.Floats[0], call.Floats[1], call.Floats[2]); studio.HasView = true; if (ReferenceEquals(studio, _activeCamera)) ApplyCamera(); };
        natives["xeno/Camera.setClipRange(FF)V"] = (_, call) =>
        {
            float near = MathF.Max(call.Floats[0], 0.001f);
            float far = MathF.Max(call.Floats[1], near + 0.1f);
            _cameraNear = near;
            _cameraFar = far;
            if (Defocus != null) { Defocus.ClipNear = call.Floats[0]; Defocus.ClipFar = call.Floats[1]; }
            _portableField.SetCameraPerspective(_activeCamera.Field, _cameraNear, _cameraFar);
        };
        natives["xeno/Camera.setFog(IFFFFIIII)V"] = (_, call) => SetFog(call);
        natives["xeno/Camera.resetFog(I)V"] = (_, _) => { _fog = null; _portableField.SetDepthFog(new Rgba32(0, 0, 0, 255), 100000f, 200000f); };
        // The camera's smooth moves: the points it passes, and the times it passes them at.
        natives["xeno/Camera.transSPL([FI)V"] = (scene, call) => ResolveCamera(call.This).TransMove = Spline(call.References[0] as float[], scene.Tick);
        natives["xeno/Camera.transSPL([FIII)V"] = (scene, call) => ResolveCamera(call.This).TransMove = Spline(call.References[0] as float[], scene.Tick);
        natives["xeno/Camera.rotateSPL([FI)V"] = (scene, call) => { var studio = ResolveCamera(call.This); studio.HasView = false; studio.ViewMove = null; studio.RotateMove = Spline(call.References[0] as float[], scene.Tick); };
        natives["xeno/Camera.rotateSPL([FIII)V"] = (scene, call) => { var studio = ResolveCamera(call.This); studio.HasView = false; studio.ViewMove = null; studio.RotateMove = Spline(call.References[0] as float[], scene.Tick); };
        natives["xeno/Camera.viewSPL([FI)V"] = (scene, call) => { var studio = ResolveCamera(call.This); studio.HasView = true; studio.ViewMove = Spline(call.References[0] as float[], scene.Tick); };
        natives["xeno/Camera.viewSPL([FIII)V"] = (scene, call) => { var studio = ResolveCamera(call.This); studio.HasView = true; studio.ViewMove = Spline(call.References[0] as float[], scene.Tick); };
        natives["xeno/Camera.fovSPL([FI)V"] = (scene, call) => ResolveCamera(call.This).FovMove = Spline(call.References[0] as float[], scene.Tick);
        natives["xeno/Camera.change()V"] = (_, call) => ChangeCamera(call.This);
        natives["xeno/Camera.start(ILjava/lang/Object;)V"] = (_, call) => StartCamera(call.This, call.Ints[0], call.References[0]);
        // The light of the scene: the ambient light first, then the three that shine on it.
        natives["xeno/Light.setColor(FFF)V"] = (scene, call) => LightColour(scene, call.This, call.Floats[0], call.Floats[1], call.Floats[2]);
        natives["xeno/Light.setDirection2(FFF)V"] = (scene, call) => LightDirection(scene, call.This, call.Floats[0], call.Floats[1], call.Floats[2]);
        natives["xeno/Light.setGlobalPointLightCol(IFFF)V"] = (_, call) => SetGlobalPointLightColour(call.Ints[0], new Vector3(call.Floats[0], call.Floats[1], call.Floats[2]));
        natives["xeno/Light.setGlobalPointLightPos(IFFF)V"] = (_, call) => SetGlobalPointLightPosition(call.Ints[0], new Vector3(call.Floats[0], call.Floats[1], call.Floats[2]));
        natives["xeno/Light.setGlobalPointLightReset()V"] = (_, _) => ResetGlobalPointLights();
        // The stage's colour tints the light the scene is lit by.
        natives["xeno/Stage.setColor(FFF)V"] = (_, call) => StageColour(call.Floats[0], call.Floats[1], call.Floats[2]);
        natives["xeno/Stage.setVisible(IZ)V"] = (_, call) => SetStageVisible(call.Ints[0], call.Ints[1] != 0);
        // The opening calls setEffectRender(0) once, before its realtime scene, and the retail goes on drawing the
        // scene's effects (the fires burn through the whole scene), so the call does not hide them.
        natives["xeno/Stage.setEffectRender(I)V"] = static (_, _) => { };
        // A fade whose first number is one brings the stage in from its colour, and zero takes it out to it: the disc's
        // only two calls, setFade(1, 0, black) at the head of the tutorial battles SCE010B00 and SCE010B01, show the
        // stage at once (the longplay shows SCE010B00 on the simulator's floor).
        natives["xeno/Stage.setFade(IIFFF)V"] = (_, call) => StartFade(call.Ints[0] == 0, call.Ints[1], call.Floats[0], call.Floats[1], call.Floats[2]);
        natives["xeno/Stage.setEventFade(IFFFIFFF)V"] = (_, call) => StartFade(call.Ints[1] != 0, call.Ints[0], call.Floats[3], call.Floats[4], call.Floats[5]);
        // The render level the stage's map is drawn with: the retail keeps the word in the game state and hands it to
        // its model library when the map is drawn, which shades the map with it.
        natives["xeno/Stage.renderCommand(I)V"] = (_, call) => RenderLevel = call.Ints[0];
    }

    /// <summary>Loads the model a resource id names, and gives the peer that asked for it a character of its own.</summary>
    /// <param name="peer">The peer the model is loaded into.</param>
    /// <param name="id">The id the script names the model by.</param>
    private void Load(object? peer, int id)
    {
        if (peer == null) return;
        _loaded = peer;
        if (_catalog == null) return;
        // The retail's resource id names a model of its own table; the model of the disc is held under its own name.
        string? name = _catalog.Model(id & 0xffff);
        if (name == null) return;
        int index = Model(name);
        string actor = "character" + _actors++;
        var initialPos = new Vector3(Number(peer, "px"), Number(peer, "py"), Number(peer, "pz"));
        var initialRot = new Vector3(Number(peer, "rx"), Number(peer, "ry"), Number(peer, "rz"));
        if (!_portableField.AddActor(actor, index, initialPos)) return;
        // A character with a skeleton is drawn through the bones its motions move. A model whose skeleton has no skin
        // links (Allen's headset, acc_004) is drawn whole, as the installer placed its parts, and takes no rig: an empty
        // one would leave it with nothing to draw.
        if (Skeleton(name) is { } skeleton && new RetailRigState(skeleton) is { Bones: > 0 } rig)
        {
            _rigs[actor] = rig;
            _portableField.BindActorRig(actor, rig.BuildPortableRest());
            SyncRig(actor, rig);
        }
        // The face of the character is a model of its own, hung on its head.
        Face(actor, name);
        _peers[peer] = actor;
        if ((id & 0xffff) == ScreenModel) _screens[actor] = new Screen(actor);
        _loaded = peer;
        _characters.Add(new Character(name, actor, initialPos, initialRot, Vector3.One, true, null));
        if (initialPos != Vector3.Zero || initialRot != Vector3.Zero)
            SetActorPose(actor, initialPos, initialRot, Vector3.One);
    }

    /// <summary>
    /// Draws the face of a character: the model the place gives for it, hung on the head of the character and turned
    /// by the head's own look.
    /// </summary>
    /// <param name="actor">The actor the character is drawn in.</param>
    /// <param name="model">The model of the character, as the place names it.</param>
    private void Face(string actor, string model)
    {
        if (_catalog == null) return;
        string? face = _place != null && _place.Faces.TryGetValue(model, out var listed) ? listed : null;
        if (face == null && _catalog.HasAsset($"actor/{model}_face"))
            face = model + "_face";
        if (face == null || !_catalog.HasAsset($"actor/{face}")) return;
        if (Skeleton(face) is not { } skeleton) return;
        int index = Model(face);
        string drawn = "face" + _faces.Count;
        if (!_portableField.AddActor(drawn, index, Vector3.Zero)) return;
        var rig = new RetailRigState(skeleton);
        _portableField.BindActorRig(drawn, rig.BuildPortableRest());
        SyncRig(drawn, rig);
        _faces[actor] = new CharacterFace(drawn, rig, face);
    }

    /// <summary>
    /// Starts a character or a unit the script made. The retail does not make a model here: the model was made when
    /// the script loaded it. Starting one chooses how it is carried forward: it stands as it is, it follows a
    /// sequence of motions, it is the player, or it plays a motion pack. The retail's paths mean different things for
    /// a character and for a unit, and the paths it does not use start nothing at all.
    /// </summary>
    /// <param name="scene">The script that is running, which holds the object it started.</param>
    /// <param name="script">The object the script keeps, the character or unit it started.</param>
    /// <param name="path">The path the script starts it by.</param>
    /// <param name="character">Whether the script started a character or a unit.</param>
    private void Start(SceneScript scene, object? script, int path, bool character)
    {
        if (script == null) return;
        var behaviour = character ? CharacterBehaviour(path) : UnitBehaviour(script, path);
        if (behaviour == null) return;
        _behaviours[script] = behaviour.Value;
        // The retail's system signals that the characters' own actions are to be cleared, and the character that
        // starts with the sequence path clears its own action when it does.
        if (character && path == 1 && scene.MethodCleared) ClearAction(script);
    }

    /// <summary>
    /// How a character of the scene is carried forward, as the retail's own paths name it: it stands as it is, it
    /// follows a sequence of motions, it is the player, or it plays a motion pack. The third path starts nothing.
    /// </summary>
    /// <param name="path">The path the script starts a character by.</param>
    private static Behaviour? CharacterBehaviour(int path) => path switch
    {
        0 => Behaviour.Default,
        1 => Behaviour.Sequence,
        2 => Behaviour.Player,
        4 => Behaviour.Sequence,
        5 => Behaviour.MotionPack,
        _ => null,
    };

    /// <summary>
    /// How a unit of the scene is carried forward, as the retail's own paths name it: it stands as it is, its own
    /// algorithm names the routine it follows, or it plays a motion pack. The third and the fourth paths start
    /// nothing at all.
    /// </summary>
    /// <param name="script">The object the script keeps, the unit it started.</param>
    /// <param name="path">The path the script starts a unit by.</param>
    private static Behaviour? UnitBehaviour(object? script, int path) => path switch
    {
        0 => Behaviour.Default,
        1 => UnitRoutine(script),
        2 => UnitRoutine(script),
        5 => Behaviour.MotionPack,
        _ => null,
    };

    /// <summary>
    /// The routine a unit follows, as the retail's own algorithm names it: the retail reads the unit's algorithm and
    /// takes the routine of it from the bits it holds. A unit whose algorithm names no routine follows none.
    /// </summary>
    /// <param name="script">The object the script keeps, the unit it started.</param>
    private static Behaviour? UnitRoutine(object? script)
    {
        int algorithm = SceneScript.Field(script, "algorithm") is int value ? value : 0;
        return ((algorithm >> 8) & 0xf) switch
        {
            0 => Behaviour.Sequence,
            1 or 2 => Behaviour.Parts,
            3 => Behaviour.Parts2,
            _ => null,
        };
    }

    /// <summary>
    /// Clears the action of a character of the scene: the retail clears the character's own action when the system has
    /// signalled that it is to be cleared, so that the character starts again from nothing.
    /// </summary>
    /// <param name="character">The object the script keeps, the character it started.</param>
    private void ClearAction(object? character)
    {
        string actor = ActorOf(character);
        if (actor.Length == 0) return;
        for (int index = 0; index < _characters.Count; index++)
            if (_characters[index].Actor == actor) { _characters[index] = _characters[index] with { Playing = null }; break; }
        if (_rigs.TryGetValue(actor, out var rig)) { rig.Stop(); SyncRig(actor, rig); }
    }

    /// <summary>How a character or a unit of the scene is carried forward, as the script started it.</summary>
    public enum Behaviour { Default, Sequence, Parts, Parts2, Player, MotionPack }

    /// <summary>How each character or unit of the scene is carried forward, by the script's own object for it.</summary>
    private readonly Dictionary<object, Behaviour> _behaviours = new();

    /// <summary>How a character or a unit of the scene is carried forward, for checks.</summary>
    /// <param name="script">The object the script keeps.</param>
    public Behaviour? BehaviourOf(object? script) => script != null && _behaviours.TryGetValue(script, out var behaviour) ? behaviour : null;

    /// <summary>The signal a character or a unit is given: the retail keeps it in the actor of its own.</summary>
    /// <param name="script">The object the script keeps.</param>
    /// <param name="signal">The signal it is given.</param>
    private void Signal(object? script, int signal)
    {
        if (script == null) return;
        _signals[script] = signal;
    }

    /// <summary>The signal a character or a unit was given; zero when it was given none.</summary>
    /// <param name="script">The object the script keeps.</param>
    public int SignalOf(object? script) => script != null && _signals.TryGetValue(script, out int signal) ? signal : 0;

    private void SetMotionFlags(object? script, int flags, bool on)
    {
        if (script == null) return;
        int current = _motionFlags.GetValueOrDefault(script);
        _motionFlags[script] = on ? current | flags : current & ~flags;
    }

    public int MotionFlagsOf(object? script) => script != null && _motionFlags.TryGetValue(script, out int flags) ? flags : 0;

    private void SetPivot(object? script, Vector3 pivot)
    {
        if (script == null) return;
        _pivots[script] = pivot;
    }

    public Vector3 PivotOf(object? script) => script != null && _pivots.TryGetValue(script, out var pivot) ? pivot : Vector3.Zero;

    /// <summary>The gaze of a character, as the script has it.</summary>
    /// <param name="script">The object the script keeps.</param>
    private Gaze GazeOf(object? script)
    {
        if (script == null) return new Gaze();
        if (!_gazes.TryGetValue(script, out var gaze)) _gazes[script] = gaze = new Gaze();
        return gaze;
    }

    /// <summary>The gaze of a character, for checks.</summary>
    /// <param name="script">The object the script keeps.</param>
    public Gaze? GazeOfCharacter(object? script) => script != null && _gazes.TryGetValue(script, out var gaze) ? gaze : null;

    /// <summary>
    /// The character looks as it stands, as the retail's own look of a character does: it looks as it stands and both
    /// its eyes and its head turn at the retail's own speed.
    /// </summary>
    /// <param name="script">The object the script keeps.</param>
    private void LookDefault(object? script)
    {
        if (script == null) return;
        _gazes[script] = new Gaze();
    }

    /// <summary>How fast the head of a character turns, in radians a second.</summary>
    /// <param name="script">The object the script keeps.</param>
    /// <param name="speed">The speed it turns at.</param>
    private void LookSpeed(object? script, float speed) => GazeOf(script).LookSpeed = speed;

    /// <summary>How fast the eyes of a character turn, in radians a second.</summary>
    /// <param name="script">The object the script keeps.</param>
    /// <param name="speed">The speed they turn at.</param>
    private void EyeSpeed(object? script, float speed) => GazeOf(script).EyeSpeed = speed;

    /// <summary>
    /// The angle of the eyes of a character. The script names it in degrees and the retail keeps it in radians.
    /// </summary>
    /// <param name="script">The object the script keeps.</param>
    /// <param name="yaw">The angle they turn to the side, in degrees.</param>
    /// <param name="pitch">The angle they turn up and down, in degrees.</param>
    private void EyeSet(object? script, float yaw, float pitch)
    {
        var gaze = GazeOf(script);
        gaze.Eyes = new Vector3(DegToRad(yaw), DegToRad(pitch), 0f);
        // The retail's look controller takes the angle the script names in its own way.
        gaze.EyeMode = 14;
    }

    /// <summary>The point a character looks at.</summary>
    /// <param name="script">The object the script keeps.</param>
    /// <param name="x">Where it stands, along x.</param>
    /// <param name="y">Where it stands, along y.</param>
    /// <param name="z">Where it stands, along z.</param>
    private void LookPoint(object? script, float x, float y, float z)
    {
        var gaze = GazeOf(script);
        gaze.Point = new Vector3(x, y, z);
        gaze.Target = GazeTarget.Point;
        gaze.Object = null;
    }

    /// <summary>The character or the unit a character looks at.</summary>
    /// <param name="script">The object the script keeps.</param>
    /// <param name="target">What it looks at.</param>
    /// <param name="other">The character or the unit it looks at.</param>
    private void LookObject(object? script, GazeTarget target, object? other)
    {
        var gaze = GazeOf(script);
        gaze.Target = target;
        gaze.Object = other;
    }

    /// <summary>The camera a character looks at.</summary>
    /// <param name="script">The object the script keeps.</param>
    private void LookCamera(object? script)
    {
        var gaze = GazeOf(script);
        gaze.Target = GazeTarget.Camera;
        gaze.Object = null;
    }

    /// <summary>The effect the script makes, as the game keeps it.</summary>
    /// <param name="script">The object the script keeps.</param>
    private Effect EffectOf(object? script)
    {
        if (script == null) return new Effect();
        if (!_effects.TryGetValue(script, out var effect))
        {
            int id = SceneScript.Field(script, "id") is int value ? value : 0;
            _effects[script] = effect = new Effect
            {
                Id = id,
                GroupId = $"stage_effect_{id}_{_effectCounter++}",
                Sim = new EffectSimulation { Definition = _catalog?.Effect(id) },
            };
            // The retail makes the effect's own peer with the place the script gives it: the effect stands where the
            // script's object says, and is turned by the turn about the way up that object holds.
            effect.Position = new Vector3(
                SceneScript.Number(script, "px"), SceneScript.Number(script, "py"), SceneScript.Number(script, "pz"));
            effect.Rotation = new Vector3(0, DegToRad(SceneScript.Number(script, "ry")), 0);
        }
        return effect;
    }

    public void StepEffects()
    {
        if (_portableField == null || _loadRasterImage == null) return;
        foreach (var effect in _effects.Values)
        {
            effect.Sim.Step();
            if (!effect.Sim.Shown)
            {
                _portableField.ClearEffectBillboards(effect.GroupId);
                effect.Sim.HideScreen(_portableField, effect.GroupId);
                effect.Sim.ShowModels(_portableField, Matrix4x4.Identity, EffectModel, effect.GroupId);
                continue;
            }
            var world = Matrix4x4.CreateFromYawPitchRoll(effect.Rotation.Y, effect.Rotation.X, effect.Rotation.Z)
                      * Matrix4x4.CreateTranslation(effect.Position.X, effect.Position.Y, effect.Position.Z);
            effect.Sim.FillPortableBillboards(world, _billboardScratch, _portableField.GetCameraView());
            _portableField.SetEffectBillboards(effect.GroupId, _billboardScratch, _loadRasterImage);
            effect.Sim.ShowScreen(_portableField, effect.GroupId, FieldMapState.RetailScreen, false, _loadRasterImage);
            effect.Sim.ShowModels(_portableField, world, EffectModel, effect.GroupId);
        }
    }

    private void SyncRig(string actor, RetailRigState rig)
    {
        var poses = new PortableBonePose[rig.Bones];
        rig.FillPortablePoses(poses);
        _portableField.SetActorRigPose(actor, poses);
    }

    /// <summary>The effects the scene's script has made, for checks.</summary>
    public IEnumerable<Effect> Effects => _effects.Values;

    /// <summary>The effect the script makes, for checks.</summary>
    /// <param name="script">The object the script keeps.</param>
    public Effect? EffectOfScript(object? script) => script != null && _effects.TryGetValue(script, out var effect) ? effect : null;

    /// <summary>
    /// Shows or hides an effect: the retail rewinds the effect when it is shown, so that it plays from its beginning.
    /// </summary>
    /// <param name="script">The object the script keeps.</param>
    /// <param name="shown">Whether the effect is shown.</param>
    private void Disp(object? script, bool shown)
    {
        if (script == null) return;
        var effect = EffectOf(script);
        // The retail rewinds the effect when it is shown, so that it plays from its beginning, and clears its shown
        // flag when it is hidden (Effect.disp: sefRewindEffectCf and +0xa9a = 1, or +0xa9a = 0).
        effect.Shown = shown;
        if (shown) effect.Sim.Rewind();
        effect.Sim.Shown = shown;
    }

    /// <summary>Stops an effect and lets the retail's library clear it.</summary>
    /// <param name="script">The object the script keeps.</param>
    private void ClearEffect(object? script)
    {
        if (script == null) return;
        var effect = EffectOf(script);
        // The retail's clear kills the lines that are alive, so the effect is no longer shown until the script shows it
        // again.
        effect.Shown = false;
        effect.Sim.Clear();
        _portableField?.ClearEffectBillboards(effect.GroupId);
        if (_portableField != null) effect.Sim.HideScreen(_portableField, effect.GroupId);
    }

    /// <summary>Where an effect stands, as the script writes it into its own fields.</summary>
    /// <param name="script">The object the script keeps.</param>
    private void EffectTranslate(object? script)
    {
        if (script == null) return;
        var effect = EffectOf(script);
        effect.Position = new Vector3(
            SceneScript.Number(script, "px"), SceneScript.Number(script, "py"), SceneScript.Number(script, "pz"));
    }

    /// <summary>
    /// Where an effect stands, moved by the number the script gives: the retail's own setter adds the number to the
    /// place the effect already stands in.
    /// </summary>
    /// <param name="script">The object the script keeps.</param>
    /// <param name="x">The move along x.</param>
    /// <param name="y">The move along y.</param>
    /// <param name="z">The move along z.</param>
    private void EffectTransOffset(object? script, float x, float y, float z)
    {
        if (script == null) return;
        var effect = EffectOf(script);
        effect.Position += new Vector3(x, y, z);
    }

    /// <summary>
    /// Which way an effect faces. The script writes the turn into its own fields in degrees and the retail keeps the
    /// turn of an effect in radians.
    /// </summary>
    /// <param name="script">The object the script keeps.</param>
    private void EffectRotate(object? script)
    {
        if (script == null) return;
        var effect = EffectOf(script);
        effect.Rotation = new Vector3(
            DegToRad(SceneScript.Number(script, "rx")),
            DegToRad(SceneScript.Number(script, "ry")),
            DegToRad(SceneScript.Number(script, "rz")));
    }

    /// <summary>How big an effect is.</summary>
    /// <param name="script">The object the script keeps.</param>
    /// <param name="x">The size of it along x.</param>
    /// <param name="y">The size of it along y.</param>
    /// <param name="z">The size of it along z.</param>
    private void EffectScale(object? script, float x, float y, float z)
    {
        if (script == null) return;
        var effect = EffectOf(script);
        effect.Size = new Vector3(x, y, z);
        effect.Sim.Size = new Vector3(x, y, z);
    }

    /// <summary>
    /// Whether an effect is clipped to what is behind it. The retail keeps its flags in a word of their own and gives
    /// the word back.
    /// </summary>
    /// <param name="script">The object the script keeps.</param>
    /// <param name="clip">Whether the effect is clipped.</param>
    /// <returns>The flags of the effect.</returns>
    private int EffectClip1(object? script, bool clip)
    {
        if (script == null) return 0;
        var effect = EffectOf(script);
        effect.Flags = clip ? effect.Flags | EffectClip : effect.Flags & ~EffectClip;
        return effect.Flags;
    }

    /// <summary>Sets or clears one of the retail's own flags of an effect.</summary>
    /// <param name="script">The object the script keeps.</param>
    /// <param name="flag">The flag it sets or clears.</param>
    /// <param name="on">Whether the flag is set.</param>
    private void EffectFlag(object? script, int flag, bool on)
    {
        if (script == null) return;
        var effect = EffectOf(script);
        effect.Flags = on ? effect.Flags | flag : effect.Flags & ~flag;
    }

    /// <summary>Writes the turn of a character or a unit back into the script's own fields, in degrees.</summary>
    /// <param name="scene">The script that is running, which holds the objects it asks about.</param>
    /// <param name="script">The object the script keeps, the character or unit it asks about.</param>
    private void ReadRotate(SceneScript scene, object? script)
    {
        if (script == null) return;
        string actor = ActorOf(script);
        if (actor.Length == 0) return;
        var angles = Angles(actor);
        scene.SetFloat(script, "rx", angles.X);
        scene.SetFloat(script, "ry", angles.Y);
        scene.SetFloat(script, "rz", angles.Z);
    }

    /// <summary>Writes the place of a unit back into the script's own fields.</summary>
    /// <param name="scene">The script that is running, which holds the objects it asks about.</param>
    /// <param name="script">The object the script keeps, the unit it asks about.</param>
    private void ReadTranslate(SceneScript scene, object? script)
    {
        if (script == null) return;
        string actor = ActorOf(script);
        if (actor.Length == 0) return;
        var place = _portableField.ActorPosition(actor);
        scene.SetFloat(script, "px", place.X);
        scene.SetFloat(script, "py", place.Y);
        scene.SetFloat(script, "pz", place.Z);
    }

    /// <summary>The skeleton of a character, as the installation holds it; none when it holds no skeleton.</summary>
    /// <param name="name">The name the installation holds the model under ("char/pc/shion_h").</param>
    private RetailJoint? Skeleton(string name)
    {
        if (_skeletons.TryGetValue(name, out var skeleton)) return skeleton;
        if (_catalog?.Skeleton(name) is not { } data) return null;
        skeleton = new RetailJoint(data);
        _skeletons[name] = skeleton;
        return skeleton;
    }

    /// <summary>
    /// The engine's model of an effect model drawn with a blend, loaded the first time a particle wears it: unlit, out of
    /// the fog, from both sides (svDrawModel), in the blend of the particle's line. -1 when it is not installed.
    /// </summary>
    private int EffectModel(string asset, string blend)
    {
        string key = $"{asset}|{blend}";
        if (_models.TryGetValue(key, out int index)) return index;
        if (_catalog == null || !_catalog.HasAsset($"actor/{asset}")) return -1;
        var held = _catalog.Actor(asset);
        string prefix = $"actor/{asset}/";
        foreach (var surface in held.Surfaces)
            if (surface.TextureName.Length > 0 && !_textures.ContainsKey(prefix + surface.TextureName))
                _textures[prefix + surface.TextureName] = _loadRasterImage!($"actor/{asset}/{surface.TextureName}");
        var models = new[] { RetailModel.ToPortableModel(held.Surfaces, prefix, culled: false, lit: false, fogged: false, actor: false, blend: blend == "mix" ? "opaque" : blend) };
        if (!_portableField.LoadModels(models, _textures)) return -1;
        return _models[key] = _portableField.LoadedModels - 1;
    }

    /// <summary>The engine's model of a model of the disc, loaded into the scene the first time it is asked for.</summary>
    /// <param name="name">The name the installation holds the model under ("char/pc/shion").</param>
    private int Model(string name)
    {
        if (_models.TryGetValue(name, out int index)) return index;
        var held = _catalog!.Actor(name);
        string prefix = $"actor/{name}/";
        foreach (var surface in held.Surfaces)
            if (surface.TextureName.Length > 0 && !_textures.ContainsKey(prefix + surface.TextureName))
                _textures[prefix + surface.TextureName] = _loadRasterImage!($"actor/{name}/{surface.TextureName}");
        var models = new[] { RetailModel.ToPortableModel(held.Surfaces, prefix) };
        if (!_portableField.LoadModels(models, _textures)) throw new InvalidOperationException($"The engine refused the model {name}.");
        index = _portableField.LoadedModels - 1;
        _models[name] = index;
        _modelBounds[name] = held.Bounds;
        // The groups of the retail's model, and the surfaces of the engine's model that draw them. A surface that draws
        // several groups at once — a map's, which the retail draws as one model — names no group, and no group of it can
        // be shown or hidden on its own.
        var groups = new Dictionary<int, List<int>>();
        for (int surface = 0; surface < held.Surfaces.Count; surface++)
        {
            int group = held.Surfaces[surface].Group;
            if (group == RetailModel.NoGroup) continue;
            if (!groups.TryGetValue(group, out var list)) groups[group] = list = [];
            list.Add(surface);
        }
        _modelGroups[name] = groups.ToDictionary(entry => entry.Key, entry => entry.Value.ToArray());
        return index;
    }

    /// <summary>Binds a character to the peer that holds its model.</summary>
    /// <param name="character">The character the script made.</param>
    /// <param name="peer">The peer that holds the model.</param>
    private void Bind(object? character, object? peer)
    {
        if (character == null || peer == null) return;
        _bound[character] = peer;
    }

    /// <summary>The actor a peer holds its model in; empty when the peer holds none.</summary>
    /// <param name="peer">The peer the script keeps the model in.</param>
    private string Peer(object peer) => _peers.TryGetValue(peer, out string? actor) ? actor : "";

    /// <summary>
    /// The object of the script that holds a character: the one the model is loaded into. A character of the script
    /// is bound to that object, and the retail writes where the character stands into the object's own fields.
    /// </summary>
    /// <param name="script">The object the script keeps, the character it made or the one that holds the model.</param>
    private object? Holder(object? script)
    {
        if (script == null) return null;
        return _bound.TryGetValue(script, out object? owner) ? owner : script;
    }

    /// <summary>The peer of the face of the character a script object holds; null when the character has no face.</summary>
    private object? FacePeer(object? script)
    {
        string actor = ActorOf(script);
        if (actor.Length == 0 || !_faces.TryGetValue(actor, out var face)) return null;
        if (!_facePeers.TryGetValue(actor, out object? peer))
        {
            peer = new object();
            _facePeers[actor] = peer;
            _peers[peer] = face.Actor;
        }
        return peer;
    }

    /// <summary>The rig of a face, by the actor the face is drawn in; null when the actor is not a face.</summary>
    private RetailRigState? FaceRig(string actor)
    {
        foreach (var face in _faces.Values) if (face.Actor == actor) return face.Rig;
        return null;
    }

    /// <summary>The actor a script object holds its model in; empty when it holds none.</summary>
    /// <param name="script">The object the script keeps.</param>
    public string ActorOf(object? script)
    {
        object? owner = Holder(script);
        return owner != null && _peers.TryGetValue(owner, out string? actor) ? actor : "";
    }

    /// <summary>Moves the character a script object holds its model for to where that object says it stands.</summary>
    /// <param name="script">The object the script keeps, which writes where its character stands.</param>
    private void Move(object? script)
    {
        if (script == null) return;
        string actor = ActorOf(script);
        if (actor.Length == 0 || FaceRig(actor) != null) return;
        var position = new Vector3(Number(script, "px"), Number(script, "py"), Number(script, "pz"));
        SetActorPose(actor, position, Angles(actor), SizeOf(actor));
        Replace(actor, position, Angles(actor), SizeOf(actor), _portableField.ActorVisible(actor));
    }

    /// <summary>Turns the character a script object holds its model for to the way that object says it faces.</summary>
    /// <param name="script">The object the script keeps, which writes which way its character faces.</param>
    private void Turn(object? script)
    {
        if (script == null) return;
        string actor = ActorOf(script);
        if (actor.Length == 0 || FaceRig(actor) != null) return;
        var angles = new Vector3(Number(script, "rx"), Number(script, "ry"), Number(script, "rz"));
        Facing(actor, angles);
    }

    /// <summary>
    /// Turns an actor the way the retail turns a character of the scene. The retail's actor is built of its place, its
    /// tilt, its heading, its roll and its size, in that order, so the tilt comes before the heading and the roll
    /// comes last of the three. Godot's own order for that is the ZYX one. The size comes after the turn, for the
    /// retail's actor is scaled by its size once it is turned.
    /// </summary>
    /// <param name="actor">The actor the character is drawn in.</param>
    /// <param name="angles">The tilt, the heading and the roll, in degrees.</param>
    public void Facing(string actor, Vector3 angles)
    {
        var size = SizeOf(actor);
        var pos = PositionOf(actor);
        SetActorPose(actor, pos, angles, size);
        Replace(actor, pos, angles, size, _portableField.ActorVisible(actor));
    }

    /// <summary>
    /// Scales the character or the unit a script object holds its model for to the size the script gives it. The
    /// retail keeps the size of a character and the size of a unit in different fields of their own, but draws them
    /// alike: the size of each multiplies the model of it, after the turn it has.
    /// </summary>
    /// <param name="script">The object the script keeps.</param>
    /// <param name="x">The size of it along x.</param>
    /// <param name="y">The size of it along y.</param>
    /// <param name="z">The size of it along z.</param>
    private void Scale(object? script, float x, float y, float z)
    {
        string actor = ActorOf(script);
        if (actor.Length == 0 || FaceRig(actor) != null) return;
        Resize(actor, new Vector3(x, y, z));
    }

    /// <summary>Scales a character or a unit of the scene to the size the script gives it.</summary>
    /// <param name="actor">The actor the character is drawn in.</param>
    /// <param name="size">The size of the character on each axis.</param>
    public void Resize(string actor, Vector3 size)
    {
        if (!_portableField.HasActor(actor)) return;
        var angles = Angles(actor);
        Replace(actor, PositionOf(actor), angles, size, _portableField.ActorVisible(actor));
        Facing(actor, angles);
    }

    /// <summary>
    /// Where an actor stands, as the script placed it: for a unit held on a joint that is its place in the joint's
    /// space, not where it is drawn.
    /// </summary>
    /// <param name="actor">The actor the character is drawn in.</param>
    private Vector3 PositionOf(string actor)
    {
        foreach (var character in _characters)
            if (character.Actor == actor) return character.Position;
        return _portableField.ActorPosition(actor);
    }

    /// <summary>The tilt, the heading and the roll an actor is turned by, as the script gave them.</summary>
    /// <param name="actor">The actor the character is drawn in.</param>
    private Vector3 Angles(string actor)
    {
        foreach (var character in _characters)
            if (character.Actor == actor) return character.Rotation;
        return Vector3.Zero;
    }

    /// <summary>The size an actor is drawn at, as the script gave it.</summary>
    /// <param name="actor">The actor the character is drawn in.</param>
    private Vector3 SizeOf(string actor)
    {
        foreach (var character in _characters)
            if (character.Actor == actor) return character.Scale;
        return Vector3.One;
    }

    /// <summary>Shows or hides a character of the scene by the actor it is drawn in.</summary>
    /// <param name="actor">The actor the character is drawn in.</param>
    /// <param name="visible">Whether the character is shown.</param>
    public void Show(string actor, bool visible)
    {
        if (!_portableField.HasActor(actor)) return;
        _portableField.SetActorVisible(actor, visible);
        Replace(actor, PositionOf(actor), Angles(actor), SizeOf(actor), visible);
    }

    /// <summary>Shows or hides the character the script keeps.</summary>
    /// <param name="character">The character the script keeps.</param>
    /// <param name="visible">Whether the character is shown.</param>
    private void Show(object? character, bool visible)
    {
        string actor = ActorOf(character);
        if (actor.Length == 0) return;
        _portableField.SetActorVisible(actor, visible);
        Replace(actor, PositionOf(actor), Angles(actor), SizeOf(actor), visible);
    }

    /// <summary>
    /// Shows a group of a character's model, or hides it. The retail draws a model in groups, and the script names the
    /// group it wants shown or hidden: the front hair of a character, or the ornament that stands in its place.
    /// </summary>
    /// <param name="character">The character the script keeps.</param>
    /// <param name="group">The group of the retail's model, counted from the model's own first group.</param>
    /// <param name="visible">Whether the group is shown.</param>
    private void Part(object? character, int group, bool visible)
    {
        string actor = ActorOf(character);
        if (actor.Length == 0) return;
        int index = _characters.FindIndex(entry => entry.Actor == actor);
        if (index < 0) return;
        if (!_modelGroups.TryGetValue(_characters[index].Model, out var groups)) return;
        if (!groups.TryGetValue(group, out int[]? surfaces)) return;
        var hidden = _characters[index].Hidden.ToHashSet();
        if (visible) hidden.Remove(group); else hidden.Add(group);
        _characters[index] = _characters[index] with { Hidden = hidden.Order().ToArray() };
        foreach (int surface in surfaces) _portableField.SetActorSurfaceVisible(actor, surface, visible);
    }

    /// <summary>Writes what a character of the scene is drawn with back into the stage's own list of them.</summary>
    private void Replace(string actor, Vector3 position, Vector3 rotation, Vector3 scale, bool visible)
    {
        for (int index = 0; index < _characters.Count; index++)
        {
            if (_characters[index].Actor != actor) continue;
            _characters[index] = _characters[index] with { Position = position, Rotation = rotation, Scale = scale, Visible = visible };
            return;
        }
    }

    /// <summary>
    /// <summary>
    /// Writes a character's own words back into the stage's own list of them.
    /// </summary>
    /// <param name="character">The character the script keeps.</param>
    /// <param name="words">The words the character is given.</param>
    private void Words(object? character, Func<Character, Character> words)
    {
        string actor = ActorOf(character);
        if (actor.Length == 0) return;
        for (int index = 0; index < _characters.Count; index++)
        {
            if (_characters[index].Actor != actor) continue;
            _characters[index] = words(_characters[index]);
            return;
        }
    }

    /// <summary>
    /// Gives the character the filter the retail draws it with, and draws it that way.
    /// </summary>
    /// <param name="actor">The actor the character is drawn in.</param>
    /// <param name="filter">The retail's own filter: its Gunosys one or its Stealth one, or none at all.</param>
    private void SetFilter(string actor, int filter)
    {
        int index = _characters.FindIndex(entry => entry.Actor == actor);
        if (index < 0) return;
        _characters[index] = _characters[index] with { Filter = filter };
        DrawFilter(actor, _characters[index]);
    }

    /// <summary>
    /// Gives the character the four numbers its filter is drawn by, and draws it with them.
    /// </summary>
    /// <param name="actor">The actor the character is drawn in.</param>
    /// <param name="numbers">The numbers the script gives.</param>
    private void SetFilterParams(string actor, float[] numbers)
    {
        int index = _characters.FindIndex(entry => entry.Actor == actor);
        if (index < 0) return;
        _characters[index] = _characters[index] with
        {
            FilterParams = new Vector4(
                numbers.Length > 0 ? numbers[0] : 0f, numbers.Length > 1 ? numbers[1] : 0f,
                numbers.Length > 2 ? numbers[2] : 0f, numbers.Length > 3 ? numbers[3] : 0f)
        };
        DrawFilter(actor, _characters[index]);
    }

    /// <summary>
    /// Clears the bit 0x800 of the flags the character holds, which the retail's own filter clears when it is given.
    /// </summary>
    /// <param name="character">The character the script keeps.</param>
    private void ClearFilterFlag(object? character)
    {
        if (character != null && _flags.TryGetValue(character, out int flags)) _flags[character] = flags & ~0x800;
    }

    /// <summary>
    /// Draws a character with the filter the retail draws it with. The retail's model draws each of its materials by
    /// the transparency the script gave the character (nmlPacketAddBlockMaterial multiplies the material's own alpha
    /// by it), so a character the script gave a transparency of 0.24 is drawn a quarter as strong as it would be, and
    /// one the script gave no filter to is drawn whole.
    /// </summary>
    /// <param name="actor">The actor the character is drawn in.</param>
    /// <param name="character">The character the script keeps.</param>
    private void SetActorShadow(object? target, bool enabled)
    {
        string actor = ActorOf(target);
        if (actor.Length == 0) return;
        if (enabled) _shadowActors.Add(actor);
        else _shadowActors.Remove(actor);
        if (_portableField != null && _portableField.HasActor(actor))
        {
            var pos = _portableField.ActorPosition(actor);
            _portableField.SetActorShadow(actor, new Vector3(pos.X, pos.Y + 0.02f, pos.Z), enabled && _portableField.ActorVisible(actor));
        }
    }

    private void DrawFilter(string actor, Character character)
    {
        float alpha = character.Filter == 0 ? 1f : Math.Clamp(character.FilterParams.X, 0f, 1f);
        _portableField.SetActorColour(actor, new Vector4(1f, 1f, 1f, alpha));
        // The face of a character is a model of its own, and the retail draws it with the same filter.
        if (_faces.TryGetValue(actor, out var face)) _portableField.SetActorColour(face.Actor, new Vector4(1f, 1f, 1f, alpha));
    }

    /// <summary>
    /// Sets the render level a character of the scene is drawn with, as the retail keeps it in the actor it draws.
    /// </summary>
    /// <param name="character">The character the script keeps.</param>
    /// <param name="level">The retail's own word of shading flags.</param>
    private void Level(object? character, int level)
    {
        string actor = ActorOf(character);
        if (actor.Length == 0) return;
        for (int index = 0; index < _characters.Count; index++)
        {
            if (_characters[index].Actor != actor) continue;
            _characters[index] = _characters[index] with { RenderLevel = level };
            break;
        }
    }

    /// <summary>Sets the motion a character of the scene plays.</summary>
    /// <param name="character">The character the script keeps.</param>
    /// <param name="motion">The motion it plays.</param>
    private void Play(object? character, Motion motion)
    {
        string actor = ActorOf(character);
        if (actor.Length == 0) return;
        // A face plays its own motions on its own rig; it is not a character of the scene.
        if (FaceRig(actor) is { } face)
        {
            if (_motions == null || motion.Id == int.MinValue) return;
            // A motion of the face's own pack 0 is a lip motion of the scene's FLS pack, which the disc lacks: the face
            // speaks for the frames it would play.
            if (((motion.Id >> 8) & 0xff) == 0)
            {
                foreach (var speaker in _faces.Values)
                    if (speaker.Actor == actor)
                        speaker.Speaking = motion.End > motion.Start ? _tick + (long)((motion.End - motion.Start) / Math.Max(motion.Speed, 0.01f)) : -1;
                return;
            }
            int faceEntry = (motion.Id - 1) & 0xff;
            if (faceEntry >= _motions.Count || _motions.Motions[faceEntry] is not { } faceCurve) return;
            if (!RetailJoint.SkeletonMatches(faceCurve.Name, face.Skeleton)) return;
            face.Play(faceCurve, motion.Start, motion.End, motion.Speed, motion.Loop);
            SyncRig(actor, face);
            return;
        }
        for (int index = 0; index < _characters.Count; index++)
        {
            if (_characters[index].Actor != actor) continue;
            _characters[index] = _characters[index] with { Playing = motion };
            break;
        }
        // The character's rig plays the motion: the motion the script names, the frames of it that play and how fast.
        if (!_rigs.TryGetValue(actor, out var rig) || _motions == null) return;
        // 0x80000000 stops the current motion and returns the rig to its rest pose.
        if (motion.Id == int.MinValue)
        {
            rig.Stop();
            SyncRig(actor, rig);
            return;
        }
        // Pack 0 motions (low IDs 1..N) are base/facial layer motions (e.g. eye blink / lip-sync on layers 8..9),
        // not part of the scene's .fpk pack; ignore them rather than stopping the active full-body scene animation.
        if (((motion.Id >> 8) & 0xff) == 0) return;
        // A motion names a pack by its high bits and a motion in it by its low ones, counted from one.
        int entry = (motion.Id - 1) & 0xff;
        if (entry < 0 || entry >= _motions.Count) return;
        var curve = _motions.Motions[entry];
        if (curve == null) return;
        // A motion moves one skeleton: match exact name or numeric/_H variant (e.g. SHION -> SHION_3 / SHION_H), or any
        // skeleton with no more joints than the motion moves, joint by joint, as the battle plays it: SCE01002's
        // faceless workers (VEC_M1, VEC_M2, VEC_W1) all play VEC_M's motion 272, seated at their consoles (997 s), and
        // SCE01003's Togashi and VEC_M1 (74-joint bodies) play VEC_M's 93-joint motion 0x102, seated as the longplay
        // shows them at 1826-1830 s.
        if (!RetailJoint.SkeletonMatches(curve.Name, rig.Skeleton) && curve.Joints.Count < rig.Body) return;
        rig.Play(curve, motion.Start, motion.End, motion.Speed, motion.Loop);
        SyncRig(actor, rig);
    }

    /// <summary>The number a field of an object the script holds holds; zero when it has no such field.</summary>
    private static float Number(object? target, string name) => SceneScript.Number(target, name);

    /// <summary>Creates or retrieves one of the studio's cameras (<c>Camera.create(id)</c>, 0x2fb790).</summary>
    private void CreateCamera(SceneScript scene, NativeCall call)
    {
        int id = call.Ints[0];
        if (!_cameras.TryGetValue(id, out var studio))
        {
            studio = new StudioCamera(id);
            _cameras[id] = studio;
        }
        var scriptObject = new ScriptObject(scene.Named("xeno/Camera"));
        _cameraScripts[scriptObject] = studio;
        call.Reference = scriptObject;
    }

    private StudioCamera ResolveCamera(object? script) =>
        script != null && _cameraScripts.TryGetValue(script, out var studio) ? studio : _activeCamera;

    /// <summary>Makes a studio camera the active camera the scene is drawn with (<c>Camera.change</c>, 0x2fb598).</summary>
    private void ChangeCamera(object? script)
    {
        _activeCamera = ResolveCamera(script);
        ApplyCamera();
    }

    /// <summary>Sets a camera's mode and optional follow target (<c>Camera.start</c>, 0x2fbea0).</summary>
    private void StartCamera(object? script, int mode, object? target)
    {
        var studio = ResolveCamera(script);
        studio.Mode = mode;
        if (mode == 3) studio.Target = target;
    }

    /// <summary>Places the camera where the script puts it; a move along a spline ends here.</summary>
    private void Camera(object? script, float x, float y, float z)
    {
        var studio = ResolveCamera(script);
        studio.TransMove = null;
        studio.Position = new(x, y, z);
        if (ReferenceEquals(studio, _activeCamera)) ApplyCamera();
    }

    /// <summary>Turns the camera the way the script turns it; a move along a spline ends here.</summary>
    private void Turn(object? script, float x, float y, float z)
    {
        var studio = ResolveCamera(script);
        studio.RotateMove = null;
        studio.ViewMove = null;
        studio.HasView = false;
        studio.Rotation = new(x, y, z);
        if (ReferenceEquals(studio, _activeCamera)) ApplyCamera();
    }

    /// <summary>
    /// A move of the camera along the points a script gives it: each point is the time the camera is there and the
    /// three values it holds there.
    /// </summary>
    /// <param name="points">The points of the move: the time and the three values of each.</param>
    /// <param name="start">The tick of the script's clock the move begins at.</param>
    /// <param name="end">The tick the move ends at; -1 when it never ends.</param>
    private static CameraMove? Spline(float[]? points, long start)
    {
        if (points == null || points.Length < 4) return null;
        return new CameraMove(points, start);
    }

    /// <summary>
    /// Carries the camera along the moves the script gave it, as the script's clock passes the points of them.
    /// </summary>
    /// <param name="tick">The script's clock, in ticks.</param>
    public void Advance(long tick)
    {
        _tick = tick;
        foreach (var studio in _cameras.Values)
        {
            if (studio.TransMove != null) studio.Position = studio.TransMove.At(tick);
            if (studio.RotateMove != null) studio.Rotation = studio.RotateMove.At(tick);
            if (studio.ViewMove != null) studio.View = studio.ViewMove.At(tick);
            if (studio.FovMove != null) studio.Field = studio.FovMove.At(tick).X;
        }
        SamplePlayCamera(advance: true);
        ApplyCamera();
        AdvanceSplines();
        AttachEffects();
        // The characters' motions run on the script's own clock: one tick is one frame of the retail's motion time.
        foreach (var (actor, rig) in _rigs)
            if (!MotionPaused(actor)) { rig.Advance(); SyncRig(actor, rig); }
        // A face's motion runs with its character's.
        foreach (var (actor, face) in _faces)
            if (!MotionPaused(actor)) face.Rig.Advance();
        // The characters look at what their scripts tell them to look at.
        Look();
        Speak();
        FadeHighlights();
        foreach (var screen in _screens.Values) AdvanceScreen(screen);
        // The screen's effects are carried on with the script that asks for them.
        if (Defocus != null && _overlay != null) Defocus.Present(_overlay);
        Defocus?.Present(_portableField);
        AdvanceFade();
    }

    /// <summary>
    /// The voice a script starts (<c>Sound.streamPlay</c>): its loudness on each tick, which a speaking face's jaw follows.
    /// </summary>
    private void Voice(int id, int rate)
    {
        _voiceLoudness = [];
        if (_catalog?.DecodeDiscVoice(id, rate) is not { } voice || voice.SampleRate <= 0 || voice.Channels <= 0) return;
        int frame = voice.Channels * 2, perTick = Math.Max(1, voice.SampleRate / 30), frames = voice.Pcm.Length / frame;
        var loudness = new float[(frames + perTick - 1) / perTick];
        for (int tick = 0; tick < loudness.Length; tick++)
        {
            double sum = 0; int count = 0;
            for (int sample = tick * perTick; sample < Math.Min(frames, (tick + 1) * perTick); sample++, count++)
            {
                int left = BitConverter.ToInt16(voice.Pcm, sample * frame);
                sum += (double)left * left;
            }
            loudness[tick] = count > 0 ? (float)Math.Sqrt(sum / count) : 0f;
        }
        _voiceLoudness = loudness;
        _voiceTick = _tick;
    }

    /// <summary>
    /// Opens the jaw of each speaking face by the voice's loudness on this tick, and closes the rest.
    /// </summary>
    private void Speak()
    {
        foreach (var face in _faces.Values)
        {
            var rig = face.Rig;
            if (rig.Bones <= FaceLowerTeeth || rig.Parent(FaceLowerTeeth) != FaceJaw) continue;
            long at = _tick - _voiceTick;
            float open = _tick < face.Speaking && at >= 0 && at < _voiceLoudness.Length ? Math.Clamp(_voiceLoudness[at] / JawLoudness, 0f, 1f) * JawOpen : 0f;
            rig.Turn(FaceJaw, RetailJoint.JointBasis.RotationX(open), rig.WorldPose(FaceJaw).Origin);
            SyncRig(face.Actor, rig);
        }
    }

    /// <summary>
    /// Draws the scene's message window box, the retail's translucent slate the scene's letters sit on. The retail's
    /// scene window is 480 by 86 and stands sixteen pixels right and below the place the script gave it, or at the top
    /// of the screen when the script names none (the opening's scripts name none). The letters are drawn over it by the
    /// game's own subtitle; this is only the box. An empty message closes it.
    /// </summary>
    /// <param name="message">The window's current text; empty closes the box.</param>
    /// <param name="windowX">Where the script placed the window, in retail pixels; 0 when it named none.</param>
    /// <param name="windowY">Where the script placed the window, in retail pixels; 0 when it named none.</param>
    public void ShowWindowBox(string message, int windowX, int windowY)
    {
        if (_portableField == null) return;
        if (message.Length == 0)
        {
            if (_sceneWindowOpen)
            {
                _portableField.CloseDialogue(SceneWindowChannel);
                _sceneWindowOpen = false;
            }
            return;
        }
        // The box wraps the letters exactly where MessageLayout puts them: its origin is sixteen pixels right of the
        // script's place (or the screen's left when the script names none) and at the script's row (or the bottom of
        // the screen when it names none), the first line four pixels below the box's top. 480 by 86.
        float x = windowX + MessageLayout.OffsetX;
        float y = windowY > 0 ? windowY : MessageLayout.ScreenHeight - MessageLayout.DefaultHeight - MessageLayout.OffsetY;
        var pos = new Vector2(x, y) / 2f;
        var size = new Vector2(MessageLayout.DefaultWidth, MessageLayout.DefaultHeight) / 2f;
        _portableField.SetDialogueBox(SceneWindowChannel, new PortableDialogueBox("", pos, size, ShowPortrait: false, Marker: null, Fill: SceneWindowFill, DisplayBlend: true));
        _sceneWindowOpen = true;
    }

    /// <summary>
    /// Gives each character and each face the share of its highlights the retail gives it for how large it draws on the
    /// screen (<see cref="HighlightNone"/>): a face, a small model of its own, loses its highlights at a few metres where
    /// the body it rides on keeps them. Fog fades them further, by as much as it covers the model's centre.
    /// </summary>
    private void FadeHighlights()
    {
        if (_portableField.GetCameraView() is not { } view) return;
        float lens = MathF.Tan(DegToRad(view.FovDegrees) / 2f);
        if (lens <= 0f) return;
        foreach (var character in _characters)
        {
            var at = _portableField.ActorPosition(character.Actor);
            float size = MathF.Max(character.Scale.X, MathF.Max(character.Scale.Y, character.Scale.Z));
            Highlight(character.Actor, character.Model, character.Model, at, size);
            if (_faces.TryGetValue(character.Actor, out var face)) Highlight(face.Actor, face.Model, character.Model, at, size);
        }

        // A face fades by its body's radius (nmlModelCalcSpecularClip: a model whose name holds "_face" takes the radius
        // of the model drawn before it, its body), about its own centre.
        void Highlight(string actor, string model, string radiusModel, Vector3 at, float size)
        {
            if (!_modelBounds.TryGetValue(model, out var bounds) || !_modelBounds.TryGetValue(radiusModel, out var sized) || sized.W <= 0f) return;
            bounds.W = sized.W;
            // The sphere's centre is in the model's own space, which for a face is its character's.
            var centre = at + new Vector3(bounds.X, bounds.Y, bounds.Z) * size;
            // The view's forward axis is its basis Z, which points behind the camera.
            float depth = -Vector3.Dot(centre - view.Position, view.Forward);
            float share = depth <= view.Near ? 1f
                : Math.Clamp((HighlightScale * HighlightNone * bounds.W * size / (depth * lens) - HighlightNone) / (HighlightFull - HighlightNone), 0f, 1f);
            // In fog the highlights fade with the share of the model the fog leaves (nmlModelEntry: the strength is
            // multiplied by the GS fog value at the model's centre, F/255).
            if (_fog is { } fog) share *= 1f - fog.Density(MathF.Max(depth, view.Near));
            if (_highlights.TryGetValue(actor, out float given) && MathF.Abs(given - share) < 1e-3f) return;
            if (_portableField.SetActorSpecular(actor, share)) _highlights[actor] = share;
        }
    }

    /// <summary>
    /// Carries a screen unit on by one update: the first update after its source is set opens its small movie and plays
    /// the frames it skips, and draws the last on the screen's quad; from then on each frame holds as many updates as its
    /// step says, and at the movie's end it starts over when the step is negative and holds its last frame otherwise.
    /// </summary>
    private void AdvanceScreen(Screen screen)
    {
        if (screen.Failed) return;
        if (screen.Actor.Length > 0) _portableField.SetActorVisible(screen.Actor, ScreenDrawn(screen));
        if (screen.Held) return;
        if (screen.Movie == null)
        {
            if (screen.Source / 10000 != 2 || screen.Area.Z <= 0f || screen.Area.W <= 0f) return;
            if (_catalog?.ScreenMovie(screen.Source % 10000) is not { } data) { screen.Failed = true; return; }
            screen.Data = data;
            screen.Movie = new Ps2IpuMovie(data);
            MoviePicture? first = null;
            for (int frame = 0; frame <= Math.Max(0, screen.Skip); frame++)
                if (screen.Movie.TryReadPicture(out var picture) && picture is { } read) first = read;
            if (first is not { } shown || !ShowScreen(screen, ScreenPicture(shown))) screen.Failed = true;
            return;
        }
        if (++screen.Wait < Math.Max(1, Math.Abs(screen.Step))) return;
        screen.Wait = 0;
        if (!screen.Movie.TryReadPicture(out var next) || next is not { } decoded)
        {
            if (screen.Step >= 0) { screen.Held = true; return; }
            screen.Movie = new Ps2IpuMovie(screen.Data!);
            if (!screen.Movie.TryReadPicture(out next) || next is not { } again) { screen.Held = true; return; }
            decoded = again;
        }
        _portableField.UpdateTexture(screen.Texture, ScreenPicture(decoded));
    }

    /// <summary>
    /// Whether the retail draws a screen's quad this frame: it projects the four corners and leaves the whole quad out
    /// when one falls behind the camera or off the GS's drawing space, 2048 pixels each way from the frame's centre (the
    /// screen beside SCE01002's camera in Allen's shot is not drawn).
    /// </summary>
    private bool ScreenDrawn(Screen screen)
    {
        if (_portableField.GetCameraView() is not { } view) return true;
        var pose = PoseMatrix(PositionOf(screen.Unit), Angles(screen.Unit), SizeOf(screen.Unit));
        float focal = 224f / MathF.Tan(DegToRad(view.FovDegrees) / 2f);
        foreach (var corner in screen.Corners)
        {
            var offset = Vector3.Transform(corner, pose) - view.Position;
            // The view's forward axis is its basis Z, which points behind the camera.
            float depth = -Vector3.Dot(offset, view.Forward);
            if (depth <= view.Near) return false;
            // The frame's pixels are 7/6 as tall as they are wide: 512 across stand for the 4:3 screen's width.
            float across = Vector3.Dot(offset, view.Right) / depth * focal * 512f / (448f * 4f / 3f);
            float down = Vector3.Dot(offset, view.Up) / depth * focal;
            if (MathF.Abs(across) >= 2048f || MathF.Abs(down) >= 2048f) return false;
        }
        return true;
    }

    /// <summary>A movie's picture as the engine draws it: the decoder's colours, opaque.</summary>
    private static RasterImage ScreenPicture(MoviePicture picture)
    {
        var pixels = new byte[picture.Width * picture.Height * 4];
        for (int i = 0, o = 0; o < pixels.Length; i += 3, o += 4)
        {
            pixels[o] = picture.Rgb[i]; pixels[o + 1] = picture.Rgb[i + 1]; pixels[o + 2] = picture.Rgb[i + 2]; pixels[o + 3] = 255;
        }
        return new RasterImage(picture.Width, picture.Height, RasterFormat.Rgba8, pixels);
    }

    /// <summary>
    /// Draws a screen's quad, hung on its unit: the corners stand at the slot 0 area's left and right, top and bottom, at
    /// the slot 3 depths, in the unit's own space, and show the whole picture through the slot 2 alpha.
    /// </summary>
    private bool ShowScreen(Screen screen, RasterImage picture)
    {
        float left = screen.Area.X - screen.Area.Z / 2f, top = screen.Area.Y + screen.Area.W / 2f;
        float right = left + screen.Area.Z, bottom = top - screen.Area.W;
        var corners = new[]
        {
            new Vector3(left, top, screen.TopDepth), new Vector3(right, top, screen.TopDepth),
            new Vector3(left, bottom, screen.BottomDepth), new Vector3(right, bottom, screen.BottomDepth),
        };
        screen.Corners = corners;
        var texels = new[] { new Vector2(0f, 0f), new Vector2(1f, 0f), new Vector2(0f, 1f), new Vector2(1f, 1f) };
        int[] order = { 0, 1, 2, 2, 1, 3 };
        var colour = new Vector4(1f, 1f, 1f, screen.Alpha / 128f);
        screen.Texture = $"screen/{screen.Unit}";
        screen.Actor = $"{screen.Unit}/screen";
        _textures[screen.Texture] = picture;
        var model = new PortableModel
        {
            Surfaces = new[]
            {
                new PortableSurface
                {
                    TextureName = screen.Texture,
                    Blend = "mix",
                    Unlit = true,
                    Cull = "none",
                    Mipmapped = false,
                    Fogged = false,
                    Positions = order.Select(corner => corners[corner]).ToArray(),
                    Normals = order.Select(_ => Vector3.UnitZ).ToArray(),
                    Uvs = order.Select(corner => texels[corner]).ToArray(),
                    FloatColours = order.Select(_ => colour).ToArray(),
                },
            },
        };
        if (!_portableField.LoadModels(new[] { model }, _textures)) return false;
        if (!_portableField.AddActor(screen.Actor, _portableField.LoadedModels - 1, Vector3.Zero)) return false;
        return _portableField.ParentActor(screen.Actor, screen.Unit);
    }

    private void SetArgument(object? script, int offset, int value, int width)
    {
        if (script == null) return;
        if (!_args.TryGetValue(script, out var block)) _args[script] = block = new byte[128];
        for (int i = 0; i < width; i++)
        {
            int at = offset + i;
            if (at >= 0 && at < block.Length) block[at] = (byte)(value >> (i * 8));
        }
    }

    private int GetArgument(object? script, int offset, int width)
    {
        if (script == null || !_args.TryGetValue(script, out var block)) return 0;
        int value = 0;
        for (int i = 0; i < width; i++)
        {
            int at = offset + i;
            if (at >= 0 && at < block.Length) value |= block[at] << (i * 8);
        }
        return width == 2 ? (short)value : value;
    }

    private void SetArguments(object? script, int[] words)
    {
        for (int word = 0; word < words.Length; word++) SetArgument(script, 56 + word * 4, words[word], 4);
    }

    private static void SetVertex(NativeCall call)
    {
        if (call.This is not StageSpline spline) return;
        // The script gives the whole of its spline at once: an array of (time, x, y, z) records and three numbers
        // after it. The spline runs to its last record whatever the last number says: SCE010B00's soldiers grow from
        // nothing along (1, 0, 0, 0) ... (90, 1, 1, 1) under a last number of 60, and stand whole in the longplay.
        if (call.References[0] is not float[] points || points.Length < 4) return;
        spline.Points = (float[])points.Clone();

    }

    private void StepActor(object? script, int steps, float speed, float turn, bool relative)
    {
        string actor = ActorOf(script);
        if (actor.Length == 0 || steps == 0 || !_portableField.HasActor(actor)) return;
        var angles = Angles(actor);
        float angle = DegToRad(angles.Y + (relative ? turn : 0f));
        var nextPos = PositionOf(actor) + new Vector3(MathF.Sin(angle), 0f, MathF.Cos(angle)) * (steps * speed);
        SetActorPose(actor, nextPos, angles, SizeOf(actor));
        Replace(actor, nextPos, angles, SizeOf(actor), _portableField.ActorVisible(actor));
        Facing(actor, new Vector3(angles.X, angles.Y + (relative ? 0f : turn), angles.Z));
    }

    private void RotateAxis(object? script, int axis, float degrees, bool relative)
    {
        string actor = ActorOf(script);
        if (actor.Length == 0 || !_portableField.HasActor(actor)) return;
        var angles = Angles(actor);
        angles[axis] = relative ? angles[axis] + degrees : degrees;
        Facing(actor, angles);
    }

    private void ScaleAxis(object? script, int axis, float value, bool relative)
    {
        string actor = ActorOf(script);
        if (actor.Length == 0 || !_portableField.HasActor(actor)) return;
        var size = SizeOf(actor);
        size[axis] = relative ? size[axis] + value : value;
        Resize(actor, size);
    }

    private void StartSpline(object? script, SplineTarget target, object? splineObj, int frames, bool loop)
    {
        // The number after the spline is its kind (16 a move, 56 a turn, 7 a scale on the disc), not its length: the
        // spline's own points say how long it runs.
        if (script == null || splineObj is not StageSpline spline || spline.Points.Length < 4) return;
        _splines.RemoveAll(track => ReferenceEquals(track.Script, script) && track.Target == target);
        _splines.Add(new ActorSpline(script, target, spline, loop));
    }

    private void AdvanceSplines()
    {
        for (int i = _splines.Count - 1; i >= 0; i--)
        {
            var track = _splines[i];
            track.Elapsed++;
            var move = new CameraMove(track.Spline.Points, 0);
            Vector3 value = move.At(track.Elapsed);
            string actor = ActorOf(track.Script);
            if (actor.Length > 0 && _portableField.HasActor(actor))
            {
                switch (track.Target)
                {
                    case SplineTarget.Position:
                        SetActorPose(actor, value, Angles(actor), SizeOf(actor));
                        Replace(actor, value, Angles(actor), SizeOf(actor), _portableField.ActorVisible(actor));
                        break;
                    case SplineTarget.Rotation:
                        Facing(actor, value);
                        break;
                    case SplineTarget.Scale:
                        Resize(actor, value);
                        break;
                }
            }
            if (track.Elapsed >= track.Spline.Last)
            {
                if (track.Loop) track.Elapsed = 0;
                else _splines.RemoveAt(i);
            }
        }
    }

    private void FacePoint(object? script, Vector3 point)
    {
        string actor = ActorOf(script);
        if (actor.Length == 0 || !_portableField.HasActor(actor)) return;
        var dir = point - _portableField.ActorPosition(actor);
        if (dir.X * dir.X + dir.Z * dir.Z < 1e-6f) return;
        var angles = Angles(actor);
        Facing(actor, new Vector3(angles.X, RadToDeg(MathF.Atan2(dir.X, dir.Z)), angles.Z));
    }

    private void FaceTarget(object? script, object? target, Vector3 offset)
    {
        string targetActor = ActorOf(target);
        if (targetActor.Length == 0 || !_portableField.HasActor(targetActor)) return;
        FacePoint(script, _portableField.ActorPosition(targetActor) + offset);
    }

    private void FollowTarget(object? script, object? target, Vector3 offset)
    {
        string actor = ActorOf(script), targetActor = ActorOf(target);
        if (actor.Length == 0 || targetActor.Length == 0) return;
        if (!_portableField.HasActor(actor) || !_portableField.HasActor(targetActor)) return;
        var pos = _portableField.ActorPosition(targetActor) + offset;
        SetActorPose(actor, pos, Angles(actor), SizeOf(actor));
        Replace(actor, pos, Angles(actor), SizeOf(actor), _portableField.ActorVisible(actor));
    }

    /// <summary>Whether a character of the scene holds its motion still (<c>Chr.setMotNoUpdate(1)</c>).</summary>
    public bool MotionPaused(string actor)
    {
        foreach (var (script, paused) in _motNoUpdate)
            if (paused && ActorOf(script) == actor) return true;
        return false;
    }

    private void AttachEffects()
    {
        foreach (var effect in _effects.Values)
        {
            if (effect.Caster == null || (effect.Flags & EffectNoAttach) != 0) continue;
            string actor = ActorOf(effect.Caster);
            if (actor.Length == 0 || !_portableField.HasActor(actor)) continue;
            effect.Position = _portableField.ActorPosition(actor);
        }
    }

    private void LoadPlayCamera(object? resource)
    {
        _playCamera = null;
        if (resource == null || _catalog == null || _place == null || _place.Stage.Length == 0) return;
        if (!_resourceNames.TryGetValue(resource, out var name)) return;
        var bytes = _catalog.StageCamera(_place.Stage, name);
        if (bytes == null) return;
        _playCamera = new RetailMotion.CameraMotion(bytes);
        _playFrame = _playCamera.StartFrame;
        _playEnd = _playCamera.EndFrame;
        _playSpeed = 1f;
    }

    private void SamplePlayCamera(bool advance)
    {
        if (!_playRunning || _playCamera == null) return;
        var (pos, look, rollDeg, fovDeg) = _playCamera.Sample(_playFrame);
        _activeCamera.TransMove = null;
        _activeCamera.RotateMove = null;
        _activeCamera.ViewMove = null;
        _activeCamera.FovMove = null;
        _activeCamera.Position = pos;
        _activeCamera.View = look;
        _activeCamera.HasView = true;
        _activeCamera.Roll = rollDeg;
        _activeCamera.Field = fovDeg;
        if (!advance) ApplyCamera();
        else _playFrame = MathF.Min(_playFrame + _playSpeed, _playEnd);
    }

    private void SetFog(NativeCall call)
    {
        var fog = RetailFog.Of(call);
        _fog = fog.Shown ? fog : null;
        fog.Apply(_portableField, _stageMaps.TryGetValue(Map, out var map) ? map.Shade : 0.5f);
    }

    /// <summary>The scene's fog, while it has one.</summary>
    private RetailFog? _fog;

    private void SetStageVisible(int group, bool visible)
    {
        if (!_stageMaps.TryGetValue(Map, out var map)) return;
        if (group < 0) _portableField.SetActorVisible(map.Ground, visible);
        else if (map.Groups.TryGetValue(group, out var surfaces))
            foreach (int surface in surfaces) _portableField.SetActorSurfaceVisible(map.Ground, surface, visible);
    }

    /// <summary>
    /// The models of a map: its ground, and its sky, a unit of its own that the script's MAPUnit turns (the opening's
    /// act7_sky turns it by -60 degrees) while the ground stays where it lies.
    /// </summary>
    /// <param name="name">The map's name, as the retail names it ("MC_VOK23").</param>
    /// <param name="prefix">What the names of the map's textures are kept under, apart from another map's.</param>
    private (PortableModel Ground, PortableModel? Sky, Dictionary<int, int[]> Groups, float Shade) MapModels(string name, string prefix)
    {
        var map = _catalog!.Map(name);
        var groups = new Dictionary<int, List<int>>();
        var ground = new List<RetailModel.Surface>();
        var sky = new List<RetailModel.Surface>();
        foreach (var surface in map.Surfaces)
        {
            if (surface.TextureName.Length > 0 && !_textures.ContainsKey(prefix + surface.TextureName))
                _textures[prefix + surface.TextureName] = _loadRasterImage!($"map/{name}/{surface.TextureName}");
            if (surface.TextureName.StartsWith("sky", StringComparison.OrdinalIgnoreCase)) { sky.Add(surface); continue; }
            if (surface.Group != RetailModel.NoGroup)
            {
                if (!groups.TryGetValue(surface.Group, out var list)) groups[surface.Group] = list = [];
                list.Add(ground.Count);
            }
            ground.Add(surface);
        }
        float shade = RetailFog.Shade(ground, texture => _textures.GetValueOrDefault(prefix + texture));
        return (RetailModel.ToPortableModel(ground, prefix, culled: false, fogged: true, actor: false),
            sky.Count > 0 ? RetailModel.ToPortableModel(sky, prefix, culled: false, fogged: true, actor: false) : null,
            groups.ToDictionary(entry => entry.Key, entry => entry.Value.ToArray()), shade);
    }

    /// <summary>
    /// Draws another map in the scene's place, as <c>Runtime.setLocation</c>'s MapChange2 (0x246718) loads the map its
    /// number names: SCE01002 cuts between the control room (16, MC_VOK01) and the ruins Shion stands in (38,
    /// MC_VOK23). The characters stay as they stand; the map that was drawn stays loaded, hidden, for the next change.
    /// </summary>
    /// <param name="name">The map's name; an empty name, or one the installation does not hold, changes nothing.</param>
    public void ChangeMap(string name)
    {
        if (_catalog == null || name.Length == 0 || name == Map || !_catalog.HasAsset($"map/{name}")) return;
        if (!_stageMaps.ContainsKey(name))
        {
            var built = MapModels(name, $"map/{name}/");
            var models = built.Sky is { } skyModel ? new[] { built.Ground, skyModel } : new[] { built.Ground };
            if (!_portableField.LoadModels(models, _textures)) throw new InvalidOperationException($"The engine refused the map {name}.");
            int first = _portableField.LoadedModels - models.Length;
            string ground = $"map/{name}", sky = $"map/{name}/sky";
            if (!_portableField.AddActor(ground, first, Vector3.Zero)) throw new InvalidOperationException($"The engine refused the map {name}.");
            if (built.Sky != null && !_portableField.AddActor(sky, first + 1, Vector3.Zero)) throw new InvalidOperationException($"The engine refused the sky of {name}.");
            _stageMaps[name] = new StageMap(ground, built.Sky != null ? sky : null, built.Groups, built.Shade);
        }
        foreach (var (drawn, map) in _stageMaps)
        {
            _portableField.SetActorVisible(map.Ground, drawn == name);
            if (map.Sky != null) _portableField.SetActorVisible(map.Sky, drawn == name);
        }
        Map = name;
    }

    private void SetGlobalPointLightColour(int index, Vector3 colour)
    {
        var current = _pointLights.TryGetValue(index, out var entry) ? entry : (Vector3.One, Vector3.Zero);
        _pointLights[index] = (colour, current.Item2);
        ApplyPointLights();
    }

    private void SetGlobalPointLightPosition(int index, Vector3 position)
    {
        var current = _pointLights.TryGetValue(index, out var entry) ? entry : (Vector3.One, Vector3.Zero);
        _pointLights[index] = (current.Item1, position);
        ApplyPointLights();
    }

    private void ResetGlobalPointLights()
    {
        _pointLights.Clear();
        _onClearPointLights?.Invoke();
    }

    private void ApplyPointLights()
    {
        if (_onPointLight == null) return;
        foreach (var (index, entry) in _pointLights)
        {
            var tinted = new Vector3(entry.Colour.X * _stageColour.X, entry.Colour.Y * _stageColour.Y, entry.Colour.Z * _stageColour.Z);
            _onPointLight(index, entry.Position, tinted);
        }
    }

    private void StartFade(bool fadeOut, int frames, float r, float g, float b)
    {
        _fadeColour = new Vector3(Math.Clamp(r, 0f, 1f), Math.Clamp(g, 0f, 1f), Math.Clamp(b, 0f, 1f));
        _fadeFrom = _fadeAlpha;
        _fadeTo = fadeOut ? 1f : 0f;
        _fadeElapsed = 0;
        _fadeDuration = Math.Max(1, frames);
        if (frames <= 0) _fadeAlpha = _fadeTo;
        ApplyFade();
    }

    private void AdvanceFade()
    {
        if (_fadeDuration <= 0 || _fadeElapsed >= _fadeDuration) return;
        _fadeElapsed++;
        _fadeAlpha = _fadeFrom + (_fadeTo - _fadeFrom) * ((float)_fadeElapsed / _fadeDuration);
        ApplyFade();
    }

    private void ApplyFade()
    {
        if (_overlay == null) return;
        if (_fadeAlpha > 0.001f)
            _overlay.SetFade(new Rgba32((byte)Math.Clamp(_fadeColour.X * 255f, 0f, 255f), (byte)Math.Clamp(_fadeColour.Y * 255f, 0f, 255f), (byte)Math.Clamp(_fadeColour.Z * 255f, 0f, 255f), 255), _fadeAlpha);
        else
            _overlay.ClearFade();
    }

    /// <summary>The head of a character may turn this far to the side, as the retail's own look allows.</summary>
    private const float HeadSide = 85f * MathF.PI / 180f;

    /// <summary>The head of a character may turn this far up and down, as the retail's own look allows.</summary>
    private const float HeadUp = 60f * MathF.PI / 180f;

    /// <summary>The head turns this far to the side for every unit of the speed the script gives it.</summary>
    private const float HeadSideSpeed = 10f * MathF.PI / 180f;

    /// <summary>The head turns this far up and down for every unit of the speed the script gives it.</summary>
    private const float HeadUpSpeed = 5f * MathF.PI / 180f;

    /// <summary>The eyes turn this far for every unit of the speed the script gives them.</summary>
    private const float EyeTurnSpeed = 8f * MathF.PI / 180f;

    /// <summary>The eyes turn this far when the script names the angle of them itself.</summary>
    private const float EyeNamedSpeed = 0.3f * MathF.PI / 180f;

    /// <summary>The two eyes of a face cross a little, so that they meet on what the character looks at.</summary>
    private const float EyeCross = 0.04f;

    /// <summary>The head turns seven tenths of the way to what the character looks at; the eyes make up the rest.</summary>
    private const float HeadReach = 0.7f;

    /// <summary>
    /// Carries the look of every character of the scene: where it looks, and how its head and its eyes turn to it.
    /// The retail's own look controller turns the head seven tenths of the way to what the character looks at and lets
    /// the eyes make up the rest, and both turn at the speed the script gives them.
    /// </summary>
    private void Look()
    {
        // The characters that look at something turn their heads to it.
        foreach (var (script, gaze) in _gazes)
        {
            string actor = ActorOf(script);
            if (actor.Length == 0 || !_rigs.TryGetValue(actor, out var rig)) continue;
            if (rig.Head < 0) continue;
            // The head of the character, in its own space.
            var head = rig.WorldPose(rig.Head).Origin;
            // Where the character looks at, in the character's own space.
            var wanted = Vector2.Zero;
            if (Target(gaze) is { } point)
            {
                var world = _portableField.ActorWorldMatrix(actor);
                var to = Matrix4x4.Invert(world, out var inv) ? Vector3.Transform(point, inv) : point;
                var direction = to - head;
                wanted = new Vector2(
                    MathF.Atan2(direction.X, direction.Z),
                    MathF.Atan2(direction.Y, MathF.Sqrt(direction.X * direction.X + direction.Z * direction.Z)));
            }
            // The head turns no further than the retail's own look allows, and seven tenths of the way to its target.
            var reach = new Vector2(
                Math.Clamp(wanted.X, -HeadSide, HeadSide) * HeadReach,
                Math.Clamp(wanted.Y, -HeadUp, HeadUp) * HeadReach);
            gaze.Head = new Vector2(
                Move(gaze.Head.X, reach.X, gaze.LookSpeed * HeadSideSpeed),
                Move(gaze.Head.Y, reach.Y, gaze.LookSpeed * HeadUpSpeed));
            // The eyes look at the whole of the target, or at the angle the script names for them.
            var eyes = gaze.EyeMode == 14 ? new Vector2(gaze.Eyes.X, gaze.Eyes.Y) : wanted;
            float step = gaze.EyeSpeed * (gaze.EyeMode == 14 ? EyeNamedSpeed : EyeTurnSpeed);
            gaze.EyeTurn = new Vector2(
                Move(gaze.EyeTurn.X, eyes.X, step),
                Move(gaze.EyeTurn.Y, eyes.Y, step));
            rig.Turn(rig.Head, Turn(new Vector2(gaze.Head.X, gaze.Head.Y)), head);
            SyncRig(actor, rig);
        }
        // A held character rides the bone of its parent that the script named, in that bone's own space.
        foreach (var (child, bone) in _held)
        {
            string held = ActorOf(child), holder = _parents.TryGetValue(child, out var parent) ? ActorOf(parent) : "";
            if (held.Length == 0 || !_portableField.HasActor(held) || !_rigs.TryGetValue(holder, out var holderRig) || bone >= holderRig.Bones) continue;
            var place = holderRig.WorldPose(bone).ToColumnBasisMatrix4x4() * _portableField.ActorWorldMatrix(holder);
            _portableField.SetActorBasisTransform(held, place.Translation, place);
        }
        // A held unit stands where the script put it in the space of its holder's joint (the headset's 8 cm and its
        // turn under Allen's joint 48).
        foreach (var (child, number) in _heldUnits)
        {
            string held = ActorOf(child), holder = _parents.TryGetValue(child, out var parent) ? ActorOf(parent) : "";
            if (held.Length == 0 || !_portableField.HasActor(held) || !_rigs.TryGetValue(holder, out var holderRig)) continue;
            int joint = (number & 0x8000) != 0 ? holderRig.AccessoryJoint(number & 0x7fff) : number & 0x7fff;
            if (joint < 0 || CharacterOf(held) is not { } placed) continue;
            var place = PoseMatrix(placed.Position, placed.Rotation, placed.Scale)
                      * holderRig.JointPose(joint).ToColumnBasisMatrix4x4() * _portableField.ActorWorldMatrix(holder);
            _portableField.SetActorBasisTransform(held, place.Translation, place);
        }
        // The face of a character hangs on the head of the character and turns with it.
        foreach (var (actor, face) in _faces)
        {
            if (!_portableField.HasActor(actor) || !_portableField.HasActor(face.Actor)) continue;
            var world = _portableField.ActorWorldMatrix(actor);
            _portableField.SetActorBasisTransform(face.Actor, _portableField.ActorPosition(actor), world);
            _portableField.SetActorVisible(face.Actor, _portableField.ActorVisible(actor));
            var faceRig = face.Rig;
            if (faceRig.Face < 0 || !_rigs.TryGetValue(actor, out var rig) || rig.Head < 0) continue;
            // The face takes the head's own change, and keeps the face of its own.
            var change = rig.WorldPose(rig.Head) * rig.Rest(rig.Head).Inverse();
            faceRig.Put(faceRig.Face, change * faceRig.Rest(faceRig.Face));
            if (faceRig.Eyes.Count >= 2 && GazeOfActor(actor) is { } gaze)
            {
                // The eyes turn in the frame of the face, which the head has already turned.
                var frame = change.Basis;
                faceRig.Turn(faceRig.Eyes[0], Turn(new Vector2(gaze.EyeTurn.X, gaze.EyeTurn.Y), -EyeCross, frame), faceRig.WorldPose(faceRig.Eyes[0]).Origin);
                faceRig.Turn(faceRig.Eyes[1], Turn(new Vector2(gaze.EyeTurn.X, gaze.EyeTurn.Y), EyeCross, frame), faceRig.WorldPose(faceRig.Eyes[1]).Origin);
            }
            SyncRig(face.Actor, faceRig);
        }
    }

    /// <summary>The gaze of the character drawn in an actor, when it has one.</summary>
    /// <param name="actor">The actor the character is drawn in.</param>
    private Gaze? GazeOfActor(string actor)
    {
        foreach (var (script, gaze) in _gazes) if (ActorOf(script) == actor) return gaze;
        return null;
    }

    /// <summary>
    /// The place a character looks at, in the world's own space; nothing when it looks as it stands.
    /// </summary>
    /// <param name="gaze">The gaze of the character, as the script has it.</param>
    private Vector3? Target(Gaze gaze)
    {
        switch (gaze.Target)
        {
            case GazeTarget.Camera:
                return _portableField.CameraGlobalPosition;
            case GazeTarget.Point:
                return gaze.Point;
            case GazeTarget.Character:
            case GazeTarget.Unit:
            {
                string actor = ActorOf(gaze.Object);
                if (actor.Length == 0 || !_portableField.HasActor(actor)) return null;
                var world = _portableField.ActorWorldMatrix(actor);
                if (_rigs.TryGetValue(actor, out var rig) && rig.Head >= 0)
                    return Vector3.Transform(rig.WorldPose(rig.Head).Origin, world);
                return new Vector3(world.M41, world.M42, world.M43);
            }
            default:
                return null;
        }
    }

    /// <summary>The turn of a head: the turn to the side and the turn up and down, in the character's own space.</summary>
    /// <param name="angles">The turn to the side and the turn up and down, in radians.</param>
    /// <param name="side">The turn the eyes cross by.</param>
    /// <param name="frame">The frame the turn is given in, when it is not the character's own space.</param>
    private static RetailJoint.JointBasis Turn(Vector2 angles, float side = 0f, RetailJoint.JointBasis? frame = null)
    {
        var turn = RetailJoint.JointBasis.RotationY(angles.X + side) * RetailJoint.JointBasis.RotationX(-angles.Y);
        // A turn given in another frame is carried into the character's own space.
        return frame is { } own ? own.Inverse() * turn * own : turn;
    }

    /// <summary>
    /// Moves an angle towards another one by no more than a step, as the retail's own look controller does: an angle
    /// that is already near its target takes it at once.
    /// </summary>
    /// <param name="angle">The angle the character holds.</param>
    /// <param name="wanted">The angle the character looks for.</param>
    /// <param name="step">The most the angle moves in one tick.</param>
    private static float Move(float angle, float wanted, float step)
    {
        float difference = angle - wanted;
        if (MathF.Abs(difference) < step) return wanted;
        return difference > 0 ? angle - step : angle + step;
    }

    /// <summary>The field of view the camera sees the scene with.</summary>
    private void View(object? script, float degrees)
    {
        var studio = ResolveCamera(script);
        studio.Field = degrees;
        if (ReferenceEquals(studio, _activeCamera)) ApplyCamera();
    }

    /// <summary>The camera as the script has it: where it stands, which way it looks and how much it sees.</summary>
    private void ApplyCamera()
    {
        if (_portableField == null) return;
        var eye = _activeCamera.Position;
        if (_activeCamera.HasView && Vector3.DistanceSquared(_activeCamera.View, eye) > 1e-8f)
        {
            var up = Vector3.UnitY;
            if (MathF.Abs(_activeCamera.Roll) > 1e-4f)
            {
                var fwd = Vector3.Normalize(_activeCamera.View - eye);
                up = Vector3.Transform(up, Quaternion.CreateFromAxisAngle(fwd, DegToRad(_activeCamera.Roll)));
            }
            _portableField.SetCameraTransform(eye, _activeCamera.View, up);
        }
        else
        {
            var b = BuildEulerYxzBasis(
                DegToRad(_activeCamera.Rotation.X),
                DegToRad(_activeCamera.Rotation.Y),
                DegToRad(-(_activeCamera.Rotation.Z + _activeCamera.Roll)));
            _portableField.SetCameraTransform(eye, eye - b.Z, b.Y);
        }
        _portableField.SetCameraPerspective(_activeCamera.Field, _cameraNear, _cameraFar);
    }

    /// <summary>The colour of one light of the scene.</summary>
    private void LightColour(SceneScript scene, object? light, float r, float g, float b)
    {
        int id = Light(scene, light);
        if (id is < 0 or > 3) return;
        _lightColours[id] = new Vector4(r, g, b, 1f);
        ApplyLighting();
    }

    /// <summary>The direction of one light of the scene.</summary>
    private void LightDirection(SceneScript scene, object? light, float x, float y, float z)
    {
        int id = Light(scene, light);
        if (id is < 1 or > 3) return;
        _lightDirections[id] = new(x, y, z);
        ApplyLighting();
    }

    /// <summary>The light a light object holds: the ambient light, or one of the three that shine on the scene.</summary>
    private static int Light(SceneScript scene, object? light) => SceneScript.Field(light, "id") switch
    {
        int value => value,
        _ => 0,
    };

    /// <summary>The stage's colour tints the light the scene is lit by.</summary>
    private void StageColour(float r, float g, float b)
    {
        _stageColour = new Vector4(r, g, b, 1f);
        ApplyLighting();
    }

    /// <summary>Lights the scene as the script lights it.</summary>
    private void ApplyLighting()
    {
        if (_portableField == null) return;
        // The stage's ground is drawn in its own vertex colours, which the script's lights do not reach: lit by them,
        // SCE01002's control room went white under its cut lights (0.1 ambient, 0.75 key), where the longplay shows the
        // walls and floor as their colours alone. Only the stage's colour tints it, and no light the field left on.
        _portableField.SetAmbientLight(ToRgba32(_stageColour));
        for (int light = 1; light < 4; light++)
        {
            _portableField.PrepareDirectionalLight($"light{light}");
            _portableField.SetDirectionalLight($"light{light}", new Rgba32(0, 0, 0, 255), Vector3.UnitY);
        }
        if (!_lightColours.TryGetValue(0, out var ambient))
        {
            _portableField.SetVertexLight(new PortableVertexLight(new Vector3(77f / 255f, 77f / 255f, 89f / 255f), [], [], NormalStep: 0f, ShadeStep: 0f, Limit: 255f / 128f, ColourLimit: true));
            return;
        }
        var directions = new List<Vector3>();
        var colours = new List<Vector3>();
        for (int light = 1; light < 4; light++)
        {
            if (!_lightColours.TryGetValue(light, out var colour)) continue;
            directions.Add(_lightDirections.GetValueOrDefault(light, Vector3.UnitY));
            var tinted = Tint(colour);
            colours.Add(new Vector3(tinted.X, tinted.Y, tinted.Z));
        }
        // The actors are lit per vertex in the values the screen shows, as the retail's renderer lights them.
        var shade = Tint(ambient);
        _portableField.SetVertexLight(new PortableVertexLight(new Vector3(shade.X, shade.Y, shade.Z), directions, colours, NormalStep: 0f, ShadeStep: 0f, Limit: 255f / 128f, ColourLimit: true));
    }

    /// <summary>A light's colour as the stage's colour tints it.</summary>
    private Vector4 Tint(Vector4 colour) => new(colour.X * _stageColour.X, colour.Y * _stageColour.Y, colour.Z * _stageColour.Z, colour.W);

    // PS2 GS lighting is computed in display-referred (gamma) space; encode to sRGB bytes so Godot's linear
    // shader pass decodes back to the retail light intensity rather than darkening shadows by ~v^2.2.
    private static Rgba32 ToRgba32(Vector4 c) => new(
        ToSrgbByte(c.X),
        ToSrgbByte(c.Y),
        ToSrgbByte(c.Z),
        (byte)Math.Clamp(c.W * 255f, 0f, 255f));

    private static byte ToSrgbByte(float v) =>
        (byte)Math.Clamp(MathF.Pow(Math.Clamp(v, 0f, 1f), 1f / 2.2f) * 255f, 0f, 255f);

    private void SetActorPose(string actor, Vector3 position, Vector3 anglesDeg, Vector3 size)
    {
        var m = PoseMatrix(Vector3.Zero, anglesDeg, size);
        _portableField.SetActorBasisTransform(actor, position, m);
    }

    /// <summary>The place a character or unit stands at, its turn and its size, as one matrix.</summary>
    private static Matrix4x4 PoseMatrix(Vector3 position, Vector3 anglesDeg, Vector3 size)
    {
        var b = BuildScaleEulerZyxBasis(size, anglesDeg);
        return new Matrix4x4(
            b.X.X, b.X.Y, b.X.Z, 0f,
            b.Y.X, b.Y.Y, b.Y.Z, 0f,
            b.Z.X, b.Z.Y, b.Z.Z, 0f,
            position.X, position.Y, position.Z, 1f);
    }

    /// <summary>The character of the scene an actor draws, or null.</summary>
    private Character? CharacterOf(string actor)
    {
        foreach (var character in _characters)
            if (character.Actor == actor) return character;
        return null;
    }

    private static RetailJoint.JointBasis RotationZ(float radians)
    {
        float c = MathF.Cos(radians), s = MathF.Sin(radians);
        return new(new Vector3(c, s, 0f), new Vector3(-s, c, 0f), Vector3.UnitZ);
    }

    private static RetailJoint.JointBasis BuildScaleEulerZyxBasis(Vector3 size, Vector3 anglesDeg)
    {
        var rot = RotationZ(DegToRad(anglesDeg.Z))
                * RetailJoint.JointBasis.RotationY(DegToRad(anglesDeg.Y))
                * RetailJoint.JointBasis.RotationX(DegToRad(anglesDeg.X));
        return new RetailJoint.JointBasis(
            new Vector3(rot.X.X * size.X, rot.X.Y * size.Y, rot.X.Z * size.Z),
            new Vector3(rot.Y.X * size.X, rot.Y.Y * size.Y, rot.Y.Z * size.Z),
            new Vector3(rot.Z.X * size.X, rot.Z.Y * size.Y, rot.Z.Z * size.Z));
    }

    private static RetailJoint.JointBasis BuildEulerYxzBasis(float rx, float ry, float rz) =>
        RetailJoint.JointBasis.RotationY(ry) * RetailJoint.JointBasis.RotationX(rx) * RotationZ(rz);

    private static Vector3 AxisAngleToEulerYxz(Vector3 axis, float radians)
    {
        var q = Quaternion.CreateFromAxisAngle(axis, radians);
        var m = Matrix4x4.CreateFromQuaternion(q);
        float rx = MathF.Asin(Math.Clamp(-m.M32, -1f, 1f));
        float ry = MathF.Atan2(m.M31, m.M33);
        float rz = MathF.Atan2(m.M12, m.M22);
        return new Vector3(rx, ry, rz);
    }

    private static float DegToRad(float deg) => deg * (MathF.PI / 180f);
    private static float RadToDeg(float rad) => rad * (180f / MathF.PI);

    /// <summary>
    /// A move of the camera along the points a script gives it. The retail's own spline is a cardinal one: a cubic
    /// curve through the points whose tangents are set by their neighbours, measured against the times the points are
    /// passed at.
    /// </summary>
    public sealed class CameraMove
    {
        /// <summary>The points of the move: the time and the three values of each.</summary>
        private readonly float[] _points;
        /// <summary>The tangents of the move: three for each point.</summary>
        private readonly float[] _tangents;
        /// <summary>The tick of the script's clock the move begins at.</summary>
        private readonly long _start;

        public CameraMove(float[] points, long start)
        {
            _points = points;
            _start = start;
            int count = points.Length / 4;
            _tangents = new float[count * 3];
            for (int point = 0; point < count; point++)
            {
                Vector3 tangent;
                if (count < 2) tangent = Vector3.Zero;
                else if (point == 0) tangent = Value(1) - Value(0);
                else if (point == count - 1) tangent = Value(count - 1) - Value(count - 2);
                else
                {
                    float before = points[(point - 1) * 4];
                    float here = points[point * 4];
                    float after = points[(point + 1) * 4];
                    float span = after - before;
                    // The tangent of a point is the line through its neighbours, measured against the times.
                    tangent = span <= 0f ? Vector3.Zero : (Value(point + 1) - Value(point - 1)) * ((after - here) / span);
                }
                _tangents[point * 3] = tangent.X;
                _tangents[point * 3 + 1] = tangent.Y;
                _tangents[point * 3 + 2] = tangent.Z;
            }
        }

        /// <summary>The three values of a point of the move.</summary>
        private Vector3 Value(int point) => new(_points[point * 4 + 1], _points[point * 4 + 2], _points[point * 4 + 3]);

        /// <summary>The tangent of a point of the move.</summary>
        private Vector3 Tangent(int point) => new(_tangents[point * 3], _tangents[point * 3 + 1], _tangents[point * 3 + 2]);

        /// <summary>The three values the camera holds at a tick of the script's clock.</summary>
        public Vector3 At(long tick)
        {
            int count = _points.Length / 4;
            if (count == 0) return Vector3.Zero;
            float time = tick - _start;
            // A move runs to its last point whatever tick the script's call names: SCE010B00's last shot pulls the
            // camera back over 100 frames under a call that names 30, and the longplay shows it pulled back.
            if (time <= _points[0]) return Value(0);
            if (time >= _points[(count - 1) * 4]) return Value(count - 1);
            int point = 0;
            while (point + 1 < count && _points[(point + 1) * 4] <= time) point++;
            float from = _points[point * 4];
            float to = _points[(point + 1) * 4];
            float span = to - from;
            float t = span <= 0f ? 0f : (time - from) / span;
            float t2 = t * t;
            float t3 = t2 * t;
            return (2f * t3 - 3f * t2 + 1f) * Value(point)
                 + (t3 - 2f * t2 + t) * Tangent(point)
                 + (-2f * t3 + 3f * t2) * Value(point + 1)
                 + (t3 - t2) * Tangent(point + 1);
        }
    }
}
