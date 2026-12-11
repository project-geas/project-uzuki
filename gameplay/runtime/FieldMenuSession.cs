// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Linq;
using System.Collections.Generic;
using System.Numerics;
using Wol.Engine.Imaging;
using Wol.Engine.UI;
using Wol.Engine.World;

namespace Wol.Games.Saga.Runtime;

/// <summary>
/// Godot-free Field Menu and Shop Menu session driving <see cref="IUIOverlay"/>.
/// Owns party healing, leader switching, Medica casting, T/E/S point upgrades,
/// equipment upgrades, U.M.N./EVS return, save/load slot cycling, and shop purchases.
/// </summary>
public sealed class FieldMenuSession
{
    private static readonly Rgba32 Backdrop = new(10, 15, 31, 235);

    public readonly record struct ShopItem(int Id, string Name, int Cost, int Kind = 0);

    public static readonly ShopItem[] DefaultShopStock =
    {
        new(1, "Med Kit S (40 G)", 40),
        new(2, "Med Kit M (120 G)", 120),
        new(6, "Med Kit L (300 G)", 300),
        new(3, "Ether Pack S (60 G)", 60),
        new(7, "Ether Pack M (180 G)", 180),
        new(5, "Antidote (50 G)", 50),
        new(4, "Revive (150 G)", 150),
    };

    private readonly IUIOverlay? _overlay;
    private GameState? _state;
    private Func<int, bool>? _hasPlace;
    private int _placeId;
    private string _mapName = "";
    private int _shopId;
    private int _activeSaveSlot = 1;
    private int _activeLoadSlot = 1;
    private string _status = "";
    private bool _minigamesView;
    private bool _optionsView;
    private int _cursor;
    private int _frame;
    private RetailMenuBackdrop? _backdrop;
    private RetailMenuFormation? _formation;
    private IPortableFieldPresentation? _screenField;
    private readonly List<PortableScreenQuad> _quads = new();
    private readonly Dictionary<string, RasterImage> _pictures = new(StringComparer.Ordinal);
    private readonly HashSet<string> _given = new(StringComparer.Ordinal);

    /// <summary>The retail main menu's entries and help lines (the installer's menu_entries), or empty to draw the plain panel.</summary>
    public (string Name, string Help)[] Entries { get; set; } = Array.Empty<(string, string)>();

    /// <summary>The Ether screen's words, as the installation holds them (schema 49).</summary>
    public RetailCatalog.EtherMenuText? EtherMenu { get; set; }

    /// <summary>The formation cubes' floor and marker, as the installation holds them (schema 51), or null to leave them out.</summary>
    public RetailMenuFormation.Surface[]? FormationSurfaces { get; set; }

    /// <summary>The U.M.N.'s backdrop cube's surfaces, and the cube while the U.M.N. is open.</summary>
    public RetailMenuFormation.Surface[]? UmnCubeSurfaces { get; set; }
    private RetailUmnCube? _umnCube;

    /// <summary>
    /// Where the Ether screen stands: its menu (Use, Set, Use E.Pts, Cancel), the Use step's list of the member's ethers,
    /// or the Use step choosing whom the ether is cast on; or the Use E.Pts step's list of the member's ethers with what
    /// evolving each takes, its menu (Evolve, Transfer, Cancel), its choice of the evolution to learn on the tree, or its
    /// choice of the member to teach the ether to.
    /// </summary>
    private enum EtherStep { None, Pick, Menu, Set, List, Target, Points, PointsMenu, Evolve, Transfer }
    private EtherStep _ether;

    private enum ItemsStep { None, List, Target }
    private ItemsStep _items;
    private int _itemsCursor, _itemsTarget, _itemsTab;

    private enum SkillsStep { None, Menu, Extract, Set }
    private SkillsStep _skills;
    private int _skillsCursor, _skillsSlot, _skillsPick;

    private enum CharsSubStep { None, Equip, EquipPick, Stats }
    private CharsSubStep _charsSub;
    private int _charsSubCursor, _equipPickCursor;

    private enum AgwsSubStep { List, Menu, EquipSlot, EquipPick, UnequipSlot, Pilot }
    private AgwsSubStep _agwsSub;
    private int _agwsSubCursor, _agwsSlotCursor, _agwsPickCursor;
    private bool _agwsView, _partyView, _umnMenuView, _umnDbView, _umnPluginsView, _umnEvsView;
    private int _agwsCursor, _partyCursor, _partySwap = -1, _umnMenuCursor, _umnDbCursor, _umnDbSub, _umnPluginsCursor, _umnEvsCursor;

    private enum ShopMode { Buy, Sell, AgwsTuning }
    private ShopMode _shopMode;
    private int _shopCursor;
    private int _shopCategory; // 0=All, 1..8 = retail shopdata.bin categories
    private int _shopQuantity = 1;
    private int _shopTuningSub; // 0=Menu (FHP Restoration / Buy Frame / Buy Generator), 1=FHP, 2=Frame, 3=Generator
    private int _shopTuningAgws; // index into UnlockedAgwsUnits()
    private bool _shopConfirm;
    private bool _shopConfirmYes;

    public Func<int, int, string?>? ItemName { get; set; }
    public RetailCatalog.EtherText[]? ItemTexts { get; set; }
    public RetailCatalog.EtherText[]? SkillTexts { get; set; }
    public string[]? AgwsNames { get; set; }
    public byte[]? ParaUpData { get; set; }
    public byte[]? SkillData { get; set; }
    public byte[]? ShopData { get; set; }
    public byte[]? UmnTextData { get; set; }
    public byte[]? UmnHistoryData { get; set; }

    /// <summary>The frame the Ether screen's menu was opened from its pick, which its windows ease in from.</summary>
    private int _etherIn = int.MinValue / 2;

    /// <summary>The Ether screen's tree, as the installation holds it (schema 62), or null to leave it out.</summary>
    public RetailEtherTree? EtherTree { get; set; }

    /// <summary>
    /// The Use E.Pts step's menu cursor and evolution, the frame its list opened at, the tree's point shown at the
    /// tree's centre and the centre itself, eased toward the chosen tile and the frame's (384, 224) a step at a time,
    /// and the line that refused the last step.
    /// </summary>
    private int _pointsCursor, _evolveChoice;
    private Vector2 _treeView, _treeCentre;
    private int _treeFrame;
    private string _pointsRefusal = "";

    /// <summary>
    /// Where the Tech Attacks screen stands: its menu (Set, Use T.Pts, Cancel), the Use T.Pts step's list of the
    /// member's Tech Attacks, the rows of the chosen one's level, speed and wait, the Select window that asks whether
    /// to take a row's step, or the line that says the step was taken, waiting for a key; or the Set step's slots, and
    /// its list of the Tech Attacks to put in the chosen slot.
    /// </summary>
    private enum TechStep { None, Menu, List, Rows, Confirm, Done, Slots, Pick }
    private TechStep _tech;
    private int _techCursor, _techChoice, _techRow, _techSlot, _techPick;

    /// <summary>Why the Tech Attack under the Set step's cursor cannot go in the slot, once the player has tried it.</summary>
    private string _techRefusal = "";

    /// <summary>Whether the Select window's cursor is on its first answer (Yes), and the frames it came in and went out at.</summary>
    private bool _techYes;
    private int _selectIn, _selectOut = -1;

    /// <summary>The line that names the change the chosen row makes, as it was asked.</summary>
    private string _techChange = "";

    /// <summary>Whether the Characters screen is open, and its menu's cursor (Equip, Unequip, Use T.Pts).</summary>
    /// <summary>The Save screen's steps (longplay 1876–1891 s): the card, the card's check, the files, the question, the saving and the end.</summary>
    private enum SaveStep { None, Card, Checking, Files, Confirm, Saving, Done }

    private SaveStep _save;
    private int _saveCard, _saveCursor, _saveSince, _saveIn;
    private bool _saveYes;
    private readonly List<(int Slot, GameState.SaveHeader? Header, string Picture)> _saveFiles = new();

    /// <summary>How many times the files have been read, which names their pictures afresh each time.</summary>
    private int _saveReads;

    /// <summary>The files a card holds at most; past them the list offers no new file.</summary>
    public const int SaveSlots = 15;

    /// <summary>The Save screen's checking and saving, in the menu's frames (0.9 s and 5 s in the longplay).</summary>
    private const int CheckingFrames = 54, SavingFrames = 300;

    /// <summary>The Save screen's words.</summary>
    public RetailCatalog.SaveMenuText? SaveMenu { get; set; }

    /// <summary>The installation's mails by number, for the U.M.N.'s mail screen.</summary>
    public Func<int, RetailCatalog.UmnMail?>? Mails { get; set; }

    /// <summary>The mail the U.M.N.'s mail screen shows, or null when it is not open, and its first line in view.</summary>
    private RetailCatalog.UmnMail? _mail;
    private int _mailTop;

    /// <summary>Whether the U.M.N. shows its mail folder's list in place of a mail, and the list's cursor (0 the newest).</summary>
    private bool _folder;
    private int _folderCursor;

    /// <summary>Whether the U.M.N.'s mail screen is open.</summary>
    public bool MailOpen => MenuOpen && _mail != null;

    /// <summary>The frames since the U.M.N.'s mail screen opened.</summary>
    /// <summary>The frames since the mail screen last opened: the U.M.N. opening, or the talk handing back to the mail.</summary>
    public int MailFrames => _frame - _mailFrom;

    private int _mailFrom;

    /// <summary>The installation's Procurator talks by number, for the talks a mail leads to.</summary>
    public Func<int, IReadOnlyList<(string Speaker, string Text)>?>? Talks { get; set; }

    /// <summary>
    /// The mails that lead to a talk once read (UmnMailEventCheck's table at 0xa10ca8): the talk is the mail's place here
    /// plus one, had once (the mail's state bit 2).
    /// </summary>
    private static readonly int[] TalkMails = { 0, 9, 6, 5, 17, 22, 29, 41, 44, 57, 58, 59, 60, 61, 67, 68, 71, 77 };

    /// <summary>The talk's pages while it runs, the page in view, and how many of its letters are typed (a letter a frame).</summary>
    private IReadOnlyList<(string Speaker, string Text)>? _talk;
    private int _talkPage, _talkTyped;

    /// <summary>Whether the Procurator's talk is running.</summary>
    public bool Talking => MailOpen && _talk != null;

    /// <summary>
    /// The U.M.N.'s camera (the studio's camera 0): its eye and its turn about x, y and z, the view seen through it
    /// (xglCameraViewTravel: Trans(eye) · RotY · RotX · RotZ, inverted) and its field (0.9159 rad, UmnBgCubeInit). The
    /// mail screen looks from 4 back with no turn (its eye at 0xa12230); the talk's places it beside the Procurator
    /// (UmnProcuratorManzai, the eye and turn at 0xa121e0 and 0xa121d0).
    /// </summary>
    private Vector3 _umnEye = MailEye, _umnTurn;
    private static readonly Vector3 MailEye = new(0f, 0f, 4f), TalkEye = new(-1.165374f, 1.183991f, 0.2238139f), TalkTurn = new(-0.1309001f, -2.1264544f, -0.05585036f);
    public const float UmnField = 0.9159079f;

    /// <summary>The U.M.N. camera's eye and turn, for the render harness to read.</summary>
    public Vector3 UmnEye => _umnEye;
    public Vector3 UmnTurn => _umnTurn;

    public System.Numerics.Matrix4x4 UmnView
    {
        get
        {
            var placed = System.Numerics.Matrix4x4.CreateRotationZ(_umnTurn.Z) * System.Numerics.Matrix4x4.CreateRotationX(_umnTurn.X)
                * System.Numerics.Matrix4x4.CreateRotationY(_umnTurn.Y) * System.Numerics.Matrix4x4.CreateTranslation(_umnEye);
            return System.Numerics.Matrix4x4.Invert(placed, out var view) ? view : System.Numerics.Matrix4x4.Identity;
        }
    }

    /// <summary>
    /// The Procurator's place, turn about y and size in the U.M.N. (its MenuModel's actor +0xc0, +0xd4 and +0xe0). The
    /// mail screen steps it each frame toward (1, −0.3) and a turn of −π/4 (UmnProcuratorMail: 0.02 across, 0.01 down
    /// and round); the talk toward (1.5, 0) at half its size (UmnProcuratorManzai: 0.02 across, 0.01 up, round and smaller).
    /// </summary>
    public Vector3 RabbitAt { get; private set; }
    public float RabbitTurn { get; private set; }
    public float RabbitSize { get; private set; } = 1f;

    /// <summary>
    /// How opaque Shion stands in the talk, and her place, turn and size: 2.5 ahead of the Procurator along its turn
    /// (the offset at 0xa12160), turned about y by a half turn less the Procurator's own (UmnProcuratorManzai2 gives
    /// her π/2 − its turn), at half size (the size at 0xa12170).
    /// </summary>
    public float ShionShown { get; private set; }
    public Vector3 ShionAt => RabbitAt + Vector3.Transform(new Vector3(0f, 0f, 2.5f), Matrix4x4.CreateRotationY(RabbitTurn));
    public float ShionTurn => MathF.PI / 2f - RabbitTurn;
    public const float ShionSize = 0.5f;

    private void StepRabbit()
    {
        var at = RabbitAt;
        if (_talk == null) at = new Vector3(Math.Min(1f, at.X + 0.02f), Math.Max(-0.3f, at.Y - 0.01f), at.Z);
        else at = new Vector3(Math.Min(1.5f, at.X + 0.02f), Math.Min(0f, at.Y + 0.01f), at.Z);
        RabbitAt = at;
        RabbitTurn = Math.Max(-MathF.PI / 4f, RabbitTurn - 0.01f);
        // It grows to its full size on the mail screen from nothing (its actor's size starts cleared), and from half after
        // the talk.
        RabbitSize = _talk != null ? Math.Max(0.5f, RabbitSize - 0.01f) : Math.Min(1f, RabbitSize + 0.01f);
        // Shion stands beside it in the talk once it has reached its place (UmnProcuratorManzai2: 0.2 more opaque each
        // frame once the Procurator's state is 2 or more).
        bool placed = _talk != null && RabbitAt.X >= 1.5f && RabbitAt.Y >= 0f && RabbitSize <= 0.5f && RabbitTurn <= -MathF.PI / 4f;
        ShionShown = placed ? Math.Min(1f, ShionShown + 0.2f) : _talk != null ? ShionShown : 0f;
        StepPanels();
    }

    /// <summary>
    /// The talk's close-ups (UmnProcuratorManzai2's sub-windows, MenuModelSubWindowSet): once Shion is wholly shown,
    /// each model is seen again through a camera of its own in a window of its own, the Procurator's held by its top
    /// left at (80, 64) and Shion's by its bottom right at (432, 368). Each opens from nothing there; whoever speaks
    /// has the larger, the Procurator's 224 by 272 or Shion's 224 by 240, and the other 128 by 144; the free corner
    /// slides by MoveSlide with 3 every second frame (a 30 Hz step).
    /// </summary>
    public (int Left, int Top, int Right, int Bottom)? RabbitPanel { get; private set; }
    public (int Left, int Top, int Right, int Bottom)? ShionPanel { get; private set; }

    /// <summary>Whether the panels' views were shown on the last frame, so their pictures can be drawn.</summary>
    public bool PanelsShown { get; set; }

    private const int RabbitPanelLeft = 80, RabbitPanelTop = 64, ShionPanelRight = 432, ShionPanelBottom = 368;

    private void StepPanels()
    {
        if (_talk == null || (ShionShown < 1f && !_talkClosing)) { RabbitPanel = ShionPanel = null; return; }
        RabbitPanel ??= (RabbitPanelLeft, RabbitPanelTop, RabbitPanelLeft, RabbitPanelTop);
        ShionPanel ??= (ShionPanelRight, ShionPanelBottom, ShionPanelRight, ShionPanelBottom);
        if (_frame % 2 != 0) return;
        var rabbit = RabbitPanel.Value;
        var her = ShionPanel.Value;
        if (_talkClosing)
        {
            // Shutting, each window's free corner goes back to its held one; the talk ends once both are shut.
            RabbitPanel = rabbit with { Right = Toward(rabbit.Right, RabbitPanelLeft), Bottom = Toward(rabbit.Bottom, RabbitPanelTop) };
            ShionPanel = her with { Left = Toward(her.Left, ShionPanelRight), Top = Toward(her.Top, ShionPanelBottom) };
            if (RabbitPanel.Value.Right == RabbitPanelLeft && RabbitPanel.Value.Bottom == RabbitPanelTop
                && ShionPanel.Value.Left == ShionPanelRight && ShionPanel.Value.Top == ShionPanelBottom) EndTalk();
            return;
        }
        bool shion = _talk[_talkPage].Speaker == "SHION";
        RabbitPanel = rabbit with
        {
            Right = Toward(rabbit.Right, RabbitPanelLeft + (shion ? 128 : 224)),
            Bottom = Toward(rabbit.Bottom, RabbitPanelTop + (shion ? 144 : 272)),
        };
        ShionPanel = her with
        {
            Left = Toward(her.Left, ShionPanelRight - (shion ? 224 : 128)),
            Top = Toward(her.Top, ShionPanelBottom - (shion ? 240 : 144)),
        };
        static int Toward(int at, int to) => to + RetailMenuScreen.Slid(at - to, 3);
    }

    /// <summary>
    /// The close-ups' cameras in the U.M.N.'s space (y up, as the models stand): each at its model's place and turn,
    /// moved by the turned offset (the Procurator's 0.04, 1, 2.25 at 0xa121f0; Shion's 0, 0.88, 0.5 at 0xa12180), so it
    /// faces the model; Shion's leans 0.3 down and stands from her root. Each sees 0.6981 rad (40°) across the screen's height
    /// (xglCameraTravelInit's field), its picture centred on its window and cut to it.
    /// </summary>
    public System.Numerics.Matrix4x4 RabbitPanelCamera => PanelCamera(RabbitAt, RabbitTurn, new Vector3(0.04f, 1f, 2.25f), 0f);
    public System.Numerics.Matrix4x4 ShionPanelCamera => PanelCamera(ShionAt + new Vector3(0f, ShionNavel * (1f - ShionSize), 0f), ShionTurn, new Vector3(0f, 0.88f, 0.5f), -0.3f);

    /// <summary>
    /// Shion's close-up camera stands from her body's root (her actor's position, which MenuModelNavelMove sets as she
    /// grows about her navel), not from her place as the Procurator's does: her navel is her first joint's height at
    /// rest.
    /// </summary>
    private const float ShionNavel = 1.035f;
    public const float PanelField = 0.6981317f;
    public const string RabbitPanelView = "umn_panel_rabbit", ShionPanelView = "umn_panel_shion";

    private static System.Numerics.Matrix4x4 PanelCamera(Vector3 at, float turn, Vector3 offset, float lean)
    {
        var turned = System.Numerics.Matrix4x4.CreateRotationY(turn);
        return System.Numerics.Matrix4x4.CreateRotationX(lean) * turned
            * System.Numerics.Matrix4x4.CreateTranslation(at + Vector3.Transform(offset, turned));
    }

    /// <summary>The view through a close-up's camera.</summary>
    public static System.Numerics.Matrix4x4 PanelView(System.Numerics.Matrix4x4 camera) =>
        System.Numerics.Matrix4x4.Invert(camera, out var view) ? view : System.Numerics.Matrix4x4.Identity;

    /// <summary>The face each character shows on a save (line n − 1 for character n): menu_save_face_n's n, as MenuFaceEpidGet names it.</summary>
    public int[] SaveFaces { get; set; } = Array.Empty<int>();

    /// <summary>The header of the save in a slot, or null for none.</summary>
    public Func<int, GameState.SaveHeader?>? SaveHeaders { get; set; }

    /// <summary>Whether the Save screen is open.</summary>
    public bool SaveOpen => MenuOpen && _save != SaveStep.None;

    private bool _chars, _charsPicking;
    private int _charsCursor, _charsSince;

    /// <summary>The Characters screen's words, as the installation holds them (schema 55).</summary>
    public RetailCatalog.CharsMenuText? CharsMenu { get; set; }

    /// <summary>
    /// The member whose model the Characters screen stands at its left (MenuCharModelMain), and the frames since it came;
    /// zero while no screen shows one.
    /// </summary>
    public int ModelCharacter => MenuOpen && _chars && !_charsPicking && _state != null && Members() is { Count: > 0 } members ? EtherUser(members) : 0;
    public int ModelFrames => _frame - _charsSince;

    /// <summary>The Tech Attacks screen's words, as the installation holds them (schema 52).</summary>
    public RetailCatalog.TechMenuText? TechMenu { get; set; }
    private int _etherMember, _etherCursor, _etherChoice, _etherTarget;

    /// <summary>What each of the retail main menu's entries does here, by its place.</summary>
    private static readonly string?[] EntryActions = { "items", "medica", "tech", "skills", "chars", "agws", "party", "umn", "options" };
    private static readonly (string Name, string Action, string Help)[] RetailConfigEntries =
    {
        ("Sound Output", "opt_sound", "Switch sound output during game to stereo or mono.\nDefault: Stereo"),
        ("Cursor Location Memory", "opt_cursor", "Remember cursor location.\nDefault: On"),
        ("Vibration", "opt_vib", "Set vibration On/Off.\nDefault: On"),
        ("Radar Display", "opt_radar", "Set radar display On/Off.\nDefault: On"),
        ("Monitor Settings", "settings", "Adjust game display position on TV monitor."),
        ("Default Settings", "opt_default", "Return to default settings."),
        ("Save", "save", "Save data."),
        ("Load", "load", "Load data."),
        ("Mini-games", "minigames", "Play unlocked mini-games."),
        ("Title", "title", "Return to Title screen."),
    };
    private static readonly (string Name, string Action)[] GameEntries =
        { ("Casino Poker", "poker"), ("Xenocard", "xenocard"), ("A.G.W.S. Arena", "arena"), ("Casino Slots", "slots") };

    public FieldMenuSession(IUIOverlay? overlay = null)
    {
        _overlay = overlay;
        if (_overlay != null) _overlay.ActionPressed += OnAction;
    }

    public bool MenuOpen { get; private set; }
    public bool ShopOpen { get; private set; }
    public bool AnyOpen => MenuOpen || ShopOpen;
    public string Status => _status;

    public event Action? Closed;
    public event Action? ConfirmSoundRequested;
    public event Action? CursorSoundRequested;
    public event Action? CancelSoundRequested;
    public event Action? RefuseSoundRequested;
    public event Func<int, bool>? SaveRequested;
    public event Func<int, bool>? LoadRequested;
    public event Action? LoadCancelled;
    public event Action<string>? MinigameRequested;
    public event Action? SettingsRequested;
    public event Action? ReturnToTitleRequested;
    public event Action<int>? EvsReturnRequested;
    public event Action<int, int>? EvsEnterRequested;
    public Func<int, string?>? EnemyName { get; set; }

    public void OpenMenu(GameState state, int placeId, string mapName = "", Func<int, bool>? hasPlace = null)
    {
        _state = state;
        _placeId = placeId;
        _mapName = mapName;
        _hasPlace = hasPlace;
        ShopOpen = false;
        MenuOpen = true;
        _minigamesView = false;
        _optionsView = false;
        _cursor = 0;
        _frame = 0;
        _status = "";
        _ether = EtherStep.None;
        _tech = TechStep.None;
        _items = ItemsStep.None;
        _skills = SkillsStep.None;
        _charsSub = CharsSubStep.None;
        _agwsView = false;
        _agwsSub = AgwsSubStep.List;
        _partyView = false;
        _umnMenuView = false;
        _umnDbView = false;
        _umnDbSub = 0;
        _umnPluginsView = false;
        _umnEvsView = false;
        _chars = false;
        _save = SaveStep.None;
        _mail = null;
        RefreshMenu();
    }

    private bool _saveLoading;
    private const int LoadingFrames = 48;

    /// <summary>Opens the Save screen, as a save point does: the menu's backdrop with the card to choose.</summary>
    public void OpenSave(GameState state, int placeId, string mapName = "")
    {
        OpenMenu(state, placeId, mapName);
        _saveLoading = false;
        _save = SaveStep.Card;
        _saveCard = 0;
        _saveIn = 0;
    }

    /// <summary>Opens the retail 15-slot Memory Card Load screen (from Title Continue or Options -> Load).</summary>
    public void OpenLoad(GameState state, int placeId = 0, string mapName = "")
    {
        OpenMenu(state, placeId, mapName);
        _saveLoading = true;
        _save = SaveStep.Card;
        _saveCard = 0;
        _saveIn = 0;
    }

    /// <summary>Opens the U.M.N. on its mail screen with the newest mail in the box, as the script's mailExec does.</summary>
    public void OpenMail(GameState state, int placeId, string mapName = "")
    {
        if (state.MailBox.Count == 0 || Mails?.Invoke(state.MailBox[^1]) is not { } mail) return;
        OpenMenu(state, placeId, mapName);
        _mail = mail;
        _mailTop = 0;
        _folder = false;
        _umnCube = null;
        _talk = null;
        _talkClosing = false;
        RabbitPanel = ShionPanel = null;
        _umnEye = MailEye;
        _umnTurn = Vector3.Zero;
        RabbitAt = Vector3.Zero;
        RabbitTurn = 0f;
        RabbitSize = 0f;
        _mailFrom = 0;
        state.ReadMail(mail.Id);
    }

    /// <summary>The saved files in the slots, in order, then a new file in the first free slot while one is left.</summary>
    private void ListSaves()
    {
        _saveFiles.Clear();
        _saveReads++;
        int free = 0;
        for (int slot = 1; slot <= SaveSlots; slot++)
        {
            if (SaveHeaders?.Invoke(slot) is { } header) _saveFiles.Add((slot, header, header.Picture != null ? $"save_picture_{_saveReads}_{slot}" : ""));
            else if (free == 0) free = slot;
        }
        if (!_saveLoading && free > 0) _saveFiles.Add((free, null, ""));
        _saveCursor = Math.Clamp(_saveCursor, 0, Math.Max(0, _saveFiles.Count - 1));
    }

    public void CloseMenu()
    {
        if (!MenuOpen) return;
        MenuOpen = false;
        _overlay?.Hide();
        Closed?.Invoke();
    }

    public void OpenShop(GameState state, int shopId)
    {
        _state = state;
        _shopId = shopId;
        MenuOpen = false;
        ShopOpen = true;
        _shopCursor = 0;
        _shopMode = ShopMode.Buy;
        _shopCategory = 0;
        _shopQuantity = 1;
        _shopTuningSub = 0;
        _shopTuningAgws = 0;
        _shopConfirm = false;
        _shopConfirmYes = true;
        _frame = 0;
        _status = "";
        RefreshShop();
    }

    // Retail shop category names (SLUS_204.69 0x2c83e0..0x2c8458) mapped to shopdata.bin offsets & GetItemName kinds.
    private static readonly (string Name, int Offset, int Kind, int Slots)[] ShopCategories =
    {
        ("Items", 0x000, 0, 20),
        ("Character Weapons", 0x028, 1, 20),
        ("Character Accessories", 0x050, 3, 20),
        ("Character Ammo", 0x078, 2, 20),
        ("A.G.W.S. Weapons", 0x0a0, 1, 20),
        ("A.G.W.S. Accessories", 0x0c8, 3, 20),
        ("A.G.W.S. Ammo", 0x0f0, 2, 20),
        ("A.G.W.S.", 0x168, 4, 4),
    };

    private static readonly (string Title, string Help)[] AgwsTuningEntries =
    {
        ("FHP Restoration", "Restore A.G.W.S. FHP."),
        ("Buy Frame", "Buy an A.G.W.S. Frame."),
        ("Buy Generator", "Buy an A.G.W.S. Generator."),
    };

    /// <summary>True when the active shop carries frames (+0x118) or generators (+0x140) in <c>shopdata.bin</c> or A.G.W.S. are unlocked.</summary>
    public bool ShopHasAgwsTuning()
    {
        if (ShopData is { Length: >= 0x170 } data && _shopId >= 0 && (_shopId + 1) * 0x170 <= data.Length)
        {
            int shopBase = _shopId * 0x170;
            if (BitConverter.ToUInt16(data, shopBase + 0x118) != 0 || BitConverter.ToUInt16(data, shopBase + 0x140) != 0)
                return true;
        }
        return HasAgws();
    }

    /// <summary>Frame (offset +0x118) or generator (offset +0x140) part ids stocked by the active shop.</summary>
    public List<(int Id, string Name, int Price, string Stats)> ShopTuningParts(bool generator)
    {
        var list = new List<(int, string, int, string)>();
        if (_state?.Units == null || ShopData is not { Length: >= 0x170 } data || _shopId < 0 || (_shopId + 1) * 0x170 > data.Length)
            return list;
        int shopBase = _shopId * 0x170 + (generator ? 0x140 : 0x118);
        for (int i = 0; i < 20; i++)
        {
            int id = BitConverter.ToUInt16(data, shopBase + i * 2);
            if (id == 0) break;
            if (generator)
            {
                if (_state.Units.Engine(id) is not { } eng) continue;
                list.Add((id, $"Generator #{id}", eng.Price, $"STR+{eng.Strength}"));
            }
            else
            {
                if (_state.Units.Frame(id) is not { } frm) continue;
                list.Add((id, $"Frame #{id}", frm.Price, $"HP+{frm.Hp} VIT+{frm.Vitality} EDEF+{frm.EtherDefence}"));
            }
        }
        return list;
    }

    /// <summary>
    /// Stock of the active shop from <c>endou/shop/shopdata.bin</c> (MenuShopSortSet 0x2a36d0 / table 0x4c7738:
    /// 0x170 bytes per shop; +0x00 items, +0x28 weapons, +0x50 armor/acc, +0x78 bullets, +0xa0 AGWS weapons,
    /// +0xc8 AGWS acc, +0xf0 AGWS bullets, +0x168 AGWS units). Falls back to <see cref="DefaultShopStock"/>
    /// only when shop data is not loaded (e.g. headless unit tests without an install).
    /// </summary>
    public IReadOnlyList<ShopItem> ShopStock(int categoryFilter = -1)
    {
        int filter = categoryFilter >= 0 ? categoryFilter : _shopCategory;
        if (ShopData is not { Length: >= 0x170 } data || _shopId < 0 || (_shopId + 1) * 0x170 > data.Length)
            return DefaultShopStock;
        int shopBase = _shopId * 0x170;
        var stock = new List<ShopItem>();
        int start = filter is >= 1 and <= 8 ? filter - 1 : 0;
        int end = filter is >= 1 and <= 8 ? filter : ShopCategories.Length;
        for (int ci = start; ci < end; ci++)
        {
            var (_, off, kind, slots) = ShopCategories[ci];
            for (int i = 0; i < slots; i++)
            {
                int id = BitConverter.ToUInt16(data, shopBase + off + i * 2);
                if (id == 0) break;
                if (kind == 4)
                {
                    int agwsIdx = id >= 17 ? id - 16 : id;
                    string agwsName = agwsIdx > 0 && AgwsNames is { } ag && agwsIdx <= ag.Length && ag[agwsIdx - 1].Length > 0
                        ? ag[agwsIdx - 1]
                        : $"A.G.W.S. #{id}";
                    int price = _state?.Units?.Frame(_state.Units.AgwsDefaultFrame(id))?.Price ?? 4000;
                    stock.Add(new ShopItem(id, agwsName, Math.Max(1000, price * 5), kind));
                    continue;
                }
                string name = ItemName?.Invoke(kind, id) ?? "";
                if (name.Length == 0) continue;
                int buyPrice = RetailBuyPrice(kind, id);
                stock.Add(new ShopItem(id, name, buyPrice, kind));
            }
        }
        return stock.Count > 0 ? stock : (filter == 0 ? DefaultShopStock : stock);
    }

    private int RetailBuyPrice(int kind, int id)
    {
        var units = _state?.Units;
        if (units == null) return 0;
        return kind switch
        {
            0 => units.ItemPrice(id),
            1 => units.Weapon(id)?.Price ?? 0,
            2 => units.BulletPrice(id),
            3 => units.Accessory(id)?.Price ?? 0,
            _ => 0,
        };
    }

    public void MoveShopCursor(int step)
    {
        if (!ShopOpen || _state == null) return;
        if (_shopConfirm)
        {
            _shopConfirmYes = !_shopConfirmYes;
            CursorSoundRequested?.Invoke();
            return;
        }
        int count = _shopMode switch
        {
            ShopMode.Sell => SellableItems().Count,
            ShopMode.AgwsTuning => _shopTuningSub switch
            {
                0 => AgwsTuningEntries.Length,
                1 => UnlockedAgwsUnits().Count,
                2 => ShopTuningParts(generator: false).Count,
                3 => ShopTuningParts(generator: true).Count,
                _ => 0,
            },
            _ => ShopStock().Count,
        };
        if (count == 0) return;
        _shopCursor = ((_shopCursor + step) % count + count) % count;
        _shopQuantity = 1;
        CursorSoundRequested?.Invoke();
    }

    /// <summary>Handles Left/Right in the shop: toggles Yes/No or quantity when confirming, or switches Buy/Sell/Tuning mode.</summary>
    public void AdjustShopHorizontal(int delta)
    {
        if (!ShopOpen || _state == null) return;
        if (_shopConfirm)
        {
            _shopConfirmYes = !_shopConfirmYes;
            CursorSoundRequested?.Invoke();
            return;
        }
        if (_shopMode == ShopMode.Buy)
        {
            var stock = ShopStock();
            if (_shopCursor >= 0 && _shopCursor < stock.Count && stock[_shopCursor].Kind != 4)
            {
                int cost = Math.Max(1, stock[_shopCursor].Cost);
                int maxQty = Math.Clamp(_state.Gold / cost, 1, 99);
                int next = Math.Clamp(_shopQuantity + delta, 1, maxQty);
                if (next != _shopQuantity) { _shopQuantity = next; CursorSoundRequested?.Invoke(); return; }
            }
        }
        else if (_shopMode == ShopMode.Sell)
        {
            var sellable = SellableItems();
            if (_shopCursor >= 0 && _shopCursor < sellable.Count)
            {
                var (kind, id, _, _) = sellable[_shopCursor];
                int maxQty = Math.Clamp(_state.ItemCount(id, kind), 1, 99);
                int next = Math.Clamp(_shopQuantity + delta, 1, maxQty);
                if (next != _shopQuantity) { _shopQuantity = next; CursorSoundRequested?.Invoke(); return; }
            }
        }
        else if (_shopMode == ShopMode.AgwsTuning && _shopTuningSub is 2 or 3)
        {
            var unlocked = UnlockedAgwsUnits();
            if (unlocked.Count > 1)
            {
                _shopTuningAgws = ((_shopTuningAgws + delta) % unlocked.Count + unlocked.Count) % unlocked.Count;
                CursorSoundRequested?.Invoke();
                return;
            }
        }
        ToggleShopMode(delta);
    }

    /// <summary>Cycles retail shop category tabs (L1/R1) in Buy mode.</summary>
    public void CycleShopCategory(int delta)
    {
        if (!ShopOpen || _shopConfirm) return;
        if (_shopMode != ShopMode.Buy) { ToggleShopMode(delta); return; }
        int total = ShopCategories.Length + 1; // 0 = All, 1..8 = categories
        _shopCategory = ((_shopCategory + delta) % total + total) % total;
        _shopCursor = 0;
        _shopQuantity = 1;
        CursorSoundRequested?.Invoke();
    }

    public void ToggleShopMode(int delta = 1)
    {
        if (!ShopOpen) return;
        _shopConfirm = false;
        _shopQuantity = 1;
        _shopTuningSub = 0;
        int modes = ShopHasAgwsTuning() ? 3 : 2;
        _shopMode = (ShopMode)((((int)_shopMode + delta) % modes + modes) % modes);
        _shopCursor = 0;
        CursorSoundRequested?.Invoke();
    }

    public void ChooseShop()
    {
        if (!ShopOpen || _state == null) return;
        if (_shopMode == ShopMode.AgwsTuning && _shopTuningSub == 0)
        {
            if (_shopCursor == 0 && UnlockedAgwsUnits().Count == 0) { RefuseSoundRequested?.Invoke(); return; }
            if (_shopCursor == 1 && (UnlockedAgwsUnits().Count == 0 || ShopTuningParts(false).Count == 0)) { RefuseSoundRequested?.Invoke(); return; }
            if (_shopCursor == 2 && (UnlockedAgwsUnits().Count == 0 || ShopTuningParts(true).Count == 0)) { RefuseSoundRequested?.Invoke(); return; }
            _shopTuningSub = _shopCursor + 1;
            _shopCursor = 0;
            _shopTuningAgws = 0;
            ConfirmSoundRequested?.Invoke();
            return;
        }
        if (!_shopConfirm)
        {
            int count = _shopMode switch
            {
                ShopMode.Sell => SellableItems().Count,
                ShopMode.AgwsTuning => _shopTuningSub switch
                {
                    1 => UnlockedAgwsUnits().Count,
                    2 => ShopTuningParts(false).Count,
                    3 => ShopTuningParts(true).Count,
                    _ => 0,
                },
                _ => ShopStock().Count,
            };
            if (_shopCursor < 0 || _shopCursor >= count) { RefuseSoundRequested?.Invoke(); return; }
            _shopConfirm = true;
            _shopConfirmYes = true;
            ConfirmSoundRequested?.Invoke();
            return;
        }
        _shopConfirm = false;
        if (!_shopConfirmYes) { CancelSoundRequested?.Invoke(); return; }
        if (_shopMode == ShopMode.Sell)
        {
            var sellable = SellableItems();
            if (_shopCursor < sellable.Count)
            {
                var (kind, id, name, price) = sellable[_shopCursor];
                int qty = Math.Clamp(_shopQuantity, 1, Math.Max(1, _state.ItemCount(id, kind)));
                if (_state.RemoveItem(id, qty, kind))
                {
                    int total = price * qty;
                    _state.AddGold(total);
                    ConfirmSoundRequested?.Invoke();
                    _status = $"Sold {qty} unit(s) of {name} for {total} G.";
                    _shopQuantity = 1;
                    _shopCursor = Math.Clamp(_shopCursor, 0, Math.Max(0, SellableItems().Count - 1));
                }
            }
            else RefuseSoundRequested?.Invoke();
            return;
        }
        if (_shopMode == ShopMode.AgwsTuning)
        {
            var unlocked = UnlockedAgwsUnits();
            if (unlocked.Count == 0) { RefuseSoundRequested?.Invoke(); return; }
            int agwsUnit = unlocked[Math.Clamp(_shopTuningSub == 1 ? _shopCursor : _shopTuningAgws, 0, unlocked.Count - 1)];
            var loadout = _state.Agws(agwsUnit);
            if (_shopTuningSub == 1)
            {
                int cost = Math.Max(0, loadout.DamageHp);
                if (cost == 0) { _status = "FHP is already full."; RefuseSoundRequested?.Invoke(); return; }
                if (!_state.RemoveGold(cost)) { _status = "Not enough Gold."; RefuseSoundRequested?.Invoke(); return; }
                loadout.DamageHp = 0;
                ConfirmSoundRequested?.Invoke();
                _status = "FHP has been fully restored.";
                return;
            }
            bool gen = _shopTuningSub == 3;
            var parts = ShopTuningParts(gen);
            if (_shopCursor >= 0 && _shopCursor < parts.Count)
            {
                var (partId, partName, price, _) = parts[_shopCursor];
                if (!_state.RemoveGold(price)) { _status = "Not enough Gold."; RefuseSoundRequested?.Invoke(); return; }
                if (gen) loadout.EngineId = partId;
                else loadout.FrameId = partId;
                ConfirmSoundRequested?.Invoke();
                _status = $"{partName} purchased.";
                return;
            }
            RefuseSoundRequested?.Invoke();
            return;
        }
        if (!BuyShopItem(_shopCursor, _shopQuantity)) RefuseSoundRequested?.Invoke();
        else _shopQuantity = 1;
    }

    private List<(int Kind, int Id, string Name, int SellPrice)> SellableItems()
    {
        var list = new List<(int, int, string, int)>();
        if (_state == null) return list;
        foreach (var (kind, id, count) in _state.Inventory)
        {
            if (count <= 0 || kind is < 0 or > 3) continue;
            if (kind == 0 && _state.Units?.ItemNoSale(id) == true) continue;
            if (kind == 1 && _state.Units?.WeaponNoSale(id) == true) continue;
            if (kind == 3 && _state.Units?.AccessoryNoSale(id) == true) continue;
            string name = ItemName?.Invoke(kind, id) ?? "";
            if (name.Length == 0) continue;
            int buy = RetailBuyPrice(kind, id);
            if (buy <= 0 && kind == 0)
                foreach (var s in DefaultShopStock) if (s.Id == id) { buy = s.Cost; break; }
            int price = Math.Max(1, buy / 2);
            list.Add((kind, id, name, price));
        }
        return list;
    }

    public void CloseShop()
    {
        if (!ShopOpen) return;
        if (_shopConfirm) { _shopConfirm = false; CancelSoundRequested?.Invoke(); return; }
        if (_shopMode == ShopMode.AgwsTuning && _shopTuningSub != 0) { _shopTuningSub = 0; _shopCursor = 0; CancelSoundRequested?.Invoke(); return; }
        ShopOpen = false;
        _overlay?.Hide();
        Closed?.Invoke();
    }

    public void CloseAll()
    {
        bool wasOpen = AnyOpen;
        MenuOpen = false;
        ShopOpen = false;
        _overlay?.Hide();
        if (wasOpen) Closed?.Invoke();
    }

    public bool HealOrRestore()
    {
        if (_state == null) return false;
        int targetId = _state.LeaderMember;
        var v = _state.Vitals(targetId);
        if (v.Hp >= v.MaxHp)
        {
            foreach (var m in _state.PartyMembers)
                if (m.Character > 0 && _state.Vitals(m.Character).Hp < _state.Vitals(m.Character).MaxHp)
                { v = _state.Vitals(m.Character); break; }
        }
        if (v.Hp < v.MaxHp)
        {
            if (_state.RemoveItem(1, 1)) { v.Hp = Math.Min(v.MaxHp, v.Hp + 60); _status = $"Used Med Kit S on {v.Name}."; }
            else if (_state.RemoveItem(2, 1)) { v.Hp = Math.Min(v.MaxHp, v.Hp + 150); _status = $"Used Med Kit M on {v.Name}."; }
            else if (_state.RemoveItem(6, 1)) { v.Hp = Math.Min(v.MaxHp, v.Hp + 350); _status = $"Used Med Kit L on {v.Name}."; }
            else { _status = "No Med Kits in inventory."; RefreshMenu(); return false; }
        }
        else if (v.Ep < v.MaxEp)
        {
            if (_state.RemoveItem(3, 1)) { v.Ep = Math.Min(v.MaxEp, v.Ep + 30); _status = $"Used Ether Pack S on {v.Name}."; }
            else if (_state.RemoveItem(7, 1)) { v.Ep = Math.Min(v.MaxEp, v.Ep + 80); _status = $"Used Ether Pack M on {v.Name}."; }
            else { _status = "No Ether Packs in inventory."; RefreshMenu(); return false; }
        }
        else
        {
            _status = "Party is already at full HP and EP.";
            RefreshMenu();
            return false;
        }
        ConfirmSoundRequested?.Invoke();
        RefreshMenu();
        return true;
    }

    /// <summary>
    /// The square button: on the Characters screen's first step it makes the member the cursor stands on the party's
    /// leader. Elsewhere it does nothing.
    /// </summary>
    public void Square()
    {
        if (!MenuOpen || _state == null || Members() is not { Count: > 0 } members) return;
        int member = _partyView && _partyCursor < members.Count
            ? members[_partyCursor]
            : _chars && _charsPicking ? EtherUser(members) : 0;
        if (member <= 0 || member == _state.LeaderMember) return;
        _state.Leader = GameState.LeaderNumber(member);
        ConfirmSoundRequested?.Invoke();
        RefreshMenu();
    }

    public bool SwitchLeader()
    {
        if (_state == null) return false;
        var members = new List<int>();
        foreach (var m in _state.PartyMembers)
            if (m.Character > 0 && !members.Contains(m.Character)) members.Add(m.Character);
        if (members.Count < 2)
        {
            _status = "No other party members available.";
            RefreshMenu();
            return false;
        }
        int current = _state.Leader > 0 ? _state.LeaderMember : members[0];
        int nextIndex = (members.IndexOf(current) + 1) % members.Count;
        _state.Leader = GameState.LeaderNumber(members[nextIndex]);
        ConfirmSoundRequested?.Invoke();
        _status = $"Leader: {_state.Vitals(members[nextIndex]).Name}";
        RefreshMenu();
        return true;
    }

    /// <summary>The members the menus show, by character number: the party's first three.</summary>
    private List<int> Members() => _state?.PartyMembers.Where(slot => slot.Character > 0).Select(slot => slot.Character).Take(3).ToList() ?? new List<int>();

    /// <summary>The evolutions of the ether the Use E.Pts list's cursor is on.</summary>
    private IReadOnlyList<int> Evolutions()
    {
        if (_state == null || EtherTree == null || Members() is not { Count: > 0 } members) return Array.Empty<int>();
        var ethers = _state.Vitals(EtherUser(members)).Ethers;
        return _etherChoice < ethers.Count ? EtherTree.Evolutions(ethers[_etherChoice]) : Array.Empty<int>();
    }

    /// <summary>The member the Ether screen is about.</summary>
    private int EtherUser(List<int> members) => members[Math.Clamp(_etherMember, 0, members.Count - 1)];

    /// <summary>
    /// Casts ether <paramref name="ether"/> of <paramref name="user"/>'s on <paramref name="target"/>, as the Ether
    /// screen's Use does (calcUseEtherMenu): only an ether that restores HP, on a living member short of its HP, for what
    /// its technique takes (calcTakeEpGet), restoring the user's ether attack × the technique's power (calcDmg's kind 1).
    /// </summary>
    public bool CastEther(int user, int ether, int target)
    {
        if (_state?.Units is not { } table) return false;
        var caster = _state.Vitals(user);
        var healed = _state.Vitals(target);
        int technique = table.EtherTechnique(ether), cost = table.EpCost(technique);
        if (!table.Restores(technique) || caster.Ep < cost || healed.Hp <= 0 || healed.Hp >= healed.MaxHp) return false;
        caster.Ep -= cost;
        healed.Hp = Math.Min(healed.MaxHp, healed.Hp + caster.EtherAttack * table.Power(technique));
        ConfirmSoundRequested?.Invoke();
        return true;
    }

    /// <summary>Turns the Ether screen to the previous (−1) or next (1) member, round the party, as L1 and R1 do.</summary>
    public void TurnMember(int step)
    {
        if (MenuOpen && _items == ItemsStep.List)
        {
            _itemsTab = ((_itemsTab + step) % ItemTabs.Length + ItemTabs.Length) % ItemTabs.Length;
            _itemsCursor = 0;
            CursorSoundRequested?.Invoke();
            return;
        }
        int count = Members().Count;
        if (!MenuOpen || !(_ether is EtherStep.Pick or EtherStep.Menu or EtherStep.List || _tech is TechStep.Menu or TechStep.List || _skills == SkillsStep.Menu || _chars) || count == 0) return;
        if (_chars) _charsSince = _frame;
        _etherMember = ((_etherMember + step) % count + count) % count;
        _etherChoice = 0;
        _techChoice = 0;
    }

    public bool SpendUpgradePoints()
    {
        if (_state == null) return false;
        int leader = _state.LeaderMember;
        var v = _state.Vitals(leader);
        if (v.SpendTechUpgrade()) { ConfirmSoundRequested?.Invoke(); _status = $"{v.Name} Tech Rank -> {v.TechRank} (ATK +2)!"; }
        else if (v.SpendEtherUpgrade()) { ConfirmSoundRequested?.Invoke(); _status = $"{v.Name} Max EP -> {v.MaxEp}!"; }
        else if (v.SpendSkillUpgrade()) { ConfirmSoundRequested?.Invoke(); _status = $"{v.Name} Max HP -> {v.MaxHp}, DEF +2!"; }
        else { _status = "Need 20 T.Pts, E.Pts, or S.Pts to upgrade."; RefreshMenu(); return false; }
        RefreshMenu();
        return true;
    }

    public bool EquipUpgrade()
    {
        if (_state == null) return false;
        int leader = _state.LeaderMember;
        var v = _state.Vitals(leader);
        if (!_state.RemoveGold(100)) { _status = "Need 100 G for equipment upgrade."; RefreshMenu(); return false; }
        v.WeaponBonus += 4;
        v.ArmorBonus += 3;
        v.Weapon = $"Mk.{v.WeaponBonus / 4 + 1} Frame";
        v.Armor = $"Mk.{v.ArmorBonus / 3 + 1} Vest";
        ConfirmSoundRequested?.Invoke();
        _status = $"Upgraded {v.Name}: {v.Weapon} (+{v.WeaponBonus} ATK), {v.Armor} (+{v.ArmorBonus} DEF).";
        RefreshMenu();
        return true;
    }

    public bool BuyShopItem(int index, int quantity = 1)
    {
        var stock = ShopStock();
        if (_state == null || index < 0 || index >= stock.Count) return false;
        var item = stock[index];
        int qty = item.Kind == 4 ? 1 : Math.Clamp(quantity, 1, 99);
        int totalCost = item.Cost * qty;
        if (_state.RemoveGold(totalCost))
        {
            if (item.Kind == 4)
            {
                _state.SetTakeAgws(item.Id, true);
                ConfirmSoundRequested?.Invoke();
                _status = $"{item.Name} purchased.";
            }
            else
            {
                _state.AddItem(item.Id, qty, item.Kind);
                ConfirmSoundRequested?.Invoke();
                _status = $"{qty} unit(s) of {item.Name} purchased (owned: {_state.ItemCount(item.Id, item.Kind)}).";
            }
            RefreshShop();
            return true;
        }
        _status = "Not enough Gold.";
        RefreshShop();
        return false;
    }

    private void OnAction(string id)
    {
        if (ShopOpen)
        {
            if (id == "shop_close")
            {
                ConfirmSoundRequested?.Invoke();
                CloseShop();
            }
            else if (id.StartsWith("shop_", StringComparison.Ordinal) && int.TryParse(id[5..], out int index))
            {
                BuyShopItem(index);
            }
            return;
        }
        if (!MenuOpen || _state == null) return;
        switch (id)
        {
            case "resume":
                ConfirmSoundRequested?.Invoke();
                CloseMenu();
                break;
            case "items":
                ConfirmSoundRequested?.Invoke();
                _items = ItemsStep.List;
                _itemsCursor = 0;
                _itemsTarget = 0;
                break;
            case "heal": HealOrRestore(); break;
            case "skills":
                if (Members().Count == 0) break;
                ConfirmSoundRequested?.Invoke();
                _skills = SkillsStep.Menu;
                _skillsCursor = 0;
                _etherMember = Math.Max(0, Members().IndexOf(_state.LeaderMember));
                break;
            case "agws":
                if (Members().Count == 0) break;
                ConfirmSoundRequested?.Invoke();
                _agwsView = true;
                _agwsCursor = 0;
                break;
            case "party":
                if (Members().Count == 0) break;
                ConfirmSoundRequested?.Invoke();
                _partyView = true;
                _partyCursor = 0;
                _partySwap = -1;
                break;
            case "leader": SwitchLeader(); break;
            case "medica":
                if (EtherMenu == null || Members().Count == 0) break;
                ConfirmSoundRequested?.Invoke();
                // The screen first asks which member (MenuEtherInfoMain, longplay 1986 s), the leader's window marked.
                _ether = EtherStep.Pick;
                _etherCursor = 0;
                _etherMember = Math.Max(0, Members().IndexOf(_state.LeaderMember));
                break;
            case "chars":
                if (CharsMenu == null || Members().Count == 0) break;
                ConfirmSoundRequested?.Invoke();
                // The screen first asks which member (longplay 1602 s), the leader's window marked.
                _chars = true;
                _charsPicking = true;
                _charsCursor = 0;
                _charsSince = _frame;
                _etherMember = Math.Max(0, Members().IndexOf(_state.LeaderMember));
                break;
            case "tech":
                if (TechMenu == null || Members().Count == 0) break;
                ConfirmSoundRequested?.Invoke();
                _tech = TechStep.Menu;
                _techCursor = 1;
                _etherMember = Math.Max(0, Members().IndexOf(_state.LeaderMember));
                break;
            case "train": SpendUpgradePoints(); break;
            case "equip": EquipUpgrade(); break;
            case "umn":
                ConfirmSoundRequested?.Invoke();
                _umnMenuView = true;
                _umnMenuCursor = 0;
                break;
            case "save":
                if (_state.MenuLocked) { _status = "Saving is locked here."; RefreshMenu(); break; }
                ConfirmSoundRequested?.Invoke();
                SaveRequested?.Invoke(_activeSaveSlot);
                _status = $"Saved to Slot {_activeSaveSlot}.";
                _activeSaveSlot = _activeSaveSlot % 3 + 1;
                RefreshMenu();
                break;
            case "load":
                if (SaveMenu != null)
                {
                    ConfirmSoundRequested?.Invoke();
                    _saveLoading = true;
                    _save = SaveStep.Card;
                    _saveCard = 0;
                    _saveIn = _frame;
                    break;
                }
                if (LoadRequested?.Invoke(_activeLoadSlot) == true)
                {
                    ConfirmSoundRequested?.Invoke();
                    CloseMenu();
                    return;
                }
                _status = $"Slot {_activeLoadSlot} is empty.";
                _activeLoadSlot = _activeLoadSlot % 3 + 1;
                RefreshMenu();
                break;
            case "minigames":
                ConfirmSoundRequested?.Invoke();
                _minigamesView = true;
                _cursor = 0;
                RefreshMenu();
                break;
            case "options":
                ConfirmSoundRequested?.Invoke();
                _optionsView = true;
                _cursor = 0;
                _status = "";
                break;
            case "menu_back":
                ConfirmSoundRequested?.Invoke();
                _minigamesView = false;
                RefreshMenu();
                break;
            case "poker":
            case "xenocard":
            case "arena":
            case "slots":
                ConfirmSoundRequested?.Invoke();
                CloseMenu();
                MinigameRequested?.Invoke(id);
                break;
            case "opt_sound":
                _state.SoundStereo = !_state.SoundStereo;
                ConfirmSoundRequested?.Invoke();
                break;
            case "opt_cursor":
                _state.CursorMemory = !_state.CursorMemory;
                ConfirmSoundRequested?.Invoke();
                break;
            case "opt_vib":
                _state.Vibration = !_state.Vibration;
                ConfirmSoundRequested?.Invoke();
                break;
            case "opt_radar":
                _state.RadarDisplay = !_state.RadarDisplay;
                ConfirmSoundRequested?.Invoke();
                break;
            case "opt_default":
                _state.SoundStereo = true;
                _state.CursorMemory = true;
                _state.Vibration = true;
                _state.RadarDisplay = true;
                ConfirmSoundRequested?.Invoke();
                break;
            case "settings":
                ConfirmSoundRequested?.Invoke();
                SettingsRequested?.Invoke();
                break;
            case "title":
                ConfirmSoundRequested?.Invoke();
                CloseMenu();
                ReturnToTitleRequested?.Invoke();
                break;
        }
    }

    private bool HasAgws() => _state != null && _state.TakeAgws != 0;

    /// <summary>The list the cursor stands in: the main menu's entries, the game options or the mini-games.</summary>
    private (string Name, string? Action)[] CurrentList()
    {
        if (_minigamesView) return Array.ConvertAll(GameEntries, entry => (entry.Name, (string?)entry.Action));
        if (_optionsView)
        {
            var opts = new (string, string?)[RetailConfigEntries.Length];
            for (int i = 0; i < RetailConfigEntries.Length; i++)
            {
                var (name, action, _) = RetailConfigEntries[i];
                string label = action switch
                {
                    "opt_sound" => $"{name}: {(_state?.SoundStereo != false ? "Stereo" : "Mono")}",
                    "opt_cursor" => $"{name}: {(_state?.CursorMemory != false ? "On" : "Off")}",
                    "opt_vib" => $"{name}: {(_state?.Vibration != false ? "On" : "Off")}",
                    "opt_radar" => $"{name}: {(_state?.RadarDisplay != false ? "On" : "Off")}",
                    _ => name,
                };
                opts[i] = (label, action);
            }
            return opts;
        }
        var list = new (string, string?)[Entries.Length];
        for (int index = 0; index < list.Length; index++)
        {
            string? action = index < EntryActions.Length ? EntryActions[index] : null;
            if (action == "agws" && !HasAgws()) action = null;
            list[index] = (Entries[index].Name, action);
        }
        return list;
    }

    /// <summary>Moves the cursor <paramref name="step"/> entries, round the list.</summary>
    public void MoveCursor(int step)
    {
        if (_folder && _state != null)
        {
            int next = Math.Clamp(_folderCursor + step, 0, Math.Max(0, _state.MailBox.Count - 1));
            if (next != _folderCursor) CursorSoundRequested?.Invoke();
            _folderCursor = next;
            return;
        }
        if (_mail != null)
        {
            int next = Math.Clamp(_mailTop + step, 0, Math.Max(0, MailLines(_mail).Count - MailRows));
            if (next != _mailTop) CursorSoundRequested?.Invoke();
            _mailTop = next;
            return;
        }
        if (_save != SaveStep.None)
        {
            // The card list skips the second card, which the game never uses; the question flips between its answers.
            if (_save == SaveStep.Card) { _saveCard = _saveCard == 0 ? 2 : 0; CursorSoundRequested?.Invoke(); }
            else if (_save == SaveStep.Files && _saveFiles.Count > 0) { _saveCursor = ((_saveCursor + step) % _saveFiles.Count + _saveFiles.Count) % _saveFiles.Count; CursorSoundRequested?.Invoke(); }
            else if (_save == SaveStep.Confirm) { _saveYes = !_saveYes; CursorSoundRequested?.Invoke(); }
            return;
        }
        if (_items != ItemsStep.None && _state != null)
        {
            int c = _items == ItemsStep.List ? OwnedItems().Count : Members().Count;
            if (c > 0)
            {
                if (_items == ItemsStep.List) _itemsCursor = ((_itemsCursor + step) % c + c) % c;
                else _itemsTarget = ((_itemsTarget + step) % c + c) % c;
                CursorSoundRequested?.Invoke();
            }
            return;
        }
        if (_skills != SkillsStep.None && _state != null)
        {
            var v = _state.Vitals(EtherUser(Members()));
            int c = _skills switch { SkillsStep.Menu => 2, SkillsStep.Extract => 3, _ => Math.Max(3, v.ExtractedSkills.Count) };
            if (c > 0)
            {
                if (_skills == SkillsStep.Menu) _skillsCursor = ((_skillsCursor + step) % c + c) % c;
                else if (_skills == SkillsStep.Extract) _skillsSlot = ((_skillsSlot + step) % c + c) % c;
                else _skillsPick = ((_skillsPick + step) % c + c) % c;
                CursorSoundRequested?.Invoke();
            }
            return;
        }
        if (_agwsView)
        {
            int c = _agwsSub switch
            {
                AgwsSubStep.List => Math.Max(1, UnlockedAgwsUnits().Count),
                AgwsSubStep.Menu => AgwsMenuEntries.Length,
                AgwsSubStep.EquipSlot or AgwsSubStep.UnequipSlot => AgwsSlotNames.Length,
                AgwsSubStep.EquipPick => AgwsEquippableForSlot(_agwsSlotCursor).Count,
                AgwsSubStep.Pilot => Members().Count + 1, // members + "Remove pilot"
                _ => 0,
            };
            if (c > 0)
            {
                if (_agwsSub == AgwsSubStep.List) _agwsCursor = ((_agwsCursor + step) % c + c) % c;
                else if (_agwsSub == AgwsSubStep.Menu) _agwsSubCursor = ((_agwsSubCursor + step) % c + c) % c;
                else if (_agwsSub is AgwsSubStep.EquipSlot or AgwsSubStep.UnequipSlot) _agwsSlotCursor = ((_agwsSlotCursor + step) % c + c) % c;
                else _agwsPickCursor = ((_agwsPickCursor + step) % c + c) % c;
                CursorSoundRequested?.Invoke();
            }
            return;
        }
        if (_partyView)
        {
            int c = Members().Count;
            if (c > 0) { _partyCursor = ((_partyCursor + step) % c + c) % c; CursorSoundRequested?.Invoke(); }
            return;
        }
        if (_umnMenuView)
        {
            if (_umnPluginsView)
                _umnPluginsCursor = ((_umnPluginsCursor + step) % 6 + 6) % 6;
            else if (_umnEvsView)
            {
                int c = _state?.EvsReturn != null ? EvsStages.Length + 1 : EvsStages.Length;
                _umnEvsCursor = ((_umnEvsCursor + step) % c + c) % c;
            }
            else if (_umnDbView && _state != null)
            {
                if (_umnDbSub == 0)
                    _umnDbCursor = ((_umnDbCursor + step) % UmnDatabaseEntries.Length + UmnDatabaseEntries.Length) % UmnDatabaseEntries.Length;
                else
                {
                    int c = _umnDbSub == 1 ? Math.Max(1, _state.EncounteredUnits.Count) : Math.Max(1, _state.EtherTecIds.Count);
                    _umnDbCursor = ((_umnDbCursor + step) % c + c) % c;
                }
            }
            else
                _umnMenuCursor = ((_umnMenuCursor + step) % 4 + 4) % 4;
            CursorSoundRequested?.Invoke();
            return;
        }
        if (_chars && !_charsPicking && _charsSub != CharsSubStep.None)
        {
            if (_charsSub == CharsSubStep.EquipPick && _state != null)
            {
                var v = _state.Vitals(EtherUser(Members()));
                int c = EquippableForSlot(v, _charsSubCursor).Count;
                if (c > 0) _equipPickCursor = ((_equipPickCursor + step) % c + c) % c;
            }
            else
            {
                int c = _charsSub == CharsSubStep.Equip ? 5 : 8;
                _charsSubCursor = ((_charsSubCursor + step) % c + c) % c;
            }
            CursorSoundRequested?.Invoke();
            return;
        }
        if (_chars && _charsPicking)
        {
            TurnMember(step);
            CursorSoundRequested?.Invoke();
            return;
        }
        if (_chars)
        {
            int entries = CharsMenu?.Entries.Length ?? 0;
            if (entries > 0) { _charsCursor = ((_charsCursor + step) % entries + entries) % entries; CursorSoundRequested?.Invoke(); }
            return;
        }
        if (_tech != TechStep.None && _state != null)
        {
            int Wrap(int at, int count) => count == 0 ? 0 : ((at + step) % count + count) % count;
            if (_tech == TechStep.Menu) _techCursor = Wrap(_techCursor, TechMenu?.Entries.Length ?? 0);
            else if (_tech == TechStep.List) _techChoice = Wrap(_techChoice, _state.Vitals(EtherUser(Members())).TechAttacks.Count);
            else if (_tech == TechStep.Rows) _techRow = Wrap(_techRow, 3);
            else if (_tech == TechStep.Confirm) _techYes = !_techYes;
            else if (_tech == TechStep.Slots) _techSlot = Wrap(_techSlot, Slots.Length);
            else if (_tech == TechStep.Pick) { _techPick = Wrap(_techPick, _state.Vitals(EtherUser(Members())).TechAttacks.Count); _techRefusal = ""; }
            CursorSoundRequested?.Invoke();
            return;
        }
        if (_ether != EtherStep.None && _state != null)
        {
            var members = Members();
            int Wrap(int at, int count) => count == 0 ? 0 : ((at + step) % count + count) % count;
            if (_ether == EtherStep.Pick) { TurnMember(step); CursorSoundRequested?.Invoke(); return; }
            if (_ether == EtherStep.Menu) _etherCursor = Wrap(_etherCursor, EtherMenu?.Entries.Length ?? 0);
            else if (_ether is EtherStep.List or EtherStep.Points or EtherStep.Set) _etherChoice = Wrap(_etherChoice, _state.Vitals(EtherUser(members)).Ethers.Count);
            else if (_ether == EtherStep.PointsMenu) _pointsCursor = Wrap(_pointsCursor, EtherMenu?.PointEntries.Length ?? 0);
            else if (_ether == EtherStep.Evolve) _evolveChoice = Wrap(_evolveChoice, Evolutions().Count);
            else _etherTarget = Wrap(_etherTarget, members.Count);
            _pointsRefusal = "";
            CursorSoundRequested?.Invoke();
            return;
        }
        int count = CurrentList().Length;
        if (!MenuOpen || count == 0) return;
        _cursor = ((_cursor + step) % count + count) % count;
        _status = "";
        CursorSoundRequested?.Invoke();
    }

    /// <summary>Whether the talk's last page is done and its close-ups are shutting.</summary>
    private bool _talkClosing;

    /// <summary>
    /// Ends the talk: the U.M.N. goes back to the mail (UmnProcuratorMail again): the camera to the mail's place, the
    /// Procurator fading in again as it grows back to its size, and the page opening at its top.
    /// </summary>
    private void EndTalk()
    {
        _talk = null;
        _talkClosing = false;
        _umnEye = MailEye;
        _umnTurn = Vector3.Zero;
        _mailTop = 0;
        _mailFrom = _frame;
        RabbitPanel = ShionPanel = null;
    }

    /// <summary>Chooses the entry under the cursor.</summary>
    public void Choose()
    {
        // The talk turns its page on the circle once the page is typed (UmnManzaiControl); after its last it is over.
        if (_talk != null && _mail != null)
        {
            if (_talkClosing || _talkTyped < Letters(_talk[_talkPage].Text)) return;
            if (_talkPage + 1 < _talk.Count) { _talkPage++; _talkTyped = 0; return; }
            // After its last page the close-ups shut (their state 10) before the talk is over.
            _talkClosing = true;
            if (RabbitPanel == null) EndTalk();
            return;
        }
        // The folder's circle opens the mail under its cursor, and marks it read.
        if (_folder && _state != null)
        {
            if (_folderCursor < _state.MailBox.Count && Mails?.Invoke(_state.MailBox[^(_folderCursor + 1)]) is { } chosen)
            {
                _mail = chosen;
                _mailTop = 0;
                _folder = false;
                _mailFrom = _frame;
                _state.ReadMail(chosen.Id);
            }
            return;
        }
        // Reading an open mail: Circle downloads a pending attachment (OV02.OVL UmnMailAttachSet).
        if (_mail != null && _state != null)
        {
            if (_state.DownloadMailAttachment(_mail.Id))
            {
                ConfirmSoundRequested?.Invoke();
                _status = "Attachment downloaded.";
            }
            else RefuseSoundRequested?.Invoke();
            return;
        }
        if (MenuOpen && _save != SaveStep.None)
        {
            switch (_save)
            {
                case SaveStep.Card when _saveCard == 2:
                    ConfirmSoundRequested?.Invoke();
                    bool wasLoading = _saveLoading;
                    CloseMenu();
                    if (wasLoading) LoadCancelled?.Invoke();
                    break;
                case SaveStep.Card:
                    ConfirmSoundRequested?.Invoke();
                    _save = SaveStep.Checking;
                    _saveSince = _frame;
                    break;
                case SaveStep.Files when _saveFiles.Count > 0:
                    ConfirmSoundRequested?.Invoke();
                    _save = SaveStep.Confirm;
                    _saveYes = false;
                    _saveIn = _frame;
                    break;
                case SaveStep.Files:
                    RefuseSoundRequested?.Invoke();
                    break;
                case SaveStep.Confirm:
                    ConfirmSoundRequested?.Invoke();
                    if (_saveYes) { _save = SaveStep.Saving; _saveSince = _frame; }
                    else _save = SaveStep.Files;
                    break;
                case SaveStep.Done:
                    ConfirmSoundRequested?.Invoke();
                    _save = SaveStep.Card;
                    _saveIn = _frame;
                    break;
            }
            return;
        }
        if (MenuOpen && _items != ItemsStep.None && _state != null)
        {
            var owned = OwnedItems();
            if (_items == ItemsStep.List)
            {
                if (_itemsTab == 0 && _itemsCursor < owned.Count && (_state.Units?.ItemMenuUse(owned[_itemsCursor].Id) ?? 0) is 1 or 2)
                {
                    ConfirmSoundRequested?.Invoke();
                    _items = ItemsStep.Target;
                    _itemsTarget = 0;
                }
                else RefuseSoundRequested?.Invoke();
            }
            else if (_items == ItemsStep.Target && _itemsCursor < owned.Count)
            {
                int itemId = owned[_itemsCursor].Id;
                var members = Members();
                int useMode = _state.Units?.ItemMenuUse(itemId) ?? 0;
                if (_itemsTarget < members.Count && _state.Units?.Item(itemId) is { } use && _state.RemoveItem(itemId, 1))
                {
                    void Apply(GameState.CharacterVitals v)
                    {
                        if ((use.Flags & 0x8) != 0 && v.Hp <= 0) v.Hp = Math.Max(1, v.MaxHp * use.Amount / 20);
                        if ((use.Flags & 0x1) != 0 && v.Hp > 0) v.Hp = Math.Min(v.MaxHp, v.Hp + 50 * use.Amount);
                        if ((use.Flags & 0x2) != 0) v.Ep = Math.Min(v.MaxEp, v.Ep + 10 * use.Amount);
                    }
                    if (useMode == 2) { foreach (int m in members) Apply(_state.Vitals(m)); }
                    else Apply(_state.Vitals(members[_itemsTarget]));
                    ConfirmSoundRequested?.Invoke();
                    _items = ItemsStep.List;
                    _itemsCursor = Math.Clamp(_itemsCursor, 0, Math.Max(0, OwnedItems().Count - 1));
                }
                else RefuseSoundRequested?.Invoke();
            }
            return;
        }
        if (MenuOpen && _skills != SkillsStep.None && _state != null)
        {
            var v = _state.Vitals(EtherUser(Members()));
            if (_skills == SkillsStep.Menu)
            {
                ConfirmSoundRequested?.Invoke();
                _skills = _skillsCursor == 0 ? SkillsStep.Extract : SkillsStep.Set;
                _skillsSlot = 0;
                _skillsPick = 0;
            }
            else if (_skills == SkillsStep.Extract)
            {
                int acc = _skillsSlot < 3 ? v.Accessories[_skillsSlot] : 0;
                int sk = acc > 0 && _state.Units != null ? _state.Units.AccessorySkill(acc) : 0;
                int extractCost = SkillExtractCost(sk);
                if (sk > 0 && !v.ExtractedSkills.Contains(sk) && v.SkillPoints >= extractCost)
                {
                    v.SkillPoints -= extractCost;
                    v.ExtractedSkills.Add(sk);
                    ConfirmSoundRequested?.Invoke();
                }
                else RefuseSoundRequested?.Invoke();
            }
            else if (_skills == SkillsStep.Set)
            {
                if (_skillsPick < v.ExtractedSkills.Count)
                {
                    int sk = v.ExtractedSkills[_skillsPick];
                    int existing = Array.IndexOf(v.EquippedSkills, sk);
                    if (existing >= 0) v.EquippedSkills[existing] = 0;
                    else
                    {
                        int free = Array.IndexOf(v.EquippedSkills, 0);
                        v.EquippedSkills[free >= 0 ? free : 0] = sk;
                    }
                    ConfirmSoundRequested?.Invoke();
                }
                else RefuseSoundRequested?.Invoke();
            }
            return;
        }
        if (MenuOpen && _agwsView && _state != null)
        {
            var unlocked = UnlockedAgwsUnits();
            if (unlocked.Count == 0) { RefuseSoundRequested?.Invoke(); return; }
            int unitId = unlocked[Math.Clamp(_agwsCursor, 0, unlocked.Count - 1)];
            var loadout = _state.Agws(unitId);
            if (_agwsSub == AgwsSubStep.List)
            {
                ConfirmSoundRequested?.Invoke();
                _agwsSub = AgwsSubStep.Menu;
                _agwsSubCursor = 0;
            }
            else if (_agwsSub == AgwsSubStep.Menu)
            {
                if (_agwsSubCursor == 0) { ConfirmSoundRequested?.Invoke(); _agwsSub = AgwsSubStep.EquipSlot; _agwsSlotCursor = 0; }
                else if (_agwsSubCursor == 1) { ConfirmSoundRequested?.Invoke(); _agwsSub = AgwsSubStep.UnequipSlot; _agwsSlotCursor = 0; }
                else if (_agwsSubCursor == 2) { ConfirmSoundRequested?.Invoke(); _agwsSub = AgwsSubStep.Pilot; _agwsPickCursor = 0; }
                else { CancelSoundRequested?.Invoke(); _agwsSub = AgwsSubStep.List; }
            }
            else if (_agwsSub == AgwsSubStep.EquipSlot)
            {
                ConfirmSoundRequested?.Invoke();
                _agwsSub = AgwsSubStep.EquipPick;
                _agwsPickCursor = 0;
            }
            else if (_agwsSub == AgwsSubStep.EquipPick)
            {
                var choices = AgwsEquippableForSlot(_agwsSlotCursor);
                if (_agwsPickCursor >= 0 && _agwsPickCursor < choices.Count)
                {
                    var (kind, id, _) = choices[_agwsPickCursor];
                    if (_agwsSlotCursor < 6)
                    {
                        int prev = loadout.Weapons[_agwsSlotCursor];
                        if (prev > 0) _state.AddItem(prev, 1, 1);
                        if (id > 0) _state.RemoveItem(id, 1, 1);
                        loadout.Weapons[_agwsSlotCursor] = id;
                    }
                    else
                    {
                        int accSlot = _agwsSlotCursor - 6;
                        int prev = loadout.Accessories[accSlot];
                        if (prev > 0) _state.AddItem(prev, 1, 3);
                        if (id > 0) _state.RemoveItem(id, 1, 3);
                        loadout.Accessories[accSlot] = id;
                    }
                    ConfirmSoundRequested?.Invoke();
                    _agwsSub = AgwsSubStep.EquipSlot;
                }
            }
            else if (_agwsSub == AgwsSubStep.UnequipSlot)
            {
                if (_agwsSlotCursor < 6)
                {
                    int prev = loadout.Weapons[_agwsSlotCursor];
                    if (prev > 0) { _state.AddItem(prev, 1, 1); loadout.Weapons[_agwsSlotCursor] = 0; ConfirmSoundRequested?.Invoke(); }
                    else RefuseSoundRequested?.Invoke();
                }
                else
                {
                    int accSlot = _agwsSlotCursor - 6;
                    int prev = loadout.Accessories[accSlot];
                    if (prev > 0) { _state.AddItem(prev, 1, 3); loadout.Accessories[accSlot] = 0; ConfirmSoundRequested?.Invoke(); }
                    else RefuseSoundRequested?.Invoke();
                }
            }
            else if (_agwsSub == AgwsSubStep.Pilot)
            {
                var members = Members();
                // Clear any existing pilot of this A.G.W.S.
                foreach (int mid in members)
                {
                    var mv = _state.Vitals(mid);
                    if (mv.AgwsId == unitId) mv.AgwsId = 0;
                }
                if (_agwsPickCursor < members.Count)
                    _state.Vitals(members[_agwsPickCursor]).AgwsId = unitId;
                ConfirmSoundRequested?.Invoke();
                _agwsSub = AgwsSubStep.Menu;
            }
            return;
        }
        if (MenuOpen && _partyView && _state != null)
        {
            var members = Members();
            if (_partySwap < 0)
            {
                ConfirmSoundRequested?.Invoke();
                _partySwap = _partyCursor;
            }
            else
            {
                if (_partySwap == _partyCursor && _partyCursor < _state.PartyMembers.Length && _state.PartyMembers[_partyCursor].Character > 0)
                {
                    int pos = _state.PartyMembers[_partyCursor].Position;
                    _state.PartyMembers[_partyCursor].Position = (pos <= 0 ? _partyCursor + 1 : pos) % 9 + 1;
                }
                else if (_partySwap != _partyCursor && _partySwap < _state.PartyMembers.Length && _partyCursor < _state.PartyMembers.Length)
                {
                    var a = _state.PartyMembers[_partySwap];
                    var b = _state.PartyMembers[_partyCursor];
                    (a.Character, b.Character) = (b.Character, a.Character);
                    (a.Position, b.Position) = (b.Position, a.Position);
                    if (_partySwap == 0 || _partyCursor == 0)
                        _state.Leader = GameState.LeaderNumber(_state.PartyMembers[0].Character);
                }
                ConfirmSoundRequested?.Invoke();
                _partySwap = -1;
            }
            return;
        }
        if (MenuOpen && _umnMenuView && _state != null)
        {
            if (_umnPluginsView) { ConfirmSoundRequested?.Invoke(); return; }
            if (_umnEvsView)
            {
                if (_state.EvsReturn is { } ret && _umnEvsCursor == EvsStages.Length)
                {
                    if (_hasPlace?.Invoke(ret.Place) ?? true)
                    {
                        ConfirmSoundRequested?.Invoke();
                        CloseMenu();
                        EvsReturnRequested?.Invoke(ret.Place);
                    }
                    else RefuseSoundRequested?.Invoke();
                    return;
                }
                if (_umnEvsCursor >= 0 && _umnEvsCursor < EvsStages.Length)
                {
                    var stage = EvsStages[_umnEvsCursor];
                    if (_hasPlace?.Invoke(stage.PlaceId) ?? true)
                    {
                        ConfirmSoundRequested?.Invoke();
                        CloseMenu();
                        EvsEnterRequested?.Invoke(stage.PlaceId, stage.Entry);
                    }
                    else RefuseSoundRequested?.Invoke();
                }
                return;
            }
            if (_umnDbView)
            {
                if (_umnDbSub == 0)
                {
                    if (_umnDbCursor == 2) { CancelSoundRequested?.Invoke(); _umnDbView = false; return; }
                    ConfirmSoundRequested?.Invoke();
                    _umnDbSub = _umnDbCursor + 1; // 1 = Gnosis, 2 = Keywords
                    _umnDbCursor = 0;
                }
                else ConfirmSoundRequested?.Invoke();
                return;
            }
            if (_umnMenuCursor == 0)
            {
                if (_state.MailBox.Count > 0 && Mails?.Invoke(_state.MailBox[^1]) is { } mail)
                {
                    ConfirmSoundRequested?.Invoke();
                    _umnMenuView = false;
                    _mail = mail;
                    _folder = true;
                    _folderCursor = 0;
                    _mailFrom = _frame;
                    _umnEye = MailEye;
                    _umnTurn = Vector3.Zero;
                }
                else RefuseSoundRequested?.Invoke();
            }
            else if (_umnMenuCursor == 1)
            {
                ConfirmSoundRequested?.Invoke();
                _umnDbView = true;
                _umnDbSub = 0;
                _umnDbCursor = 0;
            }
            else if (_umnMenuCursor == 2)
            {
                ConfirmSoundRequested?.Invoke();
                _umnEvsView = true;
                _umnEvsCursor = 0;
            }
            else if (_umnMenuCursor == 3)
            {
                ConfirmSoundRequested?.Invoke();
                _umnPluginsView = true;
                _umnPluginsCursor = 0;
            }
            else RefuseSoundRequested?.Invoke();
            return;
        }
        if (MenuOpen && _chars && !_charsPicking && _state != null)
        {
            var v = _state.Vitals(EtherUser(Members()));
            if (_charsSub == CharsSubStep.None)
            {
                if (_charsCursor == 0) { ConfirmSoundRequested?.Invoke(); _charsSub = CharsSubStep.Equip; _charsSubCursor = 0; }
                else if (_charsCursor == 1)
                {
                    for (int s = 0; s < 3; s++)
                    {
                        if (v.Accessories[s] > 0) _state.AddItem(v.Accessories[s], 1, 3);
                        v.Accessories[s] = 0;
                    }
                    ConfirmSoundRequested?.Invoke();
                }
                else if (_charsCursor == 2) { ConfirmSoundRequested?.Invoke(); _charsSub = CharsSubStep.Stats; _charsSubCursor = 0; }
            }
            else if (_charsSub == CharsSubStep.Equip)
            {
                _charsSub = CharsSubStep.EquipPick;
                _equipPickCursor = 0;
                ConfirmSoundRequested?.Invoke();
            }
            else if (_charsSub == CharsSubStep.EquipPick)
            {
                var options = EquippableForSlot(v, _charsSubCursor);
                if (_equipPickCursor >= 0 && _equipPickCursor < options.Count)
                {
                    var (kind, newId, _) = options[_equipPickCursor];
                    int oldId = _charsSubCursor switch
                    {
                        0 => v.WeaponId,
                        1 => v.ArmorId,
                        _ => v.Accessories[_charsSubCursor - 2],
                    };
                    if (newId != oldId)
                    {
                        if (newId > 0 && !_state.RemoveItem(newId, 1, kind)) { RefuseSoundRequested?.Invoke(); return; }
                        if (oldId > 0) _state.AddItem(oldId, 1, kind);
                        if (_charsSubCursor == 0) v.WeaponId = newId;
                        else if (_charsSubCursor == 1) v.ArmorId = newId;
                        else v.Accessories[_charsSubCursor - 2] = newId;
                    }
                    ConfirmSoundRequested?.Invoke();
                    _charsSub = CharsSubStep.Equip;
                }
                else RefuseSoundRequested?.Invoke();
            }
            else if (_charsSub == CharsSubStep.Stats)
            {
                // MenuParaUpCheck (0x2917d0) / MenuParaUpMaxGet (0x2914b0) / MenuParaNextPointGet (0x291570):
                // stats order 0=HP (+10), 1=EP (+2), 2=STR, 3=VIT, 4=EATK, 5=EDEF, 6=DEX, 7=EVA (+1),
                // capped at highest stat among active party members.
                int now = ParaNow(v, _charsSubCursor);
                int cap = ParaMax(_charsSubCursor);
                int cost = ParaUpCost(v.CharacterId, _charsSubCursor, now);
                if (now < cap && v.TechPoints >= cost)
                {
                    v.TechPoints -= cost;
                    switch (_charsSubCursor)
                    {
                        case 0: v.MaxHp = Math.Min(9999, v.MaxHp + 10); v.Hp = Math.Min(v.MaxHp, v.Hp + 10); break;
                        case 1: v.MaxEp = Math.Min(99, v.MaxEp + 2); v.Ep = Math.Min(v.MaxEp, v.Ep + 2); break;
                        case 2: v.Attack = Math.Min(999, v.Attack + 1); break;
                        case 3: v.Defense = Math.Min(999, v.Defense + 1); break;
                        case 4: v.EtherAttack = Math.Min(999, v.EtherAttack + 1); break;
                        case 5: v.EtherDefense = Math.Min(999, v.EtherDefense + 1); break;
                        case 6: v.Dexterity = Math.Min(99, v.Dexterity + 1); break;
                        case 7: v.Evasion = Math.Min(99, v.Evasion + 1); break;
                    }
                    ConfirmSoundRequested?.Invoke();
                }
                else RefuseSoundRequested?.Invoke();
            }
            else if (_charsSub == CharsSubStep.Equip)
            {
                if (_charsSubCursor >= 2 && _charsSubCursor < 5 && _state.Units != null)
                {
                    int slot = _charsSubCursor - 2;
                    var defAcc = _state.Units.DefaultEquip(v.CharacterId).Accessories[slot];
                    v.Accessories[slot] = v.Accessories[slot] == 0 ? defAcc : 0;
                    ConfirmSoundRequested?.Invoke();
                }
                else ConfirmSoundRequested?.Invoke();
            }
            return;
        }
        if (MenuOpen && _chars && _charsPicking)
        {
            ConfirmSoundRequested?.Invoke();
            _charsPicking = false;
            _charsCursor = 0;
            _charsSince = _frame;
            return;
        }
        if (MenuOpen && _tech != TechStep.None && _state != null)
        {
            var techs = _state.Vitals(EtherUser(Members())).TechAttacks;
            switch (_tech)
            {
                // Set opens the slots; Use T.Pts opens the member's Tech Attacks; Cancel goes back to the main menu.
                case TechStep.Menu when _techCursor == 0 && techs.Count > 0:
                    ConfirmSoundRequested?.Invoke();
                    _tech = TechStep.Slots;
                    _techSlot = 0;
                    break;
                case TechStep.Slots:
                    ConfirmSoundRequested?.Invoke();
                    _tech = TechStep.Pick;
                    _techPick = 0;
                    _techRefusal = "";
                    break;
                // A Tech Attack that fits the slot goes in it; one that does not says why.
                case TechStep.Pick when _techPick < techs.Count:
                {
                    var v = _state.Vitals(EtherUser(Members()));
                    int technique = techs.Keys.ElementAt(_techPick);
                    _techRefusal = TechRefusal(technique, techs[technique], _techSlot);
                    if (_techRefusal.Length > 0) break;
                    ConfirmSoundRequested?.Invoke();
                    v.Specials[_techSlot] = technique;
                    _tech = TechStep.Slots;
                    break;
                }
                case TechStep.Menu when _techCursor == 1 && techs.Count > 0:
                    ConfirmSoundRequested?.Invoke();
                    _tech = TechStep.List;
                    _techChoice = 0;
                    break;
                case TechStep.Menu when _techCursor == (TechMenu?.Entries.Length ?? 3) - 1:
                    _tech = TechStep.None;
                    break;
                case TechStep.List when _techChoice < techs.Count:
                    ConfirmSoundRequested?.Invoke();
                    _tech = TechStep.Rows;
                    _techRow = 0;
                    break;
                // A row whose step can be taken, and paid for, asks first; the others take no key.
                case TechStep.Rows when _techChoice < techs.Count:
                {
                    int technique = techs.Keys.ElementAt(_techChoice);
                    var (cost, open) = TechRows(technique, techs[technique])[_techRow];
                    if (!open || cost > _state.Vitals(EtherUser(Members())).TechPoints) break;
                    ConfirmSoundRequested?.Invoke();
                    _techChange = TechChange(technique, techs[technique], _techRow);
                    _tech = TechStep.Confirm;
                    _techYes = true;
                    _selectIn = _frame;
                    break;
                }
                case TechStep.Confirm:
                    _selectOut = _frame;
                    if (_techYes && _techChoice < techs.Count && ImproveTech(EtherUser(Members()), techs.Keys.ElementAt(_techChoice), _techRow)) _tech = TechStep.Done;
                    else _tech = TechStep.Rows;
                    break;
                case TechStep.Done:
                    _tech = TechStep.List;
                    break;
            }
            return;
        }
        if (MenuOpen && _ether != EtherStep.None && _state != null)
        {
            var members = Members();
            int user = EtherUser(members);
            var ethers = _state.Vitals(user).Ethers;
            switch (_ether)
            {
                case EtherStep.Pick:
                    ConfirmSoundRequested?.Invoke();
                    _ether = EtherStep.Menu;
                    _etherCursor = 0;
                    _etherIn = _frame;
                    break;
                // Use opens the member's list; Set toggles battle ether slots; Use E.Pts opens the tree; Cancel goes back.
                case EtherStep.Menu when _etherCursor == 0 && ethers.Count > 0:
                    ConfirmSoundRequested?.Invoke();
                    _ether = EtherStep.List;
                    _etherChoice = 0;
                    break;
                case EtherStep.Menu when _etherCursor == 1 && ethers.Count > 0:
                    ConfirmSoundRequested?.Invoke();
                    _ether = EtherStep.Set;
                    _etherChoice = 0;
                    break;
                case EtherStep.Set when _etherChoice < ethers.Count:
                {
                    int eth = ethers[_etherChoice];
                    var battle = _state.Vitals(user).BattleEthers;
                    if (battle.Contains(eth)) { battle.Remove(eth); ConfirmSoundRequested?.Invoke(); }
                    else if (battle.Count < 12) { battle.Add(eth); ConfirmSoundRequested?.Invoke(); }
                    else RefuseSoundRequested?.Invoke();
                    break;
                }
                case EtherStep.Menu when _etherCursor == (EtherMenu?.Entries.Length ?? 4) - 1:
                    _ether = EtherStep.Pick;
                    break;
                // Use E.Pts opens the member's list beside its tree, which slides in from the right.
                case EtherStep.Menu when _etherCursor == 2 && ethers.Count > 0 && EtherTree != null:
                    ConfirmSoundRequested?.Invoke();
                    _ether = EtherStep.Points;
                    _etherChoice = 0;
                    _treeFrame = 0;
                    _pointsRefusal = "";
                    break;
                case EtherStep.Points when _etherChoice < ethers.Count:
                    ConfirmSoundRequested?.Invoke();
                    _ether = EtherStep.PointsMenu;
                    _pointsCursor = 0;
                    break;
                case EtherStep.PointsMenu when _pointsCursor == 2:
                    _ether = EtherStep.Points;
                    break;
                // Evolving and transferring are refused for another's ether, and short of the E.Pts they take
                // (MenuEtherListMake02: evolving the whole figure, transferring half of it).
                case EtherStep.PointsMenu when _etherChoice < ethers.Count:
                {
                    int ether = ethers[_etherChoice], cost = _state.Units?.EvolveCost(ether) ?? 0;
                    bool evolving = _pointsCursor == 0;
                    if (cost <= 0 || RetailEtherTree.Owner(ether) != user || _state.Vitals(user).EtherPoints < (evolving ? cost : cost / 2))
                    {
                        _pointsRefusal = EtherMenu?.NotEnough ?? "";
                        RefuseSoundRequested?.Invoke();
                        break;
                    }
                    ConfirmSoundRequested?.Invoke();
                    _ether = evolving ? EtherStep.Evolve : EtherStep.Transfer;
                    _evolveChoice = 0;
                    _etherTarget = 0;
                    break;
                }
                // Evolving teaches the member the chosen evolution for the ether's whole figure; transferring teaches
                // another member the ether itself for half of it.
                case EtherStep.Evolve when _etherChoice < ethers.Count && Evolutions() is { Count: > 0 } evolutions:
                {
                    int ether = ethers[_etherChoice], evolution = evolutions[Math.Min(_evolveChoice, evolutions.Count - 1)];
                    if (ethers.Contains(evolution)) break;
                    var v = _state.Vitals(user);
                    v.EtherPoints -= _state.Units?.EvolveCost(ether) ?? 0;
                    v.Ethers.Add(evolution);
                    ConfirmSoundRequested?.Invoke();
                    _ether = EtherStep.Points;
                    break;
                }
                case EtherStep.Transfer when _etherChoice < ethers.Count && _etherTarget < members.Count:
                {
                    int ether = ethers[_etherChoice], taught = members[_etherTarget];
                    if (taught == user || _state.Vitals(taught).Ethers.Contains(ether)) break;
                    _state.Vitals(user).EtherPoints -= (_state.Units?.EvolveCost(ether) ?? 0) / 2;
                    _state.Vitals(taught).Ethers.Add(ether);
                    ConfirmSoundRequested?.Invoke();
                    _ether = EtherStep.Points;
                    break;
                }
                case EtherStep.List when _etherChoice < ethers.Count:
                    ConfirmSoundRequested?.Invoke();
                    _ether = EtherStep.Target;
                    _etherTarget = 0;
                    break;
                case EtherStep.Target when _etherChoice < ethers.Count && _etherTarget < members.Count:
                    CastEther(user, ethers[_etherChoice], members[_etherTarget]);
                    break;
            }
            return;
        }
        var list = CurrentList();
        if (!MenuOpen || _cursor >= list.Length || list[_cursor].Action is not { } action) return;
        OnAction(action);
    }

    /// <summary>Steps back out of a list: the mini-games to the options, the options to the main menu, which closes.</summary>
    public void Back()
    {
        if (_mail != null)
        {
            if (_talk != null) return;
            // The folder's cross leaves the U.M.N.
            if (_folder) { CloseMenu(); return; }
            // Leaving a mail that leads to a talk not yet had starts the talk (UmnMail on the cross: UmnMailEventCheck,
            // the state's bit 2, UmnManzaiInit), and the U.M.N.'s camera goes to the talk's place.
            int talk = Array.IndexOf(TalkMails, _mail.Id) + 1;
            if (talk > 0 && _state != null && !_state.MailTalked(_mail.Id) && Talks?.Invoke(talk) is { Count: > 0 } pages)
            {
                _state.TalkedMail(_mail.Id);
                _talk = pages;
                _talkPage = 0;
                _talkTyped = 0;
                _umnEye = TalkEye;
                _umnTurn = TalkTurn;
                return;
            }
            // Otherwise the cross goes back to the folder's list, its cursor on the mail left (longplay 3622 s).
            if (_state != null)
            {
                _folder = true;
                _folderCursor = Math.Max(0, _state.MailBox.Count - 1 - LastIndexOf(_state.MailBox, _mail.Id));
                _mailFrom = _frame;
                return;
            }
            CloseMenu();
            return;
        }
        if (_save is SaveStep.Card)
        {
            CancelSoundRequested?.Invoke();
            bool wasLoading = _saveLoading;
            CloseMenu();
            if (wasLoading) LoadCancelled?.Invoke();
            return;
        }
        if (_save is SaveStep.Files or SaveStep.Done) { CancelSoundRequested?.Invoke(); _save = SaveStep.Card; _saveIn = _frame; return; }
        if (_save is SaveStep.Confirm) { CancelSoundRequested?.Invoke(); _save = SaveStep.Files; return; }
        if (_save is SaveStep.Checking or SaveStep.Saving) return;
        CancelSoundRequested?.Invoke();
        if (_items == ItemsStep.Target) _items = ItemsStep.List;
        else if (_items == ItemsStep.List) _items = ItemsStep.None;
        else if (_skills is SkillsStep.Extract or SkillsStep.Set) _skills = SkillsStep.Menu;
        else if (_skills == SkillsStep.Menu) _skills = SkillsStep.None;
        else if (_agwsView)
        {
            if (_agwsSub == AgwsSubStep.EquipPick) _agwsSub = AgwsSubStep.EquipSlot;
            else if (_agwsSub is AgwsSubStep.EquipSlot or AgwsSubStep.UnequipSlot or AgwsSubStep.Pilot) _agwsSub = AgwsSubStep.Menu;
            else if (_agwsSub == AgwsSubStep.Menu) _agwsSub = AgwsSubStep.List;
            else _agwsView = false;
        }
        else if (_partyView) { if (_partySwap >= 0) _partySwap = -1; else _partyView = false; }
        else if (_umnMenuView)
        {
            if (_umnPluginsView) _umnPluginsView = false;
            else if (_umnEvsView) _umnEvsView = false;
            else if (_umnDbView) { if (_umnDbSub != 0) { _umnDbSub = 0; _umnDbCursor = 0; } else _umnDbView = false; }
            else _umnMenuView = false;
        }
        else if (_chars && !_charsPicking && _charsSub == CharsSubStep.EquipPick) _charsSub = CharsSubStep.Equip;
        else if (_chars && !_charsPicking && _charsSub != CharsSubStep.None) _charsSub = CharsSubStep.None;
        else if (_chars && _charsPicking) _chars = false;
        else if (_chars) _charsPicking = true;
        else if (_tech == TechStep.Pick) _tech = TechStep.Slots;
        else if (_tech == TechStep.Slots) _tech = TechStep.Menu;
        else if (_tech == TechStep.Confirm) { _tech = TechStep.Rows; _selectOut = _frame; }
        else if (_tech == TechStep.Done) _tech = TechStep.List;
        else if (_tech == TechStep.Rows) _tech = TechStep.List;
        else if (_tech == TechStep.List) _tech = TechStep.Menu;
        else if (_tech == TechStep.Menu) _tech = TechStep.None;
        else if (_ether == EtherStep.Target) _ether = EtherStep.List;
        else if (_ether == EtherStep.Set) _ether = EtherStep.Menu;
        else if (_ether is EtherStep.Evolve or EtherStep.Transfer) _ether = EtherStep.PointsMenu;
        else if (_ether == EtherStep.PointsMenu) _ether = EtherStep.Points;
        else if (_ether == EtherStep.Points) _ether = EtherStep.Menu;
        else if (_ether == EtherStep.List) _ether = EtherStep.Menu;
        else if (_ether == EtherStep.Menu) _ether = EtherStep.Pick;
        else if (_ether == EtherStep.Pick) _ether = EtherStep.None;
        else if (_minigamesView) { _minigamesView = false; _cursor = 3; _status = ""; }
        else if (_optionsView) { _optionsView = false; _cursor = 8; _status = ""; }
        else CloseMenu();
    }

    /// <summary>
    /// Draws the open menu on <paramref name="field"/>'s screen as the retail's main menu stands (longplay 2228 s): the
    /// menus' background over the field, each member's window down the left, the list of entries on the right with
    /// the play time and the purse under it, and the help line along the bottom. Before the pictures are installed the
    /// plain panel stays.
    /// </summary>
    public void Present(IPortableFieldPresentation field, Func<string, RasterImage> loadImage, Func<string, bool> installed, RetailFontMetrics font, float near)
    {
        if ((!MenuOpen && !ShopOpen) || _state == null || Entries.Length == 0) { Withdraw(); return; }
        if (!ReferenceEquals(field, _screenField))
        {
            _pictures.Clear();
            _given.Clear();
            foreach (string name in RetailMenuScreen.Pictures())
            {
                if (!installed(name)) return;
                _pictures[name] = loadImage(name);
            }
            _screenField = field;
            _overlay?.Hide();
        }
        _quads.Clear();
        var screen = new RetailMenuScreen(_quads, _pictures, font);
        // The background's bars sweep in over the field as it goes dark, then the windows slide in over them: the
        // longplay's bars start 0.2 s after the press, the field is gone 0.3 s later and the windows come 0.75 s after
        // the bars (2226.6 to 2227.4 s).
        int frame = _frame++;
        _backdrop ??= new RetailMenuBackdrop(Random.Shared);
        IReadOnlyList<PortableScreenPolygon>? cubes = null;
        if (_mail != null)
        {
            StepRabbit();
            if (_talk != null) TalkWindows(screen, frame);
            else if (_folder && _state != null) FolderWindows(screen, _state, (frame - _mailFrom) / 2);
            else
            {
                string tile = $"umn_mail_tile_{_mail.Id}";
                if (!_pictures.ContainsKey(tile) && installed(tile)) _pictures[tile] = loadImage(tile);
                MailWindows(screen, _mail, tile, (frame - _mailFrom) / 2);
            }
            // The U.M.N. stands inside its turning cube in place of the menus' background, over the field's still.
            if (UmnCubeSurfaces != null)
            {
                _umnCube ??= new RetailUmnCube(UmnCubeSurfaces, _pictures, installed, loadImage, Random.Shared);
                var sights = new List<RetailUmnCube.Sight> { new(UmnView, UmnField, new Vector2(256f, 224f), null, near * 2f) };
                // Each close-up sees the cube from its own camera, in front of the models the U.M.N.'s camera shows.
                foreach (var (camera, panel) in new[] { (RabbitPanelCamera, RabbitPanel), (ShionPanelCamera, ShionPanel) })
                    if (PanelsShown && panel is { } at && at.Right > at.Left && at.Bottom > at.Top)
                        sights.Add(new(PanelView(camera), PanelField, new Vector2((at.Left + at.Right) / 2f, (at.Top + at.Bottom) / 2f),
                            new Vector4(at.Left, at.Top, at.Right, at.Bottom), near * 1.15f));
                _umnCube.Show(field, frame, sights);
            }
        }
        else if (ShopOpen) ShopWindows(screen);
        else if (_save != SaveStep.None && SaveMenu != null) SaveWindows(screen, SaveMenu);
        else if (_items != ItemsStep.None) ItemsWindows(screen);
        else if (_skills != SkillsStep.None) SkillsWindows(screen);
        else if (_agwsView) AgwsWindows(screen);
        else if (_partyView) PartyWindows(screen);
        else if (_umnMenuView) UmnMenuWindows(screen);
        else if (_chars && CharsMenu != null) CharsWindows(screen, CharsMenu);
        else if (_tech != TechStep.None && TechMenu != null) TechWindows(screen, TechMenu);
        else if (_ether != EtherStep.None && EtherMenu != null) EtherWindows(screen, EtherMenu);
        else if (frame >= WindowsAt)
        {
            MenuWindows(screen, (frame - WindowsAt) / 2);
            // The formation cubes beside the members' windows, each member on the place of its turn in the party.
            if (FormationSurfaces != null && _state != null)
            {
                var places = new List<int>();
                foreach (var slot in _state.PartyMembers)
                    if (slot.Character > 0 && places.Count < 3) places.Add(slot.Position is >= 1 and <= 9 ? slot.Position : places.Count + 1);
                _formation ??= new RetailMenuFormation(FormationSurfaces, _pictures);
                cubes = _formation.Polygons(places, (frame - WindowsAt) / 2, near * 1.1f);
            }
        }
        if (_mail == null) _backdrop.Show(field, frame, near, Math.Min(1f, frame / (float)DarkFrames), cubes, _formation?.Pictures);
        Dictionary<string, RasterImage>? fresh = null;
        foreach (var quad in _quads)
            if (quad.TextureName.Length > 0 && !_given.Contains(quad.TextureName) && _pictures.TryGetValue(quad.TextureName, out var image))
                (fresh ??= new Dictionary<string, RasterImage>(StringComparer.Ordinal))[quad.TextureName] = image;
        field.ShowScreenQuads("field_menu", _quads, fresh, Vector2.Zero);
        if (fresh != null) _given.UnionWith(fresh.Keys);
    }

    /// <summary>Takes the menu's screen away once it has closed.</summary>
    public void Withdraw()
    {
        if (_screenField is not { } field) return;
        field.HideScreenQuads("field_menu");
        if (_backdrop != null) RetailMenuBackdrop.Hide(field);
        if (_umnCube != null) RetailUmnCube.Hide(field);
        _backdrop = null;
        _umnCube = null;
        _formation = null;
        _screenField = null;
    }

    /// <summary>
    /// The menu's timing in frames from the press, and where its windows slide in from: the field is dark after
    /// <see cref="DarkFrames"/> and the windows start at <see cref="WindowsAt"/>, three steps before the longplay's
    /// first sight of them (2227.4 s, the members' 193 to the left).
    /// </summary>

    private const int DarkFrames = 18, WindowsAt = 44, SlideFrom = 672, HelpFrom = 224;

    /// <summary>The windows' fills, measured from the longplay (2228 s): the members' light grey, the list's blue-grey and its lighter column.</summary>
    private static readonly Vector4 MemberFill = new(0.86f, 0.86f, 0.86f, 1f), ListFill = new(0.57f, 0.62f, 0.68f, 1f), ListColumn = new(0.8f, 0.77f, 0.75f, 1f);

    /// <summary>The Ether screen's fills, measured from the longplay (2231 and 2233 s): its menu's, its column's and its list's grey.</summary>
    /// <summary>The Tech Attacks screen's shades, measured from the longplay (1574 s): the slots' boxes, left and right, and their edges, and UpOK's violet.</summary>
    private static readonly Vector4 SetListBoxLeft = new(0.67f, 0.66f, 0.69f, 1f), SetListBoxRight = new(0.58f, 0.63f, 0.69f, 1f), SetListBoxEdge = new(0.42f, 0.43f, 0.46f, 1f), UpOkColour = new(0.62f, 0.6f, 0.95f, 1f);

    private static readonly Vector4 EtherColumn = new(0.86f, 0.82f, 0.85f, 1f), EtherListColumn = new(0.77f, 0.72f, 0.72f, 1f);

    /// <summary>The main menu's windows in the 512-by-448 frame, placed as the longplay's (2228 s).</summary>
    private void MenuWindows(RetailMenuScreen screen, int steps)
    {
        if (_state == null) return;
        var white = Vector4.One;
        // The windows slide in at 30 steps a second as the result screen's do: the members' from the left, the list's
        // from the right and the help line from below.
        screen.Offset = new Vector2(RetailMenuScreen.Slid(-SlideFrom, steps), 0f);
        int member = 0;
        foreach (var slot in _state.PartyMembers)
        {
            if (slot.Character <= 0 || member >= 3) continue;
            MemberWindow(screen, 16, 29 + 121 * member++, slot.Character, "Combatant", exp: true);
        }

        // The list, its window running off the screen's right edge.
        screen.Offset = new Vector2(RetailMenuScreen.Slid(SlideFrom, steps), 0f);
        var list = CurrentList();
        screen.Quad("", 365, 13, 147, 15, RetailMenuScreen.TitleColour);
        screen.Letters(_minigamesView ? "Games" : _optionsView ? "Options" : "Menu", 325, 13);
        float height = 4 + 24 * Math.Max(list.Length, 1) - 1;
        screen.Fill(false, 317, 28, 195, height, ListFill);
        screen.Fill(false, 318, 30, 15, height - 4, ListColumn);
        screen.Edge(317, 28, 200, height);
        for (int index = 0; index < list.Length; index++)
        {
            float top = 31 + 24 * index;
            screen.Text(list[index].Name, 336, top, list[index].Action == null ? new Vector4(0.45f, 0.45f, 0.45f, 1f) : null, edged: true);
            if (index != _cursor) continue;
            // The cursor: the orange point aimed at the entry, turning through its eight frames at 15 a second.
            screen.Quad($"menu_arrow_{_frame / 4 % 8}", 318, top + 2, 16, 16, white);
        }

        // The play time and the purse, in violet bands lightest at the top.
        void Band(float y)
        {
            for (int row = 0; row < 26; row += 2)
            {
                float share = row / 26f;
                screen.Quad("", 312, y + row, 200, 2, new Vector4((50 - 20 * share) / 255f, (42 - 11 * share) / 255f, (60 - 21 * share) / 255f, 1f));
            }
        }
        Band(255);
        screen.Letters("Time", 348, 259);
        long seconds = (long)_state.PlaySeconds;
        screen.Figures($"{RetailMenuScreen.Pad((int)Math.Min(99, seconds / 3600), 2)}:{RetailMenuScreen.Pad((int)(seconds / 60 % 60), 2)}:{RetailMenuScreen.Pad((int)(seconds % 60), 2)}", 386, 259, large: true);
        Band(288);
        screen.Letters("Money", 334, 292);
        float end = screen.Figures(RetailMenuScreen.Pad(_state.Gold, 9), 386, 292, large: true);
        screen.Letters("G", end, 292);

        // The help line: what the entry under the cursor does, or what choosing it did.
        screen.Offset = new Vector2(0f, RetailMenuScreen.Slid(HelpFrom, steps));
        string help = _status.Length > 0 ? _status
            : _optionsView && _cursor < RetailConfigEntries.Length ? RetailConfigEntries[_cursor].Help
            : !_optionsView && !_minigamesView && _cursor < Entries.Length ? Entries[_cursor].Help
            : _cursor < list.Length ? list[_cursor].Name : "";
        HelpPanel(screen, help);
    }

    /// <summary>
    /// A member's window with its title above it, its left edge at <paramref name="x"/> and its top at
    /// <paramref name="y"/>: the portrait, the name and level, the leader's mark, HP, EP and the experience to the next
    /// level, and with <paramref name="exp"/> the experience too (the main menu's); 238 across, 96 down with it and 80
    /// without.
    /// </summary>
    private void MemberWindow(RetailMenuScreen screen, float x, float y, int character, string title, bool exp)
    {
        if (_state == null) return;
        var white = Vector4.One;
        var v = _state.Vitals(character);
        float dx = x - 16, height = exp ? 96 : 80;
        screen.Quad("", dx + 64, y - 16, 190, 16, RetailMenuScreen.TitleColour);
        screen.Letters(title, dx + 24, y - 15);
        screen.Fill(false, dx + 16, y, 238, height, MemberFill);
        screen.Fill(true, dx + 17, y + 2, 15, 22); screen.Fill(true, dx + 17, y + 26, 15, 32); screen.Fill(true, dx + 17, y + 60, 15, height - 62);
        screen.Fill(true, dx + 96, y + 2, 157, 22);
        screen.Fill(true, dx + 96, y + 60, 62, height - 62);
        screen.Edge(dx + 16, y, 238, height);
        int face = RetailMenuScreen.Face(character);
        if (face >= 0) screen.Quad($"result_face_{face}", dx + 32, y + 2, 64, height - 3, white, new Vector4(0f, 0f, 1f, (height - 3) / 93f));
        screen.Text(v.Name, dx + 97, y + 1);
        screen.Letters("Lv", dx + 203, y + 5);
        screen.Figures(RetailMenuScreen.Pad(v.Level, 2), dx + 228, y + 5, large: true);
        // The leading member's mark, left of the HP.
        if (character == _state.LeaderMember) screen.Quad("menu_leader", dx + 101, y + 33, 32, 24, white);
        screen.Letters("Hp", dx + 136, y + 31);
        screen.Figures($"{RetailMenuScreen.Pad(v.Hp, 4)}/{RetailMenuScreen.Pad(v.MaxHp, 4)}", dx + 162, y + 33);
        screen.Letters("Ep", dx + 136, y + 45);
        screen.Figures($"{RetailMenuScreen.Pad(v.Ep, 2)}/{RetailMenuScreen.Pad(v.MaxEp, 2)}", dx + 181, y + 47);
        screen.Letters("Nextlv", dx + 103, y + 62);
        screen.Figures(RetailMenuScreen.Pad(v.ToNextLevel(_state.Units), 6), dx + 162, y + 64);
        if (!exp) return;
        screen.Letters("Exp", dx + 128, y + 77);
        screen.Figures(RetailMenuScreen.Pad(v.Exp, 7), dx + 162, y + 79);
    }

    /// <summary>
    /// The help along the foot of the screen, from <paramref name="top"/> (its band) to <paramref name="bottom"/>: the
    /// menus' help window, a WindowDX from x −16, 544 wide, standing 5 under the band's top, which MenuInfoWindow
    /// (0x27a108) dresses from the menus' second sheet (sprite table 11): the band
    /// (0xb01) stretched from x + 24 to x + 536 and 5 over the window to 2 into it, fading from alpha 0x80 at its left to
    /// 0x20 at its right; then, held inside the window's frame, the bar (0xb02) at x + 24, 3 down, fading from 0x80 at its
    /// top to 0x20 at its foot, and the grid (0xb00) at 127, 51 over the window's foot at 0x20; all mixed in display
    /// values, as the PS2 mixes. The menus' own window
    /// stands from 380 to 436, the Save screen's where each of its steps puts it.
    /// </summary>
    private static Vector2 HelpPanel(RetailMenuScreen screen, string text, float top = 380, float bottom = 436)
    {
        const float X = -16, Width = 544;
        float y = top + 5, height = bottom - y;
        screen.PrintWindow(X, y, Width, height);
        static Vector4 Alpha(float alpha) => new(1f, 1f, 1f, alpha / 128f);
        // The band's alpha runs across it, so it is drawn a column at a time.
        const float BandFrom = X + 24, BandWidth = 512, Column = 16;
        for (float column = 0; column < BandWidth; column += Column)
            screen.Quad("menu_help_band", BandFrom + column, y - 5, Column, 7, Alpha(0x80 + (0x20 - 0x80) * (column + Column / 2) / BandWidth),
                new Vector4(column / BandWidth, 0f, Column / BandWidth, 1f), "display");
        var clip = screen.Clip;
        screen.Clip = new Vector4(X + 3, y + 3, Width - 6, height - 6);
        // The bar's alpha runs down it: a screen line (two of the frame's rows) at a time.
        for (float row = 0; row < 72; row += 2)
            screen.Quad("menu_help_bar", X + 24, y + 3 + row, 10, 2, Alpha(0x80 + (0x20 - 0x80) * (row + 1) / 72f),
                new Vector4(0f, row / 72f, 1f, 2f / 72f), "display");
        screen.Quad("menu_help_grid", 127, y + height - 51, 384, 48, Alpha(0x20), blend: "display");
        screen.Clip = clip;
        return screen.Text(text, 19, top + 6, edged: true, width: 480, pitch: 25);
    }

    /// <summary>
    /// The Ether screen in the 512-by-448 frame, placed as the longplay's (2231 to 2236 s): the title band at the top
    /// left; on its menu the member's E.Pts under it, the member's window (Combatant) at the top right, the menu in the
    /// middle between the L1 and R1 tabs; on its Use step each member's window (Target) down the left, the user's at the
    /// top right and its ethers' list under it, each with what it takes; and the help panel, which on the Use step
    /// describes the ether under the cursor.
    /// </summary>
    /// <summary>The sub-screens' title band, grey going blue-grey to the right under a light top edge, with its title.</summary>
    private static void TitleBand(RetailMenuScreen screen, string title, float width = 254)
    {
        for (int column = 0; column < width; column += 8)
        {
            float share = column / width;
            screen.Quad("", column, 9, Math.Min(8, width - column), 26, new Vector4((76 - 24 * share) / 255f, (73 - 11 * share) / 255f, (73 - 3 * share) / 255f, 1f));
        }
        screen.Quad("", 0, 8, width, 2, new Vector4(90 / 255f, 87 / 255f, 89 / 255f, 1f));
        screen.Text(title, 16, 9, edged: true);
    }

    /// <summary>
    /// The member's points under the title band, in a violet band darkening downward; the figures are the sheet's own,
    /// drawn as they stand (PrintNumber), as the longplay's E.Pts at 1996 s.
    /// </summary>
    private static void PointsBand(RetailMenuScreen screen, string label, int points, float x = 0, float y = 47, float width = 254, float labelAt = 150, float rows = 26)
    {
        for (int row = 0; row < rows; row += 2)
        {
            float share = row / rows;
            screen.Quad("", x, y + row, width, 2, new Vector4((52 - 26 * share) / 255f, (40 - 9 * share) / 255f, (60 - 23 * share) / 255f, 1f));
        }
        float end = screen.Letters(label, labelAt, y + 5);
        screen.Figures(RetailMenuScreen.Pad(points, 4), end + 9, y + 4, large: true);
    }

    /// <summary>
    /// The Characters screen, placed as the longplay's (1603 to 1606 s): the member's window (Combatant, with its Exp) at
    /// the top right, its T.Pts, E.Pts and S.Pts in violet bands under it, the menu between the L1 and R1 tabs, its stats
    /// along the foot over the help; the member's model stands at the left (<see cref="ModelCharacter"/>).
    /// </summary>
    /// <summary>
    /// The Save screen in the 512-by-448 frame, placed as the longplay's (1876–1891 s): the title band, which names the
    /// card once one is chosen; the card list in its Select window, sliding in from the right; the check's and the
    /// saving's bar; the files, three at a time, 112 apart, each its number, its leader's band, its picture, its place's
    /// two lines, its time and money and its members' faces; the question in its Select window; the help.
    /// </summary>
    /// <summary>
    /// The talk's window (tskUmnManzaiWin): the Procurator's along the top at (0, 16), Shion's along the foot at (48, 352),
    /// each 464 by 80 and shaded darker toward its far side (the longplay's 3452 and 3458 s), the page typed a letter a
    /// frame in the font from (22, 23) or (50, 359), its lines 24 apart, and the marker after it once it is written.
    /// </summary>
    private void TalkWindows(RetailMenuScreen screen, int frame)
    {
        if (_talk == null) return;
        // The close-ups' models, over their cube (drawn with the U.M.N.'s), under the talk's window.
        if (PanelsShown)
            foreach (var (name, panel) in new[] { (RabbitPanelView, RabbitPanel), (ShionPanelView, ShionPanel) })
                if (panel is { } at && at.Right > at.Left && at.Bottom > at.Top)
                    screen.Quad(name, at.Left, at.Top, at.Right - at.Left, at.Bottom - at.Top, Vector4.One);
        // The window goes with the last page.
        if (_talkClosing) return;
        var (speaker, page) = _talk[_talkPage];
        bool shion = speaker == "SHION";
        float left = shion ? 48 : 0, top = shion ? 352 : 16;
        const int Strips = 29;
        for (int strip = 0; strip < Strips; strip++)
        {
            float share = (strip + 0.5f) / Strips;
            screen.Quad("", left + 16 * strip, top, 16, 80, new Vector4(0f, 0f, 0f, shion ? 1f - 0.7f * share : 0.3f + 0.7f * share));
        }
        int letters = Letters(page);
        _talkTyped = Math.Min(letters, _talkTyped + 1);
        var end = screen.Text(Typed(page, _talkTyped), shion ? 50 : 22, shion ? 355 : 19, edged: true, width: 512, pitch: 24);
        if (_talkTyped >= letters) screen.Quad($"menu_marker_{frame / 8 % 4}", end.X + 8, end.Y + 8, 16, 16, Vector4.One);
    }

    /// <summary>How many letters a page types: its characters but its colour tags and line ends.</summary>
    private static int Letters(string page) => Typed(page, int.MaxValue).Length - Tags(page);

    private static int Tags(string page)
    {
        int length = 0;
        for (int at = page.IndexOf("/[", StringComparison.Ordinal); at >= 0; at = page.IndexOf("/[", at + 2, StringComparison.Ordinal))
            if (page.IndexOf(']', at) is int close and >= 0) length += close - at + 1;
        return length + page.Count(c => c == '\n');
    }

    /// <summary>The first <paramref name="letters"/> letters of a page, with every colour tag and line end before them.</summary>
    private static string Typed(string page, int letters)
    {
        int at = 0, typed = 0;
        while (at < page.Length && typed < letters)
        {
            if (page[at] == '/' && at + 1 < page.Length && page[at + 1] == '[' && page.IndexOf(']', at) is int close and >= 0) { at = close + 1; continue; }
            if (page[at] != '\n') typed++;
            at++;
        }
        return page[..at];
    }

    /// <summary>How many of a mail's lines its page shows at once, their pitch, and the pitch of its letters.</summary>
    private const int MailRows = 11, MailLinePitch = 24, MailLetterPitch = 10;

    /// <summary>The U.M.N.'s colours, measured on the longplay (3441 s): the title bar's and the header's grey, the page's edge.</summary>
    private static readonly Vector4 UmnBar = new(61 / 255f, 69 / 255f, 81 / 255f, 1f),
        UmnHeader = new(74 / 255f, 78 / 255f, 87 / 255f, 1f), UmnEdge = new(70 / 255f, 88 / 255f, 96 / 255f, 1f), UmnSquare = new(71 / 255f, 64 / 255f, 61 / 255f, 1f),
        CountTop = new(0x60 / 255f, 0x40 / 255f, 0x80 / 255f, 0x30 / 128f), CountBottom = new(0, 0x20 / 255f, 0x34 / 255f, 0x30 / 128f);

    /// <summary>A mail's page: its lines after the subject and sender lines and the blank line under them, each a byte range.</summary>
    private static List<(int From, int To)> MailLines(RetailCatalog.UmnMail mail)
    {
        var lines = new List<(int From, int To)>();
        int start = 0;
        for (int at = 0; at <= mail.Text.Length; at++)
            if (at == mail.Text.Length || mail.Text[at] == 0x0a) { lines.Add((start, at)); start = at + 1; }
        int body = lines.FindIndex(line => line.To == line.From);
        return body < 0 ? lines : lines.GetRange(body + 1, lines.Count - body - 1);
    }

    /// <summary>
    /// The U.M.N.'s Mail/Read screen as the longplay shows it (3436 to 3446 s): the title bar with "Mail/Read" over the
    /// backdrop, the circle's Reply and the cross's Back, the header with the mail's state, its subject and its sender,
    /// the page in the mail's own tile with its text on a fixed pitch, and the square's Topic Search and the shoulder
    /// buttons' shields along the foot.
    /// </summary>
    private void MailWindows(RetailMenuScreen screen, RetailCatalog.UmnMail mail, string tile, int steps)
    {
        var white = Vector4.One;
        // The path's bar slides in from the left, from 272 out of the screen to 16 (tskUmnMailPas, MoveSlide by 3 at
        // 30 Hz), and its names in from the right, each from 288 to its place: "Mail" at 16, "/Read" after it.
        screen.Quad("", RetailMenuScreen.Slid(-PathSlide, steps), 8, 254, 32, UmnBar);
        int mailShift = RetailMenuScreen.Slid(PathNamesFrom - 15, steps);
        float mailEnd = screen.Text("Mail", 15 + mailShift, 12, white, edged: true).X - mailShift;
        screen.Text("/Read", mailEnd + RetailMenuScreen.Slid(PathNamesFrom - (int)mailEnd, steps), 12, white, edged: true);
        // The buttons' line is the retail's message 0x0c 40 40 40, circle, ":Reply  ", 0x0c 80 80 80, cross, ":Back": the
        // reply is always shown at half colour.
        // It slides in from the right, from 528 to 272 (tskUmnMailExWin).
        float reply = 273 + RetailMenuScreen.Slid(ButtonsSlide, steps);
        var half = new Vector4(0.5f, 0.5f, 0.5f, 1f);
        screen.Quad("menu_button_0", reply, 22, 22, 24, half);
        reply = screen.Text(":Reply", reply + 22, 24, half, edged: true).X + 8;
        screen.Quad("menu_button_3", reply, 22, 22, 24, white);
        screen.Text(":Back", reply + 22, 24, white, edged: true);
        // The header: the mail's state, its subject's and its sender's marks and lines, and the square at its end. It
        // slides in from the right, from 528 to 16 (tskUmnMailMenu).
        screen.Offset = new Vector2(RetailMenuScreen.Slid(HeaderSlide, steps), 0f);
        screen.Quad("", 16, 49, 439, 50, UmnHeader);
        screen.Quad("menu_arrow_0", 16, 66, 16, 16, white);
        screen.Quad("umn_sprite_10", 36, 51, 38, 48, white);
        screen.Quad("umn_sprite_5", 75, 52, 20, 24, white);
        screen.Quad("umn_sprite_4", 75, 75, 20, 24, white);
        screen.Text(mail.Subject, 94, 51, white, edged: true);
        screen.Text(mail.Sender, 94, 75, white, edged: true);
        screen.Quad("", 419, 62, 16, 16, UmnSquare);
        screen.Offset = Vector2.Zero;
        // The page: the mail's tile, its edge and its lines from the first in view.
        const float Left = 16, Top = 112, Width = 478, Height = 291;
        // It opens from a 12-by-12 box at its centre (tskUmnMailDisp: half sizes from 6 toward 240 by 147, MoveSlide by
        // 3 each 30 Hz step), showing as much of itself as it has grown: its lines stand where they will, cut by its edges.
        float halfWidth = PageHalfWidth - RetailMenuScreen.Slid(PageHalfWidth - PageOpening, steps);
        float halfHeight = PageHalfHeight - RetailMenuScreen.Slid(PageHalfHeight - PageOpening, steps);
        float shownLeft = Left + PageHalfWidth - halfWidth, shownTop = Top + PageHalfHeight - halfHeight;
        screen.Clip = new Vector4(shownLeft, shownTop, Math.Min(2f * halfWidth, Width), Math.Min(2f * halfHeight, Height));
        // The tile is drawn in the mail's own colour (0x80 the texel as it is; the mails take 0x40).
        var tint = new Vector4((mail.TileColour >> 16 & 0xff) / 128f, (mail.TileColour >> 8 & 0xff) / 128f, (mail.TileColour & 0xff) / 128f, 1f);
        for (float y = Top; y < Top + Height; y += 48)
            for (float x = Left; x < Left + Width; x += 48)
            {
                float w = Math.Min(48, Left + Width - x), h = Math.Min(48, Top + Height - y);
                screen.Quad(tile, x, y, w, h, tint, new Vector4(0f, 0f, w / 48f, h / 48f));
            }
        screen.Quad("", shownLeft, shownTop, Width, 2, UmnEdge);
        screen.Quad("", shownLeft, shownTop, 2, Height, UmnEdge);
        var lines = MailLines(mail);
        var colour = white;
        for (int line = 0; line < lines.Count && line < _mailTop + MailRows; line++)
        {
            var (from, to) = lines[line];
            float y = Top + 26 + (line - _mailTop) * MailLinePitch;
            colour = line < _mailTop ? screen.CodedLine(mail.Text, from, to, 0, 0, MailLetterPitch, colour, draw: false)
                : screen.CodedLine(mail.Text, from, to, Left + 1, y, MailLetterPitch, colour);
        }
        // The page's scroll cursors (eCursolSet kinds 1 and 2: sprite table 0's entries 1 and 2, each in four frames a
        // step at 7.5 a second) 17 in from its right edge (tskUmnMailDisp: the page's 480 less 17): the one aimed up 4
        // below its top once the page has scrolled, the one aimed down at its foot while lines lie below (longplay 3436
        // and 3447 s).
        string step = $"{_frame / 8 % 4}";
        if (_mailTop > 0) screen.Quad("menu_up_" + step, Left + 480 - 17, Top + 4, 16, 16, white);
        if (_mailTop + MailRows < lines.Count) screen.Quad("menu_marker_" + step, Left + 480 - 17, Top + Height - 15, 16, 16, white);
        screen.Clip = null;
        // The foot: the square's Topic Search and the shoulder buttons' shields, rising from below the screen (tskUmnMailInfo:
        // its window from 480 to 386, MoveSlide by 3 at 30 Hz).
        float rise = RetailMenuScreen.Slid(FootRise, steps);
        screen.Quad("menu_button_1", 66, 410 + rise, 22, 24, white);
        screen.Text(":Topic Search", 88, 412 + rise, white, edged: true);
        // The shields stand L2, L1, R1, R2 (sprites 17, 16, 18, 19).
        foreach (var (shield, at) in new[] { (17, 0), (16, 1), (18, 2), (19, 3) }) screen.Quad($"umn_sprite_{shield}", 256 + 26 * at, 409 + rise, 22, 26, white);
    }

    private static int LastIndexOf(IReadOnlyList<int> list, int value)
    {
        for (int index = list.Count - 1; index >= 0; index--) if (list[index] == value) return index;
        return -1;
    }

    /// <summary>
    /// The mail folder's list (tskUmnMailFolder): the mails newest first, four rows 64 apart, each a mail's header as the
    /// mail screen shows it with its state's icon (the read mail's pages, an unread one's arrow), the cursor at the left
    /// of its row, the count above and the chosen mail's state at the foot (longplay 3624 s). The bars' shades are the
    /// longplay's.
    /// </summary>
    private void FolderWindows(RetailMenuScreen screen, GameState state, int steps)
    {
        var white = Vector4.One;
        screen.Quad("", RetailMenuScreen.Slid(-PathSlide, steps), 8, 254, 32, UmnBar);
        int nameShift = RetailMenuScreen.Slid(PathNamesFrom - 15, steps);
        float mailEnd = screen.Text("Mail", 15 + nameShift, 12, white, edged: true).X - nameShift;
        screen.Text("/Folder", mailEnd + RetailMenuScreen.Slid(PathNamesFrom - (int)mailEnd, steps), 12, white, edged: true);
        int count = state.MailBox.Count;
        // The count stands on a ribbon (tskUmnMailExWin: eRibbonSet type 3), 256 by 24 at y 48, sliding in from x −272 by
        // MoveSlide with 3, shaded down its height from 0x60 0x40 0x80 to 0x00 0x20 0x34 at alpha 0x30 of 0x80.
        float ribbon = -RetailMenuScreen.Slid(CountSlide, steps);
        // The screen layer is 224 lines high, so the shade is drawn a line (two of the frame's rows) at a time; and mixed in
        // display values, as the PS2 mixes.
        for (int line = 0; line < 12; line++)
            screen.Quad("", ribbon, 48 + 2 * line, 256, 2, Vector4.Lerp(CountTop, CountBottom, (2 * line + 0.5f) / 23f), blend: "display");
        screen.Text($"Num {RetailMenuScreen.Pad(Math.Min(_folderCursor + 1, count), 2)}/{RetailMenuScreen.Pad(count, 2)}", 158 + ribbon, 47, white, edged: true);
        int top = Math.Clamp(_folderCursor - (FolderRows - 1), 0, Math.Max(0, count - FolderRows));
        // The rows are windows from 32, 96, 64 apart (tskUmnMailFolder), each sliding in from the left, from −448.
        screen.Offset = new Vector2(-RetailMenuScreen.Slid(FolderSlide, steps), 0f);
        for (int row = 0; row < FolderRows && top + row < count; row++)
        {
            int id = state.MailBox[count - 1 - (top + row)];
            if (Mails?.Invoke(id) is not { } mail) continue;
            float dy = 48 + 64 * row;
            screen.Quad("", 32, 49 + dy, 439, 50, UmnHeader);
            screen.Quad(state.MailRead(id) ? "umn_sprite_10" : "umn_sprite_8", 52, 51 + dy, 38, 48, white);
            screen.Quad("umn_sprite_5", 91, 52 + dy, 20, 24, white);
            screen.Quad("umn_sprite_4", 91, 75 + dy, 20, 24, white);
            screen.Text(mail.Subject, 110, 51 + dy, white, edged: true);
            screen.Text(mail.Sender, 110, 75 + dy, white, edged: true);
            screen.Quad("", 435, 62 + dy, 16, 16, UmnSquare);
            if (top + row == _folderCursor) screen.Quad("menu_arrow_0", 16 - screen.Offset.X, 66 + dy, 16, 16, white);
        }
        screen.Offset = Vector2.Zero;
        float rise = RetailMenuScreen.Slid(FootRise, steps);
        // The foot is tskUmnMailInfo's window, which MenuInfoWindow draws (its WindowDX's callback, 0x27a108): the menus'
        // help panel, rising from below the screen to stand from 384 to 438 (longplay 3624 s).
        string info = "";
        if (_folderCursor < count)
        {
            int mid = state.MailBox[count - 1 - _folderCursor];
            string readLabel = state.MailRead(mid) ? "Old" : "New";
            string attLabel = state.MailAttachmentState(mid) switch { 1 => "Attachment", 2 => "Downloaded", _ => "No attachments." };
            info = $"{readLabel}/{attLabel}";
        }
        HelpPanel(screen, info, 384 + rise, 438 + rise);
    }

    private const int FolderRows = 4, FolderSlide = 32 + 448, CountSlide = 272;

    /// <summary>The mail page's half sizes once open, and as it starts to open (tskUmnMailDisp).</summary>
    private const int PageHalfWidth = 240, PageHalfHeight = 147, PageOpening = 6;

    /// <summary>How far the path's bar slides in, where its names slide in from, how far the foot rises, and how far the header and the buttons' line slide in.</summary>
    private const int PathSlide = 256, PathNamesFrom = 288, FootRise = 480 - 386, HeaderSlide = 512, ButtonsSlide = 256;

    private void SaveWindows(RetailMenuScreen screen, RetailCatalog.SaveMenuText text)
    {
        var white = Vector4.One;
        // The steps that take time move on by themselves.
        if (_save == SaveStep.Checking && _frame - _saveSince >= CheckingFrames) { ListSaves(); _save = SaveStep.Files; }
        int transferFrames = _saveLoading ? LoadingFrames : SavingFrames;
        if (_save == SaveStep.Saving && _frame - _saveSince >= transferFrames && _saveCursor < _saveFiles.Count)
        {
            int slot = _saveFiles[_saveCursor].Slot;
            if (_saveLoading)
            {
                _save = SaveStep.None;
                _saveLoading = false;
                CloseMenu();
                LoadRequested?.Invoke(slot);
                return;
            }
            SaveRequested?.Invoke(slot);
            ListSaves();
            _saveCursor = Math.Max(0, _saveFiles.FindIndex(file => file.Slot == slot));
            _save = SaveStep.Done;
        }
        string card = _saveCard < text.Cards.Length ? text.Cards[_saveCard] : "";
        // A card message ends with the card's name, its words after the message's own "MEMORY CARD ".
        string Named(string message)
        {
            for (int overlap = Math.Min(message.Length, card.Length); overlap > 0; overlap--)
                if (message.EndsWith(card[..overlap], StringComparison.Ordinal)) return message + card[overlap..];
            return message + card;
        }
        string heading = _saveLoading ? text.LoadTitle : text.Title;
        TitleBand(screen, _save == SaveStep.Card ? heading : heading + (_saveCard < text.Suffixes.Length ? text.Suffixes[_saveCard] : ""), 334);

        string help = "";
        bool marker = false;
        switch (_save)
        {
            case SaveStep.Card:
            case SaveStep.Checking:
            {
                // The card list slides in a third of the way each 30 Hz step, as the Tech Attacks' question does.
                float x = 128f + (540f - 128f) * MathF.Pow(2f / 3f, (_frame - _saveIn) / 2);
                screen.Quad("", x + 40, 163, 203, 15, RetailMenuScreen.TitleColour);
                screen.Letters(text.Select, x + 6, 163);
                screen.Window(x, 178, 243, 75);
                screen.Edge(x, 178, 243, 75);
                for (int index = 0; index < text.Cards.Length && index < 3; index++)
                {
                    float top = 181 + 24 * index;
                    screen.Text(text.Cards[index], x + 19, top, index == 1 ? new Vector4(0.39f, 0.39f, 0.39f, 1f) : null, edged: true);
                    if (index == _saveCard) screen.Quad($"menu_arrow_{_frame / 4 % 8}", x + 2, top + 2, 16, 16, white);
                }
                if (_save == SaveStep.Checking)
                {
                    SaveBar(screen, (_frame - _saveSince) / (float)CheckingFrames);
                    help = Named(text.Checking) + text.Notice;
                }
                else help = _saveLoading ? text.LoadPickCard : text.PickCard;
                break;
            }
            case SaveStep.Files:
            {
                int first = Math.Clamp(_saveCursor - 1, 0, Math.Max(0, _saveFiles.Count - 3));
                for (int row = 0; row < 3 && first + row < _saveFiles.Count; row++)
                    SaveFile(screen, text, 52 + 112 * row, first + row, first + row == _saveCursor);
                help = _saveLoading
                    ? (_saveFiles.Count == 0 ? Named(text.LoadNoData) + "." : text.LoadPickFile)
                    : text.PickFile;
                break;
            }
            default:
            {
                // The chosen file alone stays: where it stood in the list while the question is asked, then 48 lower than
                // the list's first while it saves and after (longplay 1885.5 and 1889.8 s).
                int first = Math.Clamp(_saveCursor - 1, 0, Math.Max(0, _saveFiles.Count - 3));
                if (_saveCursor < _saveFiles.Count) SaveFile(screen, text, _save == SaveStep.Confirm ? 52 + 112 * (_saveCursor - first) : 100, _saveCursor, true);
                bool fresh = _saveCursor < _saveFiles.Count && _saveFiles[_saveCursor].Header == null;
                if (_save == SaveStep.Confirm)
                {
                    float x = 161f + (540f - 161f) * MathF.Pow(2f / 3f, (_frame - _saveIn) / 2);
                    screen.Quad("", x + 40, 210, 165, 15, RetailMenuScreen.TitleColour);
                    screen.Letters(text.Select, x + 6, 210);
                    screen.Window(x, 225, 205, 97);
                    screen.Edge(x, 225, 205, 97);
                    screen.Quad("", x + 2, 262, 201, 1, new Vector4(0.62f, 0.62f, 0.64f, 1f));
                    screen.Text(text.Question, x + (205 - screen.TextWidth(text.Question)) / 2, 230, edged: true);
                    for (int answer = 0; answer < 2 && answer < text.Answers.Length; answer++)
                    {
                        float top = 276 + 24 * answer, left = x + (205 - screen.TextWidth(text.Answers[answer])) / 2;
                        screen.Text(text.Answers[answer], left, top, edged: true);
                        if (_saveYes == (answer == 0)) screen.Quad($"menu_arrow_{_frame / 4 % 8}", left - 18, top + 2, 16, 16, white);
                    }
                    help = _saveLoading
                        ? Named(text.LoadConfirm) + "?"
                        : fresh ? Named(text.NewData) + "." : text.Overwrite;
                }
                else if (_save == SaveStep.Saving)
                {
                    string busy = _saveLoading ? text.LoadBusy : text.Busy;
                    screen.Text(busy, 256 - screen.TextWidth(busy) / 2, 252, edged: true);
                    SaveBar(screen, (_frame - _saveSince) / (float)transferFrames);
                    help = (_saveLoading ? Named(text.Loading) : Named(text.Saving)) + text.Notice;
                }
                else
                {
                    help = text.Complete;
                    marker = true;
                }
                break;
            }
        }
        // The panel stands where each step puts it (longplay 1876.75 to 1890.25 s): the card's question, the overwrite
        // question and the completion from 373 to 428, the check from 347 to 426, the files' line from 399 to 430 and
        // the saving from 331 to 410.
        var (panelTop, panelBottom) = _save switch
        {
            SaveStep.Checking => (347f, 426f),
            SaveStep.Files => (399f, 430f),
            SaveStep.Saving => (331f, 410f),
            _ => (373f, 428f),
        };
        var end = HelpPanel(screen, help, panelTop, panelBottom);
        if (marker) screen.Quad($"menu_marker_{_frame / 8 % 4}", end.X + 8, end.Y + 8, 16, 16, white);
    }

    /// <summary>The check's and the saving's bar, filled to <paramref name="share"/>.</summary>
    private static void SaveBar(RetailMenuScreen screen, float share)
    {
        screen.Quad("", 124, 295, 258, 8, new Vector4(0.2f, 0.2f, 0.22f, 1f));
        screen.Quad("", 124, 295, 258 * Math.Clamp(share, 0f, 1f), 8, new Vector4(0.5f, 0.84f, 0.73f, 1f));
    }

    /// <summary>One file of the Save screen's list at <paramref name="y"/>, the arrow at it when it is chosen.</summary>
    private void SaveFile(RetailMenuScreen screen, RetailCatalog.SaveMenuText text, float y, int index, bool chosen)
    {
        var white = Vector4.One;
        var (_, header, picture) = _saveFiles[index];
        float after = screen.Letters(text.Number, 24, y);
        screen.Figures(RetailMenuScreen.Pad(index + 1, 2), after + 4, y, large: true);
        screen.Quad("", 160, y, 335, 13, RetailMenuScreen.TitleColour);
        // The leader's name in the level's label, "Shion:Lv".
        string label = text.LevelLabel;
        int colon = label.IndexOf(':');
        string name = header != null ? header.Leader : colon > 0 ? label[..colon] : "";
        float at = screen.Letters(name + (colon >= 0 ? label[colon..] : ""), 168, y - 2);
        if (header != null) screen.Figures(RetailMenuScreen.Pad(header.Level, 2), at + 6, y + 1);
        else screen.Letters("--", at + 6, y - 2);
        screen.Window(30, y + 13, 130, 95);
        screen.Window(160, y + 13, 335, 95);
        screen.Edge(30, y + 13, 465, 95);
        // The field as the player saw it when saving, in the picture box.
        if (picture.Length > 0 && header?.Picture is { } view)
        {
            _pictures.TryAdd(picture, view);
            screen.Quad(picture, 31, y + 13, 128, 95, white);
        }
        screen.Text(header != null ? header.First : text.NewFile, 163, y + 14, edged: true);
        if (header != null) screen.Text(header.Second, 163, y + 40, edged: true);
        screen.Letters(text.Time, 228 - RetailMenuScreen.LettersWidth(text.Time), y + 68);
        screen.Letters(text.Money, 228 - RetailMenuScreen.LettersWidth(text.Money), y + 84);
        if (header != null)
        {
            long seconds = (long)header.Seconds;
            screen.Figures($"{RetailMenuScreen.Pad((int)Math.Min(99, seconds / 3600), 2)}:{RetailMenuScreen.Pad((int)(seconds / 60 % 60), 2)}:{RetailMenuScreen.Pad((int)(seconds % 60), 2)}", 232, y + 66, large: true);
            float end = screen.Figures(RetailMenuScreen.Pad(header.Gold, 9), 232, y + 82, large: true);
            screen.Letters("G", end, y + 82);
            // The members' faces, 20 by 24 a step of 20 apart (FileThumbnailDisp: from the entry's 0xc4 across and 0x3a down;
            // the longplay's at 356, y + 69 at 1880 s).
            int shown = 0;
            foreach (int member in header.Members)
                if (shown < 3 && member >= 1 && member <= SaveFaces.Length)
                    screen.Quad($"menu_save_face_{SaveFaces[member - 1]}", 356 + 20 * shown++, y + 69, 20, 24, white);
        }
        else
        {
            screen.Figures("--:--:--", 232, y + 66, large: true);
            screen.Figures("---------", 232, y + 82, large: true);
        }
        if (chosen) screen.Quad($"menu_arrow_{_frame / 4 % 8}", 14, y + 43, 16, 16, white);
    }

    /// <summary>Where the members' windows stand while the Characters screen picks one (the third's place is not seen in the longplay).</summary>
    private static readonly (float X, float Y)[] PickPlaces = { (16, 66), (258, 66), (16, 172) };

    private void CharsWindows(RetailMenuScreen screen, RetailCatalog.CharsMenuText text)
    {
        if (_state == null) return;
        var members = Members();
        if (members.Count == 0) return;
        var white = Vector4.One;
        int user = EtherUser(members);
        var v = _state.Vitals(user);
        TitleBand(screen, text.Title);
        if (_charsPicking)
        {
            // The members' windows across the top, the arrow at the one the cursor stands on, and the square's hint.
            screen.Quad("menu_button_1", 271, 12, 22, 24, white);
            screen.Text(": " + text.Lead, 296, 11, edged: true);
            for (int index = 0; index < members.Count; index++)
            {
                (float x, float y) = PickPlaces[Math.Min(index, PickPlaces.Length - 1)];
                MemberWindow(screen, x, y, members[index], "Combatant", exp: false);
                if (members[index] == user) screen.Quad($"menu_arrow_{_frame / 4 % 8}", x + 2, y + 30, 16, 16, white);
            }
            HelpPanel(screen, text.Pick);
            return;
        }
        // The member's window stands higher here than on the other screens, its foot clear of the T.Pts band (longplay 1606 s).
        MemberWindow(screen, 265, 26, user, "Combatant", exp: true);
        int[] points = { v.TechPoints, v.EtherPoints, v.SkillPoints };
        for (int band = 0; band < 3 && band < text.Points.Length; band++)
            PointsBand(screen, text.Points[band], points[band], 263, 125 + 28 * band, 249, 275, 28);
        if (members.Count > 1)
        {
            screen.Quad("menu_tab_l1", 7, 213, 29, 20, white);
            screen.Quad("menu_tab_r1", 476, 213, 29, 20, white);
        }
        screen.Quad("", 289, 212, 100, 15, RetailMenuScreen.TitleColour);
        screen.Letters("Menu", 273, 212);
        float height = 3 + 24 * text.Entries.Length;
        screen.Window(264, 227, 125, height);
        screen.Fill(false, 265, 229, 15, height - 4, EtherColumn);
        screen.Edge(264, 227, 125, height);
        for (int index = 0; index < text.Entries.Length; index++)
        {
            float top = 230 + 24 * index;
            screen.Text(text.Entries[index], 284, top, edged: true);
            if (index == _charsCursor) screen.Quad($"menu_arrow_{_frame / 4 % 8}", 266, top + 2, 16, 16, white);
        }
        // The stats in three columns, each label ending where its figures begin; their figures stand upright (longplay 1606 s).
        screen.Window(16, 313, 478, 63);
        screen.Edge(16, 313, 478, 63);
        int agility = _state.Units?.Numbered(user) is { } unit ? unit.Agility : 0;
        var eq = v.EquipBonuses(_state.Units);
        var stats = new (int Value, int Digits)[]
        {
            (v.Attack + eq.Str, 3), (v.Defense + eq.Vit, 3), (v.EtherAttack + eq.Eatk, 3), (v.EtherDefense + eq.Edef, 3),
            (v.Dexterity + eq.Dex, 2), (v.Evasion + eq.Eva, 2), (agility, 2),
        };
        // Where each column's labels end (fitted to the longplay at 1606 s: 61, 221 and 378 are their last lit texels).
        float[] ends = { 64, 224, 381 }, figures = { 104, 264, 424 };
        for (int stat = 0; stat < stats.Length && stat < text.Stats.Length; stat++)
        {
            int column = stat / 3;
            float top = 314 + 21 * (stat % 3);
            screen.Letters(text.Stats[stat], ends[column] - RetailMenuScreen.LettersWidth(text.Stats[stat]), top);
            string shown = RetailMenuScreen.Pad(stats[stat].Value, stats[stat].Digits);
            screen.Figures(shown, figures[column] - 11 * shown.Length, top + 1, large: true);
        }
        if (_charsSub is CharsSubStep.Equip or CharsSubStep.EquipPick)
        {
            string arrow = $"menu_arrow_{_frame / 4 % 8}";
            string EquipName(int kind, int id) => id > 0 && ItemName?.Invoke(kind, id) is { Length: > 0 } n ? n : "---";
            screen.Window(16, 66, 236, 150);
            screen.Edge(16, 66, 236, 150);
            string[] labels =
            {
                EquipName(1, v.WeaponId),
                EquipName(3, v.ArmorId),
                EquipName(3, v.Accessories[0]),
                EquipName(3, v.Accessories[1]),
                EquipName(3, v.Accessories[2]),
            };
            for (int i = 0; i < labels.Length; i++)
            {
                float top = 74 + 26 * i;
                screen.Text(labels[i], 38, top, edged: true);
                if (i == _charsSubCursor) screen.Quad(arrow, 20, top + 2, 16, 16, white);
            }
            if (_charsSub == CharsSubStep.EquipPick)
            {
                var options = EquippableForSlot(v, _charsSubCursor);
                screen.Window(264, 66, 230, 150);
                screen.Edge(264, 66, 230, 150);
                int first = Math.Max(0, _equipPickCursor - 4);
                for (int row = 0; row < 5 && first + row < options.Count; row++)
                {
                    int idx = first + row;
                    float top = 74 + 26 * row;
                    screen.Text(options[idx].Name, 286, top, edged: true);
                    if (idx == _equipPickCursor) screen.Quad(arrow, 268, top + 2, 16, 16, white);
                }
            }
            HelpPanel(screen, text.Help.Length > 0 ? text.Help[0] : "");
            return;
        }
        if (_charsSub == CharsSubStep.Stats)
        {
            string arrow = $"menu_arrow_{_frame / 4 % 8}";
            screen.Window(16, 66, 236, 230);
            screen.Edge(16, 66, 236, 230);
            string[] statNames = { "HP", "EP", "STR", "VIT", "EATK", "EDEF", "DEX", "EVA" };
            for (int i = 0; i < 8; i++)
            {
                float top = 74 + 26 * i;
                int now = ParaNow(v, i), cap = ParaMax(i), cost = ParaUpCost(v.CharacterId, i, now);
                bool can = now < cap && v.TechPoints >= cost;
                string shown = now >= cap ? $"{statNames[i]} {now}  MAX" : $"{statNames[i]} {now}  {cost}";
                screen.Text(shown, 38, top, can ? null : new Vector4(0.5f, 0.5f, 0.5f, 1f), edged: true);
                if (i == _charsSubCursor) screen.Quad(arrow, 20, top + 2, 16, 16, white);
            }
            HelpPanel(screen, text.Help.Length > 2 ? text.Help[2] : "");
            return;
        }
        HelpPanel(screen, _charsCursor < text.Help.Length ? text.Help[_charsCursor] : "");
    }

    private static readonly (int Kind, string Label)[] ItemTabs =
    {
        (0, "Items"), (1, "Weapons"), (2, "Ammo"), (3, "Accessories"), (10, "Special"),
    };

    private List<(int Kind, int Id, int Count)> OwnedItems()
    {
        var owned = new List<(int, int, int)>();
        if (_state == null) return owned;
        int tabKind = ItemTabs[Math.Clamp(_itemsTab, 0, ItemTabs.Length - 1)].Kind;
        foreach (var (kind, id, count) in _state.Inventory)
            if (kind == tabKind && count > 0) owned.Add((kind, id, count));
        return owned;
    }

    // 0x36d890 stat index map into paraup.bin (HP=6, EP=7, STR=0, VIT=1, EATK=2, EDEF=3, DEX=4, EVA=5).
    private static readonly int[] ParaUpMap = { 6, 7, 0, 1, 2, 3, 4, 5 };
    private static readonly int[] ParaUpDefaultRate = { 200, 140, 200, 180, 200, 180, 200, 200 };
    private static readonly int[] ParaUpDefaultBase = { 10, 8, 10, 9, 10, 8, 20, 20 };

    private static int ParaNow(GameState.CharacterVitals v, int stat) => stat switch
    {
        0 => v.MaxHp, 1 => v.MaxEp, 2 => v.Attack, 3 => v.Defense,
        4 => v.EtherAttack, 5 => v.EtherDefense, 6 => v.Dexterity, _ => v.Evasion,
    };

    // MenuParaUpMaxGet (SLUS_204.69 0x2914b0): highest stat among active party members (HP floored to 10, EP floored to even).
    private int ParaMax(int stat)
    {
        if (_state == null) return 0;
        int max = 0;
        foreach (int member in Members())
            max = Math.Max(max, ParaNow(_state.Vitals(member), stat));
        if (stat == 0) return (max / 10) * 10;
        if (stat == 1) return max & ~1;
        return max;
    }

    // MenuParaNextPointGet (0x291570) + MenuParaPtRateGet (0x2913c0) + MenuParaPtBaseGet (0x2913e8).
    private int ParaUpCost(int characterId, int stat, int now)
    {
        int mapped = ParaUpMap[Math.Clamp(stat, 0, 7)];
        int rate = ParaUpDefaultRate[mapped], baseCost = ParaUpDefaultBase[mapped];
        if (ParaUpData != null && characterId >= 1 && characterId <= 8)
        {
            int rateOff = (characterId - 1) * 16 + mapped * 2;
            int baseOff = 0x80 + rateOff;
            if (baseOff + 2 <= ParaUpData.Length)
            {
                rate = BitConverter.ToUInt16(ParaUpData, rateOff);
                baseCost = BitConverter.ToUInt16(ParaUpData, baseOff);
            }
        }
        int scaled = stat == 0 ? now / 10 : now;
        return baseCost + (rate * scaled) / 99;
    }

    // SkillGetPtGet (SLUS_204.69 0x2b6a08): S.Pts cost at skilldat.bin offset 0x7e + skill * 2.
    private int SkillExtractCost(int skill)
    {
        if (skill <= 0) return 0;
        if (SkillData != null && 0x7e + skill * 2 + 2 <= SkillData.Length)
            return BitConverter.ToUInt16(SkillData, 0x7e + skill * 2);
        return 60;
    }

    private string SkillLabel(int skill) =>
        SkillTexts is { } texts && skill >= 1 && skill <= texts.Length && texts[skill - 1].Name.Length > 0
            ? texts[skill - 1].Name
            : $"Skill {skill}";

    private string SkillHelp(int skill) =>
        SkillTexts is { } texts && skill >= 1 && skill <= texts.Length && texts[skill - 1].Description.Length > 0
            ? string.Join("\n", texts[skill - 1].Description)
            : "";

    private void ItemsWindows(RetailMenuScreen screen)
    {
        if (_state == null) return;
        var white = Vector4.One;
        var greyed = new Vector4(0.45f, 0.45f, 0.45f, 1f);
        string arrow = $"menu_arrow_{_frame / 4 % 8}";
        var (tabKind, tabLabel) = ItemTabs[Math.Clamp(_itemsTab, 0, ItemTabs.Length - 1)];
        string baseTitle = Entries.Length > 0 ? Entries[0].Name : "Items";
        TitleBand(screen, _itemsTab == 0 ? baseTitle : $"{baseTitle}/{tabLabel}");
        screen.Quad("menu_tab_l1", 16, 44, 29, 20, white);
        screen.Quad("menu_tab_r1", 247, 44, 29, 20, white);
        var owned = OwnedItems();
        screen.Window(16, 66, 260, 300);
        screen.Edge(16, 66, 260, 300);
        int first = Math.Clamp(_itemsCursor - 4, 0, Math.Max(0, owned.Count - 10));
        for (int row = 0; row < 10 && first + row < owned.Count; row++)
        {
            var (kind, id, count) = owned[first + row];
            float top = 74 + 26 * row;
            string name = ItemName?.Invoke(kind, id) ?? "";
            bool usable = kind == 0 && (_state.Units?.ItemMenuUse(id) ?? 0) is 1 or 2;
            screen.Text($"{name} x{count}", 38, top, kind == 0 && !usable ? greyed : null, edged: true);
            if (first + row == _itemsCursor) screen.Quad(arrow, 20, top + 2, 16, 16, white);
        }
        if (owned.Count == 0) screen.Text("No items.", 38, 74, edged: true);
        var members = Members();
        int targetMode = _items == ItemsStep.Target && _itemsCursor < owned.Count ? (_state.Units?.ItemMenuUse(owned[_itemsCursor].Id) ?? 0) : 0;
        for (int i = 0; i < members.Count; i++)
        {
            float top = 66 + 102 * i;
            MemberWindow(screen, 286, top, members[i], "Target", exp: false);
            if (_items == ItemsStep.Target && (targetMode == 2 || i == _itemsTarget)) screen.Quad(arrow, 288, top + 30, 16, 16, white);
        }
        string help = Entries.Length > 0 ? Entries[0].Help : "";
        if (tabKind == 0 && _itemsCursor < owned.Count && ItemTexts is { } it && owned[_itemsCursor].Id >= 1 && owned[_itemsCursor].Id <= it.Length && it[owned[_itemsCursor].Id - 1].Description.Length > 0)
            help = string.Join("\n", it[owned[_itemsCursor].Id - 1].Description);
        HelpPanel(screen, help);
    }

    private void SkillsWindows(RetailMenuScreen screen)
    {
        if (_state == null) return;
        var members = Members();
        if (members.Count == 0) return;
        var white = Vector4.One;
        string arrow = $"menu_arrow_{_frame / 4 % 8}";
        int user = EtherUser(members);
        var v = _state.Vitals(user);
        TitleBand(screen, Entries.Length > 3 ? Entries[3].Name : "Skills");
        PointsBand(screen, "S.Pts", v.SkillPoints);
        MemberWindow(screen, 265, 32, user, "Combatant", exp: false);
        // MenuSkillListMain (SLUS_204.69 0x2b8df8): list window width 270 (0x10e).
        screen.Window(16, 150, 478, 210);
        screen.Edge(16, 150, 478, 210);
        string help = Entries.Length > 3 ? Entries[3].Help : "";
        if (_skills == SkillsStep.Menu)
        {
            string[] opts = { "Extract", "Set" };
            for (int i = 0; i < opts.Length; i++)
            {
                float top = 166 + 28 * i;
                screen.Text(opts[i], 40, top, edged: true);
                if (i == _skillsCursor) screen.Quad(arrow, 22, top + 2, 16, 16, white);
            }
        }
        else if (_skills == SkillsStep.Extract)
        {
            for (int s = 0; s < 3; s++)
            {
                int acc = v.Accessories[s];
                int sk = acc > 0 && _state.Units != null ? _state.Units.AccessorySkill(acc) : 0;
                bool known = sk > 0 && v.ExtractedSkills.Contains(sk);
                int cost = SkillExtractCost(sk);
                float top = 166 + 28 * s;
                string accName = acc > 0 && ItemName?.Invoke(3, acc) is { Length: > 0 } an ? an : "---";
                string line = sk > 0 ? $"{accName}  {SkillLabel(sk)} {(known ? "OK" : $"{cost}")}" : accName;
                screen.Text(line, 40, top, edged: true);
                if (s == _skillsSlot) { screen.Quad(arrow, 22, top + 2, 16, 16, white); if (sk > 0 && SkillHelp(sk).Length > 0) help = SkillHelp(sk); }
            }
        }
        else
        {
            for (int i = 0; i < v.ExtractedSkills.Count && i < 6; i++)
            {
                int sk = v.ExtractedSkills[i];
                bool eq = Array.IndexOf(v.EquippedSkills, sk) >= 0;
                float top = 166 + 26 * i;
                screen.Text($"{SkillLabel(sk)} {(eq ? "E" : "")}", 40, top, edged: true);
                if (i == _skillsPick) { screen.Quad(arrow, 22, top + 2, 16, 16, white); if (SkillHelp(sk).Length > 0) help = SkillHelp(sk); }
            }
            if (v.ExtractedSkills.Count == 0) screen.Text("No items.", 40, 166, edged: true);
        }
        HelpPanel(screen, help);
    }

    private List<int> UnlockedAgwsUnits()
    {
        var list = new List<int>();
        if (_state == null) return list;
        int mask = _state.TakeAgws;
        for (int bit = 0; bit < 16; bit++)
            if ((mask & (1 << bit)) != 0) list.Add(17 + bit);
        return list;
    }

    // Retail A.G.W.S. menu strings from SLUS_204.69 0x2c7c20..0x2c7f38.
    private static readonly (string Title, string Help)[] AgwsMenuEntries =
    {
        ("Equip", "Equip weapons and accessories."),
        ("Unequip", "Unequip current weapons and accessories."),
        ("Pilot", "Assign pilots to A.G.W.S."),
        ("Cancel", "View weapons and accessories for A.G.W.S."),
    };

    private static readonly string[] AgwsSlotNames =
    {
        "R. Arm", "L. Arm", "R. Shoulder", "L. Shoulder", "R. Alt", "L. Alt",
        "Accessory 1", "Accessory 2", "Accessory 3",
    };

    private List<(int Kind, int Id, string Name)> AgwsEquippableForSlot(int slot)
    {
        int kind = slot < 6 ? 1 : 3;
        var list = new List<(int, int, string)> { (kind, 0, "---") };
        if (_state == null) return list;
        foreach (var (k, id, count) in _state.Inventory)
        {
            if (k != kind || count <= 0 || id <= 0) continue;
            if (_state.Units != null)
            {
                if (kind == 1)
                {
                    // A.G.W.S. weapons clear the character flag 0x4000 in batdat.bin section 7.
                    if (_state.Units.Weapon(id) is not { } w || (w.Flags & 0x4000) != 0) continue;
                }
                else
                {
                    if (_state.Units.Accessory(id) is not { } a || (a.Flags & 0x0800) != 0) continue;
                }
            }
            string name = ItemName?.Invoke(kind, id) ?? "";
            if (name.Length > 0) list.Add((kind, id, name));
        }
        return list;
    }

    private string AgwsPilotName(int agwsUnitId)
    {
        if (_state == null) return "---";
        foreach (int mid in Members())
        {
            var v = _state.Vitals(mid);
            if (v.AgwsId == agwsUnitId) return v.Name;
        }
        return "---";
    }

    private void AgwsWindows(RetailMenuScreen screen)
    {
        if (_state == null) return;
        var unlocked = UnlockedAgwsUnits();
        var white = Vector4.One;
        string arrow = $"menu_arrow_{_frame / 4 % 8}";
        string title = _agwsSub switch
        {
            AgwsSubStep.EquipSlot or AgwsSubStep.EquipPick => "A.G.W.S. / Equip",
            AgwsSubStep.UnequipSlot => "A.G.W.S. / Unequip",
            AgwsSubStep.Pilot => "A.G.W.S. / Assign Pilot",
            _ => Entries.Length > 5 ? Entries[5].Name : "A.G.W.S.",
        };
        TitleBand(screen, title);
        screen.Window(16, 66, 478, 300);
        screen.Edge(16, 66, 478, 300);
        if (unlocked.Count == 0)
        {
            screen.Text("No A.G.W.S.", 40, 86, edged: true);
            HelpPanel(screen, "Select an A.G.W.S.");
            return;
        }
        int selectedUnit = unlocked[Math.Clamp(_agwsCursor, 0, unlocked.Count - 1)];
        var loadout = _state.Agws(selectedUnit);
        if (_agwsSub == AgwsSubStep.List)
        {
            for (int i = 0; i < Math.Min(4, unlocked.Count); i++)
            {
                int uid = unlocked[i];
                var l = _state.Agws(uid);
                var p = _state.LiveAgwsParts(uid);
                int wagl = 0;
                if (_state.Units != null)
                    for (int s = 0; s < 6; s++) wagl += _state.Units.WeaponWeight(l.Weapons[s]);
                float top = 80 + 70 * i;
                screen.Text($"{AgwsLabel(uid)}  Pilot: {AgwsPilotName(uid)}", 40, top, edged: true);
                screen.Text($"HP+{p.Hp} STR+{p.Strength} VIT+{p.Vitality} EDEF+{p.EtherDefence} AGL+{p.Agility} W.AGL {wagl}", 48, top + 24, edged: true);
                if (i == _agwsCursor) screen.Quad(arrow, 22, top + 2, 16, 16, white);
            }
            HelpPanel(screen, "Select an A.G.W.S.");
            return;
        }
        if (_agwsSub == AgwsSubStep.Menu)
        {
            screen.Text($"{AgwsLabel(selectedUnit)}  Pilot: {AgwsPilotName(selectedUnit)}", 34, 74, edged: true);
            for (int i = 0; i < AgwsMenuEntries.Length; i++)
            {
                float top = 110 + 34 * i;
                screen.Text(AgwsMenuEntries[i].Title, 44, top, edged: true);
                if (i == _agwsSubCursor) screen.Quad(arrow, 24, top + 2, 16, 16, white);
            }
            HelpPanel(screen, AgwsMenuEntries[Math.Clamp(_agwsSubCursor, 0, AgwsMenuEntries.Length - 1)].Help);
            return;
        }
        if (_agwsSub is AgwsSubStep.EquipSlot or AgwsSubStep.UnequipSlot)
        {
            screen.Text($"{AgwsLabel(selectedUnit)}", 34, 74, edged: true);
            for (int s = 0; s < AgwsSlotNames.Length; s++)
            {
                int id = s < 6 ? loadout.Weapons[s] : loadout.Accessories[s - 6];
                string item = id > 0 ? (ItemName?.Invoke(s < 6 ? 1 : 3, id) ?? $"#{id}") : "Nothing equipped.";
                float top = 102 + 27 * s;
                screen.Text($"{AgwsSlotNames[s]}: {item}", 44, top, edged: true);
                if (s == _agwsSlotCursor) screen.Quad(arrow, 24, top + 2, 16, 16, white);
            }
            HelpPanel(screen, _agwsSub == AgwsSubStep.UnequipSlot ? "Unequip current weapons and accessories." : (_agwsSlotCursor < 6 ? "Available for weapon equip." : "Available for accessory equip."));
            return;
        }
        if (_agwsSub == AgwsSubStep.EquipPick)
        {
            var choices = AgwsEquippableForSlot(_agwsSlotCursor);
            screen.Text($"{AgwsLabel(selectedUnit)} - {AgwsSlotNames[_agwsSlotCursor]}", 34, 74, edged: true);
            int first = Math.Max(0, _agwsPickCursor - 7);
            for (int row = 0; row < 8 && first + row < choices.Count; row++)
            {
                int idx = first + row;
                float top = 104 + 28 * row;
                screen.Text(choices[idx].Name, 44, top, edged: true);
                if (idx == _agwsPickCursor) screen.Quad(arrow, 24, top + 2, 16, 16, white);
            }
            HelpPanel(screen, "Equip weapons and accessories.");
            return;
        }
        if (_agwsSub == AgwsSubStep.Pilot)
        {
            var members = Members();
            screen.Text($"{AgwsLabel(selectedUnit)} - Assign pilot", 34, 74, edged: true);
            for (int i = 0; i < members.Count; i++)
            {
                var mv = _state.Vitals(members[i]);
                float top = 108 + 32 * i;
                screen.Text(mv.AgwsId == selectedUnit ? $"{mv.Name} (Current)" : mv.Name, 44, top, edged: true);
                if (i == _agwsPickCursor) screen.Quad(arrow, 24, top + 2, 16, 16, white);
            }
            float remTop = 108 + 32 * members.Count;
            screen.Text("Remove pilot", 44, remTop, edged: true);
            if (_agwsPickCursor == members.Count) screen.Quad(arrow, 24, remTop + 2, 16, 16, white);
            HelpPanel(screen, "Assign pilots to A.G.W.S.");
        }
    }

    private void PartyWindows(RetailMenuScreen screen)
    {
        if (_state == null) return;
        var members = Members();
        var white = Vector4.One;
        string arrow = $"menu_arrow_{_frame / 4 % 8}";
        // SLUS_204.69 0x4c55a0 ("Battle Formation") and 0x4c59e0 ("Change the battle formation of the combatant.").
        TitleBand(screen, "Battle Formation");
        for (int i = 0; i < members.Count; i++)
        {
            float top = 66 + 102 * i;
            MemberWindow(screen, 16, top, members[i], "Combatant", exp: false);
            int pos = i < _state.PartyMembers.Length && _state.PartyMembers[i].Position is >= 1 and <= 9 ? _state.PartyMembers[i].Position : i + 1;
            string rowLabel = pos <= 3 ? $"Front ({pos})" : pos <= 6 ? $"Mid ({pos})" : $"Back ({pos})";
            screen.Text(_partySwap == i ? $"> {rowLabel}" : rowLabel, 270, top + 28, edged: true);
            if (i == _partyCursor) screen.Quad(arrow, 18, top + 30, 16, 16, white);
        }
        HelpPanel(screen, "Change the battle formation of the combatant.");
    }

    private List<(int Kind, int Id, string Name)> EquippableForSlot(GameState.CharacterVitals v, int slot)
    {
        int kind = slot == 0 ? 1 : 3;
        var list = new List<(int, int, string)> { (kind, 0, "---") };
        if (_state == null) return list;
        int mask = RetailUnitTable.EquipMaskFor(v.CharacterId);
        foreach (var (k, id, count) in _state.Inventory)
        {
            if (k != kind || count <= 0 || id <= 0) continue;
            if (_state.Units != null)
            {
                if (slot == 0)
                {
                    if (_state.Units.Weapon(id) is not { } w || (w.Flags & 0x4000) == 0 || (w.EquipMask & mask) == 0) continue;
                }
                else
                {
                    if (_state.Units.Accessory(id) is not { } a || (a.EquipMask & mask) == 0) continue;
                    bool isArmor = (a.Flags & 0x0800) != 0;
                    if (slot == 1 ? !isArmor : isArmor) continue;
                }
            }
            string name = ItemName?.Invoke(kind, id) ?? "";
            if (name.Length > 0) list.Add((kind, id, name));
        }
        return list;
    }

    /// <summary>Decodes one of the 6 x 128-byte plug-in records in <c>endou/umn/umntxt.bin</c>.</summary>
    public (string Title, string Description) UmnPluginText(int block)
    {
        if (UmnTextData is { } data && block >= 0 && (block + 1) * 128 <= data.Length)
        {
            int start = block * 128;
            int tEnd = Array.IndexOf(data, (byte)0, start, 32);
            string title = System.Text.Encoding.Latin1.GetString(data, start, tEnd < 0 ? 32 : tEnd - start);
            int dEnd = Array.IndexOf(data, (byte)0, start + 32, 96);
            string desc = System.Text.Encoding.Latin1.GetString(data, start + 32, dEnd < 0 ? 96 : dEnd - (start + 32));
            return (title, desc);
        }
        return block switch
        {
            0 => ("Mail Plug-in", "A client which enables the use of email functions.\nManufactured by Vector Com., Inc."),
            1 => ("Database Plug-in", "A client which enables the use of database services.\nManufactured by Omega Byte Store, Inc."),
            2 => ("Sprinkle", "A client which enables multi-array computing.\nManufactured by Magnelli Systems, Inc."),
            3 => ("EVS (Environmental Simulator)", "Environmental Simulator client.\nManufactured by Vector Industries, Inc."),
            4 => ("Code Disarm Key Plug-in", "A plug-in used to decipher coded messages.\nManufactured by Vector Com., Inc."),
            5 => ("Code Disarm Key Support Plug-in", "A module which augments the Code Disarm Key Plug-in.\nManufactured by Vector N.S.S., Inc."),
            _ => ("", ""),
        };
    }

    // Retail UmnTopMenu (OV02.OVL 0xa03eb0, strings at 0x12ef0..0x13080).
    private static readonly (string Title, string Help)[] UmnTopEntries =
    {
        ("Mail", "Read and reply to emails.\nDownload attachments."),
        ("Database", "View database relating to the\ncharacters and the Gnosis."),
        ("EVS (Environmental Simulator)", "Simulate places that you have\nbeen to previously."),
        ("Plug-in Module", "View list of Plug-ins currently\nequipped."),
    };

    // Retail Database sub-menu (OV02.OVL 0x13ea8..0x14020).
    private static readonly (string Title, string Help)[] UmnDatabaseEntries =
    {
        ("Gnosis", "View data of all the Gnosis you have encountered."),
        ("Keywords", "View keywords that you have come across."),
        ("Cancel", "Cancel."),
    };

    // Retail EVS stages (OV02.OVL UmnSimulationScriptNoTbl 0x00a10868 & strings 0x14180..0x141e8).
    public static readonly (string Name, int ScriptCode, int PlaceId, int Entry)[] EvsStages =
    {
        ("KOS-MOS Simulator", 0x300ef, 239, 3),
        ("Woglinde", 0x40149, 329, 4),
        ("Pleroma", 0x10333, 819, 1),
        ("U-TIC Battleship", 0x10419, 1049, 1),
        ("Cathedral Ship", 0x1058b, 1419, 1),
        ("Encephalon", 0x1097d, 2429, 1),
        ("Song of Nephilim", 0x10b35, 2869, 1),
    };

    private void UmnMenuWindows(RetailMenuScreen screen)
    {
        if (_state == null) return;
        var white = Vector4.One;
        string arrow = $"menu_arrow_{_frame / 4 % 8}";
        TitleBand(screen, _umnEvsView ? "Environmental Simulator" : _umnDbView ? "Database" : _umnPluginsView ? "Plug-ins" : Entries.Length > 7 ? Entries[7].Name : "U.M.N.");
        if (_umnPluginsView)
        {
            screen.Window(16, 66, 478, 220);
            screen.Edge(16, 66, 478, 220);
            for (int i = 0; i < 6; i++)
            {
                var (title, _) = UmnPluginText(i);
                float top = 80 + 30 * i;
                screen.Text(title, 40, top, edged: true);
                if (i == _umnPluginsCursor) screen.Quad(arrow, 22, top + 2, 16, 16, white);
            }
            HelpPanel(screen, UmnPluginText(_umnPluginsCursor).Description);
            return;
        }
        if (_umnEvsView)
        {
            screen.Window(16, 66, 478, 280);
            screen.Edge(16, 66, 478, 280);
            for (int i = 0; i < EvsStages.Length; i++)
            {
                float top = 80 + 30 * i;
                screen.Text(EvsStages[i].Name, 40, top, edged: true);
                if (i == _umnEvsCursor) screen.Quad(arrow, 22, top + 2, 16, 16, white);
            }
            if (_state.EvsReturn != null)
            {
                float top = 80 + 30 * EvsStages.Length;
                screen.Text("Return from EVS", 40, top, edged: true);
                if (_umnEvsCursor == EvsStages.Length) screen.Quad(arrow, 22, top + 2, 16, 16, white);
            }
            string help = _umnEvsCursor < EvsStages.Length ? $"Simulate {EvsStages[_umnEvsCursor].Name}." : "Return to the previous location.";
            HelpPanel(screen, help);
            return;
        }
        if (_umnDbView)
        {
            if (_umnDbSub == 0)
            {
                screen.Window(16, 66, 478, 140);
                screen.Edge(16, 66, 478, 140);
                for (int i = 0; i < UmnDatabaseEntries.Length; i++)
                {
                    float top = 80 + 34 * i;
                    screen.Text(UmnDatabaseEntries[i].Title, 40, top, edged: true);
                    if (i == _umnDbCursor) screen.Quad(arrow, 22, top + 2, 16, 16, white);
                }
                HelpPanel(screen, UmnDatabaseEntries[Math.Clamp(_umnDbCursor, 0, UmnDatabaseEntries.Length - 1)].Help);
                return;
            }
            screen.Window(16, 66, 478, 280);
            screen.Edge(16, 66, 478, 280);
            if (_umnDbSub == 1)
            {
                var ids = _state.EncounteredUnits.ToList();
                screen.Text($"Gnosis ({ids.Count})", 32, 72, edged: true);
                int first = Math.Max(0, _umnDbCursor - 7);
                for (int row = 0; row < 8 && first + row < ids.Count; row++)
                {
                    int idx = first + row;
                    int uid = ids[idx];
                    string name = EnemyName?.Invoke(uid) is { Length: > 0 } en ? en : $"Unit {uid}";
                    string stats = _state.Units?.Numbered(uid) is { } u ? $"HP {u.Hp} STR {u.Strength} VIT {u.Vitality}" : "";
                    float top = 102 + 26 * row;
                    screen.Text($"{name}  {stats}", 40, top, edged: true);
                    if (idx == _umnDbCursor) screen.Quad(arrow, 22, top + 2, 16, 16, white);
                }
                if (ids.Count == 0) screen.Text("No entries.", 40, 102, edged: true);
                HelpPanel(screen, UmnDatabaseEntries[0].Help);
            }
            else
            {
                var ids = _state.EtherTecIds.ToList();
                screen.Text($"Keywords ({ids.Count})", 32, 72, edged: true);
                int first = Math.Max(0, _umnDbCursor - 7);
                for (int row = 0; row < 8 && first + row < ids.Count; row++)
                {
                    int idx = first + row;
                    int id = ids[idx];
                    string name = _state.EtherTexts is { } et && id >= 1 && id <= et.Length ? et[id - 1].Name : $"Entry {id}";
                    float top = 102 + 26 * row;
                    screen.Text(name, 40, top, edged: true);
                    if (idx == _umnDbCursor) screen.Quad(arrow, 22, top + 2, 16, 16, white);
                }
                if (ids.Count == 0) screen.Text("No entries.", 40, 102, edged: true);
                HelpPanel(screen, UmnDatabaseEntries[1].Help);
            }
            return;
        }
        screen.Window(16, 66, 478, 180);
        screen.Edge(16, 66, 478, 180);
        for (int i = 0; i < UmnTopEntries.Length; i++)
        {
            float top = 80 + 34 * i;
            screen.Text(UmnTopEntries[i].Title, 40, top, edged: true);
            if (i == _umnMenuCursor) screen.Quad(arrow, 22, top + 2, 16, 16, white);
        }
        HelpPanel(screen, UmnTopEntries[Math.Clamp(_umnMenuCursor, 0, UmnTopEntries.Length - 1)].Help);
    }

    private void ShopWindows(RetailMenuScreen screen)
    {
        if (_state == null) return;
        var white = Vector4.One;
        string arrow = $"menu_arrow_{_frame / 4 % 8}";
        // MenuShopList (SLUS_204.69 0x2a41a4..0x2a41b0): y=80 (0x50), width=270 (0x10e); header 0x4c7858 "List                   Price".
        string modeTitle = _shopMode switch
        {
            ShopMode.Sell => "Sell",
            ShopMode.AgwsTuning => _shopTuningSub switch
            {
                1 => "A.G.W.S. Tuning / FHP Restoration",
                2 => "A.G.W.S. Tuning / Buy Frame",
                3 => "A.G.W.S. Tuning / Buy Generator",
                _ => "A.G.W.S. Tuning",
            },
            _ => _shopCategory is >= 1 and <= 8 ? $"Buy / {ShopCategories[_shopCategory - 1].Name}" : "Buy",
        };
        TitleBand(screen, modeTitle);
        screen.Window(16, 80, 270, 280);
        screen.Edge(16, 80, 270, 280);
        screen.Text("List                   Price", 32, 84, edged: true);
        screen.Window(296, 80, 198, 64);
        screen.Edge(296, 80, 198, 64);
        screen.Text($"{_state.Gold} G", 310, 98, edged: true);
        const int VisibleRows = 9;
        if (_shopMode == ShopMode.Sell)
        {
            var sellable = SellableItems();
            int first = Math.Max(0, _shopCursor - VisibleRows + 1);
            for (int row = 0; row < VisibleRows && first + row < sellable.Count; row++)
            {
                int idx = first + row;
                var (kind, id, name, price) = sellable[idx];
                float top = 110 + 26 * row;
                string qtyText = idx == _shopCursor && _shopQuantity > 1 ? $" x{_shopQuantity}" : "";
                screen.Text($"{name} ({_state.ItemCount(id, kind)}){qtyText}  {price * (idx == _shopCursor ? _shopQuantity : 1)}G", 38, top, edged: true);
                if (idx == _shopCursor) screen.Quad(arrow, 20, top + 2, 16, 16, white);
            }
            if (sellable.Count == 0) screen.Text("No items.", 38, 110, edged: true);
        }
        else if (_shopMode == ShopMode.AgwsTuning)
        {
            if (_shopTuningSub == 0)
            {
                for (int i = 0; i < AgwsTuningEntries.Length; i++)
                {
                    float top = 110 + 30 * i;
                    screen.Text(AgwsTuningEntries[i].Title, 38, top, edged: true);
                    if (i == _shopCursor) screen.Quad(arrow, 20, top + 2, 16, 16, white);
                }
            }
            else if (_shopTuningSub == 1)
            {
                var unlocked = UnlockedAgwsUnits();
                for (int i = 0; i < unlocked.Count; i++)
                {
                    int uid = unlocked[i];
                    var loadout = _state.Agws(uid);
                    float top = 110 + 26 * i;
                    screen.Text($"{AgwsLabel(uid)}  {loadout.DamageHp}G", 38, top, edged: true);
                    if (i == _shopCursor) screen.Quad(arrow, 20, top + 2, 16, 16, white);
                }
                if (unlocked.Count == 0) screen.Text("No A.G.W.S.", 38, 110, edged: true);
            }
            else
            {
                var unlocked = UnlockedAgwsUnits();
                int targetUnit = unlocked.Count > 0 ? unlocked[Math.Clamp(_shopTuningAgws, 0, unlocked.Count - 1)] : 0;
                if (targetUnit > 0) screen.Text($"Target: {AgwsLabel(targetUnit)}", 310, 122, edged: true);
                var parts = ShopTuningParts(_shopTuningSub == 3);
                int first = Math.Max(0, _shopCursor - VisibleRows + 1);
                for (int row = 0; row < VisibleRows && first + row < parts.Count; row++)
                {
                    int idx = first + row;
                    var (_, name, price, stats) = parts[idx];
                    float top = 110 + 26 * row;
                    screen.Text($"{name} {stats}  {price}G", 38, top, edged: true);
                    if (idx == _shopCursor) screen.Quad(arrow, 20, top + 2, 16, 16, white);
                }
                if (parts.Count == 0) screen.Text("No items.", 38, 110, edged: true);
            }
        }
        else
        {
            var stock = ShopStock();
            int first = Math.Max(0, _shopCursor - VisibleRows + 1);
            for (int row = 0; row < VisibleRows && first + row < stock.Count; row++)
            {
                int idx = first + row;
                var item = stock[idx];
                float top = 110 + 26 * row;
                int held = item.Kind == 4 ? (_state.HasTakeAgws(item.Id) ? 1 : 0) : _state.ItemCount(item.Id, item.Kind);
                string qtyText = idx == _shopCursor && _shopQuantity > 1 ? $" x{_shopQuantity}" : "";
                int total = item.Cost * (idx == _shopCursor ? _shopQuantity : 1);
                screen.Text(held > 0 ? $"{item.Name} ({held}){qtyText}  {total}G" : $"{item.Name}{qtyText}  {total}G", 38, top, edged: true);
                if (idx == _shopCursor) screen.Quad(arrow, 20, top + 2, 16, 16, white);
            }
            if (stock.Count == 0) screen.Text("No items.", 38, 110, edged: true);
        }
        if (_shopConfirm)
        {
            // Retail confirmation strings from SLUS_204.69 0x2c86d8..0x2c86f8 (" Restore it?", " Sell it?", " Buy it?").
            screen.Window(296, 160, 198, 84);
            screen.Edge(296, 160, 198, 84);
            string prompt = _shopMode == ShopMode.Sell ? " Sell it?"
                : _shopMode == ShopMode.AgwsTuning && _shopTuningSub == 1 ? " Restore it?"
                : " Buy it?";
            screen.Text(prompt, 310, 168, edged: true);
            screen.Text("Yes", 334, 196, edged: true);
            screen.Text("No", 404, 196, edged: true);
            screen.Quad(arrow, _shopConfirmYes ? 316 : 386, 198, 16, 16, white);
        }
        string help = _status.Length > 0 ? _status
            : _shopMode == ShopMode.Sell ? "Sell items and weapons."
            : _shopMode == ShopMode.AgwsTuning ? (_shopTuningSub == 0 && _shopCursor < AgwsTuningEntries.Length ? AgwsTuningEntries[_shopCursor].Help : "Tune A.G.W.S.")
            : "Buy items and weapons.";
        HelpPanel(screen, help);
    }

    private string AgwsLabel(int agwsUnitId)
    {
        int idx = agwsUnitId >= 17 ? agwsUnitId - 16 : agwsUnitId;
        if (idx > 0 && AgwsNames is { } ag && idx <= ag.Length && ag[idx - 1].Length > 0) return ag[idx - 1];
        return agwsUnitId > 0 ? $"A.G.W.S. #{agwsUnitId}" : "---";
    }

    /// <summary>
    /// The slots' ranges, in the slots' order (HI square and triangle, then LW square-square, square-triangle,
    /// triangle-triangle and triangle-square), and each slot's buttons (0 circle, 1 square, 2 triangle).
    /// </summary>
    private static readonly (bool Far, int[] Buttons)[] Slots =
    {
        (false, new[] { 1 }), (true, new[] { 2 }), (false, new[] { 1, 1 }), (false, new[] { 1, 2 }), (true, new[] { 2, 2 }), (false, new[] { 2, 1 }),
    };

    /// <summary>The Tech Attacks screen's windows, placed as the longplay's (1563 and 1574 s).</summary>
    private void TechWindows(RetailMenuScreen screen, RetailCatalog.TechMenuText text)
    {
        if (_state == null) return;
        var members = Members();
        if (members.Count == 0) return;
        var white = Vector4.One;
        var greyed = new Vector4(0.39f, 0.39f, 0.39f, 1f);
        int user = EtherUser(members);
        var v = _state.Vitals(user);
        string arrow = $"menu_arrow_{_frame / 4 % 8}";
        string Label(int index) => index < text.Labels.Length ? text.Labels[index] : "";
        string Name(int technique) => _state.TechniqueTexts is { } texts && technique >= 1 && technique <= texts.Length ? texts[technique - 1].Name.Replace("\u00a1\u00a6", " \u2022 ") : "";
        string[] Described(int technique) => _state.TechniqueTexts is { } all && technique >= 1 && technique <= all.Length ? all[technique - 1].Description : Array.Empty<string>();
        bool setting = _tech is TechStep.Slots or TechStep.Pick;
        var techs = v.TechAttacks.Keys.ToList();

        TitleBand(screen, _tech == TechStep.Menu ? text.Title : setting ? text.Title + "/" + (text.Entries.Length > 0 ? text.Entries[0] : "") : text.Title + text.Step);
        PointsBand(screen, Label(0), v.TechPoints);
        MemberWindow(screen, 265, 32, user, "Combatant", exp: false);

        // The six slots: the HI two, then the LW four, each with its buttons, its range and the Tech Attack set in it;
        // on the menu under the tabs, on the Set step 48 higher with the cursor beside the slot.
        void SetList(string title, float top, int first, int count)
        {
            screen.Quad("", 88, top - 15, 190, 15, RetailMenuScreen.TitleColour);
            screen.Letters(title, 2, top - 15);
            screen.Window(0, top, 278, 4 + 24 * count);
            for (int slot = first; slot < first + count; slot++)
            {
                float row = top + 2 + 24 * (slot - first);
                var (far, buttons) = Slots[slot];
                for (int button = 0; button < buttons.Length; button++) screen.Quad($"menu_button_{buttons[button]}", 14 + 24 * button, row - 2, 22, 24, white);
                screen.Text(far ? Label(2) : Label(3), 62, row, edged: true);
                screen.Window(110, row + 1, 165, 21, SetListBoxLeft, SetListBoxRight);
                screen.Edge(110, row + 1, 165, 21, SetListBoxEdge);
                if (v.Specials[slot] > 0) screen.Text(Name(v.Specials[slot]), 118, row, edged: true);
                if (setting && slot == _techSlot) screen.Quad(arrow, 0, row + 2, 16, 16, white);
            }
        }
        float lift = setting ? -48 : 0;
        if (_tech is TechStep.Menu or TechStep.Slots or TechStep.Pick)
        {
            SetList("SetList/HI", 194 + lift, 0, 2);
            SetList("SetList/LW", 262 + lift, 2, 4);
        }

        // A Tech Attack's level, speed and wait, each with the T.Pts its next step takes and UpOK where they are enough:
        // on the Use T.Pts step beside the list, on the Set step under it.
        void Rows(int technique, float dx, float dy, float width, bool cursor)
        {
            var attack = v.TechAttacks[technique];
            screen.Quad("", 300 + dx, 131 + dy, width - 35, 15, RetailMenuScreen.TitleColour);
            screen.Letters("Set", 272 + dx, 131 + dy);
            screen.Letters("Lv", 340 + dx, 131 + dy);
            screen.Letters(Label(0), 371 + dx, 131 + dy);
            screen.Window(265 + dx, 145 + dy, width, 60);
            screen.Edge(265 + dx, 145 + dy, width, 60);
            var rows = TechRows(technique, attack);
            for (int row = 0; row < 3; row++)
            {
                float top = 149 + dy + 18 * row;
                string name = Label(6 - row);
                screen.Letters(name, 330 + dx - RetailMenuScreen.LettersWidth(name), top);
                if (row == 0) screen.Figures(RetailMenuScreen.Pad(attack.Level, 2), 340 + dx, top, large: true);
                else if (row == 1) screen.Letters(attack.Speed == RetailTechTable.High ? "HI" : "LW", 340 + dx, top);
                else { float after = screen.Letters("A", 340 + dx, top); screen.Figures(attack.Wait.ToString(System.Globalization.CultureInfo.InvariantCulture), after, top, large: true); }
                var (cost, open) = rows[row];
                if (open) screen.Figures(RetailMenuScreen.Pad(cost, 4), 371 + dx, top, large: true);
                else screen.Text(Label(7), 371 + dx, top - 2, edged: true);
                if (open && cost <= v.TechPoints) screen.Letters(Label(8), 422 + dx, top, UpOkColour);
                if (cursor && row == _techRow) screen.Quad(arrow, 266 + dx, top, 16, 16, white);
            }
        }

        if (_tech == TechStep.Menu)
        {
            if (members.Count > 1)
            {
                screen.Quad("menu_tab_l1", 7, 140, 29, 20, white);
                screen.Quad("menu_tab_r1", 476, 140, 29, 20, white);
            }
            screen.Quad("", 330, 179, 152, 15, RetailMenuScreen.TitleColour);
            screen.Letters("Menu", 300, 179);
            float height = 4 + 24 * text.Entries.Length - 1;
            screen.Window(292, 194, 190, height);
            screen.Fill(false, 293, 196, 15, height - 4, EtherColumn);
            screen.Edge(292, 194, 190, height);
            for (int index = 0; index < text.Entries.Length; index++)
            {
                float top = 197 + 24 * index;
                screen.Text(text.Entries[index], 310, top, edged: true);
                if (index == _techCursor) screen.Quad(arrow, 293, top + 2, 16, 16, white);
            }
            var help = _techCursor < text.Help.Length ? text.Help[_techCursor] : Array.Empty<string>();
            HelpPanel(screen, string.Join("\n", help));
            return;
        }

        if (setting)
        {
            // The Set step, as the longplay's (26251 to 26252 s): under the slots, the uses and fells of the Tech Attack
            // in the slot, or of the one under the list's cursor; at the right the member's Tech Attacks with how many
            // slots hold each, those that cannot go in the chosen slot greyed, and under it the one under the cursor.
            int? shown = _tech == TechStep.Pick && _techPick < techs.Count ? techs[_techPick] : v.Specials[_techSlot] > 0 ? v.Specials[_techSlot] : null;
            screen.Window(0, 315, 283, 50);
            screen.Edge(0, 315, 283, 50);
            string used = "Times Used", felled = "Number Defeated";
            screen.Text(used, 163 - screen.TextWidth(used), 318, edged: true);
            screen.Text(felled, 166 - screen.TextWidth(felled), 342, edged: true);
            if (shown is { } counted && v.TechAttacks.TryGetValue(counted, out var tally))
            {
                screen.Figures(RetailMenuScreen.Pad(tally.Used, 5), 215, 320, large: true);
                screen.Figures(RetailMenuScreen.Pad(tally.Defeated, 5), 215, 344, large: true);
            }
            else
            {
                screen.Text("-----", 215, 318, edged: true);
                screen.Text("-----", 215, 342, edged: true);
            }

            screen.Quad("", 330, 130, 173, 15, RetailMenuScreen.TitleColour);
            screen.Letters(Label(1), 296, 130);
            screen.Letters("Eqp", 468, 130);
            screen.Window(289, 145, 214, 123);
            screen.Edge(289, 145, 214, 123);
            for (int index = 0; index < techs.Count && index < 5; index++)
            {
                float top = 150 + 24 * index;
                Vector4? tint = _tech == TechStep.Pick && TechRefusal(techs[index], v.TechAttacks[techs[index]], _techSlot).Length > 0 ? greyed : null;
                screen.Text(Name(techs[index]), 308, top, tint, edged: true);
                string held = v.Specials.Count(slot => slot == techs[index]).ToString(System.Globalization.CultureInfo.InvariantCulture);
                screen.Text(held, 485 - screen.TextWidth(held), top, tint, edged: true);
                if (_tech == TechStep.Pick && index == _techPick) screen.Quad(arrow, 291, top + 2, 16, 16, white);
            }
            if (_tech == TechStep.Pick && _techPick < techs.Count)
            {
                Rows(techs[_techPick], 24, 146, 214, cursor: false);
                HelpPanel(screen, _techRefusal.Length > 0 ? _techRefusal : string.Join("\n", Described(techs[_techPick])));
            }
            else HelpPanel(screen, text.SlotHelp.Length > 1 ? text.SlotHelp[_techSlot < 2 ? 0 : 1] : "");
            return;
        }

        // The member's Tech Attacks.
        screen.Quad("", 68, 131, 161, 15, RetailMenuScreen.TitleColour);
        screen.Letters(Label(1), 40, 131);
        screen.Window(32, 145, 197, 194);
        screen.Fill(false, 33, 147, 15, 190, EtherListColumn);
        screen.Edge(32, 145, 197, 194);
        // While the line that names a taken step waits, the list stands greyed.
        Vector4? listTint = _tech == TechStep.Done ? greyed : null;
        for (int index = 0; index < techs.Count && index < 8; index++)
        {
            float top = 148 + 24 * index;
            screen.Text(Name(techs[index]), 50, top, listTint, edged: true);
            if (index == _techChoice) screen.Quad(arrow, 34, top + 2, 16, 16, white);
        }
        if (_techChoice >= techs.Count) return;
        int chosen = techs[_techChoice];
        Rows(chosen, 0, 0, 237, _tech is TechStep.Rows or TechStep.Confirm);

        // The help: the chosen one's description, or what the row under the cursor would do.
        SelectWindow(screen, text);
        if (_tech == TechStep.List) { HelpPanel(screen, string.Join("\n", Described(chosen))); return; }
        if (_tech is TechStep.Confirm or TechStep.Done)
        {
            var end = HelpPanel(screen, _techChange);
            if (_tech == TechStep.Done) screen.Quad($"menu_marker_{_frame / 8 % 4}", end.X + 8, end.Y + 8, 16, 16, white);
            return;
        }
        var (rowCost, rowOpen) = TechRows(chosen, v.TechAttacks[chosen])[_techRow];
        string helpLine = !rowOpen ? Name(chosen) + text.Limit
            : rowCost > v.TechPoints ? text.Short
            : (text.Improvements.Length > 0 ? text.Improvements[0] : "") + "\n" + (text.Improvements.Length > _techRow + 1 ? text.Improvements[_techRow + 1] : "");
        HelpPanel(screen, helpLine);
    }

    /// <summary>
    /// Why a Tech Attack cannot go in slot <paramref name="slot"/>, or "" when it can: a HI slot takes only a HI speed
    /// (MenuTecTypeCheck), and every slot only its own range (MenuTecTrgCheck).
    /// </summary>
    private string TechRefusal(int technique, GameState.TechAttack attack, int slot)
    {
        if (TechMenu is not { Refusals.Length: >= 3 } text || _state?.Units is not { } units) return "";
        bool slow = slot < 2 && attack.Speed != RetailTechTable.High;
        bool reach = units.Far(technique) != Slots[slot].Far;
        return slow && reach ? string.Join("\n", text.Refusals[1]) : slow ? string.Join("\n", text.Refusals[0]) : reach ? string.Join("\n", text.Refusals[2]) : "";
    }

    /// <summary>
    /// The line that names what a row's step changes, as the longplay's (1565 s): the row's name in capitals, the words
    /// that join it, and what it becomes (the next level, HI, or the next wait).
    /// </summary>
    private string TechChange(int technique, GameState.TechAttack attack, int row)
    {
        if (TechMenu is not { } text) return "";
        string name = 6 - row < text.Labels.Length ? text.Labels[6 - row].ToUpperInvariant() : "";
        string becomes = row switch { 0 => (attack.Level + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), 1 => "HI", _ => "A" + (attack.Wait - 1) };
        return name + text.Changed + becomes + ".";
    }

    /// <summary>
    /// The Select window that asks whether to take a row's step, placed as the longplay's (1564.8 to 1566 s): 166 wide at
    /// 290, 240 under its title band, with the question over a line and the answers under it. It comes in from the right,
    /// closing a third of the way to its place each 30 Hz step, and leaves the same way.
    /// </summary>
    private void SelectWindow(RetailMenuScreen screen, RetailCatalog.TechMenuText text)
    {
        const float Place = 290f, Away = 540f;
        float x;
        if (_tech == TechStep.Confirm) x = Place + (Away - Place) * MathF.Pow(2f / 3f, (_frame - _selectIn) / 2);
        else if (_selectOut >= 0 && _frame - _selectOut < 24) x = Away - (Away - Place) * MathF.Pow(2f / 3f, (_frame - _selectOut) / 2);
        else return;
        if (x >= 512f) return;
        var white = Vector4.One;
        screen.Quad("", x + 40, 225, 126, 15, RetailMenuScreen.TitleColour);
        screen.Letters(text.Select.Length > 0 ? text.Select[0] : "", x + 6, 225);
        screen.Window(x, 240, 166, 100);
        screen.Edge(x, 240, 166, 100);
        screen.Quad("", x + 2, 277, 162, 1, new Vector4(0.62f, 0.62f, 0.64f, 1f));
        screen.Text(text.Question.Trim(), x + 36, 245, edged: true);
        for (int answer = 1; answer < text.Select.Length && answer <= 2; answer++)
        {
            float top = 292 + 24 * (answer - 1);
            screen.Text(text.Select[answer], x + 68, top, edged: true);
            if (_tech == TechStep.Confirm && _techYes == (answer == 1)) screen.Quad($"menu_arrow_{_frame / 4 % 8}", x + 52, top + 2, 16, 16, white);
        }
    }

    /// <summary>
    /// Each of a Tech Attack's three steps (its level, its speed and its wait): the T.Pts the step takes, and whether
    /// it can still be taken (MenuTecTLevLimitCheck, MenuTecSpeedLimitCheck, MenuTecWaitLimitCheck).
    /// </summary>
    private (int Cost, bool Open)[] TechRows(int technique, GameState.TechAttack attack)
    {
        var table = _state?.Techs;
        return new[]
        {
            (table?.LevelCost(technique, attack.Level) ?? 0, table != null && attack.Level < attack.Limit),
            (table?.SpeedCost(technique) ?? 0, table != null && attack.Speed != RetailTechTable.High),
            (table?.WaitCost(technique) ?? 0, table != null && attack.Wait > 0),
        };
    }

    /// <summary>
    /// Takes one of a Tech Attack's steps for its T.Pts, as MenuTecTLevUp, MenuTecSpeedUp and MenuTecWaitUp do: the
    /// level rises by one, the speed becomes HI, or the wait shortens by one.
    /// </summary>
    private bool ImproveTech(int character, int technique, int row)
    {
        if (_state == null) return false;
        var v = _state.Vitals(character);
        if (!v.TechAttacks.TryGetValue(technique, out var attack)) return false;
        var (cost, open) = TechRows(technique, attack)[row];
        if (!open || cost > v.TechPoints) return false;
        v.TechPoints -= cost;
        if (row == 0) attack.Level++;
        else if (row == 1) attack.Speed = RetailTechTable.High;
        else attack.Wait--;
        ConfirmSoundRequested?.Invoke();
        return true;
    }

    private void EtherWindows(RetailMenuScreen screen, RetailCatalog.EtherMenuText text)
    {
        if (_state == null) return;
        var members = Members();
        if (members.Count == 0) return;
        var white = Vector4.One;
        int user = EtherUser(members);
        var v = _state.Vitals(user);
        string arrow = $"menu_arrow_{_frame / 4 % 8}";

        TitleBand(screen, _ether is EtherStep.Pick or EtherStep.Menu ? text.Title : text.Title + (text.Steps.Length > 0 ? text.Steps[0] : ""));

        if (_ether == EtherStep.Pick)
        {
            // The members' windows across the top where the Characters screen's pick stands them (longplay 1986 s, the
            // same rows), the arrow at the one the cursor stands on; no square's hint here.
            for (int index = 0; index < members.Count; index++)
            {
                (float x, float y) = PickPlaces[Math.Min(index, PickPlaces.Length - 1)];
                MemberWindow(screen, x, y, members[index], "Combatant", exp: false);
                if (members[index] == user) screen.Quad(arrow, x + 2, y + 30, 16, 16, white);
            }
            HelpPanel(screen, text.Pick);
            return;
        }

        if (_ether == EtherStep.Menu)
        {
            // Opened from the pick, the windows ease to their places a third of the way each 30 Hz step (longplay
            // 1986.5 s): the chosen member's window from its place in the pick, the others beside it off to the right,
            // the E.Pts band from 170 to the left and the menu from 320 to the right.
            float still = MathF.Pow(2f / 3f, Math.Max(0, _frame - _etherIn) / 2);
            int chosen = Math.Max(0, members.IndexOf(user));
            var from = PickPlaces[Math.Min(chosen, PickPlaces.Length - 1)];
            var moved = new Vector2(265 - from.X, 32 - from.Y) * (1f - still);
            if (still > 0.002f)
                for (int index = 0; index < members.Count; index++)
                    if (index != chosen)
                    {
                        var (x, y) = PickPlaces[Math.Min(index, PickPlaces.Length - 1)];
                        MemberWindow(screen, x + moved.X, y + moved.Y, members[index], "Combatant", exp: false);
                    }
            screen.Offset = new Vector2(-170f * still, 0f);
            PointsBand(screen, text.Points, v.EtherPoints);
            screen.Offset = Vector2.Zero;
            MemberWindow(screen, from.X + moved.X, from.Y + moved.Y, user, "Combatant", exp: false);
            screen.Offset = new Vector2(320f * still, 0f);
            // The menu, between the tabs that turn to the other members.
            screen.Quad("", 240, 176, 95, 15, RetailMenuScreen.TitleColour);
            screen.Letters("Menu", 200, 176);
            float height = 4 + 24 * text.Entries.Length - 1;
            screen.Window(192, 191, 143, height);
            screen.Fill(false, 193, 193, 15, height - 4, EtherColumn);
            screen.Edge(192, 191, 143, height);
            for (int index = 0; index < text.Entries.Length; index++)
            {
                float top = 194 + 24 * index;
                screen.Text(text.Entries[index], 211, top, edged: true);
                if (index == _etherCursor) screen.Quad(arrow, 193, top + 2, 16, 16, white);
            }
            screen.Offset = Vector2.Zero;
            if (members.Count > 1)
            {
                screen.Quad("menu_tab_l1", 7, 213, 29, 20, white);
                screen.Quad("menu_tab_r1", 477, 213, 29, 20, white);
            }
            string help = _etherCursor < text.Help.Length ? text.Help[_etherCursor] : "";
            HelpPanel(screen, _etherCursor == 0 ? help + v.Name + text.HelpEnd : help);
            return;
        }

        if (_ether == EtherStep.Set)
        {
            screen.Window(16, 66, 478, 290);
            screen.Edge(16, 66, 478, 290);
            for (int i = 0; i < v.Ethers.Count && i < 10; i++)
            {
                int eth = v.Ethers[i];
                string eName = _state.EtherTexts is { } et && eth >= 1 && eth <= et.Length ? et[eth - 1].Name : $"Ether #{eth}";
                bool set = v.BattleEthers.Contains(eth);
                float top = 76 + 26 * i;
                screen.Text($"{eName} {(set ? "[SET]" : "")}", 40, top, edged: true);
                if (i == _etherChoice) screen.Quad(arrow, 22, top + 2, 16, 16, white);
            }
            HelpPanel(screen, text.Help.Length > 1 ? text.Help[1] : "Set Ether. Caution: You must complete this step in order to utilize any Ether skill.");
            return;
        }

        if (_ether is EtherStep.Points or EtherStep.PointsMenu or EtherStep.Evolve or EtherStep.Transfer)
        {
            PointsWindows(screen, text, members, user, arrow);
            return;
        }

        for (int index = 0; index < members.Count; index++)
        {
            float top = 64 + 105 * index;
            MemberWindow(screen, 16, top, members[index], "Target", exp: false);
            if (_ether == EtherStep.Target && index == _etherTarget) screen.Quad(arrow, 17, top + 33, 16, 16, white);
        }
        MemberWindow(screen, 265, 32, user, "User", exp: false);
        // The user's ethers, each with the EP it takes.
        screen.Quad("", 313, 130, 189, 15, RetailMenuScreen.TitleColour);
        screen.Letters("List", 281, 130);
        screen.Letters("Ep", 466, 130);
        screen.Window(273, 145, 229, 219);
        screen.Fill(false, 274, 147, 15, 215, EtherListColumn);
        screen.Edge(273, 145, 229, 219);
        var ethers = v.Ethers;
        string[] description = Array.Empty<string>();
        for (int index = 0; index < ethers.Count && index < 9; index++)
        {
            float top = 148 + 24 * index;
            var named = _state.EtherTexts is { } texts && ethers[index] <= texts.Length ? texts[ethers[index] - 1] : default;
            screen.Text(named.Name ?? "", 291, top, edged: true);
            int cost = _state.Units?.EpCost(_state.Units.EtherTechnique(ethers[index])) ?? 0;
            screen.Figures(RetailMenuScreen.Pad(cost, 2), 464, top + 3, large: true);
            if (index != _etherChoice) continue;
            screen.Quad(arrow, 275, top + 2, 16, 16, white);
            description = named.Description ?? Array.Empty<string>();
        }
        HelpPanel(screen, string.Join("\n", description));
    }

    /// <summary>
    /// The Use E.Pts step in the 512-by-448 frame, placed as the longplay's (1989 to 1995 s): the member's tree behind
    /// everything, its chosen tile eased to (384, 224) after sliding in from 768; the title band and the E.Pts band, the
    /// member's window, the list of the member's ethers with what evolving each takes, and the menu of Evolve, Transfer
    /// and Cancel under the list. Transfer's choice of member lists the party at the left.
    /// </summary>
    private void PointsWindows(RetailMenuScreen screen, RetailCatalog.EtherMenuText text, List<int> members, int user, string arrow)
    {
        if (_state == null || EtherTree == null) return;
        var white = Vector4.One;
        var v = _state.Vitals(user);
        var ethers = v.Ethers;
        int chosen = _etherChoice < ethers.Count ? ethers[_etherChoice] : 0;
        int cursor = _ether == EtherStep.Evolve && Evolutions() is { Count: > 0 } evolutions ? evolutions[Math.Min(_evolveChoice, evolutions.Count - 1)] : chosen;

        // The tree eases four tenths of the way to its place every 30 Hz step (EtherTreeCenterMove).
        var place = EtherTree.Place(user, ethers, cursor) ?? Vector2.Zero;
        if (_treeFrame == 0) { _treeView = place; _treeCentre = new Vector2(768f, 224f); }
        if (_treeFrame++ % 2 == 0)
        {
            _treeView += (place - _treeView) * 0.4f;
            _treeCentre += (new Vector2(384f, 224f) - _treeCentre) * 0.4f;
        }
        int Kind(int ether) => _state.Units is { } units ? units.Kind(units.EtherTechnique(ether)) : 0;
        EtherTree.Draw(screen, user, ethers, Kind, _treeView, _treeCentre, cursor);

        string title = text.Title + (text.Steps.Length > 2 ? text.Steps[2] : "");
        if (_ether == EtherStep.Evolve && text.PointSteps.Length > 0) title += text.PointSteps[0];
        if (_ether == EtherStep.Transfer && text.PointSteps.Length > 1) title += text.PointSteps[1];
        TitleBand(screen, title);
        PointsBand(screen, text.Points, v.EtherPoints);
        MemberWindow(screen, 265, 32, user, "Combatant", exp: false);

        // The list, each ether with the E.Pts evolving it takes.
        screen.Quad("", 50, 77, 204, 15, RetailMenuScreen.TitleColour);
        screen.Letters("List", 18, 77);
        screen.Letters("E.Pts", 202, 77);
        screen.Window(10, 92, 244, 173);
        screen.Edge(10, 92, 244, 173);
        string[] description = Array.Empty<string>();
        for (int index = 0; index < ethers.Count && index < 7; index++)
        {
            float top = 95 + 24 * index;
            var named = _state.EtherTexts is { } texts && ethers[index] <= texts.Length ? texts[ethers[index] - 1] : default;
            screen.Text(named.Name ?? "", 28, top, edged: true);
            int cost = _state.Units?.EvolveCost(ethers[index]) ?? 0;
            if (cost > 0) screen.Figures(RetailMenuScreen.Pad(cost, 4), 192, top + 3, large: true);
            if (index != _etherChoice) continue;
            // The arrow stays on the chosen ether while its menu is open, as the longplay's (1994 s).
            screen.Quad(arrow, 12, top + 2, 16, 16, white);
            description = named.Description ?? Array.Empty<string>();
        }

        if (_ether == EtherStep.Transfer)
        {
            for (int index = 0; index < members.Count; index++)
            {
                float top = 280 + 105 * index;
                if (top > 340) break;
                MemberWindow(screen, 16, top, members[index], "Target", exp: false);
                if (index == _etherTarget) screen.Quad(arrow, 17, top + 33, 16, 16, white);
            }
        }
        else if (_ether != EtherStep.Points)
        {
            // The menu under the list.
            screen.Quad("", 183, 273, 75, 15, RetailMenuScreen.TitleColour);
            screen.Letters("Menu", 143, 273);
            float height = 4 + 24 * text.PointEntries.Length - 1;
            screen.Window(135, 288, 123, height);
            screen.Fill(false, 136, 290, 15, height - 4, EtherColumn);
            screen.Edge(135, 288, 123, height);
            for (int index = 0; index < text.PointEntries.Length; index++)
            {
                float top = 291 + 24 * index;
                screen.Text(text.PointEntries[index], 154, top, edged: true);
                if (index == _pointsCursor && _ether == EtherStep.PointsMenu) screen.Quad(arrow, 136, top + 2, 16, 16, white);
            }
        }

        string help = _pointsRefusal.Length > 0 ? _pointsRefusal
            : _ether == EtherStep.Points ? string.Join("\n", description)
            : _ether == EtherStep.PointsMenu && _pointsCursor < text.PointHelp.Length ? text.PointHelp[_pointsCursor]
            : _ether == EtherStep.Evolve && text.PointHelp.Length > 0 ? text.PointHelp[0]
            : text.PointHelp.Length > 1 ? text.PointHelp[1] : "";
        HelpPanel(screen, help);
    }

    private void RefreshMenu()
    {
        if (_overlay == null || !MenuOpen || _state == null || _screenField != null) return;
        int leaderId = _state.LeaderMember;
        var v = _state.Vitals(leaderId);
        string body =
            $"Place {_placeId} ({_mapName})  |  Gold: {_state.Gold} G\n" +
            $"{v.Name} Lv.{v.Level}  HP {v.Hp}/{v.MaxHp}  EP {v.Ep}/{v.MaxEp}  ATK {v.EffectiveAttack}  DEF {v.EffectiveDefense}\n" +
            $"EXP {v.Exp}  Next {v.ToNextLevel(_state.Units)}  |  T.Pts {v.TechPoints}  E.Pts {v.EtherPoints}  S.Pts {v.SkillPoints}";
        var buttons = _minigamesView
            ? new UIPanelButton[]
            {
                new("poker", "Casino Poker", false, true),
                new("xenocard", "Xenocard"),
                new("arena", "AGWS Arena"),
                new("slots", "Casino Slots"),
                new("menu_back", "Back"),
            }
            : new UIPanelButton[]
            {
                new("resume", "Resume", false, true),
                new("heal", "Heal"),
                new("leader", "Leader"),
                new("medica", "Medica"),
                new("train", "Train"),
                new("equip", "Equip"),
                new("umn", "U.M.N."),
                new("save", $"Save {_activeSaveSlot}"),
                new("load", $"Load {_activeLoadSlot}"),
                new("minigames", "Games"),
                new("settings", "Settings"),
                new("title", "Title"),
            };
        _overlay.Present(new UIPanelDocument(_minigamesView ? "MINIGAMES" : "FIELD MENU", body, _status, buttons, Backdrop, 960f));
    }

    private void RefreshShop()
    {
        if (_overlay == null || !ShopOpen || _state == null) return;
        var stock = ShopStock();
        var buttons = new UIPanelButton[stock.Count + 1];
        for (int i = 0; i < stock.Count; i++)
            buttons[i] = new($"shop_{i}", $"{stock[i].Name} ({stock[i].Cost} G)", false, i == 0);
        buttons[stock.Count] = new("shop_close", "Leave Shop");
        _overlay.Present(new UIPanelDocument(
            $"SHOP #{_shopId}",
            $"Gold: {_state.Gold} G",
            _status,
            buttons,
            Backdrop,
            380f));
    }
}
