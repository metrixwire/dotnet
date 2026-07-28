using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace MetrixWire
{
    /// <summary>
    /// Correlates spans to the request trace they belong to. The .NET diagnostics
    /// pipeline already threads a <see cref="Activity"/> through every async
    /// continuation and thread-pool hop (via its own AsyncLocal), so we anchor the
    /// trace to the request's <b>root</b> Activity rather than to a thread.
    ///
    /// <para>ASP.NET Core opens an <c>HttpRequestIn</c> Activity around the whole
    /// pipeline; EF Core / SqlClient / HttpClient each open a child Activity for
    /// their operation. Walking <see cref="Activity.Current"/> up to its root and
    /// looking it up in a <see cref="ConditionalWeakTable{TKey,TValue}"/> reliably
    /// finds the owning request's trace — the .NET analog of Java's ThreadLocal
    /// binding. The weak table lets traces be collected once their Activity ends,
    /// so there is no leak.</para>
    /// </summary>
    internal static class TraceContext
    {
        private static readonly ConditionalWeakTable<Activity, Trace> Traces =
            new ConditionalWeakTable<Activity, Trace>();

        /// <summary>Bind a trace to the given (root) request Activity.</summary>
        internal static void Bind(Activity activity, Trace trace)
        {
            if (activity == null || trace == null)
            {
                return;
            }
            // Remove-then-add so a re-used Activity id can't throw on duplicate keys.
            Traces.Remove(activity);
            Traces.Add(activity, trace);
        }

        /// <summary>Remove a trace's binding when its request Activity stops.</summary>
        internal static void Unbind(Activity activity)
        {
            if (activity != null)
            {
                Traces.Remove(activity);
            }
        }

        /// <summary>The trace bound to a specific Activity, or null.</summary>
        internal static Trace ForActivity(Activity activity)
        {
            if (activity != null && Traces.TryGetValue(activity, out Trace trace))
            {
                return trace;
            }
            return null;
        }

        /// <summary>
        /// The trace owning the current async context, found by walking
        /// <see cref="Activity.Current"/> and its ancestors. Returns null when there
        /// is no active request trace (e.g. background work outside a request).
        /// </summary>
        internal static Trace CurrentTrace
        {
            get
            {
                for (Activity a = Activity.Current; a != null; a = a.Parent)
                {
                    if (Traces.TryGetValue(a, out Trace trace))
                    {
                        return trace;
                    }
                }
                return null;
            }
        }
    }
}
