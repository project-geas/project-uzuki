// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Wol.Engine.Host;
using Wol.Engine.Imaging;
using Wol.Engine.Install;
using Wol.Engine.Media;
using Wol.Games.Saga.Installation;

namespace Wol.Games.Saga.Runtime;

/// <summary>
/// 100% Godot-free application entry point for Project Saga (Xenosaga Episode I).
/// Discovered by any backend implementing <see cref="IGameHost"/> via <see cref="WolGameAppAttribute"/>.
/// </summary>
public sealed class SagaApp : IGameApp, IGameSessionHost
{
    public static readonly GameAppDescriptor AppDescriptor = new(
        Title: "Xenosaga Episode I",
        LegacyAppDataName: "Saga",
        DefaultInstallSubdir: "xenosaga",
        InstallPrompt: "This game runs only from your own copy of Xenosaga Episode I (US, SLUS-20469).\n"
            + "Choose your disc image (ISO). Its files are checked against the retail disc, "
            + "and the game's content is converted from it on this computer. Nothing from the disc is included with this game.",
        FileFilter: SagaAppDefaults.FileFilter,
        FileDialogTitle: "Choose your Xenosaga Episode I disc",
        SettingsOriginalFrameRate: SagaAppDefaults.OriginalFrameRate,
        SettingsFooterNote: SagaAppDefaults.SettingsFooterNote,
        ControlActions: SagaAppDefaults.ControlActions,
        ControlLabels: SagaAppDefaults.ControlLabels,
        RequiredNativeClass: "NativePs2IopAudioSandbox",
        VirtualWidth: SagaAppDefaults.VirtualWidth,
        VirtualHeight: SagaAppDefaults.VirtualHeight,
        // Scenes are drawn in the 4:3 screen's shape: the retail's camera projects for the 512-by-448 frame shown at 4:3
        // (SCE01002's Allen stood 7/6 too wide in a picture of the frame's own shape).
        StageSquarePixels: true);

    private readonly RetailCatalog _catalog = new();
    private readonly Dictionary<string, RasterImage> _rasterCache = new(StringComparer.Ordinal);
    private readonly List<Sprite2DCommand> _drawScratch = new(264);

    private IGameHost _host = null!;
    private SceneStageState _stage = null!;
    private FieldMapState _field = null!;
    private GameSession _session = null!;
    private PortableStageMount? _sceneMount;
    private PortableStageMount? _fieldMount;
    private RasterImage? _titleBackground;
    private RasterImage? _titleWords;
    private RasterImage? _titleParticle;
    private bool _disposed;

    public GameAppDescriptor Descriptor => AppDescriptor;
    public GameSession Session => _session;
    public SceneStageState Stage => _stage;
    public FieldMapState Field => _field;
    public RetailCatalog Catalog => _catalog;
    public RasterImage? TitleWordsImage => _titleWords;
    public double MoviePosition => _session.HasMovie ? _session.MovieClock : _host.VideoPosition;

    public bool IsInstalled(string installRoot, string cliDiscPath, out string failure)
    {
        using var probe = new RetailCatalog();
        bool ok = probe.Load(installRoot, cliDiscPath);
        failure = probe.Failure;
        return ok;
    }

    public string InstallFromDisc(string installRoot, string discPath, IInstallHost host, Action<string> progress)
    {
        try
        {
            var installation = new RetailInstallation(installRoot, host);
            var manifest = installation.Install(discPath, progress);
            installation.RemoveStaleGenerations((string)manifest["content_dir"]!);
            return "";
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return error.Message;
        }
    }

    public void Start(IGameHost host, string installRoot, string cliDiscPath)
    {
        _host = host;
        if (!_catalog.Load(installRoot, cliDiscPath))
            throw new InvalidOperationException(_catalog.Failure);

        _titleBackground = LoadRasterImage("title_background");
        _titleWords = LoadRasterImage("title_words");
        _titleParticle = LoadRasterImage("title_particle");
        var systemFontAtlas = LoadRasterImage("system_font");
        _host.SetPauseImage(LoadRasterImage("pause_picture"));

        _stage = new SceneStageState();
        _field = new FieldMapState();
        _session = new GameSession(
            this,
            _catalog,
            systemFontAtlas,
            _host.Audio,
            _host.SubtitleOverlay,
            _stage,
            _field,
            _host.CreateUIOverlay("FieldMenu", 12),
            _host.CreateUIOverlay("Battle", 11),
            _host.CreateUIOverlay("Poker", 13),
            _host.CreateUIOverlay("Xenocard", 13),
            _host.CreateUIOverlay("AgwsArena", 13),
            _host.CreateUIOverlay("Slots", 13));

        _host.VideoFinished += _session.OnLogoFinished;
        _session.Start();
    }

    public void Process(double delta)
    {
        _session.Process(delta);
        _stage.StepEffects();
        _field.Process(delta, _session.Stage == GameStage.Field);
    }

    public void PhysicsProcess(double delta)
    {
        _session.StepPhysics();
        _field.HeldPad = (_host.IsActionPressed("ps_up") ? FieldMapState.PadUp : 0) | (_host.IsActionPressed("ps_down") ? FieldMapState.PadDown : 0)
            | (_host.IsActionPressed("ps_left") ? FieldMapState.PadLeft : 0) | (_host.IsActionPressed("ps_right") ? FieldMapState.PadRight : 0);
        _session.Battle.BoostHeld = _host.IsActionPressed("ps_r1") || _host.IsActionPressed("ps_r2");
        _field.PhysicsProcess(delta, _session.Stage == GameStage.Field);
    }

    public bool HandleInputAction(string action)
    {
        _session.Battle.BoostHeld = _host.IsActionPressed("ps_r1") || _host.IsActionPressed("ps_r2");
        var mapped = action switch
        {
            "ps_start" => GameAction.Start,
            "ps_circle" => GameAction.Circle,
            "ps_cross" => GameAction.Cross,
            "ps_triangle" => GameAction.Triangle,
            "ps_square" => GameAction.Square,
            "ps_up" => GameAction.Up,
            "ps_down" => GameAction.Down,
            "ps_left" => GameAction.Left,
            "ps_right" => GameAction.Right,
            "ps_l1" => GameAction.L1,
            "ps_r1" => GameAction.R1,
            _ => GameAction.None,
        };
        if (mapped != GameAction.None && _session.HandleAction(mapped)) return true;
        if (_session.Stage == GameStage.Field)
        {
            int fieldKey = action switch
            {
                "ps_circle" => FieldWindow.ConfirmKey,
                "ps_cross" => FieldMapState.KeyCancel,
                "ps_square" => FieldMapState.KeyShoot,
                "ps_up" => FieldMapState.KeyUp,
                "ps_down" => FieldMapState.KeyDown,
                "ps_left" => FieldMapState.KeyLeft,
                "ps_right" => FieldMapState.KeyRight,
                "ps_l1" => FieldMapState.KeyL1,
                "ps_r1" => FieldMapState.KeyR1,
                _ => 0,
            };
            if (fieldKey != 0 && _field.HandleKey(fieldKey)) return true;
        }
        return false;
    }

    public bool HandleRawKey(int key) => _session.Stage == GameStage.Field && _field.HandleKey(key);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_host != null && _session != null) _host.VideoFinished -= _session.OnLogoFinished;
        _session?.Dispose();
        _field?.StopAudio();
        _rasterCache.Clear();
        _catalog.Dispose();
    }

    // IGameSessionHost implementation (zero Godot!)
    string IGameSessionHost.SaveRoot => _host.InstallRoot;
    bool IGameSessionHost.SettingsOpen => _host.SettingsOpen;
    RasterImage? IGameSessionHost.CaptureView() => _host.CaptureViewport();
    void IGameSessionHost.OpenSettings() => _host.OpenSettings();
    void IGameSessionHost.SetNoticeText(string text) => _host.SetNoticeText(text);
    void IGameSessionHost.SetPauseVisible(bool visible) => _host.SetPauseVisible(visible);
    void IGameSessionHost.ShowMovieFrame(MoviePicture frame) => _host.ShowMovieFrame(frame);
    void IGameSessionHost.ClearMoviePicture() => _host.ClearMoviePicture();

    void IGameSessionHost.ApplyStageView(GameStage stage) => _host.SetStageLayout(
        showVideo: stage is GameStage.Publisher or GameStage.Developer && !_catalog.HasIpuLogo((int)stage),
        show2DScreen: stage == GameStage.Title,
        showNotice: stage is GameStage.NewGame or GameStage.Continue,
        showFrame: stage != GameStage.Field,
        showField: stage == GameStage.Field,
        showScenePicture: stage == GameStage.Scene);

    void IGameSessionHost.PlayLogo(int index) =>
        _host.PlayVideoFile(_catalog.Asset(index == 0 ? "logo_publisher" : "logo_developer"));

    void IGameSessionHost.StopLogo() => _host.StopVideo();

    void IGameSessionHost.RedrawTitle()
    {
        _drawScratch.Clear();
        _drawScratch.Add(new Sprite2DCommand("title_background", _titleBackground, Vector2.Zero, new Vector2(512, 448)));
        var positions = _session.Attract.DrawnPositions;
        var sizes = _session.Attract.Sizes;
        var alphas = _session.Attract.Alphas;
        for (int i = 0; i < TitleAttractState.ParticleCount; i++)
        {
            float size = sizes[i] / 16f;
            _drawScratch.Add(new Sprite2DCommand(
                "title_particle",
                i == 0 ? _titleParticle : null,
                positions[i],
                new Vector2(size, size),
                null,
                null,
                alphas[i] / 128f,
                Additive: true));
        }
        for (int item = 0; item < TitleAttractState.ItemCount; item++)
        {
            bool selected = item == _session.Selected;
            var dstPos = selected ? new Vector2(166, 288 + 18 * item) : new Vector2(186, 291 + 18 * item);
            var dstSize = selected ? new Vector2(180, 18) : new Vector2(140, 12);
            var srcPos = new Vector2(0, TitleConversion.WordRow * item);
            var srcSize = new Vector2(TitleConversion.WordsWidth, TitleConversion.WordRow);
            _drawScratch.Add(new Sprite2DCommand(
                "title_words",
                item == 0 ? _titleWords : null,
                dstPos,
                dstSize,
                srcPos,
                srcSize));
        }
        _host.Set2DFrame(_drawScratch, _session.Fade / 128f);
    }

    void IGameSessionHost.ShowSceneStage(FieldPlace? place)
    {
        _sceneMount = _host.CreateStageMount("Scene", inSubViewport: true);
        _stage.Show(_catalog, place, _sceneMount.Field, _sceneMount.EffectsOverlay, LoadRasterImage);
    }

    void IGameSessionHost.ShowFieldPlace(int place, int entrance)
    {
        _fieldMount = _host.CreateStageMount("Field", inSubViewport: false);
        _field.Show(_catalog, place, entrance, _fieldMount.Field, _fieldMount.EffectsOverlay, LoadRasterImage, () => _host.Audio,
            () => _host.InstallHost.CreateAudioSandbox());
    }

    void IGameSessionHost.SetFieldControl(bool enabled)
    {
        if (_fieldMount != null) _fieldMount.Field.ControlEnabled = enabled;
    }

    private RasterImage LoadRasterImage(string name)
    {
        if (_rasterCache.TryGetValue(name, out var cached)) return cached;
        var decoded = _host.DecodePng(File.ReadAllBytes(_catalog.Asset(name)));
        _rasterCache[name] = decoded;
        return decoded;
    }
}
