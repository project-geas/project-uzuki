// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Wol.Games.Saga2.Installation;

/// <summary>Retail combatant stat record decoded from <c>yamamoto/batdat.us</c> (section 0 party/E.S., section 1 enemies).</summary>
public readonly record struct RetailCombatantStats(
    int Index,
    string Name,
    int Hp,
    int Ep,
    int Str,
    int Vit,
    int Eatk,
    int Edef,
    bool IsEs,
    byte BreakZone0 = 2,
    byte BreakZone1 = 4,
    byte BreakZone2 = 0,
    byte BreakZone3 = 0,
    byte FireAffinity = 20,
    byte IceAffinity = 20,
    byte ThunderAffinity = 20,
    byte AuraAffinity = 20);

/// <summary>Retail Second Miltia Citizen Directory record decoded from <c>iwase/Citizen.txt</c>.</summary>
public readonly record struct RetailCitizenEntry(
    int Number,
    string Name,
    string Sex,
    string Age,
    string Hobby,
    string Profile);

/// <summary>Named item, skill, ether, double tech, secret key, or decoder decoded from <c>yamamoto/batdat.us</c>.</summary>
public readonly record struct RetailNamedEntry(int Index, string Name, string Description);

/// <summary>Retail G.S. Campaign quest decoded from <c>iwase/QuestMes.txt</c>.</summary>
public readonly record struct RetailQuestEntry(
    int Number,
    string Subject,
    string Location,
    string Client,
    string InProgressText,
    string SucceededText);

/// <summary>Retail Segment Address record decoded from <c>iwase/Treasure.txt</c>.</summary>
public readonly record struct RetailSegmentAddress(
    int Number,
    string Item,
    string Location,
    string Description);

/// <summary>Retail breakable field object decoded from <c>matumoto/kowaremono.dat</c> (stride 0x30).</summary>
public readonly record struct RetailBreakableDef(int Index, string ModelName, float Scale, int DropItemId);

/// <summary>Retail treasure chest decoded from <c>matumoto/treasurebox.dat</c> (stride 0x08).</summary>
public readonly record struct RetailTreasureBoxDef(int Index, ushort ChestType, ushort Category, ushort ItemId, ushort Quantity);

/// <summary>Retail enemy encounter formation decoded from <c>matumoto/enemyorder.dat</c> (stride 0x10).</summary>
public readonly record struct RetailEnemyOrderDef(int Index, ushort FormationId, ushort Count, byte PrimaryEnemySlot, byte[] EnemySlots);

/// <summary>
/// Parses Xenosaga Episode II's retail US RPG databases from <c>XENOSAGA.0x</c>:
/// <c>yamamoto/batdat.us</c> (19-section battle database), <c>iwase/QuestMes.txt</c> (G.S. Campaign),
/// <c>iwase/Treasure.txt</c> (Segment Addresses), <c>yosikawa/Location.txd</c> (location names), and
/// <c>matumoto/kowaremono.dat</c>, <c>treasurebox.dat</c>, <c>enemyorder.dat</c>.
/// </summary>
public sealed class RetailBattleData
{
    private const int CombatantStride = 0x5c;

    public IReadOnlyList<RetailCombatantStats> Party { get; }
    public IReadOnlyList<RetailCombatantStats> Enemies { get; }
    public IReadOnlyList<RetailNamedEntry> Skills { get; }
    public IReadOnlyList<RetailNamedEntry> EsArmor { get; }
    public IReadOnlyList<RetailNamedEntry> Items { get; }
    public IReadOnlyList<RetailNamedEntry> SecretKeys { get; }
    public IReadOnlyList<RetailNamedEntry> Decoders { get; }
    public IReadOnlyList<RetailNamedEntry> DoubleTechs { get; }
    public IReadOnlyList<RetailNamedEntry> EsSpecials { get; }
    public IReadOnlyList<RetailNamedEntry> EsWeapons { get; }
    public IReadOnlyList<RetailQuestEntry> Quests { get; }
    public IReadOnlyList<RetailSegmentAddress> SegmentAddresses { get; }
    public IReadOnlyList<string> Locations { get; }
    public IReadOnlyList<RetailBreakableDef> Breakables { get; }
    public IReadOnlyList<RetailTreasureBoxDef> TreasureBoxes { get; }
    public IReadOnlyList<RetailEnemyOrderDef> EnemyOrders { get; }
    public IReadOnlyList<RetailCitizenEntry> Citizens { get; }
    public IReadOnlyList<string> Tutorials { get; }

    private RetailBattleData(
        List<RetailCombatantStats> party,
        List<RetailCombatantStats> enemies,
        List<RetailNamedEntry> skills,
        List<RetailNamedEntry> esArmor,
        List<RetailNamedEntry> items,
        List<RetailNamedEntry> secretKeys,
        List<RetailNamedEntry> decoders,
        List<RetailNamedEntry> doubleTechs,
        List<RetailNamedEntry> esSpecials,
        List<RetailNamedEntry> esWeapons,
        List<RetailQuestEntry> quests,
        List<RetailSegmentAddress> segmentAddresses,
        List<string> locations,
        List<RetailBreakableDef> breakables,
        List<RetailTreasureBoxDef> treasureBoxes,
        List<RetailEnemyOrderDef> enemyOrders,
        List<RetailCitizenEntry> citizens,
        List<string> tutorials)
    {
        Party = party;
        Enemies = enemies;
        Skills = skills;
        EsArmor = esArmor;
        Items = items;
        SecretKeys = secretKeys;
        Decoders = decoders;
        DoubleTechs = doubleTechs;
        EsSpecials = esSpecials;
        EsWeapons = esWeapons;
        Quests = quests;
        SegmentAddresses = segmentAddresses;
        Locations = locations;
        Breakables = breakables;
        TreasureBoxes = treasureBoxes;
        EnemyOrders = enemyOrders;
        Citizens = citizens;
        Tutorials = tutorials;
    }

    public RetailCombatantStats? FindParty(string name)
    {
        foreach (var p in Party)
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) return p;
        return null;
    }

    public RetailCombatantStats? FindEnemy(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        foreach (var e in Enemies)
            if (string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase)) return e;
        foreach (var e in Enemies)
            if (e.Name.Contains(name, StringComparison.OrdinalIgnoreCase)) return e;
        return null;
    }

    public static RetailBattleData Parse(
        byte[] batdat,
        byte[]? questMes = null,
        byte[]? treasureTxt = null,
        byte[]? locationTxd = null,
        byte[]? kowaremonoDat = null,
        byte[]? treasureBoxDat = null,
        byte[]? enemyOrderDat = null,
        byte[]? citizenTxt = null,
        byte[]? tutorialTxd = null)
    {
        if (batdat.Length < 84)
            throw new InvalidDataException("yamamoto/batdat.us is truncated.");

        int secCount = BitConverter.ToInt32(batdat, 0);
        if (secCount < 15 || 8 + secCount * 4 > batdat.Length)
            throw new InvalidDataException($"Invalid yamamoto/batdat.us section count: {secCount}.");

        var offsets = new int[secCount];
        var ends = new int[secCount];
        for (int i = 0; i < secCount; i++) offsets[i] = BitConverter.ToInt32(batdat, 8 + i * 4);
        for (int i = 0; i < secCount; i++) ends[i] = i + 1 < secCount ? offsets[i + 1] : batdat.Length;

        var party = ParseCombatantSection(batdat, offsets[0], ends[0], includeNames: true);
        var enemies = ParseCombatantSection(batdat, offsets[1], ends[1], includeNames: true);

        var skills = ParseNamedPairSection(batdat, offsets[6], ends[6], 24);
        var esArmor = ParseNamedPairSection(batdat, offsets[8], ends[8], 16);
        var items = ParseNamedPairSection(batdat, offsets[9], ends[9], 16);
        var secretKeys = ParseNamedPairSection(batdat, offsets[10], ends[10], 4);
        var decoders = ParseNamedPairSection(batdat, offsets[11], ends[11], 4);
        var doubleTechs = ParseNamedPairSection(batdat, offsets[12], ends[12], 12);
        var esSpecials = ParseNamedPairSection(batdat, offsets[13], ends[13], 16);
        var esWeapons = ParseNamedPairSection(batdat, offsets[14], ends[14], 16);

        var quests = questMes != null ? ParseQuests(questMes) : new List<RetailQuestEntry>();
        var segments = treasureTxt != null ? ParseSegmentAddresses(treasureTxt) : new List<RetailSegmentAddress>();
        var locations = locationTxd != null ? ParseLocations(locationTxd) : new List<string>();
        var breakables = kowaremonoDat != null ? ParseBreakables(kowaremonoDat) : new List<RetailBreakableDef>();
        var treasureBoxes = treasureBoxDat != null ? ParseTreasureBoxes(treasureBoxDat) : new List<RetailTreasureBoxDef>();
        var enemyOrders = enemyOrderDat != null ? ParseEnemyOrders(enemyOrderDat) : new List<RetailEnemyOrderDef>();
        var citizens = citizenTxt != null ? ParseCitizens(citizenTxt) : new List<RetailCitizenEntry>();
        var tutorials = tutorialTxd != null ? new List<string>(MenuText.Parse(tutorialTxd)) : new List<string>();

        return new RetailBattleData(
            party, enemies, skills, esArmor, items, secretKeys, decoders, doubleTechs, esSpecials, esWeapons,
            quests, segments, locations, breakables, treasureBoxes, enemyOrders, citizens, tutorials);
    }

    private static List<RetailCitizenEntry> ParseCitizens(byte[] data)
    {
        var result = new List<RetailCitizenEntry>();
        string text = Encoding.ASCII.GetString(data);
        int pos = 0;
        while ((pos = text.IndexOf("No.", pos, StringComparison.Ordinal)) >= 0)
        {
            int braceOpen = text.IndexOf('{', pos);
            int braceClose = braceOpen >= 0 ? text.IndexOf('}', braceOpen) : -1;
            if (braceOpen < 0 || braceClose < 0) break;
            int.TryParse(text[(pos + 3)..braceOpen].Trim(), out int num);
            string body = text[(braceOpen + 1)..braceClose];
            string name = ExtractQuotedField(body, "Name:");
            if (!string.IsNullOrWhiteSpace(name))
            {
                result.Add(new RetailCitizenEntry(
                    num,
                    name,
                    ExtractQuotedField(body, "Sex:"),
                    ExtractQuotedField(body, "Age:"),
                    ExtractQuotedField(body, "Hobby:"),
                    ExtractQuotedField(body, "Profile:")));
            }
            pos = braceClose + 1;
        }
        return result;
    }

    private static List<RetailBreakableDef> ParseBreakables(byte[] data)
    {
        const int Stride = 0x30;
        var list = new List<RetailBreakableDef>(data.Length / Stride);
        for (int i = 0, o = 0; o + Stride <= data.Length; i++, o += Stride)
        {
            string name = ReadCString(data, o, o + 12).Trim();
            if (name.Length == 0) continue;
            float scale = BitConverter.ToSingle(data, o + 0x10);
            if (!float.IsFinite(scale) || scale <= 0f || scale > 10f) scale = 1f;
            int dropItemId = BitConverter.ToInt32(data, o + 0x20);
            list.Add(new RetailBreakableDef(i, name, scale, dropItemId));
        }
        return list;
    }

    private static List<RetailTreasureBoxDef> ParseTreasureBoxes(byte[] data)
    {
        const int Stride = 0x08;
        var list = new List<RetailTreasureBoxDef>(data.Length / Stride);
        for (int i = 0, o = 0; o + Stride <= data.Length; i++, o += Stride)
        {
            ushort chestType = BitConverter.ToUInt16(data, o);
            ushort category = BitConverter.ToUInt16(data, o + 2);
            ushort itemId = BitConverter.ToUInt16(data, o + 4);
            ushort qty = BitConverter.ToUInt16(data, o + 6);
            if (category == 0 && itemId == 0 && qty == 0) continue;
            list.Add(new RetailTreasureBoxDef(i, chestType, category, itemId, qty));
        }
        return list;
    }

    private static List<RetailEnemyOrderDef> ParseEnemyOrders(byte[] data)
    {
        const int Stride = 0x10;
        var list = new List<RetailEnemyOrderDef>(data.Length / Stride);
        for (int i = 0, o = 0; o + Stride <= data.Length; i++, o += Stride)
        {
            ushort formId = BitConverter.ToUInt16(data, o);
            ushort count = BitConverter.ToUInt16(data, o + 6);
            if (formId == 0) continue;
            list.Add(new RetailEnemyOrderDef(i, formId, Math.Max((ushort)1, count), data[o + 8], data[(o + 8)..(o + 16)]));
        }
        return list;
    }

    private static List<RetailCombatantStats> ParseCombatantSection(byte[] data, int start, int end, bool includeNames)
    {
        var result = new List<RetailCombatantStats>();
        if (start < 0 || end > data.Length || end - start < CombatantStride) return result;

        int firstNameRel = includeNames ? BitConverter.ToUInt16(data, start) : end - start;
        int recordLimit = includeNames && firstNameRel >= CombatantStride && start + firstNameRel <= end
            ? start + firstNameRel
            : end;

        int index = 0;
        for (int o = start; o + CombatantStride <= recordLimit; o += CombatantStride, index++)
        {
            int hp = BitConverter.ToUInt16(data, o + 2);
            int ep = BitConverter.ToUInt16(data, o + 6);
            int str = BitConverter.ToUInt16(data, o + 8);
            int vit = BitConverter.ToUInt16(data, o + 10);
            int eatk = BitConverter.ToUInt16(data, o + 12);
            int edef = BitConverter.ToUInt16(data, o + 14);
            if (hp == 0 && str == 0) continue;

            string name = $"Enemy #{index + 1}";
            if (includeNames)
            {
                int nameRel = BitConverter.ToUInt16(data, o);
                if (start + nameRel < end) name = ReadCString(data, start + nameRel, end);
            }
            bool isEs = name.StartsWith("E.S.", StringComparison.OrdinalIgnoreCase);
            byte bz0 = data[o + 0x20];
            byte bz1 = data[o + 0x21];
            byte bz2 = data[o + 0x22];
            byte bz3 = data[o + 0x23];
            byte fireAff = data[o + 0x27] > 0 ? data[o + 0x27] : (byte)20;
            byte iceAff = data[o + 0x28] > 0 ? data[o + 0x28] : (byte)20;
            byte thunderAff = data[o + 0x29] > 0 ? data[o + 0x29] : (byte)20;
            byte auraAff = data[o + 0x2b] > 0 ? data[o + 0x2b] : (byte)20;
            result.Add(new RetailCombatantStats(index, name, hp, ep, str, vit, eatk, edef, isEs, bz0, bz1, bz2, bz3, fireAff, iceAff, thunderAff, auraAff));
        }
        return result;
    }

    private static List<RetailNamedEntry> ParseNamedPairSection(byte[] data, int start, int end, int stride)
    {
        var result = new List<RetailNamedEntry>();
        if (start < 0 || end > data.Length || end - start < stride || stride < 4) return result;

        int firstNameRel = BitConverter.ToUInt16(data, start);
        if (firstNameRel < stride || start + firstNameRel >= end) return result;

        int count = firstNameRel / stride;
        for (int i = 0; i < count; i++)
        {
            int o = start + i * stride;
            int nameRel = BitConverter.ToUInt16(data, o);
            int descRel = BitConverter.ToUInt16(data, o + 2);
            if (nameRel == 0 || start + nameRel >= end) continue;
            string name = ReadCString(data, start + nameRel, end);
            if (string.IsNullOrWhiteSpace(name)) continue;
            string desc = descRel > 0 && start + descRel < end ? ReadCString(data, start + descRel, end) : "";
            result.Add(new RetailNamedEntry(i, name, desc));
        }
        return result;
    }

    private static List<RetailQuestEntry> ParseQuests(byte[] data)
    {
        var result = new List<RetailQuestEntry>();
        string text = Encoding.ASCII.GetString(data);
        int pos = 0;
        while ((pos = text.IndexOf("No.", pos, StringComparison.Ordinal)) >= 0)
        {
            int braceOpen = text.IndexOf('{', pos);
            int braceClose = braceOpen >= 0 ? text.IndexOf('}', braceOpen) : -1;
            if (braceOpen < 0 || braceClose < 0) break;
            string numStr = text[(pos + 3)..braceOpen].Trim();
            int.TryParse(numStr, out int num);
            string body = text[(braceOpen + 1)..braceClose];
            string subject = ExtractQuotedField(body, "Subject:");
            if (!string.IsNullOrWhiteSpace(subject))
            {
                result.Add(new RetailQuestEntry(
                    num,
                    subject,
                    ExtractQuotedField(body, "Locate:"),
                    ExtractQuotedField(body, "Client:"),
                    ExtractQuotedField(body, "MesIPG:"),
                    ExtractQuotedField(body, "MesSCD:")));
            }
            pos = braceClose + 1;
        }
        return result;
    }

    private static List<RetailSegmentAddress> ParseSegmentAddresses(byte[] data)
    {
        var result = new List<RetailSegmentAddress>();
        string text = Encoding.ASCII.GetString(data);
        int pos = 0;
        while ((pos = text.IndexOf("No.", pos, StringComparison.Ordinal)) >= 0)
        {
            int braceOpen = text.IndexOf('{', pos);
            int braceClose = braceOpen >= 0 ? text.IndexOf('}', braceOpen) : -1;
            if (braceOpen < 0 || braceClose < 0) break;
            string numStr = text[(pos + 3)..braceOpen].Trim();
            int.TryParse(numStr, out int num);
            string body = text[(braceOpen + 1)..braceClose];
            string item = ExtractQuotedField(body, "Item:");
            if (!string.IsNullOrWhiteSpace(item))
            {
                result.Add(new RetailSegmentAddress(
                    num,
                    item,
                    ExtractQuotedField(body, "Locate:"),
                    ExtractQuotedField(body, "Expl:")));
            }
            pos = braceClose + 1;
        }
        return result;
    }

    private static List<string> ParseLocations(byte[] data)
    {
        var result = new List<string>();
        int i = 0;
        while (i < data.Length)
        {
            int start = i;
            while (i < data.Length && data[i] >= 0x20 && data[i] <= 0x7e) i++;
            if (i - start >= 3) result.Add(Encoding.ASCII.GetString(data, start, i - start));
            i++;
        }
        return result;
    }

    private static string ExtractQuotedField(string body, string key)
    {
        int idx = body.IndexOf(key, StringComparison.Ordinal);
        if (idx < 0) return "";
        int q1 = body.IndexOf('"', idx + key.Length);
        if (q1 < 0) return "";
        int q2 = body.IndexOf('"', q1 + 1);
        if (q2 < 0) return "";
        return body[(q1 + 1)..q2].Replace("\r", "").Replace("\n", " ").Replace("\\n", " ").Trim();
    }

    private static string ReadCString(byte[] data, int offset, int limit)
    {
        int end = offset;
        while (end < limit && data[end] != 0) end++;
        return Encoding.ASCII.GetString(data, offset, end - offset);
    }
}
