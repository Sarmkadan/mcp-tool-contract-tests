using McpContract.Cli;

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

return await ContractCommand.RunAsync(args, Console.Out, Console.Error, cts.Token);
