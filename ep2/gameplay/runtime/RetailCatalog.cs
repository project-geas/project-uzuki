// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Wol.Engine.Audio;
using Wol.Engine.Imaging;
using Wol.Engine.Install;
using Wol.Engine.Install.PS2;
using Wol.Engine.Media;
using Wol.Games.Saga.Installation;
using Wol.Games.Saga2.Installation;

namespace Wol.Games.Saga2.Runtime;

/// <summary>
/// Backend-free catalog of installed Xenosaga Episode II content: validates the manifest and exposes installed
/// assets, field places, translated <c>SB  </c> v1.0 flow JSONs, menu strings, movie subtitles, CRI ADX audio
/// playback, and CRI Sofdec <c>.sfd</c> movie streams via <see cref="IMovie"/>.
/// </summary>
public sealed class RetailCatalog : IDisposable
{
    private readonly Dictionary<string, string> _assets = new(StringComparer.Ordinal);
    private readonly Dictionary<int, FieldPlace> _places = new();
    private readonly Dictionary<string, DecodedAudio> _decodedAudio = new(StringComparer.Ordinal);
    private string _contentRoot = "";
    private string _disc1Path = "";
    private string _disc2Path = "";
    private IPS2Disc? _disc1;
    private IPS2Disc? _disc2;
    private RetailArchive? _set0;
    private RetailArchive? _set1;
    private RetailArchive? _set2;
    private RetailBattleData? _battleData;

    public string Failure { get; private set; } = "Xenosaga Episode II has not been installed from your discs yet.";
    public bool Loaded => Failure.Length == 0;
    public IReadOnlyDictionary<int, FieldPlace> Places => _places;
    public string[] MenuStrings { get; private set; } = Array.Empty<string>();
    public int TranslatedScriptCount { get; private set; }

    public bool Load(string installRoot, string? disc1Override = null, string? disc2Override = null)
    {
        DisposeDiscs();
        _assets.Clear();
        _places.Clear();
        _decodedAudio.Clear();
        MenuStrings = Array.Empty<string>();
        TranslatedScriptCount = 0;

        string manifestPath = Path.Combine(installRoot, RetailInstallation.ManifestFileName);
        if (!File.Exists(manifestPath))
        {
            Failure = "Xenosaga Episode II has not been installed from your discs yet.";
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
            var root = doc.RootElement;
            if (root.GetProperty("schema").GetInt32() != RetailInstallation.SchemaVersion)
            {
                Failure = "The installed Xenosaga Episode II data is from an older schema; please reinstall from your discs.";
                return false;
            }

            string contentDir = root.GetProperty("content_dir").GetString() ?? "";
            _contentRoot = Path.Combine(installRoot, contentDir);
            if (!Directory.Exists(_contentRoot))
            {
                Failure = "The installed content directory is missing; please reinstall from your discs.";
                return false;
            }

            _disc1Path = !string.IsNullOrWhiteSpace(disc1Override) ? disc1Override : (root.GetProperty("disc1_path").GetString() ?? "");
            _disc2Path = !string.IsNullOrWhiteSpace(disc2Override) ? disc2Override : (root.GetProperty("disc2_path").GetString() ?? "");
            TranslatedScriptCount = root.GetProperty("translated_scripts").GetInt32();

            foreach (var entry in root.GetProperty("assets").EnumerateObject())
            {
                string full = Path.Combine(_contentRoot, entry.Value.GetString()!);
                if (!File.Exists(full))
                {
                    Failure = $"Installed asset {entry.Name} is missing.";
                    return false;
                }
                _assets[entry.Name] = full;
            }

            foreach (var placeEl in root.GetProperty("places").EnumerateArray())
            {
                var place = new FieldPlace
                {
                    Id = placeEl.GetProperty("id").GetInt32(),
                    Map = placeEl.GetProperty("map").GetString() ?? "",
                    Bgm = placeEl.GetProperty("bgm").GetString() ?? "",
                    ScriptAsset = placeEl.GetProperty("script_asset").GetString() ?? "",
                    Actors = ReadStringList(placeEl.GetProperty("actors")),
                    Objects = ReadStringList(placeEl.GetProperty("objects")),
                    Effects = ReadStringList(placeEl.GetProperty("effects")),
                    MapSounds = ReadStringList(placeEl.GetProperty("map_sounds")),
                };
                _places[place.Id] = place;
            }

            if (_assets.TryGetValue("menu_text", out string? menuPath))
                MenuStrings = JsonSerializer.Deserialize<string[]>(File.ReadAllText(menuPath)) ?? Array.Empty<string>();

            Failure = "";
            return true;
        }
        catch (Exception error) when (error is IOException or JsonException or KeyNotFoundException or InvalidDataException)
        {
            Failure = error.Message;
            return false;
        }
    }

    public bool HasAsset(string key) => _assets.ContainsKey(key);

    public string Asset(string key) =>
        _assets.TryGetValue(key, out string? path)
            ? path
            : throw new InvalidDataException($"Installed content has no asset '{key}'.");

    public FieldPlace? Place(int id) => _places.TryGetValue(id, out var place) ? place : null;

    public string StageScript(int placeId) => File.ReadAllText(Asset($"script/field/sc{placeId}"));

    public string[] DialogueStrings(int placeId)
    {
        string key = $"sbl/sc{placeId}";
        if (!HasAsset(key)) return Array.Empty<string>();
        return JsonSerializer.Deserialize<string[]>(File.ReadAllText(Asset(key))) ?? Array.Empty<string>();
    }

    public SubtitleScript? Subtitles(string movieName) =>
        HasAsset($"sub/{movieName}") ? SubtitleScript.Parse(File.ReadAllBytes(Asset($"sub/{movieName}"))) : null;

    public DecodedAudio? DecodeInstalledAudio(string assetKey)
    {
        if (!HasAsset(assetKey)) return null;
        if (_decodedAudio.TryGetValue(assetKey, out var cached)) return cached;
        var decoded = AdxAudio.Decode(File.ReadAllBytes(Asset(assetKey)));
        _decodedAudio[assetKey] = decoded;
        return decoded;
    }

    public bool PlayInstalledAudio(IAudioHost audio, string channelId, string assetKey, float volumeDb = 0f)
    {
        if (DecodeInstalledAudio(assetKey) is not { } decoded) return false;
        audio.PlayPcm(channelId, decoded.Pcm, decoded.SampleRate, decoded.Channels == 2, volumeDb);
        return true;
    }

    /// <summary>
    /// Decodes (with caching) and plays a retail CRI ADX track directly from <c>XENOSAGA.0x/1x/2x</c>
    /// (e.g. <c>sound/adx/CF_OLM02_01.adx</c>, <c>sound/adx/battle01.adx</c>, <c>sound/adx/cfevent/BE6302/BE6302.adx</c>).
    /// </summary>
    public bool PlayArchiveAdx(IAudioHost audio, string channelId, string archivePath, float volumeDb = -4f)
    {
        if (!_decodedAudio.TryGetValue(archivePath, out var decoded))
        {
            byte[]? raw = ReadAnySet(archivePath);
            if (raw == null || raw.Length < 20) return false;
            decoded = AdxAudio.Decode(raw);
            _decodedAudio[archivePath] = decoded;
        }
        audio.PlayPcm(channelId, decoded.Pcm, decoded.SampleRate, decoded.Channels == 2, volumeDb);
        return true;
    }

    /// <summary>Reads a member from any mounted archive set (<c>XENOSAGA.0x</c>, <c>1x</c>, or <c>2x</c>).</summary>
    public byte[]? ReadAnySet(string archivePath)
    {
        if (Set0().Contains(archivePath)) return Set0().Read(archivePath);
        if (Set1().Contains(archivePath)) return Set1().Read(archivePath);
        if (!string.IsNullOrEmpty(_disc2Path) && Set2().Contains(archivePath)) return Set2().Read(archivePath);
        return null;
    }

    /// <summary>Locates a localized cutscene voice ADX track for <paramref name="eventId"/> across all mounted archive sets.</summary>
    public string? FindCutsceneVoice(string eventId)
    {
        if (string.IsNullOrWhiteSpace(eventId)) return null;
        string direct = $"sound/adx/cfevent/{eventId}/{eventId}.adx";
        if (Set0().Contains(direct) || Set1().Contains(direct) || (!string.IsNullOrEmpty(_disc2Path) && Set2().Contains(direct)))
            return direct;
        foreach (var arc in EnumerateMountedSets())
            foreach (string p in arc.Paths)
                if (p.StartsWith("sound/adx/cfevent/", StringComparison.OrdinalIgnoreCase) &&
                    p.EndsWith(".adx", StringComparison.OrdinalIgnoreCase) &&
                    p.Contains(eventId, StringComparison.OrdinalIgnoreCase))
                    return p;
        return null;
    }

    private IEnumerable<RetailArchive> EnumerateMountedSets()
    {
        yield return Set0();
        yield return Set1();
        if (!string.IsNullOrEmpty(_disc2Path)) yield return Set2();
    }

    public static string FieldBgmPathForMap(string mapModelPath)
    {
        string name = Path.GetFileNameWithoutExtension(mapModelPath).ToUpperInvariant();
        if (name.Contains("KML") || name.Contains("OLM")) return "sound/adx/CF_OLM02_01.adx";
        if (name.Contains("MIL")) return "sound/adx/CF_MIL14_01.adx";
        if (name.Contains("ELS")) return "sound/adx/CF_ELS06_04.adx";
        if (name.Contains("DYU")) return "sound/adx/CF_DYU_07.adx";
        if (name.Contains("KUK")) return "sound/adx/CF_KUK05_06.adx";
        if (name.Contains("OMG")) return "sound/adx/CF_OMG18_01.adx";
        return "sound/adx/CF_OLM02_01.adx";
    }

    /// <summary>Resolves the retail location name from <c>yosikawa/Location.txd</c> for a field map prefix.</summary>
    public static string LocationNameForMap(string mapName, RetailBattleData? data)
    {
        if (data == null || data.Locations.Count == 0 || string.IsNullOrWhiteSpace(mapName)) return "";
        string upper = mapName.ToUpperInvariant();
        int idx = upper.Contains("KML") || upper.Contains("OLM") ? 0
            : upper.Contains("MIL") || upper.Contains("MID") ? 1
            : upper.Contains("MOM") ? 3
            : upper.Contains("YUR") ? 4
            : upper.Contains("ELS") ? 6
            : upper.Contains("ORM") ? 8
            : upper.Contains("KUK") ? 9
            : upper.Contains("SUB") || upper.Contains("SUI") ? 10
            : upper.Contains("LAB") ? 11
            : upper.Contains("OMG") ? 15
            : 0;
        return idx < data.Locations.Count ? data.Locations[idx] : "";
    }

    /// <summary>Resolves the retail <c>pxy</c>/<c>txy</c>/<c>xhr</c> and field/battle <c>xap</c> paths for a playable or guest character.</summary>
    public static (string Pxy, string Txy, string Xhr, string FieldXap, string BattleXap) CharacterRigPaths(string name) =>
        name.Trim().ToLowerInvariant() switch
        {
            "shion" => ("model/char/pc/shion00.pxy", "model/char/pc/shion00.txy", "model/char/pc/shion00.xhr", "motion/shion00.xap", "yamamoto/mot/shio00.xap"),
            "kos-mos" => ("model/char/pc/kosmos00.pxy", "model/char/pc/kosmos00.txy", "model/char/pc/kosmos00.xhr", "motion/kosmos00.xap", "yamamoto/mot/kosm00.xap"),
            "jr." or "jr" => ("model/char/pc/jr00.pxy", "model/char/pc/jr00.txy", "model/char/pc/jr00.xhr", "motion/jr00.xap", "yamamoto/mot/jr00.xap"),
            "momo" => ("model/char/pc/momo00.pxy", "model/char/pc/momo00.txy", "model/char/pc/momo00.xhr", "motion/momo00.xap", "yamamoto/mot/momo00.xap"),
            "ziggy" => ("model/char/pc/ziggy00.pxy", "model/char/pc/ziggy00.txy", "model/char/pc/ziggy00.xhr", "motion/ziggy00.xap", "yamamoto/mot/zigg00.xap"),
            "jin" => ("model/char/pc/jin00.pxy", "model/char/pc/jin00.txy", "model/char/pc/jin00.xhr", "motion/jin00.xap", "yamamoto/mot/jin00.xap"),
            "canaan" => ("model/char/npc/canan01.pxy", "model/char/npc/canan01.txy", "model/char/npc/canan01.xhr", "motion/canan.xap", "motion/canan.xap"),
            _ => ("model/char/pc/chaos00.pxy", "model/char/pc/chaos00.txy", "model/char/pc/chaos00.xhr", "motion/chaos00.xap", "yamamoto/mot/chao00.xap"),
        };

    /// <summary>Selects the authentic Episode II battle BGM (<c>battle01/02</c>, <c>boss01/02</c>, or <c>bosslast</c>).</summary>
    public static string BattleBgmPath(BattleEncounter encounter)
    {
        if (encounter.Name.Contains("Albedo", StringComparison.OrdinalIgnoreCase))
            return "sound/adx/bosslast.adx";
        if (encounter.Name.Contains("Patriarch", StringComparison.OrdinalIgnoreCase) ||
            encounter.Name.Contains("Proto", StringComparison.OrdinalIgnoreCase) ||
            encounter.Name.Contains("Issachar", StringComparison.OrdinalIgnoreCase))
            return "sound/adx/boss02.adx";
        if (encounter.Forced ||
            encounter.Name.Contains("Margulis", StringComparison.OrdinalIgnoreCase) ||
            encounter.Name.Contains("Orgulla", StringComparison.OrdinalIgnoreCase))
            return "sound/adx/boss01.adx";
        return encounter.IsEsBattle ? "sound/adx/battle02.adx" : "sound/adx/battle01.adx";
    }

    /// <summary>Reads a member from the common archive set (<c>XENOSAGA.0x</c>), or returns null if absent.</summary>
    public byte[]? ReadSet0(string archivePath) =>
        Set0().Contains(archivePath) ? Set0().Read(archivePath) : null;

    /// <summary>
    /// Decodes a standard palettized 8-bit <c>XTX\0</c> UI or portrait sheet from <c>XENOSAGA.0x</c>
    /// (e.g. <c>yosikawa/battle01.xtx</c>, <c>omiya/talk01.xtx</c>, <c>iwase/img/citizen/c01.xtx</c>).
    /// </summary>
    public RasterImage? ReadPsmt8Xtx(string archivePath, IPs2GraphicsLayout layout)
    {
        byte[]? raw = ReadSet0(archivePath);
        if (raw == null) return null;
        return new RetailSheet(raw, layout).DecodeStandardPsmt8(layout);
    }

    /// <summary>
    /// Parses (and caches) the retail RPG databases from <c>XENOSAGA.0x</c>:
    /// <c>yamamoto/batdat.us</c>, <c>iwase/QuestMes.txt</c>, <c>iwase/Treasure.txt</c>, and <c>yosikawa/Location.txd</c>.
    /// </summary>
    public RetailBattleData? LoadBattleData()
    {
        if (_battleData != null) return _battleData;
        byte[]? bat = ReadSet0("yamamoto/batdat.us");
        if (bat == null) return null;
        _battleData = RetailBattleData.Parse(
            bat,
            ReadSet0("iwase/QuestMes.txt"),
            ReadSet0("iwase/Treasure.txt"),
            ReadSet0("yosikawa/Location.txd"),
            ReadSet0("matumoto/kowaremono.dat"),
            ReadSet0("matumoto/treasurebox.dat"),
            ReadSet0("matumoto/enemyorder.dat"),
            ReadSet0("iwase/Citizen.txt"),
            ReadSet0("yosikawa/Tutorial.txd"));
        return _battleData;
    }

    /// <summary>
    /// Extracts the primary 3D title scene (<c>E2_EVE02</c> <c>pxy\0</c> + <c>txy\0</c>) from <c>yajima/titlebg2.bin</c>.
    /// </summary>
    public (byte[] Pxy, byte[] Txy)? ReadTitleScene3D()
    {
        if (!Set0().Contains("yajima/titlebg2.bin")) return null;
        // Entry 0 (0x300..0x1f0580) is E2_EVE02 pxy\0; Entry 1 (0x1f0880..0x2e7e00) is its txy\0 bank.
        byte[] prefix = Set0().ReadPrefix("yajima/titlebg2.bin", 0x2e8000);
        if (prefix.Length < 0x2e7e00) return null;
        int pxyStart = 0x300, pxyLen = 0x1f0580 - 0x300;
        int txyStart = 0x1f0880, txyLen = 0x2e7e00 - 0x1f0880;
        if (prefix[pxyStart] != 'p' || prefix[pxyStart + 1] != 'x' || prefix[pxyStart + 2] != 'y' || prefix[pxyStart + 3] != 0)
            return null;
        if (prefix[txyStart] != 't' || prefix[txyStart + 1] != 'x' || prefix[txyStart + 2] != 'y' || prefix[txyStart + 3] != 0)
            return null;
        return (prefix[pxyStart..(pxyStart + pxyLen)], prefix[txyStart..(txyStart + txyLen)]);
    }

    /// <summary>
    /// Demuxes a Disc 1 or Disc 2 CRI Sofdec FMV (<c>movie/{name}.sfd</c>) into MPEG-1 video and CRI ADX audio.
    /// </summary>
    public SfdStream? OpenSceneMovie(string name, int maxBytes = 4 * 1024 * 1024)
    {
        string member = $"movie/{name}.sfd";
        if (Set1().Contains(member))
            return SfdStream.Demux(Set1().ReadPrefix(member, maxBytes));
        if (Set2().Contains(member))
            return SfdStream.Demux(Set2().ReadPrefix(member, maxBytes));
        return null;
    }

    /// <summary>
    /// Opens a Disc 1 or Disc 2 CRI Sofdec FMV (<c>movie/{name}.sfd</c>) for live playback via
    /// <c>wol-engine</c>'s <see cref="IMovie"/> (decoded MPEG video frames + CRI ADX stereo PCM audio).
    /// </summary>
    public IMovie? OpenSceneMoviePlayer(string name, int maxBytes = 8 * 1024 * 1024, bool allowTranscode = true)
    {
        var sfd = OpenSceneMovie(name, maxBytes);
        string? cachePath = _contentRoot.Length > 0 ? Path.Combine(_contentRoot, "movies", $"{name}.m2v") : null;
        return sfd?.OpenMovie(allowTranscode, cachePath);
    }

    public IPS2Disc OpenDisc1() => _disc1 ??= RetailDisc.OpenDisc1(_disc1Path);
    public IPS2Disc OpenDisc2() => _disc2 ??= RetailDisc.OpenDisc2(_disc2Path);
    private RetailArchive Set0() => _set0 ??= new RetailArchive(OpenDisc1(), 0);
    private RetailArchive Set1() => _set1 ??= new RetailArchive(OpenDisc1(), 1);
    private RetailArchive Set2() => _set2 ??= new RetailArchive(OpenDisc2(), 2);

    private static string[] ReadStringList(JsonElement array)
    {
        var result = new string[array.GetArrayLength()];
        int i = 0;
        foreach (var el in array.EnumerateArray()) result[i++] = el.GetString() ?? "";
        return result;
    }

    private void DisposeDiscs()
    {
        _set0 = null;
        _set1 = null;
        _set2 = null;
        _battleData = null;
        _disc1?.Dispose();
        _disc1 = null;
        _disc2?.Dispose();
        _disc2 = null;
    }

    public void Dispose() => DisposeDiscs();
}
