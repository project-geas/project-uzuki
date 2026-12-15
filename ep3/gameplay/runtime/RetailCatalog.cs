// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Wol.Engine.Audio;
using Wol.Engine.Install.PS2;
using Wol.Engine.Media;
using Wol.Games.Saga.Installation;
using Wol.Games.Saga3.Installation;

namespace Wol.Games.Saga3.Runtime;

/// <summary>Metadata for an installed realtime cutscene (<c>evt/sNNNNNN.xev</c>).</summary>
public readonly record struct CutsceneInfo(string Name, int Disc, int Tracks, int Frames, bool HasXep);

/// <summary>
/// Backend-free catalog of installed Xenosaga Episode III content: validates the manifest and exposes installed
/// assets, field places, translated <c>SB  </c> flow JSONs, menu strings, movie subtitles, CRI ADX audio playback,
/// and CRI Sofdec <c>.sfd</c> movie streams via <see cref="IMovie"/>.
/// </summary>
public sealed class RetailCatalog : IDisposable
{
    private readonly Dictionary<string, string> _assets = new(StringComparer.Ordinal);
    private readonly Dictionary<int, FieldPlace> _places = new();
    private readonly Dictionary<string, CutsceneInfo> _cutscenes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DecodedAudio> _decodedAudio = new(StringComparer.Ordinal);
    private string _contentRoot = "";
    private string _disc1Path = "";
    private string _disc2Path = "";
    private IPS2Disc? _disc1;
    private IPS2Disc? _disc2;
    private RetailArchive? _set0;
    private RetailArchive? _set1;
    private RetailArchive? _set2;

    public string Failure { get; private set; } = "Xenosaga Episode III has not been installed from your discs yet.";
    public bool Loaded => Failure.Length == 0;
    public IReadOnlyDictionary<int, FieldPlace> Places => _places;
    public IReadOnlyDictionary<string, CutsceneInfo> Cutscenes => _cutscenes;
    public string[] MenuStrings { get; private set; } = Array.Empty<string>();
    public int TranslatedScriptCount { get; private set; }

    public bool Load(string installRoot, string? disc1Override = null, string? disc2Override = null)
    {
        DisposeDiscs();
        _assets.Clear();
        _places.Clear();
        _cutscenes.Clear();
        _decodedAudio.Clear();
        MenuStrings = Array.Empty<string>();
        TranslatedScriptCount = 0;

        string manifestPath = Path.Combine(installRoot, RetailInstallation.ManifestFileName);
        if (!File.Exists(manifestPath))
        {
            Failure = "Xenosaga Episode III has not been installed from your discs yet.";
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
            var root = doc.RootElement;
            if (root.GetProperty("schema").GetInt32() != RetailInstallation.SchemaVersion)
            {
                Failure = "The installed Xenosaga Episode III data is from an older schema; please reinstall from your discs.";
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
                    MapFlags = placeEl.GetProperty("map_flags").GetString() ?? "",
                    ScriptAsset = placeEl.GetProperty("script_asset").GetString() ?? "",
                    Enemies = ReadStringList(placeEl.GetProperty("enemies")),
                    Models = ReadStringList(placeEl.GetProperty("models")),
                    Effects = ReadStringList(placeEl.GetProperty("effects")),
                    MapSounds = ReadStringList(placeEl.GetProperty("map_sounds")),
                };
                _places[place.Id] = place;
            }

            if (root.TryGetProperty("cutscenes", out var cutscenesEl))
            {
                foreach (var cs in cutscenesEl.EnumerateArray())
                {
                    var info = new CutsceneInfo(
                        cs.GetProperty("name").GetString() ?? "",
                        cs.GetProperty("disc").GetInt32(),
                        cs.GetProperty("tracks").GetInt32(),
                        cs.GetProperty("frames").GetInt32(),
                        cs.GetProperty("has_xep").GetBoolean());
                    _cutscenes[info.Name] = info;
                }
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

    public string StageScript(int placeId) => File.ReadAllText(Asset($"script/field/{placeId}"));

    public string BattleScript(string name) => File.ReadAllText(Asset($"script/battle/{name}"));

    public SubtitleScript? Subtitles(string movieName) =>
        HasAsset($"sub/{movieName}") ? SubtitleScript.Parse(File.ReadAllBytes(Asset($"sub/{movieName}"))) : null;

    /// <summary>Decodes an installed ADX sound asset (e.g. <c>se_cursor</c>, <c>se_confirm</c>) and caches the PCM.</summary>
    public DecodedAudio? DecodeInstalledAudio(string assetKey)
    {
        if (!HasAsset(assetKey)) return null;
        if (_decodedAudio.TryGetValue(assetKey, out var cached)) return cached;
        var decoded = AdxAudio.Decode(File.ReadAllBytes(Asset(assetKey)));
        _decodedAudio[assetKey] = decoded;
        return decoded;
    }

    /// <summary>Plays an installed CRI ADX sound through <see cref="IAudioHost"/>.</summary>
    public bool PlayInstalledAudio(IAudioHost audio, string channelId, string assetKey, float volumeDb = 0f)
    {
        if (DecodeInstalledAudio(assetKey) is not { } decoded) return false;
        audio.PlayPcm(channelId, decoded.Pcm, decoded.SampleRate, decoded.Channels == 2, volumeDb);
        return true;
    }

    /// <summary>Demuxes a retail title background movie (<c>mov/titlebg1..3.sfd</c>) from set 0.</summary>
    public SfdStream? OpenTitleMovie(int variant = 1, int maxBytes = 0)
    {
        string member = $"mov/titlebg{Math.Clamp(variant, 1, 3)}.sfd";
        return Set0().Contains(member) ? SfdStream.Demux(Set0().Read(member), maxBytes) : null;
    }

    /// <summary>Decompresses and unpacks a Disc 1 or Disc 2 realtime cutscene package (<c>evt/{name}.xep</c>).</summary>
    public RetailCutscenePackage? ReadCutscenePackage(string name)
    {
        string member = $"evt/{name}.xep";
        byte[]? raw = null;
        if (Set1().Contains(member)) raw = Set1().Read(member);
        else if (Set2().Contains(member)) raw = Set2().Read(member);
        if (raw == null || raw.Length < 0x20) return null;
        return RetailCutscenePackage.Parse(XcArchive.Decompress(raw));
    }

    private string[]? _databaseEntries;
    private string[]? _synopsisEntries;
    private string[]? _movieViewerTitles;

    /// <summary>Loads retail U.M.N. Database encyclopedia text entries from <c>mnu/us/DBC.bin</c>.</summary>
    public string[] DatabaseEntries()
    {
        if (_databaseEntries != null) return _databaseEntries;
        byte[]? raw = ReadSet0("mnu/us/DBC.bin");
        if (raw == null) return _databaseEntries = Array.Empty<string>();
        var chunks = RetailDatabase.ParseOffsetSizeBin(raw);
        var list = new List<string>();
        foreach (var c in chunks)
            list.AddRange(RetailDatabase.ExtractAsciiStrings(raw, c.Offset, c.Size, minLength: 24));
        return _databaseEntries = list.ToArray();
    }

    /// <summary>Loads retail Story Synopsis entries from <c>mnu/us/synopsis.txd</c>.</summary>
    public string[] SynopsisEntries()
    {
        if (_synopsisEntries != null) return _synopsisEntries;
        byte[]? raw = ReadSet0("mnu/us/synopsis.txd");
        return _synopsisEntries = raw != null ? RetailDatabase.ParseOffsetOnlyTxd(raw) : Array.Empty<string>();
    }

    /// <summary>Loads retail Movie Viewer chapter titles from <c>mnu/us/MVtext.bin</c>.</summary>
    public string[] MovieViewerTitles()
    {
        if (_movieViewerTitles != null) return _movieViewerTitles;
        byte[]? raw = ReadSet0("mnu/us/MVtext.bin");
        if (raw == null) return _movieViewerTitles = Array.Empty<string>();
        var chunks = RetailDatabase.ParseOffsetSizeBin(raw);
        var list = new List<string>();
        foreach (var c in chunks)
            list.AddRange(RetailDatabase.ExtractAsciiStrings(raw, c.Offset, c.Size, minLength: 6));
        return _movieViewerTitles = list.ToArray();
    }

    /// <summary>Demuxes a Disc 1 or Disc 2 CRI Sofdec FMV (<c>mov/{name}.sfd</c>).</summary>
    public SfdStream? OpenSceneMovie(string name, int maxBytes = 0)
    {
        string member = $"mov/{name}.sfd";
        if (Set1().Contains(member)) return SfdStream.Demux(Set1().Read(member), maxBytes);
        if (Set2().Contains(member)) return SfdStream.Demux(Set2().Read(member), maxBytes);
        return null;
    }

    /// <summary>Plays a retail BGM track from set 0 (<c>snd/adx/{track}.adx</c>, e.g. <c>A01</c>) via <see cref="IAudioHost"/>.</summary>
    public bool PlaySet0Audio(IAudioHost audio, string channelId, string archivePath, float volumeDb = -4f)
    {
        if (_decodedAudio.TryGetValue(archivePath, out var cached))
        {
            audio.PlayPcm(channelId, cached.Pcm, cached.SampleRate, cached.Channels == 2, volumeDb);
            return true;
        }
        byte[]? raw = ReadSet0(archivePath);
        if (raw == null || raw.Length < 20) return false;
        var decoded = AdxAudio.Decode(raw);
        _decodedAudio[archivePath] = decoded;
        audio.PlayPcm(channelId, decoded.Pcm, decoded.SampleRate, decoded.Channels == 2, volumeDb);
        return true;
    }

    /// <summary>
    /// Ensures a retail CRI Sofdec <c>.sfd</c> movie is transcoded once to an Ogg Theora (<c>.ogv</c>) file in
    /// the local install cache so Godot's <c>VideoStreamTheora</c> can play full-motion video.
    /// Returns the path to the cached <c>.ogv</c> file, or <c>null</c> if unavailable.
    /// </summary>
    public string? EnsureMovieOgv(string name, int maxSeconds = 0)
    {
        if (string.IsNullOrEmpty(_contentRoot)) return null;
        string movieDir = Path.Combine(Path.GetDirectoryName(_contentRoot) ?? _contentRoot, "movies");
        string ogvPath = Path.Combine(movieDir, $"{name}.ogv");
        if (File.Exists(ogvPath) && new FileInfo(ogvPath).Length > 4096)
            return ogvPath;

        string member = $"mov/{name}.sfd";
        byte[]? sfdBytes = null;
        if (Set0().Contains(member)) sfdBytes = Set0().Read(member);
        else if (Set1().Contains(member)) sfdBytes = Set1().Read(member);
        else if (Set2().Contains(member)) sfdBytes = Set2().Read(member);
        if (sfdBytes == null || sfdBytes.Length < 1024) return null;

        Directory.CreateDirectory(movieDir);
        string tempSfd = Path.Combine(movieDir, $"{name}.sfd.tmp");
        string tempOgv = Path.Combine(movieDir, $"{name}.ogv.tmp");
        try
        {
            File.WriteAllBytes(tempSfd, sfdBytes);
            var psi = new ProcessStartInfo("ffmpeg")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add("-loglevel");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("mpeg");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(tempSfd);
            if (maxSeconds > 0)
            {
                psi.ArgumentList.Add("-t");
                psi.ArgumentList.Add(maxSeconds.ToString());
            }
            psi.ArgumentList.Add("-c:v");
            psi.ArgumentList.Add("libtheora");
            psi.ArgumentList.Add("-q:v");
            psi.ArgumentList.Add("6");
            psi.ArgumentList.Add("-an");
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("ogg");
            psi.ArgumentList.Add(tempOgv);

            using var proc = Process.Start(psi);
            if (proc == null) return null;
            proc.WaitForExit(30_000);
            if (proc.ExitCode == 0 && File.Exists(tempOgv) && new FileInfo(tempOgv).Length > 4096)
            {
                File.Move(tempOgv, ogvPath, overwrite: true);
                return ogvPath;
            }
        }
        catch (Exception)
        {
            // ffmpeg not installed or conversion failed; caller falls back to static title/audio+subtitles.
        }
        finally
        {
            try { if (File.Exists(tempSfd)) File.Delete(tempSfd); } catch (IOException) { }
            try { if (File.Exists(tempOgv)) File.Delete(tempOgv); } catch (IOException) { }
        }
        return null;
    }

    /// <summary>Reads a member from archive set 0 (<c>X3.0x</c>), e.g. <c>mdl/map/cf/E3_UMD01.map</c>.</summary>
    public byte[]? ReadSet0(string member) => Set0().Contains(member) ? Set0().Read(member) : null;

    /// <summary>Opens a verified Disc 1 handle.</summary>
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
        _disc1?.Dispose();
        _disc1 = null;
        _disc2?.Dispose();
        _disc2 = null;
    }

    public void Dispose() => DisposeDiscs();
}
