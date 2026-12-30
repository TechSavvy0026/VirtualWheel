namespace VirtualWheelService;

internal static class Program
{
    private const int ErrorFailedServiceControllerConnect = 1063;

    private static int Main(string[] args)
    {
        if (args.Any(arg => string.Equals(arg, "--service", StringComparison.OrdinalIgnoreCase)))
        {
            ServiceHost.Run();
            return Environment.ExitCode;
        }

        if (args.Any(arg => string.Equals(arg, "--console", StringComparison.OrdinalIgnoreCase)))
        {
            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                cts.Cancel();
            };

            try
            {
                PresenceServer.RunAsync(cts.Token).GetAwaiter().GetResult();
                return 0;
            }
            catch (OperationCanceledException)
            {
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                return 1;
            }
        }

        Console.WriteLine("VirtualWheelService is a Windows service host.");
        Console.WriteLine("Usage: VirtualWheelService.exe --service   (started by the Service Control Manager)");
        Console.WriteLine("       VirtualWheelService.exe --console   (run in the foreground for diagnostics)");
        return ErrorFailedServiceControllerConnect;
    }
}
