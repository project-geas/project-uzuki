// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Godot;
using Wol.Engine.Audio;
using Wol.Engine.Imaging;
using Wol.Engine.Install;
using Wol.Engine.Media;
using Wol.Engine.UI;
using Wol.Engine.World;
using Wol.Games.Saga.Runtime;
using Wol.Games.Saga2.Installation;
using Wol.Games.Saga2.Runtime;
using NumVector3 = System.Numerics.Vector3;

namespace Wol.Games.Saga2.Scenes.Title;

/// <summary>
/// Thin Godot host shell for Xenosaga Episode II's title screen, opening FMV, field map (<see cref="FieldMap"/>),
/// pause menu (<see cref="FieldMenu"/>), and combat (<see cref="BattleSession"/>) — modeled on Saga's
/// <c>TitleSequence</c> over <c>wol-engine</c>'s <see cref="IPortableFieldPresentation"/>, <see cref="IUIOverlay"/>,
/// <see cref="IAudioHost"/>, and <see cref="IMovie"/> contracts.
/// </summary>
public partial class TitleSequence : Control
{
    public enum Phase : byte { FadeIn, Menu, OpeningMovie, RunningScene }

    public static readonly string[] MenuItems = { "New Game", "Continue", "Settings" };

    private RetailContent _content = null!;
    private IAudioHost _audio = null!;
    private GodotUIOverlay _uiOverlay = null!;
    private SettingsDialog _settings = null!;
    private TextureRect _background = null!;
    private TextureRect _logo = null!;
    private TextureRect _moviePicture = null!;
    private AudioStreamPlayer _movieSound = null!;
    private ColorRect _fade = null!;
    private VBoxContainer _menuBox = null!;
    private Label[] _menuLabels = Array.Empty<Label>();
    private Label _subtitleLabel = null!;
    private Label _statusLabel = null!;
    private Label _hudLabel = null!;
    private TextureRect _screenOverlay = null!;
    private TextureRect _menuArtPreview = null!;

    private readonly GameState _gameState = new();
    private FieldMap _fieldMap = null!;
    private BattleSession _battle = null!;
    private FieldMenu _fieldMenu = null!;

    private SubViewportContainer? _titleBgViewportContainer;
    private IPortableFieldPresentation? _titleBgPresentation;
    private NumVector3 _titleBgCenter;
    private float _titleBgOrbit;

    private SubViewportContainer? _fieldViewportContainer;
    private IMovie? _movie;
    private Image? _movieImage;
    private ImageTexture? _movieTexture;
    private SubtitleScript? _movieSubtitles;
    private double _movieClock, _movieSoundPosition, _movieLength;
    private int _movieShown;
    private bool _movieOver;
    private float _fadeAlpha = 1f;
    private int _synopsisPage;
    private string _activeMenuStage3D = "";
    private readonly SceneStageState _menuStage3D = new();

    public Phase CurrentPhase { get; private set; } = Phase.FadeIn;
    public int SelectedIndex { get; private set; }
    public bool SettingsVisible => _settings.Visible;
    public bool FieldMenuOpen => _fieldMenu.IsOpen;
    public FieldMenu Menu => _fieldMenu;
    public FieldWindow DialogueWindow => _fieldMap.Window;
    public IReadOnlyList<FieldActor> FieldActors => _fieldMap.Actors;
    public RetailWalkmesh? ActiveWalkmesh => _fieldMap.Walkmesh;
    public BattleSession Battle => _battle;
    public SceneScript? ActiveScript => _fieldMap.Script;
    public GameState State => _gameState;
    public Vector3 PlayerPosition => _fieldMap.PlayerPosition;
    public string ActiveSubtitle => _subtitleLabel?.Text ?? "";
    public int MovieFramesShown => _movieShown;

    public override void _Ready()
    {
        _content = GetNode<RetailContent>("/root/RetailContent");
        SetAnchorsPreset(LayoutPreset.FullRect);

        var audioHost = new GodotAudioHost { Name = "AudioHost" };
        AddChild(audioHost);
        _audio = audioHost;

        _uiOverlay = new GodotUIOverlay { Name = "UIOverlay" };
        AddChild(_uiOverlay);
        _battle = new BattleSession(_uiOverlay);
        _battle.Finished += OnBattleFinished;
        _battle.SfxRequested += path =>
        {
            if (DisplayServer.GetName() != "headless")
                _content.Catalog.PlayArchiveAdx(_audio, "battle_sfx", path);
        };
        _fieldMenu = new FieldMenu(_uiOverlay);
        _fieldMenu.BattleRequested += () => StartBattle(new BattleEncounter("U-TIC Soldier", EnemyCount: 1, EnemyLevel: 1, AttackZone.B, AttackZone.C));
        _fieldMenu.EsBattleRequested += () => StartBattle(new BattleEncounter("A.M.W.S. Guard", EnemyCount: 1, EnemyLevel: 1, AttackZone.B, AttackZone.C, IsEsBattle: true));
        _fieldMenu.LeaderChanged += () =>
        {
            if (CurrentPhase == Phase.RunningScene)
            {
                _fieldMap.Show(_content, _gameState.CurrentPlaceId, 0, _audio);
                RefreshFieldHud();
            }
        };
        _fieldMenu.SynopsisRequested += ShowSynopsis;
        _fieldMenu.TabChanged += OnFieldMenuTabChanged;
        _fieldMenu.ReturnToTitleRequested += ReturnToTitle;

        _movieSound = new AudioStreamPlayer { Name = "MovieSound" };
        AddChild(_movieSound);

        AddChild(new ColorRect { Color = Colors.Black, AnchorRight = 1, AnchorBottom = 1 });

        _background = new TextureRect
        {
            Name = "TitleBackground",
            AnchorRight = 1,
            AnchorBottom = 1,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            Texture = _content.Installed ? _content.TitleBackground : null,
            Visible = false,
        };
        AddChild(_background);

        _fieldMap = new FieldMap { Name = "FieldMap", State = _gameState, Visible = false };
        if (DisplayServer.GetName() == "headless")
        {
            AddChild(_fieldMap);
        }
        else
        {
            _fieldViewportContainer = new SubViewportContainer
            {
                Name = "FieldViewportContainer",
                AnchorRight = 1,
                AnchorBottom = 1,
                Stretch = true,
                MouseFilter = MouseFilterEnum.Ignore,
                Visible = false,
            };
            var vp = new SubViewport
            {
                Name = "FieldViewport",
                Size = new Vector2I(1280, 720),
                RenderTargetUpdateMode = SubViewport.UpdateMode.Always,
            };
            vp.AddChild(_fieldMap);
            _fieldViewportContainer.AddChild(vp);
            AddChild(_fieldViewportContainer);
        }

        _logo = new TextureRect
        {
            Name = "TitleLogo",
            AnchorRight = 1,
            AnchorBottom = 1,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            Texture = _content.Installed ? _content.TitleLogo : null,
        };
        AddChild(_logo);

        _moviePicture = new TextureRect
        {
            Name = "MoviePicture",
            AnchorRight = 1,
            AnchorBottom = 1,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            Visible = false,
        };
        AddChild(_moviePicture);

        _menuBox = new VBoxContainer
        {
            Name = "Menu",
            AnchorLeft = 0.5f,
            AnchorRight = 0.5f,
            AnchorTop = 0.64f,
            AnchorBottom = 0.90f,
            OffsetLeft = -140,
            OffsetRight = 140,
            Alignment = BoxContainer.AlignmentMode.Center,
            Visible = false,
        };
        _menuBox.AddThemeConstantOverride("separation", 10);
        AddChild(_menuBox);

        _menuLabels = new Label[MenuItems.Length];
        for (int i = 0; i < MenuItems.Length; i++)
        {
            var label = new Label
            {
                Name = $"Item{i}",
                Text = MenuItems[i],
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            _menuLabels[i] = label;
            _menuBox.AddChild(label);
        }

        _subtitleLabel = new Label
        {
            Name = "Subtitle",
            AnchorLeft = 0.08f,
            AnchorRight = 0.92f,
            AnchorTop = 0.78f,
            AnchorBottom = 0.90f,
            HorizontalAlignment = HorizontalAlignment.Center,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            Text = "",
        };
        AddChild(_subtitleLabel);

        var statusStyle = new StyleBoxFlat
        {
            BgColor = new Color(0.03f, 0.06f, 0.16f, 0.72f),
            CornerRadiusTopLeft = 4,
            CornerRadiusTopRight = 4,
            CornerRadiusBottomLeft = 4,
            CornerRadiusBottomRight = 4,
            ContentMarginLeft = 10,
            ContentMarginRight = 10,
            ContentMarginTop = 3,
            ContentMarginBottom = 3,
        };
        _statusLabel = new Label
        {
            Name = "Status",
            AnchorLeft = 0.22f,
            AnchorRight = 0.78f,
            AnchorTop = 0.92f,
            AnchorBottom = 0.98f,
            HorizontalAlignment = HorizontalAlignment.Center,
            Text = "",
        };
        _statusLabel.AddThemeStyleboxOverride("normal", statusStyle);
        AddChild(_statusLabel);

        var hudStyle = new StyleBoxFlat
        {
            BgColor = new Color(0.04f, 0.08f, 0.24f, 0.80f),
            BorderColor = new Color(0.32f, 0.48f, 0.82f, 0.90f),
            BorderWidthLeft = 2,
            BorderWidthTop = 2,
            BorderWidthRight = 2,
            BorderWidthBottom = 2,
            CornerRadiusTopLeft = 6,
            CornerRadiusTopRight = 6,
            CornerRadiusBottomLeft = 6,
            CornerRadiusBottomRight = 6,
            ContentMarginLeft = 10,
            ContentMarginRight = 10,
            ContentMarginTop = 6,
            ContentMarginBottom = 6,
        };
        _hudLabel = new Label
        {
            Name = "FieldHud",
            AnchorLeft = 0.02f,
            AnchorRight = 0.56f,
            AnchorTop = 0.02f,
            AnchorBottom = 0.12f,
            Visible = false,
            Text = "",
        };
        _hudLabel.AddThemeStyleboxOverride("normal", hudStyle);
        AddChild(_hudLabel);

        _screenOverlay = new TextureRect
        {
            Name = "ScreenOverlay",
            AnchorRight = 1,
            AnchorBottom = 1,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            Visible = false,
        };
        AddChild(_screenOverlay);

        var previewLayer = new CanvasLayer { Name = "MenuArtLayer", Layer = 25 };
        AddChild(previewLayer);
        _menuArtPreview = new TextureRect
        {
            Name = "MenuArtPreview",
            AnchorLeft = 0.82f,
            AnchorRight = 0.98f,
            AnchorTop = 0.02f,
            AnchorBottom = 0.23f,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            Visible = false,
        };
        previewLayer.AddChild(_menuArtPreview);

        _fade = new ColorRect
        {
            Name = "Fade",
            Color = new Color(0, 0, 0, 1),
            AnchorRight = 1,
            AnchorBottom = 1,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        AddChild(_fade);

        _settings = new SettingsDialog { Name = "Settings" };
        AddChild(_settings);

        RefreshMenuHighlight();
        if (_content.Installed)
        {
            MountTitle3DBackground();
            _content.Catalog.PlayInstalledAudio(_audio, "title_bgm", "bgm_title", -4f);
        }
    }

    private void MountTitle3DBackground()
    {
        if (DisplayServer.GetName() == "headless") return;
        if (_content.Catalog.ReadTitleScene3D() is not { } scene3d) return;
        var model = RetailModel.Parse(scene3d.Pxy);
        var textures = new Dictionary<string, RasterImage>(StringComparer.Ordinal);
        var portableModel = model.ToPortableModel("E2_EVE02", scene3d.Txy, GodotInstallHost.Instance.Graphics, textures, worldScale: 0.01f);

        _titleBgViewportContainer = new SubViewportContainer
        {
            Name = "TitleBgViewportContainer",
            AnchorRight = 1,
            AnchorBottom = 1,
            Stretch = true,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        var vp = new SubViewport
        {
            Name = "TitleBgViewport",
            Size = new Vector2I(1280, 720),
            RenderTargetUpdateMode = SubViewport.UpdateMode.Always,
        };
        _titleBgViewportContainer.AddChild(vp);
        AddChild(_titleBgViewportContainer);
        MoveChild(_titleBgViewportContainer, _logo.GetIndex());

        PresentationFactory presentations = static name => new FieldScene { Name = name };
        var bgScene = presentations("TitleBg");
        vp.AddChild(bgScene.Node);
        _titleBgPresentation = new GodotPortableFieldPresentation(bgScene);

        var doc = new PortableFieldDocument
        {
            Models = new[] { portableModel },
            Objects = new[] { new PortableSceneObject("title_bg", 0, NumVector3.Zero, NumVector3.Zero, NumVector3.One, true) },
        };
        if (!_titleBgPresentation.LoadField(doc, textures))
        {
            GD.PrintErr($"MountTitle3DBackground: LoadField refused E2_EVE02 (surfaces={portableModel.Surfaces.Count}, textures={textures.Count})");
            _titleBgPresentation = null;
            return;
        }
        _titleBgPresentation.PrepareEnvironment();
        _titleBgPresentation.SetAmbientLight(new Rgba32(165, 184, 224, 255), true);
        _titleBgPresentation.PrepareDirectionalLight("Sun");
        _titleBgPresentation.SetDirectionalLight("Sun", new Rgba32(255, 250, 240, 255), NumVector3.Normalize(new NumVector3(0.4f, -0.7f, 0.5f)), true);
        _titleBgPresentation.CameraScriptMode = true;
        _titleBgPresentation.SetCameraPerspective(50f, 0.05f, 5000f);

        _titleBgCenter = (model.BoundsMin + model.BoundsMax) * 0.005f;
        _titleBgPresentation.SetCameraTransform(_titleBgCenter + new NumVector3(0f, 0.4f, 1.8f), _titleBgCenter, NumVector3.UnitY);
    }

    public override void _ExitTree() => StopMovie();

    private void StartMovie(IMovie movie)
    {
        StopMovie();
        _movie = movie;
        _movieClock = 0;
        _movieSoundPosition = 0;
        _movieLength = movie.Sound.Seconds;
        _movieShown = 0;
        _movieOver = false;
        _moviePicture.Visible = true;
        _background.Visible = false;
        _logo.Visible = false;
        _audio.Stop("title_bgm");
        if (movie.Sound.Pcm.Length > 0 && movie.Sound.SampleRate > 0)
        {
            _movieSound.StreamPaused = false;
            _movieSound.Stream = new AudioStreamWav
            {
                Format = AudioStreamWav.FormatEnum.Format16Bits,
                MixRate = movie.Sound.SampleRate,
                Stereo = movie.Sound.Channels == 2,
                Data = movie.Sound.Pcm,
            };
            _movieSound.Play();
        }
    }

    private void StopMovie()
    {
        if (_movieSound != null)
        {
            _movieSound.Stop();
            _movieSound.Stream = null;
            _movieSound.StreamPaused = false;
        }
        _movie?.Dispose();
        _movie = null;
        if (_moviePicture != null) _moviePicture.Visible = false;
        _movieClock = 0;
        _movieSoundPosition = 0;
        _movieLength = 0;
        _movieShown = 0;
        _movieOver = false;
    }

    public override void _Process(double delta)
    {
        if ((CurrentPhase == Phase.FadeIn || CurrentPhase == Phase.Menu) && _titleBgPresentation != null)
        {
            _titleBgOrbit += (float)delta * 0.15f;
            _titleBgPresentation.SetCameraTransform(
                _titleBgCenter + new NumVector3(MathF.Sin(_titleBgOrbit) * 1.8f, 0.4f, MathF.Cos(_titleBgOrbit) * 1.8f),
                _titleBgCenter,
                NumVector3.UnitY);
        }

        if (CurrentPhase == Phase.FadeIn)
        {
            _fadeAlpha = Math.Max(0f, _fadeAlpha - (float)delta * 1.5f);
            _fade.Color = new Color(0, 0, 0, _fadeAlpha);
            if (_fadeAlpha <= 0f)
            {
                CurrentPhase = Phase.Menu;
                _menuBox.Visible = true;
            }
            return;
        }

        if (CurrentPhase == Phase.OpeningMovie)
        {
            if (Input.IsActionJustPressed("ps_start"))
            {
                SkipOpeningMovie();
                return;
            }

            StepMovie(delta);
            if (_movieSubtitles != null)
                _subtitleLabel.Text = _movieSubtitles.TextAt(_movieClock);
            return;
        }

        if (CurrentPhase == Phase.RunningScene)
        {
            if (_screenOverlay.Visible)
            {
                if (_synopsisPage > 0)
                {
                    if (Input.IsActionJustPressed("ps_right") && _synopsisPage < 22) ShowSynopsis(_synopsisPage + 1);
                    else if (Input.IsActionJustPressed("ps_left") && _synopsisPage > 1) ShowSynopsis(_synopsisPage - 1);
                }
                if (Input.IsActionJustPressed("ps_cross") || Input.IsActionJustPressed("ps_circle") || Input.IsActionJustPressed("ps_triangle"))
                    HideScreenOverlay();
                return;
            }
            _fieldMap.OverlayOpen = _battle.Active || _fieldMenu.IsOpen;
            if (_battle.Active)
            {
                _battle.Step3D((float)delta);
                return;
            }

            if (Input.IsActionJustPressed("ps_triangle"))
            {
                ToggleFieldMenu();
                return;
            }

            if (_fieldMenu.IsOpen) return;

            if (Input.IsActionJustPressed("ps_circle"))
            {
                _fieldMap.ConfirmDialogueOrInteract();
                SyncFieldLabels();
            }

            float x = (Input.IsActionPressed("ps_right") ? 1f : 0f) - (Input.IsActionPressed("ps_left") ? 1f : 0f);
            float z = (Input.IsActionPressed("ps_down") ? 1f : 0f) - (Input.IsActionPressed("ps_up") ? 1f : 0f);
            if (x != 0f || z != 0f) _fieldMap.MovePlayer(new Vector2(x, z), (float)delta);

            if (_fieldMap.PendingBattle is { } encounter)
            {
                _fieldMap.ClearPendingBattle();
                StartBattle(encounter);
                return;
            }

            if (_fieldMap.PendingJump is { } jump)
            {
                _fieldMap.ClearPendingJump();
                EnterFieldPlace(jump.PlaceId, jump.Entrance);
                return;
            }

            SyncFieldLabels();
            return;
        }

        if (_settings.Visible) return;

        if (Input.IsActionJustPressed("ps_up")) MoveSelection(-1);
        else if (Input.IsActionJustPressed("ps_down")) MoveSelection(1);
        else if (Input.IsActionJustPressed("ps_circle") || Input.IsActionJustPressed("ps_start")) ConfirmSelection();
    }

    public void MovePlayer(Vector2 input, float deltaSeconds)
    {
        if (CurrentPhase != Phase.RunningScene || _battle.Active || _fieldMenu.IsOpen) return;
        _fieldMap.MovePlayer(input, deltaSeconds);
    }

    public bool InteractWithNearestActor()
    {
        if (CurrentPhase != Phase.RunningScene || _battle.Active || _fieldMenu.IsOpen) return false;
        bool ok = _fieldMap.InteractWithNearestActor();
        SyncFieldLabels();
        return ok;
    }

    public void ToggleFieldMenu()
    {
        if (CurrentPhase != Phase.RunningScene || _battle.Active) return;
        if (_fieldMenu.IsOpen) _fieldMenu.Close();
        else _fieldMenu.Open(_gameState, _content.GlobalRoot, _content.Catalog.LoadBattleData());
        _fieldMap.OverlayOpen = _fieldMenu.IsOpen;
    }

    public string SaveSlotPath(int slot) => Path.Combine(_content.GlobalRoot, "saves", $"slot{slot}.json");

    public bool SaveGame(int slot)
    {
        if (slot is < 1 or > 3) return false;
        _gameState.SaveToFile(SaveSlotPath(slot));
        _statusLabel.Text = $"Saved to Slot {slot}.";
        return true;
    }

    public bool LoadGame(int slot)
    {
        if (slot is < 1 or > 3) return false;
        if (!_gameState.LoadFromFile(SaveSlotPath(slot))) return false;
        _menuBox.Visible = false;
        _audio.Stop("title_bgm");
        EnterFieldPlace(_gameState.CurrentPlaceId);
        _statusLabel.Text = $"Loaded Slot {slot} (Place {_gameState.CurrentPlaceId}).";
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

    public void StartBattle(BattleEncounter encounter)
    {
        if (CurrentPhase != Phase.RunningScene) return;
        _fieldMap.OverlayOpen = true;
        _battle.Start(encounter, _gameState, _content.Catalog.LoadBattleData());
        if (DisplayServer.GetName() != "headless")
        {
            _audio.Stop("field_bgm");
            _content.Catalog.PlayArchiveAdx(_audio, "battle_bgm", RetailCatalog.BattleBgmPath(encounter));
            if (_fieldMap.ResetFieldPresentation("BattleStage") is { } battlePres)
            {
                _battle.Stage3D(
                    _content.Catalog,
                    battlePres,
                    GodotInstallHost.Instance.Graphics,
                    _fieldMap.Place?.Map ?? "E2_KML01",
                    _fieldMap.Core.PlayerPosition);
            }
        }
        SyncFieldLabels();
    }

    private void OnBattleFinished(BattleOutcome outcome)
    {
        _audio.Stop("battle_bgm");
        _fieldMap.OverlayOpen = _fieldMenu.IsOpen;
        if (outcome == BattleOutcome.Victory)
        {
            _fieldMap.Core.NotifyBattleVictory();
            if (DisplayServer.GetName() != "headless")
            {
                _content.Catalog.PlayArchiveAdx(_audio, "fanfare", "sound/adx/fanfale01.adx");
                _fieldMap.Show(_content, _gameState.CurrentPlaceId, 0, _audio);
            }
            _statusLabel.Text = $"Victory! Party EXP: {_gameState.Party[0].Exp}";
        }
        else if (outcome == BattleOutcome.Escaped)
        {
            if (DisplayServer.GetName() != "headless")
                _fieldMap.Show(_content, _gameState.CurrentPlaceId, 0, _audio);
            _statusLabel.Text = "Escaped from battle.";
        }
        else
        {
            _statusLabel.Text = "Party defeated.";
            ShowGameOver();
        }
        RefreshFieldHud();
    }

    public void ReturnToTitle()
    {
        StopMovie();
        _audio.Stop("movie_audio");
        _audio.Stop("field_bgm");
        _audio.Stop("battle_bgm");
        if (_fieldMenu.IsOpen) _fieldMenu.Close();
        _fieldMap.Visible = false;
        if (_fieldViewportContainer != null) _fieldViewportContainer.Visible = false;
        if (_titleBgViewportContainer != null) _titleBgViewportContainer.Visible = true;
        _background.Visible = false;
        _logo.Texture = _gameState.ActiveDisc == 2 && _content.TitleLogoDisc2 != null
            ? _content.TitleLogoDisc2
            : _content.TitleLogo;
        _logo.Visible = true;
        _menuBox.Visible = true;
        _hudLabel.Visible = false;
        CurrentPhase = Phase.Menu;
        _subtitleLabel.Text = "";
        _statusLabel.Text = "";
        RefreshMenuHighlight();
    }

    private void StepMovie(double delta)
    {
        if (_movie == null)
        {
            _movieClock += delta;
            if (_movieSubtitles != null && _movieSubtitles.Cues.Count > 0 && _movieClock >= _movieSubtitles.Cues[^1].EndSeconds + 1.0)
                SkipOpeningMovie();
            return;
        }

        if (_movieSound.Playing)
        {
            double heard = _movieSound.GetPlaybackPosition() + AudioServer.GetTimeSinceLastMix();
            if (heard > _movieSoundPosition) _movieSoundPosition = heard;
            _movieClock = _movieSoundPosition;
        }
        else
        {
            _movieClock += delta;
        }

        int wanted = Math.Max(0, (int)Math.Floor(_movieClock * _movie.FrameRate));
        while (_movieShown <= wanted)
        {
            if (_movie.TryReadPicture(out var picture) && picture is { } frame)
            {
                _movieShown++;
                if (_movieTexture == null || _movieTexture.GetWidth() != frame.Width || _movieTexture.GetHeight() != frame.Height)
                {
                    _movieImage = Image.CreateEmpty(frame.Width, frame.Height, false, Image.Format.Rgb8);
                    _movieTexture = ImageTexture.CreateFromImage(_movieImage);
                    _moviePicture.Texture = _movieTexture;
                }
                _movieImage!.SetData(frame.Width, frame.Height, false, Image.Format.Rgb8, frame.Rgb);
                _movieTexture.Update(_movieImage);
                continue;
            }
            _movieOver = true;
            break;
        }

        if (_movieOver && (!_movieSound.Playing || _movieClock >= _movieLength))
            SkipOpeningMovie();
    }

    public void MoveSelection(int delta)
    {
        if (CurrentPhase != Phase.Menu || _settings.Visible) return;
        SelectedIndex = (SelectedIndex + delta + MenuItems.Length) % MenuItems.Length;
        RefreshMenuHighlight();
    }

    public void ConfirmSelection()
    {
        if (CurrentPhase != Phase.Menu || _settings.Visible) return;
        switch (SelectedIndex)
        {
            case 0:
                StartNewGame();
                break;
            case 1:
                if (!LoadMostRecentSave()) _statusLabel.Text = "No saved data found.";
                break;
            case 2:
                _settings.Open();
                break;
        }
    }

    public void StartNewGame()
    {
        _gameState.ResetForNewGame();
        _menuBox.Visible = false;
        _audio.Stop("title_bgm");
        _movieSubtitles = _content.Catalog.Subtitles("s010100");
        if (_movieSubtitles != null)
        {
            if (DisplayServer.GetName() != "headless")
            {
                var movie = _content.Catalog.OpenSceneMoviePlayer("s010100", maxBytes: 8 * 1024 * 1024, allowTranscode: true);
                if (movie != null) StartMovie(movie);
            }
            _movieClock = 0;
            CurrentPhase = Phase.OpeningMovie;
            _statusLabel.Text = "Opening FMV (s010100) — Press Start to skip";
            return;
        }
        EnterFieldPlace(_gameState.CurrentPlaceId);
    }

    public void SkipOpeningMovie()
    {
        if (CurrentPhase != Phase.OpeningMovie) return;
        StopMovie();
        _audio.Stop("movie_audio");
        _movieSubtitles = null;
        _subtitleLabel.Text = "";
        EnterFieldPlace(_gameState.CurrentPlaceId);
    }

    public void EnterFieldPlace(int placeId, int entrance = 1)
    {
        if (placeId >= 8000 && _gameState.ActiveDisc == 1)
        {
            _gameState.ActiveDisc = 2;
            ShowDiscChange();
        }
        CurrentPhase = Phase.RunningScene;
        _fadeAlpha = 0f;
        _fade.Color = new Color(0, 0, 0, 0);
        if (_titleBgViewportContainer != null) _titleBgViewportContainer.Visible = false;
        if (_fieldViewportContainer != null) _fieldViewportContainer.Visible = true;
        _background.Visible = false;
        _logo.Visible = false;
        _fieldMap.Visible = true;
        _fieldMap.Show(_content, placeId, entrance, _audio);
        if (_fieldMap.BackdropJpegBytes is { } backdropJpg)
        {
            var bgImg = new Image();
            if (bgImg.LoadJpgFromBuffer(backdropJpg) == Error.Ok)
            {
                _background.Texture = ImageTexture.CreateFromImage(bgImg);
                _background.Visible = true;
                if (_fieldViewportContainer?.GetChildOrNull<SubViewport>(0) is { } svp)
                    svp.TransparentBg = true;
            }
        }
        else if (_fieldViewportContainer?.GetChildOrNull<SubViewport>(0) is { } svp)
        {
            svp.TransparentBg = false;
        }
        SyncFieldLabels();
    }

    public void ShowDiscChange() { _synopsisPage = 0; _screenOverlay.Texture = _content.DiskChangeScreen; _screenOverlay.Visible = true; }
    public void ShowGameOver() { _synopsisPage = 0; _screenOverlay.Texture = _content.GameOverScreen; _screenOverlay.Visible = true; }
    public void ShowEnding() { _synopsisPage = 0; _screenOverlay.Texture = _content.EndingScreen; _screenOverlay.Visible = true; }
    public void ShowSynopsis(int page)
    {
        int clamped = Math.Clamp(page, 1, 22);
        string key = $"synopsis_{clamped:D2}";
        if (!_content.HasAsset(key)) return;
        _synopsisPage = clamped;
        _screenOverlay.Texture = _content.LoadTexture(key);
        _screenOverlay.Visible = true;
        _statusLabel.Text = $"Story Synopsis {clamped}/22 — Left/Right to page, Cancel to close";
    }
    public void HideScreenOverlay() { _synopsisPage = 0; _screenOverlay.Visible = false; }

    private void SyncFieldLabels()
    {
        bool engineBoxVisible = DisplayServer.GetName() != "headless" && _fieldMap.Window.Open;
        _subtitleLabel.Text = engineBoxVisible ? "" : _fieldMap.SubtitleMessage;
        if (_fieldMap.StatusMessage.Length > 0)
            _statusLabel.Text = _fieldMap.StatusMessage;
        if (!_fieldMenu.IsOpen && _menuArtPreview is { } preview)
        {
            if (_battle.Active && _content.UiBattleSheet != null)
            {
                preview.Texture = _content.UiBattleSheet;
                preview.Visible = true;
            }
            else if (engineBoxVisible && _content.UiTalkSheet != null)
            {
                preview.Texture = _content.UiTalkSheet;
                preview.Visible = true;
            }
            else
            {
                preview.Visible = false;
            }
        }
        if (!_fieldMenu.IsOpen && !_battle.Active && _fieldMap.Core.PendingMenuChoices.Count > 0)
        {
            _fieldMap.OverlayOpen = true;
            _fieldMenu.ShowScriptChoices(
                _fieldMap.SubtitleMessage.Length > 0 ? _fieldMap.SubtitleMessage : "Choose an option:",
                _fieldMap.Core.PendingMenuChoices,
                idx =>
                {
                    _fieldMap.OverlayOpen = false;
                    _fieldMap.Core.SelectMenuChoice(idx);
                    SyncFieldLabels();
                });
        }
        RefreshFieldHud();
    }

    private void OnFieldMenuTabChanged(string tab, int page)
    {
        if (DisplayServer.GetName() != "headless")
        {
            string wantedStage = tab == "skills" ? "skills" : (string.IsNullOrEmpty(tab) ? "" : "menu");
            if (wantedStage != _activeMenuStage3D)
            {
                if (wantedStage.Length > 0)
                {
                    string pxy = wantedStage == "skills" ? "yosikawa/skillmdl/skil.pxy" : "yosikawa/model/back.pxy";
                    string txy = wantedStage == "skills" ? "yosikawa/skillmdl/skil.txy" : "yosikawa/model/back.txy";
                    var pres = _fieldMap.ResetFieldPresentation(wantedStage == "skills" ? "SkillGridStage" : "CampMenuStage");
                    _activeMenuStage3D = _menuStage3D.ShowStandaloneModel(_content.Catalog, pxy, txy, pres, GodotInstallHost.Instance.Graphics)
                        ? wantedStage
                        : "";
                }
                else
                {
                    _activeMenuStage3D = "";
                    if (CurrentPhase == Phase.RunningScene)
                        _fieldMap.Show(_content, _gameState.CurrentPlaceId, 0, _audio);
                }
            }
        }

        if (_menuArtPreview == null) return;
        if (tab == "citizens" && DisplayServer.GetName() != "headless")
        {
            int cid = Math.Clamp(page * 8 + 1, 1, 50);
            var img = _content.Catalog.ReadPsmt8Xtx($"iwase/img/citizen/c{cid:D2}.xtx", GodotInstallHost.Instance.Graphics);
            if (img != null)
            {
                var gImg = Image.CreateFromData(img.Width, img.Height, false, Image.Format.Rgba8, img.Pixels);
                _menuArtPreview.Texture = ImageTexture.CreateFromImage(gImg);
                _menuArtPreview.Visible = true;
                return;
            }
        }
        else if (tab == "segments" && DisplayServer.GetName() != "headless")
        {
            int sid = Math.Clamp(page * 8, 0, 17);
            var img = _content.Catalog.ReadPsmt8Xtx($"iwase/img/item/item{sid:D2}.xtx", GodotInstallHost.Instance.Graphics);
            if (img != null)
            {
                var gImg = Image.CreateFromData(img.Width, img.Height, false, Image.Format.Rgba8, img.Pixels);
                _menuArtPreview.Texture = ImageTexture.CreateFromImage(gImg);
                _menuArtPreview.Visible = true;
                return;
            }
        }
        else if (tab == "tutorials")
        {
            int umnIdx = (page % 8) + 1;
            if (_content.Catalog.ReadSet0($"yosikawa/umn{umnIdx}.jpg") is { } jpg)
            {
                var gImg = new Image();
                if (gImg.LoadJpgFromBuffer(jpg) == Error.Ok)
                {
                    _menuArtPreview.Texture = ImageTexture.CreateFromImage(gImg);
                    _menuArtPreview.Visible = true;
                    return;
                }
            }
        }
        _menuArtPreview.Visible = false;
    }

    private void RefreshFieldHud()
    {
        if (_hudLabel == null) return;
        _hudLabel.Visible = CurrentPhase == Phase.RunningScene;
        if (!_hudLabel.Visible) return;
        string party = string.Join(" | ", _gameState.Party.Take(3).Select(p => $"{p.Name} {p.Hp}/{p.MaxHp}"));
        string loc = RetailCatalog.LocationNameForMap(_fieldMap.Place?.Map ?? "", _content.Catalog.LoadBattleData());
        string placeTag = loc.Length > 0 ? $"{loc} (#{_gameState.CurrentPlaceId})" : $"Place {_gameState.CurrentPlaceId}";
        _hudLabel.Text = $"{placeTag} (Disc {_gameState.ActiveDisc})  •  Boost {_gameState.BoostGauge}/300  •  {_gameState.Gold} G\n{party}";
    }

    private void RefreshMenuHighlight()
    {
        for (int i = 0; i < _menuLabels.Length; i++)
        {
            _menuLabels[i].Text = i == SelectedIndex ? $"> {MenuItems[i]} <" : MenuItems[i];
            _menuLabels[i].Modulate = i == SelectedIndex ? Colors.White : new Color(0.65f, 0.72f, 0.85f, 1f);
        }
    }
}
