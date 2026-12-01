// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Wol.Games.Saga3.Runtime;

public enum SkillBranch : byte { LineA, LineB }
public enum SkillKind : byte { Passive, Ether, Special }

public readonly record struct SkillNode(string Id, string Name, SkillBranch Branch, int CostSp, SkillKind Kind, int Power, string Description);

public readonly record struct EquipmentItem(string Name, string Slot, int AtkBonus, int DefBonus, int HpBonus, int EpBonus, int Price);

/// <summary>Persistent stats, equipment, and unlocked Skill Line nodes for one party member.</summary>
public sealed class PartyVitals
{
    public string Name { get; set; } = "";
    public string ModelPath { get; set; } = "";
    public int Level { get; set; } = 1;
    public int Exp { get; set; }
    public int SkillPoints { get; set; }
    public int Hp { get; set; } = 180;
    public int MaxHp { get; set; } = 180;
    public int Ep { get; set; } = 36;
    public int MaxEp { get; set; } = 36;
    public int Attack { get; set; } = 24;
    public int Defense { get; set; } = 12;
    public string Weapon { get; set; } = "Standard Issue";
    public string Armor { get; set; } = "Vector Uniform";
    public string Accessory { get; set; } = "None";
    public int WeaponAtk { get; set; }
    public int ArmorDef { get; set; }
    public int AccessoryHp { get; set; }
    public List<string> UnlockedSkills { get; set; } = new();

    public int EffectiveAttack => Attack + WeaponAtk + (UnlockedSkills.Contains("str_up") ? 6 : 0);
    public int EffectiveDefense => Defense + ArmorDef + (UnlockedSkills.Contains("vit_up") ? 5 : 0);
    public int EffectiveMaxHp => MaxHp + AccessoryHp + (UnlockedSkills.Contains("hp_up") ? 40 : 0);
    public int EffectiveMaxEp => MaxEp + (UnlockedSkills.Contains("ep_up") ? 12 : 0);
}

/// <summary>
/// Authoritative mutable gameplay state on the game thread, updated in place.
/// Holds story flags, integer variables, active field place, full 7-character party roster, formation,
/// Skill Line progression, equipment, Segment File, Database, inventory, and multi-slot Save/Load.
/// </summary>
public sealed class GameState
{
    public static readonly SkillNode[] SkillCatalog =
    {
        new("str_up", "STR +6", SkillBranch.LineA, 15, SkillKind.Passive, 6, "Permanently increases Attack by 6."),
        new("spell_ray", "Spell Ray", SkillBranch.LineA, 20, SkillKind.Ether, 95, "Beam Ether attack dealing heavy damage + Break."),
        new("medica_all", "Medica All", SkillBranch.LineB, 25, SkillKind.Ether, 120, "Restores HP to the entire active party."),
        new("vit_up", "VIT +5", SkillBranch.LineB, 15, SkillKind.Passive, 5, "Permanently increases Defense by 5."),
        new("hp_up", "Max HP +40", SkillBranch.LineA, 20, SkillKind.Passive, 40, "Permanently increases Max HP by 40."),
        new("ep_up", "Max EP +12", SkillBranch.LineB, 20, SkillKind.Passive, 12, "Permanently increases Max EP by 12."),
    };

    public static readonly EquipmentItem[] EquipmentCatalog =
    {
        new("M.W.S. Mk.II", "Weapon", 12, 0, 0, 0, 280),
        new("F-GSHOT Type-B", "Weapon", 16, 0, 0, 0, 420),
        new("Aegis Coat", "Armor", 0, 10, 0, 0, 300),
        new("Vector Plate", "Armor", 0, 16, 0, 0, 520),
        new("Vitality Ring", "Accessory", 0, 0, 60, 0, 350),
    };

    private readonly Dictionary<int, int> _flags = new();
    private readonly Dictionary<string, int> _variables = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _items = new(StringComparer.Ordinal);
    private readonly List<PartyVitals> _party = new();
    private readonly HashSet<int> _segments = new();
    private readonly HashSet<string> _database = new(StringComparer.Ordinal);

    public int CurrentPlaceId { get; set; } = 1010;
    public int ActiveDisc { get; set; } = 1;
    public int PlayTimeFrames { get; set; }
    public int Gold { get; set; }
    public int BoostGauge { get; set; } = 100;
    public int[] ActiveFormation { get; } = { 0, 1, 2 };
    public IReadOnlyList<PartyVitals> Party => _party;
    public IReadOnlyDictionary<string, int> Items => _items;
    public IReadOnlyCollection<int> UnlockedSegments => _segments;
    public IReadOnlyCollection<string> UnlockedDatabase => _database;

    public GameState() => ResetForNewGame();

    public IEnumerable<PartyVitals> ActiveParty()
    {
        foreach (int idx in ActiveFormation)
            if (idx >= 0 && idx < _party.Count) yield return _party[idx];
    }

    public void SwapFormation(int activeSlot, int partyIndex)
    {
        if (activeSlot < 0 || activeSlot >= ActiveFormation.Length || partyIndex < 0 || partyIndex >= _party.Count) return;
        for (int i = 0; i < ActiveFormation.Length; i++)
        {
            if (ActiveFormation[i] == partyIndex)
            {
                ActiveFormation[i] = ActiveFormation[activeSlot];
                break;
            }
        }
        ActiveFormation[activeSlot] = partyIndex;
    }

    public bool UnlockSkill(int partyIndex, string skillId)
    {
        if (partyIndex < 0 || partyIndex >= _party.Count) return false;
        var member = _party[partyIndex];
        if (member.UnlockedSkills.Contains(skillId)) return false;
        var node = SkillCatalog.FirstOrDefault(s => s.Id == skillId);
        if (string.IsNullOrEmpty(node.Id) || member.SkillPoints < node.CostSp) return false;
        member.SkillPoints -= node.CostSp;
        member.UnlockedSkills.Add(skillId);
        member.Hp = Math.Min(member.EffectiveMaxHp, member.Hp + (skillId == "hp_up" ? 40 : 0));
        member.Ep = Math.Min(member.EffectiveMaxEp, member.Ep + (skillId == "ep_up" ? 12 : 0));
        return true;
    }

    public bool Equip(int partyIndex, EquipmentItem item)
    {
        if (partyIndex < 0 || partyIndex >= _party.Count) return false;
        var member = _party[partyIndex];
        switch (item.Slot)
        {
            case "Weapon":
                member.Weapon = item.Name;
                member.WeaponAtk = item.AtkBonus;
                return true;
            case "Armor":
                member.Armor = item.Name;
                member.ArmorDef = item.DefBonus;
                return true;
            case "Accessory":
                member.Accessory = item.Name;
                member.AccessoryHp = item.HpBonus;
                return true;
            default:
                return false;
        }
    }

    public int GetFlag(int index) => _flags.TryGetValue(index, out int value) ? value : 0;
    public void SetFlag(int index, int value) => _flags[index] = value;

    public int GetVariable(string name) => _variables.TryGetValue(name, out int value) ? value : 0;
    public void SetVariable(string name, int value) => _variables[name] = value;

    public void UnlockSegment(int id) => _segments.Add(id);
    public void UnlockDatabaseEntry(string key) => _database.Add(key);

    public int ItemCount(string name) => _items.TryGetValue(name, out int count) ? count : 0;
    public void AddItem(string name, int count = 1) => _items[name] = ItemCount(name) + count;
    public bool ConsumeItem(string name, int count = 1)
    {
        int have = ItemCount(name);
        if (have < count) return false;
        if (have == count) _items.Remove(name);
        else _items[name] = have - count;
        return true;
    }

    public void GrantRewards(int exp, int skillPoints, int gold)
    {
        Gold += Math.Max(0, gold);
        foreach (var member in _party)
        {
            member.Exp += Math.Max(0, exp);
            member.SkillPoints += Math.Max(0, skillPoints);
            while (member.Exp >= member.Level * 100)
            {
                member.Exp -= member.Level * 100;
                member.Level++;
                member.MaxHp += 28;
                member.Hp = member.EffectiveMaxHp;
                member.MaxEp += 6;
                member.Ep = member.EffectiveMaxEp;
                member.Attack += 4;
                member.Defense += 2;
            }
        }
    }

    public void ResetForNewGame()
    {
        _flags.Clear();
        _variables.Clear();
        _items.Clear();
        _party.Clear();
        _segments.Clear();
        _database.Clear();

        CurrentPlaceId = 1010;
        ActiveDisc = 1;
        PlayTimeFrames = 0;
        Gold = 600;
        BoostGauge = 100;
        ActiveFormation[0] = 0;
        ActiveFormation[1] = 1;
        ActiveFormation[2] = 2;

        _party.Add(new PartyVitals { Name = "Shion", ModelPath = "mdl/chr/pc/C3shion00.chr", Level = 1, SkillPoints = 30, Hp = 210, MaxHp = 210, Ep = 42, MaxEp = 42, Attack = 26, Defense = 14 });
        _party.Add(new PartyVitals { Name = "KOS-MOS", ModelPath = "mdl/chr/pc/C3kosmos00.chr", Level = 1, SkillPoints = 30, Hp = 260, MaxHp = 260, Ep = 30, MaxEp = 30, Attack = 34, Defense = 18 });
        _party.Add(new PartyVitals { Name = "chaos", ModelPath = "mdl/chr/pc/C3chaos00.chr", Level = 1, SkillPoints = 30, Hp = 200, MaxHp = 200, Ep = 48, MaxEp = 48, Attack = 25, Defense = 15 });
        _party.Add(new PartyVitals { Name = "Jr.", ModelPath = "mdl/chr/pc/C3jr00.chr", Level = 1, SkillPoints = 30, Hp = 215, MaxHp = 215, Ep = 38, MaxEp = 38, Attack = 29, Defense = 14 });
        _party.Add(new PartyVitals { Name = "Ziggy", ModelPath = "mdl/chr/pc/C3ziggy00.chr", Level = 1, SkillPoints = 30, Hp = 285, MaxHp = 285, Ep = 24, MaxEp = 24, Attack = 32, Defense = 20 });
        _party.Add(new PartyVitals { Name = "MOMO", ModelPath = "mdl/chr/pc/C3momo00.chr", Level = 1, SkillPoints = 30, Hp = 185, MaxHp = 185, Ep = 54, MaxEp = 54, Attack = 24, Defense = 13 });
        _party.Add(new PartyVitals { Name = "Jin", ModelPath = "mdl/chr/pc/C3jin00.chr", Level = 1, SkillPoints = 30, Hp = 245, MaxHp = 245, Ep = 34, MaxEp = 34, Attack = 31, Defense = 17 });

        AddItem("Med Kit S", 5);
        AddItem("Med Kit M", 2);
        AddItem("Ether Pack S", 3);
        AddItem("Revive DX", 2);
        UnlockDatabaseEntry("Shion Uzuki");
        UnlockDatabaseEntry("KOS-MOS");
    }

    private sealed class SaveDocument
    {
        public int Schema { get; set; } = 2;
        public int CurrentPlaceId { get; set; }
        public int ActiveDisc { get; set; }
        public int PlayTimeFrames { get; set; }
        public int Gold { get; set; }
        public int BoostGauge { get; set; }
        public int[] ActiveFormation { get; set; } = { 0, 1, 2 };
        public Dictionary<int, int> Flags { get; set; } = new();
        public Dictionary<string, int> Variables { get; set; } = new();
        public Dictionary<string, int> Items { get; set; } = new();
        public List<int> Segments { get; set; } = new();
        public List<string> Database { get; set; } = new();
        public List<PartyVitals> Party { get; set; } = new();
    }

    public static string SlotPath(string saveRoot, int slot) =>
        Path.Combine(saveRoot, $"save_slot_{Math.Clamp(slot, 1, 3)}.json");

    public void SaveSlot(string saveRoot, int slot)
    {
        Directory.CreateDirectory(saveRoot);
        var doc = new SaveDocument
        {
            CurrentPlaceId = CurrentPlaceId,
            ActiveDisc = ActiveDisc,
            PlayTimeFrames = PlayTimeFrames,
            Gold = Gold,
            BoostGauge = BoostGauge,
            ActiveFormation = (int[])ActiveFormation.Clone(),
            Flags = new Dictionary<int, int>(_flags),
            Variables = new Dictionary<string, int>(_variables, StringComparer.Ordinal),
            Items = new Dictionary<string, int>(_items, StringComparer.Ordinal),
            Segments = _segments.ToList(),
            Database = _database.ToList(),
            Party = new List<PartyVitals>(_party),
        };
        string path = SlotPath(saveRoot, slot);
        File.WriteAllText(path, JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true }));
    }

    public bool LoadSlot(string saveRoot, int slot)
    {
        string path = SlotPath(saveRoot, slot);
        if (!File.Exists(path)) return false;
        var doc = JsonSerializer.Deserialize<SaveDocument>(File.ReadAllText(path));
        if (doc == null) return false;

        CurrentPlaceId = doc.CurrentPlaceId;
        ActiveDisc = doc.ActiveDisc;
        PlayTimeFrames = doc.PlayTimeFrames;
        Gold = doc.Gold;
        BoostGauge = doc.BoostGauge;
        if (doc.ActiveFormation.Length == 3)
            Array.Copy(doc.ActiveFormation, ActiveFormation, 3);

        _flags.Clear();
        foreach (var (k, v) in doc.Flags) _flags[k] = v;
        _variables.Clear();
        foreach (var (k, v) in doc.Variables) _variables[k] = v;
        _items.Clear();
        foreach (var (k, v) in doc.Items) _items[k] = v;
        _segments.Clear();
        foreach (int s in doc.Segments) _segments.Add(s);
        _database.Clear();
        foreach (string d in doc.Database) _database.Add(d);
        _party.Clear();
        foreach (var p in doc.Party) _party.Add(p);
        return true;
    }

    public static int LatestSaveSlot(string saveRoot)
    {
        int bestSlot = 0;
        DateTime bestTime = DateTime.MinValue;
        for (int slot = 1; slot <= 3; slot++)
        {
            string path = SlotPath(saveRoot, slot);
            if (!File.Exists(path)) continue;
            DateTime written = File.GetLastWriteTimeUtc(path);
            if (written > bestTime)
            {
                bestTime = written;
                bestSlot = slot;
            }
        }
        return bestSlot;
    }
}
