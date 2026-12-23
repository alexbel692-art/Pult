using System.Diagnostics;
using System.ServiceProcess;

namespace Shturval.Agent;

/// <summary>Готовые действия без подключения к экрану: службы, очередь печати, временные файлы.</summary>
static class Actions
{
    static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);

    public static object Services()
    {
        var all = ServiceController.GetServices();
        try
        {
            return all.OrderBy(s => s.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .Select(s => new { name = s.ServiceName, title = s.DisplayName, running = s.Status == ServiceControllerStatus.Running, auto = Auto(s) }).ToArray();
        }
        finally { foreach (var s in all) s.Dispose(); }
    }

    static bool Auto(ServiceController s) { try { return s.StartType == ServiceStartMode.Automatic; } catch { return false; } }

    public static object RestartService(string name)
    {
        if (string.Equals(name, AgentService.Name, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("агент не может перезапустить сам себя — перезагрузите компьютер");
        using var sc = new ServiceController(name);
        try { _ = sc.Status; } catch (InvalidOperationException) { throw new InvalidOperationException("нет такой службы: " + name); }
        var dependents = Stop(sc);
        Start(sc);
        foreach (var d in dependents)
            using (var x = new ServiceController(d))
                try { Start(x); } catch (Exception ex) { Log.Write($"служба {d} не запустилась: {ex.Message}"); }
        return new { text = $"Служба «{sc.DisplayName}» перезапущена" };
    }

    /// <summary>Остановить службу вместе с зависимыми; возвращает, какие из них работали.</summary>
    static List<string> Stop(ServiceController sc)
    {
        sc.Refresh();
        if (sc.Status == ServiceControllerStatus.Stopped) return new();
        var dep = sc.DependentServices.Where(d => d.Status != ServiceControllerStatus.Stopped).Select(d => d.ServiceName).ToList();
        if (sc.Status != ServiceControllerStatus.StopPending) sc.Stop(stopDependentServices: true);
        sc.WaitForStatus(ServiceControllerStatus.Stopped, Wait);
        return dep;
    }

    static void Start(ServiceController sc)
    {
        sc.Refresh();
        if (sc.Status == ServiceControllerStatus.Running) return;
        if (sc.Status != ServiceControllerStatus.StartPending) sc.Start();
        sc.WaitForStatus(ServiceControllerStatus.Running, Wait);
    }

    public static object ClearPrint()
    {
        using var sc = new ServiceController("Spooler");
        int n = 0;
        var dep = Stop(sc);
        try
        {
            var dir = Path.Combine(Environment.SystemDirectory, @"spool\PRINTERS");
            if (Directory.Exists(dir))
                foreach (var f in Directory.GetFiles(dir))
                {
                    if (f.EndsWith(".SPL", StringComparison.OrdinalIgnoreCase)) n++;
                    File.Delete(f);
                }
        }
        finally { Start(sc); foreach (var d in dep) using (var x = new ServiceController(d)) try { Start(x); } catch { } }
        return new { text = n > 0 ? $"Очередь печати очищена, заданий: {n}" : "Очередь была пуста, служба печати перезапущена" };
    }

    /// <summary>
    /// Временные файлы старше суток. Папку пользователя чистим от его имени: подставная ссылка
    /// в ней не даст удалить то, на что у него самого нет прав. В общей папке — только файлы верхнего уровня.
    /// </summary>
    public static object CleanTemp()
    {
        long freed = 0; int count = 0;
        var old = DateTime.UtcNow.AddDays(-1);
        void Remove(string f)
        {
            try
            {
                var fi = new FileInfo(f);
                if (fi.LastWriteTimeUtc > old || fi.CreationTimeUtc > old) return;
                long size = fi.Length;
                if (fi.IsReadOnly) fi.IsReadOnly = false;
                fi.Delete();
                freed += size; count++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* занят программой */ }
        }

        var win = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp");
        try { foreach (var f in Directory.GetFiles(win)) if ((File.GetAttributes(f) & FileAttributes.ReparsePoint) == 0) Remove(f); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        using var user = UserContext.Active();
        if (user != null)
        {
            var temp = Path.Combine(user.LocalAppData, "Temp");
            user.Run(() =>
            {
                var opt = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
                if (!Directory.Exists(temp)) return 0;
                foreach (var f in Directory.EnumerateFiles(temp, "*", opt).ToList()) Remove(f);
                foreach (var d in Directory.EnumerateDirectories(temp, "*", opt).OrderByDescending(d => d.Length).ToList())
                    try { if (Directory.GetLastWriteTimeUtc(d) < old) Directory.Delete(d); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                return 0;
            });
        }
        return new { text = $"Удалено временных файлов: {count}, освобождено {freed / 1048576.0:0.#} МБ", freedMB = Math.Round(freed / 1048576.0, 1) };
    }
}

/// <summary>Подготовка нового компьютера: имя, домен, принтеры, программы.</summary>
static class Prepare
{
    static readonly char[] BadName = "\\/:*?\"<>|,.~!@#$%^&'(){}_ ".ToCharArray();

    public static object Apply(string name, string domain, string ou, string user, string password, string[] printers)
    {
        name = name.Trim();
        var done = new List<string>();
        if (name.Length > 0 && (name.Length > 15 || name.IndexOfAny(BadName) >= 0 || name.All(char.IsDigit) || name.StartsWith('-') || name.EndsWith('-')))
            throw new InvalidOperationException("имя компьютера: до 15 символов, буквы, цифры и дефис");
        foreach (var p in printers)
            if (!System.Text.RegularExpressions.Regex.IsMatch(p, @"^\\\\[^\\""]+\\[^\\""]+$")) throw new InvalidOperationException($"принтер указывается как \\\\сервер\\принтер: {p}");

        bool reboot = false, renamed = false;
        using (var cs = Computer())
        {
            var current = cs["Name"]?.ToString() ?? "";
            bool inDomain = cs["PartOfDomain"] is true;
            if (name.Length > 0 && !name.Equals(current, StringComparison.OrdinalIgnoreCase))
            {
                // в домене переименование требует прав на учётную запись компьютера
                Call(cs, "Rename", "переименование", inDomain && user.Length > 0 ? [name, password, user] : [name, null, null]);
                done.Add($"имя {name}"); reboot = renamed = true;
            }
            if (domain.Length > 0)
            {
                if (inDomain && domain.Equals(cs["Domain"]?.ToString(), StringComparison.OrdinalIgnoreCase)) done.Add($"уже в домене {domain}");
                else
                {
                    if (user.Length == 0) throw new InvalidOperationException("для домена нужны логин и пароль");
                    // 1 — ввести в домен, 2 — создать учётную запись, 0x400 — сразу под новым именем
                    int flags = 1 | 2 | (renamed ? 0x400 : 0);
                    var account = user.Contains('\\') || user.Contains('@') ? user : $"{domain}\\{user}";
                    Call(cs, "JoinDomainOrWorkgroup", "ввод в домен", [domain, password, account, ou.Length > 0 ? ou : null, flags]);
                    done.Add($"домен {domain}"); reboot = true;
                }
            }
        }

        foreach (var p in printers)
        {
            // /ga — принтер для всех, кто войдёт на этот ПК; появляется после следующего входа
            var (code, text) = Tool.Run("rundll32.exe", "printui.dll,PrintUIEntry", "/ga", $"/n{p}", "/q");
            if (code != 0) throw new InvalidOperationException($"принтер {p}: код {code} {text}".Trim());
            done.Add($"принтер {p}");
        }
        Log.Write("подготовка: " + string.Join(", ", done));
        return new { done, reboot };
    }

    static System.Management.ManagementObject Computer()
    {
        using var s = new System.Management.ManagementObjectSearcher(new System.Management.ManagementScope(@"root\cimv2"), new System.Management.ObjectQuery("SELECT * FROM Win32_ComputerSystem"));
        s.Scope.Options.EnablePrivileges = true;
        s.Scope.Options.Authentication = System.Management.AuthenticationLevel.PacketPrivacy; // иначе Windows не принимает пароль домена
        using var list = s.Get();
        return list.Cast<System.Management.ManagementObject>().First();
    }

    static void Call(System.Management.ManagementObject o, string method, string what, object?[] args)
    {
        uint code = Convert.ToUInt32(o.InvokeMethod(method, args));
        if (code == 0) return;
        var why = code switch
        {
            5 => "отказано в доступе",
            87 => "неверный параметр",
            1323 or 1326 => "домен не принял логин или пароль",
            1355 => "домен не найден: проверьте имя и DNS на этом компьютере",
            2224 => "учётная запись с таким именем уже есть в домене",
            2691 => "компьютер уже в домене",
            2 => "не найдено подразделение (OU)",
            _ => new System.ComponentModel.Win32Exception((int)code).Message,
        };
        throw new InvalidOperationException($"{what}: {why} (код {code})");
    }

    /// <summary>Поставить присланную программу без вопросов. Файл уже лежит в закрытой папке службы.</summary>
    public static object RunProgram(string path, string args)
    {
        bool msi = path.EndsWith(".msi", StringComparison.OrdinalIgnoreCase);
        var psi = msi
            ? new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe"), $"/i \"{path}\" /qn /norestart {args}")
            : new ProcessStartInfo(path, args);
        psi.UseShellExecute = false; psi.CreateNoWindow = true; psi.WorkingDirectory = Path.GetDirectoryName(path)!;
        try
        {
            using var p = Process.Start(psi)!;
            if (!p.WaitForExit(20 * 60000))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                throw new InvalidOperationException("установка не закончилась за 20 минут: скорее всего, программа ждёт ответа — проверьте ключи тихой установки");
            }
            Log.Write($"установка {Path.GetFileName(path)}: код {p.ExitCode}");
            // 3010 и 1641 — установлено, нужна перезагрузка
            if (p.ExitCode is not (0 or 3010 or 1641)) throw new InvalidOperationException($"установщик вернул код {p.ExitCode}");
            return new { code = p.ExitCode, reboot = p.ExitCode != 0 };
        }
        finally { try { Directory.Delete(Path.GetDirectoryName(path)!, true); } catch { } }
    }
}
