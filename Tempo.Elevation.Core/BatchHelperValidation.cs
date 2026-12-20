using System;

namespace Tempo.Services.Elevation
{
    /// <summary>
    /// Strict command-line validation for Tempo.ElevatedHelper.exe.
    /// Accepts ONLY --run-batch &lt;guidN&gt; &lt;sha256hex&gt; and --init-batch-channel.
    /// No free paths, no legacy commands, and no SSD TRIM commands exist here.
    /// </summary>
    public static class BatchHelperValidation
    {
        public static bool HasValidArgumentCount(string[]? args)
        {
            if (args == null || args.Length == 0)
                return false;

            string command = args[0];
            if (command.Equals("--run-batch", StringComparison.OrdinalIgnoreCase))
            {
                return args.Length == 3
                    && ElevatedIpcChannel.TryParseCorrelationId(args[1], out _)
                    && BatchPlanContract.IsSha256Hex(args[2]);
            }
            if (command.Equals("--init-batch-channel", StringComparison.OrdinalIgnoreCase))
                return args.Length == 1;

            return false;
        }
    }
}
