// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Wol.Engine.Audio;
using Wol.Engine.Display;
using Wol.Engine.Host;
using Wol.Engine.Imaging;
using Wol.Engine.Install;
using Wol.Engine.Media;
using Wol.Engine.UI;
using Wol.Engine.World;
using Wol.Games.Saga.Installation;
using Wol.Games.Saga.Runtime;
using Wol.Games.Saga2.Installation;

namespace Wol.Games.Saga2.Runtime;

/// <summary>
/// 100% Godot-free application entry point for Xenosaga Episode II.
/// Discovered by any backend implementing <see cref="IGameHost"/> via <see cref="WolGameAppAttribute"/>.
/// </summary>
public sealed class Saga2App : IGameApp
{
    public enum Phase : byte { BootLogo, FadeIn, Menu, OpeningMovie, RunningScene }

    public static readonly string[] MenuItems = { "New Game", "Continue", "Settings" };

    /// <summary>The boot logo movie's length; the boot hands over to the title fade when it ends.</summary>
    private const float BootLogoSeconds = 6f;

    public static readonly GameAppDescriptor AppDescriptor = new(
        Title: "Xenosaga Episode II: Jenseits von Gut und Böse",
        LegacyAppDataName: "Saga2",
        DefaultInstallSubdir: "xenosaga2",
        InstallPrompt: "This game runs only from your own copies of Xenosaga Episode II (US, Disc 1: SLUS-20892 & Disc 2: SLUS-21133).\n"
            + "Place both disc ISOs in the same folder and choose either disc. Every file is verified against the retail digests "
            + "and converted on this computer. Nothing from the discs is included with this game.",
        FileFilter: SagaAppDefaults.FileFilter,
        FileDialogTitle: "Choose your Xenosaga Episode II disc",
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
    private readonly GameState _gameState = new();
    private readonly FieldMapState _field = new();

    private IGameHost _host = null!;
    private IUIOverlay _menuOverlay = null!;
    private BattleSession _battle = null!;
    private FieldMenu _fieldMenu = null!;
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
    public bool FieldMenuOpen => _fieldMenu?.IsOpen ?? false;
    public FieldMenu Menu => _fieldMenu;
    public FieldMapState Field => _field;
    public FieldWindow DialogueWindow => _field.Window;
    public IReadOnlyList<FieldActor> FieldActors => _field.Actors;
    public RetailWalkmesh? ActiveWalkmesh => _field.Walkmesh;
    public BattleSession Battle => _battle;
    public SceneScript? ActiveScript => _field.Script;
    public GameState State => _gameState;
    public RetailCatalog Catalog => _catalog;
    public Vector3 PlayerPosition => _field.PlayerPosition;
    public string ActiveSubtitle { get; private set; } = "";
    public int MovieFramesShown => _movieShown;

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
            var (disc1, disc2) = DualDiscLocator.Resolve(discPath, RetailDisc.OpenDisc1, RetailDisc.OpenDisc2, "Xenosaga Episode II");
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
        var overlay = _host.CreateUIOverlay("GameOverlay", 12);
        _battle = new BattleSession(overlay);
        _fieldMenu = new FieldMenu(overlay);
        _fieldMount = _host.CreateStageMount("Field", inSubViewport: false);

        CurrentPhase = Phase.FadeIn;
        _fadeAlpha = 1f;
        SelectedIndex = 0;

        if (_catalog.HasAsset("title_bgm"))
            _catalog.PlayArchiveAdx(_host.Audio, "title_bgm", "yajima/M-01.adx");

        // The boot shows the retail logo movie (Sofdec/ADX/Dolby cards) before the title; a missing asset skips it.
        if (_catalog.HasAsset("boot_logo"))
        {
            _host.PlayVideoFile(_catalog.Asset("boot_logo"));
            _movieClock = 0;
            CurrentPhase = Phase.BootLogo;
        }

        ApplyView();
        RedrawTitle();
    }

    public void Process(double delta)
    {
        float dt = (float)delta;
        switch (CurrentPhase)
        {
            case Phase.BootLogo:
                _movieClock += delta;
                if (_movieClock >= BootLogoSeconds) EndBootLogo();
                break;

            case Phase.FadeIn:
                _fadeAlpha = MathF.Max(0f, _fadeAlpha - dt * 1.5f);
                if (_fadeAlpha <= 0f)
                {
                    _fadeAlpha = 0f;
                    CurrentPhase = Phase.Menu;
                }
                RedrawTitle();
                break;

            case Phase.Menu:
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
                if (_battle.Active)
                {
                    if (!_battle.Active && _battle.LastOutcome is { } outcome) OnBattleFinished(outcome);
                }
                else if (!_fieldMenu.IsOpen)
                {
                    _field.Process(delta, active: true);
                    if (_field.PendingBattle is { } encounter)
                    {
                        _field.ClearPendingBattle();
                        StartBattle(encounter);
                    }
                    else if (_field.PendingJump is { } jump)
                    {
                        _field.ClearPendingJump();
                        EnterFieldPlace(jump.PlaceId, jump.Entrance);
                    }
                }
                SyncFieldLabels();
                break;
        }
    }

    public void PhysicsProcess(double delta) { }

    public bool HandleInputAction(string action)
    {
        if (SettingsVisible) return false;

        if (CurrentPhase == Phase.BootLogo)
        {
            if (action is "ps_start" or "ps_circle" or "ps_cross")
            {
                EndBootLogo();
                return true;
            }
            return false;
        }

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
            if (_battle.Active)
            {
                bool handled = action switch
                {
                    "ps_circle" => ExecuteBattle("attack"),
                    "ps_triangle" => ExecuteBattle("boost"),
                    "ps_square" => ExecuteBattle("stock"),
                    "ps_cross" => ExecuteBattle("escape"),
                    _ => false,
                };
                return handled;
            }

            if (action == "ps_triangle")
            {
                ToggleFieldMenu();
                return true;
            }

            if (_fieldMenu.IsOpen)
            {
                if (action == "ps_cross") { _fieldMenu.Close(); _field.OverlayOpen = false; return true; }
                return false;
            }

            switch (action)
            {
                case "ps_up": _field.MovePlayer(new Vector2(0, -1), 1f / 60f); return true;
                case "ps_down": _field.MovePlayer(new Vector2(0, 1), 1f / 60f); return true;
                case "ps_left": _field.MovePlayer(new Vector2(-1, 0), 1f / 60f); return true;
                case "ps_right": _field.MovePlayer(new Vector2(1, 0), 1f / 60f); return true;
                case "ps_circle": return InteractWithNearestActor();
            }
        }

        return false;
    }

    public bool HandleRawKey(int key) => false;

    private void OnTitleMenuAction(string actionId)
    {
        if (CurrentPhase != Phase.Menu || SettingsVisible) return;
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
        if (CurrentPhase != Phase.Menu || SettingsVisible) return;
        SelectedIndex = (SelectedIndex + delta + MenuItems.Length) % MenuItems.Length;
        RedrawTitle();
    }

    public void ConfirmSelection()
    {
        if (CurrentPhase != Phase.Menu || SettingsVisible) return;
        switch (SelectedIndex)
        {
            case 0: StartNewGame(); break;
            case 1:
                if (!LoadMostRecentSave()) _host.SetNoticeText("No saved data found.");
                break;
            case 2: _host.OpenSettings(); break;
        }
    }

    public void StartNewGame()
    {
        _gameState.ResetForNewGame();
        _menuOverlay.Hide();
        _host.Audio.Stop("title_bgm");
        _movieSubtitles = _catalog.Subtitles("s010100");
        if (_movieSubtitles != null)
        {
            var movie = _catalog.OpenSceneMoviePlayer("s010100", maxBytes: 8 * 1024 * 1024, allowTranscode: true);
            if (movie != null) StartMovie(movie);
            _movieClock = 0;
            CurrentPhase = Phase.OpeningMovie;
            ApplyView();
            _host.SetNoticeText("Opening FMV (s010100) — Press Start to skip");
            return;
        }
        EnterFieldPlace(_gameState.CurrentPlaceId);
    }

    public void SkipOpeningMovie()
    {
        if (CurrentPhase != Phase.OpeningMovie) return;
        StopMovie();
        _host.Audio.Stop("movie_audio");
        _movieSubtitles = null;
        ActiveSubtitle = "";
        _host.SetNoticeText("");
        EnterFieldPlace(_gameState.CurrentPlaceId);
    }

    /// <summary>The boot logo movie has ended (or was skipped): hand over to the title fade.</summary>
    private void EndBootLogo()
    {
        if (CurrentPhase != Phase.BootLogo) return;
        _host.StopVideo();
        CurrentPhase = Phase.FadeIn;
        _fadeAlpha = 1f;
        RedrawTitle();
    }

    public void EnterFieldPlace(int placeId, int entrance = 1)
    {
        if (placeId >= 8000 && _gameState.ActiveDisc == 1) _gameState.ActiveDisc = 2;
        CurrentPhase = Phase.RunningScene;
        _fadeAlpha = 0f;
        _menuOverlay.Hide();
        _field.State = _gameState;
        _field.Show(_catalog, placeId, entrance, _fieldMount?.Field, _fieldMount?.EffectsOverlay, _host.InstallHost.Graphics, _host.Audio);
        ApplyView();
        SyncFieldLabels();
    }

    public bool InteractWithNearestActor()
    {
        if (CurrentPhase != Phase.RunningScene || _battle.Active || _fieldMenu.IsOpen) return false;
        bool ok = _field.InteractWithNearestActor();
        SyncFieldLabels();
        return ok;
    }

    public void ToggleFieldMenu()
    {
        if (CurrentPhase != Phase.RunningScene || _battle.Active) return;
        if (_fieldMenu.IsOpen) _fieldMenu.Close();
        else _fieldMenu.Open(_gameState, _host.InstallRoot, _catalog.LoadBattleData());
        _field.OverlayOpen = _fieldMenu.IsOpen;
    }

    public void StartBattle(BattleEncounter encounter)
    {
        if (CurrentPhase != Phase.RunningScene) return;
        _field.OverlayOpen = true;
        _battle.Start(encounter, _gameState, _catalog.LoadBattleData());
        _host.Audio.Stop("field_bgm");
        _catalog.PlayArchiveAdx(_host.Audio, "battle_bgm", RetailCatalog.BattleBgmPath(encounter));
        if (_fieldMount?.Field is { } pres)
            _battle.Stage3D(_catalog, pres, _host.InstallHost.Graphics, _field.Place?.Map ?? "E2_KML01", _field.PlayerPosition);
        SyncFieldLabels();
    }

    private void OnBattleFinished(BattleOutcome outcome)
    {
        _host.Audio.Stop("battle_bgm");
        _field.OverlayOpen = _fieldMenu.IsOpen;
        if (outcome == BattleOutcome.Victory)
        {
            _field.NotifyBattleVictory();
            _catalog.PlayArchiveAdx(_host.Audio, "fanfare", "sound/adx/fanfale01.adx");
            _field.Show(_catalog, _gameState.CurrentPlaceId, 0, _fieldMount?.Field, _fieldMount?.EffectsOverlay, _host.InstallHost.Graphics, _host.Audio);
            _host.SetNoticeText($"Victory! Party EXP: {_gameState.Party[0].Exp}");
        }
        else if (outcome == BattleOutcome.Escaped)
        {
            _field.Show(_catalog, _gameState.CurrentPlaceId, 0, _fieldMount?.Field, _fieldMount?.EffectsOverlay, _host.InstallHost.Graphics, _host.Audio);
            _host.SetNoticeText("Escaped from battle.");
        }
        else
        {
            _host.SetNoticeText("Party defeated.");
            ReturnToTitle();
        }
    }

    public void ReturnToTitle()
    {
        StopMovie();
        _host.Audio.Stop("movie_audio");
        _host.Audio.Stop("field_bgm");
        _host.Audio.Stop("battle_bgm");
        if (_fieldMenu.IsOpen) _fieldMenu.Close();
        CurrentPhase = Phase.Menu;
        ActiveSubtitle = "";
        _host.SetNoticeText("");
        ApplyView();
        RedrawTitle();
    }

    public string SaveSlotPath(int slot) => Path.Combine(_host.InstallRoot, "saves", $"slot{slot}.json");

    public bool LoadGame(int slot)
    {
        if (slot is < 1 or > 3) return false;
        if (!_gameState.LoadFromFile(SaveSlotPath(slot))) return false;
        _menuOverlay.Hide();
        _host.Audio.Stop("title_bgm");
        EnterFieldPlace(_gameState.CurrentPlaceId);
        return true;
    }

    public bool LoadMostRecentSave()
    {
        int bestSlot = 0;
        DateTime bestTime = DateTime.MinValue;
        for (int slot = 1; slot <= 3; slot++)
        {
            string path = SaveSlotPath(slot);
            if (!File.Exists(path)) continue;
            var written = File.GetLastWriteTimeUtc(path);
            if (written >= bestTime) { bestTime = written; bestSlot = slot; }
        }
        return bestSlot > 0 && LoadGame(bestSlot);
    }

    private bool ExecuteBattle(string command)
    {
        _battle.Execute(command);
        if (!_battle.Active && _battle.LastOutcome is { } outcome) OnBattleFinished(outcome);
        return true;
    }

    private void StartMovie(IMovie movie)
    {
        StopMovie();
        _movie = movie;
        _movieClock = 0;
        _movieShown = 0;
        _movieOver = false;
        if (movie.Sound.Pcm.Length > 0)
            _host.Audio.PlayPcm("movie_audio", movie.Sound.Pcm, movie.Sound.SampleRate, movie.Sound.Channels == 2);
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
            showVideo: CurrentPhase == Phase.BootLogo,
            show2DScreen: inTitle,
            showNotice: CurrentPhase == Phase.OpeningMovie,
            showFrame: !inField,
            showField: inField,
            showScenePicture: CurrentPhase == Phase.OpeningMovie);
    }

    private void RedrawTitle()
    {
        _drawScratch.Clear();
        string logoKey = _gameState.ActiveDisc == 2 && _catalog.HasAsset("title_logo_disc2") ? "title_logo_disc2" : "title_logo";
        var logo = LoadRasterImage(logoKey);
        if (logo != null)
            _drawScratch.Add(new Sprite2DCommand(logoKey, logo, Vector2.Zero, new Vector2(SagaAppDefaults.VirtualWidth, SagaAppDefaults.VirtualHeight)));
        _host.Set2DFrame(_drawScratch, _fadeAlpha);

        if (CurrentPhase == Phase.Menu)
        {
            var buttons = new List<UIPanelButton>();
            for (int i = 0; i < MenuItems.Length; i++)
            {
                string label = i == SelectedIndex ? $"▸ {MenuItems[i]}" : $"  {MenuItems[i]}";
                buttons.Add(new UIPanelButton($"menu_{i}", label));
            }
            _menuOverlay.Present(new UIPanelDocument("Xenosaga Episode II", "", "", buttons, new Rgba32(0, 0, 0, 140), 360f));
        }
        else
        {
            _menuOverlay.Hide();
        }
    }

    private void SyncFieldLabels()
    {
        ActiveSubtitle = _field.Window.Open ? "" : _field.SubtitleMessage;
        if (ActiveSubtitle.Length > 0) _host.SetNoticeText(ActiveSubtitle);
        else if (_field.StatusMessage.Length > 0) _host.SetNoticeText(_field.StatusMessage);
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
