using System;
using System.Security.Principal;
using Tempo.Services;
using Tempo.Services.Elevation;

// Standalone minimal elevated helper executable.
// BCL + Tempo.Elevation.Core only — zero WPF/UI, zero arbitrary commands,
// zero free file or registry paths.
internal static class Program
{
    private static int Main(string[] args)
    {
        if (!IsAdministrator())
            return 10;

        if (!BatchHelperValidation.HasValidArgumentCount(args))
            return 11;

        if (args[0].Equals("--init-batch-channel", StringComparison.OrdinalIgnoreCase))
            return BatchElevatedRunner.RunInitChannel();

        if (!ElevatedIpcChannel.TryParseCorrelationId(args[1], out Guid planId))
            return 12;

        var restorePointService = new Win32RestorePointService();
        var options = new BatchRunnerOptions(
            Handlers: ProductionBatchHandlers.CreateRegistry(restorePointService),
            RestorePoints: restorePointService);
        return BatchElevatedRunner.Run(planId, args[2], options);
    }

    private static bool IsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }
}
