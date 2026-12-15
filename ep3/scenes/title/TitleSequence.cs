// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Godot;
using Wol.Engine.Audio;
using Wol.Engine.Display;
using Wol.Engine.Install;
using Wol.Engine.UI;
using Wol.Engine.World;
using Wol.Games.Saga.Runtime;
using Wol.Games.Saga3.Installation;
using Wol.Games.Saga3.Runtime;

namespace Wol.Games.Saga3.Scenes.Title;

/// <summary>
/// Xenosaga Episode III title screen and live game host: presents the retail animated background
/// (<c>mov/titlebg1.sfd</c> / <c>mnu/titlebg.png</c>), title logo (<c>mnu/us/title1.png</c>), title BGM
/// (<c>snd/adx/A01.adx</c>) and CRI ADX UI sounds through <see cref="IAudioHost"/>, opens the shared
/// <see cref="SettingsDialog"/>, plays the opening FMV (<c>mov/s000300.sfd</c>) with synchronized
/// <see cref="SubtitleScript"/> captions, and enters 3D Field Place 1010 with Shion, Save Point, patrolling
/// encounters, live Field HUD, CTB / E.S. Battle, Skill Line, Shop, and HaKox minigame.
/// </summary>
public partial class TitleSequence : Control, ISceneHost
{
    public enum Phase : byte { FadeIn, Menu, OpeningMovie, RunningScene }

    public static readonly string[] MenuItems = { "New Game", "Continue", "Extra", "Settings" };

    private RetailContent _content = null!;
    private IAudioHost _audio = null!;
    private IScreenOverlay _screenOverlay = null!;
    private IUIOverlay _uiOverlay = null!;
    private FieldHost? _fieldHost;
    private GameSession _session = null!;
    private SettingsDialog _settings = null!;
    private TextureRect _background = null!;
    private VideoStreamPlayer _titleVideo = null!;
    private VideoStreamPlayer _openingVideo = null!;
    private TextureRect _logo = null!;
    private ColorRect _fade = null!;
    private VBoxContainer _menuBox = null!;
    private Label[] _menuLabels = Array.Empty<Label>();
    private TextureRect[] _menuGlowBars = Array.Empty<TextureRect>();
    private PanelContainer _hudPanel = null!;
    private Label _hudLabel = null!;
    private PanelContainer _dialoguePanel = null!;
    private Label _dialogueLabel = null!;
    private Label _subtitleLabel = null!;
    private Label _statusLabel = null!;

    private readonly TitleAttractState _titleAttract = new();
    private int _titleBgVariant = 1;
    private SceneScript? _activeScript;
    private IFieldPresentation? _fieldPresentation;
    private SubViewportContainer? _fieldViewportContainer;
    private SubViewport? _fieldViewport;
    private Node3D? _fieldRoot;
    private Node3D? _battleRoot;
    private Node3D? _cutsceneRoot;
    private Node3D? _playerNode;
    private Node3D? _savePointNode;
    private Node3D? _breakableNode;
    private Node3D? _patrolEnemyNode;
    private bool _savePointHealed;
    private Vector3 _patrolOrigin;
    private float _patrolClock;
    private float _encounterCooldown;
    private float _doorCooldown;
    private Camera3D? _fieldCamera;
    private RetailWalkmesh? _walkmesh;
    private SubtitleScript? _movieSubtitles;
    private double _movieClock;
    private float _fadeAlpha = 1f;

    public Phase CurrentPhase { get; private set; } = Phase.FadeIn;
    public int SelectedIndex { get; private set; }
    public bool SettingsVisible => _settings.Visible;
    public bool ExtraVisible => _session.ExtraMenu.IsOpen;
    public SceneScript? ActiveScript => _activeScript;
    public GameState State => _session.State;
    public string ActiveSubtitle => _subtitleLabel?.Text ?? "";
    public bool AnyOverlayActive => _session.AnyOverlayActive;

    public override void _Ready()
    {
        _content = GetNode<RetailContent>("/root/RetailContent");
        SetAnchorsPreset(LayoutPreset.FullRect);

        var audioHost = new GodotAudioHost { Name = "AudioHost" };
        AddChild(audioHost);
        _audio = audioHost;

        var screenOverlay = new GodotScreenOverlay { Name = "ScreenOverlay" };
        AddChild(screenOverlay);
        _screenOverlay = screenOverlay;

        var uiOverlay = new GodotUIOverlay { Name = "UIOverlay" };
        AddChild(uiOverlay);
        _uiOverlay = uiOverlay;

        _session = new GameSession(_content.Catalog, _uiOverlay, _audio, _screenOverlay);
        _session.ExtraMenu.MovieRequested += _ => StartNewGame();
        _session.FieldMenu.BattleRequested += () => BeginBattle(BattleRules.StoryBosses[0]);
        _session.FieldMenu.EsBattleRequested += () => BeginBattle(BattleRules.StoryBosses[1]);
        _session.AreaTravel.DestinationSelected += placeId => OnExitRequested(new SceneExit(false, placeId, 0));
        _session.AreaTravel.BossSelected += BeginBattle;

        _session.Battle.Finished += outcome =>
        {
            UnmountBattle3D();
            _encounterCooldown = 3.0f;
            _statusLabel.Text = $"Battle ended: {outcome} • Gold {State.Gold} G • DB {State.UnlockedDatabase.Count}";
            RefreshHud();
        };
        _session.Shop.Closed += () => { _statusLabel.Text = $"Left Supply Shop • Gold {State.Gold} G"; RefreshHud(); };
        _session.Skills.Closed += () => { _statusLabel.Text = "Updated Skill Line."; RefreshHud(); };
        _session.Equipment.Closed += () => { _statusLabel.Text = "Updated Equipment."; RefreshHud(); };
        _session.Database.Closed += () => { _statusLabel.Text = $"U.M.N. Database ({State.UnlockedDatabase.Count} entries)."; RefreshHud(); };
        _session.Segments.Closed += () => { _statusLabel.Text = $"Segment File ({State.UnlockedSegments.Count} decoded)."; RefreshHud(); };
        _session.Hakox.Finished += cleared => _statusLabel.Text = cleared ? $"HaKox Stage Cleared in {_session.Hakox.Moves} moves!" : "Exited HaKox.";
        _session.Cutscene.Started += MountCutscene3D;
        _session.Cutscene.Finished += name =>
        {
            UnmountCutscene3D();
            _statusLabel.Text = $"Cutscene {name} completed.";
        };

        AddChild(new ColorRect { Color = Colors.Black, AnchorRight = 1, AnchorBottom = 1 });

        _background = new TextureRect
        {
            Name = "TitleBackground",
            AnchorRight = 1,
            AnchorBottom = 1,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            Texture = _content.Installed ? _content.TitleBackground : null,
        };
        AddChild(_background);

        _titleVideo = new VideoStreamPlayer
        {
            Name = "TitleVideo",
            AnchorRight = 1,
            AnchorBottom = 1,
            Expand = true,
            Loop = true,
            Visible = false,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        AddChild(_titleVideo);

        _logo = new TextureRect
        {
            Name = "TitleOverlay",
            AnchorRight = 1,
            AnchorBottom = 1,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            Texture = _content.Installed ? _content.TitleOverlay : null,
        };
        AddChild(_logo);

        _openingVideo = new VideoStreamPlayer
        {
            Name = "OpeningVideo",
            AnchorRight = 1,
            AnchorBottom = 1,
            Expand = true,
            Visible = false,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _openingVideo.Finished += SkipOpeningMovie;
        AddChild(_openingVideo);

        _menuBox = new VBoxContainer
        {
            Name = "Menu",
            AnchorLeft = 0.5f,
            AnchorRight = 0.5f,
            AnchorTop = 0.71f,
            AnchorBottom = 0.92f,
            OffsetLeft = -140,
            OffsetRight = 140,
            Alignment = BoxContainer.AlignmentMode.Center,
            Visible = false,
        };
        _menuBox.AddThemeConstantOverride("separation", 4);
        AddChild(_menuBox);

        AtlasTexture? glowAtlas = null;
        if (_content.Installed && _content.TitleObjects != null)
        {
            glowAtlas = new AtlasTexture
            {
                Atlas = _content.TitleObjects,
                Region = new Rect2(0, 54, 64, 16),
            };
        }

        _menuLabels = new Label[MenuItems.Length];
        _menuGlowBars = new TextureRect[MenuItems.Length];
        for (int i = 0; i < MenuItems.Length; i++)
        {
            var row = new Control
            {
                Name = $"Row{i}",
                CustomMinimumSize = new Vector2(280, 30),
            };
            var glow = new TextureRect
            {
                Name = $"Glow{i}",
                AnchorRight = 1,
                AnchorBottom = 1,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.Scale,
                Texture = glowAtlas,
                Modulate = new Color(0.55f, 0.85f, 1.0f, 0.85f),
                Visible = false,
            };
            row.AddChild(glow);
            _menuGlowBars[i] = glow;

            var label = new Label
            {
                Name = $"Item{i}",
                AnchorRight = 1,
                AnchorBottom = 1,
                Text = MenuItems[i].ToUpperInvariant(),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            label.AddThemeConstantOverride("outline_size", 5);
            label.AddThemeColorOverride("font_outline_color", Colors.Black);
            label.AddThemeFontSizeOverride("font_size", 19);
            _menuLabels[i] = label;
            row.AddChild(label);
            _menuBox.AddChild(row);
        }

        _hudPanel = new PanelContainer
        {
            Name = "FieldHud",
            AnchorLeft = 0.02f,
            AnchorRight = 0.46f,
            AnchorTop = 0.02f,
            AnchorBottom = 0.16f,
            Visible = false,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _hudLabel = new Label
        {
            Name = "FieldHudText",
            Text = "",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        };
        _hudPanel.AddChild(_hudLabel);
        AddChild(_hudPanel);

        _dialoguePanel = new PanelContainer
        {
            Name = "DialogueWindow",
            AnchorLeft = 0.08f,
            AnchorRight = 0.92f,
            AnchorTop = 0.72f,
            AnchorBottom = 0.90f,
            Visible = false,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _dialogueLabel = new Label
        {
            Name = "DialogueText",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Text = "",
        };
        _dialogueLabel.AddThemeFontSizeOverride("font_size", 20);
        _dialoguePanel.AddChild(_dialogueLabel);
        AddChild(_dialoguePanel);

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

        _statusLabel = new Label
        {
            Name = "Status",
            AnchorLeft = 0.05f,
            AnchorRight = 0.95f,
            AnchorTop = 0.91f,
            AnchorBottom = 0.98f,
            HorizontalAlignment = HorizontalAlignment.Center,
            Text = "",
        };
        AddChild(_statusLabel);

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
        _titleAttract.Start();
        StartTitleMedia();
    }

    private void StartTitleMedia()
    {
        if (!_content.Installed || DisplayServer.GetName() == "headless") return;
        _content.Catalog.PlaySet0Audio(_audio, "bgm_title", "snd/adx/A01.adx", volumeDb: -6f);
        if (_content.Catalog.EnsureMovieOgv($"titlebg{_titleBgVariant}") is { } ogvPath)
        {
            _titleVideo.Stream = new VideoStreamTheora { File = ogvPath };
            _titleVideo.Visible = true;
            _titleVideo.Play();
        }
    }

    public override void _ExitTree()
    {
        StopMovie();
        _titleVideo?.Stop();
        _audio?.Stop("bgm_title");
        _audio?.Stop("bgm_battle");
        if (_fieldPresentation is Node presentationNode && GodotObject.IsInstanceValid(presentationNode) && !presentationNode.IsInsideTree())
            presentationNode.Free();
        _fieldPresentation = null;
    }

    public override void _Process(double delta)
    {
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
            _movieClock += delta;
            if (_movieSubtitles != null)
                _subtitleLabel.Text = _movieSubtitles.TextAt(_movieClock);
            if (Input.IsActionJustPressed("ps_start"))
                SkipOpeningMovie();
            return;
        }

        if (CurrentPhase == Phase.RunningScene && _activeScript != null)
        {
            if (_session.Cutscene.Active)
            {
                _session.Cutscene.Advance(delta);
                _subtitleLabel.Text = _session.Cutscene.ActiveSubtitle;
                if (Input.IsActionJustPressed("ps_start"))
                    _session.Cutscene.Skip();
                return;
            }

            if (!AnyOverlayActive)
            {
                _activeScript.Advance();
                if (_fieldHost != null)
                {
                    _fieldHost.Defocus.Present(_screenOverlay);
                    bool showDialogue = _fieldHost.Window.Open && !string.IsNullOrEmpty(_fieldHost.Window.Text);
                    _dialoguePanel.Visible = showDialogue;
                    if (showDialogue)
                    {
                        _dialogueLabel.Text = _fieldHost.Window.Text;
                        if (Input.IsActionJustPressed("ps_circle"))
                            _fieldHost.Window.Press(FieldWindow.ConfirmKey);
                        return;
                    }
                }
                UpdateFieldMovement((float)delta);
                UpdatePatrolEnemy((float)delta);
                if (Input.IsActionJustPressed("ps_square"))
                    TryVaporizeBreakable();
                if (Input.IsActionJustPressed("ps_circle"))
                    TryInteract();
                if (Input.IsActionJustPressed("ps_triangle"))
                    _session.FieldMenu.Open(State, System.IO.Path.Combine(_content.GlobalRoot, "saves"));
            }
            return;
        }

        if (_settings.Visible) return;

        if (_titleAttract.StepFrame() == TitleAttractState.StepResult.AttractTimeout)
        {
            _titleBgVariant = (_titleBgVariant % 3) + 1;
            _titleAttract.Start();
            StartTitleMedia();
        }

        if (Input.IsActionJustPressed("ps_up")) MoveSelection(-1);
        else if (Input.IsActionJustPressed("ps_down")) MoveSelection(1);
        else if (Input.IsActionJustPressed("ps_circle") || Input.IsActionJustPressed("ps_start")) ConfirmSelection();
    }

    private void StopMovie()
    {
        if (_openingVideo != null)
        {
            _openingVideo.Stop();
            _openingVideo.Visible = false;
        }
        _audio?.Stop("movie_audio");
        _movieSubtitles = null;
        _movieClock = 0;
    }

    public void MoveSelection(int delta)
    {
        if (CurrentPhase != Phase.Menu || _settings.Visible) return;
        _titleAttract.ResetIdleAndLockout();
        SelectedIndex = (SelectedIndex + delta + MenuItems.Length) % MenuItems.Length;
        RefreshMenuHighlight();
        _content.Catalog.PlayInstalledAudio(_audio, "ui_cursor", "se_cursor");
    }

    public void ConfirmSelection()
    {
        if (CurrentPhase != Phase.Menu || _settings.Visible) return;
        switch (SelectedIndex)
        {
            case 0:
                _content.Catalog.PlayInstalledAudio(_audio, "ui_confirm", "se_confirm");
                StartNewGame();
                break;
            case 1:
            {
                string saveRoot = System.IO.Path.Combine(_content.GlobalRoot, "saves");
                int slot = GameState.LatestSaveSlot(saveRoot);
                if (slot > 0 && State.LoadSlot(saveRoot, slot))
                {
                    _content.Catalog.PlayInstalledAudio(_audio, "ui_confirm", "se_confirm");
                    _menuBox.Visible = false;
                    _titleVideo.Stop();
                    _titleVideo.Visible = false;
                    _audio.Stop("bgm_title");
                    EnterOpeningField();
                }
                else
                {
                    _content.Catalog.PlayInstalledAudio(_audio, "ui_cancel", "se_error");
                    _statusLabel.Text = "No saved data found.";
                }
                break;
            }
            case 2:
                _content.Catalog.PlayInstalledAudio(_audio, "ui_confirm", "se_confirm");
                _session.ExtraMenu.Open();
                break;
            case 3:
                _content.Catalog.PlayInstalledAudio(_audio, "ui_confirm", "se_confirm");
                _settings.Open();
                break;
        }
    }

    public void CloseExtraMenu() => _session.ExtraMenu.Close();

    public void StartNewGame()
    {
        State.ResetForNewGame();
        _menuBox.Visible = false;
        _titleVideo.Stop();
        _titleVideo.Visible = false;
        _audio.Stop("bgm_title");
        _movieSubtitles = _content.Catalog.Subtitles("s000300");
        _movieClock = 0;
        if (_movieSubtitles != null)
        {
            if (DisplayServer.GetName() != "headless")
            {
                if (_content.Catalog.EnsureMovieOgv("s000300", maxSeconds: 30) is { } ogvPath)
                {
                    _openingVideo.Stream = new VideoStreamTheora { File = ogvPath };
                    _openingVideo.Visible = true;
                    _openingVideo.Play();
                }
                var sfd = _content.Catalog.OpenSceneMovie("s000300", maxBytes: 4 * 1024 * 1024);
                if (sfd != null && sfd.AudioAdx.Length >= 20)
                {
                    var decoded = AdxAudio.Decode(sfd.AudioAdx);
                    _audio.PlayPcm("movie_audio", decoded.Pcm, decoded.SampleRate, decoded.Channels == 2);
                }
            }
            CurrentPhase = Phase.OpeningMovie;
            _statusLabel.Text = "Opening FMV (s000300) — Press Start to skip";
            return;
        }
        EnterOpeningField();
    }

    public void SkipOpeningMovie()
    {
        if (CurrentPhase != Phase.OpeningMovie) return;
        StopMovie();
        _subtitleLabel.Text = "";
        EnterOpeningField();
    }

    private void EnterOpeningField()
    {
        CurrentPhase = Phase.RunningScene;
        if (_fieldPresentation == null)
        {
            PresentationFactory presentations = static name => new FieldScene { Name = name };
            _fieldPresentation = presentations("Field");
        }
        if (_content.Installed && _content.Place(State.CurrentPlaceId) is { ScriptAsset.Length: > 0 } place)
        {
            using var doc = JsonDocument.Parse(_content.StageScript(place.Id));
            _fieldHost = new FieldHost(State, _content.Catalog, _audio,
                onMessage: _ => { },
                onExit: OnExitRequested);
            _activeScript = new SceneScript(doc.RootElement, _fieldHost);
            _activeScript.Start();
            MountField3D(place);
            _hudPanel.Visible = DisplayServer.GetName() != "headless";
            RefreshHud();
            _statusLabel.Text = $"Place {place.Id} ({place.Map}) — {_activeScript.Flows.Count} flows • △ Menu • □ Vaporizer • ○ Interact";
        }
    }

    private void MountField3D(FieldPlace place)
    {
        if (DisplayServer.GetName() == "headless" || string.IsNullOrWhiteSpace(place.Map)) return;
        byte[]? mapBytes = _content.Catalog.ReadSet0($"mdl/map/cf/{place.Map}.map");
        if (mapBytes == null) return;

        var pack = XpPack.Unpack(mapBytes);
        var model = RetailModel.Parse(pack.Get("pxy"));

        if (_fieldViewportContainer == null)
        {
            _fieldViewportContainer = new SubViewportContainer
            {
                Name = "FieldViewportContainer",
                AnchorRight = 1,
                AnchorBottom = 1,
                Stretch = true,
            };
            _fieldViewport = new SubViewport { Name = "FieldViewport", Size = new Vector2I(1280, 720), RenderTargetUpdateMode = SubViewport.UpdateMode.Always };
            _fieldViewportContainer.AddChild(_fieldViewport);
            AddChild(_fieldViewportContainer);
            MoveChild(_fieldViewportContainer, _hudPanel.GetIndex());
        }

        if (_fieldRoot != null && GodotObject.IsInstanceValid(_fieldRoot))
        {
            _fieldRoot.GetParent()?.RemoveChild(_fieldRoot);
            _fieldRoot.Free();
        }
        _fieldRoot = new Node3D { Name = $"Place_{place.Id}" };
        _fieldViewport!.AddChild(_fieldRoot);
        var env = new Godot.Environment
        {
            BackgroundMode = Godot.Environment.BGMode.Color,
            BackgroundColor = new Color(0.05f, 0.08f, 0.14f, 1f),
            AmbientLightSource = Godot.Environment.AmbientSource.Color,
            AmbientLightColor = Colors.White,
            AmbientLightEnergy = 0.85f,
        };
        _fieldRoot.AddChild(new WorldEnvironment { Environment = env });
        var graphics = GodotInstallHost.Instance.Graphics;
        _fieldRoot.AddChild(FieldMap.BuildNode(model, pack.Contains("txy") ? pack.Get("txy") : null, graphics));
        _fieldRoot.AddChild(new DirectionalLight3D { RotationDegrees = new Vector3(-35, 25, 0), LightEnergy = 1.15f });

        _walkmesh = pack.Contains("id") && pack.Get("id").Length >= 44 ? RetailWalkmesh.Parse(pack.Get("id")) : null;

        var center = new Vector3(
            (model.BoundsMin.X + model.BoundsMax.X) * 0.5f * FieldMap.WorldScale,
            (model.BoundsMin.Y + model.BoundsMax.Y) * 0.5f * FieldMap.WorldScale,
            (model.BoundsMin.Z + model.BoundsMax.Z) * 0.5f * FieldMap.WorldScale);
        if (_walkmesh != null && _walkmesh.Triangles.Length > 0)
        {
            var sp = _walkmesh.SpawnPoint();
            center = new Vector3(sp.X, sp.Y, sp.Z);
        }

        // Spawn player character (use a character mesh with valid triangles)
        _playerNode = new Node3D { Name = "Player_Shion", Position = center };
        if (TryBuildCharacterNode(graphics, "mdl/chr/pc/C3shion00.chr", "mdl/chr/cfn/C3brealm00.chr") is { } playerMesh)
            _playerNode.AddChild(playerMesh);
        _fieldRoot.AddChild(_playerNode);

        // Spawn Save Point (mdl/obj/Save_P.chr) cleanly on the walkmesh near Shion
        _savePointNode = null;
        if (TryBuildCharacterNode(graphics, "mdl/obj/Save_P.chr") is { } saveMesh)
        {
            Vector3 savePos = center + new Vector3(2.2f, 0, -2.5f);
            if (_walkmesh != null && _walkmesh.SampleFloorY(savePos.X, savePos.Z, out float sy))
                savePos.Y = sy;
            _savePointNode = new Node3D { Name = "SavePoint", Position = savePos };
            _savePointNode.AddChild(saveMesh);
            _fieldRoot.AddChild(_savePointNode);
            _savePointHealed = false;
        }

        // Spawn a retail breakable field container (mdl/obj/item001.chr) that Shion can destroy with [□] vaporizer
        _breakableNode = null;
        if (TryBuildCharacterNode(graphics, "mdl/obj/item001.chr") is { } itemMesh)
        {
            Vector3 cratePos = center + new Vector3(1.6f, 0.25f, -4.8f);
            if (_walkmesh != null && _walkmesh.SampleFloorY(cratePos.X, cratePos.Z, out float cy))
                cratePos.Y = cy + 0.2f;
            _breakableNode = new Node3D { Name = "BreakableContainer", Position = cratePos, Scale = new Vector3(2.2f, 2.2f, 2.2f) };
            _breakableNode.AddChild(itemMesh);
            _fieldRoot.AddChild(_breakableNode);
        }

        // Spawn patrolling retail enemy model (mdl/ene/mac002.chr)
        _patrolEnemyNode = null;
        if (TryBuildCharacterNode(graphics, "mdl/ene/mac002.chr", "mdl/chr/cfn/C3brealm00.chr") is { } enemyMesh)
        {
            _patrolOrigin = center + new Vector3(-2.8f, 0, -4.5f);
            if (_walkmesh != null && _walkmesh.SampleFloorY(_patrolOrigin.X, _patrolOrigin.Z, out float ey))
                _patrolOrigin.Y = ey;
            _patrolEnemyNode = new Node3D { Name = "FieldEnemy", Position = _patrolOrigin };
            _patrolEnemyNode.AddChild(enemyMesh);
            _fieldRoot.AddChild(_patrolEnemyNode);
        }

        _fieldCamera = new Camera3D { Position = center + new Vector3(0, 2.0f, 3.8f), Near = 0.1f, Far = 20000f, Current = true };
        _fieldRoot.AddChild(_fieldCamera);
        _fieldCamera.LookAt(center + new Vector3(0, 1.15f, -3.5f), Vector3.Up);
        _background.Visible = false;
        _logo.Visible = false;
    }

    private Node3D? TryBuildCharacterNode(IPs2GraphicsLayout graphics, params string[] archivePaths)
    {
        foreach (string path in archivePaths)
        {
            if (_content.Catalog.ReadSet0(path) is not { } bytes) continue;
            var pack = XpPack.Unpack(bytes);
            if (!pack.Contains("pxy")) continue;
            var model = RetailModel.Parse(pack.Get("pxy"));
            if (model.TotalTriangles <= 0) continue;
            return FieldMap.BuildNode(model, pack.Contains("txy") ? pack.Get("txy") : null, graphics);
        }
        return null;
    }

    public void BeginBattle(BattleEncounter encounter)
    {
        _dialoguePanel.Visible = false;
        _subtitleLabel.Text = "";
        if (_content.Installed && _content.HasAsset("script/battle/HOS_B05"))
        {
            using var batDoc = JsonDocument.Parse(_content.BattleScript("HOS_B05"));
            var batHost = new FieldHost(State, _content.Catalog, DisplayServer.GetName() == "headless" ? null : _audio);
            var batScript = new SceneScript(batDoc.RootElement, batHost);
            batScript.Start();
        }
        MountBattle3D(encounter);
        _session.Battle.Start(encounter, State);
    }

    public void ExecuteBattleAction(string actionId) => _session.Battle.Execute(actionId);

    private void MountBattle3D(BattleEncounter encounter)
    {
        if (DisplayServer.GetName() == "headless" || _fieldViewport == null) return;
        _content.Catalog.PlaySet0Audio(_audio, "bgm_battle", encounter.EsMechBattle ? "snd/adx/B02.adx" : "snd/adx/B01.adx", volumeDb: -6f);

        if (_fieldRoot != null) _fieldRoot.Visible = false;
        if (_battleRoot != null && GodotObject.IsInstanceValid(_battleRoot))
        {
            _battleRoot.GetParent()?.RemoveChild(_battleRoot);
            _battleRoot.Free();
        }
        _battleRoot = new Node3D { Name = "BattleArena" };
        _fieldViewport.AddChild(_battleRoot);

        var env = new Godot.Environment
        {
            BackgroundMode = Godot.Environment.BGMode.Color,
            BackgroundColor = new Color(0.04f, 0.08f, 0.18f, 1f),
            AmbientLightSource = Godot.Environment.AmbientSource.Color,
            AmbientLightColor = Colors.White,
            AmbientLightEnergy = 1.25f,
        };
        _battleRoot.AddChild(new WorldEnvironment { Environment = env });
        _battleRoot.AddChild(new DirectionalLight3D { RotationDegrees = new Vector3(-35, 25, 0), LightEnergy = 1.4f });
        _battleRoot.AddChild(new OmniLight3D { Position = new Vector3(0, 6f, 1f), OmniRange = 35f, LightEnergy = 2.4f, LightColor = new Color(0.85f, 0.94f, 1f) });

        var graphics = GodotInstallHost.Instance.Graphics;
        if (_content.Catalog.ReadSet0("mdl/map/bat/BSP_B01.map") is { } mapBytes)
        {
            var pack = XpPack.Unpack(mapBytes);
            _battleRoot.AddChild(FieldMap.BuildNode(RetailModel.Parse(pack.Get("pxy")), pack.Contains("txy") ? pack.Get("txy") : null, graphics));
        }

        // Party / E.S. Mech formation on near side facing retail enemies / boss mech on far side
        if (encounter.EsMechBattle)
        {
            string[] partyMechs = { "mdl/rob/pcr/M3dinah01.chr", "mdl/rob/pcr/M3asher01.chr" };
            for (int i = 0; i < partyMechs.Length; i++)
            {
                if (TryBuildCharacterNode(graphics, partyMechs[i]) is { } mech)
                {
                    mech.Position = new Vector3((i - 0.5f) * 10f, 0, 14f);
                    _battleRoot.AddChild(mech);
                }
            }
            if (TryBuildCharacterNode(graphics, "mdl/rob/npr/M3npcr07.chr") is { } bossMech)
            {
                bossMech.Position = new Vector3(0, 0, -14f);
                bossMech.RotationDegrees = new Vector3(0, 180, 0);
                _battleRoot.AddChild(bossMech);
            }
            var esCam = new Camera3D { Position = new Vector3(18f, 14f, 30f), Near = 0.2f, Far = 20000f, Current = true };
            _battleRoot.AddChild(esCam);
            esCam.LookAt(new Vector3(0, 6f, 0), Vector3.Up);
            return;
        }

        var activeParty = State.ActiveParty().ToArray();
        for (int i = 0; i < activeParty.Length; i++)
        {
            if (TryBuildCharacterNode(graphics, activeParty[i].ModelPath, "mdl/chr/cfn/C3brealm00.chr") is { } hero)
            {
                hero.Position = new Vector3((i - 1) * 1.9f, 0, 2.8f);
                hero.RotationDegrees = new Vector3(0, 180, 0);
                _battleRoot.AddChild(hero);
            }
        }
        for (int i = 0; i < Math.Clamp(encounter.EnemyCount, 1, 3); i++)
        {
            if (TryBuildCharacterNode(graphics, "mdl/ene/mac002.chr", "mdl/chr/cfn/C3brealm00.chr") is { } foe)
            {
                foe.Position = new Vector3((i - 0.5f) * 2.4f, 0, -3.2f);
                _battleRoot.AddChild(foe);
            }
        }

        var cam = new Camera3D { Position = new Vector3(3.4f, 2.1f, 6.8f), Near = 0.1f, Far = 20000f, Current = true };
        _battleRoot.AddChild(cam);
        cam.LookAt(new Vector3(-0.2f, 1.0f, -1.0f), Vector3.Up);
    }

    private void UnmountBattle3D()
    {
        _audio?.Stop("bgm_battle");
        if (_battleRoot != null && GodotObject.IsInstanceValid(_battleRoot))
        {
            _battleRoot.GetParent()?.RemoveChild(_battleRoot);
            _battleRoot.Free();
        }
        _battleRoot = null;
        if (_fieldRoot != null) _fieldRoot.Visible = true;
        if (_fieldCamera != null) _fieldCamera.Current = true;
    }

    private void MountCutscene3D(string cutsceneName)
    {
        if (DisplayServer.GetName() == "headless" || _fieldViewport == null) return;
        var pkg = _session.Cutscene.CurrentPackage;
        if (pkg == null || pkg.Models.Count == 0) return;

        if (_fieldRoot != null) _fieldRoot.Visible = false;
        UnmountCutscene3D(restoreField: false);
        _cutsceneRoot = new Node3D { Name = $"Cutscene_{cutsceneName}" };
        _fieldViewport.AddChild(_cutsceneRoot);

        var env = new Godot.Environment
        {
            BackgroundMode = Godot.Environment.BGMode.Color,
            BackgroundColor = new Color(0.03f, 0.05f, 0.10f, 1f),
            AmbientLightSource = Godot.Environment.AmbientSource.Color,
            AmbientLightColor = Colors.White,
            AmbientLightEnergy = 1.0f,
        };
        _cutsceneRoot.AddChild(new WorldEnvironment { Environment = env });
        _cutsceneRoot.AddChild(new DirectionalLight3D { RotationDegrees = new Vector3(-35, 30, 0), LightEnergy = 1.25f });

        var graphics = GodotInstallHost.Instance.Graphics;
        int mounted = 0;
        for (int i = 0; i < pkg.Models.Count && mounted < 6; i++)
        {
            var model = RetailModel.Parse(pkg.Models[i].Data);
            if (model.TotalTriangles <= 0) continue;
            byte[]? txy = i < pkg.Textures.Count ? pkg.Textures[i].Data : null;
            var node = FieldMap.BuildNode(model, txy, graphics);
            node.Position = new Vector3((mounted - 2.5f) * 1.6f, 0f, 0f);
            _cutsceneRoot.AddChild(node);
            mounted++;
        }

        var cam = new Camera3D { Position = new Vector3(0f, 1.8f, 5.5f), Near = 0.1f, Far = 20000f, Current = true };
        _cutsceneRoot.AddChild(cam);
        cam.LookAt(new Vector3(0f, 1.2f, 0f), Vector3.Up);
    }

    private void UnmountCutscene3D(bool restoreField = true)
    {
        if (_cutsceneRoot != null && GodotObject.IsInstanceValid(_cutsceneRoot))
        {
            _cutsceneRoot.GetParent()?.RemoveChild(_cutsceneRoot);
            _cutsceneRoot.Free();
        }
        _cutsceneRoot = null;
        if (restoreField)
        {
            if (_fieldRoot != null) _fieldRoot.Visible = true;
            if (_fieldCamera != null) _fieldCamera.Current = true;
        }
    }

    private void UpdateFieldMovement(float delta)
    {
        if (_doorCooldown > 0f) _doorCooldown = Math.Max(0f, _doorCooldown - delta);
        if (_savePointNode != null) _savePointNode.RotateY(delta * 1.4f);
        if (_playerNode == null || _fieldCamera == null) return;
        float x = (Input.IsActionPressed("ps_right") ? 1f : 0f) - (Input.IsActionPressed("ps_left") ? 1f : 0f);
        float z = (Input.IsActionPressed("ps_down") ? 1f : 0f) - (Input.IsActionPressed("ps_up") ? 1f : 0f);
        if (x == 0f && z == 0f) return;
        var dir = new Vector3(x, 0, z).Normalized();
        var move = dir * (delta * 6f);
        var nextPos = _playerNode.Position + move;
        if (_walkmesh != null && _walkmesh.Triangles.Length > 0)
        {
            if (_walkmesh.SampleFloorY(nextPos.X, nextPos.Z, out float floorY))
                nextPos.Y = floorY;
            else
                return;
        }
        _playerNode.Position = nextPos;
        _playerNode.Rotation = new Vector3(0, MathF.Atan2(dir.X, dir.Z), 0);

        // Trigger retail .id door zones (section 0x02) to transition between connected field places
        if (_walkmesh != null && _doorCooldown <= 0f)
        {
            foreach (var tr in _walkmesh.Triggers)
            {
                if (tr.SectionType != 0x02) continue;
                float dx = nextPos.X - tr.Center.X;
                float dz = nextPos.Z - tr.Center.Z;
                if (dx * dx + dz * dz <= MathF.Max(1.5f, tr.Radius) * MathF.Max(1.5f, tr.Radius))
                {
                    int nextPlace = State.CurrentPlaceId == 1010 ? 1020 : 1010;
                    if (_content.Place(nextPlace) != null)
                    {
                        _doorCooldown = 2.0f;
                        OnExitRequested(new SceneExit(false, nextPlace, tr.ZoneIndex));
                        return;
                    }
                }
            }
        }
        // Apply .id camera zone offset when inside a retail camera volume (sections 0x06 / 0x07)
        var camOffset = new Vector3(0, 2.0f, 3.8f);
        if (_walkmesh != null)
        {
            foreach (var cz in _walkmesh.CameraZones)
            {
                float dx = nextPos.X - cz.Center.X;
                float dz = nextPos.Z - cz.Center.Z;
                if (dx * dx + dz * dz <= cz.Radius * cz.Radius)
                {
                    camOffset = new Vector3(0, 2.4f, 4.4f);
                    break;
                }
            }
        }
        _fieldCamera.Position = _playerNode.Position + camOffset;
        _fieldCamera.LookAt(_playerNode.Position + new Vector3(0, 1.15f, -3.5f), Vector3.Up);

        if (_savePointNode != null && _playerNode.Position.DistanceTo(_savePointNode.Position) < 2.2f)
        {
            if (!_savePointHealed)
            {
                _session.RestorePartyAtSavePoint();
                _savePointHealed = true;
                _content.Catalog.PlayInstalledAudio(_audio, "ui_confirm", "se_confirm");
                RefreshHud();
            }
            _statusLabel.Text = "Save Point (HP/EP Restored!) — Press △ to Save or ○ for Menu";
        }
        else
        {
            _savePointHealed = false;
            if (_walkmesh?.FindTriggerAt(nextPos.X, nextPos.Z) is { } zone)
                _statusLabel.Text = $"Place {State.CurrentPlaceId} • {(zone.SectionType == 0x02 ? "Door" : "Event")} Trigger #{zone.ZoneIndex} (○ Interact)";
        }
    }

    private void TryVaporizeBreakable()
    {
        if (_playerNode == null || _breakableNode == null || !GodotObject.IsInstanceValid(_breakableNode)) return;
        if (_playerNode.Position.DistanceTo(_breakableNode.Position) > 6.5f) return;
        _breakableNode.QueueFree();
        _breakableNode = null;
        State.Gold += 100;
        State.AddItem("Med Kit S", 1);
        _content.Catalog.PlayInstalledAudio(_audio, "ui_confirm", "se_confirm");
        RefreshHud();
        _statusLabel.Text = "Vaporized container! Found 100 G and Med Kit S.";
    }

    private void UpdatePatrolEnemy(float delta)
    {
        if (_encounterCooldown > 0f) _encounterCooldown = Math.Max(0f, _encounterCooldown - delta);
        if (_patrolEnemyNode == null || _playerNode == null) return;
        _patrolClock += delta;
        var candidate = _patrolOrigin + new Vector3(MathF.Sin(_patrolClock * 1.1f) * 2.0f, 0, MathF.Cos(_patrolClock * 1.1f) * 1.5f);
        if (_walkmesh != null && _walkmesh.SampleFloorY(candidate.X, candidate.Z, out float fy))
            candidate.Y = fy;
        _patrolEnemyNode.Position = candidate;
        if (_encounterCooldown <= 0f && _playerNode.Position.DistanceTo(_patrolEnemyNode.Position) < 1.4f)
        {
            _encounterCooldown = 4.0f;
            BeginBattle(BattleRules.StoryBosses[0]);
        }
    }

    private void TryInteract()
    {
        if (_playerNode == null) return;
        if (_savePointNode != null && _playerNode.Position.DistanceTo(_savePointNode.Position) < 2.2f)
        {
            _session.RestorePartyAtSavePoint();
            _content.Catalog.PlayInstalledAudio(_audio, "ui_confirm", "se_confirm");
            RefreshHud();
            _session.FieldMenu.Open(State, System.IO.Path.Combine(_content.GlobalRoot, "saves"));
            _statusLabel.Text = "Party HP & EP restored at Save Point.";
            return;
        }

        if (_walkmesh == null || _activeScript == null) return;
        var pos = _playerNode.Position;
        if (_walkmesh.FindTriggerAt(pos.X, pos.Z) is not { } zone) return;

        string scene = _activeScript.Scene;
        string targetFlow = zone.SectionType == 0x02 ? $"{scene}.seg_M_doorTalk" : $"{scene}.EVjump";
        if (_activeScript.StartFlow(targetFlow))
        {
            _content.Catalog.PlayInstalledAudio(_audio, "ui_confirm", "se_confirm");
            _statusLabel.Text = $"Triggered {targetFlow} (zone #{zone.ZoneIndex})";
        }
        else if (zone.SectionType == 0x02)
        {
            int nextPlace = State.CurrentPlaceId == 1010 ? 1020 : 1010;
            OnExitRequested(new SceneExit(false, nextPlace, 0));
        }
    }

    private void RefreshHud()
    {
        if (_hudLabel == null) return;
        string map = _content.Place(State.CurrentPlaceId)?.Map ?? "";
        string party = string.Join("  |  ", State.ActiveParty().Select(p => $"{p.Name} {p.Hp}/{p.EffectiveMaxHp}HP"));
        _hudLabel.Text = $"Place {State.CurrentPlaceId} ({map})  •  {State.Gold} G  •  Boost {State.BoostGauge}/300\n{party}";
    }

    private void RefreshMenuHighlight()
    {
        for (int i = 0; i < _menuLabels.Length; i++)
        {
            bool selected = i == SelectedIndex;
            _menuLabels[i].Text = MenuItems[i].ToUpperInvariant();
            _menuLabels[i].Modulate = selected ? Colors.White : new Color(0.72f, 0.78f, 0.90f, 0.92f);
            if (i < _menuGlowBars.Length)
                _menuGlowBars[i].Visible = selected;
        }
    }

    public void BindNatives(IDictionary<string, Action<SceneScript, NativeCall>> natives)
    {
        natives["sound.bgm"] = (_, call) => _statusLabel.Text = $"BGM: {call.References[0]}";
    }

    public void OnMovieRequested(string movieName) => _statusLabel.Text = $"Movie: {movieName}";
    public void OnVoiceRequested(SceneStream stream) => _statusLabel.Text = $"Voice: {stream.Id}";
    public void OnMessageChanged(string message, int windowX, int windowY, int windowLines) => _subtitleLabel.Text = message;
    public void OnExitRequested(SceneExit exit)
    {
        if (exit.Event)
        {
            string cutsceneName = $"s{exit.Scene:D6}";
            if (_session.Cutscene.Start(cutsceneName))
            {
                _statusLabel.Text = $"Cutscene {cutsceneName} — Press Start to skip";
                return;
            }
        }
        State.CurrentPlaceId = exit.Scene;
        if (!exit.Event && _content.Place(exit.Scene) != null)
        {
            EnterOpeningField();
            return;
        }
        _statusLabel.Text = $"Exit -> {(exit.Event ? "Event" : "Field")} {exit.Scene} (entrance {exit.Entrance})";
    }
}
