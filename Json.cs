using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace MetrixWire
{
    /// <summary>
    /// A tiny hand-rolled JSON writer — enough to serialize the trace/span wire
    /// format without pulling in a serializer dependency. Understands strings,
    /// numbers, booleans, null, <see cref="IDictionary{TKey,TValue}"/> objects and
    /// <see cref="IEnumerable"/> arrays (matching the Java SDK's Json helper).
    /// </summary>
    internal static class Json
    {
        internal static string Write(object value)
        {
            var sb = new StringBuilder(256);
            WriteValue(sb, value);
            return sb.ToString();
        }

        private static void WriteValue(StringBuilder sb, object value)
        {
            if (value == null)
            {
                sb.Append("null");
                return;
            }

            switch (value)
            {
                case string s:
                    WriteString(sb, s);
                    return;
                case bool b:
                    sb.Append(b ? "true" : "false");
                    return;
                case IDictionary<string, object> map:
                    WriteObject(sb, map);
                    return;
                case IEnumerable list when !(value is string):
                    WriteArray(sb, list);
                    return;
            }

            // Numbers (int, long, double, etc.) — invariant, no thousands separators.
            switch (value)
            {
                case int i:
                    sb.Append(i.ToString(CultureInfo.InvariantCulture));
                    return;
                case long l:
                    sb.Append(l.ToString(CultureInfo.InvariantCulture));
                    return;
                case double d:
                    sb.Append(d.ToString("R", CultureInfo.InvariantCulture));
                    return;
                default:
                    sb.Append(System.Convert.ToString(value, CultureInfo.InvariantCulture) ?? "null");
                    return;
            }
        }

        private static void WriteObject(StringBuilder sb, IDictionary<string, object> map)
        {
            sb.Append('{');
            bool first = true;
            foreach (var kv in map)
            {
                if (!first)
                {
                    sb.Append(',');
                }
                first = false;
                WriteString(sb, kv.Key);
                sb.Append(':');
                WriteValue(sb, kv.Value);
            }
            sb.Append('}');
        }

        private static void WriteArray(StringBuilder sb, IEnumerable list)
        {
            sb.Append('[');
            bool first = true;
            foreach (var item in list)
            {
                if (!first)
                {
                    sb.Append(',');
                }
                first = false;
                WriteValue(sb, item);
            }
            sb.Append(']');
        }

        private static void WriteString(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    default:
                        if (c < 0x20)
                        {
                            sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            sb.Append(c);
                        }
                        break;
                }
            }
            sb.Append('"');
        }
    }
}
