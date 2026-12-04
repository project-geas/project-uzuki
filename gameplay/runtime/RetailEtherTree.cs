// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Wol.Games.Saga.Runtime;

/// <summary>
/// The Ether screen's tree (the retail's EtherTree tasks): each character's ethers, from its first ones on the left to
/// their evolutions on the right, each a tile of the menus' second sheet joined to its evolutions by lines. An ether's
/// evolutions are endou/ether/etree.bin's, a character's first ethers the executable's (0x36dd90). The ethers the member
/// has learnt from others stand in rows of four under the tree.
/// </summary>
public sealed class RetailEtherTree
{
    /// <summary>A tile of the tree: its ether, its place in the tree's own units and the ether it evolves from (0 for none).</summary>
    public readonly record struct Tile(int Ether, Vector2 At, int From);

    /// <summary>
    /// The tree's spacing (subPosSet): an evolution stands 57 to the right of its ether; two evolutions 36 above and
    /// below it, three 72 above, level and 72 below, each spread a further 36 for every leaf past the first beneath it.
    /// </summary>
    private const float Across = 57f, Down = 36f;

    /// <summary>The colours of the tree's lines (EtherTreeLineColorGet, 0x4c9ab0): unlit and lit, the GS's own.</summary>
    private static readonly Vector4 Line = new(0x40 / 255f, 0x40 / 255f, 0x40 / 255f, 0x60 / 128f), LitLine = new(0x80 / 255f, 0x80 / 255f, 0x80 / 255f, 1f);

    /// <summary>How far an ether still to be learnt is dimmed (EtherTreeObjectDraw's 0.4).</summary>
    private const float Locked = 0.4f;

    private readonly int[][] _roots, _evolutions;

    public RetailEtherTree(int[][] roots, int[][] evolutions)
    {
        _roots = roots;
        _evolutions = evolutions;
    }

    /// <summary>
    /// The character ether <paramref name="ether"/> belongs to (MenuEtherWhoCheck): Shion's 1 to 16, KOS-MOS's 17 to 26,
    /// chaos's 27 to 36, MOMO's 37 to 48, Jr.'s 49 to 58, the fourth's 59 to 71 and Ziggy's 72 to 79.
    /// </summary>
    public static int Owner(int ether) => ether switch
    {
        >= 1 and <= 16 => 3,
        >= 17 and <= 26 => 2,
        >= 27 and <= 36 => 1,
        >= 37 and <= 48 => 6,
        >= 49 and <= 58 => 7,
        >= 59 and <= 71 => 4,
        >= 72 and <= 79 => 5,
        _ => 0,
    };

    /// <summary>The ethers ether <paramref name="ether"/> evolves into.</summary>
    public IReadOnlyList<int> Evolutions(int ether) => ether >= 1 && ether <= _evolutions.Length ? _evolutions[ether - 1] : Array.Empty<int>();

    private sealed class Node
    {
        public int Ether;
        public Vector2 At;
        public readonly List<Node> Children = new();
    }

    /// <summary>
    /// The tiles of character <paramref name="character"/>'s tree, with the ethers it has learnt from others
    /// (<paramref name="learnt"/> that are not its own) in rows of four 72 apart under the tree's lowest tile.
    /// </summary>
    public IReadOnlyList<Tile> Tiles(int character, IReadOnlyCollection<int> learnt)
    {
        // The nodes in the order the retail makes them, each before its evolutions (sub2ParentChildSet).
        var order = new List<Node>();
        Node Make(int ether, IEnumerable<int> children)
        {
            var node = new Node { Ether = ether };
            order.Add(node);
            foreach (int child in children) node.Children.Add(Make(child, Evolutions(child)));
            return node;
        }
        var top = Make(0, character >= 1 && character <= _roots.Length ? _roots[character - 1] : Array.Empty<int>());

        // Each node's place beside its ether (subPosSet), then the places added up from the top (subPosSet2), then each
        // node of two or three evolutions set midway between its first and last (subPosSet3), in the order made.
        int Place(Node node)
        {
            int leaves = node.Children.Count == 0 ? 1 : 0;
            for (int index = 0; index < node.Children.Count; index++)
            {
                var child = node.Children[index];
                float down = node.Children.Count switch
                {
                    2 => index == 0 ? -Down : Down,
                    3 => (index - 1) * 2 * Down,
                    _ => 0f,
                };
                child.At = new Vector2(Across, down);
                leaves += Place(child);
            }
            if (node.At.Y < 0) node.At.Y -= (leaves - 1) * Down;
            else if (node.At.Y > 0) node.At.Y += (leaves - 1) * Down;
            // MOMO's third first ether stands a step lower.
            if (node == top && character == 6 && node.Children.Count > 2) node.Children[2].At.Y += Down;
            return leaves;
        }
        Place(top);
        void Add(Node node, Vector2 from)
        {
            node.At += from;
            foreach (var child in node.Children) Add(child, node.At);
        }
        Add(top, Vector2.Zero);
        foreach (var node in order)
            if (node.Children.Count is 2 or 3) node.At.Y = node.Children[0].At.Y + (node.Children[^1].At.Y - node.Children[0].At.Y) * 0.5f;

        var parents = new Dictionary<Node, int>();
        foreach (var node in order)
            foreach (var child in node.Children) parents[child] = node.Ether;
        var tiles = order.Where(node => node != top).Select(node => new Tile(node.Ether, node.At, parents.GetValueOrDefault(node))).ToList();

        // The learnt ethers of others (subJoutoPosSet), under the lowest of the tree's last evolutions.
        var lowest = top;
        while (lowest.Children.Count > 0) lowest = lowest.Children[^1];
        int count = 0;
        foreach (int ether in learnt.Where(ether => Owner(ether) != character && Owner(ether) != 0).OrderBy(ether => ether))
        {
            tiles.Add(new Tile(ether, new Vector2(Across + count % 4 * Across, lowest.At.Y + 2 * Down + count / 4 * 2 * Down), 0));
            count++;
        }
        return tiles;
    }

    /// <summary>
    /// Draws character <paramref name="character"/>'s tree with tile <paramref name="view"/> (a point of the tree's own
    /// units) at <paramref name="centre"/> of the 512-by-448 frame: its lines, then its tiles, each in the picture of
    /// its kind (<paramref name="kind"/>: 0 the first, 1 and 2 the second, others the third), dimmed until learnt, and
    /// the cursor's frame round <paramref name="cursor"/>.
    /// </summary>
    public void Draw(RetailMenuScreen screen, int character, IReadOnlyCollection<int> learnt, Func<int, int> kind, Vector2 view, Vector2 centre, int cursor)
    {
        var tiles = Tiles(character, learnt);
        var at = tiles.GroupBy(tile => tile.Ether).ToDictionary(group => group.Key, group => group.First().At);
        Vector2 Seen(Vector2 point) => point - view + centre;

        // Each ether's lines to its evolutions: across to the midpoint, along it to each, and across to each.
        foreach (var group in tiles.Where(tile => tile.From != 0).GroupBy(tile => tile.From))
        {
            if (!at.TryGetValue(group.Key, out var from)) continue;
            var start = Seen(from);
            float middle = start.X + Across / 2f;
            var ends = group.Select(tile => Seen(tile.At)).ToList();
            bool lit = group.Any(tile => learnt.Contains(tile.Ether));
            if (ends.Count == 1) { Level(start, ends[0], lit); continue; }
            Level(start, new Vector2(middle, start.Y), lit);
            foreach (var (end, tile) in ends.Zip(group))
            {
                bool learntChild = learnt.Contains(tile.Ether);
                Upright(new Vector2(middle, start.Y), new Vector2(middle, end.Y), learntChild);
                Level(new Vector2(middle, end.Y), end, learntChild);
            }
        }

        foreach (var tile in tiles)
        {
            var point = Seen(tile.At);
            int picture = kind(tile.Ether) switch { 0 => 0, 1 or 2 => 1, _ => 2 };
            float shade = learnt.Contains(tile.Ether) ? 1f : Locked;
            screen.Quad($"ether_tile_{picture}", point.X - 19, point.Y - 24, 38, 48, new Vector4(shade, shade, shade, 1f));
            if (tile.Ether == cursor) screen.Quad("ether_cursor", point.X - 23, point.Y - 28, 46, 56, Vector4.One);
        }

        void Level(Vector2 from, Vector2 to, bool lit) =>
            screen.Quad("", MathF.Min(from.X, to.X), from.Y, MathF.Abs(to.X - from.X), 1f, lit ? LitLine : Line);
        void Upright(Vector2 from, Vector2 to, bool lit) =>
            screen.Quad("", from.X, MathF.Min(from.Y, to.Y), 1f, MathF.Abs(to.Y - from.Y), lit ? LitLine : Line);
    }

    /// <summary>Where tile <paramref name="ether"/> stands in character <paramref name="character"/>'s tree, if it does.</summary>
    public Vector2? Place(int character, IReadOnlyCollection<int> learnt, int ether) =>
        Tiles(character, learnt).FirstOrDefault(tile => tile.Ether == ether) is { Ether: > 0 } tile ? tile.At : null;
}
