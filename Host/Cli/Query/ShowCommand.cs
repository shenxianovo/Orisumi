using System.CommandLine;
using Orisumi.Core;
using Orisumi.Query;

namespace Orisumi.Cli;

internal static class ShowCommand
{
    internal static Command Create(Option<string?> store, JsonOutput output)
    {
        var refs = new Argument<string[]>("ref") { Arity = ArgumentArity.OneOrMore };
        var command = new Command("show", "按来源/流/序号读取原始行，输出 JSON Lines。") { refs };
        command.SetAction(result =>
        {
            var location = new Store(result.GetValue(store) ?? Instance.DefaultRoot());
            return FactQuery.Write(output, location, result.GetRequiredValue(refs)) ? 0 : 1;
        });
        return command;
    }
}
