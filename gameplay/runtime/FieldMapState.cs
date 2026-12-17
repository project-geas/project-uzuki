// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using Wol.Engine.Audio;
using Wol.Engine.Display;
using Wol.Engine.Imaging;
using Wol.Engine.World;
using Wol.Games.Saga.Installation;

namespace Wol.Games.Saga.Runtime;

/// <summary>
/// The field of the game: the map a place shows and the actors it holds, drawn with the engine's field scene.
/// </summary>
/// <remarks>
/// A place of the field names the map it shows and the stage script it runs. The map's geometry and pictures come
/// from the installation, and the engine's field scene draws them. The stage script places the actors: it names the
/// model of each of them and where it stands, and the field draws them there.
/// </remarks>
public sealed class FieldMapState
{
    /// <summary>An actor the stage script placed: the model it is drawn with, where it stands and which way it faces.</summary>
    public sealed record Actor(string Model, Vector3 Position, float Rotation);

    /// <summary>A point of the map: where an actor stands and which way it faces.</summary>
    public readonly record struct Point(Vector3 Position, float Yaw);

    /// <summary>One of a map's light sets: the ambient light and the three lights that shine on the map.</summary>
    public sealed class LightSet
    {
        /// <summary>Each light's colour: the ambient light first, then the three lights that shine on the map.</summary>
        public readonly Vector4[] Colours = new Vector4[4];
        /// <summary>Each light's direction; the ambient light has none.</summary>
        public readonly Vector3[] Directions = new Vector3[4];
        /// <summary>Which lights shine.</summary>
        public readonly bool[] Lit = new bool[4];

        /// <summary>
        /// The studio's own light as each field map starts it (InitCf → xglLightSetDefault, from the executable's table at
        /// 0x4a8b80): an ambient light of 0.25 and three lights of 0.8, 0.5 and 0.5, each turned by its angles in the table
        /// at 0x4a8bc0 (xglLightAngle: the third row of the rotation built about x, y and z), here as the ways
        /// Light.setDirection2 gives. The stage script then sets over it only the lights it names.
        /// </summary>
        public static LightSet StudioDefault()
        {
            var set = new LightSet();
            set.Colours[0] = new Vector4(0.25f, 0.25f, 0.25f, 1f);
            set.Colours[1] = new Vector4(0.8f, 0.8f, 0.8f, 1f);
            set.Colours[2] = set.Colours[3] = new Vector4(0.5f, 0.5f, 0.5f, 1f);
            set.Directions[1] = new Vector3(0.494f, 0.249f, 0.833f);
            set.Directions[2] = new Vector3(0.676f, 0.707f, -0.207f);
            set.Directions[3] = new Vector3(-0.544f, -0.369f, -0.753f);
            Array.Fill(set.Lit, true);
            return set;
        }
    }

    /// <summary>
    /// One of the place's cameras: where it stands in relation to the player and how much of the map it sees.
    /// </summary>
    /// <param name="Pitch">The elevation angle the camera looks down from, in degrees.</param>
    /// <param name="Azimuth">The horizontal direction the camera stands in, in degrees.</param>
    /// <param name="Distance">How far the camera stands from the player.</param>
    /// <param name="Field">How much the camera sees, in degrees.</param>
    /// <param name="PedestalEye">Where a pedestal camera (setCFPedestal, CameraType4) stands, fixed.</param>
    /// <param name="PedestalLook">The point a pedestal camera looks at, when it does not watch the player: its own point
    /// (mode 0), or a point along the fixed angles it is given (mode 2). Null watches the player (mode 1).</param>
    public readonly record struct CameraPreset(float Pitch, float Azimuth, float Distance, float Field, Vector3? PedestalEye = null, Vector3? PedestalLook = null, float Roll = 0f);

    /// <summary>
    /// The height the retail's field camera looks down from: every camera of the retail starts with this angle, and
    /// the stage script's camera does not change it. The script's other two angles are not read yet.
    /// </summary>
    private const float CameraPitch = 22.5f;

    /// <summary>
    /// How high above the player's feet the retail's following camera watches, with its eye lifted alike so the script's
    /// pitch holds about that point (GetCenter: 1.2, and 3 for the largest characters, which the party is not).
    /// </summary>
    private const float FollowFocusHeight = 1.2f;

    /// <summary>
    /// The retail's message window: unedged, its lines taking turns dark and light on the 224-line screen, mixed with
    /// the scene under it in the values the PS2 shows. The longplay's reads (63, 81, 106) on its darker lines over the
    /// tutorial room's white floor (815 s), (43, 60, 91) over the battle's grey ground (900 s) and (43, 55, 76) over
    /// the Elsa's cabin (22800 s): a fill of (23, 43, 73) four fifths opaque, with the lighter lines (37, 56, 90).
    /// </summary>
    private static readonly Rgba32 WindowFill = new(23, 43, 73, 204), WindowLines = new(37, 56, 90, 204);

    private readonly List<Actor> _actors = new();
    private readonly List<int> _missing = new();
    /// <summary>The actors the stage script loaded, with the script's own object for each, so that where it stands is read when the script has finished.</summary>
    private readonly List<(object Peer, FieldActor Actor)> _loaded = new();
    /// <summary>The state the script gives each of its actors, by the script's own object for it.</summary>
    private readonly Dictionary<object, FieldActor> _cast = new();
    /// <summary>Actors whose touchto handler is currently triggered while the player stands inside their touch radius.</summary>
    private readonly HashSet<object> _touching = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<int, LightSet> _lights = new();

    /// <summary>The light set the stage's light object writes (xglStudioGetLight2): the stage's own light.</summary>
    private const int StudioLight = 0;

    /// <summary>The map's light zones (UnduDataGetHeader(0x306)): the light each triangle names, zero for the studio's.</summary>
    private Vector3[] _lightVertices = Array.Empty<Vector3>();
    private (int A, int B, int C)[] _lightTriangles = Array.Empty<(int, int, int)>();
    private int[] _lightIds = Array.Empty<int>();

    /// <summary>
    /// The light each character is lit by: the light its floor names, and the light it shows while it blends into it
    /// over <see cref="LightBlendFrames"/> frames; none once it shows the studio's own.
    /// </summary>
    private readonly Dictionary<string, (int Light, int Left, PortableVertexLight? Shown)> _actorLights = new();

    /// <summary>The frames a character takes to change from one light to another (the draw's counter of four).</summary>
    private const int LightBlendFrames = 4;
    private readonly Dictionary<int, PointLight> _pointLights = new();
    private readonly Dictionary<int, CameraPreset> _cameras = new();
    private readonly Dictionary<int, (float Move, float Angle)> _cameraHokan = new();
    private readonly Dictionary<int, (int Mask, Vector3 Point)> _cameraLock = new();
    private sealed class PlayControlState
    {
        public int Id, Mode, StartFrame, EndFrame, Signal;
        public float Speed = 1f;
        public bool Running;
        public object? Camera;
    }

    private readonly Dictionary<int, bool> _cameraPedestalHokan = new();
    private readonly Dictionary<object, PlayControlState> _playControls = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<int, RetailFog> _fogs = new();

    /// <summary>
    /// The sphere of each actor's model (<see cref="RetailAsset.Bounds"/>), by the actor, for the highlight fade; the
    /// menu's own characters are left out, as they are drawn by the menu's camera.
    /// </summary>
    private readonly Dictionary<string, Vector4> _actorBounds = new(StringComparer.Ordinal);

    /// <summary>The share of its highlights each actor was last given, so an unchanged share is not given again.</summary>
    private readonly Dictionary<string, float> _highlights = new(StringComparer.Ordinal);

    /// <summary>The value the place's map typically shows (<see cref="RetailFog.Shade"/>), which its fog is fitted to.</summary>
    private float _mapShade = 0.5f;
    private readonly Dictionary<int, int[]> _mapGroups = new();

    /// <summary>Where each part of the map kept apart stands, and its turn about y in degrees (GetPartsPos).</summary>
    private readonly Dictionary<int, (Vector3 Position, float Yaw)> _mapPartPlaces = new();
    private readonly Dictionary<string, Dictionary<int, int[]>> _actorGroups = new();
    private readonly HashSet<int> _hiddenMapGroups = new();
    private bool _mapVisible = true;
    private readonly Dictionary<int, Vector4> _windParams = new();

    /// <summary>A global point light placed by <c>Light.setGlobalPointLightCol/Pos</c> (0x2fcc58/0x2fcc98).</summary>
    public sealed class PointLight
    {
        public Vector4 Colour { get; set; } = Vector4.One;
        public Vector3 Position { get; set; }
    }

    /// <summary>Player movement parameters set by <c>Runtime.setPlayerMoveParam</c> (0x2f7480).</summary>
    public readonly record struct MoveParameters(float Walk, float Run, float Turn);

    /// <summary>Global point lights active on the field, by light index.</summary>
    public IReadOnlyDictionary<int, PointLight> PointLights => _pointLights;

    /// <summary>Player movement parameters set by the stage script, if any.</summary>
    public MoveParameters? PlayerMove { get; private set; }

    /// <summary>Wind parameters set by <c>Runtime.setWindParam</c> (0x2f81e0), by mode.</summary>
    public IReadOnlyDictionary<int, Vector4> WindParams => _windParams;

    /// <summary>Map surface groups hidden by <c>Stage.setVisible</c> (0x3051f8).</summary>
    public IReadOnlySet<int> HiddenMapGroups => _hiddenMapGroups;

    /// <summary>Whether the map actor itself is visible (<c>Stage.setVisible(-1, visible)</c>).</summary>
    public bool MapVisible => _mapVisible;
    /// <summary>The map's camera zones: the mesh that says which camera watches each part of the map.</summary>
    private Vector3[] _zoneVertices = Array.Empty<Vector3>();
    private (int A, int B, int C)[] _zoneTriangles = Array.Empty<(int, int, int)>();
    /// <summary>The camera each triangle of the zone mesh is watched by; zero when the triangle names none.</summary>
    private int[] _zoneCameras = Array.Empty<int>();
    /// <summary>The camera floors of the map: the ground each camera watches, by the camera's number.</summary>
    private readonly Dictionary<int, RetailUndu.Floor> _areas = new();
    /// <summary>The groups of the map's walk floor: the group each of its triangles belongs to.</summary>
    private int[] _groups = Array.Empty<int>();
    /// <summary>The group of the map the player is in; zero when the player is in none.</summary>
    private int _group;
    /// <summary>The camera the field follows the player with.</summary>
    private int _camera;
    private Point[][] _points = Array.Empty<Point[]>();
    /// <summary>A spline of 3D control points built by <c>Spline.create</c> and <c>Spline.setCtrlVertex</c>.</summary>
    /// <summary>
    /// A spline a script builds: the points it gives as (time, x, y, z) records, as a camera's move holds them.
    /// </summary>
    private sealed class FieldSpline
    {
        public float[] Points = [];
        /// <summary>The frame the spline holds its last value from: the time of its last record.</summary>
        public int Last => Points.Length >= 4 ? (int)Points[Points.Length / 4 * 4 - 4] : 0;
    }

    private enum SplineTarget { Position, Rotation, Scale }

    private sealed class ActorSpline
    {
        public FieldActor Actor { get; }
        public SplineTarget Target { get; }
        public FieldSpline Spline { get; }
        public bool Loop { get; }
        public int Elapsed { get; set; }

        public ActorSpline(FieldActor actor, SplineTarget target, FieldSpline spline, bool loop)
        {
            Actor = actor; Target = target; Spline = spline; Loop = loop;
        }
    }

    private readonly List<ActorSpline> _splines = new();
    private Vector4 _fadeColour = new(0f, 0f, 0f, 1f);
    private float _fadeFrom, _fadeTo, _fadeAlpha;
    private int _fadeElapsed, _fadeDuration;

    /// <summary>Current screen fade colour and opacity (0 clear to 1 opaque), for checks.</summary>
    public Vector4 FadeColour => _fadeColour;
    public float FadeAlpha => _fadeAlpha;

    private Vector4 _stageColour = Vector4.One;
    private bool _effectsDrawn = true;
    private RetailCatalog? _catalog;
    /// <summary>The number the engine knows the player by: the actor the game puts under the player's control.</summary>
    private int _playerId = -1;

    /// <summary>The script's own object for the player, as the script made it the player.</summary>
    private object? _playerPeer;

    /// <summary>The stage script's own camera: where it stands, how it is turned, how much it sees and how near it looks.</summary>
    private Vector3 _cameraTurn, _cameraPlace, _cameraView;
    private float _cameraFov = 60f, _cameraRoll, _cameraNear = 0.05f, _cameraFar = 10000f;
    private int _cameraMode;
    private SceneStageState.CameraMove? _cameraTransMove, _cameraRotateMove, _cameraViewMove, _cameraFovMove;
    private bool _scriptedCamera;

    /// <summary>The button the player pressed, as the retail's own input counts them.</summary>
    private int _button;

    /// <summary>The effects the stage script holds, by the script's own object for each.</summary>
    private readonly Dictionary<object, Effect> _effects = new();

    /// <summary>The faces the place loads: the model of the face of each character, by the model of the character.</summary>
    private readonly Dictionary<string, string> _faces = new(StringComparer.Ordinal);
    /// <summary>Exact engine actor node id for each script-placed <see cref="FieldActor"/>.</summary>
    private readonly Dictionary<FieldActor, string> _actorNodes = new();
    /// <summary>Face actor nodes linked to their owning character actor node.</summary>
    private readonly List<(string BodyId, string FaceId)> _faceLinks = new();

    /// <summary>The item boxes' lids: each drawn as an object of its own, the box's model with only its lid shown, turned about its hinge.</summary>
    private readonly List<(FieldActor Box, string BodyId, string LidId, Vector3 Hinge)> _lids = new();
    /// <summary>Skeleton rigs attached to field actors and their faces, by engine actor node id.</summary>
    private readonly Dictionary<string, RetailRigState> _rigs = new();
    private readonly Dictionary<string, RetailJoint> _skeletons = new(StringComparer.Ordinal);
    private RetailMotion.Pack? _motions;
    private RetailMotion.Pack? _playerMotions;
    private Vector3 _playerLastPos;
    private bool _playerMoving;
    private double _rigTickAccum;

    /// <summary>The rig attached to a field actor node, or null when unrigged.</summary>
    public RetailRigState? RigOf(string actor) => _rigs.GetValueOrDefault(actor);

    /// <summary>How many rigged actors (bodies and faces) are currently attached in the field.</summary>
    public int RigCount => _rigs.Count;

    /// <summary>The screen's own effects: the depth of field and the washes the place's script asks for.</summary>
    public DefocusState Defocus { get; private set; } = new();
    private IScreenOverlay? _overlay;
    private Func<string, RasterImage>? _loadImage;
    private Func<IAudioHost>? _audioProvider;
    private Func<IPs2IopAudioSandbox>? _sandboxProvider;
    private RetailMusic? _music;
    private bool _visible = true;

    /// <summary>An effect of the field: where it stands, how it is turned, how big it is and the flags the retail keeps.</summary>
    private sealed class Effect
    {
        public int Id { get; set; }
        public Vector3 Translate { get; set; }
        public Vector3 Rotate { get; set; }
        public Vector3 Scale { get; set; } = Vector3.One;
        public object? Caster { get; set; }

        /// <summary>The symbol that owns the effect as its own (its caster), which carries it and shows it while shown.</summary>
        public FieldActor? Owner { get; set; }
        public object? Target { get; set; }
        public bool Clip { get; set; }
        public bool ForceLoop { get; set; }
        public bool Motion { get; set; }
        public bool NoAttach { get; set; }
        /// <summary>
        /// Whether the effect is drawn on the screen (the 2D pass, sefDrawEffect2D): one the engine makes without a place
        /// (sefCreateEffectCf with none), whose points are the frame's pixels from its centre.
        /// </summary>
        public bool Screen { get; init; }
        public bool Called { get; set; }
        public bool Shown { get; set; }
        /// <summary>Whether the effect moves on every other frame, as the battle's own motions do.</summary>
        public bool Battle { get; init; }
        /// <summary>Whether the effect dims the battle until it ends (<see cref="StepDimming"/>).</summary>
        public bool Dims { get; set; }
        /// <summary>The battle actors the effect's lights reach (sefCreateBattleActorTbl): its user and the unit it reaches.</summary>
        public IReadOnlyList<string> LitActors { get; init; } = Array.Empty<string>();
        /// <summary>Portable billboard group id in <see cref="IPortableFieldPresentation"/>.</summary>
        public string GroupId { get; init; } = "";
        /// <summary>Godot-free particle simulation driving this effect.</summary>
        public EffectSimulation Sim { get; init; } = new();
    }

    /// <summary>The scene's model of each effect model and blend its particles are drawn as, loaded the first time.</summary>
    private readonly Dictionary<string, int> _effectModels = new(StringComparer.Ordinal);

    /// <summary>
    /// The scene's model of an effect model drawn with a blend, loaded the first time a particle wears it: the actor asset
    /// out of the fog, from both sides (svDrawModel), in the blend of the particle's line; a mixed one lit as the units
    /// are (svDrawModel lights it with the studio's light), the others unlit. -1 when it is not installed.
    /// </summary>
    private int EffectModel(string asset, string blend)
    {
        string key = asset + "|" + blend;
        if (_effectModels.TryGetValue(key, out int model)) return model;
        if (_portableField == null || _catalog == null || !_catalog.HasAsset($"actor/{asset}")) return -1;
        var held = _catalog.Actor(asset);
        string prefix = $"actor/{asset}/";
        var textures = new Dictionary<string, RasterImage>(StringComparer.Ordinal);
        foreach (var surface in held.Surfaces)
            if (surface.TextureName.Length > 0 && !textures.ContainsKey(prefix + surface.TextureName))
                textures[prefix + surface.TextureName] = _loadImage!($"actor/{asset}/{surface.TextureName}");
        if (!_portableField.LoadModels(new[] { RetailModel.ToPortableModel(held.Surfaces, prefix, culled: false, lit: true, fogged: false, actor: true, blend: blend == "mix" ? "opaque" : blend) }, textures)) return -1;
        return _effectModels[key] = _portableField.LoadedModels - 1;
    }


    /// <summary>
    /// The place the field's script sends the game to, when it names another one: the place, the entrance it goes to,
    /// and whether it names an event cutscene (<c>Runtime.jumpEvent</c>) rather than a field place.
    /// </summary>
    public readonly record struct FieldJump(int Place, int Entrance, bool Event = false);

    /// <summary>The place the field's script sends the game to, when it names another one.</summary>
    public FieldJump? Jump { get; private set; }

    /// <summary>A battle encounter triggered by a field enemy (<c>xeno/Enepc</c>) or <c>JumpBattle</c> stage.</summary>

    /// <summary>Pending battle encounter triggered on the field, if any.</summary>
    public BattleTrigger? PendingBattle { get; private set; }

    /// <summary>Clears the pending battle encounter after the caller handles it.</summary>
    public void ClearPendingBattle() => PendingBattle = null;

    /// <summary>Pending shop id requested by <c>Runtime.enterShop(id)</c>, or -1 when none.</summary>
    public int PendingShop { get; private set; } = -1;

    /// <summary>Clears the pending shop request after the caller opens the shop.</summary>
    public void ClearPendingShop() => PendingShop = -1;
    /// <summary>The entrance the place is entered by: the point of the map the player stands on.</summary>
    private int _entrance = DefaultEntrance;

    /// <summary>The entrance a place is entered by when the script names none: the first entrance of the map.</summary>
    private const int DefaultEntrance = 1;
    /// <summary>Whether the player has the control of its own actor, which the stage script may take away.</summary>
    private bool _playerControl;

    /// <summary>Whether the field's window is open in the engine's own dialogue layer.</summary>
    private bool _windowOpen;
    /// <summary>Whether the field's menu is open in the engine's own dialogue layer.</summary>
    private bool _menuOpen;

    /// <summary>
    /// The retail's screen: the window and the menu are placed on it, and the engine's dialogue layer is half of it.
    /// </summary>
    /// <summary>The retail's screen, which its scripts place windows in: 640 across and 448 lines down.</summary>
    internal static readonly Vector2 RetailScreen = new(640, 448);
    /// <summary>Where the retail puts a window its script gives no location.</summary>
    private static readonly Vector2 DefaultWindowLocation = new(36, 350);
    /// <summary>
    /// The same place in the retail's own measure, which <c>Window.setLocation</c> takes: TWIN_create2 (0x25dc68) starts
    /// every window at 16, 305 of the 512-by-448 frame. The scripts' own 15, 305 is that window, and their 15, 15 the one
    /// at the top of the screen.
    /// </summary>
    private static readonly Vector2 RetailWindowLocation = new(16, 305);
    /// <summary>Where that window ends across (the longplay's tutorial windows, 811 s: 37 to 617 of 640).</summary>
    private const float DefaultWindowRight = 616f;
    /// <summary>The field window's text: its place inside the window, its size and its lines' spacing, in the 320-by-224 layer.</summary>
    private static readonly System.Numerics.Vector2 WindowTextPadding = new(8f, 2f);
    private const int WindowFontSize = 10;
    private const float WindowLineHeight = 12f;
    private static readonly System.Numerics.Vector2 WindowMarkerOffset = new(6f, 5.6f), WindowMarkerSize = new(9f, 6f);
    private static readonly Rgba32 WindowMarkerTint = new(215, 175, 130, 255);

    /// <summary>The channel the field's window speaks in, in the engine's own dialogue layer.</summary>
    private const string WindowChannel = "window";

    /// <summary>The channel the field's menu speaks in, in the engine's own dialogue layer.</summary>
    private const string MenuChannel = "menu";

    /// <summary>The place the field shows.</summary>
    public FieldPlace? Place { get; private set; }
    public int Entrance => _entrance;

    private IPortableFieldPresentation? _portableField;

    /// <summary>The scene the field is drawn on, while it is shown.</summary>
    public IPortableFieldPresentation? Presentation => _portableField;
    /// <summary>The near plane the field's camera was last given.</summary>
    public float CameraNear => _shownNear;
    private float _shownNear = 0.05f;

    /// <summary>The vertical field of view, in degrees, last given to the camera.</summary>
    private float _shownField = 60f;

    /// <summary>Reads an installed picture by its name, while the field is shown.</summary>
    public Func<string, RasterImage>? ImageLoader => _loadImage;
    private readonly List<PortableBillboard> _billboardScratch = new();
    private int _effectCounter;

    /// <summary>
    /// Makes the scene the field draws in. The game's composition root names the engine it is drawn with, so the field
    /// itself holds only the contract.
    /// </summary>

    /// <summary>The stage script the place runs.</summary>
    public SceneScript? Script { get; private set; }

    /// <summary>The actors the stage script placed.</summary>
    public IReadOnlyList<Actor> Actors => _actors;

    /// <summary>
    /// The render level the map is drawn with, as the script asks for it. The retail's own word is a set of shading
    /// flags of its model library — the specular is one of them — and the engine's materials know no such word, so the
    /// level is carried and not acted on.
    /// </summary>
    public int RenderLevel { get; private set; }

    /// <summary>The model ids the stage script named that the disc does not hold.</summary>
    public IReadOnlyList<int> Missing => _missing;

    /// <summary>The lights the stage script set, by the light set they belong to.</summary>
    public IReadOnlyDictionary<int, LightSet> Lights => _lights;

    /// <summary>The fog the stage script set, by the camera it belongs to.</summary>
    public IReadOnlyDictionary<int, RetailFog> Fogs => _fogs;

    /// <summary>The cameras the stage script set, by the number it named them with.</summary>
    public IReadOnlyDictionary<int, CameraPreset> Cameras => _cameras;

    /// <summary>The camera the field follows the player with, for checks.</summary>
    public int Camera => _camera;

    /// <summary>Whether the player has the control of its own actor, which the stage script may take away.</summary>
    public bool HasControl => _playerControl;

    /// <summary>The game's state: the flags the scripts set and the party they keep. It outlives the place, so the
    /// flags a place's script sets are still there in the next one.</summary>
    public GameState State { get; } = new();

    /// <summary>Why the stage script did not finish, when it did not.</summary>
    public string Unfinished { get; private set; } = "";

    /// <summary>The window the field's script has opened, with the message it shows.</summary>
    public FieldWindow? Window { get; private set; }

    /// <summary>
    /// The colours of the retail's message window: the fill of its box and the lighter lines that take turns with it
    /// on the 224-line screen. The box is mixed with the scene under it, so the colour it shows depends on what lies
    /// behind it: the longplay's tutorial window over the white floor (815 s) and its window over the Elsa's cabin
    /// (22800 s) are the readings the game holds to.
    /// </summary>
    public static (Rgba32 Fill, Rgba32 Lines) WindowColours => (WindowFill, WindowLines);

    /// <summary>The menu the field's script has opened, with the choices it offers.</summary>
    public FieldMenu? Menu { get; private set; }

    /// <summary>
    /// The message the field's window shows, in the game's EUC-JP bytes as Latin-1 code units; empty when no message
    /// is shown.
    /// </summary>
    public string Message => Window?.Text ?? "";

    /// <summary>
    /// The speaker of the message, as the retail's own label code names it; empty when the message names none.
    /// </summary>
    public string Speaker => Window?.Speaker ?? "";

    /// <summary>Whether the window waits for the player, as the retail's wait code asks it to.</summary>
    public bool Waiting => Window?.Waiting ?? false;

    /// <summary>
    /// The signal the player gave to the field's window, as the retail numbers them: the key a page waited for,
    /// which is sixty-four for the button the player presses and one for any key at all.
    /// </summary>
    public int Signal => Window?.Signal ?? 0;

    /// <summary>
    /// The player presses a key of the retail's own numbering: the window goes on to its next page when the key is
    /// the one the page waits for, and it gives the script its signal.
    /// </summary>
    /// <param name="key">The key the player pressed, as the retail numbers them.</param>
    public void Press(int key) => Window?.Press(key);

    /// <summary>
    /// The player makes the choice the menu's cursor is on, and the menu ends.
    /// </summary>
    public void Choose() => Menu?.Choose();

    /// <summary>
    /// The player browses the choices of the menu that is open.
    /// </summary>
    /// <param name="delta">How far the cursor moves.</param>
    public void Browse(int delta) => Menu?.Move(delta);

    /// <summary>Where the stage script put the player, when it placed the player on one of the map's points (null: it stands at the map's origin).</summary>
    public Point? PlayerPosition { get; private set; }

    /// <summary>The actor the game puts under the player's control: the model it is drawn with and where it stands.</summary>
    public Actor? Player { get; private set; }

    /// <summary>
    /// The player's own character: the state the retail's scripts give it. The retail's <c>Chr.setPlayer</c>
    /// (0x2fcd48) creates the player's character with the model of the character that leads the party, so the calls
    /// the scripts make on the player reach it; the field draws the player through the engine.
    /// </summary>
    public FieldActor PlayerCharacter { get; private set; } = new();

    /// <summary>
    /// The character that leads the party when the game has named none: the retail's first character, Shion. The
    /// retail's field player is drawn with the model of the character that leads the party, and the stage scripts
    /// name the leader as the game goes on.
    /// </summary>
    private const int DefaultLeader = 1;

    /// <summary>Shows a place: its map, its actors, the pictures they are drawn with and the camera that looks at them.</summary>
    /// <param name="catalog">The installed catalog the map comes from.</param>
    /// <param name="place">The place's number, which a script's jump names.</param>
    /// <param name="entrance">The entrance the place is entered by, which names where the player stands.</param>
    public void Show(
        RetailCatalog catalog,
        int place,
        int entrance,
        IPortableFieldPresentation portableField,
        IScreenOverlay? overlay,
        Func<string, RasterImage> loadImage,
        Func<IAudioHost>? audioProvider = null,
        Func<IPs2IopAudioSandbox>? sandboxProvider = null)
    {
        // A field's script that jumps to another field leaves its picture to dissolve into the next (MapChangeFadeSet,
        // which command_loadmap calls unless an event scene has just ended); a jump to an event does not.
        bool dissolve = Jump is { Event: false };
        _loadImage = loadImage;
        _windowGiven.Clear();
        _menuGiven.Clear();
        _overlay = overlay;
        _radarPictures = false;
        _audioProvider = audioProvider;
        _sandboxProvider = sandboxProvider;
        RunPlace(catalog, place, entrance);
        var found = Place ?? throw new InvalidOperationException($"The place {place} is not installed.");

        var textures = new Dictionary<string, RasterImage>(StringComparer.Ordinal);
        var models = new List<PortableModel>();
        var objects = new List<PortableSceneObject>();
        _mapGroups.Clear();
        if (found.Map.Length > 0)
        {
            var map = catalog.Map(found.Map);
            LoadCameras(catalog, found.Map);
            LoadGroups(catalog, found.Map);
            LoadLights(catalog, found.Map);

            // The map the place shows is the first model of the scene.
            string mapPrefix = "map/";
            var mapGroups = new Dictionary<int, List<int>>();
            for (int surfaceIndex = 0; surfaceIndex < map.Surfaces.Count; surfaceIndex++)
            {
                var surface = map.Surfaces[surfaceIndex];
                if (surface.TextureName.Length > 0 && !textures.ContainsKey(mapPrefix + surface.TextureName))
                    textures[mapPrefix + surface.TextureName] = _loadImage!($"map/{found.Map}/{surface.TextureName}");
                if (surface.Group != RetailModel.NoGroup)
                {
                    if (!mapGroups.TryGetValue(surface.Group, out var list)) mapGroups[surface.Group] = list = [];
                    list.Add(surfaceIndex);
                }
            }
            foreach (var (group, surfaces) in mapGroups) _mapGroups[group] = surfaces.ToArray();
            _mapShade = RetailFog.Shade(map.Surfaces, name => textures.GetValueOrDefault(mapPrefix + name));
            models.Add(RetailModel.ToPortableModel(map.Surfaces, mapPrefix, culled: false, lit: _pointLights.Count > 0, fogged: true, actor: false));
            objects.Add(new PortableSceneObject("0", 0, Vector3.Zero, Vector3.Zero, Vector3.One, true));
        }
        else
        {
            _zoneVertices = Array.Empty<Vector3>();
            _zoneTriangles = Array.Empty<(int, int, int)>();
            _zoneCameras = Array.Empty<int>();
            _areas.Clear();
            _groups = Array.Empty<int>();
        }

        // Every actor the stage script placed is a model of its own, drawn where the script put it.
        _actorNodes.Clear();
        _actorGroups.Clear();
        _faceLinks.Clear();
        _lids.Clear();
        _rigs.Clear();
        _actorBounds.Clear();
        _highlights.Clear();
        _rigTickAccum = 0;
        _motions = found.Stage.Length > 0 && catalog.MotionPack(found.Stage) is { } motions ? new RetailMotion.Pack(motions) : null;
        _playerMotions = Player != null && PlayerFieldPack(Player.Model) is { Length: > 0 } cfName && catalog.MotionPack(cfName) is { } cfBytes
            ? new RetailMotion.Pack(cfBytes) : null;
        _playerMoving = false;
        var modelBindings = new List<(string NodeId, string Model)>();
        string prefix;
        int number = models.Count;
        // The player comes first: the game puts the actor under the player's control on the map itself.
        if (Player is { } player)
        {
            _playerId = number;
            string bodyId = number.ToString();
            modelBindings.Add((bodyId, player.Model));
            var held = catalog.Actor(player.Model);
            _actorBounds[bodyId] = held.Bounds;
            prefix = $"actor/{player.Model}/";
            foreach (var surface in held.Surfaces)
                if (surface.TextureName.Length > 0 && !textures.ContainsKey(prefix + surface.TextureName))
                    textures[prefix + surface.TextureName] = _loadImage!($"actor/{player.Model}/{surface.TextureName}");
            models.Add(RetailModel.ToPortableModel(held.Surfaces, prefix));
            objects.Add(new PortableSceneObject(bodyId, number,
                new Vector3(player.Position.X, player.Position.Y, player.Position.Z),
                new Vector3(0f, player.Rotation, 0f),
                Vector3.One, true));
            number++;
            // The face of the player is a model of its own, drawn with the player.
            number = AddFace(catalog, bodyId, player.Model, player.Position, player.Rotation, number, models, objects, textures, modelBindings);
        }
        foreach (var (_, fieldActor) in _loaded)
        {
            if (fieldActor.Model.Length == 0) continue;
            string bodyId = number.ToString();
            _actorNodes[fieldActor] = bodyId;
            modelBindings.Add((bodyId, fieldActor.Model));
            var held = catalog.Actor(fieldActor.Model);
            _actorBounds[bodyId] = held.Bounds;
            prefix = $"actor/{fieldActor.Model}/";
            var actorGroups = new Dictionary<int, List<int>>();
            for (int surfaceIndex = 0; surfaceIndex < held.Surfaces.Count; surfaceIndex++)
            {
                var surface = held.Surfaces[surfaceIndex];
                if (surface.TextureName.Length > 0 && !textures.ContainsKey(prefix + surface.TextureName))
                    textures[prefix + surface.TextureName] = _loadImage!($"actor/{fieldActor.Model}/{surface.TextureName}");
                if (surface.Group != RetailModel.NoGroup)
                {
                    if (!actorGroups.TryGetValue(surface.Group, out var list)) actorGroups[surface.Group] = list = [];
                    list.Add(surfaceIndex);
                }
            }
            _actorGroups[bodyId] = actorGroups.ToDictionary(entry => entry.Key, entry => entry.Value.ToArray());
            // A character sets its own fog (ACT_setDrawEnv); an object of the retail's own kinds is a map unit
            // (MAP_drawUnitAt), drawn in the field's fog: place 250's far save point (longplay 2029 s) is lifted toward
            // the fog's white as the map is.
            bool mapUnit = UwamonoModel(fieldActor) is { Length: > 0 } unitModel && unitModel == fieldActor.Model;
            models.Add(RetailModel.ToPortableModel(held.Surfaces, prefix, fogged: mapUnit));
            objects.Add(new PortableSceneObject(bodyId, number,
                fieldActor.Position,
                new Vector3(0f, DegToRad(fieldActor.Turn.Y), 0f),
                Vector3.One, true));
            number++;
            // The item box's lid is drawn apart, so that it turns about its hinge as the box opens (MAP_drawUnitItemBox).
            if (LidHinge(fieldActor) is { } hinge && actorGroups.ContainsKey(LidGroup))
            {
                string lidId = number.ToString();
                _lids.Add((fieldActor, bodyId, lidId, hinge));
                _actorGroups[lidId] = _actorGroups[bodyId];
                models.Add(RetailModel.ToPortableModel(held.Surfaces, prefix));
                objects.Add(new PortableSceneObject(lidId, number, fieldActor.Position, new Vector3(0f, DegToRad(fieldActor.Turn.Y), 0f), Vector3.One, true));
                number++;
            }
            // The face of the actor is a model of its own, drawn with the actor.
            number = AddFace(catalog, bodyId, fieldActor.Model, fieldActor.Position, DegToRad(fieldActor.Turn.Y), number, models, objects, textures, modelBindings);
        }

        // The screen's effects stay as the place's script set them as it ran (RunPlace starts them afresh before it).
        _portableField = portableField;
        foreach (var model in models)
            foreach (var surface in model.Surfaces)
            {
                string texture = surface.TextureName.Length == 0 ? "" : model.TexturePrefix + surface.TextureName;
                if (texture.Length > 0 && !textures.ContainsKey(texture))
                    throw new InvalidOperationException($"The place {place} is drawn with a picture that is not installed: {texture}.");
            }
        var staticModels = new List<PortableModel>();
        var actorModels = new List<PortableModel>();
        if (found.Map.Length > 0 && models.Count > 0)
        {
            staticModels.Add(models[0]);
            for (int i = 1; i < models.Count; i++) actorModels.Add(models[i]);
        }
        else
        {
            actorModels.AddRange(models);
        }
        var staticObjects = new List<PortableSceneObject>();
        var dynamicActors = new List<PortableSceneObject>();
        foreach (var obj in objects)
        {
            if (obj.Id == "0") staticObjects.Add(obj);
            else dynamicActors.Add(obj);
        }
        var document = new PortableFieldDocument
        {
            Walkmeshes = found.Map.Length > 0 ? Walkmeshes(catalog, found.Map) : [],
            Models = staticModels,
            Objects = staticObjects,
        };
        if (!_portableField.LoadField(document, textures))
            throw new InvalidOperationException($"The engine refused the map {found.Map}.");
        if (actorModels.Count > 0 && !_portableField.LoadModels(actorModels, textures))
            throw new InvalidOperationException($"The engine refused the actors of {found.Map}.");
        // The display still shows the last place: the new one is drawn under a copy of it.
        _dissolve = dissolve && _portableField.SetScreenHold(1f) ? DissolveOpaque : 0;
        foreach (var obj in dynamicActors)
        {
            if (!_portableField.AddActor(obj.Id, obj.ModelIndex, obj.Position)) continue;
            var rot = RetailJoint.JointBasis.RotationY(obj.RotationRadians.Y);
            var basis = new System.Numerics.Matrix4x4(
                rot.X.X, rot.X.Y, rot.X.Z, 0f,
                rot.Y.X, rot.Y.Y, rot.Y.Z, 0f,
                rot.Z.X, rot.Z.Y, rot.Z.Z, 0f,
                0f, 0f, 0f, 1f);
            _portableField.SetActorBasisTransform(obj.Id, obj.Position, basis);
        }
        AttachPlayer();
        AttachRigs(modelBindings);
        _group = _playerId >= 0 && _portableField.HasActor(_playerId.ToString()) ? GroupAt(_portableField.ActorPosition(_playerId.ToString())) : 0;
        ApplyActors();
        // The player walks on the map's floor while it has the control of its own actor.
        _portableField.ControlEnabled = _playerControl;
        _portableField.PrepareEnvironment();
        ApplyStageVisibility();
        ApplyLighting();
        _portableField.ClearActorShadows();
        UpdateRadar();
        _portableField.SetCameraPerspective(_shownField = 60f, _shownNear = 0.05f, 10000f);
        ApplyCamera();
    }

    /// <summary>
    /// Puts the screen's own effects over the picture: the retail draws them with the scene, under the window and the
    /// menu, so they have a layer of their own between the scene and the field's own drawing.
    /// </summary>

    /// <summary>
    /// Sets the field's camera as the place's stage script sets it: the camera follows the player, standing as far
    /// from it and seeing as much as the script's camera says.
    /// </summary>
    /// <remarks>
    /// The retail's map holds camera zones that choose which of the place's cameras the player is under, so the
    /// camera the field uses is the one the zone under the player names.
    /// </remarks>
    private void ApplyCamera()
    {
        if (_playerId < 0) return;
        if (_cameras.Count == 0)
        {
            if (_portableField != null)
            {
                _portableField.SetCameraGeometry(12f, _shownField = 40f, 0f, CameraPitch);
                _portableField.SetCameraFocusHeight(FollowFocusHeight);
                _portableField.FollowCamera(_playerId.ToString(), 0f);
                ApplyFog(0);
            }
            return;
        }
        int camera = ZoneAt();
        // A map that names no camera under the player keeps the place's first camera.
        if (camera == 0 || !_cameras.ContainsKey(camera))
            camera = _cameras.OrderBy(entry => entry.Key).First().Key;
        UseCamera(camera, snap: true);
    }

    /// <summary>
    /// Uses one of the place's cameras: the one the stage script sets, watching the ground of its own camera floor.
    /// </summary>
    /// <param name="camera">The number the stage script names that camera with.</param>
    /// <param name="snap">True on initial place load to place the camera immediately without lerping from the origin.</param>
    private void UseCamera(int camera, bool snap = false)
    {
        if (!_cameras.TryGetValue(camera, out var preset)) return;
        _camera = camera;
        if (_portableField == null) return;
        if (preset.PedestalEye is { } pedestalEye)
        {
            var target = preset.PedestalLook ?? (_playerId >= 0 && _portableField.HasActor(_playerId.ToString())
                ? _portableField.ActorPosition(_playerId.ToString()) : PlayerPosition?.Position ?? Vector3.Zero) + new Vector3(0f, FollowFocusHeight, 0f);
            bool pedestalHokan = !snap && _cameraPedestalHokan.TryGetValue(camera, out bool on) && on && _portableField.CameraScriptMode;
            var eye = pedestalHokan ? Vector3.Lerp(_portableField.CameraEye, pedestalEye, 0.15f) : pedestalEye;
            var look = pedestalHokan ? Vector3.Lerp(_portableField.CameraTarget, target, 0.15f) : target;
            _portableField.CameraScriptMode = true;
            _portableField.CameraEye = eye;
            _portableField.CameraTarget = look;
            _portableField.SetCameraPerspective(_shownField = Math.Clamp(preset.Field, 1f, 179f), _shownNear = 0.25f, _cameraFar);
            _portableField.SetCameraTransform(eye, look, CameraUp(eye, look, preset.Roll));
            ApplyFog(camera);
            return;
        }
        _portableField.CameraScriptMode = false;
        float near = Math.Clamp(preset.Distance * 0.2f, 0.5f, 1.5f);
        _portableField.SetCameraPerspective(_shownField = preset.Field, _shownNear = near, _cameraFar);
        _portableField.SetCameraFocusHeight(FollowFocusHeight);
        float ticks = !snap && _cameraHokan.TryGetValue(camera, out var hokan) && hokan.Move > 0f ? hokan.Move : 0f;
        // The retail's camera watches the player wherever it stands (GetCenter); only setCFLock holds it on an axis.
        const float Unbounded = 1e6f;
        float minX = -Unbounded, minZ = -Unbounded, maxX = Unbounded, maxZ = Unbounded;
        if (_cameraLock.TryGetValue(camera, out var camLock))
        {
            if ((camLock.Mask & 1) != 0) minX = maxX = camLock.Point.X;
            if ((camLock.Mask & 4) != 0) minZ = maxZ = camLock.Point.Z;
        }
        _portableField.SetCameraLimits(new Vector2(minX, minZ), new Vector2(maxX, maxZ));
        FitCameraToFloor(preset);
        _portableField.FollowCamera(_playerId.ToString(), ticks);
        ApplyFog(camera);
    }

    /// <summary>
    /// Keeps the following camera's eye over its camera floor, as the retail's CameraType0 does: the eye stands the
    /// camera's distance from the watched point at its pitch; off the floor the eye comes in along its line to the
    /// watched point until it stands 0.1 inside the floor's edge, and then, over the floor, it stands no higher than the
    /// floor. The floor is the rectangle the camera floor's corners span.
    /// </summary>
    private void FitCameraToFloor(CameraPreset preset)
    {
        if (_portableField == null || _playerId < 0 || !_portableField.HasActor(_playerId.ToString())) return;
        float pitch = preset.Pitch > 0f ? preset.Pitch : CameraPitch, distance = preset.Distance, azimuth = DegToRad(preset.Azimuth);
        if (_areas.TryGetValue(_camera, out var area))
        {
            var centre = _portableField.ActorPosition(_playerId.ToString()) + new Vector3(0f, FollowFocusHeight, 0f);
            if (_cameraLock.TryGetValue(_camera, out var held))
            {
                if ((held.Mask & 1) != 0) centre.X = held.Point.X;
                if ((held.Mask & 4) != 0) centre.Z = held.Point.Z;
            }
            float lift = DegToRad(pitch);
            var offset = new Vector3(MathF.Sin(azimuth) * MathF.Cos(lift), MathF.Sin(lift), MathF.Cos(azimuth) * MathF.Cos(lift)) * distance;
            var eye = centre + offset;
            float ground = MathF.Sqrt(offset.X * offset.X + offset.Z * offset.Z);
            if (CameraFloorHeight(area, eye.X, eye.Z) == null && CameraFloorHeight(area, centre.X, centre.Z) != null && ground > 0f)
            {
                // Off the floor the eye comes in along the line from the centre to the first open edge it crosses, less
                // 0.1 of the ground, keeping its pitch.
                float leave = 1f;
                foreach (var triangle in area.Triangles)
                    for (int edge = 0; edge < 3; edge++)
                    {
                        if (triangle.Neighbours[edge] >= 0) continue;
                        var from = area.Vertices[triangle.Corners[edge]];
                        var to = area.Vertices[triangle.Corners[(edge + 1) % 3]];
                        float ex = to.X - from.X, ez = to.Z - from.Z;
                        float denominator = offset.X * ez - offset.Z * ex;
                        if (MathF.Abs(denominator) < 1e-6f) continue;
                        float t = ((from.X - centre.X) * ez - (from.Z - centre.Z) * ex) / denominator;
                        float u = ((from.X - centre.X) * offset.Z - (from.Z - centre.Z) * offset.X) / denominator;
                        if (t >= 0f && t < leave && u >= 0f && u <= 1f) leave = t;
                    }
                distance *= MathF.Max(0f, leave * ground - 0.1f) / ground;
                eye = centre + offset * (distance / preset.Distance);
            }
            // An eye over the floor, brought in or not, stands no higher than the floor under it. Place 10's cam 1 looks
            // from over the floor's lower step, 3 m high, and so lower and flatter than its 28 degrees (longplay 3110 s);
            // at place 250 the longplay's cam 6 (2028.5-2029.75 s) is brought in to the floor's edge and then down.
            if (CameraFloorHeight(area, eye.X, eye.Z) is { } height && eye.Y > height)
            {
                float across = distance * MathF.Cos(lift), rise = height - centre.Y;
                pitch = MathF.Atan2(rise, across) * 180f / MathF.PI;
                distance = MathF.Sqrt(across * across + rise * rise);
            }
        }
        _portableField.SetCameraGeometry(distance, _shownField = preset.Field, azimuth, pitch);
    }

    /// <summary>The height of a camera floor at a point of the ground, or none where the floor does not reach.</summary>
    private static float? CameraFloorHeight(RetailUndu.Floor floor, float x, float z)
    {
        foreach (var triangle in floor.Triangles)
        {
            var a = floor.Vertices[triangle.Corners[0]];
            var b = floor.Vertices[triangle.Corners[1]];
            var c = floor.Vertices[triangle.Corners[2]];
            float area = (b.X - a.X) * (c.Z - a.Z) - (c.X - a.X) * (b.Z - a.Z);
            if (MathF.Abs(area) < 1e-9f) continue;
            float u = ((x - a.X) * (c.Z - a.Z) - (c.X - a.X) * (z - a.Z)) / area;
            float v = ((b.X - a.X) * (z - a.Z) - (x - a.X) * (b.Z - a.Z)) / area;
            if (u < -1e-5f || v < -1e-5f || u + v > 1f + 1e-5f) continue;
            return a.Y + u * (b.Y - a.Y) + v * (c.Y - a.Y);
        }
        return null;
    }

    /// <summary>
    /// The encounter swirl's phase (encEffObj): -1 when none, 0 while it twists the field's last picture as the
    /// battle loads, 1 while it unwinds over the battle as it is drawn, then 2 for its last four frames.
    /// </summary>
    private int _swirlPhase = -1, _swirlLast;

    /// <summary>The swirl's turn (radians at ring 8) and its colour (128 leaves the picture as it is).</summary>
    private float _swirlTurn;
    private int _swirlColour;

    /// <summary>
    /// How wide, in the source frame's pixels, the square of the battle the unwinding swirl twists is (encEffObj's 0x20,
    /// which encEffVramCopy copies into the picture last shown): it grows by 16 a frame from the unwinding's start, and
    /// outside it the swirl twists what it showed before, so its trails linger while the battle grows in from the middle.
    /// </summary>
    private int _swirlTrail;

    /// <summary>Whether this frame is the second of a pass of the battle's loop, which steps the swirl 30 times a second.</summary>
    private bool _swirlPass;

    /// <summary>How far the swirl turns a frame (0x3d060a92), its turn wrapping at a full turn.</summary>
    private const float SwirlTurnStep = 0.0327249f;

    /// <summary>Whether the encounter swirl is shown.</summary>
    public bool EncounterSwirling => _swirlPhase >= 0;

    /// <summary>
    /// Begins the encounter swirl over the picture last shown (cfSnap, then encEffObjInit): from the next frame it
    /// twists that picture, further each frame, and brightens it toward white.
    /// </summary>
    public void BeginEncounterSwirl()
    {
        if (_portableField == null) return;
        _swirlPhase = 0;
        _swirlTurn = 0f;
        _swirlColour = 0x80;
        _swirlTrail = 0;
        _swirlPass = false;
        // The swirl twists the picture it took, the screen effects' words in it; nothing is drawn over it.
        foreach (var effect in _effects.Values)
            if (effect.Screen) _portableField.HideScreenQuads(effect.GroupId);
        if (!_portableField.SetScreenTwist(new System.Numerics.Vector2(512f, 448f), 0f, 1f, true)) _swirlPhase = -1;
    }

    /// <summary>The battle is loaded: the swirl unwinds over the battle as it is drawn (entryPhase20).</summary>
    public void UnwindEncounterSwirl()
    {
        if (_swirlPhase == 0) _swirlPhase = 1;
    }

    /// <summary>
    /// Advances the encounter swirl a frame (encEffObj), stepping it every other one: twisting, its turn grows by <see cref="SwirlTurnStep"/> and its
    /// colour by 4 to 248; unwinding, both fall back, the turn to none and the colour to 128, and four frames after the
    /// turn is undone the swirl is gone.
    /// </summary>
    public void StepEncounterSwirl()
    {
        if (_swirlPhase < 0 || _portableField == null) return;
        // encEffObj is one of the battle's objects, stepped and drawn once a pass of its loop (objExec, 30 a second).
        if (_swirlPass = !_swirlPass) return;
        if (_swirlPhase > 0) _swirlTrail += 16;
        if (_swirlPhase == 0)
        {
            _swirlTurn += SwirlTurnStep;
            if (_swirlTurn > MathF.Tau) _swirlTurn -= MathF.Tau;
            _swirlColour = Math.Min(_swirlColour + 4, 0xf8);
        }
        else if (_swirlPhase == 1)
        {
            _swirlTurn -= SwirlTurnStep;
            if (_swirlTurn <= 0f) { _swirlTurn = 0f; _swirlPhase = 2; _swirlLast = 4; }
            _swirlColour = Math.Max(_swirlColour - 4, 0x80);
        }
        else
        {
            _swirlColour = Math.Max(_swirlColour - 4, 0x80);
            if (--_swirlLast == 0)
            {
                _swirlPhase = -1;
                _portableField.StopScreenTwist();
                return;
            }
        }
        _portableField.SetScreenTwist(new System.Numerics.Vector2(512f, 448f), _swirlTurn, _swirlColour / 128f, _swirlPhase == 0, _swirlTrail);
    }

    /// <summary>
    /// Switches between a low-angle 3/4 combat framing (during active battles) and the place's follow camera.
    /// </summary>
    public void SetBattleCamera(bool active)
    {
        if (_portableField == null) return;
        if (!active)
        {
            _scriptedCamera = false;
            _portableField.CameraScriptMode = false;
            ApplyCamera();
            return;
        }
        var (centre, _) = BattleFrame();
        Vector3 mid = centre + new Vector3(0f, 1.1f, 0f);
        Vector3 eye = mid + new Vector3(3.6f, 1.5f, 4.4f);
        _scriptedCamera = true;
        _portableField.CameraScriptMode = true;
        _portableField.CameraEye = eye;
        _portableField.CameraTarget = mid;
        _portableField.SetCameraPerspective(_shownField = 42f, _shownNear = 0.2f, _cameraFar);
        _portableField.SetCameraTransform(eye, mid, Vector3.UnitY);
    }

    /// <summary>
    /// Where the battle is fought on the field, and which way. The retail fights on a battle map of its own
    /// (yamamoto/map/mapNNN.bin) whose origin is the centre of its place table. A <c>JumpBattle</c> stage is that map:
    /// the battle stands at the field's origin with x toward the enemies, as the longplay's tutorial floor shows it
    /// (stage 9001, its logo's arc behind KOS-MOS). Elsewhere the field stands in for it: the centre between the player
    /// and the enemy the party met, and the direction from the player toward it.
    /// </summary>
    /// <remarks>
    /// The frame is taken once, when the battle stands its units, and held until the battle ends: the battle moves the
    /// player to its own place, and a frame taken from there would put every later camera view somewhere else.
    /// </remarks>
    private (Vector3 Centre, Vector3 Toward) BattleFrame()
    {
        if (_battleFrame is { } held) return held;
        if (_battleOnStage) return (Vector3.Zero, Vector3.UnitX);
        Vector3 playerPos = _playerId >= 0 && _portableField != null && _portableField.HasActor(_playerId.ToString())
            ? _portableField.ActorPosition(_playerId.ToString())
            : PlayerPosition?.Position ?? Vector3.Zero;
        Vector3 enemyPos = playerPos + new Vector3(0f, 0f, -3.5f);
        float bestDist = float.PositiveInfinity;
        foreach (var (actor, nodeId) in _actorNodes)
        {
            if (!actor.Enemy || _portableField == null || !_portableField.HasActor(nodeId)) continue;
            var pos = _portableField.ActorPosition(nodeId);
            float d = Vector3.DistanceSquared(playerPos, pos);
            if (d > 0.01f && d < bestDist) { bestDist = d; enemyPos = pos; }
        }
        var toward = new Vector3(enemyPos.X - playerPos.X, 0f, enemyPos.Z - playerPos.Z);
        toward = toward.LengthSquared() > 1e-6f ? Vector3.Normalize(toward) : -Vector3.UnitZ;
        return (new Vector3((playerPos.X + enemyPos.X) * 0.5f, playerPos.Y, (playerPos.Z + enemyPos.Z) * 0.5f), toward);
    }

    /// <summary>
    /// Where battle unit <paramref name="unit"/>'s bone <paramref name="bone"/> (the model's own order) stands on the 512-by-448 frame the
    /// battle's screen is laid out on (grBBCalc), or null when it is unseen. The battle's projection is centred on the
    /// camera's target, which gives the screen's size.
    /// </summary>
    public System.Numerics.Vector2? BattleUnitScreen(int unit, int bone)
    {
        if (_portableField == null || unit < 0 || unit >= _battleUnits.Count || _battleUnits[unit] is not { } held || !_portableField.HasActor(held.Actor)) return null;
        var local = _rigs.TryGetValue(held.Actor, out var rig) && bone >= 0 && bone < rig.Bones ? rig.WorldPose(bone).Origin : Vector3.Zero;
        var world = _portableField.ActorPosition(held.Actor) + Vector3.TransformNormal(local, _portableField.ActorWorldMatrix(held.Actor));
        return BattleScreen(world);
    }

    /// <summary>Where a point of the battle's own space (x toward the enemies, y up, z across) stands on the battle's 512-by-448 frame, or null when it is unseen.</summary>
    public System.Numerics.Vector2? BattlePlaceScreen(Vector3 at)
    {
        if (_portableField == null) return null;
        var (centre, toward) = BattleFrame();
        return BattleScreen(centre + toward * at.X + Vector3.UnitY * at.Y + new Vector3(toward.Z, 0f, -toward.X) * at.Z);
    }

    /// <summary>
    /// Where battle unit <paramref name="unit"/>'s null point <paramref name="point"/> stands on the battle's 512-by-448
    /// frame (sefGetNullPosition: the joint of its accessory from the eighth, or twenty hundredths above its feet when it
    /// has none), raised by <paramref name="rise"/>, or null when it is unseen.
    /// </summary>
    public System.Numerics.Vector2? BattleUnitNullScreen(int unit, int point, float rise)
    {
        if (_portableField == null || unit < 0 || unit >= _battleUnits.Count || _battleUnits[unit] is not { } held || !_portableField.HasActor(held.Actor)) return null;
        var frame = _portableField.ActorWorldMatrix(held.Actor);
        var world = _rigs.TryGetValue(held.Actor, out var rig) && rig.AccessoryJoint(point + 8) is >= 0 and var joint
            ? Vector3.Transform(rig.JointPose(joint).Origin, frame)
            : Vector3.Transform(new Vector3(0f, 20f * EffectDefinition.Hundredth, 0f), frame);
        return BattleScreen(world + Vector3.UnitY * rise);
    }

    /// <summary>
    /// Where null point <paramref name="point"/> of battle unit <paramref name="unit"/> stands, as its motion poses it, in
    /// the battle's own space (x toward the enemies, y up, z across): sefGetNullPosition, the joint accessory
    /// <paramref name="point"/> + 8 hangs on, or 20 hundredths above the unit's feet when it has none. The technique
    /// close-ups look past Shion's fifteenth, at her chest, to her face, as the longplay's do (945 s).
    /// </summary>
    public Vector3? BattleUnitJoint(int unit, int point)
    {
        if (_portableField == null || unit < 0 || unit >= _battleUnits.Count || _battleUnits[unit] is not { } held || !_portableField.HasActor(held.Actor)) return null;
        var frame = _portableField.ActorWorldMatrix(held.Actor);
        var world = point is >= 0 and < 16 && _rigs.TryGetValue(held.Actor, out var rig) && rig.AccessoryJoint(point + 8) is >= 0 and var joint
            ? Vector3.Transform(rig.JointPose(joint).Origin, frame)
            : Vector3.Transform(new Vector3(0f, 20f * EffectDefinition.Hundredth, 0f), frame);
        var (centre, toward) = BattleFrame();
        var across = new Vector3(toward.Z, 0f, -toward.X);
        var offset = world - centre;
        return new Vector3(Vector3.Dot(offset, toward), offset.Y, Vector3.Dot(offset, across));
    }

    /// <summary>Where a point of the world stands on the battle's 512-by-448 frame, or null when it is unseen.</summary>
    private System.Numerics.Vector2? BattleScreen(Vector3 world)
    {
        if (_portableField == null || _portableField.IsBehindCamera(world)) return null;
        var middle = _portableField.ProjectToScreen(_portableField.CameraTarget);
        if (middle.X <= 0f || middle.Y <= 0f) return null;
        var point = _portableField.ProjectToScreen(world);
        float width = 2f * middle.X, height = 2f * middle.Y;
        return new System.Numerics.Vector2(point.X / width * 512f, point.Y / height * 448f);
    }

    /// <summary>
    /// Sets the battle's camera from a view in the battle's own space (x toward the enemies, y up, z across), as the
    /// battle map's camera program places it, with its vertical field of view in degrees.
    /// </summary>
    public void SetBattleView(Vector3 eye, Vector3 target, float field, float roll = 0f)
    {
        if (_portableField == null) return;
        var (centre, toward) = BattleFrame();
        var across = new Vector3(toward.Z, 0f, -toward.X);
        Vector3 World(Vector3 point) => centre + toward * point.X + Vector3.UnitY * point.Y + across * point.Z;
        _scriptedCamera = true;
        _portableField.CameraScriptMode = true;
        _portableField.CameraEye = World(eye);
        _portableField.CameraTarget = World(target);
        _portableField.SetCameraPerspective(_shownField = field, _shownNear = 0.2f, _cameraFar);
        // A shake's roll turns the way up about the line of sight.
        var up = roll == 0f ? Vector3.UnitY
            : Vector3.Transform(Vector3.UnitY, Quaternion.CreateFromAxisAngle(Vector3.Normalize(World(target) - World(eye)), roll));
        _portableField.SetCameraTransform(World(eye), World(target), up);
    }

    /// <summary>Where the battle being fought stands on the field and which way it faces, while it is fought.</summary>
    private (Vector3 Centre, Vector3 Toward)? _battleFrame;

    /// <summary>Whether the battle was begun by a <c>JumpBattle</c> stage, whose field is the battle's own map.</summary>
    private bool _battleOnStage;

    /// <summary>The battle's own actors, which leave when it ends, and where the player stood before it.</summary>
    private readonly List<string> _battleActors = new();
    private System.Numerics.Matrix4x4? _playerBeforeBattle;
    private Vector3 _playerPositionBeforeBattle;

    /// <summary>
    /// Stands the battle's units at their places, as the battle overlay's unitCreate does: each at the row of the place
    /// table it names (x toward the enemies, z across; the party's rows mirrored), the party facing the enemies and the
    /// enemies facing the party. The player's own actor is the party member drawn with the player's model.
    /// </summary>
    /// <param name="units">
    /// Each unit's model, place, and the weapons it carries: each one's model, the accessory it hangs on and whether it
    /// is drawn as the battle starts.
    /// </param>
    public void StandBattle(int map, BattleSession.BattleLight light, IEnumerable<(string Model, string Body, int Place, IReadOnlyList<(string Model, int Accessory, bool Drawn)> Weapons)> units)
    {
        if (_portableField == null || _catalog?.BattlePlaces() is not { } places) return;
        _battleLight = light;
        _battleFrame = null;
        var (centre, toward) = BattleFrame();
        _battleFrame = (centre, toward);
        var across = new Vector3(toward.Z, 0f, -toward.X);
        ShowBattleMap(map, centre, toward);
        _dimSteps = 0;
        ShowDimming();
        string playerKey = _playerId.ToString();
        _battleUnits.Clear();
        foreach (var (model, body, place, weapons) in units)
        {
            _battleUnits.Add(null);
            if (model.Length == 0 || Math.Abs(place) >= places.Length) continue;
            var (x, z) = places[Math.Abs(place)];
            var at = centre + toward * (place < 0 ? -x : x) + across * z;
            var facing = place < 0 ? toward : -toward;
            var rot = RetailJoint.JointBasis.RotationY(MathF.Atan2(facing.X, facing.Z));
            var basis = new System.Numerics.Matrix4x4(rot.X.X, rot.X.Y, rot.X.Z, 0f, rot.Y.X, rot.Y.Y, rot.Y.Z, 0f, rot.Z.X, rot.Z.Y, rot.Z.Z, 0f, 0f, 0f, 0f, 1f);
            if (place < 0 && Player?.Model == model && _playerId >= 0 && _portableField.HasActor(playerKey) && _playerBeforeBattle == null)
            {
                _playerBeforeBattle = _portableField.ActorWorldMatrix(playerKey);
                _playerPositionBeforeBattle = _portableField.ActorPosition(playerKey);
                _portableField.SetActorBasisTransform(playerKey, at, basis);
                FollowFaces();
                StandBattleUnit(playerKey, model);
                ArmBattleUnit(playerKey, weapons);
                continue;
            }
            // The unit is drawn with its body and wears its own model's face; it moves by its own model's motions.
            if (AddBattleActor(body, at, basis, face: $"{model}_face") is not { } id) continue;
            if (_rigs.ContainsKey(id)) StandBattleUnit(id, model);
            ArmBattleUnit(id, weapons);
        }
        FollowWeapons();
    }

    /// <summary>
    /// Puts one of the battle's own actors on the field, drawn with <paramref name="model"/> and given its skeleton's
    /// rig when it has one; null when the model is not installed or cannot be drawn. A <paramref name="carried"/> actor is
    /// placed by the unit holding it, so its motions move its bones and never the whole of it.
    /// </summary>
    private string? AddBattleActor(string model, Vector3 at, System.Numerics.Matrix4x4 basis, bool carried = false, string? lightSet = null, string? face = null)
    {
        if (_portableField == null || _catalog == null || !_catalog.HasAsset($"actor/{model}")) return null;
        var held = _catalog.Actor(model);
        string prefix = $"actor/{model}/";
        var textures = new Dictionary<string, RasterImage>(StringComparer.Ordinal);
        foreach (var surface in held.Surfaces)
            if (surface.TextureName.Length > 0 && !textures.ContainsKey(prefix + surface.TextureName))
                textures[prefix + surface.TextureName] = _loadImage!($"actor/{model}/{surface.TextureName}");
        // The U.M.N.'s models are drawn from both sides: the Procurator's headset letters face back from behind its head
        // and show beside its ears (longplay 3470 s).
        if (!_portableField.LoadModels(new[] { RetailModel.ToPortableModel(held.Surfaces, prefix, culled: lightSet != UmnLightSet, lightSet: lightSet) }, textures)) return null;
        string id = "battle" + _battleActors.Count;
        if (!_portableField.AddActor(id, _portableField.LoadedModels - 1, at, basis)) return null;
        _battleActors.Add(id);
        _portableField.SetActorBasisTransform(id, at, basis);
        if (lightSet != MenuLightSet) _actorBounds[id] = held.Bounds;
        if (Skeleton(model) is { } skeleton && new RetailRigState(skeleton, carried) is var rig && (!carried || rig.Bones > 0))
        {
            // A carried model whose skeleton has no bones (the VX's SWD21AG, robo bd00) is drawn whole, without a rig.
            _rigs[id] = rig;
            _portableField.BindActorRig(id, rig.BuildPortableRest());
        }
        // A character's face is a model of its own, worn with its body as the field's are.
        face ??= $"{model}_face";
        if (!carried && _catalog.HasAsset($"actor/{face}") && AddBattleActor(face, at, basis, carried: true, lightSet) is { } worn)
            _faceLinks.Add((id, worn));
        return id;
    }

    /// <summary>
    /// Hangs a battle unit's weapons on it (dataUnitFileLoadWep, ACT_setArms): each weapon's model is an actor of its
    /// own, held at the joint the unit's skeleton names for the weapon's accessory.
    /// </summary>
    private void ArmBattleUnit(string unit, IReadOnlyList<(string Model, int Accessory, bool Drawn)> weapons, string? lightSet = null)
    {
        if (!_rigs.TryGetValue(unit, out var rig)) return;
        foreach (var (model, accessory, drawn) in weapons)
            if (rig.AccessoryJoint(accessory) is var joint and >= 0 && AddBattleActor(model, Vector3.Zero, System.Numerics.Matrix4x4.Identity, carried: true, lightSet) is { } id)
            {
                _battleWeapons.Add((id, unit, joint));
                _weaponsDrawn[unit] = drawn;
                // The weapon stands in its own rest until a motion moves it, as a member's weapons do as it enters.
                if (_rigs.TryGetValue(id, out var resting)) { resting.Stop(); SyncRig(id, resting); }
            }
    }

    /// <summary>The battle's weapons: each one's actor, the unit's actor holding it, and the joint it is held at.</summary>
    private readonly List<(string Actor, string Unit, int Joint)> _battleWeapons = new();

    /// <summary>
    /// Whether battle unit <paramref name="unit"/> (its number among the party and then the enemies) has its weapons drawn,
    /// or null when it carries none.
    /// </summary>
    public bool? BattleWeaponsDrawn(int unit) =>
        unit >= 0 && unit < _battleUnits.Count && _battleUnits[unit] is { } held && _weaponsDrawn.TryGetValue(held.Actor, out bool drawn) ? drawn : null;

    /// <summary>Whether each armed unit's weapons are drawn, by the unit's actor.</summary>
    private readonly Dictionary<string, bool> _weaponsDrawn = new(StringComparer.Ordinal);

    /// <summary>
    /// The weapon cues of the motion each armed unit plays (scenarioMtd): the frames it draws its weapons at, the frames it
    /// puts them away at, and the frame the motion stood at when they were last looked at.
    /// </summary>
    private readonly Dictionary<string, (int[] Draws, int[] Stows, float Last)> _weaponCues = new(StringComparer.Ordinal);

    /// <summary>Puts each weapon where its unit's joint stands now, turned with it (a child actor follows its parent's joint).</summary>
    /// <summary>
    /// The Characters screen's model (MenuCharModelMain): the member's battle model standing in its battle stance at the
    /// left of the screen, drawn with the menu's own view over the backdrop and under the windows, as the retail clears
    /// the depth before drawing it (MenuModelDirectSendZClear). It is held in the camera's frame, shrunk toward the eye so
    /// it lies nearer than the backdrop's polygons while it looks as it would at its own distance.
    /// </summary>
    public void ShowMenuModel(int character, string model, IReadOnlyList<(string Model, int Accessory, bool Drawn)> weapons, int frames)
    {
        if (_portableField == null) return;
        if (_menuModel == null || _menuModelCharacter != character)
        {
            HideMenuModel();
            int before = _battleActors.Count;
            if (AddBattleActor(model, Vector3.Zero, System.Numerics.Matrix4x4.Identity, lightSet: MenuLightSet) is not { } id) return;
            _menuModel = id;
            _menuModelCharacter = character;
            _battleUnits.Add(null);
            if (_rigs.ContainsKey(id)) StandBattleUnit(id, model);
            ArmBattleUnit(id, weapons, MenuLightSet);
            foreach (string actor in _battleActors.Skip(before)) _portableField.SetActorCameraSpace(actor, true);
            // It stands in the menu's own motion for the member (MenuModelUnitActorSet's table at 0x4c3858, by the
            // retail's numbering of the characters, which this game's does not follow): the table's first motion made
            // for the model's skeleton, looped.
            if (_rigs.TryGetValue(id, out var rig) && _catalog?.MotionPack(RetailInstallation.MenuMotions) is { } bytes
                && new RetailMotion.Pack(bytes) is var menu
                && MenuMotionOf.Where(motion => motion < menu.Count && menu.Motions[motion] is { } fits && RetailJoint.SkeletonMatches(fits.Name, rig.Skeleton))
                    .Select(motion => menu.Motions[motion]).FirstOrDefault() is { } curve)
            {
                rig.Play(curve, -1, -1, 1f, loop: true);
                SyncRig(id, rig);
                _weaponCues.Remove(id);
                // Its weapons start afresh (MenuModelWeaponActorSet: ACT_initMotion, then ACT_setArms), held at their
                // joints at rest rather than in the battle's stance.
                foreach (var (weapon, holder, _) in _battleWeapons)
                    if (holder == id && _rigs.TryGetValue(weapon, out var resting)) { resting.Stop(); SyncRig(weapon, resting); }
            }
        }
        // The member stands with its feet at MenuModelFeet in the view (x right, y up, −z ahead), turned toward the right.
        // The feet are fitted to the menu's own 40° view; under the field's camera the member stands where that view
        // would show it, so it is set as much farther as the field's view is narrower.
        float wider = MathF.Tan(20f * MathF.PI / 180f) / MathF.Tan(Math.Clamp(_shownField, 1f, 179f) * MathF.PI / 360f);
        var feet = MenuModelFeet with { Z = MenuModelFeet.Z * wider };
        float shrink = CameraNear * 1.12f / -feet.Z;
        var frame = System.Numerics.Matrix4x4.CreateRotationY(MenuModelTurn) * System.Numerics.Matrix4x4.CreateScale(shrink);
        frame.Translation = feet * shrink;
        _cameraFrames[_menuModel] = frame;
        _portableField.SetActorBasisTransform(_menuModel, frame.Translation, frame with { M41 = 0f, M42 = 0f, M43 = 0f });
        // The menu lights its model with its own lights (MenuModelUnitActorSet, the table at 0x4c3880), set in the menu's
        // view; the model is held in the field camera's frame, so the lights are turned into the world by that camera.
        var ahead = Vector3.Normalize(_portableField.CameraTarget - _portableField.CameraEye);
        var right = Vector3.Normalize(Vector3.Cross(ahead, Vector3.UnitY));
        var up = Vector3.Cross(right, ahead);
        var turned = MenuLightDirections.Select(d => Vector3.Normalize(right * d.X + up * d.Y - ahead * d.Z)).ToArray();
        _portableField.SetVertexLight(new PortableVertexLight(MenuLightAmbient, turned, MenuLightColours, NormalStep: 0f, ShadeStep: 0f, Limit: 255f / 128f, ColourLimit: true), MenuLightSet);
        // It fades in once loaded (MenuModelUnitOpen with type 2, ModelDrawTypeOpen01: a tenth more opaque each step at 30
        // Hz), and its weapons after it once their own loading task is done (tskMenuModelWeaponTaskMain). The waits are the
        // retail's loading times, as the longplay shows them (1602.67 s screen, 1604.45 s body, 1604.88 s case).
        float Shown(int wait) => Math.Clamp(MathF.Floor((frames - wait) / 2f) / MenuFadeSteps, 0f, 1f);
        float body = Shown(MenuModelWait), armed = Shown(MenuWeaponWait);
        _portableField.SetActorColour(_menuModel, new System.Numerics.Vector4(1f, 1f, 1f, body));
        _portableField.SetActorVisible(_menuModel, body > 0f);
        foreach (var (member, face) in _faceLinks)
            if (member == _menuModel) _portableField.SetActorColour(face, new System.Numerics.Vector4(1f, 1f, 1f, body));
        FollowWeapons();
        foreach (var (weapon, holder, _) in _battleWeapons)
            if (holder == _menuModel)
            {
                _portableField.SetActorColour(weapon, new System.Numerics.Vector4(1f, 1f, 1f, armed));
                if (armed <= 0f) _portableField.SetActorVisible(weapon, false);
            }
    }

    /// <summary>
    /// The U.M.N.'s Procurator, U-Kun (MenuModelCreate 0x1d, robo/etc/ukn_g), standing at <paramref name="at"/> in the
    /// U.M.N., turned <paramref name="turn"/> about y and grown <paramref name="size"/> times, seen through the U.M.N.'s
    /// <paramref name="view"/> with its <paramref name="fieldOfView"/>. It stands in the first of its motions, lit by its own
    /// lights (LocalLightSet, the table at 0xa120f0: the ambient at 0xa120f0, the three colours at 0xa12100, 0xa12110
    /// and 0xa12120, the three directions at 0xa12130, 0xa12140 and 0xa12150, in the U.M.N.'s world), and fades in over
    /// <paramref name="frames"/> as the Characters screen's model does (MenuModelUnitOpen type 2).
    /// </summary>
    public void ShowUmnModel(System.Numerics.Matrix4x4 view, Vector3 at, float turn, float size, float fieldOfView, int frames)
    {
        if (_portableField == null) return;
        if (_umnModel == null)
        {
            if (AddBattleActor(UmnModel, Vector3.Zero, System.Numerics.Matrix4x4.Identity, lightSet: UmnLightSet) is not { } id) return;
            _umnModel = id;
            _portableField.SetActorCameraSpace(id, true);
            if (_rigs.TryGetValue(id, out var rig) && _catalog?.MotionPack(UmnMotions) is { } bytes
                && new RetailMotion.Pack(bytes) is { Count: > 0 } pack && pack.Motions[0] is { } curve)
            {
                rig.Play(curve, -1, -1, 1f, loop: true);
                SyncRig(id, rig);
            }
        }
        if (!PlaceUmnActor(_umnModel, view, at, turn, size, fieldOfView)) { _portableField.SetActorVisible(_umnModel, false); return; }
        var ahead = Vector3.Normalize(_portableField.CameraTarget - _portableField.CameraEye);
        var right = Vector3.Normalize(Vector3.Cross(ahead, Vector3.UnitY));
        var up = Vector3.Cross(right, ahead);
        var turned = UmnLightDirections.Select(d => Vector3.TransformNormal(d, view)).Select(d => Vector3.Normalize(right * d.X + up * d.Y - ahead * d.Z)).ToArray();
        _portableField.SetVertexLight(new PortableVertexLight(UmnLightAmbient, turned, UmnLightColours, NormalStep: 0f, ShadeStep: 0f, Limit: 255f / 128f, ColourLimit: true), UmnLightSet);
        // Once the still of the field has faded from the screen's corners too (0x80 at 2 a frame), the U.M.N. draws only
        // its own world: the field's actors are put out of sight, as the retail no longer draws the field.
        if (!_umnCovered && frames >= UmnStillFrames)
        {
            _umnCovered = true;
            string player = _playerId.ToString();
            _umnPlayerShown = _portableField.HasActor(player) && _portableField.ActorVisible(player);
            if (_umnPlayerShown) _portableField.SetActorVisible(player, false);
            ApplyActors();
            // The place's own map too: it lies under the U.M.N.'s cube, and the ground about the camera is nearer than the
            // cube's depth, so it would show through it (the retail's cube alone is under the U.M.N., longplay 3497 s).
            ApplyStageVisibility();
            // The field's effects too: their pieces are drawn again as the field steps on once the U.M.N. closes.
            foreach (var effect in _effects.Values)
            {
                _portableField.ClearEffectBillboards(effect.GroupId);
                effect.Sim.HideScreen(_portableField, effect.GroupId);
            }
        }
        float shown = Math.Clamp(MathF.Floor(frames / 2f) / MenuFadeSteps, 0f, 1f);
        _portableField.SetActorColour(_umnModel, new System.Numerics.Vector4(1f, 1f, 1f, shown));
        _portableField.SetActorVisible(_umnModel, shown > 0f);
    }

    /// <summary>
    /// Holds a U.M.N. actor in the camera's frame as the Characters screen's model is: where the U.M.N.'s view shows it,
    /// shrunk toward the eye so it stands in front of the cube, and set as much farther as the field's view is narrower.
    /// False when it stands behind the eye or has no size.
    /// </summary>
    private bool PlaceUmnActor(string id, System.Numerics.Matrix4x4 view, Vector3 at, float turn, float size, float fieldOfView)
    {
        // It turns and grows about its navel, not its root (MenuModelNavelMove: the root stands at P − R·S·P): where its
        // first joint stands in the model as it is first drawn (tskMenuModelTaskMain copies it once): the Procurator's
        // hangs beside its body, so it stands aside and nearer as it turns and shrinks; and the place is the retail's,
        // whose y is up (the U.M.N.'s own lights point up, and its talk camera stands above the models).
        var turned = System.Numerics.Matrix4x4.CreateRotationY(turn) * System.Numerics.Matrix4x4.CreateScale(size);
        if (!_umnNavels.TryGetValue(id, out var navel))
        {
            navel = _rigs.TryGetValue(id, out var rig) && rig.Bones > 0 ? rig.WorldPose(0).Origin : Vector3.Zero;
            _umnNavels[id] = navel;
        }
        // Its navel stays where the model was first drawn, at the place plus its own navel, so the model turns and
        // grows about it and its root stands at P − R·S·P from the place (MenuModelNavelMove). The matrices are
        // row-vector, as the engine reads them: the model is turned first, then set at the place, then seen.
        var placed = turned * System.Numerics.Matrix4x4.CreateTranslation(navel - Vector3.Transform(navel, turned) + at)
            * view;
        float wider = MathF.Tan(fieldOfView / 2f) / MathF.Tan(Math.Clamp(_shownField, 1f, 179f) * MathF.PI / 360f);
        var seen = placed.Translation with { Z = placed.Translation.Z * wider };
        if (seen.Z >= -0.01f || size <= 0.001f) return false;
        float shrink = CameraNear * 1.4f / -seen.Z;
        var frame = placed with { M41 = 0f, M42 = 0f, M43 = 0f } * System.Numerics.Matrix4x4.CreateScale(shrink);
        // The engine reads a matrix the way System.Numerics writes it: the basis's axes are the matrix's rows, so
        // the frame is handed over as it stands (GodotPortableFieldPresentation's SetActorBasisTransform).
        _portableField!.SetActorBasisTransform(id, seen * shrink, frame);
        // Its face follows it in the camera's frame.
        _cameraFrames[id] = frame with { M41 = seen.X * shrink, M42 = seen.Y * shrink, M43 = seen.Z * shrink };
        _umnPlaced[id] = (placed.Translation, seen, shrink);
        return true;
    }

    /// <summary>
    /// Where each U.M.N. actor was last held: its place in the U.M.N.'s view, where it is drawn in the camera's frame
    /// (as far again as the field's view is narrower) and how far it is shrunk toward the eye.
    /// </summary>
    private readonly Dictionary<string, (Vector3 Place, Vector3 Seen, float Shrink)> _umnPlaced = new();

    /// <summary>Each U.M.N. actor's navel, taken as it is first drawn.</summary>
    private readonly Dictionary<string, Vector3> _umnNavels = new();

    /// <summary>The U.M.N.'s camera and where its models were last held, for the render harness to read.</summary>
    public string UmnDiagnostic()
    {
        var parts = new List<string> { $"field={_shownField} near={_shownNear}" };
        foreach (var (id, held) in _umnPlaced)
            parts.Add($"{id} place={held.Place} seen={held.Seen} shrink={held.Shrink}");
        foreach (var (id, navel) in _umnNavels)
            parts.Add($"{id} navel={navel}" + (_rigs.TryGetValue(id, out var rig) && rig.Bones > 0 ? $" rest={rig.Rest(0).Origin}" : ""));
        return string.Join(" | ", parts);
    }

    /// <summary>
    /// Shows a talk close-up <paramref name="name"/>: the Procurator, or Shion with her face, seen through
    /// <paramref name="camera"/> (its frame in the U.M.N.'s space) as <paramref name="pixels"/> with
    /// <paramref name="fovDegrees"/> across their height. The camera is held as its model is, about the model's place in
    /// the U.M.N.'s view, so it sees the model as drawn.
    /// </summary>
    public bool ShowUmnPanel(string name, bool shion, System.Numerics.Matrix4x4 umnView, System.Numerics.Matrix4x4 camera, float fovDegrees, System.Numerics.Vector2 pixels)
    {
        if (_portableField == null || (shion ? _umnShion : _umnModel) is not { } id || !_umnPlaced.TryGetValue(id, out var held)
            || _portableField.GetCameraView() is not { } eye || !_portableField.ActorVisible(id)) return false;
        var seen = camera * umnView;
        Vector3 Drawn(Vector3 at) => held.Seen * held.Shrink + (at - held.Place) * held.Shrink;
        var from = Drawn(seen.Translation);
        var ahead = Vector3.Normalize(-new Vector3(seen.M31, seen.M32, seen.M33));
        var up = Vector3.Normalize(new Vector3(seen.M21, seen.M22, seen.M23));
        var actors = _faceLinks.Where(link => link.Item1 == id).Select(link => link.Item2).Prepend(id).ToList();
        return _portableField.ShowCameraView(name, actors, Vector3.Transform(from, eye.WorldMatrix), Vector3.Transform(from + ahead * held.Shrink, eye.WorldMatrix),
            Vector3.TransformNormal(up, eye.WorldMatrix), fovDegrees, 0.01f * held.Shrink, 100f * held.Shrink, pixels);
    }

    /// <summary>Takes the talk's close-ups away.</summary>
    public void HideUmnPanels(params string[] names)
    {
        foreach (string name in names) _portableField?.HideCameraView(name);
    }

    /// <summary>
    /// Shion in the U.M.N.'s talk (MenuModelCreate 3, her battle model <paramref name="model"/>), standing at
    /// <paramref name="at"/> in the menu's motion for her, lit as the Procurator is and as opaque as <paramref name="shown"/>.
    /// </summary>
    public void ShowUmnShion(string model, System.Numerics.Matrix4x4 view, Vector3 at, float turn, float size, float fieldOfView, float shown)
    {
        if (_portableField == null || _umnModel == null) return;
        if (_umnShion == null)
        {
            int before = _battleActors.Count;
            if (AddBattleActor(model, Vector3.Zero, System.Numerics.Matrix4x4.Identity, lightSet: UmnLightSet) is not { } id) return;
            _umnShion = id;
            _battleUnits.Add(null);
            foreach (string actor in _battleActors.Skip(before)) _portableField.SetActorCameraSpace(actor, true);
            if (_rigs.TryGetValue(id, out var rig) && _catalog?.MotionPack(RetailInstallation.MenuMotions) is { } bytes
                && new RetailMotion.Pack(bytes) is var menu
                && MenuMotionOf.Where(motion => motion < menu.Count && menu.Motions[motion] is { } fits && RetailJoint.SkeletonMatches(fits.Name, rig.Skeleton))
                    .Select(motion => menu.Motions[motion]).FirstOrDefault() is { } curve)
            {
                rig.Play(curve, -1, -1, 1f, loop: true);
                SyncRig(id, rig);
            }
        }
        bool visible = shown > 0f && PlaceUmnActor(_umnShion, view, at, turn, size, fieldOfView);
        _portableField.SetActorVisible(_umnShion, visible);
        _portableField.SetActorColour(_umnShion, new System.Numerics.Vector4(1f, 1f, 1f, shown));
        foreach (var (member, face) in _faceLinks)
            if (member == _umnShion) { _portableField.SetActorColour(face, new System.Numerics.Vector4(1f, 1f, 1f, shown)); _portableField.SetActorVisible(face, visible); }
    }

    /// <summary>Takes Shion out of the U.M.N.</summary>
    public void HideUmnShion()
    {
        if (_umnShion is not { } id || _portableField == null) return;
        var leaving = _faceLinks.Where(link => link.Item1 == id).Select(link => link.Item2).Append(id).ToList();
        _faceLinks.RemoveAll(link => leaving.Contains(link.Item1));
        foreach (string actor in leaving)
        {
            _rigs.Remove(actor);
            _umnNavels.Remove(actor);
            _umnPlaced.Remove(actor);
            _portableField.RemoveActor(actor);
            _battleActors.Remove(actor);
        }
        _umnShion = null;
    }

    private string? _umnShion;

    /// <summary>Takes the U.M.N.'s Procurator away.</summary>
    public void HideUmnModel()
    {
        HideUmnShion();
        if (_umnModel is not { } id || _portableField == null) return;
        _rigs.Remove(id);
        _umnNavels.Remove(id);
        _umnPlaced.Remove(id);
        _portableField.RemoveActor(id);
        _battleActors.Remove(id);
        _portableField.SetVertexLight(null, UmnLightSet);
        _umnModel = null;
        if (_umnCovered)
        {
            _umnCovered = false;
            if (_umnPlayerShown) _portableField.SetActorVisible(_playerId.ToString(), true);
            ApplyActors();
            ApplyStageVisibility();
        }
    }

    private string? _umnModel;

    /// <summary>Whether the U.M.N. covers the whole screen, the field's actors out of sight, and the frames until it does.</summary>
    private bool _umnCovered, _umnPlayerShown;
    private const int UmnStillFrames = 64;
    /// <summary>
    /// The U.M.N.'s Procurator: the menus' model 0x2201, which MenuFileNameGet names ukunS (the one in its headset; the
    /// field's ukn_g has none), moving in ukn_g's motions.
    /// </summary>
    private const string UmnModel = "robo/etc/ukunS", UmnMotions = "ukn_g", UmnLightSet = "umn";
    private static readonly Vector3 UmnLightAmbient = new(0.3f);
    private static readonly Vector3[] UmnLightColours = { new(0.55f), new(0.35f), new(0.55f) };
    private static readonly Vector3[] UmnLightDirections = { new(0.171f, 0.023f, -0.985f), new(0.688f, 0.643f, 0.336f), new(-0.156f, 0.022f, 0.988f) };

    /// <summary>The steps of the menu model's fade, and the frames the model and its weapons wait before they fade in.</summary>
    private const int MenuFadeSteps = 10, MenuModelWait = 107, MenuWeaponWait = 133;

    /// <summary>Takes the Characters screen's model and its weapons away.</summary>
    public void HideMenuModel()
    {
        if (_menuModel is not { } id || _portableField == null) return;
        var leaving = _battleWeapons.Where(w => w.Unit == id).Select(w => w.Actor)
            .Concat(_faceLinks.Where(link => link.Item1 == id).Select(link => link.Item2)).Append(id).ToList();
        _faceLinks.RemoveAll(link => leaving.Contains(link.Item1));
        foreach (string actor in leaving)
        {
            _rigs.Remove(actor);
            _portableField.RemoveActor(actor);
            _battleActors.Remove(actor);
            _weaponsDrawn.Remove(actor);
            _weaponCues.Remove(actor);
            _battleModels.Remove(actor);
            _cameraFrames.Remove(actor);
        }
        _battleWeapons.RemoveAll(w => w.Unit == id);
        _battleUnits.RemoveAll(unit => unit?.Actor == id);
        _portableField.SetVertexLight(null, MenuLightSet);
        _menuModel = null;
        _menuModelCharacter = 0;
    }

    /// <summary>Where the Characters screen's member stands in the view, and how far it is turned, fitted to the longplay (1606 s).</summary>
    private static readonly Vector3 MenuModelFeet = new(-0.44f, -0.94f, -2.35f);
    private const float MenuModelTurn = 0.25f;

    /// <summary>The light set the Characters screen's model is lit by.</summary>
    private const string MenuLightSet = "menu";

    /// <summary>The menu model's ambient light, and its three parallel lights' colours and directions (toward the light).</summary>
    private static readonly Vector3 MenuLightAmbient = new(0.245f);
    private static readonly Vector3[] MenuLightColours = { new(0.8f, 0.74f, 0.65f), new(0.755f, 0.7f, 0.68f), new(0.6f, 0.58f, 0.72f) };
    private static readonly Vector3[] MenuLightDirections = { new(0.553f, 0.551f, -0.361f), new(-0.562f, 0.23f, -0.795f), new(0.725f, -0.001f, 0.688f) };

    /// <summary>Each character's motion among the menu's, by the retail's numbering (chaos, KOS-MOS, Shion, …).</summary>
    private static readonly int[] MenuMotionOf = { 6, 2, 0, 0, 9, 7, 8, 0, 0, 10, 11 };

    private string? _menuModel;
    private int _menuModelCharacter;

    /// <summary>The frames of the actors held in the camera's frame, which their weapons follow in place of their world placement.</summary>
    private readonly Dictionary<string, System.Numerics.Matrix4x4> _cameraFrames = new();

    private void FollowWeapons()
    {
        if (_portableField == null) return;
        foreach (var (unit, (draws, stows, last)) in _weaponCues.ToList())
        {
            if (!_rigs.TryGetValue(unit, out var cued)) continue;
            float now = cued.Frame;
            bool Crossed(int frame) => now < last ? frame <= now : frame > last && frame <= now;
            if (draws.Any(Crossed)) _weaponsDrawn[unit] = true;
            if (stows.Any(Crossed)) _weaponsDrawn[unit] = false;
            _weaponCues[unit] = (draws, stows, now);
        }
        foreach (var (actor, unit, joint) in _battleWeapons)
        {
            if (!_rigs.TryGetValue(unit, out var rig)) continue;
            var m = _cameraFrames.TryGetValue(unit, out var held) ? held : _portableField.ActorWorldMatrix(unit);
            var holder = new RetailJoint.JointTransform(
                new RetailJoint.JointBasis(new Vector3(m.M11, m.M12, m.M13), new Vector3(m.M21, m.M22, m.M23), new Vector3(m.M31, m.M32, m.M33)),
                new Vector3(m.M41, m.M42, m.M43));
            // The weapon hangs from its joint whatever its own motion does (JC_setParent writes the joint over the weapon's
            // root): the longplay's Lightning Blast swings Shion's case up beside her with her hand (945.6 s).
            var place = holder * rig.JointPose(joint);
            var b = place.Basis;
            _portableField.SetActorBasisTransform(actor, place.Origin,
                new System.Numerics.Matrix4x4(b.X.X, b.X.Y, b.X.Z, 0f, b.Y.X, b.Y.Y, b.Y.Z, 0f, b.Z.X, b.Z.Y, b.Z.Z, 0f, 0f, 0f, 0f, 1f));
            _portableField.SetActorVisible(actor, _portableField.ActorVisible(unit) && _weaponsDrawn.GetValueOrDefault(unit));
        }
    }

    /// <summary>Each battle unit's actor and battle motion pack, by its number among the party and then the enemies.</summary>
    private readonly List<(string Actor, RetailMotion.Pack Pack)?> _battleUnits = new();

    /// <summary>Gives the battle's latest unit its battle pack and stands it in the pack's first motion, looping.</summary>
    /// <summary>The model each battle unit's actor is drawn with, for its motions' timing.</summary>
    private readonly Dictionary<string, string> _battleModels = new(StringComparer.Ordinal);

    private void StandBattleUnit(string actor, string model, int? unit = null)
    {
        _battleModels[actor] = model;
        if (_catalog?.BattleMotionPack(model) is not { } bytes || new RetailMotion.Pack(bytes) is not { Count: > 0 } pack) return;
        int at = unit ?? _battleUnits.Count - 1;
        _battleUnits[at] = (actor, pack);
        PlayBattleMotion(at, 1, loop: true);
    }

    /// <summary>The actors battle units were drawn with before they changed, by the unit and the model, to stand again when they change back.</summary>
    private readonly Dictionary<(int Unit, string Model), (string Actor, RetailMotion.Pack Pack)> _changedOut = new();

    /// <summary>
    /// Draws battle unit <paramref name="unit"/> as another (unitCmdUnitChange: a member calling its A.G.W.S. or leaving
    /// it): its actor is put out of sight and <paramref name="model"/>'s stands at <paramref name="at"/> in the battle's
    /// space, facing the enemies, with <paramref name="weapons"/>; an actor it was drawn with before comes back.
    /// </summary>
    public void ChangeBattleUnit(int unit, string model, Vector3 at, IReadOnlyList<(string Model, int Accessory, bool Drawn)> weapons)
    {
        if (_portableField == null || unit < 0 || unit >= _battleUnits.Count || _battleUnits[unit] is not { } held) return;
        _portableField.SetActorVisible(held.Actor, false);
        _changedOut[(unit, _battleModels.GetValueOrDefault(held.Actor, ""))] = held;
        var (centre, toward) = BattleFrame();
        var spot = centre + toward * at.X + new Vector3(toward.Z, 0f, -toward.X) * at.Z;
        var rot = RetailJoint.JointBasis.RotationY(MathF.Atan2(toward.X, toward.Z));
        var basis = new System.Numerics.Matrix4x4(rot.X.X, rot.X.Y, rot.X.Z, 0f, rot.Y.X, rot.Y.Y, rot.Y.Z, 0f, rot.Z.X, rot.Z.Y, rot.Z.Z, 0f, 0f, 0f, 0f, 1f);
        _battleFacings.Remove(held.Actor);
        if (_changedOut.Remove((unit, model), out var back))
        {
            _battleUnits[unit] = back;
            _portableField.SetActorBasisTransform(back.Actor, spot, basis);
            _portableField.SetActorVisible(back.Actor, true);
            PlayBattleMotion(unit, 1, loop: true);
            return;
        }
        if (AddBattleActor(model, spot, basis) is not { } id) return;
        if (_rigs.ContainsKey(id)) StandBattleUnit(id, model, unit);
        else _battleUnits[unit] = null;
        ArmBattleUnit(id, weapons);
    }

    /// <summary>
    /// Turns battle unit <paramref name="unit"/> to face battle unit <paramref name="toward"/> where it stands (unitCmdTurn),
    /// or, with -1, back the way it faced before it first turned.
    /// </summary>
    public void TurnBattleUnit(int unit, int toward)
    {
        if (_portableField == null || unit < 0 || unit >= _battleUnits.Count || _battleUnits[unit] is not { } held) return;
        var at = _portableField.ActorPosition(held.Actor);
        if (toward < 0)
        {
            if (_battleFacings.Remove(held.Actor, out var before)) _portableField.SetActorBasisTransform(held.Actor, at, before);
            return;
        }
        if (toward >= _battleUnits.Count || _battleUnits[toward] is not { } faced || toward == unit) return;
        var along = _portableField.ActorPosition(faced.Actor) - at;
        if (along.X * along.X + along.Z * along.Z < 1e-6f) return;
        var frame = _portableField.ActorWorldMatrix(held.Actor);
        _battleFacings.TryAdd(held.Actor, frame with { M41 = 0f, M42 = 0f, M43 = 0f });
        var rot = RetailJoint.JointBasis.RotationY(MathF.Atan2(along.X, along.Z));
        _portableField.SetActorBasisTransform(held.Actor, at,
            new System.Numerics.Matrix4x4(rot.X.X, rot.X.Y, rot.X.Z, 0f, rot.Y.X, rot.Y.Y, rot.Y.Z, 0f, rot.Z.X, rot.Z.Y, rot.Z.Z, 0f, 0f, 0f, 0f, 1f));
    }

    /// <summary>
    /// Stands battle unit <paramref name="unit"/> at <paramref name="at"/> in the battle's own space (x toward the
    /// enemies, y up, z across), keeping the way it faces: a unit moving to its target (unitCmdMoveCha) and back.
    /// </summary>
    public void MoveBattleUnit(int unit, Vector3 at)
    {
        if (_portableField == null || unit < 0 || unit >= _battleUnits.Count || _battleUnits[unit] is not { } held) return;
        var (centre, toward) = BattleFrame();
        var across = new Vector3(toward.Z, 0f, -toward.X);
        var frame = _portableField.ActorWorldMatrix(held.Actor);
        _portableField.SetActorBasisTransform(held.Actor, centre + toward * at.X + Vector3.UnitY * at.Y + across * at.Z,
            frame with { M41 = 0f, M42 = 0f, M43 = 0f });
    }

    /// <summary>The specials' own motion packs, by name, as they are first played.</summary>
    private readonly Dictionary<string, RetailMotion.Pack?> _specialPacks = new(StringComparer.Ordinal);

    /// <summary>The way each turned battle unit faced at its place, by its actor.</summary>
    private readonly Dictionary<string, System.Numerics.Matrix4x4> _battleFacings = new(StringComparer.Ordinal);

    /// <summary>
    /// Brings a battle unit onto the field or takes it off: at once (a member's entry), or fading (<paramref name="fades"/>):
    /// unitTelIn shows it wholly clear and makes it a tenth more opaque a step, unitTelOut a tenth less until it is gone
    /// and then hides it (the step unitCreate gives every unit, 0.1, at the battle's 30 steps a second): the longplay's
    /// Shion fades from the field in a third of a second as she boards the VX, and the VX in as long (2346.3, 2348.7 s).
    /// </summary>
    public void ShowBattleUnit(int unit, bool shown, bool fades = false)
    {
        if (_portableField == null || unit < 0 || unit >= _battleUnits.Count || _battleUnits[unit] is not { } held) return;
        if (!fades)
        {
            _unitFades.Remove(held.Actor);
            ShareBattleActor(held.Actor, 1f);
            _portableField.SetActorVisible(held.Actor, shown);
            return;
        }
        float share = shown ? 0f : _unitFades.TryGetValue(held.Actor, out var fading) ? fading.Share : 1f;
        _unitFades[held.Actor] = (shown, share, 0);
        ShareBattleActor(held.Actor, share);
        if (shown) _portableField.SetActorVisible(held.Actor, true);
    }

    /// <summary>The battle units fading in or out, by their actor: which way, how opaque, and the frames gone.</summary>
    private readonly Dictionary<string, (bool In, float Share, int Frames)> _unitFades = new(StringComparer.Ordinal);

    /// <summary>The share of opacity a fading unit gains or loses a step (unitCreate's 0xd0).</summary>
    private const float UnitFadeStep = 0.1f;

    /// <summary>Steps the fading battle units, a tenth every other frame (the battle's 30 steps a second).</summary>
    public void StepBattleFades()
    {
        if (_portableField == null) return;
        foreach (var (actor, (fadingIn, share, frames)) in _unitFades.ToArray())
        {
            float next = (frames + 1) % 2 == 0 ? Math.Clamp(share + (fadingIn ? UnitFadeStep : -UnitFadeStep), 0f, 1f) : share;
            ShareBattleActor(actor, next);
            if (fadingIn ? next < 1f : next > 0f) { _unitFades[actor] = (fadingIn, next, frames + 1); continue; }
            _unitFades.Remove(actor);
            if (fadingIn) continue;
            _portableField.SetActorVisible(actor, false);
            ShareBattleActor(actor, 1f);
        }
    }

    /// <summary>Draws a battle unit, its face and the weapons it holds at <paramref name="share"/> of their opacity.</summary>
    private void ShareBattleActor(string actor, float share)
    {
        var colour = new System.Numerics.Vector4(1f, 1f, 1f, share);
        _portableField!.SetActorColour(actor, colour);
        foreach (var (body, face) in _faceLinks) if (body == actor) _portableField.SetActorColour(face, colour);
        foreach (var (weapon, holder, _) in _battleWeapons) if (holder == actor) _portableField.SetActorColour(weapon, colour);
    }

    /// <summary>
    /// Plays a battle unit's motion (unitMotSet): number <paramref name="motion"/> of its battle pack, from 1, when the
    /// pack's motion moves the unit's own skeleton. The pack is the model's own (dataUnitFileLoad), and a motion may
    /// carry an older name for the skeleton (the Attack Drone's FEMA001 moves by UTMA003): one moving as many joints
    /// as the skeleton's body has moves it. Its weapons play motion <paramref name="weapon"/> of the same pack with it,
    /// when it names one that moves their skeleton; <see cref="BattleSession.WeaponsAtRest"/> puts them back at rest in the hand.
    /// A special plays from a pack of its own (<paramref name="pack"/>, as shio_sp1), loaded beside the unit's.
    /// </summary>
    /// <summary>
    /// Plays motion <paramref name="motion"/> of battle unit <paramref name="unit"/>'s pack on its face (unitFaceMotSet),
    /// whose skeleton the face motions are made for; a face holds the last frame of a motion that does not loop.
    /// </summary>
    public void PlayBattleFace(int unit, int motion, bool loop)
    {
        if (unit < 0 || unit >= _battleUnits.Count || _battleUnits[unit] is not { } held || held.Pack is not { } motions) return;
        if (motion < 1 || motion > motions.Count || motions.Motions[motion - 1] is not { } curve) return;
        foreach (var (body, face) in _faceLinks)
            if (body == held.Actor && _rigs.TryGetValue(face, out var rig) && RetailJoint.SkeletonMatches(curve.Name, rig.Skeleton))
            {
                rig.Play(curve, -1, -1, 1f, loop, hold: true);
                SyncRig(face, rig);
            }
    }

    public void PlayBattleMotion(int unit, int motion, bool loop, int weapon = 0, string? pack = null)
    {
        if (unit < 0 || unit >= _battleUnits.Count || _battleUnits[unit] is not { } held) return;
        var motions = held.Pack;
        if (pack != null)
        {
            if (!_specialPacks.TryGetValue(pack, out var loaded))
                _specialPacks[pack] = loaded = _catalog?.BattleMotionPack(pack) is { } bytes ? new RetailMotion.Pack(bytes) : null;
            if (loaded == null) return;
            motions = loaded;
        }
        if (motion < 1 || motion > motions.Count) return;
        if (!_rigs.TryGetValue(held.Actor, out var rig) || motions.Motions[motion - 1] is not { } curve
            || !RetailJoint.SkeletonMatches(curve.Name, rig.Skeleton) && curve.Joints.Count != rig.Body) return;
        rig.Play(curve, -1, -1, 1f, loop);
        SyncRig(held.Actor, rig);
        if (_weaponsDrawn.ContainsKey(held.Actor) && (pack ?? _battleModels.GetValueOrDefault(held.Actor)) is { } model
            && _catalog?.BattleMotionTiming(model, motion) is { } timing)
            _weaponCues[held.Actor] = (timing.Draws, timing.Stows, -1f);
        else _weaponCues.Remove(held.Actor);
        if (weapon == BattleSession.WeaponsAtRest)
            foreach (var (actor, holder, _) in _battleWeapons)
                if (holder == held.Actor && _rigs.TryGetValue(actor, out var resting)) { resting.Stop(); SyncRig(actor, resting); }
        if (weapon < 1 || weapon > motions.Count || motions.Motions[weapon - 1] is not { } carried) return;
        foreach (var (actor, holder, _) in _battleWeapons)
            if (holder == held.Actor && _rigs.TryGetValue(actor, out var weaponRig) && RetailJoint.SkeletonMatches(carried.Name, weaponRig.Skeleton))
            {
                weaponRig.Play(carried, -1, -1, 1f, loop);
                SyncRig(actor, weaponRig);
            }
    }

    /// <summary>
    /// Plays effect <paramref name="number"/> (the effect table's numbering) where battle unit <paramref name="target"/>
    /// stands, turned the way battle unit <paramref name="source"/> faces (sefCreateEffect, as scenarioEffCall starts it
    /// with the user and the unit it reaches).
    /// </summary>
    public void PlayBattleEffect(int number, int source, int target, int targetSize)
    {
        if (_portableField == null || _catalog?.Effect(number) is not { } definition) return;
        if (target < 0 || target >= _battleUnits.Count || _battleUnits[target] is not { } reached) return;
        string? caster = source >= 0 && source < _battleUnits.Count && _battleUnits[source] is { } user ? user.Actor : null;
        string aimed = reached.Actor;
        int size = targetSize;
        // The effect counts its points in the world (sefGetPoint): from the user (0x100, and its points from 0x101),
        // from the unit it reaches (0x200, and its points from 0x201), or from the user's weapon (0x400). The longplay's
        // Firecracker (c_so02) bursts on the Drone it reaches from 0x200 and smokes from Shion's case at 0x104. A point
        // below 4 names no unit (sefGetPoint): it stands in the effect's own space, which a battle sets at _zeroPos, unturned
        // (scCreateTask, sefCreateScheduler2): the battle's own middle, in its axes (x toward the enemies, y up, z across).
        System.Numerics.Matrix4x4? Anchor(int mode)
        {
            if (mode is >= 0 and < 4 && _battleFrame is var (centre, toward))
            {
                var across = new Vector3(toward.Z, 0f, -toward.X);
                return new System.Numerics.Matrix4x4(toward.X, toward.Y, toward.Z, 0f, 0f, 1f, 0f, 0f, across.X, across.Y, across.Z, 0f, centre.X, centre.Y, centre.Z, 1f);
            }
            // 0x211 is the middle of the unit reached, a higher point on a large one.
            if (mode == 0x211) mode = size < 2 ? 0x210 : 0x20f;
            // A point from 0x400 is one on the user's weapon (sefGetWeaponPosition): the weapon's own accessory.
            if (mode is >= 0x400 and < 0x800 && caster != null)
            {
                string? weapon = _battleWeapons.Where(held => held.Unit == caster).Select(held => held.Actor).FirstOrDefault();
                var weaponFrame = _portableField!.ActorWorldMatrix(weapon ?? caster);
                if (weapon != null) weaponFrame.Translation = NullPoint(weapon, mode - 0x400);
                return weaponFrame;
            }
            string? actor = mode is >= 0x100 and < 0x200 ? caster : mode is >= 0x200 and < 0x300 ? aimed : null;
            if (actor == null) return _portableField!.ActorWorldMatrix(aimed);
            var frame = _portableField!.ActorWorldMatrix(actor);
            int point = mode & 0xff;
            if (point == 0) return frame;
            frame.Translation = NullPoint(actor, point - 1 + 8);
            return frame;
        }
        var effect = new Effect
        {
            Id = number,
            GroupId = $"battle_effect_{number}_{_effectCounter++}",
            Sim = new EffectSimulation { Definition = definition, Anchor = Anchor, AnchorUnit = 0.1f, Turn = Anchor(0) is { } axes ? axes with { Translation = System.Numerics.Vector3.Zero } : System.Numerics.Matrix4x4.Identity },
            Battle = true,
            Called = true,
            Shown = true,
            LitActors = caster != null ? new[] { caster, aimed } : new[] { aimed },
        };
        effect.Sim.Rewind();
        effect.Sim.Shown = true;
        if (_catalog.Dims(number)) { effect.Dims = true; _dimming = 1; }
        var key = new object();
        _effects[key] = effect;
        _battleEffects.Add(key);
    }

    /// <summary>
    /// A point on an actor (sefGetNullPosition, sefGetWeaponPosition): the place of one of its accessories, or twenty
    /// hundredths above its feet when it has none. A unit's points are its accessories from the eighth; a weapon's are its
    /// accessories from the first.
    /// </summary>
    private Vector3 NullPoint(string actor, int accessory)
    {
        var frame = _portableField!.ActorWorldMatrix(actor);
        return _rigs.TryGetValue(actor, out var rig) && rig.AccessoryJoint(accessory) is >= 0 and var joint
            ? (new RetailJoint.JointTransform(
                new RetailJoint.JointBasis(new Vector3(frame.M11, frame.M12, frame.M13), new Vector3(frame.M21, frame.M22, frame.M23), new Vector3(frame.M31, frame.M32, frame.M33)),
                new Vector3(frame.M41, frame.M42, frame.M43)) * rig.JointPose(joint)).Origin
            : Vector3.Transform(new Vector3(0f, 20f * EffectDefinition.Hundredth, 0f), frame);
    }

    /// <summary>The light each battle unit an effect lights takes this step: the way toward the light, and its colour.</summary>
    private readonly Dictionary<string, (Vector3 Toward, Vector3 Colour)> _effectLit = new();

    /// <summary>
    /// Lights the battle's units by its effects' lines (sefAddLightActor): a unit takes the first light that reaches its
    /// first point, from the way of the light, in its colour times how far inside its reach the unit stands, (R² - d²) /
    /// R², over 128. An effect lights only its own user and the unit it reaches (sefCreateBattleActorTbl builds the table
    /// of the actors it lights from the scheduler's two units). The battle leaves its studio's third parallel light dark (entryPhase00), and the unit's own light
    /// takes its place.
    /// </summary>
    private void LightBattleUnits()
    {
        if (_portableField == null) return;
        var lit = new Dictionary<string, (Vector3 Toward, Vector3 Colour)>();
        foreach (var unit in _battleUnits)
        {
            if (unit is not { } held || !_portableField.HasActor(held.Actor) || lit.ContainsKey(held.Actor)) continue;
            Vector3 point = NullPoint(held.Actor, 8);
            foreach (var effect in _effects.Values)
            {
                if (!effect.Battle || !effect.Sim.Shown || !effect.LitActors.Contains(held.Actor)) continue;
                foreach (var light in effect.Sim.Lights)
                {
                    float reach = light.Reach * light.Reach;
                    var offset = light.LocalPosition - point;
                    float distance = offset.LengthSquared();
                    if (distance >= reach) continue;
                    // The unit is lit from the way of the line (sefAddLightActor: line - point, normalized), as the studio's
                    // lights are.
                    var toward = distance > 0f ? Vector3.Normalize(offset) : Vector3.UnitY;
                    lit[held.Actor] = (toward, light.Colour * ((reach - distance) / reach / 128f));
                    break;
                }
                if (lit.ContainsKey(held.Actor)) break;
            }
        }
        foreach (string actor in _effectLit.Keys)
            if (!lit.ContainsKey(actor)) _portableField.SetActorVertexLight(actor, null);
        _effectLit.Clear();
        foreach (var (actor, light) in lit) _effectLit[actor] = light;
        ShowEffectLights();
    }

    /// <summary>Gives each unit an effect lights its own light: the studio's, as the dimming leaves it, and the effect's.</summary>
    private void ShowEffectLights()
    {
        if (_portableField == null || _effectLit.Count == 0) return;
        var studio = ActorLight();
        float share = 1f - 0.5f * _dimSteps / 20f;
        foreach (var (actor, light) in _effectLit)
        {
            var directions = studio.Directions.ToArray();
            var colours = studio.Colours.ToArray();
            directions[2] = light.Toward;
            colours[2] = light.Colour;
            _portableField.SetActorVertexLight(actor, studio with { Ambient = studio.Ambient * share, Directions = directions, Colours = colours });
        }
    }

    /// <summary>
    /// The light the actors stand in: the battle's while its map is drawn (<see cref="_battleLight"/>), else the
    /// studio's. The battle's parallel lights' ways are directions of the retail's world (nmlPacketAddParts takes them
    /// through the inverse of each part's place), so they come into the battle's own axes (x toward the enemies, y up,
    /// z across) as its camera's points do, x turned round.
    /// </summary>
    private PortableVertexLight ActorLight()
    {
        if (!_battleMapShown || _battleFrame is not var (_, toward)) return VertexLight(StudioLight);
        var across = new Vector3(toward.Z, 0f, -toward.X);
        Vector3 World(Vector3 direction) => toward * direction.X + Vector3.UnitY * direction.Y + across * direction.Z;
        var ways = _battleLight.Directions.Select(way => World(way with { X = -way.X })).ToArray();
        return new PortableVertexLight(_battleLight.Ambient, ways, _battleLight.Colours, NormalStep: 0f, ShadeStep: 0f, Limit: 255f / 128f, ColourLimit: true);
    }

    /// <summary>The way the battle's light goes (1 darker, 2 back, 0 as it is) and its steps toward the dark, of 20.</summary>
    private int _dimming, _dimSteps;

    /// <summary>
    /// One battle step of the light an effect dims (sdvExecAmbient): an effect that dims takes the map's colour and the
    /// studio's ambient light to half over twenty steps, and they come back over twenty as it ends (scWaitParseEftScript).
    /// </summary>
    private void StepDimming()
    {
        foreach (var key in _battleEffects)
            if (_effects.TryGetValue(key, out var effect) && effect.Dims && effect.Sim.Ended) { effect.Dims = false; _dimming = 2; }
        if (_dimming == 1)
        {
            if (_dimSteps >= 20) { _dimming = 0; return; }
            _dimSteps++;
        }
        else if (_dimming == 2)
        {
            if (_dimSteps <= 0) { _dimming = 0; return; }
            _dimSteps--;
        }
        else return;
        ShowDimming();
    }

    /// <summary>
    /// The battle's light and its map's colour, as the battle map's camera program sets them
    /// (<see cref="BattleSession.BattleLight"/>). Map 1's colour (0.80, 0.85, 0.90) is the one the longplay's first
    /// battle shows its floor, backdrop band and sky at (920.5 s, measured (0.80, 0.83, 0.89) of saga's).
    /// </summary>
    private BattleSession.BattleLight _battleLight = BattleSession.BattleLight.Default;

    /// <summary>The map's colour and the actors' ambient light as the dimming leaves them.</summary>
    private void ShowDimming()
    {
        if (_portableField == null) return;
        float share = 1f - 0.5f * _dimSteps / 20f;
        // The map's colour multiplies the values the screen shows (nmlModelSetMulColor), so it is passed as one. It is the
        // map model's own colour: the units, their faces and their weapons keep theirs.
        var shown = Vector3.Clamp(_battleLight.MapColour * share, Vector3.Zero, Vector3.One) * 255f;
        var units = _battleUnits.Where(unit => unit != null).Select(unit => unit!.Value.Actor).ToList();
        var kept = units.Concat(_faceLinks.Where(link => units.Contains(link.BodyId)).Select(link => link.FaceId)).Concat(_battleWeapons.Select(weapon => weapon.Actor));
        _portableField.SetFieldLight(new Rgba32((byte)MathF.Round(shown.X), (byte)MathF.Round(shown.Y), (byte)MathF.Round(shown.Z), 255), kept);
        var light = ActorLight();
        _portableField.SetVertexLight(light with { Ambient = light.Ambient * share });
        ShowEffectLights();
    }

    /// <summary>The effects the battle has started, which leave with it.</summary>
    private readonly List<object> _battleEffects = new();

    /// <summary>
    /// Draws the battle on its own map in place of the field's (entryPhase20 loads it): the battle map's floor stands
    /// at the battle's centre, its x axis toward the enemies.
    /// </summary>
    private void ShowBattleMap(int map, Vector3 centre, Vector3 toward)
    {
        string name = $"BM{map:000}";
        if (_portableField == null || _catalog == null || !_catalog.HasAsset($"map/{name}")) return;
        var held = _catalog.Map(name);
        string prefix = $"map/{name}/";
        var textures = new Dictionary<string, RasterImage>(StringComparer.Ordinal);
        foreach (var surface in held.Surfaces)
            if (surface.TextureName.Length > 0 && !textures.ContainsKey(prefix + surface.TextureName))
                textures[prefix + surface.TextureName] = _loadImage!($"map/{name}/{surface.TextureName}");
        if (!_portableField.LoadModels(new[] { RetailModel.ToPortableModel(held.Surfaces, prefix, culled: false, lit: false, fogged: true, actor: false) }, textures)) return;
        var rot = RetailJoint.JointBasis.RotationY(MathF.Atan2(toward.Z, toward.X) * -1f);
        var basis = new System.Numerics.Matrix4x4(rot.X.X, rot.X.Y, rot.X.Z, 0f, rot.Y.X, rot.Y.Y, rot.Y.Z, 0f, rot.Z.X, rot.Z.Y, rot.Z.Z, 0f, 0f, 0f, 0f, 1f);
        const string id = "battlemap";
        if (!_portableField.AddActor(id, _portableField.LoadedModels - 1, centre, basis)) return;
        _portableField.SetActorBasisTransform(id, centre, basis);
        _battleActors.Add(id);
        _portableField.SetActorVisible("0", false);
        _battleMapShown = true;
        ApplyFog(_camera);
        foreach (var (_, nodeId) in _actorNodes)
            if (HiddenByBattle(nodeId) && _portableField.HasActor(nodeId)) _portableField.SetActorVisible(nodeId, false);
    }

    /// <summary>Whether the battle's own map is drawn in place of the field's, with only the battle's units on it.</summary>
    private bool _battleMapShown;

    /// <summary>
    /// Whether a field actor is hidden while the battle stands on its own map: the retail draws the battle map and the
    /// battle's units alone, so every actor of the field but the player, who fights in the party, is out of sight.
    /// </summary>
    private bool HiddenByBattle(string nodeId) => _battleMapShown && nodeId != _playerId.ToString();

    /// <summary>
    /// Turns the target cursor's floor marker under battle unit <paramref name="unit"/>, or takes it away (curPutSub): a
    /// square a unit wide on the floor, a hundredth above it, drawn from the cursor sheet's corner, turned a degree further
    /// each frame.
    /// </summary>
    public void MarkBattleUnit(int? unit)
    {
        if (_portableField == null) return;
        bool shown = unit is { } at && at >= 0 && at < _battleUnits.Count && _battleUnits[at] is { } held && _portableField.HasActor(held.Actor);
        if (!shown)
        {
            if (_portableField.HasActor(MarkerActor)) _portableField.SetActorVisible(MarkerActor, false);
            return;
        }
        if (!_portableField.HasActor(MarkerActor))
        {
            if (_loadImage == null || _catalog?.InstalledPath(RetailInstallation.BattleMarkerPicture) == null) return;
            var square = new PortableSurface
            {
                TextureName = RetailInstallation.BattleMarkerPicture, Unshaded = true, Unlit = true, DoubleSided = true, Mipmapped = false,
                // Two triangles of the quad's corners (−x−z, +x−z, −x+z and +x−z, +x+z, −x+z), as a list.
                Positions = new[] { new Vector3(-0.5f, 0f, -0.5f), new Vector3(0.5f, 0f, -0.5f), new Vector3(-0.5f, 0f, 0.5f), new Vector3(0.5f, 0f, -0.5f), new Vector3(0.5f, 0f, 0.5f), new Vector3(-0.5f, 0f, 0.5f) },
                Normals = Enumerable.Repeat(Vector3.UnitY, 6).ToArray(),
                Uvs = new[] { new Vector2(0f, 0f), new Vector2(1f, 0f), new Vector2(0f, 1f), new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(0f, 1f) },
                Colours = Enumerable.Repeat(new Rgba32(255, 255, 255, 255), 6).ToArray(),
            };
            // The GS mixes it by its texels' alpha in the values it shows: over the longplay's floor (173, 189, 208) the
            // marker's dark red at 0.31 reads (151, 139, 161) (922 s). The field mixes in linear light, where the same mix
            // over its brighter floor takes about 1 - (1 - a)^1.9 of the texel.
            var picture = _loadImage(RetailInstallation.BattleMarkerPicture);
            var pixels = (byte[])picture.Pixels.Clone();
            for (int texel = 3; texel < pixels.Length; texel += 4)
                if (pixels[texel] > 0) pixels[texel] = (byte)Math.Round(255 * (1 - Math.Pow(1 - pixels[texel] / 255.0, 1.9)));
            var textures = new Dictionary<string, RasterImage>(StringComparer.Ordinal)
                { [RetailInstallation.BattleMarkerPicture] = new RasterImage(picture.Width, picture.Height, picture.Format, pixels) };
            if (!_portableField.LoadModels(new[] { new PortableModel { Surfaces = new[] { square } } }, textures)
                || !_portableField.AddActor(MarkerActor, _portableField.LoadedModels - 1, Vector3.Zero)) return;
            _battleActors.Add(MarkerActor);
        }
        var target = _battleUnits[unit!.Value]!.Value;
        float turn = _markerTurn++ % 360 * MathF.PI / 180f;
        var place = _portableField.ActorPosition(target.Actor) + new Vector3(0f, 0.01f, 0f);
        var basis = System.Numerics.Matrix4x4.CreateRotationY(turn);
        _portableField.SetActorBasisTransform(MarkerActor, place, basis);
        _portableField.SetActorVisible(MarkerActor, true);
    }

    private const string MarkerActor = "battlemarker";

    /// <summary>The frames the marker has turned for (frameCntGet's count, a degree each).</summary>
    private int _markerTurn;

    /// <summary>Takes the battle's own actors away and puts the player back where the battle found it.</summary>
    public void LeaveBattle()
    {
        if (_portableField == null) return;
        _battleMapShown = false;
        ApplyFog(_camera);
        ApplyStageVisibility();
        foreach (string id in _battleActors)
        {
            _rigs.Remove(id);
            _actorBounds.Remove(id);
            _highlights.Remove(id);
            _portableField.RemoveActor(id);
        }
        _faceLinks.RemoveAll(link => _battleActors.Contains(link.Item1));
        _battleActors.Clear();
        _battleFacings.Clear();
        _battleUnits.Clear();
        _battleWeapons.Clear();
        _weaponsDrawn.Clear();
        _weaponCues.Clear();
        _battleModels.Clear();
        _battleFrame = null;
        // A unit's first actor put out of sight by a change (the player's own, when it boarded) is seen again.
        foreach (var (key, (actor, _)) in _changedOut)
            if (!actor.StartsWith("battle", StringComparison.Ordinal)) _portableField.SetActorVisible(actor, true);
        _changedOut.Clear();
        foreach (var key in _battleEffects)
            if (_effects.Remove(key, out var ended)) Undraw(ended);
        _battleEffects.Clear();
        foreach (string actor in _effectLit.Keys) _portableField.SetActorVertexLight(actor, null);
        _effectLit.Clear();
        _dimSteps = 0;
        ShowDimming();
        // The field's own surfaces take their colour back.
        _portableField.SetFieldLight(new Rgba32(255, 255, 255, 255));
        _dimming = 0;
        // The player stands in the field's own idle again.
        if (_playerId >= 0 && _playerMotions is { Count: > 0 } && _playerMotions.Motions[0] is { } idle
            && _rigs.TryGetValue(_playerId.ToString(), out var playerRig) && RetailJoint.SkeletonMatches(idle.Name, playerRig.Skeleton))
        {
            playerRig.Play(idle, -1, -1, 1f, loop: true);
            SyncRig(_playerId.ToString(), playerRig);
        }
        if (_playerBeforeBattle is { } before && _portableField.HasActor(_playerId.ToString()))
            _portableField.SetActorBasisTransform(_playerId.ToString(), _playerPositionBeforeBattle, before);
        _playerBeforeBattle = null;
        FollowFaces();
    }

    /// <remarks>
    /// The battle's map is drawn without fog: the retail resets the global fog every frame (GameDrawSync's
    /// nmlModelSetGlobalFogReset) and only the field's camera (GameCamera) sets it again from the camera's own, so the
    /// longplay's Drone G1 arena (1918 s) is dark where the field before it, MC_VOK15, stands in white haze.
    /// </remarks>
    private void ApplyFog(int camera)
    {
        if (_portableField == null) return;
        (!_battleMapShown && _fogs.TryGetValue(camera, out var fog) ? fog : default).Apply(_portableField, _mapShade);
    }

    /// <summary>
    /// The camera that watches the part of the map at a point: the map's camera zone names it, and a map that names
    /// none there leaves the camera as it is.
    /// </summary>
    /// <param name="position">The point of the map.</param>
    public int CameraAt(Vector3 position)
    {
        if (_zoneTriangles.Length == 0 || _zoneCameras.Length == 0) return 0;
        int best = -1;
        float bestDist = float.PositiveInfinity;
        for (int i = 0; i < _zoneTriangles.Length; i++)
        {
            var (ia, ib, ic) = _zoneTriangles[i];
            var a = _zoneVertices[ia];
            var b = _zoneVertices[ib];
            var c = _zoneVertices[ic];
            if (!PointInTriangleXZ(position.X, position.Z, a, b, c, out float u, out float v, out float w)) continue;
            float y = u * a.Y + v * b.Y + w * c.Y;
            float dy = MathF.Abs(position.Y - y);
            if (dy < bestDist) { bestDist = dy; best = i; }
        }
        return best >= 0 ? _zoneCameras[best] : 0;
    }

    private static bool PointInTriangleXZ(float px, float pz, Vector3 a, Vector3 b, Vector3 c, out float u, out float v, out float w)
    {
        float v0x = b.X - a.X, v0z = b.Z - a.Z;
        float v1x = c.X - a.X, v1z = c.Z - a.Z;
        float v2x = px - a.X, v2z = pz - a.Z;
        float denom = v0x * v1z - v1x * v0z;
        if (MathF.Abs(denom) < 1e-8f) { u = v = w = 0f; return false; }
        float inv = 1f / denom;
        v = (v2x * v1z - v1x * v2z) * inv;
        w = (v0x * v2z - v2x * v0z) * inv;
        u = 1f - v - w;
        const float eps = -1e-4f;
        return u >= eps && v >= eps && w >= eps;
    }

    /// <summary>The camera that watches the part of the map the player stands in.</summary>
    private int ZoneAt()
    {
        if (_playerId < 0 || _portableField == null || !_portableField.HasActor(_playerId.ToString())) return 0;
        return CameraAt(_portableField.ActorPosition(_playerId.ToString()));
    }

    /// <summary>
    /// Reads the map's cameras: the zones that say which camera watches each part of the map, and the ground each of
    /// the place's cameras watches.
    /// </summary>
    /// <param name="catalog">The installed catalog the map comes from.</param>
    /// <param name="map">The map's name, as the retail names it ("MC_VOK21").</param>
    private void LoadCameras(RetailCatalog catalog, string map)
    {
        _zoneVertices = Array.Empty<Vector3>();
        _zoneTriangles = Array.Empty<(int, int, int)>();
        _zoneCameras = Array.Empty<int>();
        _areas.Clear();
        if (!catalog.HasAsset($"map/{map}.cameras")) return;
        using var document = JsonDocument.Parse(catalog.Cameras(map));
        if (document.RootElement.TryGetProperty("zones", out var zones))
        {
            _zoneVertices = new Vector3[zones.GetProperty("vertices").GetArrayLength()];
            int index = 0;
            foreach (var vertex in zones.GetProperty("vertices").EnumerateArray())
                _zoneVertices[index++] = new(vertex[0].GetSingle(), vertex[1].GetSingle(), vertex[2].GetSingle());
            _zoneTriangles = new (int, int, int)[zones.GetProperty("triangles").GetArrayLength()];
            _zoneCameras = new int[_zoneTriangles.Length];
            index = 0;
            foreach (var triangle in zones.GetProperty("triangles").EnumerateArray())
            {
                var corners = triangle.GetProperty("vertices");
                _zoneTriangles[index] = (corners[0].GetInt32(), corners[1].GetInt32(), corners[2].GetInt32());
                _zoneCameras[index] = triangle.GetProperty("camera").GetInt32();
                index++;
            }
        }
        if (!document.RootElement.TryGetProperty("areas", out var areas)) return;
        foreach (var area in areas.EnumerateArray())
        {
            var areaVertices = new List<Vector3>();
            foreach (var vertex in area.GetProperty("vertices").EnumerateArray())
                areaVertices.Add(new(vertex[0].GetSingle(), vertex[1].GetSingle(), vertex[2].GetSingle()));
            var areaTriangles = new List<RetailUndu.Triangle>();
            foreach (var triangle in area.GetProperty("triangles").EnumerateArray())
            {
                var corners = triangle.GetProperty("vertices");
                var across = triangle.GetProperty("neighbours");
                areaTriangles.Add(new(new[] { corners[0].GetInt32(), corners[1].GetInt32(), corners[2].GetInt32() },
                    new[] { across[0].GetInt32(), across[1].GetInt32(), across[2].GetInt32() }, true, 0));
            }
            _areas[area.GetProperty("camera").GetInt32()] = new(areaVertices.ToArray(), areaTriangles.ToArray());
        }
    }

    /// <summary>
    /// Reads the groups of the map's walk floor: the group each of its triangles belongs to. The retail's engine
    /// reads the group from the triangle the player stands on and asks the place's script that the player has
    /// entered it.
    /// </summary>
    /// <param name="catalog">The installed catalog the map comes from.</param>
    /// <param name="map">The map's name, as the retail names it ("MC_VOK21").</param>
    /// <summary>Reads the map's light zones: the light each part of the map lights the characters on it with.</summary>
    private void LoadLights(RetailCatalog catalog, string map)
    {
        _lightVertices = Array.Empty<Vector3>();
        _lightTriangles = Array.Empty<(int, int, int)>();
        _lightIds = Array.Empty<int>();
        _actorLights.Clear();
        if (!catalog.HasAsset($"map/{map}.lights")) return;
        using var document = JsonDocument.Parse(catalog.Lights(map));
        var vertices = document.RootElement.GetProperty("vertices");
        _lightVertices = new Vector3[vertices.GetArrayLength()];
        int index = 0;
        foreach (var vertex in vertices.EnumerateArray()) _lightVertices[index++] = new(vertex[0].GetSingle(), vertex[1].GetSingle(), vertex[2].GetSingle());
        var triangles = document.RootElement.GetProperty("triangles");
        _lightTriangles = new (int, int, int)[triangles.GetArrayLength()];
        _lightIds = new int[_lightTriangles.Length];
        index = 0;
        foreach (var triangle in triangles.EnumerateArray())
        {
            var corners = triangle.GetProperty("vertices");
            _lightTriangles[index] = (corners[0].GetInt32(), corners[1].GetInt32(), corners[2].GetInt32());
            _lightIds[index++] = triangle.GetProperty("light").GetInt32();
        }
    }

    private void LoadGroups(RetailCatalog catalog, string map)
    {
        _groups = Array.Empty<int>();
        _group = 0;
        _eventPoint = -1;
        _eventFrom = null;
        if (!catalog.HasAsset($"map/{map}.groups")) return;
        using var document = JsonDocument.Parse(catalog.Groups(map));
        var groups = document.RootElement.GetProperty("groups");
        _groups = new int[groups.GetArrayLength()];
        int index = 0;
        foreach (var group in groups.EnumerateArray()) _groups[index++] = group.GetInt32();
        LoadFloor(catalog, map, document.RootElement);
    }

    /// <summary>The ladder mark of each triangle of the walk floor (0x10–0x1f a ladder's foot, 0x20–0x23 a landing).</summary>
    private int[] _floorMarks = Array.Empty<int>();

    /// <summary>The walk floor's corners and triangles, which the ladder reads its floors from.</summary>
    private Vector3[] _floorVertices = Array.Empty<Vector3>();
    private (int A, int B, int C)[] _floorTriangles = Array.Empty<(int, int, int)>();

    /// <summary>
    /// A ladder of the map, as the place's script gives it (Map_Command_Ladder, command 19 of a unit's queue): the
    /// direction it is climbed in, how high it goes above its foot, and whether its foot can be climbed down to.
    /// </summary>
    private readonly record struct Ladder(int Direction, float Height, bool Foot);

    private readonly Ladder?[] _ladders = new Ladder?[16];

    /// <summary>The pad's held directions, in the retail's own bits: up 0x1000, right 0x2000, down 0x4000, left 0x8000.</summary>
    public int HeldPad { get; set; }

    public const int PadUp = 0x1000, PadRight = 0x2000, PadDown = 0x4000, PadLeft = 0x8000;

    // The retail's ladder state (Ladder_Main, at 0x3830 of the actor's work): 0 on the floor, 1 turning to the ladder,
    // 3 going onto it, 4 holding on, 5 climbing a rung up, 6 a rung down, 7 getting off.
    private int _ladderState, _ladderCount, _ladderSpan, _ladderHold, _ladderIndex, _ladderDirection, _ladderRung, _ladderMotion;
    private bool _ladderFromFoot;
    private Vector3 _ladderFrom, _ladderTo;
    private float _ladderYaw, _ladderBase, _ladderStepFrom, _ladderStepTo;

    /// <summary>The mark the player last got off a ladder onto: it takes the player back only once it has left it.</summary>
    private int _ladderLock = -1;

    public bool Climbing => _ladderState != 0;

    /// <summary>The facing a ladder is climbed with, by its direction (0x4cacb0).</summary>
    private static readonly float[] LadderYaw = { MathF.PI, MathF.PI / 2f, 0f, -MathF.PI / 2f };

    /// <summary>The step the foot of a ladder is walked along to its wall (0x4cac70, 0x4cac80).</summary>
    private static readonly Vector2[] LadderStep = { new(0f, -0.001f), new(0.001f, 0f), new(0f, 0.001f), new(-0.001f, 0f) };

    /// <summary>Where a ladder stands from a landing, by the landing's direction (0x4cac90, 0x4caca0).</summary>
    private static readonly Vector2[] LadderArrival = { new(0f, -0.8f), new(0.8f, 0f), new(0f, 0.8f), new(-0.8f, 0f) };

    /// <summary>The wall a ladder hangs on, from the climber (0x3b1c10, 0x3b1c20).</summary>
    private static readonly Vector2[] LadderWall = { new(0f, -0.41f), new(0.41f, 0f), new(0f, 0.41f), new(-0.41f, 0f) };

    private const float LadderRung = 0.7f;
    private const int LadderRungTicks = 15, LadderMoveTicks = 13, LadderHoldTicks = 20;
    private const int MotionStand = 0, MotionLadderSideRight = 0x11, MotionLadderSideLeft = 0x12, MotionLadderTopLeft = 0x13,
        MotionLadderUp = 0x10, MotionLadderDown = 0x14, MotionLadderTopRight = 0x15, MotionLadderFoot = 0x1c, MotionLadderOffFoot = 0x1f;

    private void LoadFloor(RetailCatalog catalog, string map, JsonElement groups)
    {
        _floorMarks = Array.Empty<int>();
        _floorVertices = Array.Empty<Vector3>();
        _floorTriangles = Array.Empty<(int, int, int)>();
        Array.Clear(_ladders);
        _ladderState = 0;
        _ladderLock = -1;
        if (!groups.TryGetProperty("marks", out var marks) || !catalog.HasAsset($"map/{map}.walk")) return;
        _floorMarks = new int[marks.GetArrayLength()];
        int index = 0;
        foreach (var mark in marks.EnumerateArray()) _floorMarks[index++] = mark.GetInt32();
        using var document = JsonDocument.Parse(catalog.Walkmesh(map));
        var layer = document.RootElement.GetProperty("layers")[0];
        var vertices = new List<Vector3>();
        foreach (var vertex in layer.GetProperty("vertices").EnumerateArray())
            vertices.Add(new Vector3(vertex[0].GetSingle(), vertex[1].GetSingle(), vertex[2].GetSingle()));
        var triangles = new List<(int, int, int)>();
        foreach (var triangle in layer.GetProperty("triangles").EnumerateArray())
        {
            var c = triangle.GetProperty("vertices");
            // A wall is never stood on, so it has no floor to give.
            triangles.Add(triangle.GetProperty("walkable").GetBoolean() ? (c[0].GetInt32(), c[1].GetInt32(), c[2].GetInt32()) : (-1, -1, -1));
        }
        _floorVertices = vertices.ToArray();
        _floorTriangles = triangles.ToArray();
    }

    /// <summary>
    /// The triangle of the walk floor under a point, as the retail's Get_Height and Get_Attr find it: the highest floor
    /// below the point's own height, or -1 where there is none.
    /// </summary>
    private int FloorUnder(Vector3 point, out float height)
    {
        int found = -1;
        height = float.NegativeInfinity;
        for (int index = 0; index < _floorTriangles.Length; index++)
        {
            var (a, b, c) = _floorTriangles[index];
            if (a < 0) continue;
            Vector3 p0 = _floorVertices[a], p1 = _floorVertices[b], p2 = _floorVertices[c];
            float d = (p1.Z - p2.Z) * (p0.X - p2.X) + (p2.X - p1.X) * (p0.Z - p2.Z);
            if (MathF.Abs(d) < 1e-9f) continue;
            float u = ((p1.Z - p2.Z) * (point.X - p2.X) + (p2.X - p1.X) * (point.Z - p2.Z)) / d;
            float v = ((p2.Z - p0.Z) * (point.X - p2.X) + (p0.X - p2.X) * (point.Z - p2.Z)) / d;
            if (u < -1e-4f || v < -1e-4f || u + v > 1f + 1e-4f) continue;
            float y = u * p0.Y + v * p1.Y + (1f - u - v) * p2.Y;
            if (y > point.Y + 0.1f || y <= height) continue;
            height = y;
            found = index;
        }
        return found;
    }

    private int MarkAt(Vector3 point)
    {
        int triangle = FloorUnder(point, out _);
        return triangle >= 0 && triangle < _floorMarks.Length ? _floorMarks[triangle] : 0;
    }

    private float FloorHeight(Vector3 point) => FloorUnder(point, out float height) >= 0 ? height : point.Y;

    /// <summary>The ladder a mark is the foot of (the retail's table at 0x4cac20), or -1.</summary>
    private static int LadderOf(int mark) => mark is >= 0x10 and <= 0x1f ? mark - 0x10 : -1;

    /// <summary>The direction a landing is left onto the ladder in (Get_Arrival, the table at 0x4cac60), or -1.</summary>
    private static int ArrivalOf(int mark) => mark is >= 0x20 and <= 0x23 ? mark - 0x20 : -1;

    /// <summary>
    /// Walks from a point by a step until it has crossed the foot of a ladder, as Get_LadderID_Limit does: the last
    /// point on the foot, or the point itself when the walk finds none in 0x400 steps.
    /// </summary>
    private Vector3 LadderLimit(Vector3 start, Vector2 step)
    {
        var point = start;
        bool found = false;
        for (int index = 0; index < 0x400; index++)
        {
            if (LadderOf(MarkAt(point)) >= 0) found = true;
            else if (found) return point - new Vector3(step.X, 0f, step.Y);
            point += new Vector3(step.X, 0f, step.Y);
        }
        return start;
    }

    /// <summary>
    /// The highest floor below a height about a point, as Get_Multi_Max_Under reads it: the point and eight about it.
    /// </summary>
    private float HighestUnder(Vector3 point, float radius, float below)
    {
        float best = float.NegativeInfinity;
        for (int index = -1; index < 8; index++)
        {
            var at = index < 0 ? point : point + new Vector3(MathF.Cos(index * MathF.PI / 4f) * radius, 0f, MathF.Sin(index * MathF.PI / 4f) * radius);
            if (FloorUnder(at with { Y = below }, out float height) >= 0) best = MathF.Max(best, height);
        }
        return float.IsFinite(best) ? best : point.Y;
    }

    /// <summary>
    /// Takes the ladders a place's script has queued for its units (command 19, Map_Command_Ladder): ladder, its
    /// direction, its height in centimetres and whether its foot is climbed down to. A unit's queue holds its count
    /// at 96 of its argument, its commands from 128 and their operands from 192, 256, 320 and 384.
    /// </summary>
    private void TakeLadders()
    {
        foreach (var actor in _cast.Values)
        {
            int count = actor.GetArgument(96, 4);
            for (int slot = 0; slot < Math.Min(count, 16); slot++)
            {
                if (actor.GetArgument(128 + slot * 4, 4) != 19) continue;
                // The script numbers its ladders from one (Map_Command_Ladder writes ladder n at 0x36261f + n).
                int ladder = actor.GetArgument(192 + slot * 4, 4) - 1;
                if (ladder is < 0 or > 15) continue;
                _ladders[ladder] = new Ladder(actor.GetArgument(256 + slot * 4, 4) & 3, actor.GetArgument(320 + slot * 4, 4) / 100f,
                    actor.GetArgument(384 + slot * 4, 4) != 0);
            }
        }
    }

    /// <summary>Plays one of the player's own field motions, at a number of its frames a tick.</summary>
    private void LadderMotion(int motion, float speed)
    {
        _ladderMotion = motion;
        if (_playerMotions is not { } pack || motion >= pack.Count || pack.Motions[motion] is not { } curve) return;
        string id = _playerId.ToString();
        if (!_rigs.TryGetValue(id, out var rig) || !RetailJoint.SkeletonMatches(curve.Name, rig.Skeleton)) return;
        rig.Play(curve, -1, -1, speed, loop: motion == MotionStand);
        SyncRig(id, rig);
        _playerMoving = false;
    }

    /// <summary>A motion played through once over a climb of one rung (On_Ladder sets its time from the rung's count).</summary>
    private void LadderRungMotion(int motion)
    {
        float frames = _playerMotions is { } pack && motion < pack.Count && pack.Motions[motion] is { } curve ? curve.Last - curve.First : 0f;
        LadderMotion(motion, frames / LadderRungTicks);
    }

    /// <summary>
    /// One tick of the retail's ladder (Ladder_Main, on the field's thirty-a-second clock): the player takes a ladder by
    /// walking onto its foot or its landing, climbs it a rung of 0.7 at a time over fifteen ticks, and gets off at its
    /// foot or sideways onto a landing.
    /// </summary>
    private void StepLadder()
    {
        if (_portableField == null || _playerId < 0 || _floorMarks.Length == 0) return;
        string id = _playerId.ToString();
        if (!_portableField.HasActor(id)) return;
        TakeLadders();
        var pos = _portableField.ActorPosition(id);
        if (_ladderState == 0)
        {
            if (!_playerControl || Window is { Open: true } || Menu is { Visible: true, Ended: false }) return;
            if (!ReadyLadder(pos)) return;
            _portableField.ControlEnabled = false;
        }
        switch (_ladderState)
        {
            case 1 or 3: pos = FlyToLadder(pos); break;
            case 4 or 5 or 6: pos = OnLadder(pos); break;
            case 7: pos = GetOffLadder(pos); break;
        }
        _portableField.SetActorPosition(id, pos);
        // The climber turns a sixth of the way to its facing each tick.
        float heading = _portableField.ActorHeading(id);
        float turn = MathF.IEEERemainder(_ladderYaw - heading, MathF.Tau);
        _portableField.SetActorHeading(id, heading + turn / 6f);
        if (_ladderState == 0)
        {
            _portableField.AttachPlayer(id, 0, requireSurface: false);
            _portableField.ControlEnabled = _playerControl;
            _ladderLock = MarkAt(pos);
        }
    }

    /// <summary>Ready_Ladder: whether the player stands on a ladder's foot or a landing, and the way onto the ladder.</summary>
    private bool ReadyLadder(Vector3 pos)
    {
        int mark = MarkAt(pos);
        if (mark != _ladderLock) _ladderLock = -1;
        if (mark == _ladderLock) return false;
        int ladder = LadderOf(mark);
        var target = pos;
        if (ladder >= 0) _ladderFromFoot = true;
        else
        {
            int arrival = ArrivalOf(mark);
            if (arrival < 0) return false;
            target = pos + new Vector3(LadderArrival[arrival].X, 0f, LadderArrival[arrival].Y);
            ladder = LadderOf(MarkAt(target));
            if (ladder < 0) return false;
            _ladderFromFoot = false;
        }
        if (_ladders[ladder] is not { } table) return false;
        _ladderIndex = ladder;
        _ladderDirection = table.Direction;
        int d = _ladderDirection;
        _ladderYaw = LadderYaw[d];
        _ladderFrom = pos;
        // The ladder stands past the end of its foot, 0.4 beyond it toward the wall, in the middle of the foot's width.
        var limit = LadderLimit(target, LadderStep[d]);
        limit.Y = HighestUnder(limit, LadderRung, pos.Y + 0.35f);
        if (d is 0)
        {
            float left = LadderLimit(limit, new Vector2(-0.001f, 0f)).X, right = LadderLimit(limit, new Vector2(0.001f, 0f)).X;
            limit.X = left + (right - left) * 0.5f;
            limit.Z -= 0.4f;
        }
        else if (d is 1 or 3)
        {
            float near = LadderLimit(limit, new Vector2(0f, -0.001f)).Z, far = LadderLimit(limit, new Vector2(0f, 0.001f)).Z;
            limit.Z = near + (far - near) * 0.5f;
            limit.X += d == 1 ? 0.4f : -0.4f;
        }
        _ladderTo = limit;
        _ladderSpan = LadderMoveTicks;
        _ladderCount = 0;
        _ladderState = 1;
        LadderMotion(MotionStand, 1f);
        return true;
    }

    /// <summary>Fly_to_Ladder: the climber turns to the ladder for thirteen ticks, then goes onto it over thirteen more.</summary>
    private Vector3 FlyToLadder(Vector3 pos)
    {
        if (_ladderState == 1)
        {
            if (++_ladderCount < LadderMoveTicks) return pos;
            _ladderCount = 0;
            int motion = MotionLadderFoot;
            if (!_ladderFromFoot)
            {
                motion = MotionLadderTopRight;
                if (_ladderDirection == 0 && _ladderTo.X < _ladderFrom.X) motion = MotionLadderTopLeft;
                if (_ladderDirection is 1 or 3 && _ladderFrom.Y < _ladderTo.Y) motion = MotionLadderTopLeft;
            }
            LadderMotion(motion, 1f);
            _ladderState = 3;
        }
        pos = Vector3.Lerp(_ladderFrom, _ladderTo, (float)_ladderCount / _ladderSpan);
        if (_ladderCount++ < _ladderSpan) return pos;
        _ladderState = 4;
        _ladderHold = LadderHoldTicks;
        LadderMotion(MotionLadderDown, 0f);
        // The rungs count from where the climber holds on, or from the floor under the ladder when that is higher.
        var wall = LadderWall[_ladderDirection];
        float floor = FloorHeight(pos - new Vector3(wall.X, 0f, wall.Y));
        if (pos.Y < floor || _ladderFromFoot) pos.Y = floor;
        _ladderBase = pos.Y;
        _ladderRung = 0;
        return pos;
    }

    /// <summary>On_Ladder: the climber holds on, climbs a rung, or gets off.</summary>
    private Vector3 OnLadder(Vector3 pos)
    {
        int d = _ladderDirection;
        var wall = new Vector3(LadderWall[d].X, 0f, LadderWall[d].Y);
        float bottom = FloorHeight(pos - wall);
        var ladder = _ladders[_ladderIndex] ?? new Ladder(d, 0f, false);
        float top = bottom + ladder.Height;
        // The pad: up and down climb, left and right step sideways off the ladder (the last of them held wins).
        float climb = 0f, side = 0f;
        if ((HeldPad & PadUp) != 0) { climb = 0.05f; side = 0f; }
        if ((HeldPad & PadDown) != 0) { climb = -0.05f; side = 0f; }
        if ((HeldPad & PadLeft) != 0) { climb = 0f; side = -0.025f; }
        if ((HeldPad & PadRight) != 0) { climb = 0f; side = 0.025f; }
        if (_ladderState == 4)
        {
            _ladderCount = 0;
            if (_ladderHold >= 18) climb = 0f;
            if (climb < 0f && !(pos.Y - LadderRung <= bottom && !ladder.Foot))
            {
                _ladderState = 6;
                _ladderStepFrom = pos.Y;
                _ladderStepTo = _ladderBase + --_ladderRung * LadderRung;
                LadderRungMotion(MotionLadderDown);
            }
            else if (climb > 0f && pos.Y + LadderRung < top)
            {
                _ladderState = 5;
                _ladderStepFrom = pos.Y;
                _ladderStepTo = _ladderBase + ++_ladderRung * LadderRung;
                LadderRungMotion(MotionLadderUp);
            }
        }
        float rise = 0f;
        if (_ladderState is 5 or 6)
        {
            if (++_ladderCount >= LadderRungTicks) _ladderState = 4;
            rise = _ladderStepFrom + (_ladderStepTo - _ladderStepFrom) * _ladderCount / LadderRungTicks - pos.Y;
        }
        if (_ladderHold > 0) _ladderHold--;
        if (pos.Y + rise > top) return pos with { Y = top };
        if (pos.Y + rise < bottom && ladder.Foot)
        {
            // Off at the foot: a step back from the ladder onto the floor.
            pos.Y = bottom;
            var back = d switch { 0 => new Vector3(0f, 0f, 0.91f), 1 => new Vector3(-0.91f, 0f, 0f), 3 => new Vector3(0.91f, 0f, 0f), _ => Vector3.Zero };
            LadderMotion(MotionLadderOffFoot, 1f);
            return LeaveLadder(pos, pos + back);
        }
        pos.Y += rise;
        if (_ladderHold != 0 || side == 0f) return pos;
        // Off sideways onto a landing beside the ladder, when its floor is under the climber's feet within a metre.
        var probe = pos - wall + Across(d) * (side < 0f ? -0.8f : 0.8f);
        if (ArrivalOf(MarkAt(probe)) < 0) return pos;
        float landing = FloorHeight(probe);
        if (landing > pos.Y || pos.Y >= landing + 1f) return pos;
        _ladderYaw = MathF.PI;
        LadderMotion(side < 0f ? MotionLadderSideLeft : MotionLadderSideRight, 1f);
        return LeaveLadder(pos, probe with { Y = landing } + Across(d) * (side < 0f ? -0.15f : 0.15f));
    }

    /// <summary>The way left and right run across a ladder of a direction (On_Ladder steps along x for direction 0).</summary>
    private static Vector3 Across(int direction) => direction is 0 or 2 ? Vector3.UnitX : Vector3.UnitZ;

    private Vector3 LeaveLadder(Vector3 from, Vector3 to)
    {
        _ladderFrom = from;
        _ladderTo = to;
        _ladderSpan = LadderMoveTicks;
        _ladderCount = 0;
        _ladderState = 7;
        return from;
    }

    /// <summary>Get_Off_Ladder: the climber goes to the floor over thirteen ticks and stands.</summary>
    private Vector3 GetOffLadder(Vector3 pos)
    {
        pos = Vector3.Lerp(_ladderFrom, _ladderTo, (float)++_ladderCount / _ladderSpan);
        if (_ladderCount < _ladderSpan) return pos;
        _ladderState = 0;
        LadderMotion(MotionStand, 1f);
        return pos;
    }

    /// <summary>
    /// The window a native addresses, as the script's own object holds it: the window the script names, or the one
    /// the field has open when the script names none.
    /// </summary>
    /// <param name="call">The native's call.</param>
    private FieldWindow? WindowOf(NativeCall call) => call.This as FieldWindow ?? Window;

    /// <summary>
    /// The lines of a message the script names, as the retail's own array holds them.
    /// </summary>
    /// <param name="call">The native's call.</param>
    private static string[] Lines(NativeCall call)
    {
        if (call.References[0] is not object?[] lines) return Array.Empty<string>();
        var text = new List<string>(lines.Length);
        foreach (object? line in lines) text.Add(line as string ?? "");
        return text.ToArray();
    }

    /// <summary>
    /// Whether the player has the control of its own actor. The stage script takes it away while a map unit talks to
    /// the player and gives it back when the player has answered.
    /// </summary>
    /// <param name="control">Whether the player has the control.</param>
    private void SetPlayerControl(bool control)
    {
        _playerControl = control;
        // The engine moves the player while it has the control of its own actor, and never on a ladder.
        if (_portableField != null) _portableField.ControlEnabled = control && _ladderState == 0;
    }

    /// <summary>
    /// Runs the place's stage script on: the script waits for the player, for a movie and for its own clock, so it
    /// is carried forward every tick of the field.
    /// </summary>
    public void Process(double delta, bool visible = true)
    {
        _visible = visible;
        // Under an overlay the field stands still, but its window is still drawn: the battle shows its messages in it.
        // The battle's own units go on moving through their motions.
        if (OverlayOpen)
        {
            DrawWindow();
            if (_battleUnits.Count > 0) { AdvanceRigs(delta); StepEffects(); }
            _scriptTicks = 0;
            return;
        }
        // The script runs on the retail's field clock, thirty ticks a second however fast the screen is drawn: place
        // 230's "wait 30" holds its first camera for a second (longplay 1142.40 to 1143.40 s).
        for (; Script != null && _scriptTicks > 0; _scriptTicks--)
        {
            try
            {
                Script.Advance();
            }
            catch (InvalidOperationException error) when (error.Message.StartsWith("Event instruction budget exceeded", StringComparison.Ordinal))
            {
                // The retail's scripts that loop without advancing their counter run out of their budget; the field keeps
                // what the script placed before it ran out.
                Unfinished = error.Message;
            }
            // A script that has ended or run out is not run again: its spin loop would otherwise throw every tick.
            if (Script.Ended) { _scriptTicks = 0; break; }
        }
        DrawWindow();
        AdvanceSplines();
        AdvanceScriptedCamera();
        AdvanceRigs(delta);
        StepEffects();
        SpinSymbols(delta);
        OpenItemBoxes(delta);
        ApplyActors();
        LightActors();
        AdvanceFade();
        // The screen's effects are carried on with the script that asks for them.
        if (_overlay != null) Defocus.Present(_overlay);
        if (_portableField != null) Defocus.Present(_portableField);
        // The objects the player can break: one that is broken is taken away, and the script is told of it.
        Breakables();
        Aim();
        AdvanceDrill(delta);
        AdvanceElevators();
        AdvanceEnemies(delta);
        ApplyShadows();
        UpdateRadar();
        if (_music != null) _music.Stereo = State.SoundStereo;
        _music?.Update(delta);
    }

    /// <summary>Creates a fresh PS2 IOP audio sandbox from the host when available.</summary>
    public IPs2IopAudioSandbox? CreateAudioSandbox() => _sandboxProvider?.Invoke();

    /// <summary>Pauses or resumes the current place's music (for battles or U.M.N. mode).</summary>
    public void SetMusicPaused(bool paused)
    {
        if (_music != null) _music.Paused = paused;
    }

    private IAudioHost? _audio;

    /// <summary>
    /// The actors kept off the radar: <c>Chr.dispRadar(false)</c> sets the character's own 0x80 flag, which takes its
    /// dot off the radar (place 250 hides one of its characters this way); the radar itself stays.
    /// </summary>
    private readonly HashSet<FieldActor> _offRadar = new();

    /// <summary>Last sound effect id triggered by <c>Sound.effectPlay</c>, and field movie state (<c>Movie.init/update</c>).</summary>
    public int LastSoundEffect { get; private set; }
    public int FieldMovieId { get; private set; } = -1;
    public int FieldMovieFrames { get; private set; }

    private void AdvanceElevators()
    {
        if (_portableField == null) return;
        string? playerKey = _playerId >= 0 && _portableField.HasActor(_playerId.ToString()) ? _playerId.ToString() : null;
        foreach (var (_, actor) in _loaded)
        {
            if (!actor.Elevator || actor.Gone) continue;
            var current = WorldPosition(actor);
            if (actor.PreviousPosition is { } prev)
            {
                var delta = current - prev;
                if (delta.LengthSquared() > 1e-6f && playerKey != null)
                {
                    var ppos = _portableField.ActorPosition(playerKey);
                    float dx = ppos.X - prev.X, dy = ppos.Y - prev.Y, dz = ppos.Z - prev.Z;
                    if (dx * dx + dz * dz <= 3.0f * 3.0f && MathF.Abs(dy) <= 2.5f)
                        _portableField.SetActorBasisTransform(playerKey, ppos + delta, _portableField.ActorWorldMatrix(playerKey));
                }
            }
            actor.PreviousPosition = current;
        }
    }

    private void AdvanceEnemies(double delta)
    {
        if (!HasControl || _portableField == null) return;
        string playerKey = _playerId.ToString();
        if (_playerId < 0 || !_portableField.HasActor(playerKey)) return;
        var playerPos = _portableField.ActorPosition(playerKey);
        _listener = playerPos;
        if (_physicsFrames % 2 == 0 && _postBattleGrace > 0) _postBattleGrace--;
        foreach (var (_, actor) in _loaded)
        {
            if (!actor.Enemy || actor.Gone || !actor.Visible || actor.TalkHandler.Length > 0) continue;
            if (actor.GetArgument(BattleGroupSlot, 2) < 0) continue;
            actor.HomePosition ??= actor.Position;
            // An electric hit slows, and a seal holds, for its own count of steps, damage or no (ACT_updateEnemy).
            if (_physicsFrames % 2 == 0) WearOffHits(actor);
            // A hit enemy stands in its damage, and a burnt one in its stun after it (Enemy_Stiff), counting thirty a
            // second; then it can be hit again, and goes on as its damage sends it.
            if (actor.Held > 0)
            {
                if (_physicsFrames % 2 == 0 && --actor.Held == 0) EndDamage(actor);
                if (_physicsFrames % 2 == 0) TurnEnemy(actor);
                continue;
            }
            // After its state's step it turns toward where it aims (ACT_updateEnemy).
            if (_physicsFrames % 2 == 0) { StepEnemy(actor, playerPos); TurnEnemy(actor); KeepEnemySounds(actor); }
        }
        if (_physicsFrames % 2 == 0) WarnOfHunt();
    }

    /// <summary>The screen's WARNING while an enemy hunts the player (effect 0x2d7), or null when none shows.</summary>
    private object? _warning;

    private const int WarningEffect = 0x2d7;

    /// <summary>
    /// Shows the screen's WARNING when an enemy whose flags hold 1 sets out after the player (the enemy's state setter,
    /// 0x2d3828, entering its chase: one warning at a time, made without a place), and takes it away once no such enemy
    /// has found, chases or reaches for the player (GameCfPlayerMove, as Check_EnemyFound answers 0).
    /// </summary>
    private void WarnOfHunt()
    {
        bool hunting = false, found = false;
        foreach (var (_, actor) in _loaded)
        {
            if (!actor.Enemy || actor.Gone || (EnemyPresetOf(actor).Flags & 1) == 0) continue;
            if (actor.EnemyState is EnemyState.Chase or EnemyState.Tentacle) hunting = true;
            if (actor.EnemyState is EnemyState.Found or EnemyState.Chase or EnemyState.Tentacle) found = true;
        }
        if (!found && _warning != null)
        {
            if (_effects.Remove(_warning, out var ended)) Undraw(ended);
            _warning = null;
        }
        if (!hunting || _warning != null || _catalog?.Effect(WarningEffect) is not { } definition) return;
        var warning = new Effect
        {
            Screen = true,
            Id = WarningEffect,
            GroupId = $"enemy_warning_{_effectCounter++}",
            Sim = new EffectSimulation { Definition = definition },
            Called = true,
            Shown = true,
        };
        warning.Sim.Rewind();
        warning.Sim.Shown = true;
        _warning = new object();
        _effects[_warning] = warning;
    }

    /// <summary>
    /// One thirty-a-second step of a field enemy (ACT_updateEnemy). It stands (Enemy_Pause) until it sees the player
    /// (Check_InsideFan: within its sight, inside its fan about where it faces, and within 3.2 m of the player's height;
    /// Check_Discovery), starts at them for fourteen frames turned their way (Enemy_Found), then runs at them at its
    /// speed (Enemy_Chase) until they get farther than it gives up at or its chase runs out, and walks back to where it
    /// stood. Between its pauses an enemy of a wandering kind walks a leg of its stride in an open way (Enemy_Route's
    /// random route, its spline's smoothing left out); a route the script lays is not followed. Kinds 6 and 13 never see
    /// the player.
    /// </summary>
    private void StepEnemy(FieldActor actor, Vector3 playerPos)
    {
        var preset = EnemyPresetOf(actor);
        var home = actor.HomePosition ?? actor.Position;
        var toPlayer = playerPos - actor.Position;
        float distance = toPlayer.Length();
        actor.StateFrames++;
        switch (actor.EnemyState)
        {
            case EnemyState.Found:
                FaceTowards(actor, toPlayer);
                if (actor.StateFrames >= EnemyFoundFrames) SetEnemyState(actor, EnemyState.Chase);
                return;
            case EnemyState.Chase:
                actor.ChaseFrames++;
                if (distance >= preset.Lose || (preset.ChaseFrames != 0 && actor.ChaseFrames >= Math.Abs(preset.ChaseFrames)))
                {
                    SetEnemyState(actor, EnemyState.Threat);
                    return;
                }
                // Far from the player it runs at its speed; within 0.1 m, or slowed by an electric hit, two thirds as fast.
                MoveEnemy(actor, toPlayer, distance >= 0.1f && (actor.Hits & EnemyElectric) == 0 ? preset.Speed : preset.Speed / 1.5f);
                return;
            case EnemyState.Tentacle:
            {
                // Enemy_Tentacle: from its start frame to its furthest it aims at the player and stretches from its own
                // radius to its reach; a player within it, measured along the floor, meets it. Its length run, it stands.
                int count = actor.StateFrames - 1;
                actor.TentacleReach = 0f;
                if (count >= preset.TentacleFrom && count <= preset.TentacleTo)
                {
                    float radius = EnemyRadius(actor);
                    int span = Math.Max(1, preset.TentacleTo - preset.TentacleFrom);
                    actor.TentacleReach = radius + (preset.TentacleReach - radius) * (count - preset.TentacleFrom) / span;
                    FaceTowards(actor, toPlayer);
                }
                if (actor.StateFrames >= preset.TentacleFrames) SetEnemyState(actor, EnemyState.Pause);
                return;
            }
            case EnemyState.Threat:
                // Enemy_Threat: it stands threatening where it gave up for its wait, then walks again (state 4), which
                // Homing_Search turns back toward its home.
                if (actor.StateFrames < preset.Threat - 1) break;
                var toHome = home - actor.Position;
                toHome.Y = 0f;
                if (toHome.Length() <= preset.Walk) { actor.Position = new Vector3(home.X, actor.Position.Y, home.Z); SetEnemyState(actor, EnemyState.Pause); }
                else { actor.RouteTarget = new Vector3(home.X, actor.Position.Y, home.Z); SetEnemyState(actor, EnemyState.Route); }
                break;
            case EnemyState.Route:
                var toTarget = actor.RouteTarget - actor.Position;
                toTarget.Y = 0f;
                var before = actor.Position;
                if (toTarget.Length() > preset.Walk) MoveEnemy(actor, toTarget, preset.Walk);
                // At its point, or held by the floor, it stands again.
                if (toTarget.Length() <= preset.Walk || actor.Position == before) SetEnemyState(actor, EnemyState.Pause);
                break;
            case EnemyState.Pause when actor.StateFrames >= Math.Max(1, preset.Pause):
                // Enemy_Pause's end by kind: 1, 2, 3, 8 and 9 walk on; 4, 7, 10 and 11 walk on or threaten at random
                // (state 2); 5 and 6 stand again.
                bool random = preset.Kind is 4 or 7 or 10 or 11, threatens = random && Random.Shared.Next(2) == 1;
                bool walks = preset.Kind is 1 or 2 or 3 or 8 or 9 || (random && !threatens);
                if (threatens) SetEnemyState(actor, EnemyState.Threat);
                else if (walks && preset.Stride > 0f && preset.Walk > 0f && RouteLeg(actor, preset.Stride) is { } target)
                {
                    actor.RouteTarget = target;
                    SetEnemyState(actor, EnemyState.Route);
                }
                else actor.StateFrames = 0;
                break;
            case EnemyState.Pause:
                break;
            default:
                SetEnemyState(actor, EnemyState.Pause);
                break;
        }
        if (preset.Kind is 6 or 13 || _postBattleGrace > 0 || preset.Sight <= 0f) return;
        if (distance > preset.Sight || MathF.Abs(toPlayer.Y) >= EnemySightHeight) return;
        float facing = DegToRad(actor.Turn.Y);
        float toward = MathF.Atan2(toPlayer.X, toPlayer.Z);
        float off = MathF.Abs(MathF.IEEERemainder(toward - facing, 2f * MathF.PI));
        if (off > DegToRad(preset.Fan) * 0.5f || !FloorReaches(actor.Position, playerPos)) return;
        // Check_Discovery by kind: kinds 2, 3, 4 and 7 reach for the player where they stand, the rest start at it.
        SetEnemyState(actor, preset.Kind is 2 or 3 or 4 or 7 ? EnemyState.Tentacle : EnemyState.Found);
    }

    /// <summary>
    /// Whether the walk floor runs unbroken from one point to another, as Check_InsideFan's Check_Undu walks it: in steps
    /// of 0.1 m, each over a floor no more than <see cref="SightStep"/> above or below the last, ending within 0.1 m of
    /// the floor under the far point. A wall, a gap or a drop between an enemy and the player hides the player from it.
    /// An enemy over no floor hides nothing.
    /// </summary>
    private bool FloorReaches(Vector3 from, Vector3 to)
    {
        if (FloorUnder(from + new Vector3(0f, SightStep, 0f), out float height) < 0) return true;
        var flat = new Vector3(to.X - from.X, 0f, to.Z - from.Z);
        int steps = (int)MathF.Ceiling(flat.Length() / 0.1f);
        for (int step = 1; step <= steps; step++)
        {
            var point = from + flat * (step / (float)steps);
            if (FloorUnder(new Vector3(point.X, height + SightStep, point.Z), out float floor) < 0 || MathF.Abs(floor - height) > SightStep) return false;
            height = floor;
        }
        return FloorUnder(to + new Vector3(0f, SightStep, 0f), out float end) < 0 || MathF.Abs(height - end) < 0.1f;
    }

    /// <summary>How far the floor may rise or fall between two of the sight's steps.</summary>
    private const float SightStep = 0.35f;

    /// <summary>
    /// The end of a wandering enemy's next leg (Enemy_Route's random route): one of the sixteen ways round it that the
    /// floor runs to the leg's length (Check_Wall), at random, the leg's length away; none when the walls close every way.
    /// </summary>
    private Vector3? RouteLeg(FieldActor actor, float stride)
    {
        Span<int> open = stackalloc int[16];
        int count = 0;
        for (int way = 0; way < 16; way++)
        {
            float angle = way / 16f * 2f * MathF.PI;
            var end = actor.Position + new Vector3(MathF.Sin(angle), 0f, MathF.Cos(angle)) * stride;
            if (FloorReaches(actor.Position, end)) open[count++] = way;
        }
        if (count == 0) return null;
        float chosen = open[Random.Shared.Next(count)] / 16f * 2f * MathF.PI;
        return actor.Position + new Vector3(MathF.Sin(chosen), 0f, MathF.Cos(chosen)) * stride;
    }

    private void SetEnemyState(FieldActor actor, EnemyState state)
    {
        actor.EnemyState = state;
        actor.StateFrames = 0;
        actor.TentacleReach = 0f;
        if (state == EnemyState.Chase) actor.ChaseFrames = 0;
        // The state setter (Enemy_ActionReady) starts each state's motion from the enemy's own pack (Set_Motion): its
        // standing, walking and running ones from its arguments at 112, 114 and 116 (Get_DefaultMotion: the script's
        // Enepc parameters), its start at the player and its walk home fixed; all loop but the start.
        var (motion, loops) = state switch
        {
            EnemyState.Pause => (actor.GetArgument(EnemyMotionSlot, 2), true),
            EnemyState.Route => (actor.GetArgument(EnemyMotionSlot + 2, 2), true),
            EnemyState.Chase => (actor.GetArgument(EnemyMotionSlot + 4, 2), true),
            EnemyState.Found => (EnemyFoundMotion, false),
            EnemyState.Threat => (EnemyThreatMotion, true),
            EnemyState.Tentacle => (EnemyTentacleMotion, true),
            _ => (-1, false),
        };
        if (motion >= 0) PlayEnemyMotion(actor, motion, loops);
        // And its sound (EnemySound): standing 1, threatening 7, walking 2, seeing the player 6, running 4, the chase
        // first ending the walk's.
        if (state == EnemyState.Chase) _audio?.Stop(EnemySoundChannel(actor, 2));
        int sound = state switch
        {
            EnemyState.Pause => 1, EnemyState.Threat => 7, EnemyState.Route => 2, EnemyState.Found => 6, EnemyState.Chase => 4, _ => 0,
        };
        if (sound > 0) PlayEnemySound(actor, sound);
    }

    /// <summary>Where the enemies' sounds are heard from (the player, as the enemies' step finds them).</summary>
    private Vector3 _listener;

    private static string EnemySoundChannel(FieldActor actor, int number) => $"enemy{actor.GetHashCode()}_{number}";

    /// <summary>
    /// Plays sound <paramref name="number"/> of the set the place's <c>enese</c> gives an enemy (EnemySound), where the
    /// enemy stands (xglSoundEffectPlay with a place): from the listener, an enemy farther than 6 m is not heard (its
    /// sound is stopped), within the square root of 13 m it is heard whole, and between it fades as 13 ÷ the distance's
    /// square. (The retail also pans it by its bearing, which this does not.)
    /// </summary>
    private void PlayEnemySound(FieldActor actor, int number)
    {
        if (Place?.EnemySounds.TryGetValue(actor.Model, out var set) != true || _catalog == null) return;
        _audio ??= _audioProvider?.Invoke();
        if (_audio == null) return;
        string channel = EnemySoundChannel(actor, number);
        float distance = (actor.Position - _listener).Length();
        if (distance > EnemyHearing) { _audio.Stop(channel); return; }
        var wav = _catalog.EnemySound(set!, number);
        if (wav.Length == 0) return;
        float share = 1f / MathF.Max(1f, distance * distance / EnemyHearingWhole);
        _audio.PlayWav(channel, wav, 20f * MathF.Log10(share));
    }

    /// <summary>
    /// Each step of an enemy (ACT_updateEnemy) holds its walking sound (2) while it walks its route and its running sound
    /// (4) while it chases, and stops each in any other state: xglSoundEffectPosID's SsdSetPlayEffectParam sets a playing
    /// sound where the enemy now stands and plays it again when it has ended, so these sound on for as long as the
    /// state lasts, out past 6 m stopped and back within it heard again. (The host cannot move a playing sound's volume,
    /// so a held sound keeps the volume it started at until it plays again.)
    /// </summary>
    private void KeepEnemySounds(FieldActor actor)
    {
        if (_audio == null) return;
        foreach (var (state, number) in new[] { (EnemyState.Route, 2), (EnemyState.Chase, 4) })
        {
            string channel = EnemySoundChannel(actor, number);
            if (actor.EnemyState != state) _audio.Stop(channel);
            else if ((actor.Position - _listener).Length() > EnemyHearing) _audio.Stop(channel);
            else if (!_audio.IsPlaying(channel)) PlayEnemySound(actor, number);
        }
    }

    /// <summary>How far an enemy's sound carries (6 m) and the square of how far it carries whole (13).</summary>
    private const float EnemyHearing = 6f, EnemyHearingWhole = 13f;

    /// <summary>Where an enemy's standing, walking and running motions lie in its arguments (Get_DefaultMotion, +0x130 of the unit).</summary>
    private const int EnemyMotionSlot = 112;

    /// <summary>The fixed motions of an enemy's pack the state setter plays: starting at the player (5), walking home (2), reaching (10), stunned (12) and sealed (13).</summary>
    private const int EnemyFoundMotion = 0xa, EnemyThreatMotion = 0x1b, EnemyTentacleMotion = 0x1e, EnemyElectricMotion = 0x1d, EnemySealedMotion = 0x1c;

    /// <summary>Plays one of an enemy's own motions, by its number in its pack (ACT_setMotion2).</summary>
    private void PlayEnemyMotion(FieldActor actor, int motion, bool loops)
    {
        if (actor.MotionPack.Length == 0 || _catalog == null) return;
        if (!_actorNodes.TryGetValue(actor, out var nodeId) || !_rigs.TryGetValue(nodeId, out var rig)) return;
        if (!_actorPacks.TryGetValue(actor.MotionPack, out var pack))
            _actorPacks[actor.MotionPack] = pack = _catalog.MotionPack(actor.MotionPack) is { } bytes ? new RetailMotion.Pack(bytes) : null;
        if (pack == null || motion >= pack.Count || pack.Motions[motion] is not { } curve
            || !RetailJoint.SkeletonMatches(curve.Name, rig.Skeleton) && curve.Joints.Count < rig.Body) return;
        rig.Play(curve, -1, -1, 1f, loops);
        SyncRig(nodeId, rig);
    }

    /// <summary>Gives an enemy the way it turns toward (unit +0x9e4); <see cref="TurnEnemy"/> turns it there.</summary>
    private static void FaceTowards(FieldActor actor, Vector3 direction)
    {
        if (direction.X * direction.X + direction.Z * direction.Z < 1e-8f) return;
        actor.AimTurn = RadToDeg(MathF.Atan2(direction.X, direction.Z));
    }

    /// <summary>
    /// Turns an enemy a share of the way toward where it aims, every step (ACT_updateEnemy through
    /// Get_Cursol_by_Reduce_Speed_Angle_Loop): a sixth of the shorter way round, a thirty-sixth while an electric hit
    /// slows it, and not at all while a burn's stun holds it stiff (Enemy_Stiff, state 7).
    /// </summary>
    private static void TurnEnemy(FieldActor actor)
    {
        if (actor.AimTurn is not { } aim) return;
        if ((actor.Hits & EnemyBurnt) != 0 && actor.Held > 0 && actor.Held <= EnemyBurnFrames) return;
        float now = DegToRad(actor.Turn.Y);
        float gap = MathF.IEEERemainder(DegToRad(aim) - now, 2f * MathF.PI);
        float turned = MathF.IEEERemainder(now + gap / ((actor.Hits & EnemyElectric) != 0 ? EnemySlowTurnShare : EnemyTurnShare), 2f * MathF.PI);
        actor.Turn = new Vector3(actor.Turn.X, RadToDeg(turned), actor.Turn.Z);
    }

    /// <summary>The share of the way an enemy turns a step: one sixth, and one thirty-sixth when an electric hit slows it.</summary>
    private const float EnemyTurnShare = 6f, EnemySlowTurnShare = 36f;

    /// <summary>
    /// Moves an enemy a step its way over the walk floor (TM_Enemy_Move_Step): it stands at the floor's height, and where
    /// the floor ends or climbs or drops more than a step it stays where it is.
    /// </summary>
    private void MoveEnemy(FieldActor actor, Vector3 direction, float step)
    {
        direction.Y = 0f;
        float length = direction.Length();
        if (length < 1e-4f) return;
        FaceTowards(actor, direction);
        var next = actor.Position + direction / length * MathF.Min(step, length);
        // A flying enemy keeps its height above the floor as it goes.
        if (FloorUnder(actor.Position + new Vector3(0f, SightStep, 0f), out float under) >= 0)
        {
            if (FloorUnder(new Vector3(next.X, under + SightStep, next.Z), out float floor) < 0 || MathF.Abs(floor - under) > SightStep) return;
            next.Y += floor - under;
        }
        actor.Position = next;
    }

    /// <summary>
    /// The enemy's preset: the place's record its argument 0x2c picks, or, when the script gave it none (−1), the
    /// distances and speed the script wrote into its own arguments (Enemy_Init).
    /// </summary>
    private EnemyPreset EnemyPresetOf(FieldActor actor)
    {
        int index = actor.GetArgument(EnemyTypeSlot, 4);
        if (index >= 0 && index < _enemyPresets.Length) return _enemyPresets[index];
        float Float(int offset) => BitConverter.Int32BitsToSingle(actor.GetArgument(offset, 4));
        return new EnemyPreset(Float(0x04), Float(0x0c), Float(0x10), Float(0x14), Float(EnemyRadiusSlot), actor.GetArgument(0x2a, 1), actor.GetArgument(0x18, 2), 0, Float(0x00), Float(0x08), 0, actor.GetArgument(0x1c, 2),
            30, 5, 25, Float(0x24));
    }

    /// <summary>The frames an enemy stares at the player it has just seen (the Found state's count, 14).</summary>
    private const int EnemyFoundFrames = 14;

    /// <summary>
    /// The thirty-a-second frames after a battle that no enemy sees or meets the player (the player's +0x9f0, 75): the
    /// field it comes back to does not begin another battle at once.
    /// </summary>
    private const int PostBattleGrace = 75;

    private int _postBattleGrace;

    /// <summary>How far above or below an enemy it still sees the player ($gp−0x79ac).</summary>
    private const float EnemySightHeight = 3.2f;

    private EnemyPreset[] _enemyPresets = Array.Empty<EnemyPreset>();

    private void ApplyShadows()
    {
        if (_portableField == null) return;
        foreach (var (actor, nodeId) in _actorNodes)
        {
            if (!actor.ShadowEnabled || !_portableField.HasActor(nodeId)) continue;
            var pos = _portableField.ActorPosition(nodeId);
            _portableField.SetActorShadow(nodeId, new Vector3(pos.X, pos.Y + 0.02f, pos.Z), _portableField.ActorVisible(nodeId));
        }
        if (_playerId >= 0)
        {
            string playerKey = _playerId.ToString();
            if (_portableField.HasActor(playerKey))
            {
                var ppos = _portableField.ActorPosition(playerKey);
                _portableField.SetActorShadow(playerKey, new Vector3(ppos.X, ppos.Y + 0.02f, ppos.Z), _portableField.ActorVisible(playerKey));
            }
        }
    }

    /// <summary>Whether the radar's pictures are on the field the radar is drawn on.</summary>
    private bool _radarPictures;

    /// <summary>The facings whose triangle's picture the field already has.</summary>
    private readonly HashSet<int> _radarMarksGiven = new();

    /// <summary>The radar's drawings, kept between frames.</summary>
    private readonly List<PortableScreenQuad> _radarQuads = new();

    /// <summary>
    /// The radar as GameRadarDraw (0x252fc8) draws it, from GameStep's own place for it (352, 288) in a frame 512 wide
    /// and 448 lines down: the 128-by-128 panel at 359.5, 295.4, the bars 8 wide either side of it from 287.4 to 431.4,
    /// tinted grey (0x80, no change) at alpha 0x60 of 0x80. The window layer the radar is drawn in is 320 by 224.
    /// The player's mark is DrawRadarPing's, at the panel's centre (423.5, 359.4).
    /// </summary>
    private static readonly Vector2 RadarFrame = new(512f, 448f), RadarLayer = new(320f, 224f);
    private static readonly Vector2 RadarPanel = new(359.5f, 295.4f), RadarCentre = new(423.5f, 359.4f);
    private const float RadarBarTop = 287.4f, RadarBarHeight = 144f, RadarBarWidth = 8f, RadarSide = 128f, RadarAlpha = 0x60 / 128f;
    private const float RadarUnit = 4f;

    /// <summary>The facings the radar's triangles are drawn at, and the side of the square each is drawn in (frame pixels).</summary>
    private const int RadarMarkTurns = 64;
    private const float RadarMarkSize = 16f;

    /// <summary>
    /// The radar's triangle for one facing, white, to be tinted (DrawActorPoint): its tip 5 of the frame's pixels ahead of
    /// the character, its base 3 behind and 6 wide; the facing θ points along (sin θ, cos θ), +z down the radar.
    /// </summary>
    private static RasterImage RadarMark(int turn)
    {
        const int Scale = 4, Side = (int)RadarMarkSize * Scale;
        float angle = turn * MathF.Tau / RadarMarkTurns, ax = MathF.Sin(angle), az = MathF.Cos(angle);
        var tip = new Vector2(ax * 5f, az * 5f);
        var left = new Vector2(-ax * 3f + az * 3f, -az * 3f - ax * 3f);
        var right = new Vector2(-ax * 3f - az * 3f, -az * 3f + ax * 3f);
        static float Side2(Vector2 a, Vector2 b, Vector2 p) => (b.X - a.X) * (p.Y - a.Y) - (b.Y - a.Y) * (p.X - a.X);
        var pixels = new byte[Side * Side * 4];
        for (int y = 0; y < Side; y++)
            for (int x = 0; x < Side; x++)
            {
                var p = new Vector2((x + 0.5f) / Scale - RadarMarkSize / 2f, (y + 0.5f) / Scale - RadarMarkSize / 2f);
                float d0 = Side2(tip, left, p), d1 = Side2(left, right, p), d2 = Side2(right, tip, p);
                bool inside = (d0 >= 0 && d1 >= 0 && d2 >= 0) || (d0 <= 0 && d1 <= 0 && d2 <= 0);
                int at = (y * Side + x) * 4;
                pixels[at] = pixels[at + 1] = pixels[at + 2] = 255;
                pixels[at + 3] = (byte)(inside ? 255 : 0);
            }
        return new RasterImage(Side, Side, RasterFormat.Rgba8, pixels);
    }
    private static readonly Vector2 RadarDots = new(425.5f, 360f);
    private int _radarPulse;

    /// <summary>
    /// DrawRadarPing's ring (0x253258): its size byte grows 8 a frame and wraps at 256, a size that GameRadarInit
    /// leaves as it is. The ring runs from half the size out to half of it plus 16, clear inside and dark blue-grey at
    /// its edge, at half the radar's level, about the panel's centre and cut to the square 16 to
    /// 128 from GameStep's place for the radar (352, 288).
    /// </summary>
    private int _radarPing;
    private readonly HashSet<int> _radarPingsGiven = new();
    private static readonly Vector2 RadarPingFrom = new(368f, 304f);
    private const float RadarPingSide = 112f;

    /// <summary>
    /// The ring for one size of DrawRadarPing, its alpha rising from its inner edge out. It is drawn without a picture,
    /// so its colour is the vertices' own bytes (0x60, 0x60, 0x80 of 0xff), mixed in by the radar's ALPHA (0x44).
    /// </summary>
    private static RasterImage RadarPingRing(int size)
    {
        const int Scale = 2, Side = (int)RadarPingSide * Scale;
        float inner = size * 0.5f, outer = (size + 16) * 0.5f;
        var pixels = new byte[Side * Side * 4];
        for (int y = 0; y < Side; y++)
            for (int x = 0; x < Side; x++)
            {
                float dx = RadarPingFrom.X + (x + 0.5f) / Scale - RadarCentre.X, dy = RadarPingFrom.Y + (y + 0.5f) / Scale - RadarCentre.Y;
                float r = MathF.Sqrt(dx * dx + dy * dy);
                int at = (y * Side + x) * 4;
                pixels[at] = pixels[at + 1] = 0x60;
                pixels[at + 2] = 0x80;
                pixels[at + 3] = r < inner || r > outer ? (byte)0 : (byte)MathF.Round((r - inner) / (outer - inner) * 255f);
            }
        return new RasterImage(Side, Side, RasterFormat.Rgba8, pixels);
    }

    /// <summary>The radar's level (0 to 0x80), which GameRadarInit sets to 0 as a place begins.</summary>
    private int _radarLevel;

    private static System.Numerics.Vector2 RadarPoint(float x, float y) => new(x * RadarLayer.X / RadarFrame.X, y * RadarLayer.Y / RadarFrame.Y);

    /// <summary>The radar's pictures that have been loaded and not yet given to the engine with a drawn radar.</summary>
    private Dictionary<string, RasterImage>? _radarFresh;

    private void UpdateRadar()
    {
        _overlay?.ClearCircles();
        if (_portableField == null) return;
        if (!_visible || _catalog == null || _loadImage == null)
        {
            _portableField.HideScreenQuads("radar");
            return;
        }
        // The engine keeps a picture only when the call that gives it draws it, so the panel's pictures are given with
        // the first radar that is drawn, not the first that is asked for (a place that starts on a window draws none).
        Dictionary<string, RasterImage>? pictures = _radarFresh;
        if (!_radarPictures)
        {
            pictures = _radarFresh = new Dictionary<string, RasterImage>(StringComparer.Ordinal);
            foreach (string name in new[] { "radar_panel", "radar_bar_left", "radar_bar_right" })
                if (_catalog.InstalledPath(name) != null) pictures[name] = _loadImage(name);
            if (pictures.Count < 3) return;
            _radarMarksGiven.Clear();
            _radarPingsGiven.Clear();
            _radarPictures = true;
        }
        // GameRadarDraw's level: it halves each frame while a window is open (the place 210 intro's), and otherwise closes
        // half its way to 0x80 (the whole way once within 8); at 0 the radar is not drawn. The panel's alpha and the
        // marks scale with it.
        if (_overlayOpen || !State.RadarDisplay)
        {
            _portableField.HideScreenQuads("radar");
            return;
        }
        // The field's menu keeps it away as a window does (place 230's "Yes, understood", longplay 1153 s).
        if (Window is { Open: true } || Menu is { Visible: true, Ended: false, Items.Count: > 0 }) _radarLevel >>= 1;
        else _radarLevel += 0x80 - _radarLevel < 8 ? 0x80 - _radarLevel : (0x80 - _radarLevel) >> 1;
        if (_radarLevel == 0)
        {
            _portableField.HideScreenQuads("radar");
            return;
        }
        float level = _radarLevel / 128f;
        var tint = new System.Numerics.Vector4(1f, 1f, 1f, RadarAlpha * level);
        _radarQuads.Clear();
        _radarQuads.Add(new PortableScreenQuad("radar_panel", RadarPoint(RadarPanel.X, RadarPanel.Y), RadarPoint(RadarSide, RadarSide), Tint: tint));
        _radarQuads.Add(new PortableScreenQuad("radar_bar_left", RadarPoint(RadarPanel.X - RadarBarWidth, RadarBarTop), RadarPoint(RadarBarWidth, RadarBarHeight), Tint: tint));
        _radarQuads.Add(new PortableScreenQuad("radar_bar_right", RadarPoint(RadarPanel.X + RadarSide, RadarBarTop), RadarPoint(RadarBarWidth, RadarBarHeight), Tint: tint));
        // The ring goes out from the centre, under the marks; it stands still while the game is paused.
        if (_radarPingsGiven.Add(_radarPing))
            (pictures ??= new Dictionary<string, RasterImage>(StringComparer.Ordinal))[$"radar_ping_{_radarPing}"] = RadarPingRing(_radarPing);
        _radarQuads.Add(new PortableScreenQuad($"radar_ping_{_radarPing}", RadarPoint(RadarPingFrom.X, RadarPingFrom.Y), RadarPoint(RadarPingSide, RadarPingSide),
            Tint: new System.Numerics.Vector4(1f, 1f, 1f, (_radarLevel >> 1) / 128f)));
        _radarPing = (_radarPing + 8) & 0xff;
        // DrawRadarInfo (0x253520): every character within 56 across and 48 down of the radar's centre (425.5, 360), at
        // 4 of the frame's pixels to a unit of the field, as a triangle pointing where it faces (DrawActorPoint). A field
        // enemy is yellow, and pulses red (the red steps 16 a frame) only while it chases the player (its state 6) or
        // reaches out (state 10); every other character is green and the player red. Only characters are on it: the
        // map's objects (Uwamono: boxes, crates) are not.
        _radarPulse = (_radarPulse + 16) & 0xff;
        var origin = CurrentPlayerPosition();
        void Mark(float dx, float dz, float heading, System.Numerics.Vector4 colour)
        {
            int turn = (int)MathF.Round(heading / MathF.Tau * RadarMarkTurns) % RadarMarkTurns;
            if (turn < 0) turn += RadarMarkTurns;
            // The field keeps a picture only once a drawing uses it, so each facing's is handed over the first time it shows.
            if (_radarMarksGiven.Add(turn))
                (pictures ??= new Dictionary<string, RasterImage>(StringComparer.Ordinal))[$"radar_mark_{turn}"] = RadarMark(turn);
            _radarQuads.Add(new PortableScreenQuad($"radar_mark_{turn}", RadarPoint(RadarDots.X + dx - RadarMarkSize / 2f, RadarDots.Y + dz - RadarMarkSize / 2f),
                RadarPoint(RadarMarkSize, RadarMarkSize), Tint: colour with { W = colour.W * level }));
        }
        foreach (var (_, actor) in _loaded)
        {
            if (actor.Gone || !actor.Visible || actor.Breakable || _offRadar.Contains(actor)) continue;
            var pos = WorldPosition(actor);
            float dx = (pos.X - origin.X) * RadarUnit, dz = (pos.Z - origin.Z) * RadarUnit;
            if (MathF.Abs(dx) > 56f || MathF.Abs(dz) > 48f) continue;
            var colour = !actor.Enemy ? new System.Numerics.Vector4(0f, 1f, 0f, 1f)
                : actor.EnemyState is EnemyState.Chase or EnemyState.Tentacle ? new System.Numerics.Vector4(_radarPulse / 255f, 0f, 0f, 1f)
                : new System.Numerics.Vector4(1f, 1f, 0f, 1f);
            Mark(dx, dz, DegToRad(actor.Turn.Y), colour);
        }
        float playerHeading = _playerId >= 0 && _portableField.HasActor(_playerId.ToString()) ? _portableField.ActorHeading(_playerId.ToString()) : 0f;
        Mark(0f, 0f, playerHeading, new System.Numerics.Vector4(1f, 0f, 0f, 1f));
        _portableField.ShowScreenQuads("radar", _radarQuads, pictures, System.Numerics.Vector2.Zero);
        _radarFresh = null;
    }

    private void PlaySoundEffect(int id, int volume)
    {
        LastSoundEffect = id;
        if (_catalog == null || _catalog.SoundMoveWav.Length == 0) return;
        _audio ??= _audioProvider?.Invoke();
        if (_audio == null) return;
        int bank = id >> 16, number = id & 0xffff;
        // High half 0 = resident REGIST, 1 = field REGISTCF, 2+ = place's loadse sound sets in the live IOP driver.
        if (bank >= 2)
        {
            _music?.PlayEffect(bank - 2, number);
            return;
        }
        var wav = bank == 1 ? _catalog.FieldSound(number) : _catalog.SystemSound(number);
        if (wav.Length == 0) return;
        float linear = Math.Clamp(volume / 127f, 0.05f, 1f);
        // Each sound plays in its own voice, as the driver's do: a shot does not cut off the aim's sound.
        _audio.PlayWav($"sfx{id}", wav, 20f * MathF.Log10(linear));
    }

    private void StopSoundEffect(int id) => _audio?.Stop($"sfx{id}");

    /// <summary>The system sound a delivered mail plays (<c>Runtime.mailFlag</c> question 4).</summary>
    private const int MailSound = 0x24;

    /// <summary>The kind of object the retail's Driller crane is (<c>ST0140</c>, <c>ST0160</c>: <c>PartsSlot = 20</c>).</summary>
    private const int DrillParts = 20;
    private const int DrillCommandSlot = 50, DrillStateSlot = 60, DrillMovesSlot = 64, DrillTimerSlot = 92;
    private const float DrillRadius = 2.0f;

    /// <summary>The active Driller crane actor on this field, if any (<c>ST0140</c>/<c>ST0160</c>).</summary>
    public FieldActor? DrillActor => _loaded.Select(h => h.Actor)
        .FirstOrDefault(a => !a.Gone && a.GetArgument(PartsSlot, 2) == DrillParts);

    /// <summary>Whether the Driller minigame crane is currently running (<c>DrillCommand(1)</c>).</summary>
    public bool DrillActive => DrillActor is { } drill && drill.GetArgument(DrillCommandSlot, 1) == 1;

    /// <summary>Moves the active Driller crane by <paramref name="delta"/> in world X/Z.</summary>
    public bool MoveDrill(Vector3 delta)
    {
        if (DrillActor is not { } drill || drill.GetArgument(DrillCommandSlot, 1) != 1) return false;
        drill.Position += new Vector3(delta.X, 0f, delta.Z);
        return true;
    }

    /// <summary>Drops the Driller crane head, smashing any breakable container underneath and decrementing move count.</summary>
    public int DropDrill()
    {
        if (DrillActor is not { } drill || drill.GetArgument(DrillCommandSlot, 1) != 1) return 0;
        Vector3 origin = WorldPosition(drill);
        int smashed = 0;
        foreach (var (_, actor) in _loaded)
        {
            if (!actor.Breakable || actor.Broken || actor.Gone || !actor.Visible) continue;
            if (actor.GetArgument(PartsSlot, 2) is not (CrateParts or TrapParts)) continue;
            Vector3 pos = WorldPosition(actor);
            float dx = pos.X - origin.X, dz = pos.Z - origin.Z;
            if (dx * dx + dz * dz <= DrillRadius * DrillRadius)
            {
                actor.SetArgument(BrokenSlot, 1, 1);
                smashed++;
            }
        }
        int moves = drill.GetArgument(DrillMovesSlot, 4);
        if (moves > 0) drill.SetArgument(DrillMovesSlot, 4, moves - 1);
        return smashed;
    }

    private void AdvanceDrill(double delta)
    {
        if (DrillActor is not { } drill) return;
        int cmd = drill.GetArgument(DrillCommandSlot, 1);
        if (cmd != 1) return;
        bool anyCrateLeft = false;
        foreach (var (_, actor) in _loaded)
        {
            if (actor.Breakable && !actor.Broken && !actor.Gone && actor.Visible && actor.GetArgument(PartsSlot, 2) is CrateParts or TrapParts)
            {
                anyCrateLeft = true;
                break;
            }
        }
        int moves = drill.GetArgument(DrillMovesSlot, 4);
        int timer = drill.GetArgument(DrillTimerSlot, 4);
        if (timer > 0)
        {
            int next = Math.Max(0, timer - Math.Max(1, (int)Math.Round(delta * 30.0)));
            drill.SetArgument(DrillTimerSlot, 4, next);
            timer = next;
        }
        if (!anyCrateLeft)
        {
            // All containers broken: mark mission clear and stop the crane.
            drill.SetArgument(DrillStateSlot, 4, 1);
            drill.SetArgument(DrillCommandSlot, 1, 0);
        }
        else if (moves == 0 && timer == 0)
        {
            drill.SetArgument(DrillStateSlot, 4, 2);
            drill.SetArgument(DrillCommandSlot, 1, 0);
        }
    }

    /// <summary>The place in the argument block where the retail keeps the flag that says an object is broken.</summary>
    private const int BrokenSlot = 4;

    /// <summary>The place in the argument block where the retail keeps the number the broken event carries.</summary>
    private const int CallSlot = 48;

    /// <summary>The place in the argument block where the retail keeps the kind of object the object is.</summary>
    private const int PartsSlot = 0;

    /// <summary>The kind of object a save point is (InitUwamono's kind 6, InitSaveSymbol; ST0251 sets it on its 0x7006).</summary>
    private const int SaveParts = 6;

    /// <summary>The kinds of the item box (InitItemBox) and the shop symbol (InitShopSymbol).</summary>
    private const int ItemBoxParts = 4, ShopParts = 7;

    /// <summary>
    /// The kinds of the item lying in the open (InitItemSymbol), which the player takes by walking into it, and of the
    /// special symbol (InitSpecialSymbol), which an item box raises out of itself as it opens.
    /// </summary>
    private const int ItemSymbolParts = 5, SpecialParts = 10;

    /// <summary>
    /// How the symbols move each of the retail's frames (MAP_updateUnitItemSymbol, MAP_updateUnitSpecialSymbol): they
    /// turn 0.05 radians; a special symbol rising out of its box climbs 0.03 m and grows by 0.06 until it is whole.
    /// </summary>
    private const float SymbolRise = 0.03f, SymbolGrowth = 0.06f;

    /// <summary>How near the player comes to an item in the open to take it (MAP_updateUnitItemSymbol's CheckDist3D below 0.8 m).</summary>
    private const float SymbolReach = 0.8f;

    /// <summary>The sound the player takes an item in the open with (MAP_updateUnitItemSymbol).</summary>
    private const int SymbolSound = 6;

    /// <summary>How far the save symbol turns each of the retail's frames (MAP_updateUnitSaveSymbol), in radians.</summary>
    private const float SaveSpin = 0.05f;

    /// <summary>The retail's field frames a second, which the save symbol's spin counts in.</summary>
    private const float FieldRate = 30f;

    /// <summary>
    /// The model the retail's own kind of object draws, by the kind the script gave it: the item box its box (the
    /// second box for 0x7008), the save and shop symbols theirs (InitItemBox, InitSaveSymbol, InitShopSymbol). The
    /// objects 0x7001 to 0x7004 draw the table's first four models whatever their kind (MAP_LoadUwamonoResource gives
    /// every object from 0x1000 the table's model at its number less 0x7001): place 230's 0x7001 is the drum the
    /// tutorial shows (longplay 1142 s).
    /// </summary>
    private string UwamonoModel(FieldActor actor)
    {
        var models = _catalog?.UwamonoModels() ?? Array.Empty<RetailCatalog.UwamonoModel>();
        int entry = actor.GetArgument(PartsSlot, 2) switch
        {
            ItemBoxParts => actor.ModelId == 0x7008 ? 7 : 4,
            SaveParts => 5,
            ShopParts => 6,
            ItemSymbolParts or SpecialParts => SymbolModel(actor),
            _ when actor.ModelId is >= 0x7001 and <= 0x7004 => actor.ModelId - 0x7001,
            _ => -1,
        };
        return entry >= 0 && entry < models.Length ? models[entry].Name : "";
    }

    /// <summary>
    /// The entry of the table a symbol draws (SetItemSymbolRsrc): 0x7009 to 0x700e the table's 8 to 13; 0x7000 by what
    /// its serial's box holds: gold 8, an item 9 below number 15 and 10 above, kind 1 11 below 70 and 12 above, kind 2
    /// 12, kind 3 11 below 128 and 12 above, an event item 13. Others draw their own model.
    /// </summary>
    private int SymbolModel(FieldActor actor)
    {
        if (actor.ModelId is >= 0x7009 and <= 0x700e) return actor.ModelId - 0x7001;
        if (actor.ModelId != 0x7000 || _catalog?.ItemBox(actor.GetArgument(SerialSlot, 2)) is not { } contents) return -1;
        if (contents.Gold != 0) return 8;
        return contents.Kind switch
        {
            0 => contents.Item < 0xf ? 9 : 10,
            1 => contents.Item < 0x46 ? 11 : 12,
            2 => 12,
            3 => contents.Item < 0x80 ? 11 : 12,
            10 => 13,
            _ => -1,
        };
    }

    /// <summary>Whether an object is a special symbol: kind 10, or an item symbol numbered 0x7033 to 0x7037 (InitItemSymbol).</summary>
    private static bool IsSpecialSymbol(FieldActor actor) =>
        actor.GetArgument(PartsSlot, 2) == SpecialParts || actor.GetArgument(PartsSlot, 2) == ItemSymbolParts && actor.ModelId is >= 0x7033 and <= 0x7037;

    /// <summary>Where the item box's lid turns about in its model (InitItemBox: its part 1's place), or null for any other object.</summary>
    private Vector3? LidHinge(FieldActor actor) =>
        actor.GetArgument(PartsSlot, 2) == ItemBoxParts && _catalog?.UwamonoModels() is { } models && (actor.ModelId == 0x7008 ? 7 : 4) is var entry
            && entry < models.Length && models[entry].Name == actor.Model ? models[entry].Hinge : null;

    /// <summary>The item box's lid: its model's group 1 (part 1).</summary>
    private const int LidGroup = 1;

    /// <summary>The frames over which the item box's lid turns a radian (MAP_drawUnitItemBox's RotX(count / 9)).</summary>
    private const float LidTurn = 9f;

    /// <summary>The frames the item box's lid turns for (MAP_updateUnitItemBox opens it when its count passes 16), and the count an opened box starts at (InitItemBox).</summary>
    private const int LidFrames = 16;

    /// <summary>The argument the player's circle sets to open the box (checkTalkPoint: byte 4), which the box sets on its special symbol to raise it.</summary>
    private const int OpenSlot = 4;

    /// <summary>The serial of the special symbol an item box raises as it opens (byte 5, -1 for none).</summary>
    private const int SymbolSlot = 5;

    /// <summary>The item box's serial (InitItemBox: the halfword at 2, below 0x25a), which numbers its opened flag and its contents.</summary>
    private const int SerialSlot = 2;

    /// <summary>The sound the item box plays as it opens (the word at 0x34: InitItemBox makes it 6 for 0x7005 and 0x39 for 0x7008).</summary>
    private const int OpenSoundSlot = 0x34;

    /// <summary>
    /// How near the player stands to open a box (checkItemBox): within 1.8 m up or down, its distance across squared
    /// below the box's larger reach (0.3 m) squared and one, and facing it within 60 degrees.
    /// </summary>
    private const float BoxHeight = 1.8f, BoxReach = 0.3f, BoxFacing = 1.0471976f;

    private double _boxTicks;

    /// <summary>
    /// Starts the item boxes as InitItemBox does: the sound each opens with, its special symbol hidden in it, and a box
    /// already opened standing open; the special symbols hidden until raised (InitSpecialSymbol), and the items in the
    /// open already taken gone (InitItemSymbol).
    /// </summary>
    private void StartItemBoxes()
    {
        foreach (var (_, actor) in _loaded)
        {
            if (IsSpecialSymbol(actor))
            {
                actor.Visible = false;
                actor.Step = 0;
                continue;
            }
            if (actor.GetArgument(PartsSlot, 2) == ItemSymbolParts)
            {
                actor.Step = 0;
                if (State.ItemBoxOpened(actor.GetArgument(SerialSlot, 2))) actor.Gone = true;
                continue;
            }
            if (actor.GetArgument(PartsSlot, 2) != ItemBoxParts) continue;
            if (actor.ModelId is 0x7005 or 0x7008) actor.SetArgument(OpenSoundSlot, actor.ModelId == 0x7005 ? 6 : 0x39, 4);
            if (State.ItemBoxOpened(actor.GetArgument(SerialSlot, 2))) { actor.Step = 3; actor.Count = LidFrames; }
            else { actor.Step = 0; actor.Count = 0; }
        }
    }

    /// <summary>
    /// Opens the item boxes the player has asked to open, a step each of the retail's frames (MAP_updateUnitItemBox):
    /// asked, the box plays its sound; next frame it gives what it holds (taskItemGet), raises its special symbol and
    /// its lid starts to turn; the lid turns a frame at a time until its count passes 16, and the box stands open. The
    /// symbols move in the same frames.
    /// </summary>
    private void OpenItemBoxes(double delta)
    {
        _boxTicks += delta * FieldRate;
        for (; _boxTicks >= 1; _boxTicks--)
            foreach (var (_, actor) in _loaded)
            {
                if (IsSpecialSymbol(actor))
                {
                    RaiseSymbol(actor);
                    continue;
                }
                if (actor.GetArgument(PartsSlot, 2) == ItemSymbolParts)
                {
                    TakeSymbol(actor);
                    continue;
                }
                if (actor.GetArgument(PartsSlot, 2) != ItemBoxParts) continue;
                switch (actor.Step)
                {
                    case 0 when actor.GetArgument(OpenSlot, 1) != 1:
                        // A script may make the box's glow before it names the unit a box: the shut box takes it up.
                        foreach (var effect in _effects.Values)
                            if (effect.Owner == null && ReferenceEquals(ActorOf(effect.Caster), actor)) OwnEffect(effect, effect.Caster);
                        break;
                    case 0:
                        actor.Step = 1;
                        if (actor.GetArgument(OpenSoundSlot, 4) is >= 0 and var sound) PlaySoundEffect(sound, 127);
                        ClearUnitEffects(actor);
                        break;
                    case 1:
                        actor.Count++;
                        GiveItemBox(actor.GetArgument(SerialSlot, 2));
                        actor.Step = 2;
                        if ((sbyte)actor.GetArgument(SymbolSlot, 1) is var raised and >= 0)
                            foreach (var (_, symbol) in _loaded)
                                if (symbol.Serial == raised) symbol.SetArgument(OpenSlot, 1, 1);
                        break;
                    case 2:
                        if (++actor.Count > LidFrames) actor.Step = 3;
                        break;
                    case 3:
                        ClearUnitEffects(actor);
                        break;
                }
            }
    }

    /// <summary>
    /// Moves a special symbol a frame (MAP_updateUnitSpecialSymbol): hidden until its box raises it, it then shows from
    /// nothing, climbing and growing each frame until it is whole, and turns from then on.
    /// </summary>
    private static void RaiseSymbol(FieldActor symbol)
    {
        switch (symbol.Step)
        {
            case 0 when symbol.GetArgument(OpenSlot, 1) == 1:
                symbol.Step = 1;
                symbol.Visible = true;
                symbol.Count = 0;
                symbol.Scale = Vector3.Zero;
                break;
            case 1:
                symbol.Turn = symbol.Turn with { Y = symbol.Turn.Y + RadToDeg(SaveSpin) };
                symbol.Position = symbol.Position with { Y = symbol.Position.Y + SymbolRise };
                float size = ++symbol.Count * SymbolGrowth;
                if (size > 1f)
                {
                    size = 1f;
                    symbol.Step = 2;
                }
                symbol.Scale = new Vector3(size);
                break;
            case 2:
                symbol.Turn = symbol.Turn with { Y = symbol.Turn.Y + RadToDeg(SaveSpin) };
                break;
        }
    }

    /// <summary>
    /// Moves an item in the open a frame (MAP_updateUnitItemSymbol): it turns, and when the player comes within reach
    /// while no window is up it is taken (taskItemGet), with its sound, and is gone.
    /// </summary>
    private void TakeSymbol(FieldActor symbol)
    {
        if (symbol.Gone || symbol.Step != 0) return;
        symbol.Turn = symbol.Turn with { Y = symbol.Turn.Y + RadToDeg(SaveSpin) };
        if (_portableField == null || _playerId < 0 || !_portableField.HasActor(_playerId.ToString()) || Window is { Open: true }) return;
        if (Vector3.Distance(CurrentPlayerPosition(), WorldPosition(symbol)) >= SymbolReach) return;
        symbol.Step = 1;
        symbol.Gone = true;
        GiveItemBox(symbol.GetArgument(SerialSlot, 2));
        PlaySoundEffect(SymbolSound, 127);
    }

    /// <summary>
    /// Gives what item box <paramref name="serial"/> holds and says so (taskItemGet): its flag is set, and its gold or
    /// its items (as many as it holds, up to 99) are added.
    /// </summary>
    private void GiveItemBox(int serial)
    {
        if (_catalog?.ItemBox(serial) is not { } contents) return;
        State.OpenItemBox(serial);
        if (contents.Gold != 0)
        {
            State.AddGold(contents.Gold);
            SayObtained($"Obtained {contents.Gold} G.");
            return;
        }
        int count = Math.Min(contents.Count, 99);
        for (int added = 0; added < Math.Max(count, 1); added++) State.AddItem(contents.Item, 1, contents.Kind);
        // An event item's name stands in the names' light blue (taskItemGet's \x0c 32 9b be … \x0c 80 80 80).
        string name = contents.Kind == 10
            ? $"/[color(0x329bbe)]{_catalog.ItemName(contents.Kind, contents.Item)}/[color(0x808080)]"
            : _catalog.ItemName(contents.Kind, contents.Item);
        SayObtained(count switch
        {
            1 => $"Obtained {name}.",
            < 10 => $"Obtained {count} {name}.",
            _ => $"Obtained {count} {name}",
        });
    }

    /// <summary>Shows the window that says what was obtained (createItemGetWin), which waits for the button and closes.</summary>
    private void SayObtained(string text)
    {
        if (Window is { Open: true }) return;
        Window ??= new FieldWindow();
        Window.Print(new[] { $"{text}/[waitkey(64)]/[close()]" });
    }

    /// <summary>
    /// The item box the player's circle opens (checkItemBox), or null: of the shut boxes within reach, in front of the
    /// box (its side away from the lid's hinge) and that the player faces, the nearest.
    /// </summary>
    private FieldActor? ItemBoxInReach()
    {
        if (_portableField == null || _playerId < 0 || !_portableField.HasActor(_playerId.ToString())) return null;
        var origin = CurrentPlayerPosition();
        float heading = _portableField.ActorHeading(_playerId.ToString());
        FieldActor? nearest = null;
        float best = float.MaxValue;
        foreach (var (_, actor) in _loaded)
        {
            if (actor.GetArgument(PartsSlot, 2) != ItemBoxParts || actor.Step != 0 || actor.Gone || !actor.Visible) continue;
            var at = WorldPosition(actor);
            float dx = at.X - origin.X, dy = at.Y - origin.Y, dz = at.Z - origin.Z, across = dx * dx + dz * dz;
            if (MathF.Abs(dy) >= BoxHeight || across >= BoxReach * BoxReach + 1f || across >= best) continue;
            float turn = MathF.Atan2(dx, dz) - heading;
            turn = MathF.IEEERemainder(turn, MathF.Tau);
            if (MathF.Abs(turn) >= BoxFacing) continue;
            float yaw = DegToRad(actor.Turn.Y);
            if (-dx * MathF.Sin(yaw) - dz * MathF.Cos(yaw) >= 0f) continue;
            nearest = actor;
            best = across;
        }
        return nearest;
    }

    /// <summary>Turns the save symbols, as the retail turns each a step every frame.</summary>
    private void SpinSymbols(double delta)
    {
        foreach (var (_, actor) in _loaded)
            if (!actor.Gone && actor.GetArgument(PartsSlot, 2) == SaveParts)
                actor.Turn = actor.Turn with { Y = actor.Turn.Y + RadToDeg(SaveSpin) * (float)(delta * FieldRate) };
    }

    /// <summary>
    /// Whether the player has pressed the circle beside a save point since the session last looked: the session opens
    /// the Save screen and clears it.
    /// </summary>
    public bool SavePointUsed { get; set; }

    /// <summary>Whether the script asked for the U.M.N.'s mail screen (<c>Runtime.mailExec</c>).</summary>
    public bool MailRequested { get; set; }

    /// <summary>Whether the player stands within reach of a save point.</summary>
    private bool NearSavePoint()
    {
        var origin = CurrentPlayerPosition();
        foreach (var actor in _cast.Values)
        {
            if (actor.Gone || actor.GetArgument(PartsSlot, 2) != SaveParts) continue;
            float dx = actor.Position.X - origin.X, dz = actor.Position.Z - origin.Z;
            if (dx * dx + dz * dz <= TalkDistance * TalkDistance) return true;
        }
        return false;
    }

    /// <summary>The kind of object the retail's crate is: the crate the player breaks, which the engine takes away.</summary>
    private const int CrateParts = 2;

    /// <summary>The kind of object the retail's trap is: the object the player breaks with a shot.</summary>
    private const int TrapParts = 3;

    /// <summary>The number the retail knows the model of its own trigger by: the trigger is taken away without a word.</summary>
    private const int TriggerModel = 0x7012;

    /// <summary>The frames the retail's broken crate is still drawn for before it is hidden.</summary>
    private const int CrateFrames = 3;

    /// <summary>The frames the retail's broken trap is still drawn for.</summary>
    private const int TrapFrames = 5;

    /// <summary>The node the player's actor is drawn as, or "" when the place has no player.</summary>
    public string PlayerNode => _playerId >= 0 ? _playerId.ToString() : "";

    /// <summary>The place's item boxes (InitItemBox's kind 4).</summary>
    public IReadOnlyList<FieldActor> ItemBoxes => _loaded.Where(held => held.Actor.GetArgument(PartsSlot, 2) == ItemBoxParts).Select(held => held.Actor).ToList();

    /// <summary>The objects the place's script made that the player can break.</summary>
    public IReadOnlyList<FieldActor> BreakableActors => _loaded.Where(held => held.Actor.Breakable).Select(held => held.Actor).ToList();

    /// <summary>The field's enemies (the script's <c>xeno/Enepc</c> actors).</summary>
    public IReadOnlyList<FieldActor> EnemyActors => _loaded.Where(held => held.Actor.Enemy).Select(held => held.Actor).ToList();

    /// <summary>
    /// The objects the player can break: one that is broken is taken away, and the place's script is told of it with
    /// the number the script gave the object.
    /// </summary>
    /// <remarks>
    /// The retail breaks an object when a shot hits it, when the crane hits it, or when the script itself says so; all
    /// three write the same flag. The event carries the number the script gave the object, and an object without one
    /// raises no event at all.
    /// </remarks>
    private void Breakables()
    {
        // The retail's map units count their frames thirty times a second, as its field does.
        bool tick = _physicsFrames / 2 != _unitTick;
        _unitTick = _physicsFrames / 2;
        // A hidden object comes out where its container stood once the container is broken (MAP_updateUnitHide).
        foreach (var (_, actor) in _loaded)
        {
            if (actor.HiddenIn is not { Broken: true } container) continue;
            actor.HiddenIn = null;
            actor.Position = container.Position;
            actor.Visible = true;
            if (actor.GetArgument(PartsSlot, 2) == CrateParts && actor.ModelId is > 0 and < MapUnitLimit && _mapPartPlaces.ContainsKey(actor.ModelId))
                SetStageVisible(actor.ModelId, true);
        }
        foreach (var (_, actor) in _loaded)
        {
            if (!actor.Breakable || actor.Gone || actor.HiddenIn != null) continue;
            int flag = actor.GetArgument(BrokenSlot, 1);
            int parts = actor.GetArgument(PartsSlot, 2);
            if (parts == TrapParts)
            {
                StepTrap(actor, flag, tick);
                continue;
            }
            if (flag == 0) continue;
            // Only the retail's own crate and trap are broken by this flag; in the other objects it means something else.
            if (parts != CrateParts) continue;
            if (!actor.Broken)
            {
                // The crate is broken (MAP_updateUnitKoware): it bursts into its effect where it stands, its own effects
                // are taken away, and the place's script is told of it with the number the script gave it.
                actor.Broken = true;
                actor.Count = 0;
                PlayBrokenSound(actor);
                BurstTrap(actor, actor.GetArgument(TrapEffectSlot, 4));
                ClearUnitEffects(actor);
                int call = actor.GetArgument(CallSlot, 2);
                if (call != -1) Script?.Break(call);
                continue;
            }
            // It is drawn for three frames more, then hidden, its part of the map with it (nmlModelSetPartsVisible), and
            // taken away once its frames (0x3c) are counted.
            if (!tick) continue;
            actor.Count++;
            if (actor.Count >= CrateFrames && actor.Visible)
            {
                actor.Visible = false;
                if (actor.ModelId is > 0 and < MapUnitLimit && _mapPartPlaces.ContainsKey(actor.ModelId)) SetStageVisible(actor.ModelId, false);
            }
            if (actor.Count > actor.GetArgument(TrapFramesSlot, 4)) actor.Gone = true;
        }
    }

    /// <summary>The objects numbered below this are the map's own units, each standing for a part of the map (Unit_CreateUwamono).</summary>
    private const int MapUnitLimit = 0x1000;

    /// <summary>
    /// A crate's set-up (InitMapKoware, GetPartsSize): one the script gave no effect bursts into its kind's (the size
    /// table's word at 0x24); one of the map's own units stands where its part of the map does (GetPartsPos).
    /// </summary>
    /// <summary>
    /// The sound of a broken object (UwamonoBrokenSe): the script's own (0x34) when it gave one, otherwise by the object's
    /// make (its byte 0x32): 0x10006 for 1, 0x10007 for 2 and 0x10003 for the rest.
    /// </summary>
    private void PlayBrokenSound(FieldActor actor)
    {
        int own = actor.GetArgument(OpenSoundSlot, 4);
        PlaySoundEffect(own != -1 ? own : (sbyte)actor.GetArgument(MakeSlot, 1) switch { 1 => 0x10006, 2 => 0x10007, _ => 0x10003 }, 127);
    }

    private const int MakeSlot = 0x32;

    private void SetUpCrate(FieldActor actor)
    {
        int kind = actor.GetArgument(SerialSlot, 2);
        _breakableSizes ??= _catalog?.BreakableSizes() ?? Array.Empty<(int, Vector3)>();
        var traps = _catalog?.BreakableTraps() ?? Array.Empty<(int Hits, int Effect)>();
        if (actor.GetArgument(TrapEffectSlot, 4) == -1 && kind >= 0 && kind < traps.Length) actor.SetArgument(TrapEffectSlot, traps[kind].Effect, 4);
        if (actor.ModelId is > 0 and < MapUnitLimit && _mapPartPlaces.TryGetValue(actor.ModelId, out var place))
        {
            actor.Position = place.Position;
            actor.Turn = new Vector3(0f, place.Yaw, 0f);
        }
    }

    /// <summary>The thirty-a-second tick the map units last counted.</summary>
    private long _unitTick;

    /// <summary>
    /// The trap's words: the radius its burst reaches (a float at 0x24), the frames its burst hits for (0x3c) and the
    /// effect it bursts into (0x40).
    /// </summary>
    private const int TrapReachSlot = 0x24, TrapFramesSlot = 0x3c, TrapEffectSlot = 0x40;

    /// <summary>The radius the trap set-up gives every trap's burst.</summary>
    private const float TrapReach = 3f;

    /// <summary>The effect a trap the script finishes with bursts into, whatever its kind.</summary>
    private const int TrapPuffEffect = 0x259;

    /// <summary>The frames a hit enemy stands in its damage (Enemy_Damage_Explosion), and the stun a burn adds (+0x4e).</summary>
    private const int EnemyDamageFrames = 30, EnemyBurnFrames = 300;

    /// <summary>
    /// The steps an electric hit stands an enemy in its damage (the state setter's case 12: 90, where a burn and a seal
    /// stand 30), and how long an electric hit slows it and a seal holds it after (+0x50 grows by 300, +0x52 is set to 300).
    /// </summary>
    private const int EnemyElectricDamageFrames = 90, EnemyLingerFrames = 300;

    /// <summary>
    /// An enemy's damage is over (Enemy_Damage_*, Enemy_Stiff): its hit flag goes, so a trap can hit it again; a burn's
    /// flag and effect go with its stun. A burnt or stunned enemy walks back where it stood (state 2), a sealed one
    /// stands (state 1), and one hit by a burst alone hunts the player at once (state 6).
    /// </summary>
    private void EndDamage(FieldActor actor)
    {
        int hits = actor.Hits;
        actor.Hits &= ~(EnemyHit | EnemyBurnt);
        if ((hits & EnemyBurnt) != 0 && (actor.Hits & (EnemyElectric | EnemySealed)) == 0) ClearUnitEffects(actor);
        SetEnemyState(actor, (hits & (EnemyBurnt | EnemyElectric)) != 0 ? EnemyState.Threat
            : (hits & EnemySealed) != 0 ? EnemyState.Pause : EnemyState.Chase);
    }

    /// <summary>
    /// Counts down how long an electric hit slows an enemy and a seal holds it (ACT_updateEnemy, every step): when one
    /// runs out its flag goes, and with the last of them the hit's effect on it.
    /// </summary>
    private void WearOffHits(FieldActor actor)
    {
        bool ended = false;
        if (actor.ElectricFrames > 0 && --actor.ElectricFrames == 0) { actor.Hits &= ~EnemyElectric; ended = true; }
        if (actor.SealFrames > 0 && --actor.SealFrames == 0) { actor.Hits &= ~EnemySealed; ended = true; }
        if (ended && (actor.Hits & (EnemyBurnt | EnemyElectric | EnemySealed)) == 0) ClearUnitEffects(actor);
    }

    /// <summary>The kind of the trap set-up's own records begin at: models 0x7001 to 0x7004 the first four, the rest the fifth.</summary>
    private const int TrapKinds = 127, OtherTrapKind = TrapKinds + 4;

    /// <summary>
    /// The trap set-up (0x2c58d0) for a trap with a model: models 0x7001 to 0x7004 take the hits and the effect of their
    /// own record (kinds 127 to 130); the rest take the hits of kind 131, and the effect of the record 127 past their kind,
    /// or kind 131's without a kind. The burst reaches three metres. The script's own effect is kept.
    /// </summary>
    private void SetUpTrap(FieldActor actor)
    {
        var traps = _catalog?.BreakableTraps() ?? Array.Empty<(int Hits, int Effect)>();
        bool own = actor.ModelId is >= 0x7001 and <= 0x7004;
        int row = own ? TrapKinds + actor.ModelId - 0x7001 : OtherTrapKind;
        if (row < traps.Length) actor.Hits = traps[row].Hits;
        actor.SetArgument(TrapReachSlot, BitConverter.SingleToInt32Bits(TrapReach), 4);
        if (actor.GetArgument(TrapEffectSlot, 4) != -1) return;
        int kind = actor.GetArgument(SerialSlot, 2);
        int effectRow = own ? row : kind >= 0 ? TrapKinds + kind : OtherTrapKind;
        if (effectRow < traps.Length) actor.SetArgument(TrapEffectSlot, traps[effectRow].Effect, 4);
    }

    /// <summary>
    /// A trap's update (MAP_updateUnitTrap): the shot's flag (1) bursts it into its own effect where it stands, the
    /// script's (2) into a puff; either hides it, takes away its effects and tells the script with the number the script
    /// gave it. The retail's own point (0x7012) is taken away without a word. A puff is gone after five frames; a burst
    /// loses its shape after five, hits the enemies it reaches until its frames end, and is gone the frame after.
    /// </summary>
    private void StepTrap(FieldActor actor, int flag, bool tick)
    {
        if (actor.Step == 0)
        {
            if (flag is not (1 or 2)) return;
            actor.Broken = true;
            if (actor.ModelId == TriggerModel)
            {
                actor.Gone = true;
                return;
            }
            actor.Step = flag == 1 ? 3 : 1;
            actor.Count = 0;
            // A shot trap sounds by what it does to the enemies (fire and burn 0x10003, its electric 0x10004, 0x10005,
            // and its 0x4000000 0x1000a); one without hits, and one the script bursts, sounds as a broken object.
            int sound = flag != 1 ? 0 : actor.Hits switch
            {
                var h when (h & 0x400000) != 0 => 0x10004,
                var h when (h & 0x800000) != 0 => 0x10005,
                var h when (h & 0x3000000) != 0 => 0x10003,
                var h when (h & 0x4000000) != 0 => 0x1000a,
                _ => 0,
            };
            if (sound != 0) PlaySoundEffect(sound, 127);
            else PlayBrokenSound(actor);
            BurstTrap(actor, flag == 1 ? actor.GetArgument(TrapEffectSlot, 4) : TrapPuffEffect);
            actor.Visible = false;
            ClearUnitEffects(actor);
            int call = actor.GetArgument(CallSlot, 2);
            if (call != -1) Script?.Break(call);
            return;
        }
        if (!tick) return;
        actor.Count++;
        if (actor.Count >= TrapFrames) actor.SetArgument(ShapeSlot, 0, 1);
        if (actor.Step == 1)
        {
            if (actor.Count >= TrapFrames) actor.Gone = true;
            return;
        }
        int frames = actor.GetArgument(TrapFramesSlot, 4);
        if (actor.Count < frames) HitEnemies(actor);
        else if (actor.Count > frames) actor.Gone = true;
    }

    /// <summary>The effect a trap bursts into, where it stands and turned as it is (sefCreateEffectCf with its place).</summary>
    private void BurstTrap(FieldActor actor, int number)
    {
        if (number < 0) return;
        var effect = new Effect
        {
            Id = number,
            GroupId = $"trap_burst_{number}_{_effectCounter++}",
            Sim = new EffectSimulation { Definition = _catalog?.Effect(number) },
            Translate = WorldPosition(actor),
            Rotate = actor.Turn,
            Called = true,
            Shown = true,
        };
        effect.Sim.Rewind();
        effect.Sim.Shown = true;
        _effects[new object()] = effect;
    }

    /// <summary>
    /// The enemies a trap's burst reaches (GivesEnemyDamage): each one shown, not yet hit and nearer than the burst's
    /// reach is hit, once, with the hit its trap gives: an electric trap (0x400000) stuns it, a burning one (0x800000)
    /// burns it, 0x1000000 gives 0x4000000, 0x4000000 seals it and 0x2000000 hits it alone.
    /// </summary>
    private void HitEnemies(FieldActor trap)
    {
        float reach = BitConverter.Int32BitsToSingle(trap.GetArgument(TrapReachSlot, 4));
        var at = WorldPosition(trap);
        foreach (var (_, enemy) in _loaded)
        {
            if (!enemy.Enemy || enemy.Gone || !enemy.Visible || (enemy.Hits & EnemyHit) != 0) continue;
            if (Vector3.Distance(WorldPosition(enemy), at) >= reach) continue;
            int hit = (trap.Hits & 0x400000) != 0 ? EnemyElectric
                : (trap.Hits & 0x800000) != 0 ? EnemyBurnt
                : (trap.Hits & 0x1000000) != 0 ? 0x4000000
                : (trap.Hits & 0x4000000) != 0 ? EnemySealed
                : 0;
            enemy.Hits |= EnemyHit | hit;
            enemy.Held = hit == EnemyElectric ? EnemyElectricDamageFrames : EnemyDamageFrames + (hit == EnemyBurnt ? EnemyBurnFrames : 0);
            if (hit == EnemyElectric) enemy.ElectricFrames += EnemyLingerFrames;
            if (hit == EnemySealed) enemy.SealFrames = EnemyLingerFrames;
            if (hit is EnemyElectric or EnemySealed) PlayEnemyMotion(enemy, hit == EnemyElectric ? EnemyElectricMotion : EnemySealedMotion, true);
            StrikeEnemy(enemy, hit);
        }
    }

    /// <summary>The enemy's flags a trap's hit gives it: hit at all, burnt, stunned by electricity, sealed.</summary>
    private const int EnemyHit = 0x800000, EnemyBurnt = 0x1000000, EnemyElectric = 0x2000000, EnemySealed = 0x8000000;

    /// <summary>
    /// What an enemy's hit shows (the enemy's state setter, 0x2d3828, states 11 to 13): the screen's word of the hit
    /// (0x2e5 burnt, 0x2e4 stunned, 0x2e6 sealed), made without a place, and the hit's own effect on the enemy (0x2e0,
    /// 0x2df, 0x2e1).
    /// </summary>
    private void StrikeEnemy(FieldActor enemy, int hit)
    {
        var (word, own) = hit switch
        {
            EnemyBurnt => (0x2e5, 0x2e0),
            EnemyElectric => (0x2e4, 0x2df),
            EnemySealed => (0x2e6, 0x2e1),
            _ => (-1, -1),
        };
        if (word < 0) return;
        var screen = new Effect
        {
            Screen = true,
            Id = word,
            GroupId = $"enemy_hit_{word}_{_effectCounter++}",
            Sim = new EffectSimulation { Definition = _catalog?.Effect(word) },
            Called = true,
            Shown = true,
        };
        screen.Sim.Rewind();
        screen.Sim.Shown = true;
        _effects[new object()] = screen;
        var effect = new Effect
        {
            Id = own,
            GroupId = $"enemy_hit_{own}_{_effectCounter++}",
            Sim = new EffectSimulation { Definition = _catalog?.Effect(own) },
            Owner = enemy,
            Called = true,
            Shown = true,
        };
        effect.Sim.Anchor = _ => _actorNodes.TryGetValue(enemy, out var node) && _portableField?.HasActor(node) == true
            ? _portableField.ActorWorldMatrix(node)
            : System.Numerics.Matrix4x4.CreateTranslation(WorldPosition(enemy));
        effect.Sim.Rewind();
        effect.Sim.Shown = true;
        _effects[new object()] = effect;
    }

    /// <summary>
    /// Puts the actors where the script has moved them, turns them as it has turned them and shows the ones it has
    /// hidden.
    /// </summary>
    private void ApplyActors()
    {
        if (_portableField == null) return;
        foreach (var (actor, nodeId) in _actorNodes)
        {
            if (_portableField.HasActor(nodeId))
            {
                var scale = actor.SymmetryY ? new Vector3(-MathF.Abs(actor.Scale.X), actor.Scale.Y, actor.Scale.Z) : actor.Scale;
                SetActorPose(nodeId, WorldPosition(actor), actor.Turn, scale);
                _portableField.SetActorVisible(nodeId, actor.Visible && !actor.Gone && !HiddenByBattle(nodeId) && !_umnCovered);
            }
            if (actor.Gaze.Target != GazeTarget.Default) ApplyActorGaze(actor, nodeId);
        }
        FollowFaces();
    }

    /// <summary>
    /// Puts each face model on its body's head, where the body stands and as its head is turned, and each item box's
    /// lid on its box, turned about its hinge by the frames the box has counted over nine (MAP_drawUnitItemBox's
    /// RotX(count / 9)).
    /// </summary>
    private void FollowFaces()
    {
        if (_portableField == null) return;
        foreach (var (box, bodyId, lidId, hinge) in _lids)
        {
            if (!_portableField.HasActor(bodyId) || !_portableField.HasActor(lidId)) continue;
            var placed = System.Numerics.Matrix4x4.CreateTranslation(-hinge) * System.Numerics.Matrix4x4.CreateRotationX(box.Count / LidTurn)
                * System.Numerics.Matrix4x4.CreateTranslation(hinge) * _portableField.ActorWorldMatrix(bodyId) with { M41 = 0f, M42 = 0f, M43 = 0f };
            var at = _portableField.ActorPosition(bodyId) + placed.Translation;
            _portableField.SetActorBasisTransform(lidId, at, placed with { M41 = 0f, M42 = 0f, M43 = 0f });
            _portableField.SetActorVisible(lidId, _portableField.ActorVisible(bodyId));
        }
        foreach (var (bodyId, faceId) in _faceLinks)
        {
            if (!_portableField.HasActor(bodyId) || !_portableField.HasActor(faceId)) continue;
            // A body held in the camera's frame is placed by the frame it was given there.
            if (_cameraFrames.TryGetValue(bodyId, out var held)) _portableField.SetActorBasisTransform(faceId, held.Translation, held with { M41 = 0f, M42 = 0f, M43 = 0f });
            else _portableField.SetActorBasisTransform(faceId, _portableField.ActorPosition(bodyId), _portableField.ActorWorldMatrix(bodyId));
            _portableField.SetActorVisible(faceId, _portableField.ActorVisible(bodyId));
            if (_rigs.TryGetValue(bodyId, out var bodyRig) && bodyRig.Head >= 0
                && _rigs.TryGetValue(faceId, out var faceRig) && faceRig.Face >= 0)
            {
                var change = bodyRig.WorldPose(bodyRig.Head) * bodyRig.Rest(bodyRig.Head).Inverse();
                faceRig.Put(faceRig.Face, change * faceRig.Rest(faceRig.Face));
                SyncRig(faceId, faceRig);
            }
        }
    }

    private void ApplyActorGaze(FieldActor actor, string nodeId)
    {
        if (_portableField == null || !_rigs.TryGetValue(nodeId, out var rig) || rig.Head < 0) return;
        if (!_portableField.HasActor(nodeId)) return;
        Vector3? target = actor.Gaze.Target switch
        {
            GazeTarget.Camera => _portableField.CameraGlobalPosition,
            GazeTarget.Point => actor.Gaze.Point,
            GazeTarget.Character or GazeTarget.Unit when ActorOf(actor.Gaze.Object) is { } other
                && _actorNodes.TryGetValue(other, out var otherId) && _portableField.HasActor(otherId) => _portableField.ActorPosition(otherId),
            _ => null,
        };
        if (target is not { } point) return;
        var head = rig.WorldPose(rig.Head).Origin;
        var world = _portableField.ActorWorldMatrix(nodeId);
        var to = Matrix4x4.Invert(world, out var inv) ? Vector3.Transform(point, inv) : point;
        var dir = to - head;
        float yaw = Math.Clamp(MathF.Atan2(dir.X, dir.Z), -0.9f, 0.9f) * 0.7f;
        float pitch = Math.Clamp(MathF.Atan2(dir.Y, MathF.Sqrt(dir.X * dir.X + dir.Z * dir.Z)), -0.5f, 0.5f) * 0.7f;
        rig.Turn(rig.Head, RetailJoint.JointBasis.RotationY(yaw) * RetailJoint.JointBasis.RotationX(-pitch), head);
        SyncRig(nodeId, rig);
    }

    /// <summary>
    /// Draws the window and the menu in the engine's own dialogue layer, as the field's script has them.
    /// </summary>
    /// <remarks>
    /// The engine's dialogue layer draws a game's own window: the game gives it the text, the rectangle, the line to
    /// single out and the marker, and the engine draws them.
    /// </remarks>
    private void DrawWindow()
    {
        if (_portableField == null) return;
        var window = Window;
        bool show = window != null && window.Open;
        if (show && window != null)
        {
            // A window the script places nowhere stands where the retail's own does: across the foot of the screen,
            // from 36, 350 (the longplay's tutorial windows span 36 to 616 across and 350 to 432 down).
            var location = window.X > 0 || window.Y > 0 ? new Vector2(window.X, window.Y) : DefaultWindowLocation;
            Vector2? pos = location / 2f;
            // A window with a size of its own (the battle's messages) keeps it.
            // The retail's own window ends at 616 across, not as far in from the right as it starts from the left.
            // A field window is the retail's one box wherever the script moves it (TWIN_init2).
            Vector2? size = window.Width > 0 && window.Height > 0 ? new Vector2(window.Width, window.Height) / 2f
                : new Vector2((DefaultWindowRight - DefaultWindowLocation.X) / 2f, RetailScreen.Y / 2f - DefaultWindowLocation.Y / 2f - 8f);
            var markerSize = size.Value;
            Vector2? marker = window.Waiting ? new Vector2(markerSize.X - 10f, markerSize.Y - 8f) : null;
            // A blank first line is the retail's own (place 210's "Virtual Tutorial" stands on the second line); only the end is trimmed.
            string text = window.Text.TrimEnd('\r', '\n');
            string body = window.Speaker.Length > 0 ? $"{window.Speaker}\n{text}" : text;
            // The field's own windows set their lines as the retail does: three to a window 82 high, 26 of the frame's 480
            // lines apart, the first a little under the window's top (the longplay's tutorial windows, 811 and 814 s).
            // Its wait marker is a gold arrow just after the last word (811 s: 6 after "Virtual Tutorial", 9 by 6).
            bool fieldWindow = !(window.Width > 0 && window.Height > 0);
            if (fieldWindow && window.Waiting) marker = WindowMarkerOffset;
            // The retail's letters and marker, once installed, are drawn over the box; the engine's label is the fallback.
            bool lettered = fieldWindow && WindowPicturesReady();
            if (lettered) marker = null;
            _portableField.SetDialogueBox(WindowChannel, new PortableDialogueBox(lettered ? "" : body, pos, size, ShowPortrait: false, Marker: marker, Fill: WindowFill, DisplayBlend: true, Lines: WindowLines,
                TextPadding: fieldWindow ? WindowTextPadding : null, FontSize: fieldWindow ? WindowFontSize : 0, LineHeight: fieldWindow ? WindowLineHeight : 0f,
                MarkerAfterText: fieldWindow, MarkerTint: fieldWindow ? WindowMarkerTint : null, MarkerSize: fieldWindow ? WindowMarkerSize : null));
            string lettering = window.Lettering.TrimEnd('\r', '\n');
            if (lettered) WindowLetters(window, lettering, pos.Value, size.Value);
            else { _portableField.HideScreenQuads(WindowLettersKey); _windowWriting = false; }
            _windowOpen = true;
        }
        else if (_windowOpen)
        {
            _portableField.CloseDialogue(WindowChannel);
            _portableField.HideScreenQuads(WindowLettersKey);
            _windowOpen = false;
        }

        var menu = Menu;
        bool choices = menu != null && menu.Visible && menu.Items.Count > 0 && !menu.Ended;
        if (choices && menu != null && WindowPicturesReady())
        {
            MenuLetters(menu);
            _menuOpen = true;
        }
        else if (choices && menu != null)
        {
            var text = string.Join("\n", menu.Items);
            _portableField.SetDialogueBox(MenuChannel, new PortableDialogueBox(
                text,
                new Vector2(menu.X / 2f, menu.Y / 2f),
                new Vector2(160f, 16f + 12f * menu.Items.Count),
                HighlightLine: menu.Cursor,
                ShowPortrait: false,
                Wrap: false,
                Fill: WindowFill, DisplayBlend: true, Lines: WindowLines));
            _menuOpen = true;
        }
        else if (_menuOpen)
        {
            _portableField.CloseDialogue(MenuChannel);
            _portableField.HideScreenQuads(MenuLettersKey);
            _menuOpen = false;
        }
    }

    private const string WindowLettersKey = "field_window";
    private static readonly string[] WindowPictureNames = { RetailMenuScreen.FontPicture, "menu_marker_0", "menu_marker_1", "menu_marker_2", "menu_marker_3",
        "menu_arrow_0", "menu_arrow_1", "menu_arrow_2", "menu_arrow_3", "menu_arrow_4", "menu_arrow_5", "menu_arrow_6", "menu_arrow_7" };
    private const string MenuLettersKey = "field_menu";
    private readonly List<PortableScreenQuad> _menuQuads = new();

    /// <summary>
    /// How far the menu's box stands in from the menu's place, in the 512-by-448 frame: TMENU_drawDefault draws the box
    /// 16 right and down of it (place 10's dive seat menu, longplay 3188 s, from 247, 97).
    /// </summary>
    private const float MenuBoxInset = 16f;
    private const float MenuTextIn = 22f, MenuArrowIn = 6f, MenuTextDown = 2f, MenuArrowDown = 6f, MenuRightMargin = 38f, MenuBottomMargin = 6f;

    /// <summary>
    /// Draws the field's menu as the retail does: its choices in the retail's own font in a window's box, the lines a
    /// window's 24 apart, the gold arrow turning beside the choice under the cursor.
    /// </summary>
    private void MenuLetters(FieldMenu menu)
    {
        if (_portableField == null || _catalog == null) return;
        _menuQuads.Clear();
        var screen = new RetailMenuScreen(_menuQuads, _windowPictures, _catalog.SystemFont);
        float pitch = WindowLineHeight * 2f;
        float widest = 0f;
        foreach (string item in menu.Items) widest = MathF.Max(widest, screen.TextWidth(item));
        float width = MenuTextIn + widest + MenuRightMargin, height = menu.Items.Count * pitch + MenuBottomMargin;
        FollowOwner(menu, width, height);
        float left = menu.X + MenuBoxInset, top = menu.Y + MenuBoxInset;
        _portableField.SetDialogueBox(MenuChannel, new PortableDialogueBox("", new Vector2(left / 1.6f, top / 2f), new Vector2(width / 1.6f, height / 2f),
            ShowPortrait: false, Wrap: false, Fill: WindowFill, DisplayBlend: true, Lines: WindowLines));
        for (int row = 0; row < menu.Items.Count; row++)
            screen.Text(menu.Items[row], left + MenuTextIn, top + MenuTextDown + row * pitch, edged: true);
        screen.Quad($"menu_arrow_{_windowFrame / 4 % 8}", left + MenuArrowIn, top + MenuArrowDown + menu.Cursor * pitch, 16, 16, System.Numerics.Vector4.One);
        Dictionary<string, RasterImage>? fresh = null;
        foreach (var quad in _menuQuads)
            if (quad.TextureName.Length > 0 && !_menuGiven.Contains(quad.TextureName) && _windowPictures.TryGetValue(quad.TextureName, out var picture))
                (fresh ??= new Dictionary<string, RasterImage>(StringComparer.Ordinal))[quad.TextureName] = picture;
        _portableField.ShowScreenQuads(MenuLettersKey, _menuQuads, fresh, System.Numerics.Vector2.Zero);
        if (fresh != null) _menuGiven.UnionWith(fresh.Keys);
        _windowFrame++;
    }

    private readonly HashSet<string> _menuGiven = new(StringComparer.Ordinal);
    private readonly List<PortableScreenQuad> _windowQuads = new();
    private readonly Dictionary<string, RasterImage> _windowPictures = new(StringComparer.Ordinal);
    private readonly HashSet<string> _windowGiven = new(StringComparer.Ordinal);
    private int _windowFrame;

    /// <summary>Whether the window's lettering is still typing its page.</summary>
    private bool _windowWriting;

    /// <summary>The physics frames the field has run, which its script's clock counts by.</summary>
    private long _physicsFrames;

    /// <summary>The script's ticks that have fallen due and not yet run.</summary>
    private int _scriptTicks;

    /// <summary>
    /// How much of the last place's picture still shows over the new one, of <see cref="DissolveOpaque"/>: taskMapChange
    /// draws the picture the place change kept with this fixed alpha, from 128 down by 4 a pass of the field's loop
    /// (30 a second), so it is gone in about a second (longplay 3199 s).
    /// </summary>
    private int _dissolve;
    private const int DissolveOpaque = 0x80, DissolveStep = 4;

    /// <summary>The letters that have fallen due to be typed and not yet shown.</summary>
    private int _windowSteps;

    /// <summary>The part of the window's text the retail has typed so far.</summary>
    private string _windowTyped = "";

    /// <summary>Whether the retail's font and window marker are installed, loading them the first time.</summary>
    private bool WindowPicturesReady()
    {
        if (_catalog == null || _loadImage == null) return false;
        foreach (string name in WindowPictureNames)
        {
            if (_windowPictures.ContainsKey(name)) continue;
            if (_catalog.InstalledPath(name) == null) return false;
            _windowPictures[name] = _loadImage(name);
        }
        return true;
    }

    /// <summary>
    /// Sets the field window's text in the retail's own font, as the message windows set theirs: each letter at its
    /// size in the 512-by-448 frame with its dark edge a texel right and down, the lines 24 apart (the longplay's 26 of
    /// 480, 811 and 814 s), and while the window waits the gold marker bobbing just after the last word.
    /// </summary>
    private void WindowLetters(FieldWindow window, string body, Vector2 pos, Vector2 size)
    {
        if (_portableField == null || _catalog == null) return;
        const float Across = 512f / 320f, Down = 2f;
        _windowQuads.Clear();
        var screen = new RetailMenuScreen(_windowQuads, _windowPictures, _catalog.SystemFont);
        float x = (pos.X + WindowTextPadding.X) * Across, y = (pos.Y + WindowTextPadding.Y) * Down;
        // The retail types its message a letter a frame (place 230's "This place is" to "…space constructed", 31
        // letters in half a second, longplay 1123.5 to 1124 s) and shows its marker once the page is written. Text the
        // window goes on with after the button (a full window scrolling on) is typed on from where it stood.
        string plain = window.Text.TrimEnd('\r', '\n');
        if (!plain.StartsWith(_windowTyped, StringComparison.Ordinal)) _windowTyped = "";
        _windowTyped = plain[..Math.Min(_windowTyped.Length + _windowSteps, plain.Length)];
        _windowSteps = 0;
        bool written = _windowTyped.Length == plain.Length;
        _windowWriting = !written;
        if (!written)
        {
            int letters = 0, at = 0;
            while (at < body.Length && letters < _windowTyped.Length)
            {
                int close;
                if (body.AsSpan(at).StartsWith("/[color(") && (close = body.IndexOf(']', at)) > 0) { at = close + 1; continue; }
                letters++;
                at++;
            }
            body = body[..at];
        }
        var end = screen.Text(body, x, y, edged: true, width: (int)((size.X - 2f * WindowTextPadding.X) * Across), pitch: (int)(WindowLineHeight * Down), last: FieldWindow.RowsShown);
        // The speaker's name stands over the box, at its left edge, so the box keeps its three lines for the message
        // (place 230's "Shion", longplay 1124 s).
        if (window.Speaker.Length > 0) screen.Text(window.Speaker, pos.X * Across + WindowSpeakerOffset.X, y + WindowSpeakerOffset.Y, edged: true);
        // The marker's bar bobs through its four frames at 7.5 a second.
        if (window.Waiting && written) screen.Quad($"menu_marker_{_windowFrame / 8 % 4}", end.X + WindowMarkerGap.X, end.Y + WindowMarkerGap.Y, 16, 16, System.Numerics.Vector4.One);
        _windowFrame++;
        Dictionary<string, RasterImage>? fresh = null;
        foreach (var quad in _windowQuads)
            if (quad.TextureName.Length > 0 && !_windowGiven.Contains(quad.TextureName) && _windowPictures.TryGetValue(quad.TextureName, out var picture))
                (fresh ??= new Dictionary<string, RasterImage>(StringComparer.Ordinal))[quad.TextureName] = picture;
        _portableField.ShowScreenQuads(WindowLettersKey, _windowQuads, fresh, System.Numerics.Vector2.Zero);
        if (fresh != null) _windowGiven.UnionWith(fresh.Keys);
    }

    /// <summary>
    /// Gives a field window the font and row width its letters are laid out in, so it fills its rows as the retail's
    /// does; a window with a size of its own (the battle's) shows all it is given.
    /// </summary>
    private FieldWindow? Fit(FieldWindow? window)
    {
        if (window == null || _catalog == null || window.Width > 0 && window.Height > 0) return window;
        var location = window.X > 0 || window.Y > 0 ? new Vector2(window.X, window.Y) : DefaultWindowLocation;
        float across = location == DefaultWindowLocation ? (DefaultWindowRight - location.X) / 2f : MathF.Max(RetailScreen.X / 2f - location.X, 120f);
        window.Font = _catalog.SystemFont;
        window.RowWidth = (int)((across - 2f * WindowTextPadding.X) * (512f / 320f));
        return window;
    }

    /// <summary>Where the speaker's name stands, from the box's left edge across and from its first line down, in the 512-by-448 frame.</summary>
    private static readonly System.Numerics.Vector2 WindowSpeakerOffset = new(3f, -36f);

    /// <summary>Where the window's marker stands from the end of the last line, in the 512-by-448 frame.</summary>
    private static readonly System.Numerics.Vector2 WindowMarkerGap = new(8f, 8f);

    /// <summary>Whether an overlay (Field Menu, Shop, Battle, or Minigame) is currently pausing field input and encounters.</summary>
    public bool OverlayOpen
    {
        get => _overlayOpen;
        set
        {
            // The retail draws no field under a battle or a menu, so its radar is not there either; it comes back from
            // nothing (GameRadarInit's level 0) when the field does.
            if (value && _portableField != null) _portableField.HideScreenQuads("radar");
            if (value) _radarLevel = 0;
            _overlayOpen = value;
        }
    }
    private bool _overlayOpen;

    /// <summary>
    /// The player presses a key: the menu takes the key while it is open, and the window takes it while it waits.
    /// </summary>
    /// <param name="event">The input the player gave.</param>
    public bool HandleKey(int key)
    {
        if (OverlayOpen || key == 0) return false;
        // The retail's own input counts the buttons the player presses.
        _button = key;
        if (key == FieldWindow.ConfirmKey) _eventPress = true;
        if (Menu is { } menu && menu.Items.Count > 0 && !menu.Ended)
        {
            if (key == KeyUp) menu.Move(-1);
            else if (key == KeyDown) menu.Move(1);
            else if (key == FieldWindow.ConfirmKey) menu.Choose();
            else return false;
            return true;
        }
        // A press while the page is still being typed writes it out; the next one answers it.
        if (key == FieldWindow.ConfirmKey && _windowWriting && Window is { Waiting: true } typing)
        {
            _windowTyped = typing.Text.TrimEnd('\r', '\n');
            _windowWriting = false;
            return true;
        }
        if (Window is { } window && window.Waiting)
        {
            int before = window.Signal;
            window.Press(key);
            if (!window.Waiting || window.Signal != before)
                return true;
        }
        if (DrillActive)
        {
            const float step = 0.6f;
            if (key == KeyUp) { MoveDrill(new Vector3(0, 0, -step)); return true; }
            if (key == KeyDown) { MoveDrill(new Vector3(0, 0, step)); return true; }
            if (key == KeyLeft) { MoveDrill(new Vector3(-step, 0, 0)); return true; }
            if (key == KeyRight) { MoveDrill(new Vector3(step, 0, 0)); return true; }
            if (key == FieldWindow.ConfirmKey) { DropDrill(); return true; }
        }
        if (key == FieldWindow.ConfirmKey && HasControl && Talk())
            return true;
        if (key == FieldWindow.ConfirmKey && HasControl && ItemBoxInReach() is { } box)
        {
            box.SetArgument(OpenSlot, 1, 1);
            return true;
        }
        if (key == FieldWindow.ConfirmKey && HasControl && NearSavePoint())
        {
            SavePointUsed = true;
            return true;
        }
        if (key == KeyShoot && HasControl && Shoot())
            return true;
        if (key is KeyL1 or KeyR1 && HasControl && TurnAim(key == KeyR1))
            return true;
        return false;
    }

    /// <summary>The argument that says an object can be shot (the word at 0x44: odd when it can; InitMapKoware makes it one when the script leaves it at -1).</summary>
    private const int ShootableSlot = 0x44;

    /// <summary>The arguments of a breakable's size: its own size (0xc, halved across), its offset (0x18) and its shape (0x2d).</summary>
    private const int SizeSlot = 0xc, SizeOffsetSlot = 0x18, ShapeSlot = 0x2d;

    /// <summary>How far above or below the player a shootable object may stand when the height is checked (AimHeightCheck).</summary>
    private const float AimHeight = 0.3f;

    /// <summary>The aim cursor's effects (DrawActiveCursol): round each object in reach, and round the aimed one.</summary>
    private const int ReachCursorEffect = 0x2e2, AimCursorEffect = 0x2e3;

    /// <summary>The cursor's size against its object's (0.55 of its mean half size) and the smallest and largest it is drawn.</summary>
    private const float CursorScale = 0.55f, CursorLargest = 2f;

    /// <summary>The sound an object coming into reach plays, and the sound of turning the aim (AimMapUnit).</summary>
    private const int ReachSound = 0x10001, TurnAimSound = 3, ShotSound = 0x10002;

    /// <summary>The object the shot is aimed at (AimMapUnit's target), or null.</summary>
    public FieldActor? AimTarget { get; private set; }

    /// <summary>The objects in reach of the shot this frame (AimMapUnit's flag 0x40000), nearest to the left of the screen first.</summary>
    private readonly List<FieldActor> _inReach = new();

    /// <summary>The cursors drawn round the objects in reach: the effect's key and whether it is the aimed one's.</summary>
    private readonly Dictionary<FieldActor, (object Key, bool Aimed)> _cursors = new();

    private (int Shape, Vector3 Size)[]? _breakableSizes;

    /// <summary>
    /// The shape and size of a breakable (GetPartsSize): its own size when its arguments give one (half across and
    /// deep), or its kind's from the table, and its offset added (half across and deep); the shape its arguments give,
    /// or its kind's.
    /// </summary>
    private (int Shape, Vector3 Size) BreakableSize(FieldActor actor)
    {
        _breakableSizes ??= _catalog?.BreakableSizes() ?? Array.Empty<(int, Vector3)>();
        int kind = actor.GetArgument(SerialSlot, 2);
        // A kind of -1 (most crates) reads the 0x30 bytes before the retail's table, which are all zero: no shape, no size.
        var table = kind >= 0 && kind < _breakableSizes.Length ? _breakableSizes[kind] : (Shape: 0, Size: Vector3.Zero);
        float Float(int slot) => BitConverter.Int32BitsToSingle(actor.GetArgument(slot, 4));
        var size = Float(SizeSlot) > 0f ? new Vector3(Float(SizeSlot) * 0.5f, Float(SizeSlot + 4), Float(SizeSlot + 8) * 0.5f) : table.Size;
        size += new Vector3(Float(SizeOffsetSlot) * 0.5f, Float(SizeOffsetSlot + 4), Float(SizeOffsetSlot + 8) * 0.5f);
        int shape = (sbyte)actor.GetArgument(ShapeSlot, 1) is var own and not -1 ? own : table.Shape;
        return (shape, size);
    }

    /// <summary>
    /// How far a breakable stands from the player for the shot (CheckCornerDist): across the floor to its centre, less
    /// its radius when it is round, or less the reach of its nearest corner when it is a box.
    /// </summary>
    private float AimDistance(FieldActor actor, Vector3 from)
    {
        var at = WorldPosition(actor);
        float dx = at.X - from.X, dz = at.Z - from.Z, across = MathF.Sqrt(dx * dx + dz * dz);
        var (shape, size) = BreakableSize(actor);
        if (shape == 1) return across - size.X;
        if (shape != 2) return across;
        float x = MathF.Min(MathF.Abs(dx), size.X), z = MathF.Min(MathF.Abs(dz), size.Z);
        return across - MathF.Sqrt(x * x + z * z);
    }

    /// <summary>
    /// Whether the shot can aim at an object (CheckBrokenMapUnit, AimHeightCheck, CheckCornerDist): one that is there,
    /// not broken and marked to be shot, level with the player when the height is checked, and within the shot's reach.
    /// The retail's look check (AimMapUnitLookCheck) asks only when its flags are set: the wall's ray by
    /// Runtime.setShootIDCheck, which no script calls, and the other objects by setShootUwaCheck, which ST2830 and ST2839
    /// only turn off, so it never stops the aim.
    /// </summary>
    private bool Aimable(FieldActor actor, Vector3 from)
    {
        if (!actor.Breakable || actor.Broken || actor.Gone || !actor.Visible || actor.GetArgument(BrokenSlot, 1) == 1) return false;
        // The crates and the traps wear the cursor (MAP_updateUnitKoware, MAP_updateUnitTrap).
        if (actor.GetArgument(PartsSlot, 2) is not (CrateParts or TrapParts)) return false;
        int shootable = actor.GetArgument(ShootableSlot, 4);
        if (shootable != -1 && (shootable & 1) == 0) return false;
        if (State.ShootHeightCheck && MathF.Abs(WorldPosition(actor).Y - from.Y) >= AimHeight) return false;
        return AimDistance(actor, from) <= (State.ShootRange > 0f ? State.ShootRange : 5f);
    }

    /// <summary>
    /// Aims the shot each frame (AimMapUnit): the objects in reach, each that comes into reach with its sound; the aim
    /// stays on its object while that is in reach, and goes to the nearest otherwise (CheckNearMapUnit). Each object
    /// in reach wears the cursor, the aimed one its own (DrawActiveCursol).
    /// </summary>
    private void Aim()
    {
        var reach = new List<FieldActor>();
        if (State.ShootEnabled && HasControl && !OverlayOpen && _portableField != null && _playerId >= 0 && _portableField.HasActor(_playerId.ToString()))
        {
            var from = CurrentPlayerPosition();
            foreach (var (_, actor) in _loaded)
                if (Aimable(actor, from))
                {
                    reach.Add(actor);
                    if (!_inReach.Contains(actor)) PlaySoundEffect(ReachSound, 127);
                }
            // The objects are ordered as they stand across the screen, left to right, for the aim to turn through.
            reach.Sort((a, b) => _portableField.ProjectToScreen(WorldPosition(a)).X.CompareTo(_portableField.ProjectToScreen(WorldPosition(b)).X));
            if (AimTarget == null || !reach.Contains(AimTarget))
                AimTarget = reach.Count == 0 ? null : reach.MinBy(actor => AimDistance(actor, from));
        }
        else AimTarget = null;
        _inReach.Clear();
        _inReach.AddRange(reach);
        ShowCursors();
    }

    /// <summary>Turns the aim to the next object in reach to the right (R1) or the left (L1), round to the other end, with its sound.</summary>
    private bool TurnAim(bool right)
    {
        if (_inReach.Count == 0) return false;
        PlaySoundEffect(TurnAimSound, 127);
        int at = AimTarget is { } aimed ? _inReach.IndexOf(aimed) : -1;
        AimTarget = _inReach[((at < 0 ? 0 : at + (right ? 1 : -1)) + _inReach.Count) % _inReach.Count];
        return true;
    }

    /// <summary>
    /// The cursors round the objects in reach (DrawActiveCursol): 0x2e3 round the aimed one and 0x2e2 round the rest,
    /// each carried by its object and as large as 0.55 of its mean half size, from 0.55 to 2; gone with the object's reach.
    /// </summary>
    private void ShowCursors()
    {
        foreach (var actor in _cursors.Keys.ToList())
            if (!_inReach.Contains(actor) || _cursors[actor].Aimed != (actor == AimTarget)) DropCursor(actor);
        foreach (var actor in _inReach)
        {
            if (_cursors.ContainsKey(actor)) continue;
            bool aimed = actor == AimTarget;
            int number = aimed ? AimCursorEffect : ReachCursorEffect;
            var size = BreakableSize(actor).Size;
            float scale = Math.Clamp((size.X + size.Y + size.Z) / 3f * CursorScale, CursorScale, CursorLargest);
            var effect = new Effect
            {
                Id = number,
                GroupId = $"aim_cursor_{number}_{_effectCounter++}",
                Sim = new EffectSimulation { Definition = _catalog?.Effect(number), Size = new Vector3(scale) },
                Scale = new Vector3(scale),
                Owner = actor,
                Called = true,
                Shown = true,
            };
            var unit = actor;
            effect.Sim.Anchor = _ => _actorNodes.TryGetValue(unit, out var node) && _portableField?.HasActor(node) == true
                ? _portableField.ActorWorldMatrix(node)
                : System.Numerics.Matrix4x4.CreateTranslation(WorldPosition(unit));
            effect.Sim.AnchorUnit = 0.1f;
            effect.Sim.Rewind();
            effect.Sim.Shown = true;
            var key = new object();
            _effects[key] = effect;
            _cursors[actor] = (key, aimed);
        }
    }

    /// <summary>Takes a cursor away from its object.</summary>
    private void DropCursor(FieldActor actor)
    {
        if (!_cursors.Remove(actor, out var cursor) || !_effects.Remove(cursor.Key, out var effect)) return;
        Undraw(effect);
    }

    /// <summary>
    /// Fires the player's field shot: breaks the aimed object (AimMapUnit's target), or, when nothing is aimed at, the
    /// nearest visible crate or trap within <see cref="GameState.ShootRange"/>, by writing the retail's broken flag
    /// (<see cref="BrokenSlot"/> = 1).
    /// </summary>
    public bool Shoot(Vector3? from = null)
    {
        if (!State.ShootEnabled) return false;
        if (from == null && AimTarget is { } aimed)
        {
            aimed.SetArgument(BrokenSlot, 1, 1);
            PlaySoundEffect(ShotSound, 127);
            return true;
        }
        Vector3 origin = from is { } f ? f : CurrentPlayerPosition();
        FieldActor? best = null;
        float bestDistance = State.ShootRange > 0f ? State.ShootRange : 5f;
        foreach (var (_, actor) in _loaded)
        {
            if (!actor.Breakable || actor.Broken || actor.Gone || !actor.Visible) continue;
            int parts = actor.GetArgument(PartsSlot, 2);
            if (parts != CrateParts && parts != TrapParts) continue;
            Vector3 pos = WorldPosition(actor);
            float dx = pos.X - origin.X, dz = pos.Z - origin.Z;
            float distance = MathF.Sqrt(dx * dx + dz * dz);
            if (distance <= bestDistance)
            {
                bestDistance = distance;
                best = actor;
            }
        }
        if (best == null) return false;
        best.SetArgument(BrokenSlot, 1, 1);
        PlaySoundEffect(ShotSound, 127);
        return true;
    }


    private static Vector3 WorldPosition(FieldActor actor)
    {
        var position = actor.Position;
        var parent = actor.Parent;
        for (int depth = 0; parent != null && depth < 8; depth++, parent = parent.Parent)
            position += parent.Position;
        return position;
    }

    /// <summary>Interaction radii on the field for <c>Chr.talkto</c> and <c>Chr.touchto</c>.</summary>
    public const float TalkDistance = 2.5f, TouchDistance = 1.2f;

    /// <summary>The actors the place's script made: one for each of its own objects that holds one.</summary>
    public IReadOnlyList<FieldActor> ScriptActors => _cast.Values.ToList();

    /// <summary>The actors the stage script bound a <c>Chr.talkto</c> handler to.</summary>
    public IReadOnlyList<FieldActor> TalkActors => _cast.Values.Where(actor => actor.TalkHandler.Length > 0).ToList();

    /// <summary>The actors the stage script bound a <c>Chr.touchto</c> handler to.</summary>
    public IReadOnlyList<FieldActor> TouchActors => _cast.Values.Where(actor => actor.TouchHandler.Length > 0).ToList();

    /// <summary>
    /// Talks to the nearest visible actor with a <c>Chr.talkto</c> handler within <see cref="TalkDistance"/> of
    /// <paramref name="from"/> (or the player's current position when omitted).
    /// </summary>
    public bool Talk(Vector3? from = null)
    {
        if (Script is not { } script) return false;
        Vector3 origin = from is { } f ? f : CurrentPlayerPosition();
        object? bestPeer = null;
        string bestMethod = "";
        float bestDistance = TalkDistance;
        foreach (var (peer, actor) in _cast)
        {
            if (actor.TalkHandler.Length == 0 || !actor.Visible || actor.Gone) continue;
            float dx = actor.Position.X - origin.X, dz = actor.Position.Z - origin.Z;
            float distance = MathF.Sqrt(dx * dx + dz * dz);
            if (distance <= bestDistance)
            {
                bestDistance = distance;
                bestPeer = peer;
                bestMethod = actor.TalkHandler;
            }
        }
        if (bestPeer == null) return false;
        Window ??= new FieldWindow();
        if (!script.InvokeHandler(bestMethod, bestPeer, Window)) return false;
        // createTalkTask makes the character talked to the windows' owner until the talk ends (talktoObserver).
        _talkOwner = (bestPeer, bestMethod);
        return true;
    }

    /// <summary>The character the player is talking to and its talk handler: the windows' owner (XTK_setWindowOwner).</summary>
    private (object Peer, string Method)? _talkOwner;

    /// <summary>
    /// Stands a menu the script gave no place beside the character the player is talking to, as TW_setPos does each
    /// frame: the point 1.6 m above the character on the 512-by-448 frame, the box above it by its height and 16 more,
    /// and to its side toward the middle of the screen by half its width and 16, both 40 further for each metre the
    /// camera is nearer than 2.5; then kept 8 inside the frame's left, right and top and no lower than 224. Place 10's
    /// dive seat researcher (longplay 3188 s) has his Yes/No to his upper right.
    /// </summary>
    private void FollowOwner(FieldMenu menu, float width, float height)
    {
        if (!menu.Follows || _talkOwner is not { } owner || _portableField == null || Script is not { } script) return;
        if (!script.Running(owner.Method)) { _talkOwner = null; return; }
        if (!_cast.TryGetValue(owner.Peer, out var actor)) return;
        var head = actor.Position + new Vector3(0f, 1.6f, 0f);
        if (BattleScreen(head) is not { } point) return;
        float near = _portableField.GetCameraView() is { } view ? 2.5f - MathF.Min(Vector3.Distance(head, view.Position), 2.5f) : 0f;
        float side = point.X > 256f ? -1f : 1f;
        float x = point.X - width / 2f + side * (width / 2f + 16f + 40f * near);
        float y = point.Y - height - 16f - 40f * near;
        x = Math.Clamp(x, 8f, 504f - width);
        if (y < 8f) { x -= (y - 8f) * side * 0.5f; y = 8f; x = Math.Clamp(x, 8f, 504f - width); }
        menu.X = x;
        menu.Y = MathF.Min(y, 224f);
    }

    /// <summary>
    /// Checks whether the player has entered the touch radius of any visible actor with a <c>Chr.touchto</c> handler,
    /// invoking it once on entry.
    /// </summary>
    public void CheckTouch(Vector3? from = null)
    {
        if (Script is not { } script) return;
        Vector3 origin = from is { } f ? f : CurrentPlayerPosition();
        foreach (var (peer, actor) in _cast)
        {
            if (actor.TouchHandler.Length == 0 || !actor.Visible || actor.Gone) { _touching.Remove(peer); continue; }
            float dx = actor.Position.X - origin.X, dz = actor.Position.Z - origin.Z;
            bool inside = dx * dx + dz * dz <= TouchDistance * TouchDistance;
            if (inside && _touching.Add(peer))
            {
                Window ??= new FieldWindow();
                script.InvokeHandler(actor.TouchHandler, peer, Window);
            }
            else if (!inside) _touching.Remove(peer);
        }
    }

    private Vector3 CurrentPlayerPosition()
    {
        if (_playerId >= 0 && _portableField != null && _portableField.HasActor(_playerId.ToString()))
            return _portableField.ActorPosition(_playerId.ToString());
        return Player?.Position ?? PlayerPosition?.Position ?? Vector3.Zero;
    }

    /// <summary>
    /// The group of the map the player is in, as the retail's engine reads it: the group of the triangle the player
    /// stands on. The engine asks the place's script that the player has entered it, giving it the group less one.
    /// </summary>
    /// <param name="position">Where the player stands.</param>
    private int GroupAt(Vector3 position)
    {
        if (_groups.Length == 0) return 0;
        if (_portableField == null) return 0;
        var hit = _portableField.SurfacePosition(position);
        if (!hit.Ok || hit.Triangle < 0 || hit.Triangle >= _groups.Length) return 0;
        return _groups[hit.Triangle];
    }

    /// <summary>
    /// The player has entered a group of the map: the place's script is told, as the retail's engine tells it. The
    /// engine asks the script again while the player stands in the group, and the script leaves the place or takes
    /// the player away, so the group is asked for when the player comes into it.
    /// </summary>
    public void EnterGroup()
    {
        if (Script is not { } script || _playerId < 0 || _portableField == null) return;
        if (!_portableField.HasActor(_playerId.ToString())) return;
        int group = GroupAt(_portableField.ActorPosition(_playerId.ToString()));
        if (group == _group) return;
        _group = group;
        if (group > 0) script.Enter(group - 1);
    }

    /// <summary>The locator group that holds the map's event points (Check_Locater reads section 0x207), in pairs.</summary>
    private const int EventPointGroup = 7;
    /// <summary>The runtime bits that stop the event points: 0x8000 (the player's move skips them) and 0x400.</summary>
    private const int EventPointsOff = 0x8400;
    /// <summary>
    /// The kinds of the event points, by the facing of a pair's first point (Get_LocaterType): a facing strictly
    /// between the two bounds of entry k is kind k. Kind 1 is a line the player faces and presses circle at, 2 a line
    /// the player walks over, 3 a circle and 5 a square the player presses circle in, 4 a square whose centre the player
    /// also faces, and 6 a square the player walks into.
    /// </summary>
    private static readonly float[] EventKindBounds = { -3.2f, -3f, -2.4f, -2.2f, -1.6f, -1.4f, -0.8f, -0.6f, -0.1f, 0.1f, 0.6f, 0.8f, 1.4f, 1.6f, 2.2f, 2.3f };
    /// <summary>The pair the player was last found at (-1 for none): a point walked over or into calls the script once.</summary>
    private int _eventPoint = -1;
    /// <summary>Where the player stood at the last check: a line is walked over between the two.</summary>
    private Vector3? _eventFrom;
    /// <summary>Whether the player pressed circle since the last check.</summary>
    private bool _eventPress;

    /// <summary>
    /// Checks the map's event points as the retail's player move does (Check_Locater), each tick: the first pair the
    /// player is at calls the script's KickEvent with 100 and the number of the pair, by its kind when circle is pressed
    /// or when the player has just come to it.
    /// </summary>
    private void CheckEventPoints()
    {
        bool pressed = _eventPress;
        _eventPress = false;
        if (_playerId < 0 || _portableField == null || !_portableField.HasActor(_playerId.ToString())) { _eventFrom = null; return; }
        var position = _portableField.ActorPosition(_playerId.ToString());
        var from = _eventFrom ?? position;
        _eventFrom = position;
        if ((State.Mask & EventPointsOff) != 0 || _ladderState != 0 || _points.Length <= EventPointGroup) return;
        float heading = _portableField.ActorHeading(_playerId.ToString());
        var points = _points[EventPointGroup];
        int found = -1, kind = -1;
        for (int pair = 0; pair * 2 + 1 < points.Length && pair < 50; pair++)
        {
            int at = EventKind(points[pair * 2].Yaw);
            if (!AtEventPoint(at, points[pair * 2].Position, points[pair * 2 + 1].Position, from, position, heading)) continue;
            found = pair;
            kind = at;
            break;
        }
        int last = _eventPoint;
        _eventPoint = found;
        if (found < 0) return;
        bool kick = kind switch
        {
            1 or 3 or 5 => pressed,
            4 => pressed && FacesEventPoint(points[found * 2].Position, position, heading),
            2 or 6 => last != found,
            _ => false,
        };
        if (kick) Script?.Kick(100, found);
    }

    /// <summary>The kind of an event point by the facing of its pair's first point; -1 for none.</summary>
    private static int EventKind(float facing)
    {
        for (int kind = 0; kind < EventKindBounds.Length / 2; kind++)
            if (EventKindBounds[kind * 2] < facing && facing < EventKindBounds[kind * 2 + 1]) return kind;
        return -1;
    }

    /// <summary>
    /// Whether the player is at a pair of event points (Check_InsideID), on the floor's plane: over a line, a step ahead
    /// for the line pressed at and the step since the last check for the one walked over; within the circle about the
    /// first point through the second; or within the square about the first point whose half side reaches the second.
    /// </summary>
    private static bool AtEventPoint(int kind, Vector3 first, Vector3 second, Vector3 from, Vector3 position, float heading)
    {
        float reach = MathF.Sqrt((second.X - first.X) * (second.X - first.X) + (second.Z - first.Z) * (second.Z - first.Z));
        switch (kind)
        {
            case 1: return Crosses(first, second, position, position + new Vector3(MathF.Sin(heading), 0f, MathF.Cos(heading)));
            case 2: return Crosses(first, second, from, position);
            case 3: return !(reach < MathF.Sqrt((position.X - first.X) * (position.X - first.X) + (position.Z - first.Z) * (position.Z - first.Z)));
            case 4 or 5 or 6:
                return !(position.X < first.X - reach) && !(first.X + reach < position.X) && !(position.Z < first.Z - reach) && !(first.Z + reach < position.Z);
            default: return false;
        }
    }

    /// <summary>Whether two lines on the floor's plane cross (Check_CrossingOver): each one's ends lie on either side of the other.</summary>
    private static bool Crosses(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        => Side(a, b, c) != Side(a, b, d) && Side(c, d, a) != Side(c, d, b);

    /// <summary>Which side of the line from <paramref name="a"/> to <paramref name="b"/> a point lies on (CheckPointLine): 1, 2, or 0 on it.</summary>
    private static int Side(Vector3 a, Vector3 b, Vector3 point)
    {
        float cross = (b.X - a.X) * (point.Z - a.Z) - (b.Z - a.Z) * (point.X - a.X);
        return cross > 0f ? 1 : cross < 0f ? 2 : 0;
    }

    /// <summary>
    /// Whether the player faces a square's centre (Check_InsideFan with no wall test): within 50 m of it and turned to
    /// it within 30 degrees either way.
    /// </summary>
    private static bool FacesEventPoint(Vector3 centre, Vector3 position, float heading)
    {
        if ((centre - position).Length() > 50f) return false;
        float turn = MathF.IEEERemainder(MathF.Atan2(centre.X - position.X, centre.Z - position.Z) - heading, MathF.Tau);
        return MathF.Abs(turn) <= MathF.PI / 6f;
    }

    /// <summary>
    /// The retail's own numbering of the keys: sixty-four for the button the player presses, sixty-five for the one
    /// that takes a step back, and the four directions after that.
    /// </summary>
    public const int KeyCancel = 65, KeyUp = 66, KeyDown = 67, KeyLeft = 68, KeyRight = 69, KeyShoot = 70, KeyL1 = 71, KeyR1 = 72;

    /// <summary>
    /// The key the player pressed, as the retail numbers the keys; zero when the input is not a key of its own.
    /// </summary>
    /// <param name="event">The input the player gave.</param>

    /// <summary>Follows the player into the camera zone it walks into: the zone names the camera that watches it.</summary>
    public void PhysicsProcess(double delta, bool visible = true)
    {
        _visible = visible;
        // The physics clock is the retail's sixty frames a second: the script ticks on every other one, and the
        // window types a letter on each.
        if (++_physicsFrames % 2 == 0) _scriptTicks = Math.Min(_scriptTicks + 1, 2);
        if (_dissolve > 0 && _physicsFrames % 2 == 0 && _portableField != null)
        {
            _dissolve -= DissolveStep;
            if (_dissolve > 0) _portableField.SetScreenHold(_dissolve / (float)DissolveOpaque);
            else _portableField.StopScreenHold();
        }
        _windowSteps = Math.Min(_windowSteps + 1, 4);
        if (_playerId < 0 || OverlayOpen) return;
        if (_physicsFrames % 2 == 0) { StepLadder(); CheckEventPoints(); }
        int camera = ZoneAt();
        if (camera != 0 && camera != _camera) UseCamera(camera);
        if (!_scriptedCamera && _cameras.TryGetValue(_camera, out var activePreset)
            && _portableField != null && _portableField.HasActor(_playerId.ToString()))
        {
            if (activePreset.PedestalEye is { } pedestalEye)
            {
                var target = activePreset.PedestalLook ?? _portableField.ActorPosition(_playerId.ToString()) + new Vector3(0f, FollowFocusHeight, 0f);
                bool hokan = _cameraPedestalHokan.TryGetValue(_camera, out bool on) && on;
                var eye = hokan ? Vector3.Lerp(_portableField.CameraEye, pedestalEye, 0.15f) : pedestalEye;
                var look = hokan ? Vector3.Lerp(_portableField.CameraTarget, target, 0.15f) : target;
                _portableField.CameraEye = eye;
                _portableField.CameraTarget = look;
                _portableField.SetCameraTransform(eye, look, CameraUp(eye, look, activePreset.Roll));
            }
            else FitCameraToFloor(activePreset);
        }
        ResolveActorCollisions();
        EnterGroup();
        CheckTouch();
        CheckEncounters();
    }

    private static Vector3 CameraUp(Vector3 eye, Vector3 target, float rollDegrees)
    {
        if (MathF.Abs(rollDegrees) < 0.001f) return Vector3.UnitY;
        var forward = target - eye;
        if (forward.LengthSquared() < 1e-6f) return Vector3.UnitY;
        return Vector3.Transform(Vector3.UnitY, Matrix4x4.CreateFromAxisAngle(Vector3.Normalize(forward), DegToRad(rollDegrees)));
    }

    private void ResolveActorCollisions()
    {
        if (!_playerControl || _portableField == null || _playerId < 0 || !_portableField.HasActor(_playerId.ToString())) return;
        var playerPos = _portableField.ActorPosition(_playerId.ToString());
        const float minDist = ActorRadius * 2f;
        bool moved = false;
        foreach (var (_, actor) in _loaded)
        {
            if (ReferenceEquals(actor, PlayerCharacter) || !actor.Collision || actor.Gone || !actor.Visible || actor.Enemy) continue;
            var pos = WorldPosition(actor);
            if (MathF.Abs(playerPos.Y - pos.Y) >= EncounterHeight) continue;
            float dx = playerPos.X - pos.X, dz = playerPos.Z - pos.Z;
            float distSq = dx * dx + dz * dz;
            if (distSq >= minDist * minDist || distSq < 1e-6f) continue;
            float dist = MathF.Sqrt(distSq);
            float push = minDist - dist;
            playerPos = new Vector3(playerPos.X + dx / dist * push, playerPos.Y, playerPos.Z + dz / dist * push);
            moved = true;
        }
        if (moved) _portableField.SetActorPosition(_playerId.ToString(), playerPos);
    }

    private const int BattleGroupSlot = 80;
    private const int BattleModeSlot = 108;
    private const int JumpBattleFlag = 8;
    private const int EnemyTypeSlot = 44;
    private const int EnemyRadiusSlot = 64;
    /// <summary>The radius the retail gives every actor it makes (ACT_create, +0x9e8): the player's.</summary>
    private const float ActorRadius = 0.35f;
    /// <summary>How much farther than their two radii the enemy and the player meet (ACT_updateEnemy, $gp−0x7b2c).</summary>
    private const float EncounterReach = 0.3f;
    /// <summary>How far above or below the player an enemy still meets it ($gp−0x7b28).</summary>
    private const float EncounterHeight = 1.9f;

    /// <summary>
    /// Checks for forced <c>JumpBattle</c> stages (bit 0x08 at argument offset 108, e.g. ST9001..ST9026) or player
    /// contact with a visible field enemy (<c>xeno/Enepc</c>) carrying battle groups (&gt;= 0) in its eight halfwords from argument offset 80; as the retail's
    /// Check_Encount, the battle takes one of them at random. ACT_updateEnemy tests every enemy's touch, whether it runs
    /// its own state or its script's commands: it meets the player within the two radii and 0.3 m more, measured
    /// in three dimensions, and less than 1.9 m above or below. An enemy's radius is its preset's (Enemy_Init); an enemy
    /// of no preset keeps the one its arguments give it at 64. For 75 frames after a battle no enemy meets the player.
    /// </summary>
    public void CheckEncounters(Vector3? from = null)
    {
        if (PendingBattle != null) return;
        Vector3 origin = from ?? CurrentPlayerPosition();
        foreach (var (_, actor) in _loaded)
        {
            if (!actor.Enemy || actor.Gone) continue;
            int group = actor.GetArgument(BattleGroupSlot, 2);
            if (group < 0) continue;
            int mode = actor.GetArgument(BattleModeSlot, 2);
            var groups = Enumerable.Range(0, 8).Select(slot => actor.GetArgument(BattleGroupSlot + slot * 2, 2)).Where(set => set >= 0).ToArray();
            if (groups.Length > 1) group = groups[Random.Shared.Next(groups.Length)];
            if (!actor.Visible && (mode & JumpBattleFlag) != 0)
            {
                PendingBattle = new BattleTrigger(group, mode, actor, Forced: true);
                _battleOnStage = true;
                return;
            }
            if (!HasControl || !actor.Visible || actor.TalkHandler.Length > 0 || _postBattleGrace > 0) continue;
            Vector3 pos = WorldPosition(actor);
            var along = new Vector2(pos.X - origin.X, pos.Z - origin.Z);
            if ((MathF.Abs(pos.Y - origin.Y) < EncounterHeight && Vector3.Distance(pos, origin) <= EnemyRadius(actor) + ActorRadius + EncounterReach)
                || along.Length() < actor.TentacleReach)
            {
                int bonus = ((actor.Hits & EnemyBurnt) != 0 ? 2 : 0) | ((actor.Hits & EnemyElectric) != 0 ? 1 : 0) | ((actor.Hits & EnemySealed) != 0 ? 4 : 0);
                PendingBattle = new BattleTrigger(group, mode, actor, bonus);
                _postBattleGrace = PostBattleGrace;
                _battleOnStage = false;
                return;
            }
        }
    }

    private float EnemyRadius(FieldActor actor)
    {
        return EnemyPresetOf(actor).Radius;
    }

    /// <summary>
    /// Runs a place: the stage script that places its actors and lights its map, and the point the player stands
    /// on. The retail puts the player at the place's entrance when the map changes, and the stage script may move
    /// the player afterwards.
    /// </summary>
    /// <param name="catalog">The installed catalog the place comes from.</param>
    /// <param name="place">The place's number, which a script's jump names.</param>
    /// <param name="entrance">The entrance the place is entered by, which names where the player stands.</param>
    public void RunPlace(RetailCatalog catalog, int place, int entrance = 1)
    {
        var found = catalog.Place(place) ?? throw new InvalidOperationException($"The place {place} is not installed.");
        Place = found;
        _catalog = catalog;
        // The place's music: the retail plays the music its file marks with a plus sign as the place is shown, and the
        // driver's own loop keeps it playing for as long as the place is shown.
        _music?.Dispose();
        _music = null;
        if ((found.Music.Count > 0 || found.SoundSets.Count > 0) && _sandboxProvider != null)
        {
            _audio ??= _audioProvider?.Invoke();
            if (_audio != null) _music = new RetailMusic(_sandboxProvider(), catalog, found.Music, found.SoundSets, _audio);
        }
        State.Techs ??= catalog.TechTable();
        State.TechniqueTexts ??= catalog.TechniqueTexts();
        State.Units ??= catalog.Units();
        State.TechniqueNames ??= catalog.TechniqueNames();
        State.EtherTexts ??= catalog.EtherTexts();
        _entrance = entrance;
        // The place's loadmap makes its map the game's location (command_loadmap writes the map's number where
        // Runtime.setLocation does, 0x3386d0) before the place's script runs; the battles fought here take their monster
        // sets by it.
        if (catalog.NumberOfMap(found.Map) is >= 0 and var location) State.SetLocation(location);
        // The screen's own effects are there before the place's script runs, for the script asks for them as it goes.
        Defocus = new DefocusState();
        ApplyFade();
        _points = Points(catalog, found.Map);
        // Where the map's own units stand, for the script's objects of them to stand there as it makes them.
        _mapPartPlaces.Clear();
        foreach (var (part, stands) in catalog.MapParts(found.Map)) _mapPartPlaces[part] = stands;
        _enemyPresets = catalog.EnemyPresets(found.Enemies);
        // The faces the place loads are the faces of its characters.
        _faces.Clear();
        foreach (var (character, face) in found.Faces) _faces[character] = face;
        Player = null;
        _playerId = -1;

        // The place's stage script places the actors and lights the map.
        Script = RunStage(catalog, found.Stage);

        // The entrance places the player only through the stage script (getEntrance and Layout.set); a script that
        // places it nowhere leaves it at the map's origin, facing +z (place 210: the longplay's Shion faces the camera
        // there, beside the soldier, at 811 s). A map without the entrance's point (a battle's stage) holds no player.
        if (_points.Length >= 2 && _entrance >= 0 && _entrance < _points[1].Length) PlayerPosition ??= new Point(Vector3.Zero, 0f);
        // The player is drawn with the model of the character that leads the party, as the stage script left it.
        int leader = State.Leader > 0 ? State.Leader : DefaultLeader;
        if (PlayerPosition is { } point && catalog.Model(leader) is { } model)
            Player = new Actor(model, point.Position, point.Yaw);
    }

    /// <summary>
    /// Draws the face of a character with it: the face of a character is a model of its own, and the place says which
    /// face each of its characters wears.
    /// </summary>
    /// <param name="catalog">The installed catalog the models come from.</param>
    /// <param name="character">The model of the character whose face is drawn.</param>
    /// <param name="position">Where the character stands.</param>
    /// <param name="rotation">Which way the character faces.</param>
    /// <param name="number">The number the next object is given.</param>
    /// <param name="models">The models of the scene.</param>
    /// <param name="objects">The objects of the scene.</param>
    /// <param name="textures">The pictures the scene is drawn with.</param>
    /// <returns>The number the next object after the face is given.</returns>
    private int AddFace(RetailCatalog catalog, string bodyId, string character, Vector3 position, float rotation, int number,
        List<PortableModel> models, List<PortableSceneObject> objects, Dictionary<string, RasterImage> textures,
        List<(string NodeId, string Model)> modelBindings)
    {
        if (!_faces.TryGetValue(character, out var face))
        {
            if (!catalog.HasAsset($"actor/{character}_face")) return number;
            face = character + "_face";
        }
        if (!catalog.HasAsset($"actor/{face}")) return number;
        string faceId = number.ToString();
        _faceLinks.Add((bodyId, faceId));
        modelBindings.Add((faceId, face));
        var held = catalog.Actor(face);
        // A face fades its highlights by its body's radius (nmlModelCalcSpecularClip: a model whose name holds "_face"
        // takes the radius of the model drawn before it), about its own centre.
        _actorBounds[faceId] = _actorBounds.TryGetValue(bodyId, out var body) ? held.Bounds with { W = body.W } : held.Bounds;
        string prefix = $"actor/{face}/";
        foreach (var surface in held.Surfaces)
            if (surface.TextureName.Length > 0 && !textures.ContainsKey(prefix + surface.TextureName))
                textures[prefix + surface.TextureName] = _loadImage!($"actor/{face}/{surface.TextureName}");
        models.Add(RetailModel.ToPortableModel(held.Surfaces, prefix));
        objects.Add(new PortableSceneObject(faceId, number,
            new Vector3(position.X, position.Y, position.Z),
            new Vector3(0f, rotation, 0f),
            Vector3.One, true));
        return number + 1;
    }

    private RetailJoint? Skeleton(string name)
    {
        if (_skeletons.TryGetValue(name, out var skeleton)) return skeleton;
        if (_catalog?.Skeleton(name) is not { } data) return null;
        skeleton = new RetailJoint(data);
        _skeletons[name] = skeleton;
        return skeleton;
    }

    private void AttachRigs(List<(string NodeId, string Model)> modelBindings)
    {
        foreach (var (nodeId, model) in modelBindings)
        {
            if (Skeleton(model) is not { } skeleton) continue;
            if (_portableField == null || !_portableField.HasActor(nodeId)) continue;
            var rig = new RetailRigState(skeleton);
            _rigs[nodeId] = rig;
            _portableField.BindActorRig(nodeId, rig.BuildPortableRest());
            SyncRig(nodeId, rig);
        }
        foreach (var (actor, _) in _actorNodes)
        {
            if (actor.Motion >= 0) PlayActorMotion(actor);
            else PlayStanding(actor);
            ApplyActorGroups(actor);
        }
        if (_playerId >= 0 && _playerMotions is { Count: > 0 } && _playerMotions.Motions[0] is { } idle
            && _rigs.TryGetValue(_playerId.ToString(), out var playerRig)
            && RetailJoint.SkeletonMatches(idle.Name, playerRig.Skeleton))
        {
            playerRig.Play(idle, -1, -1, 1f, loop: true);
            SyncRig(_playerId.ToString(), playerRig);
            if (_portableField != null && _portableField.HasActor(_playerId.ToString()))
                _playerLastPos = _portableField.ActorPosition(_playerId.ToString());
        }
    }

    private static string PlayerFieldPack(string model)
    {
        if (model.Contains("shion", StringComparison.OrdinalIgnoreCase)) return "shion_cf";
        if (model.Contains("kosmos", StringComparison.OrdinalIgnoreCase)) return "kosmos_cf";
        if (model.Contains("ziggy", StringComparison.OrdinalIgnoreCase)) return "ziggy_cf";
        if (model.Contains("momo", StringComparison.OrdinalIgnoreCase)) return "momo_cf";
        if (model.Contains("chaos", StringComparison.OrdinalIgnoreCase)) return "chaos_cf";
        if (model.Contains("jr", StringComparison.OrdinalIgnoreCase)) return "jr_cf";
        return "";
    }

    private void AdvanceRigs(double delta)
    {
        if (_rigs.Count == 0) return;
        if (_playerControl && _ladderState == 0 && _playerId >= 0 && _playerMotions is { Count: > 2 } && _portableField != null)
        {
            string playerKey = _playerId.ToString();
            if (_portableField.HasActor(playerKey) && _rigs.TryGetValue(playerKey, out var playerRig))
            {
                var pos = _portableField.ActorPosition(playerKey);
                bool moving = Vector3.DistanceSquared(pos, _playerLastPos) > 1e-6f;
                _playerLastPos = pos;
                if (moving != _playerMoving)
                {
                    _playerMoving = moving;
                    var curve = _playerMotions.Motions[moving ? 2 : 0];
                    if (curve != null && RetailJoint.SkeletonMatches(curve.Name, playerRig.Skeleton))
                    {
                        playerRig.Play(curve, -1, -1, 1f, loop: true);
                        SyncRig(playerKey, playerRig);
                    }
                }
            }
        }
        _rigTickAccum += delta;
        const double step = 1.0 / 30.0;
        while (_rigTickAccum >= step)
        {
            _rigTickAccum -= step;
            foreach (var (nodeId, rig) in _rigs)
            {
                bool paused = false;
                foreach (var (actor, id) in _actorNodes)
                    if (id == nodeId) { paused = actor.MotionPaused; break; }
                if (!paused) { rig.Advance(); SyncRig(nodeId, rig); }
            }
        }
        // The faces and weapons go with the bodies their rigs have just moved: a battle's motions run while the field's
        // script, which places its actors, waits.
        FollowFaces();
        FollowWeapons();
        FadeHighlights();
    }

    /// <summary>
    /// Gives each actor the share of its highlights the retail gives it for how large it draws on the screen
    /// (nmlModelCalcSpecularClip, as the cutscene stage gives it, see <see cref="SceneStageState"/>): a battle's units,
    /// a few metres off, and the case Shion carries draw without the highlights a close-up shows. Fog fades them further,
    /// by as much as it covers the model's centre.
    /// </summary>
    private void FadeHighlights()
    {
        if (_portableField == null || _portableField.GetCameraView() is not { } view) return;
        float lens = MathF.Tan(DegToRad(view.FovDegrees) / 2f);
        if (lens <= 0f) return;
        RetailFog? fog = !_battleMapShown && _fogs.TryGetValue(_camera, out var cameraFog) ? cameraFog : null;
        foreach (var (actor, bounds) in _actorBounds)
        {
            if (bounds.W <= 0f || !_portableField.HasActor(actor)) continue;
            // The sphere's centre is in the model's own space, which for a face is its character's.
            var centre = _portableField.ActorPosition(actor) + new Vector3(bounds.X, bounds.Y, bounds.Z);
            // The view's forward axis is its basis Z, which points behind the camera.
            float depth = -Vector3.Dot(centre - view.Position, view.Forward);
            float share = depth <= view.Near ? 1f
                : Math.Clamp((SceneStageState.HighlightScale * SceneStageState.HighlightNone * bounds.W / (depth * lens) - SceneStageState.HighlightNone)
                    / (SceneStageState.HighlightFull - SceneStageState.HighlightNone), 0f, 1f);
            if (fog is { } shown) share *= 1f - shown.Density(MathF.Max(depth, view.Near));
            if (_highlights.TryGetValue(actor, out float given) && MathF.Abs(given - share) < 1e-3f) continue;
            if (_portableField.SetActorSpecular(actor, share)) _highlights[actor] = share;
        }
    }

    /// <summary>The motion packs the place's actors play, by name.</summary>
    private readonly Dictionary<string, RetailMotion.Pack?> _actorPacks = new(StringComparer.Ordinal);

    /// <summary>
    /// Stands an actor in the first motion of its own pack, looping, as ACT_loadMotion starts every character
    /// (ACT_setMotion 0x8000) once its motions are loaded: place 210's soldier holds his rifle across his hips.
    /// </summary>
    private void PlayStanding(FieldActor actor)
    {
        if (actor.MotionPack.Length == 0 || _catalog == null) return;
        if (!_actorNodes.TryGetValue(actor, out var nodeId) || !_rigs.TryGetValue(nodeId, out var rig)) return;
        if (!_actorPacks.TryGetValue(actor.MotionPack, out var pack))
            _actorPacks[actor.MotionPack] = pack = _catalog.MotionPack(actor.MotionPack) is { } bytes ? new RetailMotion.Pack(bytes) : null;
        // A motion made for another skeleton plays on any body it has joints for, as the cutscenes' do (see
        // SceneStageState): place 10's researchers stand in work and sit_m_k_e, made on ALLEN and VEC_M, and the
        // longplay (3188 s) has the dive seat's one bent over its console.
        if (pack is not { Count: > 0 } || pack.Motions[0] is not { } curve
            || !RetailJoint.SkeletonMatches(curve.Name, rig.Skeleton) && curve.Joints.Count < rig.Body) return;
        rig.Play(curve, -1, -1, 1f, true);
        SyncRig(nodeId, rig);
    }

    private void PlayActorMotion(FieldActor actor, int start = -1, int end = -1, float speed = 1f)
    {
        if (!_actorNodes.TryGetValue(actor, out var nodeId) || !_rigs.TryGetValue(nodeId, out var rig)) return;
        if (actor.Motion < 0)
        {
            rig.Stop();
            SyncRig(nodeId, rig);
            return;
        }
        if (_motions == null) return;
        int entry = (actor.Motion - 1) & 0xff;
        if (entry < 0 || entry >= _motions.Count) return;
        var curve = _motions.Motions[entry];
        if (curve == null || !RetailJoint.SkeletonMatches(curve.Name, rig.Skeleton) && curve.Joints.Count < rig.Body) return;
        rig.Play(curve, start, end, speed > 0f ? speed : 1f, actor.Loops);
        SyncRig(nodeId, rig);
    }

    private void SyncRig(string actorId, RetailRigState rig)
    {
        if (_portableField == null) return;
        var poses = new PortableBonePose[rig.Bones];
        rig.FillPortablePoses(poses);
        _portableField.SetActorRigPose(actorId, poses);
    }

    private int _effectFrame;

    /// <summary>
    /// Gives an effect its caster (Effect.setCaster with a unit): the unit keeps the effect as its own. A save or shop
    /// symbol's effect, or an item box's glow, is never shown by the script: it shows from the start, carried where the
    /// unit stands, and goes and comes with the unit (MAP_updateUnitHide sets the effect's shown flag from the unit's).
    /// A box lets go of its effects as it is opened, and holds none once open (ClearUwamonoEffect).
    /// </summary>
    private void OwnEffect(Effect effect, object? caster)
    {
        effect.Caster = caster;
        if (ActorOf(caster) is not { } unit || unit.GetArgument(PartsSlot, 2) is not (SaveParts or ShopParts or ItemBoxParts)) return;
        effect.Owner = unit;
        // The effect's tracks count from the unit that owns it (its points from 0x800), in tenths, as the battle's do
        // from their units.
        effect.Sim.Anchor = _ => _actorNodes.TryGetValue(unit, out var node) && _portableField?.HasActor(node) == true
            ? _portableField.ActorWorldMatrix(node)
            : System.Numerics.Matrix4x4.CreateTranslation(WorldPosition(unit));
        effect.Sim.AnchorUnit = 0.1f;
        effect.Shown = true;
        effect.Sim.Rewind();
        effect.Sim.Shown = true;
    }

    /// <summary>Deletes the effects a unit owns (ClearUwamonoEffect): their particles leave the scene with them.</summary>
    private void ClearUnitEffects(FieldActor unit)
    {
        List<object>? ended = null;
        foreach (var (key, effect) in _effects)
            if (effect.Owner == unit) (ended ??= new List<object>()).Add(key);
        if (ended == null) return;
        foreach (object key in ended)
            if (_effects.Remove(key, out var effect)) Undraw(effect);
    }

    /// <summary>
    /// Advances the field's effects the number of frames the script names, as the retail's progressEffect does
    /// (sefProgressEffect at 0x2e7198 runs the effect scheduler once for each of the frames it is given). The places
    /// use it to have a light or a glow stand whole at once: the balcony at place 230 shows eight of them and asks for
    /// 150 frames, and their tracks grow over their first sixty, so the retail's lights are full size when the place
    /// goes on.
    /// </summary>
    private void ProgressEffects(int frames)
    {
        if (frames <= 0) return;
        foreach (var effect in _effects.Values)
            for (int frame = 0; frame < frames; frame++)
                effect.Sim.Step();
    }

    /// <summary>The frames the field's effects have run, the ones the scripts named by progressEffect.</summary>
    public IReadOnlyList<int> EffectFrames => _effects.Values.Select(effect => effect.Sim.Frames).ToArray();

    private void StepEffects()
    {
        if (_portableField == null || _catalog == null) return;
        _effectFrame++;
        // The battle's light steps with its effects (sefExecScheduler runs sdvExecAmbient first).
        if (_effectFrame % 2 != 0 && (_dimming != 0 || _dimSteps > 0)) StepDimming();
        foreach (var effect in _effects.Values)
        {
            // The retail steps every effect thirty times a second, as it steps its field and its battle: the trap words'
            // banner lives its 300 frames for ten seconds (longplay 1183.0 to 1193.0 s), and a crate's burst (ef00001,
            // its sparks living 60 frames) glows on the floor for about two seconds (longplay 1872.5 s).
            if (_effectFrame % 2 == 0) continue;
            effect.Sim.Step();
            if (effect.Screen)
            {
                ShowScreenEffect(effect);
                continue;
            }
            if (!_effectsDrawn || !effect.Sim.Shown)
            {
                _portableField.ClearEffectBillboards(effect.GroupId);
                ShowScreenEffect(effect);
                effect.Sim.ShowModels(_portableField, System.Numerics.Matrix4x4.Identity, EffectModel, effect.GroupId, ActorLight());
                continue;
            }
            if (effect.Owner is { } owner)
            {
                effect.Sim.Shown = owner.Visible && !owner.Gone;
                if (!effect.Sim.Shown) { _portableField.ClearEffectBillboards(effect.GroupId); ShowScreenEffect(effect); effect.Sim.ShowModels(_portableField, System.Numerics.Matrix4x4.Identity, EffectModel, effect.GroupId, ActorLight()); continue; }
            }
            // An owned effect's anchor already carries it to its unit.
            var world = effect.Owner != null ? System.Numerics.Matrix4x4.Identity
                : System.Numerics.Matrix4x4.CreateFromYawPitchRoll(DegToRad(effect.Rotate.Y), DegToRad(effect.Rotate.X), DegToRad(effect.Rotate.Z))
                  * System.Numerics.Matrix4x4.CreateTranslation(effect.Translate.X, effect.Translate.Y, effect.Translate.Z);
            effect.Sim.FillPortableBillboards(world, _billboardScratch, _portableField.GetCameraView());
            _portableField.SetEffectBillboards(effect.GroupId, _billboardScratch, _loadImage!);
            ShowScreenEffect(effect);
            effect.Sim.ShowModels(_portableField, world, EffectModel, effect.GroupId, ActorLight());
        }
        if (_effectFrame % 2 != 0 && (_effectLit.Count > 0 || _battleEffects.Count > 0)) LightBattleUnits();
    }

    /// <summary>
    /// Takes away what an effect that has ended draws: its particles in the scene, its quads on the screen and the
    /// models its particles wear.
    /// </summary>
    private void Undraw(Effect effect)
    {
        if (_portableField == null) return;
        _portableField.ClearEffectBillboards(effect.GroupId);
        effect.Sim.HideScreen(_portableField, effect.GroupId);
        effect.Sim.RemoveModels(_portableField);
    }

    /// <summary>
    /// Draws what an effect draws on the screen (sefDrawEffect2D, sefDrawParticle2D): all of an effect made without a
    /// place, and the lines of any other drawn flat. The longplay puts the trap words' banner (ef10105c, its rows keyed
    /// at 66 and 44 above the centre and settling at 170 right of it) there, its pictures' keyed centre (32 below) not
    /// moving it, and washes the whole screen as a drone dies (def007, 2110.5 s).
    /// </summary>
    private void ShowScreenEffect(Effect effect)
    {
        if (_portableField == null) return;
        if (!_effectsDrawn || !effect.Sim.Shown || EncounterSwirling) effect.Sim.HideScreen(_portableField, effect.GroupId);
        else effect.Sim.ShowScreen(_portableField, effect.GroupId, RetailScreen, effect.Screen, _loadImage!);
    }

    /// <summary>
    /// Gives the engine the actor the game puts under the player's control: the player walks on the map's walk floor.
    /// </summary>
    private void AttachPlayer()
    {
        if (_playerId < 0) return;
        string id = _playerId.ToString();
        // A map with no walk floor still holds the player; it has no floor to walk on.
        if (_portableField == null) return;
        if (_portableField.WalkmeshLayerCount == 0)
        {
            _portableField.PlayerId = id;
            return;
        }
        // The point the script put the player at is the one the game uses, so the floor only lifts it onto the surface.
        if (!_portableField.AttachPlayer(id, 0, requireSurface: false))
            throw new InvalidOperationException("The engine refused the player.");
        // The player faces where the script put it until it walks (the radar's mark reads this facing).
        if (Player != null) _portableField.SetActorHeading(id, Player.Rotation);
    }

    /// <summary>
    /// The points of a map: the groups of points a script places its actors at, the entrances among them.
    /// </summary>
    /// <param name="catalog">The installed catalog the map comes from.</param>
    /// <param name="map">The map's name, as the retail names it ("MC_VOK21").</param>
    private static Point[][] Points(RetailCatalog catalog, string map)
    {
        if (!catalog.HasAsset($"map/{map}.locators")) return Array.Empty<Point[]>();
        using var document = JsonDocument.Parse(catalog.Locators(map));
        var groups = new List<Point[]>();
        foreach (var group in document.RootElement.GetProperty("groups").EnumerateArray())
        {
            var points = new List<Point>();
            foreach (var point in group.EnumerateArray())
                points.Add(new Point(new Vector3(point[0].GetSingle(), point[1].GetSingle(), point[2].GetSingle()), point[3].GetSingle()));
            groups.Add(points.ToArray());
        }
        return groups.ToArray();
    }

    /// <summary>
    /// The walk floors of a map, as the engine's walkmesh: the floor the player walks on, its vertices and the
    /// triangles that join them.
    /// </summary>
    /// <param name="catalog">The installed catalog the map comes from.</param>
    /// <param name="map">The map's name, as the retail names it ("MC_VOK21").</param>
    private static List<PortableWalkLayer> Walkmeshes(RetailCatalog catalog, string map)
    {
        var layers = new List<PortableWalkLayer>();
        if (!catalog.HasAsset($"map/{map}.walk")) return layers;
        using var document = JsonDocument.Parse(catalog.Walkmesh(map));
        foreach (var layer in document.RootElement.GetProperty("layers").EnumerateArray())
        {
            var vertices = new List<Vector3>();
            foreach (var vertex in layer.GetProperty("vertices").EnumerateArray())
                vertices.Add(new Vector3(vertex[0].GetSingle(), vertex[1].GetSingle(), vertex[2].GetSingle()));
            var triangles = new List<PortableWalkTriangle>();
            foreach (var triangle in layer.GetProperty("triangles").EnumerateArray())
            {
                var c = triangle.GetProperty("vertices");
                var n = triangle.GetProperty("neighbours");
                triangles.Add(new PortableWalkTriangle(
                    c[0].GetInt32(), c[1].GetInt32(), c[2].GetInt32(),
                    n[0].GetInt32(), n[1].GetInt32(), n[2].GetInt32(),
                    triangle.GetProperty("walkable").GetBoolean()));
            }
            layers.Add(new PortableWalkLayer { Vertices = vertices.ToArray(), Triangles = triangles.ToArray() });
        }
        return layers;
    }

    /// <summary>
    /// Runs the stage script a place runs: it names the model of every actor and where it stands.
    /// </summary>
    /// <param name="catalog">The installed catalog the script comes from.</param>
    /// <param name="stage">The script's name, as the retail names it ("ST0210").</param>
    public SceneScript? RunStage(RetailCatalog catalog, string stage)
    {
        _catalog = catalog;
        _actors.Clear();
        _missing.Clear();
        _loaded.Clear();
        _offRadar.Clear();
        _cast.Clear();
        _playerPeer = null;
        PlayerCharacter = new FieldActor();
        _touching.Clear();
        _splines.Clear();
        _cameraTransMove = null;
        _cameraRotateMove = null;
        _cameraViewMove = null;
        _cameraFovMove = null;
        _scriptedCamera = false;
        _lights.Clear();
        _lights[StudioLight] = LightSet.StudioDefault();
        ResetGlobalPointLights();
        _fogs.Clear();
        _cameras.Clear();
        _cameraHokan.Clear();
        _cameraLock.Clear();
        _cameraPedestalHokan.Clear();
        _playControls.Clear();
        _hiddenMapGroups.Clear();
        _mapVisible = true;
        _windParams.Clear();
        PlayerMove = null;
        _audio?.Stop("voice");
        _stageColour = Vector4.One;
        _effectsDrawn = true;
        Unfinished = "";
        PlayerPosition = null;
        // A place opens with no window and no menu: the script makes them when it has something to say.
        Window = null;
        _radarLevel = 0;
        Menu = null;
        // The effects of the last place are the last place's: their particles go with them.
        foreach (Effect effect in _effects.Values) Undraw(effect);
        _effects.Clear();
        _warning = null;
        _effectModels.Clear();
        _cursors.Clear();
        _inReach.Clear();
        AimTarget = null;
        Jump = null;
        PendingBattle = null;
        PendingShop = -1;
        // The player has the control of its own actor in a place, unless the stage script takes it away.
        _playerControl = true;
        if (stage.Length == 0) return null;
        var natives = new Dictionary<string, Action<SceneScript, NativeCall>?>(StringComparer.Ordinal)
        {
            // The peer of an object is the object itself: the game keeps an actor in the script that made it.
            // A breakable object is made when the script asks for its peer, and the model it is drawn with is the one
            // its own number names.
            ["xeno/util/Toolkit.getPeer(Ljava/lang/Object;)Ljava/lang/Object;"] = (_, call) => { PlaceBreakable(call); call.Reference = call.References[0]; },
            // A model the script loads is an actor of the field, standing where the script put it.
            ["xeno/util/Toolkit.loadResource(Ljava/lang/Object;I)V"] = (_, call) => PlaceActor(call),
            ["xeno/util/Toolkit.loadResource(Ljava/lang/Object;II)V"] = (_, call) => PlaceActor(call),
            // The id lights (the table at 0x368ca0): a light set holds the ambient light and three lights, and lights the
            // characters standing where the map's light zones name it.
            ["xeno/util/Runtime.setIdLightCol(IIFFF)V"] = (_, call) => LightColour(call.Ints[0], call.Ints[1],
                new Vector4(call.Floats[0], call.Floats[1], call.Floats[2], 1f)),
            ["xeno/util/Runtime.setIdLightVec(IIFFF)V"] = (_, call) => LightDirection(call.Ints[0], call.Ints[1],
                new Vector3(call.Floats[0], call.Floats[1], call.Floats[2])),
            // The stage's light object writes the studio's own light, which lights the map and the characters standing
            // where the map's light zones name no light of their own.
            ["xeno/Light.setColor(FFF)V"] = (scene, call) => LightColour(StudioLight, LightId(scene, call.This),
                new Vector4(call.Floats[0], call.Floats[1], call.Floats[2], 1f)),
            ["xeno/Light.setDirection2(FFF)V"] = (scene, call) => LightDirection(StudioLight, LightId(scene, call.This),
                new Vector3(call.Floats[0], call.Floats[1], call.Floats[2])),
            // The stage's colour tints the light the map is lit by.
            ["xeno/Stage.setColor(FFF)V"] = (_, call) => _stageColour = new Vector4(call.Floats[0], call.Floats[1], call.Floats[2], 1f),
            // The fog of one of the stage's cameras.
            ["xeno/Camera.setFog(IFFFFIIII)V"] = (_, call) => Fog(call),
            // One of the place's cameras: pitch (Floats[0], negative looking down), azimuth (Floats[1]),
            // roll (Floats[2]), distance from the player (Floats[3]), and vertical FOV (Floats[4]) in degrees.
            ["xeno/Camera.setCFAnglePers(IFFFFF)V"] = (_, call) => _cameras[call.Ints[0]] = new CameraPreset(
                -call.Floats[0], call.Floats[1], call.Floats[3], call.Floats[4], Roll: call.Floats[2]),
            // The map's points: a layout manager holds the group of points it places actors at.
            ["xeno/util/Layout.getManager(I)Lxeno/util/Layout;"] = (scene, call) =>
            {
                var manager = scene.Create(scene.Class("xeno/util/Layout", ints: 1));
                manager.Ints[0] = call.Ints[0];
                call.Reference = manager;
            },
            ["xeno/util/Layout.set(Ljava/lang/Object;I)V"] = (scene, call) => PlaceAt(scene, call),
            // The entrance the place was entered by: the point of the map the player stands on.
            ["xeno/util/Runtime.getEntrance()I"] = (_, call) => call.Int = _entrance,
            // The stage script decides when the player has the control of its own actor.
            ["xeno/util/Runtime.setPlayerControl(Z)V"] = (_, call) => SetPlayerControl(call.Ints[0] != 0),
            // The player is the character the script makes the player: the retail's own setPlayer creates it with
            // the model of the character that leads the party, and the calls the scripts make on it reach it.
            ["xeno/Chr.setPlayer()V"] = (scene, call) =>
            {
                if (call.This is not ScriptObject player) return;
                scene.Player = player;
                _playerPeer = player;
                PlayerCharacter = new FieldActor();
            },
            // Map visibility: negative hides/shows the whole map, non-negative toggles a map surface group (0x3051f8).
            ["xeno/Stage.setVisible(IZ)V"] = (_, call) => SetStageVisible(call.Ints[0], call.Ints[1] != 0),
            // The field's window: the message it shows, the key it waits for and the signal the player gives it.
            ["xeno/util/Window.create(I)Lxeno/util/Window;"] = (_, call) =>
            {
                var window = new FieldWindow();
                Window = window;
                call.Reference = window;
            },
            ["xeno/util/Window.print([Ljava/lang/String;I)V"] = (_, call) => Fit(WindowOf(call))?.Print(Lines(call)),
            ["xeno/util/Window.print(Ljava/lang/String;)V"] = (_, call) => Fit(WindowOf(call))?.Print(new[] { call.References[0] as string ?? "" }),
            ["xeno/util/Window.clear()V"] = (_, call) => WindowOf(call)?.Clear(),
            ["xeno/util/Window.close()V"] = (_, call) => WindowOf(call)?.Close(),
            // The signal the player gave to the window: the retail's own getter takes it away as it reads it.
            ["xeno/util/Window.getSignal()I"] = (_, call) => call.Int = WindowOf(call)?.TakeSignal() ?? 0,
            ["xeno/util/Window.signal(I)V"] = (_, call) => WindowOf(call)?.GiveSignal(call.Ints[0]),
            // The retail moves the window in its 512-by-448 frame; the field's windows are placed in the 640-by-448 one.
            ["xeno/util/Window.setLocation(II)V"] = (_, call) =>
            {
                if (WindowOf(call) is not { } window) return;
                window.X = DefaultWindowLocation.X + (call.Ints[0] - RetailWindowLocation.X) * RetailScreen.X / 512f;
                window.Y = DefaultWindowLocation.Y + (call.Ints[1] - RetailWindowLocation.Y);
            },
            // Window.setSize (0x2f8948) stores the lines and columns, but TWIN_init2 (0x25db30), which it calls, lays a
            // field window out again at the field's own 42 columns of 3 lines in a 460-by-80 box: the scripts' setSize(4, 45)
            // changes nothing the player sees.
            ["xeno/util/Window.setSize(II)V"] = static (_, _) => { },
            // The field's menu: the choices it offers and the one the player made.
            ["xeno/util/Menu.create()Lxeno/util/Menu;"] = (_, call) =>
            {
                var menu = new FieldMenu();
                Menu = menu;
                call.Reference = menu;
            },
            ["xeno/util/Menu.addItem(Ljava/lang/String;)V"] = (_, call) => (call.This as FieldMenu)?.Add(call.References[0] as string ?? ""),
            ["xeno/util/Menu.getSelected()I"] = (_, call) => call.Int = (call.This as FieldMenu)?.GetSelected() ?? -1,
            ["xeno/util/Menu.setCursor(I)V"] = (_, call) => (call.This as FieldMenu)?.SetCursor(call.Ints[0]),
            ["xeno/util/Menu.setLocation(II)V"] = (_, call) =>
            {
                if (call.This is not FieldMenu menu) return;
                menu.X = call.Ints[0];
                menu.Y = call.Ints[1];
                menu.Follows = false;
            },
            // The retail's menu shows and hides itself by itself: its own setter does nothing.
            ["xeno/util/Menu.setVisible(Z)V"] = (_, call) => { if (Menu is { } menu) menu.Visible = call.Ints[0] != 0; },

            // The actors of the field: where they stand, how they are turned, how they are seen and what the script
            // tells them.
            ["xeno/Chr.setTranslate()V"] = (_, call) => Translate(call.This),
            ["xeno/Unit.setTranslate()V"] = (_, call) => Translate(call.This),
            ["xeno/Chr.setRotate()V"] = (_, call) => Turn(call.This),
            ["xeno/Unit.setRotate()V"] = (_, call) => Turn(call.This),
            ["xeno/Chr.getRotate()V"] = (scene, call) => ReadRotate(scene, call.This),
            ["xeno/Unit.getRotate()V"] = (scene, call) => ReadRotate(scene, call.This),
            ["xeno/Chr.getTranslate()V"] = (scene, call) => ReadTranslate(scene, call.This),
            ["xeno/Unit.getTranslate()V"] = (scene, call) => ReadTranslate(scene, call.This),
            ["xeno/Chr.setVisible(IZ)V"] = (_, call) => SetGroupVisible(call.This, call.Ints[0], call.Ints[1] != 0),
            ["xeno/Chr.setVisible(Z)V"] = (_, call) => SetVisible(call.This, call.Ints[0] != 0),
            ["xeno/Unit.setVisible(IZ)V"] = (_, call) => SetGroupVisible(call.This, call.Ints[0], call.Ints[1] != 0),
            ["xeno/Unit.setVisible(Z)V"] = (_, call) => SetVisible(call.This, call.Ints[0] != 0),
            // The arguments the character and its peer share, addressed by the byte offset of the field.
            ["xeno/Chr.setArgs(III)V"] = (_, call) => SetArgument(call.This, call.Ints[0], call.Ints[1], call.Ints[2]),
            ["xeno/Unit.setArgs(III)V"] = (_, call) => SetArgument(call.This, call.Ints[0], call.Ints[1], call.Ints[2]),
            ["xeno/Chr.getArgs(II)I"] = (_, call) => call.Int = GetArgument(call.This, call.Ints[0], call.Ints[1]),
            ["xeno/Unit.getArgs(II)I"] = (_, call) => call.Int = GetArgument(call.This, call.Ints[0], call.Ints[1]),
            ["xeno/Chr.setArgs(ILjava/lang/Object;I)V"] = (_, call) => CopyArgument(call.This, call.References[0], call.Ints[0], call.Ints[2]),
            ["xeno/Unit.setArgs(ILjava/lang/Object;I)V"] = (_, call) => CopyArgument(call.This, call.References[0], call.Ints[0], call.Ints[2]),
            ["xeno/Unit.setArgs(IIIII)V"] = (_, call) => SetArguments(call.This, call.Ints),
            // The number the retail knows the actor by, and the signal it was given.
            ["xeno/Chr.getSerial()I"] = (_, call) => call.Int = ActorOf(call)?.Serial ?? 0,
            ["xeno/Unit.getSerial()I"] = (_, call) => call.Int = ActorOf(call)?.Serial ?? 0,
            ["xeno/Chr.signal(I)V"] = (_, call) => GiveSignal(call.This, call.Ints[0]),
            ["xeno/Unit.signal(I)V"] = (_, call) => GiveSignal(call.This, call.Ints[0]),
            ["xeno/Chr.getSignal()I"] = (_, call) => call.Int = ActorOf(call)?.Signal ?? 0,
            ["xeno/Unit.getSignal()I"] = (_, call) => call.Int = ActorOf(call)?.Signal ?? 0,
            // The motion the actor plays.
            ["xeno/Chr.mtn(IIFZ)V"] = (_, call) => Motion(call.This, call.Ints[0], call.Ints[2] != 0, -1, -1, call.Floats[0]),
            ["xeno/Chr.mtn(IIIIIFZ)V"] = (_, call) => Motion(call.This, call.Ints[0], call.Ints[5] != 0, call.Ints[1], call.Ints[2], call.Floats[0]),
            // A script that waits on an actor's motion (Chr.mtn with its last argument true) goes on once it has played
            // through; an actor with no rig holds no one up.
            [SceneScript.MotionPlaying] = (_, call) => call.Int = ActorOf(call.This) is { } mover && _actorNodes.TryGetValue(mover, out var node)
                && _rigs.TryGetValue(node, out var playing) && playing.Playing ? 1 : 0,
            ["xeno/Unit.mtn(IIFZ)V"] = (_, call) => Motion(call.This, call.Ints[0], call.Ints[2] != 0, -1, -1, call.Floats[0]),
            ["xeno/Unit.mtn(IIIIIFZ)V"] = (_, call) => Motion(call.This, call.Ints[0], call.Ints[5] != 0, call.Ints[1], call.Ints[2], call.Floats[0]),
            ["xeno/Chr.stop()V"] = (_, call) => Motion(call.This, -1, false),
            ["xeno/Unit.stop()V"] = (_, call) => Motion(call.This, -1, false),
            // The retail's own flags the field has no use for: the field's actors are drawn whole.
            ["xeno/Chr.setID(I)V"] = (_, call) => { if (ActorOf(call.This) is { } actor) actor.Id = call.Ints[0]; },
            ["xeno/Chr.setCollision(Z)V"] = (_, call) => { if (ActorOf(call.This) is { } actor) actor.Collision = call.Ints[0] != 0; },
            // The filter a character is drawn with (the retail's Java_xeno_Chr_setFilter__I, 0x300250): the retail's
            // characters keep their flags in the word at the start of their own block, and the filter clears their
            // bit 0x800 of it, whatever number it is given. The filter itself is one of the two functions the retail's
            // drawing calls (ACT_filterGuno at 0x30b8c0 for the number 2 and ACT_filterStealth at 0x30b918 for the
            // number 3); the number 0 takes the filter away and the number 1 keeps the one the character has. The
            // retail answers -1 for the numbers 0 and 1 and 4 for the numbers 2 and 3, and leaves its answer alone for
            // any other number. The field's characters are drawn whole, so the game carries the filter and clears
            // the bit as the retail does.
            ["xeno/Chr.setFilter(I)I"] = (_, call) =>
            {
                if (ActorOf(call.This) is not { } actor) { call.Int = 0; return; }
                actor.Flags &= ~0x800;
                switch (call.Ints[0])
                {
                    case 0: actor.Filter = 0; call.Int = -1; break;
                    case 1: call.Int = -1; break;
                    case 2: actor.Filter = 2; call.Int = 4; break;
                    case 3: actor.Filter = 3; call.Int = 4; break;
                }
                if (_portableField != null && _actorNodes.TryGetValue(actor, out var fNode) && _portableField.HasActor(fNode))
                {
                    float alpha = actor.Filter == 0 ? 1f : Math.Clamp(actor.FilterParams.X, 0f, 1f);
                    _portableField.SetActorColour(fNode, new Vector4(1f, 1f, 1f, alpha));
                }
            },
            // The filter's four numbers (Java_xeno_Chr_setFilterParam__aF, 0x300368): the retail writes the first four
            // numbers of the array the script gives into the character, at 0x9c0 to 0x9cc of its own block.
            ["xeno/Chr.setFilterParam([F)V"] = (_, call) =>
            {
                if (ActorOf(call.This) is not { } actor || call.References[0] is not float[] numbers) return;
                actor.FilterParams = new Vector4(
                    numbers.Length > 0 ? numbers[0] : 0f, numbers.Length > 1 ? numbers[1] : 0f,
                    numbers.Length > 2 ? numbers[2] : 0f, numbers.Length > 3 ? numbers[3] : 0f);
                if (actor.Filter != 0 && _portableField != null && _actorNodes.TryGetValue(actor, out var fNode) && _portableField.HasActor(fNode))
                    _portableField.SetActorColour(fNode, new Vector4(1f, 1f, 1f, Math.Clamp(actor.FilterParams.X, 0f, 1f)));
            },
            ["xeno/Chr.setFlags(I)V"] = (_, call) => { if (ActorOf(call.This) is { } actor) actor.Flags = call.Ints[0]; },
            ["xeno/Chr.setHand(I)V"] = (_, call) => { if (ActorOf(call.This) is { } actor) actor.Hand = call.Ints[0]; },
            // The offset the character's place in the drawing order is moved by (Java_xeno_Chr_setSortOffset__F,
            // 0x3004e8): the retail keeps it in the character's own block, at 0x9e0 of it. The engine draws the field
            // with a depth buffer, so the order it keeps makes no picture of its own, and the game carries the
            // offset.
            ["xeno/Chr.setSortOffset(F)V"] = (_, call) => { if (ActorOf(call.This) is { } actor) actor.SortOffset = call.Floats[0]; },
            ["xeno/Chr.setSymmetryY(I)V"] = (_, call) => { if (ActorOf(call.This) is { } actor) actor.SymmetryY = call.Ints[0] != 0; },
            ["xeno/Chr.setShadow(II)V"] = (_, call) => { if (ActorOf(call.This) is { } actor) actor.ShadowEnabled = call.Ints[0] != 0; },
            ["xeno/Chr.shadow_map_id(I)V"] = (_, call) => { if (ActorOf(call.This) is { } actor) actor.ShadowEnabled = call.Ints[0] >= 0; },
            ["xeno/Chr.shadow_map_reset()V"] = (_, call) => { if (ActorOf(call.This) is { } actor) actor.ShadowEnabled = false; },
            ["xeno/Chr.shadow_clip_scale(F)V"] = (_, call) => { if (ActorOf(call.This) is { } actor) actor.ShadowClipScale = call.Floats[0]; },
            ["xeno/Chr.setMotionFlags(IZ)V"] = (_, call) =>
            {
                if (ActorOf(call.This) is not { } actor) return;
                actor.MotionFlags = call.Ints[1] != 0 ? actor.MotionFlags | call.Ints[0] : actor.MotionFlags & ~call.Ints[0];
            },
            // 1 holds the motion still; 2 only keeps it computed off the screen (0x3011b0), and 0 lets it run.
            ["xeno/Chr.setMotNoUpdate(I)V"] = (_, call) => { if (ActorOf(call.This) is { } actor && call.Ints[0] is 0 or 1 or 2) actor.MotionPaused = call.Ints[0] == 1; },
            ["xeno/Chr.setRotCNSParam(IFFFFF)V"] = static (_, _) => { },
            ["xeno/Chr.rotCNS(IFFF)V"] = (_, call) => FacePoint(call.This, new Vector3(call.Floats[0], call.Floats[1], call.Floats[2])),
            ["xeno/Chr.rotY(FFZ)V"] = (_, call) => RotateAxis(call.This, 1, call.Floats[1], call.Ints[0] != 0),
            ["xeno/Chr.rotY(IFZ)V"] = (_, call) => RotateAxis(call.This, 1, call.Floats[0], call.Ints[1] != 0),
            ["xeno/Chr.rotZ(IFZ)V"] = (_, call) => RotateAxis(call.This, 2, call.Floats[0], call.Ints[1] != 0),
            ["xeno/Chr.setScale(FFF)V"] = (_, call) => SetScale(call.This, call.Floats[0], call.Floats[1], call.Floats[2]),
            ["xeno/Unit.setScale(FFF)V"] = (_, call) => SetScale(call.This, call.Floats[0], call.Floats[1], call.Floats[2]),
            ["xeno/Chr.setParent(Lxeno/Chr;III)V"] = (_, call) => { if (ActorOf(call.This) is { } actor) actor.Parent = ActorOf(call.References[0]); },
            ["xeno/Unit.setParent(Ljava/lang/Object;I)V"] = (_, call) => { if (ActorOf(call.This) is { } actor) actor.Parent = ActorOf(call.References[0]); },
            ["xeno/Unit.setAxis(FFFF)V"] = (_, call) =>
            {
                if (ActorOf(call.This) is not { } actor) return;
                var axis = new Vector3(call.Floats[0], call.Floats[1], call.Floats[2]);
                if (axis.LengthSquared() > 1e-6f)
                {
                    var q = Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), DegToRad(call.Floats[3]));
                    var euler = QuaternionToEulerYxz(q);
                    actor.Turn = new Vector3(RadToDeg(euler.X), RadToDeg(euler.Y), RadToDeg(euler.Z));
                }
            },
            ["xeno/Unit.setFilter(I)I"] = (_, call) =>
            {
                if (ActorOf(call.This) is { } actor)
                {
                    int previous = actor.Filter;
                    actor.Filter = call.Ints[0];
                    call.Int = previous;
                }
            },
            ["xeno/Unit.setFilterParam([F)V"] = (_, call) =>
            {
                if (ActorOf(call.This) is not { } actor || call.References[0] is not float[] numbers) return;
                actor.FilterParams = new Vector4(
                    numbers.Length > 0 ? numbers[0] : 0f, numbers.Length > 1 ? numbers[1] : 0f,
                    numbers.Length > 2 ? numbers[2] : 0f, numbers.Length > 3 ? numbers[3] : 0f);
                if (actor.Filter != 0 && _portableField != null && _actorNodes.TryGetValue(actor, out var fNode) && _portableField.HasActor(fNode))
                    _portableField.SetActorColour(fNode, new Vector4(1f, 1f, 1f, Math.Clamp(actor.FilterParams.X, 0f, 1f)));
            },
            ["xeno/Unit.setMonitorPrio(I)V"] = static (_, _) => { },
            ["xeno/Unit.setPivot(FFF)V"] = (_, call) => { if (ActorOf(call.This) is { } actor) actor.Pivot = new Vector3(call.Floats[0], call.Floats[1], call.Floats[2]); },
            ["xeno/Unit.setShadow(II)V"] = (_, call) => { if (ActorOf(call.This) is { } actor) actor.ShadowEnabled = call.Ints[0] != 0; },
            // The same offset for a unit (Java_xeno_Unit_setSortOffset__F, 0x304bf8): the retail keeps it in the
            // unit's own block, at 0x2ec of it, and cuts the number it is given to a whole number first (cvt.w.s),
            // so the field's four calls, which give 1e10, keep 1410065408.
            ["xeno/Unit.setSortOffset(F)V"] = (_, call) => { if (ActorOf(call.This) is { } actor) actor.SortOffset = (int)(uint)(long)call.Floats[0]; },
            ["xeno/Unit.shadow_map_id(I)V"] = (_, call) => { if (ActorOf(call.This) is { } actor) actor.ShadowEnabled = call.Ints[0] >= 0; },
            ["xeno/Unit.rotX(IFZ)V"] = (_, call) => RotateAxis(call.This, 0, call.Floats[0], call.Ints[1] != 0),
            ["xeno/Unit.rotY(IFZ)V"] = (_, call) => RotateAxis(call.This, 1, call.Floats[0], call.Ints[1] != 0),
            ["xeno/Unit.rotZ(IFZ)V"] = (_, call) => RotateAxis(call.This, 2, call.Floats[0], call.Ints[1] != 0),
            ["xeno/Unit.sclX(IFZ)V"] = (_, call) => ScaleAxis(call.This, 0, call.Floats[0], call.Ints[1] != 0),
            ["xeno/Unit.sclY(IFZ)V"] = (_, call) => ScaleAxis(call.This, 1, call.Floats[0], call.Ints[1] != 0),
            ["xeno/Unit.sclZ(IFZ)V"] = (_, call) => ScaleAxis(call.This, 2, call.Floats[0], call.Ints[1] != 0),
            ["xeno/Unit.rotYCNS(Ljava/lang/Object;IFFF)V"] = (_, call) => FaceTarget(call.This, call.References[0], new Vector3(call.Floats[0], call.Floats[1], call.Floats[2])),
            ["xeno/Unit.transCNS(Ljava/lang/Object;IFFF)V"] = (_, call) => FollowTarget(call.This, call.References[0], new Vector3(call.Floats[0], call.Floats[1], call.Floats[2])),
            ["xeno/Unit.initElevatorFunc()V"] = (_, call) => { if (ActorOf(call.This) is { } actor) actor.Elevator = true; },
            // The render level an actor is drawn with: the retail keeps the word in the actor it draws and hands it to
            // its model library, which shades the actor with it.
            ["xeno/Unit.renderCommand(I)V"] = (_, call) => Level(call.This, call.Ints[0]),
            ["xeno/Chr.renderCommand(I)V"] = (_, call) => Level(call.This, call.Ints[0]),
            ["xeno/Chr.talkto(Ljava/lang/String;)V"] = (_, call) => { if (ActorOf(call.This) is { } actor) actor.TalkHandler = call.References[0] as string ?? ""; },
            ["xeno/Chr.touchto(Ljava/lang/String;)V"] = (_, call) => { if (ActorOf(call.This) is { } actor) actor.TouchHandler = call.References[0] as string ?? ""; },
            // The character's hair (Java_xeno_Chr_hairStop__II, 0x301010): the retail writes the two numbers into
            // the character's own hair words, at 0x754 and 0x758 of its block. The field's characters are drawn whole,
            // their hair with the model, so the game carries the numbers.
            ["xeno/Chr.hairStop(II)V"] = (_, call) => { if (ActorOf(call.This) is { } actor) actor.HairStop = (call.Ints[0], call.Ints[1]); },
            ["xeno/Chr.ignoreShape(I)V"] = (_, call) =>
            {
                if (ActorOf(call.This) is { } actor)
                    actor.ShapeFlags = call.Ints[0] != 0 ? actor.ShapeFlags | 0x400 : actor.ShapeFlags & ~0x400;
            },
            ["xeno/Chr.dispRadar(Z)V"] = (_, call) =>
            {
                if (ActorOf(call.This) is not { } actor) return;
                if (call.Ints[0] != 0) _offRadar.Remove(actor); else _offRadar.Add(actor);
            },
            // The peer that holds the model's a character is drawn with (Java_xeno_Chr_setPeer__Ljava_lang_Object_,
            // 0x3008f0): the retail writes the peer into the character's own peer field and the character into the
            // peer's own field at 0x4c0. The field's scripts make a character for each of the map's own units, bind
            // it to that unit's model and give it the unit's own place and turn; the field draws each of the map's
            // units with its own model where the map holds it, so the binding leaves the picture as it is.
            ["xeno/Chr.setPeer(Ljava/lang/Object;)V"] = (_, call) =>
            {
                if (ActorOf(call.This) is not { } actor || call.References[0] is not { } peer) return;
                actor.Peer = ActorOf(peer) ?? actor;
            },
            // The peer of a character's child (Java_xeno_Chr_childGetPeer__II, 0x300838): the retail answers with the
            // child that holds a model, and only when the first number is 0x1000000; it answers nothing otherwise.
            // The field's characters hold their own model.
            ["xeno/Chr.childGetPeer(II)Ljava/lang/Object;"] = (_, call) => call.Reference = call.Ints[0] == 0x1000000 ? call.This : null,
            ["xeno/Stage.renderCommand(I)V"] = (_, call) => RenderLevel = call.Ints[0],
            ["xeno/Stage.clrBackBuffer()V"] = static (_, _) => { },
            ["xeno/Stage.setEffectRender(I)V"] = (_, call) => SetEffectRender(call.Ints[0] != 0),
            // A fade whose first number is one brings the stage in from its colour, and zero takes it out to it: the disc's
            // only two calls, setFade(1, 0, black) at the head of the tutorial battles SCE010B00 and SCE010B01, show the
            // stage at once (the longplay shows SCE010B00 on the simulator's floor).
            ["xeno/Stage.setFade(IIFFF)V"] = (_, call) => StartFade(call.Ints[0] == 0, call.Ints[1], call.Floats[0], call.Floats[1], call.Floats[2]),
            ["xeno/Stage.setEventFade(IFFFIFFF)V"] = (_, call) => StartFade(call.Ints[1] != 0, call.Ints[0], call.Floats[3], call.Floats[4], call.Floats[5]),

            // The stage script's own camera: where it stands, how it is turned, how much it sees and how near it
            // looks.
            ["xeno/Camera.setFov(F)V"] = (_, call) => { _cameraFov = Math.Clamp(call.Floats[0], 1f, 179f); _portableField?.SetCameraPerspective(_shownField = _cameraFov, _shownNear = _cameraNear, _cameraFar); },
            ["xeno/Camera.getFov()F"] = (_, call) => call.Float = _cameraFov,
            ["xeno/Camera.setRotate(FFF)V"] = (_, call) => _cameraTurn = new Vector3(call.Floats[0], call.Floats[1], call.Floats[2]),
            ["xeno/Camera.getRotateX()F"] = (_, call) => call.Float = _cameraTurn.X,
            ["xeno/Camera.getRotateY()F"] = (_, call) => call.Float = _cameraTurn.Y,
            ["xeno/Camera.getRotateZ()F"] = (_, call) => call.Float = _cameraTurn.Z,
            ["xeno/Camera.setTranslate(FFF)V"] = (_, call) => _cameraPlace = new Vector3(call.Floats[0], call.Floats[1], call.Floats[2]),
            ["xeno/Camera.getTranslateX()F"] = (_, call) => call.Float = _cameraPlace.X,
            ["xeno/Camera.getTranslateY()F"] = (_, call) => call.Float = _cameraPlace.Y,
            ["xeno/Camera.getTranslateZ()F"] = (_, call) => call.Float = _cameraPlace.Z,
            ["xeno/Camera.setRoll(F)V"] = (_, call) => _cameraRoll = call.Floats[0],
            ["xeno/Camera.setView(FFF)V"] = (_, call) => _cameraView = new Vector3(call.Floats[0], call.Floats[1], call.Floats[2]),
            ["xeno/Camera.setClipRange(FF)V"] = (_, call) =>
            {
                _cameraNear = MathF.Max(call.Floats[0], 0.001f);
                _cameraFar = MathF.Max(call.Floats[1], _cameraNear + 0.1f);
                Defocus.ClipNear = call.Floats[0]; Defocus.ClipFar = call.Floats[1];
                _portableField?.SetCameraPerspective(_shownField = _cameraFov, _shownNear = _cameraNear, _cameraFar);
            },
            // Mode 0 hands the screen back to the place's own camera: place 230's tutorial shows the building through its
            // script camera and returns to the field camera with "Now then, let's start the mission." (longplay 1148 s).
            ["xeno/Camera.setMode(I)V"] = (_, call) =>
            {
                _cameraMode = call.Ints[0];
                if (_cameraMode != 0 || !_scriptedCamera) return;
                _scriptedCamera = false;
                _cameraTransMove = null;
                _cameraRotateMove = null;
                _cameraViewMove = null;
                _cameraFovMove = null;
                UseCamera(_camera, snap: true);
            },
            ["xeno/Camera.resetFog(I)V"] = (_, call) => { _fogs.Remove(call.Ints[0]); if (call.Ints[0] == _camera) ApplyFog(_camera); },
            ["xeno/Camera.change()V"] = (_, _) => { _scriptedCamera = true; ApplyScriptedCamera(); },
            ["xeno/Camera.changeID(III)V"] = (_, call) => { _scriptedCamera = false; UseCamera(call.Ints[0]); },
            ["xeno/Camera.start(ILjava/lang/Object;)V"] = static (_, _) => { },
            ["xeno/Camera.setCFHokan(IFF)V"] = (_, call) => SetCameraHokan(call.Ints[0], call.Floats[0], call.Floats[1]),
            ["xeno/Camera.setCFLock(IIFFF)V"] = (_, call) => SetCameraLock(call.Ints[0], call.Ints[1], new Vector3(call.Floats[0], call.Floats[1], call.Floats[2])),
            ["xeno/Camera.setCFPedestal(IFFFFFFFF)V"] = (_, call) =>
            {
                var eye = new Vector3(call.Floats[0], call.Floats[1], call.Floats[2]);
                float fov = call.Floats[3] > 0f ? call.Floats[3] : 40f;
                float pitch = MathF.Abs(call.Floats[4]) > 0.1f ? MathF.Abs(call.Floats[4]) : CameraPitch;
                float azimuth = call.Floats[5];
                // The last argument is how it looks (CameraType4): 0 at the point the three before it name, 1 at the
                // player (GetCenter, 1.2 m above its feet), 2 along the angles they name, in degrees: pitch, yaw, roll.
                // A yaw of θ looks along (−sin θ, −cos θ), as the follow camera's eye stands at +θ from what it watches.
                Vector3? look = (int)call.Floats[7] switch
                {
                    0 => new Vector3(call.Floats[4], call.Floats[5], call.Floats[6]),
                    2 => eye + new Vector3(-MathF.Sin(DegToRad(call.Floats[5])) * MathF.Cos(DegToRad(call.Floats[4])), MathF.Sin(DegToRad(call.Floats[4])),
                        -MathF.Cos(DegToRad(call.Floats[5])) * MathF.Cos(DegToRad(call.Floats[4]))),
                    _ => null,
                };
                _cameras[call.Ints[0]] = new CameraPreset(pitch, azimuth, 15f, fov, eye, look);
            },
            ["xeno/Camera.setCFPedestalHokan(II)V"] = (_, call) => SetCameraPedestalHokan(call.Ints[0], call.Ints[1] != 0),
            ["xeno/Camera.fovSPL([FI)V"] = (scene, call) => { _cameraFovMove = FieldCameraSpline(call.References[0] as float[], scene.Tick); _scriptedCamera = true; },
            ["xeno/Camera.viewSPL([FIII)V"] = (scene, call) => { _cameraViewMove = FieldCameraSpline(call.References[0] as float[], scene.Tick); _scriptedCamera = true; },
            ["xeno/Camera.viewSPL([FI)V"] = (scene, call) => { _cameraViewMove = FieldCameraSpline(call.References[0] as float[], scene.Tick); _scriptedCamera = true; },
            ["xeno/Camera.rotateSPL([FIII)V"] = (scene, call) => { _cameraRotateMove = FieldCameraSpline(call.References[0] as float[], scene.Tick); _scriptedCamera = true; },
            ["xeno/Camera.rotateSPL([FI)V"] = (scene, call) => { _cameraRotateMove = FieldCameraSpline(call.References[0] as float[], scene.Tick); _scriptedCamera = true; },
            ["xeno/Camera.transSPL([FIII)V"] = (scene, call) => { _cameraTransMove = FieldCameraSpline(call.References[0] as float[], scene.Tick); _scriptedCamera = true; },
            ["xeno/Camera.transSPL([FI)V"] = (scene, call) => { _cameraTransMove = FieldCameraSpline(call.References[0] as float[], scene.Tick); _scriptedCamera = true; },

            // The effects the stage script calls: where they stand, how they are turned, how big they are and the
            // flags the retail's own setter keeps.
            ["xeno/Effect.call(I)V"] = (_, call) => EffectOf(call)?.Called = true,
            ["xeno/Effect.clearEffect()V"] = (_, call) => { if (EffectOf(call) is { } effect) { effect.Called = false; effect.Shown = false; effect.Sim.Clear(); _portableField?.ClearEffectBillboards(effect.GroupId); } },
            // Shown, the effect starts over; hidden, it is drawn no more until it is shown again (Effect.disp clears
            // +0xa9a): ST0241 swaps its red lamps for blue ones as the lock opens, and TikaTika blinks the blue one.
            ["xeno/Effect.disp(Z)V"] = (_, call) =>
            {
                if (EffectOf(call) is not { } effect) return;
                bool shown = call.Ints[0] != 0;
                effect.Shown = shown;
                if (shown) effect.Sim.Rewind();
                effect.Sim.Shown = shown;
            },
            ["xeno/Effect.setTranslate()V"] = (_, call) => { if (EffectOf(call) is { } effect) { effect.Translate = new Vector3(SceneScript.Number(call.This, "px"), SceneScript.Number(call.This, "py"), SceneScript.Number(call.This, "pz")); } },
            ["xeno/Effect.setRotate()V"] = (_, call) => { if (EffectOf(call) is { } effect) { effect.Rotate = new Vector3(SceneScript.Number(call.This, "rx"), SceneScript.Number(call.This, "ry"), SceneScript.Number(call.This, "rz")); } },
            ["xeno/Effect.setScale(FFF)V"] = (_, call) => { if (EffectOf(call) is { } effect) { effect.Scale = new Vector3(call.Floats[0], call.Floats[1], call.Floats[2]); effect.Sim.Size = new Vector3(call.Floats[0], call.Floats[1], call.Floats[2]); } },
            ["xeno/Effect.setTransOffset(FFF)V"] = (_, call) => { if (EffectOf(call) is { } effect) { effect.Translate += new Vector3(call.Floats[0], call.Floats[1], call.Floats[2]); } },
            ["xeno/Effect.setCaster(Lxeno/Chr;)V"] = (_, call) => { if (EffectOf(call) is { } effect) effect.Caster = call.References[0]; },
            ["xeno/Effect.setCaster(Lxeno/Unit;)V"] = (_, call) => { if (EffectOf(call) is { } effect) OwnEffect(effect, call.References[0]); },
            ["xeno/Effect.setTarget(Lxeno/Chr;)V"] = (_, call) => { if (EffectOf(call) is { } effect) effect.Target = call.References[0]; },
            ["xeno/Effect.setClip(Z)Z"] = (_, call) => { if (EffectOf(call) is { } effect) effect.Clip = call.Ints[0] != 0; call.Int = call.Ints[0] != 0 ? 1 : 0; },
            ["xeno/Effect.setForceLoop(Z)V"] = (_, call) => { if (EffectOf(call) is { } effect) effect.ForceLoop = call.Ints[0] != 0; },
            ["xeno/Effect.setMotion(Z)V"] = (_, call) => { if (EffectOf(call) is { } effect) effect.Motion = call.Ints[0] != 0; },
            ["xeno/Effect.noAttach(Z)V"] = (_, call) => { if (EffectOf(call) is { } effect) effect.NoAttach = call.Ints[0] != 0; },

            // The game the field belongs to: the party, the items and the player's own movement.
            ["xeno/util/Runtime.setPlayerMoveParam(FFF)V"] = (_, call) => PlayerMove = new MoveParameters(call.Floats[0], call.Floats[1], call.Floats[2]),
            ["xeno/util/Runtime.setMenuLock()V"] = (_, _) => State.MenuLocked = true,
            ["xeno/util/Runtime.setShootFlag(Z)V"] = (_, call) => State.ShootEnabled = call.Ints[0] != 0,
            ["xeno/util/Runtime.setShootHeightCheck(Z)V"] = (_, call) => State.ShootHeightCheck = call.Ints[0] != 0,
            ["xeno/util/Runtime.setShootRange(F)V"] = (_, call) => State.ShootRange = call.Floats[0],
            ["xeno/util/Runtime.setShootUwaCheck(Z)V"] = static (_, _) => { },
            ["xeno/util/Runtime.setWindParam(IFFFF)V"] = (_, call) => _windParams[call.Ints[0]] = new Vector4(call.Floats[0], call.Floats[1], call.Floats[2], call.Floats[3]),
            ["xeno/util/Runtime.setDefocus(II[I)V"] = (_, call) => Defocus?.Set(call.Ints[0], call.Ints[1], call.References[0] as int[]),
            ["xeno/util/Runtime.setDefocusQuick(IIII)V"] = (_, call) => Defocus?.Quick(call.Ints[0], call.Ints[1], call.Ints[2], call.Ints[3]),
            ["xeno/util/Runtime.setDefocusParam(III)V"] = (_, call) => Defocus?.Number(call.Ints[0], call.Ints[1], call.Ints[2]),
            ["xeno/util/Runtime.progressEffect(I)V"] = (_, call) => ProgressEffects(call.Ints[0]),
            ["xeno/util/Runtime.mpeg2AfterCrossFade(I)V"] = static (_, _) => { },
            ["xeno/util/Runtime.CaptureEnd()V"] = static (_, _) => { },
            ["xeno/util/Runtime.disable(I)V"] = (_, call) => State.Disable(call.Ints[0]),
            ["xeno/util/Runtime.enable(I)V"] = (_, call) => State.Enable(call.Ints[0]),
            // The name the retail gives an item (GetItemName): its tables of the items, the equipment and the event
            // items, the kind first and the number after it, as the item natives name them.
            ["xeno/util/Runtime.getItemName(II)Ljava/lang/String;"] = (_, call) => call.Reference = _catalog?.ItemName(call.Ints[0], call.Ints[1]) ?? "",
            // The item natives name an item by its kind and its number (dataBoxInc, dataBoxDec, dataBoxChk): adding and
            // removing change its count by one, and the check answers the count. Place 260 checks
            // event item 12 to choose between its red box and the box that stands in it.
            ["xeno/util/Runtime.addItem(II)Z"] = (_, call) => call.Int = State.AddItem(call.Ints[1], 1, call.Ints[0]) ? 1 : 0,
            ["xeno/util/Runtime.removeItem(II)Z"] = (_, call) => call.Int = State.RemoveItem(call.Ints[1], 1, call.Ints[0]) ? 1 : 0,
            ["xeno/util/Runtime.checkItem(II)I"] = (_, call) => call.Int = State.ItemCount(call.Ints[1], call.Ints[0]),
            ["xeno/util/Runtime.addItemWin(II)Z"] = (_, call) =>
            {
                // CreateEvtItemGetTask: the item is added and its window says so (taskEvtItemGet's "Obtained %s.").
                call.Int = State.AddItem(call.Ints[1], 1, call.Ints[0]) ? 1 : 0;
                SayObtained($"Obtained {_catalog?.ItemName(call.Ints[0], call.Ints[1])}.");
            },
            ["xeno/util/Runtime.checkGold()I"] = (_, call) => call.Int = State.Gold,
            ["xeno/util/Runtime.removeGold(I)Z"] = (_, call) => call.Int = State.RemoveGold(call.Ints[0]) ? 1 : 0,
            ["xeno/util/Runtime.enterShop(I)V"] = (_, call) => PendingShop = call.Ints[0],
            ["xeno/util/Runtime.evsSetRetPoint()V"] = (_, _) => RecordReturnPoint(),
            ["xeno/util/Runtime.charAllRecovery()V"] = (_, _) => State.RecoverAll(),
            ["xeno/util/Runtime.battleChangeParty(I)V"] = (_, call) => State.SetBattleParty(call.Ints[0]),
            ["xeno/util/Runtime.etherTecSet(I)V"] = (_, call) => State.UnlockEtherTec(call.Ints[0]),
            // mailExec opens the U.M.N. on its mail screen (UmnMailMain), which holds the script until it closes.
            ["xeno/util/Runtime.mailExec(I)V"] = (_, _) => MailRequested = true,
            ["xeno/util/Runtime.mailFlag(I)I"] = (_, call) =>
            {
                call.Int = State.MailFlag(call.Ints[0]);
                // A delivered mail announces itself with the system's mail sound (and a weak rumble).
                if (call.Ints[0] >> 24 == 4) PlaySoundEffect(MailSound, 127);
            },
            // The game's own registers: the retail keeps thirty-two of them, and a script reads and writes them by
            // their number.
            ["xeno/util/Runtime.setRegister(II)V"] = (_, call) => State.SetRegister(call.Ints[0], call.Ints[1]),
            ["xeno/util/Runtime.getRegister(I)I"] = (_, call) => call.Int = State.Register(call.Ints[0]),
            ["xeno/util/Runtime.jumpCF(II)V"] = (_, call) => Jump = new FieldJump(call.Ints[0], call.Ints[1], false),
            // The place the game goes to: the retail loads the place's own file, and the map and the script of that
            // place are the ones the game shows.
            ["xeno/util/Runtime.jumpEvent(I)V"] = (_, call) => Jump = new FieldJump(call.Ints[0], DefaultEntrance, true),
            ["xeno/util/Runtime.setLocation(III)V"] = (_, call) =>
            {
                State.SetLocation(call.Ints[0]);
                Jump = new FieldJump(call.Ints[0], DefaultEntrance, false);
            },

            // The arithmetic the scripts do themselves.
            ["xeno/vm/Math.sin(F)F"] = (_, call) => call.Float = MathF.Sin(call.Floats[0]),
            ["xeno/vm/Math.cos(F)F"] = (_, call) => call.Float = MathF.Cos(call.Floats[0]),
            ["xeno/vm/Math.random()I"] = (_, call) => call.Int = Random.Shared.Next(),
            ["xeno/util/Format.floatToIntBits(F)I"] = (_, call) => call.Int = BitConverter.SingleToInt32Bits(call.Floats[0]),

            // The player's own input and the splines the scripts move their actors along.
            ["xeno/util/Input.create(I)Lxeno/util/Input;"] = (scene, call) => call.Reference = scene.Create(scene.Class("xeno/util/Input")),
            ["xeno/util/Input.getButton()I"] = (_, call) => call.Int = _button,
            ["xeno/util/Spline.create()Lxeno/util/Spline;"] = (_, call) => call.Reference = new FieldSpline(),
            ["xeno/util/Spline.setCtrlVertex([FIII)V"] = (_, call) => SetVertex(call),
            ["xeno/Chr.move(IFFZ)V"] = (_, call) => Move(call.This, call.Ints[0], call.Floats[0], call.Floats[1], call.Ints[1] != 0),
            ["xeno/Unit.move(IFFZ)V"] = (_, call) => Move(call.This, call.Ints[0], call.Floats[0], call.Floats[1], call.Ints[1] != 0),
            ["xeno/Chr.move(Lxeno/util/Spline;IZ)V"] = (_, call) => StartSpline(call.This, SplineTarget.Position, call.References[0], call.Ints[0], call.Ints[1] != 0),
            ["xeno/Unit.move(Lxeno/util/Spline;IZ)V"] = (_, call) => StartSpline(call.This, SplineTarget.Position, call.References[0], call.Ints[0], call.Ints[1] != 0),
            ["xeno/Chr.rotate(Lxeno/util/Spline;IZ)V"] = (_, call) => StartSpline(call.This, SplineTarget.Rotation, call.References[0], call.Ints[0], call.Ints[1] != 0),
            ["xeno/Unit.rotate(Lxeno/util/Spline;IZ)V"] = (_, call) => StartSpline(call.This, SplineTarget.Rotation, call.References[0], call.Ints[0], call.Ints[1] != 0),
            ["xeno/Chr.scale(Lxeno/util/Spline;IZ)V"] = (_, call) => StartSpline(call.This, SplineTarget.Scale, call.References[0], call.Ints[0], call.Ints[1] != 0),
            ["xeno/Unit.scale(Lxeno/util/Spline;IZ)V"] = (_, call) => StartSpline(call.This, SplineTarget.Scale, call.References[0], call.Ints[0], call.Ints[1] != 0),

            // The sounds and the movies of the field: the sound bank of the field is not installed, and the movies
            // are the ones the scene plays.
            ["xeno/Sound.effectPlay(III)V"] = (_, call) => PlaySoundEffect(call.Ints[0], call.Ints[1]),
            ["xeno/Sound.effectStop(I)V"] = (_, call) => StopSoundEffect(call.Ints[0]),
            ["xeno/Sound.streamPlay(IIII)V"] = (_, call) => PlayVoiceStream(call.Ints[0], call.Ints[1]),
            // The short form gives the stream and its rate, at full volume and centred: SCE01002 voices its scene so.
            ["xeno/Sound.streamPlay(II)V"] = (_, call) => PlayVoiceStream(call.Ints[0], call.Ints[1]),
            // The place's music: a slot the retail's file names, and the volume or the fade the script asks for.
            ["xeno/Sound.sequencePlay(II)V"] = (_, call) => _music?.Play(call.Ints[0], call.Ints[1]),
            ["xeno/Sound.sequenceStop(II)V"] = (_, call) => _music?.Stop(call.Ints[0], call.Ints[1]),
            ["xeno/Sound.sequencePlay(I)V"] = (_, call) => _music?.Play(call.Ints[0], 127),
            ["xeno/Sound.sequenceStop(I)V"] = (_, call) => _music?.Stop(call.Ints[0], 0),
            ["xeno/Movie.init(I)V"] = (_, call) => { FieldMovieId = call.Ints[0]; FieldMovieFrames = 0; },
            ["xeno/Movie.update()V"] = (_, _) => { if (FieldMovieId >= 0) FieldMovieFrames++; },
            ["xeno/PlayControl.create()Lxeno/PlayControl;"] = (scene, call) =>
            {
                var pc = scene.Create(scene.Class("xeno/PlayControl"));
                _playControls[pc] = new PlayControlState();
                call.Reference = pc;
            },
            ["xeno/PlayControl.init(IIIIF)V"] = (_, call) =>
            {
                if (call.This != null && _playControls.TryGetValue(call.This, out var pc))
                {
                    pc.Id = call.Ints[0]; pc.Mode = call.Ints[1]; pc.StartFrame = call.Ints[2]; pc.EndFrame = call.Ints[3]; pc.Speed = call.Floats[0];
                }
            },
            ["xeno/PlayControl.init(II)V"] = (_, call) =>
            {
                if (call.This != null && _playControls.TryGetValue(call.This, out var pc))
                {
                    pc.Id = call.Ints[0]; pc.Mode = call.Ints[1];
                }
            },
            ["xeno/PlayControl.loadCamera(Ljava/lang/Object;)V"] = (_, call) =>
            {
                if (call.This != null && _playControls.TryGetValue(call.This, out var pc)) pc.Camera = call.References[0];
            },
            ["xeno/PlayControl.start()V"] = (_, call) =>
            {
                if (call.This != null && _playControls.TryGetValue(call.This, out var pc)) pc.Running = true;
            },
            ["xeno/PlayControl.stop()V"] = (_, call) =>
            {
                if (call.This != null && _playControls.TryGetValue(call.This, out var pc)) pc.Running = false;
            },
            ["xeno/PlayControl.signal(I)V"] = (_, call) =>
            {
                if (call.This != null && _playControls.TryGetValue(call.This, out var pc)) pc.Signal = call.Ints[0];
            },
            ["xeno/PlayControl.getSignal()I"] = (_, call) =>
            {
                call.Int = call.This != null && _playControls.TryGetValue(call.This, out var pc) ? pc.Signal : 0;
            },
            ["xeno/Scene.stop()V"] = static (_, _) => { },
            ["xeno/Light.setGlobalPointLightCol(IFFF)V"] = (_, call) => SetGlobalPointLightColour(call.Ints[0], new Vector4(call.Floats[0], call.Floats[1], call.Floats[2], 1f)),
            ["xeno/Light.setGlobalPointLightPos(IFFF)V"] = (_, call) => SetGlobalPointLightPosition(call.Ints[0], new Vector3(call.Floats[0], call.Floats[1], call.Floats[2])),
            ["xeno/Light.setGlobalPointLightReset()V"] = (_, _) => ResetGlobalPointLights(),

            // The flags the script gives the actor, the way it looks and the path it is started by.
            ["xeno/Chr.setFlags(I)V"] = (_, call) => { if (ActorOf(call.This) is { } actor) actor.Flags = call.Ints[0]; },
            ["xeno/Chr.getFlags()I"] = (_, call) => call.Int = ActorOf(call)?.Flags ?? 0,
            // The retail's own flags of the character: the edge fall (its bit 0x8) and the elevator mode (its bit
            // 0x20) of the character's own word of flags, the halfword at 0x4d0 of the character (0x2ffdf8 and
            // 0x3000a8). The retail's field carries the two bits and acts on neither: the word is written by the
            // player's and the NPCs' own steps, which keep its bit 0x2 and clear its bits 0x1, and it is read in one
            // place only, the aim map's unit look check, where the elevator bit's own write is overwritten before
            // the check is made.
            ["xeno/Chr.setEdgeFall(I)V"] = (_, call) => { if (ActorOf(call.This) is { } actor) actor.EdgeFall = call.Ints[0] != 0; },
            ["xeno/Chr.setElevatorMode(I)V"] = (_, call) => { if (ActorOf(call.This) is { } actor) actor.ElevatorMode = call.Ints[0] != 0; },
            ["xeno/Chr.look_default()V"] = (_, call) => { if (ActorOf(call.This) is { } actor) actor.Gaze.Target = GazeTarget.Default; },
            ["xeno/Chr.look_char(Ljava/lang/Object;)V"] = (_, call) => { if (ActorOf(call.This) is { } actor) { actor.Gaze.Target = GazeTarget.Character; actor.Gaze.Object = call.References[0]; } },
            ["xeno/Chr.look_unit(Ljava/lang/Object;)V"] = (_, call) => { if (ActorOf(call.This) is { } actor) { actor.Gaze.Target = GazeTarget.Unit; actor.Gaze.Object = call.References[0]; } },
            ["xeno/Chr.look_point(FFF)V"] = (_, call) => { if (ActorOf(call.This) is { } actor) { actor.Gaze.Target = GazeTarget.Point; actor.Gaze.Point = new Vector3(call.Floats[0], call.Floats[1], call.Floats[2]); } },
            ["xeno/Chr.look_camera()V"] = (_, call) => { if (ActorOf(call.This) is { } actor) actor.Gaze.Target = GazeTarget.Camera; },
            ["xeno/Chr.look_speed(F)V"] = (_, call) => { if (ActorOf(call.This) is { } actor) actor.Gaze.LookSpeed = call.Floats[0]; },
            ["xeno/Chr.look_eye_speed(F)V"] = (_, call) => { if (ActorOf(call.This) is { } actor) actor.Gaze.EyeSpeed = call.Floats[0]; },
            ["xeno/Chr.look_eye_set(FF)V"] = (_, call) => { if (ActorOf(call.This) is { } actor) actor.Gaze.Eyes = new Vector3(call.Floats[0], call.Floats[1], 0); },
            // The unit is started by one of the retail's own paths: it stands as it is, its own algorithm names the
            // routine it follows, or it plays a motion pack. The third and the fourth paths start nothing at all.
            ["xeno/Unit.start(ILjava/lang/Object;)V"] = (_, call) => Start(call.This, call.Ints[0]),
            ["xeno/Chr.start(ILjava/lang/Object;)V"] = (_, call) => Start(call.This, call.Ints[0]),

            // The scale of an actor and of an effect, as the retail's own getters give it: four numbers in a vector.
            ["xeno/Unit.getScale()Lxeno/util/Vector4f;"] = (scene, call) => call.Reference = Vector4f(scene, ActorOf(call.This) is { } a ? a.Scale : Vector3.One),
            ["xeno/Effect.getScale()Lxeno/util/Vector4f;"] = (scene, call) => call.Reference = Vector4f(scene, EffectOf(call)?.Scale ?? Vector3.One),
            ["xeno/Effect.getTranslate()V"] = (scene, call) =>
            {
                if (EffectOf(call) is not { } effect) return;
                scene.SetFloat(call.This, "px", effect.Translate.X);
                scene.SetFloat(call.This, "py", effect.Translate.Y);
                scene.SetFloat(call.This, "pz", effect.Translate.Z);
            },
        };
        // The game's flags and the party: the stage script sets and reads them as the game goes on.
        State.Bind(natives);
        using var document = JsonDocument.Parse(catalog.StageScript(stage));
        var script = new SceneScript(document.RootElement, natives);
        try
        {
            script.Start();
        }
        catch (InvalidOperationException error) when (error.Message.StartsWith("Event instruction budget exceeded", StringComparison.Ordinal))
        {
            // The retail's ST0380 loops without advancing its counter, so its script never finishes; the field keeps
            // what the script placed before it ran out.
            Unfinished = error.Message;
        }
        PlaceActors(script);
        StartItemBoxes();
        return script;
    }

    /// <summary>The light a light object holds: the ambient light, or one of the three that shine on the map.</summary>
    private static int LightId(SceneScript scene, object? light) => SceneScript.Field(light, "id") switch
    {
        int value => value,
        _ => 0,
    };

    /// <summary>The colour of one light of a light set; the ambient light is the light zero.</summary>
    private void LightColour(int set, int light, Vector4 colour)
    {
        if (light is < 0 or > 3) return;
        if (!_lights.TryGetValue(set, out var lights)) _lights[set] = lights = new LightSet();
        lights.Colours[light] = colour;
        lights.Lit[light] = true;
    }

    /// <summary>The direction of one light of a light set; the ambient light has none.</summary>
    private void LightDirection(int set, int light, Vector3 direction)
    {
        if (light is < 1 or > 3) return;
        if (!_lights.TryGetValue(set, out var lights)) _lights[set] = lights = new LightSet();
        lights.Directions[light] = direction;
        lights.Lit[light] = true;
    }

    /// <summary>The fog of one of the stage's cameras: its near and far distance, max density, and colour.</summary>
    private void Fog(NativeCall call)
    {
        var fog = RetailFog.Of(call);
        if (fog.Shown) _fogs[call.Ints[0]] = fog;
        else _fogs.Remove(call.Ints[0]);
    }

    /// <summary>Lights the map as the stage script lights it.</summary>
    private void ApplyLighting()
    {
        if (_portableField == null) return;
        if (!_lights.TryGetValue(StudioLight, out var lights)) _lights[StudioLight] = lights = LightSet.StudioDefault();
        if (lights.Lit[0]) _portableField.SetAmbientLight(ToRgba32(Tint(lights.Colours[0])));
        for (int light = 1; light < 4; light++)
        {
            if (!lights.Lit[light]) continue;
            string id = $"light{light}";
            _portableField.PrepareDirectionalLight(id);
            _portableField.SetDirectionalLight(id, ToRgba32(Tint(lights.Colours[light])), lights.Directions[light]);
        }
        // The actors are lit per vertex in the values the screen shows, as the retail's renderer lights them; the
        // engine's lights above still light the map's lit blocks.
        _portableField.SetVertexLight(VertexLight(StudioLight));
        ApplyPointLights();
    }

    /// <summary>
    /// A light set as the actors' vertex light: its ambient light and its three lights, as the stage's colour tints them;
    /// a set the stage script never named is the studio's defaults (<see cref="LightSet.StudioDefault"/>).
    /// </summary>
    private PortableVertexLight VertexLight(int set)
    {
        if (!_lights.TryGetValue(set, out var lights)) lights = LightSet.StudioDefault();
        var directions = new Vector3[3];
        var colours = new Vector3[3];
        for (int light = 1; light < 4; light++)
        {
            if (!lights.Lit[light]) continue;
            directions[light - 1] = lights.Directions[light];
            colours[light - 1] = Shade(Tint(lights.Colours[light]));
        }
        var ambient = lights.Lit[0] ? Shade(Tint(lights.Colours[0])) : Vector3.Zero;
        return new PortableVertexLight(ambient, directions, colours, NormalStep: 0f, ShadeStep: 0f, Limit: 255f / 128f, ColourLimit: true);
    }

    /// <summary>The light the map's light zones name at a point: zero, the studio's own, where they name none.</summary>
    private int LightAt(Vector3 position)
    {
        int best = -1;
        float bestDist = float.PositiveInfinity;
        for (int i = 0; i < _lightTriangles.Length; i++)
        {
            var (ia, ib, ic) = _lightTriangles[i];
            var a = _lightVertices[ia];
            var b = _lightVertices[ib];
            var c = _lightVertices[ic];
            if (!PointInTriangleXZ(position.X, position.Z, a, b, c, out float u, out float v, out float w)) continue;
            float dy = MathF.Abs(position.Y - (u * a.Y + v * b.Y + w * c.Y));
            if (dy < bestDist) { bestDist = dy; best = i; }
        }
        return best >= 0 ? _lightIds[best] : 0;
    }

    /// <summary>
    /// Lights each character by the light the floor under it names (the field's draw of a Chr, the player and the
    /// enemies): an id light set by <c>Runtime.setIdLightCol</c>, or the studio's own. A character that comes onto a
    /// floor of another light blends into it in four steps, a quarter, a third, a half and the whole of the way.
    /// </summary>
    private void LightActors()
    {
        if (_portableField == null) return;
        foreach (var (actor, nodeId) in _actorNodes)
            if (_rigs.ContainsKey(nodeId)) LightActor(nodeId);
        if (_playerId >= 0) LightActor(_playerId.ToString());
    }

    /// <summary>Lights one character by its floor's light (<see cref="LightActors"/>), and its face with it.</summary>
    private void LightActor(string nodeId)
    {
        if (_portableField == null || !_portableField.HasActor(nodeId)) return;
        int light = LightAt(_portableField.ActorPosition(nodeId));
        if (light != StudioLight && !_lights.ContainsKey(light)) light = StudioLight;
        bool known = _actorLights.TryGetValue(nodeId, out var held);
        if (known && held.Light == light && held.Left == 0) return;
        PortableVertexLight? shown;
        int left;
        if (!known) { shown = light == StudioLight ? null : VertexLight(light); left = 0; }
        else
        {
            left = held.Light == light ? held.Left : LightBlendFrames;
            left--;
            var from = held.Shown ?? VertexLight(StudioLight);
            var to = VertexLight(light);
            float t = 1f / (left + 1);
            var directions = new Vector3[3];
            var colours = new Vector3[3];
            for (int index = 0; index < 3; index++)
            {
                directions[index] = Vector3.Lerp(from.Directions[index], to.Directions[index], t);
                colours[index] = Vector3.Lerp(from.Colours[index], to.Colours[index], t);
            }
            shown = left == 0 && light == StudioLight ? null
                : new PortableVertexLight(Vector3.Lerp(from.Ambient, to.Ambient, t), directions, colours, NormalStep: 0f, ShadeStep: 0f, Limit: 255f / 128f, ColourLimit: true);
        }
        _actorLights[nodeId] = (light, left, shown);
        _portableField.SetActorVertexLight(nodeId, shown);
        foreach (var (body, face) in _faceLinks)
            if (body == nodeId) _portableField.SetActorVertexLight(face, shown);
    }

    private void SetGlobalPointLightColour(int index, Vector4 colour)
    {
        if (!_pointLights.TryGetValue(index, out var light)) _pointLights[index] = light = new PointLight();
        light.Colour = colour;
        ApplyPointLights();
    }

    private void SetGlobalPointLightPosition(int index, Vector3 position)
    {
        if (!_pointLights.TryGetValue(index, out var light)) _pointLights[index] = light = new PointLight();
        light.Position = position;
        ApplyPointLights();
    }

    private void ResetGlobalPointLights()
    {
        _portableField?.ClearPointLights();
        _pointLights.Clear();
    }

    private void ApplyPointLights()
    {
        if (_portableField == null) return;
        foreach (var (index, light) in _pointLights)
        {
            var tinted = Tint(light.Colour);
            _portableField.SetPointLight(index, light.Position, new Vector3(tinted.X, tinted.Y, tinted.Z));
        }
    }

    private void SetStageVisible(int group, bool visible)
    {
        if (group < 0) _mapVisible = visible;
        else if (visible) _hiddenMapGroups.Remove(group);
        else _hiddenMapGroups.Add(group);
        ApplyStageVisibility();
    }

    private void ApplyStageVisibility()
    {
        if (_portableField == null) return;
        // The map is out of sight while the U.M.N. covers the screen, as the retail draws no field under it.
        _portableField.SetActorVisible("0", _mapVisible && !_umnCovered);
        foreach (var (group, surfaces) in _mapGroups)
        {
            bool visible = !_hiddenMapGroups.Contains(group);
            foreach (int surface in surfaces) _portableField.SetActorSurfaceVisible("0", surface, visible);
        }
    }

    private void RecordReturnPoint()
    {
        Vector3 position = PlayerPosition?.Position ?? Vector3.Zero;
        float yaw = PlayerPosition?.Yaw ?? 0f;
        if (_playerId >= 0 && _portableField != null && _portableField.HasActor(_playerId.ToString()))
        {
            string key = _playerId.ToString();
            position = _portableField.ActorPosition(key);
            var world = _portableField.ActorWorldMatrix(key);
            yaw = MathF.Atan2(world.M31, world.M33);
        }
        State.EvsReturn = new GameState.ReturnPoint(Place?.Id ?? State.Location, position.X, position.Y, position.Z, yaw);
    }

    /// <summary>A light's colour as a vertex light's shade.</summary>
    private static Vector3 Shade(Vector4 colour) => new(colour.X, colour.Y, colour.Z);

    /// <summary>A light's colour as the stage's colour tints it.</summary>
    private Vector4 Tint(Vector4 colour) => new(colour.X * _stageColour.X, colour.Y * _stageColour.Y, colour.Z * _stageColour.Z, colour.W);

    /// <summary>
    /// The actors the stage script placed: the model it names, and the script's own object that holds where it stands.
    /// </summary>
    private void PlaceActor(NativeCall call)
    {
        int id = call.Ints[0];
        string? model = _catalog?.Model(id);
        if (model == null)
        {
            _missing.Add(id);
            return;
        }
        if (call.References[0] is not { } peer) return;
        var actor = new FieldActor
        {
            Model = model,
            Serial = _cast.Count + 1,
            Enemy = peer is ScriptObject scriptPeer && scriptPeer.Class.Is("xeno/Enepc"),
        };
        // The second number names the buffer of the place's list that holds the actor's motions (ACT_loadMotion).
        if (call.Ints.Length > 1 && Place?.Motions.TryGetValue(call.Ints[1], out var pack) == true) actor.MotionPack = pack;
        _cast[peer] = actor;
        _loaded.Add((peer, actor));
    }

    /// <summary>
    /// An object the player can break: the retail makes it when the script asks for its peer, and draws it with the
    /// model its own number names. The number of the call the script gives it is in its arguments.
    /// </summary>
    /// <param name="call">The script's call for the peer.</param>
    private void PlaceBreakable(NativeCall call)
    {
        if (call.References[0] is not ScriptObject peer) return;
        if (!peer.Class.Is("xeno/Uwamono")) return;
        int id = SceneScript.Field(peer, "id") is int number ? number : 0;
        // The retail's own objects name models the disc holds no model of: the trigger it keeps for itself, the doors
        // and the crane. Small ids (< 0x5000) are script-local object/trigger ids, not model ids (which collide with
        // char/pc/* in models.json); only object-range ids (>= 0x5000, obj/*) carry a drawn map-object model.
        // Unit_CreateUwamono loads no model of its own for the item boxes and their contents (0x7000 to 0x7013): the
        // box routine draws those (place 260's gold bag, 0x700b, stays unseen in its closed box).
        // An object numbered below 0x1000 is the map's own unit for that part: a second object of the same number finds
        // the unit the first one did (Unit_CreateUwamono searches the map's units for it), so both are one object.
        if (id is > 0 and < MapUnitLimit && _loaded.FirstOrDefault(held => held.Actor.Breakable && held.Actor.ModelId == id).Actor is { } shared)
        {
            _cast[peer] = shared;
            return;
        }
        string? model = id >= 0x5000 && id is not (>= 0x7000 and <= 0x7013) ? _catalog?.Model(id) : null;
        var actor = new FieldActor { Model = model ?? "", ModelId = id, Serial = _cast.Count + 1, Breakable = true };
        _cast[peer] = actor;
        _loaded.Add((peer, actor));
    }

    /// <summary>
    /// The actors the stage script loaded, where they stand: the script writes an actor's position into its own
    /// fields, and it may write them after it has loaded the model, so they are read when the script has finished.
    /// </summary>
    private void PlaceActors(SceneScript scene)
    {
        foreach (var (peer, actor) in _loaded)
        {
            var position = new Vector3(SceneScript.Number(peer, "px"), SceneScript.Number(peer, "py"), SceneScript.Number(peer, "pz"));
            var turn = new Vector3(SceneScript.Number(peer, "rx"), SceneScript.Number(peer, "ry"), SceneScript.Number(peer, "rz"));
            // An object numbered below 0x1000 is one of the map's own units (Unit_CreateUwamono finds the unit the map
            // made for that part, 0x47ad20), and stands where its part of the map does.
            actor.Position = position;
            actor.Turn = turn;
            // The retail's trap set-up hides a trap of model 0x7000 or 0x7012 and makes it one the shot cannot aim at (the
            // word at 0x44 cleared); 0x7012, the retail's own point (place 230's teiten, which carry a tune), loses its
            // shape too.
            if (actor.Breakable && actor.GetArgument(PartsSlot, 2) == TrapParts && actor.ModelId is 0x7000 or TriggerModel)
            {
                actor.Visible = false;
                actor.SetArgument(ShootableSlot, 4, 0);
                if (actor.ModelId == TriggerModel) actor.SetArgument(ShapeSlot, 1, 0);
            }
            else if (actor.Breakable && actor.GetArgument(PartsSlot, 2) == TrapParts && actor.ModelId is not (>= 0x7014 and <= 0x7032)) SetUpTrap(actor);
            else if (actor.Breakable && actor.GetArgument(PartsSlot, 2) == CrateParts) SetUpCrate(actor);
            if (actor.Model.Length == 0 && UwamonoModel(actor) is { Length: > 0 } drawn) actor.Model = drawn;
            // An object the disc holds no model of is there, but there is nothing of it to draw.
            if (actor.Model.Length == 0) continue;
            _actors.Add(new Actor(actor.Model, position, DegToRad(turn.Y)));
        }
        // A crate or trap whose byte at 5 names another object hides it until it breaks (SetHideObject, from
        // InitMapKoware and InitMapTrap): the hidden object is put out of sight, its effects and, for a crate, its part of
        // the map with it. Place 260's red crate hides the item box this way.
        foreach (var (_, container) in _loaded)
        {
            if (!container.Breakable || container.GetArgument(PartsSlot, 2) is not (CrateParts or TrapParts)) continue;
            if ((sbyte)container.GetArgument(HiddenSlot, 1) is not (>= 0 and var serial)) continue;
            foreach (var (_, hidden) in _loaded)
            {
                if (hidden.Serial != serial || ReferenceEquals(hidden, container)) continue;
                hidden.HiddenIn = container;
                hidden.Visible = false;
                if (hidden.GetArgument(PartsSlot, 2) == CrateParts && hidden.ModelId is > 0 and < MapUnitLimit && _mapPartPlaces.ContainsKey(hidden.ModelId))
                    SetStageVisible(hidden.ModelId, false);
            }
        }
    }

    /// <summary>The byte of a crate or trap naming the object it hides until it breaks.</summary>
    private const int HiddenSlot = 5;

    /// <summary>
    /// The actor a native addresses, as the script's own object holds it: the state the script gives the actor.
    /// </summary>
    /// <param name="call">The native's call.</param>
    private FieldActor? ActorOf(NativeCall call) => ActorOf(call.This);

    /// <summary>
    /// The actor a native addresses by the script's own object, which the native names as its argument.
    /// </summary>
    /// <param name="peer">The script's own object for the actor.</param>
    private FieldActor? ActorOf(object? peer) => peer is { } held && _cast.TryGetValue(held, out var actor) ? actor
        : peer is { } player && ReferenceEquals(player, _playerPeer) ? PlayerCharacter : null;

    /// <summary>
    /// Puts the actor where the script's own fields say it stands, as the retail's own setter does.
    /// </summary>
    /// <param name="peer">The script's own object for the actor.</param>
    private void Translate(object? peer)
    {
        if (ActorOf(peer) is not { } actor) return;
        actor.Position = new Vector3(SceneScript.Number(peer, "px"), SceneScript.Number(peer, "py"), SceneScript.Number(peer, "pz"));
    }

    /// <summary>
    /// Turns the actor as the script's own fields say, as the retail's own setter does.
    /// </summary>
    /// <param name="peer">The script's own object for the actor.</param>
    private void Turn(object? peer)
    {
        if (ActorOf(peer) is not { } actor) return;
        actor.Turn = new Vector3(SceneScript.Number(peer, "rx"), SceneScript.Number(peer, "ry"), SceneScript.Number(peer, "rz"));
    }

    /// <summary>
    /// Reads the actor's turn back into the script's own fields, as the retail's own getter does.
    /// </summary>
    /// <param name="scene">The script the actor belongs to.</param>
    /// <param name="peer">The script's own object for the actor.</param>
    private void ReadRotate(SceneScript scene, object? peer)
    {
        if (ActorOf(peer) is not { } actor) return;
        scene.SetFloat(peer, "rx", actor.Turn.X);
        scene.SetFloat(peer, "ry", actor.Turn.Y);
        scene.SetFloat(peer, "rz", actor.Turn.Z);
    }

    /// <summary>
    /// Reads where the actor stands back into the script's own fields, as the retail's own getter does.
    /// </summary>
    /// <param name="scene">The script the actor belongs to.</param>
    /// <param name="peer">The script's own object for the actor.</param>
    private void ReadTranslate(SceneScript scene, object? peer)
    {
        if (ActorOf(peer) is not { } actor) return;
        scene.SetFloat(peer, "px", actor.Position.X);
        scene.SetFloat(peer, "py", actor.Position.Y);
        scene.SetFloat(peer, "pz", actor.Position.Z);
    }

    /// <summary>
    /// Shows or hides the actor, as the retail's own setter does.
    /// </summary>
    /// <param name="peer">The script's own object for the actor.</param>
    /// <param name="visible">Whether the actor is seen.</param>
    private void SetVisible(object? peer, bool visible)
    {
        if (ActorOf(peer) is { } actor) actor.Visible = visible;
    }

    private void SetGroupVisible(object? peer, int group, bool visible)
    {
        if (ActorOf(peer) is not { } actor) return;
        if (group < 0) { actor.Visible = visible; return; }
        if (visible) actor.HiddenGroups.Remove(group);
        else actor.HiddenGroups.Add(group);
        ApplyActorGroups(actor);
    }

    private void ApplyActorGroups(FieldActor actor)
    {
        if (_portableField == null) return;
        if (!_actorNodes.TryGetValue(actor, out var nodeId) || !_actorGroups.TryGetValue(nodeId, out var groups)) return;
        // A box whose lid is drawn apart shows its lid on the lid's object and the rest on its own.
        string? lidId = _lids.FirstOrDefault(lid => lid.Box == actor).LidId;
        foreach (var (group, surfaces) in groups)
        {
            bool visible = !actor.HiddenGroups.Contains(group);
            foreach (int surface in surfaces)
            {
                _portableField.SetActorSurfaceVisible(nodeId, surface, visible && (lidId == null || group != LidGroup));
                if (lidId != null) _portableField.SetActorSurfaceVisible(lidId, surface, visible && group == LidGroup);
            }
        }
    }

    private void FacePoint(object? peer, Vector3 point)
    {
        if (ActorOf(peer) is not { } actor) return;
        var dir = point - WorldPosition(actor);
        if (dir.X * dir.X + dir.Z * dir.Z < 1e-6f) return;
        actor.Turn = new Vector3(actor.Turn.X, RadToDeg(MathF.Atan2(dir.X, dir.Z)), actor.Turn.Z);
    }

    private void FaceTarget(object? peer, object? targetPeer, Vector3 offset)
    {
        if (ActorOf(targetPeer) is { } target) FacePoint(peer, WorldPosition(target) + offset);
    }

    private void FollowTarget(object? peer, object? targetPeer, Vector3 offset)
    {
        if (ActorOf(peer) is not { } actor || ActorOf(targetPeer) is not { } target) return;
        actor.Position = WorldPosition(target) + offset;
    }

    private void SetCameraHokan(int camera, float move, float angle)
    {
        if (camera < 0) for (int i = 0; i < 33; i++) _cameraHokan[i] = (move, angle);
        else _cameraHokan[camera] = (move, angle);
    }

    private void SetCameraLock(int camera, int mask, Vector3 point)
    {
        if (camera < 0) for (int i = 0; i < 33; i++) _cameraLock[i] = (mask, point);
        else _cameraLock[camera] = (mask, point);
    }

    private void SetCameraPedestalHokan(int camera, bool on)
    {
        if (camera < 0) for (int i = 0; i < 33; i++) _cameraPedestalHokan[i] = on;
        else _cameraPedestalHokan[camera] = on;
    }

    private void PlayVoiceStream(int id, int rate)
    {
        if (_catalog == null) return;
        _audio ??= _audioProvider?.Invoke();
        if (_audio == null) return;
        _catalog.PlayVoice(_audio, "voice", id, rate > 0 ? rate : 48000);
    }

    public void StopAudio()
    {
        _audio?.StopAll();
        _music?.Dispose();
        _music = null;
    }

    /// <summary>
    /// Sets the render level the actor is drawn with, as the retail keeps it in the actor it draws.
    /// </summary>
    /// <param name="peer">The script's own object for the actor.</param>
    /// <param name="level">The retail's own word of shading flags.</param>
    private void Level(object? peer, int level)
    {
        if (ActorOf(peer) is { } actor) actor.RenderLevel = level;
    }

    private void SetEffectRender(bool on)
    {
        _effectsDrawn = on;
        if (!on && _portableField != null)
            foreach (var effect in _effects.Values) _portableField.ClearEffectBillboards(effect.GroupId);
    }

    private void RotateAxis(object? peer, int axis, float degrees, bool relative)
    {
        if (ActorOf(peer) is not { } actor) return;
        var turn = actor.Turn;
        turn[axis] = relative ? turn[axis] + degrees : degrees;
        actor.Turn = turn;
    }

    private void ScaleAxis(object? peer, int axis, float value, bool relative)
    {
        if (ActorOf(peer) is not { } actor) return;
        var scale = actor.Scale;
        scale[axis] = relative ? scale[axis] + value : value;
        actor.Scale = scale;
    }

    /// <summary>
    /// Writes a word of the argument the character and its peer share, as the retail's own setter does.
    /// </summary>
    /// <param name="peer">The script's own object for the actor.</param>
    /// <param name="offset">The byte offset of the field the word belongs to.</param>
    /// <param name="value">The word to write.</param>
    /// <param name="width">The width of the field: two for a halfword and four for a word.</param>
    private void SetArgument(object? peer, int offset, int value, int width)
    {
        if (ActorOf(peer) is { } actor) actor.SetArgument(offset, value, width);
    }

    /// <summary>
    /// Reads a word of the argument the character and its peer share, as the retail's own getter does.
    /// </summary>
    /// <param name="peer">The script's own object for the actor.</param>
    /// <param name="offset">The byte offset of the field the word belongs to.</param>
    /// <param name="width">The width of the field: two for a halfword and four for a word.</param>
    private int GetArgument(object? peer, int offset, int width) => ActorOf(peer)?.GetArgument(offset, width) ?? 0;

    /// <summary>
    /// Copies a word of the argument the character and its peer share from one of them to the other, as the retail's
    /// own setter does when it is given the other one.
    /// </summary>
    /// <param name="peer">The script's own object for the actor.</param>
    /// <param name="other">The script's own object for the other one.</param>
    /// <param name="offset">The byte offset of the field the word belongs to.</param>
    /// <param name="width">The width of the field: two for a halfword and four for a word.</param>
    private void CopyArgument(object? peer, object? other, int offset, int width)
    {
        if (ActorOf(peer) is not { } actor) return;
        actor.SetArgument(offset, ActorOf(other)?.GetArgument(offset, width) ?? 0, width);
    }

    /// <summary>
    /// Writes the five words of the retail's own wider argument, which the scripts give a unit at once.
    /// </summary>
    /// <param name="peer">The script's own object for the actor.</param>
    /// <param name="words">The five words the script gives.</param>
    private void SetArguments(object? peer, int[] words)
    {
        if (ActorOf(peer) is not { } actor) return;
        for (int word = 0; word < words.Length; word++) actor.SetArgument(56 + word * 4, words[word], 4);
    }

    /// <summary>
    /// Gives the actor a signal, as the retail's own setter does.
    /// </summary>
    /// <param name="peer">The script's own object for the actor.</param>
    /// <param name="signal">The signal the actor holds.</param>
    private void GiveSignal(object? peer, int signal)
    {
        if (ActorOf(peer) is { } actor) actor.Signal = signal;
    }

    /// <summary>
    /// Plays a motion on the actor, as the retail's own setter does.
    /// </summary>
    /// <param name="peer">The script's own object for the actor.</param>
    /// <param name="motion">The number of the motion; less than none stops the actor.</param>
    /// <param name="loops">Whether the motion loops.</param>
    private void Motion(object? peer, int motion, bool loops, int start = -1, int end = -1, float speed = 1f)
    {
        if (ActorOf(peer) is not { } actor) return;
        actor.Motion = motion;
        actor.Loops = loops;
        PlayActorMotion(actor, start, end, speed);
    }

    /// <summary>
    /// Makes the actor as big as the script makes it, as the retail's own setter does.
    /// </summary>
    /// <param name="peer">The script's own object for the actor.</param>
    /// <param name="x">The width of the actor.</param>
    /// <param name="y">The height of the actor.</param>
    /// <param name="z">The depth of the actor.</param>
    private void SetScale(object? peer, float x, float y, float z)
    {
        if (ActorOf(peer) is { } actor) actor.Scale = new Vector3(x, y, z);
    }

    /// <summary>
    /// The effect a native addresses, as the script's own object holds it. The script makes its effects with the
    /// retail's own constructor, so the state of an effect is made when the script first names it.
    /// </summary>
    /// <param name="call">The native's call.</param>
    private Effect? EffectOf(NativeCall call)
    {
        if (call.This is not ScriptObject peer) return null;
        if (!_effects.TryGetValue(peer, out var effect))
        {
            int id = SceneScript.Field(peer, "id") is int value ? value : 0;
            _effects[peer] = effect = new Effect
            {
                Id = id,
                GroupId = $"field_effect_{id}_{_effectCounter++}",
                Sim = new EffectSimulation { Definition = _catalog?.Effect(id) },
            };
            // The retail makes the effect's own peer with the place the script gives it: the effect stands where the
            // script's object says, and is turned by the turn about the way up that object holds.
            effect.Translate = new Vector3(
                SceneScript.Number(peer, "px"), SceneScript.Number(peer, "py"), SceneScript.Number(peer, "pz"));
            effect.Rotate = new Vector3(0, SceneScript.Number(peer, "ry"), 0);
        }
        return effect;
    }

    /// <summary>
    /// Moves the actor, as the retail's own setter does: the actor walks the number of steps the script gives it,
    /// and it turns as it walks.
    /// </summary>
    /// <param name="peer">The script's own object for the actor.</param>
    /// <param name="steps">How many steps the actor walks.</param>
    /// <param name="speed">How fast it walks them.</param>
    /// <param name="turn">How far it turns as it walks.</param>
    /// <param name="relative">Whether the turn is measured from the way it stands.</param>
    private void Move(object? peer, int steps, float speed, float turn, bool relative)
    {
        if (ActorOf(peer) is not { } actor || steps == 0) return;
        float angle = DegToRad(actor.Turn.Y + (relative ? turn : 0));
        var step = new Vector3(MathF.Sin(angle), 0, MathF.Cos(angle)) * (steps * speed);
        actor.Position += step;
        actor.Turn = new Vector3(actor.Turn.X, actor.Turn.Y + (relative ? 0 : turn), actor.Turn.Z);
    }

    /// <summary>
    /// Starts the actor by one of the retail's own paths: it stands as it is, its own algorithm names the routine it
    /// follows, or it plays a motion pack. The third and the fourth paths start nothing at all.
    /// </summary>
    /// <param name="peer">The script's own object for the actor.</param>
    /// <param name="path">The path the script starts the actor by.</param>
    private void Start(object? peer, int path)
    {
        if (ActorOf(peer) is not { } actor) return;
        actor.Started = path switch
        {
            0 or 1 or 2 or 5 => path,
            _ => -1,
        };
    }

    /// <summary>
    /// The retail's own vector of four numbers, which its getters give the scripts.
    /// </summary>
    /// <param name="scene">The script the vector belongs to.</param>
    /// <param name="value">The three numbers the vector holds, the fourth being as it is.</param>
    private static ScriptObject Vector4f(SceneScript scene, Vector3 value)
    {
        var vector = scene.Create(scene.Class("xeno/util/Vector4f", floats: 4));
        vector.Floats[0] = value.X;
        vector.Floats[1] = value.Y;
        vector.Floats[2] = value.Z;
        vector.Floats[3] = 1f;
        return vector;
    }

    /// <summary>
    /// Sets a point of a spline, as the retail's own setter does: the points are the corners the actor walks along.
    /// </summary>
    /// <param name="call">The native's call.</param>
    private static void SetVertex(NativeCall call)
    {
        if (call.This is not FieldSpline spline) return;
        // The script gives the whole of its spline at once: an array of (time, x, y, z) records and three numbers
        // after it; the spline runs to its last record, read as a camera's move is.
        if (call.References[0] is not float[] points || points.Length < 4) return;
        spline.Points = (float[])points.Clone();

    }

    private void StartFade(bool fadeOut, int frames, float r, float g, float b)
    {
        _fadeColour = new Vector4(Math.Clamp(r, 0f, 1f), Math.Clamp(g, 0f, 1f), Math.Clamp(b, 0f, 1f), 1f);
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
        _fadeAlpha = Lerp(_fadeFrom, _fadeTo, (float)_fadeElapsed / _fadeDuration);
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

    private void StartSpline(object? peer, SplineTarget target, object? splineObj, int frames, bool loop)
    {
        // The number after the spline is its kind (16 a move, 56 a turn, 7 a scale on the disc), not its length.
        if (ActorOf(peer) is not { } actor || splineObj is not FieldSpline spline || spline.Points.Length < 4) return;
        _splines.RemoveAll(track => ReferenceEquals(track.Actor, actor) && track.Target == target);
        _splines.Add(new ActorSpline(actor, target, spline, loop));
    }

    private void AdvanceSplines()
    {
        for (int i = _splines.Count - 1; i >= 0; i--)
        {
            var track = _splines[i];
            track.Elapsed++;
            Vector3 value = new SceneStageState.CameraMove(track.Spline.Points, 0).At(track.Elapsed);
            switch (track.Target)
            {
                case SplineTarget.Position: track.Actor.Position = value; break;
                case SplineTarget.Rotation: track.Actor.Turn = value; break;
                case SplineTarget.Scale: track.Actor.Scale = value; break;
            }
            if (track.Elapsed >= track.Spline.Last)
            {
                if (track.Loop) track.Elapsed = 0;
                else _splines.RemoveAt(i);
            }
        }
    }

    private static SceneStageState.CameraMove? FieldCameraSpline(float[]? points, long start) =>
        points == null || points.Length < 4 ? null : new SceneStageState.CameraMove(points, start);

    private void AdvanceScriptedCamera()
    {
        if (!_scriptedCamera || Script is not { } script) return;
        if (_cameraTransMove != null) _cameraPlace = _cameraTransMove.At(script.Tick);
        if (_cameraRotateMove != null) _cameraTurn = _cameraRotateMove.At(script.Tick);
        if (_cameraViewMove != null) _cameraView = _cameraViewMove.At(script.Tick);
        if (_cameraFovMove != null) _cameraFov = _cameraFovMove.At(script.Tick).X;
        ApplyScriptedCamera();
    }

    private void ApplyScriptedCamera()
    {
        if (_portableField == null) return;
        if (_cameraViewMove != null && Vector3.DistanceSquared(_cameraView, _cameraPlace) > 1e-8f)
            _portableField.SetCameraTransform(_cameraPlace, _cameraView, Vector3.UnitY);
        else
        {
            var b = BuildEulerYxzBasis(
                DegToRad(_cameraTurn.X),
                DegToRad(_cameraTurn.Y),
                DegToRad(-(_cameraTurn.Z + _cameraRoll)));
            _portableField.SetCameraTransform(_cameraPlace, _cameraPlace - b.Z, b.Y);
        }
        _portableField.SetCameraPerspective(_shownField = Math.Clamp(_cameraFov, 1f, 179f), _shownNear = _cameraNear, _cameraFar);
    }


    /// <summary>Places an actor at one of the map's points, as the stage script asks.</summary>
    private void PlaceAt(SceneScript scene, NativeCall call)
    {
        if (call.This is not ScriptObject manager) return;
        int group = manager.Ints[0], number = call.Ints[0];
        if (group < 0 || group >= _points.Length) return;
        var points = _points[group];
        if (number < 0 || number >= points.Length) return;
        var point = points[number];
        var actor = call.References[0];
        // The retail's layout writes the point into the actor's own fields, so that is where the actor stands.
        scene.SetFloat(actor, "px", point.Position.X);
        scene.SetFloat(actor, "py", point.Position.Y);
        scene.SetFloat(actor, "pz", point.Position.Z);
        scene.SetFloat(actor, "ry", RadToDeg(point.Yaw));
        if (actor != scene.Player) return;
        PlayerPosition = point;
        // The player stands where the script puts it, as soon as the script says so.
        if (_playerId < 0 || _portableField == null || !_portableField.HasActor(_playerId.ToString())) return;
        string key = _playerId.ToString();
        _portableField.SetActorBasisTransform(key, point.Position, _portableField.ActorWorldMatrix(key));
    }

    private void SetActorPose(string actor, Vector3 position, Vector3 anglesDeg, Vector3 size)
    {
        var b = BuildScaleEulerZyxBasis(size, anglesDeg);
        var m = new Matrix4x4(
            b.X.X, b.X.Y, b.X.Z, 0f,
            b.Y.X, b.Y.Y, b.Y.Z, 0f,
            b.Z.X, b.Z.Y, b.Z.Z, 0f,
            0f, 0f, 0f, 1f);
        _portableField!.SetActorBasisTransform(actor, position, m);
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
        return new(rot.X * size.X, rot.Y * size.Y, rot.Z * size.Z);
    }

    private static RetailJoint.JointBasis BuildEulerYxzBasis(float rx, float ry, float rz)
        => RetailJoint.JointBasis.RotationY(ry)
         * RetailJoint.JointBasis.RotationX(rx)
         * RotationZ(rz);

    private static Vector3 QuaternionToEulerYxz(Quaternion q)
    {
        var m = Matrix4x4.CreateFromQuaternion(q);
        float m21 = Math.Clamp(-m.M32, -1f, 1f);
        float rx = MathF.Asin(m21);
        float ry, rz;
        if (MathF.Abs(m21) < 0.99999f)
        {
            ry = MathF.Atan2(m.M31, m.M33);
            rz = MathF.Atan2(m.M12, m.M22);
        }
        else
        {
            ry = MathF.Atan2(-m.M13, m.M11);
            rz = 0f;
        }
        return new Vector3(rx, ry, rz);
    }

    private static Rgba32 ToRgba32(Vector4 c) => new(
        ToSrgbByte(c.X),
        ToSrgbByte(c.Y),
        ToSrgbByte(c.Z),
        (byte)Math.Clamp(c.W * 255f, 0f, 255f));

    private static byte ToSrgbByte(float v) =>
        (byte)Math.Clamp(MathF.Pow(Math.Clamp(v, 0f, 1f), 1f / 2.2f) * 255f, 0f, 255f);

    private static float DegToRad(float degrees) => degrees * (MathF.PI / 180f);
    private static float RadToDeg(float radians) => radians * (180f / MathF.PI);
    private static float Lerp(float a, float b, float t) => a + (b - a) * t;
}
