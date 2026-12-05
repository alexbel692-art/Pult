using Microsoft.Win32;
using Shturval.Common;

namespace Shturval.Viewer;

/// <summary>
/// Ссылки вида shturval://192.168.1.52:5650/?name=ПК%20Петров — их открывает карта ИнфраПульта.
/// Windows запускает Shturval.exe с этой ссылкой, и консоль сразу подключается к компьютеру.
/// </summary>
static class UrlLaunch
{
    public const string Scheme = "shturval";

    /// <summary>Зарегистрировать обработчик ссылок shturval:// для текущего пользователя (права администратора не нужны).</summary>
    public static void Register()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) return;
        using var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{Scheme}");
        key.SetValue("", "URL:Штурвал");
        key.SetValue("URL Protocol", "");
        using (var icon = key.CreateSubKey("DefaultIcon")) icon.SetValue("", $"\"{exe}\",0");
        using var cmd = key.CreateSubKey(@"shell\open\command");
        cmd.SetValue("", $"\"{exe}\" \"%1\"");
    }

    public static void Unregister() =>
        Registry.CurrentUser.DeleteSubKeyTree($@"Software\Classes\{Scheme}", throwOnMissingSubKey: false);

    /// <summary>Тихо обновить регистрацию, если exe переехал или ссылки ещё не зарегистрированы.</summary>
    public static void EnsureRegistered()
    {
        try
        {
            using var cmd = Registry.CurrentUser.OpenSubKey($@"Software\Classes\{Scheme}\shell\open\command");
            if (cmd?.GetValue("") is string s && Environment.ProcessPath is { } exe && s.Contains(exe, StringComparison.OrdinalIgnoreCase)) return;
            Register();
        }
        catch { /* без регистрации консоль всё равно работает */ }
    }

    public static bool IsUrl(string arg) => arg.StartsWith(Scheme + ":", StringComparison.OrdinalIgnoreCase);

    /// <summary>Разобрать ссылку. Принимаем только адрес, порт и имя для заголовка — ничего лишнего.</summary>
    public static bool TryParse(string url, out string host, out int port, out string? name)
    {
        host = ""; port = Proto.DefaultPort; name = null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !uri.Scheme.Equals(Scheme, StringComparison.OrdinalIgnoreCase)) return false;
        if (uri.HostNameType is not (UriHostNameType.IPv4 or UriHostNameType.IPv6 or UriHostNameType.Dns)) return false;
        host = uri.Host.Trim('[', ']');
        if (!uri.IsDefaultPort && uri.Port is > 0 and < 65536) port = uri.Port;
        foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split('=', 2);
            if (kv.Length == 2 && kv[0] == "name")
            {
                var v = Uri.UnescapeDataString(kv[1].Replace('+', ' ')).Trim();
                if (v.Length is > 0 and <= 100) name = v;
            }
        }
        return host.Length > 0;
    }

    /// <summary>Запуск консоли по ссылке: только окно управления, без главного окна.</summary>
    public static void Run(string url)
    {
        if (!TryParse(url, out var host, out var port, out var name))
        {
            MessageBox.Show($"Не получилось разобрать ссылку:\n{url}", "Штурвал", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var context = new ApplicationContext();
        var start = new System.Windows.Forms.Timer { Interval = 1 };
        start.Tick += async (_, _) =>
        {
            start.Stop();
            start.Dispose();
            var form = await ConnectAsync(host, port, name);
            if (form == null) { context.ExitThread(); return; }
            form.FormClosed += (_, _) => context.ExitThread();
            form.Show();
            form.Activate();
        };
        start.Start();
        Application.Run(context);
    }

    static async Task<Form?> ConnectAsync(string host, int port, string? name)
    {
        // Ищем компьютер в списке консоли — там может быть сохранён пароль.
        var items = ComputerStore.Load();
        var pc = items.FirstOrDefault(c => c.Port == port && c.Host.Equals(host, StringComparison.OrdinalIgnoreCase));
        bool known = pc != null;
        pc ??= new Computer { Name = name ?? host, Host = host, Port = port, Office = "" };

        while (true)
        {
            var password = pc.GetPassword();
            bool remember = false;
            if (password == null)
            {
                using var dlg = new PasswordDialog($"{pc.Name} ({host})");
                dlg.StartPosition = FormStartPosition.CenterScreen;
                dlg.TopMost = true;
                if (dlg.ShowDialog() != DialogResult.OK) return null;
                password = dlg.Password;
                remember = dlg.Remember;
            }

            try
            {
                var client = await RemoteClient.ConnectAsync(host, port, password);
                if (remember)
                {
                    pc.SetPassword(password);
                    if (!known) { items.Add(pc); known = true; }
                    ComputerStore.Save(items);
                }
                return new RemoteForm(client, pc);
            }
            catch (AuthFailedException ex)
            {
                // сохранённый пароль устарел — забываем его и спрашиваем снова
                if (pc.SavedPassword != "") { pc.SetPassword(null); if (known) ComputerStore.Save(items); }
                MessageBox.Show($"{pc.Name}: {ex.Message}", "Штурвал", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Не удалось подключиться к {pc.Name} ({host}:{port}):\n{ex.Message}\n\n" +
                                "Проверьте, что на компьютере установлен и запущен ShturvalAgent.",
                    "Штурвал", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return null;
            }
        }
    }
}
