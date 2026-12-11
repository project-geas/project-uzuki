// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Wol.Engine.Audio;
using Wol.Engine.Install.PS2;
using Wol.Engine.Media;
using Wol.Games.Saga.Installation;

namespace Wol.Games.Saga.Runtime;

/// <summary>
/// Godot-free verified installation catalog: loads and SHA-256 verifies installed retail assets, places, models,
/// effects, opening scenes, movies, voice streams, and on-demand verified disc reads.
/// </summary>
public sealed class RetailCatalog : IDisposable
{
    public string Failure { get; private set; } = "Xenosaga Episode I has not been installed from your disc yet.";
    public bool Installed => Failure.Length == 0;

    public RetailFontMetrics SystemFont { get; private set; } = null!;
    public byte[] SoundConfirmWav { get; private set; } = Array.Empty<byte>();
    public byte[] SoundMoveWav { get; private set; } = Array.Empty<byte>();
    public byte[] SoundPauseWav { get; private set; } = Array.Empty<byte>();
    public string[] OpeningScenes { get; private set; } = Array.Empty<string>();
    public string[] OpeningSceneNames { get; private set; } = Array.Empty<string>();
    public Dictionary<int, FieldPlace> Places { get; private set; } = new();
    public Dictionary<int, string> Models { get; private set; } = new();
    public Dictionary<int, string> EffectNames { get; private set; } = new();

    private string _content = "";
    private string _discPath = "";
    private bool _discFailed;
    private IPS2Disc? _disc;
    private RetailArchive[]? _discArchives;
    private string[] _openingMoviePaths = Array.Empty<string>();
    private string[] _sceneMoviePaths = Array.Empty<string>();
    private JsonObject _assets = new();
    private readonly HashSet<string> _verified = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EffectDefinition> _effects = new(StringComparer.Ordinal);

    public bool Load(string root, string cliDiscPath = "")
    {
        _verified.Clear();
        _effects.Clear();
        _fieldSounds.Clear();
        DisposeDisc();
        try
        {
            string manifestPath = Path.Combine(root, RetailInstallation.ManifestName);
            if (!File.Exists(manifestPath)) throw new FileNotFoundException("Xenosaga Episode I has not been installed from your disc yet.");
            var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
            if ((int?)manifest["schema"] != RetailInstallation.Schema)
                throw new InvalidDataException("The installed content is from another version of this game. Install from your disc again.");
            _content = Path.Combine(root, (string)manifest["content_dir"]!);
            _assets = manifest["assets"]!.AsObject();
            _discPath = cliDiscPath.Length > 0 ? cliDiscPath : (string?)manifest["disc_path"] ?? Path.Combine(root, "disc.iso");

            SystemFont = RetailFontMetrics.Read(JsonNode.Parse(File.ReadAllText(Asset("system_font_metrics")))!.AsObject());
            SoundConfirmWav = SystemSound(1);
            SoundMoveWav = SystemSound(3);
            SoundPauseWav = SystemSound(4);
            _openingMoviePaths = new[] { Asset("movie_prologue"), Asset("movie_opening") };

            var scenes = new string[RetailInstallation.OpeningScenes.Length];
            var names = new string[RetailInstallation.OpeningScenes.Length];
            for (int i = 0; i < scenes.Length; i++)
            {
                scenes[i] = File.ReadAllText(Asset(RetailInstallation.OpeningScenes[i].Asset));
                names[i] = Path.GetFileNameWithoutExtension(RetailInstallation.OpeningScenes[i].Member);
            }
            OpeningScenes = scenes;
            OpeningSceneNames = names;

            var sceneMovies = new string[RetailInstallation.SceneMovies.Length];
            for (int i = 0; i < sceneMovies.Length; i++) sceneMovies[i] = Asset(RetailInstallation.SceneMovies[i].Asset);
            _sceneMoviePaths = sceneMovies;

            var places = JsonNode.Parse(File.ReadAllText(Asset("places")))!.AsObject();
            var loaded = new Dictionary<int, FieldPlace>();
            foreach (var (id, place) in places["places"]!.AsObject())
            {
                var entry = place!.AsObject();
                int number = int.Parse(id, CultureInfo.InvariantCulture);
                var actors = new List<string>();
                if (entry["actors"] is JsonNode listed)
                    foreach (var actor in listed.AsArray()) actors.Add(actor!.GetValue<string>());
                var faces = new Dictionary<string, string>();
                if (entry["faces"] is JsonNode held)
                    foreach (var (character, face) in held.AsObject()) faces[character] = face!.GetValue<string>();
                var motions = new Dictionary<int, string>();
                if (entry["motions"] is JsonNode packs)
                    foreach (var (buffer, pack) in packs.AsObject()) motions[int.Parse(buffer, CultureInfo.InvariantCulture)] = pack!.GetValue<string>();
                var movies = new List<string>();
                if (entry["movies"] is JsonNode played)
                    foreach (var movie in played.AsArray()) movies.Add(movie!.GetValue<string>());
                var enemySounds = new Dictionary<string, string>(StringComparer.Ordinal);
                if (entry["enemy_sounds"] is JsonNode sets)
                    foreach (var (model, set) in sets.AsObject()) enemySounds[model] = set!.GetValue<string>();
                // The place's music, in the order the retail's file names it, and the sound sets its music plays with.
                var music = new List<PlaceMusicTrack>();
                if (entry["music"] is JsonNode listedMusic)
                    foreach (var track in listedMusic.AsArray())
                    {
                        var fields = track!.AsObject();
                        music.Add(new PlaceMusicTrack((string)fields["name"]!, (bool?)fields["plays"] ?? false));
                    }
                var soundSets = new List<string>();
                if (entry["sound_sets"] is JsonNode loadedSets)
                    foreach (var set in loadedSets.AsArray()) soundSets.Add(set!.GetValue<string>()!);
                loaded[number] = new FieldPlace(number, (string)entry["map"]!, (string)entry["stage"]!, actors, faces, motions, (string?)entry["enemies"] ?? "", movies, enemySounds, music, soundSets);
            }
            Places = loaded;

            var models = JsonNode.Parse(File.ReadAllText(Asset("models")))!.AsObject();
            var registry = new Dictionary<int, string>();
            foreach (var (id, model) in models["models"]!.AsObject())
                registry[int.Parse(id, CultureInfo.InvariantCulture)] = model!.GetValue<string>();
            Models = registry;

            var effects = JsonNode.Parse(File.ReadAllText(Asset("effect_names")))!.AsObject();
            var named = new Dictionary<int, string>();
            foreach (var (id, name) in effects["effects"]!.AsObject())
                named[int.Parse(id, CultureInfo.InvariantCulture)] = name!.GetValue<string>();
            EffectNames = named;

            Failure = "";
            return true;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or NullReferenceException or InvalidOperationException or FormatException or System.Text.Json.JsonException)
        {
            Failure = error.Message;
            return false;
        }
    }

    /// <summary>The field set's sound <paramref name="number"/> as the game's own driver plays it; empty when it has none.</summary>
    public byte[] FieldSound(int number)
    {
        string name = Installation.SystemSounds.FieldAsset(number);
        if (!_assets.ContainsKey(name)) return Array.Empty<byte>();
        if (!_fieldSounds.TryGetValue(number, out var wav)) _fieldSounds[number] = wav = File.ReadAllBytes(Asset(name));
        return wav;
    }

    private readonly Dictionary<int, byte[]> _fieldSounds = new();

    /// <summary>Sound <paramref name="number"/> of enemy set <paramref name="set"/> as the game's own driver plays it; empty when it has none.</summary>
    public byte[] EnemySound(string set, int number)
    {
        string name = Installation.SystemSounds.EnemyAsset(set, number);
        if (!_assets.ContainsKey(name)) return Array.Empty<byte>();
        if (!_enemySounds.TryGetValue(name, out var wav)) _enemySounds[name] = wav = File.ReadAllBytes(Asset(name));
        return wav;
    }

    private readonly Dictionary<string, byte[]> _enemySounds = new(StringComparer.Ordinal);

    /// <summary>The system set's sound <paramref name="number"/> as the game's own driver plays it; empty when it has none.</summary>
    public byte[] SystemSound(int number)
    {
        string name = Installation.SystemSounds.SystemAsset(number);
        if (!_assets.ContainsKey(name)) return Array.Empty<byte>();
        if (!_systemSounds.TryGetValue(number, out var wav)) _systemSounds[number] = wav = File.ReadAllBytes(Asset(name));
        return wav;
    }

    private readonly Dictionary<int, byte[]> _systemSounds = new();

    /// <summary>Each character's base name for its battle sound banks (dataSndSeNameGet's table), or null for none.</summary>
    public string? BattleSoundBase(int character)
    {
        if (_battleSoundBases == null)
        {
            _battleSoundBases = new Dictionary<int, string>();
            if (InstalledPath("battle_sound_bases") is { } path)
                foreach (string[] parts in File.ReadAllLines(path).Select(line => line.Split('\t')).Where(parts => parts.Length == 2))
                    _battleSoundBases[int.Parse(parts[0], CultureInfo.InvariantCulture)] = parts[1];
        }
        return _battleSoundBases.TryGetValue(character, out string? name) ? name : null;
    }

    private Dictionary<int, string>? _battleSoundBases;

    /// <summary>Sound <paramref name="number"/> of pair <paramref name="part"/> of battle bank <paramref name="file"/>; empty when it has none.</summary>
    public byte[] BattleSound(string file, int part, int number)
    {
        string name = Installation.SystemSounds.BattleAsset(file, part, number);
        if (!_assets.ContainsKey(name)) return Array.Empty<byte>();
        if (!_battleSounds.TryGetValue(name, out var wav)) _battleSounds[name] = wav = File.ReadAllBytes(Asset(name));
        return wav;
    }

    private readonly Dictionary<string, byte[]> _battleSounds = new();

    /// <summary>The music sequence <paramref name="name"/> as the disc holds it; empty when the installation holds none.</summary>
    public byte[] MusicSequence(string name) => InstalledBytes(Installation.PlaceMusic.SequenceAsset(name));

    /// <summary>The sound set <paramref name="name"/> as the disc holds it; empty when the installation holds none.</summary>
    public byte[] SoundSet(string name) => InstalledBytes(Installation.PlaceMusic.BankAsset(name));

    /// <summary>The sound effect sequences <paramref name="name"/> as the disc holds them; empty when the installation holds none.</summary>
    public byte[] SoundEffects(string name) => InstalledBytes(Installation.PlaceMusic.EffectAsset(name));

    /// <summary>Retail menu &amp; shop tables (<c>endou/{shop/shopdata,skill/skilldat,para/paraup,umn/umntxt,umn/histree,savemap}.bin</c>).</summary>
    public byte[] ShopData() => InstalledBytes("menu_shopdata");
    public byte[] SkillData() => InstalledBytes("menu_skilldat");
    public byte[] ParaUpData() => InstalledBytes("menu_paraup");
    public byte[] UmnTextData() => InstalledBytes("menu_umntxt");
    public byte[] UmnHistoryData() => InstalledBytes("menu_histree");

    /// <summary>Sony's <c>LIBSD.IRX</c>, the driver's own sound module.</summary>
    public byte[] Libsd() => InstalledBytes(Installation.PlaceMusic.LibsdAsset);

    /// <summary>Square's <c>SSD.IRX</c>, the driver's own sequence driver.</summary>
    public byte[] Ssd() => InstalledBytes(Installation.PlaceMusic.SsdAsset);

    private readonly Dictionary<string, byte[]> _installedBytes = new(StringComparer.Ordinal);

    private byte[] InstalledBytes(string asset)
    {
        if (!_assets.ContainsKey(asset)) return Array.Empty<byte>();
        if (!_installedBytes.TryGetValue(asset, out byte[]? bytes)) _installedBytes[asset] = bytes = File.ReadAllBytes(Asset(asset));
        return bytes;
    }

    /// <summary>Resolves an installed asset, rejecting it unless its SHA-256 digest matches the manifest.</summary>
    public string Asset(string name)
    {
        var entry = _assets[name] ?? throw new InvalidDataException($"The installation is missing {name}. Install from your disc again.");
        string path = Path.Combine(_content, (string)entry["file"]!);
        if (_verified.Contains(name)) return path;
        if (!File.Exists(path))
            throw new InvalidDataException($"The installed {name} is missing or damaged. Install from your disc again.");
        string digest;
        using (var stream = File.OpenRead(path))
            digest = Convert.ToHexStringLower(SHA256.HashData(stream));
        if (digest != (string)entry["sha256"]!)
            throw new InvalidDataException($"The installed {name} is missing or damaged. Install from your disc again.");
        _verified.Add(name);
        return path;
    }

    public string? InstalledPath(string name) => _assets.ContainsKey(name) ? Asset(name) : null;
    public bool HasAsset(string name) => _assets.ContainsKey(name);

    /// <summary>The small movie a screen plays, by its number; null when the installation holds none.</summary>
    public byte[]? ScreenMovie(int number) =>
        HasAsset(RetailInstallation.ScreenMovieAsset(number)) ? File.ReadAllBytes(Asset(RetailInstallation.ScreenMovieAsset(number))) : null;

    public EffectDefinition? Effect(int number)
    {
        if (!EffectNames.TryGetValue(number, out var name)) return null;
        if (_effects.TryGetValue(name, out var effect)) return effect;
        if (!HasAsset($"effect/{name}")) return null;
        var document = JsonNode.Parse(File.ReadAllText(Asset($"effect/{name}")))!.AsObject();
        effect = EffectDefinition.Read(document);
        _effects[name] = effect;
        return effect;
    }

    public string? Model(int id) => Models.TryGetValue(id, out var model) ? model : null;
    public FieldPlace? Place(int id) => Places.TryGetValue(id, out var place) ? place : null;

    public FieldPlace? PlaceOfStage(string stage)
    {
        foreach (var place in Places.Values) if (place.Stage == stage) return place;
        return null;
    }

    public bool HasIpuLogo(int index)
    {
        string key = index == 0 ? "logo_publisher" : "logo_developer";
        return _assets.TryGetPropertyValue(key, out var node)
            && node is JsonObject obj
            && (string?)obj["file"] is { } rel
            && rel.EndsWith(".ipu", StringComparison.OrdinalIgnoreCase);
    }

    public IMovie? OpenLogoMovie(int index) =>
        HasIpuLogo(index) ? Ps2IpuMovie.Open(Asset(index == 0 ? "logo_publisher" : "logo_developer")) : null;

    public IMovie OpenOpeningMovie(int index) => PS2Movie.Open(_openingMoviePaths[index]);

    public IMovie? OpenSceneMovie(string name)
    {
        for (int i = 0; i < _sceneMoviePaths.Length; i++)
            if (RetailInstallation.SceneMovies[i].Name == name) return PS2Movie.Open(_sceneMoviePaths[i]);
        string member = $"movie/mpeg2/{name}.pss";
        if (ReadFromDisc(member) is { } bytes)
            return new PS2Movie(new MemoryStream(bytes, writable: false));
        return null;
    }

    /// <summary>Plays an installed or disc-decoded voice stream through <see cref="IAudioHost"/>.</summary>
    public bool PlayVoice(IAudioHost audio, string channelId, int id, int rate = 48000, float volumeDb = 0f)
    {
        for (int i = 0; i < RetailInstallation.VoiceStreams.Length; i++)
        {
            if (RetailInstallation.VoiceStreams[i].Id == id)
            {
                string path = Asset(RetailInstallation.VoiceStreams[i].Asset);
                if (path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
                    audio.PlayWav(channelId, File.ReadAllBytes(path), volumeDb);
                else
                    audio.PlayOgg(channelId, path, volumeDb);
                return true;
            }
        }
        var decoded = DecodeDiscVoice(id, rate);
        if (decoded == null) return false;
        audio.PlayPcm(channelId, decoded.Pcm, decoded.SampleRate, decoded.Channels == 2, volumeDb);
        return true;
    }

    public IPS2MovieAudio? DecodeDiscVoice(int id, int rate = 48000)
    {
        if (id < 1000000) return null;
        string member = $"sound/vda/s{id - 1000000:D6}.vds";
        if (ReadFromDisc(member) is not { } bytes) return null;
        int sampleRate = rate > 0 ? rate : 48000;
        return PS2MovieAudio.Interleaved(bytes, sampleRate, 2, RetailInstallation.VoiceInterleave);
    }

    public RetailAsset Map(string name)
    {
        using var file = File.OpenRead(Asset($"map/{name}"));
        return RetailAsset.Read(file);
    }

    public RetailAsset Actor(string name)
    {
        using var file = File.OpenRead(Asset($"actor/{name}"));
        return RetailAsset.Read(file);
    }

    public byte[]? Skeleton(string name) => InstalledPath($"actor/{name}/skeleton") is { } path ? File.ReadAllBytes(path) : null;
    /// <summary>The battle's table of starting statistics, as the disc holds it, or null when it is not installed.</summary>
    /// <summary>The enemies' names, line n − 1 naming unit n, or null when the installation holds none.</summary>
    public string[]? EnemyNames() => InstalledPath("battle/enemies") is { } path ? File.ReadAllLines(path) : null;

    /// <summary>
    /// The battle's statuses: the turns each lasts once set, group g's bit i at 16g + i (−1 until cured; the ninth
    /// group's are only reached past a group's last bit), and for each status the panels show, its icon's cell on the
    /// status sheet (u and v) and the name it goes by.
    /// </summary>
    public sealed record StatusTable(sbyte[] Turns, (int Group, int Mask, int U, int V, string Name)[] Names);

    /// <summary>The battle's statuses, or null when the installation holds none.</summary>
    public StatusTable? Statuses()
    {
        if (InstalledPath("battle/statuses") is not { } path) return null;
        string[] lines = File.ReadAllLines(path);
        if (lines.Length < 9) return null;
        var turns = lines.Take(9).SelectMany(line => line.Split(' ')).Select(value => sbyte.Parse(value, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        static int Number(string text) => int.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
        var names = lines.Skip(9).Select(line => line.Split(' ', 5)).Select(part => (Number(part[0]), Number(part[1]), Number(part[2]), Number(part[3]), part[4])).ToArray();
        return turns.Length == 144 ? new StatusTable(turns, names) : null;
    }

    /// <summary>
    /// Where the battle's places stand, by place number: x toward the enemies and z across, as the battle overlay's
    /// table holds them; null when the installation holds none.
    /// </summary>
    /// <summary>
    /// The effect decoration <paramref name="kind"/> (0 or 1, decoEffCall's second operand, which reads the row's word
    /// after the character plus the kind) of character <paramref name="character"/> plays, or 0: a special's charge
    /// (scenarioBatExecPhase20, with motion 40) is kind 1, Shion's 2504 (deso04), which holds no camera, so the longplay
    /// keeps the command view while she charges (944.3–945.27 s).
    /// </summary>
    /// <summary>
    /// Whether effect <paramref name="effect"/> dims the battle while it plays (scSetAmbient): the installation lists the
    /// effects srsAnalyzeEftNo counts so, Shion's specials and combos (7 to 14) among them but not her techniques.
    /// </summary>
    public bool Dims(int effect) => InstalledPath("battle/dimming") is { } path
        && File.ReadLines(path).Contains(effect.ToString(System.Globalization.CultureInfo.InvariantCulture));

    public int Decoration(int character, int kind) => kind is 0 or 1 && InstalledPath("battle/decorations") is { } path
        ? File.ReadAllLines(path).Select(line => line.Split(' ')).Where(row => row.Length == 3 && row[0] == character.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Select(row => int.Parse(row[kind + 1], System.Globalization.CultureInfo.InvariantCulture)).FirstOrDefault()
        : 0;

    /// <summary>
    /// The size of each kind of object the player can break (GetPartsSize's table): the shape its distance is measured
    /// to, 1 a circle and 2 a box, and its half width, height and half depth; empty before schema 66.
    /// </summary>
    public (int Shape, System.Numerics.Vector3 Size)[] BreakableSizes() => InstalledPath("breakable_sizes") is { } path
        ? File.ReadAllLines(path).Select(line => line.Split('\t')).Select(parts =>
        {
            var size = parts[1].Split(' ').Select(word => float.Parse(word, CultureInfo.InvariantCulture)).ToArray();
            return (int.Parse(parts[0], CultureInfo.InvariantCulture), new System.Numerics.Vector3(size[0], size[1], size[2]));
        }).ToArray()
        : Array.Empty<(int, System.Numerics.Vector3)>();

    /// <summary>
    /// The same table's flags a trap of each kind gives its unit (which hit the enemies it reaches) and the effect it
    /// bursts into, as the trap set-up reads them from kind 127 on; empty before schema 86.
    /// </summary>
    public (int Hits, int Effect)[] BreakableTraps() => InstalledPath("breakable_sizes") is { } path
        ? File.ReadAllLines(path).Select(line => line.Split('\t')).Select(parts =>
        {
            if (parts.Length < 3) return (0, -1);
            var words = parts[2].Split(' ');
            return (int.Parse(words[0], CultureInfo.InvariantCulture), int.Parse(words[1], CultureInfo.InvariantCulture));
        }).ToArray()
        : Array.Empty<(int, int)>();

    /// <summary>
    /// Where each part of a map kept apart stands, by its number: its place and its turn about y in degrees; empty for a
    /// map with none, and before schema 88.
    /// </summary>
    public Dictionary<int, (System.Numerics.Vector3 Position, float Yaw)> MapParts(string map)
    {
        var parts = new Dictionary<int, (System.Numerics.Vector3, float)>();
        if (InstalledPath($"map/{map}/parts") is not { } path) return parts;
        foreach (var line in File.ReadAllLines(path))
        {
            var fields = line.Split('\t');
            var at = fields[1].Split(' ').Select(word => float.Parse(word, CultureInfo.InvariantCulture)).ToArray();
            parts[int.Parse(fields[0], CultureInfo.InvariantCulture)] = (new System.Numerics.Vector3(at[0], at[1], at[2]), float.Parse(fields[2], CultureInfo.InvariantCulture));
        }
        return parts;
    }

    /// <summary>The enemy presets of the set a place loads (<see cref="FieldPlace.Enemies"/>); empty when it has none.</summary>
    public EnemyPreset[] EnemyPresets(string set) => set.Length > 0 && InstalledPath("enemies/" + set) is { } path
        ? File.ReadAllLines(path).Select(line => line.Split(' ')).Select(word => new EnemyPreset(
            float.Parse(word[0], CultureInfo.InvariantCulture), float.Parse(word[1], CultureInfo.InvariantCulture),
            float.Parse(word[2], CultureInfo.InvariantCulture), float.Parse(word[3], CultureInfo.InvariantCulture),
            float.Parse(word[4], CultureInfo.InvariantCulture), int.Parse(word[5], CultureInfo.InvariantCulture),
            int.Parse(word[6], CultureInfo.InvariantCulture), int.Parse(word[7], CultureInfo.InvariantCulture),
            float.Parse(word[8], CultureInfo.InvariantCulture), float.Parse(word[9], CultureInfo.InvariantCulture),
            word.Length > 10 ? int.Parse(word[10], CultureInfo.InvariantCulture) : 0,
            word.Length > 11 ? int.Parse(word[11], CultureInfo.InvariantCulture) : 0,
            word.Length > 15 ? int.Parse(word[12], CultureInfo.InvariantCulture) : 30,
            word.Length > 15 ? int.Parse(word[13], CultureInfo.InvariantCulture) : 5,
            word.Length > 15 ? int.Parse(word[14], CultureInfo.InvariantCulture) : 25,
            word.Length > 15 ? float.Parse(word[15], CultureInfo.InvariantCulture) : 0f)).ToArray()
        : Array.Empty<EnemyPreset>();

    /// <summary>
    /// The face each character (line n − 1 for character n) shows on a save: sprite table 4's entry (menu_save_face_n), as
    /// MenuFaceEpidGet names it; empty before schema 65.
    /// </summary>
    public int[] SaveFaces() => InstalledPath("menu_save_faces") is { } path
        ? File.ReadAllLines(path).Select(line => int.Parse(line, CultureInfo.InvariantCulture)).ToArray()
        : Array.Empty<int>();

    /// <summary>
    /// The map a number names (<c>Runtime.setLocation</c>'s MapChange2 loads it), or an empty name where the retail
    /// has none or the installation predates schema 72.
    /// </summary>
    public string MapOfNumber(int number)
    {
        if (number < 0 || InstalledPath("map_numbers") is not { } path) return "";
        string[] names = File.ReadAllLines(path);
        return number < names.Length ? names[number] : "";
    }

    /// <summary>
    /// The number the retail names a map by (its index in the table at 0x362858, which <c>command_loadmap</c> searches),
    /// or −1 where the table has no such map or the installation predates schema 72.
    /// </summary>
    public int NumberOfMap(string map)
    {
        if (map.Length == 0 || InstalledPath("map_numbers") is not { } path) return -1;
        return Array.IndexOf(File.ReadAllLines(path), map);
    }

    /// <summary>The field menu's entries and their help lines, as the retail lists them, or null before schema 45.</summary>
    public (string Name, string Help)[]? MenuEntries() => InstalledPath("menu_entries") is { } path
        ? File.ReadAllLines(path).Select(line => line.Split('\t')).Where(parts => parts.Length == 2).Select(parts => (parts[0], parts[1])).ToArray()
        : null;

    /// <summary>
    /// The Ether screen's words as the retail has them: its title, the suffixes its steps add to it ("/Use"), its entries,
    /// its points' label, each entry's help line and the end of the first one, which names the member between them.
    /// </summary>
    /// <summary>
    /// The Characters screen's words: its title, its entries and each one's help, the points' labels (T.Pts, E.Pts and
    /// S.Pts) and the stats' (Str, Vit, Eatk, Edef, Dex, Eva and Agl).
    /// </summary>
    /// <summary>The Characters screen's words; Pick is the help of the step that picks the member, Lead its square's hint.</summary>
    public sealed record CharsMenuText(string Title, string[] Entries, string[] Help, string[] Points, string[] Stats, string Pick, string Lead);

    public CharsMenuText? CharsMenu() => InstalledPath("menu_chars") is { } path && File.ReadAllLines(path) is { Length: >= 7 } lines
        ? new CharsMenuText(lines[0], lines[1].Split('\t'), lines[2].Split('\t'), lines[3].Split('\t'), lines[4].Split('\t'), lines[5], lines[6])
        : null;

    /// <summary>
    /// The Save screen's words: its title and the cards' suffixes for it, the cards to choose from (the last is Cancel)
    /// and their band, the helps, the question and its answers, and the list's words. The card messages end with
    /// <see cref="Notice"/> after the card's name; <see cref="LevelLabel"/> is "Shion:Lv", whose name the leader's replaces.
    /// </summary>
    public sealed record SaveMenuText(string Title, string[] Suffixes, string[] Cards, string Select, string PickCard, string Checking,
        string Notice, string PickFile, string Overwrite, string NewData, string Saving, string Complete, string Question, string[] Answers,
        string Busy, string NewFile, string LevelLabel, string Number, string Time, string Money,
        string LoadTitle = "Load", string LoadPickCard = "Select MEMORY CARD slot to load.", string LoadPickFile = "Select the data you wish to load.",
        string LoadConfirm = "Load selected data from Memory Card (PS2) in\nMEMORY CARD ", string Loading = "Loading from Memory Card (PS2) in MEMORY CARD ",
        string LoadBusy = "Loading...", string LoadNoData = "Xenosaga save data does not exist\non Memory Card (PS2) in MEMORY CARD ");

    /// <summary>The Save and Load screens' words from SLUS_204.69, or null before schema 58.</summary>
    public SaveMenuText? SaveMenu()
    {
        if (InstalledPath("menu_save") is not { } path || File.ReadAllLines(path) is not { Length: >= 18 } l) return null;
        string Joined(string line) => line.Replace('\t', '\n');
        var words = l[17].Split('\t');
        return l.Length >= 25
            ? new SaveMenuText(l[0], l[1].Split('\t'), l[2].Split('\t'), l[3], l[4], l[5], Joined(l[6]), l[7], l[8], Joined(l[9]), l[10],
                l[11], l[12], l[13].Split('\t'), l[14], l[15], l[16], words[0], words.Length > 1 ? words[1] : "", words.Length > 2 ? words[2] : "",
                l[18], l[19], l[20], Joined(l[21]), l[22], l[23], Joined(l[24]))
            : new SaveMenuText(l[0], l[1].Split('\t'), l[2].Split('\t'), l[3], l[4], l[5], Joined(l[6]), l[7], l[8], Joined(l[9]), l[10],
                l[11], l[12], l[13].Split('\t'), l[14], l[15], l[16], words[0], words.Length > 1 ? words[1] : "", words.Length > 2 ? words[2] : "");
    }

    /// <summary>An object Unit_CreateUwamono draws: its model, and where its part 1 stands when it has one (the item box's lid's hinge).</summary>
    public readonly record struct UwamonoModel(string Name, System.Numerics.Vector3? Hinge);

    /// <summary>
    /// The models of the objects Unit_CreateUwamono draws, in the retail's table's order (0 to 3 MU_001 to MU_004, 4
    /// the item box, 5 the save symbol, 6 the shop symbol, 7 the second item box, 8 to 13 MU_009 to MU_014), with no
    /// name where none.
    /// </summary>
    public UwamonoModel[] UwamonoModels() => _uwamonoModels ??= InstalledPath("uwamono_models") is { } path
        ? File.ReadAllLines(path).Select(line =>
        {
            var fields = line.Split('\t');
            var at = fields.Length > 1 ? fields[1].Split(' ').Select(word => float.Parse(word, CultureInfo.InvariantCulture)).ToArray() : null;
            return new UwamonoModel(fields[0], at is { Length: 3 } ? new System.Numerics.Vector3(at[0], at[1], at[2]) : null);
        }).ToArray()
        : Array.Empty<UwamonoModel>();

    private UwamonoModel[]? _uwamonoModels;

    /// <summary>
    /// The name of item <paramref name="number"/> of kind <paramref name="kind"/> (GetItemName: 0 items, 1 to 3 the
    /// equipment tables, 10 event items), or "" when the installation names none.
    /// </summary>
    public string ItemName(int kind, int number)
    {
        _itemNames ??= InstalledPath("items") is { } path
            ? File.ReadLines(path).Select(line => line.Split('\t')).Where(fields => fields.Length == 3)
                .ToDictionary(fields => (int.Parse(fields[0], CultureInfo.InvariantCulture), int.Parse(fields[1], CultureInfo.InvariantCulture)), fields => fields[2])
            : new Dictionary<(int, int), string>();
        return _itemNames.GetValueOrDefault((kind, number), "");
    }

    private Dictionary<(int Kind, int Number), string>? _itemNames;

    /// <summary>What an item box holds (karakama/itembox.dat's 8-byte record): the item's kind, number and count, and the gold.</summary>
    public readonly record struct ItemBoxContents(int Kind, int Item, int Count, int Gold);

    /// <summary>What item box <paramref name="serial"/> holds, as taskItemGet reads it, or null when the installation holds no such box.</summary>
    public ItemBoxContents? ItemBox(int serial)
    {
        _itemBoxes ??= InstalledPath("itembox") is { } path ? File.ReadAllBytes(path) : Array.Empty<byte>();
        int at = serial * 8;
        if (serial < 0 || at + 8 > _itemBoxes.Length) return null;
        return new ItemBoxContents(_itemBoxes[at], _itemBoxes[at + 1], _itemBoxes[at + 2], BitConverter.ToInt32(_itemBoxes, at + 4));
    }

    private byte[]? _itemBoxes;

    /// <summary>A mail as the U.M.N. shows it: its subject, its sender, its text in the retail printer's codes and the colour its page tile is drawn in (0xRRGGBB, 0x80 the texel as it is).</summary>
    public sealed record UmnMail(int Id, string Subject, string Sender, byte[] Text, int TileColour);

    /// <summary>The pages of the Procurator's talk <paramref name="talk"/>, each with its speaker (UKUN or SHION), or null when it is not installed.</summary>
    public IReadOnlyList<(string Speaker, string Text)>? UmnTalk(int talk) => InstalledPath($"umn_talk_{talk}") is { } path
        ? File.ReadAllLines(path, System.Text.Encoding.Latin1).Select(line => line.Split('\t', 2)).Where(parts => parts.Length == 2)
            .Select(parts => (parts[0], parts[1].Replace(RetailInstallation.UmnTalkNewline, '\n'))).ToList()
        : null;

    /// <summary>Mail <paramref name="id"/>, or null when the installation has no such mail.</summary>
    public UmnMail? Mail(int id)
    {
        if (InstalledPath("umn_mails") is not { } list || InstalledPath($"umn_mail_{id}") is not { } text) return null;
        foreach (string line in File.ReadLines(list, System.Text.Encoding.Latin1))
            if (line.Split('\t') is { Length: >= 4 } parts && parts[0] == id.ToString(System.Globalization.CultureInfo.InvariantCulture))
                return new UmnMail(id, parts[1], parts[2], File.ReadAllBytes(text),
                    int.Parse(parts[3], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture));
        return null;
    }

    /// <summary>The two lines a save shows for the place it was made in, by the place's map ("MC_VOK25"), or null.</summary>
    public (string First, string Second)? SavePlace(string map)
    {
        if (map.Length == 0 || InstalledPath("save_places") is not { } path) return null;
        foreach (string line in File.ReadLines(path))
            if (line.Split('\t') is { Length: >= 3 } parts && parts[0] == map) return (parts[1], parts[2]);
        return null;
    }

    /// <summary>
    /// The Ether screen's words: its title, its steps' suffixes, its entries, its points' label, their help and the help's
    /// end; then the Use E.Pts step's: its Evolve and Transfer suffixes, its menu's entries, their help (a line each) and
    /// the line that refuses a step short of E.Pts; and the help of the step that first picks the member.
    /// </summary>
    public sealed record EtherMenuText(string Title, string[] Steps, string[] Entries, string Points, string[] Help, string HelpEnd,
        string[] PointSteps, string[] PointEntries, string[] PointHelp, string NotEnough, string Pick);

    /// <summary>The Ether screen's words, or null before schema 96.</summary>
    public EtherMenuText? EtherMenu() => InstalledPath("menu_ether") is { } path && File.ReadAllLines(path) is { Length: >= 13 } lines
        ? new EtherMenuText(lines[0], lines[1].Split('\t'), lines[2].Split('\t'), lines[3], lines[4].Split('\t'), lines[5],
            lines[6].Split('\t'), lines[7].Split('\t'), new[] { lines[8], lines[9], lines[10] }.Select(help => help.Replace('\t', '\n')).ToArray(), lines[11], lines[12])
        : null;

    /// <summary>The Ether screen's tree: each character's first ethers and each ether's evolutions, or null before schema 62.</summary>
    public RetailEtherTree? EtherTree()
    {
        if (InstalledPath("ether_tree") is not { } path || File.ReadAllLines(path) is not { Length: > 1 } lines) return null;
        int[] Ethers(string list) => list.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray();
        return new RetailEtherTree(lines[0].Split('\t').Select(Ethers).ToArray(), lines.Skip(1).Select(Ethers).ToArray());
    }

    /// <summary>The main menu's formation cube's surfaces (its floor's and its marker's), or null when none are installed.</summary>
    public RetailMenuFormation.Surface[]? FormationSurfaces() => Surfaces("menu_formation");

    /// <summary>The U.M.N.'s backdrop cube's surfaces, or null when none are installed.</summary>
    public RetailMenuFormation.Surface[]? UmnCubeSurfaces() => Surfaces("umn_cube");

    /// <summary>A model the menus draw themselves, installed as a line a surface: its part, picture, diffuse share and triangles' corners, and the picture the material reflects with the share of it the material adds.</summary>
    private RetailMenuFormation.Surface[]? Surfaces(string name) => InstalledPath(name) is { } path
        ? File.ReadAllLines(path).Where(line => line.Length > 0).Select(line =>
        {
            var fields = line.Split('\t');
            var diffuse = fields[2].Split(' ').Select(value => float.Parse(value, CultureInfo.InvariantCulture)).ToArray();
            // A line ends with the picture the surface reflects and the share of it the material adds; the corners are
            // the fields between the diffuse share and those two.
            var corners = fields.Skip(3).Take(fields.Length - 5).Select(corner => corner.Split(' ').Select(value => float.Parse(value, CultureInfo.InvariantCulture)).ToArray()).ToArray();
            string reflection = fields[fields.Length - 2];
            float strength = float.Parse(fields[fields.Length - 1], CultureInfo.InvariantCulture);
            return new RetailMenuFormation.Surface(fields[0], fields[1], new System.Numerics.Vector3(diffuse[0], diffuse[1], diffuse[2]),
                corners.Select(c => new System.Numerics.Vector3(c[0], c[1], c[2])).ToArray(),
                corners.Select(c => new System.Numerics.Vector3(c[3], c[4], c[5])).ToArray(),
                corners.Select(c => new System.Numerics.Vector2(c[6], c[7])).ToArray(),
                reflection, strength);
        }).ToArray()
        : null;

    public (float X, float Z)[]? BattlePlaces() => InstalledPath("battle/places") is { } path
        ? File.ReadAllLines(path).Select(line => line.Split(' ')).Select(row => (
            float.Parse(row[0], System.Globalization.CultureInfo.InvariantCulture),
            float.Parse(row[1], System.Globalization.CultureInfo.InvariantCulture))).ToArray()
        : null;

    /// <summary>The battle line each battle place stands on (posTbl's halfword 16), by place number, or null when none is installed.</summary>
    public int[]? BattlePlaceLines() => InstalledPath("battle/places") is { } path
        ? File.ReadAllLines(path).Select(line => int.Parse(line.Split(' ')[2], System.Globalization.CultureInfo.InvariantCulture)).ToArray()
        : null;

    /// <summary>The model each battle unit is drawn with, by unit number (empty where none), or null when none is installed.</summary>
    public string[]? BattleModels() => InstalledPath("battle/models") is { } path ? File.ReadAllLines(path) : null;

    /// <summary>
    /// The model weapon <paramref name="weapon"/> is drawn with (dataPackWpnMdlNameGet), as an actor's name under
    /// <c>weapon/</c>, or null when the battle names no model for it or none is installed.
    /// </summary>
    public string? WeaponModel(int weapon)
    {
        if (InstalledPath("battle/weapons") is not { } path) return null;
        foreach (string line in File.ReadAllLines(path))
            if (line.Split(' ') is [var number, var name] && number == weapon.ToString(System.Globalization.CultureInfo.InvariantCulture))
                foreach (string kind in new[] { "pc", "enemy", "robo" })
                    if (HasAsset($"actor/weapon/{kind}/{name}")) return $"weapon/{kind}/{name}";
        return null;
    }

    /// <summary>
    /// The monster sets of the battles fought on map <paramref name="map"/>: the AI file the battle overlay's table
    /// names for that map (its default file for map 0); null when the table does not name the map or none is installed.
    /// </summary>
    /// <summary>The number of the AI file the battles on map <paramref name="map"/> use, or −1 when the table names none.</summary>
    public int MonsterSetsFile(int map)
    {
        if (map == 0) return RetailMonsterSets.DefaultFile;
        if (InstalledPath("battle/think_maps") is not { } table) return -1;
        string[] maps = File.ReadAllLines(table);
        for (int index = 0; index < maps.Length; index++)
            if (maps[index] == map.ToString(System.Globalization.CultureInfo.InvariantCulture)) return index;
        return -1;
    }

    public RetailMonsterSets? MonsterSets(int map)
    {
        int file = map == 0 ? RetailMonsterSets.DefaultFile : -1;
        if (InstalledPath("battle/think_maps") is { } table)
        {
            string[] maps = File.ReadAllLines(table);
            for (int index = 0; index < maps.Length; index++)
                if (map != 0 && maps[index] == map.ToString(System.Globalization.CultureInfo.InvariantCulture)) { file = index; break; }
        }
        if (file < 0) return null;
        return InstalledPath($"battle/think/{file:000}") is { } path ? new RetailMonsterSets(File.ReadAllBytes(path)) : null;
    }

    /// <summary>The battle's technique names, numbered from one, or null when the installation holds none.</summary>
    public string[]? TechniqueNames() => InstalledPath("battle/techniques") is { } path ? File.ReadAllLines(path) : null;

    /// <summary>A technique's name and the lines of its description (its targets, then its effect).</summary>
    public readonly record struct TechniqueText(string Name, string[] Description);

    /// <summary>Each technique's name and description, by technique number less one, or null when none are installed (schema 52).</summary>
    public TechniqueText[]? TechniqueTexts() => InstalledPath("battle/technique_texts") is { } path
        ? File.ReadAllLines(path).Select(line => line.Split('\t')).Select(fields => new TechniqueText(fields[0], fields.Skip(1).Where(field => field.Length > 0).ToArray())).ToArray()
        : null;

    /// <summary>The Tech Attacks' tables, or null when they are not installed (schema 52).</summary>
    public RetailTechTable? TechTable() => InstalledPath("battle/tecdata") is { } data && InstalledPath("battle/tecinit") is { } init
        ? new RetailTechTable(File.ReadAllBytes(data), File.ReadAllBytes(init))
        : null;

    /// <summary>
    /// The Tech Attacks screen's words: its title and its Use T.Pts step's suffix, its entries, each entry's help (its
    /// lines), its labels (T.Pts, List, Far, Near, Wait, Speed, Tech, the empty cost and UpOK), the improvement's lines
    /// (the level that can be raised, then what each of level, speed and wait does), the lack of T.Pts, the limit's end,
    /// the question a choice asks, the window that asks it (its title, then its answers) and the words that join a row's
    /// name to what it changes to; then the Set step's help for the HI and LW slots, and its refusals (each one's lines):
    /// a LW speed in a HI slot, that and the wrong range, and the wrong range alone.
    /// </summary>
    public sealed record TechMenuText(string Title, string Step, string[] Entries, string[][] Help, string[] Labels, string[] Improvements, string Short, string Limit, string Question, string[] Select, string Changed, string[] SlotHelp, string[][] Refusals);

    public TechMenuText? TechMenu() => InstalledPath("menu_tech") is { } path && File.ReadAllLines(path) is { Length: >= 17 } lines
        ? new TechMenuText(lines[0], lines[1], lines[2].Split('\t'), new[] { lines[3].Split('\t'), lines[4].Split('\t'), lines[5].Split('\t') },
            lines[6].Split('\t'), lines[7].Split('\t'), lines[8], lines[9], lines[10], lines[11].Split('\t'), lines[12], lines[13].Split('\t'), new[] { lines[14].Split('\t'), lines[15].Split('\t'), lines[16].Split('\t') })
        : null;

    /// <summary>An ether's or a battle item's name and the lines of its description (its targets, then its effect).</summary>
    public readonly record struct EtherText(string Name, string[] Description);

    /// <summary>The ethers' names and descriptions, numbered from one, or null when the installation holds none.</summary>
    public EtherText[]? EtherTexts() => InstalledPath("battle/ethers") is { } path
        ? File.ReadAllLines(path).Select(line => line.Split('\t')).Select(parts => new EtherText(parts[0], parts[1..])).ToArray()
        : null;

    /// <summary>The battle items' names and descriptions (items 1 to 35, numbered from one), or null when the installation holds none.</summary>
    public EtherText[]? ItemTexts() => InstalledPath("battle/item_texts") is { } path
        ? File.ReadAllLines(path).Select(line => line.Split('\t')).Select(parts => new EtherText(parts[0], parts[1..])).ToArray()
        : null;

    /// <summary>Retail skill names and descriptions from OV01.OVL <c>sklNameTbl</c> (0xa3ff00).</summary>
    public EtherText[]? SkillTexts() => InstalledPath("battle/skill_texts") is { } path
        ? File.ReadAllLines(path).Select(line => line.Split('\t')).Select(parts => new EtherText(parts[0], parts[1..])).ToArray()
        : null;

    /// <summary>Retail A.G.W.S. frame/engine names from OV01.OVL <c>engNameTbl</c> (0xa420f8).</summary>
    public string[]? AgwsNames() => InstalledPath("battle/agws_names") is { } path ? File.ReadAllLines(path) : null;

    /// <summary>The weapons' names, numbered from one, or null when the installation holds none.</summary>
    public string[]? WeaponNames() => InstalledPath("battle/weapon_names") is { } path ? File.ReadAllLines(path) : null;

    public RetailUnitTable? Units() => InstalledPath("battle/units") is { } path ? new RetailUnitTable(File.ReadAllBytes(path)) : null;
    /// <summary>The battle's motion pack for the unit whose model is <paramref name="model"/> (yamamoto/mot), or a pack named so, or null.</summary>
    public byte[]? BattleMotionPack(string model) => InstalledPath($"battle/motion/{MotionName(model)}") is { } path ? File.ReadAllBytes(path) : null;

    /// <summary>The battle's motion files' names (motFile), by number (a unit's own by the unit's number), read once.</summary>
    private string[]? _motionNames;

    /// <summary>The battle's motion files' names, by number, or an empty list when the installation holds none.</summary>
    public string[] MotionNames() => _motionNames ??= InstalledPath("battle/motion_names") is { } path ? File.ReadAllLines(path) : Array.Empty<string>();

    /// <summary>What an A.G.W.S.'s weapon motions' names open with, by its unit's number less 17, or an empty list.</summary>
    public string[] AgwsMotionPrefixes() => InstalledPath("battle/agws_motion_prefixes") is { } path ? File.ReadAllLines(path) : Array.Empty<string>();

    /// <summary>
    /// The name of the motion file the battle loads for the unit whose model is <paramref name="model"/>: the overlay's
    /// motFile names it by the unit's number (dataMotNameGetSub), as the VX (robo/vx/vx_01) moves by vx01 and Shion by
    /// shio; a name the installation holds a pack for (a special's, shio_sp1) is its own.
    /// </summary>
    private string MotionName(string model)
    {
        string name = model[(model.LastIndexOf('/') + 1)..];
        if (InstalledPath($"battle/motion/{name}") != null) return name;
        string[] names = MotionNames();
        int unit = BattleModels() is { } models ? Array.IndexOf(models, model) : -1;
        return unit >= 0 && unit < names.Length && names[unit].Length > 0 ? names[unit] : name;
    }

    private readonly Dictionary<string, (RetailMotion.Pack? Pack, byte[]? Timing)> _battleMotions = new(StringComparer.Ordinal);

    /// <summary>
    /// How long battle motion number <paramref name="motion"/> (from 1) of the unit whose model is <paramref name="model"/>
    /// runs, and the frames in it at which it strikes, all at 30 frames a second; null when the installation holds no
    /// such motion.
    /// </summary>
    /// <remarks>
    /// The timing table (dataMtdRead) opens with the offset of its index: pairs of a motion number and the offset of its
    /// cues, ended by a zero. A motion's cues are a kind, a count and that many frames, ended by a zero kind; kind 1 is a
    /// strike (calcHitMotChk), kind 2 draws the unit's weapon (scenarioMtd, spWepDispOn) and kind 3 puts it away.
    /// </remarks>
    public (int Frames, int[] Hits, int[] Draws, int[] Stows)? BattleMotionTiming(string model, int motion)
    {
        string name = MotionName(model);
        if (!_battleMotions.TryGetValue(name, out var held))
        {
            string? timing = InstalledPath($"battle/motion/{name}.timing");
            held = (BattleMotionPack(model) is { } bytes ? new RetailMotion.Pack(bytes) : null, timing != null ? File.ReadAllBytes(timing) : null);
            _battleMotions[name] = held;
        }
        if (held.Pack is not { } pack || motion < 1 || motion > pack.Count || pack.Motions[motion - 1] is not { } curve) return null;
        var hits = new List<int>();
        var draws = new List<int>();
        var stows = new List<int>();
        if (held.Timing is { Length: >= 2 } table)
        {
            short Half(int at) => at >= 0 && at + 2 <= table.Length ? BitConverter.ToInt16(table, at) : (short)0;
            for (int index = Half(0) & ~1; Half(index) != 0; index += 4)
            {
                if (Half(index) != motion) continue;
                for (int cue = Half(index + 2) & ~1; Half(cue) != 0; cue += 4 + 2 * Math.Max(0, (int)Half(cue + 2)))
                    if ((Half(cue) switch { 1 => hits, 2 => draws, 3 => stows, _ => null }) is { } cues)
                        for (int frame = 0; frame < Half(cue + 2); frame++) cues.Add(Half(cue + 4 + 2 * frame));
                break;
            }
        }
        // ANM_reset plays a curve set from its first frame to its last (+0x08, +0x0a), a frame a battle step, and ANM_update
        // marks it ended (0x1000) on the step past the last: Drone M's fall is 47 steps though its curves run 90 frames.
        return (Math.Max(1, curve.Last - curve.First + 1), hits.ToArray(), draws.ToArray(), stows.ToArray());
    }

    public byte[]? MotionPack(string name) => InstalledPath($"motion/{name}") is { } path ? File.ReadAllBytes(path) : null;
    public byte[]? StageCamera(string stage, string name) => InstalledPath($"camera/{stage}/{name}") is { } path ? File.ReadAllBytes(path) : null;
    public string StageScript(string name) => File.ReadAllText(Asset($"script/{name}"));
    public string Walkmesh(string name) => File.ReadAllText(Asset($"map/{name}.walk"));
    public string Locators(string name) => File.ReadAllText(Asset($"map/{name}.locators"));
    public string Cameras(string name) => File.ReadAllText(Asset($"map/{name}.cameras"));
    public string Groups(string name) => File.ReadAllText(Asset($"map/{name}.groups"));
    public string Lights(string name) => File.ReadAllText(Asset($"map/{name}.lights"));

    public void Dispose()
    {
        DisposeDisc();
        _openingMoviePaths = Array.Empty<string>();
        _sceneMoviePaths = Array.Empty<string>();
    }

    private byte[]? ReadFromDisc(string member)
    {
        var archives = EnsureDiscArchives();
        if (archives == null) return null;
        foreach (var archive in archives)
            if (archive.Contains(member)) return archive.Read(member);
        return null;
    }

    private RetailArchive[]? EnsureDiscArchives()
    {
        if (_discArchives != null) return _discArchives;
        if (_discFailed || string.IsNullOrEmpty(_discPath) || !File.Exists(_discPath)) return null;
        try
        {
            _disc = RetailDisc.Open(_discPath);
            _discArchives = new[] { new RetailArchive(_disc, 1), new RetailArchive(_disc, 2), new RetailArchive(_disc, 0) };
            return _discArchives;
        }
        catch
        {
            _discFailed = true;
            DisposeDisc();
            return null;
        }
    }

    private void DisposeDisc()
    {
        _discArchives = null;
        _disc?.Dispose();
        _disc = null;
        _discFailed = false;
    }
}
