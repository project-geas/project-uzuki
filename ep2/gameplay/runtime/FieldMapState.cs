// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json;
using Wol.Engine.Audio;
using Wol.Engine.Display;
using Wol.Engine.Imaging;
using Wol.Engine.Install;
using Wol.Engine.World;
using Wol.Games.Saga.Runtime;
using Wol.Games.Saga2.Installation;

namespace Wol.Games.Saga2.Runtime;

/// <summary>
/// Godot-free field gameplay controller modeled on Saga's <c>FieldMapState</c>:
/// loads Episode II maps (<c>pxy\0</c> + <c>txy\0</c> + <c>.id</c> walkmesh), characters (<c>chaos00</c>,
/// <c>canan01</c>), skeletons (<c>XHR </c>), and animations (<c>XAC </c>) into <see cref="IPortableFieldPresentation"/>,
/// executes translated <c>SB  </c> v1.0 flows via <see cref="FieldHost"/>, and manages walkmesh movement,
/// Save Points, breakables, enemies, exits, dialogue, defocus, and field BGM.
/// </summary>
public sealed class FieldMapState
{
    public readonly record struct FieldJump(int PlaceId, int Entrance);

    private readonly List<FieldActor> _actors = new();
    private readonly List<DefocusEffect> _defocusBuffer = new();
    private readonly DefocusState _defocus = new();
    private readonly FieldWindow _window = new();
    private readonly HashSet<int> _activeElevators = new();
    private readonly HashSet<int> _activeLadders = new();
    private readonly List<int> _kowaremonoIds = new();

    private IPortableFieldPresentation? _field;
    private IScreenOverlay? _overlay;
    private IAudioHost? _audio;
    private RetailCatalog? _catalog;
    private RetailSkeleton? _playerSkeleton;
    private RetailMotion? _playerMotion;
    private PortableBonePose[] _poseBuffer = Array.Empty<PortableBonePose>();
    private RetailSkeleton? _companionSkeleton;
    private RetailMotion? _companionMotion;
    private PortableBonePose[] _companionPoseBuffer = Array.Empty<PortableBonePose>();
    private float _animTime;
    private float _playerFacingRad;
    private bool _isPlayerMoving;
    private Vector3 _playerPosition;
    private Vector3 _companionPosition;
    private int _loadedModels;
    private int _activeCameraZoneId = -1;
    private int _activeTriggerZoneId = -1;
    private int _scriptCameraId = -1;
    private float _cameraFovDeg = 50f;
    private Vector3? _scriptCameraPos;
    private bool _scriptInitialized;
    private FieldHost? _host;

    public GameState State { get; set; } = new();
    public FieldPlace? Place { get; private set; }
    public RetailWalkmesh? Walkmesh { get; private set; }
    public SceneScript? Script { get; private set; }
    public SceneStageState CutsceneStage { get; } = new();
    public FieldWindow Window => _window;
    public DefocusState Defocus => _defocus;
    public IReadOnlyList<FieldActor> Actors => _actors;
    public Vector3 PlayerPosition => _playerPosition;
    public BattleEncounter? PendingBattle { get; private set; }
    public FieldJump? PendingJump { get; private set; }
    public string StatusMessage { get; private set; } = "";
    public string SubtitleMessage { get; private set; } = "";
    public bool OverlayOpen { get; set; }
    public int LoadedModels => _loadedModels;
    public int ActiveCameraZoneId => _activeCameraZoneId;
    public int ActiveTriggerZoneId => _activeTriggerZoneId;
    public int ScriptCameraId => _scriptCameraId;
    public byte[]? BackdropJpegBytes { get; private set; }
    public IReadOnlySet<int> ActiveElevators => _activeElevators;
    public IReadOnlySet<int> ActiveLadders => _activeLadders;
    public IReadOnlyList<string> PendingMenuChoices => _host?.MenuChoices ?? (IReadOnlyList<string>)Array.Empty<string>();

    public void SelectMenuChoice(int index)
    {
        if (_host == null) return;
        _host.SelectMenuChoice(index);
        Script?.Advance();
    }

    public void ClearPendingBattle() => PendingBattle = null;
    public void ClearPendingJump() => PendingJump = null;

    /// <summary>Invokes the active place's <c>scNNNN.EOB</c> (End-of-Battle) flow if present.</summary>
    public void NotifyBattleVictory()
    {
        if (Script == null || Place == null) return;
        string eobFlow = $"sc{Place.Id:D4}.EOB";
        if (HasFlow(eobFlow))
        {
            Script.StartFlow(eobFlow);
            Script.Advance();
        }
    }

    private bool HasFlow(string flowId)
    {
        if (Script == null) return false;
        for (int i = 0; i < Script.Flows.Count; i++)
            if (string.Equals(Script.Flows[i], flowId, StringComparison.Ordinal)) return true;
        return false;
    }

    public void Show(
        RetailCatalog catalog,
        int placeId,
        int entrance,
        IPortableFieldPresentation? presentation,
        IScreenOverlay? overlay,
        IPs2GraphicsLayout? graphicsLayout,
        IAudioHost? audio,
        bool playAudio = true)
    {
        _catalog = catalog;
        _field = presentation;
        _overlay = overlay;
        _audio = audio;
        PendingBattle = null;
        PendingJump = null;
        _animTime = 0f;
        _isPlayerMoving = false;

        var place = catalog.Place(placeId);
        if (place == null || string.IsNullOrWhiteSpace(place.ScriptAsset))
            return;

        Place = place;
        State.CurrentPlaceId = place.Id;
        if (State.PlayTimeFrames == 0 && catalog.LoadBattleData() is { } batData)
            State.ApplyRetailBaseStats(batData);

        Walkmesh = !string.IsNullOrWhiteSpace(place.Map) && catalog.ReadSet0($"model/map/{place.Map}.id") is { } idBytes
            ? RetailWalkmesh.Parse(idBytes)
            : null;

        _playerPosition = Walkmesh != null && Walkmesh.Triangles.Count > 0
            ? Walkmesh.SpawnPoint
            : (Walkmesh != null && Walkmesh.Locators.Count > 0 ? Walkmesh.Locators[0] : Vector3.Zero);
        if (entrance > 0 && Walkmesh != null && entrance <= Walkmesh.Locators.Count)
        {
            var loc = Walkmesh.Locators[entrance - 1];
            _playerPosition = Walkmesh.TrySampleHeight(loc.X, loc.Z, out float wy)
                ? new Vector3(loc.X, wy, loc.Z)
                : loc;
        }
        _companionPosition = _playerPosition + new Vector3(-1.2f, 0f, -0.8f);
        _activeCameraZoneId = -1;
        _activeTriggerZoneId = -1;
        _scriptCameraId = -1;
        _cameraFovDeg = 50f;
        _scriptCameraPos = null;
        _scriptInitialized = false;

        PopulateActors(place, catalog);

        using var doc = JsonDocument.Parse(catalog.StageScript(place.Id));
        PopulateScriptExits(doc.RootElement, catalog);
        _host = new FieldHost(
            State,
            catalog,
            audio,
            onMessage: msg => SubtitleMessage = msg,
            onExit: exit =>
            {
                if (catalog.Place(exit.Scene) != null)
                    State.CurrentPlaceId = exit.Scene;
                if (_scriptInitialized)
                    PendingJump = new FieldJump(exit.Scene, exit.Entrance);
                StatusMessage = $"Exit -> {(exit.Event ? "Event" : "Field")} {exit.Scene} (entrance {exit.Entrance})";
            },
            fieldState: this,
            stageState: CutsceneStage);
        CutsceneStage.ResetTimeline();
        CutsceneStage.AttachPresentation(_field, catalog, _audio);
        Script = new SceneScript(doc.RootElement, _host);
        Script.Start();
        _scriptInitialized = true;
        if (HasFlow($"sc{place.Id:D4}.segment"))
        {
            _actors.Add(new FieldActor
            {
                Id = 60,
                Model = "segment_door",
                Position = _playerPosition + new Vector3(0f, 0f, -2.5f),
                TalkHandler = "segment",
            });
        }

        if (_field != null && !string.IsNullOrWhiteSpace(place.Map))
            LoadPresentation(catalog, place, graphicsLayout);

        SampleFieldZones(triggerExits: false);

        if (playAudio && _audio != null)
        {
            string? bgmPath = !string.IsNullOrWhiteSpace(place.Bgm) && catalog.ReadSet0($"sound/adx/{place.Bgm}.adx") != null
                ? $"sound/adx/{place.Bgm}.adx"
                : (!string.IsNullOrWhiteSpace(place.Map) ? RetailCatalog.FieldBgmPathForMap(place.Map) : null);
            if (!string.IsNullOrWhiteSpace(bgmPath))
                catalog.PlayArchiveAdx(_audio, "field_bgm", bgmPath);
        }

        StatusMessage = $"Place {place.Id} ({place.Map}) — {Script.Flows.Count} translated flows";
    }

    public void Process(double delta, bool active)
    {
        if (!active || OverlayOpen) return;
        float dt = (float)delta;
        float stepDt = MathF.Min(dt, 0.05f);
        State.PlayTimeFrames++;
        Script?.Advance();
        if (CutsceneStage.TimelineActive && !CutsceneStage.TimelineFinished)
        {
            CutsceneStage.Step(dt);
            if (!string.IsNullOrEmpty(CutsceneStage.ActiveSubtitle))
                SubtitleMessage = CutsceneStage.ActiveSubtitle;
        }
        StepActors(stepDt);
        StepAnimations(stepDt);
        StepDefocus();
    }

    public void MovePlayer(Vector2 input, float deltaSeconds)
    {
        _isPlayerMoving = false;
        if (OverlayOpen || _window.Waiting || input.LengthSquared() < 1e-4f) return;
        const float MoveSpeed = 4.5f;
        var dir = Vector2.Normalize(input);
        var desired = _playerPosition + new Vector3(dir.X * MoveSpeed * deltaSeconds, 0f, dir.Y * MoveSpeed * deltaSeconds);
        _playerPosition = Walkmesh != null ? Walkmesh.ClampMove(_playerPosition, desired) : desired;
        _playerFacingRad = MathF.Atan2(dir.X, dir.Y);
        _isPlayerMoving = true;
        SampleFieldZones(triggerExits: true);
        SyncPresentationTransforms(0f, 0f);
    }

    internal void ApplyScriptLocator(int locatorId)
    {
        if (Walkmesh == null || locatorId < 0 || locatorId >= Walkmesh.Locators.Count) return;
        var loc = Walkmesh.Locators[locatorId];
        if (Walkmesh.TrySampleHeight(loc.X, loc.Z, out float wy))
            _playerPosition = new Vector3(loc.X, wy, loc.Z);
    }

    internal void ApplyScriptActorMove(int actorId, Vector3 position)
    {
        foreach (var actor in _actors)
            if (actor.Id == actorId) { actor.Position = position; return; }
    }

    internal void ApplyScriptActorRotate(int actorId, float yawDeg)
    {
        foreach (var actor in _actors)
            if (actor.Id == actorId)
            {
                actor.Turn = new Vector3(actor.Turn.X, yawDeg * (MathF.PI / 180f), actor.Turn.Z);
                return;
            }
    }

    internal void ApplyScriptActorScale(int actorId, Vector3 scale)
    {
        if (_field == null) return;
        foreach (var actor in _actors)
            if (actor.Id == actorId)
            {
                _field.SetActorTransform($"actor_{actor.Id}", actor.Position, actor.Turn, scale);
                return;
            }
    }

    internal void ApplyScriptActorVisibility(int actorId, bool visible)
    {
        foreach (var actor in _actors)
            if (actor.Id == actorId) { actor.Visible = visible; return; }
    }

    internal void ApplyScriptEnemyDraw(int enemyId, bool visible)
    {
        foreach (var actor in _actors)
            if (actor.Enemy && (actor.Id == enemyId || enemyId == 0)) actor.Visible = visible;
    }

    internal void ApplyScriptCameraMode(int mode)
    {
        if (mode == 0) _scriptCameraPos = null;
    }

    internal void ApplyScriptCameraId(int camId) => _scriptCameraId = camId;

    internal void ApplyScriptCameraPerspective(float fovDeg)
    {
        _cameraFovDeg = Math.Clamp(fovDeg, 15f, 110f);
        _field?.SetCameraPerspective(_cameraFovDeg, 0.1f, 5000f);
    }

    internal void ApplyScriptCameraPos(Vector3 pos)
    {
        if (pos.LengthSquared() > 1e-4f) _scriptCameraPos = pos;
    }

    internal void ResetScriptCamera()
    {
        _scriptCameraPos = null;
    }

    internal void ApplyElevatorState(int elevatorId, bool active)
    {
        if (active) _activeElevators.Add(elevatorId);
        else _activeElevators.Remove(elevatorId);
    }

    internal void ApplyLadderState(int ladderId) => _activeLadders.Add(ladderId);

    internal void ApplyCutsceneFade(bool fadeOut, int frames)
    {
        int duration = Math.Clamp(frames, 1, 120);
        int startTint = fadeOut ? 0x00000000 : unchecked((int)0x80000000);
        int endTint = fadeOut ? unchecked((int)0x80000000) : 0x00000000;
        _defocus.Set(0, duration, new[] { startTint, endTint, 0, 0, (int)DefocusState.PictureWidth, (int)DefocusState.PictureHeight });
    }

    internal void TriggerScriptBattle(int formationId, bool forced)
    {
        if (!_scriptInitialized) return;
        int enemyCount = 1;
        string[]? enemyNames = null;
        int level = Math.Clamp(State.CurrentPlaceId / 1000, 1, 8);
        if (_catalog != null && _catalog.Loaded && _catalog.LoadBattleData() is { } data)
        {
            foreach (var ord in data.EnemyOrders)
            {
                if (ord.FormationId == formationId)
                {
                    enemyCount = Math.Clamp((int)ord.Count, 1, 4);
                    var resolved = new List<string>(enemyCount);
                    for (int s = 0; s < ord.EnemySlots.Length && resolved.Count < enemyCount; s++)
                    {
                        int eid = ord.EnemySlots[s];
                        if (eid > 0 && eid < data.Enemies.Count && !string.IsNullOrWhiteSpace(data.Enemies[eid].Name))
                            resolved.Add(data.Enemies[eid].Name);
                    }
                    if (resolved.Count > 0) enemyNames = resolved.ToArray();
                    break;
                }
            }
        }
        string model = Place != null && _catalog != null && _catalog.Loaded
            ? ResolvePlaceEnemyModel(Place, _catalog)
            : "model/enemy/uso001.pxy";
        string title = enemyNames is { Length: > 0 } ? enemyNames[0] : $"Formation #{formationId}";
        PendingBattle = new BattleEncounter(title, enemyCount, level, AttackZone.B, AttackZone.C, forced, false, model, enemyNames);
    }

    private void SampleFieldZones(bool triggerExits)
    {
        if (Walkmesh == null) return;
        if (RetailWalkmesh.TrySampleZone(Walkmesh.CameraZones, _playerPosition.X, _playerPosition.Z, out _, out int camZone))
            _activeCameraZoneId = camZone;
        else
            _activeCameraZoneId = -1;

        if (RetailWalkmesh.TrySampleZone(Walkmesh.TriggerZones, _playerPosition.X, _playerPosition.Z, out byte secType, out int trigZone))
        {
            bool enteredNew = trigZone != _activeTriggerZoneId;
            _activeTriggerZoneId = trigZone;
            if (triggerExits && enteredNew && secType == 0x02 && Place != null && Script != null)
            {
                string jumpFlow = $"sc{Place.Id}.mapjump";
                bool hasJump = false;
                for (int i = 0; i < Script.Flows.Count; i++)
                    if (string.Equals(Script.Flows[i], jumpFlow, StringComparison.Ordinal)) { hasJump = true; break; }
                if (hasJump)
                {
                    Script.StartFlow(jumpFlow);
                    Script.Advance();
                }
            }
        }
        else
        {
            _activeTriggerZoneId = -1;
        }
    }

    public bool ConfirmDialogueOrInteract()
    {
        if (OverlayOpen) return false;
        if (_window.Waiting)
        {
            _window.Press(FieldWindow.ConfirmKey);
            SubtitleMessage = _window.Text;
            if (!_window.Open) _field?.CloseDialogue("field", true);
            else _field?.SetDialogueBox("field", new PortableDialogueBox(_window.Text, null, null, -1, null, false, true));
            return true;
        }
        return InteractWithNearestActor();
    }

    public bool InteractWithNearestActor()
    {
        if (OverlayOpen || _catalog == null) return false;
        foreach (var actor in _actors)
        {
            if (actor.Gone || !actor.Visible) continue;
            if (Vector3.Distance(_playerPosition, actor.Position) > 3.5f) continue;

            if (actor.TalkHandler == "save_point")
            {
                foreach (var member in State.Party)
                {
                    member.Hp = member.MaxHp;
                    member.Ep = member.MaxEp;
                }
                if (State.CurrentPlaceId == 1010 && State.GetFlag(55) == 0 && Script != null)
                {
                    Script.StartFlow("sc1010.goteinei");
                    Script.Advance();
                }
                var sbl = _catalog.DialogueStrings(State.CurrentPlaceId);
                string line1 = sbl.Length > 4 ? sbl[4] : "[Canaan]What is this thing?";
                string line2 = sbl.Length > 5 ? sbl[5] : "[chaos]It's a save point.";
                _window.Print(new[]
                {
                    $"{line1}/[waitkey(64)]/[clear()]",
                    $"{line2}/[waitkey(64)]/[close()]",
                });
                SubtitleMessage = _window.Text;
                StatusMessage = "Save Point: HP & EP restored!";
                _field?.SetDialogueBox("field", new PortableDialogueBox(_window.Text, null, null, -1, null, false, true));
                return true;
            }
            if (actor.TalkHandler == "breakable")
            {
                actor.Gone = true;
                if (Place != null && Script != null)
                {
                    string kowareFlow = $"sc{Place.Id:D4}.kowaremono";
                    if (HasFlow(kowareFlow))
                    {
                        if (_kowaremonoIds.Count > 0)
                        {
                            foreach (int kid in _kowaremonoIds)
                            {
                                State.SetFlag(SceneTranslation.SwitchArgumentFlagId, kid);
                                Script.StartFlow(kowareFlow);
                                Script.Advance();
                            }
                        }
                        else
                        {
                            Script.StartFlow(kowareFlow);
                            Script.Advance();
                        }
                    }
                    if (State.CurrentPlaceId == 1020 && State.GetFlag(56) == 0 && HasFlow("sc1020.tutorial_koware"))
                    {
                        Script.StartFlow("sc1020.tutorial_koware");
                        Script.Advance();
                    }
                }
                string itemName = "Med Kit S";
                if (_catalog.LoadBattleData() is { } data)
                {
                    if (data.Breakables.Count > 0 && data.Items.Count > 0)
                    {
                        var brk = data.Breakables[Math.Abs(State.CurrentPlaceId) % data.Breakables.Count];
                        if (brk.DropItemId > 0 && brk.DropItemId < data.Items.Count && !string.IsNullOrWhiteSpace(data.Items[brk.DropItemId].Name))
                            itemName = data.Items[brk.DropItemId].Name;
                    }
                    else if (data.TreasureBoxes.Count > 0 && data.Items.Count > 0)
                    {
                        var box = data.TreasureBoxes[Math.Abs(State.CurrentPlaceId) % data.TreasureBoxes.Count];
                        if (box.ItemId < data.Items.Count && !string.IsNullOrWhiteSpace(data.Items[box.ItemId].Name))
                            itemName = data.Items[box.ItemId].Name;
                    }
                }
                State.AddItem(itemName, 1);
                StatusMessage = $"Opened treasure chest! Obtained {itemName}.";
                return true;
            }
            if (actor.TalkHandler.StartsWith("npc:", StringComparison.Ordinal))
            {
                string npcName = actor.TalkHandler["npc:".Length..];
                var sbl = _catalog.DialogueStrings(State.CurrentPlaceId);
                string line = sbl.Length > 0
                    ? sbl[Math.Abs(actor.Id) % sbl.Length]
                    : $"[{npcName}] Welcome to {Place?.Map ?? "this sector"}.";
                _window.Print(new[] { $"{line}/[waitkey(64)]/[close()]" });
                SubtitleMessage = _window.Text;
                StatusMessage = $"Spoke with {npcName}.";
                _field?.SetDialogueBox("field", new PortableDialogueBox(_window.Text, null, null, -1, null, false, true));
                return true;
            }
            if (actor.TalkHandler.StartsWith("mobj:", StringComparison.Ordinal))
            {
                string objName = actor.TalkHandler["mobj:".Length..];
                var sbl = _catalog.DialogueStrings(State.CurrentPlaceId);
                string line = sbl.Length > 0
                    ? sbl[Math.Abs(actor.Id) % sbl.Length]
                    : $"Inspected {objName}.";
                _window.Print(new[] { $"{line}/[waitkey(64)]/[close()]" });
                SubtitleMessage = _window.Text;
                StatusMessage = $"Examined {objName}.";
                _field?.SetDialogueBox("field", new PortableDialogueBox(_window.Text, null, null, -1, null, false, true));
                return true;
            }
            if (actor.TalkHandler == "segment" && Place != null && Script != null)
            {
                string segFlow = $"sc{Place.Id:D4}.segment";
                if (HasFlow(segFlow))
                {
                    Script.StartFlow(segFlow);
                    Script.Advance();
                    StatusMessage = $"Activated Segment Address door ({segFlow}).";
                    return true;
                }
            }
            if (actor.TalkHandler.StartsWith("exit:", StringComparison.Ordinal) &&
                int.TryParse(actor.TalkHandler["exit:".Length..], out int targetPlace))
            {
                PendingJump = new FieldJump(targetPlace, 1);
                return true;
            }
        }
        // If an elevator or ladder has been activated by script (id.elvActive / ladder.setLadder), traverse to next locator
        if ((_activeElevators.Count > 0 || _activeLadders.Count > 0) && Walkmesh != null && Walkmesh.Locators.Count > 1)
        {
            var nextLoc = Walkmesh.Locators[0];
            float bestDistSq = -1f;
            foreach (var loc in Walkmesh.Locators)
            {
                float dSq = Vector3.DistanceSquared(_playerPosition, loc);
                if (dSq > bestDistSq) { bestDistSq = dSq; nextLoc = loc; }
            }
            if (Walkmesh.TrySampleHeight(nextLoc.X, nextLoc.Z, out float wy))
                _playerPosition = new Vector3(nextLoc.X, wy, nextLoc.Z);
            else
                _playerPosition = nextLoc;
            StatusMessage = _activeElevators.Count > 0 ? "Took elevator to next deck." : "Climbed ladder to next platform.";
            SyncPresentationTransforms(0f, 0f);
            return true;
        }
        return false;
    }

    public void StopAudio() => _audio?.Stop("field_bgm");

    private void PopulateActors(FieldPlace place, RetailCatalog catalog)
    {
        _actors.Clear();
        _actors.Add(new FieldActor
        {
            Id = 1,
            Model = "save_point",
            Position = _playerPosition + new Vector3(1.5f, 0f, 0f),
            TalkHandler = "save_point",
        });
        string enemyModelPath = ResolvePlaceEnemyModel(place, catalog);
        _actors.Add(new FieldActor
        {
            Id = 2,
            Model = enemyModelPath,
            Position = _playerPosition + new Vector3(8.0f, 0f, 0f),
            HomePosition = _playerPosition + new Vector3(8.0f, 0f, 0f),
            Enemy = true,
        });
        _actors.Add(new FieldActor
        {
            Id = 3,
            Model = "kowaremono",
            Position = _playerPosition + new Vector3(-1.8f, 0f, 1.2f),
            TalkHandler = "breakable",
        });
        if (place.Id == 1010 && catalog.Place(1020) != null)
        {
            // Use the farthest retail .id locator (e.g. (-29, 0, 3) on E2_KML01) as the real mapjump exit position.
            var exitPos = _playerPosition + new Vector3(0f, 0f, 12.0f);
            if (Walkmesh != null && Walkmesh.Locators.Count > 0)
            {
                float bestDist = -1f;
                foreach (var loc in Walkmesh.Locators)
                {
                    float d = Vector3.Distance(_playerPosition, loc);
                    if (d > bestDist) { bestDist = d; exitPos = loc; }
                }
            }
            _actors.Add(new FieldActor
            {
                Id = 4,
                Model = "mapjump_1020",
                Position = exitPos,
                TalkHandler = "exit:1020",
            });
        }

        // Spawn up to 4 authentic per-place NPCs/citizens declared in cf/cfNNNN.txt
        int npcCount = 0;
        var seenNpc = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string actName in place.Actors)
        {
            if (npcCount >= 4 || string.IsNullOrWhiteSpace(actName) || !seenNpc.Add(actName)) continue;
            string? npcPath = catalog.ReadSet0($"model/char/npc/{actName}.pxy") != null
                ? $"model/char/npc/{actName}.pxy"
                : (catalog.ReadSet0($"model/char/citizen/{actName}.pxy") != null
                    ? $"model/char/citizen/{actName}.pxy"
                    : null);
            if (npcPath == null) continue;
            var npcPos = Walkmesh != null && npcCount < Walkmesh.Locators.Count
                ? Walkmesh.Locators[npcCount]
                : _playerPosition + new Vector3(2.8f + npcCount * 1.8f, 0f, 1.5f + npcCount * 0.9f);
            if (Walkmesh != null && Walkmesh.TrySampleHeight(npcPos.X, npcPos.Z, out float ny))
                npcPos = new Vector3(npcPos.X, ny, npcPos.Z);
            _actors.Add(new FieldActor
            {
                Id = 20 + npcCount,
                Model = npcPath,
                Position = npcPos,
                TalkHandler = $"npc:{actName}",
            });
            npcCount++;
        }

        // Spawn up to 4 authentic per-place map objects declared in cf/cfNNNN.txt (model/mobj/*.pxy)
        int mobjCount = 0;
        var seenMobj = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string objName in place.Objects)
        {
            if (mobjCount >= 4 || string.IsNullOrWhiteSpace(objName) || !seenMobj.Add(objName)) continue;
            string mobjPath = $"model/mobj/{objName}.pxy";
            if (catalog.ReadSet0(mobjPath) == null) continue;
            var objPos = _playerPosition + new Vector3(-3.2f - mobjCount * 2.2f, 0f, 2.4f + mobjCount * 1.1f);
            if (Walkmesh != null && Walkmesh.TrySampleHeight(objPos.X, objPos.Z, out float oy))
                objPos = new Vector3(objPos.X, oy, objPos.Z);
            _actors.Add(new FieldActor
            {
                Id = 40 + mobjCount,
                Model = mobjPath,
                Position = objPos,
                TalkHandler = $"mobj:{objName}",
            });
            mobjCount++;
        }
    }

    private void LoadPresentation(RetailCatalog catalog, FieldPlace place, IPs2GraphicsLayout? graphicsLayout)
    {
        if (_field == null) return;
        byte[]? mapPxy = catalog.ReadSet0($"model/map/{place.Map}.pxy");
        if (mapPxy == null) return;
        byte[]? mapTxy = catalog.ReadSet0($"model/map/{place.Map}.txy");
        BackdropJpegBytes = mapTxy != null && mapTxy.Length >= 3 && mapTxy[0] == 0xFF && mapTxy[1] == 0xD8 && mapTxy[2] == 0xFF
            ? mapTxy
            : null;

        var textures = new Dictionary<string, RasterImage>(StringComparer.Ordinal);
        var models = new List<PortableModel>();

        var mapModel = RetailModel.Parse(mapPxy);
        models.Add(mapModel.ToPortableModel(place.Map, mapTxy, graphicsLayout, textures, includeSkinning: false));

        string leaderName = State.Party.Count > 0 ? State.Party[0].Name : "chaos";
        string companionName = State.Party.Count > 1 ? State.Party[1].Name : "Canaan";
        var leaderRig = RetailCatalog.CharacterRigPaths(leaderName);
        var companionRig = RetailCatalog.CharacterRigPaths(companionName);

        int playerModelIdx = -1;
        if (catalog.ReadSet0(leaderRig.Pxy) is { } leaderPxy)
        {
            playerModelIdx = models.Count;
            string tag = Path.GetFileNameWithoutExtension(leaderRig.Pxy);
            models.Add(RetailModel.Parse(leaderPxy).ToPortableModel(tag, catalog.ReadSet0(leaderRig.Txy), graphicsLayout, textures));
        }

        int companionModelIdx = -1;
        if (catalog.ReadSet0(companionRig.Pxy) is { } compPxy)
        {
            companionModelIdx = models.Count;
            string tag = Path.GetFileNameWithoutExtension(companionRig.Pxy);
            models.Add(RetailModel.Parse(compPxy).ToPortableModel(tag, catalog.ReadSet0(companionRig.Txy), graphicsLayout, textures));
        }

        int savePointModelIdx = -1;
        if (catalog.ReadSet0("matumoto/Save_P.pxy") is { } savePxy)
        {
            savePointModelIdx = models.Count;
            models.Add(RetailModel.Parse(savePxy).ToPortableModel("Save_P", catalog.ReadSet0("matumoto/Save_P.txy"), graphicsLayout, textures, includeSkinning: false));
        }

        int enemyModelIdx = -1;
        string enemyModelPath = ResolvePlaceEnemyModel(place, catalog);
        if (catalog.ReadSet0(enemyModelPath) is { } enemyPxy)
        {
            enemyModelIdx = models.Count;
            string enemyTxyPath = Path.ChangeExtension(enemyModelPath, ".txy");
            string enemyTag = Path.GetFileNameWithoutExtension(enemyModelPath);
            models.Add(RetailModel.Parse(enemyPxy).ToPortableModel(enemyTag, catalog.ReadSet0(enemyTxyPath), graphicsLayout, textures, includeSkinning: false));
        }

        int chestModelIdx = -1;
        if (catalog.ReadSet0("matumoto/Tre001.pxy") is { } chestPxy)
        {
            chestModelIdx = models.Count;
            models.Add(RetailModel.Parse(chestPxy).ToPortableModel("Tre001", catalog.ReadSet0("matumoto/Tre001.txy"), graphicsLayout, textures, includeSkinning: false));
        }

        var npcModelIndices = new Dictionary<int, int>();
        foreach (var actor in _actors)
        {
            if (!actor.TalkHandler.StartsWith("npc:", StringComparison.Ordinal) &&
                !actor.TalkHandler.StartsWith("mobj:", StringComparison.Ordinal)) continue;
            if (catalog.ReadSet0(actor.Model) is not { } npcPxy) continue;
            int idx = models.Count;
            string npcTxy = Path.ChangeExtension(actor.Model, ".txy");
            string npcTag = Path.GetFileNameWithoutExtension(actor.Model);
            models.Add(RetailModel.Parse(npcPxy).ToPortableModel(npcTag, catalog.ReadSet0(npcTxy), graphicsLayout, textures, includeSkinning: false));
            npcModelIndices[actor.Id] = idx;
        }

        var walkLayers = Walkmesh != null && Walkmesh.Triangles.Count > 0
            ? new[] { Walkmesh.ToPortableWalkLayer(1.0f) }
            : Array.Empty<PortableWalkLayer>();

        var fieldDoc = new PortableFieldDocument
        {
            Models = models,
            Objects = new[] { new PortableSceneObject("map", 0, Vector3.Zero, Vector3.Zero, Vector3.One, true) },
            Walkmeshes = walkLayers,
        };

        _field.LoadField(fieldDoc, textures);
        _loadedModels = models.Count;
        _field.PrepareEnvironment();
        _field.SetAmbientLight(new Rgba32(180, 192, 218, 255), true);
        _field.PrepareDirectionalLight("Sun");
        _field.SetDirectionalLight("Sun", new Rgba32(255, 250, 240, 255), Vector3.Normalize(new Vector3(0.4f, -0.8f, 0.45f)), true);

        if (playerModelIdx >= 0)
        {
            _field.AddActor("player", playerModelIdx, _playerPosition, null);
            if (catalog.ReadSet0(leaderRig.Xhr) is { } leaderXhr)
            {
                _playerSkeleton = RetailSkeleton.Parse(leaderXhr);
                var rests = _playerSkeleton.ToPortableBoneRests(1.0f);
                _field.BindActorRig("player", rests);
                _poseBuffer = new PortableBonePose[rests.Length];
            }
            if (catalog.ReadSet0(leaderRig.FieldXap) is { } leaderXap)
                _playerMotion = RetailMotion.Parse(leaderXap, decodeTracks: true);

            _field.FollowCamera("player", 50f);
            _field.CameraScriptMode = true;
            _field.SetCameraPerspective(50f, 0.1f, 5000f);
        }

        if (companionModelIdx >= 0)
        {
            _field.AddActor("companion", companionModelIdx, _companionPosition, null);
            if (catalog.ReadSet0(companionRig.Xhr) is { } compXhr)
            {
                _companionSkeleton = RetailSkeleton.Parse(compXhr);
                var rests = _companionSkeleton.ToPortableBoneRests(1.0f);
                _field.BindActorRig("companion", rests);
                _companionPoseBuffer = new PortableBonePose[rests.Length];
            }
            if (catalog.ReadSet0(companionRig.FieldXap) is { } compXap)
                _companionMotion = RetailMotion.Parse(compXap, decodeTracks: true);
        }

        foreach (var actor in _actors)
        {
            if (actor.TalkHandler == "save_point" && savePointModelIdx >= 0)
                _field.AddActor($"actor_{actor.Id}", savePointModelIdx, actor.Position, null);
            else if (actor.TalkHandler == "breakable" && chestModelIdx >= 0)
                _field.AddActor($"actor_{actor.Id}", chestModelIdx, actor.Position, null);
            else if (actor.Enemy && enemyModelIdx >= 0)
                _field.AddActor($"actor_{actor.Id}", enemyModelIdx, actor.Position, null);
            else if (npcModelIndices.TryGetValue(actor.Id, out int npcIdx))
                _field.AddActor($"actor_{actor.Id}", npcIdx, actor.Position, null);
        }

        ApplyRigPose("player", _playerSkeleton, _playerMotion, 0, _poseBuffer);
        ApplyRigPose("companion", _companionSkeleton, _companionMotion, 0, _companionPoseBuffer);
        SyncPresentationTransforms(0f, 0f);
    }

    private void StepActors(float dt)
    {
        foreach (var actor in _actors)
        {
            if (!actor.Enemy || actor.Gone || !actor.Visible) continue;
            var toPlayer = _playerPosition - actor.Position;
            float dist = toPlayer.Length();
            if (dist < 1.1f)
            {
                actor.Gone = true;
                PendingBattle = new BattleEncounter("U-TIC Soldier", EnemyCount: 1, EnemyLevel: 1, AttackZone.B, AttackZone.C, EnemyModelPath: actor.Model);
                return;
            }
            if (dist < 6.0f && dist > 1e-3f)
                actor.Position += Vector3.Normalize(toPlayer) * (2.2f * dt);
        }
    }

    private void StepAnimations(float dt)
    {
        _animTime += dt;
        float bobY = 0f;
        float swayZ = 0f;

        if (_playerMotion != null && _playerMotion.Clips.Length >= 2)
        {
            int clipIdx = _isPlayerMoving ? 1 : 0;
            var clip = _playerMotion.Clips[clipIdx];
            var (hipPos, hipRot, _) = clip.SampleJoint(1, _animTime);
            bobY = Math.Clamp((hipPos.Y - 0.95f) * 0.5f, -0.08f, 0.08f);
            swayZ = Math.Clamp(hipRot.Z * 0.05f, -0.06f, 0.06f);

            ApplyRigPose("player", _playerSkeleton, _playerMotion, clipIdx, _poseBuffer);
        }

        var target = _playerPosition + new Vector3(
            -MathF.Cos(_playerFacingRad) * 1.1f - MathF.Sin(_playerFacingRad) * 0.9f,
            0f,
            MathF.Sin(_playerFacingRad) * 1.1f - MathF.Cos(_playerFacingRad) * 0.9f);
        var deltaPos = target - _companionPosition;
        deltaPos.Y = 0f;
        float dist = deltaPos.Length();
        bool companionMoving = dist > 0.25f;
        if (companionMoving)
        {
            var next = _companionPosition + Vector3.Normalize(deltaPos) * MathF.Min(dist, 3.8f * dt);
            if (Walkmesh != null && Walkmesh.TrySampleHeight(next.X, next.Z, out float wy))
                next.Y = wy;
            _companionPosition = next;
        }
        ApplyRigPose("companion", _companionSkeleton, _companionMotion, companionMoving && _companionMotion?.Clips.Length > 1 ? 1 : 0, _companionPoseBuffer);

        SyncPresentationTransforms(bobY, swayZ);
    }

    private void ApplyRigPose(string actorId, RetailSkeleton? skel, RetailMotion? motion, int clipIndex, PortableBonePose[] buffer)
    {
        if (_field == null || skel == null || motion == null || buffer.Length == 0 || clipIndex >= motion.Clips.Length) return;
        var clip = motion.Clips[clipIndex];
        if (clip.Tracks.Length == 0) return;
        int count = Math.Min(buffer.Length, Math.Min(clip.Tracks.Length, skel.Joints.Count));
        for (int j = 0; j < count; j++)
        {
            var joint = skel.Joints[j];
            var track = clip.Tracks[j];
            var (ap, ar, ascl) = clip.SampleJoint(j, _animTime);
            var pos = new Vector3(
                track.Channels[0] != null ? ap.X : joint.Translation.X,
                track.Channels[1] != null ? ap.Y : joint.Translation.Y,
                track.Channels[2] != null ? ap.Z : joint.Translation.Z);
            float rx = track.Channels[3] != null ? ar.X : joint.Rotation.X;
            float ry = track.Channels[4] != null ? ar.Y : joint.Rotation.Y;
            float rz = track.Channels[5] != null ? ar.Z : joint.Rotation.Z;
            var rMat = Matrix4x4.CreateRotationX(rx) * Matrix4x4.CreateRotationY(ry) * Matrix4x4.CreateRotationZ(rz);
            var oMat = Matrix4x4.CreateRotationX(joint.JointOrient.X) * Matrix4x4.CreateRotationY(joint.JointOrient.Y) * Matrix4x4.CreateRotationZ(joint.JointOrient.Z);
            var q = Quaternion.CreateFromRotationMatrix(rMat * oMat);
            buffer[j] = new PortableBonePose(pos, Quaternion.Normalize(q), ascl);
        }
        _field.SetActorRigPose(actorId, buffer);
    }

    private void SyncPresentationTransforms(float bobY, float swayZ)
    {
        if (_field == null) return;
        _field.SetActorTransform("player", _playerPosition + new Vector3(0f, bobY, 0f), new Vector3(0f, _playerFacingRad, swayZ), Vector3.One);
        var compDir = _playerPosition - _companionPosition;
        float compYaw = compDir.LengthSquared() > 1e-4f ? MathF.Atan2(compDir.X, compDir.Z) : _playerFacingRad;
        _field.SetActorTransform("companion", _companionPosition + new Vector3(0f, bobY * 0.8f, 0f), new Vector3(0f, compYaw, swayZ * 0.6f), Vector3.One);
        foreach (var actor in _actors)
        {
            if (actor.TalkHandler == "save_point")
                _field.SetActorTransform($"actor_{actor.Id}", actor.Position, new Vector3(0f, _animTime * 0.8f, 0f), actor.Visible && !actor.Gone ? Vector3.One : Vector3.Zero);
            else if (actor.TalkHandler == "breakable")
                _field.SetActorTransform($"actor_{actor.Id}", actor.Position, actor.Turn, actor.Visible && !actor.Gone ? Vector3.One : Vector3.Zero);
            else if (actor.Enemy)
                _field.SetActorTransform($"actor_{actor.Id}", actor.Position, actor.Turn, actor.Visible && !actor.Gone ? Vector3.One : Vector3.Zero);
        }
        Vector3 camPos;
        if (_scriptCameraPos.HasValue)
        {
            camPos = _scriptCameraPos.Value;
        }
        else
        {
            camPos = _playerPosition + new Vector3(-2.5f, 2.2f, 4.8f);
            if (Walkmesh != null && Walkmesh.Triangles.Count > 0)
            {
                ReadOnlySpan<Vector3> candidates = stackalloc Vector3[]
                {
                    new(-2.5f, 2.2f, 4.8f),
                    new(2.5f, 2.2f, 4.8f),
                    new(2.5f, 2.2f, -4.8f),
                    new(-2.5f, 2.2f, -4.8f),
                    new(4.8f, 2.2f, 0f),
                    new(-4.8f, 2.2f, 0f),
                };
                foreach (var off in candidates)
                {
                    var probe = _playerPosition + off * 0.5f;
                    if (Walkmesh.TrySampleHeight(probe.X, probe.Z, out _))
                    {
                        camPos = _playerPosition + off;
                        break;
                    }
                }
            }
        }
        _field.SetCameraTransform(
            camPos,
            _playerPosition + new Vector3(-0.3f, 1.1f, 0f),
            Vector3.UnitY);
    }

    private void PopulateScriptExits(JsonElement scriptRoot, RetailCatalog catalog)
    {
        _kowaremonoIds.Clear();
        if (!scriptRoot.TryGetProperty("flows", out var flowsEl) || flowsEl.ValueKind != JsonValueKind.Array) return;
        var seenTargets = new HashSet<int>();
        foreach (var existing in _actors)
            if (existing.TalkHandler.StartsWith("exit:", StringComparison.Ordinal) &&
                int.TryParse(existing.TalkHandler["exit:".Length..], out int id))
                seenTargets.Add(id);

        int nextActorId = _actors.Count + 10;
        int locCursor = 0;
        foreach (var flowEntry in flowsEl.EnumerateArray())
        {
            string flowId = flowEntry.TryGetProperty("id", out var idEl) ? (idEl.GetString() ?? "") : "";
            bool isKowareFlow = flowId.EndsWith(".kowaremono", StringComparison.Ordinal);
            if (!flowEntry.TryGetProperty("flow", out var flow) || !flow.TryGetProperty("nodes", out var nodes)) continue;
            foreach (var node in nodes.EnumerateObject())
            {
                if (!node.Value.TryGetProperty("transitions", out var transitions)) continue;
                foreach (var tr in transitions.EnumerateArray())
                {
                    if (isKowareFlow && tr.TryGetProperty("when", out var whenEl) &&
                        whenEl.TryGetProperty("flag", out var fEl) && fEl.GetInt32() == SceneTranslation.SwitchArgumentFlagId &&
                        whenEl.TryGetProperty("equals", out var eqEl))
                    {
                        int kid = eqEl.GetInt32();
                        if (!_kowaremonoIds.Contains(kid)) _kowaremonoIds.Add(kid);
                    }
                    if (!tr.TryGetProperty("effects", out var effects)) continue;
                    foreach (var fx in effects.EnumerateArray())
                    {
                        if (!fx.TryGetProperty("call", out var callEl)) continue;
                        string callName = callEl.GetString() ?? "";
                        if (!string.Equals(callName, "runtime.jumpCF", StringComparison.Ordinal)) continue;
                        if (!fx.TryGetProperty("ints", out var intsEl) || intsEl.GetArrayLength() < 1) continue;
                        int targetPlace = intsEl[0].GetInt32();
                        if (targetPlace <= 0 || targetPlace == State.CurrentPlaceId || !seenTargets.Add(targetPlace)) continue;
                        if (catalog.Place(targetPlace) == null) continue;

                        var pos = Walkmesh != null && locCursor < Walkmesh.Locators.Count
                            ? Walkmesh.Locators[locCursor++]
                            : _playerPosition + new Vector3(0f, 0f, 12f + seenTargets.Count * 2f);
                        _actors.Add(new FieldActor
                        {
                            Id = nextActorId++,
                            Model = $"mapjump_{targetPlace}",
                            Position = pos,
                            TalkHandler = $"exit:{targetPlace}",
                        });
                    }
                }
            }
        }
    }

    private static string ResolvePlaceEnemyModel(FieldPlace place, RetailCatalog catalog)
    {
        foreach (string actorName in place.Actors)
        {
            if (string.IsNullOrWhiteSpace(actorName)) continue;
            string candidate = $"model/enemy/{actorName}.pxy";
            if (catalog.ReadSet0(candidate) != null) return candidate;
        }
        return "model/enemy/uso001.pxy";
    }

    private void StepDefocus()
    {
        if (_overlay == null) return;
        _defocusBuffer.Clear();
        _defocus.Advance(_defocusBuffer);
        if (_defocusBuffer.Count == 0)
        {
            _overlay.ClearDefocusQuads();
            return;
        }
        var quads = new List<OverlayQuad>(_defocusBuffer.Count);
        foreach (var fx in _defocusBuffer)
            quads.Add(new OverlayQuad(fx.AreaX, fx.AreaY, fx.AreaWidth, fx.AreaHeight, fx.Window, fx.Tint));
        _overlay.SetDefocusQuads(DefocusState.PictureWidth, DefocusState.PictureHeight, quads);
    }
}
