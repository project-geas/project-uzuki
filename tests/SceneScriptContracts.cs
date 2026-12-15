// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Linq;
using System.Text.Json;
using Godot;
using Wol.Games.Saga.Runtime;

namespace Wol.Games.Saga.Tests;

/// <summary>
/// Runs the opening's translated scene scripts on the engine's flow runtime, headless, with every movie finishing at
/// once: the placeholder <c>SCE010OP</c> ends straight away in a jump to event 1010; <c>SCE01001</c> waits on movie
/// <c>1001_1</c>, shows its 46 window messages, starts its four threads, and after 5380 ticks of its main path jumps to
/// field scene 210, entrance 1. Argument: <c>--install-root=</c> an installation. The script text is never printed.
/// </summary>
public partial class SceneScriptContracts : Node
{
    private const int Limit = 100_000;

    public override void _Ready()
    {
        try
        {
            var content = RetailContent.OpenFromArgs();
            if (!content.Installed) throw new InvalidOperationException(content.Failure);
            if (content.OpeningScenes.Length != 2) throw new InvalidOperationException($"The opening has two scene scripts, not {content.OpeningScenes.Length}.");

            var (placeholder, movies, messages) = Run(content.OpeningScenes[0], content.SystemFont);
            if (placeholder.Tick != 0 || movies.Length != 0 || messages != 0 || placeholder.Exit != new SceneExit(true, 1010, 0))
                throw new InvalidOperationException($"SCE010OP ends at once in a jump to event 1010, not at tick {placeholder.Tick} to {placeholder.Exit}.");
            if (placeholder.Unpresented.Count != 0) throw new InvalidOperationException("SCE010OP calls only natives the scene carries out.");

            var (scene, played, shown) = Run(content.OpeningScenes[1], content.SystemFont);
            // The production session binds the game state and the stage's natives into the script it runs; every native
            // the opening's scripts call must be one of those bindings, or the opening would fall silent mid-scene.
            var bound = new System.Collections.Generic.Dictionary<string, Action<SceneScript, NativeCall>?>(StringComparer.Ordinal);
            new GameState().Bind(bound);
            new SceneStageState().Bind(bound);
            bound["xeno/util/Runtime.setLocation(III)V"] = static (_, _) => { };
            foreach (var (signature, count) in scene.Unpresented)
                if (!bound.ContainsKey(signature))
                    throw new InvalidOperationException($"SCE01001 calls {signature} x{count}, which no production host binds.");
            // The scene's own flow and the threads it starts; the retail runs a script's thread of its own, and the
            // motion a character plays runs on a thread of its own as well, so the scene holds a thread for each of
            // the motions it names.
            string[] threads = { "SCE01001", "SCE01001.msg_clear_thread", "SCE01001.lightSPL_main", "SCE01001.Timechk_main" };
            if (!scene.Flows.Take(threads.Length).SequenceEqual(threads))
                throw new InvalidOperationException("SCE01001 is its scene flow and its three threads: " + string.Join(", ", scene.Flows));
            if (!scene.Flows.Contains("SCE01001$allCHARA.act5_shion") || !scene.Flows.Contains("SCE01001$allFACE.face5_shion0"))
                throw new InvalidOperationException("SCE01001 runs the motion a character plays on a thread of its own: " + string.Join(", ", scene.Flows));
            if (scene.Flows.Count != 69) throw new InvalidOperationException($"SCE01001 holds 69 flows, not {scene.Flows.Count}.");
            if (!played.SequenceEqual(new[] { (0L, "1001_1") })) throw new InvalidOperationException("SCE01001 starts with movie 1001_1: " + string.Join(", ", played));
            if (shown != 46) throw new InvalidOperationException($"SCE01001 shows 46 window messages, not {shown}.");
            if (scene.Tick != 5380 || scene.Exit != new SceneExit(false, 210, 1))
                throw new InvalidOperationException($"SCE01001 ends after 5380 ticks in a jump to field scene 210, not at tick {scene.Tick} to {scene.Exit}.");

            GD.Print($"SCENE_SCRIPT_CONTRACTS_OK: SCE010OP jumps to event 1010; SCE01001 plays 1001_1, shows {shown} messages and jumps to field 210 after {scene.Tick} ticks; {scene.Unpresented.Count} natives not presented yet");
            GetTree().Quit(0);
        }
        catch (Exception error)
        {
            GD.PrintErr("SCENE_SCRIPT_CONTRACTS_FAILED: " + error.ToString());
            GetTree().Quit(1);
        }
    }

    /// <summary>Runs a scene to its end: each tick, a waiting movie finishes, else the clock advances.</summary>
    private static (SceneScript Scene, (long Tick, string Name)[] Movies, int Messages) Run(string translation, RetailFontMetrics font)
    {
        using var document = JsonDocument.Parse(translation);
        var scene = new SceneScript(document.RootElement);
        var movies = new System.Collections.Generic.List<(long, string)>();
        int messages = 0;
        string shown = "";
        scene.Start();
        while (!scene.Ended)
        {
            if (scene.Tick > Limit) throw new InvalidOperationException($"{scene.Scene} has not ended after {Limit} ticks.");
            if (scene.Movie is { } movie) { movies.Add((scene.Tick, movie.Name)); scene.Finished(); }
            else scene.Advance();
            if (scene.Message != shown)
            {
                if (scene.Message.Length > 0)
                {
                    messages++;
                    var lines = MessageLayout.Layout(scene.Message, font);
                    if (lines.Count == 0 || lines.Count > MessageLayout.DefaultLines)
                        throw new InvalidOperationException($"{scene.Scene} message #{messages} laid out to {lines.Count} lines.");
                    foreach (var line in lines)
                        if (line.Width > MessageLayout.DefaultWidth)
                            throw new InvalidOperationException($"{scene.Scene} message #{messages} line width {line.Width} exceeds {MessageLayout.DefaultWidth}.");
                }
                shown = scene.Message;
            }
        }
        return (scene, movies.ToArray(), messages);
    }
}
