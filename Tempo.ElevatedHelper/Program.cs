using System;
using System.Security.Principal;
using Tempo.Services;
using Tempo.Services.Elevation;

// Slice 12: the only elevated image. BCL + Elevation.Core only —
// no WPF, no sensors, no UI. Fixed argument shapes, exit codes only.
internal static class Program
{
    private static int Main(string[] args)
    {
        if (!IsAdministrator()) return 10;
        if (!ElevatedHelperValidation.HasValidArgumentCount(args)) return 11;
        if (args[0].Equals("--init-batch-channel", StringComparison.OrdinalIgnoreCase))
            return BatchElevatedRunner.RunInitChannel();
        if (!ElevatedIpcChannel.TryParseCorrelationId(args[1], out Guid planId))
            return 12;
        return BatchElevatedRunner.Run(planId, args[2]);
    }
    private static bool IsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity)
                .IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return false; }
    }
}
