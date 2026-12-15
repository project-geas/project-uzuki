// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using Godot;
using Wol.Engine.Display;
using Wol.Engine.Imaging;

namespace Wol.Games.Saga2.Runtime;

/// <summary>
/// Thin Godot <see cref="Node"/> autoload binding <see cref="RetailCatalog"/> to Godot textures and resources.
/// </summary>
public partial class RetailContent : Node
{
    static RetailContent() => Godot.Bridge.ScriptManagerBridge.LookupScriptsInAssembly(typeof(Wol.Engine.SceneManager).Assembly);

    public const string DefaultRoot = "user://xenosaga2";

    private readonly RetailCatalog _catalog = new();
    private readonly Dictionary<string, RasterImage> _rasterImages = new(StringComparer.Ordinal);
    private string _cliDisc1Path = "";
    private string _cliDisc2Path = "";

    public RetailCatalog Catalog => _catalog;
    public string Root { get; private set; } = "";
    public string GlobalRoot => ProjectSettings.GlobalizePath(Root);
    public string Failure { get; private set; } = "Xenosaga Episode II has not been installed from your discs yet.";
    public bool Installed => Failure.Length == 0;

    public Texture2D TitleBackground { get; private set; } = null!;
    public Texture2D TitleLogo { get; private set; } = null!;
    public Texture2D TitleLogoDisc2 { get; private set; } = null!;
    public Texture2D TitleObjects { get; private set; } = null!;
    public Texture2D DiskChangeScreen { get; private set; } = null!;
    public Texture2D GameOverScreen { get; private set; } = null!;
    public Texture2D EndingScreen { get; private set; } = null!;
    public Texture2D UiFontSheet { get; private set; } = null!;
    public Texture2D? UiBattleSheet { get; private set; }
    public Texture2D? UiTalkSheet { get; private set; }
    public Texture2D? UiSegmentSheet { get; private set; }
    public Texture2D? UiMenuBgSheet { get; private set; }
    public Texture2D? UiMenuObjSheet { get; private set; }
    public string[] MenuStrings => _catalog.MenuStrings;
    public IReadOnlyDictionary<int, FieldPlace> Places => _catalog.Places;

    public FieldPlace? Place(int id) => _catalog.Place(id);
    public string StageScript(int placeId) => _catalog.StageScript(placeId);
    public bool HasAsset(string name) => _catalog.HasAsset(name);

    public RasterImage LoadRasterImage(string name)
    {
        if (_rasterImages.TryGetValue(name, out var cached)) return cached;
        var decoded = PixelArtScaler.DecodePng(File.ReadAllBytes(_catalog.Asset(name)));
        _rasterImages[name] = decoded;
        return decoded;
    }

    public Texture2D LoadTexture(string name) =>
        ImageTexture.CreateFromImage(Image.LoadFromFile(_catalog.Asset(name)) ?? throw new InvalidDataException($"The installed {name} could not be read."));

    public override void _Ready()
    {
        Root = DefaultRoot;
        foreach (string argument in OS.GetCmdlineUserArgs())
        {
            if (argument.StartsWith("--install-root=", StringComparison.Ordinal)) Root = argument["--install-root=".Length..];
            else if (argument.StartsWith("--disc=", StringComparison.Ordinal)) _cliDisc1Path = argument["--disc=".Length..];
            else if (argument.StartsWith("--disc1=", StringComparison.Ordinal)) _cliDisc1Path = argument["--disc1=".Length..];
            else if (argument.StartsWith("--disc2=", StringComparison.Ordinal)) _cliDisc2Path = argument["--disc2=".Length..];
        }
        Reload();
    }

    public override void _ExitTree()
    {
        _rasterImages.Clear();
        _catalog.Dispose();
        TitleBackground = null!;
        TitleLogo = null!;
        TitleLogoDisc2 = null!;
        TitleObjects = null!;
        DiskChangeScreen = null!;
        GameOverScreen = null!;
        EndingScreen = null!;
        UiFontSheet = null!;
        UiBattleSheet = null;
        UiTalkSheet = null;
        UiSegmentSheet = null;
        UiMenuBgSheet = null;
        UiMenuObjSheet = null;
    }

    public void Reload()
    {
        _rasterImages.Clear();
        if (!_catalog.Load(GlobalRoot, _cliDisc1Path, _cliDisc2Path))
        {
            Failure = _catalog.Failure;
            return;
        }
        try
        {
            TitleBackground = LoadTexture("title_background");
            TitleLogo = LoadTexture("title_logo");
            TitleLogoDisc2 = LoadTexture("title_logo_disc2");
            TitleObjects = LoadTexture("title_objects");
            DiskChangeScreen = LoadTexture("disk_change");
            GameOverScreen = LoadTexture("game_over");
            EndingScreen = LoadTexture("ending_screen");
            UiFontSheet = LoadTexture("ui_font");
            UiBattleSheet = HasAsset("ui_battle") ? LoadTexture("ui_battle") : null;
            UiTalkSheet = HasAsset("ui_talk") ? LoadTexture("ui_talk") : null;
            UiSegmentSheet = HasAsset("ui_segment") ? LoadTexture("ui_segment") : null;
            UiMenuBgSheet = HasAsset("ui_menu_bg") ? LoadTexture("ui_menu_bg") : null;
            UiMenuObjSheet = HasAsset("ui_menu_obj") ? LoadTexture("ui_menu_obj") : null;
            Failure = "";
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Failure = error.Message;
        }
    }
}
