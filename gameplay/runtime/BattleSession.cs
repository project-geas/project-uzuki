// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using Wol.Engine.Imaging;
using Wol.Engine.UI;
using Wol.Engine.World;

namespace Wol.Games.Saga.Runtime;

/// <summary>
/// Godot-free turn-based battle session driving <see cref="IUIOverlay"/> for field encounters and forced
/// <c>JumpBattle</c> story fights (<c>ST9001..ST9026</c>).
/// </summary>
public sealed class BattleSession
{
    private static readonly Rgba32 Backdrop = new(8, 13, 28, 107);

    private readonly IUIOverlay? _overlay;
    private readonly List<BattleCombatant> _party = new();
    private readonly List<BattleCombatant> _enemies = new();
    /// <summary>The battle places (posTbl): each place's distance toward the enemies and its depth across.</summary>
    private (float X, float Z)[]? _places;
    /// <summary>The battle line each place stands on (posTbl's halfword 16), which calcBackLineChk compares.</summary>
    private readonly int[]? _placeLines;
    /// <summary>The battle's statuses: how many turns each lasts and what the panels call it.</summary>
    private readonly RetailCatalog.StatusTable? _statusTable;
    /// <summary>
    /// The status the last strike sets on its target and the one it cures (calcStatAtk's and calcStatClr's result 0x0c to
    /// 0x18), each a group and its bits; group 8 is none, or for a cure with bits, every one of the first four groups.
    /// </summary>
    private (int Group, int Bits) _inflicted = (8, 0), _cured = (8, 0);
    /// <summary>The unit command of the turn being taken (unitCmdSet's 1 attack, 2 ether, 3 item, 4 guard), which stat1Proc weighs.</summary>
    private int _command;
    private BattleTrigger _encounter;
    private GameState? _state;
    private int _placeId;
    /// <summary>The battle's action stock (actStockMake): the turns to take, in order, and how many are taken.</summary>
    private readonly List<BattleCombatant> _stock = new();
    private int _stockAt;
    private int _targetIndex;
    /// <summary>
    /// The event slot (menuTimeGet): 1 raises the critical chance, 2 is the boost slot, 3 multiplies the points of a
    /// kill. menuStatDispCreate leaves it at no slot; each action moves it on (menuTimeNext), 0 to 3 and round again,
    /// and draws the points multiplier anew (menuTimeSet: ×2 when rnd(100) falls under 61, ×4 under 96, else ×10).
    /// </summary>
    private int _eventSlot = -1, _pointsTimes = 2;

    /// <summary>
    /// What the fallen enemies are worth so far (monsGainSet, 0xa57b90): each kill adds its unit's experience and money,
    /// and its T, E and S points, which the points slot multiplies.
    /// </summary>
    private RetailUnitTable.Gain _gained;

    /// <summary>The items the fallen enemies have left, each a kind and a number within it, in the order they fell.</summary>
    private readonly List<(int Kind, int Item)> _spoils = new();
    private readonly HashSet<BattleCombatant> _counted = new();

    /// <summary>What each party member took from the last battle won, in party order (calcResult), for the result screen.</summary>
    public IReadOnlyList<(int Character, RetailUnitTable.Gain Gain, int Levels)> Rewards => _rewards;
    private readonly List<(int Character, RetailUnitTable.Gain Gain, int Levels)> _rewards = new();

    /// <summary>The money the last battle won brought (calcResult's money).</summary>
    public int RewardMoney { get; private set; }

    /// <summary>
    /// The result screen (SeisanMain) a won battle opens once its last action has played: 1 is the party's page, 2 the
    /// items' page, 0 none. The battle stays busy while it shows, so the field waits for it.
    /// </summary>
    public int ResultPage => _resultPage;

    /// <summary>Whether the won battle's party is taking its victory pose, before the result screen.</summary>
    public bool Victorious => _victory && _resultPage == 0;
    private int _resultPage, _resultFrames, _battleFrames, _clearFrames;

    /// <summary>The result frame the second page was turned to, from which its windows slide in.</summary>
    private int _secondPageFrom;
    private bool _resultPending, _victory;
    private readonly Dictionary<int, int> _lastMenuRow = new();
    private int _cameraTableIndex;
    private readonly Dictionary<BattleCombatant, float> _deadFadeRates = new(ReferenceEqualityComparer.Instance);
    public int CameraTableIndex => _cameraTableIndex;
    public float DeadFadeRate(BattleCombatant unit) => _deadFadeRates.TryGetValue(unit, out float rate) ? rate : 0f;

    /// <summary>A member's line on the result screen: what it stands at after the battle and what it took.</summary>
    private readonly record struct ResultRow(int Character, int Level, int Hp, int MaxHp, int Ep, int MaxEp, int Next, int Experience, int Tech, int Ether, int Skill, RetailUnitTable.Gain Gain);
    private readonly List<ResultRow> _resultRows = new();
    /// <summary>The menus' background behind the result screen, while it shows.</summary>
    private RetailMenuBackdrop? _resultBackdrop;

    /// <summary>The event slot drum's turn (0xa5a2ec), which menuATBObj moves toward the slot's quarter turn.</summary>
    private float _drumAngle = 3 * MathF.PI / 2;

    /// <summary>
    /// The event slot the drum turns to: the slot moves on when a member's command is chosen, but the drum turns to it
    /// when the next turn's camera starts, as the longplay's does at 927 s.
    /// </summary>
    private int _slotShown = -1;

    /// <summary>
    /// The coming turns the attack order shows: the stock as it stood when the shown turn's camera began. A turn's
    /// commands are settled before they have played, so the stock may already have moved on; the longplay's shows
    /// Shion alone through her combo, the last of its stock, while the next is made.
    /// </summary>
    private List<BattleCombatant>? _orderShown;
    private bool _active;
    private string _header = "";
    private string _log = "";

    private readonly RetailCatalog? _catalog;

    /// <summary>
    /// The battle's dice: the think programs' RRRND, which also chooses the cameras' close shots, and the rolls of
    /// damage, critical strikes and waiting.
    /// </summary>
    public Random Dice { get; set; } = Random.Shared;

    public BattleSession(IUIOverlay? overlay = null, RetailCatalog? catalog = null)
    {
        _catalog = catalog;
        _places = catalog?.BattlePlaces();
        _placeLines = catalog?.BattlePlaceLines();
        _statusTable = catalog?.Statuses();
        _overlay = overlay;
        if (_overlay != null) _overlay.ActionPressed += OnAction;
    }

    public bool Active => _active;

    /// <summary>
    /// A running think program of the battle (ThinkTranslation): its image, whose head is a data area the program
    /// reads and writes, its context's registers, and its flows. An operand is read as the overlay's cmdNum reads it: a
    /// number, a register, or (bit 14) the image's halfword a register points at; values are 15-bit.
    /// </summary>
    private sealed class ThinkContext
    {
        private readonly byte[] _image;
        private readonly short[] _registers = new short[64];
        private readonly Stack<int> _stack = new();
        public SceneScript Script { get; }

        public ThinkContext(byte[] image, string flows, Dictionary<string, Action<SceneScript, NativeCall>?> natives, BattleSession battle)
        {
            _image = image;
            natives[Installation.ThinkTranslation.ValueCall] = (_, call) => call.Int = Value(call.Ints[0]);
            natives["think/RSET(II)V"] = (_, call) => Set(call.Ints[0], Value(call.Ints[1]));
            natives["think/RINC(I)V"] = (_, call) => Set(call.Ints[0], Value(call.Ints[0]) + 1);
            natives["think/RDEC(I)V"] = (_, call) => Set(call.Ints[0], Value(call.Ints[0]) - 1);
            natives["think/RADD(II)V"] = (_, call) => Set(call.Ints[0], Value(call.Ints[0]) + Value(call.Ints[1]));
            natives["think/RSUB(II)V"] = (_, call) => Set(call.Ints[0], Value(call.Ints[0]) - Value(call.Ints[1]));
            natives["think/RMUL(II)V"] = (_, call) => Set(call.Ints[0], Value(call.Ints[0]) * Value(call.Ints[1]));
            natives["think/RDIV(II)V"] = (_, call) => { int b = Value(call.Ints[1]); if (b != 0) Set(call.Ints[0], Value(call.Ints[0]) / b); };
            natives["think/RMOD(II)V"] = (_, call) => { int b = Value(call.Ints[1]); if (b != 0) Set(call.Ints[0], Value(call.Ints[0]) % b); };
            natives["think/R_AND(II)V"] = (_, call) => Set(call.Ints[0], Value(call.Ints[0]) & Value(call.Ints[1]));
            natives["think/R_OR(II)V"] = (_, call) => Set(call.Ints[0], Value(call.Ints[0]) | Value(call.Ints[1]));
            natives["think/R_XOR(II)V"] = (_, call) => Set(call.Ints[0], Value(call.Ints[0]) ^ Value(call.Ints[1]));
            natives["think/R_NOT(I)V"] = (_, call) => Set(call.Ints[0], ~Value(call.Ints[0]));
            natives["think/R_NEG(I)V"] = (_, call) => Set(call.Ints[0], -Value(call.Ints[0]));
            // RRRND rolls from zero to its bound inclusive (the overlay's rnd: xglSRand() % (bound + 1)), so a program
            // that counts down its table before rolling can pick its last entry.
            natives["think/RRRND(II)V"] = (_, call) => Set(call.Ints[0], battle.Dice.Next(Math.Max(0, Value(call.Ints[1])) + 1));
            // HP_PER_GET (cmdHpPerGet): a unit's HP as a share of its most, in hundredths (calcUP's 0x34 × 100 / 0x0).
            // The menu's camera (event 0x12) turns to a member's pinch close-up under 20.
            natives["think/HP_PER_GET(II)V"] = (_, call) =>
                Set(call.Ints[0], battle.UnitOf(Value(call.Ints[1])) is { MaxHp: > 0 } unit ? unit.Hp * 100 / unit.MaxHp : 0);
            // The commands every context shares (thinkExecSub's one table): the units' parameters and statuses.
            natives["think/UNITPARA_GET(III)V"] = (_, call) => Set(call.Ints[0], battle.UnitParameter(Value(call.Ints[2]), call.Ints[1]));
            // PARTYSIZE_GET (cmdPartySizeGet): the largest size class (unit parameter 13) among one side's units,
            // the side as unitTblGet numbers it: 0 the party's three places, 1 the enemies' five, 2 all eight.
            natives["think/PARTYSIZE_GET(II)V"] = (_, call) =>
            {
                int side = Value(call.Ints[1]), largest = 0;
                for (int number = side == 1 ? 3 : 0; number < (side == 0 ? 3 : 8); number++)
                    if (battle.UnitOf(number) != null) largest = Math.Max(largest, battle.UnitParameter(number, 13));
                Set(call.Ints[0], largest);
            };
            // STAT_GET, STAT_SET and STAT_RESET (cmdStatGet, cmdStatSet, cmdStatReset): a group's statuses of a unit
            // among a mask (calcStatGet) into a register, giving it a group's bits as timed statuses (calcStatSet,
            // the register taking whether they took), and taking them away (calcStatReset).
            // STATCHK (cmdStatChk): whether a unit's flag word holds any of a mask's bits: 0x80 fallen, 0x400 boosted,
            // 0x10 waiting in the stock. The enemies' code asks only after 0x400.
            natives["think/STATCHK(III)V"] = (_, call) =>
            {
                int mask = Value(call.Ints[1]);
                int flags = battle.UnitOf(Value(call.Ints[2])) is { } unit
                    ? (unit.Alive ? 0 : 0x80) | (unit.Boosted ? 0x400 : 0) | (unit.Stocked ? 0x10 : 0) : 0;
                Set(call.Ints[0], (flags & mask) != 0 ? 1 : 0);
            };
            natives["think/STAT_GET(IIII)V"] = (_, call) =>
            {
                int group = Value(call.Ints[1]), mask = Value(call.Ints[2]);
                Set(call.Ints[0], battle.UnitOf(Value(call.Ints[3])) is { } unit && group is >= 0 and < 8
                    ? (unit.Statuses[group] | unit.LastingStatuses[group]) & mask & 0xffff : 0);
            };
            natives["think/STAT_SET(IIII)V"] = (_, call) =>
            {
                int group = Value(call.Ints[1]), bits = Value(call.Ints[2]);
                Set(call.Ints[0], battle.UnitOf(Value(call.Ints[3])) is { } unit && group is >= 0 and < 9 && battle.SetStatus(unit, group, bits) ? 1 : 0);
            };
            natives["think/STAT_RESET(III)V"] = (_, call) =>
            {
                int group = Value(call.Ints[0]), bits = Value(call.Ints[1]);
                if (battle.UnitOf(Value(call.Ints[2])) is { } unit && group is >= 0 and < 9) ResetStatus(unit, group, bits);
            };
            // TBLGET and TBLSET (cmdTblget, cmdTblset): a register takes the image's halfword at a table's index, or puts
            // its value there; RPUSH and RPOP keep values on the context's stack of 32 (its 0xa4, count at 0xe4);
            // RPUT only prints a register for the developers.
            natives["think/TBLGET(III)V"] = (_, call) => Set(call.Ints[0], Half(Value(call.Ints[1]) + 2 * Value(call.Ints[2])));
            natives["think/TBLSET(III)V"] = (_, call) => PutHalf(Value(call.Ints[1]) + 2 * Value(call.Ints[2]), Value(call.Ints[0]));
            natives["think/RPUSH(I)V"] = (_, call) => { if (_stack.Count < 32) _stack.Push(Value(call.Ints[0])); };
            natives["think/RPOP(I)V"] = (_, call) => Set(call.Ints[0], _stack.Count > 0 ? _stack.Pop() : 0);
            natives["think/RPUT(I)V"] = null;
            // UNITPARA_SET writes what UNITPARA_GET reads; UNITTBL lists the standing units of a side (unitTblGet: 0 the
            // party's three places, 1 the enemies' five, 2 all eight) by number into a table, its count into a register.
            natives["think/UNITPARA_SET(III)V"] = (_, call) => battle.SetUnitParameter(Value(call.Ints[2]), call.Ints[1], Value(call.Ints[0]));
            natives["think/UNITTBL(III)V"] = (_, call) =>
            {
                int table = Value(call.Ints[1]), side = Value(call.Ints[2]), count = 0;
                for (int number = side == 1 ? 3 : 0; number < (side == 0 ? 3 : 8); number++)
                    if (battle.UnitOf(number) is { Alive: true }) PutHalf(table + 2 * count++, number);
                Set(call.Ints[0], count);
            };
            // TECPARA_GET (cmdTecparaSub's table at 0xa46550): a field of a technique's record, 0 its byte 0, 1 the
            // halfword at 2, 2 to 5 the bytes at 4, 5, 0xc and 0xd, 6 the halfword at 0xe, 7 and 8 the bytes at 0x10 and
            // 0x11, 9 the halfword at 0x12.
            natives["think/TECPARA_GET(III)V"] = (_, call) =>
            {
                (int offset, int size) = call.Ints[1] switch
                {
                    0 => (0, 1), 1 => (2, 2), 2 => (4, 1), 3 => (5, 1), 4 => (0xc, 1), 5 => (0xd, 1), 6 => (0xe, 2),
                    7 => (0x10, 1), 8 => (0x11, 1), 9 => (0x12, 2), _ => (-1, 0),
                };
                Set(call.Ints[0], offset >= 0 && battle._state?.Units is { } units ? units.TechniqueField(Value(call.Ints[2]), offset, size) : 0);
            };
            // EVENT_SLOT_GET (menuTimeGet): the slot the event wheel stands at.
            natives["think/EVENT_SLOT_GET(I)V"] = (_, call) => Set(call.Ints[0], battle._eventSlot);
            // BOOST (cmdCounterBoost): the unit r16 names boosts when it may (calcBoostChk, calcBoost).
            natives["think/BOOST()V"] = (_, _) =>
            {
                if (battle.UnitOf(Value(0x8010)) is { } unit && battle.CanBoost(unit)) battle.BoostUnit(unit);
            };
            // ATKTBL, ATKSET and THINKSET (cmdAtktbl, cmdAtkset, cmdThinkset) choose for the unit r16 names: ATKTBL lists
            // what it may use, ATKSET puts an entry's technique slot and target in r18 and r19, and THINKSET makes r17
            // to r19 its command (unitCmdListSet; a command of zero holds back).
            natives["think/ATKTBL(III)V"] = (_, call) =>
                Set(call.Ints[0], battle.UnitOf(Value(0x8010)) is { } unit ? battle.AttackTable(this, unit, Value(call.Ints[1]), Value(call.Ints[2])) : 0);
            natives["think/ATKSET(II)V"] = (_, call) =>
            {
                int table = Value(call.Ints[0]), pick = Value(call.Ints[1]);
                if (pick >= Half(table)) pick = 0;
                Set(0x8012, Half(table + 2 + 4 * pick));
                Set(0x8013, Half(table + 4 + 4 * pick));
            };
            natives["think/THINKSET()V"] = (_, _) =>
            {
                var decision = (Value(0x8011), Value(0x8012), Value(0x8013));
                // An enemy's own code chooses its turn; the set's (its damage code) puts a command in the enemy's list,
                // taken after the command being shown, whenever the code comes to it.
                if (!ReferenceEquals(this, battle._setProgram)) battle._decision = decision;
                else if (battle.UnitOf(Value(0x8010)) is { } unit && battle._enemies.Contains(unit)) battle._counterCommands.Add((unit, decision));
            };
            natives["think/THINKSET2()V"] = natives["think/THINKSET()V"];
            natives["think/CF_ENCOUNT_GET(I)V"] = (_, call) => Set(call.Ints[0], battle._encounter.Mode & 0xff);
            natives["think/CF_EVENT_GET(I)V"] = (_, call) => Set(call.Ints[0], battle._encounter.Mode);
            natives["think/MONSSETNO_GET(I)V"] = (_, call) => Set(call.Ints[0], battle._encounter.Group);
            natives["think/THINKNO_GET(I)V"] = (_, call) => Set(call.Ints[0], battle._encounter.Group);
            natives["think/LINECHK(II)V"] = (_, call) =>
            {
                // Front row places 1..3 => 0, back row places 4..6 => 1.
                var unit = battle.UnitOf(Value(call.Ints[1]));
                Set(call.Ints[0], unit != null && Math.Abs(unit.Place) > 3 ? 1 : 0);
            };
            natives["think/ATKTBL_SORT(II)V"] = (_, call) => battle.SortAttackTable(this, Value(call.Ints[0]), Value(call.Ints[1]), descending: true);
            natives["think/ATKTBL_SORT_REV(II)V"] = (_, call) => battle.SortAttackTable(this, Value(call.Ints[0]), Value(call.Ints[1]), descending: false);
            natives["think/ATKTBL_SEARCH(IIII)V"] = (_, call) =>
                Set(call.Ints[0], battle.SearchAttackTable(this, Value(call.Ints[1]), Value(call.Ints[2]), Value(call.Ints[3])));
            natives["think/THINK_CAM_EVENT(I)V"] = (_, call) =>
                battle.CameraEvent(Value(call.Ints[0]), battle.UnitOf(Value(0x8010)));
            natives["think/DEAD_TIME(II)V"] = (_, call) =>
            {
                // cmdDeadTime (OV01.OVL 0xa22590): sets unit actor +0xd0 fade rate = 1f / frames.
                if (battle.UnitOf(Value(call.Ints[0])) is { } unit)
                {
                    int frames = Value(call.Ints[1]);
                    battle._deadFadeRates[unit] = frames > 0 ? 1f / frames : 1f;
                }
            };
            natives["think/UNIT_CHANGE(II)V"] = (_, call) => battle.TransformUnit(Value(call.Ints[0]), Value(call.Ints[1]));
            natives["think/UNIT_CREATE(IIII)V"] = (_, call) => battle.CreateEnemyUnit(Value(call.Ints[0]), Value(call.Ints[1]), Value(call.Ints[2]));
            // VPAD_ENEBLE, VPAD_SET and VPAD_DISABLE (dataVPadModeSet, dataVPadSet): while on, the battle reads the virtual
            // pad instead of the player's (dataPadRead), which the program presses: each bit of its operand a button
            // (the table at 0xa3eda8), held for the frame it is set in (thinkProcessExec clears it before the programs run).
            natives["think/VPAD_ENEBLE()V"] = (_, _) => (battle.VirtualPad, battle._virtualPress) = (true, 0);
            natives["think/VPAD_DISABLE()V"] = (_, _) => (battle.VirtualPad, battle._virtualPress) = (false, 0);
            natives["think/VPAD_SET(I)V"] = (_, call) => battle._virtualPress = Value(call.Ints[0]) & 0x3fff;
            using var document = JsonDocument.Parse(flows);
            Script = new SceneScript(document.RootElement, natives);
        }

        public int Value(int raw)
        {
            if ((raw & 0x8000) == 0) return ((raw & 0x7fff) ^ 0x4000) - 0x4000;
            int register = _registers[(raw & 0x3fff) % _registers.Length];
            if ((raw & 0x4000) == 0) return register;
            int at = register & ~1;
            if (at < 0 || at + 2 > _image.Length) return 0;
            int word = BitConverter.ToInt16(_image, at) & 0x7fff;
            return (word ^ 0x4000) - 0x4000;
        }

        /// <summary>The image's halfword at byte <paramref name="at"/>, where the program keeps its tables.</summary>
        public int Half(int at) => at >= 0 && at + 2 <= _image.Length ? BitConverter.ToInt16(_image, at) : 0;

        public void PutHalf(int at, int value)
        {
            if (at >= 0 && at + 2 <= _image.Length) BitConverter.TryWriteBytes(_image.AsSpan(at), (short)value);
        }

        public void Set(int raw, int value)
        {
            int index = (raw & 0x3fff) % _registers.Length;
            if ((raw & 0x4000) != 0)
            {
                int at = _registers[index] & ~1;
                if (at >= 0 && at + 2 <= _image.Length) BitConverter.TryWriteBytes(_image.AsSpan(at), (short)(value & 0x7fff));
                return;
            }
            _registers[index] = (short)(((value & 0x7fff) ^ 0x4000) - 0x4000);
        }
    }

    /// <summary>
    /// The light the battle's units stand in and the colour of its map. The battle starts from the studio's defaults
    /// (entryPhase00: xglLightSetDefault, its ambient raised to half, parallel lights 0.8, 0.5 and dark), and its map's
    /// camera program then sets its own as it starts (camInitExec runs the code its head's second halfword names):
    /// LIGHT_AMB the ambient, LIGHT_COL and LIGHT_DIR a parallel light's colour and way (xglLightDirection, normalised),
    /// MAP_MULSET the map's colour (mapMulSet), all in hundredths. Battle map 3 (the Drone G1 arena) lights its units
    /// a dark violet (ambient 0.19, 0.15, 0.32), as the longplay shows its drones and KOS-MOS (1922–1946 s).
    /// </summary>
    /// <param name="Ambient">The ambient light.</param>
    /// <param name="Colours">The three parallel lights' colours.</param>
    /// <param name="Directions">The three parallel lights' ways, in the retail's battle space (x toward the enemies' side mirrored).</param>
    /// <param name="MapColour">The colour that multiplies the map's.</param>
    public sealed record BattleLight(Vector3 Ambient, Vector3[] Colours, Vector3[] Directions, Vector3 MapColour)
    {
        /// <summary>The studio's defaults, as entryPhase00 leaves them before the map's program runs.</summary>
        public static BattleLight Default => new(new Vector3(0.5f), new[] { new Vector3(0.8f), new Vector3(0.5f), Vector3.Zero },
            new[] { new Vector3(0.494f, 0.249f, 0.833f), new Vector3(0.676f, 0.708f, -0.207f), Vector3.UnitZ }, Vector3.One);
    }

    /// <summary>The battle's light, as its map's camera program has set it.</summary>
    public BattleLight Light { get; private set; } = BattleLight.Default;

    /// <summary>
    /// The battle's camera, as the battle map's camera program sets it: the point it looks at and the point it looks from,
    /// in the battle's own space (x toward the enemies, y up, in field units), each moving toward a destination over a
    /// number of frames.
    /// </summary>
    private ThinkContext? _camera;
    /// <summary>Which point CAM_SET_POS sets: 1 the target, 0 the eye, −2 the target's destination, −1 the eye's.</summary>
    private int _cameraMode;
    private Vector3 _target, _eye, _targetFrom, _eyeFrom;
    /// <summary>
    /// Where each camera point stands and where it is moving to, as the program placed them: worked out afresh every
    /// frame (MCamExec_SetParams_Base), so a point placed on a unit follows it as its motion carries it.
    /// </summary>
    private CameraPoint _targetPoint, _eyePoint, _targetTo, _eyeTo;
    private int _targetFrames, _targetElapsed, _eyeFrames, _eyeElapsed;
    /// <summary>
    /// How each point's move goes (CAM_MOVE's first two operands, MCamMove_Coord's path and curve): the point the move
    /// swings round, or null for a straight line, and the curve its share of the way follows.
    /// </summary>
    private Vector3? _targetAround, _eyeAround;
    private int _targetCurve, _eyeCurve;

    /// <summary>
    /// Our frames to one step of the battle's camera (MCamExec), which moves at 30 steps a second: map 1's opening
    /// swing, 100 steps, runs from 878.0 s to 881.3 s of the longplay.
    /// </summary>
    private const int CameraStepFrames = 2;
    private bool _cameraPass;

    /// <summary>
    /// The battle camera's eye and target in battle space, and its vertical field of view in degrees; null while the
    /// battle map's program has set none.
    /// </summary>
    public (Vector3 Eye, Vector3 Target, float Field, float Roll)? View { get; private set; }

    /// <summary>
    /// The camera's angle of view as CAM_PERS sets it (cmdCamPers keeps a tenth of its operand; MCamSet reads 0 as
    /// 40 degrees). The angle spans the view upright, about its centre: the longplay's command view on map 1
    /// (883.6 s) puts its five units within a few pixels of a centred 40-degree upright view.
    /// </summary>
    private float _perspective;
    private float _bank;
    private float VerticalField => _perspective > 0 ? _perspective : 40f;

    /// <summary>
    /// The battle's own script: the monster set's code, which the tutorial battles use to show their messages.
    /// </summary>
    private ThinkContext? _setProgram;

    /// <summary>The battle's message window (battleMsgPut: the executable's window at MSGPOS, 312 wide).</summary>
    public FieldWindow? Message { get; private set; }
    private int _messageX = 20, _messageY = 120, _messageFrames;

    /// <summary>The frames the message has been showing: eMessage types it a letter (or space) every two frames.</summary>
    private int _messageTyped;

    /// <summary>
    /// Starts a camera event of the battle map's program (camEventExec): its code for that event, in set 0, with the
    /// registers camEventExec fills first: r16 the acting unit's number, r18 the technique (or the event's own value),
    /// r19 the other unit's number, r25 and r26 how many of the party and of the enemies live, r27 the camera flag.
    /// </summary>
    public void CameraEvent(int number, BattleCombatant? source = null, int technique = 0, BattleCombatant? other = null)
    {
        if (_camera == null) return;
        _camera.Set(0x8010, source != null ? UnitNumber(source) : 0);
        _camera.Set(0x8012, technique);
        _camera.Set(0x8013, other != null ? UnitNumber(other) : 0);
        _camera.Set(0x8019, _party.Count(p => p.Alive));
        _camera.Set(0x801a, _enemies.Count(e => e.Alive));
        _camera.Set(0x801b, 0);
        _camera.Script.InvokeHandler($"set0.event{number}", null);
    }

    /// <summary>
    /// A unit's parameter as UNITPARA_GET reads it (cmdUnitparaSub, its table at 0xa464a0): parameters 0 to 19 and 25
    /// are fields of the unit's 52-byte record (0 to 5 its halfwords from 0, 6 to 9 the bytes from 0x0c, 10 and 11 the
    /// halfwords at 0x10 and 0x12, 12 to 15 the bytes from 0x14, 16 to 19 the halfwords from 0x18, 25 the byte at
    /// 0x20); 20 and 21 are the halfwords after it, its HP and EP as they stand, and 22 the unit's character number.
    /// </summary>
    /// <summary>A field of the unit's own record (calcUP's copy), a byte or a signed halfword, copied from the table when first read.</summary>
    private int RecordField(BattleCombatant unit, int offset, int size)
    {
        byte[] record = OwnRecord(unit);
        if (offset < 0 || offset + size > record.Length) return 0;
        return size == 1 ? record[offset] : BitConverter.ToInt16(record, offset);
    }

    private byte[] OwnRecord(BattleCombatant unit)
    {
        if (unit.UnitRecord is { } held) return held;
        var record = new byte[RetailUnitTable.RecordSize];
        if (_state?.Units is { } units)
            for (int at = 0; at < record.Length; at++) record[at] = (byte)units.Field(unit.CharacterId, at, 1);
        return unit.UnitRecord = record;
    }

    /// <summary>
    /// UNITPARA_SET (cmdUnitpara with its store flag): a set's code puts a value in a unit's parameter, the same ones
    /// UNITPARA_GET reads: its HP (20) and EP (21) as they stand, or a field of its own record.
    /// </summary>
    private void SetUnitParameter(int number, int parameter, int value)
    {
        if (UnitOf(number) is not { } unit) return;
        if (parameter == 20) { unit.Hp = Math.Clamp(value, 0, unit.MaxHp); return; }
        if (parameter == 21) { unit.Ep = Math.Clamp(value, 0, unit.MaxEp); return; }
        (int offset, int size) = ParameterField(parameter);
        byte[] record = OwnRecord(unit);
        if (offset < 0 || offset + size > record.Length) return;
        if (size == 1) record[offset] = (byte)value;
        else BitConverter.TryWriteBytes(record.AsSpan(offset), (short)value);
    }

    /// <summary>Where a unit parameter lies in its record (cmdUnitparaSub's table at 0xa464a0), or -1 for none.</summary>
    private static (int Offset, int Size) ParameterField(int parameter) => parameter switch
    {
        >= 0 and <= 5 => (2 * parameter, 2),
        >= 6 and <= 9 => (0x0c + parameter - 6, 1),
        10 or 11 => (0x10 + 2 * (parameter - 10), 2),
        >= 12 and <= 15 => (0x14 + parameter - 12, 1),
        >= 16 and <= 19 => (0x18 + 2 * (parameter - 16), 2),
        25 => (0x20, 1),
        _ => (-1, 0),
    };

    private int UnitParameter(int number, int parameter)
    {
        if (UnitOf(number) is not { } unit) return 0;
        (int offset, int size) = ParameterField(parameter);
        // A member reads its grown statistics; an A.G.W.S. (one with a pilot) its own record, made as it boarded.
        var grown = _party.Contains(unit) && unit.Pilot == null && _state != null && unit.CharacterId > 0 ? _state.Vitals(unit.CharacterId) : null;
        return parameter switch
        {
            0 when grown != null => grown.MaxHp,
            1 when grown != null => grown.MaxEp,
            2 when grown != null => grown.Attack,
            3 when grown != null => grown.Defense,
            4 when grown != null => grown.EtherAttack,
            5 when grown != null => grown.EtherDefense,
            6 when grown != null => grown.Dexterity,
            7 when grown != null => grown.Evasion,
            12 when grown != null => grown.Level,
            20 => unit.Hp,
            21 => unit.Ep,
            22 => unit.CharacterId,
            _ when offset >= 0 => RecordField(unit, offset, size),
            _ => 0,
        };
    }

    /// <summary>A unit's number in the battle's unit table (unitNoGet): the party's from 0, the enemies' from 3.</summary>
    private int UnitNumber(BattleCombatant unit) => _party.IndexOf(unit) is >= 0 and var member ? member : 3 + _enemies.IndexOf(unit);

    private BattleCombatant? UnitOf(int number) =>
        number < 3 ? (number >= 0 && number < _party.Count ? _party[number] : null) : number - 3 < _enemies.Count ? _enemies[number - 3] : null;

    /// <summary>
    /// Where the camera finds a unit (MCamGetActorCoord): at its place in battle space, the party's rows mirrored, or at
    /// a null point of its model as its motion poses it (its second operand, when not zero, counts them from 1), else at
    /// about a body's middle; and the angle it turns offsets by, a half-turn from the way the unit faces (the party
    /// faces the enemies along x, the enemies the party). An offset turned about 180 degrees then looks at the unit's
    /// face: Shion's Firecracker close-up (945 s) and KOS-MOS's victory (970.7 s), which she turns away from.
    /// </summary>
    private (Vector3 At, float Angle) UnitBase(int number, int joint)
    {
        if (UnitOf(number) is not { } unit || _places == null || Math.Abs(unit.Place) >= _places.Length) return (Vector3.Zero, 0f);
        var (x, z) = _places[Math.Abs(unit.Place)];
        bool party = _party.Contains(unit);
        var at = new Vector3(party ? -x : x, joint != 0 ? 0.9f : 0f, z);
        // A unit that has moved to its target stands there until it goes back (unitCmdMoveCha, unitCmdMovePos).
        if (_standing.TryGetValue(unit, out var moved)) at = at with { X = moved.X, Z = moved.Z };
        if (joint != 0 && UnitJoint?.Invoke(UnitIndex(unit), joint - 1) is { } posed) at = posed;
        return (at, party ? -MathF.PI / 2 : MathF.PI / 2);
    }

    /// <summary>Where a unit's null point stands in battle space (by the unit's index among the party and then the enemies), as the field poses it.</summary>
    public Func<int, int, Vector3?>? UnitJoint { get; set; }

    /// <summary>An offset turned by <paramref name="angle"/> about the upright (MMathCalcOffsetXYZ).</summary>
    private static Vector3 Turned(Vector3 offset, float angle) =>
        new(offset.X * MathF.Cos(angle) + offset.Z * MathF.Sin(angle), offset.Y, -offset.X * MathF.Sin(angle) + offset.Z * MathF.Cos(angle));

    /// <summary>
    /// A camera point as the program places it (MCamCalcCoord): its base, a fixed point or a unit (a joint of it) or the
    /// way between two units, and then either an offset turned with the base or a length from the base, raised by one
    /// angle and turned by the other (radians, back from the base's own angle).
    /// </summary>
    private readonly record struct CameraPoint(Vector3 Fixed, int First, int FirstJoint, int Second, int SecondJoint, float Share,
        Vector3 Offset, float Length, float Rise, float Turn, bool Angled)
    {
        public static CameraPoint At(Vector3 point) => new(point, -1, 0, -1, 0, 0f, Vector3.Zero, 0f, 0f, 0f, false);
    }

    /// <summary>Where a camera point's base stands now, with the angle its offsets turn by.</summary>
    private (Vector3 At, float Angle) Base(in CameraPoint point)
    {
        if (point.First < 0) return (point.Fixed, 0f);
        var first = UnitBase(point.First, point.FirstJoint);
        if (point.Second < 0) return first;
        var second = UnitBase(point.Second, point.SecondJoint);
        // MCamCalcBaseCoord blends from the first unit toward the second by the share, and turns along the line from the
        // second to the first (MMathVectorInterpolation, MMathCalcDir): event 2's a1bea, its offset turned 207 from it,
        // looks past Knuckle's target back at Shion beside it (941.3 s), as the longplay's does.
        var along = first.At - second.At;
        return (Vector3.Lerp(first.At, second.At, point.Share), MathF.Atan2(along.X, along.Z));
    }

    /// <summary>Where a camera point stands now.</summary>
    private Vector3 Place(in CameraPoint point)
    {
        var (at, angle) = Base(point);
        // Battle space is the retail's mirrored across its z axis, so a shift turned with the base crosses to the other
        // side: Lightning Blast's wide shot (c_so07, from Shion's point 3 shifted −300 across) then looks past her far
        // shoulder away from KOS-MOS, as the longplay's does at 947.6 s.
        if (!point.Angled) return at + Turned(point.Offset with { X = -point.Offset.X }, angle);
        float turn = angle - point.Turn;
        return at + point.Length * new Vector3(MathF.Sin(turn) * MathF.Cos(point.Rise), MathF.Sin(point.Rise), MathF.Cos(turn) * MathF.Cos(point.Rise));
    }

    /// <summary>
    /// The camera events an action plays, one after another over the frames (scenarioCam, camEventTurnStartSet): the
    /// battle's own state has already changed; these only show it.
    /// </summary>
    private readonly Queue<(int Event, BattleCombatant? Source, int Technique, BattleCombatant? Other, int Frames, Action? Start)> _shows = new();

    /// <summary>
    /// The motions the units are to play, by their number among the party and then the enemies, as unitMotSet names
    /// them: number n is the n-th motion of the unit's battle pack; 1 is its stand, 4 a hit. A motion may name one its
    /// weapons play with it from the same pack (unitCmdBtst gives Shion's case 47 beside her entry, 35), or 0.
    /// </summary>
    private readonly List<(int Unit, int Motion, bool Loop, int Weapon, string? Pack)> _motions = new();

    /// <summary>
    /// The units that have come onto or left the field, by their number, not yet handed over: a member is unseen until
    /// its entry, and a fallen enemy leaves. Those that fade (unitTelIn, unitTelOut) say so.
    /// </summary>
    private readonly List<(int Unit, bool Shown, bool Fades)> _shown = new();

    /// <summary>Hands over the units that have come onto or left the field since the last call.</summary>
    public IReadOnlyList<(int Unit, bool Shown, bool Fades)> TakeShown()
    {
        var taken = _shown.ToArray();
        _shown.Clear();
        return taken;
    }

    /// <summary>The size class of battle unit <paramref name="number"/> (its parameter 13), by which an effect finds its middle.</summary>
    public int UnitSize(int number) => UnitParameter(number, 13);

    /// <summary>
    /// The effect a unit leaves the battle in (sefCnvDeathEffectNo): a boss (151 to 186) has its own; any other unit
    /// takes def004 and on, three for each kind its flags (parameter 18) name, 0x2000 before 0x1000, and one of the
    /// three by its size (sefGetSizeOffset: sizes 0 and 1 the first, 2 the second, 3 and 4 the third).
    /// </summary>
    private int DeathEffect(BattleCombatant unit)
    {
        if (unit.CharacterId is >= 151 and <= 186) return BossDeathEffect(unit.CharacterId);
        int number = UnitNumber(unit), flags = UnitParameter(number, 18), size = UnitParameter(number, 13);
        int kind = (flags & 0x2000) != 0 ? 1 : (flags & 0x1000) != 0 ? 2 : 0;
        return 2603 + 3 * kind + (size is 2 ? 1 : size is 3 or 4 ? 2 : 0);
    }

    /// <summary>A boss's death effect, from the table at 0x410af0: three apart from 2683, but 184 to 186 share others'.</summary>
    public static int BossDeathEffect(int boss) => boss switch { 184 => 2689, 185 => 2692, 186 => 2740, _ => 2683 + 3 * (boss - 151) };

    /// <summary>
    /// The effects the battle has started since last asked (scenarioEffCall): each effect's number, the unit that
    /// uses it and the unit it reaches, numbered among the party and then the enemies, and the size class of the unit
    /// it reaches, by which it finds that unit's middle.
    /// </summary>
    public IReadOnlyList<(int Effect, int Source, int Target, int Size)> TakeEffects()
    {
        var taken = _effectsStarted.Select(started => (started.Effect, started.Source, started.Target,
            UnitSize(started.Target < _party.Count ? started.Target : 3 + started.Target - _party.Count))).ToArray();
        _effectsStarted.Clear();
        return taken;
    }

    private readonly List<(int Effect, int Source, int Target)> _effectsStarted = new();

    /// <summary>
    /// Starts an effect (scenarioEffCall, decoEffCall) by its number, the unit that uses it and the unit it reaches,
    /// numbered among the party and then the enemies; an effect that holds a camera takes the battle's camera with it
    /// (sefCreateScheduler2's sdvSelectCamera, which the battle turns on in sefInitEffectBattle).
    /// </summary>
    private void StartEffect(int effect, int source, int target)
    {
        _effectsStarted.Add((effect, source, target));
        if (_catalog?.Effect(effect)?.Cameras is not { Count: > 0 } cameras) return;
        // In a battle with a boss among its enemies (sefSetupEnemy's sefIsBossID: monsters 151 to 186) an effect takes
        // its fifth camera when it holds one; otherwise a roll of a hundred takes the first of the other four places
        // whose running share it falls under.
        EffectDefinition.Camera? chosen = null;
        int roll = Dice.Next(100);
        if (_enemies.Any(enemy => enemy.CharacterId is >= 151 and <= 186) && cameras.Count > 4 && cameras[4] != null) chosen = cameras[4];
        else
        {
            int share = 0;
            for (int place = 0; place < Math.Min(4, cameras.Count); place++)
            {
                share += cameras[place]?.Weight ?? 0;
                if (cameras[place] != null && roll < share) { chosen = cameras[place]; break; }
            }
        }
        if (chosen == null) return;
        // The camera finds units by the battle's numbering (the party's three places, then the enemies').
        int Number(int index) => index < _party.Count ? index : 3 + index - _party.Count;
        _effectCamera = (chosen, Number(source), Number(target));
        _effectCameraKeys = new int[4];
        _effectCameraStep = 0;
        _effectCameraFrames = 0;
        StepEffectCamera();
    }

    /// <summary>The camera an effect drives, with the unit that uses the effect and the unit it reaches; null when none does.</summary>
    private (EffectDefinition.Camera Camera, int Source, int Target)? _effectCamera;
    /// <summary>The next key of the effect camera's eye, target, lens and shake, the camera steps it has run and our frames.</summary>
    private int[] _effectCameraKeys = new int[4];
    private int _effectCameraStep, _effectCameraFrames;
    /// <summary>The lens's move toward its next key's field of view.</summary>
    private float _lensFrom, _lensTo;
    private int _lensFrames, _lensElapsed;

    /// <summary>
    /// One step of an effect's camera (sdvScheduleCamera, sdvProgressKey, sdvProgressPrm): each track that reaches its
    /// next key puts its point there when it is the first key, the last or a key with no time to its next, and moves it
    /// toward the next key over the steps between them, along the path and curve the key names (MCamSet, MCamMove).
    /// </summary>
    private void StepEffectCamera()
    {
        if (_effectCamera is not { } running) return;
        var (camera, source, target) = running;
        var tracks = new[] { camera.Eye, camera.Target, camera.Lens, camera.Shake };
        bool done = true;
        for (int track = 0; track < 4; track++)
        {
            var keys = tracks[track];
            int index = _effectCameraKeys[track];
            if (index < keys.Count) done = false;
            if (index >= keys.Count || _effectCameraStep < keys[index][0]) continue;
            _effectCameraKeys[track] = index + 1;
            int[] key = keys[index];
            int[]? next = index + 1 < keys.Count ? keys[index + 1] : null;
            int steps = next != null ? next[0] - key[0] : 0;
            bool put = index == 0 || next == null || steps <= 0;
            if (track == 3)
            {
                if (key[1] >= 0) StartShake(key[1], key[2], key[3], key[4], key[5]);
                continue;
            }
            if (track == 2)
            {
                // The lens: its field of view (degrees); the bank the battle camera leaves level, as CAM_BANK.
                if (put) { _perspective = key[2]; _lensFrames = 0; }
                if (next != null && steps > 0) { _lensFrom = _perspective; _lensTo = next[2]; _lensFrames = CameraStepFrames * steps; _lensElapsed = 0; }
                continue;
            }
            bool eye = track == 0;
            if (put)
            {
                var point = EffectCameraPoint(key, source, target);
                if (eye) { _eyePoint = point; _eye = Place(point); _eyeFrames = 0; }
                else { _targetPoint = point; _target = Place(point); _targetFrames = 0; }
            }
            if (next == null || steps <= 0) continue;
            var to = EffectCameraPoint(next, source, target);
            bool swing = (sbyte)(key[1] >> 8) == 1;
            int curve = key[1] & 0xff;
            if (eye) { _eyeTo = to; _eyeFrom = _eye; _eyeFrames = CameraStepFrames * steps; _eyeElapsed = 0; _eyeAround = swing ? _target : null; _eyeCurve = curve; }
            else { _targetTo = to; _targetFrom = _target; _targetFrames = CameraStepFrames * steps; _targetElapsed = 0; _targetAround = swing ? _eye : null; _targetCurve = curve; }
        }
        _effectCameraStep++;
        if (done) _effectCamera = null;
    }

    /// <summary>The angles the camera shakes (0x1 the pitch, 0x10 the turn, 0x100 the roll), its size and how far it
    /// dies down each step (radians), the angle it adds now, its phase and the phase it gains each step, and the steps it
    /// holds and then dies down over; none while the angles are 0.</summary>
    private int _shakeAngles, _shakeHold, _shakeFading, _shakeFrames;
    private float _shakeSize, _shakeFade, _shakeAngle, _shakePhase, _shakeSpeed;

    /// <summary>
    /// Starts the camera shaking (MCamShake): by half the size in degrees, a quarter turn of its phase in the period's
    /// steps (each step flips it when the period is 0), held for its steps and then dying down evenly over the rest. A
    /// size of 0 stops it.
    /// </summary>
    private void StartShake(int angles, int size, int period, int hold, int fading)
    {
        if (size == 0) { _shakeAngles = 0; return; }
        _shakeAngles = angles;
        _shakeSize = size * MathF.PI / 180f * 0.5f;
        _shakeAngle = _shakePhase = 0f;
        _shakeSpeed = period != 0 ? MathF.PI / 2f / period : 0f;
        _shakeHold = hold;
        _shakeFading = fading;
        _shakeFade = fading != 0 ? _shakeSize / fading : 0f;
        _shakeFrames = 0;
    }

    /// <summary>One camera step of the shake (MCamShakeProc): it swings while it holds, then dies down, then stops.</summary>
    private void StepShake()
    {
        if (_shakeAngles == 0) return;
        if (_shakeHold > 0) _shakeHold--;
        else if (_shakeFading > 0) { _shakeFading--; _shakeSize -= _shakeFade; }
        else { _shakeAngle = 0f; _shakeAngles = 0; return; }
        if (_shakeSpeed != 0f)
        {
            _shakePhase = (_shakePhase + _shakeSpeed) % (2f * MathF.PI);
            _shakeAngle = _shakeSize * MathF.Sin(_shakePhase);
        }
        else _shakeAngle = _shakeAngle < 0f ? _shakeSize : -_shakeSize;
    }

    /// <summary>
    /// The camera as the shake turns it (MCamExec_SetParams adds its angle to the camera's pitch, turn or roll): the
    /// point it looks at turned about the eye, and the way up rolled about the line of sight.
    /// </summary>
    private (Vector3 Target, float Roll) Shaken(Vector3 eye, Vector3 target)
    {
        float baseRoll = _bank * MathF.PI / 180f;
        if (_shakeAngles == 0 || _shakeAngle == 0f) return (target, baseRoll);
        Vector3 sight = target - eye;
        if ((_shakeAngles & 0x10) != 0) sight = Vector3.Transform(sight, Quaternion.CreateFromAxisAngle(Vector3.UnitY, _shakeAngle));
        if ((_shakeAngles & 0x1) != 0 && Vector3.Cross(sight, Vector3.UnitY) is var across && across.LengthSquared() > 1e-8f)
            sight = Vector3.Transform(sight, Quaternion.CreateFromAxisAngle(Vector3.Normalize(across), _shakeAngle));
        return (eye + sight, (_shakeAngles & 0x100) != 0 ? _shakeAngle : 0f);
    }

    /// <summary>
    /// The camera point an effect camera's key names (sdvSetCameraParam, sdvSetCameraOffset): a fixed point in
    /// hundredths, measured as the camera program's are; the user or the unit it reaches (0x100, 0x200), at a null point
    /// of it (plus 1 to 16), or the reached unit's damage point (0x211: null 16 for a small unit, else 15); or the way
    /// between the two (0x20, 0x21), halfway, at their null 15. Then a shift in hundredths turned with the base (offset
    /// kind 1), or a length in hundredths raised and turned by degrees (kind 2).
    /// </summary>
    private CameraPoint EffectCameraPoint(int[] key, int source, int target)
    {
        const float Unit = 0.01f;
        int kind = key[7];
        var point = kind switch
        {
            >= 0x100 and <= 0x110 => new CameraPoint(Vector3.Zero, source, kind - 0x100, -1, 0, 0f, Vector3.Zero, 0f, 0f, 0f, false),
            >= 0x200 and <= 0x210 => new CameraPoint(Vector3.Zero, target, kind - 0x200, -1, 0, 0f, Vector3.Zero, 0f, 0f, 0f, false),
            0x211 => new CameraPoint(Vector3.Zero, target, UnitSize(target) < 2 ? 16 : 15, -1, 0, 0f, Vector3.Zero, 0f, 0f, 0f, false),
            0x20 or 0x21 => new CameraPoint(Vector3.Zero, source, 15, target, 15, 0.5f, Vector3.Zero, 0f, 0f, 0f, false),
            _ => CameraPoint.At(new Vector3(-key[4], key[5], key[6]) * Unit),
        };
        return key[11] switch
        {
            1 => point with { Offset = new Vector3(key[8], key[9], key[10]) * Unit },
            2 => point with { Length = key[8] * Unit, Rise = key[9] * MathF.PI / 180f, Turn = key[10] * MathF.PI / 180f, Angled = true },
            _ => point,
        };
    }

    /// <summary>The face motions the units' faces play, as <see cref="TakeFaces"/> hands them on.</summary>
    private readonly List<(int Unit, int Motion, bool Loop)> _faces = new();

    /// <summary>The face motions started since the last call, each a unit's number, the motion's and whether it loops.</summary>
    /// <summary>
    /// The system set's sounds the battle has played since the last take (sndSysSePlay), in order: 1 a command key
    /// taken, 2 the cross, 5 a key refused, 9 a boost, 0xa the target cursor moving, 0x1d an ether's cast, 0x1e a special's
    /// charge, 0x21 to 0x23 an enemy falling and 0x25 the battle starting.
    /// </summary>
    public IReadOnlyList<int> TakeSounds()
    {
        var taken = _sounds.ToArray();
        _sounds.Clear();
        return taken;
    }

    private readonly List<int> _sounds = new();

    /// <summary>
    /// The units' own sounds the battle has played since the last take (sndSeTransPlay, sndSePlay), in order: each a
    /// battle bank file, a pair in it and a sound number.
    /// </summary>
    public IReadOnlyList<(string File, int Part, int Number)> TakeUnitSounds()
    {
        var taken = _unitSounds.ToArray();
        _unitSounds.Clear();
        return taken;
    }

    private readonly List<(string File, int Part, int Number)> _unitSounds = new();

    /// <summary>The suffix each bank kind adds to a party member's base name (dataSndSeNameGet's table at 0xa427f8).</summary>
    private static readonly string[] PartySoundSuffixes =
    {
        "", "_mv", "_dm", "_at1", "_at2", "_at3_4", "_at3_4", "_at5_6", "_at5_6", "_sp1", "_sp2", "_sp3", "_sp4", "_sp5", "_sp6",
        "_sp7", "_sp8", "_wp1", "_wp2", "_wp3", "_wp4", "_wp5", "_wp6", "_cv",
    };

    /// <summary>
    /// Plays sound <paramref name="number"/> of a unit's bank of kind <paramref name="kind"/> (sndSePlay through
    /// sndBankGet). A party member's kinds 1 to 4 and 23 (its moves, damage, first two attacks and voice) are the pairs
    /// of its base file (sndSeRegChk, sndConvRegNo: 1 to 4 the pairs 0 to 3, 23 pair 4) and its other kinds the files
    /// its base name and the kind's suffix name. An enemy's kinds 1 to 5 are its base file's pairs (a boss's 1 and 2
    /// only). Kinds from 0x1a, an ether's or an item's, are the file named as the effect numbered the kind less 0x1a
    /// (dataSndSeNameGet's sefGetEffectName), whoever plays it.
    /// </summary>
    private void UnitSound(BattleCombatant unit, int kind, int number)
    {
        if (kind >= 0x1a)
        {
            if (_catalog?.EffectNames.TryGetValue(kind - 0x1a, out var effect) == true) _unitSounds.Add((effect, 0, number));
            return;
        }
        if (_catalog?.BattleSoundBase(unit.CharacterId) is not { } name || kind <= 0) return;
        (string File, int Part)? bank = _enemies.Contains(unit)
            ? (unit.CharacterId < 0x97 ? kind <= 5 : kind <= 2) ? (name, kind - 1) : null
            : kind <= 4 ? (name, kind - 1) : kind == 23 ? (name, 4) : kind < PartySoundSuffixes.Length ? (name + PartySoundSuffixes[kind], 0) : null;
        if (bank is { } found) _unitSounds.Add((found.File, found.Part, number));
    }

    /// <summary>
    /// The bank a technique's sounds come from (sndConvSpid for a command of kind 1): a special (group 2) its number
    /// past its character's first special and 9 (dataSpecBaseGet: the _SP files), a back-pack weapon's technique (6) its
    /// number past the character's first and 0x11 (dataBakpBaseGet: the _WP files), any other the index of its slot
    /// (dataNormIdxGet) and 3.
    /// </summary>
    private int TechniqueSoundKind(BattleCombatant unit, int technique)
    {
        if (technique <= 0 || _state?.Units is not { } units) return 0;
        return units.TechniqueGroup(technique) switch
        {
            2 => unit.CharacterId is >= 1 and < 8 ? technique - FirstSpecials[unit.CharacterId] + 9 : 0,
            4 or 5 => 0,
            6 => unit.CharacterId is 2 or 5 ? technique - (unit.CharacterId == 2 ? 749 : 773) + 0x11 : 0,
            _ => Array.IndexOf(units.Techniques(unit.CharacterId), technique) + 3,
        };
    }

    /// <summary>Each party character's first special (the battle overlay's table at 0xa3ea74).</summary>
    private static readonly int[] FirstSpecials = { 0, 45, 53, 60, 68, 76, 83, 91 };

    /// <summary>
    /// The voices a party character may open (<c>_BST</c>) and close (<c>_BED</c>) a battle with, and when each may
    /// play (dataSndStEdNameGet's tables at 0xa42878 and 0xa42990: a file per place, 1 to 8).
    /// </summary>
    private static readonly Dictionary<int, (string Start, int[] StartWhen, string End, int[] EndWhen)> BattleVoices = new()
    {
        [1] = ("cs_bst", new[] { 1, 1, 1, 1, 9 }, "cs_bed", new[] { 1, 1, 1, 7 }),
        [2] = ("km_bst", new[] { 1, 1, 3, 6, 9 }, "km_bed", new[] { 1, 1, 3, 7, 8 }),
        [3] = ("so_bst", new[] { 1, 1, 1, 2, 6, 10, 12, 9 }, "so_bed", new[] { 1, 1, 1, 7, 8 }),
        [5] = ("z8_bst", new[] { 1, 1, 1, 11, 9 }, "z8_bed", new[] { 1, 1, 1, 7 }),
        [6] = ("mo_bst", new[] { 1, 1, 1, 5, 11, 9 }, "mo_bed", new[] { 1, 1, 1, 4, 7 }),
        [7] = ("jr_bst", new[] { 1, 1, 1, 12, 10, 9 }, "jr_bed", new[] { 1, 1, 1, 7 }),
    };

    /// <summary>
    /// A member opens or closes the battle with a voice (entryPhase30/31 and 50/51): <paramref name="speaker"/> when it
    /// can act and is a party character, else one such member at random (selectPL, a roll under one fewer than their
    /// count). Of its voices, the first whose condition from 7 up holds plays alone; otherwise one of those whose
    /// condition holds (dataSndStEdNum, the same roll). Conditions (dataSndStEdNumSub): 1 always, 2 KOS-MOS and 3 Shion
    /// in the battle, 4 the speaker under group 7's 0x1 or 0x2, 5 MOMO knowing ether 0x2b or 0x2e, 6 KOS-MOS in the
    /// battle once the story is past its tenth scenario (MenuScenarioNoGet) against an enemy whose record's 0x1c holds
    /// 0x2000, 7 the speaker under a fifth of its HP (calcIdol2Chk), 8 a member fallen, 9 a boss among the enemies (151
    /// to 186), 10 to 12 enemy 0xa2, 0xaa or 0xac. The picks roll their own dice, not the battle's.
    /// </summary>
    private void BattleVoice(bool start, BattleCombatant? speaker)
    {
        if (speaker == null || !CanAct(speaker) || speaker.CharacterId is <= 0 or >= 8)
        {
            var able = _party.Where(member => CanAct(member) && member.CharacterId is > 0 and < 8).ToList();
            speaker = able.Count > 0 ? able[Random.Shared.Next(Math.Max(1, able.Count - 1))] : null;
        }
        if (speaker == null || !BattleVoices.TryGetValue(speaker.CharacterId, out var voices)) return;
        var (name, when) = start ? (voices.Start, voices.StartWhen) : (voices.End, voices.EndWhen);
        bool Met(int condition) => condition switch
        {
            1 => true,
            2 => _party.Any(member => member.CharacterId == 2),
            3 => _party.Any(member => member.CharacterId == 3),
            4 => Holds(speaker, 7, 0x2) || Holds(speaker, 7, 0x1),
            5 => _state != null && (_state.Vitals(6).Ethers.Contains(0x2b) || _state.Vitals(6).Ethers.Contains(0x2e)),
            6 => _party.Any(member => member.CharacterId == 2) && _state is { Units: { } units } && _state.ScenarioNumber() >= 10
                && _enemies.Any(enemy => (RecordField(enemy, 0x1c, 2) & 0x2000) != 0),
            7 => speaker.Hp < speaker.MaxHp / 5,
            8 => _party.Any(member => !member.Alive),
            9 => _enemies.Any(enemy => enemy.CharacterId is >= 151 and < 187),
            10 => _enemies.Any(enemy => enemy.CharacterId == 0xa2),
            11 => _enemies.Any(enemy => enemy.CharacterId == 0xaa),
            12 => _enemies.Any(enemy => enemy.CharacterId == 0xac),
            _ => false,
        };
        var held = new List<int>();
        int chosen = 0;
        for (int place = 0; place < when.Length && chosen == 0; place++)
            if (Met(when[place]))
            {
                if (when[place] >= 7) chosen = place + 1;
                else held.Add(place + 1);
            }
        if (chosen == 0 && held.Count > 0) chosen = held[Random.Shared.Next(Math.Max(1, held.Count - 1))];
        if (chosen > 0) _unitSounds.Add((name + chosen, 0, 1));
    }

    /// <summary>
    /// The ether voice a member casts with (etehrCVGet): 4, or 5 for Shion's ethers 0x236 to 0x239, MOMO's 0x254 to
    /// 0x256 and Jr.'s 0x262 and 0x263, and 6 for MOMO's 0x257.
    /// </summary>
    private static int EtherVoice(BattleCombatant unit, int technique) => unit.CharacterId switch
    {
        3 when technique is >= 0x236 and <= 0x239 => 5,
        6 when technique is >= 0x254 and <= 0x256 => 5,
        6 when technique == 0x257 => 6,
        7 when technique is 0x262 or 0x263 => 5,
        _ => 4,
    };

    private const int SoundTaken = 1, SoundCross = 2, SoundRefused = 5, SoundTarget = 0xa, SoundBoost = 9, SoundEtherCast = 0x1d, SoundSpecialCharge = 0x1e, SoundStart = 0x25;

    /// <summary>
    /// The model <paramref name="fighter"/>'s body is drawn with, given its unit's <paramref name="model"/>
    /// (dataPackPcMdlNameGet, which names the member's pack, yamamoto/pc/NAME.bin: its body, the body's pictures and
    /// joints, then its face, the unit's own). Each pack's body is one of the field's models, byte for byte. In the
    /// retail's order: a member wearing accessory 0x2d in any of its three slots (calcAccEquChk) fights in its "m" body
    /// (shionm, momom, chaosm, jrm); KOS-MOS fights in her first body (kosmos1, her visor down) while the story is short
    /// of its tenth scenario (MenuScenarioNoGet), as the longplay's tutorial shows her (881.5 and 970.85 s); and any member
    /// holding group 7's 0x2 or 0x1 (calcStatGet) is drawn as momoa or momob.
    /// </summary>
    public string FighterBody(BattleCombatant fighter, string model)
    {
        if (!_party.Contains(fighter)) return model;
        string body = model;
        if (_state?.Units is { } units && units.Wears(fighter.CharacterId, AccessoryBodyAccessory)
            && AccessoryBodies.TryGetValue(fighter.CharacterId, out var worn)) body = worn;
        if (fighter.CharacterId == 2 && _state is { } state && state.ScenarioNumber() < 10) body = "char/pc/kosmos1";
        if (Holds(fighter, 7, 0x2)) body = "char/pc/momo1";
        else if (Holds(fighter, 7, 0x1)) body = "char/pc/momo2";
        return body;
    }

    /// <summary>The accessory that puts a member in its "m" body, and those bodies by character (shion3, momo3, chaos1 and jr2 are shionm's, momom's, chaosm's and jrm's).</summary>
    private const int AccessoryBodyAccessory = 0x2d;

    private static readonly Dictionary<int, string> AccessoryBodies = new()
    {
        [3] = "char/pc/shion3", [6] = "char/pc/momo3", [1] = "char/pc/chaos1", [7] = "char/pc/jr2",
    };

    public IReadOnlyList<(int Unit, int Motion, bool Loop)> TakeFaces()
    {
        var taken = _faces.ToArray();
        _faces.Clear();
        return taken;
    }

    /// <summary>
    /// Sets <paramref name="unit"/>'s face going in motion <paramref name="motion"/> of its pack (unitFaceMotSet: the face's
    /// own actor plays it): 53 its usual face, 54 a special's charge, 57 its victory, 58 and 59 its pain at a strike and
    /// a critical one, which loop (flag 8) until it stands again. A unit without a face has none to play.
    /// </summary>
    private void Face(BattleCombatant unit, int motion)
    {
        if (UnitIndex(unit) is >= 0 and var index) _faces.Add((index, motion, motion is 58 or 59));
    }

    public IReadOnlyList<(int Unit, int Motion, bool Loop, int Weapon, string? Pack)> TakeMotions()
    {
        var taken = _motions.ToArray();
        _motions.Clear();
        return taken;
    }

    /// <summary>
    /// The units to turn, by their number, each toward the unit it acts on (unitCmdTurn) or, with -1, back to the way
    /// its place faces: the longplay's Shion turns from the camera to aim her case at Drone F (924.9 s).
    /// </summary>
    private readonly List<(int Unit, int Toward)> _turns = new();

    /// <summary>Where each unit moving off its place stands in battle space, by its number, as it moves.</summary>
    private readonly List<(int Unit, Vector3 At)> _moves = new();

    /// <summary>Hands over where the moving units stand now, oldest first.</summary>
    public IReadOnlyList<(int Unit, Vector3 At)> TakeMoves()
    {
        var taken = _moves.ToArray();
        _moves.Clear();
        return taken;
    }

    /// <summary>The units standing off their places, where they stand (on the floor).</summary>
    private readonly Dictionary<BattleCombatant, Vector3> _standing = new();

    /// <summary>
    /// The moves under way (unitCmdJump, unitCmdHover): the unit, where it leaves from and arrives, its frames before it
    /// leaves, the frames its way takes and the frames gone, whether it hovers rather than leaps, whether it stands when
    /// it arrives, and whether it is going back to its place after striking (unitCmdMovePos).
    /// </summary>
    private readonly List<Leap> _leaps = new();
    private sealed class Leap
    {
        public required BattleCombatant Unit;
        public Vector3 From, To;
        public int Before, Flight, Elapsed;
        public bool Hovers, Home, Back;
    }

    /// <summary>
    /// The frames a leaping unit stands before it leaves its place (unitCmdJump's first stages, its take-off motion 13):
    /// the longplay's Shion is off the floor 8 frames after Knuckle is chosen (940.63 s to 940.77 s), and lands, her
    /// flight over, 12 frames on (940.97 s).
    /// </summary>
    private const int LeapBefore = 8, LeapLanding = 2;

    /// <summary>The frames a hovering unit turns before it moves (unitCmdHover's turn, unitCmdTurnSub's 5 camera steps).</summary>
    private const int HoverBefore = 5 * CameraStepFrames;

    /// <summary>The fall of a leap each camera step squared (unitCmdVASet's 0x3ca76c8b), the floor it covers each step, in metres.</summary>
    private const float LeapGravity = 0.020437f, LeapStride = 0.4f;

    /// <summary>
    /// How a unit closes on its target (unitCmdMoveCha by its parameter 9): kinds 0 and 1 leap (unitCmdMoveChaJump),
    /// kind 3 hovers (unitCmdMoveChaHover), and kind 7 dashes (unitCmdMoveChaHover2: unitCmdJump's kind 9, home its
    /// 10), as the VX does to its Drone (2349 s); the others (running, warping and the rest) are not taken yet, and stay.
    /// </summary>
    private bool Moves(BattleCombatant unit) => UnitParameter(UnitNumber(unit), 9) is 0 or 1 or 3 or 7;

    /// <summary>
    /// Whether a unit's leap keeps to the floor: unitCmdVASet gives only its jumps of kinds 3 and 4 a rise and a fall
    /// (0x3ca76c8b), so a dash (kinds 9 and 10) slides the whole way in its leap's motions.
    /// </summary>
    private bool Dashes(BattleCombatant unit) => UnitParameter(UnitNumber(unit), 9) == 7;
    private bool Hovers(BattleCombatant unit) => UnitParameter(UnitNumber(unit), 9) == 3;

    /// <summary>
    /// Sends <paramref name="unit"/> from where it stands to <paramref name="to"/> (unitCmdMoveCha and, home,
    /// unitCmdMovePos), and gives the frames until it has arrived. A leaping unit runs up the first 0.8 m (1 m for a
    /// large unit) and flies the rest at 0.4 m a camera step, rising and falling as a thrown body does; a hovering one
    /// turns, then glides the whole way at 0.4 m a camera step (unitCmdVASet, kinds 5 and 6).
    /// </summary>
    private int StartLeap(BattleCombatant unit, Vector3 to, bool home, bool back = false)
    {
        var from = UnitBase(UnitNumber(unit), 0).At with { Y = 0f };
        to.Y = 0f;
        bool hovers = Hovers(unit);
        int flight = LeapFlight(unit, from, to);
        _leaps.Add(new Leap { Unit = unit, From = from, To = to, Before = hovers ? HoverBefore : LeapBefore, Flight = flight, Hovers = hovers, Home = home, Back = back });
        // unitCmdHover leaves in motion 13 (18 going home); unitCmdJump takes off in 13, and in 18 for its leap back to
        // the unit's place (its kinds 4 and 10), whose motions all run five on from the leap's out.
        Play(unit, hovers && home || back ? 18 : 13);
        if (!hovers) JumpDust(unit, back ? 3 : 1);
        return LeapFrames(unit, from, to);
    }

    /// <summary>The frames <paramref name="unit"/> takes from <paramref name="from"/> to <paramref name="to"/>, from its start to its arrival.</summary>
    private int LeapFrames(BattleCombatant unit, Vector3 from, Vector3 to) =>
        (Hovers(unit) ? HoverBefore : LeapBefore) + LeapFlight(unit, from, to) + (Hovers(unit) ? 0 : LeapLanding);

    /// <summary>The frames of <paramref name="unit"/>'s way from <paramref name="from"/> to <paramref name="to"/>, after its run-up.</summary>
    private int LeapFlight(BattleCombatant unit, Vector3 from, Vector3 to)
    {
        float length = MathF.Sqrt((to.X - from.X) * (to.X - from.X) + (to.Z - from.Z) * (to.Z - from.Z));
        if (Hovers(unit)) return CameraStepFrames * Math.Max(1, (int)(length / LeapStride));
        float runUp = Math.Min(length, UnitParameter(UnitNumber(unit), 13) < 2 ? 0.8f : 1f);
        return CameraStepFrames * Math.Max(1, (int)MathF.Ceiling((length - runUp) / LeapStride));
    }

    /// <summary>
    /// Steps the moves. A leaping unit leaves in its jump motion (15), turns to falling (16) halfway (unitCmdJump, when
    /// its count of steps is half gone), and lands in motion 17; a hovering one glides in motion 15 (20 going home)
    /// along its spline, easing off at either end (control points an eighth, a half and seven eighths of the way). Home,
    /// either stands again (unitCmdMoveNext's unitMotStandSet).
    /// </summary>
    private void StepLeaps()
    {
        for (int at = _leaps.Count - 1; at >= 0; at--)
        {
            var leap = _leaps[at];
            int index = UnitIndex(leap.Unit), frame = ++leap.Elapsed - leap.Before;
            if (frame < 0 || index < 0) continue;
            if (frame == 0) Play(leap.Unit, leap.Hovers && leap.Home || leap.Back ? 20 : 15);
            if (!leap.Hovers && frame == leap.Flight / 2) Play(leap.Unit, leap.Back ? 21 : 16);
            float share = Math.Min(1f, frame / (float)leap.Flight);
            float steps = leap.Flight / (float)CameraStepFrames, step = share * steps;
            float way = leap.Hovers ? share * share * (3f - 2f * share) * 0.5f + share * 0.5f : share;
            var spot = Vector3.Lerp(leap.From, leap.To, way);
            _standing[leap.Unit] = spot;
            _moves.Add((index, leap.Hovers || Dashes(leap.Unit) ? spot : spot with { Y = LeapGravity * step * (steps - step) * 0.5f }));
            if (frame < leap.Flight) continue;
            if (leap.Home) _standing.Remove(leap.Unit); else _standing[leap.Unit] = leap.To;
            if (leap.Home) Play(leap.Unit, StandMotion(leap.Unit), loop: true); else if (!leap.Hovers) Play(leap.Unit, 17);
            if (!leap.Hovers) JumpDust(leap.Unit, leap.Back ? 4 : 2);
            _leaps.RemoveAt(at);
        }
    }

    /// <summary>
    /// The dust a leaping unit raises as it takes off and as it lands (unitCmdJump's decoEffCall 0x65, the decoration
    /// 0xa28), with its moves' sound <paramref name="sound"/> (sndSeTransPlay of its kind 1): 1 and 2 for a leap to a
    /// target or a place (unitCmdMove, unitCmdMoveChaJump), 3 and 4 for the leap home (unitCmdMovePosJump). The
    /// longplay's VX raises it at its feet as it leaps to its Drone (2349 s).
    /// </summary>
    private void JumpDust(BattleCombatant unit, int sound)
    {
        UnitSound(unit, 1, sound);
        if (UnitIndex(unit) is >= 0 and var index) StartEffect(JumpDecoration, index, index);
    }

    /// <summary>The decoration a leap raises (decoEffCall's 0x65).</summary>
    private const int JumpDecoration = 0xa28;

    /// <summary>
    /// Where <paramref name="actor"/> lands to strike <paramref name="target"/> at close quarters (unitCmdDstSet): the
    /// target's own place, short along x by the two units' reach (unitColiGet: the mover's unit word at 0x10 and the
    /// target's at 0x12, in hundredths).
    /// </summary>
    private Vector3 Closing(BattleCombatant actor, BattleCombatant target)
    {
        int user = UnitNumber(actor), reached = UnitNumber(target);
        var from = UnitBase(user, 0).At;
        var to = UnitBase(reached, 0).At;
        float reach = (UnitParameter(user, 10) + UnitParameter(reached, 11)) * 0.01f;
        return to with { X = to.X - reach * MathF.Sign(to.X - from.X), Y = 0f };
    }

    /// <summary>Hands over the turns the units are to make, oldest first.</summary>
    public IReadOnlyList<(int Unit, int Toward)> TakeTurns()
    {
        var taken = _turns.ToArray();
        _turns.Clear();
        return taken;
    }

    /// <summary>
    /// The motion a unit stands in (unitMotStandSet): 0x1d while it guards (its object's 0x800), 2 for a member under a
    /// fifth of its HP (calcIdol2Chk, which spares the enemies and an A.G.W.S., its record's 0x40), and otherwise 1.
    /// </summary>
    /// <remarks>The overlay keeps a pinched member in 1 while its object's 0x8 is set (unitTelOut's hidden unit) and its motion is not 0x1c or 0x23; a hidden unit is not drawn, so the flag is not kept here.</remarks>
    private int StandMotion(BattleCombatant unit) => unit.Guarding ? 0x1d : _party.Contains(unit) && !unit.IsAgws && unit.Hp < unit.MaxHp / 5 ? 2 : 1;

    private void Play(BattleCombatant unit, int motion, bool loop = false, int weapon = 0, string? pack = null)
    {
        int index = UnitIndex(unit);
        if (index >= 0 && motion > 0) _motions.Add((index, motion, loop, weapon, pack));
    }

    /// <summary>
    /// The pack an A.G.W.S. plays technique <paramref name="technique"/>'s motion from (dataUnitFileLoad's weapon motions,
    /// dataMotNameGetSub): the technique's motion file (its record's 0x14) from 0x103 on is one of the weapon's, named
    /// for the unit (v1_ for the VX), the motion (bd0 for its sword) and, below 0x12e, the side its weapon is held on (r,
    /// or l under 0x20), else d: the VX's SWD21AG swings by v1_bd0r. Null for the unit's own pack.
    /// </summary>
    private string? AgwsPack(BattleCombatant actor, int technique)
    {
        if (_state?.Units is not { } units || _catalog == null) return null;
        int number = units.MotionPack(technique);
        string[] names = _catalog.MotionNames(), prefixes = _catalog.AgwsMotionPrefixes();
        int index = actor.CharacterId - 17;
        if (number < 0x103 || number >= names.Length || index < 0 || index >= prefixes.Length) return null;
        int slot = Enumerable.Range(0, 3).FirstOrDefault(slot => LiveAgwsTechnique(actor.CharacterId, slot, 0x14) == technique || LiveAgwsTechnique(actor.CharacterId, slot, 0x16) == technique);
        string side = number >= 0x12e ? "d" : units.AgwsSide(actor.CharacterId, slot) < 0x20 ? "l" : "r";
        return prefixes[index] + names[number] + side;
    }

    /// <summary>
    /// The motion an A.G.W.S.'s weapon plays from its weapon pack: the pack's fifth, the one drawn for the weapon's own
    /// skeleton (v1_bd0r's is BD00's, v1_mg0l's MG00's), after the unit's own techniques' motions.
    /// </summary>
    private const int AgwsWeaponMotion = 5;

    /// <summary>
    /// The name of a technique's motion pack <paramref name="number"/> (<see cref="RetailUnitTable.MotionPack"/>) by the
    /// overlay's motFile table: 195 on the members' specials (chao_sp1), 249 on their weapons' (kosm_wp1, F·GSHOT's); null
    /// for none.
    /// </summary>
    private string? TechniquePack(int number) =>
        number > 0 && _catalog?.MotionNames() is { } names && number < names.Length && names[number].Length > 0 ? names[number] : null;

    /// <summary>The unit's number among the party and then the enemies, or -1.</summary>
    private int UnitIndex(BattleCombatant unit) =>
        _party.IndexOf(unit) is >= 0 and var member ? member : _enemies.IndexOf(unit) is >= 0 and var enemy ? _party.Count + enemy : -1;
    private int _showFrames;

    /// <summary>The HP each member has lost to strikes still on their way, which its panel keeps showing.</summary>
    private readonly Dictionary<BattleCombatant, int> _unstruck = new();

    /// <summary>The HP, EP, AP and boost points each member's panel shows, which move toward the member's own.</summary>
    private readonly Dictionary<BattleCombatant, (float Hp, float Ep, float Ap, float Boost)> _panelShown = new();

    /// <summary>The status each panel shows (menuStatObj's +0x78 group and +0x7c mask) and the steps until it moves on.</summary>
    private readonly Dictionary<BattleCombatant, (int Group, int Mask, int Wait)> _statusShown = new();

    /// <summary>The window naming the acting member's shown status while its command is chosen, or null.</summary>
    private FieldWindow? _statusNamed;

    /// <summary>
    /// Whether a program runs ahead of the actions still to show: an enemy's code choosing its turn, or a set's code for
    /// a strike that lands. Its messages wait for those actions to play, as the retail's come up when they happen.
    /// </summary>
    private bool _runningAhead;

    /// <summary>How many of the enemies' messages wait in the shows for their turns.</summary>
    private int _messagesHeld;

    /// <summary>Where the HI-CRITICAL banner stands across while it shows (menuCritObj moves it from 576 to 376, y 310).</summary>
    private float? _bannerX;
    private const float BannerFrom = 576f, BannerTo = 376f, BannerY = 310f;

    /// <summary>What the banner names: 0 HI-CRITICAL, 1 to 3 the points multiplier ×2, ×4 or ×10.</summary>
    private int _bannerKind;

    /// <summary>The battle map's half-height (menuMapDisp's 0xa5a2f8): 64 open, 20 folded.</summary>
    private int _mapHeight = MapOpen;
    private const int MapOpen = 64, MapFolded = 20;

    /// <summary>
    /// Where the party's status panels and the battle map stand down the screen. menuStatDispCreate places the panels
    /// at -88 (0xa46774) and the map at 608, below the screen; after a wait each moves an eighth of the way to its
    /// place (16 and 300) a frame (objHatoVec 8) and stops within half a pixel. The longplay's panels begin to come
    /// down 66 frames after the battle first shows (879.15 s).
    /// </summary>
    private float _panelTop = PanelFrom, _mapTop = MapFrom;
    private int _panelWait;
    private const float PanelFrom = -88f, PanelTo = 16f, MapFrom = 608f, MapTo = 300f;
    private const int PanelWaitFrames = 66;

    /// <summary>Whether the battle is still showing an action, while which it takes no command.</summary>
    public bool Busy => _entryFrames > 0 || _showFrames > 0 || _shows.Count > 0 || _resultPending || _resultPage > 0;

    /// <summary>
    /// The frames the units take to enter (entryPhase25 to entryPhase45: each is loaded and plays its entry), during
    /// which only the camera's program runs and the status panels, map and slot drum show. The longplay's battle
    /// opens at 878.0 s and its set program first speaks at 882.77 s.
    /// </summary>
    private int _entryFrames;

    /// <summary>
    /// The party members still to enter or in their entry: the frames until each comes onto the field and begins its
    /// entry motion, and that motion's length.
    /// </summary>
    private readonly Dictionary<BattleCombatant, (int Arrives, int Frames)> _entering = new();

    /// <summary>The enemies not yet on the field, by the frames until each fades in (unitCmdBtst).</summary>
    private readonly Dictionary<BattleCombatant, int> _enemiesEntering = new();

    /// <summary>
    /// The motion a member enters in and the one its weapons play with it (unitCmdBtst: 35 and 47, one-based in the
    /// member's pack; Shion's case swings open on 47).
    /// </summary>
    private const int EntryMotion = 35, EntryWeaponMotion = 47;

    /// <summary>The weapon motion that stops a unit's weapons' motions and puts them back in its hand (unitWpnMotSet 0xff).</summary>
    public const int WeaponsAtRest = 0xff;

    /// <summary>
    /// When the members enter (entryPhase26 loads each one's unit file in turn and gives it its entry command). The
    /// battle first shows in the swirl at 878.02 s of the longplay. Shion's case swings its barrels out (frame 38 of
    /// her entry) at 880.05 s, so she begins 46 frames into the battle. KOS-MOS, loaded next, begins hers at 880.0 s.
    /// </summary>
    private const int FirstEntryFrames = 46, EntryLoadFrames = 74;

    /// <summary>The frames until the battle's opening voice plays.</summary>
    private int _openingVoiceFrames;

    /// <summary>
    /// The frames before an entry's last at which the member goes over to standing: the stand motion blends in over
    /// 0.267 s (unitMotSetEx, 0x3e888889). The longplay's Shion lowers her case at 881.48 s, that much before her
    /// entry's last frame.
    /// </summary>
    private const int EntryBlendFrames = 16;

    /// <summary>The set program's handler for the battle's set, started when the units have entered.</summary>
    private string _setHandler = "";

    /// <summary>Whether a program holds the pad (VPAD_ENEBLE): the battle then takes only the buttons it presses.</summary>
    public bool VirtualPad { get; private set; }

    /// <summary>The buttons the program pressed this frame (VPAD_SET), in its bits.</summary>
    private int _virtualPress;

    /// <summary>The buttons of the virtual pad's bits, in order (the table at 0xa3eda8); L2, R2 and select take none.</summary>
    private static readonly GameAction[] VirtualButtons =
    {
        GameAction.Up, GameAction.Down, GameAction.Left, GameAction.Right, GameAction.Triangle, GameAction.Cross, GameAction.Square,
        GameAction.Circle, GameAction.L1, GameAction.None, GameAction.R1, GameAction.None, GameAction.Start, GameAction.None,
    };

    /// <summary>The buttons the program pressed this frame, which the battle takes as the player's.</summary>
    public IReadOnlyList<GameAction> TakeVirtualPress()
    {
        int pressed = _virtualPress;
        _virtualPress = 0;
        if (pressed == 0) return Array.Empty<GameAction>();
        return Enumerable.Range(0, VirtualButtons.Length).Where(bit => (pressed >> bit & 1) != 0 && VirtualButtons[bit] != GameAction.None).Select(bit => VirtualButtons[bit]).ToList();
    }

    /// <summary>
    /// Runs the set's code for a turn's start or end (thinkTurnStartExec, thinkTurnEndExec) in the set's context, r16
    /// the unit's number and r25 and r26 how many of the party and of the enemies still stand (unitLiveNumGet).
    /// </summary>
    private void TurnProgram(string entry, BattleCombatant unit)
    {
        if (_setProgram is not { } program) return;
        program.Set(0x8010, UnitNumber(unit));
        program.Set(0x8019, _party.Count(member => member.Alive));
        program.Set(0x801a, _enemies.Count(enemy => enemy.Alive));
        program.Script.InvokeHandler($"{_setHandler}.{entry}", null);
    }
    private const int EntryFrames = 286;

    /// <summary>
    /// The frames from the set program's start to the first turn's camera (camEventTurnStartSet, from battleCtrl):
    /// the longplay cuts to it at 883.17 s.
    /// </summary>
    private const int FirstTurnFrames = 24;

    /// <summary>
    /// Shows <paramref name="actor"/> using <paramref name="technique"/> on <paramref name="target"/>: the technique's
    /// camera (event 2, or 3 for a special technique), then the one after it (event 1). How long each holds is not yet
    /// the retail's, which follows the action's motions.
    /// </summary>
    /// <summary>
    /// The damage figures showing (objDmgNum): the struck unit's number, the damage, whether it was critical and the
    /// figure's ticks left. A figure lasts 31 of the battle objects' ticks, which run 30 a second, and bounces by the
    /// table at 0xa469c0 as it goes.
    /// </summary>
    private readonly List<(int Unit, int Value, bool Critical, StrikeHit Hit, int Ticks)> _figures = new();

    /// <summary>The member whose technique is playing, whose next step the command list offers.</summary>
    private BattleCombatant? _comboMember;

    /// <summary>
    /// The unit whose turn the screen shows: the battle's own turn has moved on when an action is chosen, but the
    /// status panels keep the acting member's glow and the order its place until the next turn's camera starts, as
    /// the longplay's do while Shion's Firecracker plays.
    /// </summary>
    private BattleCombatant? _turnShown;

    /// <summary>
    /// The motion a special's user charges in, and the frames the charge lasts before its own motion: the retail waits
    /// for the charge motion to end (scenarioBatExecPhase20 polls the model's 0x1000 flag), and motion 40's 30 frames
    /// take 60 battle steps; the longplay cuts to Lightning Blast's close-up between 284.9 and 286.9 (945.3 s).
    /// </summary>
    private const int SpecialChargeMotion = 40, SpecialChargeFrames = 60;

    /// <summary>
    /// The frames between a combo's technique ending and the next one's motion, or a special's charge: from the
    /// longplay's command (940.633 s), Shion leaps to Drone M and Knuckle strikes at 60 frames, Power Kick at about 147
    /// and Lightning Blast's ring rises at 225, its close-up at 282.
    /// </summary>
    private const int FollowLeadFrames = 8;

    /// <summary>The frames a technique's user stands between its choosing and its motion.</summary>
    private const int TechniqueLeadFrames = 20;

    /// <summary>The AP a command key's technique costs a member (keyCmdApGet).</summary>
    private const int TechniqueAp = 2;

    /// <summary>
    /// The AP <paramref name="member"/> pays for the command its keys <paramref name="keys"/> name (keyCmdApGet): a
    /// member's by its table at 0xa3d4f8, 2 a command but 6 for the lone circle's back-pack weapon (7); an A.G.W.S.'s
    /// the byte 0xf of the weapon the keys fire: 3 for the VX's SWD21AG, 4 for its SMG99AG.
    /// </summary>
    private int LiveAgwsWeapon(int unit, int slot)
    {
        if (unit >= 17 && slot is >= 0 and < 6 && _state != null)
            return _state.Agws(unit).Weapons[slot];
        return _state?.Units?.AgwsWeapon(unit, slot) ?? 0;
    }

    private int LiveAgwsTechnique(int unit, int slot, int offset) =>
        _state?.Units is { } units ? units.WeaponTechnique(LiveAgwsWeapon(unit, slot), offset) : 0;

    private int CommandAp(BattleCombatant member, IReadOnlyList<int> keys) =>
        member.IsAgws && _state?.Units is { } units && AgwsCommand(keys).Slot is >= 0 and var slot
            ? units.WeaponAp(LiveAgwsWeapon(member.CharacterId, slot)) : !member.IsAgws && keys is [4] ? BackPackAp : TechniqueAp;

    /// <summary>The AP a member's back-pack weapon command (7) costs (keyCmdApGet's table at 0xa3d4f8).</summary>
    private const int BackPackAp = 6;

    /// <summary>The AP a unit gains as its turn starts (calcTurnStart), and the most it holds (calcAp).</summary>
    private const int TurnAp = 4, MostAp = 6;

    /// <summary>The member whose turn has started but whose turn camera has not, and the AP the panels hold back until it does.</summary>
    private (BattleCombatant Member, int Ap)? _apUnshown;

    /// <summary>
    /// The keys the acting member has pressed this turn, numbered as their glyphs are (1 the square, 2 the triangle, 4 the
    /// circle), and the member whose turn stays open for its next key while its technique plays (keyCmdGet): the
    /// longplay's Shion presses square, square, circle for Knuckle, Power Kick and Lightning Blast (939.9–944.6 s).
    /// </summary>
    private readonly List<int> _comboKeys = new();
    private BattleCombatant? _comboOpen;
    /// <summary>
    /// The unit a member's command struck: its combo's keys go on striking it even once it has fallen, as the longplay's
    /// Lightning Blast still strikes the Drone M its Knuckle and Power Kick felled (944.6–949 s).
    /// </summary>
    private BattleCombatant? _comboTarget;

    /// <summary>
    /// The technique a member's combo last played, which the end of its turn hands camera event 1 (0x8012): the camera
    /// program locks the shot for a technique from 45 on, so the longplay's camera holds on Drone M after Lightning
    /// Blast (60) as Shion steps back (950.5 s), where a lower one would follow her home.
    /// </summary>
    private int _comboTechnique;

    /// <summary>Whether a member's turn waits for the next key of its combo.</summary>
    public bool ComboOpen => _comboOpen != null;

    /// <summary>
    /// The technique the keys <paramref name="keys"/> name for <paramref name="member"/> (keyCmdTblCha, keyCmd2tid): one
    /// key its first two slots, two its next four (square-square, square-triangle, triangle-triangle, triangle-square),
    /// and a circle after one or two keys its special; zero when they name none.
    /// </summary>
    private int ComboTechnique(BattleCombatant member, IReadOnlyList<int> keys)
    {
        if (_state?.Units is not { } units || keys.Count is < 1 or > 3) return 0;
        // An A.G.W.S. names its weapons instead (keyCmdTblAgws, keyCmd2wno): one key or two, each pair its command, each
        // command one of its three weapon slots; a key repeated plays the weapon's second technique.
        if (member.IsAgws)
            return AgwsCommand(keys) is var (weaponSlot, offset) and (>= 0, _) ? LiveAgwsTechnique(member.CharacterId, weaponSlot, offset) : 0;
        bool circle = keys[^1] == 4;
        // A lone circle, command 7, is the back-pack weapon's (keyCmd2tid): a unit whose flags hold 0x10 fires its second
        // weapon slot's technique (the weapon record's 0x14), KOS-MOS's F·GSHOT (2356 s).
        if (keys is [4])
            return ((member.Record?.Flags ?? 0) & 0x10) != 0 && units.AgwsWeapon(member.CharacterId, 1) > 0 ? units.AgwsTechnique(member.CharacterId, 1, 0x14) : 0;
        if (keys.Take(keys.Count - 1).Any(key => key == 4) || !circle && keys.Count == 3) return 0;
        int first = keys[0] == 1 ? 0 : 1;
        if (!circle)
            return units.Techniques(member.CharacterId)[keys.Count == 1 ? first : first == 0 ? (keys[1] == 1 ? 2 : 3) : (keys[1] == 2 ? 4 : 5)];
        int slot = keys.Count == 2 ? first : 2 + (first == 0 ? (keys[1] == 1 ? 0 : 1) : (keys[1] == 2 ? 2 : 3));
        // The member's own slots, as the Tech Attacks screen sets them.
        return _state.Vitals(member.CharacterId).Specials[slot];
    }

    /// <summary>The weapons' names, read once.</summary>
    private string[]? _weaponNames;

    /// <summary>Loads <paramref name="unit"/>'s weapons with the rounds they start with (unitParaInit).</summary>
    private void Arm(BattleCombatant unit)
    {
        if (_state?.Units is not { } units) return;
        for (int slot = 0; slot < unit.Ammo.Length; slot++)
        {
            int weapon = LiveAgwsWeapon(unit.CharacterId, slot);
            unit.Ammo[slot] = unit.IsAgws && weapon != units.AgwsWeapon(unit.CharacterId, slot)
                ? units.WeaponRounds(weapon)
                : units.StartingAmmo(unit.CharacterId, slot);
        }
    }

    /// <summary>
    /// The weapon slot <paramref name="member"/>'s keys fire (keyCmd2wno): an A.G.W.S.'s by its table, a member's the
    /// second for its lone circle (command 7, its back-pack weapon's) and the first otherwise.
    /// </summary>
    private static int WeaponSlot(BattleCombatant member, IReadOnlyList<int> keys) =>
        member.IsAgws ? AgwsCommand(keys).Slot : keys is [4] ? 1 : 0;

    /// <summary>
    /// Whether the weapon <paramref name="member"/>'s keys fire has the rounds to (calcWpnEnableChk): one that takes rounds
    /// needs its equipment's halfword after the side set and a round left.
    /// </summary>
    private bool Loaded(BattleCombatant member, IReadOnlyList<int> keys)
    {
        int slot = WeaponSlot(member, keys);
        if (_state?.Units is not { } units || slot is < 0 or > 2) return true;
        int weapon = LiveAgwsWeapon(member.CharacterId, slot);
        bool hasAmmoPool = member.IsAgws && weapon != units.AgwsWeapon(member.CharacterId, slot)
            ? units.WeaponRounds(weapon) > 0
            : units.StartingAmmo(member.CharacterId, slot) > 0;
        return weapon < 1 || units.WeaponRounds(weapon) == 0 || hasAmmoPool && member.Ammo[slot] > 0;
    }

    /// <summary>Spends the round the weapon <paramref name="member"/>'s keys fire takes (calcWpnUse); 255 is for ever.</summary>
    private void Fire(BattleCombatant member, IReadOnlyList<int> keys)
    {
        int slot = WeaponSlot(member, keys);
        if (_state?.Units is not { } units || slot is < 0 or > 2) return;
        if (units.WeaponRounds(LiveAgwsWeapon(member.CharacterId, slot)) > 0 && member.Ammo[slot] != 255) member.Ammo[slot] = Math.Max(0, member.Ammo[slot] - 1);
    }

    /// <summary>
    /// The weapon slot an A.G.W.S.'s keys name and the offset of the technique they play in its weapon's record
    /// (keyCmdTblAgws, keyCmd2wno's table at 0xa43f10 by the command less one, keyCmd2tid): the square, command 1, is the
    /// first slot's weapon and the triangle, 2, the second's, as the longplay's VX shows SWD21AG over SMG99AG (1704 s);
    /// two squares (3), two triangles (5) or two circles (10) play the weapon's second technique (0x16). A slot of -1 for
    /// keys that name none.
    /// </summary>
    private static (int Slot, int Offset) AgwsCommand(IReadOnlyList<int> keys)
    {
        if (keys.Count is < 1 or > 2) return (-1, 0);
        int command = keys.Count == 1 ? keys[0] switch { 1 => 1, 2 => 2, _ => 7 }
            : (keys[0], keys[1]) switch { (1, 1) => 3, (1, 2) => 4, (1, 4) => 11, (2, 2) => 5, (2, 1) => 6, (4, 1) => 8, (4, 2) => 9, (4, 4) => 10, _ => 12 };
        int slot = command switch { 1 or 3 or 6 or 8 => 0, 2 or 4 or 5 or 9 => 1, _ => 2 };
        return (slot, command is 3 or 5 or 10 ? 0x16 : 0x14);
    }

    /// <summary>Whether a key may yet carry <paramref name="member"/>'s combo on after the keys it has pressed.</summary>
    private bool ComboGoesOn(BattleCombatant member) =>
        _party.Contains(member) && member.Alive && _enemies.Any(e => e.Alive) && _comboKeys.Count is 1 or 2
        && _comboKeys[^1] != 4 && new[] { 1, 2, 4 }.Any(key => ComboTechnique(member, _comboKeys.Append(key).ToList()) > 0
            && member.Ap >= CommandAp(member, _comboKeys.Append(key).ToList()) && Loaded(member, _comboKeys.Append(key).ToList()));

    /// <summary>
    /// Carries the open combo on with key <paramref name="key"/> (1 the square, 2 the triangle, 4 the circle): its
    /// technique plays after the one playing, for its AP (keyCmdApGet, 2 a key).
    /// </summary>
    public void Combo(int key)
    {
        if (_comboOpen is not { } actor || !_active) return;
        int technique = ComboTechnique(actor, _comboKeys.Append(key).ToList());
        // manInput: a command key its AP pays for plays the system's sound 1, one it cannot pays 5 (keyCmdApGet).
        var pressed = _comboKeys.Append(key).ToList();
        int cost = CommandAp(actor, pressed);
        if (technique == 0 || actor.Ap < cost || !Loaded(actor, pressed) || (_comboTarget ?? CurrentTarget()) is not { } target) { _sounds.Add(SoundRefused); return; }
        _sounds.Add(SoundTaken);
        _comboKeys.Add(key);
        actor.Ap -= cost;
        Fire(actor, pressed);
        var slot = CurrentEventSlot;
        int damage = RetailDamage(actor, target, technique, WeaponSlot(actor, pressed)) ?? Math.Max(1, actor.EffectiveAttack * 2 - target.EffectiveDefense);
        ShowAction(actor, technique, target, damage, lead: false, returns: false);
        bool standing = target.Hp > 0;
        Land(actor, target, damage, technique);
        Counter(actor, target, technique);
        // A Tech Attack counts its uses and the enemies it fells, as the Tech Attacks screen's Set step shows them.
        if (_state != null && actor.CharacterId > 0 && _state.Vitals(actor.CharacterId).TechAttacks.TryGetValue(technique, out var attack))
        {
            attack.Used++;
            if (standing && target.Hp == 0) attack.Defeated++;
        }
        GainBoost(actor, technique, slot);
        _log = $"{actor.Name} follows on {target.Name} for {damage} damage!";
        Settle(actor, slot, extraTurn: false);
    }

    /// <summary>Ends the open combo: the member's turn ends with the techniques it has played.</summary>
    public void EndCombo()
    {
        if (_comboOpen is not { } actor) return;
        // manInput: the cross (pad 0x40) ends the keys with the system's sound 2.
        _sounds.Add(SoundCross);
        _comboOpen = null;
        _comboKeys.Clear();
        ShowFalls(actor, _comboTechnique);
        if (!_active) return;
        FinishTurn(actor, extraTurn: false);
    }
    private static readonly int[] FigureBounce = { 0, 8, 14, 8, 0, -8, -14, -3, 0, 3, 6, 5, 0, -3, -5, -3, 0, 3, 4, 2, 0, -1, 0, 0, 0, 0, 0, 0, 0, 0, 0 };

    /// <remarks>
    /// A combo's later techniques follow the one before as it ends, without the first one's lead (<paramref name="lead"/>),
    /// and a member stands back only when its turn ends (<see cref="ShowReturn"/>), not between them
    /// (<paramref name="returns"/>): the longplay's Lightning Blast bursts 486 frames after the combo's Knuckle is chosen.
    /// </remarks>
    private void ShowAction(BattleCombatant actor, int technique, BattleCombatant target, int damage, bool lead = true, bool returns = true, Action? landed = null)
    {
        _comboTechnique = technique;
        // scenarioCam gives an A.G.W.S. (its unit's 0x40) no camera of its own: the shot is its effect's.
        int camera = actor.IsAgws ? 0 : _state?.Units is { } units ? units.CameraEvent(technique) : 2;
        int motion = technique > 0 && _state?.Units is { } table ? table.Motion(technique) : 0;
        // A special plays its own pack's motion, and its user's weapons that pack's motion two after it.
        string? pack = technique > 0 && _state?.Units is { } packs ? actor.IsAgws ? AgwsPack(actor, technique) : TechniquePack(packs.MotionPack(technique)) : null;
        // A weapon's pack (an A.G.W.S.'s, a member's back-pack weapon's) is not a special's: the technique keeps its
        // camera and its user its face.
        bool special = pack != null && !actor.IsAgws && _state!.Units!.Special(technique);
        // A member's technique with a pack of its own (groups 2, 5 and 6: a special, a back-pack weapon's F·GSHOT) runs
        // its effect from the motion's start (scenarioBatExecPhase30's scenarioEffCall after dataUnitFileLoadMotSp2), and
        // the effect's camera with it, since scenarioCam gives such a technique none.
        bool timeline = pack != null && !actor.IsAgws;
        bool critical = Critical;
        var met = Hit;
        // The user plays the technique's motion (scenarioBatExecPhase30); the target is struck (unitCmdDmg's motion 4)
        // at each of the motion's strike frames, or when it ends if it names none (scenarioBatExecPhase40), and the
        // action ends with the user's motion (scenarioSrcEndChk). The battle steps 60 times a second, the motions 30.
        string[]? models = _catalog?.BattleModels();
        var timing = models != null && actor.CharacterId > 0 && actor.CharacterId < models.Length ? _catalog!.BattleMotionTiming(pack ?? models[actor.CharacterId], motion) : null;
        int length = timing is { } known ? Math.Max(2, known.Frames * 2) : 90;
        int[] hits = timing is { Hits.Length: > 0 } struck ? struck.Hits.Select(frame => Math.Clamp(frame * 2, 1, length)).Order().ToArray() : new[] { timing != null ? length : 40 };
        int at = hits[0];
        // The technique's effect (scenarioEffCall) bursts on the unit it reaches as the first strike lands: the
        // longplay's Firecracker flashes and bursts on its Drone with the damage, 0.9 s into Shion's motion.
        int effect = technique > 0 && _state?.Units is { } effects ? effects.Effect(technique) : 0;
        // A special's action goes on until its effect has run out (scenarioSrcEndChk's sefIsFinishEffect), not only its
        // motion: the longplay's Shion leaves Drone M at 950.4 s, as c_so07's 153 frames end, not as the motion's 140 do.
        if (timeline && effect > 0 && _catalog?.Effect(effect) is { } running) length = Math.Max(length, running.Frames * 2);
        // The technique's camera starts and the list offers the next step as it is chosen (scenarioBatExecPhase10); its
        // user stands a while before it turns and moves: the longplay's Firecracker strikes 70 frames after the list
        // changes (924.3 s), 50 of them its motion's.
        var keys = _comboKeys.ToArray();
        // The list offers the next step as the technique is chosen; its camera starts with its motion, a lead later
        // (the longplay's combo cuts to Knuckle 42 frames after the list changes, 940.6 s).
        // A technique at close quarters first takes its user to the target, once a turn (unitCmdListSet's flag 0x100):
        // it leaps or hovers there while the command view holds, and the technique's lead follows; enemies too (the
        // longplay's Attack Drone glides to KOS-MOS, 935.5 s).
        bool closes = technique > 0 && lead && _state?.Units is { } reach && reach.Closes(technique) && !_standing.ContainsKey(actor)
            && UnitIndex(actor) >= 0 && UnitIndex(target) >= 0 && Moves(actor);
        if (closes)
        {
            var landing = Closing(actor, target);
            _standing[actor] = UnitBase(UnitNumber(actor), 0).At with { Y = 0f };
            int leapFrames = LeapFrames(actor, _standing[actor], landing);
            _shows.Enqueue((0, actor, technique, target, leapFrames, () =>
            {
                if (UnitIndex(actor) is >= 0 and var turning && UnitIndex(target) is >= 0 and var faced) _turns.Add((turning, faced));
                StartLeap(actor, landing, home: false);
            }));
        }
        _shows.Enqueue((0, actor, technique, target, technique > 0 ? (lead ? TechniqueLeadFrames : FollowLeadFrames) : 0, () =>
        {
            // While a member's technique plays, the list offers the next step (menuKeyGuideDisp), after the keys pressed.
            if (_party.Contains(actor) && keys.Length is 1 or 2) _comboMember = actor;
            else _comboMember = null;
        }));
        // A special's user first charges (scenarioBatExecPhase20): it plays its motion 40 and its decoration of kind 1
        // while its pack loads. The longplay's Shion stands in a ring of light from 944.3 s to the close-up at 945.4 s.
        if (special)
            _shows.Enqueue((camera, actor, technique, target, SpecialChargeFrames, () =>
            {
                Play(actor, SpecialChargeMotion);
                Face(actor, 54);
                _sounds.Add(SoundSpecialCharge);
                UnitSound(actor, 23, 8);
                if (UnitIndex(actor) is >= 0 and var charging && _catalog?.Decoration(actor.CharacterId, 1) is > 0 and var decoration)
                    StartEffect(decoration, charging, charging);
            }));
        int soundKind = TechniqueSoundKind(actor, technique);
        _shows.Enqueue((special ? 0 : camera, actor, technique, target, at, () =>
        {
            if (UnitIndex(actor) is >= 0 and var turning && UnitIndex(target) is >= 0 and var faced) _turns.Add((turning, faced));
            Play(actor, motion, weapon: special ? motion + 2 : pack != null && actor.IsAgws ? AgwsWeaponMotion : 0, pack: pack);
            if (special) Face(actor, 53);
            // scenarioBatExecPhase30: the technique's bank plays its sound 1, or 0x21 for a member's fourth or sixth
            // technique, the second of the file it shares (sndConvSe).
            if (soundKind > 0) UnitSound(actor, soundKind, !_enemies.Contains(actor) && soundKind is 6 or 8 ? 0x21 : 1);
            // A special's effect runs its own timeline from the motion's start, its camera with it (c_so07: the close-up
            // from 945.27 s, the burst and the wide shot 72 steps on, 947.6 s).
            if (timeline && effect > 0 && UnitIndex(actor) is >= 0 and var user && UnitIndex(target) is >= 0 and var reached)
                StartEffect(effect, user, reached);
        }));
        // The damage stands over the target as the technique's last hit lands (scenarioBatExecMain's dmgValPut at the
        // hit one short of its count), and a critical strike slides the HI-CRITICAL banner in with it (menuCritDispOn)
        // until the camera turns away: the longplay's Lightning Blast puts its 51 up at its sixth strike (948.7 s).
        int shown = technique > 0 && _state?.Units is { } counts ? Math.Clamp(counts.Hits(technique) - 1, 0, hits.Length - 1) : 0;
        // calcDmg's kind picks the target's damage motion (unitCmdDmg): 4, 5 for a critical strike (calcCrit's 0x100),
        // or 38 when the strike blows a party member back (futtobiChk): a technique flagged so (halfword 2, 0x100)
        // throws a member standing in a front place (0 to 3) into the one behind it, if no member stands there.
        bool blown = _state?.Units is { } blows && blows.BlowsBack(technique) && _party.Contains(target) && ((target.Record?.Flags ?? 0) & 0x40) == 0
            && target.CharacterId is < 0xbb or >= 0xc3 && Math.Abs(target.Place) < 4
            && !_party.Any(member => Math.Abs(member.Place) == Math.Abs(target.Place) + 3);
        // A missed strike plays the target's evasion, motion 26 (unitCmdEva); a guarded one its motion 30, and 28 after
        // it unless it was guarding (unitCmdDef).
        blown &= met == StrikeHit.Struck;
        int struckMotion = met switch { StrikeHit.Missed => 26, StrikeHit.Guarded => 30, _ => blown ? 38 : critical ? 5 : 4 };
        int MotionFrames(int number) => models != null && target.CharacterId > 0 && target.CharacterId < models.Length
            && _catalog!.BattleMotionTiming(models[target.CharacterId], number) is { } struckTiming ? struckTiming.Frames * 2 : 2;
        int recover = MotionFrames(struckMotion);
        int then = met == StrikeHit.Guarded && !target.Guarding ? 28 : 0;
        int thenFrames = then > 0 ? MotionFrames(then) : 0;
        for (int hit = 0; hit < hits.Length; hit++)
        {
            int strike = hit;
            // A show lasts a step past its count, so the strikes wait one short of their spacing: Lightning Blast's
            // six strikes 12 steps apart put its 51 up at 491, as the longplay's does (948.7 s), not five steps late.
            int next = hit + 1 < hits.Length ? hits[hit + 1] : Math.Max(length, hits[hit] + 30);
            bool first = hit == 0, last = hit == shown;
            _shows.Enqueue((0, null, 0, null, Math.Max(1, next - hits[hit] - 1), () =>
            {
                // Each strike sounds from the technique's bank (scenarioBatExecMain on its effect's signal: sndConvHitSe's
                // 2, or 0x22 for the second of a shared file, and the strike's count) and plays the target's damage
                // motion (unitCmdDmg), which stands it again; the target cries from its damage bank by the damage's kind.
                if (soundKind > 0) UnitSound(actor, soundKind, (soundKind is 6 or 8 ? 0x22 : 2) + strike);
                // The cry sounds once, at the first strike: the longplay's Shion cries once at each eight-strike Beam E/B
                // (2154.66 s, with the beam's first hit sound at 2154.59 s).
                if (met == StrikeHit.Struck && first) UnitSound(target, 2, (blown ? 2 : critical ? 1 : 0) + 1);
                Play(target, struckMotion);
                if (met == StrikeHit.Struck) Face(target, struckMotion == 4 ? 58 : 59);
                _recovering[target] = (recover, blown, then, thenFrames);
                if (first && !timeline && effect > 0 && UnitIndex(actor) is >= 0 and var source && UnitIndex(target) is >= 0 and var reached)
                    StartEffect(effect, source, reached);
                if (!last) return;
                landed?.Invoke();
                if (critical) (_bannerX, _bannerKind) = (BannerFrom, 0);
                if (UnitIndex(target) is >= 0 and var unit) _figures.Add((unit, damage, critical, met, 30));
            }));
        }
        // A unit struck down falls in its pack's motion 6 (unitCmdDead) once the strikes have landed; an enemy then leaves
        // the field (unitTelOut) as the camera turns away, while a fallen member stays where it lies.
        bool kills = target.Hp - damage <= 0;
        // A member's combo strikes on at the unit it fells, which falls once the combo is over (ShowFalls), as the
        // longplay's Drone M falls only after Shion's Lightning Blast (949 s); a unit falls once.
        bool deferred = kills && _party.Contains(actor);
        if (deferred && !_felled.Contains(target)) _felled.Add(target);
        if (returns) ShowReturn(actor, technique);
        if (kills && !deferred) ShowFall(target);
    }

    /// <summary>The units a member's open combo has felled, which fall when the combo is over.</summary>
    private readonly List<BattleCombatant> _felled = new();

    /// <summary>
    /// A unit struck down falls in its pack's motion 6 and an enemy then leaves the field (unitCmdDead, unitTelOut) in
    /// its death effect (decoEffCall). battleExecDead only sets that going once every unit stands still, and the turn
    /// goes on while it plays: the longplay's Drone G1 flashes green at 2204.73 s and KOS-MOS's list is up 0.14 s on,
    /// its fall still to come. Only a points banner holds the turn (battleExec's step 9), 60 passes of the loop: Drone M
    /// bleeds from 951.27 s and the next list comes up at 953.25.
    /// </summary>
    private void ShowFall(BattleCombatant target)
    {
        // A kill in the points slot names its multiplier on the banner as the unit falls (battleExecDead): the
        // longplay's POINT ×02 comes up as Drone M falls after Shion's combo (951 s), the HI-CRITICAL banner before it.
        int pointsBanner = CurrentEventSlot == BattleEventSlotKind.PointsX2 ? _pointsTimes == 10 ? 3 : _pointsTimes == 4 ? 2 : 1 : 0;
        string[]? models = _catalog?.BattleModels();
        var fall = models != null && target.CharacterId > 0 && target.CharacterId < models.Length ? _catalog!.BattleMotionTiming(models[target.CharacterId], 6) : null;
        int frames = fall is { } falling ? Math.Max(2, falling.Frames * 2) : 60;
        ShowStill();
        _shows.Enqueue((0, null, 0, null, pointsBanner > 0 ? PointsBannerFrames : 0, () =>
        {
            Play(target, 6);
            UnitSound(target, 2, 4);
            if (_enemies.Contains(target) && UnitIndex(target) is >= 0 and var falls) StartEffect(DeathEffect(target), falls, falls);
            // unitCmdDead: an enemy (its object's 0x40, set by unitCreate) falls with the system's sound 0x23 when its
            // record's 0x1c holds 0x1000, 0x22 when it holds 0x2000, and 0x21 otherwise.
            if (_enemies.Contains(target) && _state?.Units is { } units)
            {
                int kind = RecordField(target, 0x1c, 2);
                _sounds.Add((kind & 0x1000) != 0 ? 0x23 : (kind & 0x2000) != 0 ? 0x22 : 0x21);
            }
            if (pointsBanner > 0) (_bannerX, _bannerKind) = (BannerFrom, pointsBanner);
            _falling.Add((target, frames));
        }));
    }

    /// <summary>The frames a points banner holds the turn after a kill: battleExec's 60 passes, 30 a second.</summary>
    private const int PointsBannerFrames = 120;

    /// <summary>The units struck, the frames until their damage motion ends and whether the strike blew them back.</summary>
    private readonly Dictionary<BattleCombatant, (int Frames, bool Blown, int Then, int ThenFrames)> _recovering = new();

    /// <summary>The units falling and the frames until their fall ends, when an enemy leaves the field.</summary>
    private readonly List<(BattleCombatant Unit, int Frames)> _falling = new();

    /// <summary>A fallen enemy leaves the field (unitTelOut) once its fall has ended; a fallen member stays where it lies.</summary>
    private void Leave(BattleCombatant target)
    {
        if (_enemies.Contains(target) && UnitIndex(target) is >= 0 and var gone) _shown.Add((gone, false, true));
    }

    /// <summary>The units the combo that has just ended felled fall once <paramref name="returning"/>, its user, is back.</summary>
    private void ShowFalls(BattleCombatant? returning, int technique)
    {
        if (returning != null) ShowReturn(returning, technique);
        foreach (var target in _felled) ShowFall(target);
        _felled.Clear();
    }

    /// <summary>
    /// The end of a unit's action (scenarioSrcEndChk): the camera takes event 1, and the unit stands again, turned back
    /// the way its place faces.
    /// </summary>
    private void ShowReturn(BattleCombatant actor, int technique)
    {
        // A unit that moved to its target goes back to its place (unitCmdListSet's end: unitCmdMovePos).
        if (_standing.ContainsKey(actor) && UnitIndex(actor) >= 0 && _places != null && Math.Abs(actor.Place) < _places.Length)
        {
            var (x, z) = _places[Math.Abs(actor.Place)];
            var home = new Vector3(_party.Contains(actor) ? -x : x, 0f, z);
            _shows.Enqueue((0, actor, technique, null, 0, () => StartLeap(actor, home, home: true, back: true)));
        }
        _shows.Enqueue((1, actor, technique, null, 30, () =>
        {
            if (UnitIndex(actor) is >= 0 and var returning) _turns.Add((returning, -1));
            if (!_leaps.Any(leap => leap.Unit == actor)) Play(actor, StandMotion(actor), loop: true);
            Face(actor, 53);
            _comboMember = null;
        }));
        ShowStill();
    }

    /// <summary>
    /// battleExec's step 7 (busyUnitChk(2)): an action is over once every unit stands still, the units it struck among
    /// them, whose damage motions run on: the longplay's Drone G1 takes S-SAULT's critical 45 at 2174.0 s and plays
    /// motion 5's 69 steps before it falls and Shion's turn comes (2176.4 s).
    /// </summary>
    private void ShowStill() =>
        _shows.Enqueue((0, null, 0, null, 0, () => _showFrames = Math.Max(_showFrames, _recovering.Values.Select(struck => struck.Frames).DefaultIfEmpty().Max())));

    /// <summary>Runs one frame of the battle: its programs, the camera's moves and the message's time.</summary>
    /// <remarks>An ended battle still plays out the actions it was showing, and withdraws its screen when they are done.</remarks>
    public void Step()
    {
        if (!_active && !Busy) return;
        if (_active) _battleFrames++;
        // The menu's object steps once a pass of the battle's 30 Hz loop: its rows fan out and the chosen row's frame grows.
        if (_menuOpen && _battleFrames % CameraStepFrames == 0)
        {
            if (_menuUnfold < MenuUnfoldSteps) _menuUnfold++;
            if (_menuStep < Installation.RetailInstallation.BattleMenuFrames - 1) _menuStep++;
        }
        // unitCmdDmg, once the damage motion has ended: a member blown back now stands in the place behind (dataPosTblGet
        // of its place and 3), and a unit still standing goes back to its stand (unitMotStandSet).
        foreach (var (unit, struck) in _recovering.ToList())
        {
            if (struck.Frames > 1) { _recovering[unit] = struck with { Frames = struck.Frames - 1 }; continue; }
            // unitCmdDef: a unit that guards a strike it was not guarding against plays motion 28 after its 30.
            if (struck.Then > 0) { Play(unit, struck.Then); _recovering[unit] = (Math.Max(1, struck.ThenFrames), false, 0, 0); continue; }
            _recovering.Remove(unit);
            if (struck.Blown && UnitIndex(unit) is >= 0 and var thrown && _places != null && Math.Abs(unit.Place) + 3 < _places.Length)
            {
                unit.Place = -(Math.Abs(unit.Place) + 3);
                var (x, z) = _places[-unit.Place];
                _moves.Add((thrown, new Vector3(-x, 0f, z)));
            }
            if (unit.Alive) Play(unit, StandMotion(unit), loop: true);
            // Face 0x35, or 0x37 for a unit asleep (group 1's 0x2000).
            Face(unit, Holds(unit, 1, 0x2000) ? 55 : 53);
        }
        for (int index = _falling.Count - 1; index >= 0; index--)
        {
            var (unit, frames) = _falling[index];
            if (frames > 1) { _falling[index] = (unit, frames - 1); continue; }
            _falling.RemoveAt(index);
            Leave(unit);
        }
        if (_resultPage > 0) _resultFrames++;
        else if (_resultPending && _showFrames == 0 && _shows.Count == 0) { _resultPending = false; _resultPage = 1; _resultFrames = 0; _resultBackdrop = new RetailMenuBackdrop(Random.Shared); }
        if (_bannerX is { } banner) _bannerX = banner + (BannerTo - banner) / 4f;
        if ((_statusFrame & 1) == 0)
            for (int index = _figures.Count - 1; index >= 0; index--)
                if (_figures[index].Ticks == 0) _figures.RemoveAt(index);
                else _figures[index] = _figures[index] with { Ticks = _figures[index].Ticks - 1 };
        StepLeaps();
        if (_showFrames > 0) _showFrames--;
        // A combo no key has carried on ends with the last of its techniques.
        else if (_shows.Count == 0 && _comboOpen != null) EndCombo();
        else if (_shows.TryDequeue(out var show))
        {
            if (show.Event > 0) CameraEvent(show.Event, show.Source, show.Technique, show.Other);
            _showFrames = show.Frames;
            show.Start?.Invoke();
        }
        // The camera's program runs once a pass of the battle's loop (battleProc's thinkProcessExec), 30 times a second,
        // so its waits count passes of two frames: Firecracker's close-up holds its 24 before the next roll.
        if (_cameraPass = !_cameraPass) _camera?.Script.Advance();
        foreach (var member in _entering.Keys.ToList())
        {
            var (arrives, frames) = _entering[member];
            if (arrives > 0)
            {
                _entering[member] = (arrives - 1, frames);
                // unitCmdBtst's next step fades the member in (unitTelIn) as its entry motion plays.
                if (arrives == 1 && UnitIndex(member) is >= 0 and var unit) { _shown.Add((unit, true, true)); Play(member, EntryMotion, weapon: EntryWeaponMotion); Face(member, 53); }
            }
            else if (frames > 1) _entering[member] = (0, frames - 1);
            // The member stands, and its weapons' motions stop with the entry (unitMotStandSet, unitWpnMotSet 0xff).
            else { _entering.Remove(member); Play(member, 1, loop: true, weapon: WeaponsAtRest); }
        }
        foreach (var (enemy, arrives) in _enemiesEntering.ToList())
        {
            if (arrives > 1) { _enemiesEntering[enemy] = arrives - 1; continue; }
            _enemiesEntering.Remove(enemy);
            if (UnitIndex(enemy) is >= 0 and var unit) _shown.Add((unit, true, true));
        }
        // The units enter before the battle's programs start; the first turn then opens with its camera.
        if (_openingVoiceFrames > 0 && --_openingVoiceFrames == 0) BattleVoice(start: true, null);
        if (_entryFrames > 0 && --_entryFrames == 0)
        {
            _setProgram?.Script.InvokeHandler(_setHandler, null);
            // The first turn started with the battle, before its programs could (battleCtrl's first calcTurnStart).
            if (_stockAt < _stock.Count) TurnProgram("start", _stock[_stockAt]);
            if (_stockAt < _stock.Count && _party.Contains(_stock[_stockAt]))
            {
                _shows.Enqueue((0, null, 0, null, FirstTurnFrames, null));
                var first = _stock[_stockAt];
                int firstSlot = _eventSlot;
                var firstOrder = UpcomingTurns().ToList();
                _shows.Enqueue((6, first, 0, CurrentTarget(), 0, () => { (_turnShown, _slotShown, _orderShown) = (first, firstSlot, firstOrder); _apUnshown = null; }));
            }
        }
        if (_entryFrames == 0)
        {
            _virtualPress = 0;
            _setProgram?.Script.Advance();
            foreach (var (mind, _) in _minds.Values) mind.Script.Advance();
        }
        if (_messageFrames > 0 && --_messageFrames == 0) Message = null;
        if (Message != null) _messageTyped++;
        if (_camera != null && _effectCamera != null && ++_effectCameraFrames % CameraStepFrames == 0) StepEffectCamera();
        if (_camera != null && _shakeAngles != 0 && ++_shakeFrames % CameraStepFrames == 0) StepShake();
        if (_camera != null)
        {
            if (_targetFrames > 0 && _targetElapsed < _targetFrames)
            {
                _target = Moved(_targetFrom, Place(_targetTo), _targetAround, _targetCurve, ++_targetElapsed, _targetFrames);
                if (_targetElapsed == _targetFrames) _targetPoint = _targetTo;
            }
            else _target = Place(_targetPoint);
            if (_eyeFrames > 0 && _eyeElapsed < _eyeFrames)
            {
                _eye = Moved(_eyeFrom, Place(_eyeTo), _eyeAround, _eyeCurve, ++_eyeElapsed, _eyeFrames);
                if (_eyeElapsed == _eyeFrames) _eyePoint = _eyeTo;
            }
            else _eye = Place(_eyePoint);
        }
        if (_camera != null && _lensFrames > 0 && _lensElapsed < _lensFrames)
            _perspective = _lensFrom + (_lensTo - _lensFrom) * (++_lensElapsed / (float)_lensFrames);
        if (_camera != null && Shaken(_eye, _target) is var (shaken, roll)) View = (_eye, shaken, VerticalField, roll);
        if (!_active && !Busy) Withdraw();
    }

    /// <summary>
    /// Where a moving camera point stands <paramref name="elapsed"/> frames into a move of <paramref name="frames"/>
    /// (MCamMoveProc_Coord). The share of the way follows the move's curve (MCamMoveProc_CalcRatio): 0 evenly, 1
    /// easing in and out, 2 easing in, 3 easing out. A straight move goes along the line; a swinging one turns its
    /// bearing and slope from the point it swings round and changes its distance from it, each by that share, the
    /// turns the short way round. Map 1's opening (event 4's last branch) swings both points so, over 100 steps.
    /// </summary>
    private static Vector3 Moved(Vector3 from, Vector3 to, Vector3? around, int curve, int elapsed, int frames)
    {
        float share = elapsed / (float)frames;
        share = curve switch
        {
            1 => (1f - MathF.Cos(MathF.PI * share)) * 0.5f,
            2 => 1f - MathF.Cos(MathF.PI * 0.5f * share),
            3 => MathF.Sin(MathF.PI * 0.5f * share),
            _ => share,
        };
        if (around is not { } centre) return Vector3.Lerp(from, to, share);
        static (float Bearing, float Slope, float Length) Polar(Vector3 offset) =>
            (MathF.Atan2(offset.X, offset.Z), MathF.Atan2(offset.Y, MathF.Sqrt(offset.X * offset.X + offset.Z * offset.Z)), offset.Length());
        static float Turn(float a, float b) => MathF.IEEERemainder(b - a, MathF.Tau);
        var (b0, s0, l0) = Polar(from - centre);
        var (b1, s1, l1) = Polar(to - centre);
        float bearing = b0 + Turn(b0, b1) * share, slope = s0 + Turn(s0, s1) * share, length = l0 + (l1 - l0) * share;
        return centre + length * new Vector3(MathF.Sin(bearing) * MathF.Cos(slope), MathF.Sin(slope), MathF.Cos(bearing) * MathF.Cos(slope));
    }

    /// <summary>The player confirms: a message that waits for the button goes on.</summary>
    public bool Confirm()
    {
        // The result screen's circle turns its page (○ Next) and closes it from the last (○ End), once it has faded in.
        if (_resultPage > 0)
        {
            if (_resultFrames < ResultShown + ResultSettled) return true;
            _resultPage = _resultPage == 1 ? 2 : 0;
            _secondPageFrom = _resultFrames;
            // The last page's close ends the battle's screen: nothing presents it again, so its windows come off now.
            if (_resultPage == 0 && !_active && !Busy) Withdraw();
            return true;
        }
        // A press ends the victory before its motions do (battleAfter's dataPadRead): the longplay's player cuts KOS-MOS's
        // victory to black 72 frames in (971.85 s).
        if (_victory)
        {
            _showFrames = 0;
            return true;
        }
        if (Message is not { Waiting: true } window) return false;
        window.Press(FieldWindow.ConfirmKey);
        if (!window.Open) Message = null;
        return true;
    }

    /// <summary>
    /// The text of a battle message as the window shows it. The disc's text is EUC-JP: a pair of bytes from 0xa1 up is
    /// one wide character, and the full-width space (0xa1 0xa1) that opens each line is the window's own margin.
    /// </summary>
    private static string[] MessageLines(string text)
    {
        var lines = new List<string>();
        foreach (string line in text.Trim('\n').Split('\n'))
        {
            var built = new System.Text.StringBuilder();
            for (int at = 0; at < line.Length; at++)
            {
                char c = line[at];
                if (c >= 0xa1 && at + 1 < line.Length && line[at + 1] >= 0xa1)
                {
                    if (c == 0xa1 && line[at + 1] == 0xa1) { if (built.ToString().Trim().Length > 0) built.Append(' '); }
                    at++;
                    continue;
                }
                if (c < 0x20) continue;
                built.Append(c);
            }
            lines.Add(built.ToString());
        }
        return lines.ToArray();
    }

    /// <summary>The battle map the battle is fought on: its floor and its camera program.</summary>
    public int Map { get; private set; }

    /// <summary>
    /// Loads the battle's programs: battle map <paramref name="map"/>'s camera, and the monster set's own code from
    /// the AI file of <paramref name="caller"/>, the map the battle was called on (thinkMapGet).
    /// </summary>
    private void LoadPrograms(int caller, int map, int set)
    {
        _camera = null;
        Light = BattleLight.Default;
        _setProgram = null;
        (VirtualPad, _virtualPress) = (false, 0);
        _counterCommands.Clear();
        _minds.Clear();
        View = null;
        _perspective = 0f;
        Message = null;
        _cameraMode = 0;
        _targetFrames = _eyeFrames = 0;
        _targetPoint = _eyePoint = _targetTo = _eyeTo = CameraPoint.At(Vector3.Zero);
        _effectCamera = null;
        _shakeAngles = 0;
        _lensFrames = 0;
        _standing.Clear();
        _leaps.Clear();
        _moves.Clear();
        _shows.Clear();
        _falling.Clear();
        _recovering.Clear();
        _unstruck.Clear();
        _panelShown.Clear();
        _messagesHeld = 0;
        _showFrames = 0;
        _motions.Clear();
        _faces.Clear();
        _shown.Clear();
        _bannerX = null;
        _turnShown = null;
        _apUnshown = null;
        _mapHeight = MapOpen;
        _panelTop = PanelFrom;
        _mapTop = MapFrom;
        _panelWait = PanelWaitFrames;
        _figures.Clear();
        _felled.Clear();
        _comboTarget = null;
        _eventSlot = -1;
        _slotShown = -1;
        _orderShown = null;
        _gained = default;
        _spoils.Clear();
        _counted.Clear();
        _rewards.Clear();
        RewardMoney = 0;
        _resultRows.Clear();
        _resultPending = _victory = false;
        _resultPage = _resultFrames = _battleFrames = 0;
        _drumAngle = 3 * MathF.PI / 2;
        if (_catalog == null) return;
        if (_catalog.InstalledPath($"battle/camera/{map:000}") is { } imagePath && _catalog.InstalledPath($"battle/camera/{map:000}.flows") is { } flowsPath)
        {
            const float Unit = 0.01f;
            ThinkContext? context = null;
            // A fixed point (CAM_SET_POS) is measured with the enemies toward -x: the battle space the units stand in,
            // mirrored across its z axis. Map 1's opening (event 4, its last branch) then swings toward Shion near and
            // KOS-MOS behind her with the enemies out of sight, the longplay's close shot (880 s).
            Vector3 Point(NativeCall call) => new Vector3(-context!.Value(call.Ints[0]), context.Value(call.Ints[1]), context.Value(call.Ints[2])) * Unit;
            // The point the mode names: the target or the eye (setting it stops its move), or where either is to move.
            CameraPoint Named() => _cameraMode switch { 1 => _targetPoint, 0 => _eyePoint, -2 => _targetTo, _ => _eyeTo };
            void Put(CameraPoint point)
            {
                switch (_cameraMode)
                {
                    case 1: _targetPoint = point; _target = Place(point); _targetFrames = 0; break;
                    case 0: _eyePoint = point; _eye = Place(point); _eyeFrames = 0; break;
                    case -2: _targetTo = point; break;
                    case -1: _eyeTo = point; break;
                }
            }
            var natives = new Dictionary<string, Action<SceneScript, NativeCall>?>(StringComparer.Ordinal)
            {
                ["think/CAM_REF_MODE()V"] = (_, _) => _cameraMode = 1,
                ["think/CAM_CAM_MODE()V"] = (_, _) => _cameraMode = 0,
                ["think/CAM_PERS_MODE()V"] = (_, _) => _cameraMode = 2,
                ["think/CAM_BANK_MODE()V"] = (_, _) => _cameraMode = 3,
                ["think/CAM_REF_MOVE_MODE()V"] = (_, _) => _cameraMode = -2,
                ["think/CAM_CAM_MOVE_MODE()V"] = (_, _) => _cameraMode = -1,
                ["think/CAM_PERS_MOVE_MODE()V"] = (_, _) => _cameraMode = -3,
                ["think/CAM_BANK_MOVE_MODE()V"] = (_, _) => _cameraMode = -4,
                ["think/CAM_BANK(I)V"] = (_, call) => _bank = context!.Value(call.Ints[0]) * 0.1f,
                ["think/CAM_TBL_SET(I)V"] = (_, call) =>
                {
                    int idx = context!.Value(call.Ints[0]);
                    if (idx >= 0) _cameraTableIndex = idx;
                },
                ["think/CAM_SET_POS(III)V"] = (_, call) => Put(CameraPoint.At(Point(call))),
                // CAM_SET_ACT (cmdCamSetAct): the point stands on a unit (its number, a joint), offset by three
                // hundredths turned with the unit; CAM_SET_ACT2 between two units, at a share of the way (hundredths)
                // from the first toward the second, turned along the line from the second to the first; CAM_OFFS_ANG (cmdCamOffsAng, MMathCalcOffset)
                // then puts it a length (hundredths) from that base, raised by one angle and turned by the other
                // (degrees) back from the base's own, against the way a unit's angle runs: map 1's command view (event 6,
                // turned 312 from a fixed point) then looks at the party from the enemies' side, as the longplay's does.
                ["think/CAM_SET_ACT(IIIII)V"] = (_, call) => Put(new CameraPoint(Vector3.Zero, context!.Value(call.Ints[0]), context.Value(call.Ints[1]), -1, 0, 0f,
                    new Vector3(context.Value(call.Ints[2]), context.Value(call.Ints[3]), context.Value(call.Ints[4])) * Unit, 0f, 0f, 0f, false)),
                ["think/CAM_SET_ACT2(IIIIIIII)V"] = (_, call) => Put(new CameraPoint(Vector3.Zero, context!.Value(call.Ints[0]), context.Value(call.Ints[1]),
                    context.Value(call.Ints[2]), context.Value(call.Ints[3]), context.Value(call.Ints[7]) * Unit,
                    new Vector3(context.Value(call.Ints[4]), context.Value(call.Ints[5]), context.Value(call.Ints[6])) * Unit, 0f, 0f, 0f, false)),
                ["think/CAM_OFFS_ANG(III)V"] = (_, call) => Put(Named() with
                {
                    Length = context!.Value(call.Ints[0]) * Unit, Rise = context.Value(call.Ints[1]) * MathF.PI / 180f,
                    Turn = context.Value(call.Ints[2]) * MathF.PI / 180f, Angled = true,
                }),
                // CAM_COORD_GET (cmdCamCoordGet): the point the mode names, where it stands now, into three registers in
                // hundredths, as CAM_SET_POS reads them back: event 2's low shot (a1b0c) puts its eye there.
                ["think/CAM_COORD_GET(III)V"] = (_, call) =>
                {
                    var at = _cameraMode is 1 or -2 ? _target : _eye;
                    context!.Set(call.Ints[0], (int)MathF.Round(-at.X / Unit));
                    context.Set(call.Ints[1], (int)MathF.Round(at.Y / Unit));
                    context.Set(call.Ints[2], (int)MathF.Round(at.Z / Unit));
                },
                // CAM_UNIT_HEIGHT (cmdCamUnitHeight): how high a unit's null point 13 stands (sefGetNullPosition), in
                // hundredths; event 3's shots frame a unit by it.
                ["think/CAM_UNIT_HEIGHT(II)V"] = (_, call) =>
                    context!.Set(call.Ints[0], (int)MathF.Round(UnitBase(context.Value(call.Ints[1]), 14).At.Y / Unit)),
                // CAM_CENTER_LENGTH (cmdCamCenterLength, MCamGetLengthActor): the length the point the mode names keeps
                // between its two units, in hundredths, which event 3 doubles to stand back by.
                ["think/CAM_CENTER_LENGTH(I)V"] = (_, call) =>
                {
                    var point = Named();
                    float length = point.First >= 0 && point.Second >= 0
                        ? Vector3.Distance(UnitBase(point.First, 0).At, UnitBase(point.Second, 0).At) : 0f;
                    context!.Set(call.Ints[0], (int)MathF.Round(length / Unit));
                },
                ["think/CAM_PERS(I)V"] = (_, call) => _perspective = context!.Value(call.Ints[0]) * 0.1f,
                // MCamShake, as an effect's shake key starts it.
                ["think/CAM_SHAKE(IIIII)V"] = (_, call) => StartShake(context!.Value(call.Ints[0]), context.Value(call.Ints[1]), context.Value(call.Ints[2]), context.Value(call.Ints[3]), context.Value(call.Ints[4])),
                // CAM_LOCK holds the camera where it is now, in the point the mode names.
                ["think/CAM_LOCK()V"] = (_, _) => Put(CameraPoint.At(_cameraMode is 1 or -2 ? _target : _eye)),
                ["think/CAM_MOVE_STOP()V"] = (_, _) =>
                {
                    if (_targetFrames > 0 && _targetElapsed < _targetFrames) _targetPoint = CameraPoint.At(_target);
                    if (_eyeFrames > 0 && _eyeElapsed < _eyeFrames) _eyePoint = CameraPoint.At(_eye);
                    _targetFrames = 0; _eyeFrames = 0;
                },
                // CAM_MOVE (cmdCamMove, MCamMove_Coord): its first operand the path (1 swings the point round the other
                // point as it stands when the move begins, 0 goes straight), its second the curve, its third how many
                // of the camera's steps, its last what moves (0: the point the move mode names).
                ["think/CAM_MOVE(IIIII)V"] = (_, call) =>
                {
                    int frames = CameraStepFrames * Math.Max(1, context!.Value(call.Ints[2]));
                    if (context.Value(call.Ints[4]) != 0) return;
                    bool swing = context.Value(call.Ints[0]) == 1;
                    int curve = context.Value(call.Ints[1]);
                    if (_cameraMode is -2 or 1) { _targetFrom = _target; _targetFrames = frames; _targetElapsed = 0; _targetAround = swing ? _eye : null; _targetCurve = curve; }
                    else { _eyeFrom = _eye; _eyeFrames = frames; _eyeElapsed = 0; _eyeAround = swing ? _target : null; _eyeCurve = curve; }
                },
                ["think/WAIT_CAM_MOVE()I"] = (_, call) => call.Int = (_eyeFrames > 0 && _eyeElapsed < _eyeFrames) || (_targetFrames > 0 && _targetElapsed < _targetFrames) ? 1 : 0,
                ["think/LIGHT_AMB(III)V"] = (_, call) => Light = Light with { Ambient = Hundredths(call, 0) },
                ["think/LIGHT_COL(IIII)V"] = (_, call) => Light = Light with { Colours = Replaced(Light.Colours, context!.Value(call.Ints[0]), Hundredths(call, 1)) },
                ["think/LIGHT_DIR(IIII)V"] = (_, call) => Light = Light with
                {
                    Directions = Replaced(Light.Directions, context!.Value(call.Ints[0]), Hundredths(call, 1) is var way && way.LengthSquared() > 0f ? Vector3.Normalize(way) : way),
                },
                ["think/MAP_MULSET(IIII)V"] = (_, call) => Light = Light with { MapColour = Hundredths(call, 0) },
            };
            Vector3 Hundredths(NativeCall call, int first) =>
                new Vector3(context!.Value(call.Ints[first]), context.Value(call.Ints[first + 1]), context.Value(call.Ints[first + 2])) * Unit;
            static Vector3[] Replaced(Vector3[] lights, int index, Vector3 value)
            {
                var changed = (Vector3[])lights.Clone();
                if (index >= 0 && index < changed.Length) changed[index] = value;
                return changed;
            }
            context = new ThinkContext(System.IO.File.ReadAllBytes(imagePath), System.IO.File.ReadAllText(flowsPath), natives, this);
            _camera = context;
            // The program's own start (camInitExec), with r27 the camera flag as camEventExec gives it.
            _camera.Set(0x801b, 0);
            _camera.Script.InvokeHandler("init", null);
        }
        int file = _catalog.MonsterSetsFile(caller);
        if (file >= 0 && _catalog.InstalledPath($"battle/think/{file:000}") is { } thinkPath && _catalog.InstalledPath($"battle/think/{file:000}.flows") is { } thinkFlows)
        {
            byte[] image = System.IO.File.ReadAllBytes(thinkPath);
            string flows = System.IO.File.ReadAllText(thinkFlows);
            ThinkContext? context = null;
            context = new ThinkContext((byte[])image.Clone(), flows, MessageNatives(() => context!), this);
            _setProgram = context;
            // The set's own code starts once the units have entered (thinkInitExec, entryPhase40).
            _setHandler = $"set{set}";
            // Each enemy thinks with its own registers from its member's code (thinkUnitPtrGetReg names the unit).
            foreach (var enemy in _enemies)
            {
                if (enemy.Member < 0) continue;
                ThinkContext? mind = null;
                mind = new ThinkContext((byte[])image.Clone(), flows, MessageNatives(() => mind!), this);
                _minds[enemy] = (mind, $"set{set}.member{enemy.Member}");
            }
        }
    }

    /// <summary>The enemies' think programs and the handler each runs on its turn.</summary>
    private readonly Dictionary<BattleCombatant, (ThinkContext Mind, string Handler)> _minds = new();

    /// <summary>
    /// The commands enemies' damage code made as strikes landed (THINKSET through unitCmdListSet): each is taken after
    /// the command that struck the enemy, before that turn ends (battleExecNorm's list comes before its command 8).
    /// </summary>
    private readonly List<(BattleCombatant Enemy, (int Command, int Slot, int Target) Decision)> _counterCommands = new();

    /// <summary>The command the last THINKSET made: r17 (zero: no action), r18 the technique slot, r19 the target's number.</summary>
    private (int Command, int Slot, int Target)? _decision;

    /// <summary>
    /// ATKTBL: lists at <paramref name="table"/> every (technique slot, target) the unit can use, from its first
    /// <paramref name="slots"/> technique slots and the living units on the other side, after their count.
    /// </summary>
    private int AttackTable(ThinkContext mind, BattleCombatant unit, int table, int slots)
    {
        int[] techniques = _state?.Units?.Techniques(unit.CharacterId) ?? Array.Empty<int>();
        int count = 0;
        for (int slot = 0; slot < Math.Min(slots, techniques.Length); slot++)
        {
            if (techniques[slot] == 0) continue;
            foreach (var target in _party)
            {
                if (!target.Alive) continue;
                mind.PutHalf(table + 2 + 4 * count, slot);
                mind.PutHalf(table + 4 + 4 * count, target.CharacterId);
                count++;
            }
        }
        mind.PutHalf(table, count);
        return count;
    }

    /// <summary>
    /// Opens the battle's message window (battleMsgPut) at <paramref name="x"/>, <paramref name="y"/> with
    /// <paramref name="text"/>, closing after <paramref name="frames"/> frames, or at the button for none. The
    /// executable's battle windows stand in the battle's frame of 512 by 448: a message that waits for the button opens
    /// eBattleWinOpen4's, 468 by 112, and types its text (window flags 0x22); one that closes by itself opens
    /// eBattleWinOpen2's, 312 across, 24 a line and 6 down, whose flags (0x20) leave the typing bit clear, so its text
    /// shows whole.
    /// </summary>
    private void OpenMessage(int x, int y, string text, int frames)
    {
        var lines = new List<string>(MessageLines(text));
        var window = new FieldWindow
        {
            X = x, Y = y,
            Width = frames == 0 ? 468 : 312, Height = frames == 0 ? 112 : 24 * Math.Max(1, lines.Count) + 6,
        };
        if (frames == 0) { lines.Add($"/[waitkey({FieldWindow.ConfirmKey})]"); lines.Add("/[close()]"); }
        window.Print(lines);
        Message = window;
        _messageTyped = frames == 0 ? 0 : 1 << 20;
        _messageFrames = frames;
    }

    /// <summary>
    /// The battle's messages (battleMsgPut): MSGPOS places the window, MSG shows its text there, closing it after its
    /// number of frames or, when that is zero, at the button; WAIT_MSG waits while it shows.
    /// </summary>
    private Dictionary<string, Action<SceneScript, NativeCall>?> MessageNatives(Func<ThinkContext> context) => new(StringComparer.Ordinal)
    {
        ["think/MSGPOS(II)V"] = (_, call) => { _messageX = context().Value(call.Ints[0]); _messageY = context().Value(call.Ints[1]); },
        ["think/MSG(Ljava/lang/String;I)V"] = (_, call) =>
        {
            int frames = context().Value(call.Ints[0]);
            string text = call.References[0] as string ?? "";
            void Open() => OpenMessage(_messageX, _messageY, text, frames);
            // An enemy chooses while the actions before it still play; its turn's message (the longplay's "Beam E/B",
            // 2151 s) comes up when its turn does, after them.
            if (!_runningAhead || _shows.Count == 0) { Open(); return; }
            _messagesHeld++;
            _shows.Enqueue((0, null, 0, null, 0, () => { _messagesHeld--; Open(); }));
        },
        ["think/WAIT_MSG()I"] = (_, call) => call.Int = Message != null || _messagesHeld > 0 ? 1 : 0,
    };
    public int TargetIndex => _targetIndex;
    public BattleEventSlotKind CurrentEventSlot => _eventSlot switch { 1 => BattleEventSlotKind.Critical, 2 => BattleEventSlotKind.Boost, 3 => BattleEventSlotKind.PointsX2, _ => BattleEventSlotKind.None };
    public IReadOnlyList<BattleCombatant> Party => _party;

    /// <summary>The party member the next action is taken by.</summary>
    public BattleCombatant? Acting => ActivePartyMember();
    public IReadOnlyList<BattleCombatant> Enemies => _enemies;
    public BattleTrigger CurrentEncounter => _encounter;
    public int PlaceId => _placeId;

    public event Action<BattleOutcome, BattleTrigger, int>? Finished;

    public void Start(BattleTrigger encounter, GameState state, int placeId)
    {
        _encounter = encounter;
        _state = state;
        _placeId = placeId;
        _party.Clear();
        _enemies.Clear();

        var added = new HashSet<int>();
        foreach (var member in state.PartyMembers)
            if (member.Character > 0 && added.Add(member.Character))
            {
                var fighter = BattleRules.MakePartyMember(state, member.Character);
                fighter.Place = -member.Position;
                if (state.Units?.Numbered(member.Character) is { } record)
                {
                    fighter.Agility = record.Agility;
                    // The party fights with the statistics its levels have grown to, not the table's first ones.
                    var grown = state.Vitals(member.Character);
                    var eqBonus = grown.EquipBonuses(state.Units);
                    fighter.Record = record with
                    {
                        Hp = grown.MaxHp, Ep = grown.MaxEp,
                        Strength = Math.Clamp(grown.Attack + eqBonus.Str, 1, 999),
                        Vitality = Math.Clamp(grown.Defense + eqBonus.Vit, 1, 999),
                        EtherAttack = Math.Clamp(grown.EtherAttack + eqBonus.Eatk, 1, 999),
                        EtherDefense = Math.Clamp(grown.EtherDefense + eqBonus.Edef, 1, 999),
                    };
                    fighter.Equipment = state.Units.Equipment(member.Character);
                }
                _party.Add(fighter);
            }
        foreach (var member in _party) Arm(member);
        if (_party.Count == 0)
        {
            int leader = state.LeaderMember;
            _party.Add(BattleRules.MakePartyMember(state, leader));
            if (leader != 2) _party.Add(BattleRules.MakePartyMember(state, 2));
        }

        // The encounter's bonus (OV01.OVL calcCfEncount 0x00a18620 & calcPartyStat 0x00a18680):
        // bit 2 (burnt) grants +1 BoostGauge to each party member; Wait=0 is applied after unitParaInit below.
        if ((encounter.Bonus & 2) != 0)
            foreach (var member in _party)
                member.BoostGauge = Math.Min(MostBoosts, member.BoostGauge + 1);
        _bank = 0f;
        string enemyName = BattleRules.FormatEnemyName(encounter.Source.Model, encounter.Group);
        bool forced = (encounter.Mode & 8) != 0;
        // The encounter's group is the battle's monster set on the battle map, which is the game's location
        // (Runtime.setLocation; the tutorial's event sets 36): its enemies and their statistics are the disc's own.
        if (state.Units is { } units && _catalog?.MonsterSets(state.Location)?.Members(encounter.Group) is { Count: > 0 } members)
        {
            string[] names = _catalog.EnemyNames() ?? Array.Empty<string>();
            for (int index = 0; index < members.Count; index++)
            {
                var member = members[index];
                if (units.Numbered(member.Unit) is not { } unit) continue;
                _state?.EncounteredUnits.Add(member.Unit);
                string name = member.Unit - 1 < names.Length && names[member.Unit - 1].Length > 0 ? names[member.Unit - 1] : enemyName;
                _enemies.Add(new BattleCombatant(name, unit.Hp, unit.Ep, unit.Strength, unit.Vitality, member.Unit)
                    {
                        Place = member.Place, Kind = (unit.Flags & 0x4000) != 0 ? 2 : (unit.Flags & 0x2000) != 0 ? 1 : 0, Agility = unit.Agility, Member = index, Record = unit,
                        // unitParaInit: an enemy starts with the boosts its record's byte 0x21 gives, and boosts by the
                        // chance in byte 0x20.
                        BoostGauge = units.Field(member.Unit, 0x21, 1), BoostChance = units.Field(member.Unit, 0x20, 1),
                    });
            }
            if (_enemies.Count > 0) enemyName = _enemies[0].Name;
        }
        // Without the disc's sets (an installation that predates them), the battle makes up its enemy.
        int enemyHp = forced ? 120 + encounter.Group * 20 : 80 + encounter.Group * 10;
        int enemyAtk = forced ? 18 : 14;
        if (_enemies.Count > 0)
        {
        }
        else if (!forced && encounter.Group >= 2)
        {
            _enemies.Add(new BattleCombatant($"{enemyName} A", enemyHp, 20, enemyAtk, 6));
            _enemies.Add(new BattleCombatant($"{enemyName} B", Math.Max(40, enemyHp * 3 / 4), 20, enemyAtk - 2, 5));
        }
        else
        {
            _enemies.Add(new BattleCombatant(enemyName, enemyHp, 20, enemyAtk, 6));
        }
        _targetIndex = 0;
        _active = true;
        // The battle map is the set's own when it names one (thinkInit's mapNoSet: the tutorial's sets, called at 36,
        // fight on map 1, the Vector floor), else the location's; its camera program opens the battle with camera
        // event 4.
        Map = _catalog?.MonsterSets(state.Location)?.Map(encounter.Group, state.Location) ?? state.Location;
        LoadPrograms(state.Location, Map, encounter.Group);
        CameraEvent(4);
        // The status panels come up on a slot of the four at random (menuStatDispCreate's menuTimeSet(rnd(3))),
        // unless calcCfEncount (0x00a18644) forces slot 1 (Critical) for a stunned encounter bonus (bit 1).
        SetEventSlot((encounter.Bonus & 1) != 0 ? 1 : Dice.Next(4));
        _entryFrames = EntryFrames;
        // entryPhase00 opens the battle with the system's sound 0x25.
        _sounds.Clear();
        _unitSounds.Clear();
        _sounds.Add(SoundStart);
        // entryPhase30 picks the opening voice once every member's file has loaded (entryPhase26, one after another)
        // and entryPhase31 plays it once its own file has loaded too: the longplay's Shion speaks 4.05 s after the
        // battle's sound (2140.2 s, 2144.25 s).
        _openingVoiceFrames = FirstEntryFrames + EntryLoadFrames * _party.Count;
        // Each member enters in its pack's motion 35 and then stands (unitCmdBtst, the command dataUnitFileLoad2 gives).
        _entering.Clear();
        var entryModels = _catalog?.BattleModels();
        for (int order = 0; order < _party.Count; order++)
        {
            var member = _party[order];
            if (entryModels != null && member.CharacterId > 0 && member.CharacterId < entryModels.Length
                && _catalog!.BattleMotionTiming(entryModels[member.CharacterId], EntryMotion) is { Frames: > 0 } entry
                && UnitIndex(member) is >= 0 and var unit)
            {
                _entering[member] = (FirstEntryFrames + EntryLoadFrames * order, entry.Frames * 2 - EntryBlendFrames);
                _shown.Add((unit, false, false));
            }
        }
        // The enemies' files load after the members' (entryPhase35, entryPhase36), and each is given the same command,
        // which first waits a random 0 to 9 of the battle's steps (dataUnitFileLoad2's rnd(10) for a unit with flag
        // 0x40), then fades it in standing: the longplay's three drones come up together, half clear at 1190.5 s. The
        // wait only staggers the picture, so it does not draw on the battle's dice.
        _enemiesEntering.Clear();
        foreach (var enemy in _enemies)
            if (UnitIndex(enemy) is >= 0 and var unit)
            {
                _shown.Add((unit, false, false));
                _enemiesEntering[enemy] = FirstEntryFrames + EntryLoadFrames * _party.Count + 2 * Random.Shared.Next(10);
            }
        // unitParaInit gives every unit its full wait; the first stock is made before the first turn.
        _stock.Clear();
        _stockAt = 0;
        _boosted = null;
        _countered = null;
        foreach (var fighter in Fighters()) { fighter.Wait = fighter.FullWait; fighter.Stocked = false; fighter.Boosted = false; }
        // OV01.OVL calcCfEncount (0x00a18620): stunned (bit 1) or burnt (bit 2) zeroes party Wait for preemptive turn order.
        if ((encounter.Bonus & 3) != 0)
            foreach (var member in _party) member.Wait = 0;
        NextTurn(advance: false);
        _header = forced ? $"BATTLE — {enemyName}" : $"ENCOUNTER — {enemyName}";
        _log = $"{enemyName} engages the party!";
        Refresh();
    }

    public void Cancel()
    {
        _active = false;
        _entryFrames = 0;
        _openingVoiceFrames = 0;
        _shows.Clear();
        _falling.Clear();
        _recovering.Clear();
        _unstruck.Clear();
        _panelShown.Clear();
        _messagesHeld = 0;
        _showFrames = 0;
        _resultPending = false;
        _resultPage = 0;
        _overlay?.Hide();
        Withdraw();
    }

    public void CycleTarget()
    {
        if (_enemies.Count <= 1) return;
        for (int i = 1; i <= _enemies.Count; i++)
        {
            int next = (_targetIndex + i) % _enemies.Count;
            // curSel: the cursor moving to another target plays the system's sound 0xa.
            if (_enemies[next].Alive) { if (next != _targetIndex) _sounds.Add(SoundTarget); _targetIndex = next; Refresh(); return; }
        }
    }

    private BattleCombatant? CurrentTarget()
    {
        if (_targetIndex >= 0 && _targetIndex < _enemies.Count && _enemies[_targetIndex].Alive)
            return _enemies[_targetIndex];
        for (int i = 0; i < _enemies.Count; i++)
            if (_enemies[i].Alive) { _targetIndex = i; return _enemies[i]; }
        return null;
    }

    /// <param name="choice">The ether or item the player chose from its list, or 0 for the battle to choose.</param>
    /// <param name="on">The unit the target cursor chose for it.</param>
    /// <param name="doubled">Whether the item is used two at once on the whole side (command 0x19).</param>
    public void ExecuteAction(BattleActionKind action, int choice = 0, BattleCombatant? on = null, bool doubled = false)
    {
        // A command while a combo waits for its next key ends that member's turn first.
        EndCombo();
        if (!_active) return;
        var actor = ActivePartyMember();
        if (actor == null) { End(BattleOutcome.Defeat); return; }
        var target = CurrentTarget();
        if (target == null) { End(BattleOutcome.Victory); return; }
        _comboTarget = target;
        _command = action switch
        {
            BattleActionKind.Attack or BattleActionKind.Tech or BattleActionKind.Weapon => 1, BattleActionKind.Ether => 2, BattleActionKind.Item => 3,
            BattleActionKind.Guard => 4, BattleActionKind.Agws => 5, _ => 0,
        };

        actor.Guarding = false;
        _comboKeys.Clear();
        if (action is BattleActionKind.Attack or BattleActionKind.Tech or BattleActionKind.Weapon) _comboKeys.Add(action switch { BattleActionKind.Attack => 1, BattleActionKind.Tech => 2, _ => 4 });
        var slot = CurrentEventSlot;
        float critMult = slot == BattleEventSlotKind.Critical ? 1.5f : 1.0f;
        bool extraTurn = false;
        switch (action)
        {
            case BattleActionKind.Attack:
            {
                // manInput: a command key its AP cannot pay for plays the system's sound 5 and is not taken.
                if (actor.Ap < CommandAp(actor, new[] { 1 }) || !Loaded(actor, new[] { 1 })) { _sounds.Add(SoundRefused); Refresh(); return; }
                Fire(actor, new[] { 1 });
                _sounds.Add(SoundTaken);
                int technique = Technique(actor, 0);
                int wpnSlot = WeaponSlot(actor, new[] { 1 });
                bool aoe = technique > 0 && (_state?.Units?.TechniqueByte(technique, 0) & 0x10) != 0;
                var targets = aoe ? _enemies.Where(e => e.Alive).ToList() : new List<BattleCombatant> { target };
                int firstDamage = 0;
                for (int ti = 0; ti < targets.Count; ti++)
                {
                    var t = targets[ti];
                    int damage = RetailDamage(actor, t, technique, wpnSlot)
                        ?? Math.Max(1, (int)MathF.Round((actor.EffectiveAttack * 2 - t.EffectiveDefense) * critMult));
                    if (ti == 0) { firstDamage = damage; ShowAction(actor, technique, t, damage, returns: false); }
                    Land(actor, t, damage, technique);
                    Counter(actor, t, technique);
                }
                // The first row is a command key too, and costs its AP (keyCmdApGet).
                actor.Ap = Math.Max(0, actor.Ap - CommandAp(actor, new[] { 1 }));
                GainBoost(actor, technique, slot);
                _log = $"{actor.Name} attacks {(aoe && targets.Count > 1 ? "all enemies" : target.Name)} for {firstDamage} damage{(slot == BattleEventSlotKind.Critical ? " (CRITICAL!)" : "!")}";
                break;
            }
            case BattleActionKind.Tech:
            {
                // A command costs the AP keyCmdApGet gives it: 2 for each of the command keys (its table at 0xa3d4f8).
                int techAp = CommandAp(actor, new[] { 2 });
                if (actor.Ap < techAp || !Loaded(actor, new[] { 2 })) { _sounds.Add(SoundRefused); _log = $"{actor.Name} needs {techAp} AP to use a Tech Attack."; Refresh(); return; }
                Fire(actor, new[] { 2 });
                _sounds.Add(SoundTaken);
                actor.Ap -= techAp;
                int techRank = _state != null && actor.CharacterId > 0 ? _state.Vitals(actor.CharacterId).TechRank : 1;
                float techMult = 3.0f + (techRank - 1) * 0.35f;
                int technique = Technique(actor, 1);
                int wpnSlot = WeaponSlot(actor, new[] { 2 });
                bool aoe = technique > 0 && (_state?.Units?.TechniqueByte(technique, 0) & 0x10) != 0;
                var targets = aoe ? _enemies.Where(e => e.Alive).ToList() : new List<BattleCombatant> { target };
                int firstDamage = 0;
                for (int ti = 0; ti < targets.Count; ti++)
                {
                    var t = targets[ti];
                    int damage = RetailDamage(actor, t, technique, wpnSlot)
                        ?? Math.Max(1, (int)MathF.Round((actor.EffectiveAttack * techMult - t.EffectiveDefense / 2f) * critMult));
                    if (ti == 0) { firstDamage = damage; ShowAction(actor, technique, t, damage, returns: false); }
                    Land(actor, t, damage, technique);
                    Counter(actor, t, technique);
                }
                GainBoost(actor, technique, slot);
                _log = $"{actor.Name} unleashes a Tech Attack on {(aoe && targets.Count > 1 ? "all enemies" : target.Name)} for {firstDamage} damage{(slot == BattleEventSlotKind.Critical ? " (CRITICAL!)" : "!")}";
                break;
            }
            case BattleActionKind.Weapon:
            {
                // The back-pack weapon's command (7) costs its AP (keyCmdApGet: 6) and a round (calcWpnUse); a member
                // without one has no circle row, and the key is refused.
                int weaponTechnique = ComboTechnique(actor, new[] { 4 }), weaponAp = CommandAp(actor, new[] { 4 });
                if (weaponTechnique == 0 || actor.Ap < weaponAp || !Loaded(actor, new[] { 4 })) { _comboKeys.Clear(); _sounds.Add(SoundRefused); Refresh(); return; }
                Fire(actor, new[] { 4 });
                _sounds.Add(SoundTaken);
                actor.Ap -= weaponAp;
                if (_state?.Units is { } delays) actor.Delay += delays.Delay(weaponTechnique);
                int wpnSlot = WeaponSlot(actor, new[] { 4 });
                bool aoe = weaponTechnique > 0 && (_state?.Units?.TechniqueByte(weaponTechnique, 0) & 0x10) != 0;
                var targets = aoe ? _enemies.Where(e => e.Alive).ToList() : new List<BattleCombatant> { target };
                int firstDamage = 0;
                for (int ti = 0; ti < targets.Count; ti++)
                {
                    var t = targets[ti];
                    int damage = RetailDamage(actor, t, weaponTechnique, wpnSlot) ?? Math.Max(1, (int)MathF.Round((actor.EffectiveAttack * 2 - t.EffectiveDefense) * critMult));
                    if (ti == 0) { firstDamage = damage; ShowAction(actor, weaponTechnique, t, damage, returns: false); }
                    Land(actor, t, damage, weaponTechnique);
                    Counter(actor, t, weaponTechnique);
                }
                GainBoost(actor, weaponTechnique, slot);
                _log = $"{actor.Name} fires on {(aoe && targets.Count > 1 ? "all enemies" : target.Name)} for {firstDamage} damage{(slot == BattleEventSlotKind.Critical ? " (CRITICAL!)" : "!")}";
                break;
            }
            case BattleActionKind.DoubleAct:
            {
                // W-ACT (command 0x13) fires the matching weapon's double technique (its record's 0x18, keyCmd2tid) for
                // all of the unit's 6 AP.
                int doubleSlot = SameWeaponSlot(actor);
                if (!DoubleActs(actor) || _state?.Units is not { } doubles) { _sounds.Add(SoundRefused); Refresh(); return; }
                int doubleTechnique = LiveAgwsTechnique(actor.CharacterId, doubleSlot, 0x18);
                actor.Ap -= DoubleActAp;
                if (doubles.WeaponRounds(LiveAgwsWeapon(actor.CharacterId, doubleSlot)) > 0 && actor.Ammo[doubleSlot] != 255) actor.Ammo[doubleSlot]--;
                actor.Delay += doubles.Delay(doubleTechnique);
                int damage = RetailDamage(actor, target, doubleTechnique, doubleSlot) ?? Math.Max(1, (int)MathF.Round((actor.EffectiveAttack * 2 - target.EffectiveDefense) * critMult));
                ShowAction(actor, doubleTechnique, target, damage, returns: false);
                Land(actor, target, damage, doubleTechnique);
                Counter(actor, target, doubleTechnique);
                GainBoost(actor, doubleTechnique, slot);
                _log = $"{actor.Name} strikes {target.Name} twice for {damage} damage!";
                break;
            }
            case BattleActionKind.Ether:
            {
                var hurt = _party.Where(p => p.Alive && p.Hp * 10 < p.MaxHp * 7).OrderBy(p => p.Hp).FirstOrDefault();
                // The ether the list chose, on the unit the cursor chose; otherwise the member's first learnt ether that
                // restores HP, at what its technique takes (calcTakeEpGet) and restores (calcDmg's kind 1: ether attack
                // × power).
                int ether = choice > 0 ? choice : hurt != null && _state?.Units is { } table && actor.Record != null
                    ? EquippedBattleEthers(actor.CharacterId).FirstOrDefault(e => table.Restores(table.EtherTechnique(e)))
                    : 0;
                int restoring = ether > 0 ? _state!.Units!.EtherTechnique(ether) : 0;
                if (choice > 0)
                {
                    bool restores = restoring > 0 && _state!.Units!.Restores(restoring);
                    hurt = restores ? on ?? actor : null;
                    if (!restores && on != null) target = on;
                }
                string named = ether > 0 && _state!.EtherTexts is { } texts && ether <= texts.Length ? texts[ether - 1].Name : "Medica";
                int cost = slot == BattleEventSlotKind.Skill ? 0 : restoring > 0 ? EpCost(actor, restoring) : 6;
                if (actor.Ep < cost) { _sounds.Add(SoundRefused); _log = $"{actor.Name} needs {cost} EP to cast an Ether."; Refresh(); return; }
                // An ether's cast (scenarioBatExecPhase20, a command of kind 2) opens with the system's sound 0x1d.
                _sounds.Add(SoundTaken);
                _sounds.Add(SoundEtherCast);
                UnitSound(actor, 23, EtherVoice(actor, restoring));
                // Its own sounds come from the bank its effect names (sndConvSpid: the technique's effect and 0x1a): its
                // sound 1 as it is cast (sndConvSe) and 2 as it lands (sndConvHitSe).
                int etherBank = restoring > 0 && _state!.Units!.Effect(restoring) is > 0 and var etherEffect ? etherEffect + 0x1a : 0;
                if (etherBank > 0) UnitSound(actor, etherBank, 1);
                actor.Ep -= cost;
                SpendAp(actor, EtherAp);
                // unitCmdEther: a once-a-battle ether disables every slot holding it.
                if (ether > 0 && _state!.Units!.EtherOnce(ether))
                {
                    var slots = EquippedBattleEthers(actor.CharacterId);
                    for (int slotIndex = 0; slotIndex < slots.Count && slotIndex < 12; slotIndex++)
                        if (slots[slotIndex] == ether) actor.EthersSpent |= 1 << slotIndex;
                }
                if (ether == 3 && (_encounter.Mode & 8) == 0)
                {
                    End(BattleOutcome.Escaped);
                    return;
                }
                bool etherAoe = doubled || (restoring > 0 && (_state!.Units!.TechniqueByte(restoring, 0) & 0x10) != 0);
                var etherTargets = etherAoe && restoring > 0
                    ? Aimable(actor, _state!.Units!.TechniqueByte(restoring, 0))
                    : new List<BattleCombatant> { hurt ?? target };
                if (etherTargets.Count == 0) etherTargets.Add(hurt ?? target);
                int etherPower = restoring > 0 ? _state!.Units!.Power(restoring) : 0;
                if (hurt != null)
                {
                    int firstDelta = 0;
                    for (int ti = 0; ti < etherTargets.Count; ti++)
                    {
                        var recipient = etherTargets[ti];
                        int before = recipient.Hp;
                        // calcStat: HP Half (group 0's 0x8) halves a recovery, and Reverse (group 0's 0x10) turns it to damage.
                        int restored = restoring > 0 ? actor.Record!.Value.EtherAttack * etherPower : 85;
                        if (Holds(recipient, 0, 0x10)) restored = -restored;
                        else if (Holds(recipient, 0, 0x8)) restored /= 2;
                        if (ti == 0 && restoring > 0) ShowAction(actor, restoring, recipient, -restored);
                        Land(actor, recipient, -restored, restoring);
                        if (ti == 0) firstDelta = recipient.Hp - before;
                    }
                    if (etherBank > 0) UnitSound(actor, etherBank, 2);
                    _log = $"{actor.Name} casts {named} on {(etherTargets.Count > 1 ? "the party" : etherTargets[0].Name)} ({firstDelta:+#;-#;0} HP)!";
                }
                else if (restoring > 0 && etherPower == 0)
                {
                    // Non-healing support/buff/debuff/status Ether: apply technique statuses without synthetic damage.
                    for (int ti = 0; ti < etherTargets.Count; ti++)
                    {
                        var recipient = etherTargets[ti];
                        if (ti == 0) ShowAction(actor, restoring, recipient, 0);
                        Land(actor, recipient, 0, restoring);
                    }
                    if (etherBank > 0) UnitSound(actor, etherBank, 2);
                    _log = $"{actor.Name} casts {named} on {(etherTargets.Count > 1 ? "all targets" : etherTargets[0].Name)}!";
                }
                else
                {
                    int firstDamage = 0;
                    for (int ti = 0; ti < etherTargets.Count; ti++)
                    {
                        var recipient = etherTargets[ti];
                        int damage = (choice > 0 && restoring > 0 ? RetailDamage(actor, recipient, restoring) : null)
                            ?? Math.Max(1, (int)MathF.Round((actor.EffectiveAttack * 2.4f - recipient.EffectiveDefense / 4f) * critMult));
                        if (ti == 0 && restoring > 0) ShowAction(actor, restoring, recipient, damage);
                        Land(actor, recipient, damage, restoring);
                        if (ti == 0) firstDamage = damage;
                    }
                    if (etherBank > 0 && choice > 0) UnitSound(actor, etherBank, 2);
                    _log = $"{actor.Name} casts {(choice > 0 ? named : "Spell Ray")} on {(etherTargets.Count > 1 ? "all enemies" : etherTargets[0].Name)} for {firstDamage} Ether damage!";
                }
                break;
            }
            case BattleActionKind.Boost:
            {
                if (actor.BoostGauge < 1) { _log = $"{actor.Name} has no Boost stock."; Refresh(); return; }
                actor.BoostGauge--;
                actor.Ap = Math.Min(6, actor.Ap + 2);
                extraTurn = true;
                _log = $"{actor.Name} activates BOOST! Immediate extra turn!";
                break;
            }
            case BattleActionKind.Agws:
                ChangeAgws(actor, choice);
                break;
            case BattleActionKind.Guard:
                // unitCmdGuard: the unit takes its guard and is marked guarding (its object's 0x800); the command spends
                // its AP and gives nothing back.
                actor.Guarding = true;
                SpendAp(actor, GuardAp);
                // It plays its guard (motion 0x1b) through, then stands in its guarding stand (unitMotStandSet's 0x1d).
                Play(actor, 0x1b);
                if (_catalog?.BattleModels() is { } guardModels && actor.CharacterId > 0 && actor.CharacterId < guardModels.Length
                    && _catalog.BattleMotionTiming(guardModels[actor.CharacterId], 0x1b) is { } guardTiming)
                    _recovering[actor] = (guardTiming.Frames * 2, false, 0, 0);
                else Play(actor, StandMotion(actor), loop: true);
                _log = $"{actor.Name} guards.";
                break;
            case BattleActionKind.Item:
                // The item the list chose, on the unit the cursor chose (command 0x15); otherwise the one most needed.
                // Two at once (command 0x19, convKey2unit's two dataBoxDec) go to every unit of the side.
                if (doubled && choice > 0 && _state?.Units?.Item(choice) is { } doubleUse && _state.HasItem(choice, 2))
                {
                    _state.RemoveItem(choice, 2);
                    SpendAp(actor, DoubleItemAp);
                    var side = Aimable(actor, (doubleUse.Aim & 0x7f) | 0x50);
                    foreach (var unit in side) UseItem(unit, doubleUse);
                    _log = $"{actor.Name} uses two {_catalog?.ItemName(0, choice) ?? $"item {choice}"} on {string.Join(", ", side.Select(unit => unit.Name))}.";
                }
                else if (choice > 0 && on != null && _state?.Units?.Item(choice) is { } chosenUse && _state.HasItem(choice, 1))
                {
                    _state.RemoveItem(choice, 1);
                    SpendAp(actor, ItemAp);
                    int hp = on.Hp, ep = on.Ep;
                    UseItem(on, chosenUse);
                    _log = $"{actor.Name} uses {_catalog?.ItemName(0, choice) ?? $"item {choice}"} on {on.Name} (HP {on.Hp - hp:+#;-#;0}, EP {on.Ep - ep:+#;-#;0}).";
                }
                else if (!TryUseBestItem(actor)) { _log = "No usable healing items in inventory."; Refresh(); return; }
                break;
            case BattleActionKind.Move:
            {
                // Command 0x18 (unitCmdMove): the member jumps to the chosen place (unitCmdJump to it), which is its own
                // from then on, spending the move's AP.
                if (_places == null || choice <= 0 || choice >= _places.Length) { Refresh(); return; }
                SpendAp(actor, MoveAp);
                _standing[actor] = UnitBase(UnitNumber(actor), 0).At with { Y = 0f };
                bool party = _party.Contains(actor);
                actor.Place = party ? -choice : choice;
                var (x, z) = _places[choice];
                var to = new Vector3(party ? -x : x, 0f, z);
                int frames = LeapFrames(actor, _standing[actor], to);
                _shows.Enqueue((0, actor, 0, null, frames, () => StartLeap(actor, to, home: true)));
                _log = $"{actor.Name} moves.";
                break;
            }
            case BattleActionKind.Escape:
                // unitCmdEscape (OV01.OVL 0xa06c88): deterministic escape when battle mode bit 8 is clear; plays unitTelOut and exits.
                if ((_encounter.Mode & 8) != 0) { _sounds.Add(SoundRefused); _log = "Cannot escape from this battle!"; Refresh(); return; }
                _sounds.Add(SoundTaken);
                End(BattleOutcome.Escaped);
                return;
        }
        Settle(actor, slot, extraTurn);
    }

    /// <summary>
    /// Counts what an action has won, ends the battle when no enemy stands, and otherwise ends the member's turn, or
    /// holds it open while a key may carry its combo on.
    /// </summary>
    private void Settle(BattleCombatant actor, BattleEventSlotKind slot, bool extraTurn)
    {
        foreach (var fallen in _enemies)
        {
            // monsGainSet counts a fallen enemy only when a unit struck it (calcUP's 0x150).
            if (fallen.Alive || !_counted.Add(fallen) || fallen.StruckBy is not { } killer || _state?.Units?.Gained(fallen.CharacterId) is not { } gain) continue;
            int times = slot == BattleEventSlotKind.PointsX2 ? _pointsTimes : 1;
            _gained = new RetailUnitTable.Gain(_gained.Experience + gain.Experience, _gained.Money + gain.Money,
                _gained.Tech + gain.Tech * times, _gained.Ether + gain.Ether * times, _gained.Skill + gain.Skill * times);
            // monsGainSet: a roll of a hundred under the rare chance leaves the rare item; otherwise a second roll under
            // the common chance leaves the common one. An item its kind's table does not hold (itemGrpChk) is none.
            if (_state.Units.Left(fallen.CharacterId) is not { } spoils) continue;
            // The rare chance rises by the share of itself the striker's skills give (calcSkill 0x1000, 0x8000), to 100.
            int bonus = _party.Contains(killer) ? LiveSkillBonus(killer.CharacterId, 0x1000, 0x8000) : 0;
            int rare = Math.Min(100, spoils.RareChance + (bonus > 0 ? spoils.RareChance * bonus / 100 : 0));
            // A fallen unit holding group 7's 0x8 leaves no rare item (the common roll is taken instead), and one holding
            // its 0x10 no common one.
            var (kind, item) = Dice.Next(100) < rare && !Holds(fallen, 7, 0x8) ? (spoils.RareKind, spoils.RareItem)
                : Dice.Next(100) < spoils.CommonChance && !Holds(fallen, 7, 0x10) ? (spoils.CommonKind, spoils.CommonItem) : (0, 0);
            if (ItemHeld(kind, item)) _spoils.Add((kind, item));
        }

        if (_enemies.All(e => !e.Alive))
        {
            // calcResult: the money goes to the party's purse, and each member still standing takes an even share of the
            // rest, rounded down.
            RewardMoney = _gained.Money;
            _state?.AddGold(_gained.Money);
            // calcResult: each item the fallen left goes into the party's bag, one at a time (dataBoxInc).
            foreach (var (kind, item) in _spoils) _state?.AddItem(item, 1, kind);
            int standing = Math.Max(1, _party.Count(p => p.Alive));
            foreach (var unit in _party) if (unit.Pilot is { } pilot) pilot.Ep = unit.Ep;
            foreach (var member in _party.Select(unit => unit.Pilot ?? unit))
            {
                if (member.CharacterId <= 0 || !member.Alive) continue;
                // calcResultSub: each share rises by its own share of the member's skills per hundred (calcSkill with
                // 0x1000 and 0x4000 for experience, 0x2000 for T, 0x1000 for E and 0x800 for S points), and the result
                // screen shows the risen share.
                int Raised(int amount, int bits) =>
                    LiveSkillBonus(member.CharacterId, 0x1000, bits) is > 0 and var bonus ? amount + amount * bonus / 100 : amount;
                var share = new RetailUnitTable.Gain(Raised(_gained.Experience / standing, 0x4000), 0, Raised(_gained.Tech / standing, 0x2000),
                    Raised(_gained.Ether / standing, 0x1000), Raised(_gained.Skill / standing, 0x800));
                int levels = _state?.Vitals(member.CharacterId).AwardProgress(share.Experience, share.Tech, share.Ether, share.Skill, _state.Units) ?? 0;
                _rewards.Add((member.CharacterId, share, levels));
            }
            foreach (var member in _party.Select(unit => unit.Pilot ?? unit))
            {
                if (member.CharacterId <= 0 || _state == null) continue;
                var v = _state.Vitals(member.CharacterId);
                var gain = _rewards.FirstOrDefault(r => r.Character == member.CharacterId).Gain;
                _resultRows.Add(new ResultRow(member.CharacterId, v.Level, Math.Max(1, member.Hp), v.MaxHp, member.Ep, v.MaxEp, v.ToNextLevel(_state.Units), v.Exp, v.TechPoints, v.EtherPoints, v.SkillPoints, gain));
            }
            _clearFrames = _battleFrames;
            _resultPending = true;
            // battleAfter: the status panels come down (menuStatDispRemove), the camera takes the battle's event 5 from
            // the last to act, and each member still standing plays its victory motion, 36 (unitCmdBted), to its end.
            string[]? models = _catalog?.BattleModels();
            int pose = 0;
            foreach (var member in _party)
                if (member.Alive && models != null && member.CharacterId > 0 && member.CharacterId < models.Length
                    && _catalog!.BattleMotionTiming(models[member.CharacterId], 36) is { } timing)
                    pose = Math.Max(pose, timing.Frames * 2);
            ShowFalls(_comboKeys.Count > 0 ? actor : null, _comboTechnique);
            _shows.Enqueue((5, actor, 0, null, pose > 0 ? pose : 120, () =>
            {
                _victory = true;
                // The last unit to act (lastUnitGet) speaks first.
                BattleVoice(start: false, actor);
                foreach (var member in _party) if (member.Alive) { Play(member, 36); Face(member, 57); }
            }));
            _comboOpen = null;
            _comboKeys.Clear();
            End(BattleOutcome.Victory);
            return;
        }

        if (!extraTurn && ComboGoesOn(actor))
        {
            _comboOpen = actor;
            Refresh();
            return;
        }
        _comboOpen = null;
        ShowFalls(_comboKeys.Count > 0 ? actor : null, _comboTechnique);
        _comboKeys.Clear();
        FinishTurn(actor, extraTurn);
    }

    /// <summary>
    /// Sets the event slot (menuTimeSet) and rolls what its points slot multiplies by: rnd(100), from zero to a
    /// hundred, gives twice under 61, four times under 96 and ten times above.
    /// </summary>
    private void SetEventSlot(int slot)
    {
        _eventSlot = slot;
        int roll = Dice.Next(101);
        _pointsTimes = roll < 61 ? 2 : roll < 96 ? 4 : 10;
    }

    /// <summary>
    /// The slot moves on after every unit's action, an enemy's too (battleExec's menuTimeNext after battleExecDead):
    /// the longplay's goes from the points slot at Shion's first turn to none for KOS-MOS's, the two others for the
    /// Drones' and the points slot again for Shion's combo.
    /// </summary>
    private void NextEventSlot() => SetEventSlot(_eventSlot is >= 0 and < 3 ? _eventSlot + 1 : 0);

    /// <summary>Ends a member's turn: the event slot moves on and the next unit's turn comes.</summary>
    private void FinishTurn(BattleCombatant actor, bool extraTurn)
    {
        while (_counterCommands.Count > 0)
        {
            var (enemy, decision) = _counterCommands[0];
            _counterCommands.RemoveAt(0);
            EnemyStrike(enemy, decision);
        }
        NextEventSlot();
        if (!extraTurn)
        {
            TurnEnd(actor);
            NextTurn(advance: true);
            if (!_active) return;
        }
        Refresh();
    }

    /// <summary>
    /// A member's command adds its technique's boost points (unitCmdAtk's calcBp2Tid), three times as many in the boost
    /// slot; at 50 the points make a boost (calcBp), and a member holding its most boosts gathers no points.
    /// </summary>
    private void GainBoost(BattleCombatant member, int technique, BattleEventSlotKind slot)
    {
        if (!_party.Contains(member) || member.BoostGauge >= MostBoosts) { member.BoostPoints = 0; return; }
        int points = _state?.Units?.BoostPoints(technique) ?? 0;
        AddBoostPoints(member, slot == BattleEventSlotKind.Boost ? points * 3 : points);
    }

    /// <summary>Adds boost points to a member (calcBp): each 50 make a boost, and a member holding its most gathers none.</summary>
    private void AddBoostPoints(BattleCombatant member, int points)
    {
        if (!_party.Contains(member) || member.BoostGauge >= MostBoosts) { member.BoostPoints = 0; return; }
        member.BoostPoints += points;
        if (member.BoostPoints >= BoostPointsEach)
        {
            member.BoostPoints %= BoostPointsEach;
            member.BoostGauge = Math.Min(MostBoosts, member.BoostGauge + 1);
        }
        if (member.BoostGauge >= MostBoosts) member.BoostPoints = 0;
    }

    private const int MostBoosts = 3, BoostPointsEach = 50;

    private void OnAction(string id)
    {
        switch (id)
        {
            case "attack": ExecuteAction(BattleActionKind.Attack); break;
            case "tech": ExecuteAction(BattleActionKind.Tech); break;
            case "ether": ExecuteAction(BattleActionKind.Ether); break;
            case "boost": ExecuteAction(BattleActionKind.Boost); break;
            case "agws": ExecuteAction(BattleActionKind.Agws); break;
            case "guard": ExecuteAction(BattleActionKind.Guard); break;
            case "item": ExecuteAction(BattleActionKind.Item); break;
            case "target": CycleTarget(); break;
            case "escape": ExecuteAction(BattleActionKind.Escape); break;
        }
    }

    /// <summary>
    /// The HP damage of technique <paramref name="technique"/> (calcDmg), or null when either unit or the technique is not
    /// the disc's. A plain technique strikes with 4 × (strength + weapon) × power / 20 − 3 × (vitality + armour); a
    /// special one (its record's sixth byte) with 5 × ether attack × power / 20 − 4 × (ether defence + accessories'),
    /// never below zero, and rnd(damage / 10 + 2) is added to what gets through. A guarding target takes a fifth less.
    /// The states, criticals and the line's place that calcDmg goes on to weigh are not yet taken into account.
    /// </summary>
    /// <summary>Whether the last strike was critical.</summary>
    public bool Critical { get; private set; }

    /// <summary>How the last strike met its target (calcHit).</summary>
    public StrikeHit Hit { get; private set; }

    /// <summary>
    /// How technique <paramref name="technique"/> meets its target (calcHit, by the record's fifth byte, its kind).
    /// Kinds 1 to 4 always strike; kind 0 misses a target whose record's 0x1c holds 0x80, and otherwise both it and kinds
    /// 5 and 6 roll (calcHitRate), though those two are never missed, only guarded.
    /// calcHitRate: a fallen target is struck; a guarding one (unitCmdGuard's flag 0x800) guards; a technique whose
    /// halfword 2 holds 0x200 strikes. Otherwise the attacker's dexterity (calcHitParaGet: halved under group 0's 0x400
    /// or group 4's 0x200, else a quarter more under group 2's 0x40) leads the target's evasion (halved under group 0's
    /// 0x200 or group 4's 0x100, else a quarter more when the attacker holds group 2's 0x20). A roll of a hundred less
    /// the lead coming to 90 misses, unless the target's 0x1c holds 0x1 or the technique's halfword 2 0x400, or the
    /// target cannot act (calcBattleChk); otherwise a second such roll coming to 85 is guarded, unless the target's
    /// 0x1c holds 0x2 or it cannot act.
    /// </summary>
    private StrikeHit Strike(BattleCombatant attacker, BattleCombatant target, int technique, RetailUnitTable units)
    {
        int kind = units.Kind(technique);
        if (kind is < 0 or > 6 or (>= 1 and <= 4)) return StrikeHit.Struck;
        int targetKind = RecordField(target, 0x1c, 2) & 0xffff;
        if (kind == 0 && (targetKind & 0x80) != 0) return StrikeHit.Missed;
        if (target.Hp <= 0) return StrikeHit.Struck;
        if (target.Guarding) return StrikeHit.Guarded;
        int flags = units.TechniqueFlags(technique);
        if ((flags & 0x200) != 0) return StrikeHit.Struck;
        int accuracy = UnitParameter(UnitNumber(attacker), 6), evasion = UnitParameter(UnitNumber(target), 7);
        if (Holds(attacker, 0, 0x400) || Holds(attacker, 4, 0x200)) accuracy /= 2;
        else if (Holds(attacker, 2, 0x40)) accuracy += accuracy / 4;
        if (Holds(target, 0, 0x200) || Holds(target, 4, 0x100)) evasion /= 2;
        else if (Holds(attacker, 2, 0x20)) evasion += evasion / 4;
        int lead = accuracy - evasion;
        if (Dice.Next(101) - lead >= 90 && (targetKind & 0x1) == 0 && (flags & 0x400) == 0 && CanAct(target))
            return kind == 0 ? StrikeHit.Missed : StrikeHit.Struck;
        if (Dice.Next(101) - lead >= 85 && (targetKind & 0x2) == 0 && CanAct(target)) return StrikeHit.Guarded;
        return StrikeHit.Struck;
    }

    private int? RetailDamage(BattleCombatant attacker, BattleCombatant target, int technique, int slot = -1)
    {
        Critical = false;
        Hit = StrikeHit.Struck;
        (_inflicted, _cured) = ((8, 0), (8, 0));
        if (_state?.Units is not { } units || attacker.Record is not { } from || target.Record is not { } to) return null;
        int power = units.Power(technique);
        if (power <= 0) return null;
        // calcHitDmg: a strike that misses (calcHit) does nothing more; calcDmg is not reached.
        Hit = Strike(attacker, target, technique, units);
        if (Hit == StrikeHit.Missed) return 0;
        // calcDmg: the statuses move the attacker's strength and ether attack and the target's vitality and ether
        // defence by quarters first: Phys Atk Down (group 0's 0x100, or group 4's 0x1000) and Phys Def Down (group 0's
        // 0x80, or group 4's 0x400) take a quarter off, Ether Atk Down (group 1's 0x800) too; the attacker's Focus Ether
        // Atk (group 3's 0x20) adds a quarter to its ether attack and takes one off the target's ether defence, its Focus
        // Ether Def (0x10) the other way round. Then a target holding group 7's 0x4000 or 0x2000 adds a quarter of its
        // ether defence or vitality for each fallen unit on its side (calcDeadUnitNum, the EE's three-operand mult), and
        // an attacker holding group 7's 0x400 strikes harder the less HP it has: strength × (14 − HP ÷ (MaxHP ÷ 10)) ÷ 4.
        int strength = from.Strength, vitality = to.Vitality, etherAttack = from.EtherAttack, etherDefence = to.EtherDefense;
        if (Holds(attacker, 0, 0x100) || Holds(attacker, 4, 0x1000)) strength -= strength / 4;
        if (Holds(target, 0, 0x80) || Holds(target, 4, 0x400)) vitality -= vitality / 4;
        if (Holds(attacker, 1, 0x800)) etherAttack -= etherAttack / 4;
        if (Holds(attacker, 3, 0x20)) { etherAttack += etherAttack / 4; etherDefence -= etherDefence / 4; }
        else if (Holds(attacker, 3, 0x10)) { etherAttack -= etherAttack / 4; etherDefence += etherDefence / 4; }
        int fallen = (_party.Contains(target) ? _party : _enemies).Count(unit => !unit.Alive);
        if (Holds(target, 7, 0x4000)) etherDefence += etherDefence / 4 * fallen;
        if (Holds(target, 7, 0x2000)) vitality += vitality / 4 * fallen;
        if (Holds(attacker, 7, 0x400) && attacker.MaxHp / 10 != 0) strength = strength * (14 - attacker.Hp / (attacker.MaxHp / 10)) / 4;
        int damage;
        if (units.Special(technique)) damage = 5 * etherAttack * power / 20 - 4 * (etherDefence + target.Equipment.EtherDefence);
        else
        {
            // With the weapon, the attack takes a fifth more under Phys Atk Up (group 2's 0x1000), else a quarter more
            // under Focus Phys Atk (0x400), else a quarter less under Focus Phys Def (0x200); the defence with the armour
            // a fifth more under Phys Def Up (0x800), else a quarter less under Focus Phys Atk, else a quarter more under
            // Focus Phys Def. MOMO Guard (group 3's 0x400) adds a quarter to either of a unit not on the back line.
            // The weapon's attack is the one the command's slot names (calcWpnAtkGet, the command's +8): a member's first
            // for its keys, its back-pack weapon's for the lone circle; an enemy's command names none.
            int weaponAttack = _party.Contains(attacker) && slot >= 0 ? units.WeaponAttack(attacker.CharacterId, slot) : 0;
            int attack = strength + weaponAttack, defence = vitality + target.Equipment.Defence;
            if (Holds(attacker, 2, 0x1000)) attack += attack / 5;
            else if (Holds(attacker, 2, 0x400)) attack += attack / 4;
            else if (Holds(attacker, 2, 0x200)) attack -= attack / 4;
            if (Holds(target, 2, 0x800)) defence += defence / 5;
            else if (Holds(target, 2, 0x400)) defence -= defence / 4;
            else if (Holds(target, 2, 0x200)) defence += defence / 4;
            if (Holds(attacker, 3, 0x400) && !BackLine(attacker, 1)) attack += attack / 4;
            if (Holds(target, 3, 0x400) && !BackLine(target, 1)) defence += defence / 4;
            damage = 4 * attack * power / 20 - 3 * defence;
        }
        // A strike whose defence outweighs it does nought, and takes no roll for the spread.
        if (damage < 0) damage = 0;
        else damage += Dice.Next(damage / 10 + 3);
        // A guarded strike (calcHit's 0x200) takes a fifth off, or half when the technique's attribute (after
        // calcAtrChg) holds 0x2; an ether technique's takes its fifth off after the Veil below.
        int struck = units.TechniqueAttribute(technique);
        if (Holds(attacker, 3, 0x4000)) struck = struck & ~0x1f | 0x10;
        else if (Holds(attacker, 3, 0x2000)) struck = struck & ~0x1f | 0x8;
        else if (Holds(attacker, 3, 0x1000)) struck = struck & ~0x1f | 0x4;
        if (Hit == StrikeHit.Guarded && !units.Special(technique)) damage -= damage * ((struck & 0x2) != 0 ? 50 : 20) / 100;
        // An ether technique does twice as much from an attacker holding group 3's 0x40; unless its flags have 0x1000,
        // the target's Veil (group 3's 0x8) takes a quarter off and its Anti-Veil (0x4) adds a half; then group 6's
        // 0x800 takes a quarter off.
        if (units.Special(technique))
        {
            if (Holds(attacker, 3, 0x40)) damage *= 2;
            if ((units.TechniqueFlags(technique) & 0x1000) == 0)
            {
                int moved = Holds(target, 3, 0x8) ? -(damage / 4) : 0;
                if (Holds(target, 3, 0x4)) moved += damage / 2;
                damage += moved;
                if (Holds(target, 6, 0x800)) damage -= damage / 4;
            }
            if (Hit == StrikeHit.Guarded) damage -= damage / 5;
        }
        // calcStat: an ether technique (the record's sixth byte) on a target holding Ether Bomb (group 0's 0x20) does
        // twice as much and spends it. Reverse (group 0's 0x10) turns the strike into a recovery (calcRevHit), which HP
        // Half (group 0's 0x8) halves; it comes back as damage below nought. A strike that damages: group 7's 0x40 moves
        // the damage by its last digit's half in fifths, down for odd damage and up for even; a struck unit that cannot
        // act loses its turn in the stock, and the strike wakes it (group 1's 0x2000, group 5's 0x2000), and wakes a
        // knocked-out pilot (group 5's 0x4000) one time in two.
        if (units.Special(technique) && Holds(target, 0, 0x20)) { ResetStatus(target, 0, 0x20); damage *= 2; }
        if (Holds(target, 0, 0x10)) damage = -(Holds(target, 0, 0x8) ? damage / 2 : damage);
        else
        {
            if (Holds(target, 7, 0x40))
            {
                int moved = damage % 10 / 2 * 20 * damage / 100;
                damage = damage % 2 != 0 ? damage - moved : damage + moved;
            }
            if (!CanAct(target)) target.Stocked = false;
            ResetStatus(target, 1, 0x2000);
            ResetStatus(target, 5, 0x2000);
            if (Holds(target, 5, 0x4000) && Dice.Next(101) < 50) ResetStatus(target, 5, 0x4000);
        }
        // calcStatAtk: the technique's status, unless its record spares the target's kind, takes when the target may hold
        // it and a roll of a hundred (from one) comes within its chance, twice as likely against a target holding group
        // 1's 0x8.
        // An attack command (unitCmdAtk) names a weapon slot: an enemy's is none (cmdThinksetSub's −1), a member's the one
        // its keys fire (keyCmd2wno), none when that slot is empty. With a slot, a unit flagged 0x40 or of characters 0xbb to
        // 0xc2 strikes with the slot's attribute when its weapon carries a status; anyone else only when the technique
        // asks (halfword 2's 0x4000), with the weapon's own technique's status for 0x2000 and otherwise the attribute's.
        var status = units.Status(technique);
        var (weapon, attribute) = _party.Contains(attacker) && slot >= 0 ? units.WeaponSlot(attacker.CharacterId, slot) : (0, 0);
        if (weapon != 0)
        {
            int source = units.TechniqueFlags(technique) & 0x6000;
            bool special = ((attacker.Record?.Flags ?? 0) & 0x40) != 0 || attacker.CharacterId is >= 0xbb and < 0xc3;
            if (special ? units.WeaponStatus(weapon).Status : (source & 0x4000) != 0)
            {
                if (!special && (source & 0x2000) != 0)
                    status = units.Status(units.WeaponStatus(weapon).Technique) with
                    { SparesBiological = status.SparesBiological, SparesGnosis = status.SparesGnosis, SparesMechanical = status.SparesMechanical };
                else if (units.Attribute(attribute) is { } given)
                    status = status with { Group = given.Group, Chance = given.Chance, Bits = given.Bits };
            }
        }
        int kind = target.Record?.Flags ?? 0;
        bool spared = (kind & 0x4000) != 0 && status.SparesBiological || (kind & 0x2000) != 0 && status.SparesGnosis
            || (kind & 0x1000) != 0 && status.SparesMechanical;
        if (!spared && status.Bits != 0 && MayHold(target, status.Group, status.Bits, lasting: false))
        {
            int odds = Holds(target, 1, 0x8) ? Math.Min(100, status.Chance * 2) : status.Chance;
            if (Dice.Next(100) + 1 <= odds) _inflicted = (status.Group, status.Bits);
        }
        // calcStatClr: a technique of kind 4 cures what it names, every status for group 8. The roll above takes for it too,
        // and the strike's end sets what it names before it cures it.
        if (units.Kind(technique) == 4)
        {
            if (!CanAct(target)) target.Stocked = false;
            _cured = (status.Group, status.Group == 8 ? 0xffff : status.Bits);
        }
        // calcCrit: an attack command's technique, a special one too, strikes critically one time in ten, five in ten
        // in the critical event slot, or eight in ten once the user has struck critically this turn (the HI-CRITICAL),
        // for three halves of the damage; calcTurnEnd clears the streak.
        // A strike on the target's weakness (its record's halfword 0x18 against the technique's attribute, halfword 0x12,
        // whose low five bits the attacker's group 3 0x4000, 0x2000 or 0x1000 make 0x10, 0x8 or 0x4: calcAtrChg) always
        // strikes critically. Then 50 more for technique 15 on a target whose record's 0x1c holds 0x400 of 0xc00, or for a
        // target whose 0x1c holds 0x4000, 0x2000 or 0x1000 when the technique's byte 8, 9 or 0x0a is 4; 70 more once
        // against a target holding group 4's 0x10, which it spends; and what the attacker's skills add (calcSkill 0x4000,
        // 0x8000); at most 100. A target holding group 2's 0x8 is never struck critically, and no roll is taken.
        // An attacker holding group 7's 0x200 strikes critically five times in ten with a Tech Attack set in one of its
        // HI slots (calcSlotAChk: calcUP's 0x82 and 0x84, the first two of calcSpecEquipOrg's six).
        bool hiSlot = Holds(attacker, 7, 0x200) && _party.Contains(attacker) && _state.Vitals(attacker.CharacterId).Specials.Take(2).Contains(technique);
        int chance = attacker.CriticalStreak ? 80 : CurrentEventSlot == BattleEventSlotKind.Critical || hiSlot ? 50 : 10;
        if ((RecordField(target, 0x18, 2) & 0xffff & struck) != 0) chance = 100;
        int targetKind = RecordField(target, 0x1c, 2) & 0xffff;
        if (technique == 15 && (targetKind & 0xc00) == 0x400) chance += 50;
        else if ((targetKind & 0x4000) != 0 && units.TechniqueByte(technique, 8) == 4 || (targetKind & 0x2000) != 0 && units.TechniqueByte(technique, 9) == 4
            || (targetKind & 0x1000) != 0 && units.TechniqueByte(technique, 0x0a) == 4) chance += 50;
        if (Holds(target, 4, 0x10)) { ResetStatus(target, 4, 0x10); chance += 70; }
        if (_party.Contains(attacker)) chance += LiveSkillBonus(attacker.CharacterId, 0x4000, 0x8000);
        chance = Math.Min(100, chance);
        // Only a plain HP strike (calcHit's kind 1: a technique of kind 0 without halfword 2's 0x40, not turned to a
        // recovery, not guarded) may be critical; for any other no roll is taken.
        bool plain = units.Kind(technique) == 0 && (units.TechniqueFlags(technique) & 0x40) == 0 && damage >= 0 && Hit != StrikeHit.Guarded;
        if (plain && !Holds(target, 2, 0x8) && Dice.Next(100) + 1 <= chance)
        {
            damage = damage * 3 / 2;
            attacker.CriticalStreak = true;
            Critical = true;
        }
        // calcSpec, unless Reverse has already made the strike a recovery: a target whose record's 0x1c holds 0x200 takes
        // the strike as a recovery (calcRevHit); a target whose 0x1c holds 0x4000, 0x2000 or 0x1000 takes half when the
        // technique's byte 8, 9 or 0x0a is 2. The strike's element (the low five bits calcAtrChg leaves) meets the
        // target's resistances (its record's halfword 0x1a, with group 6's elements as a quarter's resistance: 0x2100):
        // under 0x4000 the target absorbs it, as a recovery, and under 0x2000 it resists, the amount whole or nought for
        // 0x800, a quarter for 0x400, a half for 0x200 and three quarters for 0x100. Then a member's skills take their
        // share of a hundred off (calcSkill 0x2000 with 0x8000, and with the element's bits shifted up eight).
        if (damage >= 0)
        {
            int element = struck & 0x1f;
            bool recovery = (targetKind & 0x200) != 0;
            if ((targetKind & 0x4000) != 0 && units.TechniqueByte(technique, 8) == 2 || (targetKind & 0x2000) != 0 && units.TechniqueByte(technique, 9) == 2
                || (targetKind & 0x1000) != 0 && units.TechniqueByte(technique, 0x0a) == 2) damage /= 2;
            int resistance = RecordField(target, 0x1a, 2) & 0xffff;
            int elements = (target.Statuses[6] | target.LastingStatuses[6]) & 0x1f;
            if (elements != 0) resistance |= elements | 0x2100;
            if ((resistance & element) != 0 && (resistance & 0x6000) != 0)
            {
                bool absorbs = (resistance & 0x4000) != 0;
                if ((resistance & 0x800) != 0) damage = absorbs ? damage : 0;
                else if ((resistance & 0x400) != 0) damage /= 4;
                else if ((resistance & 0x200) != 0) damage /= 2;
                else if ((resistance & 0x100) != 0) damage = damage / 4 * 3;
                if (absorbs) recovery = true;
            }
            if (_party.Contains(target))
            {
                if (LiveSkillBonus(target.CharacterId, 0x2000, 0x8000) is > 0 and var guard) damage -= damage * guard / 100;
                if (LiveSkillBonus(target.CharacterId, 0x2000, element << 8) is > 0 and var ward) damage -= damage * ward / 100;
            }
            damage = Math.Max(0, damage);
            if (recovery) damage = -damage;
        }
        // calcDmg's end: technique 0x23e sets group 1's 0x2 unless the strike set 0x100. Group 1's 0x100 takes at once and
        // strikes for all the target's HP; group 1's 0x2, unless the target's record protects it (calcStatProtectGet),
        // for a quarter of it. Either makes the strike a plain one, neither critical nor guarded.
        if (technique == 0x23e && _inflicted != (1, 0x100)) _inflicted = (1, 0x2);
        if (_inflicted == (1, 0x100) || _inflicted == (1, 0x2) && ((_state.Units.Protection(target.CharacterId, 1)) & 0x2) == 0)
        {
            damage = _inflicted.Bits == 0x100 ? target.Hp : target.Hp / 4;
            if (_inflicted.Bits == 0x100) SetStatus(target, 1, 0x100);
            Critical = false;
            Hit = StrikeHit.Struck;
        }
        // A strike that damages HP (calcHit's kind 1: not a recovery, nor a technique whose halfword 2 holds 0x40) does
        // half on a target holding group 7's 0x2 and half as much again from an attacker holding group 7's 0x1. A
        // technique whose halfword 2 holds 0x8 strikes for 9,999, and no strike does more.
        if (damage >= 0 && (units.TechniqueFlags(technique) & 0x40) == 0)
        {
            if (Holds(target, 7, 0x2)) damage /= 2;
            if (Holds(attacker, 7, 0x1)) damage += damage / 2;
        }
        if ((units.TechniqueFlags(technique) & 0x8) != 0) damage = 9_999;
        return Math.Min(9_999, damage);
    }

    /// <summary>
    /// The strike's end (scenarioBatEnd): <paramref name="by"/>'s command reaches the target, which takes its damage, a unit holding Safety (group 2's 0x1) lives on
    /// with 1 HP once and spends it, then it gains the status the strike set and loses the one it cured. An enemy whose
    /// member names code for its damage then runs it (thinkUnitDmgExec) in the set's context: r16 the enemy's number,
    /// r20 the striker's, r21 the command (unitCmdSet's kind), r22 the technique <paramref name="technique"/>.
    /// </summary>
    private void Land(BattleCombatant by, BattleCombatant target, int damage, int technique)
    {
        // The command that reached the target marks its user as the one who struck it (calcUP's 0x150, set by
        // unitJobTypeAtk and unitCmdItemSub); what it is worth when it falls goes by that unit.
        target.StruckBy = by;
        target.Hp = Math.Clamp(target.Hp - damage, 0, target.MaxHp);
        if (target.Hp == 0 && Holds(target, 2, 0x1)) { target.Hp = 1; ResetStatus(target, 2, 0x1); }
        if (_inflicted.Group is >= 0 and < 8) SetStatus(target, _inflicted.Group, _inflicted.Bits);
        if (_cured.Group == 8) { if (_cured.Bits != 0) for (int group = 0; group < 4; group++) ResetStatus(target, group, 0x7fff); }
        else if (_cured.Group is >= 0 and < 8) ResetStatus(target, _cured.Group, _cured.Bits);
        (_inflicted, _cured) = ((8, 0), (8, 0));
        if (_setProgram is { } program && target.Member >= 0 && _enemies.Contains(target))
        {
            program.Set(0x8010, UnitNumber(target));
            program.Set(0x8014, UnitNumber(by));
            program.Set(0x8015, _command);
            program.Set(0x8016, technique);
            program.Set(0x8017, 0);
            program.Set(0x8019, _party.Count(member => member.Alive));
            program.Set(0x801a, _enemies.Count(enemy => enemy.Alive));
            _runningAhead = true;
            try { program.Script.InvokeHandler($"{_setHandler}.member{target.Member}.damage", null); }
            finally { _runningAhead = false; }
        }
    }

    /// <summary>
    /// Whether the unit holds any of <paramref name="mask"/>'s statuses of group <paramref name="group"/> (calcStatGet):
    /// its own, timed or lasting, except for group 3's 0x1 and group 6's 0x800, which any of the party's timed ones give.
    /// </summary>
    private bool Holds(BattleCombatant unit, int group, int mask) =>
        group == 3 && (mask & 0x1) != 0 || group == 6 && (mask & 0x800) != 0
            ? _party.Any(member => (member.Statuses[group] & mask) != 0)
            : unit.Holds(group, mask);

    /// <summary>
    /// The timed statuses of a group the unit holds among <paramref name="mask"/> (calcStatGetNorm): group 3's 0x1 and
    /// group 6's 0x800 count when any party member holds them.
    /// </summary>
    private int TimedStatuses(BattleCombatant unit, int group, int mask) =>
        group == 3 && (mask & 0x1) != 0 || group == 6 && (mask & 0x800) != 0
            ? _party.Aggregate(0, (held, member) => held | member.Statuses[group]) & mask
            : unit.Statuses[group] & mask;

    /// <summary>
    /// The first status of a group's icon list among <paramref name="bits"/> (menuStatIconChk), or null: the panels show
    /// it and its icon.
    /// </summary>
    private (int Group, int Mask, int U, int V, string Name)? StatusIcon(int group, int bits)
    {
        if (_statusTable == null || bits == 0) return null;
        foreach (var status in _statusTable.Names)
            if (status.Group == group && (status.Mask & bits) != 0) return status;
        return null;
    }

    /// <summary>
    /// Steps a panel's shown status as menuStatObj does each step of 30 a second: with no timed status in groups 0 to 6
    /// it shows none (group 7's 0x8000); otherwise every 30 steps it moves on to the next status the member holds that has
    /// an icon, the lower bits of its group first, then the next groups from 0x4000 down, round to its own group again.
    /// </summary>
    private void StepShownStatus(BattleCombatant member)
    {
        var (group, mask, wait) = _statusShown.TryGetValue(member, out var was) ? was : (7, 0x8000, 0);
        if (Enumerable.Range(0, 7).All(g => TimedStatuses(member, g, 0x7fff) == 0)) { _statusShown[member] = (7, 0x8000, wait); return; }
        if (wait <= 0 && mask != 0)
        {
            wait = 30;
            if (StatusIcon(group, TimedStatuses(member, group, mask)) == null) (group, mask) = (7, 0x8000);
            int from = group, bit = mask >> 1;
            bool found = false;
            for (int step = 0; step < 8 && !found; step++, bit = 0x4000)
            {
                int g = (from + step) % 8;
                for (int b = bit; b != 0 && !found; b >>= 1)
                    if (StatusIcon(g, TimedStatuses(member, g, b)) != null) { (group, mask, found) = (g, b, true); }
            }
            for (int b = 0x4000; b != 0 && !found; b >>= 1)
                if (StatusIcon(from, TimedStatuses(member, from, b)) != null) { (group, mask, found) = (from, b, true); }
        }
        _statusShown[member] = (group, mask, wait - 1);
    }

    /// <summary>The names of the statuses the unit holds, as the panels call them, each in brackets.</summary>
    private string StatusNames(BattleCombatant unit) => _statusTable == null ? "" : string.Concat(_statusTable.Names
        .Where(status => status.Group < 8 && unit.Holds(status.Group, status.Mask)).Select(status => $" [{status.Name}]").Distinct());

    /// <summary>
    /// Whether the unit can act (calcBattleChk): standing, and not stopped (group 0's 0x2000), asleep (group 1's
    /// 0x2000), with its engine stopped (group 4's 0x2000) or its pilot knocked out or asleep (group 5's 0x4000, 0x2000).
    /// A unit that cannot act neither waits down nor joins the action stock.
    /// </summary>
    private bool CanAct(BattleCombatant unit) => unit.Alive && !Holds(unit, 0, 0x2000) && !Holds(unit, 1, 0x2000)
        && !Holds(unit, 4, 0x2000) && !Holds(unit, 5, 0x4000) && !Holds(unit, 5, 0x2000);

    /// <summary>
    /// Whether the unit may be given group <paramref name="group"/>'s <paramref name="bits"/> (calcStatSetChk). A unit
    /// whose record's flags hold 0x1000 (a frame) takes no status of groups 0 to 3, nor of group 5 without its pilot
    /// flag 0x8; any other takes none of groups 4 to 6. A lasting status then always takes; a timed one does not when the
    /// unit's record protects it from those bits, nor while it holds group 2's 0x2000, but for group 7's.
    /// </summary>
    private bool MayHold(BattleCombatant unit, int group, int bits, bool lasting)
    {
        int flags = unit.Record?.Flags ?? 0;
        if ((flags & 0x1000) != 0) { if (group < 4 || group == 5 && (flags & 0x8) == 0) return false; }
        else if (group is >= 4 and <= 6) return false;
        if (lasting) return true;
        // calcStatProtectGet reads calcUP's halfword 0x24 + 2 × group: past group 7 that is the unit's HP (0x34), so a
        // technique naming group 8 takes on no living unit and rolls nothing.
        int guarded = group == 8 ? unit.Hp : _state?.Units?.Protection(unit.CharacterId, group) ?? 0;
        if ((guarded & bits) != 0) return false;
        return !Holds(unit, 2, 0x2000) || group == 7;
    }

    /// <summary>The index of the lowest bit of <paramref name="bits"/>, or 16 when it has none (calcStatBit2Idx).</summary>
    private static int LowestBit(int bits)
    {
        for (int index = 0; index < 16; index++) if ((bits & 1 << index) != 0) return index;
        return 16;
    }

    /// <summary>
    /// What setting each status of a group takes away (calcStatSet's switch): Slow ends Speed 25 and 50, a lowered stat
    /// ends its raise and a raise its lowering, a stat's raise and its focus end each other, and so on, in the order
    /// the retail checks them.
    /// </summary>
    private static readonly (int Group, int Bit, (int Group, int Bits)[] Ends)[] Displaced =
    {
        (0, 0x1000, new[] { (2, 0x100), (2, 0x80) }), (0, 0x400, new[] { (2, 0x40) }), (0, 0x200, new[] { (2, 0x20) }), (0, 0x40, new[] { (2, 0x10) }),
        (1, 0x10, new[] { (3, 0x200) }),
        (2, 0x100, new[] { (0, 0x1000), (2, 0x80) }), (2, 0x80, new[] { (0, 0x1000), (2, 0x100) }), (2, 0x40, new[] { (0, 0x400) }),
        (2, 0x20, new[] { (0, 0x200) }), (2, 0x1000, new[] { (2, 0x400) }), (2, 0x800, new[] { (2, 0x200) }),
        (2, 0x400, new[] { (2, 0x1000), (2, 0x200) }), (2, 0x200, new[] { (2, 0x800), (2, 0x400) }), (2, 0x10, new[] { (0, 0x40) }),
        (3, 0x4000, new[] { (3, 0x2000), (3, 0x1000) }), (3, 0x2000, new[] { (3, 0x4000), (3, 0x1000) }), (3, 0x1000, new[] { (3, 0x4000), (3, 0x2000) }),
        (3, 0x200, new[] { (1, 0x10) }), (3, 0x20, new[] { (3, 0x10) }), (3, 0x10, new[] { (3, 0x20) }), (3, 0x8, new[] { (3, 0x4) }), (3, 0x4, new[] { (3, 0x8) }),
        (7, 0x2, new[] { (7, 0x1) }), (7, 0x1, new[] { (7, 0x2) }),
    };

    /// <summary>
    /// Gives the unit group <paramref name="group"/>'s <paramref name="bits"/> (calcStatSet) when it may hold them. A timed
    /// status takes the turns the installed table gives its lowest bit (group 7's 0x1 and 0x2 one more below half HP and
    /// another below a quarter), doubled once when the unit holds group 3's 0x100, which that spends; the retail compares
    /// the table's −1 with 255, so even a status that lasts until cured is doubled to 254 turns. A lasting Speed 25 on
    /// one that has it becomes Speed 50. Then it ends what the status displaces.
    /// </summary>
    private bool SetStatus(BattleCombatant unit, int group, int bits, bool lasting = false)
    {
        if (group is < 0 or > 7 || !MayHold(unit, group, bits, lasting)) return false;
        if (!lasting)
        {
            unit.Statuses[group] |= bits;
            int index = LowestBit(bits);
            int turns = _statusTable is { } table ? table.Turns[16 * group + index] : 5;
            if (group == 7 && (bits & 3) != 0) turns += (unit.Hp < unit.MaxHp / 2 ? 1 : 0) + (unit.Hp < unit.MaxHp / 4 ? 1 : 0);
            if (turns != 0xff && Holds(unit, 3, 0x100)) { ResetStatus(unit, 3, 0x100); turns <<= 1; }
            unit.StatusTurns[16 * group + index] = (byte)turns;
        }
        else
        {
            if (group == 2 && (bits & 0x100) != 0 && Holds(unit, 2, 0x100)) bits = bits & ~0x100 | 0x80;
            unit.LastingStatuses[group] |= bits;
        }
        foreach (var (displacing, bit, ends) in Displaced)
            if (displacing == group && (bits & bit) != 0)
                foreach (var (endGroup, endBits) in ends) ResetStatus(unit, endGroup, endBits, lasting);
        return true;
    }

    /// <summary>
    /// Takes group <paramref name="group"/>'s <paramref name="bits"/> from the unit (calcStatReset): a timed status's
    /// turns go to nought, the lowest bit's slot only, as the retail's do.
    /// </summary>
    private static void ResetStatus(BattleCombatant unit, int group, int bits, bool lasting = false)
    {
        if (group is < 0 or > 7) return;
        if (lasting) { unit.LastingStatuses[group] &= ~bits; return; }
        unit.Statuses[group] &= ~bits;
        unit.StatusTurns[16 * group + LowestBit(bits)] = 0;
    }

    /// <summary>
    /// The unit's statuses count a turn down as its turn ends (calcStatTurn): each timed one that does not last until
    /// cured (255) loses a turn and ends at nought; one set with no turns (0) wraps to 255 and stays.
    /// </summary>
    private static void CountStatusTurns(BattleCombatant unit)
    {
        for (int group = 0; group < 8; group++)
            for (int index = 0; index < 16; index++)
            {
                int slot = 16 * group + index;
                if ((unit.Statuses[group] & 1 << index) == 0 || unit.StatusTurns[slot] == 0xff) continue;
                byte left = (byte)(unit.StatusTurns[slot] - 1);
                if (left == 0) ResetStatus(unit, group, 1 << index);
                unit.StatusTurns[slot] = left;
            }
    }

    /// <summary>
    /// Whether the unit stands behind the battle's front for <paramref name="mode"/> (calcBackLineChk): true unless its
    /// place is on a line and a standing unit of its side on a further line holds flag 0x800 (mode 0) or is character 6
    /// (mode 1).
    /// </summary>
    private bool BackLine(BattleCombatant unit, int mode)
    {
        int Line(BattleCombatant of) => _placeLines != null && Math.Abs(of.Place) < _placeLines.Length ? _placeLines[Math.Abs(of.Place)] : 0;
        int line = Line(unit);
        if (line == 0) return true;
        foreach (var other in _party.Contains(unit) ? _party : _enemies)
        {
            if (!other.Alive || Line(other) is var further && (further == 0 || line >= further)) continue;
            if (mode == 0 && ((other.Record?.Flags ?? 0) & 0x800) != 0 || mode == 1 && other.CharacterId == 6) return false;
        }
        return true;
    }

    /// <summary>
    /// What the unit's statuses do once its command has played (stat1Proc, with the command): group 1's 0x100 may double
    /// its HP (a roll of a hundred under five times its HP's last digit) and does nothing more; Poison (group 0's 0x800)
    /// takes a fifth of its max HP, group 1's 0x400 half after an attack, group 1's 0x20 an eighth of its max EP after
    /// an ether and group 4's 0x80 an eighth after any; after a guard group 6's 0x200 restores a tenth of its max HP and
    /// group 6's 0x100 ends groups 4 and 5. A unit it would fell that holds Safety lives on with 1 HP.
    /// </summary>
    private void AfterCommand(BattleCombatant unit, int command)
    {
        if (command is < 1 or > 6 || !unit.Alive) return;
        if (Holds(unit, 1, 0x100) && Dice.Next(101) < unit.Hp % 10 * 5) { unit.Hp = Math.Min(unit.MaxHp, unit.Hp * 2); return; }
        int hp = 0, ep = 0;
        if (Holds(unit, 0, 0x800)) hp = unit.MaxHp / 5;
        if (command == 1 && Holds(unit, 1, 0x400)) hp += unit.MaxHp / 2;
        if (command == 2 && Holds(unit, 1, 0x20)) ep = unit.MaxEp / 8;
        if (Holds(unit, 4, 0x80)) ep += unit.MaxEp / 8;
        if (command == 4)
        {
            if (Holds(unit, 6, 0x200)) hp -= unit.MaxHp / 10;
            if (Holds(unit, 6, 0x100)) { ResetStatus(unit, 4, 0x7fff); ResetStatus(unit, 5, 0x7fff); }
        }
        if (hp != 0)
        {
            unit.Hp = Math.Clamp(unit.Hp - hp, 0, unit.MaxHp);
            if (unit.Hp == 0 && Holds(unit, 2, 0x1)) { unit.Hp = 1; ResetStatus(unit, 2, 0x1); }
            // A status's damage leaves no one who struck it (stat1Proc clears calcUP's 0x150): an enemy that falls so
            // is worth nothing (monsGainSet).
            if (hp > 0) unit.StruckBy = null;
            // unitCmdDmg's motion and the number over the unit (dmgValPut), or the recovery's for HP gained.
            if (hp > 0) ShowStatusDamage(unit, hp);
            _log += hp > 0 ? $"\n{unit.Name} loses {hp} HP." : $"\n{unit.Name} recovers {-hp} HP.";
        }
        if (ep != 0)
        {
            unit.Ep = Math.Clamp(unit.Ep - ep, 0, unit.MaxEp);
            ShowStatusDamage(unit, 0);
            _log += $"\n{unit.Name} loses {ep} EP.";
        }
    }

    /// <summary>A status's damage shows as a strike's does: the unit's damage motion and face, and the number over it.</summary>
    private void ShowStatusDamage(BattleCombatant unit, int damage)
    {
        int recover = _catalog?.BattleModels() is { } models && unit.CharacterId > 0 && unit.CharacterId < models.Length
            && _catalog.BattleMotionTiming(models[unit.CharacterId], 4) is { } timing ? timing.Frames * 2 : 2;
        _shows.Enqueue((0, null, 0, null, 0, () =>
        {
            Play(unit, 4);
            Face(unit, 58);
            UnitSound(unit, 2, 1);
            _recovering[unit] = (recover, false, 0, 0);
            if (damage > 0 && UnitIndex(unit) is >= 0 and var index) _figures.Add((index, damage, false, StrikeHit.Struck, 30));
        }));
        ShowStill();
        if (!unit.Alive && _enemies.Contains(unit)) ShowFall(unit);
    }

    /// <summary>
    /// The fallen that statuses raise (stat2Proc), once each command's deaths are done: Auto Revive (group 2's 0x4000)
    /// raises a unit with its max HP, and group 3's 0x800 with half, unless the unit stands behind the front, each spent.
    /// </summary>
    private void ReviveFallen()
    {
        foreach (var unit in Fighters())
        {
            if (unit.Alive) { ResetStatus(unit, 7, 0x4); continue; }
            int hp = 0;
            if (Holds(unit, 2, 0x4000)) { ResetStatus(unit, 2, 0x4000); hp = unit.MaxHp; }
            else if (!BackLine(unit, 0) && Holds(unit, 3, 0x800)) { ResetStatus(unit, 3, 0x800); hp = unit.MaxHp / 2; }
            else if (_enemies.Contains(unit))
            {
                // A fallen enemy (unit flag 0x40) shielded by group 1's 0x1 spends it; one marked by group 7's 0x4 changes
                // into the item its gain record names, when that item's kind holds it: "Changed to <item>!" in the battle's
                // message window (battleMsg: 16, 348 for 30 frames), straight into the bag (dataBoxInc). Either takes
                // group 1's 0x100.
                if (Holds(unit, 1, 0x1)) { ResetStatus(unit, 1, 0x1); SetStatus(unit, 1, 0x100); }
                else if (Holds(unit, 7, 0x4))
                {
                    ResetStatus(unit, 7, 0x4);
                    SetStatus(unit, 1, 0x100);
                    var (kind, item) = _state?.Units?.ChangedInto(unit.CharacterId) ?? (0, 0);
                    if (ItemHeld(kind, item) && _catalog?.ItemName(kind, item) is { Length: > 0 } name)
                    {
                        OpenMessage(16, 348, $"Changed to {name}!", 30);
                        _state?.AddItem(item, 1, kind);
                    }
                }
            }
            ResetStatus(unit, 7, 0x4);
            if (hp == 0) continue;
            unit.Hp = Math.Min(unit.MaxHp, hp);
            // unitCmdWake: the raised unit stands in its motion 37 with its damage bank's sound 5.
            Play(unit, 37);
            UnitSound(unit, 2, 5);
            _log += $"\n{unit.Name} is revived ({unit.Hp} HP).";
        }
    }

    /// <summary>
    /// Whether item <paramref name="item"/> of kind <paramref name="kind"/> is one its kind's table holds (itemGrpChk):
    /// the items below 0x49, the weapons below 0x74, the armour below 0xb3, the accessories below 0xb5.
    /// </summary>
    private static bool ItemHeld(int kind, int item) => item > 0 && item < kind switch { 0 => 0x49, 1 => 0x74, 2 => 0xb3, 3 => 0xb5, _ => 0 };

    /// <summary>
    /// The technique in the unit's slot <paramref name="slot"/>, or zero; using it adds its delay to the unit's turn
    /// (unitJobTypeAtk), which lengthens its next wait.
    /// </summary>
    private int Technique(BattleCombatant unit, int slot)
    {
        int[] techniques = _state?.Units?.Techniques(unit.CharacterId) ?? Array.Empty<int>();
        // An A.G.W.S.'s first keys name its weapons (keyCmd2tid): the square its second slot's, the triangle its first's.
        int technique = unit.IsAgws && slot is 0 or 1 ? ComboTechnique(unit, new[] { slot + 1 })
            : slot >= 0 && slot < techniques.Length ? techniques[slot] : 0;
        if (technique > 0 && _state?.Units is { } units) unit.Delay += units.Delay(technique);
        return technique;
    }

    /// <summary>The battle's units in the order of its unit table: the party's, then the enemies'.</summary>
    private IEnumerable<BattleCombatant> Fighters() => _party.Concat(_enemies);

    /// <summary>
    /// Makes the action stock (actStockMaxGet, actStockMake): it holds half the units still fighting, rounded up and at
    /// most four. Pass after pass over the unit table, each unit not yet in it counts its wait down (calcWctDec: one,
    /// or two when rnd(100), which runs 0 to 100, falls under 30) and joins it when the wait is spent.
    /// </summary>
    private void MakeStock()
    {
        _stock.Clear();
        _stockAt = 0;
        // actStockMaxGet and actStockMake count only the units that can act (calcBattleChk); calcWctDec waits them down.
        var fighting = Fighters().Where(CanAct).ToList();
        int size = Math.Min(4, (fighting.Count + 1) / 2);
        while (_stock.Count < size && fighting.Any(f => !f.Stocked))
            foreach (var fighter in fighting)
            {
                if (fighter.Stocked) continue;
                fighter.Wait = Math.Max(0, fighter.Wait - (Dice.Next(101) < 30 ? 2 : 1));
                if (fighter.Wait > 0) continue;
                fighter.Stocked = true;
                _stock.Add(fighter);
                if (_stock.Count == size) break;
            }
    }

    /// <summary>
    /// A unit's turn ends: its statuses act on the command it took (stat1Proc) and raise the fallen (stat2Proc), then
    /// (calcTurnEnd) it leaves the stock, waits its full wait again and its statuses count a turn down (calcStatTurn).
    /// </summary>
    private void TurnEnd(BattleCombatant fighter)
    {
        TurnProgram("end", fighter);
        AfterCommand(fighter, _command);
        _command = 0;
        ReviveFallen();
        fighter.Stocked = false;
        fighter.Boosted = false;
        fighter.Wait = fighter.FullWait;
        fighter.Delay = 0;
        fighter.CriticalStreak = false;
        CountStatusTurns(fighter);
    }

    /// <summary>
    /// Goes on to the stock's next turn (actStockPick), making a new stock when this one is spent and skipping the units
    /// that have fallen. The enemies take their turns as they come, until it is a party member's.
    /// </summary>
    private void NextTurn(bool advance)
    {
        if (advance) _stockAt++;
        for (int guard = 0; guard < 64; guard++)
        {
            if (_party.All(p => !p.Alive)) { End(BattleOutcome.Defeat); return; }
            // actStockPick takes a boosted unit (the stock's boost slot) before the stock's next turn, and makes a new
            // stock only when the old is spent and no unit waits in the slot.
            if ((_countered ?? _boosted) is { } boosted)
            {
                if (_countered != null) _countered = null;
                else _boosted = null;
                boosted.Stocked = true;
                _stock.Insert(Math.Min(_stockAt, _stock.Count), boosted);
            }
            if (_stockAt >= _stock.Count) MakeStock();
            if (_stock.Count == 0) return;
            var fighter = _stock[_stockAt];
            // A fallen unit's turn goes, and so does one that can no longer act (calcBattleChk) or that a strike took out
            // of the stock while it could not.
            if (!CanAct(fighter) || !fighter.Stocked) { fighter.Stocked = false; _stockAt++; continue; }
            // calcTurnStart: the unit gains 4 AP, to at most 6: all 6 under AP MAX (group 2's 0x10, group 6's 0x1000), half
            // under AP Half (group 0's 0x40, group 4's 0x20), and one more under group 7's 0x20. The panels show the gain
            // when the turn's camera starts.
            int turnAp = Holds(fighter, 2, 0x10) || Holds(fighter, 6, 0x1000) ? MostAp : TurnAp;
            if (Holds(fighter, 0, 0x40) || Holds(fighter, 4, 0x20)) turnAp /= 2;
            if (Holds(fighter, 7, 0x20)) turnAp++;
            int gained = Math.Min(MostAp, fighter.Ap + turnAp) - fighter.Ap;
            fighter.Ap += gained;
            if (_party.Contains(fighter)) _apUnshown = (fighter, gained);
            // The set's code for the turn's start runs as the turn begins: a member's once the actions before it have
            // played, with its camera (battleCtrl's calcTurnStart comes after battleExec's last), an enemy's as it
            // chooses. Before the units have entered the programs have not started: the first turn's runs as they do.
            bool member = _party.Contains(fighter);
            if (_entryFrames == 0 && !member) TurnProgram("start", fighter);
            // Each turn opens with the turn's camera (camEventTurnStartSet: event 6, the unit and its target).
            // The banner goes when the next unit's turn begins (battleExecNorm's menuCritDispOff).
            int slot = _eventSlot;
            var order = UpcomingTurns().ToList();
            if (advance) _shows.Enqueue((6, fighter, 0, CurrentTarget(), 30, () =>
            {
                // The unit whose turn it is as the turn begins: an A.G.W.S. called before it has taken its pilot's
                // place in the stock since (unitTblChg in the change's show).
                var now = member && _stockAt < _stock.Count && _party.Contains(_stock[_stockAt]) ? _stock[_stockAt] : fighter;
                // Its turn's AP is its own (calcTurnStart on the unit the stock now holds).
                if (!ReferenceEquals(now, fighter)) now.Ap = Math.Min(MostAp, now.Ap + gained);
                _bannerX = null; (_turnShown, _slotShown, _orderShown) = (now, slot, order); _apUnshown = null;
                if (member) TurnProgram("start", now);
            }));
            EnemiesBoost();
            if (member) return;
            EnemyTurn(fighter);
            TurnEnd(fighter);
            NextEventSlot();
            _stockAt++;
        }
    }

    /// <summary>
    /// Whether R1 or R2 is held (battleCtrlBoostPl reads the held pad's 0xa): while it is, the square, the triangle and
    /// the circle boost the party's first, second and third member.
    /// </summary>
    public bool BoostHeld { get; set; }

    /// <summary>The unit waiting in the stock's boost slot (actStock's 0x14) to take the next turn.</summary>
    private BattleCombatant? _boosted;

    /// <summary>The unit waiting in the stock's counter slot (actStock's 0x10), taken even before a boosted one.</summary>
    private BattleCombatant? _countered;

    /// <summary>
    /// A strike's end may set its target countering (scenarioBatEnd's counterProc, for a technique command whose target
    /// still stands): when the technique's class holds 0x80 and its flags not 0x800, a roll of a hundred under the
    /// target's counter rate (its record's byte 0x16 and a member's skills, calcSkill 0x4000, 0x4000; at most 100) counters
    /// (calcCounter). An enemy then takes the counter slot when it may (calcBoostChk and calcBoost without a boost spent);
    /// a member gains 25 boost points instead (calcBp), unless it holds group 7's 0x800 and may take the slot.
    /// </summary>
    private void Counter(BattleCombatant attacker, BattleCombatant target, int technique)
    {
        if (target.Hp <= 0 || _state?.Units is not { } units || (units.TechniqueClass(technique) & 0x80) == 0) return;
        if ((units.TechniqueFlags(technique) & 0x800) != 0) return;
        int rate = Math.Min(100, RecordField(target, 0x16, 1) + (_party.Contains(target) ? LiveSkillBonus(target.CharacterId, 0x4000, 0x4000) : 0));
        if (Dice.Next(100) >= rate) return;
        if ((_enemies.Contains(target) || Holds(target, 7, 0x800)) && CanBoost(target, counter: true)) BoostUnit(target, counter: true);
        else if (_party.Contains(target)) AddBoostPoints(target, 25);
        _log += $"\n{target.Name} counters {attacker.Name}.";
    }

    /// <summary>
    /// Boosts the party's member at <paramref name="place"/> (battleCtrlBoostPl: the square 0, the triangle 1, the circle
    /// 2) when it may, its turn coming before the stock's next.
    /// </summary>
    public bool Boost(int place)
    {
        if (!_active || UnitOf(place) is not { } member || !CanBoost(member)) return false;
        BoostUnit(member);
        return true;
    }

    /// <summary>
    /// Whether a unit may boost (calcBoostChk with the boost slot): it stands (flag 0x80 clear, HP above 0), has not
    /// boosted already (0x400), is not the unit taking its turn, waits for no turn in the stock (0x10), the slot is free,
    /// it holds a boost and not group 1's 0x4. (A unit whose record's 0x1c holds 0x40 also needs accessory 0x83; no unit
    /// the battles here meet has it.)
    /// </summary>
    private bool CanBoost(BattleCombatant unit, bool counter = false) =>
        unit.Alive && !unit.Boosted && !Holds(unit, 1, 0x4) && !(_stockAt < _stock.Count && ReferenceEquals(_stock[_stockAt], unit))
        && (counter ? _countered == null : !unit.Stocked && _boosted == null && unit.BoostGauge > 0);

    /// <summary>
    /// Boosts a unit (calcBoost with the boost slot): it spends a boost (calcBc), is marked boosted, waits in the slot and
    /// shows its boost (decoEffCall kind 100: effect 0xa3d for size classes 0 and 1, 0xa3e for 2, 0xa3f for 3 and 4)
    /// with the system's sound 9: the longplay's Shion boosts at 2196.4 s, her gauge dropping with the sound.
    /// </summary>
    private void BoostUnit(BattleCombatant unit, bool counter = false)
    {
        if (!counter) unit.BoostGauge = Math.Clamp(unit.BoostGauge - 1, 0, MostBoosts);
        unit.Boosted = true;
        if (counter) _countered = unit;
        else _boosted = unit;
        int number = UnitNumber(unit);
        int effect = UnitParameter(number, 13) switch { 0 or 1 => 0xa3d, 2 => 0xa3e, 3 or 4 => 0xa3f, _ => 0 };
        if (effect != 0 && UnitIndex(unit) is >= 0 and var index) StartEffect(effect, index, index);
        _sounds.Add(SoundBoost);
        _log += $"\n{unit.Name} boosts.";
    }

    /// <summary>
    /// As a turn starts (battleCtrlBoostEn) the enemies, in their order, may boost: the first that may and whose roll of
    /// a hundred falls under its chance does.
    /// </summary>
    private void EnemiesBoost()
    {
        foreach (var enemy in _enemies)
            if (CanBoost(enemy) && Dice.Next(100) < enemy.BoostChance) { BoostUnit(enemy); return; }
    }

    /// <summary>
    /// The EP <paramref name="unit"/> spends on technique <paramref name="technique"/> (calcTakeEpGet): the record's
    /// second byte, doubled under group 1's 0x10, halved under group 3's 0x200, doubled under group 3's 0x40, nothing
    /// under group 7's 0x100 for a Tech Attack in one of the unit's HI slots (calcSlotAChk), and at most 99.
    /// </summary>
    private int EpCost(BattleCombatant unit, int technique)
    {
        if (_state?.Units is not { } units) return 0;
        int cost = units.EpCost(technique);
        if (Holds(unit, 1, 0x10)) cost *= 2;
        if (Holds(unit, 3, 0x200)) cost /= 2;
        if (Holds(unit, 3, 0x40)) cost *= 2;
        if (Holds(unit, 7, 0x100) && _party.Contains(unit) && _state.Vitals(unit.CharacterId).Specials.Take(2).Contains(technique)) cost = 0;
        return Math.Min(99, cost);
    }

    private void EnemyTurn(BattleCombatant enemy)
    {
        var target = _party.FirstOrDefault(p => p.Alive);
        if (target == null) return;
        // The enemy's own code chooses: a command of zero holds back (the tutorial's "Observing"), otherwise its slot's
        // technique against the unit it names.
        if (_minds.TryGetValue(enemy, out var thinking))
        {
            _decision = null;
            // thinkUnitAtkExec: r16 the unit, r17 a command to take.
            thinking.Mind.Set(0x8010, UnitNumber(enemy));
            thinking.Mind.Set(0x8011, 1);
            _runningAhead = true;
            try { thinking.Mind.Script.InvokeHandler(thinking.Handler, null); }
            finally { _runningAhead = false; }
        }
        EnemyStrike(enemy, _decision);
    }

    /// <summary>
    /// An enemy takes a command its code made (THINKSET's r17 to r19): none, or a command of zero, holds back (the
    /// tutorial's "Observing"); otherwise it strikes with its slot's technique the member the command names, or the
    /// first who stands.
    /// </summary>
    private IReadOnlyList<int> EquippedBattleEthers(int characterId)
    {
        if (_state == null || characterId <= 0) return Array.Empty<int>();
        var v = _state.Vitals(characterId);
        return v.BattleEthers.Count > 0 ? v.BattleEthers : v.Ethers;
    }

    private int LiveSkillBonus(int characterId, int mask, int bits)
    {
        if (_state?.Units is not { } units) return 0;
        if (characterId >= 17)
            return units.SkillBonus(characterId, mask, bits, _state.Agws(characterId).Accessories, Array.Empty<int>());
        var vitals = _state.Vitals(characterId);
        return units.SkillBonus(characterId, mask, bits, vitals.Accessories, vitals.EquippedSkills);
    }

    // cmdAtktblSortSub (OV01.OVL 0xa200a8): sorts attack table entries by cmdUnitparaSub(target, paraId) (mode 0 descending, mode 1 ascending).
    private void SortAttackTable(ThinkContext ctx, int table, int paraId, bool descending)
    {
        int count = ctx.Half(table);
        if (count <= 1 || count > 64) return;
        var entries = new List<(int Tech, int Target, int Score)>(count);
        for (int i = 0; i < count; i++)
        {
            int tech = ctx.Half(table + 2 + 4 * i);
            int tgt = ctx.Half(table + 4 + 4 * i);
            entries.Add((tech, tgt, UnitParameter(tgt, paraId)));
        }
        entries.Sort((a, b) => descending ? b.Score.CompareTo(a.Score) : a.Score.CompareTo(b.Score));
        for (int i = 0; i < count; i++)
        {
            ctx.PutHalf(table + 2 + 4 * i, entries[i].Tech);
            ctx.PutHalf(table + 4 + 4 * i, entries[i].Target);
        }
    }

    private int SearchAttackTable(ThinkContext ctx, int table, int techWant, int targetWant)
    {
        int count = ctx.Half(table);
        for (int i = 0; i < count && i < 64; i++)
        {
            int tech = ctx.Half(table + 2 + 4 * i);
            int tgt = ctx.Half(table + 4 + 4 * i);
            if ((techWant < 0 || tech == techWant) && (targetWant < 0 || tgt == targetWant)) return i;
        }
        return -1;
    }

    private void TransformUnit(int unitNumber, int newCharacterId)
    {
        if (UnitOf(unitNumber) is not { } unit || newCharacterId <= 0) return;
        int idx = _enemies.IndexOf(unit);
        if (idx < 0 || _state?.Units?.Numbered(newCharacterId) is not { } rec) return;
        string[] names = _catalog?.EnemyNames() ?? Array.Empty<string>();
        string name = newCharacterId - 1 < names.Length && names[newCharacterId - 1].Length > 0 ? names[newCharacterId - 1] : unit.Name;
        var replaced = new BattleCombatant(name, rec.Hp, rec.Ep, rec.Strength, rec.Vitality, newCharacterId)
        {
            Place = unit.Place,
            Kind = (rec.Flags & 0x4000) != 0 ? 2 : (rec.Flags & 0x2000) != 0 ? 1 : 0,
            Agility = rec.Agility,
            Member = unit.Member,
            Record = rec,
            Hp = Math.Min(unit.Hp, rec.Hp),
            Ep = Math.Min(unit.Ep, rec.Ep),
        };
        _enemies[idx] = replaced;
        for (int s = 0; s < _stock.Count; s++) if (ReferenceEquals(_stock[s], unit)) _stock[s] = replaced;
        _changes.Add((unitNumber, newCharacterId, UnitBase(unitNumber, 0).At));
    }

    private void CreateEnemyUnit(int slot, int characterId, int place)
    {
        if (characterId <= 0 || _enemies.Count >= 5) return;
        var rec = _state?.Units?.Numbered(characterId);
        string[] names = _catalog?.EnemyNames() ?? Array.Empty<string>();
        string name = characterId - 1 < names.Length && names[characterId - 1].Length > 0 ? names[characterId - 1] : $"Enemy {characterId}";
        var created = new BattleCombatant(name, rec?.Hp ?? 120, rec?.Ep ?? 20, rec?.Strength ?? 18, rec?.Vitality ?? 8, characterId)
        {
            Place = place > 0 ? place : _enemies.Count + 1,
            Record = rec,
            Agility = rec?.Agility ?? 10,
        };
        if (slot >= 3 && slot - 3 < _enemies.Count) _enemies[slot - 3] = created;
        else _enemies.Add(created);
        _changes.Add((3 + _enemies.IndexOf(created), characterId, UnitBase(3 + _enemies.IndexOf(created), 0).At));
    }

    private void EnemyStrike(BattleCombatant enemy, (int Command, int Slot, int Target)? decision)
    {
        var target = _party.FirstOrDefault(p => p.Alive);
        if (target == null || !enemy.Alive) return;
        if (decision is { Command: 0 }) { _log += $"\n{enemy.Name} is observing."; return; }
        if (decision is { } decided && _party.FirstOrDefault(p => p.Alive && p.CharacterId == decided.Target) is { } named) target = named;
        _command = 1;
        int raw = Math.Max(1, enemy.EffectiveAttack - target.EffectiveDefense / 2);
        int technique = Technique(enemy, decision?.Slot ?? 0);
        // unitCmdAtk: the command spends its technique's EP (calcEp of calcTakeEpGet's, negated) as it starts.
        if (technique > 0) enemy.Ep = Math.Clamp(enemy.Ep - EpCost(enemy, technique), 0, enemy.MaxEp);
        int aimByte = technique > 0 && _state?.Units != null ? _state.Units.TechniqueByte(technique, 0) : 0;
        bool ownSide = (aimByte & 0x40) != 0 && (aimByte & 0x80) == 0;
        bool aoe = (aimByte & 0x10) != 0;
        if (ownSide && technique > 0 && _state?.Units != null)
        {
            var allies = aoe ? _enemies.Where(e => e.Alive).ToList() : new List<BattleCombatant> { _enemies.Where(e => e.Alive).OrderBy(e => e.Hp).FirstOrDefault() ?? enemy };
            bool restores = _state.Units.Restores(technique);
            int power = _state.Units.Power(technique);
            for (int i = 0; i < allies.Count; i++)
            {
                var ally = allies[i];
                int delta = restores ? -Math.Max(1, (enemy.Record?.EtherAttack ?? 10) * power) : 0;
                if (i == 0) ShowAction(enemy, technique, ally, delta);
                Land(enemy, ally, delta, technique);
            }
            _log += $"\n{enemy.Name} uses a support technique.";
            return;
        }
        var targets = aoe ? _party.Where(p => p.Alive).ToList() : new List<BattleCombatant> { target };
        int firstDamage = 0;
        for (int ti = 0; ti < targets.Count; ti++)
        {
            var t = targets[ti];
            int damage = RetailDamage(enemy, t, technique) ?? (t.Guarding ? Math.Max(1, raw / 2) : raw);
            int lost = Math.Min(damage, t.Hp);
            _unstruck[t] = _unstruck.GetValueOrDefault(t) + lost;
            if (ti == 0) { firstDamage = damage; ShowAction(enemy, technique, t, damage, landed: () => _unstruck[t] -= lost); }
            else _unstruck[t] -= lost;
            Land(enemy, t, damage, technique);
            Counter(enemy, t, technique);
        }
        _log += $"\n{enemy.Name} strikes {(targets.Count > 1 ? "the party" : target.Name)} for {firstDamage} damage.";
    }

    /// <summary>The turns left in the action stock, from the one being taken.</summary>
    private IEnumerable<BattleCombatant> UpcomingTurns() => _stock.Skip(_stockAt).Where(f => f.Alive);

    private BattleCombatant? ActivePartyMember() =>
        _stockAt < _stock.Count && _party.Contains(_stock[_stockAt]) && _stock[_stockAt].Alive
            ? _stock[_stockAt]
            : _party.FirstOrDefault(p => p.Alive);

    /// <summary>The items the party holds that do something in battle, each with its use (dataItmGet).</summary>
    private List<(int Number, RetailUnitTable.ItemUse Use)> UsableItems() =>
        _state?.Units is { } units
            ? Enumerable.Range(1, 0x48).Where(number => _state.HasItem(number, 1)).Select(number => (Number: number, Use: units.Item(number)))
                .Where(held => held.Use is { Flags: not 0 }).Select(held => (held.Number, held.Use!.Value)).ToList()
            : new();

    private bool HasUsableItem() => UsableItems().Count > 0;

    /// <summary>
    /// Uses the item the party most needs: one that revives (flag 0x8) on a fallen member, one that cures (0x4) what a
    /// member suffers, one that restores HP (0x1) on a member below half, one that restores EP (0x2) on the user below
    /// half, and otherwise one that restores HP on the member with the least. The retail's menu lets the player choose; what each item does is the retail's (<see cref="UseItem"/>).
    /// </summary>
    private bool TryUseBestItem(BattleCombatant actor)
    {
        var held = UsableItems();
        (int Number, RetailUnitTable.ItemUse Use)? Pick(Func<RetailUnitTable.ItemUse, bool> fits) =>
            held.Where(item => fits(item.Use)).OrderBy(item => item.Use.Amount).Select(item => ((int, RetailUnitTable.ItemUse)?)item).FirstOrDefault();
        bool Cures(RetailUnitTable.ItemUse use, BattleCombatant member) => (use.Flags & 0x4) != 0 && use.Cures switch
        {
            0 => Enumerable.Range(0, 4).Any(group => (member.Statuses[group] & 0x7fff) != 0),
            1 => (member.Statuses[0] & 0x7fff) != 0,
            2 => (member.Statuses[1] & 0x7fff) != 0,
            _ => false,
        };
        var injured = _party.Where(p => p.Alive).OrderBy(p => (float)p.Hp / p.MaxHp).FirstOrDefault();
        var afflicted = _party.FirstOrDefault(p => p.Alive && held.Any(item => Cures(item.Use, p)));
        foreach (var (target, item) in new[]
        {
            (_party.FirstOrDefault(p => !p.Alive), Pick(use => (use.Flags & 0x8) != 0)),
            (afflicted, afflicted is { } sick ? Pick(use => Cures(use, sick)) : null),
            (injured is { } low && low.Hp * 2 < low.MaxHp ? low : null, Pick(use => (use.Flags & 0x1) != 0)),
            (actor.Ep * 2 < actor.MaxEp ? actor : null, Pick(use => (use.Flags & 0x2) != 0)),
            (injured, Pick(use => (use.Flags & 0x1) != 0)),
        })
        {
            if (target == null || item is not { } chosen) continue;
            _state!.RemoveItem(chosen.Number, 1);
            int hp = target.Hp, ep = target.Ep;
            UseItem(target, chosen.Use);
            string name = _catalog?.ItemName(0, chosen.Number) ?? $"item {chosen.Number}";
            _log = $"{actor.Name} uses {name} on {target.Name} (HP {target.Hp - hp:+#;-#;0}, EP {target.Ep - ep:+#;-#;0}).";
            return true;
        }
        return false;
    }

    /// <summary>
    /// What an item does to the unit it is used on (calcUseItem, calcDmgItem). HP (flag 0x1): 50 × its amount, twice as
    /// much under group 3's 0x80 (which that spends), half under HP Half (group 0's 0x8), taken instead from a unit whose
    /// record's flags hold 0x200 and again turned by Reverse (group 0's 0x10), and nothing for a frame (flag 0x1000) when
    /// byte 9 says so. EP (0x2): 10 × its amount, twice under group 3's 0x80, half under EP Half (group 1's 0x40). A cure
    /// (0x4) takes a unit that cannot act out of the stock and ends the first four groups (0), group 0 (1) or group 1 (2),
    /// bits 0x7fff of each. A revival (0x8): max HP × its amount / 20. Flag 0x10 sets group (its amount)'s bits (halfword
    /// 0x0e), and flag 0x100 with amount 2 gives a boost (calcBc).
    /// </summary>
    private void UseItem(BattleCombatant target, RetailUnitTable.ItemUse use)
    {
        if ((use.Flags & 0x1) != 0)
        {
            int hp = 50 * use.Amount;
            if (Holds(target, 3, 0x80)) { ResetStatus(target, 3, 0x80); hp = 100 * use.Amount; }
            if (Holds(target, 0, 0x8)) hp /= 2;
            if (((target.Record?.Flags ?? 0) & 0x200) != 0) hp = -hp;
            if (Holds(target, 0, 0x10)) hp = -hp;
            if (use.SparesMechanical && ((target.Record?.Flags ?? 0) & 0x1000) != 0) hp = 0;
            target.Hp = Math.Clamp(target.Hp + hp, 0, target.MaxHp);
        }
        if ((use.Flags & 0x2) != 0)
        {
            int ep = 10 * use.Amount;
            if (Holds(target, 3, 0x80)) { ResetStatus(target, 3, 0x80); ep = 20 * use.Amount; }
            if (Holds(target, 1, 0x40)) ep /= 2;
            target.Ep = Math.Clamp(target.Ep + ep, 0, target.MaxEp);
        }
        if ((use.Flags & 0x4) != 0)
        {
            if (!CanAct(target)) target.Stocked = false;
            if (use.Cures == 0) for (int group = 0; group < 4; group++) ResetStatus(target, group, 0x7fff);
            else if (use.Cures is 1 or 2) ResetStatus(target, use.Cures - 1, 0x7fff);
        }
        if ((use.Flags & 0x8) != 0) target.Hp = Math.Clamp(target.Hp + target.MaxHp * use.Amount / 20, 0, target.MaxHp);
        if ((use.Flags & 0x10) != 0 && use.Amount < 4) SetStatus(target, use.Amount, use.Status & 0xffff);
        if ((use.Flags & 0x100) != 0 && use.Amount == 2) target.BoostGauge = Math.Min(MostBoosts, target.BoostGauge + 1);
    }

    /// <summary>The field the status panels were last drawn on, and whether it holds their pictures.</summary>
    private IPortableFieldPresentation? _statusField;
    private bool _statusPictures;
    private int _statusFrame;
    private readonly List<PortableScreenQuad> _statusQuads = new();
    private readonly HashSet<char> _glyphs = new();
    /// <summary>
    /// The status pictures, and those the field has been given: the field makes a picture's texture only when a quad
    /// of the same call draws it, so a picture first drawn later (a digit the HP reaches) is given then.
    /// </summary>
    private readonly Dictionary<string, RasterImage> _statusImages = new(StringComparer.Ordinal);
    private readonly HashSet<string> _statusGiven = new(StringComparer.Ordinal);
    private static readonly System.Numerics.Vector4 DigitTint = new(2f, 2f, 2f, 1f);
    private static readonly System.Numerics.Vector4 LowHpTint = new(2f, 0f, 0f, 1f);

    /// <summary>The names of the status panels' pictures, as the installer saves them.</summary>
    private static IEnumerable<string> StatusPictures()
    {
        foreach (string label in new[] { "hp", "ep", "ap", "bg" }) yield return $"battle_label_{label}";
        for (int digit = 0; digit < 10; digit++) { yield return $"battle_digit_{digit}"; yield return $"battle_small_{digit}"; }
        foreach (string name in new[] { "battle_slash", "battle_ap_on", "battle_ap_off", "battle_boost", "battle_glow", "battle_crit_plate", "battle_crit_hi", "battle_damage_crit", "battle_damage_miss", "battle_damage_guard", "battle_points", "battle_points_1", "battle_points_2", "battle_points_3", "battle_slot_frame", "battle_slot_0", "battle_slot_1", "battle_slot_2", "battle_slot_3" }) yield return name;
        for (int digit = 0; digit < 10; digit++) yield return $"battle_damage_{digit}";
        for (int frame = 0; frame < 6; frame++) yield return $"battle_cursor_{frame}";
        for (int face = 0; face < 12; face++) yield return $"battle_face_{face}";
        for (int row = 0; row < Installation.RetailInstallation.BattleStatusIconRows; row++)
            for (int column = 0; column < Installation.RetailInstallation.BattleStatusIconColumns; column++) yield return $"battle_status_{column}_{row}";
        for (int key = 1; key <= 8; key++) yield return $"battle_key_{key}";
        foreach (string name in new[] { "battle_bar", "battle_guide", "battle_turn_0", "battle_turn_1", "battle_turn_2", "battle_turn_3", "battle_turn_4", "battle_turn_5", "battle_turn_6", "battle_turn_7", "battle_map", "battle_map_over", "battle_map_under", "battle_map_unit", "battle_map_kind_0", "battle_map_kind_1", "battle_map_kind_2", "battle_order_kind_0", "battle_order_kind_1", "battle_order_kind_2", "battle_order_glow", "battle_order_frame", "battle_boost_plate", "battle_boost_tab", "battle_boost_frame", "battle_boost_held", "battle_boost_ring", "battle_boost_ring_counter" }) yield return name;
        for (int id = 0; id < 12; id++) yield return $"battle_order_face_{id}";
        for (int step = 0; step < Installation.RetailInstallation.BattleMenuFrames; step++) yield return $"battle_menu_frame_{step}";
        for (int label = 0; label < Installation.RetailInstallation.BattleMenuLabels; label++) yield return $"battle_menu_label_{label}";
        for (int code = '!'; code <= '~'; code++) yield return $"battle_glyph_{code}";
        foreach (char wide in "・＾／") yield return $"battle_glyph_{(int)wide}";
        foreach (string name in RetailMenuScreen.Pictures()) yield return name;
    }

    /// <summary>
    /// Draws the party's status panels as the battle overlay's menuPlStatPut (0xa29cd0) draws them, in its frame of 512
    /// by 448, on the field's window layer (320 by 224). Member n's panel stands at 172·n across and 16 down (it
    /// slides in from −88 and rests there); from x = 172·n − 8: the active member's glow, 160 by 88 at x + 12, y − 12,
    /// added in a strength that swings between 10 and 137 of 128 with the frame; the portrait, 40 by 80 at x + 16, y − 8
    /// (the character's number less one picks it); the labels at x + 48 (HP at y, EP at y + 16, AP at y + 34, BG at
    /// y + 50); HP in four large digits at x + 66 and the most in four small at x + 126, y + 2, after a slash at
    /// x + 118, y + 2; EP the same in two digits at x + 90, y + 17 and x + 126, y + 19; six AP arrows 16 apart from
    /// x + 66, y + 34, lit while points remain; the boost gauge at x + 68, y + 48 with its pink fill (255, 32, 128)
    /// from x + 73, y + 54 to y + 58, and the boosts in one small digit at x + 130, y + 48.
    /// </summary>
    public void Present(IPortableFieldPresentation field, Func<string, RasterImage> loadImage, Func<string, bool> installed, Func<int, System.Numerics.Vector2?>? unitScreen = null, Func<int, float, System.Numerics.Vector2?>? targetScreen = null, Func<Vector3, System.Numerics.Vector2?>? placeScreen = null)
    {
        if (!_active && !Busy) { Withdraw(); return; }
        if (!ReferenceEquals(field, _statusField) || !_statusPictures)
        {
            _statusField = field;
            _statusGiven.Clear();
            var pictures = _statusImages;
            pictures.Clear();
            foreach (string name in StatusPictures())
            {
                if (installed(name)) pictures[name] = loadImage(name);
                else if (!name.StartsWith("battle_glyph_", StringComparison.Ordinal)) return;
            }
            _statusPictures = true;
            _glyphs.Clear();
            foreach (string name in pictures.Keys)
                if (name.StartsWith("battle_glyph_", StringComparison.Ordinal)) _glyphs.Add((char)int.Parse(name["battle_glyph_".Length..]));
            // The retail panels and command list take the place of the plain battle panel.
            _overlay?.Hide();
        }
        _statusFrame++;
        // menuStatObj: each panel's figures move toward the member's own each step of 30 a second, an eighth of the way
        // for HP, EP and the boost points and a quarter for AP, and stand on them once within half; the digits and arrows
        // drop the fraction. The longplay's Shion counts 102, 99, 96, 94 ... and holds 81 five steps before 80 (2157.6 s).
        static float Toward(float shown, float real, float share) => MathF.Abs(real - shown) < 0.5f ? real : shown + (real - shown) * share;
        foreach (var member in _party)
        {
            float hp = Math.Min(member.MaxHp, member.Hp + _unstruck.GetValueOrDefault(member)), ep = member.Ep, boost = member.BoostPoints;
            float ap = _apUnshown is { } held && held.Member == member ? member.Ap - held.Ap : member.Ap;
            var figures = _panelShown.TryGetValue(member, out var was) ? was : (Hp: hp, Ep: ep, Ap: ap, Boost: boost);
            if ((_statusFrame & 1) == 0)
            {
                figures = (Toward(figures.Hp, hp, 0.125f), Toward(figures.Ep, ep, 0.125f), Toward(figures.Ap, ap, 0.25f), Toward(figures.Boost, boost, 0.125f));
                StepShownStatus(member);
            }
            _panelShown[member] = figures;
        }
        if (_panelWait > 0) _panelWait--;
        else
        {
            _panelTop = MathF.Abs(PanelTo - _panelTop) < 0.5f ? PanelTo : _panelTop + (PanelTo - _panelTop) / 8f;
            _mapTop = MathF.Abs(MapTo - _mapTop) < 0.5f ? MapTo : _mapTop + (MapTo - _mapTop) / 8f;
        }
        const float Across = 320f / 512f, Down = 224f / 448f;
        void Put(string picture, float x, float y, float width, float height, System.Numerics.Vector4? tint = null, string blend = "mix")
            => _statusQuads.Add(new PortableScreenQuad(picture, new System.Numerics.Vector2(x * Across, y * Down), new System.Numerics.Vector2(width * Across, height * Down), Tint: tint, Blend: blend));
        void Number(int value, int digits, bool small, float x, float y, System.Numerics.Vector4? tint = null)
        {
            int width = small ? 10 : 12, height = small ? 13 : 16;
            value = Math.Clamp(value, 0, (int)Math.Pow(10, digits) - 1);
            for (int place = digits - 1, at = 0; place >= 0; place--, at++)
            {
                int digit = value / (int)Math.Pow(10, place) % 10;
                // menuNumPut draws its digits with the vertex colour 0xff of the GS's 0x80, which doubles the texels.
                Put(small ? $"battle_small_{digit}" : $"battle_digit_{digit}", x + at * width, y, width, height, tint ?? DigitTint);
            }
        }
        _statusQuads.Clear();
        if (_victory && _resultPage == 0)
        {
            ShowStatus(field);
            return;
        }
        if (_resultPage > 0)
        {
            ResultScreen();
            // SeisanDisp draws the menus' background (MenuBgTaskMain) behind the windows from the screen's first frame.
            if (_resultFrames >= ResultShown) _resultBackdrop?.Show(field, _resultFrames - ResultShown);
            ShowStatus(field);
            return;
        }
        if (_resultBackdrop != null) { RetailMenuBackdrop.Hide(field); _resultBackdrop = null; }
        var active = _turnShown is { } shown && _party.Contains(shown) && shown.Alive ? shown : ActivePartyMember();
        // The map opens (menuMapHSet 0, half-height 64) while a party member's command is being chosen and folds to 20
        // once it runs and through the enemies' turns (menuMapHSet 1); menuATBObj moves it 8 a frame. The commands, the
        // target's name and line and the units on the map show only while a command is being chosen.
        bool choosing = !Busy && _stockAt < _stock.Count && _party.Contains(_stock[_stockAt]);
        // While the units enter, the map stands open with their places, but nothing is being chosen.
        bool entering = _entryFrames > 0;
        _mapHeight = Math.Clamp(_mapHeight + Math.Sign((choosing || entering ? MapOpen : MapFolded) - _mapHeight) * 8, MapFolded, MapOpen);
        bool mapOpen = _mapHeight == MapOpen;
        // The drum turns one way, 0.1396 a frame, toward the slot's quarter turn (menuTimeSet: slot × π/2, wrapped).
        float drumTo = ((_slotShown * MathF.PI / 2) % (2 * MathF.PI) + 2 * MathF.PI) % (2 * MathF.PI);
        if (MathF.Abs(_drumAngle - drumTo) < 0.1396f) _drumAngle = drumTo;
        else _drumAngle = (_drumAngle + 0.1396f) % (2 * MathF.PI);
        int swing = _statusFrame * 2 & 0xff;
        float glow = ((swing < 0x80 ? swing : 0xff - swing) + 10) / 128f;
        for (int index = 0; index < _party.Count; index++)
        {
            var member = _party[index];
            float x = 172 * index - 8, y = _panelTop;
            // No member glows until the first turn's camera starts; the longplay's panels come in plain.
            if (ReferenceEquals(member, active) && _turnShown != null) Put("battle_glow", x + 12, y - 12, 160, 88, new System.Numerics.Vector4(1f, 1f, 1f, glow), "add");
            if ((member.Pilot ?? member).CharacterId is >= 1 and <= 12 and var faced) Put($"battle_face_{faced - 1}", x + 16, y - 8, 40, 80);
            Put("battle_label_hp", x + 48, y, 18, 12);
            Put("battle_label_ep", x + 48, y + 16, 18, 12);
            Put("battle_label_ap", x + 48, y + 34, 18, 12);
            Put("battle_label_bg", x + 48, y + 50, 18, 12);
            var (panelHp, panelEp, panelAp, bar) = _panelShown.TryGetValue(member, out var panel) ? panel : (member.Hp, member.Ep, member.Ap, member.BoostPoints);
            // menuPlStatPut draws the HP in red (menuNumPut's second colour, 0xff 0 0) while calcIdol2Chk holds: under a
            // fifth of the most, for any unit but an A.G.W.S.
            Number((int)panelHp, 4, false, x + 66, y, member.Hp < member.MaxHp / 5 && !member.IsAgws ? LowHpTint : null);
            Put("battle_slash", x + 118, y + 2, 8, 16);
            Number(member.MaxHp, 4, true, x + 126, y + 2);
            Number((int)panelEp, 2, false, x + 90, y + 17);
            Put("battle_slash", x + 118, y + 19, 8, 16);
            Number(member.MaxEp, 2, true, x + 126, y + 19);
            int ap = (int)panelAp;
            for (int arrow = 0; arrow < 6; arrow++) Put(arrow < ap ? "battle_ap_on" : "battle_ap_off", x + 66 + 16 * arrow, y + 34, 24, 16);
            Put("battle_boost", x + 68, y + 48, 60, 16);
            Number(member.BoostGauge, 1, true, x + 130, y + 48);
            // The points toward the next boost (menuBpBarPut): a bar a pixel a point, 4 high, from 73 across and 54 down.
            if ((int)bar > 0) Put("", x + 73, y + 54, (int)bar, 4, new System.Numerics.Vector4(1f, 32 / 255f, 128 / 255f, 1f));
            // The status it shows (menuStatIconPut): its icon, 22 by 24 at 144 across and 50 down.
            if (_statusShown.TryGetValue(member, out var shownStatus) && StatusIcon(shownStatus.Group, shownStatus.Mask) is { } icon)
                Put($"battle_status_{icon.U / 22}_{icon.V / 24}", x + 144, y + 50, 22, 24);
        }
        // The map stands on whole pixels down the screen, where its markers and figures are placed.
        int mapTop = (int)_mapTop;
        // The battle map (menuMapDisp), which menuStatDispCreate places at 376 across and brings up to 300; its markers
        // sit 52 across, over the map and 129 below its top, tinted from 0xa46890 (blue, pink) by the side chosen.
        // menuMapDisp blends it by its texels' alpha in the PS2's encoded colours: the display blend.
        // The event slot's drum (menuEventTimerDispSub): twelve faces 18 wide around a radius of 28, centred 13 left of
        // the map and 101 below its top, three to a slot's face, turned about its axle by the drum's turn less π/4; only
        // the faces turned toward the screen are drawn, and the frame over them. No slot and slot 3 both show the coin.
        for (int face = 0; face < 12; face++)
        {
            float from = face * MathF.PI / 6 + _drumAngle - MathF.PI / 4, to = from + MathF.PI / 6;
            float top = 28f * MathF.Sin(from), bottom = 28f * MathF.Sin(to);
            if (bottom <= top || MathF.Cos((from + to) / 2) <= 0f) continue;
            _statusQuads.Add(new PortableScreenQuad($"battle_slot_{face / 3}", new System.Numerics.Vector2((376 - 13 - 9) * Across, (mapTop + 101 + top) * Down),
                new System.Numerics.Vector2(18 * Across, (bottom - top) * Down), UvRect: new System.Numerics.Vector4(0f, face % 3 / 3f, 1f, 1f / 3f)));
        }
        Put("battle_slot_frame", 376 - 24, mapTop + 56, 24, 78);
        // Each half is its outer rows, as tall as the map's half-height, drawn against the middle: the upper ending 64 below
        // the map's top, the lower starting 76 below it (the quarters menuMapDisp mirrors from the same texels).
        var mapTint = System.Numerics.Vector4.One;
        float half = _mapHeight / 140f;
        _statusQuads.Add(new PortableScreenQuad("battle_map", new System.Numerics.Vector2(376 * Across, (mapTop + 64 - _mapHeight) * Down),
            new System.Numerics.Vector2(127 * Across, _mapHeight * Down), UvRect: new System.Numerics.Vector4(0f, 0f, 1f, half), Tint: mapTint, Blend: "display"));
        _statusQuads.Add(new PortableScreenQuad("battle_map", new System.Numerics.Vector2(376 * Across, (mapTop + 76) * Down),
            new System.Numerics.Vector2(127 * Across, _mapHeight * Down), UvRect: new System.Numerics.Vector4(0f, 1f - half, 1f, half), Tint: mapTint, Blend: "display"));
        Put("battle_map_over", 376 + 52, mapTop + 64 - _mapHeight, 24, 10, new System.Numerics.Vector4(2f, 1f, 1f, 1f));
        Put("battle_map_under", 376 + 52, mapTop + 65 + _mapHeight, 24, 10, new System.Numerics.Vector4(1f, 1f, 2f, 1f));
        // The units on the map (menuMapItemDisp): each side's living units as triangles at their battle places, the
        // place's depth across and its distance down. The party's (side 0) stand in the lower half, from 76 below the map's
        // top, 128/12 across and 8 down for each unit of the place; the enemies' (side 1) in the upper half, 128/14 across
        // and 4 up for each unit, the triangle turned over. They are green (0xa468b0) while nothing ails them.
        // The target cursor, while it chooses whom an ether or item is for, stands on that unit.
        var target = _aimFor != 0 ? _aimed : CurrentTarget();
        (int X, int Y)? targetDot = null;
        if (_places != null && mapOpen)
        {
            var green = new System.Numerics.Vector4(0f, 1f, 0f, 1f);
            foreach (var member in _party)
            {
                if (!member.Alive || Math.Abs(member.Place) >= _places.Length) continue;
                var (px, pz) = _places[Math.Abs(member.Place)];
                Put("battle_map_unit", 376 + (int)(-pz * 128f / 12f + 64f - 8f), mapTop + 76 + (int)(px * 64f * 0.125f - 8f), 16, 16, green);
            }
            foreach (var enemy in _enemies)
            {
                int place = Math.Abs(enemy.Place);
                // The back row's places fold onto the three nearest the party's line.
                place = place == 0x23 ? 0x1c : place is 0x20 or 0x22 ? 0x1e : place is 0x1f or 0x21 ? 0x1d : place;
                if (!enemy.Alive || place >= _places.Length) continue;
                var (px, pz) = _places[place];
                int dotX = 376 + (int)(-pz * 128f / 14f + 64f - 8f), dotY = mapTop + (int)(64f - px * 64f * 0.0625f - 8f);
                _statusQuads.Add(new PortableScreenQuad("battle_map_unit", new System.Numerics.Vector2(dotX * Across, dotY * Down),
                    new System.Numerics.Vector2(16 * Across, 16 * Down), Tint: green, FlipV: true));
                if (ReferenceEquals(enemy, target)) targetDot = (dotX, dotY);
            }
        }
        // The attack order (menuStockObjDraw): the coming turns' faces in four slots over the map's middle, 16, 41, 66 and
        // 91 across and 60 down from its corner (0xa3f010). The acting one's frame pulses (its grey from 0x80 to 0xbf over
        // 64 frames); the target's face stands 4 higher.
        int slot = 0;
        var order = _orderShown?.Where(f => f.Alive) ?? UpcomingTurns();
        if (_turnShown is { Alive: true } showing && order.FirstOrDefault() != showing) order = order.Where(f => f != showing).Prepend(showing);
        foreach (var fighter in order.Take(entering ? 0 : 4))
        {
            int faceX = 376 + 16 + 25 * slot, faceY = mapTop + 60 - (ReferenceEquals(fighter, target) ? 4 : 0);
            string face = fighter.CharacterId is >= 1 and <= 12 && _party.Contains(fighter) ? $"battle_order_face_{fighter.CharacterId - 1}" : $"battle_order_kind_{fighter.Kind}";
            Put(face, faceX, faceY, 20, 24);
            if (slot == 0)
            {
                int wave = _statusFrame * 2 & 0x7f;
                float grey = (0x80 + (wave < 0x40 ? wave : 0x7f - wave)) / 128f;
                Put("battle_order_glow", faceX - 4, faceY - 4, 28, 32, new System.Numerics.Vector4(grey, grey, grey, 1f));
            }
            else Put("battle_order_frame", faceX - 2, faceY - 2, 24, 28);
            slot++;
        }
        // The boost display (menuBoostObjDraw) at 260, 404. A unit waiting in the boost slot shows over the plate: a ring
        // behind it, 60 across, about 310, 382, turned 2 degrees back each step (menuBoostObj), its face 40 across and 34
        // up in the frame. Otherwise, while R1 or R2 is held (menuBoostDisp), the plate, its tab 36 across and 20 up, and
        // each member who may boost: its face at 12, 38 or 64 across and 28, 56 or 28 up, in a frame of its button's colour
        // (the square's 0x60, 0, 0x60; the triangle's 0, 0x60, 0; the circle's 0x60, 0, 0).
        const int BoostX = 260, BoostY = 404;
        string OrderFace(BattleCombatant unit) =>
            unit.CharacterId is >= 1 and <= 12 && _party.Contains(unit) ? $"battle_order_face_{unit.CharacterId - 1}" : $"battle_order_kind_{unit.Kind}";
        if ((_countered ?? _boosted) is { } waiting)
        {
            // A counter's ring takes palette 2 (texture slot 10), a boost's palette 0.
            _statusQuads.Add(new PortableScreenQuad(_countered != null ? "battle_boost_ring_counter" : "battle_boost_ring", new System.Numerics.Vector2((BoostX + 50 - 30) * Across, (BoostY - 22 - 30) * Down),
                new System.Numerics.Vector2(60 * Across, 60 * Down), RotationRadians: -0.0349f * (_statusFrame / 2) % (2f * MathF.PI)));
            Put("battle_boost_plate", BoostX, BoostY, 94, 32);
            Put(OrderFace(waiting), BoostX + 40, BoostY - 34, 20, 24);
            Put("battle_boost_held", BoostX + 38, BoostY - 36, 24, 28);
        }
        else if (BoostHeld && !entering)
        {
            Put("battle_boost_plate", BoostX, BoostY, 94, 32);
            Put("battle_boost_tab", BoostX + 36, BoostY - 20, 24, 14);
            int[] boostDx = { 12, 38, 64 }, boostDy = { -28, -56, -28 };
            var boostTints = new[] { new System.Numerics.Vector4(0.75f, 0f, 0.75f, 1f), new System.Numerics.Vector4(0f, 0.75f, 0f, 1f), new System.Numerics.Vector4(0.75f, 0f, 0f, 1f) };
            for (int place = 0; place < Math.Min(3, _party.Count); place++)
            {
                if (!CanBoost(_party[place])) continue;
                Put(OrderFace(_party[place]), BoostX + boostDx[place], BoostY + boostDy[place], 20, 24);
                Put("battle_boost_frame", BoostX + boostDx[place] - 2, BoostY + boostDy[place] - 4, 24, 32, boostTints[place]);
            }
        }
        // The line to the target (menuTgtLineDisp, menuSelLine): from 128 across and 4 above the map's top, 58 to the left,
        // then down to the middle of the target's triangle, a pixel wide, in green while the target can be reached.
        // Over the map from 72 across and 18 above it stand the target's HP in the small digits and its kind's sign.
        if (targetDot is { } dot && target != null && mapOpen && !entering)
        {
            var line = new System.Numerics.Vector4(0f, 1f, 0.5f, 1f);
            void Pixel(float x, float y, float width, float height) =>
                _statusQuads.Add(new PortableScreenQuad("", new System.Numerics.Vector2(x * Across, y * Down), new System.Numerics.Vector2(width * Across, height * Down), Tint: line));
            int fromX = 376 + 0x80 - 0x3a, fromY = mapTop - 4, toX = dot.X + 8, toY = dot.Y + 8;
            Pixel(fromX, fromY, 0x3a, 1f / Down);
            int steps = Math.Max(Math.Abs(toX - fromX), Math.Abs(toY - fromY));
            for (int step = 0; step <= steps; step++)
                // Each step is one pixel of the screen the HUD is drawn on, which is coarser than the PS2's.
                Pixel(fromX + (toX - fromX) * step / (float)Math.Max(1, steps), fromY + (toY - fromY) * step / (float)Math.Max(1, steps), 1f / Across, 1f / Down);
            Number(target.Hp, 4, true, 376 + 0x48, mapTop - 0x12);
            Put($"battle_map_kind_{target.Kind}", 376 + 0x70, mapTop - 0x12, 16, 16);
        }
        // The target cursor (objDispCurSubEn): 36 by 50 with its point 18 right of its corner and 50 below it, on the
        // target's first null point raised by its size (curMove2Pos: 1 for a unit smaller than 3, none for 3, 2.5 for a
        // larger one); its six frames turn a frame every four. The longplay's stands over the Drone's back.
        MarkedUnit = target != null && mapOpen && !entering && !_placing && UnitIndex(target) is >= 0 and var marked ? marked : null;
        // While the battle menu is open the enemy cursor's object draws none of its parts (manInput marks the member's
        // object with 0x4 as the menu opens): the longplay's menu at 2341.5 s shows no target name.
        if (target != null && mapOpen && !entering && !_menuOpen && _list == 0 && !_placing && UnitIndex(target) is >= 0 and var aimed
            && targetScreen?.Invoke(aimed, UnitSize(UnitNumber(target)) switch { < 3 => 1f, 3 => 0f, _ => 2.5f }) is { } aim)
            Put($"battle_cursor_{_statusFrame / 4 % 6}", aim.X - 18, aim.Y - 50, 36, 50);
        // MOVE's place cursor (curPosProc) is the target cursor standing over the free place, a metre up as over a small
        // unit; the longplay's stands over the place beside KOS-MOS while Shion chooses (2344.5 s).
        if (MarkedPlace is { } placed && mapOpen && !entering && placeScreen?.Invoke(placed with { Y = 1f }) is { } placeAt)
            Put($"battle_cursor_{_statusFrame / 4 % 6}", placeAt.X - 18, placeAt.Y - 50, 36, 50);
        // Two items at once take the whole side (a target group's 0x10): the cursor stands over each of its units.
        if (_aimAll && mapOpen && !entering && active != null)
            foreach (var unit in Aimable(active, _aimType))
                if (unit != target && UnitIndex(unit) is >= 0 and var each
                    && targetScreen?.Invoke(each, UnitSize(UnitNumber(unit)) switch { < 3 => 1f, 3 => 0f, _ => 2.5f }) is { } spot)
                    Put($"battle_cursor_{_statusFrame / 4 % 6}", spot.X - 18, spot.Y - 50, 36, 50);
        // The acting member's marker (menuActCurPut, from objDispEnCur while an enemy is aimed at): 16 by 16, centred on
        // the member's first null point raised 1.3, its eight frames turning a frame every two. The longplay's stands
        // over Shion's head while her commands are up (884.5 s), and the battle's message window is drawn over it while
        // it shows its text, so the marker is dimmed under the box (the longplay's 900 s frame has it at (87, 90, 104)
        // where the box alone reads (62, 81, 112)).
        int acting = active != null ? UnitIndex(active) : -1;
        ActingMarkerShown = target != null && mapOpen && !entering && !_menuOpen && _list == 0 && acting >= 0;
        if (ActingMarkerShown && targetScreen?.Invoke(acting, 1.3f) is { } over)
            Put($"battle_turn_{_statusFrame / 2 % 8}", over.X - 8, over.Y - 8, 16, 16);
        // The chosen target's name (monsNameDisp, from objDispEnCur): a green bar 161 by 24 at 8, 92, the name centred
        // on 16 letters from 2 across and 3 down.
        if (target != null && mapOpen && !entering && !_menuOpen && _list == 0 && !_placing)
        {
            Put("battle_bar", 8, 92, 161, 24, new System.Numerics.Vector4(0f, 0f, 0f, BarShade), "mix");
            Put("battle_bar", 8, 92, 161, 24, BarTints[2], "add");
            float letter = 8 + 2 + (16 - target.Name.Length) * 5;
            foreach (char character in target.Name)
            {
                if (_glyphs.Contains(character)) Put($"battle_glyph_{(int)character}", letter, 92 + 3, 10, 18);
                letter += 10;
            }
        }
        // While its command is chosen, the member's shown status is named (menuStatNamePut) in a battle window
        // (eBattleWinOpen2) at 8, 104, 176 across and a line high, its text centred.
        _statusNamed = null;
        if (active != null && choosing && mapOpen && !entering && _statusShown.TryGetValue(active, out var named) && StatusIcon(named.Group, named.Mask) is { } status)
        {
            _statusNamed = new FieldWindow { X = 8, Y = 104, Width = 176, Height = 30 };
            _statusNamed.Print(new[] { status.Name });
        }
        if (active != null && mapOpen && !entering && _menuOpen) Menu(active, Put);
        // While a list or the target cursor is up the command list is not drawn (manInput's states 5 to 10).
        else if (_list != 0 || _aimFor != 0 || _placing) { }
        else if (active != null && mapOpen && !entering) Commands(active, Array.Empty<int>(), Put);
        // The list offers the steps after the keys pressed so far, as they are pressed, until none can follow: the
        // longplay's turns to Lightning Blast as the square goes in (941.9 s), while Knuckle still plays, and goes as
        // the circle does (942.6 s), while Power Kick does.
        else if (_comboMember is { Alive: true } combo && ComboGoesOn(combo)) Commands(combo, _comboKeys, Put);
        if (_bannerX is { } bannerX)
        {
            Put("battle_crit_plate", bannerX, BannerY, 132, 24);
            if (_bannerKind == 0) Put("battle_crit_hi", bannerX + 18, BannerY + 4, 97, 16);
            else
            {
                Put("battle_points", bannerX + 18, BannerY + 4, 65, 16);
                Put($"battle_points_{_bannerKind}", bannerX + 83, BannerY + 4, 24, 16);
            }
        }
        // The damage figures (objDmgNumDraw): the digits centred 15 apart on the struck unit's bone 15, bouncing; a
        // critical one's label 18 to the left and 14 above, sliding in over its last 8 ticks.
        // objDmgNumDraw: a miss shows its label (dmgMsgPut 2) where the digits would bounce; otherwise the digits, and over
        // them CRIT for a critical strike (label 0) or else DEF (label 3) for a guarded one (the high byte's 0x1 and 0x2).
        // dmgMsgPut draws a label 18 left of and 14 above its point; dmgNumPut the digits from half their width left. The
        // figure's count (+0x70) runs from 30 down; the label over the digits stands still at its point (no bounce) and
        // slides in from the left, count − 8 short of it until the count is 8.
        foreach (var (unit, value, critical, hit, ticks) in _figures)
        {
            if (unitScreen?.Invoke(unit) is not { } point) continue;
            float top = point.Y + FigureBounce[30 - ticks];
            if (hit == StrikeHit.Missed) { Put("battle_damage_miss", point.X - 18, top - 14, 43, 14); continue; }
            string digits = Math.Clamp(value, 0, 9999).ToString(System.Globalization.CultureInfo.InvariantCulture);
            float left = point.X - digits.Length * 15 / 2;
            for (int place = 0; place < digits.Length; place++) Put($"battle_damage_{digits[place] - '0'}", left + 15 * place, top, 15, 22);
            float slide = Math.Max(0, ticks - 8);
            if (critical) Put("battle_damage_crit", point.X - 18 - slide, point.Y - 14, 43, 14);
            else if (hit == StrikeHit.Guarded) Put("battle_damage_guard", point.X - 18 - slide, point.Y - 14, 31, 14);
        }
        if (_statusNamed != null) MessageWindow(_statusNamed, 1 << 20, true);
        if (Message is { Open: true } message) MessageWindow(message, _messageTyped, false);
        if (_list != 0) ListWindows();
        ShowStatus(field);
    }

    /// <summary>Hands the field the quads drawn this frame, and the pictures it has not been given yet.</summary>
    private void ShowStatus(IPortableFieldPresentation field)
    {
        Dictionary<string, RasterImage>? fresh = null;
        foreach (var quad in _statusQuads)
            if (quad.TextureName.Length > 0 && !_statusGiven.Contains(quad.TextureName) && _statusImages.TryGetValue(quad.TextureName, out var image))
                (fresh ??= new Dictionary<string, RasterImage>(StringComparer.Ordinal))[quad.TextureName] = image;
        field.ShowScreenQuads("battle_status", _statusQuads, fresh, System.Numerics.Vector2.Zero);
        if (fresh != null) _statusGiven.UnionWith(fresh.Keys);
    }

    /// <summary>
    /// The frames the battle's scene takes to go to black and the frames it stays black before the result screen comes
    /// up, as the longplay's do (971.85 to 972.9 s, to 973.73 s).
    /// </summary>
    private const int ResultFadeOut = 63, ResultBlack = 51;
    private const int ResultShown = ResultFadeOut + ResultBlack;

    /// <summary>
    /// The result screen's timing from its first frame: its windows slide in from where they start (tskSeisanStatus:
    /// the members' from 672 to the right, the party's from 64 above), and the figures count from 50 frames
    /// in, as the longplay's (973.73 s; the count 974.575 s).
    /// </summary>
    private const int SecondPageSlideFrom = 0x340 - 0x70, ResultSlideFrom = 672, ResultPartyFrom = -64, ResultCount = 50, ResultSettled = 26;

    /// <summary>
    /// Draws the battle's result screen (tskSeisanStatus) in the 512-by-448 frame. The party's window stands 480 by 28
    /// at 16, 33 under its title, with the clear time and the purse and what the battle added to it; each member's
    /// window is 480 by 99 at 16, 88 + 116·n (its WindowDXSet: width 0x1e0, height 0x63), the portrait at its left,
    /// the name and level along its top, HP, EP, the experience still wanted and the experience on the left and the
    /// T, E and S points on the right. The figures count from what the member had to what it has (SeisanNumberCount).
    /// The second page lists the items won. Places within the windows are measured from the longplay.
    /// </summary>
    private void ResultScreen()
    {
        var screen = new RetailMenuScreen(_statusQuads, _statusImages, _catalog?.SystemFont);
        var white = System.Numerics.Vector4.One;
        // The battle's scene first goes to black (SeisanFadeMain), then the screen comes up out of it.
        if (_resultFrames < ResultShown)
        {
            screen.Quad("", 0, 0, 512, 448, new System.Numerics.Vector4(0f, 0f, 0f, Math.Min(1f, _resultFrames / (float)ResultFadeOut)));
            return;
        }

        // Behind the windows: SeisanInit's copy of the battle's last frame, already black, fading on to black
        // (endBackTexDraw), and the menus' background (RetailMenuBackdrop), drawn in Present.
        int shown = _resultFrames - ResultShown;
        screen.Offset = new System.Numerics.Vector2(0f, RetailMenuScreen.Slid(ResultPartyFrom, shown / 2));
        var title = RetailMenuScreen.TitleColour;
        // The party's window: the clear time and the purse.
        screen.Quad("", 64, 16, 432, 17, title);
        screen.Letters("Party", 24, 18);
        screen.Fill(false, 16, 33, 480, 28);
        screen.Edge(16, 33, 480, 28);
        float at = screen.Letters("Clear Time", 18, 39) + 6;
        int seconds = _clearFrames / 60;
        at = screen.Figures($"{RetailMenuScreen.Pad(seconds / 3600, 2)}:{RetailMenuScreen.Pad(seconds / 60 % 60, 2)}:{RetailMenuScreen.Pad(seconds % 60, 2)}", at, 41, spacing: 1) + 6;
        at = screen.Letters("Money", at, 39) + 6;
        // SeisanCountMain steps each figure toward its total once a 30 Hz frame: experience by 2, the rest by 1.
        int counted = shown < ResultCount ? 0 : (shown - ResultCount) / 2 + 1;
        int purse = _state?.Gold ?? 0;
        at = screen.Figures(RetailMenuScreen.Pad(purse, 9), at, 41, spacing: 1) + 4;
        screen.Figures($"(+{RetailMenuScreen.Pad(RewardMoney, 9)})", at, 41, spacing: 1);
        screen.Offset = System.Numerics.Vector2.Zero;
        // The second page's windows slide in from 0x340 to rest at 0x70 (tskSeisanItem's MoveSlide, a third of the way
        // each 30 Hz frame); the longplay's are 92, 25 and 6 short of rest a tenth of a second apart (2116.2 s).
        var secondPage = new System.Numerics.Vector2(RetailMenuScreen.Slid(SecondPageSlideFrom, (_resultFrames - _secondPageFrom) / 2), 0f);
        // Its windows are WindowDX's (tskSeisanItem: WindowDXSet), drawn as the retail builds them.
        if (_resultPage == 1)
        {
            screen.Offset = new System.Numerics.Vector2(RetailMenuScreen.Slid(ResultSlideFrom, shown / 2), 0f);
            for (int index = 0; index < _resultRows.Count && index < 3; index++)
            {
                var row = _resultRows[index];
                float y = 88 + 116 * index;
                int Shown(int total, int by = 1) => Math.Min(total, counted * by);
                screen.Quad("", 64, y - 16, 432, 16, title);
                screen.Letters("Combatant", 24, y - 15);
                screen.Fill(false, 16, y, 480, 99);
                screen.Fill(true, 17, y + 2, 15, 22); screen.Fill(true, 17, y + 26, 15, 32); screen.Fill(true, 17, y + 60, 15, 37);
                screen.Fill(true, 96, y + 2, 399, 22);
                screen.Fill(true, 96, y + 60, 222, 37);
                screen.Edge(16, y, 480, 99);
                screen.Quad("", 318, y + 25, 1, 72, new System.Numerics.Vector4(0.62f, 0.62f, 0.64f, 1f));
                int face = RetailMenuScreen.Face(row.Character);
                if (face >= 0) screen.Quad($"result_face_{face}", 32, y + 2, 64, 93, white);
                screen.Text(GameState.CharacterName(row.Character), 97, y + 1);
                screen.Letters("Lv", 203, y + 5);
                screen.Figures(RetailMenuScreen.Pad(row.Level, 2), 228, y + 5, large: true);
                // The figures sit 2 below their labels; what the battle added stands in brackets from x 237.
                screen.Letters("Hp", 112, y + 31);
                screen.Figures($"{RetailMenuScreen.Pad(row.Hp, 4)}/{RetailMenuScreen.Pad(row.MaxHp, 4)}", 138, y + 33);
                screen.Figures("(-----)", 237, y + 33);
                screen.Letters("Ep", 112, y + 45);
                screen.Figures($"{RetailMenuScreen.Pad(row.Ep, 2)}/{RetailMenuScreen.Pad(row.MaxEp, 2)}", 157, y + 47);
                screen.Figures("(---)", 237, y + 47);
                screen.Letters("Nextlv", 103, y + 62);
                int gained = Shown(row.Gain.Experience, 2);
                screen.Figures(RetailMenuScreen.Pad(row.Next + row.Gain.Experience - gained, 6), 162, y + 64);
                screen.Figures($"({(gained > 0 ? '-' : '+')}{RetailMenuScreen.Pad(gained, 5)})", 237, y + 64);
                screen.Letters("Exp", 128, y + 77);
                screen.Figures(RetailMenuScreen.Pad(row.Experience - row.Gain.Experience + gained, 7), 162, y + 79);
                screen.Figures($"(+{RetailMenuScreen.Pad(gained, 5)})", 237, y + 79);
                foreach (var (label, total, gain, line) in new[] { ("T.Pts", row.Tech, row.Gain.Tech, 0), ("E.Pts", row.Ether, row.Gain.Ether, 1), ("S.Pts", row.Skill, row.Gain.Skill, 2) })
                {
                    screen.Letters(label, 322, y + 28 + 17 * line);
                    string added = Shown(gain) > 0 ? $"(+{RetailMenuScreen.Pad(Shown(gain), 4)})" : "(-----)";
                    screen.Figures(RetailMenuScreen.Pad(total - gain + Shown(gain), 4), 368, y + 31 + 17 * line);
                    screen.Figures(added, 418, y + 31 + 17 * line);
                }
            }
        }
        else if (_spoils.Count == 0)
        {
            screen.Offset = secondPage;
            screen.PrintWindow(112, 128, 288, 28);
            screen.Text("No items.", 228, 131, edged: true);
        }
        else
        {
            screen.Offset = secondPage;
            // tskSeisanItem: a window naming what was won, its words 64 in, and under it one 24 high a row (and 6) at
            // 160, each row its number, the item's name 44 in and a times sign and how many 221 in. The longplay's Drone
            // G2 leaves an Ether Pack so (2116.5 s), its windows slid to rest 112 across (MoveSlide's 0x70).
            screen.PrintWindow(112, 128, 288, 28);
            screen.Text("Item acquired!", 176, 129, edged: true);
            var listed = _spoils.Distinct().Select(spoil => (spoil, _spoils.Count(other => other == spoil))).ToList();
            float high = 24 * listed.Count + 6;
            screen.PrintWindow(112, 160, 288, high);
            for (int row = 0; row < listed.Count; row++)
            {
                var ((kind, item), count) = listed[row];
                screen.Text($"{row + 1}", 117, 161 + 24 * row, edged: true);
                screen.Text(_catalog?.ItemName(kind, item) ?? "", 156, 161 + 24 * row, edged: true);
                screen.Text($"\u00d7{count}", 333, 161 + 24 * row, edged: true);
            }
        }
        screen.Offset = System.Numerics.Vector2.Zero;
        screen.Quad("result_circle", 386, 422, 16, 17, white);
        screen.Text(_resultPage == 1 ? ": Next" : ": End", 406, 420);
    }

    /// <summary>The unit the target cursor stands on, whose floor the cursor's marker turns on (curPutSub), or null.</summary>
    public int? MarkedUnit { get; private set; }

    /// <summary>Whether the battle shows the acting member's marker over the member's head (menuActCurPut).</summary>
    public bool ActingMarkerShown { get; private set; }

    /// <summary>
    /// The share of the battle window's colour over the scene under it, mixed in the values shown. The longplay's battle
    /// windows read (44, 64, 95) over the simulation room's wall (900 s) and (10, 28, 54) over the hangar's dark wall
    /// (1680 s): both hold for this share and the two colours below, and for no other.
    /// </summary>
    public const float WindowShare = 0.65f;

    /// <summary>The battle window's own fill, in the PS2's 0-255 scale.</summary>
    private static readonly System.Numerics.Vector4 WindowFill = new(6 / 255f, 33 / 255f, 72 / 255f, WindowShare);

    /// <summary>The battle window's lighter lines, in the PS2's 0-255 scale.</summary>
    private static readonly System.Numerics.Vector4 WindowLines = new(28 / 255f, 55 / 255f, 93 / 255f, WindowShare);

    /// <summary>The battle window's colours, the fill and the lines, as the PS2 mixes them over the scene under them.</summary>
    public static (System.Numerics.Vector4 Fill, System.Numerics.Vector4 Lines) WindowColours => (WindowFill, WindowLines);

    /// <summary>
    /// Draws the battle's message window: the window where MSGPOS put it, and its text through eMessage in the game's
    /// own font, at the font's widths from 8 across and 1 down of the window's corner (where the longplay's letters
    /// stand), a line every 24. The window is
    /// the WindowDX box, whose lines take turns on the 224-line screen, dark and light, as the longplay's tutorial
    /// window shows them, mixed with the scene under them as the PS2 mixes (see <see cref="WindowShare"/>).
    /// </summary>
    private void MessageWindow(FieldWindow window, int typedTo, bool centred)
    {
        if (_catalog == null || !_statusImages.TryGetValue(FontPicture, out var atlas)) return;
        const float Across = 320f / 512f, Down = 224f / 448f;
        void Quad(string picture, float x, float y, float width, float height, System.Numerics.Vector4 tint, System.Numerics.Vector4? uv = null, string blend = "mix") =>
            _statusQuads.Add(new PortableScreenQuad(picture, new System.Numerics.Vector2(x * Across, y * Down), new System.Numerics.Vector2(width * Across, height * Down), UvRect: uv, Tint: tint, Blend: blend));
        // The PS2 mixes the window with what lies under it in the values it shows, a third of the scene showing through:
        // the longplay's window is as much lighter over the floor than over the wall (900 s).
        Quad("", window.X, window.Y, window.Width, window.Height, WindowFill, blend: "display");
        // A line of the screen is two of the frame's, so the light lines start on an even one.
        for (float line = MathF.Ceiling(window.Y / 2f) * 2f + 2f; line + 2 <= window.Y + window.Height; line += 4)
            Quad("", window.X, line, window.Width, 2, WindowLines, blend: "display");
        var font = _catalog.SystemFont;
        var lines = MessageLayout.Layout(window.Lettering.Trim('\r', '\n'), font, (int)window.Width - 6, Math.Max(1, ((int)window.Height - 6) / font.CellHeight));
        var edge = new System.Numerics.Vector4(0x18 / 255f, 0x18 / 255f, 0x18 / 255f, 1f);
        // The text is laid out whole, so its lines break where the retail's do, and typed out from the start.
        int typed = typedTo / 2;
        // eBattleWinOpen2 centres a window's text when its width's top bit is set: it starts half the width less 6 in,
        // less half its longest line at 9 a letter.
        float indent = centred ? ((int)window.Width - 6) / 2 - lines.Max(line => line.Text.Length) * 9 / 2 : 0;
        foreach (bool face in new[] { false, true })
            for (int row = 0, letter = 0; row < lines.Count; row++, letter++)
            {
                int glyph = 0, shown = 0;
                foreach (char character in lines[row].Text)
                {
                    if (letter++ >= typed) break;
                    if (character != ' ') shown++;
                }
                foreach (var placed in lines[row].Glyphs)
                {
                    if (glyph++ >= shown) break;
                    var (sx, sy, sw, sh) = font.GlyphRect(placed.Glyph);
                    var uv = new System.Numerics.Vector4(sx / (float)atlas.Width, sy / (float)atlas.Height, sw / (float)atlas.Width, sh / (float)atlas.Height);
                    float x = window.X + 8 + indent + placed.X, y = window.Y + 1 + row * font.CellHeight;
                    if (face) Quad(FontPicture, x, y, sw, sh, new System.Numerics.Vector4(placed.Colour.Red / 255f, placed.Colour.Green / 255f, placed.Colour.Blue / 255f, 1f), uv);
                    else foreach (var (dx, dy) in new[] { (1, 0), (0, 1), (1, 1) }) Quad(FontPicture, x + dx, y + dy, sw, sh, edge, uv);
                }
            }
    }

    /// <summary>The game's text font, as the installer saves it.</summary>
    private const string FontPicture = "system_font";

    /// <summary>
    /// The colours menuGuideFrameDisp tints its bar with (0xa468f0: 0x18, 0x18, 0x50 for a technique, 0x50, 0x18, 0x40
    /// for a special one and 0x18, 0x50, 0x18 for the menu, in 128ths), over the ground it darkens to a quarter. The GS
    /// darkens and adds in the screen's own values, the canvas in linear light, so the ground is darkened by
    /// <see cref="BarShade"/> and the tints are the ones that land on the longplay's bars over the floor (925.7 s).
    /// </summary>
    private const float BarShade = 0.95f;
    private static readonly System.Numerics.Vector4[] BarTints =
    {
        new(0.588f, 0.326f, 0.813f, 1f),
        new(0.909f, 0.045f, 0.631f, 1f),
        new(0.741f, 1f, 0.619f, 1f),
    };

    /// <summary>
    /// The battle menu (menuOpenBat), which the cross opens in place of the command list while a member chooses: its
    /// rows (the table at 0xa3f038), each a label of the menu sheet and what choosing it does (menuResultBat): ETHER 1,
    /// ITEM 2, MOVE 5, A.G.W.S. 4 and GUARD 3.
    /// </summary>
    private static readonly (int Label, int Result)[] MenuRows = { (0, 1), (1, 2), (2, 5), (3, 4), (5, 3) };

    /// <summary>
    /// An A.G.W.S. unit's rows (the table at 0xa3f088, for a unit whose record holds 0x40): label 6 for its double
    /// action (6), ITEM, MOVE, A.G.W.S. with the arrow down (label 4, leaving it) and GUARD.
    /// </summary>
    private static readonly (int Label, int Result)[] AgwsMenuRows = { (6, 6), (1, 2), (2, 5), (4, 4), (5, 3) };

    /// <summary>The rows the acting unit's menu shows.</summary>
    private static (int Label, int Result)[] RowsOf(BattleCombatant? member) => ((member?.Record?.Flags ?? 0) & 0x40) != 0 ? AgwsMenuRows : MenuRows;

    private bool _menuOpen;
    private int _menuRow, _menuStep, _menuUnfold;

    /// <summary>The 30 Hz steps over which the menu's rows fan out from the first (calcSplineInit's 4).</summary>
    private const int MenuUnfoldSteps = 4;

    /// <summary>Whether the battle menu is open.</summary>
    public bool MenuOpen => _menuOpen;

    /// <summary>
    /// Opens the battle menu for the member choosing (manInput's state 2: menuOpenBat, with the system's sound 7), its
    /// cursor on the first row, and turns the camera to the member (camEventExec, event 0x12): the longplay's menu at
    /// 2341.5 s shows Shion close.
    /// </summary>
    public void OpenMenu()
    {
        if (!_active || Busy || ActivePartyMember() is not { } member) return;
        EndCombo();
        int initialRow = _state?.CursorMemory == true && _lastMenuRow.TryGetValue(member.CharacterId, out int savedRow) ? savedRow : 0;
        (_menuOpen, _menuRow, _menuStep, _menuUnfold) = (true, initialRow, 0, 0);
        _sounds.Add(7);
        CameraEvent(0x12, member);
    }

    /// <summary>Closes the battle menu (menuCloseBat, the system's sound 8).</summary>
    private void CloseMenu()
    {
        if (ActivePartyMember() is { } acting) _lastMenuRow[acting.CharacterId] = _menuRow;
        _menuOpen = false;
        _sounds.Add(8);
    }

    /// <summary>
    /// Moves the menu's cursor a row down or up, round from the last to the first and back (menuBatObjFree: the pad's
    /// down and up), with the system's sound 3; the row's frame grows again.
    /// </summary>
    public void MenuMove(int rows)
    {
        if (!_menuOpen) return;
        _menuRow = ((_menuRow + rows) % MenuRows.Length + MenuRows.Length) % MenuRows.Length;
        _menuStep = 0;
        _sounds.Add(3);
    }

    /// <summary>
    /// The cross backs out of the menu to the command list (menuBatObjFree's sound 2, then menuCloseBat), and the turn's
    /// camera comes back (camEventTurnStartSet: event 6, the member and its target).
    /// </summary>
    public void MenuBack()
    {
        if (!_menuOpen) return;
        _sounds.Add(SoundCross);
        CloseMenu();
        if (ActivePartyMember() is { } member) CameraEvent(6, member, 0, CurrentTarget());
    }

    /// <summary>
    /// The circle chooses the cursor's row: one the member may not take is refused with the system's sound 5; otherwise
    /// it is taken with sound 1, the menu closes and the row's command goes on (manInput's table at 0xa43e00): ETHER opens
    /// the ethers, ITEM the items, GUARD guards (command 0x16).
    /// </summary>
    public void MenuTake()
    {
        if (!_menuOpen || ActivePartyMember() is not { } member) return;
        int result = RowsOf(member)[_menuRow].Result;
        if (!MenuRowOpen(member, result)) { _sounds.Add(SoundRefused); return; }
        _sounds.Add(SoundTaken);
        CloseMenu();
        // manInput gives each choice its camera (camEventExec): 0xd the ethers, 0xe the items, 0xf a guard, 0x10 the
        // A.G.W.S., 0x11 a move.
        CameraEvent(result switch { 1 => 0xd, 2 => 0xe, 3 => 0xf, 4 => 0x10, 6 => 0x16, _ => 0x11 }, member);
        switch (result)
        {
            case 1: OpenList(1, member); break;
            case 2: OpenList(2, member); break;
            case 3: ExecuteAction(BattleActionKind.Guard); break;
            case 4: OpenPlaces(member, agws: true); break;
            case 5: OpenPlaces(member); break;
            case 6:
                // W-ACT aims at an enemy (manInput's state 0xf, curEnProc), the camera following it (event 0x15).
                (_aimFor, _aimId, _aimType) = (3, 0, 0x80);
                var choices = Aimable(member, _aimType);
                _aimed = CurrentTarget() is { } current && choices.Contains(current) ? current : choices.FirstOrDefault();
                break;
        }
    }

    /// <summary>An entry of the Ether or Items List (menuOpenEth, menuOpenItm): its name, its help's lines, whether the member may not take it, its EP cost or how many are held, and the ether or item.</summary>
    private readonly record struct ListEntry(string Name, string[] Help, bool Disabled, int Value, int Id);

    /// <summary>The list open: 0 none, 1 the ethers (manInput's states 5 and 6), 2 the items (8 and 9).</summary>
    private int _list;
    private readonly List<ListEntry> _listEntries = new();
    private int _listCursor, _listTop;

    /// <summary>What the target cursor is choosing a unit for (manInput's states 7 and 10): 1 an ether, 2 an item, else 0.</summary>
    private int _aimFor;
    private int _aimId, _aimType;

    /// <summary>Whether the target cursor takes the whole side for two items at once (manInput's state 11).</summary>
    private bool _aimAll;

    /// <summary>
    /// The AP a menu command spends (keyCmdApGet, the table at 0xa43ee0 for commands 0x14 to 0x19): an ether 4, an item 3,
    /// a guard 2, an A.G.W.S. 4, a move 2, two items at once 6.
    /// </summary>
    private const int EtherAp = 4, ItemAp = 3, GuardAp = 2, MoveAp = 2, DoubleItemAp = 6;

    /// <summary>
    /// The places a party member may move to (curPosProcInit with 6): the party's places 1 to 6 (0xa3d7e0), each only if
    /// it neighbours the member's own (calcMoveChk's table at 0xa3d86c, which an enemy or an A.G.W.S. skips) and no unit
    /// stands there.
    /// </summary>
    private List<int> MoveChoices(BattleCombatant member)
    {
        var choices = new List<int>();
        bool free = _enemies.Contains(member) || ((member.Record?.Flags ?? 0) & 0x40) != 0;
        int from = Math.Abs(member.Place);
        // An A.G.W.S. unit moves among the back places 7 to 9 (0xa3d800) instead.
        bool agws = ((member.Record?.Flags ?? 0) & 0x40) != 0;
        for (int place = agws ? 7 : 1; place <= (agws ? 9 : 6); place++)
        {
            if (!free && (from >= PlaceNeighbours.Length || !PlaceNeighbours[from].Contains(place))) continue;
            if (_party.Concat(_enemies).Any(unit => Math.Abs(unit.Place) == place)) continue;
            if (_places != null && place < _places.Length) choices.Add(place);
        }
        return choices;
    }

    /// <summary>
    /// The places an A.G.W.S. may be called to or left at (curPosProcInit with 5): a pilot's A.G.W.S. comes down at one
    /// of the back places 7 to 9 (0xa3d800), and a member leaving one stands at any of the party's places 1 to 6
    /// (0xa3d7e0); neither needs a neighbour, only a place no unit stands at.
    /// </summary>
    private List<int> AgwsChoices(BattleCombatant member) =>
        (member.Pilot != null ? Enumerable.Range(1, 6) : Enumerable.Range(7, 3))
            .Where(place => _places != null && place < _places.Length && !_party.Concat(_enemies).Any(unit => Math.Abs(unit.Place) == place)).ToList();

    /// <summary>The A.G.W.S. command's AP (keyCmdApGet's 0x17).</summary>
    private const int AgwsAp = 4;

    /// <summary>
    /// The units the battle has changed (unitCmdUnitChange): each one's number among the party and the enemies, the
    /// unit number now drawn there and where it stands in the battle's space.
    /// </summary>
    private readonly List<(int Unit, int Number, Vector3 At)> _changes = new();

    /// <summary>The units changed since the last call, for the field to draw them anew.</summary>
    public IReadOnlyList<(int Unit, int Number, Vector3 At)> TakeChanges()
    {
        var taken = _changes.ToArray();
        _changes.Clear();
        return taken;
    }

    /// <summary>
    /// The A.G.W.S. command (0x17, unitCmdAgws): the member calls its A.G.W.S. to the chosen place, or leaves the one it
    /// is in for it. The member's decoration (decoEffCall 0x66, effect 0xa40, with the system's sound 0x1f; leaving, 0x67,
    /// effect 0xa41 and sound 0x20) plays, then the unit is changed for the other (commands 0x2b and 0x2d): it takes the
    /// same slot of the party, the A.G.W.S.'s record, HP and motions with the pilot's EP and AP (the new unit's 0x50 and
    /// 0x48 keep the pilot's).
    /// </summary>
    private void ChangeAgws(BattleCombatant actor, int place)
    {
        int slot = _party.IndexOf(actor);
        if (slot < 0 || _places == null || place <= 0 || place >= _places.Length) return;
        SpendAp(actor, AgwsAp);
        BattleCombatant next;
        if (actor.Pilot is { } pilot)
        {
            if (_state != null && actor.CharacterId >= 17)
                _state.Agws(actor.CharacterId).DamageHp = Math.Max(0, actor.MaxHp - actor.Hp);
            pilot.Ep = actor.Ep;
            pilot.Ap = actor.Ap;
            next = pilot;
        }
        else
        {
            int liveAgws = _state?.Vitals(actor.CharacterId).AgwsId ?? 0;
            int number = liveAgws > 0 ? liveAgws : (_state?.Units?.Agws(actor.CharacterId) ?? 0);
            if (_state?.Units is not { } units || units.Numbered(number) is not { } table) return;
            // The A.G.W.S. is made from its own record and its pilot (dataUnitInitSet's copy, number 0x11 and on):
            // the pilot's ether attack and defence, dexterity, evasion and EP (calcTotalParaMenuSub), then its frame's
            // HP, vitality, ether defence and agility and its engine's strength on top (LiveAgwsParts), minus W.AGL weight.
            var loadout = _state.Agws(number);
            var parts = _state.LiveAgwsParts(number);
            int wagl = 0;
            for (int s = 0; s < loadout.Weapons.Length; s++) wagl += units.WeaponWeight(loadout.Weapons[s]);
            int accStr = 0, accVit = 0, accEdef = 0;
            for (int a = 0; a < loadout.Accessories.Length; a++)
                if (loadout.Accessories[a] > 0 && units.Accessory(loadout.Accessories[a]) is { } acc)
                { accStr += acc.Str; accVit += acc.Vit; accEdef += acc.Edef; }
            var pilotRecord = actor.Record ?? table;
            int maxFhp = table.Hp + parts.Hp;
            int curFhp = Math.Clamp(maxFhp - loadout.DamageHp, 1, maxFhp);
            var record = table with
            {
                Hp = maxFhp, Ep = actor.MaxEp, Strength = table.Strength + parts.Strength + accStr, Vitality = table.Vitality + parts.Vitality + accVit,
                EtherAttack = pilotRecord.EtherAttack, EtherDefense = pilotRecord.EtherDefense + parts.EtherDefence + accEdef, Agility = Math.Max(1, table.Agility + parts.Agility - wagl),
            };
            var raw = new byte[RetailUnitTable.RecordSize];
            for (int field = 0; field < raw.Length; field++) raw[field] = (byte)units.Field(number, field, 1);
            BitConverter.TryWriteBytes(raw.AsSpan(0x00), (short)record.Hp);
            BitConverter.TryWriteBytes(raw.AsSpan(0x02), (short)record.Ep);
            BitConverter.TryWriteBytes(raw.AsSpan(0x04), (short)record.Strength);
            BitConverter.TryWriteBytes(raw.AsSpan(0x06), (short)record.Vitality);
            BitConverter.TryWriteBytes(raw.AsSpan(0x08), (short)record.EtherAttack);
            BitConverter.TryWriteBytes(raw.AsSpan(0x0a), (short)record.EtherDefense);
            raw[0x0c] = (byte)UnitParameter(slot, 6);
            raw[0x0d] = (byte)UnitParameter(slot, 7);
            raw[0x0e] = (byte)record.Agility;
            next = new BattleCombatant(actor.Name, record.Hp, actor.MaxEp, record.Strength, record.Vitality, number, curFhp, actor.Ep)
            {
                Pilot = actor, Record = record, UnitRecord = raw, Agility = record.Agility, Ap = actor.Ap,
                BoostGauge = actor.BoostGauge, BoostPoints = actor.BoostPoints,
                // Its own equipment (its default equipment, entry unit − 1): calcPhyDefGet and calcMagDefGet add its
                // weapons' and parts' defences as they do a member's.
                Equipment = units.Equipment(number),
            };
        }
        next.Place = -place;
        // The new unit is made afresh (unitCreate, unitParaInit): its weapons hold their first rounds again.
        Arm(next);
        var (x, z) = _places[place];
        var at = new Vector3(-x, 0f, z);
        bool boarding = actor.Pilot == null;
        _sounds.Add(boarding ? 0x1f : 0x20);
        StartEffect(boarding ? 0xa40 : 0xa41, slot, slot);
        // The leaving unit fades out (unitCmdUnitChange's unitTelOut) before it is changed.
        _shows.Enqueue((0, actor, 0, null, AgwsChangeFrames, () => _shown.Add((slot, false, true))));
        _shows.Enqueue((0, actor, 0, null, AgwsArriveFrames, () =>
        {
            _party[slot] = next;
            // The new unit takes the leaving one's place in the turns (unitTblChg) and its wait (its 0x48).
            (next.Wait, next.Stocked, next.Delay, next.Member) = (actor.Wait, actor.Stocked, actor.Delay, actor.Member);
            for (int at = 0; at < _stock.Count; at++) if (ReferenceEquals(_stock[at], actor)) _stock[at] = next;
            if (ReferenceEquals(_turnShown, actor)) _turnShown = next;
            _standing.Remove(actor);
            _recovering.Remove(actor);
            _statusShown.Remove(actor);
            // The status panel's figures roll on from the leaving unit's toward the new one's.
            if (_panelShown.Remove(actor, out var shown)) _panelShown[next] = shown;
            _changes.Add((slot, next.CharacterId, at));
            // The arriving unit fades in (unitCmdAgws2's unitTelIn).
            _shown.Add((slot, true, true));
            Play(next, StandMotion(next), loop: true);
            // unitCmdAgws2: the arriving unit's own decoration, 0xa41 for an A.G.W.S. and 0xa40 for its pilot.
            StartEffect(boarding ? 0xa41 : 0xa40, slot, slot);
        }));
        _log = boarding ? $"{actor.Name} calls the A.G.W.S." : $"{actor.Name} leaves the A.G.W.S.";
    }

    /// <summary>The frames the leaving unit fades out over before it is changed (unitTelOut); the longplay's Shion is gone half a second after the choice (2346.5 s).</summary>
    private const int AgwsChangeFrames = 30;

    /// <summary>The frames the arriving unit takes to stand in its decoration (unitCmdAgws2's unitTelIn).</summary>
    private const int AgwsArriveFrames = 60;

    /// <summary>Each of the party's places' neighbours, the places a member there may move to (calcMoveChk's table at 0xa3d86c).</summary>
    private static readonly int[][] PlaceNeighbours =
    {
        Array.Empty<int>(), new[] { 2, 4, 5 }, new[] { 1, 3, 4, 5, 6 }, new[] { 2, 5, 6 }, new[] { 1, 2, 5 }, new[] { 1, 2, 3, 4, 6 }, new[] { 2, 3, 5 },
    };

    /// <summary>Whether MOVE's place cursor is choosing where the member goes (manInput's state 0xe).</summary>
    private bool _placing, _placingAgws;
    private readonly List<int> _placeChoices = new();
    private int _placeAt;

    /// <summary>The camera event the place cursor turns the camera with as it stands on each place: 0xb for an A.G.W.S. (manInput's state 0xd), 0xc for a move (0xe).</summary>
    private int PlaceCamera => _placingAgws ? 0xb : 0xc;

    /// <summary>Whether MOVE's place cursor is up.</summary>
    public bool PlaceOpen => _placing;

    /// <summary>The place MOVE's cursor stands on, in the battle's own space; null when it is not up.</summary>
    private Vector3? MarkedPlace => _placing && _places != null && _placeAt < _placeChoices.Count
        ? new Vector3(-_places[_placeChoices[_placeAt]].X, 0f, _places[_placeChoices[_placeAt]].Z) : null;

    /// <summary>Opens MOVE's place cursor on the first free place (curPosProcInit 6), the camera on it (event 0xc).</summary>
    private void OpenPlaces(BattleCombatant member, bool agws = false)
    {
        _placeChoices.Clear();
        _placeChoices.AddRange(agws ? AgwsChoices(member) : MoveChoices(member));
        if (_placeChoices.Count == 0) return;
        (_placing, _placingAgws, _placeAt) = (true, agws, 0);
        CameraEvent(PlaceCamera, member, _placeChoices[0]);
    }

    /// <summary>Steps MOVE's cursor to the next free place (curPosProc), with the system's sound 0xa, the camera following (event 0xc).</summary>
    public void PlaceMove(int step)
    {
        if (!_placing || _placeChoices.Count < 2 || ActivePartyMember() is not { } member) return;
        _placeAt = ((_placeAt + step) % _placeChoices.Count + _placeChoices.Count) % _placeChoices.Count;
        _sounds.Add(SoundTarget);
        CameraEvent(PlaceCamera, member, _placeChoices[_placeAt]);
    }

    /// <summary>The circle moves the member to the cursor's place (command 0x18), with the system's sound 1.</summary>
    public void PlaceTake()
    {
        if (!_placing) return;
        _placing = false;
        _sounds.Add(SoundTaken);
        // The A.G.W.S. command turns the camera to the chosen place (manInput's state 0xd: event 0x18, the place in
        // r18); a move keeps the cursor's.
        if (_placingAgws && ActivePartyMember() is { } member) CameraEvent(0x18, member, _placeChoices[_placeAt]);
        ExecuteAction(_placingAgws ? BattleActionKind.Agws : BattleActionKind.Move, _placeChoices[_placeAt]);
    }

    /// <summary>The cross backs out of MOVE to the battle menu (manInput's state 2), with the system's sound 2.</summary>
    public void PlaceBack()
    {
        if (!_placing) return;
        _placing = false;
        _sounds.Add(SoundCross);
        OpenMenu();
    }

    /// <summary>Spends a command's AP (calcAp with its cost negated): a unit with less than the cost spends none.</summary>
    private static void SpendAp(BattleCombatant unit, int cost)
    {
        if (unit.Ap >= cost) unit.Ap -= cost;
    }

    /// <summary>
    /// The triangle in the Items List uses two of the cursor's item at once on the member's whole side (manInput's state 9
    /// with pad 0x10), when calcDItemChk allows it: the member has 6 AP, the item is not one of a group (aim 0x10), its
    /// record lets it be doubled, and the party holds two. The list closes and the cursor takes the side (camera event 0xa).
    /// </summary>
    public void ListDouble()
    {
        if (_list != 2 || ActivePartyMember() is not { } member || _listCursor >= _listEntries.Count) return;
        var entry = _listEntries[_listCursor];
        if (entry.Disabled || member.Ap < DoubleItemAp || _state?.Units?.Item(entry.Id) is not { } use
            || (use.Aim & 0x10) != 0 || !use.Doubles || !_state.HasItem(entry.Id, 2)) return;
        _list = 0;
        (_aimFor, _aimId, _aimAll, _aimType) = (2, entry.Id, true, (use.Aim & 0x7f) | 0x50);
        _aimed = Aimable(member, _aimType).FirstOrDefault();
        CameraEvent(0xa, member, 0, _aimed);
    }
    private BattleCombatant? _aimed;

    /// <summary>Whether the Ether or Items List is open.</summary>
    public bool ListOpen => _list != 0;

    /// <summary>Whether the target cursor is choosing whom a chosen ether or item is used on.</summary>
    public bool AimOpen => _aimFor != 0;

    /// <summary>The columns and rows of a list's window (WindowSPSet: +0x14 2 across, +0x15 4 down).</summary>
    private const int ListColumns = 2, ListRows = 4;

    private RetailCatalog.EtherText[]? _itemTexts;

    /// <summary>
    /// Opens the Ether List (menuOpenEth) or the Items List (menuOpenItm), with the system's sound 7. The ethers are the
    /// member's learnt ones in their order, each with its EP cost (calcTakeEpGet); the items are those of 1 to 35 the
    /// party holds, each with how many. One the member may not take now (calcEthEnableChk, calcItmEnableChk) is greyed.
    /// </summary>
    private void OpenList(int list, BattleCombatant member)
    {
        if (_state?.Units is not { } units) return;
        _listEntries.Clear();
        if (list == 1)
            foreach (int ether in EquippedBattleEthers(member.CharacterId))
            {
                if (ether <= 0) continue;
                int technique = units.EtherTechnique(ether);
                var text = _state.EtherTexts is { } texts && ether <= texts.Length ? texts[ether - 1] : default;
                _listEntries.Add(new ListEntry(text.Name ?? "", text.Description ?? Array.Empty<string>(), !EtherUsable(member, ether), EpCost(member, technique), ether));
            }
        else
        {
            _itemTexts ??= _catalog?.ItemTexts();
            for (int item = 1; item < 0x24; item++)
            {
                int held = _state.ItemCount(item);
                if (held <= 0) continue;
                var text = _itemTexts is { } texts && item <= texts.Length ? texts[item - 1] : default;
                _listEntries.Add(new ListEntry(text.Name ?? _catalog?.ItemName(0, item) ?? "", text.Description ?? Array.Empty<string>(), !ItemUsable(member, item), held, item));
            }
        }
        (_list, _listCursor, _listTop) = (list, 0, 0);
        _sounds.Add(7);
    }

    /// <summary>
    /// Whether a member may cast an ether now (calcEthEnableChk): its technique finds someone to aim at, the member has the
    /// EP, ether 3 is not cast where the battle may not be fled (cfEventGet's 0x8), the paired ethers of group 7 are
    /// cast only one way round (0x2b while group 7's 0x2 does not hold the member, 0x2c and 0x2d while it does; 0x2e while
    /// 0x1 does not, 0x2f and 0x30 while it does), and no slot holding it has been spent this battle (calcEtherDisableGet).
    /// </summary>
    private bool EtherUsable(BattleCombatant member, int ether)
    {
        if (_state?.Units is not { } units) return false;
        int technique = units.EtherTechnique(ether);
        if (Aimable(member, units.TechniqueByte(technique, 0)).Count == 0) return false;
        if (member.Ep < EpCost(member, technique)) return false;
        if (ether == 3 && (_encounter.Mode & 8) != 0) return false;
        bool second = Holds(member, 7, 0x2), first = Holds(member, 7, 0x1);
        if (second ? ether == 0x2b : ether is 0x2c or 0x2d) return false;
        if (first ? ether == 0x2e : ether is 0x2f or 0x30) return false;
        var slots = EquippedBattleEthers(member.CharacterId);
        for (int slot = 0; slot < slots.Count && slot < 12; slot++)
            if (slots[slot] == ether && (member.EthersSpent & 1 << slot) != 0) return false;
        return true;
    }

    /// <summary>
    /// Whether a member may use an item now (calcItmEnableChk): it finds someone to be used on, and item 16 (Escape Pack)
    /// is not used where the battle may not be fled.
    /// </summary>
    private bool ItemUsable(BattleCombatant member, int item) =>
        _state?.Units?.Item(item) is { } use && Aimable(member, use.Aim).Count > 0 && !(item == 16 && (_encounter.Mode & 8) != 0);

    /// <summary>
    /// The units an ether's or item's target byte lets a member aim at (calcTgtUnitTbl, calcTrg2PE): 0x8 the member alone;
    /// otherwise 0x40 its own side, 0x80 the other and neither both; 0x20 the fallen instead of the standing; and 0x4
    /// none in an A.G.W.S. Party first, then enemies, in their places' order.
    /// </summary>
    private List<BattleCombatant> Aimable(BattleCombatant member, int aim)
    {
        if ((aim & 0x8) != 0) return (aim & 0x4) != 0 && member.IsAgws ? new() : new() { member };
        bool enemy = _enemies.Contains(member);
        var sides = (aim & 0xc0) switch
        {
            0x40 => enemy ? _enemies : _party,
            0x80 => enemy ? _party : _enemies,
            _ => _party.Concat(_enemies),
        };
        return sides.Where(unit => (aim & 0x20) != 0 ? !unit.Alive : unit.Alive).Where(unit => (aim & 0x4) == 0 || !unit.IsAgws).ToList();
    }

    /// <summary>
    /// Moves the list's cursor (WindowSPSelect): left and right between its two columns, up and down by rows, the window
    /// keeping the cursor's row in its four, with the system's sound 3.
    /// </summary>
    public void ListMove(int across, int down)
    {
        if (_list == 0 || _listEntries.Count == 0) return;
        int next = _listCursor + across + down * ListColumns;
        if (next < 0 || next >= _listEntries.Count || (across != 0 && next / ListColumns != _listCursor / ListColumns)) return;
        _listCursor = next;
        int row = _listCursor / ListColumns;
        if (row < _listTop) _listTop = row;
        else if (row >= _listTop + ListRows) _listTop = row - ListRows + 1;
        _sounds.Add(3);
    }

    /// <summary>
    /// The circle takes the cursor's entry (menuResultEth, menuResultItm): a greyed one is refused with the system's sound
    /// 5; otherwise sound 1, the list closes (menuCloseEth) and the target cursor opens on the target (curSelGrpSet), the
    /// camera turning to it (event 9 for an ether, 0xa for an item).
    /// </summary>
    public void ListTake()
    {
        if (_list == 0 || ActivePartyMember() is not { } member || _state?.Units is not { } units) return;
        if (_listCursor >= _listEntries.Count || _listEntries[_listCursor].Disabled) { _sounds.Add(SoundRefused); return; }
        _sounds.Add(SoundTaken);
        var entry = _listEntries[_listCursor];
        (_aimFor, _aimId) = (_list, entry.Id);
        _aimType = _list == 1 ? units.TechniqueByte(units.EtherTechnique(entry.Id), 0) : units.Item(entry.Id)?.Aim ?? 0;
        _list = 0;
        var choices = Aimable(member, _aimType);
        var current = CurrentTarget();
        _aimed = current != null && choices.Contains(current) ? current : choices.Contains(member) ? member : choices.FirstOrDefault();
        CameraEvent(_aimFor == 1 ? 9 : 0xa, member, 0, _aimed);
    }

    /// <summary>The cross backs out of a list to the battle menu (manInput's state 2), with the system's sound 2.</summary>
    public void ListBack()
    {
        if (_list == 0) return;
        _list = 0;
        _sounds.Add(SoundCross);
        OpenMenu();
    }

    /// <summary>
    /// Moves the target cursor to the next unit it may aim at (curTgtProc), with the system's sound 0xa, the camera
    /// following (event 9 or 0xa).
    /// </summary>
    public void AimMove(int step)
    {
        if (_aimFor == 0 || _aimAll || ActivePartyMember() is not { } member) return;
        var choices = Aimable(member, _aimType);
        if (choices.Count == 0) return;
        int at = _aimed != null ? choices.IndexOf(_aimed) : -1;
        var next = choices[((at + step) % choices.Count + choices.Count) % choices.Count];
        if (next == _aimed) return;
        _aimed = next;
        _sounds.Add(SoundTarget);
        CameraEvent(_aimFor switch { 1 => 9, 3 => 0x15, _ => 0xa }, member, 0, _aimed);
    }

    /// <summary>
    /// The circle uses the chosen ether (command 0x14) or item (0x15) on the cursor's unit, with the system's sound 1; an
    /// enemy chosen becomes the battle's target.
    /// </summary>
    public void AimTake()
    {
        if (_aimFor == 0 || _aimed is not { } on) return;
        // W-ACT's circle is refused with the system's sound 5 when its command cannot be taken (keyCmdChk 0x13).
        if (_aimFor == 3 && (ActivePartyMember() is not { } doubler || !DoubleActs(doubler))) { _sounds.Add(SoundRefused); return; }
        var (kind, id, all) = (_aimFor, _aimId, _aimAll);
        (_aimFor, _aimAll) = (0, false);
        _sounds.Add(SoundTaken);
        if (_enemies.IndexOf(on) is >= 0 and var index) _targetIndex = index;
        if (kind == 3) { _targetIndex = Math.Max(0, _enemies.IndexOf(on)); ExecuteAction(BattleActionKind.DoubleAct); return; }
        ExecuteAction(kind == 1 ? BattleActionKind.Ether : BattleActionKind.Item, id, on, all);
    }

    /// <summary>The cross backs out of the target cursor to its list again (camera event 0xd or 0xe), with the system's sound 2.</summary>
    public void AimBack()
    {
        if (_aimFor == 0 || ActivePartyMember() is not { } member) return;
        int list = _aimFor;
        (_aimFor, _aimAll) = (0, false);
        // W-ACT's cross goes back to the battle menu (manInput's state 2).
        if (list == 3) { _sounds.Add(SoundCross); OpenMenu(); return; }
        OpenList(list, member);
        CameraEvent(list == 1 ? 0xd : 0xe, member);
        _sounds.Add(SoundCross);
    }

    /// <summary>
    /// Draws the open list as eBattleWinOpen lays it out in the 512-by-448 frame: its window 468 by 112 at 16, 108 (from
    /// menuOpenEth's 0x10, 0x6c) titled "Ether List" or "Items List", two columns of four rows 24 apart, each its name and
    /// on the right its EP cost or count, greyed when the member may not take it, the gold arrow at the cursor's; and under
    /// it the Information window, 312 by 64 at 16, 348 (0xf0 below), with the cursor's help.
    /// </summary>
    private void ListWindows()
    {
        var screen = new RetailMenuScreen(_statusQuads, _statusImages, _catalog?.SystemFont);
        void Box(float x, float y, float width, float height, string title)
        {
            screen.Quad("", x, y, width, height, WindowFill, blend: "display");
            for (float line = MathF.Ceiling(y / 2f) * 2f + 2f; line + 2 <= y + height; line += 4)
                screen.Quad("", x, line, width, 2, WindowLines, blend: "display");
            screen.Letters(title, x + ListTitleIn, y - ListTitleUp);
        }
        const float X = 16, Y = 108, Width = 468, Height = 112, HelpY = Y + 0xf0, HelpWidth = 312, HelpHeight = 64;
        Box(X, Y, Width, Height, _list == 1 ? "Ether List" : "Items List");
        var grey = new System.Numerics.Vector4(0.5f, 0.5f, 0.5f, 1f);
        for (int row = 0; row < ListRows; row++)
            for (int column = 0; column < ListColumns; column++)
            {
                int index = (_listTop + row) * ListColumns + column;
                if (index >= _listEntries.Count) continue;
                var entry = _listEntries[index];
                float left = X + column * Width / ListColumns, top = Y + ListRowDown + row * ListPitch;
                var tint = entry.Disabled ? grey : (System.Numerics.Vector4?)null;
                screen.Text(entry.Name, left + ListNameIn, top, tint, edged: true);
                // The cost or count in the sheet's figures (eNumber), two places.
                screen.Figures(RetailMenuScreen.Pad(entry.Value, 2), left + ListValueIn, top + ListValueDown, large: true, tint: tint);
                if (index == _listCursor) screen.Quad($"menu_arrow_{_statusFrame / 4 % 8}", left + ListArrowIn, top + ListArrowDown, 16, 16, System.Numerics.Vector4.One);
            }
        // More entries than the window holds: the gold marker at its foot turns (the longplay's at 19077 s).
        if ((_listTop + ListRows) * ListColumns < _listEntries.Count)
            screen.Quad($"menu_marker_{_statusFrame / 8 % 4}", X + Width - ListMarkerIn, Y + Height - ListMarkerUp, 16, 16, System.Numerics.Vector4.One);
        Box(X, HelpY, HelpWidth, HelpHeight, "Information");
        if (_listCursor < _listEntries.Count)
        {
            var help = _listEntries[_listCursor].Help;
            for (int line = 0; line < help.Length && line < 2; line++)
                screen.Text(help[line].TrimEnd(), X + 3, HelpY + ListRowDown + line * ListPitch, edged: true);
        }
    }

    /// <summary>Where a list's words stand in its window, measured from the longplay's Items List (19077 s).</summary>
    private const float ListTitleIn = 6, ListTitleUp = 14, ListRowDown = 3, ListPitch = 24, ListNameIn = 19, ListValueIn = 196, ListValueDown = 3,
        ListArrowIn = 3, ListArrowDown = 4, ListMarkerIn = 18, ListMarkerUp = 14;

    /// <summary>
    /// Whether a member may take a menu row (menuCmdExecChk): ETHER while group 1's 0x1000 does not hold it and it knows an
    /// ether (menuEtherNumChk), ITEM while the party holds any of items 1 to 34 (dataItmBoxChk), GUARD always. A.G.W.S.
    /// needs an A.G.W.S. (calcUP's 0x54), which no member has here; MOVE (a free place, curPosProcInit 6) is not offered
    /// yet.
    /// </summary>
    private bool MenuRowOpen(BattleCombatant member, int result) => result switch
    {
        1 => !Holds(member, 1, 0x1000) && _state != null && member.CharacterId > 0 && EquippedBattleEthers(member.CharacterId).Count > 0,
        2 => _state != null && Enumerable.Range(1, 34).Any(item => _state.ItemCount(item) > 0) && ((member.Record?.Flags ?? 0) & 0x40) == 0,
        3 => true,
        // menuCmdExecChk's A.G.W.S.: the battle allows one (cfEvent's 0x4 clear), the unit's record does not bar it
        // (0x20), and the member pilots one (its 0x54) or is one.
        4 => (_encounter.Mode & 4) == 0 && ((member.Record?.Flags ?? 0) & 0x20) == 0
            && (member.Pilot != null || _state?.Units?.Agws(member.CharacterId) is > 0),
        5 => MoveChoices(member).Count > 0,
        6 => DoubleActs(member),
        _ => false,
    };

    /// <summary>
    /// The weapon slot an A.G.W.S.'s W-ACT fires (calcSameWpnChk): the first of two slots that hold the same weapon, or
    /// two of one class (0x5b and 0x70, or 0x5c and 0x71); -1 when no two match, as the VX's SWD21AG and SMG99AG do not.
    /// </summary>
    private int SameWeaponSlot(BattleCombatant member)
    {
        if (_state?.Units is not { } units) return -1;
        int[] weapons = Enumerable.Range(0, 3).Select(slot => LiveAgwsWeapon(member.CharacterId, slot)).ToArray();
        int Class(int weapon) => weapon is 0x5b or 0x70 ? 1 : weapon is 0x5c or 0x71 ? 2 : 0;
        bool Pair(int a, int b) => weapons[a] != 0 && (weapons[a] == weapons[b] || Class(weapons[a]) != 0 && Class(weapons[a]) == Class(weapons[b]));
        return Pair(0, 1) || Pair(0, 2) ? 0 : Pair(1, 2) ? 1 : -1;
    }

    /// <summary>
    /// Whether <paramref name="member"/> may take W-ACT, the A.G.W.S. menu's first row (menuCmdExecChk's calcDblActChk):
    /// two matching weapons, its AP full at 6, the weapon's double technique (its record's 0x18) set, and a round left in
    /// a weapon that takes rounds.
    /// </summary>
    private bool DoubleActs(BattleCombatant member)
    {
        int slot = SameWeaponSlot(member);
        if (slot < 0 || member.Ap != DoubleActAp || _state?.Units is not { } units) return false;
        int weapon = LiveAgwsWeapon(member.CharacterId, slot);
        return LiveAgwsTechnique(member.CharacterId, slot, 0x18) > 0 && (units.WeaponRounds(weapon) == 0 || member.Ammo[slot] > 0);
    }

    /// <summary>The AP W-ACT (command 0x13) costs (keyCmdApGet).</summary>
    private const int DoubleActAp = 6;

    /// <summary>
    /// Draws the battle menu as menuBatObjDraw does: row n at 8 + 4n, 292 + 28n of the frame, the rows fanning out from
    /// the first as the menu opens. Each row is the thin frame, but the cursor's, whose frame grows a step a pass and,
    /// grown, carries its label 27 across and 7 down, at half brightness when the member may not take it
    /// (menuStatSpriteRGB, 0x40 of 0x80). The longplay's menu, at 1690 s, shows ETHER under the cursor.
    /// </summary>
    private void Menu(BattleCombatant member, Action<string, float, float, float, float, System.Numerics.Vector4?, string> put)
    {
        float share = _menuUnfold / (float)MenuUnfoldSteps;
        for (int row = MenuRows.Length - 1; row >= 0; row--)
        {
            float x = 8 + Math.Min(4 * row, 4 * (MenuRows.Length - 1) * share), y = 292 + Math.Min(28 * row, 28 * (MenuRows.Length - 1) * share);
            bool chosen = row == _menuRow;
            put($"battle_menu_frame_{(chosen ? _menuStep : 0)}", x, y, 142, 32, null, "mix");
            if (!chosen || _menuStep < Installation.RetailInstallation.BattleMenuFrames - 1) continue;
            var (label, result) = RowsOf(member)[row];
            put($"battle_menu_label_{label}", x + 27, y + 7, 105, 20, MenuRowOpen(member, result) ? null : new System.Numerics.Vector4(0.5f, 0.5f, 0.5f, 1f), "mix");
        }
    }

    /// <summary>
    /// Draws the active member's command list as the battle overlay's menuKeyGuideDisp (0xa2a660) draws it while the
    /// member chooses: from 8, 292 of the frame (where menuStatDispCreate places it), one row per command, each row 4 further across and 28 further down.
    /// A row is the button's plate (24 by 24), then menuKeyGuideHelp's bar 24 further across: 173 by 24, the darkened
    /// ground (a quarter of what lies under it) with the bar added in its colour, blue for a technique, pink for a
    /// special one and green for the menu; and the command's name over it, ten pixels a letter, centred on 17 letters
    /// from 2 across and 3 down. The square and the triangle hold the member's first two techniques (keyCmd2tid reads
    /// its slots), the cross opens the menu; the circle's command is not offered at the start of a battle. Under the
    /// list, at 8, 424, the strip that names L1 and R1. While the member's first technique plays, the list is the next
    /// step's, by the key guide table at 0xa3f650: after the square (state 1) the square and the triangle hold
    /// commands 3 and 4, after the triangle (state 2) commands 6 and 5, and the cross ends the turn (commands 11 and
    /// 12). The longplay's Firecracker, Shion's triangle, is followed by Spin Kick, Cherry Bomb and End.
    /// </summary>
    private void Commands(BattleCombatant member, IReadOnlyList<int> keys, Action<string, float, float, float, float, System.Numerics.Vector4?, string> put)
    {
        string Named(int technique) => _state?.TechniqueNames is { } names && technique >= 1 && technique <= names.Length ? names[technique - 1] : "";
        var rows = new List<(int Key, string Name, int Colour, int Technique)>();
        foreach (int key in new[] { 1, 2, 4 })
            if (ComboTechnique(member, keys.Append(key).ToList()) is > 0 and var technique)
                // A weapon's technique (0x2dc to 0x367) is named by the weapon the key fires (menuKeyGuideHelp's
                // dataWepNameGet by keyCmd2wno): the VX's SWD21AG (1704 s), KOS-MOS's F·GSHOT (2356 s).
                rows.Add((key, technique - 0x2dc is >= 0 and < 0x8c && WeaponSlot(member, keys.Append(key).ToList()) is >= 0 and var weaponSlot
                    && (_weaponNames ??= _catalog?.WeaponNames()) is { } weaponNames && LiveAgwsWeapon(member.CharacterId, weaponSlot) is > 0 and var weapon
                    && weapon <= weaponNames.Length ? weaponNames[weapon - 1] : Named(technique), _state!.Units!.Special(technique) ? 1 : 0, technique));
        rows.Add((3, keys.Count == 0 ? "Menu" : "End", 2, 0));
        // The keys already pressed stand dimmed before the list, which moves on past them (941.8 s).
        float x = 8, y = 292;
        foreach (int pressed in keys)
        {
            put($"battle_key_{(pressed == 4 ? 4 : pressed) + 4}", x, y, 24, 24, null, "mix");
            x += 30;
        }
        foreach (var (key, name, colour, technique) in rows)
        {
            put($"battle_key_{key}", x, y, 24, 24, null, "mix");
            put("battle_bar", x + 24, y, 173, 24, new System.Numerics.Vector4(0f, 0f, 0f, BarShade), "mix");
            put("battle_bar", x + 24, y, 173, 24, BarTints[colour], "add");
            if (technique > 0) Figures(member, keys.Append(key).ToList(), technique, colour, x, y, put);
            float letter = x + 24 + 2 + (17 - name.Length) * 5;
            foreach (char character in name)
            {
                if (_glyphs.Contains(character)) put($"battle_glyph_{(int)character}", letter, y + 3, 10, 18, null, "mix");
                letter += 10;
            }
            x += 4;
            y += 28;
        }
        put("battle_guide", 8, 424, 178, 11, null, "mix");
    }

    /// <summary>
    /// Draws a weapon command's figures after its row (menuKeyGuideVal), for an A.G.W.S.'s rows and a member's back-pack
    /// weapon's (its technique's group 6): a bar of its own from 198 across, 113 long, tinted as the row's; on it the
    /// weapon's rounds left when it takes rounds (two digits from 206), the EP label at 230 and the technique's EP (two
    /// digits from 248), the AP label at 272 and the AP the weapon takes (its record's byte 0xf, 6 for a back-pack
    /// weapon's technique) at 290, all 6 down. The longplay's VX shows SMG99AG's 16 rounds (1704 s) and KOS-MOS's
    /// F·GSHOT 12, EP 00 and AP 6 (2356 s).
    /// </summary>
    private void Figures(BattleCombatant member, IReadOnlyList<int> keys, int technique, int colour, float x, float y, Action<string, float, float, float, float, System.Numerics.Vector4?, string> put)
    {
        if (_state?.Units is not { } units) return;
        bool backPack = units.TechniqueGroup(technique) == 6;
        int slot = WeaponSlot(member, keys);
        if (!member.IsAgws && !backPack || slot is < 0 or > 2) return;
        int weapon = LiveAgwsWeapon(member.CharacterId, slot);
        void Number(int value, int digits, float at)
        {
            value = Math.Clamp(value, 0, (int)Math.Pow(10, digits) - 1);
            for (int place = digits - 1, step = 0; place >= 0; place--, step++)
                put($"battle_small_{value / (int)Math.Pow(10, place) % 10}", at + step * 10, y + 6, 10, 13, DigitTint, "mix");
        }
        put("battle_bar", x + 198, y, 113, 24, new System.Numerics.Vector4(0f, 0f, 0f, BarShade), "mix");
        put("battle_bar", x + 198, y, 113, 24, BarTints[colour], "add");
        if (units.WeaponRounds(weapon) > 0) Number(member.Ammo[slot], 2, x + 206);
        put("battle_label_ep", x + 230, y + 6, 18, 12, null, "mix");
        Number(EpCost(member, technique), 2, x + 248);
        put("battle_label_ap", x + 272, y + 6, 18, 12, null, "mix");
        Number(backPack ? BackPackAp : units.WeaponAp(weapon), 1, x + 290);
    }

    /// <summary>Takes the status panels off the field they were drawn on.</summary>
    private void Withdraw()
    {
        _statusField?.HideScreenQuads("battle_status");
        if (_statusField != null && _resultBackdrop != null) RetailMenuBackdrop.Hide(_statusField);
        _resultBackdrop = null;
    }

    private void End(BattleOutcome outcome)
    {
        if (_state != null && outcome != BattleOutcome.Defeat)
        {
            // A member in an A.G.W.S. keeps its own HP; the EP it spent there are its own (the A.G.W.S.'s 0x50).
            foreach (var unit in _party)
            {
                var member = unit.Pilot ?? unit;
                if (member.CharacterId <= 0) continue;
                var v = _state.Vitals(member.CharacterId);
                v.Hp = Math.Max(1, member.Hp);
                v.Ep = unit.Ep;
            }
        }
        _active = false;
        _overlay?.Hide();
        if (!Busy) Withdraw();
        Finished?.Invoke(outcome, _encounter, _placeId);
    }

    private void Refresh()
    {
        if (_overlay == null || !_active || _statusPictures) return;
        var active = ActivePartyMember();
        var currentTarget = CurrentTarget();
        bool forced = (_encounter.Mode & 8) != 0;
        string body =
            $"Event Slot: [ {CurrentEventSlot} ]\n"
            + string.Join("\n", _enemies.Select(e => $"{(ReferenceEquals(e, currentTarget) ? "* " : "  ")}Enemy: {e.Name}  HP {e.Hp}/{e.MaxHp}{(e.Alive ? "" : " [KO]")}"))
            + "\n"
            + string.Join("\n", _party.Select(p => $"{(ReferenceEquals(p, active) ? "> " : "  ")}{p.Name}{(p.IsAgws ? " [AGWS]" : "")}{StatusNames(p)}  HP {p.Hp}/{p.MaxHp}  EP {p.Ep}/{p.MaxEp}  AP {p.Ap}/6  BST {p.BoostGauge}/3"));
        var buttons = new UIPanelButton[]
        {
            new("attack", "Attack", false, true),
            new("tech", $"Tech ({TechniqueAp} AP)", active == null || active.Ap < TechniqueAp),
            new("ether", "Ether", active == null || (active.Ep < 6 && CurrentEventSlot != BattleEventSlotKind.Skill)),
            new("boost", "Boost", active == null || active.BoostGauge < 1),
            new("agws", "AGWS", active == null),
            new("guard", "Guard"),
            new("item", "Item", _state == null || !HasUsableItem()),
            new("target", "Target", _enemies.Count(e => e.Alive) <= 1),
            new("escape", "Escape", forced),
        };
        _overlay.Present(new UIPanelDocument(_header, body, _log, buttons, Backdrop, 640f));
    }
}
