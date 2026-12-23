using System.Diagnostics.Eventing.Reader;

namespace Shturval.Agent;

/// <summary>
/// Сколько страниц напечатано — из журнала службы печати Windows (событие 307).
/// Имена сотрудников и документов не передаются: только день, компьютер, принтер и число страниц.
/// </summary>
static class Prints
{
    const string LogName = "Microsoft-Windows-PrintService/Operational";
    const int Batch = 5000;

    public static object Read(long since)
    {
        // журнал печати в Windows по умолчанию выключен
        using (var cfg = new EventLogConfiguration(LogName))
            if (!cfg.IsEnabled)
            {
                cfg.MaximumSizeInBytes = Math.Max(cfg.MaximumSizeInBytes, 8 * 1024 * 1024);
                cfg.IsEnabled = true;
                cfg.SaveChanges();
                Log.Write("включён журнал печати");
            }

        // журнал очистили или Windows переустановили — нумерация началась заново
        long newest = 0;
        using (var r = new EventLogReader(new EventLogQuery(LogName, PathType.LogName) { ReverseDirection = true }))
        using (var e = r.ReadEvent()) newest = e?.RecordId ?? 0;
        if (newest < since) since = 0;

        var sum = new Dictionary<(string Date, string Client, string Printer, string Port), int>();
        long last = since; int n = 0;
        using (var r = new EventLogReader(new EventLogQuery(LogName, PathType.LogName, $"*[System[(EventID=307) and (EventRecordID>{since})]]")))
            while (n < Batch)
            {
                using var e = r.ReadEvent();
                if (e == null) break;
                n++;
                last = Math.Max(last, e.RecordId ?? 0);
                var p = e.Properties;
                if (p.Count < 8) continue;
                string S(int i) => p[i].Value?.ToString()?.Trim() ?? "";
                var printer = S(4);
                // общий принтер сервера печати: задание посчитает сам сервер, иначе вышло бы дважды
                if (printer.StartsWith(@"\\") || !int.TryParse(S(7), out var pages) || pages <= 0) continue;
                var key = ((e.TimeCreated ?? DateTime.Now).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), S(3).TrimStart('\\'), printer, S(5));
                sum[key] = sum.GetValueOrDefault(key) + pages;
            }
        return new { last, more = n >= Batch, rows = sum.Select(x => new { date = x.Key.Date, client = x.Key.Client, printer = x.Key.Printer, port = x.Key.Port, pages = x.Value }).ToArray() };
    }
}
