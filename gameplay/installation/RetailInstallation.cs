// SPDX-License-Identifier: AGPL-3.0-only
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
    public const int Schema = 18;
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

                progress("Rendering the system sounds with the game's sound driver…");
                byte[] libsd = disc.ReadFile("IOP/LIBSD.IRX"), ssd = disc.ReadFile("IOP/SSD.IRX");
                byte[] bank = data.Read("sound/sed/REGIST.SWD"), sequences = data.Read("sound/sed/REGIST.SED");
                foreach (var (number, asset) in SystemSounds.Title)
                {
                    File.WriteAllBytes(Path.Combine(stage, asset + ".wav"), SystemSounds.Render(_host.CreateAudioSandbox(), libsd, ssd, bank, sequences, number));
                    files[asset] = asset + ".wav";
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
                foreach (var (set, member, asset) in OpeningScenes)
                {
                    var translation = new SceneTranslation(Path.GetFileNameWithoutExtension(member), new ScriptPackage(sets[set].Read(member)), library);
                    File.WriteAllText(Path.Combine(stage, asset + ".json"), translation.Document.ToJsonString());
                    files[asset] = asset + ".json";
                }

                progress("Reading the game's places…");
                var names = RetailNames.Read(executable);
                var places = new JsonObject();
                var maps = new SortedSet<string>(StringComparer.Ordinal);
                // The stage scripts the places run.
                var scripts = new SortedSet<string>(StringComparer.Ordinal);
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
                        ["actors"] = new JsonArray(held.Select(name => (JsonNode)name).ToArray()),
                        ["faces"] = faces,
                    };
                    if (place.Map.Length > 0) maps.Add(place.Map);
                }
                File.WriteAllText(Path.Combine(stage, "places.json"), new JsonObject { ["schema"] = 1, ["places"] = places }.ToJsonString());
                files["places"] = "places.json";
                File.WriteAllText(Path.Combine(stage, "models.json"), new JsonObject { ["schema"] = 1, ["models"] = registry }.ToJsonString());
                files["models"] = "models.json";

                progress("Converting the game's maps…");
                var normals = RetailModel.Normals(executable);
                foreach (string map in maps)
                    ConvertMap(_host, data, normals, map, stage, files);

                progress("Converting the game's models…");
                foreach (string model in models)
                    ConvertActor(_host, data, normals, model, Asset(model), stage, files, faceSheets.GetValueOrDefault(model));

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
                foreach (string packName in new[] { "shion_cf", "kosmos_cf", "ziggy_cf", "momo_cf", "chaos_cf", "jr_cf" })
                {
                    string member = $"motion/{packName}.fpk";
                    if (!data.Contains(member)) continue;
                    string motion = $"motion/{packName}.fpk";
                    File.WriteAllBytes(Path.Combine(stage, motion), ArxArchive.Extract(data.Read(member)));
                    files[$"motion/{packName}"] = motion;
                }

                progress("Converting the game's effects…");
                ConvertEffects(_host, data, effects, stage, files);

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
    public static void ConvertMap(IInstallHost host, RetailArchive data, System.Numerics.Vector3[] normals, string map, string stage, SortedDictionary<string, string> files)
    {
        var model = RetailModel.Convert(ArxArchive.Extract(data.Read($"map/{map}.lex")), normals);
        var sheet = new RetailSheet(ArxArchive.Extract(data.Read($"map/{map}.xtx")), host.Graphics);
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
                string groupFile = $"map/{map}.groups";
                File.WriteAllText(Path.Combine(stage, groupFile), new JsonObject { ["groups"] = floorGroups }.ToJsonString());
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
                    areas.Add(new JsonObject
                    {
                        ["camera"] = area.Camera,
                        ["height"] = area.Height,
                        ["min"] = new JsonArray { area.MinX, area.MinZ },
                        ["max"] = new JsonArray { area.MaxX, area.MaxZ },
                    });
                cameras["areas"] = areas;
                string cameraFile = $"map/{map}.cameras";
                File.WriteAllText(Path.Combine(stage, cameraFile), cameras.ToJsonString());
                files[$"map/{map}.cameras"] = cameraFile;
            }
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
        var converted = RetailModel.Convert(ArxArchive.Extract(data.Read(model)), normals, apart: true);
        Directory.CreateDirectory(Path.Combine(stage, "actor", asset));
        string file = $"actor/{asset}.model";
        files[$"actor/{asset}"] = file;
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
        if (!data.Contains(sheet))
        {
            foreach (var surface in converted.Surfaces) surface.TextureName = "";
            using (var output = File.Create(Path.Combine(stage, file))) new RetailAsset(asset, converted.Surfaces, converted.Samples).Write(output);
            return;
        }
        var pictures = new RetailSheet(ArxArchive.Extract(data.Read(sheet)), host.Graphics);
        // A character whose groups need more surfaces than a mesh holds is drawn in fewer: a group is drawn in one
        // surface, and the windows it is drawn with are packed side by side into one picture. Every group of it can
        // still be shown or hidden on its own.
        var packed = new Dictionary<string, Wol.Engine.Imaging.RasterImage>(StringComparer.Ordinal);
        var surfaces = converted.Surfaces.Count > RetailModel.MaxMeshSurfaces ? RetailModel.Packed(converted.Surfaces, pictures, packed) : converted.Surfaces;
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
        using (var output = File.Create(Path.Combine(stage, file))) new RetailAsset(asset, surfaces, converted.Samples).Write(output);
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
    public static void ConvertEffects(IInstallHost host, RetailArchive data, IEnumerable<int> numbers, string stage, SortedDictionary<string, string> files)
    {
        byte[] table = data.Read("simajiri/seffect.esp");
        var names = new JsonObject();
        foreach (int number in numbers)
        {
            if (number < 0 || (number + 1) * 16 > table.Length) continue;
            string name = System.Text.Encoding.Latin1.GetString(table, number * 16, 16).TrimEnd('\0');
            if (name.Length == 0) continue;
            names[number.ToString(System.Globalization.CultureInfo.InvariantCulture)] = name;
            // The file of the effect: the disc holds it beside the other effects, under the name of the table.
            string member = $"simajiri/esd/{name}.esd";
            if (!data.Contains(member)) continue;
            var effect = RetailEffect.Read(data.Read(member), name);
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
}
