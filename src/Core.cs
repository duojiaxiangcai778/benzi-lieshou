using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace BenziHunter
{
    internal static class Http
    {
        public const string UA = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
        // 设置里手填的代理；留空 = 自动（跟随系统代理：HTTP 直接走、SOCKS5 走内置桥接；没有系统代理才直连）
        public static string Proxy = "";
        private static readonly Dictionary<string, CookieContainer> jars = new Dictionary<string, CookieContainer>();
        private static readonly object jarLock = new object();

        // ---------------- 网络路由（自动选可用的代理，不再锁死一个端口） ----------------
        private class Route
        {
            public string Key = "";
            public string Desc = "";
            public IWebProxy Px = null;
        }
        private static readonly object routeLock = new object();
        private static readonly Dictionary<string, DateTime> deadUntil = new Dictionary<string, DateTime>();
        private static string activeKey = "";
        private static string lastNoticeDesc = "";
        public static Action<string> OnNotice;   // 路由切换时通知界面日志

        public static void Init()
        {
            try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; } catch { }
            ServicePointManager.DefaultConnectionLimit = 32;
            ServicePointManager.Expect100Continue = false;
            try { ServicePointManager.ServerCertificateValidationCallback = delegate { return true; }; } catch { }
        }

        public static void ResetRoutes()
        {
            lock (routeLock)
            {
                deadUntil.Clear();
                activeKey = "";
                lastNoticeDesc = "";
            }
        }

        private static void Notice(string s)
        {
            try { Action<string> h = OnNotice; if (h != null) h(s); } catch { }
        }

        public static bool PortAlive(string host, int port)
        {
            try
            {
                using (TcpClient c = new TcpClient())
                {
                    IAsyncResult ar = c.BeginConnect(host, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(300)) return false;
                    c.EndConnect(ar);
                    return true;
                }
            }
            catch { return false; }
        }

        private static string NormalizeProxy(string raw)
        {
            if (raw == null) return "";
            string s = raw.Trim();
            if (s.Length == 0) return "";
            if (s.IndexOf("://") < 0) return "http://" + s;
            return s;
        }

        // 读注册表里的系统代理（WinINET）。写法可能是：
        //   "127.0.0.1:24001"
        //   "socks=127.0.0.1:24000"
        //   "http=127.0.0.1:7890;https=127.0.0.1:7890;socks=127.0.0.1:1080"
        private static List<string> SystemProxyCandidates()
        {
            List<string> res = new List<string>();
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings"))
                {
                    if (k == null) return res;
                    object en = k.GetValue("ProxyEnable");
                    int on = 0;
                    if (en != null) { try { on = Convert.ToInt32(en); } catch { } }
                    if (on == 0) return res;
                    string ps = Convert.ToString(k.GetValue("ProxyServer") ?? "").Trim();
                    if (ps.Length == 0) return res;
                    string http = null, socks = null;
                    foreach (string partRaw in ps.Split(';', ','))
                    {
                        string part = partRaw.Trim();
                        if (part.Length == 0) continue;
                        int eq = part.IndexOf('=');
                        string scheme = eq > 0 ? part.Substring(0, eq).Trim().ToLowerInvariant() : "http";
                        string addr = eq > 0 ? part.Substring(eq + 1).Trim() : part;
                        if (addr.Length == 0) continue;
                        if ((scheme == "http" || scheme == "https") && http == null) http = "http://" + addr;
                        else if ((scheme == "socks" || scheme == "socks5" || scheme == "socks5h" || scheme == "socks4") && socks == null) socks = "socks5://" + addr;
                    }
                    if (http != null) res.Add(http);
                    if (socks != null) res.Add(socks);
                }
            }
            catch { }
            return res;
        }

        private static void AddCandidate(List<Route> list, Dictionary<string, bool> seen, string normalized)
        {
            if (string.IsNullOrEmpty(normalized)) return;
            string low = normalized.ToLowerInvariant();
            if (low.StartsWith("socks://") || low.StartsWith("socks5://") || low.StartsWith("socks5h://") || low.StartsWith("socks4://"))
            {
                // .NET 的 HttpWebRequest 不会说 SOCKS，起一个进程内 HTTP→SOCKS5 小桥，把地址转成 HTTP 代理
                string hp = low.Substring(low.IndexOf("://") + 3).TrimEnd('/');
                int slash = hp.IndexOf('/');
                if (slash >= 0) hp = hp.Substring(0, slash);
                string host = hp; int port = 1080;
                int c = hp.LastIndexOf(':');
                if (c > 0)
                {
                    host = hp.Substring(0, c);
                    int.TryParse(hp.Substring(c + 1), out port);
                    if (port <= 0) port = 1080;
                }
                string key = "socks:" + host + ":" + port;
                if (seen.ContainsKey(key)) return;
                string bridged = SocksBridge.HttpProxyFor(host, port);
                if (bridged == null) return;
                seen[key] = true;
                Route r = new Route();
                r.Key = key;
                r.Desc = "SOCKS " + host + ":" + port + "（内置桥接）";
                r.Px = new WebProxy(bridged, true);
                list.Add(r);
                return;
            }
            string key2 = "http:" + low;
            if (seen.ContainsKey(key2)) return;
            seen[key2] = true;
            Route r2 = new Route();
            r2.Key = key2;
            r2.Desc = low;
            r2.Px = new WebProxy(normalized, true);
            list.Add(r2);
        }

        // 顺序：手填的代理（优先）→ 系统代理 → 直连兜底；刚判定连不上的代理跳过 2 分钟
        private static List<Route> BuildRoutes()
        {
            List<Route> list = new List<Route>();
            Dictionary<string, bool> seen = new Dictionary<string, bool>();
            AddCandidate(list, seen, NormalizeProxy(Proxy));
            foreach (string sp in SystemProxyCandidates()) AddCandidate(list, seen, NormalizeProxy(sp));
            Route direct = new Route();
            direct.Key = "direct";
            direct.Desc = "直连";
            list.Add(direct);

            DateTime now = DateTime.UtcNow;
            List<Route> alive = new List<Route>();
            lock (routeLock)
            {
                foreach (Route r in list)
                {
                    DateTime t;
                    if (r.Px != null && deadUntil.TryGetValue(r.Key, out t) && t > now) continue;
                    alive.Add(r);
                }
            }
            if (alive.Count == 0)
            {
                Route d2 = new Route();
                d2.Key = "direct";
                d2.Desc = "直连";
                alive.Add(d2);
            }
            return alive;
        }

        private static void MarkDead(Route r)
        {
            if (r == null || r.Px == null) return;
            bool first;
            DateTime now = DateTime.UtcNow;
            lock (routeLock)
            {
                DateTime old;
                first = !deadUntil.TryGetValue(r.Key, out old) || old <= now;
                deadUntil[r.Key] = now.AddSeconds(15);   // 只拉黑 15 秒：梯子重启/重连后很快能恢复
                if (activeKey == r.Key) activeKey = "";
            }
            if (!first) return;
            try { Log.Warn("NET", "代理连不上（ConnectFailure），暂时跳过 15 秒: " + r.Desc + "  key=" + r.Key); } catch { }
            Notice("  ⚠ 代理 " + r.Desc + " 连不上，自动换下一条路…");
        }

        private static void MarkActive(Route r)
        {
            bool changed, notify;
            string d;
            lock (routeLock)
            {
                changed = activeKey != r.Key;
                activeKey = r.Key;
                d = r.Desc;
                // 各站路线不同（nhentai/绅士走代理、禁漫常走直连），直连成功不刷屏通知；
                // 只在第一次和换代理时告诉界面
                notify = d != lastNoticeDesc && (r.Px != null || lastNoticeDesc.Length == 0);
                if (notify) lastNoticeDesc = d;
            }
            if (!changed) return;
            try { Log.Info("NET", "当前网络路由 = " + d + "  key=" + r.Key); } catch { }
            if (notify) Notice("  网络路由: " + d);
        }

        public static CookieContainer Jar(string host)
        {
            lock (jarLock)
            {
                if (!jars.ContainsKey(host)) jars[host] = new CookieContainer();
                return jars[host];
            }
        }

        private static HttpWebRequest Make(string url, IWebProxy proxy, int timeoutSec, string referer)
        {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = UA;
            req.Timeout = timeoutSec * 1000;
            req.ReadWriteTimeout = timeoutSec * 1000;
            req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            req.CookieContainer = Jar(req.RequestUri.Host);
            req.AllowAutoRedirect = true;
            req.KeepAlive = true;
            req.Accept = "*/*";
            if (!string.IsNullOrEmpty(referer)) req.Referer = referer;
            req.Proxy = proxy;
            return req;
        }

        private static List<Route> DirectOnly()
        {
            List<Route> l = new List<Route>();
            Route d = new Route();
            d.Key = "direct";
            d.Desc = "直连";
            l.Add(d);
            return l;
        }

        // 单次请求。failKind: 0=拿到了 HTTP 响应（含 403/404/5xx）；1=没拿到响应的软失败（超时等，本次换路但不拉黑）；2=硬失败（连接被拒/域名解析失败，说明代理没在监听）
        private static string TryGet(string url, IWebProxy proxy, int timeoutSec, string referer, out int code, out int failKind)
        {
            code = 0; failKind = 0;
            try
            {
                HttpWebRequest req = Make(url, proxy, timeoutSec, referer);
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                {
                    code = (int)resp.StatusCode;
                    using (Stream s = resp.GetResponseStream())
                    using (StreamReader sr = new StreamReader(s, Encoding.UTF8))
                        return sr.ReadToEnd();
                }
            }
            catch (WebException we)
            {
                HttpWebResponse r = we.Response as HttpWebResponse;
                if (r != null)
                {
                    code = (int)r.StatusCode;
                    try { r.Close(); } catch { }
                }
                else
                {
                    failKind = (we.Status == WebExceptionStatus.ConnectFailure || we.Status == WebExceptionStatus.NameResolutionFailure || we.Status == WebExceptionStatus.ProxyNameResolutionFailure) ? 2 : 1;
                    try { Log.Info("NET", "连接失败(" + (proxy == null ? "直连" : "代理") + "): " + we.Status + " " + we.Message); } catch { }
                }
            }
            catch (Exception ex)
            {
                failKind = 1;
                try { Log.Info("NET", "请求异常: " + ex.Message); } catch { }
            }
            return null;
        }

        public static string GetText(string url, bool useProxy, int timeoutSec, string referer, out int code)
        {
            code = 0;
            if (!useProxy)
            {
                // 真直连：只试一次（直连被墙/超时是确定性的，重试只会白等超时）
                int c0, fk0;
                string t0 = TryGet(url, null, timeoutSec, referer, out c0, out fk0);
                code = c0;
                if (t0 != null && c0 >= 200 && c0 < 400) return t0;
                return null;
            }

            int lastCode = 0;
            foreach (Route r in BuildRoutes())
            {
                int c, fk;
                string t = TryGet(url, r.Px, timeoutSec, referer, out c, out fk);
                if (t != null && c >= 200 && c < 400)
                {
                    MarkActive(r);
                    code = c;
                    return t;
                }
                if (c > 0) lastCode = c;
                if (r.Px != null && fk == 2) MarkDead(r);
                // 拿到了 HTTP 状态码（403/502…）说明这条路由通但被站点拒了，换下一条路再试；
                // 超时只对本次请求换路、不拉黑（手机梯子偶尔慢一下，拉黑会把 nhentai 这种只能走代理的站一起拖死）
            }
            code = lastCode;
            return null;
        }

        // 自动：先直连，失败再走代理链
        public static string GetAuto(string url, int timeoutSec, string referer)
        {
            int code;
            string t = GetText(url, false, timeoutSec, referer, out code);
            if (!string.IsNullOrEmpty(t) && (code == 200 || code == 304)) return t;
            t = GetText(url, true, timeoutSec, referer, out code);
            if (!string.IsNullOrEmpty(t) && (code == 200 || code == 304)) return t;
            return t;
        }

        // 返回 200 才算成功
        public static bool Probe(string url, bool useProxy, int timeoutSec, string mustContain)
        {
            int code;
            string t = GetText(url, useProxy, timeoutSec, null, out code);
            if (code != 200 || t == null) return false;
            if (!string.IsNullOrEmpty(mustContain) && t.IndexOf(mustContain, StringComparison.OrdinalIgnoreCase) < 0) return false;
            return true;
        }

        public static long GetSize(string url, bool useProxy, string referer)
        {
            foreach (Route r in (useProxy ? BuildRoutes() : DirectOnly()))
            {
                bool dead = false;
                for (int k = 0; k < 2 && !dead; k++)
                {
                    try
                    {
                        HttpWebRequest req = Make(url, r.Px, 60, referer);
                        req.AddRange(0, 0);
                        using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                        {
                            string cr = resp.Headers["Content-Range"];
                            if (!string.IsNullOrEmpty(cr))
                            {
                                Match m = Regex.Match(cr, @"/(\d+)\s*$");
                                if (m.Success) { MarkActive(r); return long.Parse(m.Groups[1].Value); }
                            }
                            if (resp.ContentLength > 0) { MarkActive(r); return resp.ContentLength; }
                        }
                    }
                    catch (WebException we)
                    {
                        HttpWebResponse resp = we.Response as HttpWebResponse;
                        if (resp != null) { try { resp.Close(); } catch { } dead = true; }
                        else if (we.Status == WebExceptionStatus.ConnectFailure || we.Status == WebExceptionStatus.NameResolutionFailure || we.Status == WebExceptionStatus.ProxyNameResolutionFailure)
                        {
                            dead = true;
                            if (r.Px != null) MarkDead(r);
                        }
                        else if (k == 0) Thread.Sleep(1000);
                    }
                    catch { if (k == 0) Thread.Sleep(1000); }
                }
            }
            return -1;
        }

        // 下载一段字节写文件（支持 Range），返回实际写入字节数
        public static long DownloadRange(string url, string path, bool useProxy, string referer, long from, long to, int timeoutSec)
        {
            foreach (Route r in (useProxy ? BuildRoutes() : DirectOnly()))
            {
                int fk;
                long n = TryRange(url, path, r.Px, referer, from, to, timeoutSec, out fk);
                if (n >= 0) { MarkActive(r); return n; }
                if (r.Px != null && fk == 2) MarkDead(r);
            }
            return -1;
        }

        private static long TryRange(string url, string path, IWebProxy proxy, string referer, long from, long to, int timeoutSec, out int failKind)
        {
            failKind = 0;
            try
            {
                HttpWebRequest req = Make(url, proxy, timeoutSec, referer);
                if (to == long.MaxValue) req.AddRange(from);
                else req.AddRange(from, to);
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                {
                    int sc = (int)resp.StatusCode;
                    // 真 Range 请求必须回 206；若回 200 说明服务端不支持 Range（或这条路线把 Range 吃了），
                    // 它会把整个文件塞进一个分片，长度必然不符，所以这里直接判失败重来
                    if (to != long.MaxValue) { if (sc != 206) return -1; }
                    else if (sc != 200 && sc != 206) return -1;
                    long n = 0;
                    byte[] buf = new byte[65536];
                    using (Stream s = resp.GetResponseStream())
                    using (FileStream fs = new FileStream(path, FileMode.Create, FileAccess.Write))
                    {
                        int r;
                        while ((r = s.Read(buf, 0, buf.Length)) > 0)
                        {
                            fs.Write(buf, 0, r);
                            n += r;
                        }
                    }
                    return n;
                }
            }
            catch (WebException we)
            {
                HttpWebResponse resp = we.Response as HttpWebResponse;
                if (resp != null) { try { resp.Close(); } catch { } failKind = 0; }
                else failKind = (we.Status == WebExceptionStatus.ConnectFailure || we.Status == WebExceptionStatus.NameResolutionFailure || we.Status == WebExceptionStatus.ProxyNameResolutionFailure) ? 2 : 1;
                return -1;
            }
            catch (Exception)
            {
                failKind = 1;
                return -1;
            }
        }

        public static bool DownloadSimple(string url, string path, bool useProxy, string referer, int timeoutSec)
        {
            long n = DownloadRange(url, path, useProxy, referer, 0, long.MaxValue, timeoutSec);
            return n > 0;
        }
    }

    // 进程内 HTTP 代理 → SOCKS5 小桥：专门给 HttpWebRequest 用（它自己不认 SOCKS）。
    // 只处理 CONNECT（本程序访问的全是 https），域名交给 SOCKS 服务端解析。
    internal static class SocksBridge
    {
        private static readonly object lk = new object();
        private static readonly Dictionary<string, int> ports = new Dictionary<string, int>();

        public static string HttpProxyFor(string socksHost, int socksPort)
        {
            string key = socksHost.ToLowerInvariant() + ":" + socksPort;
            lock (lk)
            {
                int port;
                if (ports.TryGetValue(key, out port)) return "http://127.0.0.1:" + port;
                try
                {
                    TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
                    listener.Start();
                    port = ((IPEndPoint)listener.LocalEndpoint).Port;
                    ports[key] = port;
                    Thread th = new Thread(delegate () { AcceptLoop(listener, socksHost, socksPort); });
                    th.IsBackground = true;
                    th.Start();
                    try { Log.Info("NET", "SOCKS 桥已启动 127.0.0.1:" + port + " → " + key); } catch { }
                    return "http://127.0.0.1:" + port;
                }
                catch (Exception ex)
                {
                    try { Log.Warn("NET", "SOCKS 桥启动失败: " + ex.Message); } catch { }
                    return null;
                }
            }
        }

        private static void AcceptLoop(TcpListener listener, string socksHost, int socksPort)
        {
            while (true)
            {
                TcpClient c = null;
                try { c = listener.AcceptTcpClient(); } catch { break; }
                TcpClient cc = c;
                Thread th = new Thread(delegate () { Handle(cc, socksHost, socksPort); });
                th.IsBackground = true;
                th.Start();
            }
        }

        private static void Handle(TcpClient client, string socksHost, int socksPort)
        {
            TcpClient upstream = null;
            try
            {
                client.NoDelay = true;
                NetworkStream cs = client.GetStream();
                cs.ReadTimeout = 15000;

                // 读 HTTP 头，直到 \r\n\r\n
                MemoryStream ms = new MemoryStream();
                byte[] one = new byte[1];
                while (ms.Length < 32768)
                {
                    int n = cs.Read(one, 0, 1);
                    if (n <= 0) { Close(client, upstream); return; }
                    ms.WriteByte(one[0]);
                    long L = ms.Length;
                    if (L >= 4)
                    {
                        byte[] arr = ms.GetBuffer();
                        if (arr[L - 4] == 13 && arr[L - 3] == 10 && arr[L - 2] == 13 && arr[L - 1] == 10) break;
                    }
                }
                string head = Encoding.ASCII.GetString(ms.ToArray());
                string first = head.Split('\n')[0].Trim();
                string[] sp = first.Split(' ');
                if (sp.Length < 2 || sp[0].ToUpperInvariant() != "CONNECT")
                {
                    byte[] bad = Encoding.ASCII.GetBytes("HTTP/1.1 405 Method Not Allowed\r\nConnection: close\r\n\r\n");
                    try { cs.Write(bad, 0, bad.Length); } catch { }
                    Close(client, upstream);
                    return;
                }
                string target = sp[1];
                int ci = target.LastIndexOf(':');
                string host = ci > 0 ? target.Substring(0, ci) : target;
                int port = 443;
                if (ci > 0) int.TryParse(target.Substring(ci + 1), out port);
                if (port <= 0) port = 443;

                upstream = new TcpClient();
                upstream.NoDelay = true;
                IAsyncResult ar = upstream.BeginConnect(socksHost, socksPort, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(8000)) { Close(client, upstream); return; }
                upstream.EndConnect(ar);
                NetworkStream us = upstream.GetStream();
                us.ReadTimeout = 8000;
                us.WriteTimeout = 8000;

                // SOCKS5 握手：无认证
                us.Write(new byte[] { 5, 1, 0 }, 0, 3);
                byte[] rep = ReadN(us, 2);
                if (rep == null || rep[0] != 5 || rep[1] != 0) { Close(client, upstream); return; }

                // CONNECT 目标 host:port（ATYP=3 域名，远端解析）
                byte[] hb = Encoding.ASCII.GetBytes(host);
                if (hb.Length == 0 || hb.Length > 255) { Close(client, upstream); return; }
                byte[] req = new byte[5 + hb.Length + 2];
                req[0] = 5; req[1] = 1; req[2] = 0; req[3] = 3; req[4] = (byte)hb.Length;
                Array.Copy(hb, 0, req, 5, hb.Length);
                req[5 + hb.Length] = (byte)(port >> 8);
                req[6 + hb.Length] = (byte)(port & 0xFF);
                us.Write(req, 0, req.Length);

                byte[] r4 = ReadN(us, 4);
                if (r4 == null || r4[0] != 5 || r4[1] != 0) { Close(client, upstream); return; }
                int atyp = r4[3];
                if (atyp == 1) { if (ReadN(us, 4) == null) { Close(client, upstream); return; } }
                else if (atyp == 3)
                {
                    byte[] l = ReadN(us, 1);
                    if (l == null || ReadN(us, l[0]) == null) { Close(client, upstream); return; }
                }
                else if (atyp == 4) { if (ReadN(us, 16) == null) { Close(client, upstream); return; } }
                else { Close(client, upstream); return; }
                if (ReadN(us, 2) == null) { Close(client, upstream); return; }

                byte[] ok = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n");
                cs.Write(ok, 0, ok.Length);

                us.ReadTimeout = Timeout.Infinite; us.WriteTimeout = Timeout.Infinite;
                cs.ReadTimeout = Timeout.Infinite; cs.WriteTimeout = Timeout.Infinite;

                // 双向转发；任意方向 EOF 就半关闭对端发送方向，两边都结束才关连接
                object gate = new object();
                bool[] done = new bool[2];
                PumpThread p1 = new PumpThread(cs, us, upstream.Client, gate, done, 0);
                PumpThread p2 = new PumpThread(us, cs, client.Client, gate, done, 1);
                lock (gate)
                {
                    while (!(done[0] && done[1])) Monitor.Wait(gate, 300000);
                }
                Close(client, upstream);
            }
            catch (Exception ex)
            {
                try { Log.Info("NET", "SOCKS 桥连接结束: " + ex.Message); } catch { }
                Close(client, upstream);
            }
        }

        private class PumpThread
        {
            public PumpThread(Stream src, Stream dst, Socket dstSock, object gate, bool[] done, int idx)
            {
                Thread th = new Thread(delegate ()
                {
                    try
                    {
                        byte[] buf = new byte[16384];
                        int n;
                        while ((n = src.Read(buf, 0, buf.Length)) > 0) { dst.Write(buf, 0, n); dst.Flush(); }
                    }
                    catch { }
                    try { dstSock.Shutdown(SocketShutdown.Send); } catch { }
                    lock (gate) { done[idx] = true; Monitor.PulseAll(gate); }
                });
                th.IsBackground = true;
                th.Start();
            }
        }

        private static byte[] ReadN(NetworkStream s, int n)
        {
            byte[] buf = new byte[n];
            int got = 0;
            while (got < n)
            {
                int r = s.Read(buf, got, n - got);
                if (r <= 0) return null;
                got += r;
            }
            return buf;
        }

        private static void Close(TcpClient a, TcpClient b)
        {
            try { if (a != null) a.Close(); } catch { }
            try { if (b != null) b.Close(); } catch { }
        }
    }

    // ---------------- 配置 ----------------
    internal class Config
    {
        public string SaveDir = "";
        public string Proxy = "";   // 留空 = 自动跟随系统代理（旧版默认写死 http://127.0.0.1:7890，见 Load 里的迁移）
        public bool AutoDownload = true;
        public bool Dark = true;
        public bool Glass = true;
        public bool Strict = false;
        public string WnacgHost = "";
        public string JmHost = "";
        public string WnacgHostTime = "";
        public string JmHostTime = "";

        public static string Path
        {
            get
            {
                string dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BenziHunter");
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                return System.IO.Path.Combine(dir, "config.json");
            }
        }

        public static Config Load()
        {
            try
            {
                if (File.Exists(Path))
                {
                    string s = File.ReadAllText(Path, Encoding.UTF8);
                    JavaScriptSerializer js = new JavaScriptSerializer();
                    Config c = js.Deserialize<Config>(s);
                    if (c != null)
                    {
                        // 旧版默认把代理写死成 http://127.0.0.1:7890；如果那个端口现在没人听（换了梯子/梯子端口变了），
                        // 迁移成空 = 自动跟随系统代理（手填的其它地址不动）
                        if (IsLegacyDefaultProxy(c.Proxy) && !Http.PortAlive("127.0.0.1", 7890))
                        {
                            c.Proxy = "";
                            c.Save();
                        }
                        return c;
                    }
                }
            }
            catch { }
            Config d = new Config();
            d.SaveDir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "本子下载");
            return d;
        }

        public void Save()
        {
            try
            {
                JavaScriptSerializer js = new JavaScriptSerializer();
                File.WriteAllText(Path, js.Serialize(this), new UTF8Encoding(false));
            }
            catch { }
        }

        private static bool IsLegacyDefaultProxy(string p)
        {
            if (p == null) return false;
            string s = p.Trim().ToLowerInvariant().TrimEnd('/');
            return s == "http://127.0.0.1:7890" || s == "127.0.0.1:7890" || s == "socks5://127.0.0.1:7890";
        }
    }

    // ---------------- 域名解析（发布页） ----------------
    internal static class Domains
    {
        public const string WnacgPublish = "https://wnacg01.link/";
        public const string JmPublish = "https://jmcomictt.site/";

        private static readonly string[] WnacgDefaults = { "www.wn10.cfd", "www.wnacg.buzz", "www.wnacg.site" };
        private static readonly string[] JmDefaults = { "comic18j-nico.site", "comic18j-ada.work", "comic18j-moco.work", "18comic.vip", "18comic.ink", "jmcomic-zzz.one" };

        public static string Wnacg = "";
        public static string Jm = "";

        private static readonly object wnacgLock = new object();
        private static readonly object jmLock = new object();

        public static void Ensure(bool force, Action<string> log)
        {
            EnsureWnacg(force, log);
            EnsureJm(force, log);
        }

        // 站点方法在搜索/下载前按需调用：域名还没解析出来时在这里等解析完，不会出现拿空域名去请求。
        // 已解析过就直接复用（不再每次多打一次首页探测）；要重验走 force=true（设置里「重新解析」）
        public static string EnsureWnacg(bool force, Action<string> log)
        {
            lock (wnacgLock)
            {
                if (force || string.IsNullOrEmpty(Wnacg))
                    Wnacg = ResolveWnacg(log);
                return Wnacg;
            }
        }

        public static string EnsureJm(bool force, Action<string> log)
        {
            lock (jmLock)
            {
                if (force || string.IsNullOrEmpty(Jm))
                    Jm = ResolveJm(log);
                return Jm;
            }
        }

        private static string ResolveWnacg(Action<string> log)
        {
            List<string> cands = new List<string>();
            string page = Http.GetAuto(WnacgPublish, 20, null);
            if (page != null)
            {
                MatchCollection ms = Regex.Matches(page, @"href=""(https?://[^""]+)""");
                foreach (Match m in ms)
                {
                    string u = m.Groups[1].Value;
                    Match hm = Regex.Match(u, @"^https?://([^/]+)/?$");
                    if (!hm.Success) continue;
                    string h = hm.Groups[1].Value;
                    if (h.IndexOf("wnacg01", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (h.IndexOf("wnacg02", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (h.IndexOf("google", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (!cands.Contains(h)) cands.Add(h);
                }
                // 新版发布页（wnacglink.com，2026-11 起）把线路写在 window.__INITIAL_CONFIG__ 的 sites[].url 里
                foreach (Match m in Regex.Matches(page, @"""url""\s*:\s*""(https?://[^""]+)"""))
                {
                    Match hm = Regex.Match(m.Groups[1].Value, @"^https?://([^/""]+)/?");
                    if (!hm.Success) continue;
                    string h = hm.Groups[1].Value;
                    if (h.IndexOf("wnacg01", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (h.IndexOf("wnacg02", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (h.IndexOf("google", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (!cands.Contains(h)) cands.Add(h);
                }
            }
            foreach (string d in WnacgDefaults) if (!cands.Contains(d)) cands.Add(d);

            foreach (string h in cands)
            {
                string testUrl = "https://" + h + "/search/?q=elf&f=_all&s=create_time_DESC&syn=yes";
                int code;
                string t = Http.GetText(testUrl, true, 25, null, out code);
                if (t != null && code == 200 && t.IndexOf("photos-index-aid-", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    if (log != null) log("wnacg 域名: " + h);
                    return h;
                }
            }
            if (log != null) log("wnacg 域名解析失败，回退 " + WnacgDefaults[0]);
            return WnacgDefaults[0];
        }

        private static string ResolveJm(Action<string> log)
        {
            List<string> cands = new List<string>();
            // 发布页直接走自动链路（系统代理优先，直连兜底）：直连发布页常被墙，会白等 20 秒超时
            int pc;
            string page = Http.GetText(JmPublish, true, 15, null, out pc);
            if (page == null) page = Http.GetText(JmPublish, false, 8, null, out pc);
            if (page != null)
            {
                MatchCollection ms = Regex.Matches(page, @"<span>\s*([a-z0-9\-\.]+\.[a-z]{2,6})\s*</span>", RegexOptions.IgnoreCase);
                foreach (Match m in ms)
                {
                    string h = m.Groups[1].Value.ToLower();
                    if (h.IndexOf("jm-uu") >= 0) continue;
                    if (!cands.Contains(h)) cands.Add(h);
                }
            }
            foreach (string d in JmDefaults) if (!cands.Contains(d)) cands.Add(d);

            // 已知好用的域名排前面，再试发布页给的其余候选
            List<string> ordered = new List<string>();
            foreach (string d in JmDefaults) if (!ordered.Contains(d)) ordered.Add(d);
            foreach (string d in cands) if (!ordered.Contains(d)) ordered.Add(d);

            // 逐个候选验证：首页能开（含「禁漫」）并且真能搜出 /album/ 才算数，找到就立刻返回
            foreach (string h in ordered)
            {
                int code;
                string t = Http.GetText("https://" + h + "/", false, 8, null, out code);
                if (t == null || code != 200) t = Http.GetText("https://" + h + "/", true, 8, null, out code);
                if (t == null || code != 200 || t.IndexOf("禁漫", StringComparison.OrdinalIgnoreCase) < 0) continue;

                string test = "https://" + h + "/search/photos?search_query=elf&page=1&main_tag=0";
                int c2;
                string r = Http.GetText(test, false, 12, null, out c2);
                if (r == null || c2 != 200) r = Http.GetText(test, true, 12, null, out c2);
                if (r != null && c2 == 200 && r.IndexOf("/album/", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    if (log != null) log("JM 域名: " + h);
                    return h;
                }
            }
            if (log != null) log("JM 域名解析失败，回退 " + JmDefaults[0]);
            return JmDefaults[0];
        }
    }

    // ---------------- 标题处理 / 匹配 / 分级 ----------------
    internal static class Rank
    {
        public const int P_GROUP = 1;     // 汉化组 / 字幕组 / 官方中文
        public const int P_CN = 2;        // 汉化（未标明组织）
        public const int P_PERSONAL = 3;  // 个人汉化 / 机翻
        public const int P_JP = 4;        // 日文原版

        private static readonly string[] JunkTags = {
            "dl版","無修正","无修正","中国翻訳","中国翻译","中文","汉化","漢化","中譯","中译","翻译","翻譯",
            "digital","chinese","english","英訳","日本語","ongoing","進行中","进行中","completed","已完成",
            "decensored","uncensored","ai翻译","ai翻譯","机翻","機翻","修正版","黑条修正","无码","無碼",
            "单行本","單行本","同人志","同人誌","合集","整合","高清","全彩","zip","rar","7z","cbr","cbz"
        };

        public static string CleanInput(string raw)
        {
            if (raw == null) return "";
            string s = raw.Trim();
            s = Regex.Replace(s, @"\.(zip|rar|7z|cbr|cbz|pdf|epub)$", "", RegexOptions.IgnoreCase);
            s = s.Trim();
            return s;
        }

        // 生成候选检索词（从完整到关键字）
        public static List<string> BuildQueries(string raw)
        {
            List<string> qs = new List<string>();
            string s = CleanInput(raw);
            if (s.Length == 0) return qs;

            // 去掉括号里的垃圾标签
            string noTag = Regex.Replace(s, @"[\[\(（【]([^\[\]\(\)（）【】]{0,40})[\]\)）】]", delegate(Match m)
            {
                string inner = m.Groups[1].Value;
                foreach (string j in JunkTags)
                    if (inner.ToLower().IndexOf(j, StringComparison.OrdinalIgnoreCase) >= 0) return " ";
                return m.Value;
            });

            // 去掉残留的方括号包裹（作者、社团）
            string flat = Regex.Replace(noTag, @"[\[\]【】\(\)（）]", " ");
            flat = Regex.Replace(flat, @"\s+", " ").Trim();
            if (flat.Length >= 2 && !qs.Contains(flat)) qs.Add(flat);

            // 取最长的日文片段
            string[] segs = Regex.Split(noTag, @"[\[\]【】（）\(\)\s]+");
            string best = "";
            foreach (string seg in segs)
            {
                string t = Regex.Replace(seg, @"[\.\-_]+", " ").Trim();
                if (t.Length < 2) continue;
                if (IsJunkSegment(t)) continue;
                int jp = CountJp(t);
                if (jp > CountJp(best) || (jp == CountJp(best) && t.Length > best.Length)) best = t;
            }
            if (best.Length >= 2 && !qs.Contains(best)) qs.Add(best);

            // 按・ 或 空白 切出前半段
            string[] parts = Regex.Split(best, @"[・·\s]+");
            if (parts.Length > 1 && parts[0].Length >= 4 && !qs.Contains(parts[0])) qs.Add(parts[0]);

            // 截断兜底
            if (flat.Length > 14 && !qs.Contains(flat.Substring(0, 14))) qs.Add(flat.Substring(0, 14));
            if (qs.Count > 4) qs.RemoveRange(4, qs.Count - 4);
            return qs;
        }

        private static bool IsJunkSegment(string t)
        {
            string lo = t.ToLower();
            foreach (string j in JunkTags)
                if (lo == j.ToLower() || lo.IndexOf(j.ToLower(), StringComparison.OrdinalIgnoreCase) == 0 && t.Length < j.Length + 3)
                    return true;
            return false;
        }

        private static int CountJp(string s)
        {
            int n = 0;
            foreach (char c in s)
            {
                if ((c >= '\u3040' && c <= '\u30ff') || (c >= '\u4e00' && c <= '\u9fff')) n++;
                else if (char.IsLetterOrDigit(c)) n++;
            }
            return n;
        }

        public static string Norm(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            StringBuilder sb = new StringBuilder();
            s = s.ToLowerInvariant();
            foreach (char c in s)
            {
                if (c >= '！' && c <= '～') sb.Append((char)(c - 0xFEE0));
                else sb.Append(c);
            }
            string t = sb.ToString();
            t = Regex.Replace(t, @"\[[^\]]*\]", " ");
            t = Regex.Replace(t, @"\([^\)]*\)", " ");
            t = Regex.Replace(t, @"[^0-9a-z\u3040-\u30ff\u4e00-\u9fff]", "");
            return t;
        }

        public static double Sim(string a, string b)
        {
            string x = Norm(a), y = Norm(b);
            if (x.Length == 0 || y.Length == 0) return 0;
            if (x == y) return 1.0;
            if (x.Length >= 4 && y.IndexOf(x, StringComparison.Ordinal) >= 0) return 0.96;
            if (y.Length >= 4 && x.IndexOf(y, StringComparison.Ordinal) >= 0) return 0.93;
            HashSet<string> A = Bigrams(x), B = Bigrams(y);
            if (A.Count == 0 || B.Count == 0) return 0;
            int inter = 0;
            foreach (string k in A) if (B.Contains(k)) inter++;
            int uni = A.Count + B.Count - inter;
            double j = uni == 0 ? 0 : (double)inter / uni;
            // 长度差异过大打折
            double lenRatio = (double)Math.Min(x.Length, y.Length) / Math.Max(x.Length, y.Length);
            return j * (0.6 + 0.4 * lenRatio);
        }

        private static HashSet<string> Bigrams(string s)
        {
            HashSet<string> set = new HashSet<string>();
            for (int i = 0; i + 1 < s.Length; i++) set.Add(s.Substring(i, 2));
            if (s.Length == 1) set.Add(s);
            return set;
        }

        public static int Classify(string title, out string label)
        {
            string t = (title ?? "").ToLower();
            bool cn = false, grp = false, per = false;
            string[] cnMarks = { "中国翻訳", "中国翻译", "中文", "汉化", "漢化", "中譯", "中译", "翻譯", "翻译", "chinese", "中文版", "未来数位", "未來數位", "东立", "東立", "台湾", "台灣", "中文單行本" };
            string[] grpMarks = { "汉化组", "漢化組", "字幕组", "字幕組", "工作组", "工作室", "家族社", "汉化社", "漢化社", "team", "group", "扫图组", "掃圖組", "汉化組", "漫画组" };
            string[] perMarks = { "个人汉化", "個人漢化", "个人翻译", "個人翻譯", "个人重嵌", "个人制作", "personal translation", "personal scanlation", "personal work", "机翻", "機翻", "ai翻译", "ai翻譯", "自翻", "渣翻", "自己翻" };
            string[] official = { "未来数位", "未來數位", "东立", "東立", "青文", "角川", "尖端" };

            foreach (string m in cnMarks) if (t.IndexOf(m, StringComparison.OrdinalIgnoreCase) >= 0) { cn = true; break; }
            foreach (string m in grpMarks) if (t.IndexOf(m, StringComparison.OrdinalIgnoreCase) >= 0) { grp = true; break; }
            foreach (string m in perMarks) if (t.IndexOf(m, StringComparison.OrdinalIgnoreCase) >= 0) { per = true; break; }
            foreach (string m in official) if (t.IndexOf(m, StringComparison.OrdinalIgnoreCase) >= 0) { cn = true; grp = true; break; }

            if (!cn && (t.IndexOf("[]", StringComparison.Ordinal) < 0) && !grp) { label = "日文原版"; return P_JP; }
            if (cn)
            {
                if (grp) { label = "汉化组/字幕组"; return P_GROUP; }
                if (per) { label = "个人汉化"; return P_PERSONAL; }
                label = "汉化"; return P_CN;
            }
            label = "日文原版";
            return P_JP;
        }

        // 综合排序：先「非日文原版」，再「完全匹配」，再优先级，再相似度
        public static int CompareHits(Hit a, Hit b)
        {
            int la = a.Priority == P_JP ? 1 : 0;
            int lb = b.Priority == P_JP ? 1 : 0;
            if (la != lb) return la.CompareTo(lb);
            int ta = Tier(a), tb = Tier(b);
            if (ta != tb) return ta.CompareTo(tb);
            if (a.Priority != b.Priority) return a.Priority.CompareTo(b.Priority);
            if (Math.Abs(a.Score - b.Score) > 0.001) return b.Score.CompareTo(a.Score);
            int wa = SiteWeight(a.Site), wb = SiteWeight(b.Site);
            if (wa != wb) return wa.CompareTo(wb);
            return a.Title.Length.CompareTo(b.Title.Length);
        }

        private static int Tier(Hit h)
        {
            if (h.Score >= 0.985) return 0;   // 完全一致
            if (h.Score >= 0.90) return 1;    // 包含原名
            return 2;
        }

        public static int SiteWeight(string s)
        {
            if (s == "wnacg") return 0;
            if (s == "jm") return 1;
            return 2;
        }

        public static string SafeFileName(string name, int max)
        {
            if (string.IsNullOrEmpty(name)) name = "untitled";
            StringBuilder sb = new StringBuilder();
            char[] bad = System.IO.Path.GetInvalidFileNameChars();
            foreach (char c in name)
            {
                bool ok = true;
                foreach (char b in bad) if (c == b) { ok = false; break; }
                sb.Append(ok ? c : '_');
            }
            string s = sb.ToString().Trim().TrimEnd('.');
            if (s.Length > max) s = s.Substring(0, max);
            if (s.Length == 0) s = "untitled";
            return s;
        }
    }
}
