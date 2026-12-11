using McpContract.Cli;

if (CliInfo.TryHandle(args, Console.Out) is { } code)
{
    return code;
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

return await ContractCommand.RunAsync(args, Console.Out, Console.Error, cts.Token);
