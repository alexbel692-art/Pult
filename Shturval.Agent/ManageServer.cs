using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Shturval.Common;

namespace Shturval.Agent;

/// <summary>Защита от подбора пароля: 5 неверных попыток — адрес закрыт на 5 минут.</summary>
sealed class LoginGuard
{
    readonly Dictionary<IPAddress, (int Fails, DateTime BlockedUntil)> _fails = new();

    public bool IsBlocked(IPAddress ip)
    {
        lock (_fails) return _fails.TryGetValue(ip, out var f) && f.BlockedUntil > DateTime.UtcNow;
    }

    public void Success(IPAddress ip) { lock (_fails) _fails.Remove(ip); }

    public void Fail(IPAddress ip)
    {
        lock (_fails)
        {
            _fails.TryGetValue(ip, out var f);
            f.Fails++;
            if (f.Fails >= 5) { f.BlockedUntil = DateTime.UtcNow.AddMinutes(5); f.Fails = 0; Log.Write($"{ip} заблокирован на 5 минут"); }
            _fails[ip] = f;
        }
    }
}

/// <summary>
/// Канал управления для сервера ИнфраПульта: порт экрана + 1 (по умолчанию 5651).
/// Живёт в самой службе, поэтому работает и до входа пользователя и не мешает сессии удалённого экрана.
/// Рукопожатие, пароль, шифрование и список адресов — те же, что у экрана.
/// Запрос — JSON {id, cmd, …}, ответ — JSON {id, ok, error, data}; файлы идут кусками ManageChunk.
/// </summary>
sealed class ManageServer
{
    readonly LoginGuard _guard = new();
    readonly CancellationTokenSource _stop = new();
    readonly SemaphoreSlim _collect = new(1, 1);
    readonly Metrics _metrics = new();
    readonly System.Collections.Concurrent.ConcurrentDictionary<SecureChannel, byte> _open = new();

    /// <summary>О новой заявке сообщаем серверу сразу: {event: "help"}, саму заявку он заберёт командой help.</summary>
    public ManageServer(HelpDesk help) => help.Added += () =>
    {
        foreach (var ch in _open.Keys) _ = Task.Run(async () => { try { await ReplyAsync(ch, new { @event = "help" }); } catch { /* соединение закрылось */ } });
    };

    public void Start() => _ = Task.Run(RunAsync);
    public void Stop() => _stop.Cancel();

    async Task RunAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpListener? listener = null;
            try
            {
                int port = AgentConfig.Load().Port + 1;
                listener = new TcpListener(IPAddress.Any, port);
                listener.Start();
                Log.Write($"канал управления: порт {port}");
                while (true)
                {
                    var client = await listener.AcceptTcpClientAsync(_stop.Token);
                    _ = Task.Run(() => HandleAsync(client));
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Log.Write("канал управления: " + ex.Message); }
            finally { try { listener?.Stop(); } catch { } }
            try { await Task.Delay(5000, _stop.Token); } catch { return; }
        }
    }

    async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            var ip = ((IPEndPoint)client.Client.RemoteEndPoint!).Address;
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            try
            {
                var cfg = AgentConfig.Load(); // каждый раз заново: пароль могли сменить без перезапуска службы
                if (!cfg.HasPassword || !cfg.IsAllowed(ip) || _guard.IsBlocked(ip)) return;
                client.NoDelay = true;

                SecureChannel channel;
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    channel = await SecureChannel.AcceptAsync(client.GetStream(), cfg.GetKey(), cfg.GetSalt(), timeout.Token);
                }
                catch (AuthFailedException) { _guard.Fail(ip); Log.Write($"канал управления: неверный пароль с {ip}"); return; }
                catch (Exception ex) when (ex is EndOfStreamException or IOException or OperationCanceledException) { return; }

                _guard.Success(ip);
                using (channel)
                {
                    _open[channel] = 0;
                    try { await SessionAsync(channel, ip); } finally { _open.TryRemove(channel, out _); }
                }
            }
            catch (Exception ex) when (ex is EndOfStreamException or IOException or OperationCanceledException) { }
            catch (Exception ex) { Log.Write($"канал управления, {ip}: {ex.Message}"); }
        }
    }

    async Task SessionAsync(SecureChannel ch, IPAddress ip)
    {
        IncomingFile? file = null;
        try
        {
            while (true)
            {
                var (type, p) = await ch.ReceiveAsync(_stop.Token);
                if (type == MsgType.ManageChunk)
                {
                    if (file == null) throw new InvalidDataException("кусок файла без начала передачи");
                    string? err = null;
                    try { await file.WriteAsync(p); }
                    catch (Exception ex) { err = ex.Message; file.Dispose(); file = null; }
                    await ReplyAsync(ch, new { chunk = true, ok = err == null, error = err });
                    if (err != null) return;
                    continue;
                }
                if (type != MsgType.ManageRequest) continue;

                var req = JsonNode.Parse(p)!.AsObject();
                int id = (int?)req["id"] ?? 0;
                var cmd = (string?)req["cmd"] ?? "";
                try
                {
                    object? data = null;
                    switch (cmd)
                    {
                        case "info": data = AgentInfo.Get(); break;
                        case "report": data = await CollectAsync(_metrics.Report); break;
                        case "inventory": data = await CollectAsync(Inventory.Collect); break;
                        case "power": Power((string?)req["action"] ?? "", (int?)req["delaySec"] ?? 60, (string?)req["message"] ?? "", ip); break;
                        case "removeOldAgent": OldAgent.Remove(); break;
                        case "services": data = await Task.Run(Actions.Services); break;
                        case "restartService": data = await Task.Run(() => Actions.RestartService((string?)req["name"] ?? "")); Log.Write($"{ip}: перезапуск службы {req["name"]}"); break;
                        case "clearPrint": data = await Task.Run(Actions.ClearPrint); Log.Write($"{ip}: очистка очереди печати"); break;
                        case "cleanTemp": data = await Task.Run(Actions.CleanTemp); Log.Write($"{ip}: удаление временных файлов"); break;
                        case "prints": { long since = (long?)req["since"] ?? 0; data = await Task.Run(() => Prints.Read(since)); break; }
                        case "help": data = HelpDesk.Next(); break;
                        case "helpDone": HelpDesk.Done((string?)req["ticket"] ?? ""); break;
                        case "prepare":
                            data = await Task.Run(() => Prepare.Apply((string?)req["name"] ?? "", (string?)req["domain"] ?? "", (string?)req["ou"] ?? "", (string?)req["user"] ?? "", (string?)req["password"] ?? "",
                                req["printers"]?.AsArray().Select(x => (string?)x ?? "").Where(x => x != "").ToArray() ?? []));
                            break;
                        case "begin":
                            file?.Dispose();
                            file = IncomingFile.Begin((string?)req["kind"] ?? "file", (string?)req["name"] ?? "", (long?)req["size"] ?? -1);
                            break;
                        case "end":
                        {
                            if (file == null) throw new InvalidOperationException("передача не начата");
                            var f = file; file = null;
                            using (f)
                            {
                                f.Finish((string?)req["sha256"] ?? "");
                                if (f.IsProgram)
                                {
                                    var args = (string?)req["args"] ?? "";
                                    Log.Write($"установка от {ip}: {f.FinalPath} {args}");
                                    data = await Task.Run(() => Prepare.RunProgram(f.FinalPath, args));
                                    break;
                                }
                                Log.Write($"{(f.IsUpdate ? "обновление" : "файл")} от {ip}: {f.FinalPath}");
                                data = new { path = f.FinalPath, name = Path.GetFileName(f.FinalPath) };
                                if (f.IsUpdate) StartUpdate(f.FinalPath);
                            }
                            break;
                        }
                        default: throw new InvalidOperationException("неизвестная команда " + cmd);
                    }
                    await ReplyAsync(ch, new { id, ok = true, data });
                }
                catch (Exception ex) when (ex is not (IOException or OperationCanceledException) || cmd is "begin" or "end")
                {
                    Log.Write($"канал управления, {cmd}: {ex.Message}");
                    await ReplyAsync(ch, new { id, ok = false, error = ex.Message });
                }
            }
        }
        finally { file?.Dispose(); }
    }

    static readonly JsonSerializerOptions Json = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static Task ReplyAsync(SecureChannel ch, object o) => ch.SendAsync(MsgType.ManageReply, JsonSerializer.SerializeToUtf8Bytes(o, Json));

    /// <summary>Сбор идёт через WMI и бывает долгим — по одному за раз и не в потоке приёма.</summary>
    async Task<object> CollectAsync(Func<object> f)
    {
        await _collect.WaitAsync(_stop.Token);
        try { return await Task.Run(f); } finally { _collect.Release(); }
    }

    static void Power(string action, int delay, string message, IPAddress ip)
    {
        delay = Math.Clamp(delay, 0, 3600);
        if (message.Length > 250) message = message[..250];
        if (string.IsNullOrWhiteSpace(message)) message = "Компьютер будет выключен администратором. Сохраните работу.";
        string[] args = action switch
        {
            "shutdown" => ["/s", "/t", delay.ToString(), "/c", message, "/d", "p:0:0"],
            "restart" => ["/r", "/t", delay.ToString(), "/c", message, "/d", "p:0:0"],
            "cancel" => ["/a"],
            _ => throw new InvalidOperationException("неизвестная команда питания " + action),
        };
        var (code, text) = Tool.Run("shutdown.exe", args);
        Log.Write($"питание от {ip}: {action}, задержка {delay} с, код {code}");
        // /a без запланированного выключения возвращает 1116 — это не ошибка
        if (code != 0 && !(action == "cancel" && code == 1116)) throw new InvalidOperationException($"shutdown: код {code} {text}".Trim());
    }

    /// <summary>Новая версия ставит себя сама отдельным процессом: служба не может заменить собственный файл.</summary>
    static void StartUpdate(string exe)
    {
        Process.Start(new ProcessStartInfo(exe, "selfupdate") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(exe)! })!.Dispose();
    }
}

/// <summary>Приём файла: на рабочий стол вошедшего пользователя либо обновление агента.</summary>
sealed class IncomingFile : IDisposable
{
    const long MaxFile = 20L * 1024 * 1024 * 1024, MaxUpdate = 400L * 1024 * 1024;

    readonly FileStream _fs;
    readonly UserContext? _user;
    readonly long _size;
    readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    long _got;
    bool _done;

    public bool IsUpdate { get; }
    public bool IsProgram { get; private init; }
    public string FinalPath { get; }

    IncomingFile(FileStream fs, UserContext? user, long size, bool update)
    {
        _fs = fs; _user = user; _size = size; IsUpdate = update; FinalPath = fs.Name;
    }

    public static string UpdateDir => Path.Combine(AgentConfig.Dir, "update");

    public static IncomingFile Begin(string kind, string name, long size)
    {
        bool update = kind == "update";
        if (size < 0 || size > (update ? MaxUpdate : MaxFile)) throw new InvalidOperationException("недопустимый размер файла");
        if (update)
        {
            // папка настроек закрыта для всех, кроме SYSTEM и администраторов, — подменить файл нельзя
            Directory.CreateDirectory(UpdateDir);
            var path = Path.Combine(UpdateDir, "ShturvalUpdate.exe");
            return new IncomingFile(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None), null, size, true);
        }

        name = CleanName(name);
        if (kind == "program")
        {
            if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !name.EndsWith(".msi", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("программа — это файл .exe или .msi");
            // каждый раз новая папка внутри закрытой: рядом не окажется чужих библиотек
            var dir = Path.Combine(AgentConfig.Dir, "programs", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return new IncomingFile(new FileStream(Path.Combine(dir, name), FileMode.CreateNew, FileAccess.Write, FileShare.None), null, size, false) { IsProgram = true };
        }
        var user = UserContext.Active();
        try
        {
            // создаём от имени пользователя: файл принадлежит ему, а подставная ссылка в его папке
            // не даст записать туда, куда у него самого нет доступа
            var fs = user != null
                ? user.Run(() => CreateUnique(user.Desktop, name))
                : CreateUnique(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), name);
            return new IncomingFile(fs, user, size, false);
        }
        catch { user?.Dispose(); throw; }
    }

    static string CleanName(string name)
    {
        name = name.Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..];
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        name = name.Trim().TrimEnd('.', ' ');
        if (name.Length == 0) name = "файл";
        if (name.Length > 180) { var e = Path.GetExtension(name); if (e.Length > 20) e = ""; name = name[..(180 - e.Length)] + e; }
        return name;
    }

    static FileStream CreateUnique(string dir, string name)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (int i = 1; ; i++)
        {
            var path = Path.Combine(dir, i == 1 ? name : $"{stem} ({i}){ext}");
            try { return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None); }
            catch (IOException) when (i < 1000 && (File.Exists(path) || Directory.Exists(path))) { }
        }
    }

    public async Task WriteAsync(byte[] data)
    {
        _got += data.Length;
        if (_got > _size) throw new InvalidOperationException("пришло больше данных, чем заявлено");
        _hash.AppendData(data);
        await _fs.WriteAsync(data);
    }

    public void Finish(string sha256)
    {
        var sum = Convert.ToHexString(_hash.GetHashAndReset()).ToLowerInvariant();
        if (_got != _size) throw new InvalidOperationException($"файл пришёл не целиком: {_got} из {_size}");
        if (sha256.Length == 0 || !string.Equals(sum, sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("контрольная сумма не совпала");
        _fs.Dispose();
        _done = true;
    }

    public void Dispose()
    {
        _fs.Dispose();
        if (!_done) // передача оборвалась — недокачанный файл не оставляем
            try { if (_user != null) _user.Run(() => { File.Delete(FinalPath); return 0; }); else File.Delete(FinalPath); } catch { }
        _user?.Dispose();
        _hash.Dispose();
    }
}

static class AgentInfo
{
    static string? _sha;

    public static string Version
    {
        get
        {
            var v = System.Reflection.Assembly.GetExecutingAssembly()
                .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "?";
            int i = v.IndexOf('+'); // 0.3.0+<хеш коммита>
            return i > 0 && v.Length > i + 7 ? v[..(i + 8)] : v;
        }
    }

    public static object Get()
    {
        if (_sha == null) { using var f = File.OpenRead(Environment.ProcessPath!); _sha = Convert.ToHexString(SHA256.HashData(f)).ToLowerInvariant(); }
        return new { version = Version, sha256 = _sha, hostname = Environment.MachineName, oldAgent = OldAgent.Present() };
    }
}

/// <summary>Прежний отдельный агент мониторинга (задача планировщика с PowerShell) — его работу теперь делает эта служба.</summary>
static class OldAgent
{
    const string Task = "InfraPultAgent";
    static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "InfraPult");

    public static bool Present() => Tool.Run("schtasks.exe", "/Query", "/TN", Task).Code == 0;

    public static void Remove()
    {
        if (!Present()) return;
        Tool.Run("schtasks.exe", "/End", "/TN", Task);
        var (code, text) = Tool.Run("schtasks.exe", "/Delete", "/TN", Task, "/F");
        if (code != 0) throw new InvalidOperationException("не удалось удалить старую задачу: " + text);
        try { Directory.Delete(Dir, true); } catch { }
        Log.Write("старый агент мониторинга удалён: данные собирает служба Штурвала");
    }
}

static class Tool
{
    public static (int Code, string Text) Run(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, file)) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEndAsync();
        var text = p.StandardOutput.ReadToEnd() + err.Result;
        p.WaitForExit();
        return (p.ExitCode, text.Trim());
    }
}
