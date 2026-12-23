using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Shturval.Agent;

/// <summary>
/// Заявки «Нужна помощь». Окно пользователя передаёт заявку службе через именованный канал,
/// служба хранит её на диске, пока сервер ИнфраПульта не подтвердит получение.
/// </summary>
sealed class HelpDesk
{
    public const string PipeName = "ShturvalHelp";
    const int MaxSize = 6 * 1024 * 1024, MaxPending = 20;
    static string Dir => Path.Combine(AgentConfig.Dir, "help");

    readonly CancellationTokenSource _stop = new();
    readonly SemaphoreSlim _slots = new(4, 4);
    readonly object _save = new();
    public event Action? Added;

    public void Start() => _ = Task.Run(RunAsync);
    public void Stop() => _stop.Cancel();

    static NamedPipeServerStream Create()
    {
        var sec = new PipeSecurity();
        sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(PipeName, PipeDirection.InOut, 5, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 65536, 4096, sec);
    }

    async Task RunAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await _slots.WaitAsync(_stop.Token);
                NamedPipeServerStream pipe;
                try { pipe = Create(); await pipe.WaitForConnectionAsync(_stop.Token); }
                catch { _slots.Release(); throw; }
                _ = Task.Run(async () => { try { await HandleAsync(pipe); } catch (Exception ex) { Log.Write("заявка: " + ex.Message); } finally { pipe.Dispose(); _slots.Release(); } });
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { Log.Write("канал заявок: " + ex.Message); try { await Task.Delay(5000, _stop.Token); } catch { return; } }
        }
    }

    async Task HandleAsync(NamedPipeServerStream pipe)
    {
        using var t = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        t.CancelAfter(TimeSpan.FromSeconds(30));
        string? error = null;
        try
        {
            var head = new byte[4];
            await pipe.ReadExactlyAsync(head, t.Token);
            int len = BitConverter.ToInt32(head);
            if (len <= 0 || len > MaxSize) throw new InvalidOperationException("слишком большая заявка");
            var body = new byte[len];
            await pipe.ReadExactlyAsync(body, t.Token);
            var j = JsonNode.Parse(body)!.AsObject();
            var text = ((string?)j["text"] ?? "").Trim();
            var shot = (string?)j["shot"] ?? "";
            if (text.Length > 2000) text = text[..2000];
            if (shot.Length > 0 && !IsJpeg(shot)) shot = "";
            Save(text, shot, pipe.GetImpersonationUserName());
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException or IOException) { error = ex.Message; }
        await pipe.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(new { ok = error == null, error }), t.Token);
        await pipe.FlushAsync(t.Token);
        if (error == null) Added?.Invoke();
        try { pipe.WaitForPipeDrain(); } catch (IOException) { }
    }

    static bool IsJpeg(string b64) { try { var b = Convert.FromBase64String(b64); return b.Length > 3 && b[0] == 0xFF && b[1] == 0xD8; } catch (FormatException) { return false; } }

    void Save(string text, string shot, string user)
    {
        lock (_save)
        {
            Directory.CreateDirectory(Dir);
            if (Directory.GetFiles(Dir, "*.json").Length >= MaxPending) throw new InvalidOperationException("Заявки уже отправлены и ждут связи с администратором. Позвоните, если срочно.");
            var id = Guid.NewGuid().ToString("N");
            var tmp = Path.Combine(Dir, id + ".tmp");
            File.WriteAllText(tmp, JsonSerializer.Serialize(new { id, at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), user, text, shot }));
            File.Move(tmp, Path.Combine(Dir, id + ".json"));
            Log.Write($"заявка «Нужна помощь» от {user}");
        }
    }

    /// <summary>Самая старая неотправленная заявка или null.</summary>
    public static object? Next()
    {
        if (!Directory.Exists(Dir)) return null;
        foreach (var f in new DirectoryInfo(Dir).GetFiles("*.json").OrderBy(f => f.CreationTimeUtc))
            try { return JsonNode.Parse(File.ReadAllText(f.FullName)); }
            catch (JsonException) { try { f.Delete(); } catch { } }
        return null;
    }

    public static void Done(string id)
    {
        if (!Guid.TryParseExact(id, "N", out var g)) throw new InvalidOperationException("неверный номер заявки");
        File.Delete(Path.Combine(Dir, g.ToString("N") + ".json"));
    }

    // ---------- сторона пользователя ----------
    public static void Send(string text, byte[]? shot)
    {
        using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.None, TokenImpersonationLevel.Identification);
        try { pipe.Connect(5000); }
        catch (System.TimeoutException) { throw new InvalidOperationException("Служба «Штурвал» не отвечает. Позвоните администратору."); }
        var body = JsonSerializer.SerializeToUtf8Bytes(new { text, shot = shot == null ? "" : Convert.ToBase64String(shot) });
        pipe.Write(BitConverter.GetBytes(body.Length));
        pipe.Write(body);
        pipe.Flush();
        using var ms = new MemoryStream();
        pipe.CopyTo(ms);
        var r = JsonNode.Parse(ms.ToArray())!;
        if ((bool?)r["ok"] != true) throw new InvalidOperationException((string?)r["error"] ?? "заявка не принята");
    }

    /// <summary>Снимок всех мониторов, не шире 1920 точек.</summary>
    public static byte[]? Screenshot()
    {
        try
        {
            var v = SystemInformation.VirtualScreen;
            using var full = new Bitmap(v.Width, v.Height, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(full)) g.CopyFromScreen(v.Location, Point.Empty, v.Size);
            double k = Math.Min(1, 1920.0 / v.Width);
            using var small = new Bitmap(Math.Max(1, (int)(v.Width * k)), Math.Max(1, (int)(v.Height * k)), PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(small)) { g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.DrawImage(full, 0, 0, small.Width, small.Height); }
            using var ms = new MemoryStream();
            using var ep = new EncoderParameters(1);
            ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 75L);
            small.Save(ms, ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid), ep);
            return ms.ToArray();
        }
        catch (Exception ex) when (ex is Win32Exception or ExternalException or ArgumentException) { return null; }
    }

    /// <summary>ShturvalAgent callhelp [--text "…"] — с текстом отправляет сразу, без окна.</summary>
    public static int RunUi(string[] args)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        var shot = Screenshot(); // до появления окна, чтобы оно не закрывало проблему
        if (args.Length == 2 && args[0] == "--text")
        {
            try { Send(args[1], shot); return 0; } catch (Exception ex) { Console.WriteLine(ex.Message); return 1; }
        }
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new HelpForm(shot));
        return 0;
    }
}

sealed class HelpForm : Form
{
    public HelpForm(byte[]? shot)
    {
        Text = "Нужна помощь";
        Font = new Font("Segoe UI", 10f);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;
        AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink;
        try { Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!); } catch { }

        var p = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(16) };
        var box = new TextBox { Multiline = true, Width = 440, Height = 110, MaxLength = 2000, ScrollBars = ScrollBars.Vertical, AcceptsReturn = true };
        var attach = new CheckBox { Text = "Приложить снимок экрана — его увидит администратор", AutoSize = true, Checked = shot != null, Enabled = shot != null, Margin = new Padding(3, 10, 3, 3) };
        var status = new Label { AutoSize = true, MaximumSize = new Size(440, 0), Margin = new Padding(3, 6, 3, 6) };
        var send = new Button { Text = "Отправить администратору", AutoSize = true, Padding = new Padding(10, 4, 10, 4) };
        p.Controls.Add(new Label { Text = "Что случилось? Напишите в двух словах.", AutoSize = true, Margin = new Padding(3, 0, 3, 6) });
        p.Controls.Add(box);
        p.Controls.Add(attach);
        if (shot != null)
        {
            var pic = new PictureBox { Image = Image.FromStream(new MemoryStream(shot)), SizeMode = PictureBoxSizeMode.Zoom, Width = 440, Height = 180, BorderStyle = BorderStyle.FixedSingle };
            attach.CheckedChanged += (_, _) => pic.Visible = attach.Checked;
            p.Controls.Add(pic);
        }
        p.Controls.Add(status);
        p.Controls.Add(send);
        Controls.Add(p);
        ActiveControl = box;

        send.Click += async (_, _) =>
        {
            if (box.Text.Trim().Length == 0) { status.Text = "Напишите, что случилось."; box.Focus(); return; }
            send.Enabled = false; status.Text = "Отправляю…";
            var text = box.Text; var pic = attach.Checked ? shot : null;
            try
            {
                await Task.Run(() => HelpDesk.Send(text, pic));
                status.Text = "Заявка отправлена. Администратор может подключиться к этому компьютеру.";
                box.Enabled = attach.Enabled = false; send.Visible = false;
            }
            catch (Exception ex) { status.Text = ex.Message; send.Enabled = true; }
        };
    }
}
