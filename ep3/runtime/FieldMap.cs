// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using Godot;
using Wol.Engine.Install;
using Wol.Games.Saga3.Installation;

namespace Wol.Games.Saga3.Runtime;

/// <summary>
/// Thin Godot host presenter building a 3D <see cref="Node3D"/> mesh hierarchy from a decoded <see cref="RetailModel"/>
/// and optional <see cref="RetailTxy"/> texture bank via <see cref="IPs2GraphicsLayout"/>.
/// </summary>
public static class FieldMap
{
    /// <summary>Retail PS2 map, walkmesh (.id), and character coordinates are already in 1:1 meters.</summary>
    public const float WorldScale = 1.0f;

    public static Node3D BuildNode(RetailModel model, byte[]? txyBytes = null, IPs2GraphicsLayout? layout = null)
    {
        var root = new Node3D { Name = string.IsNullOrEmpty(model.Name) ? "FieldMap" : model.Name };
        var bankVrams = Array.Empty<byte[]>();
        if (txyBytes != null && txyBytes.Length >= 0x20 && layout != null)
        {
            var txy = RetailTxy.Parse(txyBytes);
            bankVrams = new byte[txy.Banks.Length][];
            for (int b = 0; b < txy.Banks.Length; b++)
                bankVrams[b] = txy.UploadBankToGs(txyBytes, b, layout, b > 0 ? bankVrams[0] : null);
        }

        var textureCache = new Dictionary<(int Bank, ulong Tex0, int BlendKind), StandardMaterial3D>();
        var fallbackMaterial = new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            Roughness = 0.85f,
        };

        int surfaceIdx = 0;
        foreach (var surface in model.Surfaces)
        {
            if (surface.Vertices.Length == 0 || surface.Indices.Length == 0) continue;

            var positions = new Vector3[surface.Vertices.Length];
            var normals = new Vector3[surface.Vertices.Length];
            var uvs = new Vector2[surface.Vertices.Length];
            var colors = new Color[surface.Vertices.Length];

            for (int i = 0; i < surface.Vertices.Length; i++)
            {
                var v = surface.Vertices[i];
                positions[i] = new Vector3(v.Position.X * WorldScale, v.Position.Y * WorldScale, v.Position.Z * WorldScale);
                var n = new Vector3(v.Normal.X, v.Normal.Y, v.Normal.Z);
                normals[i] = n.LengthSquared() > 1e-6f ? n.Normalized() : Vector3.Up;
                uvs[i] = new Vector2(v.Uv.X, v.Uv.Y);

                byte r = (byte)(v.ColorRgba & 0xff);
                byte g = (byte)((v.ColorRgba >> 8) & 0xff);
                byte b = (byte)((v.ColorRgba >> 16) & 0xff);
                byte a = (byte)((v.ColorRgba >> 24) & 0xff);
                // PS2 GS vertex lighting uses 0x80 as 1.0 in linear gamma; balance for Godot Forward+
                float rf = Math.Min(1f, MathF.Pow(Math.Max(0.12f, r / 128f), 0.72f));
                float gf = Math.Min(1f, MathF.Pow(Math.Max(0.12f, g / 128f), 0.72f));
                float bf = Math.Min(1f, MathF.Pow(Math.Max(0.12f, b / 128f), 0.72f));
                colors[i] = new Color(rf, gf, bf, Math.Min(1f, a / 128f));
            }

            var arrays = new Godot.Collections.Array();
            arrays.Resize((int)Mesh.ArrayType.Max);
            arrays[(int)Mesh.ArrayType.Vertex] = positions;
            arrays[(int)Mesh.ArrayType.Normal] = normals;
            arrays[(int)Mesh.ArrayType.TexUV] = uvs;
            arrays[(int)Mesh.ArrayType.Color] = colors;
            arrays[(int)Mesh.ArrayType.Index] = surface.Indices;

            var mesh = new ArrayMesh();
            mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);

            string matLower = surface.MaterialName.ToLowerInvariant();
            int blendKind = (matLower.Contains("kasan") || matLower.Contains("light") || matLower.Contains("hikari")) ? 1
                : (matLower.Contains("glass") || matLower.Contains("kage")) ? 2 : 0;

            StandardMaterial3D surfaceMat = fallbackMaterial;
            if (bankVrams.Length > 0 && layout != null && surface.Tex0 != 0)
            {
                int bankIdx = surface.TextureBank >= 0 && surface.TextureBank < bankVrams.Length ? surface.TextureBank : 0;
                var cacheKey = (bankIdx, surface.Tex0, blendKind);
                if (!textureCache.TryGetValue(cacheKey, out var cached))
                {
                    var raster = RetailTxy.DecodeTex0(bankVrams[bankIdx], layout, surface.Tex0)
                        ?? (bankIdx != 0 ? RetailTxy.DecodeTex0(bankVrams[0], layout, surface.Tex0) : null);
                    if (raster is { } decoded)
                    {
                        bool hasCutout = false;
                        for (int p = 3; p < decoded.Pixels.Length; p += 16)
                        {
                            if (decoded.Pixels[p] < 32) { hasCutout = true; break; }
                        }
                        var img = Image.CreateFromData(decoded.Width, decoded.Height, false, Image.Format.Rgba8, decoded.Pixels);
                        cached = new StandardMaterial3D
                        {
                            AlbedoTexture = ImageTexture.CreateFromImage(img),
                            VertexColorUseAsAlbedo = true,
                            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
                            Transparency = blendKind != 0
                                ? BaseMaterial3D.TransparencyEnum.Alpha
                                : (hasCutout ? BaseMaterial3D.TransparencyEnum.AlphaScissor : BaseMaterial3D.TransparencyEnum.Disabled),
                            AlphaScissorThreshold = 0.1f,
                            BlendMode = blendKind == 1 ? BaseMaterial3D.BlendModeEnum.Add : BaseMaterial3D.BlendModeEnum.Mix,
                            DepthDrawMode = blendKind == 0 ? BaseMaterial3D.DepthDrawModeEnum.OpaqueOnly : BaseMaterial3D.DepthDrawModeEnum.Disabled,
                            Roughness = 0.85f,
                        };
                    }
                    else
                    {
                        cached = fallbackMaterial;
                    }
                    textureCache[cacheKey] = cached;
                }
                surfaceMat = cached;
            }

            mesh.SurfaceSetMaterial(0, surfaceMat);
            root.AddChild(new MeshInstance3D
            {
                Name = $"Mesh_{surface.MeshIndex}_{surfaceIdx++}",
                Mesh = mesh,
            });
        }

        return root;
    }
}
