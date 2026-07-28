using System;
using System.Diagnostics;

namespace MetrixWire
{
    /// <summary>
    /// Best-effort source location for a span, derived from the current stack. In
    /// Release builds without a PDB this is usually empty — that's acceptable; the
    /// SDK stays zero-config and never depends on it. We skip our own frames and
    /// framework/BCL frames to surface the first application frame.
    /// </summary>
    internal static class SourceLocation
    {
        internal static string Best()
        {
            try
            {
                var trace = new StackTrace(2, true); // skip Best() + immediate caller
                int frames = trace.FrameCount;
                for (int i = 0; i < frames; i++)
                {
                    StackFrame frame = trace.GetFrame(i);
                    var method = frame?.GetMethod();
                    if (method == null)
                    {
                        continue;
                    }
                    string ns = method.DeclaringType?.Namespace ?? "";
                    if (ns.StartsWith("MetrixWire", StringComparison.Ordinal)
                        || ns.StartsWith("System", StringComparison.Ordinal)
                        || ns.StartsWith("Microsoft", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    string file = frame.GetFileName();
                    int line = frame.GetFileLineNumber();
                    if (!string.IsNullOrEmpty(file) && line > 0)
                    {
                        return ShortFile(file) + ":" + line;
                    }
                    // No PDB — fall back to Type.Method (still useful).
                    return (method.DeclaringType?.Name ?? "?") + "." + method.Name;
                }
            }
            catch
            {
                // best-effort only
            }
            return null;
        }

        private static string ShortFile(string path)
        {
            int slash = path.LastIndexOfAny(new[] { '/', '\\' });
            return slash >= 0 && slash + 1 < path.Length ? path.Substring(slash + 1) : path;
        }
    }
}
