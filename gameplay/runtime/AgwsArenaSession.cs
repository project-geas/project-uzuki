// SPDX-License-Identifier: AGPL-3.0-only
using System;
using Wol.Engine.Imaging;
using Wol.Engine.UI;

namespace Wol.Games.Saga.Runtime;

/// <summary>Godot-free AGWS Battling Arena session driving <see cref="IUIOverlay"/>.</summary>
public sealed class AgwsArenaSession
{
    private static readonly Rgba32 Backdrop = new(20, 10, 10, 235);

    private readonly IUIOverlay? _overlay;
    private Random _rng = Random.Shared;
    private GameState? _state;
    private int _frameIndex;
    private bool _active;
    private string _log = "";

    public AgwsArenaSession(IUIOverlay? overlay = null)
    {
        _overlay = overlay;
        if (_overlay != null) _overlay.ActionPressed += OnAction;
    }

    public AgwsMech? PlayerMech { get; private set; }
    public AgwsMech? CpuMech { get; private set; }
    public int Tier { get; private set; }
    public int Wins { get; private set; }
    public AgwsOutcome Result { get; private set; }
    public bool Active => _active;

    public event Action? Closed;

    public void Open(GameState state, int frameIndex = 0, int tier = 0, Random? rng = null)
    {
        _state = state;
        _rng = rng ?? Random.Shared;
        _frameIndex = Math.Clamp(frameIndex, 0, AgwsArenaRules.PlayerFrames.Length - 1);
        Wins = 0;
        _active = true;
        StartMatch(tier);
    }

    // Retail batdat.bin A.G.W.S. unit numbers: 17=VX-10000, 24=AG-02, 22=VX-4000, 18=VX-20000.
    private static readonly int[] PlayerUnitIds = { 17, 24, 22 };
    private static readonly int[] OpponentUnitIds = { 18, 22, 24 };

    private AgwsFrameSpec RetailSpec(int unitId, AgwsFrameSpec fallback)
    {
        if (_state?.Units is not { } units || units.Numbered(unitId) is not { } rec) return fallback;
        var parts = units.AgwsParts(unitId);
        int hp = Math.Max(1, rec.Hp + parts.Hp);
        int atk = Math.Max(1, rec.Strength + parts.Strength);
        int def = Math.Max(1, rec.Vitality + parts.Vitality);
        return fallback with { MaxHp = hp, Attack = atk, Defense = def };
    }

    public void StartMatch(int tier)
    {
        Tier = Math.Clamp(tier, 0, AgwsArenaRules.ArenaOpponents.Length - 1);
        var playerSpec = RetailSpec(PlayerUnitIds[_frameIndex % PlayerUnitIds.Length], AgwsArenaRules.PlayerFrames[_frameIndex]);
        var cpuSpec = RetailSpec(OpponentUnitIds[Tier % OpponentUnitIds.Length], AgwsArenaRules.ArenaOpponents[Tier]);
        PlayerMech = new AgwsMech(playerSpec);
        CpuMech = new AgwsMech(cpuSpec);
        Result = AgwsOutcome.Ongoing;
        _log = $"Tier {Tier + 1} Match: {PlayerMech.Spec.Name} vs {CpuMech.Spec.Name}!";
        Refresh();
    }

    public void Close()
    {
        _active = false;
        _overlay?.Hide();
        Closed?.Invoke();
    }

    public AgwsOutcome ExecuteAction(AgwsActionKind action)
    {
        if (Result != AgwsOutcome.Ongoing || PlayerMech == null || CpuMech == null) return Result;
        PlayerMech.Guarding = false;
        string playerMsg;
        switch (action)
        {
            case AgwsActionKind.Strike:
            {
                int dmg = ComputeDamage(PlayerMech.Spec.Attack, CpuMech.Spec.Defense, CpuMech.Guarding, 1.0f);
                CpuMech.Hp = Math.Max(0, CpuMech.Hp - dmg);
                PlayerMech.En = Math.Min(PlayerMech.Spec.MaxEn, PlayerMech.En + 10);
                playerMsg = $"{PlayerMech.Spec.Name} strikes for {dmg} damage!";
                break;
            }
            case AgwsActionKind.Weapon:
            {
                if (PlayerMech.En < 30) { _log = "Need 30 EN to fire Heavy Weapon."; Refresh(); return Result; }
                PlayerMech.En -= 30;
                int dmg = ComputeDamage(PlayerMech.Spec.Attack, CpuMech.Spec.Defense, CpuMech.Guarding, 1.65f);
                CpuMech.Hp = Math.Max(0, CpuMech.Hp - dmg);
                playerMsg = $"{PlayerMech.Spec.Name} fires Heavy Weapon for {dmg} damage!";
                break;
            }
            case AgwsActionKind.Guard:
                PlayerMech.Guarding = true;
                PlayerMech.En = Math.Min(PlayerMech.Spec.MaxEn, PlayerMech.En + 25);
                playerMsg = $"{PlayerMech.Spec.Name} raises Guard (+25 EN).";
                break;
            case AgwsActionKind.Special:
            {
                if (PlayerMech.En < 60) { _log = "Need 60 EN for W-ACT Special."; Refresh(); return Result; }
                PlayerMech.En -= 60;
                int dmg = ComputeDamage(PlayerMech.Spec.Attack, CpuMech.Spec.Defense / 2, CpuMech.Guarding, 2.25f);
                CpuMech.Hp = Math.Max(0, CpuMech.Hp - dmg);
                playerMsg = $"{PlayerMech.Spec.Name} unleashes W-ACT for {dmg} damage!";
                break;
            }
            default:
                return Result;
        }

        if (!CpuMech.Alive)
        {
            Result = AgwsOutcome.Victory;
            Wins++;
            _state?.AddGold(CpuMech.Spec.RewardGold);
            _log = $"{playerMsg}\nVICTORY! Earned {CpuMech.Spec.RewardGold} G (Gold: {_state?.Gold ?? 0} G).";
            Refresh();
            return Result;
        }

        CpuMech.Guarding = false;
        int roll = _rng.Next(100);
        string cpuMsg;
        if (CpuMech.En >= 60 && roll < 20)
        {
            CpuMech.En -= 60;
            int dmg = ComputeDamage(CpuMech.Spec.Attack, PlayerMech.Spec.Defense / 2, PlayerMech.Guarding, 2.0f);
            PlayerMech.Hp = Math.Max(0, PlayerMech.Hp - dmg);
            cpuMsg = $"{CpuMech.Spec.Name} unleashes W-ACT for {dmg} damage!";
        }
        else if (CpuMech.En >= 30 && roll < 55)
        {
            CpuMech.En -= 30;
            int dmg = ComputeDamage(CpuMech.Spec.Attack, PlayerMech.Spec.Defense, PlayerMech.Guarding, 1.5f);
            PlayerMech.Hp = Math.Max(0, PlayerMech.Hp - dmg);
            cpuMsg = $"{CpuMech.Spec.Name} fires Heavy Weapon for {dmg} damage.";
        }
        else if (CpuMech.En < 20 && roll < 80)
        {
            CpuMech.Guarding = true;
            CpuMech.En = Math.Min(CpuMech.Spec.MaxEn, CpuMech.En + 25);
            cpuMsg = $"{CpuMech.Spec.Name} guards and recharges EN.";
        }
        else
        {
            int dmg = ComputeDamage(CpuMech.Spec.Attack, PlayerMech.Spec.Defense, PlayerMech.Guarding, 1.0f);
            PlayerMech.Hp = Math.Max(0, PlayerMech.Hp - dmg);
            CpuMech.En = Math.Min(CpuMech.Spec.MaxEn, CpuMech.En + 10);
            cpuMsg = $"{CpuMech.Spec.Name} strikes for {dmg} damage.";
        }

        if (!PlayerMech.Alive)
        {
            Result = AgwsOutcome.Defeat;
            _log = $"{playerMsg}\n{cpuMsg}\nDEFEAT! {PlayerMech.Spec.Name} disabled.";
        }
        else
        {
            _log = $"{playerMsg}\n{cpuMsg}";
        }
        Refresh();
        return Result;
    }

    private static int ComputeDamage(int atk, int def, bool guarding, float multiplier)
    {
        int raw = Math.Max(8, (int)MathF.Round(atk * multiplier) - def);
        return guarding ? Math.Max(4, raw / 2) : raw;
    }

    private void OnAction(string id)
    {
        switch (id)
        {
            case "strike": ExecuteAction(AgwsActionKind.Strike); break;
            case "weapon": ExecuteAction(AgwsActionKind.Weapon); break;
            case "guard": ExecuteAction(AgwsActionKind.Guard); break;
            case "special": ExecuteAction(AgwsActionKind.Special); break;
            case "next": StartMatch(Tier + 1); break;
            case "leave": Close(); break;
        }
    }

    private void Refresh()
    {
        if (_overlay == null || !_active || PlayerMech == null || CpuMech == null) return;
        bool ongoing = Result == AgwsOutcome.Ongoing;
        var buttons = new UIPanelButton[]
        {
            new("strike", "Strike", !ongoing, true),
            new("weapon", "Weapon (30 EN)", !ongoing || PlayerMech.En < 30),
            new("guard", "Guard (+25 EN)", !ongoing),
            new("special", "W-ACT (60 EN)", !ongoing || PlayerMech.En < 60),
            new("next", "Next Tier", Result != AgwsOutcome.Victory || Tier + 1 >= AgwsArenaRules.ArenaOpponents.Length),
            new("leave", "Leave"),
        };
        _overlay.Present(new UIPanelDocument(
            $"AGWS BATTLING ARENA — Tier {Tier + 1}/{AgwsArenaRules.ArenaOpponents.Length}  |  Gold: {_state?.Gold ?? 0} G",
            $"YOU: {PlayerMech.Spec.Name}  HP {PlayerMech.Hp}/{PlayerMech.Spec.MaxHp}  EN {PlayerMech.En}/{PlayerMech.Spec.MaxEn}\n"
            + $"CPU: {CpuMech.Spec.Name}  HP {CpuMech.Hp}/{CpuMech.Spec.MaxHp}  EN {CpuMech.En}/{CpuMech.Spec.MaxEn}",
            _log, buttons, Backdrop, 560f));
    }
}
