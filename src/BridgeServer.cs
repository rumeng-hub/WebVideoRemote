// 浏览器桥接服务：本机 127.0.0.1 上的极简 HTTP 服务，供浏览器扩展长轮询取指令。
// 有了它，抖音的「上下切换视频」「长按快进」就不用抢焦点注入按键了 —— 由网页里的脚本直接操作播放器。
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace WebVideoRemote
{
    class BridgeServer
    {
        public const int Port = 17777;

        static BridgeServer _instance;
        public static BridgeServer Instance
        {
            get
            {
                if (_instance == null) _instance = new BridgeServer();
                return _instance;
            }
        }

        TcpListener _listener;
        readonly object _lock = new object();
        // 按网站分队列：同时开着 B站 和抖音 时，指令必须发给对应的那个标签页
        readonly Dictionary<string, Queue<string>> _queues = new Dictionary<string, Queue<string>>();
        readonly Dictionary<string, int> _inFlight = new Dictionary<string, int>();
        readonly Dictionary<string, int> _lastPoll = new Dictionary<string, int>();
        volatile bool _started;

        public const string AnySite = "any";

        // exe 期望的桥接脚本版本（和 extension/content.js 里的 BRIDGE_VER 对应）
        public const string ExpectedVer = "1.12";

        public string LastState = "";
        public string LastSite = "";
        public string LastVersion = "";

        // 扩展是「长轮询」：一个请求挂 25 秒。只要有请求挂着就算已连接；
        // 有请求挂着就算已连接；没有挂起请求时，最近 15 秒内有过轮询也算
        // （旧版脚本每 5 秒才上报一次状态，窗口太小会误判成「没连接」）
        public bool ConnectedFor(string site)
        {
            if (!_started) return false;
            lock (_lock)
            {
                int n;
                if (_inFlight.TryGetValue(site, out n) && n > 0) return true;
                int t;
                if (_lastPoll.TryGetValue(site, out t) && unchecked(Environment.TickCount - t) < 15000) return true;
                return false;
            }
        }

        public bool Connected
        {
            get { return ConnectedFor("douyin") || ConnectedFor("bilibili"); }
        }

        public string ConnectedSites
        {
            get
            {
                var list = new List<string>();
                if (ConnectedFor("douyin")) list.Add("抖音");
                if (ConnectedFor("bilibili")) list.Add("B站");
                return list.Count == 0 ? "" : string.Join("/", list.ToArray());
            }
        }

        public void Start()
        {
            if (_started) return;
            try
            {
                _listener = new TcpListener(IPAddress.Loopback, Port);
                _listener.Start();
                _started = true;
                var t = new Thread(AcceptLoop) { IsBackground = true, Name = "WVRemoteBridge" };
                t.Start();
                Log.Write("浏览器桥接服务已监听 127.0.0.1:" + Port);
            }
            catch (Exception e)
            {
                Log.Write("浏览器桥接服务启动失败: " + e.Message + "（端口可能被占用）");
            }
        }

        void AcceptLoop()
        {
            while (true)
            {
                try
                {
                    var c = _listener.AcceptTcpClient();
                    ThreadPool.QueueUserWorkItem(Handle, c);
                }
                catch { Thread.Sleep(500); }
            }
        }

        public void Send(string cmd) { Send(cmd, AnySite); }

        public void Send(string cmd, string site)
        {
            if (string.IsNullOrEmpty(site)) site = AnySite;
            lock (_lock)
            {
                Queue<string> q;
                if (!_queues.TryGetValue(site, out q)) { q = new Queue<string>(); _queues[site] = q; }
                q.Enqueue(cmd);
            }
        }

        string Take(string site, int timeoutMs)
        {
            int deadline = unchecked(Environment.TickCount + timeoutMs);
            while (true)
            {
                lock (_lock)
                {
                    Queue<string> q;
                    if (_queues.TryGetValue(site, out q) && q.Count > 0) return q.Dequeue();
                    // 广播指令（不指定网站）谁先取到就谁执行
                    if (site != AnySite && _queues.TryGetValue(AnySite, out q) && q.Count > 0) return q.Dequeue();
                }
                if (unchecked(Environment.TickCount - deadline) >= 0) return null;
                Thread.Sleep(25);
            }
        }

        string Take(int timeoutMs) { return Take(AnySite, timeoutMs); }

        void MarkPoll(string site, bool start)
        {
            lock (_lock)
            {
                int n;
                _inFlight.TryGetValue(site, out n);
                _inFlight[site] = Math.Max(0, n + (start ? 1 : -1));
                _lastPoll[site] = Environment.TickCount;
                if (site != AnySite) LastSite = site;
            }
        }

        // 只记录「这个网站刚刚上报过」，不动长轮询计数。
        // /state 是脚本每 5 秒一次的状态上报，不是挂起中的轮询请求，
        // 之前误用 MarkPoll(site,false) 会把正在挂起的轮询计数扣掉，导致连接状态抖动。
        void NoteSite(string site)
        {
            lock (_lock)
            {
                _lastPoll[site] = Environment.TickCount;
                if (site != AnySite) LastSite = site;
            }
        }

        // 读完整一个 HTTP 请求（含 POST body）。
        // 之前只 Read 一次，body 被 TCP 拆包时 /state 会截断，版本与回执就解析不出来。
        static string ReadRequest(NetworkStream ns)
        {
            var ms = new System.IO.MemoryStream();
            var buf = new byte[4096];
            int headerEnd = -1, contentLength = 0;
            try { ns.ReadTimeout = 3000; } catch { }
            while (true)
            {
                int n;
                try { n = ns.Read(buf, 0, buf.Length); }
                catch { break; }
                if (n <= 0) break;
                ms.Write(buf, 0, n);

                if (headerEnd < 0)
                {
                    string hay = Encoding.ASCII.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                    headerEnd = hay.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                    if (headerEnd >= 0)
                    {
                        foreach (var line in hay.Substring(0, headerEnd).Split(new[] { "\r\n" }, StringSplitOptions.None))
                            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                int.TryParse(line.Substring(15).Trim(), out contentLength);
                    }
                }
                if (headerEnd >= 0 && (int)ms.Length - (headerEnd + 4) >= contentLength) break;
                if (ms.Length > 65536) break;
            }
            return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }

        void Handle(object state)
        {
            var client = (TcpClient)state;
            try
            {
                client.NoDelay = true;
                using (var ns = client.GetStream())
                {
                    string req = ReadRequest(ns);
                    if (req.Length == 0) return;

                    int sp1 = req.IndexOf(' ');
                    int sp2 = sp1 > 0 ? req.IndexOf(' ', sp1 + 1) : -1;
                    string method = sp1 > 0 ? req.Substring(0, sp1) : "GET";
                    string path = (sp1 > 0 && sp2 > sp1) ? req.Substring(sp1 + 1, sp2 - sp1 - 1) : "/";

                    // Origin 白名单：允许的只有「浏览器扩展自身」和我们支持的两个网站页面
                    // （内容脚本在部分浏览器版本里以页面 Origin 发请求）。
                    // 其它网页一律 403 —— 之前 Allow-Origin:* 时任何网站都能读状态、抢指令。
                    string origin = HeaderValue(req, "Origin");
                    if (!OriginAllowed(origin))
                    {
                        Log.Write("已拒绝桥接请求，来源: " + (origin.Length == 0 ? "(空)" : origin) + "  " + path);
                        Write(ns, 403, "{\"err\":\"origin\"}", null);
                        return;
                    }

                    if (method == "OPTIONS") { Write(ns, 204, "", origin); return; }  // 预检（含私有网络访问预检）

                    if (path.StartsWith("/ping"))
                    {
                        // 顺带把连接情况报给调用方（CLI 附着模式要拿它挑目标网站）
                        string dy = "", bl = "";
                        try { dy = ConnectedFor("douyin") ? "douyin" : ""; } catch { }
                        try { bl = ConnectedFor("bilibili") ? "bilibili" : ""; } catch { }
                        Write(ns, 200, "{\"ok\":true,\"app\":\"WebVideoRemote\",\"sites\":\""
                            + (dy.Length > 0 && bl.Length > 0 ? dy + "/" + bl : dy + bl)
                            + "\",\"ver\":\"" + LastVersion + "\",\"expect\":\"" + ExpectedVer + "\"}", origin);
                        return;
                    }

                    if (path.StartsWith("/send"))
                    {
                        // CLI 附着用（GUI 已在运行时转发指令）。必须 POST + 自定义头 + 无 Origin：
                        // 浏览器页面发得出自定义头（fetch），但那样就带 Origin 会被拦；
                        // img/script 这类简单请求带不了自定义头 —— 两条路都堵死。
                        bool cliHeader = req.IndexOf("\r\nX-WVR-CLI:", StringComparison.OrdinalIgnoreCase) >= 0;
                        if (method != "POST" || !cliHeader || !string.IsNullOrEmpty(origin))
                        {
                            Write(ns, 403, "{\"err\":\"forbidden\"}", origin);
                            return;
                        }
                        string sendCmd = QueryValue(path, "cmd");
                        string sendSite = QueryValue(path, "site");
                        if (sendCmd.Length == 0 || sendCmd.Length > 64)
                        {
                            Write(ns, 400, "{\"err\":\"badcmd\"}", origin);
                            return;
                        }
                        if (sendSite != "douyin" && sendSite != "bilibili") sendSite = AnySite;
                        Send(sendCmd, sendSite);
                        Log.Write("CLI 附着指令: " + sendCmd + " → " + sendSite);
                        Write(ns, 200, "{\"ok\":true}", origin);
                        return;
                    }

                    if (path.StartsWith("/next"))
                    {
                        // 扩展会带上自己是哪个网站：/next?site=douyin
                        string site = AnySite;
                        int qi = path.IndexOf("site=", StringComparison.OrdinalIgnoreCase);
                        if (qi >= 0)
                        {
                            string s = path.Substring(qi + 5);
                            int amp = s.IndexOf('&');
                            if (amp >= 0) s = s.Substring(0, amp);
                            s = s.Trim().ToLowerInvariant();
                            if (s == "douyin" || s == "bilibili") site = s;
                        }
                        // 兼容旧版脚本（轮询不带网站标识）：按它最近上报过的网站归类，
                        // 否则会被算成「不属于任何网站」→ 抖音的指令一律发不出去。
                        if (site == AnySite && (LastSite == "douyin" || LastSite == "bilibili")) site = LastSite;

                        MarkPoll(site, true);
                        string cmd;
                        try { cmd = Take(site, 25000); }
                        finally { MarkPoll(site, false); }
                        if (cmd == null) Write(ns, 204, "", origin);
                        else Write(ns, 200, "{\"cmd\":\"" + cmd + "\"}", origin);
                        return;
                    }

                    if (path.StartsWith("/state"))
                    {
                        int idx = req.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                        if (idx >= 0 && req.Length > idx + 4)
                        {
                            string body = req.Substring(idx + 4).Trim();
                            if (body.Length > 0 && body.Length < 800)
                            {
                                LastState = body;
                                // 指令回执写进日志，方便核对「脚本到底做了什么」
                                if (body.IndexOf("\"ack\"", StringComparison.Ordinal) >= 0) Log.Write("脚本回执: " + body);

                                string v = Field(body, "ver");
                                if (v.Length > 0 && v != LastVersion)
                                {
                                    LastVersion = v;
                                    Log.Write("浏览器脚本版本: " + v
                                        + (v == ExpectedVer ? "（与程序一致）" : "  ← 与程序期望的 " + ExpectedVer + " 不一致，请在 edge://extensions 里点「重新加载」并刷新页面"));
                                }

                                string site = body.IndexOf("\"site\":\"douyin\"", StringComparison.Ordinal) >= 0 ? "douyin"
                                            : body.IndexOf("bilibili", StringComparison.Ordinal) >= 0 ? "bilibili" : AnySite;
                                NoteSite(site);
                            }
                        }
                        Write(ns, 200, "{\"ok\":true}", origin);
                        return;
                    }

                    Write(ns, 404, "{\"err\":\"notfound\"}", origin);
                }
            }
            catch { }
            finally { try { client.Close(); } catch { } }
        }

        // 从请求头里取一个字段值（没有返回空串）
        static string HeaderValue(string req, string name)
        {
            string pat = "\r\n" + name + ":";
            int i = req.IndexOf(pat, StringComparison.OrdinalIgnoreCase);
            if (i < 0) return "";
            i += pat.Length;
            int end = req.IndexOf('\r', i);
            return (end < 0 ? req.Substring(i) : req.Substring(i, end - i)).Trim();
        }

        // Origin 是否在白名单内（空 = 非浏览器来源，本机进程，放行）
        static bool OriginAllowed(string origin)
        {
            if (string.IsNullOrEmpty(origin)) return true;
            string o = origin.Trim().ToLowerInvariant();
            if (o.StartsWith("chrome-extension://", StringComparison.Ordinal)) return true;
            if (o.StartsWith("moz-extension://", StringComparison.Ordinal)) return true;
            string host = o.StartsWith("https://", StringComparison.Ordinal) ? o.Substring(8)
                : o.StartsWith("http://", StringComparison.Ordinal) ? o.Substring(7) : o;
            int cut = host.IndexOfAny(new[] { '/', ':' });
            if (cut >= 0) host = host.Substring(0, cut);
            return host == "douyin.com" || host.EndsWith(".douyin.com")
                || host == "bilibili.com" || host.EndsWith(".bilibili.com");
        }

        // 从查询串里取一个参数值（URL 解码）
        static string QueryValue(string path, string key)
        {
            int qi = path.IndexOf(key + "=", StringComparison.OrdinalIgnoreCase);
            if (qi < 0) return "";
            string s = path.Substring(qi + key.Length + 1);
            int amp = s.IndexOf('&');
            if (amp >= 0) s = s.Substring(0, amp);
            try { return System.Uri.UnescapeDataString(s); }
            catch { return s; }
        }

        // 探测是否已有一个遥控器在跑（GUI 或别的 CLI 占着 17777），在的话返回它的 /ping 信息
        public static string PingInfo()
        {
            try
            {
                var req = (System.Net.HttpWebRequest)System.Net.WebRequest.Create(
                    "http://127.0.0.1:" + Port + "/ping?t=" + Environment.TickCount);
                req.Method = "GET";
                req.Timeout = 1200;
                req.ReadWriteTimeout = 1200;
                using (var resp = (System.Net.HttpWebResponse)req.GetResponse())
                using (var body = new System.IO.StreamReader(resp.GetResponseStream()))
                    return body.ReadToEnd();
            }
            catch { return ""; }
        }

        // 把指令转发给已经在跑的实例（CLI 附着模式用，不自己起服务）
        public static bool SendToRunning(string cmd, string site)
        {
            try
            {
                var req = (System.Net.HttpWebRequest)System.Net.WebRequest.Create(
                    "http://127.0.0.1:" + Port + "/send?cmd=" + System.Uri.EscapeDataString(cmd)
                    + "&site=" + System.Uri.EscapeDataString(string.IsNullOrEmpty(site) ? AnySite : site)
                    + "&t=" + Environment.TickCount);
                req.Method = "POST";
                req.Headers.Add("X-WVR-CLI", "1");
                req.ContentLength = 0;
                req.Timeout = 2500;
                req.ReadWriteTimeout = 2500;
                using (var resp = (System.Net.HttpWebResponse)req.GetResponse())
                    return resp != null && resp.StatusCode == System.Net.HttpStatusCode.OK;
            }
            catch { return false; }
        }

        // 从简单的 JSON 里取 "key":"value"（不引第三方库，够用就行；CLI 解析 /ping 用）
        public static string Field(string json, string key)
        {
            try
            {
                string pat = "\"" + key + "\"";
                int i = json.IndexOf(pat, StringComparison.Ordinal);
                if (i < 0) return "";
                i = json.IndexOf(':', i + pat.Length);
                if (i < 0) return "";
                int q1 = json.IndexOf('"', i + 1);
                if (q1 < 0) return "";
                int q2 = json.IndexOf('"', q1 + 1);
                if (q2 < 0) return "";
                return json.Substring(q1 + 1, q2 - q1 - 1);
            }
            catch { return ""; }
        }

        static void Write(NetworkStream ns, int code, string body, string origin)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(body ?? "");
            var sb = new StringBuilder();
            sb.Append("HTTP/1.1 ").Append(code).Append(code == 200 ? " OK" : code == 204 ? " No Content" : " Not Found").Append("\r\n");
            // 只回显白名单内的 Origin：不再是 *，其它网页的跨域请求直接被浏览器挡掉
            if (!string.IsNullOrEmpty(origin))
                sb.Append("Access-Control-Allow-Origin: ").Append(origin).Append("\r\n");
            sb.Append("Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n");
            sb.Append("Access-Control-Allow-Headers: Content-Type\r\n");
            sb.Append("Access-Control-Allow-Private-Network: true\r\n");
            sb.Append("Cache-Control: no-store\r\n");
            sb.Append("Content-Type: application/json; charset=utf-8\r\n");
            sb.Append("Content-Length: ").Append(bytes.Length).Append("\r\n");
            sb.Append("Connection: close\r\n\r\n");
            byte[] head = Encoding.ASCII.GetBytes(sb.ToString());
            ns.Write(head, 0, head.Length);
            if (bytes.Length > 0) ns.Write(bytes, 0, bytes.Length);
            ns.Flush();
        }
    }
}
