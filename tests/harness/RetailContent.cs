// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using Godot;
using Wol.Engine.Display;
using Wol.Engine.Imaging;
using Wol.Engine.Media;
using Wol.Games.Saga.Installation;

namespace Wol.Games.Saga.Runtime;

/// <summary>
/// Thin Godot <see cref="Node"/> autoload binding <see cref="RetailCatalog"/> to Godot textures, audio streams,
/// and video streams.
/// </summary>
public partial class RetailContent : Node
{
    public const string DefaultRoot = "user://xenosaga";

    private readonly RetailCatalog _catalog = new();
    private readonly Dictionary<string, RasterImage> _rasterImages = new(StringComparer.Ordinal);
    private string _cliDiscPath = "";

    public RetailCatalog Catalog => _catalog;
    public string Root { get; private set; } = "";
    public string GlobalRoot => ProjectSettings.GlobalizePath(Root);
    public string Failure { get; private set; } = "Xenosaga Episode I has not been installed from your disc yet.";
    public bool Installed => Failure.Length == 0;

    public VideoStream[] Logos { get; private set; } = Array.Empty<VideoStream>();
    public Texture2D TitleBackground { get; private set; } = null!;
    public Texture2D TitleWords { get; private set; } = null!;
    public Texture2D TitleParticle { get; private set; } = null!;
    public RetailFontMetrics SystemFont => _catalog.SystemFont;
    public RasterImage SystemFontAtlas { get; private set; } = null!;
    public Texture2D PausePicture { get; private set; } = null!;

    public string[] OpeningScenes => _catalog.OpeningScenes;
    public Dictionary<int, FieldPlace> Places => _catalog.Places;
    public Dictionary<int, string> Models => _catalog.Models;
    public Dictionary<int, string> EffectNames => _catalog.EffectNames;

    public EffectDefinition? Effect(int number) => _catalog.Effect(number);
    public string? Model(int id) => _catalog.Model(id);
    public FieldPlace? Place(int id) => _catalog.Place(id);
    public FieldPlace? PlaceOfStage(string stage) => _catalog.PlaceOfStage(stage);
    public RetailAsset Map(string name) => _catalog.Map(name);
    public RetailAsset Actor(string name) => _catalog.Actor(name);
    public byte[]? Skeleton(string name) => _catalog.Skeleton(name);
    public byte[]? MotionPack(string name) => _catalog.MotionPack(name);
    public Texture2D Picture(string map, string name) => LoadTexture($"map/{map}/{name}");
    public string StageScript(string name) => _catalog.StageScript(name);
    public bool HasAsset(string name) => _catalog.HasAsset(name);
    public string Walkmesh(string name) => _catalog.Walkmesh(name);
    public string Cameras(string name) => _catalog.Cameras(name);
    public string Groups(string name) => _catalog.Groups(name);

    public RasterImage LoadRasterImage(string name)
    {
        if (_rasterImages.TryGetValue(name, out var cached)) return cached;
        var decoded = PixelArtScaler.DecodePng(File.ReadAllBytes(_catalog.Asset(name)));
        _rasterImages[name] = decoded;
        return decoded;
    }

    private Texture2D LoadTexture(string name) =>
        ImageTexture.CreateFromImage(Image.LoadFromFile(_catalog.Asset(name)) ?? throw new InvalidDataException($"The installed {name} could not be read."));

    public static RetailContent OpenFromArgs()
    {
        var content = new RetailContent();
        content._Ready();
        return content;
    }

    public override void _Ready()
    {
        Root = DefaultRoot;
        foreach (string argument in OS.GetCmdlineUserArgs())
        {
            if (argument.StartsWith("--install-root=", StringComparison.Ordinal)) Root = argument["--install-root=".Length..];
            else if (argument.StartsWith("--disc=", StringComparison.Ordinal)) _cliDiscPath = argument["--disc=".Length..];
        }
        Reload();
    }

    public override void _ExitTree()
    {
        foreach (var logo in Logos) logo.Dispose();
        Logos = Array.Empty<VideoStream>();
        _rasterImages.Clear();
        _catalog.Dispose();
        TitleBackground = null!;
        TitleWords = null!;
        TitleParticle = null!;
        PausePicture = null!;
    }

    public void Reload()
    {
        _rasterImages.Clear();
        if (!_catalog.Load(GlobalRoot, _cliDiscPath))
        {
            Failure = _catalog.Failure;
            return;
        }
        try
        {
            Logos = new VideoStream[]
            {
                new VideoStreamTheora { File = _catalog.Asset("logo_publisher") },
                new VideoStreamTheora { File = _catalog.Asset("logo_developer") },
            };
            TitleBackground = LoadTexture("title_background");
            TitleWords = LoadTexture("title_words");
            TitleParticle = LoadTexture("title_particle");
            SystemFontAtlas = PixelArtScaler.DecodePng(File.ReadAllBytes(_catalog.Asset("system_font")));
            PausePicture = LoadTexture("pause_picture");
            Failure = "";
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Failure = error.Message;
        }
    }
}
