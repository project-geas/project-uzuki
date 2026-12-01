// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Wol.Games.Saga2.Installation;

namespace Wol.Games.Saga2.Runtime;

/// <summary>Persistent RPG vitals for one Xenosaga Episode II party member.</summary>
public sealed class PartyVitals
{
    public string Name { get; set; } = "";
    public int Level { get; set; } = 1;
    public int Exp { get; set; }
    public int Hp { get; set; }
    public int MaxHp { get; set; }
    public int Ep { get; set; }
    public int MaxEp { get; set; }
    public int Attack { get; set; }
    public int Defense { get; set; }
    public int Stock { get; set; } // 0..3
    public int SkillPoints { get; set; }
    public int ClassPoints { get; set; }
}

public readonly record struct SkillDefinition(string Name, string ClassTier, int SpCost, int CpCost, string Description);

/// <summary>
/// Authoritative mutable gameplay state on the game thread, updated in place.
/// Holds story flags, integer variables, active field place, party roster/vitals, Boost gauge, inventory,
/// skill/class progression, G.S. Campaign completion, disc tracking, and JSON Save/Load serialization.
/// </summary>
public sealed class GameState
{
    public static readonly SkillDefinition[] SkillCatalog =
    {
        new("Analyze", "Class A", 10, 5, "Reveals enemy HP and B/C Zone Break chain."),
        new("Medica", "Class A", 12, 8, "Restores party HP with Ether."),
        new("EP Half", "Class B", 25, 15, "Halves Ether EP consumption in battle."),
        new("Boost +1", "Class B", 30, 20, "Increases Boost Gauge gain per hit."),
        new("Combo Boost", "Class C", 35, 25, "Boosts Zone B/C chain damage by +20%."),
        new("ST Double", "Class D", 45, 30, "Gains +2 Stock on each Stock turn."),
        new("Medica All", "Class E", 60, 40, "Restores HP to the entire active party."),
        new("Rebound", "Class F", 75, 50, "Survives a fatal blow with 1 HP once per battle."),
        new("Inner Peace", "Class G", 90, 60, "Restores EP automatically each turn."),
        new("Focus II", "Class H", 120, 80, "Significantly increases critical & Break rate."),
        new("Secret Key 1", "Secret", 150, 100, "Unlocks sealed Secret Skill Grid tier."),
    };

    private readonly Dictionary<int, int> _flags = new();
    private readonly Dictionary<string, int> _variables = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _inventory = new(StringComparer.Ordinal);

    public int CurrentPlaceId { get; set; } = 1010;
    public int ActiveDisc { get; set; } = 1;
    public bool ClearData { get; set; }
    public int PlayTimeFrames { get; set; }
    public int BoostGauge { get; set; } = 100; // 0..300 (100 per Boost stock)
    public int Gold { get; set; } = 1500;
    public List<PartyVitals> Party { get; } = new();
    public List<PartyVitals> EsUnits { get; } = new();
    public Dictionary<string, string> EsCoPilots { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> EsEquippedWeapons { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> EsEquippedArmor { get; } = new(StringComparer.Ordinal);
    public HashSet<string> UnlockedSkills { get; } = new(StringComparer.Ordinal);
    public HashSet<int> CompletedGsCampaigns { get; } = new();
    public HashSet<int> OpenedSegments { get; } = new();

    public GameState() => ResetForNewGame();

    public bool OpenSegmentAddress(int segmentId)
    {
        if (segmentId is < 1 or > 18 || !OpenedSegments.Add(segmentId)) return false;
        AddItem($"Decoder {segmentId:D2} Reward", 1);
        GrantRewards(exp: 0, skillPoints: 40, classPoints: 25);
        return true;
    }

    public bool CompleteGsCampaign(int campaignId)
    {
        if (campaignId is < 1 or > 36 || !CompletedGsCampaigns.Add(campaignId)) return false;
        GrantRewards(exp: 0, skillPoints: 50, classPoints: 30);
        return true;
    }

    public bool UnlockSkill(string skillName, int spCost, int cpCost)
    {
        if (Party.Count == 0 || UnlockedSkills.Contains(skillName)) return false;
        var leader = Party[0];
        if (leader.SkillPoints < spCost || leader.ClassPoints < cpCost) return false;
        leader.SkillPoints -= spCost;
        leader.ClassPoints -= cpCost;
        UnlockedSkills.Add(skillName);
        return true;
    }

    public int GetFlag(int index) => _flags.TryGetValue(index, out int value) ? value : 0;
    public void SetFlag(int index, int value) => _flags[index] = value;

    /// <summary>
    /// Updates party and E.S. base vitals from the retail <c>yamamoto/batdat.us</c> table so combat uses
    /// authentic Episode II stats.
    /// </summary>
    public void ApplyRetailBaseStats(RetailBattleData data)
    {
        foreach (var member in Party)
        {
            if (data.FindParty(member.Name) is not { } stats) continue;
            bool wasFull = member.Hp <= 0 || member.Hp == member.MaxHp;
            member.MaxHp = stats.Hp;
            member.Hp = wasFull ? stats.Hp : Math.Min(member.Hp, stats.Hp);
            bool epFull = member.Ep <= 0 || member.Ep == member.MaxEp;
            member.MaxEp = Math.Max(1, stats.Ep);
            member.Ep = epFull ? member.MaxEp : Math.Min(member.Ep, member.MaxEp);
            member.Attack = Math.Max(1, stats.Str);
            member.Defense = Math.Max(1, stats.Vit);
        }
        foreach (var es in EsUnits)
        {
            if (data.FindParty(es.Name.Replace(" ", "")) is not { } stats &&
                data.FindParty(es.Name) is not { } stats2) continue;
            var s = data.FindParty(es.Name.Replace(" ", "")) ?? data.FindParty(es.Name)!.Value;
            bool wasFull = es.Hp <= 0 || es.Hp == es.MaxHp;
            es.MaxHp = s.Hp;
            es.Hp = wasFull ? s.Hp : Math.Min(es.Hp, s.Hp);
            bool epFull = es.Ep <= 0 || es.Ep == es.MaxEp;
            es.MaxEp = Math.Max(1, s.Ep);
            es.Ep = epFull ? es.MaxEp : Math.Min(es.Ep, es.MaxEp);
            es.Attack = Math.Max(1, s.Str);
            es.Defense = Math.Max(1, s.Vit);
        }
    }

    public int GetVariable(string name) => _variables.TryGetValue(name, out int value) ? value : 0;
    public void SetVariable(string name, int value) => _variables[name] = value;

    public int ItemCount(string name) => _inventory.TryGetValue(name, out int count) ? count : 0;
    public void AddItem(string name, int count) => _inventory[name] = Math.Max(0, ItemCount(name) + count);

    public bool ConsumeItem(string name, int count)
    {
        int current = ItemCount(name);
        if (current < count) return false;
        _inventory[name] = current - count;
        return true;
    }

    public void GrantRewards(int exp, int skillPoints, int classPoints)
    {
        foreach (var member in Party)
        {
            member.Exp += exp;
            member.SkillPoints += skillPoints;
            member.ClassPoints += classPoints;
            int nextThreshold = member.Level * 120;
            while (member.Exp >= nextThreshold)
            {
                member.Level++;
                member.MaxHp += 24;
                member.Hp = member.MaxHp;
                member.MaxEp += 4;
                member.Ep = member.MaxEp;
                member.Attack += 3;
                member.Defense += 2;
                nextThreshold = member.Level * 120;
            }
        }
    }

    public void RecruitMainParty(RetailBattleData? retailData = null)
    {
        var names = new[] { "Shion", "KOS-MOS", "Jin", "Jr.", "Ziggy", "MOMO", "chaos" };
        Party.Clear();
        foreach (string name in names)
        {
            Party.Add(new PartyVitals
            {
                Name = name,
                Level = 5,
                Hp = 340,
                MaxHp = 340,
                Ep = 65,
                MaxEp = 65,
                Attack = 38,
                Defense = 22,
                Stock = 1,
            });
        }
        if (retailData != null) ApplyRetailBaseStats(retailData);
    }

    public void SwapPartyMembers(int indexA, int indexB)
    {
        if ((uint)indexA >= (uint)Party.Count || (uint)indexB >= (uint)Party.Count || indexA == indexB) return;
        (Party[indexA], Party[indexB]) = (Party[indexB], Party[indexA]);
    }

    public void ResetForNewGame()
    {
        _flags.Clear();
        _variables.Clear();
        _inventory.Clear();
        _inventory["Med Kit S"] = 5;
        _inventory["Med Kit M"] = 2;
        _inventory["Ether Pack S"] = 2;
        _inventory["Revive"] = 2;
        UnlockedSkills.Clear();
        CompletedGsCampaigns.Clear();
        OpenedSegments.Clear();
        CurrentPlaceId = 1010;
        ActiveDisc = 1;
        ClearData = false;
        PlayTimeFrames = 0;
        BoostGauge = 100;
        Gold = 1500;

        Party.Clear();
        Party.Add(new PartyVitals
        {
            Name = "chaos",
            Level = 1,
            Hp = 210,
            MaxHp = 210,
            Ep = 45,
            MaxEp = 45,
            Attack = 26,
            Defense = 15,
            Stock = 1,
        });
        Party.Add(new PartyVitals
        {
            Name = "Canaan",
            Level = 1,
            Hp = 230,
            MaxHp = 230,
            Ep = 40,
            MaxEp = 40,
            Attack = 28,
            Defense = 16,
            Stock = 1,
        });

        EsUnits.Clear();
        EsUnits.Add(new PartyVitals { Name = "E.S. Asher", Level = 1, Hp = 1200, MaxHp = 1200, Ep = 80, MaxEp = 80, Attack = 95, Defense = 55, Stock = 1 });
        EsUnits.Add(new PartyVitals { Name = "E.S. Dinah", Level = 1, Hp = 1050, MaxHp = 1050, Ep = 100, MaxEp = 100, Attack = 105, Defense = 48, Stock = 1 });
        EsUnits.Add(new PartyVitals { Name = "E.S. Zebulun", Level = 1, Hp = 980, MaxHp = 980, Ep = 120, MaxEp = 120, Attack = 88, Defense = 45, Stock = 1 });
        EsUnits.Add(new PartyVitals { Name = "E.S. Reuben", Level = 1, Hp = 1150, MaxHp = 1150, Ep = 90, MaxEp = 90, Attack = 102, Defense = 52, Stock = 1 });
        EsCoPilots.Clear();
        EsCoPilots["E.S. Asher"] = "Canaan";
        EsCoPilots["E.S. Dinah"] = "KOS-MOS";
        EsCoPilots["E.S. Zebulun"] = "MOMO";
        EsCoPilots["E.S. Reuben"] = "Jin";
        EsEquippedWeapons.Clear();
        EsEquippedWeapons["E.S. Asher"] = "Default Cannon";
        EsEquippedWeapons["E.S. Dinah"] = "Default Blade";
        EsEquippedArmor.Clear();
        EsEquippedArmor["E.S. Asher"] = "Standard Frame";
        EsEquippedArmor["E.S. Dinah"] = "Standard Frame";

        _inventory["Med Kit S"] = 5;
        _inventory["Ether Pack S"] = 3;
    }

    public void SaveToFile(string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var payload = new
        {
            place_id = CurrentPlaceId,
            active_disc = ActiveDisc,
            clear_data = ClearData,
            play_time_frames = PlayTimeFrames,
            boost_gauge = BoostGauge,
            gold = Gold,
            flags = _flags,
            variables = _variables,
            inventory = _inventory,
            unlocked_skills = UnlockedSkills,
            completed_gs_campaigns = CompletedGsCampaigns,
            opened_segments = OpenedSegments,
            es_copilots = EsCoPilots,
            es_weapons = EsEquippedWeapons,
            es_armor = EsEquippedArmor,
            party = Party,
        };
        File.WriteAllText(path, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
    }

    public bool LoadFromFile(string path)
    {
        if (!File.Exists(path)) return false;
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;

        CurrentPlaceId = root.GetProperty("place_id").GetInt32();
        ActiveDisc = root.GetProperty("active_disc").GetInt32();
        ClearData = root.TryGetProperty("clear_data", out var clearEl) && clearEl.GetBoolean();
        PlayTimeFrames = root.GetProperty("play_time_frames").GetInt32();
        BoostGauge = root.GetProperty("boost_gauge").GetInt32();
        Gold = root.TryGetProperty("gold", out var goldEl) ? goldEl.GetInt32() : 1500;

        _flags.Clear();
        foreach (var prop in root.GetProperty("flags").EnumerateObject())
            if (int.TryParse(prop.Name, out int key)) _flags[key] = prop.Value.GetInt32();

        _variables.Clear();
        foreach (var prop in root.GetProperty("variables").EnumerateObject())
            _variables[prop.Name] = prop.Value.GetInt32();

        _inventory.Clear();
        _inventory["Med Kit S"] = 5;
        _inventory["Med Kit M"] = 2;
        _inventory["Ether Pack S"] = 2;
        _inventory["Revive"] = 2;
        foreach (var prop in root.GetProperty("inventory").EnumerateObject())
            _inventory[prop.Name] = prop.Value.GetInt32();

        UnlockedSkills.Clear();
        if (root.TryGetProperty("unlocked_skills", out var skillsEl))
            foreach (var el in skillsEl.EnumerateArray())
                if (el.GetString() is { Length: > 0 } s) UnlockedSkills.Add(s);

        CompletedGsCampaigns.Clear();
        if (root.TryGetProperty("completed_gs_campaigns", out var gsEl))
            foreach (var el in gsEl.EnumerateArray())
                CompletedGsCampaigns.Add(el.GetInt32());

        OpenedSegments.Clear();
        if (root.TryGetProperty("opened_segments", out var segEl))
            foreach (var el in segEl.EnumerateArray())
                OpenedSegments.Add(el.GetInt32());

        if (root.TryGetProperty("es_copilots", out var cpEl))
        {
            EsCoPilots.Clear();
            foreach (var prop in cpEl.EnumerateObject())
                EsCoPilots[prop.Name] = prop.Value.GetString() ?? "";
        }
        if (root.TryGetProperty("es_weapons", out var wpEl))
        {
            EsEquippedWeapons.Clear();
            foreach (var prop in wpEl.EnumerateObject())
                EsEquippedWeapons[prop.Name] = prop.Value.GetString() ?? "";
        }
        if (root.TryGetProperty("es_armor", out var arEl))
        {
            EsEquippedArmor.Clear();
            foreach (var prop in arEl.EnumerateObject())
                EsEquippedArmor[prop.Name] = prop.Value.GetString() ?? "";
        }

        Party.Clear();
        var loadedParty = JsonSerializer.Deserialize<List<PartyVitals>>(root.GetProperty("party").GetRawText());
        if (loadedParty != null) Party.AddRange(loadedParty);
        return Party.Count > 0;
    }
}
