// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Numerics;
using Wol.Engine.Imaging;
using Wol.Engine.World;
using Wol.Games.Saga.Installation;

namespace Wol.Games.Saga.Runtime;

/// <summary>
/// A camera's fog as a script's <c>Camera.setFog</c> sets it: a colour, the distances it runs between and how thick it
/// is at each. The retail turns the two densities into a per-vertex fog value of the form a + b/z, so the fog thickens
/// fastest just past <see cref="Near"/> and reaches <see cref="FarDensity"/> at <see cref="Far"/>; the VU clamps the
/// value between the two densities (_CurRotTransPersFog: MAX by the far value, MINI by the near one), so it grows no
/// thicker beyond: place 241's (no fog at 12, half at 18) leaves its far walls a grey halfway to white (longplay 2066 s).
/// </summary>
/// <param name="Colour">The fog's colour, each channel from 0 to 1.</param>
/// <param name="Near">The distance the near density holds at.</param>
/// <param name="Far">The distance the far density holds at.</param>
/// <param name="NearDensity">How much of the fog's colour covers a point at <see cref="Near"/>, from 0 to 1.</param>
/// <param name="FarDensity">How much covers a point at <see cref="Far"/>.</param>
public readonly record struct RetailFog(Vector4 Colour, float Near, float Far, float NearDensity, float FarDensity)
{
    /// <summary>The fog of a <c>Camera.setFog(camera, near, far, nearDensity, farDensity, red, green, blue, alpha)</c> call.</summary>
    public static RetailFog Of(NativeCall call) => new(
        new Vector4(call.Ints[1] / 255f, call.Ints[2] / 255f, call.Ints[3] / 255f, call.Ints[4] / 255f),
        call.Floats[0], call.Floats[1], Math.Clamp(call.Floats[2], 0f, 1f), Math.Clamp(call.Floats[3], 0f, 1f));

    /// <summary>Whether the fog covers anything: it has a span and a density somewhere.</summary>
    public bool Shown => Far > Near && Near > 0f && (NearDensity > 0.001f || FarDensity > 0.001f);

    /// <summary>How much of the fog's colour covers a point <paramref name="distance"/> away.</summary>
    public float Density(float distance)
    {
        // The share of the scene left, 1 − density, runs as a + b/z through the two points the script names.
        float b = Near * Far * (FarDensity - NearDensity) / (Far - Near);
        float a = 1f - NearDensity - b / Near;
        return Math.Clamp(1f - a - b / MathF.Max(distance, 0.001f), MathF.Min(NearDensity, FarDensity), MathF.Max(NearDensity, FarDensity));
    }

    /// <summary>
    /// The value a map's pictures typically show, from 0 to 1: each surface's texels times its vertex colours, as the
    /// GS multiplies them, averaged over the map's vertices.
    /// </summary>
    /// <param name="surfaces">The map's surfaces.</param>
    /// <param name="picture">The picture a surface's texture name draws, or null.</param>
    public static float Shade(IEnumerable<RetailModel.Surface> surfaces, Func<string, RasterImage?> picture)
    {
        double total = 0; long count = 0;
        var texels = new Dictionary<string, float>(StringComparer.Ordinal);
        foreach (var surface in surfaces)
        {
            if (surface.Colors.Count == 0) continue;
            if (!texels.TryGetValue(surface.TextureName, out float texel))
            {
                texel = 1f;
                if (surface.TextureName.Length > 0 && picture(surface.TextureName) is { Format: RasterFormat.Rgba8 } image && image.Pixels.Length >= 4)
                {
                    long sum = 0; int pixels = image.Pixels.Length / 4;
                    for (int i = 0; i < pixels; i++) sum += image.Pixels[i * 4] + image.Pixels[i * 4 + 1] + image.Pixels[i * 4 + 2];
                    texel = sum / (pixels * 3f * 255f);
                }
                texels[surface.TextureName] = texel;
            }
            foreach (var colour in surface.Colors) total += Math.Clamp(texel * (colour.R + colour.G + colour.B) / 3f, 0f, 1f);
            count += surface.Colors.Count;
        }
        return count > 0 ? (float)(total / count) : 0.5f;
    }

    /// <summary>
    /// Sets the fog on the scene: on the unshaded surfaces as the GS mixes it, and on the rest with the engine's eased rise
    /// fitted to the retail's. The GS mixes the fog into the
    /// values the screen shows, and the engine mixes in linear light, where the same share whitens a dark map far
    /// more (place 250's rooms vanished into it); the share the engine is given is the one that shows the retail's
    /// mix on a picture of the map's typical <paramref name="shade"/>. It begins where the retail's begins, rises to
    /// the most it ever covers, and takes the end and curve that follow it best.
    /// </summary>
    /// <param name="field">The scene the fog is set on.</param>
    /// <param name="shade">The value the fogged map's pictures typically show, from 0 to 1 (<see cref="Shade"/>).</param>
    public void Apply(IPortableFieldPresentation field, float shade = 0.5f)
    {
        if (!Shown)
        {
            field.SetDepthFog(new Rgba32(0, 0, 0, 255), 100000f, 200000f, affectBackground: false);
            field.SetDisplayFog(new Rgba32(0, 0, 0, 255), 0f, 0f, 0f, 0f);
            return;
        }
        var colour = new Rgba32((byte)Math.Clamp(Colour.X * 255f + 0.5f, 0f, 255f), (byte)Math.Clamp(Colour.Y * 255f + 0.5f, 0f, 255f),
            (byte)Math.Clamp(Colour.Z * 255f + 0.5f, 0f, 255f), 255);
        // The map's unshaded surfaces take the fog as the GS mixes it, exactly; the lit ones keep the fitted depth fog.
        field.SetDisplayFog(colour, Near, Far, NearDensity, FarDensity);
        float b = Near * Far * (FarDensity - NearDensity) / (Far - Near);
        float a = 1f - NearDensity - b / Near;
        if (b <= 0f)
        {
            // A fog no thicker far off than near covers everything at its nearer density.
            field.SetDepthFog(colour, 0f, 0.001f, affectBackground: false, strength: Math.Clamp(1f - a - b / Near, 0f, 1f));
            return;
        }
        float begin = a < 1f ? MathF.Max(0f, b / (1f - a)) : Near;
        // The linear share that shows a display share on the typical picture.
        float fogShown = (Colour.X + Colour.Y + Colour.Z) / 3f, under = Linear(shade), over = Linear(fogShown);
        float Share(float shown) => MathF.Abs(over - under) < 0.001f ? shown
            : Math.Clamp((Linear(shade + shown * (fogShown - shade)) - under) / (over - under), 0f, 1f);
        float strength = Share(MathF.Max(NearDensity, FarDensity));
        // The engine's fog rises as strength × smoothstep(begin, end, z)^curve; its end and curve are the ones that
        // follow the retail's best from where it begins to four times its far distance, where the camera looks.
        float reach = MathF.Max(Far * 4f, begin + 1f);
        float end = reach, curve = 1f, best = float.PositiveInfinity;
        for (int e = 1; e <= 40; e++)
        {
            float tryEnd = begin + (reach * 2f - begin) * e / 40f;
            for (int c = 1; c <= 60; c++)
            {
                float tryCurve = c * 0.05f;
                float error = 0f;
                for (int k = 1; k <= 48; k++)
                {
                    float z = begin + (reach - begin) * k / 48f;
                    float t = Math.Clamp((z - begin) / (tryEnd - begin), 0f, 1f);
                    float eased = t * t * (3f - 2f * t);
                    float d = strength * MathF.Pow(eased, tryCurve) - Share(Density(z));
                    error += d * d;
                }
                if (error < best) { best = error; end = tryEnd; curve = tryCurve; }
            }
        }
        field.SetDepthFog(colour, begin, end, affectBackground: false, strength: strength, curve: curve);
    }

    /// <summary>The linear light a shown value stands for.</summary>
    private static float Linear(float shown)
    {
        shown = Math.Clamp(shown, 0f, 1f);
        return shown <= 0.04045f ? shown / 12.92f : MathF.Pow((shown + 0.055f) / 1.055f, 2.4f);
    }
}
