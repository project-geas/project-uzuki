// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json;
using Wol.Engine.Display;
using Wol.Engine.Host;
using Wol.Engine.Imaging;
using Wol.Engine.Install;
using Wol.Engine.Media;
using Wol.Engine.UI;
using Wol.Engine.World;
using Wol.Games.Saga.Installation;
using Wol.Games.Saga.Runtime;
using Wol.Games.Saga3.Installation;

namespace Wol.Games.Saga3.Runtime;

/// <summary>
/// 100% Godot-free application entry point for Xenosaga Episode III.
/// Discovered by any backend implementing <see cref="IGameHost"/> via <see cref="WolGameAppAttribute"/>.
/// </summary>
public sealed class Saga3App : IGameApp, ISceneHost
{
    public enum Phase : byte { FadeIn, Menu, OpeningMovie, RunningScene }

    public static readonly string[] MenuItems = { "New Game", "Continue", "Extra", "Settings" };

    public static readonly GameAppDescriptor AppDescriptor = new(
        Title: "Xenosaga Episode III: Also sprach Zarathustra",
        LegacyAppDataName: "Saga3",
        DefaultInstallSubdir: "xenosaga3",
        InstallPrompt: "This game runs only from your own copies of Xenosaga Episode III (US, Disc 1: SLUS-21389 & Disc 2: SLUS-21417).\n"
            + "Place both disc ISOs in the same folder and choose either disc. Every file is verified against the retail digests "
            + "and converted on this computer. Nothing from the discs is included with this game.",
        FileFilter: SagaAppDefaults.FileFilter,
        FileDialogTitle: "Choose your Xenosaga Episode III disc",
        SettingsOriginalFrameRate: SagaAppDefaults.OriginalFrameRate,
        SettingsFooterNote: SagaAppDefaults.SettingsFooterNote,
        ControlActions: SagaAppDefaults.ControlActions,
        ControlLabels: SagaAppDefaults.ControlLabels,
        RequiredNativeClass: "",
        VirtualWidth: SagaAppDefaults.VirtualWidth,
        VirtualHeight: SagaAppDefaults.VirtualHeight);

    private readonly RetailCatalog _catalog = new();
    private readonly Dictionary<string, RasterImage> _rasterCache = new(StringComparer.Ordinal);
    private readonly List<Sprite2DCommand> _drawScratch = new(8);
    private readonly TitleAttractState _titleAttract = new();

    private IGameHost _host = null!;
    private IUIOverlay _menuOverlay = null!;
    private GameSession _session = null!;
    private FieldHost? _fieldHost;
    private SceneScript? _activeScript;
    private PortableStageMount? _fieldMount;
    private IMovie? _movie;
    private SubtitleScript? _movieSubtitles;
    private double _movieClock;
    private int _movieShown;
    private bool _movieOver;
    private float _fadeAlpha = 1f;
    private bool _disposed;

    public GameAppDescriptor Descriptor => AppDescriptor;
    public Phase CurrentPhase { get; private set; } = Phase.FadeIn;
    public int SelectedIndex { get; private set; }
    public bool SettingsVisible => _host?.SettingsOpen ?? false;
    public bool ExtraVisible => _session?.ExtraMenu.IsOpen ?? false;
    public SceneScript? ActiveScript => _activeScript;
    public GameSession Session => _session;
    public GameState State => _session.State;
    public RetailCatalog Catalog => _catalog;
    public string ActiveSubtitle { get; private set; } = "";
    public bool AnyOverlayActive => _session?.AnyOverlayActive ?? false;

    public bool IsInstalled(string installRoot, string cliDiscPath, out string failure)
    {
        using var probe = new RetailCatalog();
        bool ok = probe.Load(installRoot, string.IsNullOrWhiteSpace(cliDiscPath) ? null : cliDiscPath);
        failure = probe.Failure;
        return ok;
    }

    public string InstallFromDisc(string installRoot, string discPath, IInstallHost host, Action<string> progress)
    {
        try
        {
            var (disc1, disc2) = DualDiscLocator.Resolve(discPath, RetailDisc.OpenDisc1, RetailDisc.OpenDisc2, "Xenosaga Episode III");
            var installation = new RetailInstallation(installRoot, host);
            var manifest = installation.Install(disc1, disc2, progress);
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
        if (!_catalog.Load(installRoot, string.IsNullOrWhiteSpace(cliDiscPath) ? null : cliDiscPath))
            throw new InvalidOperationException(_catalog.Failure);

        _menuOverlay = _host.CreateUIOverlay("TitleMenu", 10);
        _menuOverlay.ActionPressed += OnTitleMenuAction;
        var uiOverlay = _host.CreateUIOverlay("GameOverlay", 12);
        _session = new GameSession(_catalog, uiOverlay, _host.Audio, _host.SubtitleOverlay);
        _fieldMount = _host.CreateStageMount("Field", inSubViewport: false);

        CurrentPhase = Phase.FadeIn;
        _fadeAlpha = 1f;
        SelectedIndex = 0;

        if (_catalog.HasAsset("title_bgm"))
            _catalog.PlayInstalledAudio(_host.Audio, "title_bgm", "title_bgm", volumeDb: -2f);

        ApplyView();
        RedrawTitle();
    }

    public void Process(double delta)
    {
        float dt = (float)delta;
        switch (CurrentPhase)
        {
            case Phase.FadeIn:
                _fadeAlpha = MathF.Max(0f, _fadeAlpha - dt * 1.5f);
                if (_fadeAlpha <= 0f)
                {
                    _fadeAlpha = 0f;
                    CurrentPhase = Phase.Menu;
                }
                _titleAttract.StepFrame();
                RedrawTitle();
                break;

            case Phase.Menu:
                _titleAttract.StepFrame();
                RedrawTitle();
                break;

            case Phase.OpeningMovie:
                StepMovie(delta);
                if (_movieSubtitles != null)
                {
                    ActiveSubtitle = _movieSubtitles.TextAt(_movieClock);
                    _host.SetNoticeText(ActiveSubtitle);
                }
                break;

            case Phase.RunningScene:
                if (_session.Cutscene.Active)
                {
                    _session.Cutscene.Advance(delta);
                    if (_session.Cutscene.ActiveSubtitle.Length > 0)
                    {
                        ActiveSubtitle = _session.Cutscene.ActiveSubtitle;
                        _host.SetNoticeText(ActiveSubtitle);
                    }
                }
                else if (!_session.AnyOverlayActive)
                {
                    _activeScript?.Advance();
                }
                break;
        }
    }

    public void PhysicsProcess(double delta) { }

    public bool HandleInputAction(string action)
    {
        if (SettingsVisible) return false;

        if (CurrentPhase == Phase.FadeIn)
        {
            if (action is "ps_start" or "ps_circle" or "ps_cross")
            {
                _fadeAlpha = 0f;
                CurrentPhase = Phase.Menu;
                RedrawTitle();
                return true;
            }
            return false;
        }

        if (CurrentPhase == Phase.Menu)
        {
            if (_session.AnyOverlayActive)
            {
                if (action == "ps_cross") { _session.ExtraMenu.Close(); return true; }
                return false;
            }

            switch (action)
            {
                case "ps_up": MoveSelection(-1); return true;
                case "ps_down": MoveSelection(1); return true;
                case "ps_start":
                case "ps_circle": ConfirmSelection(); return true;
            }
            return false;
        }

        if (CurrentPhase == Phase.OpeningMovie)
        {
            if (action is "ps_start" or "ps_circle" or "ps_cross")
            {
                SkipOpeningMovie();
                return true;
            }
            return false;
        }

        if (CurrentPhase == Phase.RunningScene)
        {
            if (_session.Battle.Active)
            {
                return action switch
                {
                    "ps_circle" => ExecuteBattle("attack"),
                    "ps_triangle" => ExecuteBattle("boost"),
                    "ps_square" => ExecuteBattle("special"),
                    "ps_cross" => ExecuteBattle("escape"),
                    _ => false,
                };
            }

            if (action == "ps_triangle")
            {
                if (_session.FieldMenu.IsOpen) _session.FieldMenu.Close();
                else if (!_session.AnyOverlayActive) _session.FieldMenu.Open(_session.State, Path.Combine(_host.InstallRoot, "saves"));
                return true;
            }

            if (action == "ps_cross" && _session.FieldMenu.IsOpen)
            {
                _session.FieldMenu.Close();
                return true;
            }
        }

        return false;
    }

    public bool HandleRawKey(int key) => false;

    private bool ExecuteBattle(string command)
    {
        _session.Battle.Execute(command);
        return true;
    }

    private void OnTitleMenuAction(string actionId)
    {
        if (CurrentPhase != Phase.Menu || SettingsVisible || _session.AnyOverlayActive) return;
        if (actionId.StartsWith("menu_", StringComparison.Ordinal)
            && int.TryParse(actionId["menu_".Length..], out int index)
            && index >= 0 && index < MenuItems.Length)
        {
            SelectedIndex = index;
            ConfirmSelection();
        }
    }

    public void MoveSelection(int delta)
    {
        if (CurrentPhase != Phase.Menu || SettingsVisible || _session.AnyOverlayActive) return;
        SelectedIndex = (SelectedIndex + delta + MenuItems.Length) % MenuItems.Length;
        RedrawTitle();
    }

    public void ConfirmSelection()
    {
        if (CurrentPhase != Phase.Menu || SettingsVisible || _session.AnyOverlayActive) return;
        switch (SelectedIndex)
        {
            case 0: StartNewGame(); break;
            case 1:
                string savesDir = Path.Combine(_host.InstallRoot, "saves");
                int latest = GameState.LatestSaveSlot(savesDir);
                if (latest > 0 && _session.State.LoadSlot(savesDir, latest))
                    EnterFieldPlace(_session.State.CurrentPlaceId);
                else
                    _host.SetNoticeText("No saved data found.");
                break;
            case 2:
                _menuOverlay.Hide();
                _session.ExtraMenu.Open();
                break;
            case 3:
                _host.OpenSettings();
                break;
        }
    }

    public void StartNewGame()
    {
        _session.State.ResetForNewGame();
        _menuOverlay.Hide();
        _host.Audio.Stop("title_bgm");
        _movieSubtitles = _catalog.Subtitles("s000300");
        if (_movieSubtitles != null)
        {
            _movieClock = 0;
            CurrentPhase = Phase.OpeningMovie;
            ApplyView();
            _host.SetNoticeText("Opening FMV (s000300) — Press Start to skip");
            return;
        }
        EnterFieldPlace(_session.State.CurrentPlaceId);
    }

    public void SkipOpeningMovie()
    {
        if (CurrentPhase != Phase.OpeningMovie) return;
        StopMovie();
        _host.Audio.Stop("movie_audio");
        _movieSubtitles = null;
        ActiveSubtitle = "";
        _host.SetNoticeText("");
        EnterFieldPlace(_session.State.CurrentPlaceId);
    }

    public void EnterFieldPlace(int placeId)
    {
        _session.State.CurrentPlaceId = placeId;
        CurrentPhase = Phase.RunningScene;
        _fadeAlpha = 0f;
        _menuOverlay.Hide();

        _fieldHost = new FieldHost(
            _session.State,
            _catalog,
            _host.Audio,
            msg =>
            {
                ActiveSubtitle = msg;
                _host.SetNoticeText(msg);
            },
            exit =>
            {
                if (!exit.Event && exit.Scene > 0 && _catalog.Place(exit.Scene) != null)
                    EnterFieldPlace(exit.Scene);
            });

        if (_catalog.HasAsset($"script/field/{placeId}"))
        {
            using var doc = JsonDocument.Parse(_catalog.StageScript(placeId));
            _activeScript = new SceneScript(doc.RootElement, this);
            _activeScript.Start();
        }
        else
        {
            _activeScript = null;
        }

        MountFieldModel(placeId);
        ApplyView();
    }

    private void MountFieldModel(int placeId)
    {
        if (_fieldMount?.Field is not { } pres) return;
        var place = _catalog.Place(placeId);
        if (place == null || string.IsNullOrWhiteSpace(place.Map)) return;
        // The retail discs keep a place's map under mdl\map\cf\ (battles under mdl\map\bat\); a few sit at the mdl root.
        byte[]? raw = _catalog.ReadSet0($"mdl/map/cf/{place.Map}.map")
            ?? _catalog.ReadSet0($"mdl/map/bat/{place.Map}.map")
            ?? _catalog.ReadSet0($"mdl/{place.Map}.map");
        if (raw == null || !XcArchive.IsXc(raw) || raw.Length < 0x40 || raw[14] != (byte)'X' || raw[15] != (byte)'p')
            return;
        var pack = XpPack.Unpack(raw);
        if (!pack.Contains("pxy")) return;
        var model = RetailModel.Parse(pack.Get("pxy"));
        byte[]? txyBytes = pack.Contains("txy") ? pack.Get("txy") : null;
        var layout = _host.InstallHost.Graphics;
        byte[][] bankVrams = Array.Empty<byte[]>();
        if (txyBytes != null && txyBytes.Length >= 0x20)
        {
            var txy = RetailTxy.Parse(txyBytes);
            bankVrams = new byte[txy.Banks.Length][];
            for (int b = 0; b < txy.Banks.Length; b++)
                bankVrams[b] = txy.UploadBankToGs(txyBytes, b, layout, b > 0 ? bankVrams[0] : null);
        }

        var textures = new Dictionary<string, RasterImage>(StringComparer.Ordinal);
        string prefix = $"field_{placeId}_";
        var portableSurfaces = new List<PortableSurface>(model.Surfaces.Count);
        foreach (var surface in model.Surfaces)
        {
            if (surface.Vertices.Length == 0 || surface.Indices.Length == 0) continue;
            string texName = "";
            if (surface.Tex0 != 0 && surface.TextureBank >= 0 && surface.TextureBank < bankVrams.Length && bankVrams[surface.TextureBank].Length > 0)
            {
                string shortName = $"b{surface.TextureBank}_{surface.Tex0:X16}";
                string fullKey = prefix + shortName;
                if (!textures.ContainsKey(fullKey) && RetailTxy.DecodeTex0(bankVrams[surface.TextureBank], layout, surface.Tex0) is { } raster)
                    textures[fullKey] = raster;
                if (textures.ContainsKey(fullKey)) texName = shortName;
            }

            int idxCount = surface.Indices.Length;
            var positions = new Vector3[idxCount];
            var normals = new Vector3[idxCount];
            var uvs = new Vector2[idxCount];
            var colors = new Rgba32[idxCount];
            for (int i = 0; i < idxCount; i++)
            {
                var v = surface.Vertices[surface.Indices[i]];
                positions[i] = v.Position;
                normals[i] = v.Normal.LengthSquared() > 1e-6f ? Vector3.Normalize(v.Normal) : Vector3.UnitY;
                uvs[i] = v.Uv;
                byte r = (byte)Math.Min(255, ((int)(v.ColorRgba & 0xff)) * 2);
                byte g = (byte)Math.Min(255, ((int)((v.ColorRgba >> 8) & 0xff)) * 2);
                byte b = (byte)Math.Min(255, ((int)((v.ColorRgba >> 16) & 0xff)) * 2);
                byte a = (byte)Math.Min(255, ((int)((v.ColorRgba >> 24) & 0xff)) * 2);
                colors[i] = new Rgba32(r, g, b, a);
            }

            portableSurfaces.Add(new PortableSurface
            {
                TextureName = texName,
                Blend = "opaque",
                DoubleSided = true,
                AlphaCutout = texName.Length > 0,
                WrapU = true,
                WrapV = true,
                Positions = positions,
                Normals = normals,
                Uvs = uvs,
                Colours = colors,
            });
        }

        if (portableSurfaces.Count > 0)
        {
            // The engine refuses a mesh past the renderer's surface limit, so the map's surfaces go in chunks of their own.
            var models = new List<PortableModel>();
            for (int start = 0; start < portableSurfaces.Count; start += 200)
                models.Add(new PortableModel
                {
                    TexturePrefix = prefix,
                    Surfaces = portableSurfaces.GetRange(start, Math.Min(200, portableSurfaces.Count - start)),
                });
            var fieldDoc = new PortableFieldDocument
            {
                Models = models.ToArray(),
                Objects = new[] { new PortableSceneObject("map", 0, Vector3.Zero, Vector3.Zero, Vector3.One, true) },
            };
            if (!pres.LoadField(fieldDoc, textures))
            {
                Console.Error.WriteLine($"DBG LoadField rejected place={placeId} surfaces={portableSurfaces.Count} textures={textures.Count}");
                return;
            }
            var lo = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            var hi = new Vector3(float.MinValue, float.MinValue, float.MinValue);
            foreach (var surface in portableSurfaces)
                for (int i = 0; i < surface.Positions.Length; i++)
                {
                    var p = surface.Positions[i];
                    lo = Vector3.Min(lo, p); hi = Vector3.Max(hi, p);
                }
            Console.Error.WriteLine($"DBG bounds place={placeId} lo={lo} hi={hi}");
            var centre = (lo + hi) / 2f;
            pres.PrepareEnvironment();
            pres.SetAmbientLight(new Rgba32(180, 192, 218, 255), true);
            pres.PrepareDirectionalLight("Sun");
            pres.SetDirectionalLight("Sun", new Rgba32(255, 250, 240, 255), Vector3.Normalize(new Vector3(0.4f, -0.8f, 0.45f)), true);
            pres.SetCameraPerspective(48f, 0.1f, 40000f);
            pres.SetCameraTransform(centre + new Vector3(0, 3000f, 4000f), centre, Vector3.UnitY);
        }
    }

    // ISceneHost implementation
    void ISceneHost.BindNatives(IDictionary<string, Action<SceneScript, NativeCall>> natives) =>
        _fieldHost?.BindNatives(natives);

    void ISceneHost.OnMessageChanged(string message, int windowX, int windowY, int windowLines)
    {
        ActiveSubtitle = message;
        _host.SetNoticeText(message);
    }

    void ISceneHost.OnMovieRequested(string movieName) =>
        _movieSubtitles = _catalog.Subtitles(movieName);

    void ISceneHost.OnVoiceRequested(SceneStream stream) =>
        _fieldHost?.OnVoiceRequested(stream);

    void ISceneHost.OnExitRequested(SceneExit exit)
    {
        if (!exit.Event && exit.Scene > 0 && _catalog.Place(exit.Scene) != null)
            EnterFieldPlace(exit.Scene);
    }

    private void StopMovie()
    {
        _movie?.Dispose();
        _movie = null;
        _host?.ClearMoviePicture();
    }

    private void StepMovie(double delta)
    {
        _movieClock += delta;
        if (_movie == null)
        {
            if (_movieSubtitles != null && _movieSubtitles.Cues.Count > 0 && _movieClock >= _movieSubtitles.Cues[^1].EndSeconds + 1.0)
                SkipOpeningMovie();
            return;
        }

        int wanted = Math.Max(0, (int)Math.Floor(_movieClock * _movie.FrameRate));
        while (_movieShown <= wanted)
        {
            if (_movie.TryReadPicture(out var picture) && picture is { } frame)
            {
                _movieShown++;
                _host.ShowMovieFrame(frame);
                continue;
            }
            _movieOver = true;
            break;
        }

        if (_movieOver && _movieClock >= _movie.Sound.Seconds)
            SkipOpeningMovie();
    }

    private void ApplyView()
    {
        bool inField = CurrentPhase == Phase.RunningScene;
        bool inTitle = CurrentPhase is Phase.FadeIn or Phase.Menu;
        _fieldMount?.SetVisible(inField);
        _host.SetStageLayout(
            showVideo: false,
            show2DScreen: inTitle,
            showNotice: CurrentPhase == Phase.OpeningMovie,
            showFrame: !inField,
            showField: inField,
            showScenePicture: CurrentPhase == Phase.OpeningMovie);
    }

    private void RedrawTitle()
    {
        _drawScratch.Clear();
        var bg = LoadRasterImage("title_background");
        if (bg != null)
            _drawScratch.Add(new Sprite2DCommand("title_background", bg, Vector2.Zero, new Vector2(SagaAppDefaults.VirtualWidth, SagaAppDefaults.VirtualHeight)));
        var logo = LoadRasterImage("title_logo");
        if (logo != null)
            _drawScratch.Add(new Sprite2DCommand("title_logo", logo, new Vector2(56, 36), new Vector2(400, 140)));
        _host.Set2DFrame(_drawScratch, _fadeAlpha);

        if (CurrentPhase == Phase.Menu && !_session.AnyOverlayActive)
        {
            var buttons = new List<UIPanelButton>();
            for (int i = 0; i < MenuItems.Length; i++)
            {
                string label = i == SelectedIndex ? $"▸ {MenuItems[i]}" : $"  {MenuItems[i]}";
                buttons.Add(new UIPanelButton($"menu_{i}", label));
            }
            _menuOverlay.Present(new UIPanelDocument("Xenosaga Episode III", "", "", buttons, new Rgba32(0, 0, 0, 140), 360f));
        }
        else if (CurrentPhase != Phase.Menu)
        {
            _menuOverlay.Hide();
        }
    }

    private RasterImage? LoadRasterImage(string key)
    {
        if (_rasterCache.TryGetValue(key, out var cached)) return cached;
        if (!_catalog.HasAsset(key)) return null;
        var decoded = _host.DecodePng(File.ReadAllBytes(_catalog.Asset(key)));
        _rasterCache[key] = decoded;
        return decoded;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopMovie();
        _rasterCache.Clear();
        _catalog.Dispose();
    }
}
