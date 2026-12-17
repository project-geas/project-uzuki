// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Wol.Engine.Imaging;

namespace Wol.Games.Saga.Runtime;

/// <summary>
/// The game's state: the flags the scripts set and read, and the party they keep. The retail keeps the flags as a
/// bit field in its save data and the party beside them, so a game that is saved and loaded keeps both.
/// </summary>
/// <remarks>
/// A flag is named by its number: the number is the bit the flag has, and the scripts ask for one bit at a time.
/// <para>
/// The party holds the leader, the three members that fight with the player, each member a character and the place
/// the member stands in the formation, and the four words that say which characters the party has locked, made its
/// friend, let go of and taken the weapon of.
/// </para>
/// <para>
/// The scripts name the party's fields by a number: the width of the field, the part of the party it is in and its
/// place in that part. The party keeps its fields in the order the retail keeps them, so a number names the same
/// field the retail names.
/// </para>
/// </remarks>
public sealed class GameState
{
    /// <summary>How many bytes the flag field holds; the highest number the scripts name is 8117.</summary>
    private const int FlagBytes = 1024;

    /// <summary>How many registers the game keeps; the retail numbers them from zero and keeps thirty-two of them.</summary>
    private const int RegisterCount = 32;

    /// <summary>How many bytes the retail's party holds.</summary>
    private const int PartySize = 0x188;

    /// <summary>The party's own data: the leader, the four words and the table of the characters it knows.</summary>
    private const int Own = 0x00;
    /// <summary>The members that fight with the player.</summary>
    private const int MembersAt = 0x30;
    /// <summary>The table the game keeps for the party.</summary>
    private const int Table = 0x3c;
    /// <summary>The second table the game keeps for the party.</summary>
    private const int Second = 0x140;

    /// <summary>The word of the characters the party has locked.</summary>
    private const int LockedAt = 0x24;
    /// <summary>The word of the characters that have left the party.</summary>
    private const int OutFriendAt = 0x26;
    /// <summary>The word of the characters that are the player's friends.</summary>
    private const int FriendAt = 0x28;
    /// <summary>The word of the characters whose weapon the party has taken.</summary>
    private const int TakeAgwsAt = 0x2a;
    /// <summary>The character that leads the party.</summary>
    private const int LeaderAt = 0x2c;

    /// <summary>How many characters the locked word holds.</summary>
    private const int LockedCount = 12;
    /// <summary>
    /// The characters in the order of their bits in the party's words (cid2bic's table at 0x43b450): a character's bit
    /// number is its place here plus one. The friend, out and locked words hold bits 1 to 7 or 12 but never bit 4; the
    /// A.G.W.S. word holds bits 17 to 32.
    /// </summary>
    private static readonly int[] CharacterBits =
    {
        0x3, 0x2, 0x1, 0x7, 0x6, 0x4, 0x5, 0x127, 0x128, 0x10c, 0x120, 0x121, 0xf013, 0xf014, 0xf015, 0xf016,
        0x2001, 0x2002, 0x2003, 0x2004, 0x2005, 0x2006, 0x2101, 0x2102, 0x2103, 0x2104, 0x2105, 0x210a, 0x2201, 0xf014, 0xf015, 0xf016,
    };
    /// <summary>How many characters the friend word holds.</summary>
    private const int FriendCount = 7;
    /// <summary>How many characters the weapon word holds.</summary>
    private const int TakeAgwsCount = 16;
    /// <summary>The bit number of the A.G.W.S. word's first bit.</summary>
    private const int TakeAgwsFirst = 0x11;

    /// <summary>The flags: one bit for each number a script names.</summary>
    private readonly byte[] _flags = new byte[FlagBytes];

    /// <summary>
    /// How many item boxes the retail numbers (InitItemBox takes a serial below 0x25a): each box's opened flag is the
    /// retail's flag 0x79ec7 plus its serial, past every flag the scripts name, so it is held apart.
    /// </summary>
    public const int ItemBoxCount = 0x25a;

    private readonly byte[] _itemBoxes = new byte[(ItemBoxCount + 7) / 8];

    /// <summary>The party, as the retail keeps it: the fields in the order it holds them.</summary>
    private readonly byte[] _party = new byte[PartySize];

    /// <summary>The game's registers: the values the scripts keep between the scenes.</summary>
    private readonly int[] _registers = new int[RegisterCount];

    /// <summary>
    /// The runtime's own word of flags: the bits the scripts enable and disable as the game goes on. The retail keeps
    /// it beside the map it is on.
    /// </summary>
    private int _mask;

    /// <summary>The map the game is on, by the number the retail names it with.</summary>
    private int _location;

    /// <summary>The party's currency (gold), as <c>Runtime.checkGold</c> and <c>Runtime.removeGold</c> read and spend it.</summary>
    public int Gold { get; private set; }

    /// <summary>How long the game has been played, as the menu's clock shows it.</summary>
    public double PlaySeconds { get; set; }

    /// <summary>Whether the field menu is locked (<c>Runtime.setMenuLock</c>).</summary>
    public bool MenuLocked { get; set; }

    /// <summary>Retail Game Options / Configuration toggles (SLUS_204.69 0x2ca340..0x2ca540).</summary>
    public bool SoundStereo { get; set; } = true;
    public bool CursorMemory { get; set; } = true;
    public bool Vibration { get; set; } = true;
    public bool RadarDisplay { get; set; } = true;

    /// <summary>Whether the player's field shot is enabled and its range (<c>Runtime.setShootFlag</c>/<c>setShootRange</c>).</summary>
    public bool ShootEnabled { get; set; } = true;
    public float ShootRange { get; set; } = 5f;

    /// <summary>Whether the shot aims only at what stands level with the player (<c>Runtime.setShootHeightCheck</c>).</summary>
    public bool ShootHeightCheck { get; set; }

    /// <summary>Return point recorded by <c>Runtime.evsSetRetPoint</c> (0x2f86e8): place id and player transform.</summary>
    public sealed record ReturnPoint(int Place, float X, float Y, float Z, float Yaw);
    public ReturnPoint? EvsReturn { get; set; }

    /// <summary>Enemy/Gnosis unit ids encountered in battle, shown in U.M.N. Database -> Gnosis.</summary>
    public SortedSet<int> EncounteredUnits { get; } = new();

    /// <summary>Live customizable equipment &amp; tuning state for an A.G.W.S. unit (unit ids 17..32).</summary>
    public sealed class AgwsLoadout
    {
        public int UnitId { get; }
        public int FrameId { get; set; }
        public int EngineId { get; set; }
        /// <summary>6 weapon slots: R. Arm, L. Arm, R. Shoulder, L. Shoulder, R. Alt, L. Alt.</summary>
        public int[] Weapons { get; } = new int[6];
        public int[] Accessories { get; } = new int[3];
        /// <summary>Accumulated FHP damage requiring restoration at A.G.W.S. Tuning.</summary>
        public int DamageHp { get; set; }

        public AgwsLoadout(int unitId) => UnitId = unitId;
    }

    private readonly Dictionary<int, AgwsLoadout> _agwsLoadouts = new();

    /// <summary>Returns the live customizable loadout for A.G.W.S. unit <paramref name="unitId"/>, initialized from <c>batdat.bin</c> defaults.</summary>
    public AgwsLoadout Agws(int unitId)
    {
        if (_agwsLoadouts.TryGetValue(unitId, out var existing)) return existing;
        var loadout = new AgwsLoadout(unitId);
        if (Units != null && unitId > 0)
        {
            loadout.FrameId = Units.AgwsDefaultFrame(unitId);
            loadout.EngineId = Units.AgwsDefaultEngine(unitId);
            for (int s = 0; s < 3; s++) loadout.Weapons[s] = Units.AgwsWeapon(unitId, s);
        }
        _agwsLoadouts[unitId] = loadout;
        return loadout;
    }

    /// <summary>Live A.G.W.S. frame+generator stat bonuses including any tuned FrameId/EngineId overrides.</summary>
    public (int Hp, int Vitality, int EtherDefence, int Agility, int Strength) LiveAgwsParts(int unitId)
    {
        if (Units == null || unitId <= 0) return default;
        var l = Agws(unitId);
        return Units.AgwsParts(unitId, l.FrameId, l.EngineId);
    }

    /// <summary>Where one of a character's Tech Attacks stands: its level, its speed (1 HI, 2 LW), its wait and its highest level.</summary>
    public sealed class TechAttack
    {
        public int Level { get; set; } = 1;
        public int Speed { get; set; } = 2;
        public int Wait { get; set; } = 2;
        public int Limit { get; set; } = 1;

        /// <summary>How many times it has been used in battle, and how many enemies it has felled.</summary>
        public int Used { get; set; }
        public int Defeated { get; set; }

        /// <summary>The Tech Attack as tecinit starts it, or level 1, LW, wait 2 without the table.</summary>
        public static TechAttack Starting(RetailTechTable? table, int technique)
        {
            if (table == null) return new TechAttack();
            var (level, speed, wait, limit) = table.Initial(technique);
            return new TechAttack { Level = level, Speed = speed, Wait = wait, Limit = limit };
        }
    }

    /// <summary>Live HP/EP/level/points/equipment for a playable character, persisted across battles, field recovery, and saves.</summary>
    public sealed class CharacterVitals
    {
        public int CharacterId { get; }
        public string Name { get; }
        public int Level { get; set; } = 1;
        public int Exp { get; set; }
        public int TechPoints { get; set; }
        public int EtherPoints { get; set; }
        public int SkillPoints { get; set; }
        public int TechRank { get; set; } = 1;
        public int MaxHp { get; set; }
        public int Hp { get; set; }
        public int MaxEp { get; set; }
        public int Ep { get; set; }
        public int Attack { get; set; }
        public int Defense { get; set; }
        public int EtherAttack { get; set; }
        public int EtherDefense { get; set; }
        public int Dexterity { get; set; }
        public int Evasion { get; set; }

        /// <summary>
        /// Where each of the eight statistics a level raises stands on its way to its level-99 mark (calcLvUp), in the
        /// growth table's order: strength, vitality, ether attack, ether defence, dexterity, evasion, HP and EP.
        /// </summary>
        public int[] Growth { get; } = new int[8];

        /// <summary>The ethers the character has learnt, by the ether table's numbers, in the order learnt.</summary>
        public List<int> Ethers { get; } = new();

        /// <summary>
        /// The Tech Attacks set in the character's six slots, by technique number (zero for an empty slot), in the order
        /// of their commands: square-circle and triangle-circle (the HI slots), then square-square, square-triangle,
        /// triangle-triangle and triangle-square (the LW slots).
        /// </summary>
        public int[] Specials { get; } = new int[6];

        /// <summary>The Tech Attacks the character has, by technique number, each with where it stands.</summary>
        public SortedDictionary<int, TechAttack> TechAttacks { get; } = new();

        /// <summary>Live equipped Weapon, Armor, 3 Accessories, 3 Equipped Skills, Extracted Skills, AGWS, and Battle Ether slots.</summary>
        public int WeaponId { get; set; }
        public int ArmorId { get; set; }
        public int[] Accessories { get; } = new int[3];
        public int[] EquippedSkills { get; } = new int[3];
        public List<int> ExtractedSkills { get; } = new();
        public int AgwsId { get; set; }
        public List<int> BattleEthers { get; } = new();

        public string Weapon { get; set; } = "Standard";
        public int WeaponBonus { get; set; }
        public string Armor { get; set; } = "Uniform";
        public int ArmorBonus { get; set; }
        public int EffectiveAttack => Attack + WeaponBonus;
        public int EffectiveDefense => Defense + ArmorBonus;

        /// <summary>Live equipment stat bonus from worn Armor + 3 Accessories via batdat.bin section 11.</summary>
        public (int Str, int Vit, int Eatk, int Edef, int Dex, int Eva) EquipBonuses(RetailUnitTable? units)
        {
            if (units == null) return default;
            int str = 0, vit = 0, eatk = 0, edef = 0, dex = 0, eva = 0;
            void Add(int acc)
            {
                if (acc <= 0 || units.Accessory(acc) is not { } r) return;
                str += r.Str; vit += r.Vit; eatk += r.Eatk; edef += r.Edef; dex += r.Dex; eva += r.Eva;
            }
            Add(ArmorId);
            for (int i = 0; i < 3; i++) Add(Accessories[i]);
            return (str, vit, eatk, edef, dex, eva);
        }

        public CharacterVitals(int characterId, string name, int maxHp, int maxEp, int attack, int defense)
        {
            CharacterId = characterId; Name = name; MaxHp = maxHp; Hp = maxHp; MaxEp = maxEp; Ep = maxEp; Attack = attack; Defense = defense;
        }

        public void RecoverFull() { Hp = MaxHp; Ep = MaxEp; }

        /// <summary>
        /// The experience still wanted before the next level (the result screen's Next Lv): the experience every level
        /// up to this one asks (<paramref name="units"/>' table), less what the character has, or 0 without the table.
        /// </summary>
        public int ToNextLevel(RetailUnitTable? units)
        {
            if (units == null) return 0;
            long asked = 0;
            for (int level = 1; level <= Level; level++) asked += units.LevelExperience(level);
            return (int)Math.Max(0, asked - Exp);
        }

        /// <summary>
        /// Awards experience and T, E and S points as calcResultSub does: experience stops at 9,999,999 and each kind of
        /// point at 9,999. calcLvUp raises the level, to at most 99, while the experience reaches what
        /// <paramref name="units"/>' table asks; without the table the level stays. Returns how many levels were gained.
        /// </summary>
        public int AwardProgress(int exp, int tPts, int ePts, int sPts, RetailUnitTable? units = null)
        {
            Exp = (int)Math.Min(9_999_999L, Exp + (long)Math.Max(0, exp));
            TechPoints = Math.Min(9_999, TechPoints + Math.Max(0, tPts));
            EtherPoints = Math.Min(9_999, EtherPoints + Math.Max(0, ePts));
            SkillPoints = Math.Min(9_999, SkillPoints + Math.Max(0, sPts));
            int gained = 0;
            short[]? growth = units?.Growth(CharacterId);
            while (units != null && Level < 99 && units.LevelExperience(Level) > 0 && ToNextLevel(units) == 0)
            {
                Level++;
                gained++;
                if (growth != null) Grow(growth);
            }
            return gained;
        }

        /// <summary>
        /// Raises the statistics for the level just reached as calcLvUp does: each one's place on its way moves by
        /// (100 × what is left to its level-99 mark ÷ (100 − the level) + 25) ÷ 50, and the statistic rises by as much,
        /// to at most 999 (99 for dexterity, evasion and EP, 9,999 for HP).
        /// </summary>
        private void Grow(short[] growth)
        {
            for (int stat = 0; stat < 8; stat++)
            {
                int before = Growth[stat];
                Growth[stat] = before + ((100 * ((ushort)growth[8 + stat] - before)) / (100 - Level) + 25) / 50;
                int rise = Growth[stat] - before;
                switch (stat)
                {
                    case 0: Attack = Math.Min(999, Attack + rise); break;
                    case 1: Defense = Math.Min(999, Defense + rise); break;
                    case 2: EtherAttack = Math.Min(999, EtherAttack + rise); break;
                    case 3: EtherDefense = Math.Min(999, EtherDefense + rise); break;
                    case 4: Dexterity = Math.Min(99, Dexterity + rise); break;
                    case 5: Evasion = Math.Min(99, Evasion + rise); break;
                    case 6: MaxHp = Math.Min(9_999, MaxHp + rise); break;
                    case 7: MaxEp = Math.Min(99, MaxEp + rise); break;
                }
            }
        }

        public bool SpendTechUpgrade(int cost = 20)
        {
            if (TechPoints < cost) return false;
            TechPoints -= cost;
            TechRank++;
            Attack += 2;
            return true;
        }

        public bool SpendEtherUpgrade(int cost = 20)
        {
            if (EtherPoints < cost) return false;
            EtherPoints -= cost;
            MaxEp += 10;
            Ep = MaxEp;
            return true;
        }

        public bool SpendSkillUpgrade(int cost = 20)
        {
            if (SkillPoints < cost) return false;
            SkillPoints -= cost;
            MaxHp += 20;
            Hp = Math.Min(MaxHp, Hp + 20);
            Defense += 2;
            return true;
        }
    }

    private readonly Dictionary<int, CharacterVitals> _vitals = new();

    /// <summary>
    /// The party's number for the character the leader names. The leader is numbered as the models are (1 Shion,
    /// 2 KOS-MOS, 3 chaos, 4 MOMO, 5 Jr., 6 Ziggy), the party's members as the battle numbers them (see
    /// <see cref="CharacterName"/>).
    /// </summary>
    public static int PartyNumber(int leader) => leader switch { 1 => 3, 2 => 2, 3 => 1, 4 => 6, 5 => 7, 6 => 5, _ => leader };

    /// <summary>The leader's number for a member of the party, the other way from <see cref="PartyNumber"/>.</summary>
    public static int LeaderNumber(int member) => member switch { 3 => 1, 2 => 2, 1 => 3, 6 => 4, 7 => 5, 5 => 6, _ => member };

    /// <summary>The party's number for the character that leads the party (Shion when none is set).</summary>
    public int LeaderMember => PartyNumber(Leader > 0 ? Leader : 1);

    /// <summary>The battle's table of units the characters start from, once the installation is read.</summary>
    public RetailUnitTable? Units { get; set; }

    /// <summary>The battle's technique names, numbered from one (index 0 names technique 1).</summary>
    public string[]? TechniqueNames { get; set; }

    /// <summary>The ethers' names and descriptions, numbered from one, or null when the installation holds none.</summary>
    public RetailCatalog.EtherText[]? EtherTexts { get; set; }

    /// <summary>The Tech Attacks' tables, once the installation is read.</summary>
    public RetailTechTable? Techs { get; set; }

    /// <summary>The techniques' names and descriptions, numbered from one, or null when the installation holds none.</summary>
    public RetailCatalog.TechniqueText[]? TechniqueTexts { get; set; }

    /// <summary>
    /// The name of the character the battle numbers <paramref name="characterId"/>, as the battle overlay names its
    /// characters' files (<c>pcPack</c>): the party's members are numbered so.
    /// </summary>
    public static string CharacterName(int characterId) => characterId switch
    {
        1 => "chaos",
        2 => "KOS-MOS",
        3 => "Shion",
        5 => "Ziggy",
        6 => "MOMO",
        7 => "Jr.",
        10 => "Virgil",
        _ => $"Ally {characterId}",
    };

    /// <summary>
    /// Returns the authoritative vitals for <paramref name="characterId"/>, numbered as the party's members are: a
    /// character first met starts with the battle table's statistics for its number.
    /// </summary>
    public CharacterVitals Vitals(int characterId)
    {
        if (_vitals.TryGetValue(characterId, out var existing)) return existing;
        var created = Units?.Numbered(characterId) is { } unit
            ? new CharacterVitals(characterId, CharacterName(characterId), unit.Hp, unit.Ep, unit.Strength, unit.Vitality)
            {
                EtherAttack = unit.EtherAttack,
                EtherDefense = unit.EtherDefense,
                Dexterity = Units.Field(characterId, 0x0c, 1),
                Evasion = Units.Field(characterId, 0x0d, 1),
            }
            : new CharacterVitals(characterId, CharacterName(characterId), 190, 50, 22, 10);
        // dataPlUnitInit: a character's growth starts from the table's first eight marks.
        if (Units?.Growth(characterId) is { } growth)
            for (int stat = 0; stat < 8; stat++) created.Growth[stat] = growth[stat];
        // dataPlUnitInit: and it has learnt the ethers the table starts it with, and wears section 17 default equipment.
        if (Units != null)
        {
            var startingEthers = Units.Ethers(characterId);
            created.Ethers.AddRange(startingEthers);
            created.BattleEthers.AddRange(startingEthers);
            var defEquip = Units.DefaultEquip(characterId);
            created.WeaponId = defEquip.Weapon;
            created.ArmorId = defEquip.Armor;
            for (int slot = 0; slot < 3; slot++) created.Accessories[slot] = defEquip.Accessories[slot];
            created.AgwsId = defEquip.Agws;
        }
        // dataSpecInitGet: the Tech Attacks it starts with in its slots, each at the level tecinit starts it at.
        if (Units != null)
        {
            var specials = Units.Specials(characterId);
            for (int slot = 0; slot < created.Specials.Length; slot++) created.Specials[slot] = specials[slot];
            foreach (int technique in specials)
                if (technique > 0 && !created.TechAttacks.ContainsKey(technique)) created.TechAttacks[technique] = TechAttack.Starting(Techs, technique);
        }
        _vitals[characterId] = created;
        return created;
    }

    /// <summary>How many times <c>Runtime.charAllRecovery</c> was called, and the last <c>Runtime.battleChangeParty</c> id.</summary>
    public int RecoveryCount { get; private set; }
    public int BattleParty { get; private set; }

    public void RecoverAll()
    {
        RecoveryCount++;
        foreach (var vitals in _vitals.Values) vitals.RecoverFull();
    }

    public void SetBattleParty(int id) => BattleParty = id;

    /// <summary>How many mails the retail numbers: the mailbox keeps their ids as signed bytes.</summary>
    public const int MailCount = 128;

    /// <summary>Each mail's state byte (<c>UmnMailDataGet</c>): bit 0 arrived, bit 1 read, bits 4–5 its reply.</summary>
    private readonly byte[] _mailStates = new byte[MailCount];

    /// <summary>Each mail's attachment byte: 0 none, the 0x80 bit set once it is taken.</summary>
    private readonly byte[] _mailAttachments = new byte[MailCount];

    /// <summary>The mailbox, the mails in the order they arrived (<c>UmnMailBoxSet</c>).</summary>
    private readonly List<int> _mailBox = new();

    /// <summary>Ether / tech skills unlocked (<c>Runtime.etherTecSet</c>).</summary>
    private readonly HashSet<int> _etherTecs = new();

    /// <summary>The mailbox, in arrival order.</summary>
    public IReadOnlyList<int> MailBox => _mailBox;

    /// <summary>Whether mail <paramref name="id"/> has been read (its state's bit 1).</summary>
    public bool MailRead(int id) => id >= 0 && id < MailCount && (_mailStates[id] & 2) != 0;

    /// <summary>Marks a mail read, as opening it on the U.M.N. does (its state's bit 1, mailFlag's question 1).</summary>
    public void ReadMail(int id)
    {
        if (id >= 0 && id < MailCount) _mailStates[id] |= 2;
    }

    /// <summary>Whether the Procurator's talk about a mail has been had (its state's bit 2, UmnMailEventCheck), and marks it had.</summary>
    public bool MailTalked(int id) => id >= 0 && id < MailCount && (_mailStates[id] & 4) != 0;

    public void TalkedMail(int id)
    {
        if (id >= 0 && id < MailCount) _mailStates[id] |= 4;
    }

    /// <summary>
    /// Answers <c>Runtime.mailFlag</c>: the argument's top byte is the question and its low 24 bits the mail. 0 whether it
    /// arrived, 1 whether it was read, 2 its attachment (0 none, 1 waiting, 2 taken), 3 its reply, 4 delivers it (sets it
    /// arrived and files it in the mailbox), 5 counts the mailbox (mail 0: all, 1: those unread).
    /// </summary>
    public int MailFlag(int argument)
    {
        int question = argument >> 24, id = argument & 0xffffff;
        if (question == 5)
            return id switch
            {
                0 => _mailBox.Count,
                1 => _mailBox.Count(mail => (_mailStates[mail] & 2) == 0),
                _ => 0,
            };
        if (id >= MailCount) return 0;
        switch (question)
        {
            case 0: return _mailStates[id] & 1;
            case 1: return (_mailStates[id] >> 1) & 1;
            case 2: return _mailAttachments[id] == 0 ? 0 : (_mailAttachments[id] & 0x80) == 0 ? 1 : 2;
            case 3: return (_mailStates[id] & 0x30) >> 4;
            case 4:
                _mailStates[id] |= 1;
                if (_mailBox.Count < MailCount) _mailBox.Add(id);
                return 0;
            default: return 0;
        }
    }
    /// <summary>Sets mail <paramref name="id"/>'s attachment byte (0 = none, 1..127 = pending, bit 0x80 = downloaded).</summary>
    public void SetMailAttachment(int id, byte attachment)
    {
        if (id >= 0 && id < MailCount) _mailAttachments[id] = attachment;
    }

    /// <summary>Returns mail <paramref name="id"/>'s attachment state: 0 none, 1 waiting, 2 downloaded.</summary>
    public int MailAttachmentState(int id) =>
        id < 0 || id >= MailCount || _mailAttachments[id] == 0 ? 0 : (_mailAttachments[id] & 0x80) == 0 ? 1 : 2;

    /// <summary>Downloads mail <paramref name="id"/>'s pending attachment (sets bit 0x80 per <c>OV02.OVL</c> <c>UmnMailAttachSet</c>).</summary>
    public bool DownloadMailAttachment(int id)
    {
        if (id < 0 || id >= MailCount || _mailAttachments[id] == 0 || (_mailAttachments[id] & 0x80) != 0) return false;
        _mailAttachments[id] |= 0x80;
        return true;
    }

    public void UnlockEtherTec(int id) => _etherTecs.Add(id);
    public bool HasEtherTec(int id) => _etherTecs.Contains(id);
    public IReadOnlyCollection<int> EtherTecIds => _etherTecs;

    public void AddGold(int amount) { if (amount > 0) Gold += amount; }

    public bool RemoveGold(int amount)
    {
        if (amount < 0 || Gold < amount) return false;
        Gold -= amount;
        return true;
    }

    /// <summary>One of the party's members: the character the member is drawn with and the place it stands in.</summary>
    public sealed class Member(GameState state, int index)
    {
        /// <summary>The place the member's own fields are kept at.</summary>
        private int At => MembersAt + index * 4;

        /// <summary>The character the member is drawn with, by the retail's character id.</summary>
        public int Character
        {
            get => state.Halfword(At);
            set => state.SetHalfword(At, value);
        }

        /// <summary>The place the member stands in the formation.</summary>
        public int Position
        {
            get => state.Byte(At + 2);
            set => state.SetByte(At + 2, value);
        }
    }

    /// <summary>The members that fight with the player.</summary>
    public Member[] PartyMembers { get; }

    /// <summary>The character that leads the party, by the retail's character id.</summary>
    public int Leader
    {
        get => Halfword(LeaderAt);
        set => SetHalfword(LeaderAt, value);
    }

    /// <summary>The characters the party has locked, one bit each.</summary>
    public int Locked
    {
        get => Halfword(LockedAt);
        set => SetHalfword(LockedAt, value);
    }

    /// <summary>The characters that have left the party, one bit each.</summary>
    public int OutFriend
    {
        get => Halfword(OutFriendAt);
        set => SetHalfword(OutFriendAt, value);
    }

    /// <summary>The characters that are the player's friends, one bit each.</summary>
    public int Friend
    {
        get => Halfword(FriendAt);
        set => SetHalfword(FriendAt, value);
    }

    /// <summary>The characters whose weapon the party has taken, one bit each.</summary>
    public int TakeAgws
    {
        get => Halfword(TakeAgwsAt);
        set => SetHalfword(TakeAgwsAt, value);
    }

    public GameState()
    {
        PartyMembers = new[] { new Member(this, 0), new Member(this, 1), new Member(this, 2) };
    }

    /// <summary>Clears the flags and the party, as a new game starts.</summary>
    public void Reset()
    {
        Array.Clear(_flags);
        Array.Clear(_itemBoxes);
        Array.Clear(_party);
        Array.Clear(_registers);
        _items.Clear();
        Array.Clear(_mailStates);
        Array.Clear(_mailAttachments);
        _mailBox.Clear();
        _etherTecs.Clear();
        _vitals.Clear();
        _location = 0;
        _mask = 0;
        // A new game's purse starts at 1000 (PartyDataInit), as the longplay's tutorial result shows it.
        Gold = 1000;
        PlaySeconds = 0;
        MenuLocked = false;
        ShootEnabled = true;
        ShootRange = 5f;
        ShootHeightCheck = false;
        EvsReturn = null;
        EncounteredUnits.Clear();
        _agwsLoadouts.Clear();
        RecoveryCount = 0;
        BattleParty = 0;
    }

    /// <summary>The place and entrance recorded in a saved game.</summary>
    public sealed record SavePoint(int Place, int Entrance);

    /// <summary>
    /// What a save's entry in the Save and Load screens shows (FileSaveDataPush): the two lines of the place it was made
    /// in, the leader's name and level, the time played, the money and the members.
    /// </summary>
    public sealed record SaveHeader(string First, string Second, string Leader, int Level, double Seconds, int Gold, int[] Members, RasterImage? Picture);

    /// <summary>The size of a save's picture of the field, as its entry's picture box holds it.</summary>
    public const int PictureWidth = 128, PictureHeight = 96;

    /// <summary>
    /// <paramref name="view"/> shrunk to a save's picture, each texel the mean of the view's texels under it, the
    /// view's own 4:3 frame kept.
    /// </summary>
    private static string ShrinkPicture(RasterImage view)
    {
        var picture = new byte[PictureWidth * PictureHeight * 3];
        for (int y = 0; y < PictureHeight; y++)
            for (int x = 0; x < PictureWidth; x++)
            {
                int left = x * view.Width / PictureWidth, right = Math.Max(left + 1, (x + 1) * view.Width / PictureWidth);
                int top = y * view.Height / PictureHeight, bottom = Math.Max(top + 1, (y + 1) * view.Height / PictureHeight);
                for (int channel = 0; channel < 3; channel++)
                {
                    int sum = 0;
                    for (int v = top; v < bottom; v++)
                        for (int u = left; u < right; u++) sum += view.Pixels[(v * view.Width + u) * 4 + channel];
                    picture[(y * PictureWidth + x) * 3 + channel] = (byte)(sum / ((right - left) * (bottom - top)));
                }
            }
        return Convert.ToBase64String(picture);
    }

    /// <summary>A save's picture back from its stored texels.</summary>
    private static RasterImage? GrowPicture(string? stored)
    {
        if (stored == null) return null;
        var texels = Convert.FromBase64String(stored);
        if (texels.Length != PictureWidth * PictureHeight * 3) return null;
        var pixels = new byte[PictureWidth * PictureHeight * 4];
        for (int i = 0; i < PictureWidth * PictureHeight; i++)
        {
            pixels[i * 4] = texels[i * 3];
            pixels[i * 4 + 1] = texels[i * 3 + 1];
            pixels[i * 4 + 2] = texels[i * 3 + 2];
            pixels[i * 4 + 3] = 255;
        }
        return new RasterImage(PictureWidth, PictureHeight, RasterFormat.Rgba8, pixels);
    }

    /// <summary>Reads the header of the save at <paramref name="path"/>, or null when there is none or it cannot be read.</summary>
    public static SaveHeader? ReadHeader(string path)
    {
        try
        {
            if (!File.Exists(path) || JsonNode.Parse(File.ReadAllText(path)) is not JsonObject document) return null;
            var header = document["header"] as JsonObject;
            var lines = header?["place"] as JsonArray;
            return new SaveHeader((string?)lines?[0] ?? "", (string?)lines?[1] ?? "", (string?)header?["leader"] ?? "", (int?)header?["level"] ?? 0,
                (double?)document["playSeconds"] ?? 0, (int?)document["gold"] ?? 0,
                (header?["members"] as JsonArray)?.Select(member => (int?)member ?? 0).ToArray() ?? Array.Empty<int>(),
                GrowPicture((string?)header?["picture"]));
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException or IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// Writes the authoritative game state and current place atomically to <paramref name="path"/>, with the header its
    /// entry shows; <paramref name="where"/> is the place's two lines as a save names them and <paramref name="view"/> the field the player saw.
    /// </summary>
    public void SaveTo(string path, int place, int entrance, (string First, string Second)? where = null, RasterImage? view = null)
    {
        var items = new JsonArray();
        foreach (var (kind, id, count) in _items)
            items.Add(new JsonObject { ["kind"] = kind, ["id"] = id, ["count"] = count });
        var registers = new JsonArray();
        foreach (int value in _registers) registers.Add(value);
        var mailBox = new JsonArray();
        foreach (int id in _mailBox) mailBox.Add(id);
        var ethers = new JsonArray();
        foreach (int id in _etherTecs) ethers.Add(id);
        var vitals = new JsonArray();
        foreach (var v in _vitals.Values)
            vitals.Add(new JsonObject
            {
                ["id"] = v.CharacterId,
                ["level"] = v.Level,
                ["exp"] = v.Exp,
                ["tpts"] = v.TechPoints,
                ["epts"] = v.EtherPoints,
                ["spts"] = v.SkillPoints,
                ["tech_rank"] = v.TechRank,
                ["max_hp"] = v.MaxHp,
                ["hp"] = v.Hp,
                ["max_ep"] = v.MaxEp,
                ["ep"] = v.Ep,
                ["atk"] = v.Attack,
                ["def"] = v.Defense,
                ["eatk"] = v.EtherAttack,
                ["edef"] = v.EtherDefense,
                ["dex"] = v.Dexterity,
                ["eva"] = v.Evasion,
                ["growth"] = new JsonArray(v.Growth.Select(g => (JsonNode)g).ToArray()),
                ["ethers"] = new JsonArray(v.Ethers.Select(e => (JsonNode)e).ToArray()),
                ["battle_ethers"] = new JsonArray(v.BattleEthers.Select(e => (JsonNode)e).ToArray()),
                ["specials"] = new JsonArray(v.Specials.Select(t => (JsonNode)t).ToArray()),
                ["tech_attacks"] = new JsonArray(v.TechAttacks.Select(t => (JsonNode)new JsonArray(t.Key, t.Value.Level, t.Value.Speed, t.Value.Wait, t.Value.Limit, t.Value.Used, t.Value.Defeated)).ToArray()),
                ["weapon"] = v.Weapon,
                ["weapon_bonus"] = v.WeaponBonus,
                ["armor"] = v.Armor,
                ["armor_bonus"] = v.ArmorBonus,
                ["weapon_id"] = v.WeaponId,
                ["armor_id"] = v.ArmorId,
                ["accessories"] = new JsonArray(v.Accessories.Select(a => (JsonNode)a).ToArray()),
                ["equipped_skills"] = new JsonArray(v.EquippedSkills.Select(s => (JsonNode)s).ToArray()),
                ["extracted_skills"] = new JsonArray(v.ExtractedSkills.Select(s => (JsonNode)s).ToArray()),
                ["agws_id"] = v.AgwsId,
            });
        var encountered = new JsonArray();
        foreach (int uid in EncounteredUnits) encountered.Add(uid);
        var agwsLoadouts = new JsonArray();
        foreach (var al in _agwsLoadouts.Values)
            agwsLoadouts.Add(new JsonObject
            {
                ["unit"] = al.UnitId,
                ["frame"] = al.FrameId,
                ["engine"] = al.EngineId,
                ["damage_hp"] = al.DamageHp,
                ["weapons"] = new JsonArray(al.Weapons.Select(w => (JsonNode)w).ToArray()),
                ["accessories"] = new JsonArray(al.Accessories.Select(a => (JsonNode)a).ToArray()),
            });
        var document = new JsonObject
        {
            ["schema"] = 1,
            ["place"] = place,
            ["entrance"] = entrance,
            ["location"] = _location,
            ["mask"] = _mask,
            ["gold"] = Gold,
            ["playSeconds"] = PlaySeconds,
            ["flags"] = Convert.ToBase64String(_flags),
            ["item_boxes"] = Convert.ToBase64String(_itemBoxes),
            ["party"] = Convert.ToBase64String(_party),
            ["registers"] = registers,
            ["items"] = items,
            ["mail_states"] = Convert.ToBase64String(_mailStates),
            ["mail_attachments"] = Convert.ToBase64String(_mailAttachments),
            ["mail_box"] = mailBox,
            ["ether_tecs"] = ethers,
            ["encountered_units"] = encountered,
            ["agws_loadouts"] = agwsLoadouts,
            ["vitals"] = vitals,
            ["header"] = new JsonObject
            {
                ["place"] = new JsonArray(where?.First ?? "", where?.Second ?? ""),
                ["leader"] = Vitals(LeaderMember).Name,
                ["level"] = Vitals(LeaderMember).Level,
                ["members"] = new JsonArray(PartyMembers.Where(member => member.Character > 0).Select(member => (JsonNode)member.Character).ToArray()),
                ["picture"] = view is { Format: RasterFormat.Rgba8 } && view.Pixels.Length >= view.Width * view.Height * 4 ? ShrinkPicture(view) : null,
            },
            ["evs_return"] = EvsReturn is { } evs ? new JsonObject
            {
                ["place"] = evs.Place,
                ["x"] = evs.X,
                ["y"] = evs.Y,
                ["z"] = evs.Z,
                ["yaw"] = evs.Yaw,
            } : null,
            ["config"] = new JsonObject
            {
                ["sound_stereo"] = SoundStereo,
                ["cursor_memory"] = CursorMemory,
                ["vibration"] = Vibration,
                ["radar_display"] = RadarDisplay,
            },
        };
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        string pending = path + ".tmp";
        File.WriteAllText(pending, document.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(pending, path, true);
    }

    /// <summary>
    /// Restores the game state from <paramref name="path"/> and returns its saved place and entrance, or null when no
    /// save file exists.
    /// </summary>
    public SavePoint? LoadFrom(string path)
    {
        if (!File.Exists(path)) return null;
        var document = JsonNode.Parse(File.ReadAllText(path))?.AsObject()
            ?? throw new InvalidDataException("Saved game is not a JSON object.");
        if ((int?)document["schema"] != 1)
            throw new InvalidDataException("Saved game schema is not supported.");
        byte[] flags = Convert.FromBase64String((string)document["flags"]!);
        byte[] party = Convert.FromBase64String((string)document["party"]!);
        if (flags.Length != _flags.Length || party.Length != _party.Length)
            throw new InvalidDataException("Saved game state size does not match.");
        var registers = document["registers"]!.AsArray();
        if (registers.Count != _registers.Length)
            throw new InvalidDataException("Saved game register count does not match.");

        Reset();
        Buffer.BlockCopy(flags, 0, _flags, 0, _flags.Length);
        if (document["item_boxes"] is JsonValue boxes && Convert.FromBase64String((string)boxes!) is { } opened && opened.Length == _itemBoxes.Length)
            Buffer.BlockCopy(opened, 0, _itemBoxes, 0, _itemBoxes.Length);
        Buffer.BlockCopy(party, 0, _party, 0, _party.Length);
        for (int i = 0; i < _registers.Length; i++) _registers[i] = (int)registers[i]!;
        _location = (int)document["location"]!;
        _mask = (int)document["mask"]!;
        Gold = (int)document["gold"]!;
        PlaySeconds = document["playSeconds"] is JsonValue played ? (double)played : 0;
        if (document["config"] is JsonObject cfg)
        {
            if (cfg["sound_stereo"] is JsonValue ss) SoundStereo = (bool)ss;
            if (cfg["cursor_memory"] is JsonValue cm) CursorMemory = (bool)cm;
            if (cfg["vibration"] is JsonValue vb) Vibration = (bool)vb;
            if (cfg["radar_display"] is JsonValue rd) RadarDisplay = (bool)rd;
        }
        if (document["items"] is JsonArray savedItems)
            foreach (var entry in savedItems)
                AddItem((int)entry!["id"]!, (int)entry["count"]!, entry["kind"] is JsonValue kind ? (int)kind : ItemKind);
        if (document["mail_states"] is JsonValue savedStates)
            Convert.FromBase64String((string)savedStates!).AsSpan(0, MailCount).CopyTo(_mailStates);
        if (document["mail_attachments"] is JsonValue savedAttachments)
            Convert.FromBase64String((string)savedAttachments!).AsSpan(0, MailCount).CopyTo(_mailAttachments);
        if (document["mail_box"] is JsonArray savedBox)
            foreach (var id in savedBox) _mailBox.Add((int)id!);
        if (document["ether_tecs"] is JsonArray savedEthers)
            foreach (var id in savedEthers) _etherTecs.Add((int)id!);
        if (document["encountered_units"] is JsonArray savedEnc)
            foreach (var id in savedEnc) EncounteredUnits.Add((int)id!);
        if (document["agws_loadouts"] is JsonArray savedAgws)
            foreach (var entry in savedAgws)
            {
                if (entry is not JsonObject obj || obj["unit"] == null) continue;
                var al = Agws((int)obj["unit"]!);
                if (obj["frame"] != null) al.FrameId = (int)obj["frame"]!;
                if (obj["engine"] != null) al.EngineId = (int)obj["engine"]!;
                if (obj["damage_hp"] != null) al.DamageHp = Math.Max(0, (int)obj["damage_hp"]!);
                if (obj["weapons"] is JsonArray ws)
                    for (int i = 0; i < Math.Min(al.Weapons.Length, ws.Count); i++) al.Weapons[i] = (int)ws[i]!;
                if (obj["accessories"] is JsonArray accs)
                    for (int i = 0; i < Math.Min(al.Accessories.Length, accs.Count); i++) al.Accessories[i] = (int)accs[i]!;
            }
        if (document["vitals"] is JsonArray savedVitals)
            foreach (var entry in savedVitals)
            {
                var v = Vitals((int)entry!["id"]!);
                if (entry["level"] != null) v.Level = Math.Max(1, (int)entry["level"]!);
                if (entry["exp"] != null) v.Exp = Math.Max(0, (int)entry["exp"]!);
                if (entry["tpts"] != null) v.TechPoints = Math.Max(0, (int)entry["tpts"]!);
                if (entry["epts"] != null) v.EtherPoints = Math.Max(0, (int)entry["epts"]!);
                if (entry["spts"] != null) v.SkillPoints = Math.Max(0, (int)entry["spts"]!);
                if (entry["tech_rank"] != null) v.TechRank = Math.Max(1, (int)entry["tech_rank"]!);
                if (entry["max_hp"] != null) v.MaxHp = Math.Max(1, (int)entry["max_hp"]!);
                if (entry["max_ep"] != null) v.MaxEp = Math.Max(0, (int)entry["max_ep"]!);
                if (entry["atk"] != null) v.Attack = Math.Max(1, (int)entry["atk"]!);
                if (entry["def"] != null) v.Defense = Math.Max(0, (int)entry["def"]!);
                if (entry["eatk"] != null) v.EtherAttack = Math.Max(0, (int)entry["eatk"]!);
                if (entry["edef"] != null) v.EtherDefense = Math.Max(0, (int)entry["edef"]!);
                if (entry["dex"] != null) v.Dexterity = Math.Max(0, (int)entry["dex"]!);
                if (entry["eva"] != null) v.Evasion = Math.Max(0, (int)entry["eva"]!);
                if (entry["growth"] is JsonArray savedGrowth)
                    for (int stat = 0; stat < Math.Min(8, savedGrowth.Count); stat++) v.Growth[stat] = (int)savedGrowth[stat]!;
                if (entry["ethers"] is JsonArray learnt)
                {
                    v.Ethers.Clear();
                    foreach (var ether in learnt) v.Ethers.Add((int)ether!);
                }
                if (entry["battle_ethers"] is JsonArray battleEthers)
                {
                    v.BattleEthers.Clear();
                    foreach (var ether in battleEthers) v.BattleEthers.Add((int)ether!);
                }
                else if (v.BattleEthers.Count == 0 && v.Ethers.Count > 0)
                {
                    v.BattleEthers.AddRange(v.Ethers);
                }
                if (entry["specials"] is JsonArray savedSpecials)
                    for (int slot = 0; slot < Math.Min(v.Specials.Length, savedSpecials.Count); slot++) v.Specials[slot] = (int)savedSpecials[slot]!;
                if (entry["tech_attacks"] is JsonArray savedTechs)
                {
                    v.TechAttacks.Clear();
                    foreach (var saved in savedTechs)
                        if (saved is JsonArray { Count: >= 5 } fields)
                            v.TechAttacks[(int)fields[0]!] = new TechAttack
                            {
                                Level = (int)fields[1]!, Speed = (int)fields[2]!, Wait = (int)fields[3]!, Limit = (int)fields[4]!,
                                Used = fields.Count > 5 ? (int)fields[5]! : 0, Defeated = fields.Count > 6 ? (int)fields[6]! : 0,
                            };
                }
                if (entry["weapon"] != null) v.Weapon = (string)entry["weapon"]!;
                if (entry["weapon_bonus"] != null) v.WeaponBonus = (int)entry["weapon_bonus"]!;
                if (entry["armor"] != null) v.Armor = (string)entry["armor"]!;
                if (entry["armor_bonus"] != null) v.ArmorBonus = (int)entry["armor_bonus"]!;
                if (entry["weapon_id"] != null) v.WeaponId = (int)entry["weapon_id"]!;
                if (entry["armor_id"] != null) v.ArmorId = (int)entry["armor_id"]!;
                if (entry["accessories"] is JsonArray accArr)
                    for (int i = 0; i < Math.Min(v.Accessories.Length, accArr.Count); i++) v.Accessories[i] = (int)accArr[i]!;
                if (entry["equipped_skills"] is JsonArray skArr)
                    for (int i = 0; i < Math.Min(v.EquippedSkills.Length, skArr.Count); i++) v.EquippedSkills[i] = (int)skArr[i]!;
                if (entry["extracted_skills"] is JsonArray exArr)
                {
                    v.ExtractedSkills.Clear();
                    foreach (var s in exArr) v.ExtractedSkills.Add((int)s!);
                }
                if (entry["agws_id"] != null) v.AgwsId = (int)entry["agws_id"]!;
                v.Hp = Math.Clamp((int)entry["hp"]!, 0, v.MaxHp);
                v.Ep = Math.Clamp((int)entry["ep"]!, 0, v.MaxEp);
            }
        if (document["evs_return"] is JsonObject evsObj)
            EvsReturn = new ReturnPoint((int)evsObj["place"]!, (float)evsObj["x"]!, (float)evsObj["y"]!, (float)evsObj["z"]!, (float)evsObj["yaw"]!);
        return new SavePoint((int)document["place"]!, (int)document["entrance"]!);
    }

    /// <summary>
    /// The runtime's own word of flags: the bits the scripts enable and disable as the game goes on.
    /// </summary>
    public int Mask => _mask;

    /// <summary>Enables the bits a script names, as the retail's own setter does.</summary>
    /// <param name="bits">The bits the script enables.</param>
    public void Enable(int bits) => _mask |= bits;

    /// <summary>Disables the bits a script names, as the retail's own setter does.</summary>
    /// <param name="bits">The bits the script disables.</param>
    public void Disable(int bits) => _mask &= ~bits;

    /// <summary>
    /// The value of the register a script names: the game keeps thirty-two of them and numbers them from zero.
    /// </summary>
    /// <param name="number">The number the script names the register with.</param>
    public int Register(int number) => _registers[number & (RegisterCount - 1)];

    /// <summary>Sets the register a script names.</summary>
    /// <param name="number">The number the script names the register with.</param>
    /// <param name="value">The value the register is given.</param>
    public void SetRegister(int number, int value) => _registers[number & (RegisterCount - 1)] = value;

    /// <summary>
    /// The map the game is on, by the number the retail names it with. The retail changes the map when a script sets
    /// the location; the map itself is the one the place shows.
    /// </summary>
    public int Location => _location;

    /// <summary>Sets the map the game is on, by the number the retail names it with.</summary>
    /// <param name="number">The number the retail names the map with.</param>
    public void SetLocation(int number) => _location = number;

    /// <summary>
    /// How far the story has come (MenuScenarioNoGet): the highest flag set among 500, 400 and 399, 399 down to 300,
    /// 197 down to 100 and 56 down to 1, each run's first looked at first, its number; 0 when none is.
    /// </summary>
    public int ScenarioNumber()
    {
        foreach (var (top, low) in new[] { (500, 500), (400, 399), (399, 300), (197, 100), (56, 1) })
            for (int number = top; number >= low; number--)
                if (Flag(number, 1) != 0) return number;
        return 0;
    }

    /// <summary>
    /// The value of the flag a script names: the bits at that number, as many as it asks for.
    /// </summary>
    /// <param name="number">The number the script names the flag with: the bit the flag has.</param>
    /// <param name="width">How many bits the flag holds; the scripts ask for one.</param>
    public int Flag(int number, int width)
    {
        if (number < 0 || width < 1) return 0;
        int value = 0;
        for (int bit = 0; bit < width && bit < 32; bit++)
        {
            int at = number + bit;
            if (at < 0 || at >> 3 >= _flags.Length) break;
            if ((_flags[at >> 3] & (1 << (at & 7))) == 0) continue;
            value |= 1 << bit;
        }
        return value;
    }

    /// <summary>
    /// Sets the flag a script names: the bits at that number, as many as it asks for.
    /// </summary>
    /// <param name="number">The number the script names the flag with: the bit the flag has.</param>
    /// <param name="width">How many bits the flag holds; the scripts ask for one.</param>
    /// <param name="value">The value the flag is given.</param>
    public void SetFlag(int number, int width, int value)
    {
        if (number < 0 || width < 1) return;
        for (int bit = 0; bit < width && bit < 32; bit++)
        {
            int at = number + bit;
            if (at < 0 || at >> 3 >= _flags.Length) break;
            byte mask = (byte)(1 << (at & 7));
            if ((value & (1 << bit)) == 0) _flags[at >> 3] &= (byte)~mask;
            else _flags[at >> 3] |= mask;
        }
    }

    /// <summary>Whether item box <paramref name="serial"/> has been opened (xglFlagsGet1(0x79ec7 + serial)).</summary>
    public bool ItemBoxOpened(int serial) => serial >= 0 && serial < ItemBoxCount && (_itemBoxes[serial >> 3] & (1 << (serial & 7))) != 0;

    /// <summary>Marks item box <paramref name="serial"/> opened, as taskItemGet does when it gives what the box holds.</summary>
    public void OpenItemBox(int serial)
    {
        if (serial >= 0 && serial < ItemBoxCount) _itemBoxes[serial >> 3] |= (byte)(1 << (serial & 7));
    }

    /// <summary>
    /// The party's field a script names.
    /// </summary>
    /// <param name="number">The number the script names the field with: its width, the part of the party and its place.</param>
    public int PartyData(int number)
    {
        int at = Address(number);
        return Read(at, ReadSize(Width(number)));
    }

    /// <summary>
    /// Sets the party's field a script names.
    /// </summary>
    /// <param name="number">The number the script names the field with: its width, the part of the party and its place.</param>
    /// <param name="value">The value the field is given.</param>
    public void SetPartyData(int number, int value)
    {
        int at = Address(number);
        int size = WriteSize(Width(number));
        // The retail writes a doubleword at its widest field; the value it is given is a sign-extended one.
        long wide = value;
        for (int index = 0; index < size; index++)
        {
            if (at + index >= _party.Length) break;
            _party[at + index] = (byte)(wide >> (index * 8));
        }
    }

    /// <summary>
    /// The items the party holds, and how many of each, by the retail's kind of item (its dataBox lists: 0 the items,
    /// 1 the weapons, 2 the armour, 3 the accessories, 10 the event items) and the item's number within its kind.
    /// </summary>
    private readonly List<(int Kind, int Item, int Count)> _items = new();

    /// <summary>The retail's kind of the ordinary items (dataItmBox), which the menus and the shop deal in.</summary>
    public const int ItemKind = 0;

    /// <summary>The retail's kind of the event items (dataEvtBox), such as the Mission Key.</summary>
    public const int EventItemKind = 10;

    /// <summary>The most of one item the party holds (dataBoxInc's 99).</summary>
    private const int MostHeld = 99;

    /// <summary>Gives the party <paramref name="count"/> of an item, up to the 99 the retail holds at most.</summary>
    /// <param name="item">The item's number within its kind.</param>
    /// <param name="count">How many of it the party is given.</param>
    /// <param name="kind">The item's kind.</param>
    public bool AddItem(int item, int count, int kind = ItemKind)
    {
        if (count <= 0) return false;
        for (int index = 0; index < _items.Count; index++)
            if (_items[index].Kind == kind && _items[index].Item == item)
            {
                if (_items[index].Count >= MostHeld) return false;
                _items[index] = (kind, item, Math.Min(MostHeld, _items[index].Count + count));
                return true;
            }
        _items.Add((kind, item, Math.Min(MostHeld, count)));
        return true;
    }

    /// <summary>Takes <paramref name="count"/> of an item away from the party, if it holds that many.</summary>
    /// <param name="item">The item's number within its kind.</param>
    /// <param name="count">How many of it the party is to lose.</param>
    /// <param name="kind">The item's kind.</param>
    public bool RemoveItem(int item, int count, int kind = ItemKind)
    {
        for (int index = 0; index < _items.Count; index++)
            if (_items[index].Kind == kind && _items[index].Item == item)
            {
                if (_items[index].Count < count) return false;
                _items[index] = (kind, item, _items[index].Count - count);
                if (_items[index].Count == 0) _items.RemoveAt(index);
                return true;
            }
        return false;
    }

    /// <summary>How many of an item the party holds (dataBoxChk).</summary>
    /// <param name="item">The item's number within its kind.</param>
    /// <param name="kind">The item's kind.</param>
    public int ItemCount(int item, int kind = ItemKind)
    {
        foreach (var (held, number, count) in _items) if (held == kind && number == item) return count;
        return 0;
    }

    /// <summary>All held items across every kind (0=Item, 1=Weapon, 2=Bullet, 3=Armor/Accessory, 10=Event).</summary>
    public IReadOnlyList<(int Kind, int Item, int Count)> Inventory => _items;

    /// <summary>Whether the party holds at least <paramref name="count"/> of an item.</summary>
    public bool HasItem(int item, int count, int kind = ItemKind) => ItemCount(item, kind) >= count;

    /// <summary>
    /// Binds the natives the scripts call to read and write the flags and the party. A native the caller has already
    /// bound is left as it is.
    /// </summary>
    /// <param name="natives">The natives of the script that is running, by their signature.</param>
    public void Bind(IDictionary<string, Action<SceneScript, NativeCall>?> natives)
    {
        void Bind(string signature, Action<SceneScript, NativeCall> native)
        {
            if (!natives.ContainsKey(signature)) natives[signature] = native;
        }

        // The flags the scripts set and read.
        Bind("xeno/util/Runtime.getFlags(II)I", (_, call) => call.Int = Flag(call.Ints[0], call.Ints[1]));
        Bind("xeno/util/Runtime.setFlags(III)V", (_, call) => SetFlag(call.Ints[0], call.Ints[1], call.Ints[2]));
        // The registers the game keeps: the scripts write them and read them back. The retail keeps thirty-two of them
        // in a word of its own; no script on the disc reads one back, and no code of the engine reads them, so what the
        // scripts write has no effect on the game.
        Bind("xeno/util/Runtime.setRegister(II)V", (_, call) => SetRegister(call.Ints[0], call.Ints[1]));
        Bind("xeno/util/Runtime.getRegister(I)I", (_, call) => call.Int = Register(call.Ints[0]));
        // The map the game is on. The retail changes the map when a script sets the location; the game keeps the
        // number of the map it is on, and the place that runs shows the map it names.
        Bind("xeno/util/Runtime.setLocation(III)V", (_, call) => SetLocation(call.Ints[0]));
        Bind("xeno/util/Runtime.getLocation()I", (_, call) => call.Int = Location);
        // The runtime's own word of flags: the bits the scripts enable and disable as the game goes on.
        Bind("xeno/util/Runtime.enable(I)V", (_, call) => Enable(call.Ints[0]));
        Bind("xeno/util/Runtime.disable(I)V", (_, call) => Disable(call.Ints[0]));
        // The retail's capture of the scene's picture ends with a native of its own; the game keeps no capture yet, so
        // the call ends nothing.
        Bind("xeno/util/Runtime.CaptureEnd()V", static (_, _) => { });
        // The party's fields the scripts name.
        Bind("xeno/util/Runtime.getPartyData(I)I", (_, call) => call.Int = PartyData(call.Ints[0]));
        Bind("xeno/util/Runtime.setPartyData(II)V", (_, call) => SetPartyData(call.Ints[0], call.Ints[1]));
        Bind("xeno/util/Runtime.getLeader()I", (_, call) => call.Int = Leader);
        // The characters the party has made its friend, let go of, locked and taken the weapon of.
        Bind("xeno/util/Runtime.setFriend(I)V", (_, call) => SetFriend(call.Ints[0], true));
        Bind("xeno/util/Runtime.resetFriend(I)V", (_, call) => SetFriend(call.Ints[0], false));
        Bind("xeno/util/Runtime.checkFriend(I)I", (_, call) => call.Int = IsFriend(call.Ints[0]) ? 1 : 0);
        Bind("xeno/util/Runtime.setOutFriend(I)V", (_, call) => SetOutFriend(call.Ints[0], true));
        Bind("xeno/util/Runtime.resetOutFriend(I)V", (_, call) => SetOutFriend(call.Ints[0], false));
        Bind("xeno/util/Runtime.checkOutFriend(I)I", (_, call) => call.Int = IsOutFriend(call.Ints[0]) ? 1 : 0);
        Bind("xeno/util/Runtime.setLockParty(I)V", (_, call) => SetLocked(call.Ints[0], true));
        Bind("xeno/util/Runtime.resetLockParty(I)V", (_, call) => SetLocked(call.Ints[0], false));
        Bind("xeno/util/Runtime.checkLockParty(I)I", (_, call) => call.Int = IsLocked(call.Ints[0]) ? 1 : 0);
        Bind("xeno/util/Runtime.setTakeAgws(I)V", (_, call) => SetTakeAgws(call.Ints[0], true));
        Bind("xeno/util/Runtime.resetTakeAgws(I)V", (_, call) => SetTakeAgws(call.Ints[0], false));
        Bind("xeno/util/Runtime.checkTakeAgws(I)I", (_, call) => call.Int = HasTakeAgws(call.Ints[0]) ? 1 : 0);
    }

    /// <summary>Whether the party has the character as a friend.</summary>
    /// <param name="character">The character the scripts name.</param>
    public bool IsFriend(int character) => Bit(Friend, PartyBit(character, 1, FriendCount));

    /// <summary>Makes the character the party's friend, or lets it go.</summary>
    /// <param name="character">The character the scripts name.</param>
    /// <param name="friend">Whether the character is the player's friend.</param>
    public void SetFriend(int character, bool friend) => SetBit(FriendAt, PartyBit(character, 1, FriendCount), friend);

    /// <summary>Whether the character has left the party.</summary>
    /// <param name="character">The character the scripts name.</param>
    public bool IsOutFriend(int character) => Bit(OutFriend, PartyBit(character, 1, LockedCount));

    /// <summary>Sends the character out of the party, or takes it back.</summary>
    /// <param name="character">The character the scripts name.</param>
    /// <param name="outFriend">Whether the character has left the party.</param>
    public void SetOutFriend(int character, bool outFriend) => SetBit(OutFriendAt, PartyBit(character, 1, LockedCount), outFriend);

    /// <summary>Whether the party has locked the character.</summary>
    /// <param name="character">The character the scripts name.</param>
    public bool IsLocked(int character) => Bit(Locked, PartyBit(character, 1, LockedCount));

    /// <summary>Locks the character in the party, or lets it go.</summary>
    /// <param name="character">The character the scripts name.</param>
    /// <param name="locked">Whether the party has locked the character.</param>
    public void SetLocked(int character, bool locked) => SetBit(LockedAt, PartyBit(character, 1, LockedCount), locked);

    /// <summary>Whether the party has taken the character's weapon.</summary>
    /// <param name="character">The character the scripts name.</param>
    public bool HasTakeAgws(int character) => Bit(TakeAgws, PartyBit(character, TakeAgwsFirst, TakeAgwsCount, skipFour: false));

    /// <summary>Takes the character's weapon, or gives it back.</summary>
    /// <param name="character">The character the scripts name.</param>
    /// <param name="taken">Whether the party has taken the weapon.</param>
    public void SetTakeAgws(int character, bool taken) => SetBit(TakeAgwsAt, PartyBit(character, TakeAgwsFirst, TakeAgwsCount, skipFour: false), taken);

    /// <summary>
    /// The bit a character holds in one of the party's words, or -1 when the word has none for it (PartyFriendOn and
    /// its kin): its bit number (cid2bic) less the word's first, within the word's count, the friend, out and locked
    /// words skipping bit number 4.
    /// </summary>
    private static int PartyBit(int character, int first, int count, bool skipFour = true)
    {
        int number = Array.IndexOf(CharacterBits, character) + 1;
        int bit = number - first;
        return number == 0 || bit < 0 || bit >= count || skipFour && number == 4 ? -1 : bit;
    }

    /// <summary>Whether one of the party's words holds a bit (PartyFriendCheck and its kin: none when there is no bit).</summary>
    private static bool Bit(int word, int bit) => bit >= 0 && (word >> bit & 1) != 0;

    /// <summary>Sets or clears a bit in one of the party's words; nothing when there is none.</summary>
    private void SetBit(int at, int bit, bool on)
    {
        if (bit < 0) return;
        SetHalfword(at, on ? Halfword(at) | 1 << bit : Halfword(at) & ~(1 << bit));
    }

    /// <summary>The place a party data number names: the part of the party it is in, and its place in that part.</summary>
    private static int Address(int number)
    {
        int section = (number >> 16) & 0xff;
        int offset = number & 0xffff;
        int start = section switch
        {
            0 => Own,
            1 => MembersAt,
            2 => Table,
            3 => Second,
            _ => MembersAt,
        };
        return start + offset;
    }

    /// <summary>The width of the field a script names: the retail reads a byte for the first width, a halfword for
    /// the second and a word for the rest.</summary>
    private static int Width(int number) => (number >> 24) & 0xff;

    /// <summary>How many bytes the retail reads a field of that width with.</summary>
    private static int ReadSize(int width) => width switch { 0 => 1, 1 => 2, 2 => 4, 3 => 4, _ => 1 };

    /// <summary>How many bytes the retail writes a field of that width with.</summary>
    private static int WriteSize(int width) => width switch { 0 => 1, 1 => 2, 2 => 4, 3 => 8, _ => 1 };

    /// <summary>The value of a field of the party, of the given size.</summary>
    private int Read(int at, int size)
    {
        int value = 0;
        for (int index = 0; index < size && at + index < _party.Length; index++)
            value |= _party[at + index] << (index * 8);
        return value;
    }

    /// <summary>The byte at a place in the party.</summary>
    private int Byte(int at) => at < 0 || at >= _party.Length ? 0 : _party[at];

    /// <summary>Sets the byte at a place in the party.</summary>
    private void SetByte(int at, int value)
    {
        if (at < 0 || at >= _party.Length) return;
        _party[at] = (byte)value;
    }

    /// <summary>The halfword at a place in the party.</summary>
    private int Halfword(int at) => Read(at, 2);

    /// <summary>Sets the halfword at a place in the party.</summary>
    private void SetHalfword(int at, int value)
    {
        SetByte(at, value);
        SetByte(at + 1, value >> 8);
    }
}
