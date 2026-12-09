using System.CommandLine;

namespace Nabster.Cli.Commands;

internal sealed class UtilityCommand : Command
{
    public UtilityCommand(MemoCommand memoCommand, RetargetCommand retargetCommand)
        : base("utility", "Utility commands for managing YNAB data.")
    {
        Subcommands.Add(memoCommand);
        Subcommands.Add(retargetCommand);
    }
}
