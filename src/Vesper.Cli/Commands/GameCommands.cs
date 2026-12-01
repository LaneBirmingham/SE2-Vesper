using Vesper.Cli.Args;
using Vesper.Core.Game;
using Vesper.Core.Json;

namespace Vesper.Cli.Commands;

/// <summary><c>vesper game</c>: is Space Engineers 2 running, and which world does it have loaded.</summary>
internal static class GameCommands
{
    public static void Register(SubParsers sub) =>
        Cli.Command(sub, "game", Game, "is Space Engineers 2 running, and which world does it have loaded", target: false);

    static void Game(ArgValues a, Cli cli)
    {
        var ss = Running.Sessions();
        var data = ss.Select(s => (object?)new JsonDict
        {
            ["pid"] = s.Pid is { } pid ? (long)pid : null,
            ["state"] = s.State,
            ["worlds"] = Py.List(s.Worlds.Order(StringComparer.Ordinal)),
            ["log"] = s.Log,
        }).ToList();
        var text = string.Join("\n", ss.Select(s => s.Describe()));
        cli.Emit(data, text.Length > 0 ? text : "Space Engineers 2 is not running");
    }
}
