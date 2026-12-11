// SPDX-License-Identifier: AGPL-3.0-only
using Wol.Engine.Imaging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Wol.Engine.Install.PS2;

using Wol.Engine.Install;

using Wol.Engine.Audio;

namespace Wol.Games.Saga.Installation;

/// <summary>
/// Installs presentation content from the player's own verified retail disc.
/// A complete content generation is written before the root manifest is atomically replaced,
/// so a failed or rejected installation leaves any previous installation untouched.
/// </summary>
public sealed class RetailInstallation
{
    public const int Schema = 137;

    /// <summary>Where the disc holds the small movies its screens play ("movie/small/mvs0042.ipu").</summary>
    private const string ScreenMoviePrefix = "movie/small/mvs";

    /// <summary>The asset the installation holds a screen's small movie under, by the movie's number.</summary>
    public static string ScreenMovieAsset(int number) => $"screen_movie_{number:0000}";

    /// <summary>The motions the menu's models stand in (MenuFileNameGet's kind 3, file 1: data\motion\mtn_meqp.fpk).</summary>
    public const string MenuMotions = "mtn_meqp";
    public const string ManifestName = "manifest.json";

    /// <summary>
    /// The boot logos (<c>Logo</c>, overlay 0xa007f8): each IPU movie, the converted file, and the frames and size it
    /// must have. The game shows one movie frame per game frame, and its frames are two vertical blanks
    /// (<c>xglRenderSyncMove</c> waits for the second), so the movies play at 30 frames a second.
    /// </summary>
    private static readonly (string Member, string Asset, int Frames)[] Logos =
    {
        ("namco.ipu", "logo_publisher", 121),
        ("logo_msi.ipu", "logo_developer", 228),
    };

    public const int MovieRate = 30, MovieWidth = 512, MovieHeight = 448;

    /// <summary>
    /// The opening (event scene 1000, <c>scene\ev1000.txt</c>): its two MPEG-2 movies in play order, from the third
    /// archive set. Their sound is PS ADPCM in the stream's private channel; the video keeps its own 29.97 rate.
    /// </summary>
    public static readonly (string Member, string Asset)[] OpeningMovies =
    {
        ("movie/mpeg2/prologue.pss", "movie_prologue"),
        ("movie/mpeg2/10OP.pss", "movie_opening"),
    };

    /// <summary>
    /// The opening's scene scripts, translated into flows (<see cref="SceneTranslation"/>): the archive set and package
    /// of each, in play order. Event 1000 runs <c>SCE010OP</c>, whose cleanup jumps to event 1010, which runs
    /// <c>SCE01001</c>. The <c>xeno/*</c> library they call into is <c>base.evt</c> and <c>system.evt</c> in the first set.
    /// </summary>
    public static readonly (int Set, string Member, string Asset)[] OpeningScenes =
    {
        (2, "scene/SCE010OP.evt", "scene_SCE010OP"),
        (1, "scene/SCE01001.evt", "scene_SCE01001"),
    };

    /// <summary>The movies the opening's scene scripts play (<c>Runtime.mpeg2</c>), by the name the script gives: archive set, member, asset.</summary>
    public static readonly (string Name, int Set, string Member, string Asset)[] SceneMovies =
    {
        ("1001_1", 1, "movie/mpeg2/1001_1.pss", "movie_1001_1"),
    };

    /// <summary>
    /// The voice streams the opening's scene scripts start (<c>Sound.streamPlay(id, rate, volume, pan)</c>): stream
    /// <i>id</i> is <c>sound\vda\s(id − 1000000).vds</c>, headerless stereo PS ADPCM with 0x400-byte channel blocks, played
    /// at the rate the script gives. Each must last as long as the realtime scene it voices.
    /// </summary>
    public static readonly (int Id, int Set, string Member, string Asset, int Rate, double Seconds)[] VoiceStreams =
    {
        (1191000, 1, "sound/vda/s191000.vds", "voice_191000", 48000, 179.2),
    };

    public const int VoiceInterleave = 0x400;

    public string Root { get; }
    private readonly IInstallHost _host;

    public RetailInstallation(string root, IInstallHost host)
    {
        Root = Path.GetFullPath(root);
        _host = host;
    }

    public string ManifestPath => Path.Combine(Root, ManifestName);

    /// <summary>Installs from <paramref name="discPath"/> (an ISO). Throws with a player-facing message on rejection.</summary>
    public JsonObject Install(string discPath, Action<string> progress)
    {
        Directory.CreateDirectory(Root);
        string content = Path.Combine(Root, "content");
        Directory.CreateDirectory(content);
        string generation = Guid.NewGuid().ToString("N");
        string stage = Path.Combine(content, generation + ".partial");
        Directory.CreateDirectory(stage);
        try
        {
            var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
            JsonObject source;
            progress("Verifying your Xenosaga Episode I disc…");
            using (var disc = RetailDisc.Open(discPath))
            {
                var data = new RetailArchive(disc, 0);

                progress("Installing the logos…");
                foreach (var (member, asset, frames) in Logos)
                {
                    string installed = asset + ".ipu";
                    string path = Path.Combine(stage, installed);
                    File.WriteAllBytes(path, data.Read(member));
                    using (var parsed = Ps2IpuMovie.Open(path))
                    {
                        if (parsed.Width != MovieWidth || parsed.Height != MovieHeight || parsed.FrameCount != frames
                            || !parsed.TryReadPicture(out var first) || first is not { })
                            throw new InvalidDataException($"The logo movie {member} does not match the retail picture.");
                    }
                    files[asset] = installed;
                }

                progress("Installing the screens' movies…");
                // The small movies the retail plays on its screens: a map unit of the screen model names one by 20000
                // and its number (SCE01002's control room shows mvs0042, the Vector screen, on six of them).
                foreach (string member in data.Paths)
                {
                    if (!member.StartsWith(ScreenMoviePrefix, StringComparison.Ordinal) || !member.EndsWith(".ipu", StringComparison.Ordinal)) continue;
                    string asset = ScreenMovieAsset(int.Parse(member[ScreenMoviePrefix.Length..^".ipu".Length], System.Globalization.CultureInfo.InvariantCulture));
                    string installed = asset + ".ipu";
                    File.WriteAllBytes(Path.Combine(stage, installed), data.Read(member));
                    files[asset] = installed;
                }

                progress("Converting the title screen…");
                if (!_host.ConvertJpegToPng(data.Read("title.jpg"), MovieWidth, MovieHeight, Path.Combine(stage, "title_background.png")))
                    throw new InvalidDataException("The title picture does not match the retail disc.");
                files["title_background"] = "title_background.png";
                var systemFont = new SystemFont(data.Read("font1.tex"), _host.Graphics);
                var executable = new RetailExecutable(disc.ReadFile("SLUS_204.69"));
                _host.SavePng(TitleConversion.Words(data.Read("yajima/title_obj.xtx"), systemFont), Path.Combine(stage, "title_words.png"));
                files["title_words"] = "title_words.png";
                _host.SavePng(TitleConversion.Particle(executable), Path.Combine(stage, "title_particle.png"));
                files["title_particle"] = "title_particle.png";
                var (fontAtlas, fontMetrics) = systemFont.ExportProportional(executable);
                _host.SavePng(fontAtlas, Path.Combine(stage, "system_font.png"));
                files["system_font"] = "system_font.png";
                File.WriteAllText(Path.Combine(stage, "system_font.json"), fontMetrics.ToJsonString());
                files["system_font_metrics"] = "system_font.json";
                _host.SavePng(systemFont.PausePicture(executable), Path.Combine(stage, "pause_picture.png"));
                files["pause_picture"] = "pause_picture.png";
                // The field menu's entries (12-byte rows from 0x36c2d8, a name first, ending at an empty one) and each one's
                // help line (pointers from 0x36c298), as the main menu lists them.
                var menuEntries = new List<string>();
                for (uint entry = 0; entry < 16; entry++)
                {
                    uint name = BitConverter.ToUInt32(executable.Data(0x36c2d8 + entry * 12, 4));
                    if (name == 0 || executable.String(name).Length == 0) break;
                    menuEntries.Add($"{executable.String(name)}\t{executable.String(BitConverter.ToUInt32(executable.Data(0x36c298 + entry * 4, 4)))}");
                }
                File.WriteAllLines(Path.Combine(stage, "menu_entries.txt"), menuEntries);
                files["menu_entries"] = "menu_entries.txt";
                // The face each character's save shows (MenuFaceEpidGet's second table, 0x4c5218: a halfword a character from
                // 1, sprite table 4's entry in its low byte), a line a character.
                // The sizes of the objects the player can break (GetPartsSize's table at 0x36e000, a record of 0x30 a
                // kind): the shape their distance is measured to (1 a circle, 2 a box) and their half width, height and
                // half depth, a line a kind until the table ends. Then the flags a trap of the kind gives its unit and the
                // effect it bursts into (the record's words at 0x20 and 0x24): the trap set-up (0x2c58d0) reads them from
                // kind 127 on, its models 0x7001 to 0x7004 the kinds 127 to 130 and the rest kind 131.
                var breakableSizes = new List<string>();
                for (uint kind = 0; kind < 256; kind++)
                {
                    byte[] record = executable.Data(0x36e000 + kind * 0x30, 0x30);
                    if (record[0] is not (1 or 2)) break;
                    breakableSizes.Add(FormattableString.Invariant(
                        $"{record[0]}\t{BitConverter.ToSingle(record, 0x10)} {BitConverter.ToSingle(record, 0x14)} {BitConverter.ToSingle(record, 0x18)}\t{BitConverter.ToInt32(record, 0x20)} {BitConverter.ToInt32(record, 0x24)}"));
                }
                File.WriteAllLines(Path.Combine(stage, "breakable_sizes.txt"), breakableSizes);
                files["breakable_sizes"] = "breakable_sizes.txt";
                // The maps by their numbers (a pointer to each one's name from 0x362858, a map's number its index, ending at a
                // null pointer): Runtime.setLocation's MapChange2 loads the map its number names. A number the retail left
                // without a map has an empty line.
                var mapNumbers = new List<string>();
                for (uint number = 0; number < 1024; number++)
                {
                    uint name = BitConverter.ToUInt32(executable.Data(0x362858 + number * 4, 4));
                    if (name == 0) break;
                    mapNumbers.Add(executable.String(name));
                }
                File.WriteAllLines(Path.Combine(stage, "map_numbers.txt"), mapNumbers);
                files["map_numbers"] = "map_numbers.txt";
                File.WriteAllLines(Path.Combine(stage, "menu_save_faces.txt"),
                    Enumerable.Range(0, 12).Select(character => (BitConverter.ToUInt16(executable.Data(0x4c5218 + (uint)character * 2, 2)) & 0xff).ToString(System.Globalization.CultureInfo.InvariantCulture)));
                files["menu_save_faces"] = "menu_save_faces.txt";
                // The Ether screen's words, from its table at 0x36dc00: the title, the suffixes its steps add to it, its
                // entries and its points' label (after a control byte); then its entries' help lines (pointers from
                // 0x4c7dc8) and the "." that ends "Utilize Ether available to Shion".
                string Pointed(uint at) => executable.String(BitConverter.ToUInt32(executable.Data(at, 4)));
                File.WriteAllLines(Path.Combine(stage, "menu_ether.txt"), new[]
                {
                    Pointed(0x36dc00),
                    string.Join('\t', Pointed(0x36dc04), Pointed(0x36dc08), Pointed(0x36dc0c)),
                    Pointed(0x36dc18).Replace('\n', '\t'),
                    Pointed(0x36dc28).TrimStart('\x01'),
                    string.Join('\t', Pointed(0x4c7dc8), Pointed(0x4c7dcc), Pointed(0x4c7dd0), Pointed(0x4c7dd4)),
                    Pointed(0x4c7dd8),
                    // The Use E.Pts step's: the suffixes its Evolve and Transfer add to the title, its menu's entries, their
                    // help (pointers from 0x4c7e50, a help's lines split by tabs) and the line that refuses a step short of E.Pts.
                    string.Join('\t', Pointed(0x36dc10), Pointed(0x36dc14)),
                    Pointed(0x36dc1c).Replace('\n', '\t'),
                    Pointed(0x4c7e50).Replace('\n', '\t'),
                    Pointed(0x4c7e54).Replace('\n', '\t'),
                    Pointed(0x4c7e58).Replace('\n', '\t'),
                    Pointed(0x4c7fa0),
                    // The help of the step that first picks the member (MenuEtherInfoMain's table at 0x4db278).
                    Pointed(0x4db278),
                });
                files["menu_ether"] = "menu_ether.txt";
                // The ether tree (EtherTreeObjectSet): each character's first ethers, up to four bytes a character at
                // 0x36dd90 (chaos, KOS-MOS, Shion, 4, Ziggy, MOMO, Jr.), then each ether's up to three evolutions,
                // endou/ether/etree.bin's four bytes an ether.
                var roots = new List<string>();
                for (int character = 0; character < 7; character++)
                    roots.Add(string.Join(',', executable.Data(0x36dd90u + (uint)(4 * character), 4).Where(ether => ether != 0)));
                var etherTree = data.Read("endou/ether/etree.bin");
                var evolutions = new List<string> { string.Join('\t', roots) };
                for (int at = 0; at + 4 <= etherTree.Length; at += 4)
                    evolutions.Add(string.Join(',', etherTree.Skip(at).Take(3).Where(ether => ether != 0)));
                File.WriteAllLines(Path.Combine(stage, "ether_tree.txt"), evolutions);
                files["ether_tree"] = "ether_tree.txt";
                // The Tech Attacks screen's words: its title and the step's suffix, its entries, their help (pointers from
                // 0x4c8a70, a help's lines split at its line breaks), its labels (from 0x4db440, after their control
                // bytes), the improvements' lines (pointers from 0x4c8b98), the question a choice asks, the window that
                // asks it (its title and answers, from 0x4db438 and 0x4db428) and the line that names the change (0x4c8bb0);
                // then the Set step's help for the HI and LW slots and its three refusals: a LW speed in a HI slot, that
                // and the wrong range, and the wrong range alone (from 0x4c8c20).
                string Lines(string text) => text.TrimStart('\n').Replace('\n', '\t');
                File.WriteAllLines(Path.Combine(stage, "menu_tech.txt"), new[]
                {
                    executable.String(0x4c88b0),
                    executable.String(0x4c88a0),
                    Lines(executable.String(0x4c8ec0)),
                    Lines(Pointed(0x4c8a70)),
                    Lines(Pointed(0x4c8a74)),
                    Lines(Pointed(0x4c8a78)),
                    string.Join('\t', new uint[] { 0x4db440, 0x4db458, 0x4db460, 0x4db468, 0x4db470, 0x4db478, 0x4db480, 0x4db488, 0x4db490 }
                        .Select(at => executable.String(at).TrimStart('\x01'))),
                    string.Join('\t', Pointed(0x4c8b98), Lines(Pointed(0x4c8b9c)), Lines(Pointed(0x4c8ba0)), Lines(Pointed(0x4c8ba4))),
                    Pointed(0x4c8ba8),
                    Pointed(0x4c8bac),
                    executable.String(0x4c8ed8),
                    executable.String(0x4db438) + "\t" + Lines(executable.String(0x4db428)),
                    executable.String(0x4c8bb0),
                    executable.String(0x4c8c20) + "\t" + executable.String(0x4c8c50),
                    Lines(executable.String(0x4c8c88)),
                    Lines(executable.String(0x4c8cd0)),
                    Lines(executable.String(0x4c8d40)),
                });
                files["menu_tech"] = "menu_tech.txt";
                // The Characters screen's words: its title, its entries and their help (pointers from 0x4c5920), the
                // points' labels and the stats' labels (from 0x4dadd8, after their control bytes), then the step that picks
                // the member (its help at 0x4c5c78) and its square button's hint (0x4c6550, after its full-width colon).
                File.WriteAllLines(Path.Combine(stage, "menu_chars.txt"), new[]
                {
                    executable.String(0x4c3608),
                    Lines(executable.String(0x4c608c)),
                    string.Join('\t', Pointed(0x4c5920), Pointed(0x4c5924), Pointed(0x4c5928)),
                    string.Join('\t', new uint[] { 0x4dade8, 0x4dade0, 0x4dadd8 }.Select(at => executable.String(at).TrimStart('\x01'))),
                    string.Join('\t', new uint[] { 0x4dae38, 0x4dae30, 0x4dae28, 0x4dae20, 0x4dae18, 0x4dae10, 0x4dae08 }.Select(at => executable.String(at).TrimStart('\x01'))),
                    executable.String(0x4c5c78),
                    new string(executable.String(0x4c6550).SkipWhile(letter => !char.IsLetter(letter)).ToArray()),
                });
                files["menu_chars"] = "menu_chars.txt";
                // The Save screen's words, a line each (a word's own lines split by tabs): its title, the cards' suffixes
                // for the title, the card list and its band, the helps (choose a card, checking, the notice that ends
                // the card messages, choose a file, overwrite, new data, saving, complete), the question and its answers,
                // "Saving...", "New file", the leader's level label, and the list's "No.", "Time" and "Money".
                {
                    string Split(string text) => text.TrimStart('\n').Replace('\n', '\t');
                    string Bare(uint at) => new string(executable.String(at).Where(letter => letter >= ' ').ToArray()).Trim();
                    File.WriteAllLines(Path.Combine(stage, "menu_save.txt"), new[]
                    {
                        executable.String(0x4daa18),
                        string.Join('\t', executable.String(0x4c3ad0), executable.String(0x4c3ab8)),
                        string.Join('\t', executable.String(0x4c4858), executable.String(0x4c4870), executable.String(0x4daa58)),
                        executable.String(0x4daa60),
                        executable.String(0x4c3e00),
                        executable.String(0x4c3dc0),
                        Split(executable.String(0x4c3d58)),
                        executable.String(0x4c3eb0),
                        executable.String(0x4c3f38),
                        Split(executable.String(0x4c3ef8)),
                        executable.String(0x4c3fa0),
                        Bare(0x4c3f88),
                        executable.String(0x4c4848),
                        Split(executable.String(0x4db428)),
                        executable.String(0x4c48a8),
                        executable.String(0x4c48c8),
                        executable.String(0x4c48b8),
                        string.Join('\t', executable.String(0x4daa78), Bare(0x4daa70), Bare(0x4daa68)),
                        executable.String(0x4daa10),
                        executable.String(0x4c3e28),
                        executable.String(0x4c3ed0),
                        Split(executable.String(0x4c40a0)),
                        executable.String(0x4c3fd0),
                        executable.String(0x4c4898),
                        Split(executable.String(0x4c4450)),
                    });
                    files["menu_save"] = "menu_save.txt";
                    // The places a save names (MenuSaveMapNameGet: data\endou\savemap.bin, 0x46 bytes a place, its two
                    // lines at 0 and 0x21 and its map's number at 0x42), each kept by its map's name (MapGetName: the
                    // number's hundreds pick a list from 0x362dd8, its rest the name in it).
                    var savemap = data.Read("endou/savemap.bin");
                    uint Word(uint at) => BitConverter.ToUInt32(executable.Data(at, 4));
                    var savePlaces = new List<string>();
                    for (int at = 0; at + 0x46 <= savemap.Length; at += 0x46)
                    {
                        int number = BitConverter.ToInt16(savemap, at + 0x42);
                        string Line(int from) => System.Text.Encoding.Latin1.GetString(savemap, from, 0x21).Split('\0')[0].Replace("##", "#");
                        uint list = 0x362dd8 + 8 * (uint)(number / 100);
                        if (number <= 0 || number % 100 >= Word(list + 4)) continue;
                        savePlaces.Add(string.Join('\t', executable.String(Word(Word(list) + 4 * (uint)(number % 100))), Line(at), Line(at + 0x21)));
                    }
                    File.WriteAllLines(Path.Combine(stage, "save_places.txt"), savePlaces);
                    files["save_places"] = "save_places.txt";
                }
                // The battle's status panels, as the battle overlay draws them from its sheet.
                byte[] battleOverlay = disc.ReadFile(BattleOverlay);
                foreach (var (name, picture) in BattleHudPictures(new RetailSheet(data.Read(BattleHudSheet), _host.Graphics), _host.Graphics, battleOverlay))
                {
                    _host.SavePng(picture, Path.Combine(stage, name + ".png"));
                    files[name] = name + ".png";
                }
                foreach (var (name, picture) in BattleMenuPictures(new RetailSheet(data.Read(BattleMenuSheet), _host.Graphics), _host.Graphics))
                {
                    _host.SavePng(picture, Path.Combine(stage, name + ".png"));
                    files[name] = name + ".png";
                }
                foreach (var (name, picture) in BattleCursorPictures(new RetailSheet(data.Read(BattleCursorSheet), _host.Graphics), _host.Graphics))
                {
                    _host.SavePng(picture, Path.Combine(stage, name + ".png"));
                    files[name] = name + ".png";
                }
                Directory.CreateDirectory(Path.Combine(stage, "battle"));
                File.WriteAllLines(Path.Combine(stage, "battle", "techniques.txt"), TechniqueNames(battleOverlay));
                files["battle/techniques"] = "battle/techniques.txt";
                File.WriteAllLines(Path.Combine(stage, "battle", "technique_texts.txt"), TechniqueTexts(battleOverlay));
                files["battle/technique_texts"] = "battle/technique_texts.txt";
                // The Tech Attacks' tables, kept as the disc holds them: each character's costs (tecdata) and the levels
                // it starts with (tecinit).
                foreach (string table in new[] { "tecdata", "tecinit" })
                {
                    File.WriteAllBytes(Path.Combine(stage, "battle", table + ".bin"), data.Read($"endou/tec/{table}.bin"));
                    files[$"battle/{table}"] = $"battle/{table}.bin";
                }
                File.WriteAllLines(Path.Combine(stage, "battle", "ethers.txt"), EtherNames(battleOverlay));
                files["battle/ethers"] = "battle/ethers.txt";
                File.WriteAllLines(Path.Combine(stage, "battle", "enemies.txt"), EnemyNames(battleOverlay));
                files["battle/enemies"] = "battle/enemies.txt";
                File.WriteAllLines(Path.Combine(stage, "battle", "statuses.txt"), StatusTable(battleOverlay));
                files["battle/statuses"] = "battle/statuses.txt";
                // The items' names and what each item box holds: GetItemName's kinds 0 to 3 from the battle overlay's
                // tables, the event items (kind 10) from karakama/evtitem.dat, and the boxes' contents
                // (karakama/itembox.dat, kept as the disc holds it).
                File.WriteAllLines(Path.Combine(stage, "items.txt"), ItemNames(battleOverlay, data.Read("karakama/evtitem.dat")));
                files["items"] = "items.txt";
                File.WriteAllLines(Path.Combine(stage, "battle", "item_texts.txt"), ItemTexts(battleOverlay));
                files["battle/item_texts"] = "battle/item_texts.txt";
                File.WriteAllLines(Path.Combine(stage, "battle", "skill_texts.txt"), SkillTexts(battleOverlay));
                files["battle/skill_texts"] = "battle/skill_texts.txt";
                File.WriteAllLines(Path.Combine(stage, "battle", "agws_names.txt"), AgwsNames(battleOverlay));
                files["battle/agws_names"] = "battle/agws_names.txt";
                File.WriteAllBytes(Path.Combine(stage, "itembox.bin"), data.Read("karakama/itembox.dat"));
                files["itembox"] = "itembox.bin";
                // Where a battle's units stand: posTbl (0xa3dcf0, dataPosTblGet) holds 36 rows of 32 bytes, x, y, z and w as
                // floats and the battle line as a halfword; the party stands at a row mirrored. And the character each
                // unit is drawn with: cidChgTbl (0xa3e258, dataCidGet), a halfword for each of the 196 units, which the
                // retail's model table names as a script's model id does (0x4501 enemy/fema/fema_001, 2 char/pc/kosmos).
                var battlePlaces = new List<string>();
                for (int row = 0; row < 36; row++)
                {
                    int at = OverlayOffset(battleOverlay, 0xa3dcf0 + row * 32);
                    battlePlaces.Add(string.Join(' ', BitConverter.ToSingle(battleOverlay, at).ToString("R", System.Globalization.CultureInfo.InvariantCulture),
                        BitConverter.ToSingle(battleOverlay, at + 8).ToString("R", System.Globalization.CultureInfo.InvariantCulture),
                        BitConverter.ToInt16(battleOverlay, at + 16).ToString(System.Globalization.CultureInfo.InvariantCulture)));
                }
                File.WriteAllLines(Path.Combine(stage, "battle", "places.txt"), battlePlaces);
                files["battle/places"] = "battle/places.txt";
                var battleNames = RetailNames.Read(executable);
                var characters = new List<string>();
                for (int unit = 0; unit < 196; unit++)
                {
                    string model = ModelOf(data, battleNames, BitConverter.ToUInt16(battleOverlay, OverlayOffset(battleOverlay, 0xa3e258 + unit * 2)));
                    characters.Add(model.Length > 0 ? model[..^RetailNames.ModelExtension.Length] : "");
                }
                File.WriteAllLines(Path.Combine(stage, "battle", "models.txt"), characters);
                files["battle/models"] = "battle/models.txt";
                // The motion files' names (motFile, 0xa3e3dc, dataMotNameGetSub), by number: a unit's own by its number (shio
                // for Shion, vx01 for the VX, guno_023 for a Drone G1), then from 0x103 an A.G.W.S. weapon's motions (bd0
                // for a sword, mg0 for a machine gun), which the table holds from 0x12e on 0x2a words earlier.
                string OverlayText(int address)
                {
                    int pointer = BitConverter.ToInt32(battleOverlay, OverlayOffset(battleOverlay, address));
                    int at = pointer == 0 ? -1 : OverlayOffset(battleOverlay, pointer);
                    return at < 0 ? "" : System.Text.Encoding.Latin1.GetString(battleOverlay, at, Array.IndexOf(battleOverlay, (byte)0, at) - at);
                }
                // Number 0 is none: its word (before motFile proper) is not a name.
                File.WriteAllLines(Path.Combine(stage, "battle", "motion_names.txt"),
                    Enumerable.Range(0, 0x157).Select(number => number == 0 ? "" : OverlayText(0xa3e3dc + 4 * (number < 0x12e ? number : number - 0x2a))));
                files["battle/motion_names"] = "battle/motion_names.txt";
                // An A.G.W.S.'s weapon motions are named for it by the table at 0xa3e8a0, from unit 17 on: v1_ for the VX.
                File.WriteAllLines(Path.Combine(stage, "battle", "agws_motion_prefixes.txt"), Enumerable.Range(0, 13).Select(index => OverlayText(0xa3e8a0 + 4 * index)));
                files["battle/agws_motion_prefixes"] = "battle/agws_motion_prefixes.txt";
                // The weapons' models: the table at 0xa3ebb8 (dataPackWpnMdlNameGet) pairs a weapon's number with its
                // model's name, a word each, up to a zero number; a line here for each, the number and then the name.
                var weaponModels = new List<string>();
                for (int pair = 0; ; pair++)
                {
                    int at = OverlayOffset(battleOverlay, 0xa3ebb8 + pair * 8);
                    uint number = BitConverter.ToUInt32(battleOverlay, at), name = BitConverter.ToUInt32(battleOverlay, at + 4);
                    if (number == 0) break;
                    int text = OverlayOffset(battleOverlay, (int)name), end = text;
                    while (end < battleOverlay.Length && battleOverlay[end] != 0) end++;
                    weaponModels.Add($"{number} {System.Text.Encoding.ASCII.GetString(battleOverlay, text, end - text)}");
                }
                // A weapon the table does not pair (an A.G.W.S.'s) is drawn by the model its id names (dataUnitFileLoadWep,
                // dataWidGet's table at 0xa3e170, weapons below 0x75; 0x3000 is none): the VX's SWD21AG is 0x3602.
                var paired = weaponModels.Select(line => line.Split(' ')[0]).ToHashSet();
                for (int weapon = 1; weapon < 0x75; weapon++)
                {
                    int id = BitConverter.ToInt16(battleOverlay, OverlayOffset(battleOverlay, 0xa3e170 + 2 * weapon));
                    if (id is 0 or 0x3000 || paired.Contains(weapon.ToString(System.Globalization.CultureInfo.InvariantCulture))) continue;
                    string model = ModelOf(data, battleNames, id);
                    if (model.Length > 0) weaponModels.Add($"{weapon} {Path.GetFileNameWithoutExtension(model)}");
                }
                File.WriteAllLines(Path.Combine(stage, "battle", "weapons.txt"), weaponModels);
                files["battle/weapons"] = "battle/weapons.txt";

                // The battle maps' AI files, which hold each map's monster sets: thinkMapGet (0xa1ced8) finds the file
                // whose number is the index of the battle map in its table at 0xa3e8e8 (100 words); file 0 serves the
                // battles of maps the table does not name.
                Directory.CreateDirectory(Path.Combine(stage, "battle", "think"));
                var battleMaps = new List<string>();
                for (int index = 0; index < 100; index++)
                {
                    int map = BitConverter.ToInt32(battleOverlay, OverlayOffset(battleOverlay, 0xa3e8e8 + index * 4));
                    battleMaps.Add(map.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    string member = $"yamamoto/think/think{index:000}.bin";
                    if (index != Wol.Games.Saga.Runtime.RetailMonsterSets.DefaultFile && map == 0) continue;
                    var think = data.Read(member);
                    _ = new Wol.Games.Saga.Runtime.RetailMonsterSets(think);
                    File.WriteAllBytes(Path.Combine(stage, "battle", "think", $"{index:000}.bin"), think);
                    files[$"battle/think/{index:000}"] = $"battle/think/{index:000}.bin";
                    // The file's code, translated: each monster set's own code and each member's, as the battle starts them.
                    var thinkEntries = new List<(string, int)>();
                    int setTable = BitConverter.ToUInt16(think, 0);
                    for (int set = 0; setTable + set * 10 + 10 <= think.Length && BitConverter.ToUInt16(think, setTable + set * 10) != 0; set++)
                    {
                        int at = setTable + set * 10;
                        if (BitConverter.ToUInt16(think, at + 4) is var code and > 0) thinkEntries.Add(($"set{set}", code));
                        // Its code for each turn's start (thinkTurnStartExec, after calcTurnStart) and end (thinkTurnEndExec,
                        // before calcTurnEnd): the tutorials' messages and the virtual pad that shows their commands.
                        if (BitConverter.ToUInt16(think, at + 6) is var start and > 0) thinkEntries.Add(($"set{set}.start", start));
                        if (BitConverter.ToUInt16(think, at + 8) is var end and > 0) thinkEntries.Add(($"set{set}.end", end));
                        for (int unit = BitConverter.ToUInt16(think, at), number = 0; unit + 8 <= think.Length && BitConverter.ToUInt16(think, unit) != 0; unit += 8, number++)
                        {
                            if (BitConverter.ToUInt16(think, unit + 4) is var ai and > 0) thinkEntries.Add(($"set{set}.member{number}", ai));
                            // Its code as a strike's damage lands on it (thinkUnitDmgExec, from scenarioBatEnd).
                            if (BitConverter.ToUInt16(think, unit + 6) is var damage and > 0) thinkEntries.Add(($"set{set}.member{number}.damage", damage));
                        }
                    }
                    File.WriteAllText(Path.Combine(stage, "battle", "think", $"{index:000}.json"), ThinkTranslation.Translate($"think{index:000}", think, thinkEntries).ToJsonString());
                    files[$"battle/think/{index:000}.flows"] = $"battle/think/{index:000}.json";
                }
                // The battle maps' cameras: a battle map's third section (at the offset in its fifth word) is a think
                // program whose head names (its first halfword) a zero-ended list of camera sets, each a zero-ended list of (camera event,
                // code offset) pairs, which camEventExec runs as the battle asks for each event.
                Directory.CreateDirectory(Path.Combine(stage, "battle", "camera"));
                for (int number = 0; number < 100; number++)
                {
                    string mapFile = $"yamamoto/map/map{number:000}.bin";
                    if (!data.Contains(mapFile)) continue;
                    byte[] map = data.Read(mapFile);
                    if (map.Length < 0x14 || BitConverter.ToUInt32(map, 0) < 3) continue;
                    int start = (int)BitConverter.ToUInt32(map, 0x10);
                    if (start <= 0 || start >= map.Length) continue;
                    byte[] camera = map[start..];
                    var cameraEntries = new List<(string, int)>();
                    // The program's own start, which camInitExec runs as the battle begins: the map's lights and colour.
                    if (BitConverter.ToUInt16(camera, 2) is var init and > 0) cameraEntries.Add(("init", init));
                    int cameraSets = BitConverter.ToUInt16(camera, 0);
                    for (int set = 0; cameraSets + set * 2 + 2 <= camera.Length && BitConverter.ToUInt16(camera, cameraSets + set * 2) is var list and > 0; set++)
                        for (int pair = list; pair + 4 <= camera.Length && BitConverter.ToUInt16(camera, pair) is var cameraEvent and > 0; pair += 4)
                            cameraEntries.Add(($"set{set}.event{cameraEvent}", BitConverter.ToUInt16(camera, pair + 2)));
                    File.WriteAllBytes(Path.Combine(stage, "battle", "camera", $"{number:000}.bin"), camera);
                    files[$"battle/camera/{number:000}"] = $"battle/camera/{number:000}.bin";
                    File.WriteAllText(Path.Combine(stage, "battle", "camera", $"{number:000}.json"), ThinkTranslation.Translate($"camera{number:000}", camera, cameraEntries).ToJsonString());
                    files[$"battle/camera/{number:000}.flows"] = $"battle/camera/{number:000}.json";
                }
                File.WriteAllLines(Path.Combine(stage, "battle", "think_maps.txt"), battleMaps);
                files["battle/think_maps"] = "battle/think_maps.txt";
                // The field's radar: the panel and the two bars that frame it, as GameRadarDraw draws them.
                foreach (var (name, picture) in RadarPictures(new RetailSheet(data.Read(RadarSheet), _host.Graphics), _host.Graphics))
                {
                    _host.SavePng(picture, Path.Combine(stage, name + ".png"));
                    files[name] = name + ".png";
                }
                // The battle's result screen: the menu sheet's windows, lettering and portraits.
                foreach (var (name, picture) in ResultPictures(new RetailSheet(data.Read(MenuSheet), _host.Graphics), _host.Graphics))
                {
                    _host.SavePng(picture, Path.Combine(stage, name + ".png"));
                    files[name] = name + ".png";
                }
                // The U.M.N.'s pictures and mails.
                foreach (var (name, picture) in UmnPictures(new RetailSheet(data.Read(UmnSheet), _host.Graphics), _host.Graphics, executable))
                {
                    _host.SavePng(picture, Path.Combine(stage, name + ".png"));
                    files[name] = name + ".png";
                }
                {
                    var mails = new List<string>();
                    foreach (var (id, subject, sender) in UmnMailHeaders(data.Read(UmnMailHeaderList)))
                    {
                        if (UmnMailParts(data.Read(UmnMailFile(id))) is not { } parts || parts.Tile.Length == 0) continue;
                        var (text, tile, colour) = parts;
                        File.WriteAllBytes(Path.Combine(stage, $"umn_mail_{id}.bin"), text);
                        files[$"umn_mail_{id}"] = $"umn_mail_{id}.bin";
                        if (!_host.ConvertJpegToPng(tile, UmnMailTileSize, UmnMailTileSize, Path.Combine(stage, $"umn_mail_tile_{id}.png")))
                            throw new InvalidDataException("A mail's page tile does not match the retail disc.");
                        files[$"umn_mail_tile_{id}"] = $"umn_mail_tile_{id}.png";
                        mails.Add(string.Join('\t', id, subject, sender, colour.ToString("x6", System.Globalization.CultureInfo.InvariantCulture)));
                    }
                    File.WriteAllLines(Path.Combine(stage, "umn_mails.txt"), mails, System.Text.Encoding.Latin1);
                    files["umn_mails"] = "umn_mails.txt";
                    // The Procurator's talks a mail leads to (UmnEventTextMake): a page a line, its speaker before it.
                    for (int talk = 0; talk < UmnTalks; talk++)
                    {
                        if (!data.Contains(UmnTalkFile(talk))) continue;
                        var pages = UmnTalkPages(data.Read(UmnTalkFile(talk))).Select(page => page.Speaker + "\t" + page.Text.Replace('\n', UmnTalkNewline)).ToList();
                        File.WriteAllLines(Path.Combine(stage, $"umn_talk_{talk}.txt"), pages, System.Text.Encoding.Latin1);
                        files[$"umn_talk_{talk}"] = $"umn_talk_{talk}.txt";
                    }
                }
                // The help window's parts (MenuInfoWindow), from the menus' second sheet as sprite table 11 (0x36cd18 + 88: palette
                // CBP 0xfdf00, the sheet's byte 0x37c00) cuts them: its grid 384 by 48 at 0, 208 (0xb00), its band 500 by 7 at
                // 0, 201 (0xb01) and its bar 10 by 72 at 230, 56 (0xb02).
                var helpParts = new RetailSheet(data.Read(MenuPartsSheet), _host.Graphics).DecodePsmt8(_host.Graphics, 0, 16, 1024, 256, 0x37c00)
                    ?? throw new InvalidDataException("The menus' second sheet does not match the retail disc.");
                foreach (var (name, x, y, width, height) in new[] { ("menu_help_grid", 0, 208, 384, 48), ("menu_help_band", 0, 201, 500, 7), ("menu_help_bar", 230, 56, 10, 72) })
                {
                    var cut = new byte[width * height * 4];
                    for (int row = 0; row < height; row++) Buffer.BlockCopy(helpParts.Pixels, ((y + row) * 1024 + x) * 4, cut, row * width * 4, width * 4);
                    _host.SavePng(new RasterImage(width, height, RasterFormat.Rgba8, cut), Path.Combine(stage, name + ".png"));
                    files[name] = name + ".png";
                }
                // The ether tree's pictures, from the same sheet in the light palette (CBP 0xfde00, byte 0x37800), as the
                // sprite table 0x12 cuts them: the three tiles 38 by 48 from 0, 0, the lamp 13 by 16 at 160, 0 and the
                // cursor's frame 46 by 56 at 114, 0.
                var lightParts = new RetailSheet(data.Read(MenuPartsSheet), _host.Graphics).DecodePsmt8(_host.Graphics, 0, 16, 1024, 256, 0x37800)
                    ?? throw new InvalidDataException("The menus' second sheet does not match the retail disc.");
                foreach (var (name, x, y, width, height) in new[]
                {
                    ("ether_tile_0", 0, 0, 38, 48), ("ether_tile_1", 38, 0, 38, 48), ("ether_tile_2", 76, 0, 38, 48),
                    ("ether_lamp", 160, 0, 13, 16), ("ether_cursor", 114, 0, 46, 56),
                })
                {
                    var cut = new byte[width * height * 4];
                    for (int row = 0; row < height; row++) Buffer.BlockCopy(lightParts.Pixels, ((y + row) * 1024 + x) * 4, cut, row * width * 4, width * 4);
                    _host.SavePng(new RasterImage(width, height, RasterFormat.Rgba8, cut), Path.Combine(stage, name + ".png"));
                    files[name] = name + ".png";
                }

                progress("Rendering the system sounds with the game's sound driver…");
                byte[] libsd = disc.ReadFile("IOP/LIBSD.IRX"), ssd = disc.ReadFile("IOP/SSD.IRX");
                byte[][] banks = { data.Read(SystemSounds.SystemSet + ".SWD"), data.Read(SystemSounds.SystemSecondBank) };
                byte[] sequences = data.Read(SystemSounds.SystemSet + ".SED");
                foreach (int number in SystemSounds.Numbers(sequences))
                {
                    byte[] wav = SystemSounds.Render(_host.CreateAudioSandbox(), libsd, ssd, banks, sequences, number);
                    if (wav.Length == 0) continue;
                    string asset = SystemSounds.SystemAsset(number);
                    File.WriteAllBytes(Path.Combine(stage, asset + ".wav"), wav);
                    files[asset] = asset + ".wav";
                }
                foreach (int number in SystemSounds.Title)
                    if (!files.ContainsKey(SystemSounds.SystemAsset(number))) throw new InvalidDataException($"System sound {number} is silent.");
                byte[] fieldBank = data.Read(SystemSounds.FieldSet + ".SWD"), fieldSequences = data.Read(SystemSounds.FieldSet + ".SED");
                foreach (int number in SystemSounds.Numbers(fieldSequences))
                {
                    byte[] wav = SystemSounds.Render(_host.CreateAudioSandbox(), libsd, ssd, new[] { fieldBank }, fieldSequences, number);
                    if (wav.Length == 0) continue;
                    string asset = SystemSounds.FieldAsset(number);
                    File.WriteAllBytes(Path.Combine(stage, asset + ".wav"), wav);
                    files[asset] = asset + ".wav";
                }

                progress("Rendering the battle's sounds with the game's sound driver…");
                foreach (string member in data.Paths.Where(p => p.StartsWith(SystemSounds.BattleBanks, StringComparison.Ordinal) && p.EndsWith(".bin", StringComparison.Ordinal)).ToList())
                {
                    string file = Path.GetFileNameWithoutExtension(member);
                    foreach (var (part, partSequences, partBank) in SystemSounds.BattleParts(data.Read(member)))
                        foreach (int number in SystemSounds.Numbers(partSequences))
                        {
                            byte[] wav = SystemSounds.Render(_host.CreateAudioSandbox(), libsd, ssd, new[] { partBank }, partSequences, number);
                            if (wav.Length == 0) continue;
                            string asset = SystemSounds.BattleAsset(file, part, number);
                            File.WriteAllBytes(Path.Combine(stage, asset + ".wav"), wav);
                            files[asset] = asset + ".wav";
                        }
                }
                // Each character's base name for its battle banks (the battle overlay's table at 0xa424ec, by character).
                {
                    var bases = new List<string>();
                    for (int character = 0; character < BattleSoundBaseCount; character++)
                    {
                        int pointer = BitConverter.ToInt32(battleOverlay, BattleSoundBases - OverlayBase + OverlayFileStart + character * 4);
                        if (pointer < OverlayBase || pointer - OverlayBase + OverlayFileStart >= battleOverlay.Length) continue;
                        int at = pointer - OverlayBase + OverlayFileStart, end = Array.IndexOf(battleOverlay, (byte)0, at);
                        if (end > at) bases.Add($"{character}\t{System.Text.Encoding.ASCII.GetString(battleOverlay, at, end - at).ToLowerInvariant()}");
                    }
                    File.WriteAllLines(Path.Combine(stage, "battle_sound_bases.txt"), bases);
                    files["battle_sound_bases"] = "battle_sound_bases.txt";
                }

                progress("Installing the opening movies…");
                var sets = new[] { data, new RetailArchive(disc, 1), new RetailArchive(disc, 2) };
                var movies = new List<(RetailArchive, string, string)>();
                foreach (var (member, asset) in OpeningMovies) movies.Add((sets[2], member, asset));
                foreach (var (_, set, member, asset) in SceneMovies) movies.Add((sets[set], member, asset));
                foreach (var (archive, member, asset) in movies)
                {
                    string installed = asset + ".pss";
                    string path = Path.Combine(stage, installed);
                    File.WriteAllBytes(path, archive.Read(member));
                    using (var parsed = PS2Movie.Open(path))
                    {
                        if (Math.Abs(parsed.FrameRate - 30000.0 / 1001.0) > 0.1 || parsed.Seconds <= 0
                            || !parsed.TryReadPicture(out var first) || first is not { } picture
                            || picture.Width != MovieWidth || picture.Height != MovieHeight)
                            throw new InvalidDataException($"The movie {member} does not match the retail picture.");
                    }
                    files[asset] = installed;
                }

                progress("Installing the opening's voices…");
                foreach (var (_, set, member, asset, rate, expected) in VoiceStreams)
                {
                    IPS2MovieAudio voice = PS2MovieAudio.Interleaved(sets[set].Read(member), rate, 2, VoiceInterleave);
                    if (Math.Abs(voice.Seconds - expected) > 0.5) throw new InvalidDataException($"The voice stream {member} does not match the retail disc.");
                    string sound = asset + ".wav";
                    File.WriteAllBytes(Path.Combine(stage, sound), Wav(voice));
                    files[asset] = sound;
                }

                progress("Translating the opening's scene scripts…");
                var library = new[] { new ScriptPackage(data.Read("base.evt")), new ScriptPackage(data.Read("system.evt")) };
                // The parts of the maps the scripts hide or show by number, by the script, which the maps keep apart.
                var stageParts = new Dictionary<string, IReadOnlyCollection<int>>(StringComparer.Ordinal);
                foreach (var (set, member, asset) in OpeningScenes)
                {
                    var translation = new SceneTranslation(Path.GetFileNameWithoutExtension(member), new ScriptPackage(sets[set].Read(member)), library);
                    File.WriteAllText(Path.Combine(stage, asset + ".json"), translation.Document.ToJsonString());
                    files[asset] = asset + ".json";
                    stageParts[Path.GetFileNameWithoutExtension(member)] = translation.StageParts;
                }

                progress("Reading the game's places…");
                var names = RetailNames.Read(executable);
                var places = new JsonObject();
                var enemySets = new SortedSet<string>(StringComparer.Ordinal);
                var maps = new SortedSet<string>(StringComparer.Ordinal);
                // The scripts of the places that show each map: the parts they hide by number are the map's own.
                var mapScripts = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
                // The stage scripts the places run.
                var scripts = new SortedSet<string>(StringComparer.Ordinal);
                // The motion packs the places load for their actors (loadmot), installed under their own names.
                var placeMotions = new SortedSet<string>(StringComparer.Ordinal);
                // The models of the disc, by the file they are in.
                var models = new SortedSet<string>(StringComparer.Ordinal);
                // The model the retail's table names by each id a script may name it by.
                var registry = new JsonObject();
                foreach (var (id, named) in names.Ids())
                {
                    foreach (string file in named)
                        if (data.Contains(file))
                        {
                            registry[id.ToString(System.Globalization.CultureInfo.InvariantCulture)] = Asset(file);
                            models.Add(file);
                            break;
                        }
                }
                var faceSheets = new Dictionary<string, string>(StringComparer.Ordinal);
                // The enemies' sound sets the places load (enese).
                var enemySoundSets = new SortedSet<string>(StringComparer.Ordinal);
                // The sound driver the retail boots in its IOP, which plays the places' music.
                File.WriteAllBytes(Path.Combine(stage, PlaceMusic.LibsdAsset + ".irx"), libsd);
                files[PlaceMusic.LibsdAsset] = PlaceMusic.LibsdAsset + ".irx";
                File.WriteAllBytes(Path.Combine(stage, PlaceMusic.SsdAsset + ".irx"), ssd);
                files[PlaceMusic.SsdAsset] = PlaceMusic.SsdAsset + ".irx";
                // A place's music: the sequence its file names, and the sound set its music plays with.
                void InstallMusic(string member, string asset, string extension)
                {
                    if (files.ContainsKey(asset) || !data.Contains(member)) return;
                    string installed = asset + extension;
                    File.WriteAllBytes(Path.Combine(stage, installed), data.Read(member));
                    files[asset] = installed;
                }
                foreach (string track in PlaceMusic.BattleTracks)
                {
                    InstallMusic(PlaceMusic.BattleSequences + track + ".SMD", PlaceMusic.SequenceAsset(track), ".smd");
                    InstallMusic(PlaceMusic.BattleSequences + track + ".SWD", PlaceMusic.BankAsset(track), ".swd");
                }
                foreach (string jingle in PlaceMusic.BattleJingles)
                    InstallMusic(PlaceMusic.BattleSequences + jingle + ".SMD", PlaceMusic.SequenceAsset(jingle), ".smd");
                InstallMusic(PlaceMusic.Sequences + PlaceMusic.UmnTrack + ".SMD", PlaceMusic.SequenceAsset(PlaceMusic.UmnTrack), ".smd");
                InstallMusic(PlaceMusic.Sequences + PlaceMusic.UmnTrack + ".SWD", PlaceMusic.BankAsset(PlaceMusic.UmnTrack), ".swd");
                // Retail menu & shop data tables (endou/*).
                InstallMusic("endou/shop/shopdata.bin", "menu_shopdata", ".bin");
                InstallMusic("endou/skill/skilldat.bin", "menu_skilldat", ".bin");
                InstallMusic("endou/para/paraup.bin", "menu_paraup", ".bin");
                InstallMusic("endou/umn/umntxt.bin", "menu_umntxt", ".bin");
                InstallMusic("endou/umn/histree.bin", "menu_histree", ".bin");
                InstallMusic("endou/savemap.bin", "menu_savemap", ".bin");
                foreach (string member in data.Paths)
                {
                    int id = RetailScene.IdOf(member);
                    if (id < 0) continue;
                    var place = RetailScene.Parse(id, data.Read(member));
                    var held = new List<string>();
                    foreach (string actor in place.Actors)
                    {
                        string model = ActorModel(data, names, actor);
                        if (model.Length == 0) continue;
                        models.Add(model);
                        held.Add(Asset(model));
                    }
                    if (place.Stage.Length > 0) scripts.Add(place.Stage);
                    // The faces the place loads: the face of each character, by the model of the character it is of.
                    var faces = new JsonObject();
                    foreach (string face in place.Faces)
                    {
                        int characterId = names.Id(face);
                        if (characterId == 0) continue;
                        string character = ModelOf(data, names, characterId);
                        if (character.Length == 0) continue;
                        string model = FaceModel(data, names, characterId);
                        if (model.Length == 0) continue;
                        models.Add(model);
                        faceSheets.TryAdd(model, character[..character.LastIndexOf('.')] + ".xtx");
                        faces[Asset(character)] = Asset(model);
                    }
                    foreach (string actorAsset in held)
                    {
                        string faceFile = actorAsset + "_face" + RetailNames.ModelExtension;
                        if (!data.Contains(faceFile)) continue;
                        models.Add(faceFile);
                        faceSheets.TryAdd(faceFile, actorAsset + ".xtx");
                    }
                    places[id.ToString(System.Globalization.CultureInfo.InvariantCulture)] = new JsonObject
                    {
                        ["map"] = place.Map,
                        ["stage"] = place.Stage,
                        ["enemies"] = place.Enemies,
                        ["movies"] = new JsonArray(place.Movies.Select(name => (JsonNode)name).ToArray()),
                        ["actors"] = new JsonArray(held.Select(name => (JsonNode)name).ToArray()),
                        ["faces"] = faces,
                    };
                    // The place's music: the sequences its file names, in the order it names them, and the sound sets
                    // its music plays with.
                    var music = new JsonArray();
                    foreach (var track in place.Music)
                    {
                        music.Add(new JsonObject { ["name"] = track.Name, ["plays"] = track.Plays });
                        if (track.Skipped) continue;
                        InstallMusic(PlaceMusic.Sequences + track.Name + ".SMD", PlaceMusic.SequenceAsset(track.Name), ".smd");
                    }
                    if (music.Count > 0) places[id.ToString(System.Globalization.CultureInfo.InvariantCulture)]!["music"] = music;
                    if (place.SoundSets.Count > 0)
                    {
                        places[id.ToString(System.Globalization.CultureInfo.InvariantCulture)]!["sound_sets"] =
                            new JsonArray(place.SoundSets.Select(name => (JsonNode)name).ToArray());
                        foreach (string set in place.SoundSets)
                        {
                            InstallMusic(PlaceMusic.Banks + set + ".SWD", PlaceMusic.BankAsset(set), ".swd");
                            InstallMusic(PlaceMusic.Banks + set + ".SED", PlaceMusic.EffectAsset(set), ".sed");
                        }
                    }
                    var motions = new JsonObject();
                    foreach (var (buffer, pack) in place.Motions)
                    {
                        if (!data.Contains($"motion/{pack}.fpk")) continue;
                        motions[buffer.ToString(System.Globalization.CultureInfo.InvariantCulture)] = pack;
                        placeMotions.Add(pack);
                    }
                    if (motions.Count > 0) places[id.ToString(System.Globalization.CultureInfo.InvariantCulture)]!["motions"] = motions;
                    // The sound set each enemy plays from (enese), by its model as the place's actors name it.
                    var enemySounds = new JsonObject();
                    foreach (var (actor, set) in place.EnemySounds)
                    {
                        string model = ActorModel(data, names, actor);
                        if (model.Length == 0 || !data.Contains(SystemSounds.EnemySets + set + ".SED") || !data.Contains(SystemSounds.EnemySets + set + ".SWD")) continue;
                        enemySounds[Asset(model)] = set;
                        enemySoundSets.Add(set);
                    }
                    if (enemySounds.Count > 0) places[id.ToString(System.Globalization.CultureInfo.InvariantCulture)]!["enemy_sounds"] = enemySounds;
                    if (place.Map.Length > 0) maps.Add(place.Map);
                    if (place.Enemies.Length > 0 && data.Contains($"matumoto/{place.Enemies}.dat")) enemySets.Add(place.Enemies);
                    if (place.Map.Length > 0 && place.Stage.Length > 0)
                    {
                        if (!mapScripts.TryGetValue(place.Map, out var shown)) mapScripts[place.Map] = shown = new SortedSet<string>(StringComparer.Ordinal);
                        shown.Add(place.Stage);
                    }
                }
                File.WriteAllText(Path.Combine(stage, "places.json"), new JsonObject { ["schema"] = 1, ["places"] = places }.ToJsonString());
                progress("Rendering the enemies' sounds with the game's sound driver…");
                foreach (string set in enemySoundSets)
                {
                    byte[] bank = data.Read(SystemSounds.EnemySets + set + ".SWD"), enemySequences = data.Read(SystemSounds.EnemySets + set + ".SED");
                    foreach (int number in SystemSounds.Numbers(enemySequences))
                    {
                        // The field holds its own bank (REGISTCF) beside the enemies': an enemy's sound may
                        // change to it (GUNO024C's sound 6, as it sees the player).
                        byte[] wav = SystemSounds.Render(_host.CreateAudioSandbox(), libsd, ssd, new[] { fieldBank, bank }, enemySequences, number);
                        if (wav.Length == 0) continue;
                        string asset = SystemSounds.EnemyAsset(set, number);
                        File.WriteAllBytes(Path.Combine(stage, asset + ".wav"), wav);
                        files[asset] = asset + ".wav";
                    }
                }
                // The enemy presets each place loads (Enemy_LoadPreset: a count, then a record of 0x50 an enemy, which the
                // enemy's argument 0x2c picks), a line a record: Enemy_Init gives the enemy its distances, speed, sight,
                // radius, kind of behaviour, its counts and its flags (+0x3c) from it.
                foreach (string set in enemySets)
                {
                    byte[] presets = data.Read($"matumoto/{set}.dat");
                    var lines = new List<string>();
                    for (int at = 4, index = 0, count = BitConverter.ToInt32(presets, 0); index < count && at + 0x50 <= presets.Length; index++, at += 0x50)
                        lines.Add(FormattableString.Invariant(
                            $"{BitConverter.ToSingle(presets, at + 0x04)} {BitConverter.ToSingle(presets, at + 0x0c)} {BitConverter.ToSingle(presets, at + 0x10)} {BitConverter.ToSingle(presets, at + 0x14)} {BitConverter.ToSingle(presets, at + 0x1c)} {presets[at + 0x2e]} {BitConverter.ToUInt16(presets, at + 0x24)} {BitConverter.ToInt16(presets, at + 0x30)} {BitConverter.ToSingle(presets, at)} {BitConverter.ToSingle(presets, at + 0x08)} {BitConverter.ToInt32(presets, at + 0x3c)} {BitConverter.ToUInt16(presets, at + 0x28)} {BitConverter.ToUInt16(presets, at + 0x32)} {BitConverter.ToUInt16(presets, at + 0x38)} {BitConverter.ToUInt16(presets, at + 0x3a)} {BitConverter.ToSingle(presets, at + 0x34)}"));
                    Directory.CreateDirectory(Path.Combine(stage, "enemies"));
                    File.WriteAllLines(Path.Combine(stage, "enemies", set + ".txt"), lines);
                    files["enemies/" + set] = $"enemies/{set}.txt";
                }
                files["places"] = "places.json";
                File.WriteAllText(Path.Combine(stage, "models.json"), new JsonObject { ["schema"] = 1, ["models"] = registry }.ToJsonString());
                files["models"] = "models.json";

                progress("Converting the game's battle maps…");
                var normals = RetailModel.Normals(executable);
                // The battle maps' own floors: a battle map's first section (at the offset in its third word) is the
                // model the battle stands on, and its second (at the offset in its fourth word) the sheet it is drawn
                // with. Each is installed as the map BMnnn.
                for (int number = 0; number < 100; number++)
                {
                    string mapFile = $"yamamoto/map/map{number:000}.bin";
                    if (!data.Contains(mapFile)) continue;
                    byte[] battleMap = data.Read(mapFile);
                    if (battleMap.Length < 0x14 || BitConverter.ToUInt32(battleMap, 0) < 3) continue;
                    int model = (int)BitConverter.ToUInt32(battleMap, 0x8), sheet = (int)BitConverter.ToUInt32(battleMap, 0xc);
                    if (model <= 0 || sheet <= model || sheet >= battleMap.Length) continue;
                    int sheetEnd = (int)BitConverter.ToUInt32(battleMap, 0x10) is var camera && camera > sheet && camera <= battleMap.Length ? camera : battleMap.Length;
                    WriteMapModel(_host, RetailModel.Convert(battleMap[model..sheet], normals),
                        new RetailSheet(battleMap[sheet..sheetEnd], _host.Graphics), $"BM{number:000}", stage, files);
                }

                // The models of the objects Unit_CreateUwamono's kinds draw (the table at 0x4c9f20 that its loader reads
                // data\obj\muobj\<name>.lex and .xtx from): the item boxes, the save and shop symbols and the rest, a
                // line each in the table's order, empty where the disc holds none. A model of more than one part names,
                // after a tab, where its part 1 stands: the item box's lid turns about it.
                var uwamono = new List<string>();
                for (uint entry = 0; entry < 14; entry++)
                {
                    string name = executable.String(BitConverter.ToUInt32(executable.Data(0x4c9f20 + 4 * entry, 4)));
                    string file = name.Replace('\\', '/')["data/".Length..] + RetailNames.ModelExtension;
                    if (!data.Contains(file)) { uwamono.Add(""); continue; }
                    models.Add(file);
                    string line = Asset(file);
                    if (RetailModel.PartOrigin(ArxArchive.Extract(data.Read(file)), 1) is { } hinge)
                        line += FormattableString.Invariant($"\t{hinge.X} {hinge.Y} {hinge.Z}");
                    uwamono.Add(line);
                }
                File.WriteAllLines(Path.Combine(stage, "uwamono_models.txt"), uwamono);
                files["uwamono_models"] = "uwamono_models.txt";

                progress("Converting the game's models…");
                foreach (string model in models)
                    ConvertActor(_host, data, normals, model, Asset(model), stage, files, faceSheets.GetValueOrDefault(model));
                // The main menu's formation cubes (MenuTairetuLoad): the floor (endou/poly/tai00) and the marker (tai01), each a
                // model with its own sheet. The menu draws them itself, from their triangles and pictures.
                var formation = new System.Text.StringBuilder();
                foreach (var (part, name) in new[] { ("tai00", "floor"), ("tai01", "marker") })
                {
                    var converted = RetailModel.Convert(ArxArchive.Extract(data.Read($"endou/poly/{part}.lex")), normals);
                    var sheet = new RetailSheet(ArxArchive.Extract(data.Read($"endou/poly/{part}.xtx")), _host.Graphics);
                    foreach (var surface in converted.Surfaces)
                    {
                        string picture = surface.TextureName.Length > 0 ? $"menu_formation_{name}" : "";
                        if (picture.Length > 0)
                        {
                            _host.SavePng(sheet.Picture(surface.Texture), Path.Combine(stage, picture + ".png"));
                            files[picture] = picture + ".png";
                        }
                        // The material's diffuse share colours the parallel lights (the marker's pyramid takes 1.23, its base a cyan).
                        formation.Append(name).Append('\t').Append(picture).Append('\t').Append(string.Join(' ', new[] { surface.Diffuse.X, surface.Diffuse.Y, surface.Diffuse.Z }
                            .Select(value => value.ToString("R", System.Globalization.CultureInfo.InvariantCulture))));
                        for (int vertex = 0; vertex < surface.Vertices.Count; vertex++)
                        {
                            var (at, normal, uv) = (surface.Vertices[vertex], surface.Normals[vertex], surface.Uv[vertex]);
                            formation.Append('\t').Append(string.Join(' ', new[] { at.X, at.Y, at.Z, normal.X, normal.Y, normal.Z, uv.X, uv.Y }
                                .Select(value => value.ToString("R", System.Globalization.CultureInfo.InvariantCulture))));
                        }
                        // The picture the surface reflects and the share of it the material adds: the formation's materials
                        // reflect nothing, so the line ends with neither.
                        formation.Append('\t').Append("").Append('\t').Append("0");
                        formation.Append('\n');
                    }
                }
                File.WriteAllText(Path.Combine(stage, "menu_formation.txt"), formation.ToString());
                files["menu_formation"] = "menu_formation.txt";
                // The U.M.N.'s backdrop (UmnBgCubeInit): the cube endou/umn/cube.lex with its sheet, which the screen draws
                // itself, from its triangles and pictures, as it draws the formation's.
                {
                    var cube = new System.Text.StringBuilder();
                    var converted = RetailModel.Convert(ArxArchive.Extract(data.Read(UmnCubeModel)), normals);
                    var sheet = new RetailSheet(ArxArchive.Extract(data.Read(UmnCubeSheet)), _host.Graphics);
                    for (int index = 0; index < converted.Surfaces.Count; index++)
                    {
                        var surface = converted.Surfaces[index];
                        string picture = surface.TextureName.Length > 0 ? $"umn_cube_{index}" : "";
                        if (picture.Length > 0)
                        {
                            _host.SavePng(sheet.Picture(surface.Texture), Path.Combine(stage, picture + ".png"));
                            files[picture] = picture + ".png";
                        }
                        cube.Append("cube").Append('\t').Append(picture).Append('\t').Append(string.Join(' ', new[] { surface.Diffuse.X, surface.Diffuse.Y, surface.Diffuse.Z }
                            .Select(value => value.ToString("R", System.Globalization.CultureInfo.InvariantCulture))));
                        for (int vertex = 0; vertex < surface.Vertices.Count; vertex++)
                        {
                            var (at, normal, uv) = (surface.Vertices[vertex], surface.Normals[vertex], surface.Uv[vertex]);
                            cube.Append('\t').Append(string.Join(' ', new[] { at.X, at.Y, at.Z, normal.X, normal.Y, normal.Z, uv.X, uv.Y }
                                .Select(value => value.ToString("R", System.Globalization.CultureInfo.InvariantCulture))));
                        }
                        // The picture the material reflects and the share of it the material adds: the retail draws the cube
                        // again with it, over the cube's own. It is a window of the same sheet, half as wide as the cube's
                        // own picture, with a palette of its own.
                        string reflection = surface.Reflection is null ? "" : $"umn_cube_{index}_reflect";
                        if (surface.Reflection is { } reflected)
                        {
                            _host.SavePng(sheet.Picture(reflected), Path.Combine(stage, reflection + ".png"));
                            files[reflection] = reflection + ".png";
                        }
                        cube.Append('\t').Append(reflection).Append('\t')
                            .Append(surface.ReflectionStrength.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
                        cube.Append('\n');
                    }
                    File.WriteAllText(Path.Combine(stage, "umn_cube.txt"), cube.ToString());
                    files["umn_cube"] = "umn_cube.txt";
                }

                progress("Translating the game's stage scripts…");
                Directory.CreateDirectory(Path.Combine(stage, "script"));
                Directory.CreateDirectory(Path.Combine(stage, "motion"));
                // The numbers of the effects the scripts name: the game creates an effect with the number of one.
                var effects = new SortedSet<int>();
                foreach (string script in scripts)
                {
                    string member = $"scene/{script}.evt";
                    RetailArchive? archive = null;
                    foreach (var set in sets)
                        if (set.Contains(member)) { archive = set; break; }
                    if (archive == null) throw new InvalidDataException($"The disc holds no stage script {member}.");
                    var translation = new SceneTranslation(script, new ScriptPackage(archive.Read(member)), library);
                    File.WriteAllText(Path.Combine(stage, "script", script + ".json"), translation.Document.ToJsonString());
                    files[$"script/{script}"] = $"script/{script}.json";
                    foreach (int number in translation.Effects) effects.Add(number);
                    stageParts[script] = translation.StageParts;
                    // The motions of the script: the pack the script's characters play their motions from. The pack is
                    // packed the way the retail's own files are.
                    string pack = $"mtnpack/{script}.fpk";
                    if (archive.Contains(pack))
                    {
                        string motion = $"motion/{script}.fpk";
                        File.WriteAllBytes(Path.Combine(stage, motion), ArxArchive.Extract(archive.Read(pack)));
                        files[$"motion/{script}"] = motion;
                    }
                    string volume = $"mtnpack/{script}.arc";
                    if (archive.Contains(volume))
                        ExtractStageCameras(ArxArchive.Extract(archive.Read(volume)), script, stage, files);
                }

                progress("Converting the game's maps…");
                // After the scripts: a map keeps apart the parts they hide or show.
                foreach (string map in maps)
                {
                    var parts = new SortedSet<int>();
                    foreach (string script in mapScripts.GetValueOrDefault(map) ?? new SortedSet<string>())
                        if (stageParts.TryGetValue(script, out var named)) parts.UnionWith(named);
                    ConvertMap(_host, data, normals, map, stage, files, parts);
                }

                foreach (string packName in new[] { "shion_cf", "kosmos_cf", "ziggy_cf", "momo_cf", "chaos_cf", "jr_cf", MenuMotions }.Union(placeMotions))
                {
                    string member = $"motion/{packName}.fpk";
                    if (!data.Contains(member)) continue;
                    string motion = $"motion/{packName}.fpk";
                    File.WriteAllBytes(Path.Combine(stage, motion), ArxArchive.Extract(data.Read(member)));
                    files[$"motion/{packName}"] = motion;
                }

                // The battle's table: each character's starting statistics, the AGWS' and the enemies', as the battle
                // overlay reads them. It is kept as the disc holds it and read by the game state.
                {
                    var table = data.Read(Wol.Games.Saga.Runtime.RetailUnitTable.Member);
                    var units = new Wol.Games.Saga.Runtime.RetailUnitTable(table);
                    // Each technique plays an effect of the same table the scripts name theirs from (scenarioEffCall).
                    for (int technique = 1; technique <= units.TechniqueCount; technique++)
                        if (units.Effect(technique) > 0) effects.Add(units.Effect(technique));
                    // The effects a unit leaves the battle in (sefCnvDeathEffectNo): def004 to def012 and the bosses' own.
                    for (int death = 2603; death < 2612; death++) effects.Add(death);
                    // The boost each unit shows as it boosts (decoEffCall kind 100, by size class): 0xa3d to 0xa3f.
                    for (int boost = 0xa3d; boost <= 0xa3f; boost++) effects.Add(boost);
                    // A member calling its A.G.W.S. and leaving it (decoEffCall 0x66 and 0x67): 0xa40 and 0xa41.
                    effects.Add(0xa40);
                    // The dust a unit raises as it leaps and lands (unitCmdJump's decoEffCall 0x65): 0xa28.
                    effects.Add(0xa28);
                    effects.Add(0xa41);
                    // The effects a member's special starts with (decoEffCall): the table at 0xa3d6e0 names a character
                    // and its two (kinds 0 and 1), three words a row until a zero; Shion's charge before Lightning Blast, kind 1, is 2504.
                    var decorations = new List<string>();
                    for (int row = 0; ; row++)
                    {
                        int at = OverlayOffset(battleOverlay, 0xa3d6e0 + row * 12);
                        int character = BitConverter.ToInt32(battleOverlay, at);
                        if (character == 0) break;
                        int first = BitConverter.ToInt32(battleOverlay, at + 4), second = BitConverter.ToInt32(battleOverlay, at + 8);
                        effects.Add(first);
                        effects.Add(second);
                        decorations.Add($"{character} {first} {second}");
                    }
                    File.WriteAllLines(Path.Combine(stage, "battle", "decorations.txt"), decorations);
                    files["battle/decorations"] = "battle/decorations.txt";
                    // The effects that dim the battle while they play, a number a line.
                    File.WriteAllLines(Path.Combine(stage, "battle", "dimming.txt"),
                        RetailEffect.Dimming(executable).Select(effect => effect.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                    files["battle/dimming"] = "battle/dimming.txt";
                    for (int boss = 151; boss <= 186; boss++) effects.Add(Wol.Games.Saga.Runtime.BattleSession.BossDeathEffect(boss));
                    // The field's aim cursor (DrawActiveCursol): 0x2e2 round what can be shot, 0x2e3 round the aimed one.
                    effects.Add(0x2e2);
                    effects.Add(0x2e3);
                    // The bursts of the objects the player breaks (the size table's word at 0x24: the crates' kinds, which
                    // GetPartsSize gives them, and the trap set-up's records from kind 127 on) and the puff of a trap the
                    // script finishes with (0x259); an enemy's hits: the screen's word of a burn, a stun or a seal (0x2e5,
                    // 0x2e4, 0x2e6) and the hit on the enemy itself (0x2e0, 0x2df, 0x2e1).
                    for (uint kind = 0; kind < 256; kind++)
                    {
                        byte[] record = executable.Data(0x36e000 + kind * 0x30, 0x30);
                        if (record[0] is not (1 or 2)) break;
                        if (BitConverter.ToInt32(record, 0x24) > 0) effects.Add(BitConverter.ToInt32(record, 0x24));
                    }
                    foreach (int effect in new[] { 0x259, 0x2df, 0x2e0, 0x2e1, 0x2e4, 0x2e5, 0x2e6 }) effects.Add(effect);
                    // The screen's WARNING while an enemy hunts the player (the enemy's state setter, 0x2d3828).
                    effects.Add(0x2d7);
                    Directory.CreateDirectory(Path.Combine(stage, "battle"));
                    File.WriteAllBytes(Path.Combine(stage, "battle", "batdat.bin"), table);
                    files["battle/units"] = "battle/batdat.bin";
                    // The weapons' names (dataWepNameGet), which an A.G.W.S.'s command rows show (1704 s: SWD21AG, SMG99AG).
                    File.WriteAllLines(Path.Combine(stage, "battle", "weapon_names.txt"), WeaponNames(battleOverlay, table));
                    files["battle/weapon_names"] = "battle/weapon_names.txt";
                }

                // The battle's motions (yamamoto/mot/NAME.bin): a file of parts, its count, its length and each part's
                // offset; the motion pack is the part that opens with 'FPK', which holds the motions the battle plays
                // on the unit whose model is NAME. Its last part, when it is not the pack, is the motions' timing table
                // (dataMtdRead), kept beside the pack.
                Directory.CreateDirectory(Path.Combine(stage, "battle", "motion"));
                foreach (string member in data.Paths.Where(p => p.StartsWith("yamamoto/mot/", StringComparison.Ordinal) && p.EndsWith(".bin", StringComparison.Ordinal)).ToList())
                {
                    byte[] parts = data.Read(member);
                    if (parts.Length < 8) continue;
                    int count = BitConverter.ToInt32(parts, 0);
                    if (count >= 2 && 8 + 4 * count <= parts.Length)
                    {
                        int last = BitConverter.ToInt32(parts, 4 + 4 * count), end = BitConverter.ToInt32(parts, 4);
                        if (last >= 0 && end <= parts.Length && end - last >= 2 && parts[last] != 'F')
                        {
                            string name = Path.GetFileNameWithoutExtension(member);
                            File.WriteAllBytes(Path.Combine(stage, "battle", "motion", name + ".mtd"), parts[last..end]);
                            files[$"battle/motion/{name}.timing"] = $"battle/motion/{name}.mtd";
                        }
                    }
                    for (int part = 0; part < count && 12 + 4 * part <= parts.Length; part++)
                    {
                        int start = BitConverter.ToInt32(parts, 8 + 4 * part);
                        int end = part + 1 < count ? BitConverter.ToInt32(parts, 12 + 4 * part) : BitConverter.ToInt32(parts, 4);
                        if (start < 0 || end > parts.Length || end - start < 16 || parts[start] != 'F' || parts[start + 1] != 'P' || parts[start + 2] != 'K') continue;
                        string name = Path.GetFileNameWithoutExtension(member);
                        File.WriteAllBytes(Path.Combine(stage, "battle", "motion", name + ".fpk"), parts[start..end]);
                        files[$"battle/motion/{name}"] = $"battle/motion/{name}.fpk";
                        break;
                    }
                }

                progress("Converting the game's effects…");
                ConvertEffects(_host, data, normals, effects, stage, files);

                source = new JsonObject { ["boot"] = RetailDisc.Catalog.BootLine, ["files"] = new JsonArray() };
                foreach (string verified in disc.VerifiedFiles) source["files"]!.AsArray().Add(verified);
            }

            var assets = new JsonObject();
            foreach (var (name, file) in files)
                assets[name] = new JsonObject
                {
                    ["file"] = file,
                    ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(stage, file)))),
                };
            var manifest = new JsonObject
            {
                ["schema"] = Schema,
                ["content_dir"] = "content/" + generation,
                ["disc_path"] = Path.GetFullPath(discPath),
                ["source"] = source,
                ["assets"] = assets,
            };
            string published = Path.Combine(content, generation);
            Directory.Move(stage, published);
            string pending = Path.Combine(Root, $"manifest-{generation}.tmp");
            File.WriteAllText(pending, manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.Move(pending, ManifestPath, true);
            progress("Installation complete.");
            return manifest;
        }
        catch
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, true);
            throw;
        }
    }

    /// <summary>
    /// The name the installation holds a model of the disc under: the path of its file without the extension, so that
    /// two models of the same name in different directories do not share it.
    /// </summary>
    /// <param name="model">The model's file on the disc ("char/pc/kosmos1.lex").</param>
    public static string Asset(string model) => model[..model.LastIndexOf('.')];

    /// <summary>
    /// The model of the disc an actor id names: the retail's table of the models lists the files the id may name, and
    /// the disc tells which of them it holds.
    /// </summary>
    /// <param name="data">The archive the models are in.</param>
    /// <param name="names">The retail's table of the models.</param>
    /// <param name="id">The id a place names the actor by.</param>
    private static string ActorModel(RetailArchive data, RetailNames names, string id)
    {
        foreach (string model in names.Models(id))
            if (data.Contains(model)) return model;
        return "";
    }

    /// <summary>
    /// The model of the disc a model id names: the retail's table of the models lists the files the id may name, and
    /// the disc tells which of them it holds.
    /// </summary>
    /// <param name="data">The archive the models are in.</param>
    /// <param name="names">The retail's table of the models.</param>
    /// <param name="id">The id a script names the model by.</param>
    private static string ModelOf(RetailArchive data, RetailNames names, int id)
    {
        foreach (string model in names.Model(id))
            if (data.Contains(model)) return model;
        return "";
    }

    /// <summary>
    /// The face of a character, as the disc holds it: the face of a character is a model of its own, and the retail's
    /// table of the faces says which model it is. The file of a face is the file of its model with <c>_face</c> added
    /// to its name.
    /// </summary>
    /// <param name="data">The archive the models are in.</param>
    /// <param name="names">The retail's table of the models and of the faces.</param>
    /// <param name="id">The id of the character the face belongs to.</param>
    /// <returns>The file of the face on the disc, or an empty string when the disc holds none.</returns>
    private static string FaceModel(RetailArchive data, RetailNames names, int id)
    {
        int face = names.Face(id);
        if (face == 0) return "";
        foreach (string model in names.Model(face))
        {
            string file = model[..model.LastIndexOf('.')] + "_face" + RetailNames.ModelExtension;
            if (data.Contains(file)) return file;
        }
        return "";
    }

    /// <summary>
    /// Converts a map of the disc into the installation: its geometry in a map file of its own, and each picture it
    /// is drawn with in a file beside it.
    /// </summary>
    /// <param name="data">The archive the map's files are in.</param>
    /// <param name="normals">The retail's normal table, which a map block's per-vertex indices name.</param>
    /// <param name="map">The map's name, as the retail names it ("MC_VOK21").</param>
    /// <param name="stage">The directory the installation is written into.</param>
    /// <param name="files">The assets the installation holds, which the map's own files are added to.</param>
    /// <param name="parts">The parts of the map that scripts hide or show by number, which are kept apart.</param>
    public static void ConvertMap(IInstallHost host, RetailArchive data, System.Numerics.Vector3[] normals, string map, string stage, SortedDictionary<string, string> files, IReadOnlySet<int>? parts = null)
    {
        WriteMapModel(host, RetailModel.Convert(ArxArchive.Extract(data.Read($"map/{map}.lex")), normals, apartParts: parts),
            new RetailSheet(ArxArchive.Extract(data.Read($"map/{map}.xtx")), host.Graphics), map, stage, files);
        // The map's collision data: the walk floor the player walks on, as the engine's walkmesh.
        string collision = $"map/{map}.id";
        if (data.Contains(collision))
        {
            var undu = new RetailUndu(data.Read(collision));
            if (undu.Floors.Count > 0)
            {
                var floor = undu.Floors[0];
                var vertices = new JsonArray();
                foreach (var vertex in floor.Vertices) vertices.Add(new JsonArray { vertex.X, vertex.Y, vertex.Z });
                var triangles = new JsonArray();
                foreach (var triangle in floor.Triangles)
                    triangles.Add(new JsonObject
                    {
                        ["vertices"] = new JsonArray { triangle.Corners[0], triangle.Corners[1], triangle.Corners[2] },
                        ["neighbours"] = new JsonArray { triangle.Neighbours[0], triangle.Neighbours[1], triangle.Neighbours[2] },
                        ["walkable"] = triangle.Walkable,
                    });
                string walk = $"map/{map}.walk";
                File.WriteAllText(Path.Combine(stage, walk), new JsonObject { ["layers"] = new JsonArray { new JsonObject { ["vertices"] = vertices, ["triangles"] = triangles } } }.ToJsonString());
                files[$"map/{map}.walk"] = walk;
                // The groups of the floor: the group each of its triangles belongs to. The retail's engine reads the
                // group from the triangle the player stands on and asks the place's script that the player has
                // entered it, giving it the group less one.
                var floorGroups = new JsonArray();
                foreach (var triangle in floor.Triangles) floorGroups.Add(triangle.Group);
                // The ladder marks of the floor, one for each triangle (Ready_Ladder reads them where the player stands).
                var floorMarks = new JsonArray();
                foreach (var triangle in floor.Triangles) floorMarks.Add(triangle.Mark);
                string groupFile = $"map/{map}.groups";
                File.WriteAllText(Path.Combine(stage, groupFile), new JsonObject { ["groups"] = floorGroups, ["marks"] = floorMarks }.ToJsonString());
                files[$"map/{map}.groups"] = groupFile;
                // The points a script places its actors at, the entrances among them.
                var groups = new JsonArray();
                foreach (var group in undu.Groups)
                {
                    var points = new JsonArray();
                    foreach (var point in group) points.Add(new JsonArray { point.X, point.Y, point.Z, point.Yaw });
                    groups.Add(points);
                }
                string locators = $"map/{map}.locators";
                File.WriteAllText(Path.Combine(stage, locators), new JsonObject { ["groups"] = groups }.ToJsonString());
                files[$"map/{map}.locators"] = locators;
                // The cameras of the place: the zones that say which camera watches each part of the map, and the
                // ground each of them watches.
                var cameras = new JsonObject();
                if (undu.Zones is { } zones)
                {
                    var zoneVertices = new JsonArray();
                    foreach (var vertex in zones.Vertices) zoneVertices.Add(new JsonArray { vertex.X, vertex.Y, vertex.Z });
                    var zoneTriangles = new JsonArray();
                    foreach (var triangle in zones.Triangles)
                        zoneTriangles.Add(new JsonObject
                        {
                            ["vertices"] = new JsonArray { triangle.Corners[0], triangle.Corners[1], triangle.Corners[2] },
                            ["neighbours"] = new JsonArray { triangle.Neighbours[0], triangle.Neighbours[1], triangle.Neighbours[2] },
                            ["camera"] = triangle.Camera,
                        });
                    cameras["zones"] = new JsonObject { ["vertices"] = zoneVertices, ["triangles"] = zoneTriangles };
                }
                var areas = new JsonArray();
                foreach (var area in undu.Areas)
                {
                    var areaVertices = new JsonArray();
                    foreach (var vertex in area.Mesh.Vertices) areaVertices.Add(new JsonArray { vertex.X, vertex.Y, vertex.Z });
                    var areaTriangles = new JsonArray();
                    foreach (var triangle in area.Mesh.Triangles)
                        areaTriangles.Add(new JsonObject
                        {
                            ["vertices"] = new JsonArray { triangle.Corners[0], triangle.Corners[1], triangle.Corners[2] },
                            ["neighbours"] = new JsonArray { triangle.Neighbours[0], triangle.Neighbours[1], triangle.Neighbours[2] },
                        });
                    areas.Add(new JsonObject { ["camera"] = area.Camera, ["vertices"] = areaVertices, ["triangles"] = areaTriangles });
                }
                cameras["areas"] = areas;
                string cameraFile = $"map/{map}.cameras";
                File.WriteAllText(Path.Combine(stage, cameraFile), cameras.ToJsonString());
                files[$"map/{map}.cameras"] = cameraFile;
                // The light zones: the light each part of the map lights the characters standing on it with.
                if (undu.Lights is { } lights)
                {
                    var lightVertices = new JsonArray();
                    foreach (var vertex in lights.Vertices) lightVertices.Add(new JsonArray { vertex.X, vertex.Y, vertex.Z });
                    var lightTriangles = new JsonArray();
                    foreach (var triangle in lights.Triangles)
                        lightTriangles.Add(new JsonObject
                        {
                            ["vertices"] = new JsonArray { triangle.Corners[0], triangle.Corners[1], triangle.Corners[2] },
                            ["light"] = triangle.Light,
                        });
                    string lightFile = $"map/{map}.lights";
                    File.WriteAllText(Path.Combine(stage, lightFile), new JsonObject { ["vertices"] = lightVertices, ["triangles"] = lightTriangles }.ToJsonString());
                    files[$"map/{map}.lights"] = lightFile;
                }
            }
        }
    }

    /// <summary>
    /// Writes a map's geometry into the installation as a map file of its own, and each picture it is drawn with in a
    /// file beside it.
    /// </summary>
    private static void WriteMapModel(IInstallHost host, RetailModel.Model model, RetailSheet sheet, string map, string stage, SortedDictionary<string, string> files)
    {
        string directory = Path.Combine(stage, "map", map);
        Directory.CreateDirectory(directory);
        string file = $"map/{map}.map";
        files[$"map/{map}"] = file;
        // A map that needs more surfaces than a mesh holds is drawn in fewer: two of its pictures are packed side by
        // side into one picture, and the surfaces that draw them are drawn as one.
        var packed = new Dictionary<string, Wol.Engine.Imaging.RasterImage>(StringComparer.Ordinal);
        var surfaces = model.Surfaces.Count > RetailModel.MaxMeshSurfaces ? RetailModel.Packed(model.Surfaces, sheet, packed) : model.Surfaces;
        // Every picture the map is drawn with is installed beside it, one file each. A picture that does not read is
        // left out and the surface that draws it is drawn plain.
        var drawn = new HashSet<string>(StringComparer.Ordinal);
        var plain = new HashSet<string>(StringComparer.Ordinal);
        int index = 0;
        foreach (var surface in surfaces)
        {
            if (surface.TextureName.Length == 0 || !drawn.Add(surface.TextureName)) continue;
            string picture = $"map/{map}/{index++}.png";
            try
            {
                if (!packed.TryGetValue(surface.TextureName, out var image)) image = sheet.Picture(surface.Texture);
                host.SavePng(image, Path.Combine(stage, picture));
            }
            catch { plain.Add(surface.TextureName); continue; }
            files[$"map/{map}/{surface.TextureName}"] = picture;
        }
        foreach (var surface in surfaces)
            if (plain.Contains(surface.TextureName)) surface.TextureName = "";
        using (var output = File.Create(Path.Combine(stage, file))) new RetailAsset(map, surfaces).Write(output);
        // Where the parts kept apart stand, a line each: the part, its place and its turn about y in degrees. The retail
        // stands a unit of the map's own (an object numbered below 0x1000) where its part is (GetPartsPos).
        if (model.PartPlaces.Count > 0)
        {
            string parts = $"map/{map}/parts.txt";
            File.WriteAllLines(Path.Combine(stage, parts), model.PartPlaces.Select(place => FormattableString.Invariant(
                $"{place.Key}\t{place.Value.Position.X} {place.Value.Position.Y} {place.Value.Position.Z}\t{place.Value.Yaw * 180f / MathF.PI}")));
            files[$"map/{map}/parts"] = parts;
        }
    }

    /// <summary>
    /// Converts a character of the disc into the installation: its geometry in a model file of its own, each picture it
    /// is drawn with in a file beside it, and the skeleton its motions move.
    /// </summary>
    /// <param name="data">The archive the character's files are in.</param>
    /// <param name="normals">The retail's normal table, which a block's per-vertex indices name.</param>
    /// <param name="model">The character's model on the disc, with its extension ("char/pc/kosmos1.lex").</param>
    /// <param name="asset">The name the installation holds the character under.</param>
    /// <param name="stage">The directory the installation is written into.</param>
    /// <param name="files">The assets the installation holds, which the character's own files are added to.</param>
    public static void ConvertActor(IInstallHost host, RetailArchive data, System.Numerics.Vector3[] normals, string model, string asset, string stage, SortedDictionary<string, string> files, string? fallbackSheet = null)
    {
        Directory.CreateDirectory(Path.Combine(stage, "actor", asset));
        // The character's skeleton: the joints its motions move and its vertices follow. A character with no skeleton
        // on the disc is drawn as it lies.
        string skeleton = model[..model.LastIndexOf('.')] + ".jnt";
        if (data.Contains(skeleton))
        {
            string joints = $"actor/{asset}.jnt";
            File.WriteAllBytes(Path.Combine(stage, joints), data.Read(skeleton));
            files[$"actor/{asset}/skeleton"] = joints;
        }
        // Face models share their character's texture sheet rather than carrying a separate _face.xtx; a few other
        // models carry no sheet of their own and are drawn plain.
        string sheet = model[..model.LastIndexOf('.')] + ".xtx";
        if (!data.Contains(sheet) && fallbackSheet is { Length: > 0 } && data.Contains(fallbackSheet))
            sheet = fallbackSheet;
        if (!data.Contains(sheet) && model.EndsWith("_face.lex", StringComparison.Ordinal))
        {
            string stripped = model[..^"_face.lex".Length] + ".xtx";
            if (data.Contains(stripped)) sheet = stripped;
        }
        ConvertActor(host, ArxArchive.Extract(data.Read(model)), data.Contains(sheet) ? ArxArchive.Extract(data.Read(sheet)) : null, normals, asset, stage, files);
    }

    /// <summary>
    /// Converts a model (its .lex, as an archive of the disc unpacks it) and its texture sheet (its .xtx, or null for a
    /// model drawn plain) into the installation's actor <paramref name="asset"/>: its surfaces, and a picture for each
    /// texture window they are drawn with.
    /// </summary>
    public static void ConvertActor(IInstallHost host, byte[] lex, byte[]? sheet, System.Numerics.Vector3[] normals, string asset, string stage, SortedDictionary<string, string> files)
    {
        var converted = RetailModel.Convert(lex, normals, apart: true);
        Directory.CreateDirectory(Path.Combine(stage, "actor", asset));
        string file = $"actor/{asset}.model";
        files[$"actor/{asset}"] = file;
        if (sheet == null)
        {
            foreach (var surface in converted.Surfaces) surface.TextureName = "";
            using (var output = File.Create(Path.Combine(stage, file))) new RetailAsset(asset, converted.Surfaces, converted.Samples) { Bounds = converted.Bounds }.Write(output);
            return;
        }
        var pictures = new RetailSheet(sheet, host.Graphics);
        // A character whose groups need more surfaces than a mesh holds is drawn in fewer: a group is drawn in one
        // surface, and the windows it is drawn with are packed side by side into one picture. Every group of it can
        // still be shown or hidden on its own.
        var packed = new Dictionary<string, Wol.Engine.Imaging.RasterImage>(StringComparer.Ordinal);
        var surfaces = converted.Surfaces.Count > RetailModel.MaxMeshSurfaces ? RetailModel.Packed(converted.Surfaces, pictures, packed) : converted.Surfaces;
        // A surface with a reflection is drawn from a picture holding its own window and, beside it, the window it
        // reflects, as the retail's sheet holds both: its coordinates move into its own window's place, and the
        // reflection's place goes with it.
        foreach (var surface in surfaces)
        {
            if (surface.Reflection == null || surface.TextureName.Length == 0) continue;
            string name = surface.TextureName + "+reflection";
            Wol.Engine.Imaging.RasterImage both;
            RetailSheet.WindowPlace[] places;
            try { both = pictures.Packed(new[] { surface.Texture, surface.Reflection }, out places); }
            catch (Exception error) when (error is InvalidDataException or NotSupportedException) { continue; }
            float width = both.Width, height = both.Height;
            for (int vertex = 0; vertex < surface.Uv.Count; vertex++)
            {
                var coordinate = surface.Uv[vertex];
                surface.Uv[vertex] = new System.Numerics.Vector2((places[0].X + coordinate.X * places[0].Width) / width, (places[0].Y + coordinate.Y * places[0].Height) / height);
            }
            surface.ReflectionWindow = new System.Numerics.Vector4(places[1].X / width, places[1].Width / width, places[1].Y / height, places[1].Height / height);
            surface.TextureName = name;
            packed[name] = both;
        }
        var drawn = new HashSet<string>(StringComparer.Ordinal);
        var plain = new HashSet<string>(StringComparer.Ordinal);
        int index = 0;
        foreach (var surface in surfaces)
        {
            if (surface.TextureName.Length == 0 || !drawn.Add(surface.TextureName)) continue;
            string picture = $"actor/{asset}/{index++}.png";
            try
            {
                if (!packed.TryGetValue(surface.TextureName, out var image)) image = pictures.Picture(surface.Texture);
                host.SavePng(image, Path.Combine(stage, picture));
            }
            catch { plain.Add(surface.TextureName); continue; }
            files[$"actor/{asset}/{surface.TextureName}"] = picture;
        }
        foreach (var surface in surfaces)
            if (plain.Contains(surface.TextureName)) surface.TextureName = "";
        using (var output = File.Create(Path.Combine(stage, file))) new RetailAsset(asset, surfaces, converted.Samples) { Bounds = converted.Bounds }.Write(output);
    }

    /// <summary>
    /// Converts the effects the game's scripts name into the installation: the lines of each effect and the tracks
    /// that drive them in a file of its own, and each picture its particles wear in a file beside it. The retail's own
    /// table names every effect by the number a script names it with.
    /// </summary>
    /// <param name="data">The archive the effects are in.</param>
    /// <param name="numbers">The numbers of the effects the scripts name.</param>
    /// <param name="stage">The directory the installation is written into.</param>
    /// <param name="files">The assets the installation holds, which the effects' own files are added to.</param>
    public static void ConvertEffects(IInstallHost host, RetailArchive data, System.Numerics.Vector3[] normals, IEnumerable<int> numbers, string stage, SortedDictionary<string, string> files)
    {
        byte[] table = data.Read("simajiri/seffect.esp");
        var names = new JsonObject();
        // The banks of pictures the battle loads (sresDataMapping): the first list is the common bank, the second the
        // default bank, and a character's own effects wear the bank they are packed in, which the battle loads into
        // the list of the member who uses them. The bank of every packed effect is found by the scripts it holds.
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string bank in data.Paths.Where(path => path.StartsWith("simajiri/esp/", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            byte[] packed = data.Read(bank);
            for (int at = 0; at + 0x40 <= packed.Length;)
            {
                int size = BitConverter.ToInt32(packed, at), kind = BitConverter.ToInt16(packed, at + 8);
                if (kind == 10) owners.TryAdd(System.Text.Encoding.Latin1.GetString(packed, at + 20, 44).Split('\0')[0], bank);
                if (kind is 1 or 2) at += 0x40;
                else if (kind == 0 || size == 0) break;
                else at += size;
            }
        }
        byte[] defaults = data.Read("simajiri/esp/default.esp");
        // The field's own bank (sresLoadCfMemory: esp/cf_def.esp, list 15), which the save point's glow wears.
        byte[] fieldBank = data.Read("simajiri/esp/cf_def.esp");
        foreach (int number in numbers)
        {
            if (number < 0 || (number + 1) * 16 > table.Length) continue;
            string name = System.Text.Encoding.Latin1.GetString(table, number * 16, 16).TrimEnd('\0');
            if (name.Length == 0) continue;
            names[number.ToString(System.Globalization.CultureInfo.InvariantCulture)] = name;
            // The file of the effect: the disc holds it beside the other effects, under the name of the table. A run
            // of effects can share the first one's file, each the record of its place in the run (srsGetEffect2Idx):
            // 2600 to 2611 (def001), 2612 to 2620 (exef001), 2626 to 2629, 2630 to 2636 and 2651 to 2660.
            int variant = 0;
            foreach (var (first, count) in new[] { (0xa28, 12), (0xa34, 9), (0xa42, 4), (0xa46, 7), (0xa5b, 10) })
                if (number >= first && number < first + count) variant = number - first;
            string source = variant == 0 ? name : System.Text.Encoding.Latin1.GetString(table, (number - variant) * 16, 16).TrimEnd('\0');
            string member = $"simajiri/esd/{source}.esd";
            if (!data.Contains(member)) continue;
            var banks = new Dictionary<int, byte[]> { [RetailEffect.CommonList] = defaults, [RetailEffect.FieldList] = fieldBank };
            if (owners.TryGetValue(source + ".esd", out var owner)) banks[RetailEffect.OwnList] = data.Read(owner);
            var effect = RetailEffect.Read(data.Read(member), name, banks, variant);
            // The models its particles are drawn as, each an actor of the installation (a bank's once for all its effects).
            foreach (var model in effect.Models)
                if (!files.ContainsKey($"actor/{model.Asset}"))
                    ConvertActor(host, model.Lex, model.Sheet, normals, model.Asset, stage, files);
            Directory.CreateDirectory(Path.Combine(stage, "effect", name));
            foreach (var picture in effect.Pictures)
            {
                string key = effect.PictureFile(picture);
                string file = key + ".png";
                host.SavePng(new Wol.Engine.Imaging.RasterImage(picture.Width, picture.Height, Wol.Engine.Imaging.RasterFormat.Rgba8, picture.Pixels), Path.Combine(stage, file));
                files[key] = file;
            }
            string document = $"effect/{name}.json";
            File.WriteAllText(Path.Combine(stage, document), effect.Document().ToJsonString());
            files[$"effect/{name}"] = document;
        }
        File.WriteAllText(Path.Combine(stage, "effect_names.json"), new JsonObject { ["schema"] = 1, ["effects"] = names }.ToJsonString());
        files["effect_names"] = "effect_names.json";
    }

    /// <summary>A PCM WAV of a movie's decoded sound.</summary>
    private static byte[] Wav(IPS2MovieAudio audio)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + audio.Pcm.Length);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)audio.Channels);
        writer.Write(audio.SampleRate);
        writer.Write(audio.SampleRate * audio.Channels * 2);
        writer.Write((short)(audio.Channels * 2));
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(audio.Pcm.Length);
        writer.Write(audio.Pcm);
        writer.Flush();
        return stream.ToArray();
    }

    /// <summary>Extracts CAM camera motion packs from a script's FL00 resource volume (<c>mtnpack/SCExxxxx.arc</c>).</summary>
    private static void ExtractStageCameras(byte[] volume, string script, string stage, SortedDictionary<string, string> files)
    {
        // FL00 header: magic (4), version (2), groupCount (2), totalSize (4), group(nameOff:4, nameLen:2, entryCount:2)
        if (volume.Length < 0x14 || volume[0] != 'F' || volume[1] != 'L' || volume[2] != '0' || volume[3] != '0')
            return;
        int entryCount = volume[0x12] | (volume[0x13] << 8);
        if (entryCount <= 0 || 0x14 + entryCount * 16 > volume.Length) return;
        string? dir = null;
        for (int i = 0; i < entryCount; i++)
        {
            int at = 0x14 + i * 16;
            int nameOff = BitConverter.ToInt32(volume, at);
            int nameLen = BitConverter.ToUInt16(volume, at + 4);
            int dataOff = BitConverter.ToInt32(volume, at + 8);
            int dataLen = BitConverter.ToInt32(volume, at + 12);
            if (nameOff < 0 || nameLen <= 0 || nameOff + nameLen > volume.Length) continue;
            if (dataOff < 0 || dataLen < 0x10 || dataOff + dataLen > volume.Length) continue;
            if (BitConverter.ToUInt32(volume, dataOff) != RetailMotion.CameraMagic) continue;
            string name = System.Text.Encoding.ASCII.GetString(volume, nameOff, nameLen).TrimEnd('\0');
            if (name.Length == 0 || name.IndexOfAny(['/', '\\']) >= 0) continue;
            dir ??= Path.Combine(stage, "camera", script);
            Directory.CreateDirectory(dir);
            string relative = $"camera/{script}/{name}";
            File.WriteAllBytes(Path.Combine(stage, relative), volume.AsSpan(dataOff, dataLen).ToArray());
            files[relative] = relative;
        }
    }

    /// <summary>Deletes content generations that the current manifest no longer references.</summary>
    public void RemoveStaleGenerations(string activeContentDir)
    {
        string content = Path.Combine(Root, "content");
        if (!Directory.Exists(content)) return;
        string active = Path.GetFullPath(Path.Combine(Root, activeContentDir));
        foreach (string directory in Directory.GetDirectories(content))
            if (Path.GetFullPath(directory) != active) Directory.Delete(directory, true);
    }
    /// <summary>The field radar's sheet: one 128-wide rectangle of 8-bit texels and their palettes.</summary>
    public const string RadarSheet = "yajima/cf_rader00.xtx";

    /// <summary>
    /// The radar's pictures from its sheet, read as GameRadarDraw (0x252fc8) reads them: the sheet's texels are 8-bit
    /// (a 1024-wide buffer), coloured by the palette at the sheet's byte 0x33800 (CT32 block 24 of page 25, the
    /// 16-by-16 block at 96, 112 of the uploaded rectangle) for the panel and the next one, at 0x33c00, for the bars. The panel is texels 0..128 by 0..128; the bar on the
    /// panel's left is texels 128..136 and the one on its right 136..144, each 144 lines tall.
    /// </summary>
    public static IEnumerable<(string Name, RasterImage Picture)> RadarPictures(RetailSheet sheet, IPs2GraphicsLayout layout)
    {
        // The panel's palette (TEX0's CBP 0x3b38) and the bars' (0x3b3c), the next one in the sheet.
        const int Side = 144, PanelClut = 0x33800, BarClut = 0x33c00;
        var panel = sheet.DecodePsmt8(layout, 0, 16, Side, Side, PanelClut) ?? throw new InvalidDataException("The radar's sheet does not match the retail disc.");
        var bars = sheet.DecodePsmt8(layout, 0, 16, Side, Side, BarClut) ?? throw new InvalidDataException("The radar's sheet does not match the retail disc.");
        RasterImage Cut(RasterImage all, int x, int y, int width, int height)
        {
            var pixels = new byte[width * height * 4];
            for (int row = 0; row < height; row++)
                Buffer.BlockCopy(all.Pixels, ((y + row) * Side + x) * 4, pixels, row * width * 4, width * 4);
            return new RasterImage(width, height, RasterFormat.Rgba8, pixels);
        }
        yield return ("radar_panel", Cut(panel, 0, 0, 128, 128));
        yield return ("radar_bar_left", Cut(bars, 128, 0, 8, Side));
        yield return ("radar_bar_right", Cut(bars, 136, 0, 8, Side));
    }

    /// <summary>The menus' sheet: windows, lettering, digits, buttons and the party's portraits.</summary>
    public const string MenuSheet = "endou/menu01.xtx";

    /// <summary>The menus' second sheet, of window parts.</summary>
    public const string MenuPartsSheet = "endou/menu02.xtx";

    /// <summary>The U.M.N.'s sheet, which <c>FontTexChange</c> uploads where the menus' sheet lies while the U.M.N. is open.</summary>
    public const string UmnSheet = "endou/umn/umn00.xtx";

    /// <summary>The U.M.N.'s mail headers, a record a mail.</summary>
    public const string UmnMailHeaderList = "umn/header.lst";

    /// <summary>The U.M.N.'s backdrop, a cube the screen stands inside, and its sheet (UmnFirstLoad).</summary>
    public const string UmnCubeModel = "endou/umn/cube.lex", UmnCubeSheet = "endou/umn/cube.xtx";

    /// <summary>How many pictures sprite table 0x14 (0x36cb50) cuts from the U.M.N.'s sheet, and the size of the tile a mail's page is filled with.</summary>
    public const int UmnSprites = 20, UmnMailTileSize = 48;

    /// <summary>A mail's file: <c>umn\NNNN.uml</c> by its number.</summary>
    public static string UmnMailFile(int id) => $"umn/{id:D4}.uml";

    /// <summary>
    /// The U.M.N.'s pictures, as sprite table 0x14 (0x36cb50) cuts them: the sheet's 8-bit texels 1024 by 256 in a buffer 16
    /// wide (the menus' block) in the light palette (CBP 0xfde00, the sheet's byte 0x37800). Each entry is four halfwords,
    /// x, y, width and height: the four cards (Mail, Database, EVS, Plugin), the header's icons, the mail's states, the
    /// title bar and the shoulder buttons' shields.
    /// </summary>
    public static IEnumerable<(string Name, RasterImage Picture)> UmnPictures(RetailSheet sheet, IPs2GraphicsLayout layout, RetailExecutable executable)
    {
        const int Width = 1024, Height = 256;
        var all = sheet.DecodePsmt8(layout, 0, 16, Width, Height, 0x37800) ?? throw new InvalidDataException("The U.M.N.'s sheet does not match the retail disc.");
        // The shoulder buttons' shields (entries 16 to 19) show gold on the U.M.N. (longplay 3436 s): the grey palette's
        // colours (CBP 0xfdb00, the sheet's byte 0x36c00), not the light one the table names.
        var grey = sheet.DecodePsmt8(layout, 0, 16, Width, Height, 0x36c00) ?? throw new InvalidDataException("The U.M.N.'s sheet does not match the retail disc.");
        byte[] table = executable.Data(0x36cb50, UmnSprites * 8);
        for (int entry = 0; entry < UmnSprites; entry++)
        {
            int x = BitConverter.ToInt16(table, entry * 8), y = BitConverter.ToInt16(table, entry * 8 + 2);
            int width = BitConverter.ToInt16(table, entry * 8 + 4), height = BitConverter.ToInt16(table, entry * 8 + 6);
            if (x < 0 || y < 0 || width <= 0 || height <= 0 || x + width > Width || y + height > Height)
                throw new InvalidDataException("The U.M.N.'s sprite table does not match the retail executable.");
            var pixels = new byte[width * height * 4];
            for (int row = 0; row < height; row++)
                Buffer.BlockCopy((entry >= 16 ? grey : all).Pixels, ((y + row) * Width + x) * 4, pixels, row * width * 4, width * 4);
            yield return ($"umn_sprite_{entry}", new RasterImage(width, height, RasterFormat.Rgba8, pixels));
        }
    }

    /// <summary>
    /// The mails <c>umn\header.lst</c> lists: each record is its size, then the mail's number, its <c>UML</c> header and, from
    /// 0x64, "Subject: " (behind the printer's draw-style code 0x0d 2) and "Sender: ", each ending in a zero.
    /// </summary>
    /// <summary>How many talks the U.M.N. holds (umn\\eventNN.txt), the file of one, and what stands for a new line in an installed page.</summary>
    public const int UmnTalks = 19;
    public const char UmnTalkNewline = '\u001e';
    public static string UmnTalkFile(int talk) => $"umn/event{talk:D2}.txt";

    /// <summary>
    /// A talk's pages: the file holds <c>&lt;speech&gt;</c> blocks, each naming its speaker after <c>&lt;char&gt;</c>
    /// (UKUN or SHION) and its message between <c>&lt;msg&gt;</c> and <c>&lt;/msg&gt;</c>, written with C's octal escapes
    /// for the printer's codes. A message's pages end at 0x1f, the button wait. Colours (0x0c and three bytes, 0x80 the
    /// letters' own) become the layout's colour tags; the other codes and their operands (0x0d, 0x19 and 0x1e take one,
    /// 0x15 its count) are dropped.
    /// </summary>
    public static IEnumerable<(string Speaker, string Text)> UmnTalkPages(byte[] file)
    {
        string text = System.Text.Encoding.Latin1.GetString(file);
        for (int at = text.IndexOf("<speech>", StringComparison.Ordinal); at >= 0; at = text.IndexOf("<speech>", at + 1, StringComparison.Ordinal))
        {
            int end = text.IndexOf("</speech>", at, StringComparison.Ordinal);
            if (end < 0) yield break;
            string block = text[at..end];
            int named = block.IndexOf("<char>", StringComparison.Ordinal), from = block.IndexOf("<msg>", StringComparison.Ordinal), to = block.IndexOf("</msg>", StringComparison.Ordinal);
            if (named < 0 || from < 0 || to < from) continue;
            string speaker = block[(named + 6)..].Split('\n')[0].Trim();
            var bytes = new List<byte>();
            string message = block[(from + 5)..to];
            for (int i = 0; i < message.Length; i++)
            {
                if (message[i] == '\\' && i + 1 < message.Length && message[i + 1] is >= '0' and <= '7')
                {
                    int value = 0, digits = 0;
                    while (digits < 3 && i + 1 < message.Length && message[i + 1] is >= '0' and <= '7') { value = value * 8 + (message[++i] - '0'); digits++; }
                    bytes.Add((byte)value);
                }
                else if (message[i] != '\r') bytes.Add((byte)message[i]);
            }
            var page = new System.Text.StringBuilder();
            for (int i = 0; i < bytes.Count; i++)
            {
                byte c = bytes[i];
                if (c == 0x1f)
                {
                    if (page.ToString().Trim('\n') is { Length: > 0 } written) yield return (speaker, written);
                    page.Clear();
                }
                else if (c == 0x0c && i + 3 < bytes.Count) { page.Append($"/[color 0x{bytes[i + 1]:x2}{bytes[i + 2]:x2}{bytes[i + 3]:x2}]"); i += 3; }
                else if (c == 0x0b) page.Append("/[color 0x808080]");
                else if (c is 0x0d or 0x19 or 0x1e) i++;
                else if (c == 0x15 && i + 1 < bytes.Count) i += 1 + bytes[i + 1];
                else if (c == '\n' || c >= 0x20) page.Append((char)c);
            }
            if (page.ToString().Trim('\n') is { Length: > 0 } last) yield return (speaker, last);
        }
    }

    public static IEnumerable<(int Id, string Subject, string Sender)> UmnMailHeaders(byte[] list)
    {
        for (int at = 0; at + 4 <= list.Length;)
        {
            int size = BitConverter.ToInt32(list, at);
            if (size <= 0x64 || at + 4 + size > list.Length) break;
            int id = BitConverter.ToInt32(list, at + 4);
            string[] lines = System.Text.Encoding.Latin1.GetString(list, at + 4 + 0x64, size - 0x64).Split('\0');
            static string After(string line, string label) => line.StartsWith(label, StringComparison.Ordinal) ? line[label.Length..].TrimStart('\r', '\x02') : line;
            if (lines.Length >= 2) yield return (id, After(lines[0], "Subject: "), After(lines[1], "Sender: "));
            at += 4 + size;
        }
    }

    /// <summary>
    /// A mail's text, its picture and the colour its picture is drawn in: a <c>UML</c> file holds a 0x60-byte header (the
    /// colour at 4 as red, green and blue, 0x80 the texel as it is, which tyaUmlDispType3Sub0 draws the tile with; the
    /// text's length at 0x20), the text in the printer's codes, and after it the block 0x15 2 4 0 and the 48-by-48 JPEG tile its page is filled with
    /// (the dark green dot grid). The text is null when the file is not a mail.
    /// </summary>
    public static (byte[] Text, byte[] Tile, int Colour)? UmnMailParts(byte[] file)
    {
        if (file.Length < 0x60 || file[0] != 'U' || file[1] != 'M' || file[2] != 'L') return null;
        int length = BitConverter.ToInt32(file, 0x20);
        if (length <= 0 || 0x60 + length > file.Length) return null;
        // The length runs past the text into the tile: the text ends at the block 0x15 2 4 0 that the tile's JPEG follows,
        // padded to 16 bytes.
        for (int at = 0x60; at + 4 <= 0x60 + length; at++)
        {
            if (file[at] != 0x15 || file[at + 1] != 2 || file[at + 2] != 4 || file[at + 3] != 0) continue;
            for (int jpeg = at + 4; jpeg + 1 < file.Length && jpeg < at + 32; jpeg++)
                if (file[jpeg] == 0xff && file[jpeg + 1] == 0xd8)
                    return (file[0x60..at], file[jpeg..], file[4] << 16 | file[5] << 8 | file[6]);
        }
        return null;
    }

    /// <summary>
    /// The pictures of the battle's result screen (tskSeisanStatus), cut from the menus' sheet as the menus draw it. The
    /// sheet is one rectangle that endPrintWinTexLoad uploads at block 0x3c00, read as 8-bit texels 1024 by 256 in a
    /// buffer 16 wide (endPrintInfoSet's TEX0 0x2000000629343c00). Each sprite table at 0x36cd18 names its palette with
    /// the word beside it, the block shifted up six: 0xfde00 (byte 0x37800 of the sheet) is the light one and 0xfdb00
    /// (0x36c00) the grey one the lettering is drawn in. The window's striped fill is 128 by 128 at 0, 0; the letters,
    /// capitals 16 tall at y 0 and small capitals 11 tall at y 16, run from texel 253; the signs + − ( ) are 11 by 16
    /// from 88, 211, the large digits 11 by 16 from 88, 227 and the small 10 by 13 from 88, 243 with the colon after
    /// them; the circle button is 22 by 24 at 0, 208. The portraits are 64 by 93 from 512 across, coloured by the
    /// palette at byte 0x38c00.
    /// </summary>
    public static IEnumerable<(string Name, RasterImage Picture)> ResultPictures(RetailSheet sheet, IPs2GraphicsLayout layout)
    {
        const int Width = 1024, Height = 256;
        RasterImage Decode(int clut) => sheet.DecodePsmt8(layout, 0, 16, Width, Height, clut) ?? throw new InvalidDataException("The menus' sheet does not match the retail disc.");
        var light = Decode(0x37800);
        var grey = Decode(0x36c00);
        var faces = Decode(0x38c00);
        var icons = Decode(0x3bc00);
        RasterImage Cut(RasterImage all, int x, int y, int width, int height)
        {
            var pixels = new byte[width * height * 4];
            for (int row = 0; row < height; row++)
                Buffer.BlockCopy(all.Pixels, ((y + row) * Width + x) * 4, pixels, row * width * 4, width * 4);
            return new RasterImage(width, height, RasterFormat.Rgba8, pixels);
        }
        yield return ("result_fill_light", Cut(light, 0, 0, 128, 128));
        yield return ("result_fill_dark", Cut(grey, 0, 0, 128, 128));
        // PrintWindow's frame and fill (sprite table 0x36c840, light palette): the fill 128 square at 0, 0, the frame's
        // corners 3 square at 141, 141 / 144, 141 / 141, 144 / 144, 144, its top and bottom 128 by 3 at 0, 141 and 0, 144,
        // its sides 3 by 128 at 141, 0 and 144, 0.
        yield return ("window_frame", Cut(light, 0, 0, 147, 147));
        yield return ("result_letters", Cut(grey, 253, 0, 259, 27));
        yield return ("result_digits", Cut(grey, 88, 211, 124, 45));
        yield return ("result_circle", Cut(light, 0, 208, 22, 24));
        for (int face = 0; face < 6; face++) yield return ($"result_face_{face}", Cut(faces, 512 + 64 * face, 0, 64, 93));
        // The saves' faces, sprite table 4 (0x36ca10, palette 0xfef00: the sheet's byte 0x3bc00): ten 20 by 24, four from
        // 896, 0 then 976, 0 and 996, 0, and four from 896, 24 then 976, 24.
        var icon = new (int X, int Y)[] { (896, 0), (916, 0), (936, 0), (956, 0), (896, 24), (916, 24), (936, 24), (976, 24), (976, 0), (996, 0) };
        for (int entry = 0; entry < icon.Length; entry++) yield return ($"menu_save_face_{entry}", Cut(icons, icon[entry].X, icon[entry].Y, 20, 24));
        // The field menu's cursor, an orange point aimed right in eight frames 16 apart from 0, 192, and the mark beside
        // the leading member's HP: sprite table 3 (0x36cd30) entry 43, 32 by 24 at 209, 232 in its own palette 0xfdf00
        // (the sheet's byte 0x37c00).
        for (int frame = 0; frame < 8; frame++) yield return ($"menu_arrow_{frame}", Cut(light, 16 * frame, 192, 16, 16));
        yield return ("menu_leader", Cut(Decode(0x37c00), 209, 232, 32, 24));
        // The tabs that turn to the previous and next member, L1 aimed left and R1 aimed right, 29 by 20 (sprite table 1).
        yield return ("menu_tab_l1", Cut(light, 160, 60, 29, 20));
        yield return ("menu_tab_r1", Cut(light, 160, 20, 29, 20));
        // The controller's buttons, 22 by 24 from 0, 208: circle, square, triangle and cross.
        for (int button = 0; button < 4; button++) yield return ($"menu_button_{button}", Cut(light, 22 * button, 208, 22, 24));
        // The windows' wait marker, a gold point aimed down under a bar that bobs over it, in four frames 16 apart from 0, 176.
        for (int frame = 0; frame < 4; frame++) yield return ($"menu_marker_{frame}", Cut(light, 16 * frame, 176, 16, 16));
        // The scroll cursor aimed up (eCursolSet kind 1, sprite table 0 entry 1): a gold point over a bar, four frames
        // 16 apart from 64, 160; the one aimed down (kind 2, entry 2) is the wait marker.
        for (int frame = 0; frame < 4; frame++) yield return ($"menu_up_{frame}", Cut(light, 64 + 16 * frame, 160, 16, 16));
    }

    /// <summary>The battle overlay's status sheet.</summary>
    public const string BattleHudSheet = "yamamoto/stat/stat.xtx";

    /// <summary>How many columns and rows of 22-by-24 status icons the battle's status sheet holds (statTbl's u and v).</summary>
    public const int BattleStatusIconColumns = 6, BattleStatusIconRows = 4;

    /// <summary>The battle overlay's menu sheet (its texture file 1).</summary>
    public const string BattleMenuSheet = "yamamoto/stat/manu.xtx";

    /// <summary>The steps a battle menu row's frame grows through, and the menu's labels the installer saves.</summary>
    public const int BattleMenuFrames = 4, BattleMenuLabels = 7;

    /// <summary>
    /// The battle menu's pictures, as menuBatObjDraw draws them: the sheet's 8-bit texels in a 1024-wide buffer (slot
    /// 0xd, block 0x3800) with the palette at slot 0xe (block 0x3840: the sheet's byte 0x4000). A row's frame is 142 by
    /// 32 from the sheet's corner, a step of its growing every 32 down; its label 105 by 20 at 143 across, one every 20
    /// down: ETHER, ITEM, MOVE, A.G.W.S. up and down, GUARD and W-ACT (from 120, past the first 128 rows).
    /// </summary>
    public static IEnumerable<(string Name, RasterImage Picture)> BattleMenuPictures(RetailSheet sheet, IPs2GraphicsLayout layout)
    {
        const int Width = 1024, Height = 192;
        var all = sheet.DecodePsmt8(layout, 0, 16, Width, Height, 0x4000) ?? throw new InvalidDataException("The battle's menu sheet does not match the retail disc.");
        RasterImage Cut(int x, int y, int width, int height)
        {
            var pixels = new byte[width * height * 4];
            for (int row = 0; row < height; row++)
                Buffer.BlockCopy(all.Pixels, ((y + row) * Width + x) * 4, pixels, row * width * 4, width * 4);
            return new RasterImage(width, height, RasterFormat.Rgba8, pixels);
        }
        for (int step = 0; step < BattleMenuFrames; step++) yield return ($"battle_menu_frame_{step}", Cut(0, step * 32, 142, 32));
        for (int label = 0; label < BattleMenuLabels; label++) yield return ($"battle_menu_label_{label}", Cut(143, label * 20, 105, 20));
    }

    /// <summary>The battle overlay's target cursor sheet.</summary>
    public const string BattleCursorSheet = "yamamoto/stat/cur.xtx";

    /// <summary>The frames of the target cursor's turn.</summary>
    public const int BattleCursorFrames = 6;

    /// <summary>
    /// The target cursor's frames, as objDispCurSubEn draws them: the sheet's 8-bit texels at block 0x3800 in a
    /// 1024-wide buffer (curEnvMake's TEX0), with the palette at block 0x3820 (the sheet's byte 0x2000; the green one
    /// at 0x2800 marks a party member), six cells 37 by 51, three to a row.
    /// </summary>
    public static IEnumerable<(string Name, RasterImage Picture)> BattleCursorPictures(RetailSheet sheet, IPs2GraphicsLayout layout)
    {
        const int Width = 1024, Height = 128, CellWidth = 37, CellHeight = 51;
        var all = sheet.DecodePsmt8(layout, 0, 16, Width, Height, 0x2000) ?? throw new InvalidDataException("The battle's cursor sheet does not match the retail disc.");
        for (int frame = 0; frame < BattleCursorFrames; frame++)
        {
            var pixels = new byte[CellWidth * CellHeight * 4];
            for (int row = 0; row < CellHeight; row++)
                Buffer.BlockCopy(all.Pixels, ((frame / 3 * CellHeight + row) * Width + frame % 3 * CellWidth) * 4, pixels, row * CellWidth * 4, CellWidth * 4);
            yield return ($"battle_cursor_{frame}", new RasterImage(CellWidth, CellHeight, RasterFormat.Rgba8, pixels));
        }
        // The floor marker under the target (curPutSub): the same texels and palette, its quad's ST from 0.7795 to 1 of
        // the 128-texel page across and down (the table at 0xa3d850), texels 100 to 127.
        const int MarkerFrom = 100, MarkerSide = 128 - MarkerFrom;
        var marker = new byte[MarkerSide * MarkerSide * 4];
        for (int row = 0; row < MarkerSide; row++)
            Buffer.BlockCopy(all.Pixels, ((MarkerFrom + row) * Width + MarkerFrom) * 4, marker, row * MarkerSide * 4, MarkerSide * 4);
        yield return (BattleMarkerPicture, new RasterImage(MarkerSide, MarkerSide, RasterFormat.Rgba8, marker));
    }

    /// <summary>The floor marker's picture, as the installer saves it.</summary>
    public const string BattleMarkerPicture = "battle_marker";

    /// <summary>The number of portraits the status sheet holds, six to a row.</summary>
    public const int BattleHudFaces = 12;

    /// <summary>
    /// The pictures of the battle's status panels, cut from the status sheet as the battle overlay (OV01) draws them.
    /// The sheet's texels are 8-bit, read in a 1024-wide buffer from the sheet's start (the overlay's texture slot 0,
    /// block 0x3800, where the sheet is loaded). menuStatEnvMake colours the labels, digits and gauges with the palette
    /// at slot 3 (block 0x3ae4: the sheet's byte 0x2e400); menuFaceEnvMake draws the portraits from slot 8 (block 0x3840,
    /// 256 texels in) with the palette at slot 9 (block 0x3af0: byte 0x2f000). The rectangles are menuPlStatPut's,
    /// menuNumPut's and menuApBarPut's: labels 18 by 12 at row 174, digits 12 by 16 at row 144 and 10 by 13 at row 160,
    /// the slash at 122, 144, the AP arrows 24 by 16 at 0 and 24 of row 240, the boost gauge 60 by 16 at 48, 240,
    /// portraits 40 by 80, six to a row, and the active member's glow, texels 200..256 by 160..241 of the portraits.
    /// </summary>
    public static IEnumerable<(string Name, RasterImage Picture)> BattleHudPictures(RetailSheet sheet, IPs2GraphicsLayout layout, byte[] overlay)
    {
        const int Width = 1024, Height = 256, StatClut = 0x2e400, FaceClut = 0x2f000, Faces = 256;
        var stat = sheet.DecodePsmt8(layout, 0, 16, Width, Height, StatClut) ?? throw new InvalidDataException("The battle's status sheet does not match the retail disc.");
        var face = sheet.DecodePsmt8(layout, 0, 16, Width, Height, FaceClut) ?? throw new InvalidDataException("The battle's status sheet does not match the retail disc.");
        RasterImage Cut(RasterImage all, int x, int y, int width, int height)
        {
            var pixels = new byte[width * height * 4];
            for (int row = 0; row < height; row++)
                Buffer.BlockCopy(all.Pixels, ((y + row) * Width + x) * 4, pixels, row * width * 4, width * 4);
            return new RasterImage(width, height, RasterFormat.Rgba8, pixels);
        }
        string[] labels = { "hp", "ep", "ap", "bg" };
        for (int index = 0; index < labels.Length; index++) yield return ($"battle_label_{labels[index]}", Cut(stat, index * 18, 174, 18, 12));
        for (int digit = 0; digit < 10; digit++)
        {
            yield return ($"battle_digit_{digit}", Cut(stat, digit * 12, 144, 12, 16));
            yield return ($"battle_small_{digit}", Cut(stat, digit * 10, 160, 10, 13));
        }
        yield return ("battle_slash", Cut(stat, 122, 144, 8, 16));
        yield return ("battle_ap_on", Cut(stat, 0, 240, 24, 16));
        yield return ("battle_ap_off", Cut(stat, 24, 240, 24, 16));
        yield return ("battle_boost", Cut(stat, 48, 240, 60, 16));
        for (int index = 0; index < BattleHudFaces; index++) yield return ($"battle_face_{index}", Cut(face, Faces + index % 6 * 40, index / 6 * 80, 40, 80));
        yield return ("battle_glow", Cut(face, Faces + 200, 160, 56, 81));

        // The critical banner (menuCritObjDraw, with menuStatIconEnvMake's palette at slot 1: block 0x3ae0, the sheet's
        // byte 0x2e000): its plate, 132 by 24 at 124, 0, and the words HI-CRITICAL, 97 by 16 at 155, 25.
        var icons = sheet.DecodePsmt8(layout, 0, 16, Width, Height, 0x2e000) ?? throw new InvalidDataException("The battle's status sheet does not match the retail disc.");
        yield return ("battle_crit_plate", Cut(icons, 124, 0, 132, 24));
        // The status icons (menuStatIconPut, in the same colours): 22 by 24 cells from the sheet's corner, six across and
        // four down, named by column and row; statTbl's u and v pick one.
        for (int row = 0; row < BattleStatusIconRows; row++)
            for (int column = 0; column < BattleStatusIconColumns; column++)
                yield return ($"battle_status_{column}_{row}", Cut(icons, 22 * column, 24 * row, 22, 24));
        yield return ("battle_crit_hi", Cut(icons, 155, 25, 97, 16));
        // Its other form names the points slot's multiplier: POINT, 65 by 16 at 177, 42, and ×2, ×4 or ×10, 24 by 16 each
        // from 177, 59.
        yield return ("battle_points", Cut(icons, 177, 42, 65, 16));
        for (int times = 1; times <= 3; times++) yield return ($"battle_points_{times}", Cut(icons, 177 + 24 * (times - 1), 59, 24, 16));

        // The damage figures (dmgNumPut, dmgMsgPut, in menuStatEnvMake's colours): digits 15 by 22 from row 106, and the
        // labels from 0xa46a70: CRIT 43 by 14 at 132, 209 and MISS at 132, 237.
        for (int digit = 0; digit < 10; digit++) yield return ($"battle_damage_{digit}", Cut(stat, digit * 15, 106, 15, 22));
        yield return ("battle_damage_crit", Cut(stat, 132, 209, 43, 14));
        yield return ("battle_damage_miss", Cut(stat, 132, 237, 43, 14));
        // Label 3, DEF (31 by 14 at 175, 223), drawn over a guarded strike's digits.
        yield return ("battle_damage_guard", Cut(stat, 175, 223, 31, 14));

        // The command list (menuKeyGuideDisp): keyGideDisp's button plates, 24 by 24 from its table at 0xa3f720 (the
        // square, triangle, cross and circle lit at row 192 and dim at 216); menuGuideFrameDisp's bar, one 56-by-11
        // quarter at 132, 196 that it draws four times, mirrored across and down; and the strip at 76, 175 that names
        // L1 and R1 under the list.
        int[] plates = { 24, 48, 72, 0 };
        for (int key = 0; key < 8; key++) yield return ($"battle_key_{key + 1}", Cut(stat, plates[key % 4], key < 4 ? 192 : 216, 24, 24));
        var quarter = Cut(stat, 132, 196, 56, 11);
        var bar = new byte[112 * 22 * 4];
        for (int y = 0; y < 22; y++)
            for (int x = 0; x < 112; x++)
                Buffer.BlockCopy(quarter.Pixels, ((y < 11 ? y : 21 - y) * 56 + (x < 56 ? x : 111 - x)) * 4, bar, (y * 112 + x) * 4, 4);
        yield return ("battle_bar", new RasterImage(112, 22, RasterFormat.Rgba8, bar));
        yield return ("battle_guide", Cut(stat, 76, 175, 178, 11));
        // The acting member's marker (menuActCurPut, in menuStatEnvMake's colours): eight 16-by-16 frames along row 128.
        for (int frame = 0; frame < 8; frame++) yield return ($"battle_turn_{frame}", Cut(stat, frame * 16, 128, 16, 16));

        // The battle map (menuMapDisp): the sheet's second rectangle lands at block 0x38c0, the overlay's texture slot
        // 4, which is texel 768 of the 1024-wide buffer; menuMapDisp's menuATBEnvPalSet(0) colours it with the palette at
        // slot 5 (block 0x3af4: the sheet's byte 0x2f400). The frame
        // is one quarter, texels 1..64 across and down, drawn four times: mirrored across 63 further on, and mirrored
        // down 76 below the top, leaving a 12-pixel band between the halves. The markers over and under the map are
        // 12-by-10 halves at 0, 64 and 0, 75, drawn twice mirrored across.
        const int Map = 768, MapClut = 0x2f400;
        var atlas = sheet.DecodePsmt8(layout, 0, 16, Width, Height, MapClut) ?? throw new InvalidDataException("The battle's status sheet does not match the retail disc.");
        var map = new byte[127 * 140 * 4];
        for (int y = 0; y < 140; y++)
        {
            if (y >= 64 && y < 76) continue;
            // A quarter's sprite spans texels 1 to 64 over 64 pixels, which the GS samples at the pixels' middles: the
            // 63 texels from 1 are spread over the 64 rows and columns, and texel 64 is never reached.
            int v = 1 + (y < 64 ? y : 139 - y) * 63 / 64;
            for (int x = 0; x < 127; x++)
            {
                int u = 1 + (x < 64 ? x : 126 - x) * 63 / 64;
                Buffer.BlockCopy(atlas.Pixels, (Math.Min(v, 63) * Width + Map + Math.Min(u, 63)) * 4, map, (y * 127 + x) * 4, 4);
            }
        }
        // menuMapDisp blends the map by its texels' alpha (ALPHA 0x44) on the PS2's encoded colours, where a texel of
        // alpha a lets 1 - a of the floor through; the battle draws it so (the display blend), and its texels keep it.
        yield return ("battle_map", new RasterImage(127, 140, RasterFormat.Rgba8, map));
        foreach (var (name, top) in new[] { ("battle_map_over", 64), ("battle_map_under", 75) })
        {
            var marker = new byte[24 * 10 * 4];
            for (int y = 0; y < 10; y++)
                for (int x = 0; x < 24; x++)
                    Buffer.BlockCopy(atlas.Pixels, ((top + y) * Width + Map + (x < 12 ? x : 23 - x)) * 4, marker, (y * 24 + x) * 4, 4);
            yield return (name, new RasterImage(24, 10, RasterFormat.Rgba8, marker));
        }
        // The event slot's drum (menuEventTimerDisp): its frame, 24 by 78 at texels 128, 50 of the map's slot, and each
        // slot's face, 18 by 45 from the tables at 0xa468c0 and 0xa468d0, coloured by menuATBEnvMake's palette slot 7
        // (the status palette).
        yield return ("battle_slot_frame", Cut(stat, Map + 128, 50, 24, 78));
        int[] faceU = { 154, 174, 174, 154 }, faceV = { 48, 48, 1, 1 };
        for (int slot = 0; slot < 4; slot++) yield return ($"battle_slot_{slot}", Cut(stat, Map + faceU[slot], faceV[slot], 18, 45));

        // The units on the map (menuMapItemDispSub): a 16-by-16 triangle at texels 192, 62 of the map's slot, which
        // menuATBEnvPalSet(1) colours with the palette at slot 7 (the status palette, byte 0x2e400).
        yield return ("battle_map_unit", Cut(stat, Map + 192, 62, 16, 16));
        // The target's sign beside its HP over the map (menuTgtLineDisp): 16 by 16 at texels 240, 48 of the map's slot,
        // or 224, 48 or 240, 32 for the targets whose flags name another kind.
        yield return ("battle_map_kind_0", Cut(stat, Map + 240, 48, 16, 16));
        yield return ("battle_map_kind_1", Cut(stat, Map + 224, 48, 16, 16));
        yield return ("battle_map_kind_2", Cut(stat, Map + 240, 32, 16, 16));
        // The attack order over the map (menuStockObjDraw), in the same slot and palette: a character's face is the 20 by 24
        // cell faceUVGet finds three to a row from texel 64, 21 apart and 25 down; an enemy's is its kind's, at 234 (M),
        // 213 (G) or 192 (B) of the top row. The acting slot's frame is 28 by 33 at 216, 64; the others' 25 by 29 at 192, 32.
        for (int id = 0; id < 12; id++) yield return ($"battle_order_face_{id}", Cut(stat, Map + 64 + id % 3 * 21, id / 3 * 25, 20, 24));
        yield return ("battle_order_kind_0", Cut(stat, Map + 234, 0, 20, 24));
        yield return ("battle_order_kind_1", Cut(stat, Map + 213, 0, 20, 24));
        yield return ("battle_order_kind_2", Cut(stat, Map + 192, 0, 20, 24));
        yield return ("battle_order_glow", Cut(stat, Map + 216, 64, 28, 33));
        yield return ("battle_order_frame", Cut(stat, Map + 192, 32, 25, 29));
        // The boost display (menuBoostObjDrawSel, menuBoostObjDrawCha), in the order strip's texture: its plate 94 by 32 at
        // 154, 96; the tab over it, 24 by 14 at 128, 32; the frame round a member who may boost, 24 by 32 at 128, 0; and the
        // frame round the boosted unit's face, 24 by 28 at 192, 32. The ring that turns behind a waiting boost is two
        // quads with palette 0 (the map's), each the texels 16 to 45 across and 65 to 125 down, the left one turned half
        // round: here one picture, the right half the texels and the left their half-turn.
        yield return ("battle_boost_plate", Cut(stat, Map + 154, 96, 94, 32));
        yield return ("battle_boost_tab", Cut(stat, Map + 128, 32, 24, 14));
        yield return ("battle_boost_frame", Cut(stat, Map + 128, 0, 24, 32));
        yield return ("battle_boost_held", Cut(stat, Map + 192, 32, 24, 28));
        // A counter's ring takes palette 2: texture slot 10, block 0x3ad4, the sheet's byte 0x2d400.
        var counterAtlas = sheet.DecodePsmt8(layout, 0, 16, Width, Height, 0x2d400) ?? throw new InvalidDataException("The battle's status sheet does not match the retail disc.");
        foreach (var (ringName, ringSheet) in new[] { ("battle_boost_ring", atlas), ("battle_boost_ring_counter", counterAtlas) })
        {
            var half = Cut(ringSheet, Map + 16, 65, 29, 60);
            var ring = new byte[58 * 60 * 4];
            for (int y = 0; y < 60; y++)
                for (int x = 0; x < 29; x++)
                {
                    Buffer.BlockCopy(half.Pixels, (y * 29 + x) * 4, ring, (y * 58 + 29 + x) * 4, 4);
                    Buffer.BlockCopy(half.Pixels, ((59 - y) * 29 + 28 - x) * 4, ring, (y * 58 + x) * 4, 4);
                }
            yield return (ringName, new RasterImage(58, 60, RasterFormat.Rgba8, ring));
        }

        // menuFontPut's letters: the character its table (at 0xa46af8, pointed to from 0xa3f7d8) holds at index i is the
        // 10-by-18 cell i of a 25-wide grid from texel 512 (menuFontEnvMake's slot 11, block 0x3880), coloured with the
        // palette at slot 12 (block 0x3ad0: the sheet's byte 0x2d000).
        const int FontClut = 0x2d000;
        var font = sheet.DecodePsmt8(layout, 0, 16, Width, Height, FontClut) ?? throw new InvalidDataException("The battle's status sheet does not match the retail disc.");
        int table = OverlayOffset(overlay, BitConverter.ToInt32(overlay, OverlayOffset(overlay, 0xa3f7d8)));
        var seen = new HashSet<int>();
        for (int index = 0; index < 0xe6; index++)
        {
            int code = overlay[table + index];
            if (code <= 0x20 || code >= 0x7f || !seen.Add(code)) continue;
            yield return ($"battle_glyph_{code}", Cut(font, 512 + index % 25 * 10, index / 25 * 18, 10, 18));
        }
        // A two-byte EUC letter is cell 0xaf + i of the pair i of menuDFontIdxGet's table (pointed to from 0xa3f7dc):
        // the slash, the middle dot of F·GSHOT and the caret; the rest of its pairs are the wide space, drawn as none.
        int pairs = OverlayOffset(overlay, BitConverter.ToInt32(overlay, OverlayOffset(overlay, 0xa3f7dc)));
        for (int pair = 0; 0xaf + pair < 0xe6; pair++)
            if (BattleWideLetter(overlay[pairs + 2 * pair], overlay[pairs + 2 * pair + 1]) is { } letter and not ' ')
                yield return ($"battle_glyph_{(int)letter}", Cut(font, 512 + (0xaf + pair) % 25 * 10, (0xaf + pair) / 25 * 18, 10, 18));
    }

    /// <summary>
    /// The letter a two-byte EUC code the battle menu font draws stands for (JIS X 0208's first row: 0xa1a1 the wide
    /// space, 0xa1a6 the middle dot, 0xa1b0 the caret, 0xa1bf the slash), or null for one it does not draw.
    /// </summary>
    public static char? BattleWideLetter(byte first, byte second) => (first, second) switch
    {
        (0xa1, 0xa1) => ' ', (0xa1, 0xa6) => '・', (0xa1, 0xb0) => '＾', (0xa1, 0xbf) => '／', _ => null,
    };

    /// <summary>The battle overlay: an ELF on the disc's root that holds the battle's code and its tables.</summary>
    public const string BattleOverlay = "OV01.OVL";

    /// <summary>Where the battle overlay loads (its address 0xa00000 lies 0x1000 into the file) and its battle bank names.</summary>
    private const int OverlayBase = 0xa00000, OverlayFileStart = 0x1000, BattleSoundBases = 0xa424ec, BattleSoundBaseCount = (0xa427f8 - 0xa424ec) / 4;

    /// <summary>Where the battle overlay's address <paramref name="address"/> lies in its file, by its program headers.</summary>
    public static int OverlayOffset(byte[] overlay, int address)
    {
        if (overlay.Length < 0x34 || BitConverter.ToUInt32(overlay, 0) != 0x464c457f) throw new InvalidDataException("The battle overlay is not an ELF.");
        int headers = BitConverter.ToInt32(overlay, 0x1c), size = BitConverter.ToUInt16(overlay, 0x2a), count = BitConverter.ToUInt16(overlay, 0x2c);
        for (int index = 0; index < count; index++)
        {
            int at = headers + index * size;
            int offset = BitConverter.ToInt32(overlay, at + 4), start = BitConverter.ToInt32(overlay, at + 8), length = BitConverter.ToInt32(overlay, at + 16);
            if (address >= start && address < start + length) return offset + address - start;
        }
        throw new InvalidDataException("The battle overlay does not hold the address it is read at.");
    }

    /// <summary>
    /// The enemies' names, line n − 1 naming unit n: the battle overlay's dataEnemyNameGet names units from 33 on by the
    /// pointers at 0xa41c54 (one word each, from unit 0); lower numbers are the party's and their lines are empty.
    /// Units from 187 on are not named there.
    /// </summary>
    public static IEnumerable<string> EnemyNames(byte[] overlay)
    {
        for (int unit = 1; unit < 187; unit++)
        {
            if (unit < 33) { yield return ""; continue; }
            int pointer = BitConverter.ToInt32(overlay, OverlayOffset(overlay, 0xa41c54 + unit * 4));
            if (pointer == 0) { yield return ""; continue; }
            int at = OverlayOffset(overlay, pointer);
            yield return System.Text.Encoding.Latin1.GetString(overlay, at, Array.IndexOf(overlay, (byte)0, at) - at);
        }
    }

    /// <summary>
    /// The battle's statuses, as the battle overlay holds them. First nine lines of sixteen numbers: the turns a status
    /// lasts once set (calcStatDefTurnGet's signed bytes at 0xa3d8f8, group g's bit i at 16g + i, −1 until cured), the
    /// ninth only reached past a group's last bit. Then a line for each status the panels name, its group, its mask, its
    /// icon's cell on the status sheet (u, v) and its name: statTbl (pointers from 0xa3f448) lists each group's icons as
    /// 12-byte entries, a mask, then the icon's u and v (menuStatIconPut), and
    /// statNameTbl (0xa42050) names entry n of group g (menuStatNamePut, dataStatNameGet).
    /// </summary>
    public static IEnumerable<string> StatusTable(byte[] overlay)
    {
        for (int group = 0; group < 9; group++)
        {
            int at = OverlayOffset(overlay, 0xa3d8f8 + 16 * group);
            yield return string.Join(' ', Enumerable.Range(0, 16).Select(bit => ((sbyte)overlay[at + bit]).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
        int Word(int address) => BitConverter.ToInt32(overlay, OverlayOffset(overlay, address));
        for (int group = 0; group < 8; group++)
        {
            int list = Word(0xa3f448 + 4 * group), names = Word(0xa42050 + 4 * group);
            if (list == 0 || names == 0) continue;
            for (int entry = 0; Word(list + 12 * entry) is var mask && mask != 0; entry++)
            {
                int name = OverlayOffset(overlay, Word(names + 4 * entry));
                string text = System.Text.Encoding.Latin1.GetString(overlay, name, Array.IndexOf(overlay, (byte)0, name) - name);
                yield return FormattableString.Invariant($"{group} {mask} {Word(list + 12 * entry + 4)} {Word(list + 12 * entry + 8)} {text}");
            }
        }
    }

    /// <summary>
    /// The techniques' names, numbered from one as the battle's table numbers them: the battle overlay's
    /// menuKeyGuideHelp names technique t below 45 from dataNrmNameGet (12-byte entries from 0xa41848) and the next 54
    /// from dataSpcNameGet (from 0xa41a58); each entry's first word points to the name.
    /// </summary>
    /// <summary>
    /// The ethers' names and descriptions, numbered from one as the battle's table numbers them: the battle overlay's
    /// ethNameTbl (0xa3f7e8, 79 entries of 12 bytes before itmNameTbl) points to each name, then to its description, whose
    /// two lines (the targets, then the effect: "One enemy/ally", "HP recovery/Low") the help panel shows. Each line
    /// here is the name and the description's lines, tab-separated.
    /// </summary>
    public static IEnumerable<string> EtherNames(byte[] overlay)
    {
        string Text(int pointer)
        {
            if (pointer == 0) return "";
            int at = OverlayOffset(overlay, pointer);
            int end = Array.IndexOf(overlay, (byte)0, at);
            return System.Text.Encoding.Latin1.GetString(overlay, at, end - at);
        }
        for (int ether = 0; ether < 79; ether++)
        {
            int entry = OverlayOffset(overlay, 0xa3f7e8 + 12 * ether);
            yield return Text(BitConverter.ToInt32(overlay, entry)) + "\t" + Text(BitConverter.ToInt32(overlay, entry + 4)).Replace('\n', '\t');
        }
    }

    /// <summary>
    /// The weapons' names (dataWepNameGet: the overlay's table at 0xa40a98, 12 bytes a weapon, its first word the name),
    /// one a line for each of the unit table's weapons (its section 7, 32 bytes a weapon), numbered from one.
    /// </summary>
    public static IEnumerable<string> WeaponNames(byte[] overlay, byte[] units)
    {
        int count = (BitConverter.ToInt32(units, 4 * 8) - BitConverter.ToInt32(units, 4 * 7)) / 32;
        for (int weapon = 1; weapon <= count; weapon++)
        {
            int pointer = BitConverter.ToInt32(overlay, OverlayOffset(overlay, 0xa40a98 + 12 * (weapon - 1)));
            if (pointer == 0) { yield return ""; continue; }
            int at = OverlayOffset(overlay, pointer);
            var name = new System.Text.StringBuilder();
            // A name's EUC pair is one wide letter (F·GSHOT's middle dot); the rest are ASCII.
            for (; overlay[at] != 0; at++)
                if (overlay[at] >= 0xa1 && overlay[at + 1] >= 0xa1) name.Append(BattleWideLetter(overlay[at], overlay[++at]) ?? ' ');
                else name.Append((char)overlay[at]);
            yield return name.ToString();
        }
    }

    /// <summary>
    /// The battle items' texts (menuOpenItm): the overlay's table at 0xa3fba0 (12 bytes an item; the same table names
    /// an item, dataItmNameGet) points to each name, then to its description, whose two lines (the targets, then the
    /// effect: "One ally/W (Press △ at AP6)", "EP recovery/Low") the Items List's Information window shows. Each line
    /// here is the name and the description's lines, tab-separated, for items 1 to 35 (menuOpenItm's range).
    /// </summary>
    public static IEnumerable<string> ItemTexts(byte[] overlay)
    {
        string Text(int pointer)
        {
            if (pointer == 0) return "";
            int at = OverlayOffset(overlay, pointer);
            int end = Array.IndexOf(overlay, (byte)0, at);
            // EUC 0xa2a4 is the white triangle (the triangle button).
            return System.Text.Encoding.Latin1.GetString(overlay, at, end - at).Replace("\u00a2\u00a4", "\u25b3");
        }
        for (int item = 0; item < 35; item++)
        {
            int entry = OverlayOffset(overlay, 0xa3fba0 + 12 * item);
            yield return Text(BitConverter.ToInt32(overlay, entry)) + "\t" + Text(BitConverter.ToInt32(overlay, entry + 4)).Replace('\n', '\t');
        }
    }

    /// <summary>The retail skills' names and descriptions from OV01.OVL <c>sklNameTbl</c> (0xa3ff00, 67 × 12-byte entries).</summary>
    public static IEnumerable<string> SkillTexts(byte[] overlay)
    {
        string Text(int pointer)
        {
            if (pointer == 0) return "";
            int at = OverlayOffset(overlay, pointer);
            int end = Array.IndexOf(overlay, (byte)0, at);
            return System.Text.Encoding.Latin1.GetString(overlay, at, end - at).Replace("\u00a2\u00a4", "\u25b3");
        }
        for (int skill = 0; skill < 67; skill++)
        {
            int entry = OverlayOffset(overlay, 0xa3ff00 + 12 * skill);
            yield return Text(BitConverter.ToInt32(overlay, entry)) + "\t" + Text(BitConverter.ToInt32(overlay, entry + 4)).Replace('\n', '\t');
        }
    }

    /// <summary>The retail A.G.W.S. frame/engine names from OV01.OVL <c>engNameTbl</c> (0xa420f8, 40 × 12-byte entries).</summary>
    public static IEnumerable<string> AgwsNames(byte[] overlay)
    {
        for (int i = 0; i < 40; i++)
        {
            int entry = OverlayOffset(overlay, 0xa420f8 + 12 * i);
            int ptr = BitConverter.ToInt32(overlay, entry);
            if (ptr == 0) { yield return ""; continue; }
            int at = OverlayOffset(overlay, ptr);
            int end = Array.IndexOf(overlay, (byte)0, at);
            yield return System.Text.Encoding.Latin1.GetString(overlay, at, end - at);
        }
    }

    /// <summary>
    /// The items' names, a line each: the kind, the number and the name, tab-separated, as GetItemName names them. Kinds
    /// 0 to 3 are the battle overlay's tables of 12-byte entries whose first word points to the name (dataItmNameGet
    /// from 0xa3fba0, dataWepNameGet from 0xa40a98, dataBltNameGet from 0xa40ff0, dataAccNameGet from 0xa40228), each
    /// running to a null name or to the next table; kind 10 is evtitem.dat's, 0x80 bytes an item, the name first.
    /// </summary>
    public static IEnumerable<string> ItemNames(byte[] overlay, byte[] eventItems)
    {
        int[] starts = { 0xa3fba0, 0xa40228, 0xa40a98, 0xa40ff0 };
        foreach (var (kind, first) in new[] { (0, 0xa3fba0), (1, 0xa40a98), (2, 0xa40ff0), (3, 0xa40228) })
        {
            int end = starts.Where(start => start > first).DefaultIfEmpty(int.MaxValue).Min();
            for (int number = 1; first + 12 * (number - 1) < end; number++)
            {
                int pointer = BitConverter.ToInt32(overlay, OverlayOffset(overlay, first + 12 * (number - 1)));
                if (pointer == 0) break;
                int at = OverlayOffset(overlay, pointer);
                yield return $"{kind}\t{number}\t{System.Text.Encoding.Latin1.GetString(overlay, at, Array.IndexOf(overlay, (byte)0, at) - at)}";
            }
        }
        for (int number = 1; number * 0x80 <= eventItems.Length; number++)
        {
            int at = (number - 1) * 0x80, end = Array.IndexOf(eventItems, (byte)0, at, 0x80);
            if (end > at) yield return $"10\t{number}\t{System.Text.Encoding.Latin1.GetString(eventItems, at, end - at)}";
        }
    }

    /// <summary>
    /// Each technique's name and the two lines that describe it (the Tech Attacks' own, from 45), a line a technique:
    /// the name and the lines tab-separated, from the same table as <see cref="TechniqueNames"/>, whose second word
    /// points at the description.
    /// </summary>
    public static IEnumerable<string> TechniqueTexts(byte[] overlay)
    {
        string Text(int pointer)
        {
            if (pointer == 0) return "";
            int at = OverlayOffset(overlay, pointer);
            int end = Array.IndexOf(overlay, (byte)0, at);
            return System.Text.Encoding.Latin1.GetString(overlay, at, end - at);
        }
        foreach (var (table, first, last) in new[] { (0xa41848, 1, 44), (0xa41a58, 45, 98) })
            for (int technique = first; technique <= last; technique++)
            {
                int entry = OverlayOffset(overlay, table + 12 * (technique - first));
                yield return Text(BitConverter.ToInt32(overlay, entry)) + "\t" + Text(BitConverter.ToInt32(overlay, entry + 4)).Replace('\n', '\t');
            }
    }

    public static IEnumerable<string> TechniqueNames(byte[] overlay)
    {
        string Name(int entry)
        {
            int pointer = BitConverter.ToInt32(overlay, OverlayOffset(overlay, entry));
            if (pointer == 0) return "";
            int at = OverlayOffset(overlay, pointer);
            int end = Array.IndexOf(overlay, (byte)0, at);
            return System.Text.Encoding.Latin1.GetString(overlay, at, end - at);
        }
        for (int technique = 1; technique <= 44; technique++) yield return Name(0xa41848 + 12 * (technique - 1));
        for (int technique = 45; technique <= 98; technique++) yield return Name(0xa41a58 + 12 * (technique - 45));
    }

}
