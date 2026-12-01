// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Numerics;
using Wol.Engine.Audio;
using Wol.Engine.Imaging;
using Wol.Games.Saga.Runtime;

namespace Wol.Games.Saga2.Runtime;

/// <summary>
/// Portable <see cref="ISceneHost"/> implementation for Episode II field scripts (<c>cf/sc*.sb</c>):
/// binds <c>runtime.*</c>, <c>camera.*</c>, <c>objx.*</c>, <c>enepc.*</c>, <c>talk.*</c>, <c>uwamono.*</c>,
/// and <c>cfe.*</c> syscalls onto <see cref="GameState"/>, <see cref="FieldMapState"/>, <see cref="RetailCatalog"/>,
/// and <see cref="IAudioHost"/> with zero Godot dependencies.
/// </summary>
public sealed class FieldHost : ISceneHost
{
    private readonly GameState _state;
    private readonly RetailCatalog _catalog;
    private readonly IAudioHost? _audio;
    private readonly FieldMapState? _fieldState;
    private readonly SceneStageState? _stageState;
    private readonly Action<string>? _onMessage;
    private readonly Action<SceneExit>? _onExit;

    public List<string> BoundCalls { get; } = new();
    public List<string> MenuChoices { get; } = new();
    public int MenuResult { get; private set; }

    public void SelectMenuChoice(int index)
    {
        MenuResult = index;
        MenuChoices.Clear();
    }

    public FieldHost(
        GameState state,
        RetailCatalog catalog,
        IAudioHost? audio = null,
        Action<string>? onMessage = null,
        Action<SceneExit>? onExit = null,
        FieldMapState? fieldState = null,
        SceneStageState? stageState = null)
    {
        _state = state;
        _catalog = catalog;
        _audio = audio;
        _fieldState = fieldState;
        _stageState = stageState;
        _onMessage = onMessage;
        _onExit = onExit;
    }

    public void BindNatives(IDictionary<string, Action<SceneScript, NativeCall>> natives)
    {
        natives["runtime.setFlag"] = (_, call) =>
        {
            // Episode II SB v1.0 calls runtime.setFlag(flagId, subIndex, value)
            int value = call.Ints[2] != 0 ? call.Ints[2] : call.Ints[1];
            _state.SetFlag(call.Ints[0], value);
            BoundCalls.Add($"runtime.setFlag({call.Ints[0]},{value})");
        };
        natives["runtime.getFlag"] = (_, call) =>
        {
            call.Int = _state.GetFlag(call.Ints[0]);
            BoundCalls.Add($"runtime.getFlag({call.Ints[0]})");
        };
        natives["runtime.setNumber"] = (_, call) =>
        {
            _state.SetFlag(call.Ints[0], call.Ints[1]);
            BoundCalls.Add($"runtime.setNumber({call.Ints[0]},{call.Ints[1]})");
        };
        natives["runtime.bgmse"] = (_, call) => BoundCalls.Add($"runtime.bgmse({call.Ints[0]})");
        natives["runtime.se"] = (_, call) => BoundCalls.Add($"runtime.se({call.Ints[0]})");
        natives["talk.wait"] = (_, _) => BoundCalls.Add("talk.wait()");
        natives["runtime.setPlayer"] = (_, call) =>
        {
            string? targetName = call.Ints[0] switch
            {
                0 => "Shion",
                1 => "KOS-MOS",
                2 => "Ziggy",
                3 => "MOMO",
                4 => "chaos",
                5 => "Jr.",
                6 => "Jin",
                _ => null,
            };
            if (targetName != null)
            {
                int idx = _state.Party.FindIndex(m => string.Equals(m.Name, targetName, StringComparison.OrdinalIgnoreCase));
                if (idx > 0)
                {
                    var chosen = _state.Party[idx];
                    _state.Party.RemoveAt(idx);
                    _state.Party.Insert(0, chosen);
                }
            }
            BoundCalls.Add($"runtime.setPlayer({call.Ints[0]})");
        };
        natives["runtime.setLight"] = (_, call) => BoundCalls.Add($"runtime.setLight({call.Ints[0]})");
        natives["runtime.setFog"] = (_, call) => BoundCalls.Add($"runtime.setFog({call.Ints[0]})");
        natives["runtime.setLocater"] = (_, call) =>
        {
            _fieldState?.ApplyScriptLocator(call.Ints[0]);
            BoundCalls.Add($"runtime.setLocater({call.Ints[0]})");
        };
        natives["runtime.progEffect"] = (_, call) => BoundCalls.Add($"runtime.progEffect({call.Ints[0]})");

        natives["objx.move"] = (_, call) =>
        {
            if (call.Floats.Length >= 3)
                _fieldState?.ApplyScriptActorMove(call.Ints[0], new Vector3(call.Floats[0], call.Floats[1], call.Floats[2]));
            BoundCalls.Add($"objx.move({call.Ints[0]})");
        };
        natives["objx.rotate"] = (_, call) =>
        {
            if (call.Floats.Length >= 1)
                _fieldState?.ApplyScriptActorRotate(call.Ints[0], call.Floats[0]);
            BoundCalls.Add($"objx.rotate({call.Ints[0]})");
        };
        natives["objx.scale"] = (_, call) =>
        {
            if (call.Floats.Length >= 3)
                _fieldState?.ApplyScriptActorScale(call.Ints[0], new Vector3(call.Floats[0], call.Floats[1], call.Floats[2]));
            BoundCalls.Add($"objx.scale({call.Ints[0]})");
        };
        natives["objx.disableFlags"] = (_, call) =>
        {
            _fieldState?.ApplyScriptActorVisibility(call.Ints[0], call.Ints[1] == 0);
            BoundCalls.Add($"objx.disableFlags({call.Ints[0]})");
        };
        natives["objx.enableFlags"] = (_, call) =>
        {
            _fieldState?.ApplyScriptActorVisibility(call.Ints[0], true);
            BoundCalls.Add($"objx.enableFlags({call.Ints[0]})");
        };
        natives["objx.getParam"] = (_, call) => { call.Int = 0; BoundCalls.Add($"objx.getParam({call.Ints[0]})"); };
        natives["runtime.mapChange"] = (_, call) =>
        {
            if (call.Ints[0] >= 1000)
                OnExitRequested(new SceneExit(false, call.Ints[0], call.Ints.Length > 1 ? call.Ints[1] : 0));
            BoundCalls.Add($"runtime.mapChange({call.Ints[0]})");
        };
        natives["runtime.Fade"] = (_, call) => BoundCalls.Add($"runtime.Fade({call.Ints[0]})");
        natives["runtime.message"] = (_, call) =>
        {
            if (call.References.Length > 0 && call.References[0] is string msg && msg.Length > 0)
                OnMessageChanged(msg, 0, 0, 2);
            BoundCalls.Add("runtime.message");
        };

        natives["camera.mode"] = (_, call) =>
        {
            _fieldState?.ApplyScriptCameraMode(call.Ints[0]);
            BoundCalls.Add($"camera.mode({call.Ints[0]})");
        };
        natives["camera.cfSet"] = (_, call) => BoundCalls.Add($"camera.cfSet({call.Ints[0]})");
        natives["camera.cfCamID"] = (_, call) =>
        {
            _fieldState?.ApplyScriptCameraId(call.Ints[0]);
            BoundCalls.Add($"camera.cfCamID({call.Ints[0]})");
        };
        natives["camera.cfLock"] = (_, call) => BoundCalls.Add($"camera.cfLock({call.Ints[0]})");
        natives["camera.cfRotRange"] = (_, call) => BoundCalls.Add($"camera.cfRotRange({call.Ints[0]})");
        natives["camera.cfBattleCam"] = (_, call) => BoundCalls.Add($"camera.cfBattleCam({call.Ints[0]})");
        natives["camera.SetCamPos"] = (_, call) =>
        {
            if (call.Floats.Length >= 3)
                _fieldState?.ApplyScriptCameraPos(new Vector3(call.Floats[0], call.Floats[1], call.Floats[2]));
            BoundCalls.Add("camera.SetCamPos");
        };
        natives["camera.SetCamAng"] = (_, call) => BoundCalls.Add("camera.SetCamAng");
        natives["camera.SetPers"] = (_, call) =>
        {
            float fov = call.Floats.Length > 0 && call.Floats[0] > 5f && call.Floats[0] < 120f ? call.Floats[0] : 50f;
            _fieldState?.ApplyScriptCameraPerspective(fov);
            BoundCalls.Add("camera.SetPers");
        };
        natives["camera.SetRefAct"] = (_, call) => BoundCalls.Add("camera.SetRefAct");
        natives["camera.SetRefAng"] = (_, call) => BoundCalls.Add("camera.SetRefAng");
        natives["camera.Move"] = (_, call) => BoundCalls.Add("camera.Move");

        natives["enepc.enableDrawFlags"] = (_, call) =>
        {
            _fieldState?.ApplyScriptEnemyDraw(call.Ints[0], call.Ints[1] != 0);
            BoundCalls.Add($"enepc.enableDrawFlags({call.Ints[0]})");
        };
        natives["enepc.setParamsAll"] = (_, call) => BoundCalls.Add($"enepc.setParamsAll({call.Ints[0]})");
        natives["enepc.setParams"] = (_, call) => BoundCalls.Add($"enepc.setParams({call.Ints[0]})");
        natives["enepc.Algorithm"] = (_, call) => BoundCalls.Add($"enepc.Algorithm({call.Ints[0]})");
        natives["uwamono.setCollisionSize"] = (_, call) => BoundCalls.Add($"uwamono.setCollisionSize({call.Ints[0]})");
        natives["uwamono.setDoorAll"] = (_, call) => BoundCalls.Add($"uwamono.setDoorAll({call.Ints[0]})");
        natives["uwamono.setKowaremonoAll"] = (_, call) => BoundCalls.Add($"uwamono.setKowaremonoAll({call.Ints[0]})");
        natives["camera.cfHokan"] = (_, call) => BoundCalls.Add($"camera.cfHokan({call.Ints[0]})");

        natives["talk.isDispMsg"] = (_, call) => call.Int = 0;
        natives["talk.check"] = (_, call) => call.Int = 0;
        natives["talk.smsg"] = (_, call) =>
        {
            if (call.References.Length > 0 && call.References[0] is string msg && msg.Length > 0)
                OnMessageChanged(msg, 0, 0, 2);
            BoundCalls.Add("talk.smsg");
        };
        natives["talk.msgDtl"] = (_, call) =>
        {
            if (call.References.Length > 0 && call.References[0] is string msg && msg.Length > 0)
                OnMessageChanged(msg, 0, 0, 2);
            BoundCalls.Add("talk.msgDtl");
        };
        natives["talk.menuAddItem"] = (_, call) =>
        {
            if (call.References.Length > 0 && call.References[0] is string choice && choice.Length > 0)
                MenuChoices.Add(choice);
            else
                MenuChoices.Add($"Choice {MenuChoices.Count + 1}");
            BoundCalls.Add("talk.menuAddItem");
        };
        natives["talk.menuGetResult"] = (_, call) =>
        {
            call.Int = MenuResult;
            BoundCalls.Add("talk.menuGetResult");
        };

        natives["cfe.init"] = (_, call) =>
        {
            _stageState?.ResetTimeline();
            BoundCalls.Add($"cfe.init({call.Ints[0]})");
        };
        natives["cfe.stStrtFrm"] = (_, call) =>
        {
            _stageState?.SetFrameRange(call.Ints[0], -1);
            BoundCalls.Add($"cfe.stStrtFrm({call.Ints[0]})");
        };
        natives["cfe.stEndFrm"] = (_, call) =>
        {
            _stageState?.SetFrameRange(-1, call.Ints[0]);
            BoundCalls.Add($"cfe.stEndFrm({call.Ints[0]})");
        };
        natives["cfe.stKyCm"] = (_, call) =>
        {
            if (_stageState != null && call.Floats.Length >= 6)
            {
                float fov = call.Floats.Length >= 7 && call.Floats[6] > 5f ? call.Floats[6] : 50f;
                _stageState.AddCameraKey(call.Ints[0], new Vector3(call.Floats[0], call.Floats[1], call.Floats[2]),
                    new Vector3(call.Floats[3], call.Floats[4], call.Floats[5]), fov);
            }
            BoundCalls.Add($"cfe.stKyCm({call.Ints[0]})");
        };
        natives["cfe.stKyAt"] = (_, call) =>
        {
            if (_stageState != null && call.Floats.Length >= 3)
            {
                float yaw = call.Floats.Length >= 4 ? call.Floats[3] * (MathF.PI / 180f) : 0f;
                _stageState.AddActorKey($"cfe_{call.Ints[0]}", call.Ints[1], new Vector3(call.Floats[0], call.Floats[1], call.Floats[2]), yaw);
            }
            BoundCalls.Add($"cfe.stKyAt({call.Ints[0]})");
        };
        natives["cfe.stKyLgt"] = (_, call) =>
        {
            if (_stageState != null)
            {
                byte r = (byte)Math.Clamp(call.Ints[1] > 0 ? call.Ints[1] : 190, 0, 255);
                byte g = (byte)Math.Clamp(call.Ints[2] > 0 ? call.Ints[2] : 200, 0, 255);
                byte b = (byte)Math.Clamp(call.Ints[3] > 0 ? call.Ints[3] : 224, 0, 255);
                _stageState.AddLightKey(call.Ints[0], new Rgba32(r, g, b, 255));
            }
            BoundCalls.Add($"cfe.stKyLgt({call.Ints[0]})");
        };
        natives["cfe.destroy"] = (_, _) =>
        {
            _stageState?.ResetTimeline();
            BoundCalls.Add("cfe.destroy");
        };
        natives["cfe.ldMp"] = (_, call) => BoundCalls.Add($"cfe.ldMp({call.Ints[0]})");
        natives["cfe.ldMt"] = (_, call) =>
        {
            int actorSlot = call.Ints.Length > 0 ? call.Ints[0] : 0;
            if (call.References.Length > 0 && call.References[0] is string xapPath && xapPath.Length > 0)
                _stageState?.LoadCutsceneMotion(actorSlot, xapPath);
            BoundCalls.Add($"cfe.ldMt({actorSlot})");
        };
        natives["cfe.allocMes"] = (_, call) => BoundCalls.Add($"cfe.allocMes({call.Ints[0]})");
        natives["cfe.setMes"] = (_, call) =>
        {
            int startFrm = call.Ints.Length > 0 ? call.Ints[0] : 0;
            int endFrm = call.Ints.Length > 1 ? call.Ints[1] : startFrm + 60;
            if (call.References.Length > 0 && call.References[0] is string msg && msg.Length > 0)
            {
                _stageState?.AddSubtitleCue(startFrm, endFrm, msg);
                OnMessageChanged(msg, 0, 0, 2);
            }
            if (call.References.Length > 1 && call.References[1] is string voiceRef && voiceRef.Length > 0)
                _stageState?.PlayVoice(voiceRef);
            BoundCalls.Add("cfe.setMes");
        };

        // Retail items, G.S. Campaign quests, citizens, Segment Addresses, FMVs, party & math syscalls
        natives["runtime.Item"] = (_, call) =>
        {
            int itemId = call.Ints[0];
            int qty = call.Ints[1] != 0 ? call.Ints[1] : 1;
            string itemName = "Med Kit S";
            if (_catalog.Loaded && _catalog.LoadBattleData() is { } data && itemId >= 0 && itemId < data.Items.Count)
                itemName = data.Items[itemId].Name;
            _state.AddItem(itemName, qty);
            BoundCalls.Add($"runtime.Item({itemId},{qty})");
        };
        natives["runtime.mpeg2"] = (_, call) =>
        {
            string movie = call.References.Length > 0 && call.References[0] is string s ? s : $"m{call.Ints[0]:D4}";
            OnMovieRequested(movie);
            BoundCalls.Add($"runtime.mpeg2({movie})");
        };
        natives["g2path.getQuestFlag"] = (_, call) =>
        {
            call.Int = _state.CompletedGsCampaigns.Contains(call.Ints[0]) ? 1 : 0;
            BoundCalls.Add($"g2path.getQuestFlag({call.Ints[0]})");
        };
        natives["g2path.setQuestFlag"] = (_, call) =>
        {
            if (call.Ints[1] != 0) _state.CompleteGsCampaign(call.Ints[0]);
            BoundCalls.Add($"g2path.setQuestFlag({call.Ints[0]},{call.Ints[1]})");
        };
        natives["g2path.getCitizenFlag"] = (_, call) =>
        {
            call.Int = _state.GetVariable($"citizen_{call.Ints[0]}");
            BoundCalls.Add($"g2path.getCitizenFlag({call.Ints[0]})");
        };
        natives["g2path.setCitizenFlag"] = (_, call) =>
        {
            _state.SetVariable($"citizen_{call.Ints[0]}", call.Ints[1]);
            BoundCalls.Add($"g2path.setCitizenFlag({call.Ints[0]},{call.Ints[1]})");
        };
        natives["seg.getAddrOn"] = (_, call) =>
        {
            call.Int = _state.OpenedSegments.Contains(call.Ints[0]) ? 1 : 0;
            BoundCalls.Add($"seg.getAddrOn({call.Ints[0]})");
        };
        natives["seg.addrOn"] = (_, call) =>
        {
            _state.OpenSegmentAddress(call.Ints[0]);
            BoundCalls.Add($"seg.addrOn({call.Ints[0]})");
        };
        natives["menu.ptGetLeader"] = (_, call) => { call.Int = 0; BoundCalls.Add("menu.ptGetLeader"); };
        natives["menu.ptJoin"] = (_, call) => { _state.RecruitMainParty(); BoundCalls.Add($"menu.ptJoin({call.Ints[0]})"); };
        natives["menu.ptTent"] = (_, _) =>
        {
            foreach (var p in _state.Party) { p.Hp = p.MaxHp; p.Ep = p.MaxEp; }
            BoundCalls.Add("menu.ptTent");
        };
        natives["math.random"] = (_, call) =>
        {
            int max = Math.Max(1, call.Ints[0]);
            call.Int = _state.PlayTimeFrames % max;
            BoundCalls.Add("math.random");
        };
        natives["math.sin"] = (_, call) => { call.Float = MathF.Sin(call.Floats.Length > 0 ? call.Floats[0] : 0f); BoundCalls.Add("math.sin"); };
        natives["math.cos"] = (_, call) => { call.Float = MathF.Cos(call.Floats.Length > 0 ? call.Floats[0] : 0f); BoundCalls.Add("math.cos"); };
        natives["talk.winClose"] = (_, _) => BoundCalls.Add("talk.winClose");

        // Live scripted battle, elevator, ladder, cutscene fade/voice, and BGM/ADX syscalls
        natives["enepc.Encount"] = (_, call) =>
        {
            _fieldState?.TriggerScriptBattle(call.Ints[0], forced: false);
            BoundCalls.Add($"enepc.Encount({call.Ints[0]})");
        };
        natives["enepc.setBattle"] = (_, call) =>
        {
            _fieldState?.TriggerScriptBattle(call.Ints[0], forced: true);
            BoundCalls.Add($"enepc.setBattle({call.Ints[0]})");
        };
        natives["id.elvActive"] = (_, call) =>
        {
            _fieldState?.ApplyElevatorState(call.Ints[0], call.Ints[1] != 0);
            BoundCalls.Add($"id.elvActive({call.Ints[0]},{call.Ints[1]})");
        };
        natives["ladder.setLadder"] = (_, call) =>
        {
            _fieldState?.ApplyLadderState(call.Ints[0]);
            BoundCalls.Add($"ladder.setLadder({call.Ints[0]})");
        };
        natives["cfe.stFdIn"] = (_, call) =>
        {
            _fieldState?.ApplyCutsceneFade(fadeOut: false, call.Ints[0] > 0 ? call.Ints[0] : 30);
            BoundCalls.Add("cfe.stFdIn");
        };
        natives["cfe.stFdOut"] = (_, call) =>
        {
            _fieldState?.ApplyCutsceneFade(fadeOut: true, call.Ints[0] > 0 ? call.Ints[0] : 30);
            BoundCalls.Add("cfe.stFdOut");
        };
        natives["cfe.stKySnd"] = (_, call) =>
        {
            if (_audio != null && _catalog.Loaded && call.Ints[0] > 0 &&
                _catalog.FindCutsceneVoice(call.Ints[0].ToString()) is { } path)
                _catalog.PlayArchiveAdx(_audio, "voice", path, -2f);
            BoundCalls.Add($"cfe.stKySnd({call.Ints[0]})");
        };
        natives["runtime.bgmFade"] = (_, call) =>
        {
            if (call.Ints[0] == 0) _audio?.Stop("field_bgm");
            BoundCalls.Add($"runtime.bgmFade({call.Ints[0]})");
        };
        natives["runtime.adxplay"] = (_, call) =>
        {
            if (_audio != null && _catalog.Loaded && call.References.Length > 0 && call.References[0] is string adxName &&
                _catalog.FindCutsceneVoice(adxName) is { } path)
                _catalog.PlayArchiveAdx(_audio, "voice", path, -2f);
            BoundCalls.Add("runtime.adxplay");
        };
        natives["camera.PosReset"] = (_, _) =>
        {
            _fieldState?.ResetScriptCamera();
            BoundCalls.Add("camera.PosReset");
        };
        natives["runtime.setElevator"] = (_, call) =>
        {
            _fieldState?.ApplyElevatorState(call.Ints[0], true);
            BoundCalls.Add($"runtime.setElevator({call.Ints[0]})");
        };
        natives["id.elvMove"] = (_, call) =>
        {
            _fieldState?.ApplyElevatorState(call.Ints[0], true);
            BoundCalls.Add($"id.elvMove({call.Ints[0]})");
        };
        natives["ladder.setEntrance"] = (_, call) =>
        {
            _fieldState?.ApplyLadderState(call.Ints[0]);
            BoundCalls.Add($"ladder.setEntrance({call.Ints[0]})");
        };
        natives["objx.transparent"] = (_, call) =>
        {
            _fieldState?.ApplyScriptActorVisibility(call.Ints[0], call.Ints[1] == 0);
            BoundCalls.Add($"objx.transparent({call.Ints[0]})");
        };
        natives["runtime.bgm"] = (_, call) =>
        {
            if (_audio != null && _catalog.Loaded && call.References.Length > 0 && call.References[0] is string bgmName && bgmName.Length > 0)
                _catalog.PlayArchiveAdx(_audio, "field_bgm", $"sound/adx/{bgmName}.adx", -4f);
            BoundCalls.Add("runtime.bgm");
        };

        // Remaining field, cutscene (cfe.*), camera, object, enemy, elevator, ladder, audio, and UI syscalls across all 352 retail scripts
        foreach (string name in AdditionalRetailSyscalls)
            if (!natives.ContainsKey(name))
                natives[name] = (_, _) => BoundCalls.Add(name);
    }

    private static readonly string[] AdditionalRetailSyscalls =
    {
        "cfe.stKyCm", "cfe.stFdIn", "cfe.stFrm", "cfe.destroy", "cfe.ldAt", "cfe.stKyAt", "cfe.stKyLgt",
        "cfe.ldMt", "cfe.stKyScrEff", "cfe.stFdOut", "cfe.stKyAtHd", "cfe.stKyFog", "cfe.stKyMp",
        "cfe.ldEf", "cfe.stKyEf", "cfe.ldMnt", "cfe.stKyMnt", "cfe.stKyAtPrts", "cfe.ldSnd", "cfe.stKySnd", "cfe.ldMpDev",
        "enepc.motion", "enepc.readyEnepcData", "enepc.lookat", "enepc.defaultMotion", "enepc.setSE",
        "enepc.ExMotion", "enepc.Encount", "enepc.setBattle", "enepc.setTogether", "enepc.Resigne", "enepc.Extra", "enepc.motionFace",
        "camera.SetBank", "camera.PosReset", "camera.cfSelectCHG", "camera.SetRefPos", "camera.GetRefPos",
        "camera.cfRangeMode", "camera.MoveRefMode", "camera.Shake",
        "objx.setParent", "objx.setPair", "objx.changeId", "objx.transparent", "objx.footId", "objx.setRotateTurn", "objx.offsetPivot",
        "runtime.setItai", "runtime.bgmsePos", "runtime.System", "runtime.setElevator", "runtime.Vibration",
        "runtime.bgmFade", "runtime.TimeAttack", "runtime.adxload", "runtime.adxplay", "runtime.nextBgm",
        "runtime.setLastDan", "runtime.GetAnalogR", "runtime.setMapColor", "runtime.bgm", "runtime.adx",
        "uwamono.SendSignal",
        "id.elvActive", "id.elvMove", "id.keepoff", "id.slopeSet", "id.preren", "id.elvNoOut",
        "ladder.setLadder", "ladder.setEntrance",
        "menu.ptChangeMode", "menu.ptLeave", "menu.ptSet", "menu.ptInit", "menu.ptClear", "menu.ptSetPilot", "menu.ptSetArray",
        "talk.slotWinOpen", "talk.slotWinGetResult", "talk.disableFlags", "talk.menuDeptQuest", "talk.menuDeptGetResult", "talk.reset",
        "samp.fontPut", "samp.padRead",
    };

    public void OnMovieRequested(string movieName) => _onMessage?.Invoke($"Movie: {movieName}");
    public void OnVoiceRequested(SceneStream stream)
    {
        if (_audio != null && stream.Id > 0 &&
            _catalog.FindCutsceneVoice(stream.Id.ToString()) is { } voicePath)
        {
            _catalog.PlayArchiveAdx(_audio, "voice", voicePath, volumeDb: -2f);
        }
        _onMessage?.Invoke($"Voice: {stream.Id}");
    }
    public void OnMessageChanged(string message, int windowX, int windowY, int windowLines) => _onMessage?.Invoke(message);
    public int ReadFlag(int flagId) => _state.GetFlag(flagId);

    public void OnExitRequested(SceneExit exit)
    {
        if (_catalog.Place(exit.Scene) != null)
            _state.CurrentPlaceId = exit.Scene;
        _onExit?.Invoke(exit);
    }
}
