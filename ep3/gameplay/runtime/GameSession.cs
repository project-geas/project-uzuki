// SPDX-License-Identifier: AGPL-3.0-only
using System;
using Wol.Engine.Audio;
using Wol.Engine.Display;
using Wol.Engine.UI;

namespace Wol.Games.Saga3.Runtime;

/// <summary>
/// Godot-free top-level Xenosaga Episode III game session orchestrator (mirroring <c>../saga</c>'s <c>GameSession</c>):
/// owns the authoritative <see cref="GameState"/> and coordinates all portable gameplay UI overlays
/// (<see cref="FieldMenu"/>, <see cref="BattleSession"/>, <see cref="ShopSession"/>, <see cref="SkillLineSession"/>,
/// <see cref="EquipmentSession"/>, <see cref="DatabaseSession"/>, <see cref="SegmentFileSession"/>,
/// <see cref="AreaTravelSession"/>, <see cref="ExtraMenuSession"/>, <see cref="HakoxSession"/>, and
/// <see cref="CutscenePlayer"/>).
/// </summary>
public sealed class GameSession
{
    public GameState State { get; } = new();
    public FieldMenu FieldMenu { get; }
    public BattleSession Battle { get; }
    public ShopSession Shop { get; }
    public SkillLineSession Skills { get; }
    public EquipmentSession Equipment { get; }
    public DatabaseSession Database { get; }
    public SegmentFileSession Segments { get; }
    public AreaTravelSession AreaTravel { get; }
    public ExtraMenuSession ExtraMenu { get; }
    public HakoxSession Hakox { get; }
    public CutscenePlayer Cutscene { get; }

    public bool AnyOverlayActive =>
        FieldMenu.IsOpen || Battle.Active || Shop.IsOpen || Skills.IsOpen ||
        Equipment.IsOpen || Database.IsOpen || Segments.IsOpen ||
        AreaTravel.IsOpen || ExtraMenu.IsOpen || Hakox.Active || Cutscene.Active;

    public GameSession(RetailCatalog catalog, IUIOverlay? uiOverlay = null, IAudioHost? audio = null, IScreenOverlay? screen = null)
    {
        FieldMenu = new FieldMenu(uiOverlay, catalog.MenuStrings);
        Battle = new BattleSession(uiOverlay);
        Shop = new ShopSession(uiOverlay);
        Skills = new SkillLineSession(uiOverlay);
        Equipment = new EquipmentSession(uiOverlay);
        Database = new DatabaseSession(uiOverlay, catalog);
        Segments = new SegmentFileSession(uiOverlay);
        AreaTravel = new AreaTravelSession(uiOverlay);
        ExtraMenu = new ExtraMenuSession(uiOverlay, catalog);
        Hakox = new HakoxSession(uiOverlay);
        Cutscene = new CutscenePlayer(catalog, audio, screen);

        FieldMenu.ShopRequested += () => Shop.Open(State);
        FieldMenu.SkillLineRequested += () => Skills.Open(State);
        FieldMenu.EquipmentRequested += () => Equipment.Open(State);
        FieldMenu.DatabaseRequested += () => Database.Open(State);
        FieldMenu.SegmentFileRequested += () => Segments.Open(State);
        FieldMenu.AreaTravelRequested += () => AreaTravel.Open(State, catalog);
        FieldMenu.HakoxRequested += () => StartRetailHakox(catalog);

        ExtraMenu.HakoxRequested += () => StartRetailHakox(catalog);
        ExtraMenu.DatabaseRequested += () => Database.Open(State);
        ExtraMenu.CutsceneRequested += name => Cutscene.Start(name);
    }

    public void StartRetailHakox(RetailCatalog catalog, int world = 0, int stage = 0)
    {
        string bmpPath = $"mg1/com/Stage/Stage_{world:D2}{stage:D2}.BMP";
        if (catalog.ReadSet0(bmpPath) is { } bmpBytes)
        {
            Hakox.StartRetailStage(HakoxRules.ParseStageBmp(bmpBytes, world, stage));
            return;
        }
        Hakox.Start(stage + 1);
    }

    public void RestorePartyAtSavePoint()
    {
        foreach (var member in State.Party)
        {
            member.Hp = member.EffectiveMaxHp;
            member.Ep = member.EffectiveMaxEp;
        }
    }
}
