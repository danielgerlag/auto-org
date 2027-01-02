using AutoOrg.Cli;

if (args is ["--handoff-v1", .. var workerArgs])
    return await HandoffWorker.RunAsync(workerArgs);

if (args is [CertificationWorker.Command])
    return await CertificationWorker.RunAsync();

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

return await AorgCliRunner.RunAsync(args, Console.Out, Console.Error, cts.Token);
