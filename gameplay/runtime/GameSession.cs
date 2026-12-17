// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Wol.Engine.Audio;
using Wol.Engine.Display;
using Wol.Engine.Imaging;
using Wol.Engine.Media;
using Wol.Engine.UI;
using Wol.Games.Saga.Installation;

namespace Wol.Games.Saga.Runtime;

public enum GameStage { Publisher, Developer, Title, Prologue, Opening, Scene, NewGame, Continue, Field }

public enum GameAction { None, Start, Circle, Cross, Triangle, Square, Up, Down, L1, R1, Left, Right }

/// <summary>
/// Minimal visual/platform boundary for <see cref="GameSession"/>.
/// Implemented by the thin Godot <c>TitleSequence</c> shell (or an in-memory host in headless tests).
/// </summary>
public interface IGameSessionHost
{
    string SaveRoot { get; }
    bool SettingsOpen { get; }
    void OpenSettings();
    void ApplyStageView(GameStage stage);
    void SetNoticeText(string text);
    void SetPauseVisible(bool visible);
    void PlayLogo(int index);
    void StopLogo();
    void ShowMovieFrame(MoviePicture frame);
    void ClearMoviePicture();
    void RedrawTitle();
    void ShowSceneStage(FieldPlace? place);
    void ShowFieldPlace(int place, int entrance);
    void SetFieldControl(bool enabled);

    /// <summary>The picture the player sees now, or null where the host cannot take it (a save's picture).</summary>
    RasterImage? CaptureView() => null;
}

/// <summary>
/// Godot-free application session orchestrating the full Xenosaga Episode I loop:
/// boot logos, title attract screen, opening movies, 181 realtime cutscenes, 387 field places,
/// field/shop menus, turn-based battles, minigames, subtitles, and save/load slots.
/// </summary>
public sealed class GameSession : IDisposable
{
    private const int PauseHold = 32;

    private readonly IGameSessionHost _host;

    /// <summary>The field as the player last saw it at a save point, for the save's picture.</summary>
    private RasterImage? _saveView;
    private readonly RetailCatalog _catalog;
    private readonly RasterImage? _systemFontAtlas;
    private readonly IAudioHost _audio;
    private readonly IScreenOverlay _subtitleOverlay;
    private readonly SceneStageState _stage;
    private readonly FieldMapState _field;

    private IMovie? _movie;
    private double _movieClock;
    private double _movieLength;
    private int _movieShown;
    private bool _movieOver;

    private SceneScript? _script;
    private int _scriptIndex;
    private int _streamStarts;
    private int _currentEventId;

    /// <summary>
    /// The movies of the running event still to play before its script starts, as its list names them
    /// (<see cref="FieldPlace.Movies"/>); the script waits, unstarted, while any is left or playing.
    /// </summary>
    private readonly Queue<string> _eventMovies = new();
    private bool _scriptWaiting;
    private bool _scriptFrame;

    private string _subtitleText = "";
    private string _lastRawSubtitle = "";
    private float _lastSubtitleX;
    private float _lastSubtitleY;
    private int _lastSubtitleLines;

    private bool _paused;
    private int _pauseHold;
    private int _pauseTick;

    private RetailMusic? _battleMusic;
    private bool _battleVictoryPlayed;
    private RetailMusic? _umnMusic;
    private RetailMusic? _sceneMusic;

    public GameSession(
        IGameSessionHost host,
        RetailCatalog catalog,
        RasterImage? systemFontAtlas,
        IAudioHost audio,
        IScreenOverlay subtitleOverlay,
        SceneStageState stage,
        FieldMapState field,
        IUIOverlay? fieldMenuOverlay = null,
        IUIOverlay? battleOverlay = null,
        IUIOverlay? pokerOverlay = null,
        IUIOverlay? xenocardOverlay = null,
        IUIOverlay? arenaOverlay = null,
        IUIOverlay? slotsOverlay = null)
    {
        _host = host;
        _catalog = catalog;
        _systemFontAtlas = systemFontAtlas;
        _audio = audio;
        _subtitleOverlay = subtitleOverlay;
        _stage = stage;
        _field = field;

        Battle = new BattleSession(battleOverlay, catalog);
        Battle.UnitJoint = (unit, joint) => _field.BattleUnitJoint(unit, joint);
        Battle.Finished += OnBattleFinished;

        Poker = new PokerSession(pokerOverlay);
        Poker.Closed += () => SetFieldOverlay(false);

        Xenocard = new XenocardSession(xenocardOverlay);
        Xenocard.Closed += () => SetFieldOverlay(false);

        Arena = new AgwsArenaSession(arenaOverlay);
        Arena.Closed += () => SetFieldOverlay(false);

        Slots = new SlotsSession(slotsOverlay);
        Slots.Closed += () => SetFieldOverlay(false);

        FieldMenu = new FieldMenuSession(fieldMenuOverlay);
        FieldMenu.Entries = _catalog.MenuEntries() ?? Array.Empty<(string, string)>();
        FieldMenu.EtherMenu = _catalog.EtherMenu();
        FieldMenu.EtherTree = _catalog.EtherTree();
        FieldMenu.TechMenu = _catalog.TechMenu();
        FieldMenu.CharsMenu = _catalog.CharsMenu();
        FieldMenu.SaveMenu = _catalog.SaveMenu();
        FieldMenu.Mails = _catalog.Mail;
        FieldMenu.Talks = _catalog.UmnTalk;
        FieldMenu.SaveFaces = _catalog.SaveFaces();
        FieldMenu.SaveHeaders = slot => GameState.ReadHeader(SaveSlotPath(slot));
        FieldMenu.ItemName = (kind, id) => _catalog.ItemName(kind, id);
        FieldMenu.ItemTexts = _catalog.ItemTexts();
        FieldMenu.SkillTexts = _catalog.SkillTexts();
        FieldMenu.AgwsNames = _catalog.AgwsNames();
        FieldMenu.ParaUpData = _catalog.ParaUpData();
        FieldMenu.SkillData = _catalog.SkillData();
        FieldMenu.ShopData = _catalog.ShopData();
        FieldMenu.UmnTextData = _catalog.UmnTextData();
        FieldMenu.UmnHistoryData = _catalog.UmnHistoryData();
        FieldMenu.FormationSurfaces = _catalog.FormationSurfaces();
        FieldMenu.UmnCubeSurfaces = _catalog.UmnCubeSurfaces();
        FieldMenu.ConfirmSoundRequested += () => Sound(_catalog.SoundConfirmWav, "confirm");
        FieldMenu.CursorSoundRequested += () => Sound(_catalog.SoundMoveWav, "move");
        FieldMenu.CancelSoundRequested += () => Sound(_catalog.SystemSound(2), "cancel");
        FieldMenu.RefuseSoundRequested += () => Sound(_catalog.SystemSound(5), "refuse");
        _stage.OnSequencePlay = (slot, volume) => _sceneMusic?.Play(slot, volume);
        _stage.OnSequenceStop = (slot, fade) => _sceneMusic?.Stop(slot, fade);
        _stage.OnEffectPlay = PlaySceneEffect;
        _stage.OnEffectStop = id => _audio.Stop($"scene_sfx{id}");
        FieldMenu.Closed += () => SetFieldOverlay(false);
        FieldMenu.SaveRequested += SaveGame;
        FieldMenu.LoadRequested += LoadGame;
        FieldMenu.LoadCancelled += () => { if (Stage == GameStage.Continue) Play(GameStage.Title); };
        FieldMenu.SettingsRequested += _host.OpenSettings;
        FieldMenu.ReturnToTitleRequested += () => Play(GameStage.Title);
        FieldMenu.EnemyName = uid => _catalog.EnemyNames() is { } en && uid >= 1 && uid <= en.Length ? en[uid - 1] : null;
        FieldMenu.EvsReturnRequested += placeId => ShowField(placeId, 1);
        FieldMenu.EvsEnterRequested += (placeId, entry) =>
        {
            if (_field.State.EvsReturn == null && _field.Place is { } curPlace)
            {
                var pt = _field.PlayerPosition ?? default;
                _field.State.EvsReturn = new GameState.ReturnPoint(curPlace.Id, pt.Position.X, pt.Position.Y, pt.Position.Z, pt.Yaw);
            }
            ShowField(placeId, entry);
        };
        FieldMenu.MinigameRequested += kind =>
        {
            SetFieldOverlay(true);
            switch (kind)
            {
                case "poker": Poker.Open(_field.State); break;
                case "xenocard": Xenocard.Open(_field.State); break;
                case "arena": Arena.Open(_field.State); break;
                case "slots": Slots.Open(_field.State); break;
            }
        };
    }

    public GameStage Stage { get; private set; }
    public TitleAttractState Attract { get; } = new();
    public FieldMenuSession FieldMenu { get; }
    public BattleSession Battle { get; }
    public PokerSession Poker { get; }
    public XenocardSession Xenocard { get; }
    public AgwsArenaSession Arena { get; }
    public SlotsSession Slots { get; }

    public bool Paused => _paused;
    public bool FieldMenuOpen => FieldMenu.MenuOpen;
    public string Current => Stage.ToString();
    public int Selected => Attract.Selected;
    public int Fade => Attract.Fade;
    public string LastSound { get; private set; } = "";
    public SceneScript? Script => _script;
    public string Subtitle => _subtitleText;
    public bool HasMovie => _movie != null;
    public double MovieClock => _movieClock;
    public bool Voicing => _audio.IsPlaying("voice");
    public string SavePath => SaveSlotPath(1);

    public string SaveSlotPath(int slot) => Path.Combine(_host.SaveRoot, slot <= 1 ? "save.json" : $"save_{slot}.json");

    public bool SaveGame(int slot = 1)
    {
        if (_field.Place is not { } place) return false;
        _field.State.SaveTo(SaveSlotPath(slot), place.Id, _field.Entrance, _catalog.SavePlace(place.Map), _saveView);
        return true;
    }

    public bool LoadGame(int slot = 1)
    {
        string path = SaveSlotPath(slot);
        if (!File.Exists(path)) return false;
        if (_field.State.LoadFrom(path) is not { } saved || _catalog.Place(saved.Place) == null) return false;
        ShowField(saved.Place, saved.Entrance);
        return true;
    }

    public void ReturnToTitle() => Play(GameStage.Title);

    public void Start() => Play(GameStage.Publisher);

    public void OnLogoFinished()
    {
        if (Stage is GameStage.Publisher or GameStage.Developer)
            Play(Next(Stage));
    }

    public void Process(double delta)
    {
        // The battle's status panels are drawn on the field the battle is fought on.
        if ((Battle.Active || Battle.Busy) && _field.Presentation is { } battleField && _field.ImageLoader is { } loadImage)
            Battle.Present(battleField, loadImage, name => _catalog.InstalledPath(name) != null, unit => _field.BattleUnitScreen(unit, 15), (unit, rise) => _field.BattleUnitNullScreen(unit, 0, rise), _field.BattlePlaceScreen);
            _field.MarkBattleUnit(Battle.Active || Battle.Busy ? Battle.MarkedUnit : null);
        if (_battleMusic != null)
        {
            if (!_battleVictoryPlayed && Battle.ResultPage > 0)
            {
                _battleVictoryPlayed = true;
                _battleMusic.StopNow(0);
                _battleMusic.Play(1, 127);
            }
            _battleMusic.Stereo = _field.State.SoundStereo;
            _battleMusic.Update(delta);
        }
        UpdateUmnMusic(delta);
        if (_sceneMusic != null) _sceneMusic.Stereo = _field.State.SoundStereo;
        _sceneMusic?.Update(delta);
        if (Stage == GameStage.Field) _field.State.PlaySeconds += delta;
        // A save point the player pressed the circle at opens the Save screen.
        if (_field.SavePointUsed)
        {
            _field.SavePointUsed = false;
            if (Stage == GameStage.Field && !FieldMenu.MenuOpen && FieldMenu.SaveMenu != null)
            {
                // The save keeps the field as it stood when the circle was pressed, before the menu darkens it.
                _saveView = _host.CaptureView();
                Sound(_catalog.SoundPauseWav, "pause");
                SetFieldOverlay(true);
                FieldMenu.OpenSave(_field.State, _field.Place?.Id ?? 0, _field.Place?.Map ?? "");
            }
        }
        // The script's mailExec opens the U.M.N. on the newest mail; the field waits under it.
        if (_field.MailRequested)
        {
            _field.MailRequested = false;
            if (Stage == GameStage.Field && !FieldMenu.MenuOpen)
            {
                SetFieldOverlay(true);
                FieldMenu.OpenMail(_field.State, _field.Place?.Id ?? 0, _field.Place?.Map ?? "");
            }
        }
        if (_field.Presentation is { } menuField && _field.ImageLoader is { } menuImages)
        {
            FieldMenu.Present(menuField, menuImages, name => _catalog.InstalledPath(name) != null, _catalog.SystemFont, _field.CameraNear);
            // The Characters screen's member stands in its battle model, armed as it fights.
            int shown = FieldMenu.ModelCharacter;
            if (shown > 0 && _catalog.BattleModels() is { } models && shown < models.Length) _field.ShowMenuModel(shown, models[shown], MemberWeapons(shown), FieldMenu.ModelFrames);
            else _field.HideMenuModel();
            // The U.M.N.'s Procurator stands behind its mail screen.
            if (FieldMenu.MailOpen) _field.ShowUmnModel(FieldMenu.UmnView, FieldMenu.RabbitAt, FieldMenu.RabbitTurn, FieldMenu.RabbitSize, FieldMenuSession.UmnField, FieldMenu.MailFrames);
            else _field.HideUmnModel();
            if (FieldMenu.Talking && FieldMenu.ShionShown > 0f && _catalog.BattleModels() is { Length: > 3 } party)
                _field.ShowUmnShion(party[3], FieldMenu.UmnView, FieldMenu.ShionAt, FieldMenu.ShionTurn, FieldMenuSession.ShionSize, FieldMenuSession.UmnField, FieldMenu.ShionShown);
            else _field.HideUmnShion();
            // The talk's close-ups: each model again through its own camera, in its window.
            bool panels = false;
            if (FieldMenu.Talking && FieldMenu.RabbitPanel is { } rabbit && FieldMenu.ShionPanel is { } her)
            {
                static float Fov(int height) => 2f * MathF.Atan(height / 2f / (224f / MathF.Tan(FieldMenuSession.PanelField / 2f))) * 180f / MathF.PI;
                // Its picture keeps the screen's shape: the 512-by-448 frame shows 4:3.
                static System.Numerics.Vector2 Pixels(int width, int height) => new(Math.Max(1, width) * 7f / 3f, Math.Max(1, height) * 2f);
                panels = rabbit.Bottom > rabbit.Top && her.Bottom > her.Top
                    && _field.ShowUmnPanel(FieldMenuSession.RabbitPanelView, false, FieldMenu.UmnView, FieldMenu.RabbitPanelCamera, Fov(rabbit.Bottom - rabbit.Top), Pixels(rabbit.Right - rabbit.Left, rabbit.Bottom - rabbit.Top))
                    & _field.ShowUmnPanel(FieldMenuSession.ShionPanelView, true, FieldMenu.UmnView, FieldMenu.ShionPanelCamera, Fov(her.Bottom - her.Top), Pixels(her.Right - her.Left, her.Bottom - her.Top));
            }
            if (!panels) _field.HideUmnPanels(FieldMenuSession.RabbitPanelView, FieldMenuSession.ShionPanelView);
            FieldMenu.PanelsShown = panels;
        }
        if (_movie is not { } movie || _paused) return;
        // Clamp per-frame delta so a synchronous scene/movie load spike cannot fast-forward the movie.
        if (_movieShown > 0) _movieClock += Math.Min(delta, 0.1);
        int wanted = (int)(_movieClock * movie.FrameRate);
        MoviePicture? latest = null;
        while (_movieShown <= wanted)
        {
            if (movie.TryReadPicture(out var picture) && picture is { } frame)
            {
                _movieShown++;
                latest = frame;
                continue;
            }
            _movieOver = true;
            break;
        }
        if (latest is { } finalFrame) _host.ShowMovieFrame(finalFrame);
        if (_movieOver && (!_audio.IsPlaying("movie") || _movieClock >= _movieLength))
        {
            if (Stage == GameStage.Scene) MovieDone();
            else Play(Next(Stage));
        }
    }

    public void StepPhysics()
    {
        if (_paused && _pauseHold > 0 && ++_pauseTick % 2 == 0) _pauseHold--;
        if (Stage == GameStage.Scene && _script != null && _movie == null)
        {
            if (_paused) return;
            _scriptFrame = !_scriptFrame;
            if (_scriptFrame) return;
            _script.Advance();
            _stage.Advance(_script.Tick);
            Follow();
            return;
        }
        if (Stage == GameStage.Field) _field.StepEncounterSwirl();
        // The swirl twists the field's last picture while the battle loads; the battle begins as it unwinds.
        if (_swirlEncounter is { } loading && Stage == GameStage.Field && --_swirlLoading <= 0)
        {
            _swirlEncounter = null;
            StartBattle(loading);
            _field.UnwindEncounterSwirl();
            return;
        }
        if (Stage == GameStage.Field && (Battle.Active || Battle.Busy))
        {
            Battle.Step();
            // The buttons the battle's program pressed this frame (VPAD_SET) go to the battle as the player's would.
            if (Battle.TakeVirtualPress() is { Count: > 0 } pressed)
            {
                _virtualPressing = true;
                foreach (var button in pressed) HandleAction(button);
                _virtualPressing = false;
            }
            if (Battle.View is { } view) _field.SetBattleView(view.Eye, view.Target, view.Field, view.Roll);
            foreach (var (unit, at) in Battle.TakeMoves()) _field.MoveBattleUnit(unit, at);
            foreach (var (unit, toward) in Battle.TakeTurns()) _field.TurnBattleUnit(unit, toward);
            foreach (var (unit, motion, loop, weapon, pack) in Battle.TakeMotions()) _field.PlayBattleMotion(unit, motion, loop, weapon, pack);
            foreach (var (unit, motion, loop) in Battle.TakeFaces()) _field.PlayBattleFace(unit, motion, loop);
            foreach (var (effect, source, target, size) in Battle.TakeEffects()) _field.PlayBattleEffect(effect, source, target, size);
            // Each system sound plays in its own voice, as the driver's do.
            foreach (int number in Battle.TakeSounds())
                if (_catalog.SystemSound(number) is { Length: > 0 } wav) _audio.PlayWav($"system{number}", wav);
            foreach (var (file, part, number) in Battle.TakeUnitSounds())
                if (_catalog.BattleSound(file, part, number) is { Length: > 0 } wav) _audio.PlayWav($"battle_{file}_{part}_{number}", wav);
            // A changed unit is put in first, so that its fading in (unitCmdAgws2's unitTelIn) is the new one's.
            foreach (var (unit, number, at) in Battle.TakeChanges())
                if (_catalog.BattleModels() is { } changeModels && number > 0 && number < changeModels.Length)
                    _field.ChangeBattleUnit(unit, changeModels[number], at, MemberWeapons(number));
            foreach (var (unit, shown, fades) in Battle.TakeShown()) _field.ShowBattleUnit(unit, shown, fades);
            _field.StepBattleFades();
        }
        // An ended battle is left once it has shown its last action.
        if (_battleFinish is { } finished && !Battle.Busy)
        {
            _battleFinish = null;
            LeaveBattle(finished.Outcome, finished.Encounter, finished.PlaceId);
        }
        if (Stage == GameStage.Field && !Battle.Active && _battleFinish == null && _swirlEncounter == null && _field.PendingBattle is { } encounter)
        {
            _field.ClearPendingBattle();
            SetFieldOverlay(true);
            _field.BeginEncounterSwirl();
            _swirlEncounter = encounter;
            _swirlLoading = SwirlLoadFrames;
            return;
        }
        if (Stage == GameStage.Field && !Battle.Active && !FieldMenu.ShopOpen && _field.PendingShop >= 0)
        {
            int shopId = _field.PendingShop;
            _field.ClearPendingShop();
            OpenShop(shopId);
            return;
        }
        if (Stage == GameStage.Field && _field.Jump is { } jump)
        {
            if (jump.Event)
            {
                if (!RunEvent(jump.Place)) Play(GameStage.NewGame);
            }
            else if (_catalog.Place(jump.Place) != null)
            {
                _host.ShowFieldPlace(jump.Place, jump.Entrance);
            }
            else if (jump.Place > 0xffff && _catalog.Place(jump.Place & 0xffff) != null)
            {
                _host.ShowFieldPlace(jump.Place & 0xffff, jump.Entrance);
            }
            return;
        }
        if (Stage != GameStage.Title || _host.SettingsOpen) return;
        switch (Attract.StepFrame())
        {
            case TitleAttractState.StepResult.AttractTimeout:
                Play(GameStage.Publisher);
                return;
            case TitleAttractState.StepResult.ConfirmSettings:
                Sound(_catalog.SoundConfirmWav, "confirm");
                _host.OpenSettings();
                return;
            case TitleAttractState.StepResult.ConfirmNewGame:
                Sound(_catalog.SoundConfirmWav, "confirm");
                Play(GameStage.Prologue);
                return;
            case TitleAttractState.StepResult.ConfirmContinue:
                Sound(_catalog.SoundConfirmWav, "confirm");
                Play(GameStage.Continue);
                return;
            case TitleAttractState.StepResult.Moved:
                Sound(_catalog.SoundMoveWav, "move");
                break;
        }
        _host.RedrawTitle();
    }

    /// <summary>Whether the action being handled is a press of the battle's virtual pad.</summary>
    private bool _virtualPressing;

    public bool HandleAction(GameAction action)
    {
        if (action == GameAction.None) return false;
        switch (Stage)
        {
            case GameStage.Publisher:
            case GameStage.Developer:
                if (action == GameAction.Start)
                {
                    Sound(_catalog.SoundConfirmWav, "confirm");
                    Play(GameStage.Title);
                    return true;
                }
                return false;

            case GameStage.Title:
                if (_host.SettingsOpen) return false;
                if (action is GameAction.Start or GameAction.Circle) { Attract.QueueConfirm(); return true; }
                if (action == GameAction.Up) { Attract.QueueMove(-1); return true; }
                if (action == GameAction.Down) { Attract.QueueMove(1); return true; }
                return false;

            case GameStage.Scene when _movie == null:
                if (action == GameAction.Start)
                {
                    if (_paused && _pauseHold > 0) return true;
                    Sound(_catalog.SoundPauseWav, "pause");
                    _paused = !_paused;
                    _pauseHold = _paused ? PauseHold : 0;
                    _audio.SetPaused("voice", _paused);
                    _host.SetPauseVisible(_paused);
                    return true;
                }
                if (_paused && _pauseHold == 0 && action == GameAction.Triangle)
                {
                    SkipCutscene();
                    return true;
                }
                return false;

            case GameStage.Prologue:
            case GameStage.Opening:
            case GameStage.Scene:
                if (action == GameAction.Start)
                {
                    if (_paused && _pauseHold > 0) return true;
                    Sound(_catalog.SoundPauseWav, "pause");
                    _paused = !_paused;
                    _pauseHold = _paused ? PauseHold : 0;
                    _audio.SetPaused("movie", _paused);
                    _host.SetPauseVisible(_paused);
                    return true;
                }
                if (_paused && _pauseHold == 0 && action == GameAction.Triangle)
                {
                    if (Stage == GameStage.Scene) MovieDone();
                    else Play(Next(Stage));
                    return true;
                }
                return false;

            case GameStage.Field:
                if (_host.SettingsOpen) return false;
                // An ended battle's last action is still playing: the field waits for it.
                if (_battleFinish != null)
                {
                    // The won battle's result screen takes the circle.
                    if (action == GameAction.Circle) Battle.Confirm();
                    return true;
                }
                if (Battle.Active)
                {
                    // A battle message that waits for the button takes it first.
                    if (action is GameAction.Cross or GameAction.Circle && Battle.Confirm()) return true;
                    // A tutorial that holds the pad (VPAD_ENEBLE) takes the commands itself: the battle reads only its pad.
                    if (Battle.VirtualPad && !_virtualPressing) return true;
                    // With R1 or R2 held the square, the triangle and the circle boost the party's first, second and third
                    // member (battleCtrlBoostPl, which battleCtrl asks before anything else).
                    if (Battle.BoostHeld && action is GameAction.Square or GameAction.Triangle or GameAction.Circle)
                    {
                        Battle.Boost(action == GameAction.Square ? 0 : action == GameAction.Triangle ? 1 : 2);
                        return true;
                    }
                    // While a member's technique plays its next key carries the combo on, and the cross ends it; otherwise
                    // the battle takes no command while it shows an action.
                    if (Battle.Busy)
                    {
                        if (Battle.ComboOpen)
                        {
                            if (action == GameAction.Square) Battle.Combo(1);
                            else if (action == GameAction.Triangle) Battle.Combo(2);
                            else if (action == GameAction.Circle) Battle.Combo(4);
                            else if (action == GameAction.Cross) Battle.EndCombo();
                        }
                        return action is GameAction.Square or GameAction.Triangle or GameAction.Circle or GameAction.Cross;
                    }
                    // The battle menu, while open, takes the pad (menuBatObjFree): down and up move its cursor, the circle
                    // chooses a row and the cross backs out to the command list.
                    // The Ether and Items Lists (WindowSPSelect): the pad moves the cursor across their two columns and
                    // down their rows, the circle takes an entry and the cross goes back to the menu.
                    if (Battle.ListOpen)
                    {
                        if (action == GameAction.Down) Battle.ListMove(0, 1);
                        else if (action == GameAction.Up) Battle.ListMove(0, -1);
                        else if (action == GameAction.Right) Battle.ListMove(1, 0);
                        else if (action == GameAction.Left) Battle.ListMove(-1, 0);
                        else if (action == GameAction.Circle) Battle.ListTake();
                        else if (action == GameAction.Triangle) Battle.ListDouble();
                        else if (action == GameAction.Cross) Battle.ListBack();
                        return action is GameAction.Down or GameAction.Up or GameAction.Left or GameAction.Right or GameAction.Circle or GameAction.Triangle or GameAction.Cross;
                    }
                    // The target cursor for a chosen ether or item (curTgtProc): the pad steps it between the units it may
                    // aim at, the circle uses the choice and the cross goes back to the list.
                    if (Battle.AimOpen)
                    {
                        if (action is GameAction.Right or GameAction.Down or GameAction.R1) Battle.AimMove(1);
                        else if (action is GameAction.Left or GameAction.Up or GameAction.L1) Battle.AimMove(-1);
                        else if (action == GameAction.Circle) Battle.AimTake();
                        else if (action == GameAction.Cross) Battle.AimBack();
                        return action is GameAction.Down or GameAction.Up or GameAction.Left or GameAction.Right or GameAction.L1 or GameAction.R1 or GameAction.Circle or GameAction.Cross;
                    }
                    // MOVE's place cursor (curPosProc): the pad steps it between the free places, the circle moves there
                    // and the cross goes back to the menu.
                    if (Battle.PlaceOpen)
                    {
                        if (action is GameAction.Right or GameAction.Down or GameAction.R1) Battle.PlaceMove(1);
                        else if (action is GameAction.Left or GameAction.Up or GameAction.L1) Battle.PlaceMove(-1);
                        else if (action == GameAction.Circle) Battle.PlaceTake();
                        else if (action == GameAction.Cross) Battle.PlaceBack();
                        return action is GameAction.Down or GameAction.Up or GameAction.Left or GameAction.Right or GameAction.L1 or GameAction.R1 or GameAction.Circle or GameAction.Cross;
                    }
                    if (Battle.MenuOpen)
                    {
                        if (action == GameAction.Down) Battle.MenuMove(1);
                        else if (action == GameAction.Up) Battle.MenuMove(-1);
                        else if (action == GameAction.Circle) Battle.MenuTake();
                        else if (action == GameAction.Cross) Battle.MenuBack();
                        return action is GameAction.Down or GameAction.Up or GameAction.Circle or GameAction.Cross;
                    }
                    // The command list's rows: the square for the first technique, the triangle for the second, the circle
                    // the back-pack weapon's (command 7), the cross the menu (manInput's state 1).
                    if (action == GameAction.Square) { Battle.ExecuteAction(BattleActionKind.Attack); return true; }
                    if (action == GameAction.Triangle) { Battle.ExecuteAction(BattleActionKind.Tech); return true; }
                    if (action == GameAction.Circle) { Battle.ExecuteAction(BattleActionKind.Weapon); return true; }
                    if (action == GameAction.Cross) { Battle.OpenMenu(); return true; }
                    if (action is GameAction.R1 or GameAction.L1) { Battle.CycleTarget(); return true; }
                    return false;
                }
                if (Poker.Active) { if (action == GameAction.Cross) { Poker.Close(); return true; } return false; }
                if (Xenocard.Active) { if (action == GameAction.Cross) { Xenocard.Close(); return true; } return false; }
                if (Arena.Active) { if (action == GameAction.Cross) { Arena.Close(); return true; } return false; }
                if (Slots.Active) { if (action == GameAction.Cross) { Slots.Close(); return true; } return false; }
                if (FieldMenu.ShopOpen)
                {
                    if (action is GameAction.Up or GameAction.Down) { FieldMenu.MoveShopCursor(action == GameAction.Up ? -1 : 1); return true; }
                    if (action is GameAction.Left or GameAction.Right) { FieldMenu.AdjustShopHorizontal(action == GameAction.Left ? -1 : 1); return true; }
                    if (action is GameAction.L1 or GameAction.R1) { FieldMenu.CycleShopCategory(action == GameAction.L1 ? -1 : 1); return true; }
                    if (action == GameAction.Circle) { FieldMenu.ChooseShop(); return true; }
                    if (action is GameAction.Cross or GameAction.Start) { FieldMenu.CloseShop(); return true; }
                    return true;
                }
                if (action is GameAction.Start or GameAction.Triangle)
                {
                    if (!FieldMenu.MenuOpen && (_field.Window is { Waiting: true } || _field.Menu is { Items.Count: > 0, Ended: false }))
                        return false;
                    Sound(_catalog.SoundPauseWav, "pause");
                    SetFieldMenuOpen(!FieldMenu.MenuOpen);
                    return true;
                }
                if (FieldMenu.MenuOpen)
                {
                    // The main menu's cursor walks its list; the circle chooses and the cross steps back out.
                    if (action is GameAction.Up or GameAction.Down) { FieldMenu.MoveCursor(action == GameAction.Up ? -1 : 1); return true; }
                    if (action == GameAction.Circle) { FieldMenu.Choose(); return true; }
                    if (action == GameAction.Cross) { FieldMenu.Back(); return true; }
                    if (action is GameAction.L1 or GameAction.R1) { FieldMenu.TurnMember(action == GameAction.L1 ? -1 : 1); return true; }
                    if (action == GameAction.Square) { FieldMenu.Square(); return true; }
                }
                return false;

            case GameStage.Continue:
                if (FieldMenu.MenuOpen)
                {
                    if (action is GameAction.Up or GameAction.Down) { FieldMenu.MoveCursor(action == GameAction.Up ? -1 : 1); return true; }
                    if (action == GameAction.Circle) { FieldMenu.Choose(); return true; }
                    if (action == GameAction.Cross) { FieldMenu.Back(); return true; }
                    return true;
                }
                if (action is GameAction.Start or GameAction.Circle or GameAction.Cross)
                {
                    Play(GameStage.Title);
                    return true;
                }
                return false;

            case GameStage.NewGame:
                if (action is GameAction.Start or GameAction.Circle or GameAction.Cross)
                {
                    Play(GameStage.Title);
                    return true;
                }
                return false;

            default:
                return false;
        }
    }

    public void Play(GameStage stage)
    {
        Stage = stage;
        StopMovie();
        _host.StopLogo();
        if (stage != GameStage.Scene)
        {
            StopSceneMusic();
            _script = null;
            _audio.Stop("voice");
            ShowSubtitle("", 0, 0, MessageLayout.DefaultLines);
        }
        StopBattleMusic();
        StopUmnMusic();
        _paused = false;
        _pauseHold = 0;
        _host.SetPauseVisible(false);
        FieldMenu.CloseAll();
        Battle.Cancel();
        _host.ApplyStageView(stage);
        switch (stage)
        {
            case GameStage.Publisher:
            case GameStage.Developer:
                if (_catalog.OpenLogoMovie((int)stage) is { } logoMovie) StartMovie(logoMovie);
                else _host.PlayLogo((int)stage);
                break;
            case GameStage.Title:
                Attract.Start();
                _host.RedrawTitle();
                break;
            case GameStage.Prologue:
            case GameStage.Opening:
                if (stage == GameStage.Prologue) _field.State.Reset();
                StartMovie(_catalog.OpenOpeningMovie(stage - GameStage.Prologue));
                break;
            case GameStage.Scene:
                Run(0);
                break;
            case GameStage.NewGame:
                _host.SetNoticeText("The story continues in a later version.");
                break;
            case GameStage.Continue:
                if (FieldMenu.SaveMenu != null && _field.Presentation != null)
                {
                    _host.ApplyStageView(GameStage.Field);
                    FieldMenu.OpenLoad(_field.State);
                    break;
                }
                if (LoadMostRecentSave()) break;
                _host.SetNoticeText("No saved game found.");
                break;
        }
    }

    public void Dispose()
    {
        StopMovie();
        _audio.Stop("voice");
        _host.StopLogo();
    }

    private void StartMovie(IMovie movie)
    {
        StopMovie();
        _movie = movie;
        _movieClock = 0;
        _movieLength = movie.Sound.Seconds;
        _movieShown = 0;
        _movieOver = false;
        if (movie.Sound.Pcm.Length > 0)
        {
            bool stereo = movie.Sound.Channels == 2 && _field.State.SoundStereo;
            byte[] pcm = movie.Sound.Channels == 2 && !_field.State.SoundStereo ? DownmixStereoToMono(movie.Sound.Pcm) : movie.Sound.Pcm;
            _audio.PlayPcm("movie", pcm, movie.Sound.SampleRate, stereo);
            _audio.SetPaused("movie", false);
        }
    }

    private static byte[] DownmixStereoToMono(byte[] stereoPcm16)
    {
        int frames = stereoPcm16.Length / 4;
        var mono = new byte[frames * 2];
        for (int i = 0; i < frames; i++)
        {
            short left = BitConverter.ToInt16(stereoPcm16, i * 4);
            short right = BitConverter.ToInt16(stereoPcm16, i * 4 + 2);
            short avg = (short)((left + right) >> 1);
            BitConverter.TryWriteBytes(mono.AsSpan(i * 2), avg);
        }
        return mono;
    }

    private void StopMovie()
    {
        _audio.Stop("movie");
        _audio.SetPaused("movie", false);
        _movie?.Dispose();
        _movie = null;
        _host.ClearMoviePicture();
        _movieClock = 0;
        _movieLength = 0;
        _movieShown = 0;
        _movieOver = false;
    }

    private void ShowSubtitle(string message, float windowX, float windowY, int maxLines)
    {
        message ??= "";
        if (message == _lastRawSubtitle && windowX == _lastSubtitleX && windowY == _lastSubtitleY && maxLines == _lastSubtitleLines)
            return;
        _lastRawSubtitle = message;
        _lastSubtitleX = windowX;
        _lastSubtitleY = windowY;
        _lastSubtitleLines = maxLines;
        if (message.Length == 0)
        {
            _subtitleText = "";
            _subtitleOverlay.ClearBitmapGlyphs();
            _stage.ShowWindowBox("", 0, 0);
            return;
        }
        var lines = MessageLayout.Layout(message, _catalog.SystemFont, MessageLayout.DefaultWidth, maxLines > 0 ? maxLines : MessageLayout.DefaultLines);
        _subtitleText = string.Join("\n", lines.Select(l => l.Text));
        MessageLayout.Present(_subtitleOverlay, "system_font", _systemFontAtlas, _catalog.SystemFont, lines, windowX, windowY);
        _stage.ShowWindowBox(message, (int)windowX, (int)windowY);
    }

    private bool LoadMostRecentSave()
    {
        int bestSlot = 0;
        DateTime bestTime = DateTime.MinValue;
        for (int slot = 1; slot <= FieldMenuSession.SaveSlots; slot++)
        {
            string path = SaveSlotPath(slot);
            if (!File.Exists(path)) continue;
            var written = File.GetLastWriteTimeUtc(path);
            if (written >= bestTime) { bestTime = written; bestSlot = slot; }
        }
        return bestSlot > 0 && LoadGame(bestSlot);
    }

    private static GameStage Next(GameStage stage) => stage switch
    {
        GameStage.Publisher => GameStage.Developer,
        GameStage.Developer => GameStage.Title,
        GameStage.Prologue => GameStage.Opening,
        GameStage.Opening => GameStage.Scene,
        _ => GameStage.NewGame,
    };

    private void Run(int index)
    {
        _scriptIndex = index;
        _eventMovies.Clear();
        _scriptWaiting = false;
        var natives = new Dictionary<string, Action<SceneScript, NativeCall>?>(StringComparer.Ordinal);
        _field.State.Bind(natives);
        natives["xeno/util/Runtime.setLocation(III)V"] = (_, call) => SetSceneLocation(call);
        // The opening's scripts voice themselves, and the session plays what they voice: the field's own player
        // cannot before a place is loaded, and the stage's own wrapper follows the binding it is given.
        natives["xeno/Sound.streamPlay(IIII)V"] = (scene, call) => scene.StartStream(new SceneStream(call.Ints[0], call.Ints[1], call.Ints[2], call.Ints[3]));
        natives["xeno/Sound.streamPlay(II)V"] = (scene, call) => scene.StartStream(new SceneStream(call.Ints[0], call.Ints[1], 127, 64));
        var scenePlace = _catalog.PlaceOfStage(_catalog.OpeningSceneNames[index]);
        _host.ShowSceneStage(scenePlace);
        StartSceneMusic(scenePlace);
        _stage.Bind(natives);
        using (var document = JsonDocument.Parse(_catalog.OpeningScenes[index]))
            _script = new SceneScript(document.RootElement, natives);
        _streamStarts = 0;
        _scriptFrame = false;
        _script.Start();
        _stage.Advance(_script.Tick);
        Follow();
    }

    private void Follow()
    {
        var script = _script!;
        if (script.StreamStarts != _streamStarts && script.Stream is { } stream)
        {
            _streamStarts = script.StreamStarts;
            float linear = Math.Clamp(stream.Volume / 127f, 0.0001f, 1f);
            float volumeDb = 20f * MathF.Log10(linear);
            if (!_catalog.PlayVoice(_audio, "voice", stream.Id, stream.Rate, volumeDb) && _scriptIndex >= 0)
                throw new InvalidOperationException($"Voice stream {stream.Id} is not installed.");
        }
        ShowSubtitle(script.Message, script.WindowX, script.WindowY, script.WindowLines);
        if (script.Movie is { } movie && _movie == null)
        {
            if (_catalog.OpenSceneMovie(movie.Name) is { } opened) StartMovie(opened);
            else if (_scriptIndex >= 0) throw new InvalidOperationException($"Movie {movie.Name} is not installed.");
            else { _script!.Finished(); Follow(); return; }
        }
        if (!script.Ended) return;
        if (script.Exit == new SceneExit(true, 1010, 0) && _scriptIndex == 0) Run(1);
        else if (script.Exit is { Event: true } nextEvent && RunEvent(nextEvent.Scene)) return;
        else if (script.Exit is { Event: false } place && _catalog.Place(place.Scene) != null) ShowField(place.Scene, place.Entrance);
        else if (script.Exit is { Event: false } masked && masked.Scene > 0xffff && _catalog.Place(masked.Scene & 0xffff) != null) ShowField(masked.Scene & 0xffff, masked.Entrance);
        else if (_currentEventId >= 3580)
        {
            SaveGame(3);
            Play(GameStage.NewGame);
            _host.SetNoticeText("Xenosaga Episode I: Der Wille zur Macht — FIN\nClear Data saved to Slot 3. Press Start or Circle to return to Title.");
        }
        else Play(GameStage.NewGame);
    }

    /// <summary>
    /// A scene's <c>Runtime.setLocation(number, entrance, load)</c> (0x2f7340). The retail keeps the number as the game's
    /// location (which the battle fights on) whether or not a place goes with it: SCE010B00 sets 36, the tutorial's
    /// battle map, before it jumps to its battle. Without a third word it changes the map the scene is drawn in to the
    /// one the number names (MapChange2): SCE01002 cuts between the control room and the ruins this way. A number that
    /// names a place of the field ends the scene there.
    /// </summary>
    private void SetSceneLocation(NativeCall call)
    {
        _field.State.SetLocation(call.Ints[0]);
        if (call.Ints[2] == 0) _stage.ChangeMap(_catalog.MapOfNumber(call.Ints[0]));
        if (_catalog.Place(call.Ints[0]) is null) return;
        if (_script is { } running) running.GoTo(new SceneExit(false, call.Ints[0], 0));
    }

    private bool RunEvent(int eventId)
    {
        var place = _catalog.Place(eventId | 0x10000000);
        if (place == null || place.Stage.Length == 0 || !_catalog.HasAsset($"script/{place.Stage}")) return false;
        _currentEventId = eventId;
        Stage = GameStage.Scene;
        _scriptIndex = -1;
        _host.ApplyStageView(GameStage.Scene);
        var natives = new Dictionary<string, Action<SceneScript, NativeCall>?>(StringComparer.Ordinal);
        _field.State.Bind(natives);
        natives["xeno/util/Runtime.setLocation(III)V"] = (_, call) => SetSceneLocation(call);
        _host.ShowSceneStage(place);
        StartSceneMusic(place);
        _stage.Bind(natives);
        using (var document = JsonDocument.Parse(_catalog.StageScript(place.Stage)))
            _script = new SceneScript(document.RootElement, natives);
        _streamStarts = 0;
        _scriptFrame = false;
        // The retail runs the event's list in order: its movies play before its script starts.
        _eventMovies.Clear();
        foreach (string movie in place.Movies) _eventMovies.Enqueue(movie);
        _scriptWaiting = true;
        PlayEventMovie();
        return true;
    }

    /// <summary>
    /// Plays the next of the event's movies that opens; with none left, starts the event's script.
    /// </summary>
    private void PlayEventMovie()
    {
        while (_eventMovies.TryDequeue(out string? name))
            if (_catalog.OpenSceneMovie(name) is { } opened)
            {
                StartMovie(opened);
                return;
            }
        _scriptWaiting = false;
        _script!.Start();
        _stage.Advance(_script.Tick);
        Follow();
    }

    private void ShowField(int place, int entrance)
    {
        FieldMenu.Withdraw();
        _script = null;
        _eventMovies.Clear();
        _scriptWaiting = false;
        _audio.Stop("voice");
        ShowSubtitle("", 0, 0, MessageLayout.DefaultLines);
        _paused = false;
        _pauseHold = 0;
        _host.SetPauseVisible(false);
        Stage = GameStage.Field;
        _field.OverlayOpen = false;
        _host.ShowFieldPlace(place, entrance);
        _host.ApplyStageView(GameStage.Field);
    }

    private void SkipCutscene()
    {
        if (_script == null) return;
        _paused = false;
        _pauseHold = 0;
        _host.SetPauseVisible(false);
        _audio.SetPaused("voice", false);
        _audio.Stop("voice");
        for (int ticks = 0; ticks < 15000 && !_script.Ended; ticks++)
        {
            if (_script.Movie != null) _script.Finished();
            _script.Advance();
        }
        if (_script.Ended) Follow();
    }

    private void MovieDone()
    {
        StopMovie();
        _paused = false;
        _pauseHold = 0;
        _host.SetPauseVisible(false);
        FieldMenu.CloseAll();
        Battle.Cancel();
        if (_scriptWaiting)
        {
            PlayEventMovie();
            return;
        }
        _script!.Finished();
        Follow();
    }

    /// <summary>The encounter the swirl is loading the battle of, and the frames it has left to load.</summary>
    private BattleTrigger? _swirlEncounter;
    private int _swirlLoading;

    /// <summary>
    /// The frames the swirl twists the field's last picture while the battle loads (entryPhase10 to entryPhase20): the
    /// longplay's swirl turns for 103 frames before it unwinds over the battle (876.3 s to 878.0 s).
    /// </summary>
    private const int SwirlLoadFrames = 103;

    /// <summary>Begins the battle with the encounter: its camera, its fighters and their stands on the field.</summary>
    private void StartBattle(BattleTrigger encounter)
    {
        _field.SetBattleCamera(true);
        Battle.Start(encounter, _field.State, _field.Place?.Id ?? 0);
        StartBattleMusic();
        if (_catalog.BattleModels() is { } battleModels)
            // Every fighter is passed, a model-less one as an empty model, so the field numbers them as the battle does.
            _field.StandBattle(Battle.Map, Battle.Light, Battle.Party.Concat(Battle.Enemies).Select(fighter =>
            {
                string model = fighter.CharacterId > 0 && fighter.CharacterId < battleModels.Length ? battleModels[fighter.CharacterId] : "";
                return (model, Battle.FighterBody(fighter, model), fighter.Place,
                    Battle.Party.Contains(fighter) ? MemberWeapons(fighter.CharacterId) : (IReadOnlyList<(string, int, bool)>)new List<(string, int, bool)>());
            }));
    }

    /// <summary>The weapons a party member carries: each one's model, the accessory it hangs on and whether it is drawn.</summary>
    private IReadOnlyList<(string Model, int Accessory, bool Drawn)> MemberWeapons(int characterId) =>
        _field.State.Units is { } units
            ? units.Weapons(characterId).Select(w => (_catalog.WeaponModel(w.Weapon) ?? "", w.Accessory, units.WeaponDrawn(w.Weapon))).Where(w => w.Item1.Length > 0).ToList()
            : new List<(string, int, bool)>();

    private void SetFieldOverlay(bool open)
    {
        _field.OverlayOpen = open;
        _host.SetFieldControl(!open && _field.HasControl);
    }

    private void SetFieldMenuOpen(bool open)
    {
        if (open)
        {
            SetFieldOverlay(true);
            FieldMenu.OpenMenu(_field.State, _field.Place?.Id ?? 0, _field.Place?.Map ?? "", id => _catalog.Place(id) != null);
        }
        else
        {
            FieldMenu.CloseMenu();
        }
    }

    private void OpenShop(int shopId)
    {
        SetFieldOverlay(true);
        FieldMenu.OpenShop(_field.State, shopId);
    }

    /// <summary>How the battle ended, kept until it has shown its last action.</summary>
    private (BattleOutcome Outcome, BattleTrigger Encounter, int PlaceId)? _battleFinish;

    private void OnBattleFinished(BattleOutcome outcome, BattleTrigger encounter, int placeId)
    {
        _battleFinish = (outcome, encounter, placeId);
    }

    private void LeaveBattle(BattleOutcome outcome, BattleTrigger encounter, int placeId)
    {
        StopBattleMusic();
        _field.LeaveBattle();
        _field.SetBattleCamera(false);
        SetFieldOverlay(false);
        if (outcome == BattleOutcome.Defeat)
        {
            Play(GameStage.Title);
            return;
        }
        if (outcome == BattleOutcome.Victory)
        {
            // The drones of place 241 carry mode bit 8 but stand in view and are met by touch: they fall like any other
            // (the longplay walks on past where they stood, 2117 s).
            if (encounter.Forced)
            {
                int nextEvent = BattleRules.PostBattleEvent(placeId);
                if (nextEvent > 0 && RunEvent(nextEvent)) return;
                if (_field.State.EvsReturn is { } ret && _catalog.Place(ret.Place) != null)
                {
                    ShowField(ret.Place, 1);
                    return;
                }
            }
            else
            {
                encounter.Source.Gone = true;
            }
        }
    }

    private void StartBattleMusic()
    {
        StopBattleMusic();
        if (_field.CreateAudioSandbox() is not { } sandbox) return;
        // dataSndMuLoad (OV01.OVL 0xa2e160): tables at 0xa424d0 (BATTLE1/2/3) and 0xa424e0 (JINGLE1/JINGLE2/null).
        bool finalBoss = Battle.Enemies.Any(e => e.CharacterId == 186);
        bool boss = !finalBoss && Battle.Enemies.Any(e => e.CharacterId is >= 151 and <= 185);
        string track = finalBoss ? "BATTLE3" : boss ? "BATTLE2" : "BATTLE1";
        string? jingle = finalBoss ? null : boss ? "JINGLE2" : "JINGLE1";
        if (_catalog.MusicSequence(track).Length == 0 || _catalog.SoundSet(track).Length == 0) return;
        var sets = new List<string> { track };
        var tracks = new List<PlaceMusicTrack> { new(track, true) };
        if (jingle != null) tracks.Add(new(jingle, false));
        _field.SetMusicPaused(true);
        _battleVictoryPlayed = false;
        _battleMusic = new RetailMusic(sandbox, _catalog, tracks, sets, _audio);
    }

    private void StopBattleMusic()
    {
        if (_battleMusic == null) return;
        _battleMusic.Dispose();
        _battleMusic = null;
        _battleVictoryPlayed = false;
        _field.SetMusicPaused(false);
    }

    private void UpdateUmnMusic(double delta)
    {
        if (FieldMenu.MailOpen)
        {
            if (_umnMusic == null && _field.CreateAudioSandbox() is { } sandbox
                && _catalog.MusicSequence(Installation.PlaceMusic.UmnTrack).Length > 0
                && _catalog.SoundSet(Installation.PlaceMusic.UmnTrack).Length > 0)
            {
                _field.SetMusicPaused(true);
                _umnMusic = new RetailMusic(
                    sandbox,
                    _catalog,
                    new[] { new PlaceMusicTrack(Installation.PlaceMusic.UmnTrack, true) },
                    new[] { Installation.PlaceMusic.UmnTrack },
                    _audio);
            }
            if (_umnMusic != null) _umnMusic.Stereo = _field.State.SoundStereo;
            _umnMusic?.Update(delta);
        }
        else if (_umnMusic != null)
        {
            StopUmnMusic();
        }
    }

    private void StopUmnMusic()
    {
        if (_umnMusic == null) return;
        _umnMusic.Dispose();
        _umnMusic = null;
        if (_battleMusic == null) _field.SetMusicPaused(false);
    }

    private void StartSceneMusic(FieldPlace? place)
    {
        StopSceneMusic();
        if (place == null || (place.Music.Count == 0 && place.SoundSets.Count == 0)) return;
        if (_field.CreateAudioSandbox() is not { } sandbox) return;
        _sceneMusic = new RetailMusic(sandbox, _catalog, place.Music, place.SoundSets, _audio);
    }

    private void StopSceneMusic()
    {
        if (_sceneMusic == null) return;
        _sceneMusic.Dispose();
        _sceneMusic = null;
    }

    private void PlaySceneEffect(int id, int volume)
    {
        int bank = id >> 16, number = id & 0xffff;
        if (bank >= 2)
        {
            _sceneMusic?.PlayEffect(bank - 2, number);
            return;
        }
        var wav = bank == 1 ? _catalog.FieldSound(number) : _catalog.SystemSound(number);
        if (wav.Length == 0) return;
        float linear = Math.Clamp(volume / 127f, 0.05f, 1f);
        _audio.PlayWav($"scene_sfx{id}", wav, 20f * MathF.Log10(linear));
    }

    private void Sound(byte[] wav, string name)
    {
        if (wav.Length > 0) _audio.PlayWav("sfx", wav);
        LastSound = name;
    }
}
