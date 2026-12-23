using System.Diagnostics;
using System.Security.Principal;
using System.ServiceProcess;
using Microsoft.Win32;

namespace Shturval.Agent;

/// <summary>Установка, удаление и смена пароля агента из командной строки.</summary>
static class Installer
{
    static string InstallDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Shturval Agent");
    static string InstalledExe => Path.Combine(InstallDir, "ShturvalAgent.exe");
    const string FirewallRule = "Shturval Agent";

    public static int Install(string[] args)
    {
        if (!IsAdmin()) { Console.WriteLine("Запустите от имени администратора."); return 1; }

        var cfg = AgentConfig.Load();
        string? password = null;
        try
        {
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i].ToLowerInvariant())
                {
                    case "--password": password = args[++i]; break;
                    case "--allow": cfg.Allow = args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(); break;
                    case "--port": cfg.Port = int.Parse(args[++i]); break;
                    case "--no-banner": cfg.Banner = false; break;
                    case "--banner": cfg.Banner = true; break;
                    case "--no-help": cfg.HelpIcon = false; break;
                    case "--help-icon": cfg.HelpIcon = true; break;
                    default: Console.WriteLine($"Неизвестный параметр: {args[i]}"); return 1;
                }
            }
        }
        catch (IndexOutOfRangeException) { Console.WriteLine("После параметра не указано значение."); return 1; }

        if (password != null)
        {
            if (password.Length < 8) { Console.WriteLine("Пароль должен быть не короче 8 символов."); return 1; }
            cfg.SetPassword(password);
        }
        if (!cfg.HasPassword) { Console.WriteLine("Укажите пароль: --password <пароль>"); return 1; }
        if (cfg.Allow.Count == 0) Console.WriteLine("ВНИМАНИЕ: --allow не задан, подключаться можно с любого адреса сети.");

        StopService();
        KillOtherInstances(includeService: true);
        bool done = false;
        try
        {
        Directory.CreateDirectory(InstallDir);
        var self = Path.GetFullPath(Environment.ProcessPath!);
        if (!string.Equals(self, Path.GetFullPath(InstalledExe), StringComparison.OrdinalIgnoreCase))
            CopyWithRetry(self, InstalledExe);

        cfg.Save();
        // папка с настройками — только SYSTEM и администраторы
        Run("icacls", AgentConfig.Dir, "/inheritance:r", "/grant:r", "*S-1-5-18:(OI)(CI)F", "*S-1-5-32-544:(OI)(CI)F");

        var bin = $"\"{InstalledExe}\" service";
        if (ServiceExists())
            Run("sc.exe", "config", AgentService.Name, "binPath=", bin, "start=", "auto");
        else
            Run("sc.exe", "create", AgentService.Name, "binPath=", bin, "start=", "auto", "DisplayName=", "Shturval Agent");
        Run("sc.exe", "description", AgentService.Name, "Штурвал: удалённое управление по локальной сети");
        Run("sc.exe", "failure", AgentService.Name, "reset=", "86400", "actions=", "restart/5000/restart/5000/restart/5000");

        Run("netsh", "advfirewall", "firewall", "delete", "rule", $"name={FirewallRule}");
        Run("netsh", "advfirewall", "firewall", "add", "rule", $"name={FirewallRule}", "dir=in", "action=allow",
            "protocol=TCP", $"localport={cfg.Port},{cfg.Port + 1}", $"program={InstalledExe}", "profile=any",
            $"remoteip={(cfg.Allow.Count > 0 ? string.Join(",", cfg.Allow) : "any")}");

        // разрешить службе нажимать Ctrl+Alt+Del
        using (var key = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System"))
        {
            int cur = key.GetValue("SoftwareSASGeneration") as int? ?? 0;
            if ((cur & 1) == 0) key.SetValue("SoftwareSASGeneration", cur | 1, RegistryValueKind.DWord);
        }

        HelpShortcut(cfg.HelpIcon);

        using (var sc = new ServiceController(AgentService.Name)) sc.Start();
        done = true;
        }
        finally
        {
            // что бы ни случилось при обновлении — служба должна снова работать, иначе к ПК не подключиться
            if (!done) StartServiceQuietly();
        }

        Console.WriteLine($"Агент установлен и запущен. Порт {cfg.Port}, " +
                          $"доступ: {(cfg.Allow.Count > 0 ? string.Join(", ", cfg.Allow) : "любой адрес")}, " +
                          $"плашка: {(cfg.Banner ? "да" : "нет")}.");
        return 0;
    }

    static string HelpLink => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), "Нужна помощь.lnk");

    /// <summary>Ярлык «Нужна помощь» для всех пользователей. Не получилось — не повод отменять установку.</summary>
    static void HelpShortcut(bool on)
    {
        try
        {
            if (!on) { File.Delete(HelpLink); return; }
            // WshShell пишет имя файла в кодировке системы — создаём латиницей и переименовываем
            var tmp = Path.Combine(AgentConfig.Dir, "help.lnk");
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
            dynamic link = shell.CreateShortcut(tmp);
            link.TargetPath = InstalledExe;
            link.Arguments = "callhelp";
            link.IconLocation = Path.Combine(Environment.SystemDirectory, "imageres.dll") + ",94";
            link.Save();
            File.Copy(tmp, HelpLink, true); // копия получает права рабочего стола, а не закрытой папки
            File.Delete(tmp);
        }
        catch (Exception ex) { Log.Write("ярлык «Нужна помощь»: " + ex.Message); }
    }

    /// <summary>
    /// Обновление, присланное ИнфраПультом: этот процесс — уже новая версия, запущенная службой.
    /// Настройки и пароль сохраняются. Если новая служба не поднялась — возвращаем прежний файл.
    /// </summary>
    public static int SelfUpdate()
    {
        if (!IsAdmin()) return 1;
        var backup = InstalledExe + ".old";
        try
        {
            Thread.Sleep(1500); // дать службе ответить серверу, что обновление принято
            Log.Write($"обновление до {AgentInfo.Version}");
            File.Copy(InstalledExe, backup, overwrite: true);
            int code = Install([]);
            if (code == 0 && WaitRunning()) { Log.Write("обновление завершено"); return 0; }
            Log.Write($"новая версия не запустилась (код {code}) — возвращаю прежнюю");
        }
        catch (Exception ex) { Log.Write("обновление: " + ex.Message + " — возвращаю прежнюю версию"); }

        try
        {
            StopService();
            KillOtherInstances(includeService: true);
            if (File.Exists(backup)) CopyWithRetry(backup, InstalledExe);
        }
        catch (Exception ex) { Log.Write("возврат прежней версии: " + ex.Message); }
        StartServiceQuietly();
        return 1;
    }

    /// <summary>Служба запустилась и не упала в первые секунды.</summary>
    static bool WaitRunning()
    {
        try
        {
            using var sc = new ServiceController(AgentService.Name);
            sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
            Thread.Sleep(5000);
            sc.Refresh();
            return sc.Status == ServiceControllerStatus.Running;
        }
        catch { return false; }
    }

    public static int Uninstall(string[] args)
    {
        if (!IsAdmin()) { Console.WriteLine("Запустите от имени администратора."); return 1; }
        StopService();
        KillOtherInstances();
        Run("sc.exe", "delete", AgentService.Name);
        Run("netsh", "advfirewall", "firewall", "delete", "rule", $"name={FirewallRule}");
        try { File.Delete(HelpLink); } catch { }
        if (args.Contains("--purge"))
            try { Directory.Delete(AgentConfig.Dir, true); } catch { }
        Console.WriteLine($"Агент удалён. Папку {InstallDir} можно удалить вручную.");
        return 0;
    }

    public static int SetPassword(string[] args)
    {
        if (!IsAdmin()) { Console.WriteLine("Запустите от имени администратора."); return 1; }
        if (args.Length < 1 || args[0].Length < 8) { Console.WriteLine("Использование: ShturvalAgent setpass <новый пароль, от 8 символов>"); return 1; }
        var cfg = AgentConfig.Load();
        cfg.SetPassword(args[0]);
        cfg.Save();
        KillOtherInstances(); // служба сама перезапустит помощника с новым паролем
        Console.WriteLine("Пароль изменён.");
        return 0;
    }

    /// <summary>Завершить все остальные процессы ShturvalAgent (помощников).</summary>
    public static void KillOtherInstances(bool includeService = false)
    {
        foreach (var p in Process.GetProcessesByName("ShturvalAgent"))
        {
            using (p)
            {
                if (p.Id == Environment.ProcessId) continue;
                if (IsServiceProcess(p))
                {
                    if (!includeService) continue;
                    // служба уже остановлена, но процесс может ещё завершаться и держать файл exe
                    try { if (!p.WaitForExit(10000)) { p.Kill(); p.WaitForExit(3000); } } catch { }
                    continue;
                }
                try { p.Kill(); p.WaitForExit(3000); } catch { }
            }
        }
    }

    /// <summary>Копирование с повторами: файл может быть ещё занят завершающимся процессом или антивирусом.</summary>
    static void CopyWithRetry(string from, string to)
    {
        for (int i = 1; ; i++)
        {
            try { File.Copy(from, to, overwrite: true); return; }
            catch (IOException) when (i < 15) { Thread.Sleep(1000); }
            catch (UnauthorizedAccessException) when (i < 15) { Thread.Sleep(1000); }
        }
    }

    static void StartServiceQuietly()
    {
        try
        {
            using var sc = new ServiceController(AgentService.Name);
            if (sc.Status == ServiceControllerStatus.Stopped) sc.Start();
            Console.WriteLine("Обновление не завершено, служба запущена с прежней версией.");
        }
        catch { }
    }

    static bool IsServiceProcess(Process p) => p.SessionId == 0;

    static void StopService()
    {
        try
        {
            using var sc = new ServiceController(AgentService.Name);
            if (sc.Status != ServiceControllerStatus.Stopped)
            {
                sc.Stop();
                sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(15));
            }
        }
        catch (InvalidOperationException) { /* службы нет */ }
        catch (System.ServiceProcess.TimeoutException) { }
    }

    public static bool ServiceExists() => ServiceController.GetServices().Any(s => s.ServiceName == AgentService.Name);

    public static bool IsAdmin() => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    static void Run(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0 && !(file == "netsh" && args.Contains("delete")))
            Console.WriteLine($"  {file} {string.Join(' ', args)} → код {p.ExitCode}");
    }
}
