using System;
using System.IO;
using System.Linq;

namespace Tempo.Services.Optimization.Boot
{
    public sealed record ParsedBootCommand(
        string? TargetPath,
        string? Arguments,
        bool IsGenericHost,
        bool IsParseable);

    /// <summary>
    /// Pure command-line parsing for boot entries. Respects quotes,
    /// expands environment variables through an injected function, and
    /// sees through generic hosts (cmd/powershell/rundll32/wscript/
    /// mshta/msiexec) to the real payload so a Microsoft-signed host
    /// never makes an arbitrary payload look safe. Unparseable is an
    /// honest result, distinct from a missing target (orphan).
    /// </summary>
    public static class BootCommandParser
    {
        private static readonly string[] GenericHosts =
        {
            "cmd.exe", "powershell.exe", "pwsh.exe", "rundll32.exe",
            "wscript.exe", "cscript.exe", "mshta.exe", "msiexec.exe",
            "conhost.exe"
        };

        private static readonly string[] ExecutableExtensions =
        {
            ".exe", ".bat", ".cmd", ".com", ".lnk", ".dll", ".vbs",
            ".js", ".ps1", ".msi", ".hta", ".scr"
        };

        public static bool IsGenericHostName(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return false;
            string name = Path.GetFileName(path.Trim().Trim('"'));
            return GenericHosts.Contains(name,
                StringComparer.OrdinalIgnoreCase);
        }

        public static ParsedBootCommand Parse(string? command,
            Func<string, string>? expand = null)
        {
            expand ??= Environment.ExpandEnvironmentVariables;
            if (string.IsNullOrWhiteSpace(command))
                return new ParsedBootCommand(null, null, false, false);
            string expanded;
            try { expanded = expand(command.Trim()); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return new ParsedBootCommand(null, null, false, false);
            }
            return ParseExpanded(expanded, depth: 0);
        }

        private static ParsedBootCommand ParseExpanded(string command, int depth)
        {
            string trimmed = command.Trim();
            if (trimmed.Length == 0)
                return new ParsedBootCommand(null, null, false, false);

            string target;
            string rest;
            if (trimmed[0] == '"')
            {
                int close = trimmed.IndexOf('"', 1);
                if (close <= 1)
                    return new ParsedBootCommand(null, null, false, false);
                target = trimmed.Substring(1, close - 1);
                rest = trimmed.Substring(close + 1).Trim();
            }
            else
            {
                // Unquoted: find the first executable extension that ends
                // at a token boundary (space, comma or end). This keeps
                // "C:\Program Files\app.exe /x" and paths containing a
                // folder named *.exe working better than cutting at the
                // first ".exe" anywhere.
                int bestEnd = -1;
                foreach (string ext in ExecutableExtensions)
                {
                    int idx = 0;
                    while (idx < trimmed.Length)
                    {
                        int found = trimmed.IndexOf(ext, idx,
                            StringComparison.OrdinalIgnoreCase);
                        if (found < 0)
                            break;
                        int end = found + ext.Length;
                        if (end == trimmed.Length
                            || trimmed[end] == ' ' || trimmed[end] == '\t'
                            || trimmed[end] == ',')
                        {
                            if (bestEnd < 0 || end < bestEnd)
                                bestEnd = end;
                            break;
                        }
                        idx = found + 1;
                    }
                }
                if (bestEnd > 0)
                {
                    target = trimmed.Substring(0, bestEnd).Trim();
                    rest = trimmed.Substring(bestEnd).Trim().TrimStart(',').Trim();
                }
                else
                {
                    int space = trimmed.IndexOfAny(new[] { ' ', '\t' });
                    if (space < 0)
                    {
                        target = trimmed;
                        rest = string.Empty;
                    }
                    else
                    {
                        target = trimmed.Substring(0, space);
                        rest = trimmed.Substring(space + 1).Trim();
                    }
                }
            }

            target = target.Trim().Trim('"');
            if (target.Length == 0)
                return new ParsedBootCommand(null, null, false, false);

            bool generic = IsGenericHostName(target);
            if (generic && depth < 2)
            {
                string host = Path.GetFileName(target).ToLowerInvariant();
                string? payload = ExtractPayload(host, rest);
                if (!string.IsNullOrWhiteSpace(payload))
                {
                    var inner = ParseExpanded(payload!, depth + 1);
                    if (inner.IsParseable && inner.TargetPath != null)
                    {
                        // Keep the full original command visible to the
                        // user; the payload is the signature target.
                        return new ParsedBootCommand(inner.TargetPath,
                            rest, true, true);
                    }
                }
                return new ParsedBootCommand(target,
                    rest.Length == 0 ? null : rest, true, true);
            }

            bool rooted = Path.IsPathRooted(target)
                || target.StartsWith(@"\\", StringComparison.Ordinal);
            bool hasExtension = ExecutableExtensions.Any(ext =>
                target.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
            if (!rooted && !hasExtension)
                return new ParsedBootCommand(null, null, generic, false);
            return new ParsedBootCommand(target,
                rest.Length == 0 ? null : rest, generic, true);
        }

        private static string? ExtractPayload(string host, string rest)
        {
            if (string.IsNullOrWhiteSpace(rest))
                return null;
            string args = rest.Trim();
            switch (host)
            {
                case "cmd.exe":
                    // cmd /c <command> or cmd /k <command>
                    if (args.StartsWith("/c ", StringComparison.OrdinalIgnoreCase)
                        || args.StartsWith("/k ", StringComparison.OrdinalIgnoreCase))
                        return args.Substring(3).Trim().Trim('"');
                    return null;
                case "powershell.exe":
                case "pwsh.exe":
                    int fileIdx = args.IndexOf("-File ",
                        StringComparison.OrdinalIgnoreCase);
                    if (fileIdx >= 0)
                        return args.Substring(fileIdx + 6).Trim();
                    int cmdIdx = args.IndexOf("-Command ",
                        StringComparison.OrdinalIgnoreCase);
                    if (cmdIdx >= 0)
                        return args.Substring(cmdIdx + 9).Trim().Trim('"');
                    return null;
                case "rundll32.exe":
                    // rundll32 <dll>,<entry> — payload is the DLL.
                    int comma = args.IndexOf(',');
                    string dll = (comma >= 0
                        ? args.Substring(0, comma) : args).Trim().Trim('"');
                    return dll.Length == 0 ? null : dll;
                case "wscript.exe":
                case "cscript.exe":
                case "mshta.exe":
                    // First non-switch token is the script.
                    foreach (string token in SplitTokens(args))
                    {
                        if (!token.StartsWith("/", StringComparison.Ordinal)
                            && !token.StartsWith("-", StringComparison.Ordinal))
                            return token;
                    }
                    return null;
                default:
                    return null;
            }
        }

        private static string[] SplitTokens(string args)
        {
            var tokens = new System.Collections.Generic.List<string>();
            int i = 0;
            while (i < args.Length)
            {
                while (i < args.Length && char.IsWhiteSpace(args[i])) i++;
                if (i >= args.Length) break;
                if (args[i] == '"')
                {
                    int close = args.IndexOf('"', i + 1);
                    if (close < 0) { tokens.Add(args.Substring(i + 1)); break; }
                    tokens.Add(args.Substring(i + 1, close - i - 1));
                    i = close + 1;
                }
                else
                {
                    int space = args.IndexOfAny(new[] { ' ', '\t' }, i);
                    if (space < 0) { tokens.Add(args.Substring(i)); break; }
                    tokens.Add(args.Substring(i, space - i));
                    i = space + 1;
                }
            }
            return tokens.ToArray();
        }

        /// <summary>Orphan = parseable local rooted target that does not
        /// exist. UNC/network and unrooted targets are never orphans:
        /// absence there proves nothing.</summary>
        public static bool IsOrphanTarget(string? targetPath,
            Func<string, bool>? exists = null)
        {
            if (string.IsNullOrWhiteSpace(targetPath))
                return false;
            if (targetPath.StartsWith(@"\\", StringComparison.Ordinal))
                return false;
            if (!Path.IsPathRooted(targetPath))
                return false;
            exists ??= File.Exists;
            try { return !exists(targetPath); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return false;
            }
        }
    }
}
