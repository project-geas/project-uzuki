// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;

namespace Wol.Games.Saga.Runtime;

/// <summary>
/// The field's window: the message it shows, the key it waits for and the signal the player gives it.
/// </summary>
/// <remarks>
/// <para>
/// The retail shows a message a page at a time. A message is a list of lines and the lines carry the retail's own
/// codes: <c>/[label(name)]</c> names the speaker, <c>/[waitkey(n)]</c> ends the page and makes the window wait for
/// the key <c>n</c> — sixty-four for the button the player presses, one for any key at all — <c>/[clear()]</c>
/// empties the window, <c>/[close()]</c> ends the message and <c>/[color(0xrrggbb)]</c> colours the letters after it
/// (MIF2_color). The window keeps the text it has been given until it
/// is cleared, so a message of several pages shows them one after the other.
/// </para>
/// <para>
/// The window is given its message a piece at a time: the script prints a message and the window shows it until it
/// comes to a page that waits, and the lines of the next message wait their turn until the player has gone on.
/// </para>
/// <para>
/// The player pressing the key a page waits for gives the window its signal, and the signal is the key the page
/// waited for: sixty-four when the page waits for the button, one when it waits for any key. The script reads the
/// signal with <c>Window.getSignal</c>, which takes it away as it reads it, so a page that waits for any key leaves
/// the script waiting and the page that waits for the button lets it go on.
/// </para>
/// </remarks>
public sealed class FieldWindow
{
    /// <summary>The retail's button: the key the player presses to go on.</summary>
    public const int ConfirmKey = 64;

    /// <summary>The retail's "any key at all".</summary>
    public const int AnyKey = 1;

    /// <summary>One page of a message: the speaker it names, the text it shows and the key it waited for.</summary>
    /// <param name="Speaker">The speaker of the page, as the retail's label code names it.</param>
    /// <param name="Lines">The lines of text the page showed.</param>
    /// <param name="Key">The key the page waited for.</param>
    public sealed record Page(string Speaker, IReadOnlyList<string> Lines, int Key);

    /// <summary>One part of a line of a message: either text or one of the retail's own codes.</summary>
    /// <param name="Kind">The name of the code, empty for text.</param>
    /// <param name="Text">The text of the part, or the name the code carries.</param>
    /// <param name="Number">The number the code carries.</param>
    private readonly record struct Part(string Kind, string Text, int Number);

    /// <summary>The parts of the message the window has been given and has not shown yet.</summary>
    private readonly Queue<Part> _queue = new();

    /// <summary>The lines the window shows now.</summary>
    private readonly List<string> _buffer = new();

    /// <summary>Whether the current input line has already appended text to the last entry of <see cref="_buffer"/>.</summary>
    private bool _lineOpen;

    /// <summary>The colour codes given before the line they colour has any text, which go in front of its text.</summary>
    private string _colours = "";

    /// <summary>The pages the window has shown, for the checks.</summary>
    private readonly List<Page> _pages = new();

    /// <summary>The speaker of the message the window shows.</summary>
    private string _speaker = "";

    /// <summary>The key the window waits for; zero when it waits for none.</summary>
    private int _wait;

    /// <summary>Whether the message has ended.</summary>
    private bool _ended;

    /// <summary>The signal the player gave the window, as the retail numbers them.</summary>
    public int Signal { get; private set; }

    /// <summary>The speaker of the message the window shows, as the retail's label code names it.</summary>
    public string Speaker => _speaker;

    /// <summary>The text the window shows now, without its colours.</summary>
    public string Text => string.Join("\n", _buffer.ConvertAll(Plain));

    /// <summary>The text the window shows now with the colour codes that colour its letters, as the window draws it.</summary>
    public string Lettering => string.Join("\n", _buffer);

    /// <summary>Whether the window waits for the player, as the retail's wait code asks it to.</summary>
    public bool Waiting => _wait != 0;

    /// <summary>Whether the window shows a message.</summary>
    public bool Open => _buffer.Count > 0 || _wait != 0;

    /// <summary>The pages the window has shown, for the checks.</summary>
    public IReadOnlyList<Page> Pages => _pages;

    /// <summary>Where the window draws itself, as the retail's window names the place.</summary>
    public float X { get; set; }

    /// <summary>Where the window draws itself, as the retail's window names the place.</summary>
    public float Y { get; set; }

    /// <summary>How wide the window draws itself, as the retail's window names the width.</summary>
    public float Width { get; set; }

    /// <summary>How high the window draws itself, as the retail's window names the height.</summary>
    public float Height { get; set; }

    /// <summary>
    /// Shows a message: the lines the script names, with the retail's own codes in them. The window shows the text
    /// it has been given until it comes to a page that waits for the player.
    /// </summary>
    /// <param name="lines">The lines of the message.</param>
    public void Print(IEnumerable<string> lines)
    {
        foreach (string line in lines)
        {
            // A string's own line end is the line's end, not one more: place 210's "\n" is a single blank line, and
            // its "Virtual Tutorial\n" stands on the second (the longplay, 811 s).
            bool ended = line.EndsWith('\n');
            foreach (Part part in Parts(ended ? line[..^1] : line)) _queue.Enqueue(part);
            _queue.Enqueue(new Part(ended ? "newline" : "eol", "", 0));
        }
        if (_ended) _ended = false;
        Take();
    }

    /// <summary>
    /// Empties the window, as the retail's own clear code does. The window is emptied when it comes to the code,
    /// which is when the player has gone on to it.
    /// </summary>
    public void Clear() => Print(new[] { "/[clear()]" });

    /// <summary>Closes the window, as the retail's own close code does.</summary>
    public void Close() => Print(new[] { "/[close()]" });

    /// <summary>
    /// The player presses a key: the window goes on to the next page when the key is the one the page waits for, and
    /// it gives the script its signal, which is the key the page waited for.
    /// </summary>
    /// <param name="key">The key the player pressed, as the retail numbers the keys.</param>
    public void Press(int key)
    {
        if (_wait == 0) return;
        // A page that waits for any key at all goes on with any key; a page that waits for the button waits for it.
        if (_wait != AnyKey && _wait != key) return;
        Signal = _wait;
        _wait = 0;
        Take();
    }

    /// <summary>
    /// Takes the signal the player gave the window, as the retail's own getter does: it reads the signal and takes
    /// it away, so that the script reads it once.
    /// </summary>
    public int TakeSignal()
    {
        int signal = Signal;
        Signal = 0;
        return signal;
    }

    /// <summary>Gives the window a signal, as the retail's own setter does.</summary>
    /// <param name="signal">The signal the window holds.</param>
    public void GiveSignal(int signal) => Signal = signal;

    /// <summary>
    /// Shows as much of the message as the window can: it takes the parts it has been given until it comes to a
    /// page that waits for the player or to the end of the message.
    /// </summary>
    private void Take()
    {
        while (_queue.Count > 0)
        {
            Part part = _queue.Dequeue();
            switch (part.Kind)
            {
                case "label": _speaker = part.Text; break;
                case "waitkey":
                    _lineOpen = false;
                    _wait = part.Number;
                    _pages.Add(new Page(_speaker, _buffer.ConvertAll(Plain), part.Number));
                    return;
                case "clear": _buffer.Clear(); _speaker = ""; _lineOpen = false; _colours = ""; break;
                case "close": _ended = true; _buffer.Clear(); _speaker = ""; _lineOpen = false; _colours = ""; _queue.Clear(); return;
                case "color":
                    if (_lineOpen && _buffer.Count > 0) _buffer[^1] += $"/[color({part.Text})]";
                    else _colours += $"/[color({part.Text})]";
                    break;
                case "eol": _lineOpen = false; break;
                case "newline":
                    if (!_lineOpen) _buffer.Add("");
                    _lineOpen = false;
                    break;
                case "":
                    if (part.Text.Length == 0) break;
                    if (_lineOpen && _buffer.Count > 0) _buffer[^1] += part.Text;
                    else { _buffer.Add(_colours + part.Text); _lineOpen = true; }
                    _colours = "";
                    break;
                default: break;
            }
        }
    }

    /// <summary>A line of the window without its colour codes.</summary>
    private static string Plain(string line)
    {
        int at;
        while ((at = line.IndexOf("/[color(", StringComparison.Ordinal)) >= 0 && line.IndexOf(']', at) is var end and > 0)
            line = line.Remove(at, end - at + 1);
        return line;
    }

    /// <summary>
    /// The parts of a line of a message: its text and the retail's own codes. A code is written between a slash and
    /// a bracket, and it carries a name and, between brackets, its argument.
    /// </summary>
    /// <param name="line">The line of the message.</param>
    private static IEnumerable<Part> Parts(string line)
    {
        int at = 0;
        while (at < line.Length)
        {
            int open = line.IndexOf("/[", at, StringComparison.Ordinal);
            if (open < 0) { yield return new Part("", line[at..], 0); yield break; }
            if (open > at) yield return new Part("", line[at..open], 0);
            int close = line.IndexOf(']', open);
            if (close < 0) { yield return new Part("", line[open..], 0); yield break; }
            yield return Code(line[(open + 2)..close]);
            at = close + 1;
        }
    }

    /// <summary>
    /// One of the retail's own codes: its name and the number it carries. A code that carries no number has none.
    /// </summary>
    /// <param name="body">The code, without its brackets.</param>
    private static Part Code(string body)
    {
        int open = body.IndexOf('(');
        if (open < 0) return new Part(body.Trim(), "", 0);
        int close = body.LastIndexOf(')');
        string argument = (close > open ? body[(open + 1)..close] : body[(open + 1)..]).Trim();
        return new Part(body[..open].Trim(), argument, Number(argument));
    }

    /// <summary>The number a code carries, as the retail writes it: in decimal, or in hexadecimal after an "0x".</summary>
    /// <param name="argument">The argument of the code.</param>
    private static int Number(string argument)
    {
        argument = argument.Trim();
        if (argument.Length == 0) return 0;
        if (argument.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return int.TryParse(argument[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int hex) ? hex : 0;
        return int.TryParse(argument, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : 0;
    }
}
