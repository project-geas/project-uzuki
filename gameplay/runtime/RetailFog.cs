// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Numerics;
using Wol.Engine.Imaging;
using Wol.Engine.World;

namespace Wol.Games.Saga.Runtime;

/// <summary>
/// A camera's fog as a script's <c>Camera.setFog</c> sets it: a colour, the distances it runs between and how thick it
/// is at each. The retail turns the two densities into a per-vertex fog value of the form a + b/z, so the fog thickens
/// fastest just past <see cref="Near"/>, reaches <see cref="FarDensity"/> at <see cref="Far"/> and keeps thickening
/// beyond it; place 210's (no fog at 12, half at 18) covers the floor fully 36 away.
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
        return Math.Clamp(1f - a - b / MathF.Max(distance, 0.001f), 0f, 1f);
    }

    /// <summary>
    /// Sets the fog on the scene, with the engine's eased rise fitted to the retail's: it begins where the retail's
    /// begins, ends where it is fullest, and is shaped to match it a quarter of the way along.
    /// </summary>
    public void Apply(IPortableFieldPresentation field)
    {
        if (!Shown)
        {
            field.SetDepthFog(new Rgba32(0, 0, 0, 255), 100000f, 200000f, affectBackground: false);
            return;
        }
        var colour = new Rgba32((byte)Math.Clamp(Colour.X * 255f + 0.5f, 0f, 255f), (byte)Math.Clamp(Colour.Y * 255f + 0.5f, 0f, 255f),
            (byte)Math.Clamp(Colour.Z * 255f + 0.5f, 0f, 255f), 255);
        float b = Near * Far * (FarDensity - NearDensity) / (Far - Near);
        float a = 1f - NearDensity - b / Near;
        if (b <= 0f)
        {
            // A fog no thicker far off than near covers everything at its nearer density.
            field.SetDepthFog(colour, 0f, 0.001f, affectBackground: false, strength: Math.Clamp(1f - a - b / Near, 0f, 1f));
            return;
        }
        float begin = a < 1f ? MathF.Max(0f, b / (1f - a)) : Near;
        float strength = Math.Clamp(1f - a, 0f, 1f);
        // A fog that never covers everything reaches nineteen-twentieths of its fullest at its end.
        float end = a <= 0f ? b / -a : b / (0.05f * MathF.Max(1f - a, 0.001f));
        if (end <= begin + 0.001f) end = begin + 0.001f;
        float quarter = begin + (end - begin) * 0.25f;
        float share = Math.Clamp(Density(quarter) / MathF.Max(strength, 0.001f), 0.001f, 0.999f);
        // The engine eases with smoothstep, 0.15625 a quarter of the way along.
        float curve = Math.Clamp(MathF.Log(share) / MathF.Log(0.15625f), 0.05f, 4f);
        field.SetDepthFog(colour, begin, end, affectBackground: false, strength: strength, curve: curve);
    }
}
