using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;

namespace MetrixWire
{
    /// <summary>
    /// Who sent a request, as far as the request itself says: client IP, user
    /// agent, language, referrer and whatever location / connection hints a CDN
    /// or browser attached. Nothing is parsed here — the collector turns this
    /// into device, browser, location and network and drops the IP. Collected
    /// automatically; METRIXWIRE_VISITOR=off disables it. ASP.NET Core types are
    /// read by reflection, like the rest of the instrumentation, so the SDK
    /// carries no reference to the framework.
    /// </summary>
    internal static class Visitor
    {
        internal static IDictionary<string, object> FromHttpContext(object httpContext)
        {
            try
            {
                if (httpContext == null)
                {
                    return null;
                }
                object request = Prop(httpContext, "Request");
                object headers = request == null ? null : Prop(request, "Headers");
                PropertyInfo item = headers?.GetType().GetProperty("Item", new[] { typeof(string) });
                if (item == null)
                {
                    return null;
                }
                Func<string, string> get = name =>
                {
                    try
                    {
                        string s = item.GetValue(headers, new object[] { name })?.ToString();
                        return string.IsNullOrWhiteSpace(s) ? null : Clip(s, 512);
                    }
                    catch
                    {
                        return null;
                    }
                };
                string remote = null;
                try
                {
                    remote = Prop(Prop(httpContext, "Connection"), "RemoteIpAddress")?.ToString();
                }
                catch
                {
                    // no connection info
                }
                string protocol = Prop(request, "Protocol") as string;
                bool? secure = Prop(request, "IsHttps") is bool https && https ? (bool?)true : null;
                return FromHeaders(get, remote, protocol, secure);
            }
            catch
            {
                return null;
            }
        }

        internal static IDictionary<string, object> FromHeaders(Func<string, string> get, string remote, string protocol, bool? secure)
        {
            string ip = First(get, "cf-connecting-ip", "true-client-ip", "x-real-ip", "fly-client-ip", "fastly-client-ip", "x-client-ip")
                        ?? get("x-forwarded-for") ?? remote;
            if (ip != null)
            {
                int comma = ip.IndexOf(',');
                ip = Clip(comma >= 0 ? ip.Substring(0, comma) : ip, 64);
            }
            string ua = get("user-agent");
            if (ip == null && ua == null)
            {
                return null;
            }

            var v = new Dictionary<string, object>();
            Put(v, "ip", ip);
            Put(v, "ua", ua);
            Put(v, "acceptLanguage", Clip(get("accept-language"), 200));
            Put(v, "referer", get("referer"));
            string proto = get("x-forwarded-proto");
            if (secure == true)
            {
                v["secure"] = true;
            }
            else if (proto != null)
            {
                v["secure"] = proto.Split(',')[0].Trim() == "https";
            }
            if (protocol != null && protocol.IndexOf('/') >= 0)
            {
                Put(v, "httpVersion", protocol.Substring(protocol.IndexOf('/') + 1));
            }
            if (get("dnt") == "1")
            {
                v["dnt"] = true;
            }
            if (get("save-data") == "on")
            {
                v["saveData"] = true;
            }
            Put(v, "country", First(get, "cf-ipcountry", "cloudfront-viewer-country", "x-vercel-ip-country", "x-country-code", "x-appengine-country"));
            Put(v, "region", Unq(First(get, "cf-region", "cloudfront-viewer-country-region-name", "x-vercel-ip-country-region", "x-appengine-region")));
            Put(v, "city", Unq(First(get, "cf-ipcity", "cloudfront-viewer-city", "x-vercel-ip-city", "x-appengine-city")));
            Put(v, "timezone", First(get, "cf-timezone", "cloudfront-viewer-time-zone", "x-vercel-ip-timezone"));
            Put(v, "latitude", Num(First(get, "cf-iplatitude", "cloudfront-viewer-latitude", "x-vercel-ip-latitude")));
            Put(v, "longitude", Num(First(get, "cf-iplongitude", "cloudfront-viewer-longitude", "x-vercel-ip-longitude")));

            var conn = new Dictionary<string, object>();
            Put(conn, "type", get("ect"));
            Put(conn, "downlink", Num(get("downlink")));
            Put(conn, "rtt", Num(get("rtt")));
            if (conn.Count > 0)
            {
                v["connection"] = conn;
            }
            var hints = new Dictionary<string, object>();
            Put(hints, "model", Strip(get("sec-ch-ua-model")));
            Put(hints, "platform", Strip(get("sec-ch-ua-platform")));
            Put(hints, "platformVersion", Strip(get("sec-ch-ua-platform-version")));
            string mobile = get("sec-ch-ua-mobile");
            if (mobile == "?1")
            {
                hints["mobile"] = true;
            }
            else if (mobile == "?0")
            {
                hints["mobile"] = false;
            }
            if (hints.Count > 0)
            {
                v["hints"] = hints;
            }
            return v;
        }

        private static object Prop(object target, string name)
        {
            return target?.GetType().GetProperty(name)?.GetValue(target);
        }

        private static void Put(IDictionary<string, object> m, string key, object value)
        {
            if (value != null)
            {
                m[key] = value;
            }
        }

        private static string First(Func<string, string> get, params string[] names)
        {
            foreach (string n in names)
            {
                string v = get(n);
                if (v != null)
                {
                    return v;
                }
            }
            return null;
        }

        private static string Clip(string s, int max)
        {
            if (s == null)
            {
                return null;
            }
            string t = s.Trim();
            return t.Length == 0 ? null : (t.Length > max ? t.Substring(0, max) : t);
        }

        private static object Num(string s)
        {
            double d;
            return s != null && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d) ? (object)d : null;
        }

        private static string Unq(string s)
        {
            try
            {
                return s == null ? null : Uri.UnescapeDataString(s);
            }
            catch
            {
                return s;
            }
        }

        private static string Strip(string s)
        {
            return s == null ? null : Clip(s.Replace("\"", ""), 64);
        }
    }
}
