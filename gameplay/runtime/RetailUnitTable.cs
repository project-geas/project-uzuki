// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;

namespace Wol.Games.Saga.Runtime;

/// <summary>
/// The battle's table of units, <c>data\yamamoto\batdat.bin</c>: a count of sections and their offsets, the first of
/// which holds a 52-byte record for every unit the battle creates. The battle overlay (OV01) reads a party member's
/// record by the member's own number: <c>dataUnitInitGet(n)</c> is the record <c>n − 1</c>, so the first sixteen records
/// are the characters (1 chaos, 2 KOS-MOS, 3 Shion, 5 Ziggy, 6 MOMO, 7 Jr., 10 Virgil), the next sixteen the AGWS and
/// the rest the enemies. A record starts with the unit's hit points, ether points and four strengths, little-endian
/// halfwords; the tutorial's Shion (80 HP, 14 EP) and KOS-MOS (120 HP, 20 EP) are the ones the longplay shows.
/// </summary>
public sealed class RetailUnitTable
{
    /// <summary>The table's place in the disc's archive.</summary>
    public const string Member = "yamamoto/batdat.bin";

    /// <summary>The size of one unit's record.</summary>
    public const int RecordSize = 52;

    /// <summary>The statistics a unit starts with.</summary>
    /// <param name="Flags">The record's halfword at 0x1c: 0x4000 marks a biological unit, 0x2000 a Gnosis (calcUP's 0x1c,
    /// which faceUVGet and menuTgtLineDisp read for an enemy's portrait and sign).</param>
    /// <param name="Agility">The record's byte at 0x0e, which calcWct turns into the unit's wait: 180 − 9 × agility.</param>
    public readonly record struct Unit(int Hp, int Ep, int Strength, int Vitality, int EtherAttack, int EtherDefense, int Flags = 0, int Agility = 0);

    private readonly byte[] _data;
    private readonly int _start, _count, _techniques, _techniqueEnd, _slots, _slotEnd;

    /// <summary>The size of a technique's record.</summary>
    public const int TechniqueSize = 24;

    /// <summary>How many techniques each unit's slots name.</summary>
    public const int TechniqueSlots = 6;

    public RetailUnitTable(byte[] data)
    {
        if (data.Length < 16) throw new InvalidDataException("The battle's table is too short.");
        int sections = BitConverter.ToInt32(data, 0);
        if (sections < 2 || 4 + 4 * (sections + 1) > data.Length) throw new InvalidDataException("The battle's table names no sections.");
        // The offsets follow the count; the unit records are the second offset's section and end where the third starts.
        _start = BitConverter.ToInt32(data, 8);
        int end = BitConverter.ToInt32(data, 12);
        if (_start <= 0 || end <= _start || end > data.Length || (end - _start) % RecordSize != 0)
            throw new InvalidDataException("The battle's table holds no unit records.");
        _count = (end - _start) / RecordSize;
        // The techniques are the third section, 24 bytes each and numbered from one (the overlay's dataTecGet); the
        // fourth names each unit's six techniques, numbered as the units are (its keyCmd2tid reads them).
        if (sections < 4 || 4 + 4 * 5 > data.Length) throw new InvalidDataException("The battle's table names no techniques.");
        _techniques = end;
        _techniqueEnd = _slots = BitConverter.ToInt32(data, 16);
        _slotEnd = sections > 4 ? BitConverter.ToInt32(data, 20) : data.Length;
        if (_slots < _techniques || _slotEnd < _slots || _slotEnd > data.Length)
            throw new InvalidDataException("The battle's table holds no techniques.");
        _data = data;
    }

    /// <summary>How many units the table holds.</summary>
    public int Count => _count;

    /// <summary>The unit the battle numbers <paramref name="number"/> (from one), or null when the table has none.</summary>
    public Unit? Numbered(int number)
    {
        if (number < 1 || number > _count) return null;
        int at = _start + (number - 1) * RecordSize;
        int Half(int field) => BitConverter.ToUInt16(_data, at + field * 2);
        if (Half(0) == 0) return null;
        return new Unit(Half(0), Half(1), Half(2), Half(3), Half(4), Half(5), Half(14), _data[at + 0x0e]);
    }

    /// <summary>
    /// A field of unit <paramref name="number"/>'s 52-byte record, <paramref name="size"/> bytes (1 or 2) from
    /// <paramref name="offset"/>, or 0 when the table has no such unit.
    /// </summary>
    public int Field(int number, int offset, int size)
    {
        int at = _start + (number - 1) * RecordSize + offset;
        if (number < 1 || number > _count || offset < 0 || offset + size > RecordSize) return 0;
        return size == 1 ? _data[at] : BitConverter.ToInt16(_data, at);
    }

    /// <summary>
    /// The specials character <paramref name="number"/> starts with in its six special slots (dataSpecInitGet, the table's
    /// word 5, six halfwords a character), zero where a slot is empty. The slots follow the command keys that end in the
    /// circle (keyCmd2tid): square-circle, triangle-circle, then square-square, square-triangle, triangle-triangle and
    /// triangle-square before it. The longplay's Shion has Lightning Blast on square-square-circle (941.8 s).
    /// </summary>
    public int[] Specials(int number)
    {
        var specials = new int[TechniqueSlots];
        int at = Section(5) + (number - 1) * TechniqueSlots * 2;
        if (number < 1 || Section(5) == 0 || at + TechniqueSlots * 2 > _data.Length) return specials;
        for (int slot = 0; slot < TechniqueSlots; slot++) specials[slot] = BitConverter.ToInt16(_data, at + slot * 2);
        return specials;
    }

    /// <summary>
    /// Whether technique <paramref name="technique"/> reaches far (dataTecGet's 24-byte entries, the table's word 3, from
    /// technique 1): the low two bits of its first byte name its reach, none for a near one ("One enemy/Near"), one for
    /// a line and two for the air (MenuTecTrgCheck).
    /// </summary>
    /// <summary>
    /// Byte <paramref name="offset"/> of technique <paramref name="technique"/>'s 24-byte record (section 3), or 0: 0x08
    /// to 0x0a name the kinds of target it strikes critically more often (calcCrit).
    /// </summary>
    public int TechniqueByte(int technique, int offset)
    {
        int at = Section(3) + 24 * (technique - 1) + offset;
        return technique >= 1 && Section(3) > 0 && offset is >= 0 and < 24 && at < _data.Length ? _data[at] : 0;
    }

    /// <summary>Technique <paramref name="technique"/>'s attribute bits (its record's halfword 0x12).</summary>
    public int TechniqueAttribute(int technique)
    {
        int at = Section(3) + 24 * (technique - 1) + 0x12;
        return technique >= 1 && Section(3) > 0 && at + 2 <= _data.Length ? BitConverter.ToUInt16(_data, at) : 0;
    }

    /// <summary>Default equipment record from batdat.bin section 17 (dataDefEquipGet).</summary>
    public readonly record struct DefaultEquipment(int Weapon, int Armor, int[] Accessories, int Agws);

    /// <summary>Reads character <paramref name="character"/>'s default weapon, armor, 3 accessories, and AGWS from section 17.</summary>
    public DefaultEquipment DefaultEquip(int character)
    {
        int entries = Section(17);
        int at = entries + (character - 1) * 32;
        if (character < 1 || entries <= 0 || at + 32 > _data.Length)
            return new DefaultEquipment(0, 0, new int[3], 0);
        int weapon = BitConverter.ToInt16(_data, at + 0x00);
        int armor = BitConverter.ToInt16(_data, at + 0x0e);
        int[] accessories =
        {
            BitConverter.ToInt16(_data, at + 0x12),
            BitConverter.ToInt16(_data, at + 0x14),
            BitConverter.ToInt16(_data, at + 0x16),
        };
        int agws = BitConverter.ToInt16(_data, at + 0x18);
        return new DefaultEquipment(weapon, armor, accessories, agws);
    }

    /// <summary>The skill number an accessory grants (section 11, halfword 0x0e), or 0 when none.</summary>
    public int AccessorySkill(int accessory)
    {
        int accessories = Section(11), record = accessories + (accessory - 1) * 16;
        return accessory > 0 && accessories > 0 && record + 16 <= _data.Length ? BitConverter.ToUInt16(_data, record + 0x0e) : 0;
    }

    /// <summary>Armor/Accessory record from batdat.bin section 11 (16 bytes/entry, dataAccGet 0xa1a548).</summary>
    public readonly record struct AccessoryRecord(int Price, int Flags, int EquipMask, int Str, int Vit, int Eatk, int Edef, int Dex, int Eva, int Skill);

    /// <summary>Reads armor/accessory <paramref name="accessory"/> from section 11, or null when out of range.</summary>
    public AccessoryRecord? Accessory(int accessory)
    {
        int accessories = Section(11), record = accessories + (accessory - 1) * 16;
        if (accessory <= 0 || accessories <= 0 || record + 16 > _data.Length) return null;
        return new AccessoryRecord(
            Price: BitConverter.ToInt32(_data, record),
            Flags: BitConverter.ToUInt16(_data, record + 4),
            EquipMask: BitConverter.ToUInt16(_data, record + 6),
            Str: (sbyte)_data[record + 8],
            Vit: (sbyte)_data[record + 9],
            Eatk: (sbyte)_data[record + 10],
            Edef: (sbyte)_data[record + 11],
            Dex: (sbyte)_data[record + 12],
            Eva: (sbyte)_data[record + 13],
            Skill: BitConverter.ToUInt16(_data, record + 14));
    }

    /// <summary>Retail buy price of consumable item <paramref name="item"/> from batdat.bin section 9 (20 bytes/entry, u32 at +0x0).</summary>
    public int ItemPrice(int item)
    {
        int items = Section(9), record = items + (item - 1) * 20;
        return item > 0 && items > 0 && record + 20 <= _data.Length ? BitConverter.ToInt32(_data, record) : 0;
    }

    /// <summary>Whether item <paramref name="item"/> cannot be sold (MenuShopNoSaleCheck 0x2a3c5c: flag 0x1000 at +0x4).</summary>
    public bool ItemNoSale(int item)
    {
        int items = Section(9), record = items + (item - 1) * 20;
        return item > 0 && items > 0 && record + 20 <= _data.Length && (BitConverter.ToUInt16(_data, record + 4) & 0x1000) != 0;
    }

    /// <summary>
    /// Field-menu usability of consumable item <paramref name="item"/> (MenuItemUseCheck, SLUS_204.69 0x289fd0):
    /// 0 = unusable in field menu, 1 = single ally, 2 = all allies, 10 = special field use.
    /// </summary>
    public int ItemMenuUse(int item)
    {
        int items = Section(9), record = items + (item - 1) * 20;
        if (item <= 0 || items <= 0 || record + 20 > _data.Length) return 0;
        if ((BitConverter.ToUInt16(_data, record + 4) & 0x8000) == 0) return 0;
        ushort flagsC = BitConverter.ToUInt16(_data, record + 0x0c);
        if ((flagsC & 0x1e43) != 0) return (_data[record + 8] & 0x10) != 0 ? 2 : 1;
        return (flagsC & 0x2000) != 0 ? 10 : 0;
    }

    /// <summary>Whether armor/accessory <paramref name="accessory"/> cannot be sold (MenuShopNoSaleCheck 0x2a3c88: flag 0x1000 at +0x4).</summary>
    public bool AccessoryNoSale(int accessory) => Accessory(accessory) is { } rec && (rec.Flags & 0x1000) != 0;

    /// <summary>Weapon record from batdat.bin section 7 (32 bytes/entry, dataWpnGet 0xa1a3d8 / MenuBoxMoneyGet 0x28f560).</summary>
    public readonly record struct WeaponRecord(int Price, int Flags, int EquipMask);

    /// <summary>Reads weapon <paramref name="weapon"/> from section 7 (u32 price at +0x2, u16 equip mask at +0x8, u16 flags at +0xc).</summary>
    public WeaponRecord? Weapon(int weapon)
    {
        int weapons = Section(7), record = weapons + (weapon - 1) * 32;
        if (weapon <= 0 || weapons <= 0 || record + 32 > _data.Length) return null;
        return new WeaponRecord(
            Price: BitConverter.ToInt32(_data, record + 2),
            Flags: BitConverter.ToUInt16(_data, record + 0xc),
            EquipMask: BitConverter.ToUInt16(_data, record + 8));
    }

    /// <summary>Whether weapon <paramref name="weapon"/> cannot be sold (MenuShopNoSaleCheck 0x2a3c74: flag 0x1000 at +0xc).</summary>
    public bool WeaponNoSale(int weapon) => Weapon(weapon) is { } rec && (rec.Flags & 0x1000) != 0;

    /// <summary>A.G.W.S. weapon weight penalty (MenuAgwsWaglGet, SLUS_204.69 0x290458: s16 at +0x12 of section 7 record).</summary>
    public int WeaponWeight(int weapon)
    {
        int weapons = Section(7), record = weapons + (weapon - 1) * 32;
        return weapon > 0 && weapons > 0 && record + 32 <= _data.Length ? BitConverter.ToInt16(_data, record + 0x12) : 0;
    }

    /// <summary>Retail buy price of bullet/ammo <paramref name="bullet"/> from batdat.bin section 10 (14 bytes/entry, dataAttGet 0xa1a428, u32 at +0x6).</summary>
    public int BulletPrice(int bullet)
    {
        int bullets = Section(10), record = bullets + (bullet - 1) * 14;
        return bullet > 0 && bullets > 0 && record + 14 <= _data.Length ? BitConverter.ToInt32(_data, record + 6) : 0;
    }

    /// <summary>Character equip bitmask from chrEquipGet (SLUS_204.69 0x28fbb8): 0x8000 &gt;&gt; (unit - 1) for human units 1..16.</summary>
    public static int EquipMaskFor(int unitNumber)
    {
        if (unitNumber <= 0) return 0;
        int shift = unitNumber < 17 ? unitNumber - 1 : unitNumber - 17;
        return shift is >= 0 and < 16 ? (0x8000 >> shift) : 0;
    }

    /// <summary>
    /// What character <paramref name="character"/>'s skills add where a caller asks with <paramref name="mask"/> and
    /// <paramref name="bits"/> (calcSkill): counts both the three worn accessories (live when supplied, otherwise section 17
    /// defaults) and the three equipped skills set by the player.
    /// </summary>
    public int SkillBonus(int character, int mask, int bits, IReadOnlyList<int>? liveAccessories = null, IReadOnlyList<int>? liveSkills = null)
    {
        int entries = Section(17), accessories = Section(11), skills = Section(12), bonus = 0;
        if (character < 1 || skills <= 0) return 0;
        void AddSkill(int skill)
        {
            int entry = skills + (skill - 1) * 8;
            if (skill <= 0 || entry + 8 > _data.Length) return;
            int kind = BitConverter.ToUInt16(_data, entry), value = BitConverter.ToUInt16(_data, entry + 2);
            if ((kind & mask) != 0 && (value & bits) != 0) bonus += value & 0x7f;
        }
        if (accessories > 0)
        {
            if (liveAccessories != null)
            {
                for (int slot = 0; slot < liveAccessories.Count && slot < 3; slot++)
                {
                    int acc = liveAccessories[slot];
                    if (acc > 0) AddSkill(AccessorySkill(acc));
                }
            }
            else if (entries > 0)
            {
                int at = entries + (character - 1) * 32;
                if (at + 32 <= _data.Length)
                    for (int slot = 0; slot < 3; slot++)
                        AddSkill(AccessorySkill(BitConverter.ToInt16(_data, at + 0x12 + 2 * slot)));
            }
        }
        if (liveSkills != null)
            for (int slot = 0; slot < liveSkills.Count && slot < 3; slot++)
                AddSkill(liveSkills[slot]);
        return bonus;
    }

    /// <summary>Technique <paramref name="technique"/>'s first byte, its class bits (0x80: a strike that may be countered).</summary>
    public int TechniqueClass(int technique)
    {
        int at = Section(3) + 24 * (technique - 1);
        return technique >= 1 && Section(3) > 0 && at < _data.Length ? _data[at] : 0;
    }

    public bool Far(int technique)
    {
        int at = Section(3) + 24 * (technique - 1);
        return technique >= 1 && Section(3) > 0 && at < _data.Length && (_data[at] & 3) != 0;
    }

    /// <summary>The techniques unit <paramref name="number"/> holds in its six slots (zero where a slot is empty).</summary>
    public int[] Techniques(int number)
    {
        var techniques = new int[TechniqueSlots];
        int at = _slots + (number - 1) * TechniqueSlots * 2;
        if (number < 1 || at + TechniqueSlots * 2 > _slotEnd) return techniques;
        for (int slot = 0; slot < TechniqueSlots; slot++) techniques[slot] = BitConverter.ToInt16(_data, at + slot * 2);
        return techniques;
    }

    /// <summary>The power of technique <paramref name="technique"/>: its record's seventh byte (calcPowLevGet).</summary>
    public int Power(int technique)
    {
        int at = _techniques + (technique - 1) * TechniqueSize;
        return technique >= 1 && at + TechniqueSize <= _techniqueEnd ? _data[at + 6] : 0;
    }

    /// <summary>
    /// How much technique <paramref name="technique"/> adds to its user's next wait, in agility steps: its record's eighth
    /// byte, signed (calcPlusAglGet, which unitJobTypeAtk adds to the turn's delay).
    /// </summary>
    public int Delay(int technique)
    {
        int at = _techniques + (technique - 1) * TechniqueSize;
        return technique >= 1 && at + TechniqueSize <= _techniqueEnd ? (sbyte)_data[at + 7] : 0;
    }

    /// <summary>
    /// The ethers unit <paramref name="number"/> starts with (dataEtherInitGet, the table's word 6, twelve halfwords a
    /// unit, which dataPlUnitInit sets learnt), numbered as the ether table numbers them; the longplay's Shion has only
    /// Medica (1) and KOS-MOS Mode A7 (17).
    /// </summary>
    public int[] Ethers(int number)
    {
        int at = Section(6) + (number - 1) * 24;
        if (number < 1 || Section(6) == 0 || at + 24 > Section(7)) return Array.Empty<int>();
        var ethers = new List<int>();
        for (int slot = 0; slot < 12; slot++)
            if (BitConverter.ToInt16(_data, at + slot * 2) is > 0 and var ether) ethers.Add(ether);
        return ethers.ToArray();
    }

    /// <summary>
    /// The technique ether <paramref name="ether"/> casts: its record's halfword 6 (dataEthGet, the table's word 8, 12
    /// bytes an ether, numbered from one), or zero when the table has no such ether.
    /// </summary>
    public int EtherTechnique(int ether)
    {
        int at = Section(8) + (ether - 1) * 12;
        return ether >= 1 && Section(8) > 0 && at + 12 <= Section(9) ? BitConverter.ToInt16(_data, at + 6) : 0;
    }

    /// <summary>
    /// Whether ether <paramref name="ether"/> may be cast only once a battle: its record's halfword 2 holds 0x2000
    /// (unitCmdEther then disables its slot).
    /// </summary>
    public bool EtherOnce(int ether)
    {
        int at = Section(8) + (ether - 1) * 12;
        return ether >= 1 && Section(8) > 0 && at + 12 <= Section(9) && (BitConverter.ToUInt16(_data, at + 2) & 0x2000) != 0;
    }

    /// <summary>
    /// The E.Pts evolving ether <paramref name="ether"/> takes: its record's halfword 8 (MenuEtherListMake02's figure; a
    /// transfer takes half). Medica takes 40, as the longplay's Use E.Pts list shows; zero for an ether that cannot evolve.
    /// </summary>
    public int EvolveCost(int ether)
    {
        int at = Section(8) + (ether - 1) * 12;
        return ether >= 1 && Section(8) > 0 && at + 12 <= Section(9) ? BitConverter.ToInt16(_data, at + 8) : 0;
    }

    /// <summary>
    /// The kind of technique <paramref name="technique"/>: its record's fifth byte, signed (MenuEtherTypeGet; calcDmg's
    /// kind, 1 restoring HP).
    /// </summary>
    public int Kind(int technique)
    {
        int at = _techniques + (technique - 1) * TechniqueSize;
        return technique >= 1 && at + TechniqueSize <= _techniqueEnd ? (sbyte)_data[at + 4] : 0;
    }

    /// <summary>
    /// The EP technique <paramref name="technique"/> takes: its record's second byte, signed (calcTakeEpGet, which states
    /// then double or halve, up to 99). Medica takes 2, as the longplay's ether list shows.
    /// </summary>
    public int EpCost(int technique)
    {
        int at = _techniques + (technique - 1) * TechniqueSize;
        return technique >= 1 && at + TechniqueSize <= _techniqueEnd ? Math.Min(99, (int)(sbyte)_data[at + 1]) : 0;
    }

    /// <summary>
    /// Whether technique <paramref name="technique"/> restores HP: calcDmg's kind 1 (its record's fifth byte), whose
    /// recovery is the user's ether attack × the technique's power, with no roll. The longplay's Shion (ether attack 12 at
    /// level 2) restores 60 with Medica (power 5).
    /// </summary>
    public bool Restores(int technique) => Kind(technique) == 1;

    /// <summary>A battle section's offset: the table is loaded whole and its header names each section (word n of the file).</summary>
    private int Section(int word) => 4 * word + 4 <= _data.Length && word <= BitConverter.ToInt32(_data, 0) ? BitConverter.ToInt32(_data, 4 * word) : 0;

    /// <summary>
    /// What character <paramref name="character"/>'s default equipment (dataDefEquipGet, the table's word 17, 32 bytes a
    /// character: three weapons 6 bytes apart, three accessories from byte 0x12) adds to its attack and defences: the
    /// first weapon's attack (its record's halfword 0, the table's word 7, 32 bytes a weapon), the weapons' physical
    /// defence (halfword 0x1c, calcPhyDefGet) and the accessories' (byte 0x0c; the table's word 11, 16 bytes an
    /// accessory) with their ether defence (byte 0x0d, calcMagDefGet).
    /// </summary>
    /// <summary>
    /// The weapons character <paramref name="character"/> starts with (section 17, dataDefEquipGet): for each of the
    /// three weapon slots holding one, the weapon's number and the accessory its model hangs on (ACT_setArms finds the
    /// joint in the character's skeleton's accessory list).
    /// </summary>
    public IReadOnlyList<(int Weapon, int Accessory)> Weapons(int character)
    {
        var held = new List<(int, int)>();
        int at = Section(17) + (character - 1) * 32;
        if (character < 1 || Section(17) <= 0 || at + 32 > _data.Length) return held;
        for (int slot = 0; slot < 3; slot++)
            if (BitConverter.ToInt16(_data, at + 6 * slot) is var weapon and > 0) held.Add((weapon, _data[at + 6 * slot + 2]));
        return held;
    }

    /// <summary>
    /// The A.G.W.S. character <paramref name="character"/> pilots from the start (dataPlUnitInit copies its default
    /// equipment's halfword 0x18 to the member's 0x54): the A.G.W.S.'s unit number, 17 to 32, or 0 for none. Shion's is
    /// 17, the VX she boards in the longplay (2347 s).
    /// </summary>
    public int Agws(int character)
    {
        int at = Section(17) + (character - 1) * 32 + 0x18;
        return character < 1 || Section(17) <= 0 || at + 2 > _data.Length ? 0 : BitConverter.ToInt16(_data, at) is var agws and >= 17 and <= 32 ? agws : 0;
    }

    /// <summary>An A.G.W.S. frame record in <c>batdat.bin</c> section 18 (16 bytes each, <c>dataFrmGet</c>).</summary>
    public readonly record struct FrameRecord(int Price, int Flags, int EquipMask, int Hp, int Vitality, int EtherDefence, int Agility);

    /// <summary>An A.G.W.S. generator/engine record in <c>batdat.bin</c> section 19 (12 bytes each, <c>dataEngGet</c>).</summary>
    public readonly record struct EngineRecord(int Price, int Flags, int EquipMask, int Strength);

    /// <summary>Reads frame <paramref name="frame"/> from <c>batdat.bin</c> section 18.</summary>
    public FrameRecord? Frame(int frame)
    {
        int at = Section(18) + (frame - 1) * 16;
        if (frame < 1 || Section(18) <= 0 || at + 16 > _data.Length) return null;
        return new FrameRecord(
            (int)BitConverter.ToUInt32(_data, at),
            BitConverter.ToUInt16(_data, at + 4),
            BitConverter.ToUInt16(_data, at + 6),
            BitConverter.ToUInt16(_data, at + 8),
            BitConverter.ToUInt16(_data, at + 0x0a),
            BitConverter.ToUInt16(_data, at + 0x0c),
            _data[at + 0x0e]);
    }

    /// <summary>Reads generator/engine <paramref name="engine"/> from <c>batdat.bin</c> section 19.</summary>
    public EngineRecord? Engine(int engine)
    {
        int at = Section(19) + (engine - 1) * 12;
        if (engine < 1 || Section(19) <= 0 || at + 12 > _data.Length) return null;
        return new EngineRecord(
            (int)BitConverter.ToUInt32(_data, at),
            BitConverter.ToUInt16(_data, at + 4),
            BitConverter.ToUInt16(_data, at + 6),
            BitConverter.ToUInt16(_data, at + 8));
    }

    /// <summary>Default frame id for A.G.W.S. unit <paramref name="unit"/> (section 17 halfword 0x1a).</summary>
    public int AgwsDefaultFrame(int unit)
    {
        int at = Section(17) + (unit - 1) * 32;
        return unit < 1 || Section(17) <= 0 || at + 32 > _data.Length ? 0 : Math.Max(0, (int)BitConverter.ToInt16(_data, at + 0x1a));
    }

    /// <summary>Default generator/engine id for A.G.W.S. unit <paramref name="unit"/> (section 17 halfword 0x1c).</summary>
    public int AgwsDefaultEngine(int unit)
    {
        int at = Section(17) + (unit - 1) * 32;
        return unit < 1 || Section(17) <= 0 || at + 32 > _data.Length ? 0 : Math.Max(0, (int)BitConverter.ToInt16(_data, at + 0x1c));
    }

    /// <summary>
    /// What A.G.W.S. unit <paramref name="unit"/>'s frame and engine add to it as it is made from its pilot: its default
    /// equipment names the frame at halfword 0x1a and the engine at 0x1c (dataPlUnitInit copies them to the unit's 0x58
    /// and 0x56). A frame (dataFrmGet, the table's word 18, 16 bytes each) adds its halfword 8 to HP, 0x0a to vitality,
    /// 0x0c to ether defence and its byte 0x0e to agility; an engine (dataEngGet, word 19, 12 bytes each) its halfword 8
    /// to strength. The VX's frame adds 4 ether defence and nothing else.
    /// </summary>
    public (int Hp, int Vitality, int EtherDefence, int Agility, int Strength) AgwsParts(int unit, int frameOverride = 0, int engineOverride = 0)
    {
        int frame = frameOverride > 0 ? frameOverride : AgwsDefaultFrame(unit);
        int engine = engineOverride > 0 ? engineOverride : AgwsDefaultEngine(unit);
        var f = Frame(frame);
        var e = Engine(engine);
        return (f?.Hp ?? 0, f?.Vitality ?? 0, f?.EtherDefence ?? 0, f?.Agility ?? 0, e?.Strength ?? 0);
    }

    /// <summary>The technique weapon <paramref name="weapon"/> plays at record offset <paramref name="offset"/> (0x14 primary, 0x16 repeat, 0x18 W-ACT double), or 0.</summary>
    public int WeaponTechnique(int weapon, int offset)
    {
        int record = Section(7) + (weapon - 1) * 32 + offset;
        return weapon < 1 || Section(7) <= 0 || record + 2 > _data.Length ? 0 : BitConverter.ToInt16(_data, record);
    }

    /// <summary>
    /// The technique an A.G.W.S. unit's weapon in slot <paramref name="slot"/> plays (keyCmd2tid): the weapon its default
    /// equipment holds there (6 bytes a slot, which dataPlUnitInit copies to the unit's 0x5e), and that weapon's
    /// technique at <paramref name="offset"/> of its record (0x14, or 0x16 for a key repeated); 0 when it has none.
    /// </summary>
    public int AgwsTechnique(int unit, int slot, int offset) => WeaponTechnique(AgwsWeapon(unit, slot), offset);

    /// <summary>
    /// The side an A.G.W.S. unit holds its slot <paramref name="slot"/> weapon on: its default equipment's byte after the
    /// weapon, which dataPlUnitInit copies to its 0x5a; under 0x20 the left (the VX's SMG99AG, 0x18), else the right.
    /// </summary>
    public int AgwsSide(int unit, int slot)
    {
        int at = Section(17) + (unit - 1) * 32 + 6 * slot + 2;
        return unit < 1 || slot is < 0 or > 2 || Section(17) <= 0 || at >= _data.Length ? 0 : _data[at];
    }

    /// <summary>The AP an A.G.W.S. pays to fire weapon <paramref name="weapon"/> (keyCmdApGet: the weapon record's byte 0xf), or 0.</summary>
    public int WeaponAp(int weapon)
    {
        int record = Section(7) + (weapon - 1) * 32;
        return weapon < 1 || Section(7) <= 0 || record + 32 > _data.Length ? 0 : (sbyte)_data[record + 0xf];
    }

    /// <summary>
    /// The rounds unit <paramref name="unit"/>'s slot <paramref name="slot"/> weapon starts a battle with (unitParaInit):
    /// its record's byte 0x10 when its default equipment's halfword after the side (calcUP's 0x6a) is set; else none.
    /// </summary>
    public int StartingAmmo(int unit, int slot)
    {
        int at = Section(17) + (unit - 1) * 32 + 6 * slot, weapon = AgwsWeapon(unit, slot);
        return weapon < 1 || at + 6 > _data.Length || BitConverter.ToInt16(_data, at + 4) == 0 ? 0 : WeaponRounds(weapon);
    }

    /// <summary>The rounds weapon <paramref name="weapon"/> holds (its record's byte 0x10), 0 for one that takes none (calcAttWpnChk).</summary>
    public int WeaponRounds(int weapon)
    {
        int record = Section(7) + (weapon - 1) * 32;
        return weapon < 1 || Section(7) <= 0 || record + 32 > _data.Length ? 0 : _data[record + 0x10];
    }

    /// <summary>The weapon an A.G.W.S. unit holds in slot <paramref name="slot"/> (its default equipment's, 6 bytes a slot), or 0.</summary>
    public int AgwsWeapon(int unit, int slot)
    {
        int at = Section(17) + (unit - 1) * 32 + 6 * slot;
        return unit < 1 || slot is < 0 or > 2 || Section(17) <= 0 || at + 2 > _data.Length ? 0 : Math.Max(0, (int)BitConverter.ToInt16(_data, at));
    }

    /// <summary>
    /// Whether weapon <paramref name="weapon"/> is drawn as the battle starts (dataUnitFileLoad2Sub): a weapon's model is
    /// made hidden and then shown, unless it is weapon 12 or the technique its record names (halfword 0x14, section 3's
    /// 24-byte records) is of kind 6 (the record's byte 0x11); those wait for a motion's cue to show them.
    /// </summary>
    public bool WeaponDrawn(int weapon)
    {
        int record = Section(7) + (weapon - 1) * 32;
        if (weapon == 12 || weapon < 1 || Section(7) <= 0 || record + 32 > _data.Length) return weapon != 12;
        int technique = BitConverter.ToInt16(_data, record + 0x14), at = Section(3) + (technique - 1) * 24;
        return technique < 1 || Section(3) <= 0 || at + 24 > _data.Length || _data[at + 0x11] != 6;
    }

    /// <summary>
    /// The boost points a member gains by using technique <paramref name="technique"/> (calcBp2Tid): 4 for a technique
    /// of kind 0 (the record's byte 0x11), 6 for kind 1, 10 for kind 2 and none for the others.
    /// </summary>
    public int BoostPoints(int technique)
    {
        int at = _techniques + (technique - 1) * TechniqueSize;
        if (technique < 1 || at + TechniqueSize > _techniqueEnd) return 0;
        return _data[at + 0x11] switch { 0 => 4, 1 => 6, 2 => 10, _ => 0 };
    }

    /// <summary>Whether <paramref name="character"/> wears accessory <paramref name="accessory"/> in any of its three slots (calcAccEquChk).</summary>
    public bool Wears(int character, int accessory)
    {
        int at = Section(17) + (character - 1) * 32;
        if (character < 1 || Section(17) <= 0 || at + 32 > _data.Length) return false;
        for (int slot = 0; slot < 3; slot++)
            if (BitConverter.ToInt16(_data, at + 0x12 + 2 * slot) == accessory) return true;
        return false;
    }

    public (int Attack, int Defence, int EtherDefence) Equipment(int character)
    {
        int entries = Section(17), weapons = Section(7), accessories = Section(11);
        int at = entries + (character - 1) * 32;
        if (character < 1 || entries <= 0 || at + 32 > _data.Length) return default;
        int attack = 0, defence = 0, ether = 0;
        for (int slot = 0; slot < 3; slot++)
        {
            int weapon = BitConverter.ToInt16(_data, at + 6 * slot);
            int record = weapons + (weapon - 1) * 32;
            if (weapon <= 0 || weapons <= 0 || record + 32 > _data.Length) continue;
            if (slot == 0) attack = BitConverter.ToInt16(_data, record);
            defence += BitConverter.ToInt16(_data, record + 0x1c);
        }
        for (int slot = 0; slot < 3; slot++)
        {
            int accessory = BitConverter.ToInt16(_data, at + 0x12 + 2 * slot);
            int record = accessories + (accessory - 1) * 16;
            if (accessory <= 0 || accessories <= 0 || record + 16 > _data.Length) continue;
            defence += _data[record + 0x0c];
            ether += _data[record + 0x0d];
        }
        return (attack, defence, ether);
    }

    /// <summary>
    /// The camera event technique <paramref name="technique"/> starts as it is used (scenarioCam): none for a special or
    /// another whose record's byte 0x11 is 2 or 6, or whose first byte has bit 4; else event 2 when that byte's low two
    /// bits are 0 and event 3 when they are 1.
    /// </summary>
    public int CameraEvent(int technique)
    {
        int at = _techniques + (technique - 1) * TechniqueSize;
        if (technique < 1 || at + TechniqueSize > _techniqueEnd) return 2;
        if (_data[at + 0x11] is 2 or 6 || (_data[at] & 0x10) != 0) return 0;
        return (_data[at] & 3) switch { 0 => 2, 1 => 3, _ => 0 };
    }

    /// <summary>
    /// Whether technique <paramref name="technique"/> is used at close quarters, so its user moves to its target first
    /// (unitCmdListSet queues unitCmdMoveCha when its record's first byte's low two bits are 0, and only a turn toward
    /// the target otherwise): Shion's Knuckle leaps her to Drone M (940.8 s), her Firecracker aims from her place.
    /// </summary>
    public bool Closes(int technique)
    {
        int at = _techniques + (technique - 1) * TechniqueSize;
        return technique >= 1 && at + TechniqueSize <= _techniqueEnd && (_data[at] & 3) == 0;
    }

    /// <summary>
    /// Whether technique <paramref name="technique"/> is a special one: its record's sixth byte, which the battle
    /// overlay's menuKeyGuideHelp reads to draw its command bar pink instead of blue.
    /// </summary>
    public bool Special(int technique)
    {
        int at = _techniques + (technique - 1) * TechniqueSize;
        return technique >= 1 && at + TechniqueSize <= _techniqueEnd && _data[at + 5] != 0;
    }

    /// <summary>
    /// The status a technique's record names (calcStatAtk, calcStatClr): its group (byte 0x0c; 8 names every group), its
    /// chance of a hundred (0x0d) and its bits (halfword 0x0e), and whether it spares a target whose record's flags hold
    /// 0x4000, 0x2000 or 0x1000 (bytes 8, 9 and 0x0a, each 1 to spare it). A technique of kind 4 (byte 4) cures what it
    /// names; any other sets it on a hit.
    /// </summary>
    public readonly record struct TechniqueStatus(int Group, int Chance, int Bits, bool SparesBiological, bool SparesGnosis, bool SparesMechanical);

    /// <summary>The status technique <paramref name="technique"/> names, or none for a technique the table does not hold.</summary>
    public TechniqueStatus Status(int technique)
    {
        int at = _techniques + (technique - 1) * TechniqueSize;
        if (technique < 1 || at + TechniqueSize > _techniqueEnd) return default;
        return new TechniqueStatus((sbyte)_data[at + 0x0c], (sbyte)_data[at + 0x0d], BitConverter.ToUInt16(_data, at + 0x0e),
            _data[at + 8] == 1, _data[at + 9] == 1, _data[at + 0x0a] == 1);
    }

    /// <summary>
    /// Technique <paramref name="technique"/>'s flags (its record's halfword 2): 0x4000 an ordinary attack takes its
    /// status from the weapon slot, 0x2000 from the weapon's own technique rather than the slot's attribute (calcStatAtk);
    /// 0x1000 an ether technique the target's Veil and Anti-Veil leave alone (calcDmg).
    /// </summary>
    public int TechniqueFlags(int technique)
    {
        int at = _techniques + (technique - 1) * TechniqueSize;
        return technique >= 1 && at + TechniqueSize <= _techniqueEnd ? BitConverter.ToUInt16(_data, at + 2) : 0;
    }

    /// <summary>
    /// A field of technique <paramref name="technique"/>'s record (dataTecGet, as TECPARA_GET reads it): an unsigned
    /// byte or a signed halfword at <paramref name="offset"/>, or 0 for a technique the table does not hold.
    /// </summary>
    public int TechniqueField(int technique, int offset, int size)
    {
        int at = _techniques + (technique - 1) * TechniqueSize;
        if (technique < 1 || at + TechniqueSize > _techniqueEnd || offset + size > TechniqueSize) return 0;
        return size == 1 ? _data[at + offset] : BitConverter.ToInt16(_data, at + offset);
    }

    /// <summary>
    /// Character <paramref name="character"/>'s default weapon slot <paramref name="slot"/> (dataDefEquipGet, 6 bytes a
    /// slot): its weapon (halfword 0) and the attribute set on it (halfword 4), which the battle copies to calcUP's 0x5e
    /// and 0x6a.
    /// </summary>
    public (int Weapon, int Attribute) WeaponSlot(int character, int slot)
    {
        int at = Section(17) + (character - 1) * 32 + 6 * slot;
        if (character < 1 || slot is < 0 or > 2 || Section(17) <= 0 || at + 6 > _data.Length) return (0, 0);
        return (BitConverter.ToInt16(_data, at), BitConverter.ToInt16(_data, at + 4));
    }

    /// <summary>
    /// The attack character <paramref name="character"/>'s weapon slot <paramref name="slot"/> adds to its strength
    /// (calcWpnAtkGet): none for no slot (an enemy's command names −1) or an empty one; a weapon that carries an attribute
    /// (calcAttWpnChk: its record's byte 0x10) strikes with the attribute's attack (dataAttGet's halfword 0, none when the
    /// slot sets no attribute), any other with its own record's halfword 0. KOS-MOS's F·GSHOT (weapon 18, attack 0) takes
    /// attribute 16's 12, so at level 2 it does 98 and more, as the longplay's 101 (1463.3 s).
    /// </summary>
    public int WeaponAttack(int character, int slot)
    {
        var (weapon, attribute) = WeaponSlot(character, slot);
        int record = Section(7) + (weapon - 1) * 32;
        if (weapon < 1 || Section(7) <= 0 || record + 32 > _data.Length) return 0;
        if (_data[record + 0x10] == 0) return BitConverter.ToInt16(_data, record);
        int at = Section(10) + (attribute - 1) * 14;
        return attribute < 1 || Section(10) <= 0 || at + 14 > Section(11) ? 0 : BitConverter.ToInt16(_data, at);
    }

    /// <summary>
    /// Weapon <paramref name="weapon"/>'s own technique (its record's halfword 0x14) and whether it carries a status
    /// (byte 0x10, calcAttWpnChk).
    /// </summary>
    public (int Technique, bool Status) WeaponStatus(int weapon)
    {
        int at = Section(7) + (weapon - 1) * 32;
        if (weapon < 1 || Section(7) <= 0 || at + 32 > _data.Length) return (0, false);
        return (BitConverter.ToInt16(_data, at + 0x14), _data[at + 0x10] != 0);
    }

    /// <summary>
    /// The status attribute <paramref name="attribute"/> sets (dataAttGet: the table's word 10, 14 bytes an attribute):
    /// its group (byte 2), chance (byte 3) and bits (halfword 4); null for none.
    /// </summary>
    public (int Group, int Chance, int Bits)? Attribute(int attribute)
    {
        int at = Section(10) + (attribute - 1) * 14;
        if (attribute < 1 || Section(10) <= 0 || at + 14 > Section(11)) return null;
        return ((sbyte)_data[at + 2], (sbyte)_data[at + 3], BitConverter.ToUInt16(_data, at + 4));
    }

    /// <summary>
    /// The statuses unit <paramref name="number"/> cannot be given, a mask for each group (its record's halfwords from
    /// 0x24, which the battle copies to calcUP and calcStatProtectGet reads).
    /// </summary>
    public int Protection(int number, int group) => group is >= 0 and < 8 ? Field(number, 0x24 + 2 * group, 2) & 0xffff : 0;

    /// <summary>
    /// An item's use in battle (dataItmGet: the table's word 9, 20 bytes an item from item 1). Its flags (halfword 0x0c)
    /// say what it does (calcUseItem): 0x1 restores 50 × the amount (byte 0x0a) of HP, 0x2 10 × the amount of EP, 0x4
    /// cures (byte 0x0b: 0 the first four groups, 1 group 0, 2 group 1), 0x8 revives with max HP × the amount / 20, 0x10
    /// sets the status bits of halfword 0x0e. Byte 9's bit 2 spares a unit whose record's flags hold 0x1000. Byte 8 is
    /// whom it may be used on, as a technique's byte 0 says (calcTgtUnitTbl); byte 9's bit 1 lets two be used at once
    /// (calcDItemChk: the "/W" of the item's help).
    /// </summary>
    public readonly record struct ItemUse(int Amount, int Cures, int Flags, int Status, bool SparesMechanical, int Aim, bool Doubles);

    /// <summary>Item <paramref name="number"/>'s use in battle, or null when the table holds no such item.</summary>
    public ItemUse? Item(int number)
    {
        int at = Section(9) + (number - 1) * 20;
        if (number < 1 || Section(9) <= 0 || at + 20 > Section(10)) return null;
        return new ItemUse(_data[at + 0x0a], _data[at + 0x0b], BitConverter.ToUInt16(_data, at + 0x0c), BitConverter.ToInt16(_data, at + 0x0e), (_data[at + 9] & 2) != 0, _data[at + 8], (_data[at + 9] & 1) != 0);
    }

    /// <summary>
    /// Whether technique <paramref name="technique"/> can blow a party member back (futtobiChk reads its record's
    /// halfword 2 for flag 0x100).
    /// </summary>
    public bool BlowsBack(int technique)
    {
        int at = _techniques + (technique - 1) * TechniqueSize;
        return technique >= 1 && at + TechniqueSize <= _techniqueEnd && (BitConverter.ToUInt16(_data, at + 2) & 0x100) != 0;
    }

    /// <summary>
    /// How many times technique <paramref name="technique"/> strikes (its record's byte 0x10): the hit whose index is
    /// one less puts the damage up (scenarioBatExecMain's dmgValPut). Zero when the table has no such technique.
    /// </summary>
    /// <summary>
    /// The group of technique <paramref name="technique"/> (its record's byte 0x11): 2 a special, 6 a back-pack weapon's,
    /// the rest a unit's own (sndConvSpid picks its sound bank by it).
    /// </summary>
    public int TechniqueGroup(int technique)
    {
        int at = _techniques + (technique - 1) * TechniqueSize;
        return technique >= 1 && at + TechniqueSize <= _techniqueEnd ? (sbyte)_data[at + 0x11] : 0;
    }

    public int Hits(int technique)
    {
        int at = _techniques + (technique - 1) * TechniqueSize;
        return technique >= 1 && at + TechniqueSize <= _techniqueEnd ? (sbyte)_data[at + 0x10] : 0;
    }

    /// <summary>What defeating a unit is worth (dataGainGet): its experience, money and T, E and S points.</summary>
    public readonly record struct Gain(int Experience, int Money, int Tech, int Ether, int Skill);

    /// <summary>
    /// What defeating unit <paramref name="number"/> is worth: the table's fourteenth section (word 13) holds a 20-byte
    /// record for each unit from 33 on, its experience a word, its money the halfword after, then a byte each of T, E
    /// and S points. Null when the table has none.
    /// </summary>
    public Gain? Gained(int number)
    {
        int at = Section(13) + (number - 33) * 20;
        if (number < 33 || Section(13) == 0 || at + 20 > _data.Length) return null;
        return new Gain(BitConverter.ToInt32(_data, at), BitConverter.ToUInt16(_data, at + 4), _data[at + 6], _data[at + 7], _data[at + 8]);
    }

    /// <summary>
    /// What a unit may leave when it falls (monsGainSet, from the same record as <see cref="Gained"/>): the chances, of a
    /// hundred, of its common item (byte 0x0a) and its rare one (0x0b), and each one's kind (0x0d, 0x0e: 0 the items,
    /// 1 to 3 the equipment) and number within its kind (0x10, 0x11; none when 0).
    /// </summary>
    public readonly record struct Spoils(int CommonChance, int RareChance, int CommonKind, int RareKind, int CommonItem, int RareItem);

    /// <summary>
    /// The item unit <paramref name="number"/> changes into when it falls marked by group 7's 0x4 (stat2Proc reads its
    /// gain record, the same as <see cref="Left"/>'s): its kind (byte 0x0f) and number within it (byte 0x12).
    /// </summary>
    public (int Kind, int Item) ChangedInto(int number)
    {
        int at = Section(13) + (number - 33) * 20;
        return number < 33 || Section(13) == 0 || at + 20 > _data.Length ? (0, 0) : (_data[at + 0x0f], _data[at + 0x12]);
    }

    /// <summary>What unit <paramref name="number"/> may leave when it falls, or null when the table has no record of it.</summary>
    public Spoils? Left(int number)
    {
        int at = Section(13) + (number - 33) * 20;
        if (number < 33 || Section(13) == 0 || at + 20 > _data.Length) return null;
        return new Spoils(_data[at + 0x0a], _data[at + 0x0b], _data[at + 0x0d], _data[at + 0x0e], _data[at + 0x10], _data[at + 0x11]);
    }

    /// <summary>
    /// Character <paramref name="number"/>'s growth (the table's section 15, dataParaTblGet): sixteen halfwords, the
    /// eight statistics a character grows from (strength, vitality, ether attack, ether defence, dexterity, evasion,
    /// HP and EP) and then the eight it grows toward by level 99; null when the table has no such character.
    /// </summary>
    public short[]? Growth(int number)
    {
        int at = Section(15) + (number - 1) * 32;
        if (number < 1 || Section(15) == 0 || at + 32 > _data.Length) return null;
        var growth = new short[16];
        for (int index = 0; index < 16; index++) growth[index] = BitConverter.ToInt16(_data, at + 2 * index);
        return growth;
    }

    /// <summary>
    /// The experience level <paramref name="level"/> asks before the next (dataExpTblGet): the fifteenth section (word 14)
    /// is a word for each level, so level 1 asks 40, level 2 asks 90 more and so on.
    /// </summary>
    public int LevelExperience(int level)
    {
        int at = Section(14) + 4 * level;
        return level < 1 || Section(14) == 0 || at + 4 > _data.Length ? 0 : BitConverter.ToInt32(_data, at);
    }

    /// <summary>
    /// The effect technique <paramref name="technique"/> plays on each unit it reaches (scenarioEffCall, the record's
    /// halfword 0x16), numbered as the effect table numbers them; 0 when it plays none.
    /// </summary>
    public int TechniqueCount => (_techniqueEnd - _techniques) / TechniqueSize;

    public int Effect(int technique)
    {
        int at = _techniques + (technique - 1) * TechniqueSize;
        return technique < 1 || at + TechniqueSize > _techniqueEnd ? 0 : BitConverter.ToInt16(_data, at + 0x16);
    }

    /// <summary>
    /// The motion its user plays for technique <paramref name="technique"/>: its record's twelfth byte
    /// (scenarioBatExecPhase30), from the unit's own battle pack or from the pack <see cref="MotionPack"/> names.
    /// </summary>
    public int Motion(int technique)
    {
        int at = _techniques + (technique - 1) * TechniqueSize;
        return technique < 1 || at + TechniqueSize > _techniqueEnd ? 0 : (sbyte)_data[at + 0x0b];
    }

    /// <summary>
    /// The pack of motions of its own technique <paramref name="technique"/> plays from (dataUnitFileLoadMotSp2): its
    /// record's halfword at 0x14, numbered from 195 through the members' special packs, or zero for the unit's own pack.
    /// </summary>
    public int MotionPack(int technique)
    {
        int at = _techniques + (technique - 1) * TechniqueSize;
        return technique < 1 || at + TechniqueSize > _techniqueEnd ? 0 : BitConverter.ToInt16(_data, at + 0x14);
    }
}
