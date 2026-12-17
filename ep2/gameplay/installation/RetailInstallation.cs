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

namespace Wol.Games.Saga2.Installation;

/// <summary>
/// Installs Xenosaga Episode II from the player's own verified US Disc 1 (SLUS-20892) and Disc 2 (SLUS-21133).
/// Verifies every consumed file against the retail SHA-256 catalog, decodes retail artwork, font sheets, title BGM,
/// movie subtitles, field manifests, and translates all <c>SB  </c> v1.0 + <c>SBL </c> v1.0 scripts into
/// <c>wol-engine</c> flows.
/// </summary>
public sealed class RetailInstallation
{
    public const int SchemaVersion = 7;
    public const string ManifestFileName = "manifest.json";
    public const int TitleWidth = 512;
    public const int TitleHeight = 448;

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
            throw new IOException("Choose your US Xenosaga Episode II Disc 1 image (SLUS-20892).");
        if (string.IsNullOrWhiteSpace(disc2Path) || !File.Exists(disc2Path))
            throw new IOException("Choose your US Xenosaga Episode II Disc 2 image (SLUS-21133).");

        Directory.CreateDirectory(_root);
        string generation = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
        string contentDirName = $"content-{generation}";
        string contentDir = Path.Combine(_root, contentDirName);
        Directory.CreateDirectory(contentDir);

        var assets = new Dictionary<string, string>(StringComparer.Ordinal);
        var assetDigests = new Dictionary<string, string>(StringComparer.Ordinal);
        var places = new List<Dictionary<string, object?>>();
        int disc1ArchiveCount;
        int disc2ArchiveCount;
        int translatedScriptCount = 0;
        int subtitleCount = 0;

        progress?.Invoke("Verifying Xenosaga Episode II Disc 1 (SLUS-20892)...");
        using (IPS2Disc disc1 = RetailDisc.OpenDisc1(disc1Path))
        {
            var set0 = new RetailArchive(disc1, 0);
            var set1 = new RetailArchive(disc1, 1);
            disc1ArchiveCount = set1.Count;

            progress?.Invoke("Extracting retail artwork, ARX title logo, UI font sheet, and title BGM...");
            WriteAsset(contentDir, "title_background", "title/titlebg.jpg", set0.Read("yajima/synopsis/01.jpg"), assets, assetDigests);
            WriteAsset(contentDir, "disk_change", "ui/diskchg.jpg", set0.Read("yajima/diskchg.jpg"), assets, assetDigests);
            WriteAsset(contentDir, "game_over", "ui/gameov1.jpg", set0.Read("yajima/gameov1.jpg"), assets, assetDigests);
            WriteAsset(contentDir, "ending_screen", "ui/end.jpg", set0.Read("yajima/end.jpg"), assets, assetDigests);
            WriteAsset(contentDir, "bgm_title", "audio/title_bgm.adx", set0.Read("yajima/M-01.adx"), assets, assetDigests);
            // The boot logo movie (the Sofdec/ADX/Dolby cards shown before the title), when the disc carries it.
            byte[]? bootLogo = null;
            foreach (RetailArchive set in new[] { set0, set1 })
                foreach (string member in new[] { "yajima/ipu_101.ipu", "yajima\\ipu_101.ipu", "ipu_101.ipu" })
                    if (bootLogo == null && set.Contains(member)) bootLogo = set.Read(member);
            if (bootLogo != null)
                WriteAsset(contentDir, "boot_logo", "movie/boot_logo.ipu", bootLogo, assets, assetDigests);

            // Retail title logos (yajima/title.bin Disc 1 + yajima/title2.bin Disc 2): ARX-packed 512x448 PS2 RGBA
            WriteArxTitleLogo(contentDir, set0.Read("yajima/title.bin"), "title_logo", "title/title_logo.png", assets, assetDigests);
            WriteArxTitleLogo(contentDir, set0.Read("yajima/title2.bin"), "title_logo_disc2", "title/title_logo_disc2.png", assets, assetDigests);

            // Retail Story Synopsis artwork (yajima/synopsis/01..22.jpg)
            for (int page = 1; page <= 22; page++)
            {
                string member = $"yajima/synopsis/{page:D2}.jpg";
                if (set0.Contains(member))
                    WriteAsset(contentDir, $"synopsis_{page:D2}", $"synopsis/{page:D2}.jpg", set0.Read(member), assets, assetDigests);
            }

            // Retail title objects sheet (yajima/titleobj.xtx): ARX-packed XTX\0
            byte[] titleObjRaw = ArxArchive.Extract(set0.Read("yajima/titleobj.xtx"));
            var titleObjSheet = new RetailSheet(titleObjRaw, _host.Graphics);
            WritePngAsset(contentDir, "title_objects", "title/titleobj.png",
                titleObjSheet.DecodeRectangle32(0, titleObjRaw), assets, assetDigests);

            // Retail UI font & menu/battle/segment sheets (yosikawa/*.xtx): uncompressed XTX\0
            var fontRaw = set0.Read("yosikawa/font.xtx");
            var fontSheet = new RetailSheet(fontRaw, _host.Graphics);
            WritePngAsset(contentDir, "ui_font", "ui/font.png",
                fontSheet.DecodeRectangle32(0, fontRaw), assets, assetDigests);

            foreach (var (key, archivePath, relOut, psmt8) in new[]
            {
                ("ui_battle", "yosikawa/battle01.xtx", "ui/battle01.png", true),
                ("ui_talk", "omiya/talk01.xtx", "ui/talk01.png", true),
                ("ui_segment", "yosikawa/seg01.xtx", "ui/seg01.png", false),
                ("ui_menu_bg", "yosikawa/bg01.xtx", "ui/bg01.png", false),
                ("ui_menu_obj", "yosikawa/obj01.xtx", "ui/obj01.png", false),
            })
            {
                if (!set0.Contains(archivePath)) continue;
                var raw = set0.Read(archivePath);
                var sheet = new RetailSheet(raw, _host.Graphics);
                var img = psmt8 ? sheet.DecodeStandardPsmt8(_host.Graphics) ?? sheet.DecodeRectangle32(0, raw) : sheet.DecodeRectangle32(0, raw);
                WritePngAsset(contentDir, key, relOut, img, assets, assetDigests);
            }

            var menuStrings = MenuText.Parse(set0.Read("yosikawa/MainMenu.txd"));
            WriteAsset(contentDir, "menu_text", "ui/menutext.json",
                Encoding.UTF8.GetBytes(JsonSerializer.Serialize(menuStrings)), assets, assetDigests);

            progress?.Invoke("Indexing field places and translating SB v1.0 scripts into engine flows...");
            var fieldPaths = new List<string>();
            var scriptPaths = new List<string>();
            foreach (string path in set0.Paths)
            {
                if (FieldManifest.TryParsePlaceId(path, out _)) fieldPaths.Add(path);
                else if (path.EndsWith(".sb", StringComparison.OrdinalIgnoreCase)) scriptPaths.Add(path);
            }
            fieldPaths.Sort(StringComparer.Ordinal);
            scriptPaths.Sort(StringComparer.Ordinal);

            var translatedByPlaceId = new Dictionary<int, string>();
            foreach (string scriptPath in scriptPaths)
            {
                string stem = Path.GetFileNameWithoutExtension(scriptPath);
                string sblPath = $"cf/en/{stem}.sbl";
                byte[]? sblBytes = set0.Contains(sblPath) ? set0.Read(sblPath) : null;
                var binary = ScriptBinary.Parse(set0.Read(scriptPath), sblBytes);

                string assetKey = $"script/field/{stem}";
                string relFile = $"scripts/field/{stem}.flow.json";
                string flowJson = SceneTranslation.Translate(stem, binary);
                WriteAsset(contentDir, assetKey, relFile, Encoding.UTF8.GetBytes(flowJson), assets, assetDigests);
                if (binary.Strings.Length > 0)
                {
                    WriteAsset(contentDir, $"sbl/{stem}", $"scripts/sbl/{stem}.json",
                        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(binary.Strings)), assets, assetDigests);
                }
                if (stem.StartsWith("sc", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(stem[2..], NumberStyles.None, CultureInfo.InvariantCulture, out int placeId))
                {
                    translatedByPlaceId[placeId] = assetKey;
                }
                translatedScriptCount++;
            }

            foreach (string fieldPath in fieldPaths)
            {
                if (!FieldManifest.TryParsePlaceId(fieldPath, out int placeId)) continue;
                var manifestEntry = FieldManifest.Parse(placeId, set0.Read(fieldPath));
                translatedByPlaceId.TryGetValue(placeId, out string? scriptAsset);
                places.Add(new Dictionary<string, object?>
                {
                    ["id"] = manifestEntry.Id,
                    ["map"] = manifestEntry.Map,
                    ["bgm"] = manifestEntry.Bgm,
                    ["script_asset"] = scriptAsset ?? "",
                    ["actors"] = manifestEntry.Actors,
                    ["objects"] = manifestEntry.Objects,
                    ["effects"] = manifestEntry.Effects,
                    ["map_sounds"] = manifestEntry.MapSounds,
                });
            }

            progress?.Invoke("Indexing Disc 1 movie subtitles...");
            subtitleCount += InstallSubtitles(set1, contentDir, assets, assetDigests);
        }

        progress?.Invoke("Verifying Xenosaga Episode II Disc 2 (SLUS-21133)...");
        using (IPS2Disc disc2 = RetailDisc.OpenDisc2(disc2Path))
        {
            var set2 = new RetailArchive(disc2, 2);
            disc2ArchiveCount = set2.Count;
            progress?.Invoke("Indexing Disc 2 movie subtitles...");
            subtitleCount += InstallSubtitles(set2, contentDir, assets, assetDigests);
        }

        var manifest = new Dictionary<string, object?>
        {
            ["schema"] = SchemaVersion,
            ["game"] = "Xenosaga Episode II (US, SLUS-20892 / SLUS-21133)",
            ["content_dir"] = contentDirName,
            ["disc1_path"] = Path.GetFullPath(disc1Path),
            ["disc2_path"] = Path.GetFullPath(disc2Path),
            ["disc1_archive_files"] = disc1ArchiveCount,
            ["disc2_archive_files"] = disc2ArchiveCount,
            ["translated_scripts"] = translatedScriptCount,
            ["subtitle_scripts"] = subtitleCount,
            ["assets"] = assets,
            ["asset_digests"] = assetDigests,
            ["places"] = places,
        };

        string manifestPath = Path.Combine(_root, ManifestFileName);
        string tempPath = manifestPath + ".tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tempPath, manifestPath, overwrite: true);

        progress?.Invoke($"Installation complete: {places.Count} field places, {translatedScriptCount} scripts, {subtitleCount} movie subtitles.");
        return manifest;
    }

    private static int InstallSubtitles(
        RetailArchive set,
        string contentDir,
        Dictionary<string, string> assets,
        Dictionary<string, string> assetDigests)
    {
        int count = 0;
        var paths = new List<string>(set.Paths);
        paths.Sort(StringComparer.Ordinal);

        foreach (string path in paths)
        {
            if (path.StartsWith("movie/en/", StringComparison.OrdinalIgnoreCase) &&
                path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            {
                string stem = Path.GetFileNameWithoutExtension(path);
                WriteAsset(contentDir, $"sub/{stem}", $"subtitles/{stem}.txt", set.Read(path), assets, assetDigests);
                count++;
            }
        }
        return count;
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

    private void WriteArxTitleLogo(
        string contentDir,
        byte[] packed,
        string key,
        string relativePath,
        Dictionary<string, string> assets,
        Dictionary<string, string> digests)
    {
        byte[] titleRaw = ArxArchive.Extract(packed);
        if (titleRaw.Length != TitleWidth * TitleHeight * 4)
            throw new InvalidDataException($"Unexpected unpacked title logo size: {titleRaw.Length}");
        var titleRgba = new byte[titleRaw.Length];
        for (int i = 0; i < titleRaw.Length; i += 4)
        {
            titleRgba[i] = titleRaw[i];
            titleRgba[i + 1] = titleRaw[i + 1];
            titleRgba[i + 2] = titleRaw[i + 2];
            titleRgba[i + 3] = PS2Gs.ExpandAlpha(titleRaw[i + 3]);
        }
        WritePngAsset(contentDir, key, relativePath,
            new RasterImage(TitleWidth, TitleHeight, RasterFormat.Rgba8, titleRgba), assets, digests);
    }

    private void WritePngAsset(
        string contentDir,
        string key,
        string relativePath,
        RasterImage image,
        Dictionary<string, string> assets,
        Dictionary<string, string> digests)
    {
        string fullPath = Path.Combine(contentDir, relativePath);
        string? parent = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        _host.SavePng(image, fullPath);
        assets[key] = relativePath;
        digests[key] = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(fullPath)));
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
