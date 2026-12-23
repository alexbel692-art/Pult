using System.ServiceProcess;

namespace Shturval.Agent;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        var cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "";

        // программа собрана как оконная — для команд из cmd подключаемся к консоли родителя
        if (cmd is "install" or "uninstall" or "setpass" or "debug" or "help" or "/?" or "-h" or "--help")
            Native.AttachConsole(-1);

        switch (cmd)
        {
            case "":          // двойной щелчок — окно установки
            case "setup":
                return SetupUi.Run();
            case "service":   // так запускает Windows
                ServiceBase.Run(new AgentService());
                return 0;
            case "helper":    // так запускает служба, в сессии пользователя
            case "debug":     // ручной запуск для отладки, без службы
                return RunHelper();
            case "callhelp": // ярлык «Нужна помощь» на рабочем столе
                return HelpDesk.RunUi(args[1..]);
            case "install":
                return Installer.Install(args[1..]);
            case "selfupdate": // запускает служба, когда ИнфраПульт прислал новую версию
                return Installer.SelfUpdate();
            case "uninstall":
                return Installer.Uninstall(args[1..]);
            case "setpass":
                return Installer.SetPassword(args[1..]);
            default:
                Console.WriteLine("""
                    Штурвал — агент удалённого управления

                      ShturvalAgent install --password <пароль> [--allow 192.168.1.10,10.0.0.0/24] [--port 5650] [--no-banner] [--no-help]
                      ShturvalAgent setpass <новый пароль>
                      ShturvalAgent uninstall [--purge]
                      ShturvalAgent debug        запуск без службы (для проверки)

                    Запускать от имени администратора.
                    """);
                return 0;
        }
    }

    static int RunHelper()
    {
        Native.SetProcessDpiAwarenessContext(Native.DPI_PER_MONITOR_AWARE_V2);
        var cfg = AgentConfig.Load();
        if (!cfg.HasPassword)
        {
            Log.Write("помощник: пароль не задан, выполните install");
            Console.WriteLine("Пароль не задан. Выполните: ShturvalAgent install --password ...");
            return 2;
        }
        try
        {
            new HelperServer(cfg).RunAsync().GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception ex)
        {
            Log.Write("помощник: " + ex);
            Console.WriteLine(ex.Message);
            return 1;
        }
    }
}
