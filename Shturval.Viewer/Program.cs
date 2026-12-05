namespace Shturval.Viewer;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        var arg = args.FirstOrDefault() ?? "";
        switch (arg.ToLowerInvariant())
        {
            case "register":
                UrlLaunch.Register();
                MessageBox.Show("Ссылки shturval:// зарегистрированы.\nТеперь щелчок по компьютеру на карте ИнфраПульта сразу открывает подключение.",
                    "Штурвал", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            case "unregister":
                UrlLaunch.Unregister();
                return;
        }

        if (UrlLaunch.IsUrl(arg))
        {
            UrlLaunch.Run(arg);
            return;
        }

        UrlLaunch.EnsureRegistered();
        Application.Run(new MainForm());
    }
}
