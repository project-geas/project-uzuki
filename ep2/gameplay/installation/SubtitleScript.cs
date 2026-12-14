// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Wol.Games.Saga2.Installation;

/// <summary>One timed subtitle cue parsed from a retail <c>movie/en/sNNNNNN.txt</c> movie subtitle script.</summary>
public readonly record struct SubtitleCue(double StartSeconds, double EndSeconds, string Text);

/// <summary>
/// Parses retail movie subtitle files (<c>movie/en/sNNNNNN.txt</c>): <c>;</c> comment lines, <c>MM:SS:FF</c>
/// timecodes (30fps) with optional <c>+MM:SS:FF</c> relative clear durations, <c>\n</c> line breaks, and
/// <c>$...;</c> styling directives.
/// </summary>
public sealed class SubtitleScript
{
    public IReadOnlyList<SubtitleCue> Cues { get; }

    private SubtitleScript(List<SubtitleCue> cues) => Cues = cues;

    public static SubtitleScript Parse(byte[] raw) => Parse(Encoding.Latin1.GetString(raw));

    public static SubtitleScript Parse(string text)
    {
        var cues = new List<SubtitleCue>();
        double pendingStart = -1;
        string? pendingText = null;

        using var reader = new StringReader(text);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith(';')) continue;
            if (string.Equals(trimmed, "end", StringComparison.OrdinalIgnoreCase)) break;

            int tab = trimmed.IndexOf('\t');
            string timePart = tab >= 0 ? trimmed[..tab].Trim() : trimmed;
            string bodyPart = tab >= 0
                ? StripDirectives(trimmed[(tab + 1)..])
                    .Replace("\\n", "\n", StringComparison.Ordinal)
                    .Replace("\u00a1\u00bd", "—", StringComparison.Ordinal)
                    .Trim()
                : "";

            bool relative = timePart.StartsWith('+');
            if (!TryParseTimecode(relative ? timePart[1..] : timePart, out double seconds))
                continue;

            double timestamp = relative && pendingStart >= 0 ? pendingStart + seconds : seconds;

            if (pendingText != null)
            {
                double endTime = Math.Max(pendingStart, timestamp);
                cues.Add(new SubtitleCue(pendingStart, endTime, pendingText));
                pendingText = null;
                pendingStart = -1;
            }

            if (bodyPart.Length > 0)
            {
                pendingStart = timestamp;
                pendingText = bodyPart;
            }
        }

        if (pendingText != null)
            cues.Add(new SubtitleCue(pendingStart, pendingStart + 4.0, pendingText));

        return new SubtitleScript(cues);
    }

    public string TextAt(double seconds)
    {
        for (int i = 0; i < Cues.Count; i++)
        {
            var cue = Cues[i];
            if (seconds >= cue.StartSeconds && seconds < cue.EndSeconds)
                return cue.Text;
        }
        return "";
    }

    private static bool TryParseTimecode(string value, out double seconds)
    {
        seconds = 0;
        var parts = value.Split(':');
        if (parts.Length != 3) return false;
        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int minutes)) return false;
        if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int secs)) return false;
        if (!int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out int frames)) return false;
        seconds = minutes * 60.0 + secs + frames / 30.0;
        return true;
    }

    private static string StripDirectives(string text)
    {
        var sb = new StringBuilder(text.Length);
        int i = 0;
        while (i < text.Length)
        {
            if (text[i] == '$')
            {
                int semi = text.IndexOf(';', i + 1);
                if (semi >= 0)
                {
                    i = semi + 1;
                    continue;
                }
            }
            sb.Append(text[i++]);
        }
        return sb.ToString();
    }
}
