using System.Diagnostics;
using System.IO.Compression;
using System.Net.Sockets;
using System.Text;
using Multiplicity.Packets;

namespace TerrariaBot;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        string host = args.Length > 0 ? args[0] : "127.0.0.1";
        int port = args.Length > 1 ? int.Parse(args[1]) : 7777;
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
                            var buf = new byte[1024];
                            await st.ReadAsync(buf, 0, buf.Length, cts.Token);
                            var head = Encoding.UTF8.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nContent-Type: text/plain\r\nConnection: close\r\n\r\n");
                            await st.WriteAsync(head, 0, head.Length, cts.Token);
                            await st.WriteAsync(new byte[] { 0x6F, 0x6B }, 0, 2, cts.Token);
                            await st.FlushAsync(cts.Token);
                        }
                        catch { }
                    });
                }
            });
        }

        while (!cts.IsCancellationRequested)
        {
            try
            {
                var bot = new Bot(host, port, name);
                await bot.RunAsync(cts.Token);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { Console.WriteLine($"[reconnect] {ex.GetType().Name}: {ex.Message}"); }
            if (cts.IsCancellationRequested) break;
            Console.WriteLine("[reconnect] reconnecting in 45s...");
            try { await Task.Delay(45000, cts.Token); } catch { break; }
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
    private static long Key(int x, int y) => ((long)x << 32) ^ (uint)y;
    private static bool FrameImp(int t) => t < 754 && (FrameImportant[t / 64] & (1UL << (t % 64))) != 0;
    private readonly Dictionary<byte, string> _names = new();
    private readonly List<string> _owners = (Environment.GetEnvironmentVariable("BOT_OWNER") ?? "")
        .Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
    private short _spawnX, _spawnY;
    private short _maxTilesX, _maxTilesY;
    private float _px, _py;
    private bool _spawned, _askedSections;
    private readonly object _sendLock = new();
    private readonly SemaphoreSlim _actionLock = new(1, 1);
    private readonly Random _rng = new();

    public Bot(string host, int port, string name) { _host = host; _port = port; _name = name; }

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
        Say("أهلاً، أنا Kareem. اكتب: امشي يمين / احفر تحت / اقف");

        // Planner: use the decoded tile map to pick a real goal (nearest tree), walk to it and chop it.
        _ = Task.Run(async () =>
        {
            int exploreDir = +1;
            while (!ct.IsCancellationRequested)
            {
                if (!await _actionLock.WaitAsync(0)) { try { await Task.Delay(700, ct); } catch { return; } continue; }
                try
                {
                    if ((DateTime.UtcNow - _skipReset).TotalSeconds > 90) { _skip.Clear(); _skipReset = DateTime.UtcNow; }
                    int px = (int)Math.Floor(_px / 16f);
                    int py = (int)Math.Floor(_py / 16f);
                    var tree = FindTree(px, py, 80);
                    if (tree == null)
                    {
                        Log($"no tree in range, digging down from ({px},{py})");
                        int cx = px, cy = py;
                        for (int step = 0; step < 4 && !ct.IsCancellationRequested; step++)
                        {
                            for (int dy = 1; dy <= 2; dy++)
                                for (int dx = -1; dx <= 1; dx++)
                                {
                                    int tx2 = cx + dx, ty2 = cy + dy;
                                    if (!IsSolid(tx2, ty2)) continue;
                                    Send(new Tile { Action = TileAction.KillTile, TileX = (short)tx2, TileY = (short)ty2, Value = 0, Style = 0 });
                                    _tiles[Key(tx2, ty2)] = Air;
                                    await Task.Delay(90, ct);
                                }
                            _py += 32f;
                            cy += 2;
                            SendUpdate(0f, UpdatePlayerControlFlags.None);
                            await Task.Delay(220, ct);
                            if (FindTree(cx, cy, 60) != null) break;
                            for (int hstep = 0; hstep < 90 && !ct.IsCancellationRequested; hstep++)
                            {
                                int ax = cx + exploreDir;
                                int bodyY = cy - 1;
                                if (IsSolid(ax, bodyY) || IsSolid(ax, bodyY - 1))
                                {
                                    for (int dy2 = 0; dy2 < 2; dy2++)
                                    {
                                        int yy = bodyY - dy2;
                                        if (!IsSolid(ax, yy)) continue;
                                        Send(new Tile { Action = TileAction.KillTile, TileX = (short)ax, TileY = (short)yy, Value = 0, Style = 0 });
                                        _tiles[Key(ax, yy)] = Air;
                                        await Task.Delay(90, ct);
                                    }
                                }
                                _px += (48f / 60f) * exploreDir;
                                cx = (int)Math.Floor(_px / 16f);
                                SendUpdate(48f * exploreDir, exploreDir > 0 ? UpdatePlayerControlFlags.ControlRight : UpdatePlayerControlFlags.ControlLeft);
                                await Task.Delay(16, ct);
                            }
                            SendUpdate(0f, UpdatePlayerControlFlags.None);
                        }
                        exploreDir = -exploreDir;
                        Log($"dug to ({cx},{cy})");
                        continue;
                    }
                    int tx = tree.Value.x, ty = tree.Value.y;
                    Log($"goal: tree at ({tx},{ty}); player ({px},{py})");
                    int guard = 0;
                    while (guard++ < 500 && !ct.IsCancellationRequested)
                    {
                        int cur = (int)Math.Floor(_px / 16f);
                        if (Math.Abs(cur - tx) <= 1) break;
                        int dir = tx > cur ? +1 : -1;
                        int ahead = cur + dir;
                        int bodyY = (int)Math.Floor(_py / 16f);
                        if (IsSolid(ahead, bodyY) || IsSolid(ahead, bodyY - 1))
                        {
                            for (int dy = 0; dy < 2; dy++)
                            {
                                int yy = bodyY - dy;
                                if (!IsSolid(ahead, yy)) continue;
                                Send(new Tile { Action = TileAction.KillTile, TileX = (short)ahead, TileY = (short)yy, Value = 0, Style = 0 });
                                _tiles[Key(ahead, yy)] = Air;
                                await Task.Delay(100, ct);
                            }
                            Log($"mined through at ({ahead},{bodyY})");
                        }
                        if (TileAt(ahead, bodyY + 1) == Air && TileAt(ahead, bodyY) == Air)
                        {
                            if (TileAt(ahead + dir, bodyY + 1) == Air && TileAt(ahead + 2 * dir, bodyY + 1) == Air)
                            {
                                Log($"gap too wide at ({ahead},{bodyY}), skipping goal ({tx},{ty})");
                                _skip.Add(Key(tx, ty));
                                _preferRight = !_preferRight;
                                break;
                            }
                            Log($"jumping gap at ({ahead},{bodyY})");
                            float startY = _py;
                            for (int i = 1; i <= 26 && !ct.IsCancellationRequested; i++)
                            {
                                _py = startY - (float)(Math.Sin(Math.PI * i / 26.0) * 44.0);
                                _px += (48f / 60f) * dir;
                                SendUpdate(48f * dir, dir > 0 ? UpdatePlayerControlFlags.ControlRight : UpdatePlayerControlFlags.ControlLeft);
                                await Task.Delay(16, ct);
                            }
                            _py = startY;
                            SendUpdate(0f, UpdatePlayerControlFlags.None);
                            continue;
                        }
                        _px += (48f / 60f) * dir;
                        SendUpdate(48f * dir, dir > 0 ? UpdatePlayerControlFlags.ControlRight : UpdatePlayerControlFlags.ControlLeft);
                        await Task.Delay(16, ct);
                    }
                    SendUpdate(0f, UpdatePlayerControlFlags.None);
                    int curNow = (int)Math.Floor(_px / 16f);
                    if (Math.Abs(curNow - tx) > 2)
                    {
                        Log($"unreachable tree ({tx},{ty}), switching direction");
                        _skip.Add(Key(tx, ty));
                        _preferRight = !_preferRight;
                        continue;
                    }
                    for (int pass = 0; pass < 5 && !ct.IsCancellationRequested; pass++)
                    {
                        bool any = false;
                        for (int k = 0; k < 10; k++)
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
                    Log($"chopped tree at ({tx},{ty})");
                }
                catch (OperationCanceledException) { return; }
                finally { _actionLock.Release(); }
                try { await Task.Delay(300, ct); } catch { return; }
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

    private async Task HandleCommand(string text, CancellationToken ct)
    {
        var t = text.Trim();
        Log($"command: {t}");
        if (t.Contains("امشي") || t.Contains("مشي") || t.Contains("روح يمين") || t.Contains("walk"))
            await Walk(3.0, +1, ct);
        else if (t.Contains("احفر") || t.Contains("حفر") || t.Contains("mine"))
            await Mine(ct);
        else if (t.Contains("اقف") || t.Contains("قف") || t.Contains("stop"))
            Say("واقف.");
        else if (t.Contains("بيكاكس") || t.Contains("pickaxe"))
            Say("البيكاكس محتاج: 3 Iron/Lead Bars + 3 Wood (Anvil). والـMolten Pickaxe محتاج Hellstone Bars + Obsidian.");
        else
            Log("unrecognized, ignoring");
    }

    private async Task Walk(double seconds, int dir, CancellationToken ct)
    {
        if (!await _actionLock.WaitAsync(0)) { Say("مشغول حالاً."); return; }
        try
        {
            Say(dir > 0 ? "ماشي يمين." : "ماشي شمال.");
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
        if (!await _actionLock.WaitAsync(0)) { Say("مشغول حالاً."); return; }
        try
        {
            int tx = (int)Math.Floor(_px / 16f);
            int ty = (int)Math.Floor(_py / 16f) + 3;
            Say("بحفر تحت.");
            for (int i = 0; i < 4; i++)
            {
                Send(new Tile { Action = TileAction.KillTile, TileX = (short)tx, TileY = (short)ty, Value = 0, Style = 0 });
                await Task.Delay(180 + _rng.Next(0, 120), ct);
            }
            Log($"mined ({tx},{ty})");
        }
        finally { _actionLock.Release(); }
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
            SelectedItem = 0,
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

    private void HandlePacket(byte id, byte[] frame)
    {
        int payloadLen = frame.Length - 1;
        if (id != 13 && id != 10 && id != 11 && id != 20 && id != 23 && id != 27 && id != 82 && id != 5 && id != 32 && id != 49)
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
                        Log($"player {pid} = {name}");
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
                            bool isEcho = text.StartsWith("فهمت") || text.StartsWith("مشغول")
                                       || text.StartsWith("أهلاً، أنا RusteyBot") || text.StartsWith("ماشي يمين")
                                       || text.StartsWith("بحفر") || text.StartsWith("واقف");
                            string sender = _names.TryGetValue(author, out var nm) ? nm : $"?{author}";
                            bool isOwner = _owners.Count > 0 &&
                                _owners.Any(o => string.Equals(o, sender, StringComparison.OrdinalIgnoreCase));
                            if (!fromServer && !isEcho && author != _slot && !string.IsNullOrWhiteSpace(text))
                            {
                                if (!isOwner)
                                {
                                    Log($"IGNORED chat from '{sender}': {text}");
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

    private int TileAt(int x, int y) => _tiles.TryGetValue(Key(x, y), out var b) ? b : -2;

    private bool IsSolid(int x, int y) { int t = TileAt(x, y); return t > 0 && t != 5 && t != Air; }

    private (int x, int y)? FindTree(int px, int py, int radius)
    {
        for (int d = 1; d <= radius; d++)
        {
            for (int s2 = 0; s2 < 2; s2++)
            {
                int sgn = (_preferRight ? s2 : 1 - s2);
                int tx = px + (sgn == 0 ? d : -d);
                for (int ty = py + 1; ty >= py - 25; ty--)
                {
                    if (TileAt(tx, ty) == 5 && !_skip.Contains(Key(tx, ty)))
                    {
                        int lowest = ty;
                        while (TileAt(tx, lowest + 1) == 5) lowest++;
                        return (tx, lowest);
                    }
                }
            }
        }
        return null;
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

    private void SendSpawn()
    {
        if (_spawned) return;
        _spawned = true;
        _px = _spawnX * 16f + 8f;
        _py = _spawnY * 16f - 42f;
        Send(new PlayerSpawn
        {
            PlayerId = _slot,
            SpawnX = _spawnX,
            SpawnY = _spawnY,
            RespawnTimer = 0,
            NumberOfDeathsPVE = 0,
            NumberOfDeathsPVP = 0,
            Team = 0,
            SpawnContext = 0,
        });
    }
}
