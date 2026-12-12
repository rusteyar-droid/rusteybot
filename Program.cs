using System.Diagnostics;
using System.IO.Compression;
using System.Net.Sockets;
using System.Text;
using Multiplicity.Packets;

namespace TerrariaBot;

internal static class Program
{

    private static int _lastApiPort = -1;
    private static DateTime _lastApiCheck = DateTime.MinValue;


    private static DateTime _lastPowerAttempt = DateTime.MinValue;

    private static bool InsideWarmWindow()
    {
        var cairo = DateTime.UtcNow.AddHours(2);
        return cairo.Hour >= 18 || cairo.Hour < 8;
    }

    private static async Task TryPowerStartAsync()
    {
        string? key = Environment.GetEnvironmentVariable("FALIX_POWER_KEY");
        if (string.IsNullOrWhiteSpace(key)) return;
        if (!InsideWarmWindow()) return;
        if ((DateTime.UtcNow - _lastPowerAttempt).TotalMinutes < 5) return;
        _lastPowerAttempt = DateTime.UtcNow;
        string sid = Environment.GetEnvironmentVariable("FALIX_SERVER_ID") ?? "3606201";
        string baseUrl = "https://client.falixnodes.net/api/v2/servers/" + sid;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer " + key);
            http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
            var st = await http.GetStringAsync(baseUrl + "/status");
            using var doc = System.Text.Json.JsonDocument.Parse(st);
            var root = doc.RootElement;
            var data = (root.ValueKind == System.Text.Json.JsonValueKind.Object && root.TryGetProperty("data", out var dd)) ? dd : root;
            string state = data.TryGetProperty("state", out var se) ? (se.GetString() ?? "") : "";
            if (state != "offline")
            {
                Console.WriteLine($"[power] server state is '{state}', not starting it");
                return;
            }
            using var content = new StringContent("{\"signal\":\"start\"}", System.Text.Encoding.UTF8, "application/json");
            var resp = await http.PostAsync(baseUrl + "/power", content);
            string body = await resp.Content.ReadAsStringAsync();
            if (body.Length > 200) body = body.Substring(0, 200);
            Console.WriteLine($"[power] start request -> HTTP {(int)resp.StatusCode} {body}");
        }
        catch (Exception ex) { Console.WriteLine("[power] start failed: " + ex.Message); }
    }

    private static async Task<int> ResolvePortAsync(int currentPort)
    {
        string? key = Environment.GetEnvironmentVariable("FALIX_API_KEY");
        if (string.IsNullOrWhiteSpace(key)) return currentPort;
        if ((DateTime.UtcNow - _lastApiCheck).TotalSeconds < 20 && _lastApiPort > 0) return _lastApiPort;
        string sid = Environment.GetEnvironmentVariable("FALIX_SERVER_ID") ?? "3606201";
        _lastApiCheck = DateTime.UtcNow;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
            http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer " + key);
            http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
            var resp = await http.GetAsync("https://client.falixnodes.net/api/v2/servers/" + sid);
            if (!resp.IsSuccessStatusCode)
            {
                Console.WriteLine($"[api] port lookup HTTP {(int)resp.StatusCode}");
                return currentPort;
            }
            using var doc = System.Text.Json.JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            var data = (root.ValueKind == System.Text.Json.JsonValueKind.Object && root.TryGetProperty("data", out var dd)) ? dd : root;
            if (data.ValueKind == System.Text.Json.JsonValueKind.Object && data.TryGetProperty("allocation", out var alloc)
                && alloc.ValueKind == System.Text.Json.JsonValueKind.Object && alloc.TryGetProperty("port", out var p)
                && p.TryGetInt32(out int np) && np > 0)
            {
                _lastApiPort = np;
                if (np != currentPort) Console.WriteLine($"[api] port {np} (was {currentPort})");
                return np;
            }
            Console.WriteLine("[api] no allocation in response");
        }
        catch (Exception ex) { Console.WriteLine("[api] port lookup failed: " + ex.Message); }
        return currentPort;
    }

    internal static volatile bool JoinNow;

    private static async Task<int> Main(string[] args)
    {
        string host = args.Length > 0 ? args[0] : (Environment.GetEnvironmentVariable("BOT_HOST") ?? "127.0.0.1");
        int port = args.Length > 1 ? int.Parse(args[1]) : int.Parse(Environment.GetEnvironmentVariable("BOT_PORT") ?? "7777");
        string name = args.Length > 2 ? args[2] : "RusteyBot";

        var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        int healthPort = int.Parse(Environment.GetEnvironmentVariable("PORT") ?? "0");
        if (healthPort > 0)
        {
            _ = Task.Run(async () =>
            {
                var l = new TcpListener(System.Net.IPAddress.Any, healthPort);
                l.Start();
                while (!cts.IsCancellationRequested)
                {
                    var c = await l.AcceptTcpClientAsync(cts.Token);
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using var st = c.GetStream();
                            var buf = new byte[4096];
                            int n = await st.ReadAsync(buf, 0, buf.Length, cts.Token);
                            string req = Encoding.UTF8.GetString(buf, 0, n);
                            string body = "ok";
                            string ctype = "text/plain";
                            int status = 200;
                            if (req.StartsWith("POST /cmd") || req.StartsWith("GET /state"))
                            {
                                ctype = "application/json";
                                string token = Environment.GetEnvironmentVariable("CMD_TOKEN") ?? "";
                                string sent = "";
                                foreach (var ln in req.Split('\n'))
                                    if (ln.StartsWith("x-cmd-token:", StringComparison.OrdinalIgnoreCase)) sent = ln.Substring(12).Trim();
                                bool authed = token.Length >= 20 && sent.Length == token.Length
                                    && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(sent), Encoding.UTF8.GetBytes(token));
                                if (!authed)
                                {
                                    status = 401; body = "{\"ok\":false,\"error\":\"unauthorized\"}";
                                    Console.WriteLine("[http] rejected request without a valid token");
                                    await Task.Delay(800, cts.Token);
                                }
                                else if (req.StartsWith("GET /state"))
                                    body = Bot.Current?.StateJson() ?? "{\"in_world\":false}";
                                else
                                {
                                    int bi = req.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                                    string payload = bi >= 0 ? req.Substring(bi + 4) : "";
                                    string cmdText = "";
                                    try { cmdText = System.Text.Json.JsonDocument.Parse(payload).RootElement.GetProperty("text").GetString() ?? ""; } catch { }
                                    if (cmdText.Length == 0) { status = 400; body = "{\"ok\":false,\"error\":\"send {\\\"text\\\":\\\"...\\\"}\"}"; }
                                    else
                                    {
                                        var r = Bot.Current == null ? (false, "{\"ok\":false,\"error\":\"bot not running\"}") : await Bot.Current.RunHttpCommand(cmdText);
                                        if (!r.Item1) status = 409;
                                        body = r.Item2;
                                    }
                                }
                            }
                            else if (req.StartsWith("GET /join"))
                            {
                                JoinNow = true;
                                body = Bot.LastState == "in world" ? "already-in-world" : "join-requested";
                                Console.WriteLine($"[join] request -> {body} (state {Bot.LastState})");
                            }
                            var bodyBytes = Encoding.UTF8.GetBytes(body);
                            var head = Encoding.UTF8.GetBytes($"HTTP/1.1 {status} X\r\nContent-Length: {bodyBytes.Length}\r\nContent-Type: {ctype}\r\nConnection: close\r\n\r\n");
                            await st.WriteAsync(head, 0, head.Length, cts.Token);
                            await st.WriteAsync(bodyBytes, 0, bodyBytes.Length, cts.Token);
                            await st.FlushAsync(cts.Token);
                        }
                        catch { }
                    });
                }
            });
        }

        // Render's free web service sleeps after 15 minutes with no incoming requests, and that
        // kills the Terraria session. Ping our own URL every 8 minutes so there is always traffic.
        _ = Task.Run(async () =>
        {
            string baseUrl = Environment.GetEnvironmentVariable("RENDER_EXTERNAL_URL") ?? "";
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                string p = Environment.GetEnvironmentVariable("PORT") ?? "0";
                if (p == "0") return;
                baseUrl = "http://127.0.0.1:" + p;
            }
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
            string url = baseUrl.TrimEnd('/') + "/health";
            double mins = double.TryParse(Environment.GetEnvironmentVariable("KEEPALIVE_MINUTES"), out var km) && km > 0 ? km : 8;
            while (!cts.IsCancellationRequested)
            {
                try { await Task.Delay(TimeSpan.FromMinutes(mins), cts.Token); } catch { return; }
                if (!Bot.InWarmWindow() && (DateTime.UtcNow - Bot.LastOtherPlayer).TotalMinutes > 60)
                {
                    Console.WriteLine("[keepalive] outside the evening window and no player for an hour, pulse is off");
                    continue;
                }
                try
                {
                    var resp = await http.GetAsync(url);
                    Console.WriteLine($"[keepalive] GET {url} -> {(int)resp.StatusCode}");
                }
                catch (Exception ex) { Console.WriteLine($"[keepalive] GET {url} failed: {ex.Message}"); }
            }
        });

        DateTime sessionStart = DateTime.UtcNow;
        int consecutiveFailures = 0;
        while (!cts.IsCancellationRequested)
        {
            using (var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
            {
                Bot? bot = null;
                sessionStart = DateTime.UtcNow;
                try
                {
                    port = await ResolvePortAsync(port);
                    if (consecutiveFailures >= 2) await TryPowerStartAsync();
                    bot = new Bot(host, port, name);
                    await bot.RunAsync(sessionCts.Token);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { Console.WriteLine($"[reconnect] {ex.GetType().Name}: {ex.Message}"); }
                finally
                {
                    sessionCts.Cancel();
                    bot?.Close();
                }
            }
            if ((DateTime.UtcNow - sessionStart).TotalSeconds < 20) consecutiveFailures++; else consecutiveFailures = 0;
            if (cts.IsCancellationRequested) break;
            if (JoinNow) { JoinNow = false; Console.WriteLine("[join] reconnecting immediately"); continue; }
            int wait = (DateTime.UtcNow - sessionStart).TotalSeconds < 5 ? 30 : 15;
            if (Bot.LastDisconnect.Contains("already on this server")) wait = 60;
            Console.WriteLine($"[reconnect] reconnecting in {wait}s...");
            for (int i = 0; i < wait; i++)
            {
                if (cts.IsCancellationRequested) return 0;
                if (JoinNow) { JoinNow = false; Console.WriteLine("[join] reconnecting immediately"); break; }
                try { await Task.Delay(1000, cts.Token); } catch { return 0; }
            }
        }
        return 0;
    }
}

internal sealed class Bot
{
    private const int Protocol = 329;
    private readonly string _host;
    private readonly int _port;
    private readonly string _name;

    public static string LastDisconnect = "";
    // last time a player other than us was seen in the world (drives the keepalive pulse)
    public static DateTime LastOtherPlayer = DateTime.MinValue;
    private TcpClient? _tcp;
    private NetworkStream? _stream;
    private byte _slot;
    private readonly Dictionary<long, ushort> _tiles = new();
    private static readonly ulong[] FrameImportant =
    {
        0x2086041EBD3FFC38, 0x600647FFFFFEE780, 0x0F0478200021EFF3, 0x40FFFA981F968200,
        0xF47FFFFFEFF8E000, 0x17F01FDC200EC019, 0x3FF83B987C600FFC, 0xE60A6FF118FFE3F0,
        0x3FB1DFFBC43EFFC0, 0xA5E1FBFFFFFFFFF8, 0xFDE0000003977FFD, 0x00038000207B1FEF,
    };

    private const ushort Air = 0xFFFF;
    private readonly HashSet<long> _skip = new();
    private bool _preferRight = true;
    private DateTime _skipReset = DateTime.UtcNow;
    private int _woodChopped;
    private int _oreMined;
    private int _digBudget = 3;
    private int _dryExplore;
    private int _unreachable;
    private DateTime _lastChatReply = DateTime.MinValue;
    private string _busy = "walking around looking for trees";
    private readonly Dictionary<int, (float x, float y, long seen, int target, float speed)> _npcs = new();
    private int _fightingSlot = -1;
    private DateTime _lastFight = DateTime.MinValue;
    private int _kills;
    private static readonly bool _debugNpc = Environment.GetEnvironmentVariable("BOT_DEBUG_NPC") == "1";
    private static long Key(int x, int y) => ((long)x << 32) ^ (uint)y;
    private static bool FrameImp(int t) => t < 754 && (FrameImportant[t / 64] & (1UL << (t % 64))) != 0;
    private readonly Dictionary<byte, string> _names = new();
    private readonly HashSet<string> _greeted = new();
    private readonly Dictionary<byte, (float x, float y)> _otherPos = new();
    internal static volatile string LastState = "connecting";
    private static readonly bool _debugP13 = Environment.GetEnvironmentVariable("BOT_DEBUG_P13") == "1";
    private static readonly bool _debugPkts = Environment.GetEnvironmentVariable("BOT_DEBUG_PKTS") == "1";
    private volatile bool _autonomy = Environment.GetEnvironmentVariable("BOT_AUTONOMY") == "1";
    private readonly List<string> _owners = (Environment.GetEnvironmentVariable("BOT_OWNER") ?? "")
        .Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
    private short _spawnX, _spawnY;
    private short _maxTilesX, _maxTilesY;
    private float _px, _py;
    private bool _spawned, _askedSections;
    private readonly HashSet<(int, int)> _askedMap = new();
    private readonly object _sendLock = new();
    private readonly SemaphoreSlim _actionLock = new(1, 1);
    private readonly Random _rng = new();

    public Bot(string host, int port, string name) { _host = host; _port = port; _name = name; Current = this; }

    // ---- authenticated HTTP control (POST /cmd, GET /state) ----
    internal static Bot? Current;
    private readonly object _capLock = new();
    private List<string>? _capture;
    private string _lastCmdText = "";
    private DateTime _lastCmdAt = DateTime.MinValue;
    private string _lastCmdSource = "";
    private string _lastReply = "";
    private readonly SemaphoreSlim _httpCmdLock = new(1, 1);

    internal async Task<(bool ok, string json)> RunHttpCommand(string text)
    {
        if (LastState != "in world") return (false, "{\"ok\":false,\"error\":\"kareem is not in the world right now\"}");
        if (string.IsNullOrWhiteSpace(text) || text.Length > 200) return (false, "{\"ok\":false,\"error\":\"bad text\"}");
        if (!await _httpCmdLock.WaitAsync(0)) return (false, "{\"ok\":false,\"error\":\"another command is running\"}");
        try
        {
            var cap = new List<string>();
            lock (_capLock) _capture = cap;
            _lastCmdText = text; _lastCmdAt = DateTime.UtcNow; _lastCmdSource = "http";
            Log($"http command accepted: {text}");
            var task = Task.Run(() => HandleCommand(text, CancellationToken.None));
            var done = await Task.WhenAny(task, Task.Delay(40000)) == task;
            string err = "";
            if (done && task.IsFaulted) err = task.Exception?.GetBaseException().Message ?? "failed";
            await Task.Delay(300);
            string reply;
            lock (_capLock) { reply = string.Join(" | ", cap); _capture = null; }
            _lastReply = reply;
            Log($"http command {(done ? "finished" : "still running")}: {text} -> {reply}");
            return (true, "{\"ok\":true,\"accepted\":true,\"finished\":" + (done ? "true" : "false") + ",\"reply\":" + JsonStr(reply) + (err.Length > 0 ? ",\"error\":" + JsonStr(err) : "") + "}");
        }
        finally { _httpCmdLock.Release(); }
    }

    internal static string JsonStr(string v)
    {
        var sb = new StringBuilder("\"");
        foreach (char c in v)
        {
            if (c == '"' || c == '\\') sb.Append('\\').Append(c);
            else if (c < 32) sb.Append(' ');
            else sb.Append(c);
        }
        return sb.Append('"').ToString();
    }

    internal string StateJson()
    {
        byte os = OwnerSlot();
        string dist = "null";
        if (os != 255 && _otherPos.TryGetValue(os, out var op))
            dist = ((int)Math.Round(Math.Sqrt(Math.Pow(op.x - _px, 2) + Math.Pow(op.y - _py, 2)) / 16.0)).ToString();
        return "{\"in_world\":" + (LastState == "in world" ? "true" : "false")
            + ",\"tile_x\":" + TileX() + ",\"tile_y\":" + TileY()
            + ",\"hp\":" + _hp + ",\"max_hp\":" + _maxHp
            + ",\"owner_visible\":" + (os != 255 ? "true" : "false")
            + ",\"distance_to_owner_tiles\":" + dist
            + ",\"autonomy\":" + (_autonomy ? "true" : "false")
            + ",\"last_command\":" + JsonStr(_lastCmdText)
            + ",\"last_command_source\":" + JsonStr(_lastCmdSource)
            + ",\"last_command_seconds_ago\":" + (_lastCmdAt == DateTime.MinValue ? "null" : ((int)(DateTime.UtcNow - _lastCmdAt).TotalSeconds).ToString())
            + ",\"last_reply\":" + JsonStr(_lastReply) + "}";
    }

    private static string PktName(byte id) => id < 200 ? ((PacketTypes)id).ToString() : "id" + id;
    private static void Log(string s) => Console.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] {s}");

    private void Send(TerrariaPacket p)
    {
        byte[] body = p.ToArray(includeHeader: false);
        if (body.Length == 0 || body[0] != p.Id)
        {
            var withType = new byte[body.Length + 1];
            withType[0] = p.Id;
            Array.Copy(body, 0, withType, 1, body.Length);
            body = withType;
        }
        int total = body.Length + 2;
        var bytes = new byte[total];
        bytes[0] = (byte)(total & 0xFF);
        bytes[1] = (byte)((total >> 8) & 0xFF);
        Array.Copy(body, 0, bytes, 2, body.Length);
        lock (_sendLock) { _stream!.Write(bytes, 0, bytes.Length); _stream.Flush(); }
        if (p.Id != 13) Log($"  -> {PktName(p.Id)} ({bytes.Length}b)");
    }

    private void Say(string text)
    {
        Log($"CHAT OUT: {text}");
        lock (_capLock) _capture?.Add(text);
        Send(new LoadNetModule
        {
            LoadedModule = new NetTextModule
            {
                PayloadKind = NetTextModulePayloadKind.ClientChatMessage,
                ChatMessage = text,
            }
        });
    }

    public async Task RunAsync(CancellationToken ct)
    {
        _tcp = new TcpClient { NoDelay = true };
        LastState = "connecting";
        Log($"connecting {_host}:{_port} ...");
        await _tcp.ConnectAsync(_host, _port, ct);
        _stream = _tcp.GetStream();
        Log("tcp connected");
        Send(new ConnectRequest { Version = "Terraria" + Protocol });
        var readerTask = Task.Run(() => ReadLoop(ct), ct);

        var deadline = DateTime.UtcNow.AddSeconds(25);
        while (!_spawned && DateTime.UtcNow < deadline && !ct.IsCancellationRequested) await Task.Delay(100, ct);
        if (!_spawned) { Log("FAILED: never spawned"); return; }
        await Task.Delay(700, ct);
        Log($"spawned at tile ({_spawnX},{_spawnY})");

        // Keep-alive: the server drops clients that send nothing for a few minutes.
        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try { await Task.Delay(3000, ct); } catch { break; }
                try { SendUpdate(0f, UpdatePlayerControlFlags.None); } catch { break; }
            }
        }, ct);

        var sayMode = Environment.GetEnvironmentVariable("BOT_SAY");
        if (!string.IsNullOrEmpty(sayMode))
        {
            await Task.Delay(1500, ct);
            Log("RAW SAY: " + sayMode);
            Say(sayMode);
            await Task.Delay(8000, ct);
            return;
        }
        Say(_autonomy ? $"hey! I am {_name}. gonna chop some wood, tell me if you need me."
                      : $"hey! I am {_name}. standing here waiting for orders.");

        if (Environment.GetEnvironmentVariable("BOT_STAND_PICK") == "1")
        {
            _autonomy = true;
            _ = Task.Run(async () =>
            {
            await Task.Delay(12000, ct);
            for (int i = 0; i < 60; i++)
            {
                if (_ground.Count > 0)
                {
                    var tgt = _ground.OrderBy(g => Math.Abs(g.Value.x - _px) + Math.Abs(g.Value.y - _py)).First();
                    float dx = tgt.Value.x - _px;
                    Log($"standpick #{tgt.Key} id{tgt.Value.type} dx={dx:F0} dy={tgt.Value.y - _py:F0} inv={_inv.Count}");
                    if (Math.Abs(dx) > 6f)
                    {
                        var st = new byte[1];
                        await StepForward(dx > 0 ? +1 : -1, ct);
                    }
                }
                else Log("standpick: no items known");
                await Task.Delay(400, ct);
            }
            Log("standpick done, inventory slots: " + _inv.Count);
            }, ct);
        }

        if (Environment.GetEnvironmentVariable("BOT_TEST_DROP") == "1")
        {
            await Task.Delay(2500, ct);
            SendSlot(1, 71, 5);
            await Task.Delay(1200, ct);
            Log("test: dropping a coin stack to check the ItemDrop packet");
            _px += 96f;   // drop it a few tiles away so the other client has to walk to it
            DropItem(71, 5, 0);
            await Task.Delay(3000, ct);
            Log("test: drop check finished");
            return;
        }

        if (Environment.GetEnvironmentVariable("BOT_TEST_LOOT") == "1")
        {
            await Task.Delay(9000, ct);
            for (int i = 0; i < 3; i++)
            {
                Send(new ItemDrop
                {
                    ItemIndex = 71, PositionX = _px + 96f, PositionY = _py - 8f,
                    VelocityX = 0f, VelocityY = 0f, Stack = 1, Prefix = 0,
                    Flags = (WorldItemSyncFlags)0, ItemNetId = (short)(_netItemId++),
                });
                await Task.Delay(400, ct);
            }
            Log("test: dropped 3 coins about 6 tiles to the right");
        }

        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BOT_TEST_CHEST")))
        {
            await Task.Delay(9000, ct);
            SendSlot(5, 71, 5); _inv[5] = (71, 5, 0);
            SendSlot(6, 188, 3); _inv[6] = (188, 3, 0);
            Log("test: bag has coins in slot 5 and potions in slot 6");
            for (int sy = 0; sy < 1200; sy += 150)
                for (int sx = 0; sx < 4200; sx += 200)
                {
                    if (_askedMap.Add((sx, sy))) Send(new TileGetSection { X = (short)sx, Y = (short)sy, Team = 0 });
                    await Task.Delay(40, ct);
                    var ch = FindChestsAnywhere();
                    if (ch.Count > 0) { sy = 99999; break; }
                }
            await Task.Delay(3000, ct);
            var cc = FindChestsAnywhere();
            Log($"test: chests found in loaded map: {cc.Count}");
            if (cc.Count > 0)
            {
                _px = (cc[0].x - 2) * 16f; _py = (cc[0].y + 1) * 16f;
                SendUpdate(0f, UpdatePlayerControlFlags.None);
                await Task.Delay(1500, ct);
                Log($"test: moved next to chest, now at ({TileX()},{TileY()})");
                if (Environment.GetEnvironmentVariable("BOT_TEST_CHEST") == "1") await DepositToChest(ct);
            }
        }

        if (Environment.GetEnvironmentVariable("BOT_TEST_WEAPON") == "1")
        {
            await Task.Delay(9000, ct);   // let the server's own inventory sync land first
            SendSlot(3, 3508, 1);
            _inv[3] = (3508, 1, 0);
            int ws = BestWeaponSlot(out short wid);
            Log($"test: weapon slot {ws} id{wid} (expected 3 / 3508)");
            var swW = DateTime.UtcNow;
            while ((DateTime.UtcNow - swW).TotalSeconds < 25 && !ct.IsCancellationRequested)
            {
                if (!await FightNearest(ct)) await Task.Delay(800, ct);
            }
            Log($"test: weapon run done, selected={_selectedItem}");
            return;
        }

        if (Environment.GetEnvironmentVariable("BOT_TEST_POTION") == "1")
        {
            await Task.Delay(3000, ct);
            _hp = 40;
            Send(new PlayerHp { PlayerId = _slot, Hp = 40, MaxHp = (short)_maxHp });
            SendSlot(2, 188, 3);
            _inv[2] = (188, 3, 0);
            await Task.Delay(800, ct);
            Log($"test: hp forced to {_hp}, potion id188 x3 in slot 2");
            TryDrinkPotion(true);
            await Task.Delay(2500, ct);
            Log($"test: after drink hp={_hp} slot2={(_inv.TryGetValue(2, out var s2) ? "x" + s2.stack : "empty")}");
            return;
        }

        if (Environment.GetEnvironmentVariable("BOT_TEST_DEATH") == "1")
        {
            await Task.Delay(4000, ct);
            Log("test: forcing death");
            OnDeath("test");
            await Task.Delay(14000, ct);
            Log($"test: after death spawned={_spawned} deaths={_deaths} tile=({TileX()},{TileY()})");
            return;
        }

        // Planner: pick its own goal from the decoded map instead of following orders.
        // Goals: chop wood, explore the surface for more trees, mine ore it can see,
        // dig a shaft when it has wood, and climb back out when it has gone too deep.
        _ = Task.Run(async () =>
        {
            int exploreDir = +1;
            while (!ct.IsCancellationRequested)
            {
                if (!await _actionLock.WaitAsync(0)) { try { await Task.Delay(700, ct); } catch { return; } continue; }
                try
                {
                    if (!_spawned)
                    {
                        try { await Task.Delay(500, ct); } catch { return; }
                        continue;
                    }
                    // Get hit by something? Hit back instead of standing there taking it.
                    if ((DateTime.UtcNow - _lastHurt).TotalSeconds < 15 && await FightNearest(ct))
                    {
                        continue;
                    }
                    if (!_autonomy)
                    {
                        byte oslot = OwnerSlot();
                        bool ownerHere = oslot != 255 && _otherPos.TryGetValue(oslot, out _);
                        if (ownerHere && MonsterNearOwner())
                        {
                            _busy = "defending abaaty from a monster";
                            Log("goal: defend owner - monster close to abaaty");
                            if (await FightNearest(ct)) continue;
                        }
                        if (ownerHere && _otherPos.TryGetValue(oslot, out var op))
                        {
                            int otx = (int)Math.Floor(op.x / 16f);
                            int oty = (int)Math.Floor(op.y / 16f);
                            int dist = otx - TileX();
                            int dy = oty - TileY();
                            if (Math.Abs(dist) > 6 || Math.Abs(dy) > 8)
                            {
                                _busy = "following abaaty";
                                Log($"goal: follow owner, {dist} tiles away at ({otx},{oty})");
                                int dir = dist > 0 ? +1 : -1;
                                for (int st = 0; st < 6 && !ct.IsCancellationRequested; st++)
                                {
                                    if (Math.Abs(((int)Math.Floor(op.x / 16f)) - TileX()) <= 6) break;
                                    if (!await StepForward(dir, ct)) break;
                                }
                                SendUpdate(0f, UpdatePlayerControlFlags.None);
                                continue;
                            }
                            // Imitation: join in whatever abaaty is working on around them.
                            var otree = FindTree(otx, oty, 8);
                            if (otree != null && Math.Abs(otree.Value.x - TileX()) <= 9)
                            {
                                _busy = "chopping next to abaaty";
                                Log($"goal: imitate - chop tree at ({otree.Value.x},{otree.Value.y}) near abaaty ({otx},{oty})");
                                await ChopTree(otree.Value.x, otree.Value.y, ct);
                                continue;
                            }
                            var oore = FindOre(otx, oty, 6);
                            if (oore != null && Math.Abs(oore.Value.x - TileX()) <= 9)
                            {
                                _busy = "mining next to abaaty";
                                Log($"goal: imitate - mine ore at ({oore.Value.x},{oore.Value.y}) near abaaty ({otx},{oty})");
                                await MineTo(oore.Value.x, oore.Value.y, ct);
                                continue;
                            }
                            if (dy > 6 && Math.Abs(dist) <= 3)
                            {
                                _busy = "digging down to abaaty";
                                Log($"goal: imitate - abaaty is {dy} tiles below, digging down to him");
                                await DigShaft(ct);
                                continue;
                            }
                            _busy = "standing near abaaty";
                            TryDrinkPotion();
                    TryPickup();
                            SendUpdate(0f, UpdatePlayerControlFlags.None);
                            try { await Task.Delay(600, ct); } catch { return; }
                            continue;
                        }
                        _busy = "standing still, waiting for orders";
                        TryDrinkPotion();
                    TryPickup();
                        SendUpdate(0f, UpdatePlayerControlFlags.None);
                        try { await Task.Delay(800, ct); } catch { return; }
                        continue;
                    }
                    if ((DateTime.UtcNow - _skipReset).TotalSeconds > 90) { _skip.Clear(); _skipReset = DateTime.UtcNow; }
                    SettleOnGround();
                    // walk-to-loot is built but not verified yet; keep it off until a local run proves it:
                    if (await GrabNearbyLoot(ct)) continue;
                    int px = TileX(), py = TileY();
                    int depth = py - _spawnY;
                    if (TileAt(px, py + 1) == -2 && TileAt(px, py + 2) == -2)
                    {
                        Log("map not loaded here yet, waiting");
                        EnsureMapAround();
                        await Task.Delay(700, ct);
                    }

                    if ((DateTime.UtcNow - _lastFight).TotalSeconds > 3 && await FightNearest(ct))
                    {
                        continue;
                    }
                    var tree = FindTree(px, py, 70);
                    var ore = tree == null ? FindOre(px, py, 30) : null;
                    TryDrinkPotion();
                    TryPickup();
                    if (_dug.Count > 0) await RefillDug(ct);
                    if (tree != null)
                    {
                        _busy = "chopping wood right now";
                        Log($"goal: wood - tree at ({tree.Value.x},{tree.Value.y}) from ({px},{py})");
                        await ChopTree(tree.Value.x, tree.Value.y, ct);
                    }
                    else if (depth > 4 && _unreachable >= 3)
                    {
                        _unreachable = 0;
                        Log($"trees out of reach from depth {depth}, climbing out");
                        await ClimbToSurface(ct);
                    }
                    else if (depth > 12)
                    {
                        _busy = "heading back up to the surface";
                        Log($"goal: back to the surface, depth {depth} at ({px},{py})");
                        await ClimbToSurface(ct);
                    }
                    else if (ore != null)
                    {
                        _busy = "going for some ore I spotted";
                        int ox = ore.Value.x, oy = ore.Value.y;
                        Log($"goal: ore tile {TileAt(ox, oy)} at ({ox},{oy})");
                        if (depth > 4 && oy > py + 4 && Math.Abs(ox - px) <= 2)
                        {
                            _busy = "digging a narrow shaft down to ore";
                            Log($"goal: narrow shaft straight down to ore at ({ox},{oy}) from ({px},{py})");
                            await DigShaft(ct);
                        }
                        else
                        {
                            await MineTo(ox, oy, ct);
                        }
                    }
                    else
                    {
                        _busy = "walking around looking for trees";
                        Log($"goal: explore the surface, dir {exploreDir} from ({px},{py})");
                        if (!await ExploreSurface(exploreDir, 80, ct)) exploreDir = -exploreDir;
                        _dryExplore++;
                    }
                }
                catch (OperationCanceledException) { return; }
                finally { _actionLock.Release(); }
                try { await Task.Delay(250, ct); } catch { return; }
            }
        }, ct);
        // Stay alive and listen for commands (the parent may also type them on stdin).
        var stdinTask = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                var line = Console.ReadLine();
                if (line == null) break;
                if (!string.IsNullOrWhiteSpace(line)) await HandleCommand(line, ct);
            }
        }, ct);

        // Stay connected until the socket dies. A closed stdin (e.g. in a container)
        // must not tear down the session; stdin is only an optional manual-command channel.
        await readerTask;
    }

    // One normal form for every command match: lower-case English, and fold the Arabic
    // letter variants people type interchangeably (ya/alef-maqsura, hamza alefs, ta-marbuta)
    // so "تعالي" and "تعالى" hit the same check.
    private static string Norm(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (char ch in s.Trim().ToLowerInvariant())
        {
            char c = ch;
            if (c == '\u0649') c = '\u064A';
            else if (c == '\u0623' || c == '\u0625' || c == '\u0622') c = '\u0627';
            else if (c == '\u0629') c = '\u0647';
            sb.Append(c);
        }
        return sb.ToString();
    }

    private async Task HandleCommand(string text, CancellationToken ct)
    {
        var t = Norm(text);
        Log($"command: {t}");
        if (_lastCmdSource != "http" || _capture == null) { _lastCmdText = text; _lastCmdAt = DateTime.UtcNow; _lastCmdSource = "chat"; }
        if (t.Contains("hp") || t.Contains("health") || t.Contains("mana") || t.Contains("صحت") || t.Contains("حيات") || t.Contains("مانا") || t.Contains("دمي"))
        {
            Say($"hp {_hp}/{_maxHp} mana {_mp}/{_maxMp}");
            return;
        }
        if (t.Contains("اشرب") || t.Contains("بوشن") || t.Contains("potion") || t.Contains("drink"))
        {
            int bHp = _hp, bMp = _mp;
            TryDrinkPotion(true);
            Say(_hp != bHp ? $"drank a healing potion, hp {_hp}/{_maxHp}."
                : _mp != bMp ? $"drank a mana potion, mana {_mp}/{_maxMp}."
                : "I have no potion in my bag right now.");
            return;
        }
        if (t.Contains("اقتل") || t.Contains("هاجم") || t.Contains("kill") || t.Contains("attack") || t.Contains("fight"))
        {
            Say("ok, hunting nearby monsters.");
            _ = Task.Run(async () =>
            {
                var deadline = DateTime.UtcNow.AddSeconds(45);
                Log("command: hunt monsters");
                while (DateTime.UtcNow < deadline)
                {
                    if (!await _actionLock.WaitAsync(0)) { await Task.Delay(300); continue; }
                    try
                    {
                        if (!_spawned) break;
                        bool fought = await FightNearest(CancellationToken.None);
                        if (!fought) { await Task.Delay(400); }
                    }
                    catch (Exception ex) { Log($"hunt error: {ex.Message}"); }
                    finally { _actionLock.Release(); }
                }
                Log($"hunt done, kills {_kills}");
            });
            return;
        }
        if (t.Contains("تعالي") || t.Contains("come here") || t == "come" || t.Contains("اتبع") || t.Contains("follow me"))
        {
            byte os = OwnerSlot();
            for (int w = 0; w < 10 && !(_otherPos.ContainsKey(os)); w++) { try { await Task.Delay(300, ct); } catch { break; } }
            if (os == 255 || !_otherPos.TryGetValue(os, out var opc))
            {
                Say("I can't see you, come to me and ask again.");
                return;
            }
            Say("on my way.");
            int blocked = 0;
            for (int st = 0; st < 150 && !ct.IsCancellationRequested; st++)
            {
                if (!_otherPos.TryGetValue(os, out var opn)) break;
                int otx = (int)Math.Floor(opn.x / 16f);
                int oty = (int)Math.Floor(opn.y / 16f);
                int dx = otx - TileX(), dy = oty - TileY();
                if (Math.Abs(dx) <= 2 && Math.Abs(dy) <= 4)
                {
                    Say("here I am.");
                    Log($"come done at ({TileX()},{TileY()}), owner ({otx},{oty})");
                    return;
                }
                EnsureMapAround();
                if (!await StepForward(dx >= 0 ? +1 : -1, ct))
                {
                    blocked++;
                    Log($"come: step blocked {blocked} at ({TileX()},{TileY()}) target ({otx},{oty})");
                    if (blocked >= 2 && TryDigAhead(dx >= 0 ? +1 : -1)) { blocked = 0; continue; }
                    if (blocked >= 5)
                    {
                        Say("I can't find a way to you - come a bit closer?");
                        return;
                    }
                    try { await Task.Delay(250, ct); } catch { return; }
                    continue;
                }
                blocked = 0;
            }
            Say("I couldn't reach you, I'm stuck.");
            Log($"come gave up at ({TileX()},{TileY()})");
            return;
        }
        if (t.Contains("صندوق") || t.Contains("خزن") || t.Contains("chest") || t.Contains("deposit") || t.Contains("store"))
        {
            await DepositToChest(ct);
            return;
        }
        if (t.Contains("هات") || t.Contains("سلم") || t.Contains("give") || t.Contains("hand it") || t.Contains("hand over"))
        {
            await GiveToOwner(ct);
            return;
        }
        if (t.Contains("العب لوحدك") || t.Contains("العب") || t.Contains("play") || t.Contains("autonomy"))
        {
            _autonomy = true;
            Say("ok, playing on my own now.");
            return;
        }
        if (t.Contains("استني") || t.Contains("اقف") || t.Contains("قف") || t.Contains("بطل") || t.Contains("مكانك")
            || t.Contains("stop") || t.Contains("wait") || t.Contains("stay"))
        {
            _autonomy = false;
            SendUpdate(0f, UpdatePlayerControlFlags.None);
            Say("ok, standing still.");
            return;
        }
        if (t.Contains("امشي") || t.Contains("مشي") || t.Contains("روح يمين") || t.Contains("walk"))
            await Walk(3.0, +1, ct);
        else if (t.Contains("احفر") || t.Contains("حفر") || t.Contains("mine"))
            await Mine(ct);
        else if (t.Contains("اقف") || t.Contains("قف") || t.Contains("stop"))
            Say("ok, standing still.");
        else if (t.Contains("بيكاكس") || t.Contains("pickaxe"))
            Say("pickaxe: 3 iron or lead bars + 3 wood at an anvil. molten needs hellstone bars + obsidian.");
        else
        {
            Log("unrecognized, ignoring");
            if ((DateTime.UtcNow - _lastUnknownReply).TotalSeconds > 8)
            {
                _lastUnknownReply = DateTime.UtcNow;
                Say("not sure what you mean - try: come, stop, mine, kill, give, play, drink, hp.");
            }
        }
    }

    private async Task Walk(double seconds, int dir, CancellationToken ct)
    {
        if (!await _actionLock.WaitAsync(0)) { Say("busy right now, one sec."); return; }
        try
        {
            Say(dir > 0 ? "ok, going right." : "ok, going left.");
            var sw = Stopwatch.StartNew();
            float speed = 0f;
            while (sw.Elapsed.TotalSeconds < seconds && !ct.IsCancellationRequested)
            {
                // Human-ish ramp: accelerate to walking speed, small jitter.
                speed = Math.Min(48f, speed + 6f);
                float jitter = (float)(_rng.NextDouble() * 2.0 - 1.0);
                _px += (speed / 60f) * dir;
                var flags = dir > 0 ? UpdatePlayerControlFlags.ControlRight : UpdatePlayerControlFlags.ControlLeft;
                SendUpdate(speed * dir + jitter, flags);
                await Task.Delay(16, ct);
            }
            // brief deceleration
            for (int i = 0; i < 6; i++)
            {
                _px += (speed / 60f) * 0.5f * dir;
                SendUpdate(speed * 0.5f * dir, UpdatePlayerControlFlags.None);
                await Task.Delay(16, ct);
            }
            SendUpdate(0f, UpdatePlayerControlFlags.None);
            Log($"walk done, pos=({_px:F0},{_py:F0}) tile=({_px / 16:F1},{_py / 16:F1})");
        }
        finally { _actionLock.Release(); }
    }

    private async Task Mine(CancellationToken ct)
    {
        if (!await _actionLock.WaitAsync(0)) { Say("busy right now, one sec."); return; }
        try
        {
            if (TileY() - _spawnY < 3)
            {
                Say("not digging a hole on the surface - ask me again once we are underground.");
                Log("refused to dig: still on the surface");
                return;
            }
            int tx = (int)Math.Floor(_px / 16f);
            int ty = (int)Math.Floor(_py / 16f) + 3;
            Say("digging down.");
            for (int i = 0; i < 4; i++)
            {
                Send(new Tile { Action = TileAction.KillTile, TileX = (short)tx, TileY = (short)ty, Value = 0, Style = 0 });
                await Task.Delay(180 + _rng.Next(0, 120), ct);
            }
            Log($"mined ({tx},{ty})");
        }
        finally { _actionLock.Release(); }
    }

    private void SendRaw(byte[] payload)
    {
        int total = payload.Length + 2;
        var bytes = new byte[total];
        bytes[0] = (byte)(total & 0xFF);
        bytes[1] = (byte)((total >> 8) & 0xFF);
        Array.Copy(payload, 0, bytes, 2, payload.Length);
        lock (_sendLock) { _stream!.Write(bytes, 0, bytes.Length); _stream.Flush(); }
        Log($"  -> raw id{payload[0]} ({bytes.Length}b)");
    }

    public void Close()
    {
        try { _stream?.Close(); } catch { }
        try { _tcp?.Close(); _tcp?.Dispose(); } catch { }
        Log("connection closed");
    }

    private void SendSlot(byte slot, short itemType, short stack, byte prefix = 0)
    {
        var b = new byte[9];
        b[0] = 5;                                       // PlayerInventorySlot
        b[1] = _slot;                                   // player
        BitConverter.GetBytes((short)slot).CopyTo(b, 2); // slot is int16 in 1.4.6.2
        BitConverter.GetBytes(itemType).CopyTo(b, 4);
        b[6] = prefix;
        BitConverter.GetBytes(stack).CopyTo(b, 7);
        SendRaw(b);
    }

    private void SendInventory()
    {
        SendSlot(0, 3509, 1);   // copper pickaxe: the server deals 0 damage when the slot is empty
        SendSlot(1, 0, 0);
        SendSlot(2, 0, 0);
    }

    private void SendUpdate(float vx, UpdatePlayerControlFlags flags)
    {
        Send(new PlayerUpdate
        {
            PlayerId = _slot,
            ControlFlags = flags,
            MovementFlags = UpdatePlayerMovementFlags.HasVelocity,
            MiscFlags1 = UpdatePlayerMiscFlags1.None,
            MiscFlags2 = UpdatePlayerMiscFlags2.None,
            SelectedItem = (byte)_selectedItem,
            PositionX = _px,
            PositionY = _py,
            VelocityX = vx,
            VelocityY = 0f,
        });
    }

    private async Task ReadLoop(CancellationToken ct)
    {
        var header = new byte[2];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!await ReadExactAsync(header, 2, ct)) { Log("server closed connection"); return; }
                int total = header[0] | (header[1] << 8);
                if (total < 3 || total > 131070) { Log($"bad frame length {total}"); return; }
                var payload = new byte[total - 2];
                if (!await ReadExactAsync(payload, payload.Length, ct)) { Log("server closed mid-frame"); return; }
                try { HandlePacket(payload[0], payload); }
                catch (Exception ex) { Log($"parse error on {PktName(payload[0])}: {ex.Message}"); }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log("read loop error: " + ex.Message); }
    }

    private async Task<bool> ReadExactAsync(byte[] buf, int count, CancellationToken ct)
    {
        int off = 0;
        while (off < count)
        {
            int n = await _stream!.ReadAsync(buf.AsMemory(off, count - off), ct);
            if (n <= 0) return false;
            off += n;
        }
        return true;
    }

    private static BinaryReader Body(byte[] frame, int payloadLen)
    {
        var padded = new byte[payloadLen + 32];
        Array.Copy(frame, 1, padded, 0, payloadLen);
        return new BinaryReader(new MemoryStream(padded, 0, padded.Length));
    }

    private static readonly string _password = Environment.GetEnvironmentVariable("BOT_PASSWORD") ?? "";
    private int _hp = 100, _maxHp = 100, _mp = 20, _maxMp = 20;
    private DateTime _lastHurt = DateTime.MinValue;
    private bool _dead;
    private short _deaths;
    private DateTime _lastUnknownReply = DateTime.MinValue;
    private readonly Dictionary<int, (short item, short stack, byte prefix)> _inv = new();
    // swords we know by item id (ids from the Terraria wiki item list), weakest first
    private static readonly short[] WeaponTiers = { 24, 3507, 6, 881, 3508, 4, 3496, 3514, 3490, 3520, 3484, 653, 921, 656, 659, 1166, 989, 723, 483, 1185, 484, 482 };
    private int _selectedItem = 0;
    private DateTime _potCdUntil = DateTime.MinValue;
    private DateTime _lastLootTry = DateTime.MinValue;
    // potion id -> how much it restores
    private static readonly Dictionary<short, int> HealingPots = new() { { 28, 50 }, { 188, 100 }, { 499, 150 }, { 3544, 200 } };
    private static readonly Dictionary<short, int> ManaPots = new() { { 189, 50 }, { 110, 100 }, { 500, 200 }, { 3546, 300 } };
    private static int _netItemId = 400;
    private readonly Dictionary<int, (float x, float y, int type, int stack)> _ground = new();
    private DateTime _lastPickupTry = DateTime.MinValue;
    private readonly Dictionary<int, DateTime> _claimed = new();
    private readonly List<(int x, int y)> _dug = new();

    private void HandlePacket(byte id, byte[] frame)
    {
        int payloadLen = frame.Length - 1;
        if (id == (byte)PacketTypes.PasswordRequired)
        {
            Log(_password.Length > 0 ? "server wants a password, sending it" : "server wants a password but BOT_PASSWORD is empty");
            Send(new PasswordSend { Password = _password });
            return;
        }
        if (_debugPkts && id != 13 && id != 10 && id != 11 && id != 20 && id != 23 && id != 27 && id != 82 && id != 5 && id != 32 && id != 49)
            Log($"<- {PktName(id)} (payload {payloadLen}b)");

        switch (id)
        {
            case 2:
            {
                try
                {
                    var br = Body(frame, payloadLen);
                    byte mode = br.ReadByte();
                    string s = br.ReadString();
                    string extra = "";
                    if (mode == 1 || mode == 2)
                    {
                        byte n = br.ReadByte();
                        extra = $" args={n}";
                        for (int i = 0; i < n; i++)
                        {
                            byte m2 = br.ReadByte();
                            string a = br.ReadString();
                            extra += $" [{m2}:{a}]";
                        }
                    }
                    Log($"DISCONNECTED by server: mode={mode} msg='{s}'{extra}");
                    LastDisconnect = s ?? "";
                }
                catch (Exception ex)
                {
                    Log($"DISCONNECTED by server (decode fail: {ex.Message}) hex={BitConverter.ToString(frame, 0, Math.Min(frame.Length, 80))}");
                }
                break;
            }

            case 4: // PlayerInfo broadcast: slot -> character name (manual parse)
            {
                try
                {
                    var br = Body(frame, payloadLen);
                    byte pid = br.ReadByte();
                    br.ReadBytes(7); // fixed header bytes before the name string in 1.4.6.2
                    string name = br.ReadString();
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        _names[pid] = name;
                        if (pid != _slot) LastOtherPlayer = DateTime.UtcNow;
                        Log($"player {pid} = {name}");
                        if (_spawned && pid != _slot && _greeted.Add(name))
                        {
                            bool own = _owners.Count > 0 &&
                                _owners.Any(o => string.Equals(o, name, StringComparison.OrdinalIgnoreCase));
                            string who = name;
                            Log($"GREET {who} (owner={own})");
                            _ = Task.Run(async () =>
                            {
                                await Task.Delay(1500);
                                Say(own ? $"hi {who}! finally you are here." : $"hi {who}!");
                            });
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log($"playerinfo error: {ex.Message} hex={BitConverter.ToString(frame, 0, Math.Min(frame.Length, 60))}");
                }
                break;
            }

            case 3:
            {
                var p = new ContinueConnecting(Body(frame, payloadLen));
                _slot = p.PlayerId;
                Log($"slot = {_slot}");
                SendPlayerInfo();
                Send(new ContinueConnecting2());
                break;
            }

            case 7:
            {
                _maxTilesX = BitConverter.ToInt16(frame, 1 + 6);
                _maxTilesY = BitConverter.ToInt16(frame, 1 + 8);
                _spawnX = BitConverter.ToInt16(frame, 1 + 10);
                _spawnY = BitConverter.ToInt16(frame, 1 + 12);
                Log($"world {_maxTilesX}x{_maxTilesY}, spawn tile ({_spawnX},{_spawnY})");
                if (!_askedSections) { _askedSections = true; Send(new TileGetSection { X = _spawnX, Y = _spawnY, Team = 0 }); }
                break;
            }

            case 82: // NetModule: chat (manual parse, 1.4.6.2 layout)
            {
                try
                {
                    var br = Body(frame, payloadLen);
                    ushort modType = br.ReadUInt16();
                    if (modType == 1)
                    {
                        byte author = br.ReadByte();
                        byte cmd = br.ReadByte();
                        string text = br.ReadString();
                        if (cmd == 0)
                        {
                            Log($"CHAT IN[{author}]: {text}");
                            bool fromServer = author == 255;
                            bool isEcho = text.StartsWith("hey! I am " + _name) || text.StartsWith("ok, going")
                                       || text.StartsWith("busy") || text.StartsWith("digging")
                                       || text.StartsWith("chopping") || text.StartsWith("standing")
                                       || text.StartsWith("hi ") || text.StartsWith("ok.");
                            string sender = _names.TryGetValue(author, out var nm) ? nm : $"?{author}";
                            bool isOwner = _owners.Count > 0 &&
                                _owners.Any(o => string.Equals(o, sender, StringComparison.OrdinalIgnoreCase));
                            if (!fromServer && !isEcho && author != _slot && !string.IsNullOrWhiteSpace(text))
                            {
                                if (!isOwner)
                                {
                                    Log($"CHAT from '{sender}': {text}");
                                    if (LooksLikeCommand(text)) Log($"REJECTED command from '{sender}' (not owner): {text}");
                                    if ((DateTime.UtcNow - _lastChatReply).TotalSeconds > 20)
                                    {
                                        _lastChatReply = DateTime.UtcNow;
                                        Say(ReplyFor(text));
                                    }
                                }
                                else
                                {
                                    _ = Task.Run(() => HandleCommand(text, CancellationToken.None));
                                }
                            }
                        }
                        else
                        {
                            Log($"<- text module cmd={cmd} '{text}'");
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log($"mod82 error: {ex.Message} hex={BitConverter.ToString(frame, 0, Math.Min(frame.Length, 48))}");
                }
                break;
            }

            case 23: // npc update, 1.4.6.2 layout: id, slot(2), x(4), y(4), vx(4), vy(4), target(2), ...
                try
                {
                    if (payloadLen >= 21)
                    {
                        int slot = BitConverter.ToInt16(frame, 1);
                        float nx = BitConverter.ToSingle(frame, 3);
                        float ny = BitConverter.ToSingle(frame, 7);
                        int target = BitConverter.ToUInt16(frame, 19);
                        if (slot >= 0 && slot <= 200 && nx >= 0 && ny >= 0 && nx <= _maxTilesX * 16f && ny <= _maxTilesY * 16f)
                        {
                            float spd = 0f;
                            if (_npcs.TryGetValue(slot, out var old2))
                            {
                                long dt = Math.Max(1, Environment.TickCount64 - old2.seen);
                                spd = (float)(Math.Sqrt((nx - old2.x) * (nx - old2.x) + (ny - old2.y) * (ny - old2.y)) / dt * 1000.0);
                            }
                            _npcs[slot] = (nx, ny, Environment.TickCount64, target, spd);
                            if (_debugNpc) Log($"npc {slot} at ({nx / 16f:F0},{ny / 16f:F0}) target {target}");
                        }
                    }
                }
                catch (Exception ex) { if (_debugNpc) Log($"npc parse error: {ex.Message}"); }
                break;

            case 28: // a strike landed on an npc (broadcast): id, slot(2), dir(1), damage(2), knockback(4), crit(1)
                try
                {
                    if (payloadLen >= 6)
                    {
                        // 1.4.6.2 StrikeNPC layout: npcIndex(byte) @1, dir(byte) @2, damage(int16) @3, knockback(float) @5
                        int slot = frame[1];
                        int dmg = BitConverter.ToInt16(frame, 3);
                        if (_debugNpc) Log($"p28 hex={BitConverter.ToString(frame, 1, Math.Min(payloadLen, 14))}");
                        if (_fightingSlot == slot) Log($"hit npc {slot} for {dmg} damage");
                    }
                }
                catch { }
                break;

            case 17: // tile change broadcast: keep the map fresh
                try
                {
                    var tl = new Tile(Body(frame, payloadLen));
                    if (tl.Action == TileAction.KillTile || tl.Action == TileAction.KillTileNoItem)
                        _tiles[Key(tl.TileX, tl.TileY)] = Air;
                    else if (tl.Action == TileAction.PlaceTile)
                        _tiles[Key(tl.TileX, tl.TileY)] = (ushort)tl.Value;
                }
                catch { }
                break;

            case 10:
                try { ReadSection(frame, payloadLen); }
                catch (Exception ex) { Log($"section parse error: {ex.Message}"); }
                if (!_spawned) SendSpawn();
                break;
            case 32: // ChestItem from the server: chestId int16, slot byte, stack int16, prefix byte, netId int16
            {
                if (payloadLen >= 8)
                {
                    short cid = BitConverter.ToInt16(frame, 1);
                    byte cslot = frame[3];
                    short cst = BitConverter.ToInt16(frame, 4);
                    short cnet = BitConverter.ToInt16(frame, 7);
                    lock (_chestRx) _chestRx[(cid, cslot)] = (cnet, cst);
                }
                break;
            }
            case 33: // SyncPlayerChest: chest int16, x int16, y int16, nameLen byte
            {
                if (payloadLen >= 7)
                {
                    short cid = BitConverter.ToInt16(frame, 1);
                    short cx = BitConverter.ToInt16(frame, 3);
                    short cy = BitConverter.ToInt16(frame, 5);
                    _chestOpenId = cid;
                    Log($"chest sync: id {cid} at ({cx},{cy})");
                }
                break;
            }
            case 5: // PlayerInventorySlot: player byte, slot int16, item int16, prefix byte, stack int16
            {
                if (_debugP13) Log($"p5 hex={BitConverter.ToString(frame, 1, Math.Min(payloadLen, 12))}");
                try
                {
                    if (payloadLen >= 8)
                    {
                        byte pl5 = frame[1];
                        short slot5 = BitConverter.ToInt16(frame, 2);
                        short item5 = BitConverter.ToInt16(frame, 4);
                        byte pre5 = frame[6];
                        short st5 = BitConverter.ToInt16(frame, 7);
                        if (pl5 == _slot)
                        {
                            if (item5 == 0 || st5 <= 0) _inv.Remove(slot5);
                            else _inv[slot5] = (item5, st5, pre5);
                            Log($"inv slot {slot5} = item {item5} x{st5}");
                        }
                    }
                }
                catch (Exception ex) { Log($"inv parse error: {ex.Message}"); }
                break;
            }
            case 13: // player update broadcast: positions of every other player (1.4.6.2 layout)
            {
                if (_debugP13) Log($"p13 slot={(frame.Length > 2 ? frame[1] : -1)} hex={BitConverter.ToString(frame, 1, Math.Min(payloadLen, 40))}");
                try
                {
                    if (frame.Length >= 1 + 14)
                    {
                        byte pid13 = frame[1];
                        float ox13 = BitConverter.ToSingle(frame, 1 + 6);
                        float oy13 = BitConverter.ToSingle(frame, 1 + 10);
                        bool sane = !float.IsNaN(ox13) && !float.IsNaN(oy13)
                                    && ox13 >= 0 && ox13 <= _maxTilesX * 16f
                                    && oy13 >= 0 && oy13 <= _maxTilesY * 16f;
                        if (sane && pid13 != _slot) { _otherPos[pid13] = (ox13, oy13); LastOtherPlayer = DateTime.UtcNow; }
                    }
                }
                catch (Exception ex) { Log($"p13 error: {ex.Message}"); }
                break;
            }
            case 21: // ItemDrop: itemIndex int16, x float, y float, vx float, vy float, stack int16, prefix byte, flags byte, netId int16
            {
                try
                {
                    if (payloadLen >= 21)
                    {
                        short idx = BitConverter.ToInt16(frame, 1);
                        float gx = BitConverter.ToSingle(frame, 3);
                        float gy = BitConverter.ToSingle(frame, 7);
                        short stack = BitConverter.ToInt16(frame, 19);
                        short netId = payloadLen >= 24 ? BitConverter.ToInt16(frame, 23) : (short)0;
                        if (stack > 0 && idx >= 0) _ground[idx] = (gx, gy, netId, stack);
                        Log($"item on the ground #{idx} id{netId} x{stack} at ({gx / 16f:F0},{gy / 16f:F0})");
                    }
                    else Log($"item packet short ({payloadLen}b) hex={BitConverter.ToString(frame, 1, Math.Min(payloadLen, 20))}");
                }
                catch (Exception ex) { Log($"item parse error: {ex.Message}"); }
                break;
            }
            case 16: // PlayerHp: playerId byte, hp int16, maxHp int16
            {
                try
                {
                    var php = new PlayerHp(Body(frame, payloadLen));
                    if (php.PlayerId == _slot)
                    {
                        if (php.Hp < _hp) { _lastHurt = DateTime.UtcNow; Log($"took damage: hp {php.Hp}/{php.MaxHp}"); }
                        _hp = php.Hp; _maxHp = php.MaxHp;
                        if (_hp <= 0) OnDeath("hp hit zero");
                    }
                }
                catch (Exception ex) { Log($"hp parse error: {ex.Message}"); }
                break;
            }
            case 44:  // PlayerDeath
            case 118: // PlayerDeathV2 (1.4.6+)
            {
                try
                {
                    byte who = frame[1];
                    if (who == _slot) OnDeath("death packet");
                    else Log($"player {who} died");
                }
                catch (Exception ex) { Log($"death parse error: {ex.Message}"); }
                break;
            }
            case 42: // PlayerMana: playerId byte, mana int16, maxMana int16
            {
                try
                {
                    var pmp = new PlayerMana(Body(frame, payloadLen));
                    if (pmp.PlayerId == _slot) { _mp = pmp.Mana; _maxMp = pmp.MaxMana; }
                }
                catch (Exception ex) { Log($"mana parse error: {ex.Message}"); }
                break;
            }
            case 12:
            case 49:
                if (!_spawned) SendSpawn();
                break;
        }
    }

    private void ReadSection(byte[] frame, int payloadLen)
    {
        byte[] raw;
        using (var input = new MemoryStream(frame, 1, payloadLen))
        using (var def = new DeflateStream(input, CompressionMode.Decompress))
        using (var outMs = new MemoryStream())
        {
            def.CopyTo(outMs);
            raw = outMs.ToArray();
        }
        if (raw.Length < 12) return;
        int sx = BitConverter.ToInt32(raw, 0);
        int sy = BitConverter.ToInt32(raw, 4);
        short w = BitConverter.ToInt16(raw, 8);
        short h = BitConverter.ToInt16(raw, 10);
        if (w <= 0 || h <= 0 || (long)w * h > 200 * 150) return;
        int p = 12, n = 0, total = w * h;
        while (n < total && p < raw.Length)
        {
            byte f1 = raw[p++];
            byte f2 = 0, f3 = 0;
            if ((f1 & 1) != 0 && p < raw.Length) f2 = raw[p++];
            if ((f2 & 1) != 0 && p < raw.Length) f3 = raw[p++];
            if ((f3 & 1) != 0) p++;
            bool active = (f1 & 2) != 0;
            int block = 0;
            if (active)
            {
                if (p >= raw.Length) break;
                int low = raw[p++];
                block = low;
                if ((f1 & 0x20) != 0) { if (p >= raw.Length) break; block = (raw[p++] << 8) | low; }
                if (FrameImp(block)) p += 4;
                if ((f3 & 8) != 0) p++;
            }
            if ((f1 & 4) != 0) { p++; if ((f3 & 0x10) != 0) p++; }
            if ((f1 & 0x18) != 0) p++;
            int run = 0;
            if ((f1 & 0x40) != 0) { if (p >= raw.Length) break; run = raw[p++]; }
            else if ((f1 & 0x80) != 0) { if (p + 1 >= raw.Length) break; run = raw[p] | (raw[p + 1] << 8); p += 2; }
            for (int k = 0; k <= run && n + k < total; k++)
            {
                int idx = n + k;
                int tx = sx + idx % w;
                int ty = sy + idx / w;
                _tiles[Key(tx, ty)] = (ushort)(active ? block : Air);
            }
            n += run + 1;
        }
        Log($"section {sx},{sy}: {n} tiles, map={_tiles.Count}");
    }

    private void DropItem(short itemType, short stack, byte prefix, float? atX = null, float? atY = null)
    {
        float dir = (TileX() % 2 == 0) ? 1f : -1f;
        Send(new ItemDrop
        {
            ItemIndex = itemType,
            PositionX = atX ?? _px,
            PositionY = atY ?? _py,
            VelocityX = dir * 2f,
            VelocityY = -1f,
            Stack = stack,
            Prefix = prefix,
            Flags = (WorldItemSyncFlags)0,
            ItemNetId = (short)(_netItemId++),
        });
        Log($"dropped item {itemType} x{stack}");
    }

    // ---- chest deposit (vanilla client protocol: 31 open, 32 move item, 33 close) ----
    private readonly Dictionary<(short id, int slot), (short type, short stack)> _chestRx = new();
    private int _chestOpenId = -1;

    private List<(int x, int y)> FindChests(int maxDist)
    {
        var found = new List<(int x, int y)>();
        int cx = TileX(), cy = TileY();
        var taken = new HashSet<long>();
        foreach (var kv in _tiles.ToList())
        {
            if (kv.Value != 21 && kv.Value != 467) continue;
            int x = (int)(kv.Key >> 32), y = (int)(kv.Key & 0xFFFFFFFF);
            if (Math.Abs(x - cx) > maxDist || Math.Abs(y - cy) > maxDist) continue;
            if (taken.Contains(kv.Key)) continue;
            if (TileAt(x + 1, y) == kv.Value && TileAt(x, y + 1) == kv.Value && TileAt(x + 1, y + 1) == kv.Value
                && !taken.Contains(Key(x + 1, y)) && !taken.Contains(Key(x, y + 1)))
            {
                // keep only the top-left of each 2x2 block (the tile above and to the left is not part of this chest)
                taken.Add(Key(x, y)); taken.Add(Key(x + 1, y)); taken.Add(Key(x, y + 1)); taken.Add(Key(x + 1, y + 1));
                found.Add((x, y));
            }
        }
        return found.OrderBy(c => Math.Abs(c.x - cx) + Math.Abs(c.y - cy)).ToList();
    }

    private List<(int x, int y)> FindChestsAnywhere()
    {
        var res = new List<(int x, int y)>();
        foreach (var kv in _tiles.ToList())
        {
            if (kv.Value != 21) continue;
            int x = (int)(kv.Key >> 32), y = (int)(kv.Key & 0xFFFFFFFF);
            if (TileAt(x + 1, y) == 21 && TileAt(x, y + 1) == 21 && TileAt(x + 1, y + 1) == 21 && TileAt(x - 1, y) != 21 && TileAt(x, y - 1) != 21) res.Add((x, y));
        }
        return res;
    }

    private void SendChestOpen(int x, int y)
    {
        lock (_chestRx) _chestRx.Clear();
        _chestOpenId = -1;
        var b = new byte[5];
        b[0] = 31;
        BitConverter.GetBytes((short)x).CopyTo(b, 1);
        BitConverter.GetBytes((short)y).CopyTo(b, 3);
        SendRaw(b);
    }

    private void SendChestClose()
    {
        var b = new byte[8];
        b[0] = 33;
        BitConverter.GetBytes((short)-1).CopyTo(b, 1);
        SendRaw(b);
        _chestOpenId = -1;
    }

    private void SendChestItem(int chestId, int slot, short type, short stack, byte prefix)
    {
        var b = new byte[9];
        b[0] = 32;
        BitConverter.GetBytes((short)chestId).CopyTo(b, 1);
        b[3] = (byte)slot;
        BitConverter.GetBytes(stack).CopyTo(b, 4);
        b[6] = prefix;
        BitConverter.GetBytes(type).CopyTo(b, 7);
        SendRaw(b);
    }

    private async Task<bool> OpenChestWait(int x, int y, CancellationToken ct)
    {
        // the server answers with 32 for every slot and then 33; try the top-left tile first
        foreach (var (ox, oy) in new[] { (0, 0), (-1, 0), (0, -1), (-1, -1) })
        {
            SendChestOpen(x + ox, y + oy);
            for (int i = 0; i < 12 && _chestOpenId < 0; i++) { try { await Task.Delay(150, ct); } catch { return false; } }
            if (_chestOpenId >= 0) return true;
        }
        return false;
    }

    private async Task DepositToChest(CancellationToken ct)
    {
        if (!await _actionLock.WaitAsync(8000)) { Say("busy right now, one sec."); return; }
        try
        {
            var chests = FindChests(60);
            if (chests.Count == 0) { Say("I don't see a chest near me."); Log("deposit: no chest tile in the loaded map"); return; }
            var (cx, cy) = chests[0];
            Log($"deposit: nearest chest top-left ({cx},{cy}), I am at ({TileX()},{TileY()})");
            int blocked = 0;
            for (int st = 0; st < 200 && !ct.IsCancellationRequested; st++)
            {
                int dx = cx - TileX(), dy = cy - TileY();
                if (Math.Abs(dx) <= 2 && Math.Abs(dy) <= 3) break;
                EnsureMapAround();
                if (!await StepForward(dx >= 0 ? +1 : -1, ct))
                {
                    if (blocked + 1 >= 2 && TryDigAhead(dx >= 0 ? +1 : -1)) { blocked = 0; continue; }
                    if (++blocked >= 5) break;
                    try { await Task.Delay(250, ct); } catch { break; }
                    continue;
                }
                blocked = 0;
            }
            if (Math.Abs(cx - TileX()) > 3 || Math.Abs(cy - TileY()) > 4)
            {
                Say("I can't get next to the chest.");
                Log($"deposit: could not reach chest ({cx},{cy}) from ({TileX()},{TileY()})");
                return;
            }
            if (!await OpenChestWait(cx, cy, ct))
            {
                Say("the chest won't open for me.");
                Log("deposit: server did not open the chest");
                return;
            }
            int cid = _chestOpenId;
            await Task.Delay(500, ct);
            var used = new HashSet<int>();
            lock (_chestRx) foreach (var kv in _chestRx) if (kv.Key.id == cid && kv.Value.type != 0) used.Add(kv.Key.slot);
            Log($"deposit: chest {cid} open, {used.Count} slots already used");
            int put = 0, next = 0;
            foreach (var kv in _inv.Where(k => k.Key != 0 && k.Value.item != 0 && k.Value.stack > 0).OrderBy(k => k.Key).ToList())
            {
                while (next < 40 && used.Contains(next)) next++;
                if (next >= 40) { Log("deposit: chest is full"); break; }
                SendChestItem(cid, next, kv.Value.item, kv.Value.stack, kv.Value.prefix);
                SendSlot((byte)kv.Key, 0, 0);
                _inv.Remove(kv.Key);
                Log($"deposit: put id{kv.Value.item} x{kv.Value.stack} into chest {cid} slot {next}");
                used.Add(next); put++;
                await Task.Delay(200, ct);
            }
            SendChestClose();
            await Task.Delay(400, ct);
            // verify on the server's side: reopen and read what it holds
            int verified = 0;
            if (put > 0 && await OpenChestWait(cx, cy, ct))
            {
                await Task.Delay(600, ct);
                lock (_chestRx) foreach (var kv in _chestRx) if (kv.Key.id == cid && kv.Value.type != 0) { verified++; Log($"deposit verify: chest {cid} slot {kv.Key.slot} = id{kv.Value.type} x{kv.Value.stack}"); }
                SendChestClose();
            }
            Say(put == 0 ? "I have nothing to put in the chest." : $"put {put} stack(s) in the chest.");
            Log($"deposit: done, put={put}, chest now shows {verified} used slots");
        }
        finally { _actionLock.Release(); }
    }

    private async Task GiveToOwner(CancellationToken ct)
    {
        byte oslot = OwnerSlot();
        for (int w = 0; w < 10 && !(_otherPos.ContainsKey(oslot)); w++) { try { await Task.Delay(300, ct); } catch { break; } }
        if (oslot == 255 || !_otherPos.TryGetValue(oslot, out var op))
        {
            Say("I can't see you, come closer and ask again.");
            return;
        }
        int blocked = 0;
        for (int st = 0; st < 150 && !ct.IsCancellationRequested; st++)
        {
            if (!_otherPos.TryGetValue(oslot, out var opn)) break;
            int otx = (int)Math.Floor(opn.x / 16f);
            int oty = (int)Math.Floor(opn.y / 16f);
            int dx = otx - TileX(), dy = oty - TileY();
            if (Math.Abs(dx) <= 2 && Math.Abs(dy) <= 4) break;
            EnsureMapAround();
            if (!await StepForward(dx >= 0 ? +1 : -1, ct))
            {
                if (blocked + 1 >= 2 && TryDigAhead(dx >= 0 ? +1 : -1)) { blocked = 0; continue; }
                if (++blocked >= 5) { Log($"give: cannot reach owner, dropping here at ({TileX()},{TileY()})"); break; }
                try { await Task.Delay(250, ct); } catch { break; }
                continue;
            }
            blocked = 0;
        }
        int given = 0;
        float dropX = _px, dropY = _py;
        if (_otherPos.TryGetValue(oslot, out var opDrop)
            && Math.Abs((int)Math.Floor(opDrop.x / 16f) - TileX()) <= 3)
        {
            dropX = opDrop.x; dropY = opDrop.y;   // drop it right where abaaty stands
        }
        foreach (var kv in _inv.Where(k => k.Key != 0 && k.Value.item != 0 && k.Value.stack > 0).ToList())
        {
            DropItem(kv.Value.item, kv.Value.stack, kv.Value.prefix, dropX, dropY);
            _inv.Remove(kv.Key);
            given++;
        }
        int myX = TileX(), myY = TileY();
        bool atOwner = _otherPos.TryGetValue(oslot, out var opf)
            && Math.Abs((int)Math.Floor(opf.x / 16f) - myX) <= 3;
        Say(given == 0 ? "my bag is empty right now."
            : atOwner ? $"here you go, {given} stack(s) at my feet."
                      : $"couldn't reach you - I dropped {given} stack(s) at tile {myX},{myY}.");
        Log($"give: dropped {given} stack(s) at ({myX},{myY}) atOwner={atOwner}");
    }

    private void TryPickup()
    {
        if (_ground.Count == 0) return;
        if ((DateTime.UtcNow - _lastPickupTry).TotalMilliseconds < 300) return;
        _lastPickupTry = DateTime.UtcNow;
        foreach (var kv in _ground.ToList())
        {
            if (_claimed.TryGetValue(kv.Key, out var claimedAt) && (DateTime.UtcNow - claimedAt).TotalSeconds < 4) continue;
            float dx = kv.Value.x - _px, dy = kv.Value.y - _py;
            if (Math.Abs(dx) > 40f || Math.Abs(dy) > 40f) continue;
            _claimed[kv.Key] = DateTime.UtcNow;
            if (kv.Value.type <= 0 || kv.Value.type > 5500 || kv.Value.stack <= 0 || kv.Value.stack > 999) continue;
            var claim = new byte[3];
            claim[0] = 151;                                  // SyncItemDespawn: the reserved client reports the pickup
            BitConverter.GetBytes((short)kv.Key).CopyTo(claim, 1);
            SendRaw(claim);
            // Terraria's inventory is client-authoritative: after reporting the pickup we put the
            // item in our own bag and sync the slot to the server.
            int free = 1;
            while (_inv.ContainsKey(free) && free < 40) free++;
            if (free >= 40) continue;
            _inv[free] = ((short)kv.Value.type, (short)kv.Value.stack, (byte)0);
            SendSlot((byte)free, (short)kv.Value.type, (short)kv.Value.stack);
            _ground.Remove(kv.Key);
            Log($"picked up #{kv.Key} id{kv.Value.type} x{kv.Value.stack} into slot {free}");
            break;   // one claim per tick: a burst of them looks like packet flooding and gets us kicked
        }
    }

    // The owner plays in the evening: keep the service warm from 18:00 to 08:00 Cairo time,
    // and outside those hours only while a real player was seen in the last hour.
    internal static bool InWarmWindow()
    {
        DateTime now;
        try { now = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Africa/Cairo")); }
        catch { now = DateTime.UtcNow.AddHours(2); }
        double h = now.Hour + now.Minute / 60.0;
        return h >= 18.0 || h < 8.0;
    }

    // Pick the strongest sword in the bag, or slot 0 (the pickaxe) when we have none.
    private int BestWeaponSlot(out short weaponId)
    {
        weaponId = 0;
        int bestSlot = 0, bestRank = -1;
        foreach (var kv in _inv)
        {
            if (kv.Key <= 0 || kv.Value.stack <= 0) continue;
            int rank = Array.IndexOf(WeaponTiers, kv.Value.item);
            if (rank > bestRank) { bestRank = rank; bestSlot = kv.Key; weaponId = kv.Value.item; }
        }
        if (bestRank < 0) { weaponId = 0; return 0; }
        return bestSlot;
    }

    // Drinking a potion is client-side in Terraria: we play the use animation, apply the heal
    // ourselves, tell the server our new hp/mana, tell everyone the heal number, then sync the
    // stack we used up.
    private void TryDrinkPotion(bool force = false)
    {
        if (DateTime.UtcNow < _potCdUntil) return;
        if (_maxHp <= 0) return;
        bool needHp = force ? _hp < _maxHp : _hp < _maxHp * 0.45f;
        bool needMp = force ? _mp < _maxMp : _mp < _maxMp * 0.4f;
        if (!needHp && !needMp) return;
        short slot = -1; short item = 0; int amount = 0; bool mana = false;
        foreach (var kv in _inv)
        {
            if (kv.Key <= 0 || kv.Value.stack <= 0) continue;
            if (needHp && HealingPots.TryGetValue(kv.Value.item, out var h)) { slot = (short)kv.Key; item = kv.Value.item; amount = h; mana = false; break; }
            if (needMp && ManaPots.TryGetValue(kv.Value.item, out var m)) { slot = (short)kv.Key; item = kv.Value.item; amount = m; mana = true; break; }
        }
        if (slot < 0) return;
        Send(new PlayerAnimation { PlayerId = _slot, ItemRotation = 0f, ItemAnimation = 17, ItemAnimationMax = 17 });
        Send(new ItemUseSound { PlayerId = _slot });
        if (mana)
        {
            _mp = Math.Min(_maxMp, _mp + amount);
            Send(new PlayerMana { PlayerId = _slot, Mana = (short)_mp, MaxMana = (short)_maxMp });
            Send(new EffectMana { PlayerId = _slot, ManaAmount = (short)amount });
            _potCdUntil = DateTime.UtcNow.AddSeconds(2);
        }
        else
        {
            _hp = Math.Min(_maxHp, _hp + amount);
            Send(new PlayerHp { PlayerId = _slot, Hp = (short)_hp, MaxHp = (short)_maxHp });
            Send(new EffectHeal { PlayerId = _slot, HealAmount = (short)amount });
            _potCdUntil = DateTime.UtcNow.AddSeconds(62);   // potion sickness
        }
        var cur = _inv[slot];
        short left = (short)(cur.stack - 1);
        if (left <= 0) _inv.Remove(slot); else _inv[slot] = (cur.item, left, cur.prefix);
        SendSlot((byte)slot, left <= 0 ? (short)0 : cur.item, left <= 0 ? (short)0 : left, cur.prefix);
        Log($"drank potion id{item} slot{slot} -> hp {_hp}/{_maxHp} mana {_mp}/{_maxMp}");
    }

    // Loot dropped a few tiles away just sits there: Terraria's grab range is about 2 tiles,
    // so walk over to it and pick it up like a player would.
    private async Task<bool> GrabNearbyLoot(CancellationToken ct)
    {
        if (_ground.Count == 0) return false;
        if ((DateTime.UtcNow - _lastLootTry).TotalSeconds < 2.5) return false;
        int px = TileX(), py = TileY();
        int bestId = -1, bestDx = 0, bestDist = int.MaxValue;
        foreach (var g in _ground)
        {
            if (g.Value.type <= 0 || g.Value.stack <= 0) continue;
            if (_skip.Contains(g.Key)) continue;
            int tx = (int)Math.Floor(g.Value.x / 16f), ty = (int)Math.Floor(g.Value.y / 16f);
            if (Math.Abs(tx - px) > 14 || Math.Abs(ty - py) > 2) continue;
            int d = Math.Abs(tx - px) + Math.Abs(ty - py);
            if (d < bestDist) { bestDist = d; bestId = g.Key; bestDx = tx - px; }
        }
        if (bestId < 0) return false;
        _lastLootTry = DateTime.UtcNow;
        if (bestDist <= 2)
        {
            TryPickup();
            if (!_ground.ContainsKey(bestId)) { Log($"picked up loot #{bestId} right next to me"); return true; }
            return false;   // not takeable right now: let the normal plan carry on
        }
        int dir = bestDx >= 0 ? +1 : -1;
        int steps = Math.Min(Math.Abs(bestDx), 12);
        for (int i = 0; i < steps && !ct.IsCancellationRequested; i++)
        {
            if (!await StepForward(dir, ct)) { _skip.Add(bestId); _skipReset = DateTime.UtcNow; return false; }
            TryPickup();
            if (!_ground.ContainsKey(bestId)) { Log($"walked over to loot #{bestId} and picked it up"); return true; }
        }
        TryPickup();
        bool got = !_ground.ContainsKey(bestId);
        if (!got) { _skip.Add(bestId); _skipReset = DateTime.UtcNow; }
        return got;
    }

    private async Task<int> RefillDug(CancellationToken ct)
    {
        if (_dug.Count == 0) return 0;
        int placed = 0;
        foreach (var (dx, dy) in _dug.ToList())
        {
            if (TileAt(dx, dy) != Air) { _dug.Remove((dx, dy)); continue; }
            if (Math.Abs(dx - TileX()) > 5 || Math.Abs(dy - TileY()) > 5) continue;
            if (PlayerNear(dx, dy, 1)) continue;
            var dirtSlot = _inv.Where(k => k.Value.item == 2 && k.Value.stack > 0).Select(k => (int?)k.Key).FirstOrDefault();
            if (dirtSlot == null) break;
            Send(new Tile { Action = TileAction.PlaceTile, TileX = (short)dx, TileY = (short)dy, Value = 0, Style = 0 });
            _tiles[Key(dx, dy)] = 0;
            var cur = _inv[dirtSlot.Value];
            short left = (short)(cur.stack - 1);
            if (left <= 0) _inv.Remove(dirtSlot.Value); else _inv[dirtSlot.Value] = (cur.item, left, cur.prefix);
            SendSlot((byte)dirtSlot.Value, left <= 0 ? (short)0 : cur.item, left <= 0 ? (short)0 : left, cur.prefix);
            _dug.Remove((dx, dy));
            placed++;
            await Task.Delay(120, ct);
        }
        if (placed > 0) Log($"refilled {placed} hole tile(s) with dirt");
        return placed;
    }

    private static readonly string[] _cmdWords = { "kill", "attack", "fight", "stop", "wait", "stay", "play", "mine", "dig", "walk", "hp", "follow", "come",
        "اقتل", "هاجم", "اقف", "استني", "العب", "احفر", "امشي", "تعالي", "اتبع", "صحت" };
    private static bool LooksLikeCommand(string text)
    {
        var low = Norm(text);
        return _cmdWords.Any(w => low.Contains(w));
    }

    private int TileAt(int x, int y) => _tiles.TryGetValue(Key(x, y), out var b) ? b : -2;

    private bool IsSolid(int x, int y) { int t = TileAt(x, y); return t >= 0 && t != 5 && t != Air; }

    private (int x, int y)? FindTree(int px, int py, int radius)
    {
        for (int d = 1; d <= radius; d++)
        {
            for (int s2 = 0; s2 < 2; s2++)
            {
                int sgn = (_preferRight ? s2 : 1 - s2);
                int tx = px + (sgn == 0 ? d : -d);
                for (int ty = py + 2; ty >= py - 3; ty--)
                {
                    if (TileAt(tx, ty) == 5)
                    {
                        int lowest = ty;
                        while (TileAt(tx, lowest + 1) == 5) lowest++;
                        if (!_skip.Contains(Key(tx, lowest))) return (tx, lowest);
                    }
                }
            }
        }
        return null;
    }


    private int TileX() => (int)Math.Floor(_px / 16f);
    private int TileY() => (int)Math.Floor(_py / 16f);

    private static bool IsOre(int t) => t == 6 || t == 7 || t == 8 || t == 9 || t == 166 || t == 167 || t == 168 || t == 169;

    private (int x, int y)? FindOre(int px, int py, int radius)
    {
        for (int d = 1; d <= radius; d++)
            for (int s2 = 0; s2 < 2; s2++)
            {
                int sgn = _preferRight ? s2 : 1 - s2;
                int tx = px + (sgn == 0 ? d : -d);
                for (int ty = py - 6; ty <= py + 8; ty++)
                    if (IsOre(TileAt(tx, ty)) && !_skip.Contains(Key(tx, ty))) return (tx, ty);
            }
        return null;
    }

    private void MoveStep(int dir, float speed, bool jump = false)
    {
        _px += (speed / 60f) * dir;
        var flags = dir > 0 ? UpdatePlayerControlFlags.ControlRight : UpdatePlayerControlFlags.ControlLeft;
        if (jump) flags |= UpdatePlayerControlFlags.ControlJump;
        SendUpdate(speed * dir, flags);
    }

    private async Task MoveYSmooth(float dy, CancellationToken ct)
    {
        int steps = Math.Max(1, (int)Math.Ceiling(Math.Abs(dy) / 4f));
        float step = dy / steps;
        for (int i = 0; i < steps && !ct.IsCancellationRequested; i++)
        {
            _py += step;
            SendUpdate(0f, UpdatePlayerControlFlags.None);
            await Task.Delay(20, ct);
        }
    }

    private byte OwnerSlot()
    {
        if (_owners.Count == 0) return 255;
        foreach (var kv in _names)
        {
            if (kv.Key == _slot) continue;
            foreach (var o in _owners)
                if (string.Equals(o, kv.Value, StringComparison.OrdinalIgnoreCase)) return kv.Key;
        }
        return 255;
    }

    private bool OwnerNear(int tx, int ty, int radius)
    {
        byte os = OwnerSlot();
        if (os == 255 || !_otherPos.TryGetValue(os, out var p)) return false;
        int ox = (int)Math.Floor(p.x / 16f), oy = (int)Math.Floor(p.y / 16f);
        return Math.Abs(ox - tx) <= radius && Math.Abs(oy - ty) <= radius;
    }

    private bool MonsterNearOwner()
    {
        byte os = OwnerSlot();
        if (os == 255 || !_otherPos.TryGetValue(os, out var p)) return false;
        foreach (var kv in _npcs)
        {
            if (Environment.TickCount64 - kv.Value.seen > 2000) continue;
            float dx = kv.Value.x - p.x, dy = kv.Value.y - p.y;
            if (dx * dx + dy * dy < 192f * 192f) return true;
        }
        return false;
    }

    private bool PlayerNear(int tx, int ty, int radius)
    {
        foreach (var kv in _otherPos)
        {
            if (kv.Key == _slot) continue;
            int ox = (int)Math.Floor(kv.Value.x / 16f);
            int oy = (int)Math.Floor(kv.Value.y / 16f);
            if (Math.Abs(ox - tx) <= radius && Math.Abs(oy - ty) <= radius) return true;
        }
        return false;
    }

    private async Task KillTileAt(int x, int y, CancellationToken ct)
    {
        int t = TileAt(x, y);
        if (!(IsSolid(x, y) || t == 5)) return;
        if (PlayerNear(x, y, 3)) { Log($"skip tile ({x},{y}): a player is right there"); return; }
        Send(new Tile { Action = TileAction.KillTile, TileX = (short)x, TileY = (short)y, Value = 0, Style = 0 });
        _tiles[Key(x, y)] = Air;
        _dug.Add((x, y));
        await Task.Delay(90, ct);
    }

    private async Task ClearBody(int x, int y, CancellationToken ct)
    {
        for (int dy = 0; dy < 2; dy++) await KillTileAt(x, y - dy, ct);
    }

    // One walking step with obstacle mining, small drops and narrow-gap hops.
    // Returns false when the way ahead is a wide gap or a cliff.
    // The server only streams the map sections we ask for, so walking out of the spawn
    // section used to leave every tile unknown and every step failing. Ask for the section
    // we are standing in whenever it changes.
    private void EnsureMapAround()
    {
        int sx = (TileX() / 200) * 200;
        int sy = (TileY() / 150) * 150;
        if (_askedMap.Add((sx, sy)))
        {
            Send(new TileGetSection { X = (short)sx, Y = (short)sy, Team = 0 });
            Log($"asked for map section {sx},{sy}");
        }
    }

    // When a wall stops us on the way to the owner, mine it instead of giving up.
    private bool TryDigAhead(int dir)
    {
        int px = TileX(), py = TileY();
        int ax = px + dir;
        if (PlayerNear(ax, py, 3)) return false;
        bool any = false;
        for (int dy = 0; dy >= -1; dy--)
        {
            int t = TileAt(ax, py + dy);
            if (t >= 0 && t != Air && t != 5)
            {
                Send(new Tile { Action = TileAction.KillTile, TileX = (short)ax, TileY = (short)(py + dy), Value = 0, Style = 0 });
                _tiles[Key(ax, py + dy)] = Air;
                any = true;
            }
        }
        if (any) Log($"dug through the wall at ({ax},{py}) dir {dir}");
        return any;
    }

    private async Task<bool> StepForward(int dir, CancellationToken ct)
    {
        EnsureMapAround();
        SettleOnGround();
        int px = TileX(), py = TileY();
        int ahead = px + dir;
        await ClearBody(ahead, py, ct);
        if (IsSolid(ahead, py + 1))
        {
            MoveStep(dir, 48f);
            await Task.Delay(16, ct);
            return true;
        }
        for (int d = 1; d <= 8; d++)
        {
            if (IsSolid(ahead, py + 1 + d))
            {
                MoveStep(dir, 48f);
                await MoveYSmooth(16f * d, ct);
                return true;
            }
        }
        if (IsSolid(ahead + dir, py + 1))
        {
            Log($"jumping gap at ({ahead},{py})");
            float startY = _py;
            for (int i = 1; i <= 26 && !ct.IsCancellationRequested; i++)
            {
                _py = startY - (float)(Math.Sin(Math.PI * i / 26.0) * 44.0);
                MoveStep(dir, 48f);
                await Task.Delay(16, ct);
            }
            _py = startY;
            SendUpdate(0f, UpdatePlayerControlFlags.None);
            return true;
        }
        // Nothing to stand on ahead for 8 tiles: it's a drop. A player just walks off it.
        if (IsSolid(px, py + 1) && !IsSolid(ahead, py + 1) && !IsSolid(ahead, py + 2) && !IsSolid(ahead, py + 3))
        {
            Log($"walking off the edge at ({px},{py}) dir {dir}");
            MoveStep(dir, 48f);
            await Task.Delay(16, ct);
            return true;
        }
        Log($"step blocked at ({px},{py}) dir {dir}: ahead {TileAt(ahead, py)}/{TileAt(ahead, py - 1)} below {TileAt(ahead, py + 1)} next {TileAt(ahead + dir, py + 1)} under {TileAt(px, py + 1)}");
        return false;
    }

    private async Task ChopTree(int tx, int ty, CancellationToken ct)
    {
        int guard = 0;
        while (guard++ < 600 && !ct.IsCancellationRequested)
        {
            int cur = TileX();
            if (Math.Abs(cur - tx) <= 1) break;
            int dir = tx > cur ? +1 : -1;
            if (!await StepForward(dir, ct))
            {
                Log($"unreachable tree ({tx},{ty}), switching direction");
                _skip.Add(Key(tx, ty));
                _preferRight = !_preferRight;
                _unreachable++;
                return;
            }
        }
        SendUpdate(0f, UpdatePlayerControlFlags.None);
        if (Math.Abs(TileX() - tx) > 2)
        {
            Log($"unreachable tree ({tx},{ty}), switching direction");
            _skip.Add(Key(tx, ty));
            _preferRight = !_preferRight;
            return;
        }
        for (int pass = 0; pass < 6 && !ct.IsCancellationRequested; pass++)
        {
            bool any = false;
            for (int k = 0; k < 40; k++)
            {
                int tyy = ty - k;
                if (TileAt(tx, tyy) != 5) break;
                any = true;
                Send(new Tile { Action = TileAction.KillTile, TileX = (short)tx, TileY = (short)tyy, Value = 0, Style = 0 });
                _tiles[Key(tx, tyy)] = Air;
                await Task.Delay(120, ct);
            }
            if (!any) break;
            await Task.Delay(200, ct);
        }
        _woodChopped++;
        _digBudget = 3;
        _dryExplore = 0;
        Log($"chopped tree at ({tx},{ty}) - trees so far {_woodChopped}");
    }

    private async Task<bool> ExploreSurface(int dir, int maxTiles, CancellationToken ct)
    {
        int startX = TileX();
        for (int i = 0; i < maxTiles && !ct.IsCancellationRequested; i++)
        {
            int px = TileX(), py = TileY();
            if (FindTree(px, py, 70) != null) { Log($"explore: tree in sight at ({px},{py})"); return true; }
            if (!await StepForward(dir, ct))
            {
                SendUpdate(0f, UpdatePlayerControlFlags.None);
                Log($"explore: blocked at ({TileX()},{TileY()}), turning round");
                return false;
            }
            if (FindOre(px, py, 6) != null) { Log($"explore: ore close at ({px},{py})"); return true; }
            if (Math.Abs(TileX() - startX) > maxTiles) break;
        }
        SendUpdate(0f, UpdatePlayerControlFlags.None);
        Log($"explore: walked to ({TileX()},{TileY()}), no tree yet");
        return true;
    }

    // Only fight back at something that is hunting us (target == our slot). Friendly npcs never target players.
    private (int slot, float x, float y)? FindEnemy(int px, int py, int radius)
    {
        (int slot, float x, float y)? best = null;
        double bestD = double.MaxValue;
        float cx = px * 16f + 8f, cy = py * 16f + 8f;
        long now = Environment.TickCount64;
        foreach (var kv in _npcs)
        {
            var (nx, ny, seen, target, speed) = kv.Value;
            if (now - seen > 1500) continue;
            double d = Math.Sqrt((nx - cx) * (nx - cx) + (ny - cy) * (ny - cy));
            bool hunting = target == _slot;
            bool closeAndMoving = d < 5 * 16.0 && speed > 25f;
            bool nearby = d < 12 * 16.0;
            if (!hunting && !closeAndMoving && !nearby) continue;
            if (d > radius * 16.0) continue;
            if (d < bestD) { bestD = d; best = (kv.Key, nx, ny); }
        }
        return best;
    }

    private async Task<bool> FightNearest(CancellationToken ct)
    {
        int px = TileX(), py = TileY();
        var enemy = FindEnemy(px, py, 20);
        if (enemy == null) return false;
        _busy = "fighting a monster that attacked me";
        Log($"goal: fight npc {enemy.Value.slot} at ({enemy.Value.x / 16f:F0},{enemy.Value.y / 16f:F0})");
        _fightingSlot = enemy.Value.slot;
        int wpnSlot = BestWeaponSlot(out short wpnId);
        if (wpnSlot != _selectedItem)
        {
            _selectedItem = wpnSlot;
            Log(wpnId == 0 ? "weapon: no sword in the bag, swinging the pickaxe" : $"weapon: swinging id{wpnId} from slot {wpnSlot}");
        }
        var sw = Stopwatch.StartNew();
        int swings = 0;
        try
        {
            while (sw.Elapsed.TotalSeconds < 10 && !ct.IsCancellationRequested)
            {
                if (!_npcs.TryGetValue(enemy.Value.slot, out var cur) || Environment.TickCount64 - cur.seen > 2000)
                {
                    Log($"npc {enemy.Value.slot} is gone after {sw.Elapsed.TotalSeconds:F1}s");
                    return true;
                }
                float dx = cur.x - _px;
                int dir = dx >= 0 ? +1 : -1;
                var face = dir > 0 ? UpdatePlayerControlFlags.ControlRight : UpdatePlayerControlFlags.ControlLeft;
                if (Math.Abs(dx) > 34f)
                {
                    _px += (48f / 60f) * dir;
                    SendUpdate(48f * dir, face);
                }
                else
                {
                    SendUpdate(0f, face | UpdatePlayerControlFlags.ControlUseItem);
                    swings++;
                }
                await Task.Delay(90, ct);
            }
        }
        finally
        {
            _fightingSlot = -1;
            _selectedItem = 0;   // back to the pickaxe for mining
            SendUpdate(0f, UpdatePlayerControlFlags.None);
            _lastFight = DateTime.UtcNow;
        }
        Log($"fight loop ended on npc {enemy.Value.slot} after {sw.Elapsed.TotalSeconds:F1}s, {swings} swings");
        return true;
    }

    // The bot does not simulate gravity, so snap it down onto the first floor below it.
    private void SettleOnGround()
    {
        int px = TileX(), py = TileY();
        if (IsSolid(px, py + 1)) return;
        for (int d = 1; d <= 3; d++)
        {
            if (!IsSolid(px, py + 1 + d)) continue;
            _py += 16f * d;
            SendUpdate(0f, UpdatePlayerControlFlags.None);
            Log($"settled on ground at ({px},{TileY()})");
            return;
        }
    }

    private async Task ClimbToSurface(CancellationToken ct)
    {
        for (int step = 0; step < 80 && !ct.IsCancellationRequested; step++)
        {
            int px = TileX(), py = TileY();
            if (py - _spawnY <= 2) { Log($"climbed out at ({px},{py})"); break; }
            for (int dy = 1; dy <= 3; dy++) await KillTileAt(px, py - dy, ct);
            await MoveYSmooth(-16f, ct);
            SendUpdate(0f, UpdatePlayerControlFlags.ControlJump);
            await Task.Delay(110, ct);
        }
        SendUpdate(0f, UpdatePlayerControlFlags.None);
        SettleOnGround();
        _digBudget = 2;
        Log($"after climbing at ({TileX()},{TileY()}), depth {TileY() - _spawnY}");
    }

    private async Task MineTo(int tx, int ty, CancellationToken ct)
    {
        int guard = 0;
        while (guard++ < 400 && !ct.IsCancellationRequested && Math.Abs(TileX() - tx) > 1)
        {
            int dir = tx > TileX() ? +1 : -1;
            if (!await StepForward(dir, ct)) break;
        }
        SendUpdate(0f, UpdatePlayerControlFlags.None);
        int cx = TileX();
        if (Math.Abs(cx - tx) > 3)
        {
            Log($"could not reach ore at ({tx},{ty}), skipping it");
            _skip.Add(Key(tx, ty));
            return;
        }
        for (int g2 = 0; g2 < 40 && !ct.IsCancellationRequested; g2++)
        {
            int cy = TileY();
            if (Math.Abs(cy - ty) <= 3) break;
            if (ty > cy)
            {
                await KillTileAt(cx, cy + 2, ct);
                await KillTileAt(cx, cy + 3, ct);
                await MoveYSmooth(16f, ct);
            }
            else
            {
                for (int dy = 1; dy <= 3; dy++) await KillTileAt(cx, cy - dy, ct);
                await MoveYSmooth(-16f, ct);
            }
            SendUpdate(0f, UpdatePlayerControlFlags.None);
            await Task.Delay(120, ct);
        }
        int cy2 = TileY();
        for (int dx = -1; dx <= 1; dx++)
            for (int dy = 0; dy <= 3; dy++)
            {
                int yy = cy2 + dy;
                if (!IsOre(TileAt(cx + dx, yy))) continue;
                Send(new Tile { Action = TileAction.KillTile, TileX = (short)(cx + dx), TileY = (short)yy, Value = 0, Style = 0 });
                _tiles[Key(cx + dx, yy)] = Air;
                _oreMined++;
                await Task.Delay(130, ct);
            }
        SendUpdate(0f, UpdatePlayerControlFlags.None);
        Log($"ore run done at ({TileX()},{TileY()}), ore mined {_oreMined}");
    }

    private async Task DigShaft(CancellationToken ct)
    {
        int cx = TileX();
        int startY = TileY();
        Log($"shaft: single column x={cx} from y={startY}, width 1");
        for (int row = 0; row < 8 && !ct.IsCancellationRequested; row++)
        {
            int cy = TileY();
            if (PlayerNear(cx, cy + 2, 6)) { Log($"shaft: stopped, a player is near ({cx},{cy})"); break; }
            await KillTileAt(cx, cy + 2, ct);
            await KillTileAt(cx, cy + 3, ct);
            Log($"shaft: cleared column x={cx} rows {cy + 2}-{cy + 3}");
            await MoveYSmooth(32f, ct);
            await Task.Delay(120, ct);
            if (FindOre(cx, TileY(), 8) != null) { Log($"shaft: ore spotted at depth {TileY() - _spawnY}"); return; }
        }
        int dir = _preferRight ? +1 : -1;
        for (int i = 0; i < 40 && !ct.IsCancellationRequested; i++)
        {
            if (!await StepForward(dir, ct)) break;
            if (FindOre(TileX(), TileY(), 6) != null) { Log("tunnel: ore spotted"); return; }
        }
        Log($"shaft done at ({TileX()},{TileY()}), depth {TileY() - _spawnY}");
    }

    private string ReplyFor(string text)
    {
        string t = Norm(text);
        if (t.Contains("ازيك") || t.Contains("إزيك") || t.Contains("عامل ايه") || t.Contains("هاي") || t.Contains("hi") || t.Contains("hello"))
            return "hey! I am " + _name + ". " + _busy;
        if (t.Contains("بتعمل") || t.Contains("what"))
            return "I am " + _busy + ".";
        if (t.Contains("تعالي") || t.Contains("يلا") || t.Contains("come"))
            return "ok, coming to you. " + _busy;
        if (t.Contains("ساعد") || t.Contains("مساعدة") || t.Contains("help"))
            return "sure, tell me what you need and I will do it.";
        return "ok. " + _busy;
    }

    private void SendPlayerInfo()
    {
        Send(new PlayerInfo
        {
            PlayerId = _slot,
            SkinVariant = 0,
            VoiceVariant = 1,
            VoicePitchOffset = 0f,
            Hair = 0,
            Name = _name,
            HairDye = 0,
            HideVisibleAccessory = 0,
            HideMisc = 0,
            HairColor = new ColorStruct { R = 215, G = 90, B = 55 },
            SkinColor = new ColorStruct { R = 255, G = 125, B = 90 },
            EyeColor = new ColorStruct { R = 105, G = 90, B = 75 },
            ShirtColor = new ColorStruct { R = 175, G = 165, B = 140 },
            UnderShirtColor = new ColorStruct { R = 160, G = 180, B = 215 },
            PantsColor = new ColorStruct { R = 255, G = 230, B = 175 },
            ShoeColor = new ColorStruct { R = 160, G = 105, B = 60 },
            DifficultyFlags = PlayerDifficultyFlags.None,
            TorchAndCartFlags = PlayerTorchAndCartFlags.None,
            ConsumableUnlockFlags = PlayerConsumableUnlockFlags.None,
        });
    }

    // A real player dies, waits a moment and respawns at the world spawn point.
    private void OnDeath(string reason)
    {
        if (_dead) return;
        _dead = true;
        _spawned = false;
        _hp = 0;
        _deaths++;
        Log($"I died ({reason}), deaths={_deaths}");
        Say("ow, I died. respawning in a moment.");
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(9000); } catch { }
            if (!_dead) return;
            _dead = false;
            SendSpawn();
            Log("respawned at the world spawn");
        });
    }

    private void SendSpawn()
    {
        if (_spawned) return;
        _spawned = true;
        LastState = "in world";
        _px = _spawnX * 16f + 8f;
        _py = _spawnY * 16f - 42f;
        Send(new PlayerSpawn
        {
            PlayerId = _slot,
            SpawnX = _spawnX,
            SpawnY = _spawnY,
            RespawnTimer = 0,
            NumberOfDeathsPVE = _deaths,
            NumberOfDeathsPVP = 0,
            Team = 0,
            SpawnContext = 0,
        });
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(700);
                SendInventory();
                await Task.Delay(2500);
                SendInventory();
                Log("inventory synced (slot 0 = copper pickaxe)");
            }
            catch (Exception ex) { Log($"inventory sync error: {ex.Message}"); }
        });
    }
}
