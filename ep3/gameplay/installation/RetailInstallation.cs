// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Wol.Engine.Imaging;
using Wol.Engine.Install;
using Wol.Engine.Install.PS2;
using Wol.Games.Saga.Installation;

namespace Wol.Games.Saga3.Installation;

/// <summary>
/// Installs Xenosaga Episode III from the player's own verified US Disc 1 (SLUS-21389) and Disc 2 (SLUS-21417).
/// Verifies every consumed file against the retail SHA-256 catalog, decodes title artwork, UI sounds, movie
/// subtitles, cutscene headers, field manifests, and translates all <c>SB  </c> scripts into <c>wol-engine</c> flows.
/// </summary>
public sealed class RetailInstallation
{
    public const int SchemaVersion = 2;
    public const string ManifestFileName = "manifest.json";

    public static readonly (string Asset, string ArchivePath)[] SystemSounds =
    {
        ("se_cursor", "snd/adx/sys/system01.adx"),
        ("se_confirm", "snd/adx/sys/system02.adx"),
        ("se_cancel", "snd/adx/sys/system03.adx"),
        ("se_error", "snd/adx/sys/system04.adx"),
    };

    private readonly string _root;
    private readonly IInstallHost _host;

    public RetailInstallation(string root, IInstallHost host)
    {
        _root = root;
        _host = host;
    }

    public Dictionary<string, object?> Install(string disc1Path, string disc2Path, Action<string>? progress = null)
    {
        if (string.IsNullOrWhiteSpace(disc1Path) || !File.Exists(disc1Path))
            throw new IOException("Choose your US Xenosaga Episode III Disc 1 image (SLUS-21389).");
        if (string.IsNullOrWhiteSpace(disc2Path) || !File.Exists(disc2Path))
            throw new IOException("Choose your US Xenosaga Episode III Disc 2 image (SLUS-21417).");

        Directory.CreateDirectory(_root);
        string generation = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
        string contentDirName = $"content-{generation}";
        string contentDir = Path.Combine(_root, contentDirName);
        Directory.CreateDirectory(contentDir);

        var assets = new Dictionary<string, string>(StringComparer.Ordinal);
        var assetDigests = new Dictionary<string, string>(StringComparer.Ordinal);
        var places = new List<Dictionary<string, object?>>();
        var cutscenes = new List<Dictionary<string, object?>>();
        int disc1EventCount;
        int disc2EventCount;
        int translatedScriptCount = 0;
        int subtitleCount = 0;

        progress?.Invoke("Verifying Xenosaga Episode III Disc 1 (SLUS-21389)...");
        using (IPS2Disc disc1 = RetailDisc.OpenDisc1(disc1Path))
        {
            var set0 = new RetailArchive(disc1, 0);
            var set1 = new RetailArchive(disc1, 1);
            disc1EventCount = set1.Count;

            progress?.Invoke("Extracting retail title artwork and UI sheets...");
            WriteAsset(contentDir, "title_background", "title/titlebg.png", set0.Read("mnu/titlebg.png"), assets, assetDigests);
            WriteAsset(contentDir, "title_overlay", "title/title1.png", set0.Read("mnu/us/title1.png"), assets, assetDigests);

            var titleObjRaw = set0.Read("mnu/us/titleobj.xtx");
            var titleObjSheet = new RetailSheet(titleObjRaw, _host.Graphics);
            RasterImage titleObjImage = titleObjSheet.DecodeRectangle32(0, titleObjRaw);
            string titleObjPath = Path.Combine(contentDir, "title/titleobj.png");
            Directory.CreateDirectory(Path.GetDirectoryName(titleObjPath)!);
            _host.SavePng(titleObjImage, titleObjPath);
            assets["title_objects"] = "title/titleobj.png";
            assetDigests["title_objects"] = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(titleObjPath)));

            progress?.Invoke("Extracting retail UI sounds and menu strings...");
            foreach (var (assetKey, archivePath) in SystemSounds)
                WriteAsset(contentDir, assetKey, $"audio/{assetKey}.adx", set0.Read(archivePath), assets, assetDigests);

            var menuStrings = MenuText.Parse(set0.Read("mnu/us/menutext.txd"));
            WriteAsset(contentDir, "menu_text", "ui/menutext.json",
                Encoding.UTF8.GetBytes(JsonSerializer.Serialize(menuStrings)), assets, assetDigests);

            progress?.Invoke("Indexing field places and translating SB scripts into engine flows...");
            var fieldPaths = new List<string>();
            var scriptPaths = new List<string>();
            foreach (string path in set0.Paths)
            {
                if (FieldManifest.TryParsePlaceId(path, out _)) fieldPaths.Add(path);
                else if (path.EndsWith(".sb", StringComparison.OrdinalIgnoreCase)) scriptPaths.Add(path);
            }
            fieldPaths.Sort(StringComparer.Ordinal);
            scriptPaths.Sort(StringComparer.Ordinal);

            var translatedByStem = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string scriptPath in scriptPaths)
            {
                var binary = ScriptBinary.Parse(set0.Read(scriptPath));
                string stem = Path.GetFileNameWithoutExtension(scriptPath);
                string kindDir = scriptPath.StartsWith("bat/", StringComparison.OrdinalIgnoreCase) ? "battle" : "field";
                string assetKey = $"script/{kindDir}/{stem}";
                string relFile = $"scripts/{kindDir}/{stem}.flow.json";
                string flowJson = SceneTranslation.Translate(stem, binary);
                WriteAsset(contentDir, assetKey, relFile, Encoding.UTF8.GetBytes(flowJson), assets, assetDigests);
                if (kindDir == "field") translatedByStem[stem] = assetKey;
                translatedScriptCount++;
            }

            foreach (string fieldPath in fieldPaths)
            {
                if (!FieldManifest.TryParsePlaceId(fieldPath, out int placeId)) continue;
                var manifestEntry = FieldManifest.Parse(placeId, set0.Read(fieldPath));
                string stem = placeId.ToString(CultureInfo.InvariantCulture);
                translatedByStem.TryGetValue(stem, out string? scriptAsset);
                places.Add(new Dictionary<string, object?>
                {
                    ["id"] = manifestEntry.Id,
                    ["map"] = manifestEntry.Map,
                    ["map_flags"] = manifestEntry.MapFlags,
                    ["script_asset"] = scriptAsset ?? "",
                    ["enemies"] = manifestEntry.Enemies,
                    ["models"] = manifestEntry.Models,
                    ["effects"] = manifestEntry.Effects,
                    ["map_sounds"] = manifestEntry.MapSounds,
                });
            }

            progress?.Invoke("Indexing Disc 1 movie subtitles and cutscenes...");
            subtitleCount += InstallSubtitlesAndCutscenes(set1, 1, contentDir, assets, assetDigests, cutscenes);
        }

        progress?.Invoke("Verifying Xenosaga Episode III Disc 2 (SLUS-21417)...");
        using (IPS2Disc disc2 = RetailDisc.OpenDisc2(disc2Path))
        {
            var set2 = new RetailArchive(disc2, 2);
            disc2EventCount = set2.Count;
            progress?.Invoke("Indexing Disc 2 movie subtitles and cutscenes...");
            subtitleCount += InstallSubtitlesAndCutscenes(set2, 2, contentDir, assets, assetDigests, cutscenes);
        }

        var manifest = new Dictionary<string, object?>
        {
            ["schema"] = SchemaVersion,
            ["game"] = "Xenosaga Episode III (US, SLUS-21389 / SLUS-21417)",
            ["content_dir"] = contentDirName,
            ["disc1_path"] = Path.GetFullPath(disc1Path),
            ["disc2_path"] = Path.GetFullPath(disc2Path),
            ["disc1_archive_files"] = disc1EventCount,
            ["disc2_archive_files"] = disc2EventCount,
            ["translated_scripts"] = translatedScriptCount,
            ["subtitle_scripts"] = subtitleCount,
            ["cutscenes"] = cutscenes,
            ["assets"] = assets,
            ["asset_digests"] = assetDigests,
            ["places"] = places,
        };

        string manifestPath = Path.Combine(_root, ManifestFileName);
        string tempPath = manifestPath + ".tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tempPath, manifestPath, overwrite: true);

        progress?.Invoke($"Installation complete: {places.Count} field places, {translatedScriptCount} scripts, {subtitleCount} movie subtitles, {cutscenes.Count} cutscenes.");
        return manifest;
    }

    private static int InstallSubtitlesAndCutscenes(
        RetailArchive set,
        int discNumber,
        string contentDir,
        Dictionary<string, string> assets,
        Dictionary<string, string> assetDigests,
        List<Dictionary<string, object?>> cutscenes)
    {
        int subtitleCount = 0;
        var paths = new List<string>(set.Paths);
        paths.Sort(StringComparer.Ordinal);

        foreach (string path in paths)
        {
            if (path.StartsWith("mov/us/", StringComparison.OrdinalIgnoreCase) &&
                path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            {
                string stem = Path.GetFileNameWithoutExtension(path);
                WriteAsset(contentDir, $"sub/{stem}", $"subtitles/{stem}.txt", set.Read(path), assets, assetDigests);
                subtitleCount++;
            }
            else if (path.StartsWith("evt/", StringComparison.OrdinalIgnoreCase) &&
                path.EndsWith(".xev", StringComparison.OrdinalIgnoreCase))
            {
                string stem = Path.GetFileNameWithoutExtension(path);
                var xev = RetailCutscene.Parse(stem, set.Read(path));
                cutscenes.Add(new Dictionary<string, object?>
                {
                    ["name"] = xev.Name,
                    ["disc"] = discNumber,
                    ["tracks"] = xev.TrackCount,
                    ["frames"] = xev.FrameCount,
                    ["has_xep"] = set.Contains($"evt/{stem}.xep"),
                });
            }
        }
        return subtitleCount;
    }

    public void RemoveStaleGenerations(string activeContentDir)
    {
        if (!Directory.Exists(_root)) return;
        foreach (string dir in Directory.GetDirectories(_root, "content-*"))
        {
            if (string.Equals(Path.GetFileName(dir), activeContentDir, StringComparison.Ordinal)) continue;
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static void WriteAsset(
        string contentDir,
        string key,
        string relativePath,
        byte[] bytes,
        Dictionary<string, string> assets,
        Dictionary<string, string> digests)
    {
        string fullPath = Path.Combine(contentDir, relativePath);
        string? parent = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        File.WriteAllBytes(fullPath, bytes);
        assets[key] = relativePath;
        digests[key] = Convert.ToHexStringLower(SHA256.HashData(bytes));
    }
}
