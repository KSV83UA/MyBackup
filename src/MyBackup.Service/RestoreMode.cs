using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging.Abstractions;
using MyBackup.Core.Config;
using MyBackup.Core.Jobs;
using MyBackup.Core.Notifications;
using MyBackup.Core.Restic;
using MyBackup.Web;
using Serilog.Extensions.Logging;

namespace MyBackup.Service;

/// <summary>
/// MyBackup.exe restore — восстановление на любом компьютере, когда сервер недоступен: без установки и без службы.
/// Подключиться к хранилищу (облако — вход через браузер), ввести пароль — и в браузере открываются «Снимки»:
/// скачать или восстановить в папку этого компьютера. Вход в облако, кеш и журнал — во временной папке, которая
/// стирается при выходе: постоянного доступа к копиям на компьютере оператора не остаётся.
/// </summary>
internal static class RestoreMode
{
    private const string WorkPrefix = "MyBackup-restore-";

    private sealed record Connection(string Repository, string Label);

    /// <summary>MyBackup.exe запущен двойным щелчком на компьютере без настроек — скорее всего, это не сервер.</summary>
    public static bool ShouldOffer(string configPath) =>
        !File.Exists(configPath) && !Console.IsInputRedirected && !WindowsServiceHelpers.IsWindowsService();

    public static async Task<int> OfferAsync(string configPath)
    {
        Console.WriteLine("Настроек MyBackup на этом компьютере нет — похоже, это не сервер.");
        if (!Cli.Confirm("Восстановить данные из резервной копии?")) return await ServiceHost.RunAsync(configPath);
        var code = await RunAsync([]);
        Console.WriteLine();
        Console.Write("Нажмите Enter, чтобы закрыть окно.");
        Console.ReadLine();
        return code;
    }

    public static async Task<int> RunAsync(List<string> rest)
    {
        var openBrowser = !rest.Remove("--no-browser");
        var clientId = TakeOption(rest, "--client-id");

        Console.WriteLine("MyBackup — восстановление из резервной копии на этом компьютере");
        Console.WriteLine();
        CleanupStale();

        var work = Path.Combine(Path.GetTempPath(), WorkPrefix + RandomNumberGenerator.GetHexString(8, lowercase: true));
        Directory.CreateDirectory(work);
        // Пока файл открыт, папка занята: другой запуск не удалит её как брошенную.
        var lockFile = new FileStream(Path.Combine(work, "lock"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        // Окно закрыли крестиком: успеть стереть вход в облако (Windows даёт на это несколько секунд).
        using var onClose = PosixSignalRegistration.Create(PosixSignal.SIGHUP, _ => WipeSecrets(work));
        try
        {
            var config = new AppConfig { DataDirectory = work, ServerName = "", Telegram = { Enabled = false } };
            var connection = await ConnectAsync(config, clientId);
            if (connection is null) return 1;
            config.Restic.Repository = connection.Repository;
            if (!await AskPasswordAsync(config)) return 1;
            return await ServeAsync(config, connection.Label, openBrowser);
        }
        finally
        {
            await lockFile.DisposeAsync();
            WipeSecrets(work);
            DeleteQuietly(work);
            Console.WriteLine("Вход в хранилище и временные файлы стёрты с этого компьютера.");
        }
    }

    // ---------- хранилище ----------

    private static async Task<Connection?> ConnectAsync(AppConfig config, string? clientId)
    {
        while (true)
        {
            Console.WriteLine("Где хранятся копии?");
            Console.WriteLine("  1) OneDrive");
            Console.WriteLine("  2) Google Диск");
            Console.WriteLine(@"  3) Другое: адрес хранилища restic (rest:https://…, s3:…) или папка (D:\Backup, \\nas\backup)");
            var choice = Ask("Ответ [1]: ");
            if (choice is null) return null;
            switch (choice.Length == 0 ? "1" : choice)
            {
                case "1":
                    return await ConnectCloudAsync(config, Rclone.FindCloud("onedrive")!, null);
                case "2":
                    return await ConnectCloudAsync(config, Rclone.FindCloud("gdrive")!, clientId);
                case "3":
                    return ConnectAddress(config);
                default:
                    Console.WriteLine("Введите 1, 2 или 3.");
                    Console.WriteLine();
                    break;
            }
        }
    }

    private static async Task<Connection?> ConnectCloudAsync(AppConfig config, CloudKind cloud, string? clientId)
    {
        var rclone = ResticSettings.ResolveExecutable(config.Restic.RcloneExecutable);
        if (!File.Exists(rclone))
        {
            Console.WriteLine($"Не найден rclone: {rclone} — запускайте MyBackup из распакованного архива целиком.");
            return null;
        }

        var extra = new List<string>();
        if (cloud.Key == "gdrive")
        {
            if (clientId is null)
            {
                Console.WriteLine();
                Console.WriteLine("Если на сервере Google Диск подключали своим ключом (MyBackup.exe cloud gdrive --client-id),");
                Console.WriteLine("введите ID клиента — без него копий не будет видно. Иначе просто нажмите Enter.");
                clientId = Ask("ID клиента: ");
                while (!string.IsNullOrWhiteSpace(clientId) && !Rclone.LooksLikeGoogleClientId(clientId))
                {
                    Console.WriteLine("Это не ID клиента: он заканчивается на .apps.googleusercontent.com (секрет спросим отдельно).");
                    clientId = Ask("ID клиента: ");
                }
            }

            if (!string.IsNullOrWhiteSpace(clientId))
            {
                Console.Write("Секрет клиента (client secret): ");
                var secret = Cli.ReadHidden();
                if (secret.Length == 0) return null;
                extra.AddRange([$"client_id={clientId.Trim()}", $"client_secret={secret}"]);
            }
        }

        Console.WriteLine();
        Console.WriteLine($"{cloud.Title}: сейчас откроется браузер — войдите в тот же аккаунт, к которому подключён сервер.");
        var result = await RcloneConfigurator.RunAsync(rclone, config.RcloneConfigFile, cloud.DefaultName,
            Rclone.ConnectArguments(cloud, cloud.DefaultName, exists: false, extra: extra), Cli.AskRcloneQuestion,
            Console.Error.WriteLine, CancellationToken.None);
        if (!result.Success)
        {
            Console.WriteLine($"Не удалось подключиться: {result.Error}");
            return null;
        }

        Console.WriteLine();
        Console.WriteLine("Ищу копии в папке MyBackup…");
        IReadOnlyList<CloudRepository> found;
        try
        {
            found = await Rclone.FindRepositoriesAsync(rclone, config.RcloneConfigFile, cloud.DefaultName, CancellationToken.None);
        }
        catch (InvalidOperationException e)
        {
            Console.WriteLine($"Не удалось прочитать облако: {e.Message}");
            return null;
        }

        var picked = Pick(found);
        if (picked is null) return null;
        return new Connection($"{Rclone.Prefix}{cloud.DefaultName}:{picked.Folder}", $"{cloud.Title} · {picked.Folder}");
    }

    private static CloudRepository? Pick(IReadOnlyList<CloudRepository> found)
    {
        if (found.Count == 0)
        {
            Console.WriteLine("В папке MyBackup копий не найдено. Возможно, вы вошли не в тот аккаунт или хранилище в другой папке.");
            var folder = Ask("Папка хранилища в облаке (например, Backup/Сервер) или Enter для выхода: ");
            return string.IsNullOrWhiteSpace(folder) ? null : new CloudRepository(folder.Trim().Trim('/'), folder.Trim());
        }

        if (found.Count == 1)
        {
            Console.WriteLine($"Найдены копии: {Describe(found[0])}");
            return found[0];
        }

        Console.WriteLine("Найдены копии нескольких серверов:");
        for (var i = 0; i < found.Count; i++) Console.WriteLine($"  {i + 1}) {Describe(found[i])}");
        while (true)
        {
            var answer = Ask("Какой сервер восстанавливать? ");
            if (answer is null) return null;
            if (int.TryParse(answer, out var n) && n >= 1 && n <= found.Count) return found[n - 1];
            Console.WriteLine($"Введите число от 1 до {found.Count}.");
        }
    }

    private static string Describe(CloudRepository r) =>
        r.Folder.Contains('/') ? $"{r.Label} ({r.Folder})" : $"{r.Folder} (копии первого сервера, без отдельной папки)";

    private static Connection? ConnectAddress(AppConfig config)
    {
        var address = Ask("Адрес хранилища: ")?.Trim().Trim('"');
        if (string.IsNullOrEmpty(address)) return null;
        if (Rclone.IsRcloneRepository(address))
        {
            Console.WriteLine("Для Google Диска и OneDrive выберите пункт 1 или 2: вход в облако выполняется там.");
            return null;
        }

        if (address.StartsWith("s3:", StringComparison.OrdinalIgnoreCase))
        {
            var key = Ask("Ключ доступа S3 (AWS_ACCESS_KEY_ID): ");
            Console.Write("Секретный ключ S3 (AWS_SECRET_ACCESS_KEY): ");
            var secret = Cli.ReadHidden();
            if (string.IsNullOrWhiteSpace(key) || secret.Length == 0) return null;
            config.Restic.Environment["AWS_ACCESS_KEY_ID"] = key.Trim();
            config.Restic.Environment["AWS_SECRET_ACCESS_KEY"] = secret;
        }

        return new Connection(address, Web.WebUi.IsLoopbackUrl(address) ? address : MaskUserInfo(address));
    }

    /// <summary>В заголовке страницы — адрес без пароля (rest:https://user:пароль@host → rest:https://host).</summary>
    private static string MaskUserInfo(string address)
    {
        var at = address.IndexOf('@');
        var scheme = address.IndexOf("://", StringComparison.Ordinal);
        return at > 0 && scheme > 0 && at > scheme ? address[..(scheme + 3)] + address[(at + 1)..] : address;
    }

    private static async Task<bool> AskPasswordAsync(AppConfig config)
    {
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            Console.WriteLine();
            Console.Write("Пароль хранилища: ");
            var password = Cli.ReadHidden();
            if (password.Length == 0) continue;
            config.Restic.Password = password;

            Console.WriteLine("Проверяю…");
            var restic = new ResticRunner(ResticSettings.FromConfig(config) with { Host = "" }, NullLogger.Instance);
            ResticCommandResult check;
            try
            {
                check = await restic.RunAsync(["cat", "config"], CancellationToken.None, quiet: true);
            }
            catch (FileNotFoundException e)
            {
                Console.WriteLine($"{e.Message} — запускайте MyBackup из распакованного архива целиком.");
                return false;
            }

            switch (check.ExitCode)
            {
                case 0:
                    await PrintSummaryAsync(restic);
                    return true;
                case 12:
                    Console.WriteLine("Неверный пароль.");
                    continue;
                case 10:
                    Console.WriteLine("По этому адресу хранилища нет.");
                    return false;
                default:
                    Console.WriteLine($"Хранилище недоступно: {check.ErrorMessage}");
                    return false;
            }
        }

        Console.WriteLine("Пароль хранилища записан в памятке на случай аварии (веб-интерфейс сервера, «Настройки → На случай аварии»).");
        return false;
    }

    private static async Task PrintSummaryAsync(ResticRunner restic)
    {
        try
        {
            var snapshots = await restic.SnapshotsAsync(null, CancellationToken.None);
            if (snapshots.Count == 0)
            {
                Console.WriteLine("Пароль верный, но снимков в хранилище нет.");
                return;
            }

            var hosts = snapshots.Select(s => s.Hostname).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var last = snapshots.Max(s => s.Time);
            var servers = hosts.Count == 1 ? $"сервер {hosts[0]}" : $"серверов {hosts.Count} ({string.Join(", ", hosts)})";
            Console.WriteLine($"Пароль верный. Снимков: {snapshots.Count}, {servers}, последний — {last.ToLocalTime():dd.MM.yyyy HH:mm}.");
        }
        catch (InvalidOperationException e)
        {
            Console.WriteLine($"Пароль верный, но список снимков не получен: {e.Message}");
        }
    }

    // ---------- веб-интерфейс ----------

    private static async Task<int> ServeAsync(AppConfig config, string label, bool openBrowser)
    {
        var port = FreePort();
        config.Web.Urls = [$"http://127.0.0.1:{port}"];
        var store = new ConfigStore(Path.Combine(config.ResolvedDataDirectory, "config.json"), config);

        // Вход по одноразовой ссылке: случайный пароль живёт, пока открыто это окно.
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).Replace('+', '-').Replace('/', '_');
        var password = new WebPasswordStore(config.WebPasswordFile);
        password.Set(token);

        using var log = Logging.Create(config, console: true);
        using var loggerFactory = new SerilogLoggerFactory(log);
        using var stop = new CancellationTokenSource();
        var ctx = new WebUiContext
        {
            Store = store, Queue = new JobQueue(), Schedule = new ScheduleInfo(), History = new HistoryStore(config.HistoryFile),
            Telegram = new TelegramHub(store, loggerFactory.CreateLogger("Telegram")), Password = password,
            LoggerFactory = loggerFactory, RestoreMode = true, StorageLabel = label,
            Disconnect = () => _ = Task.Delay(500).ContinueWith(_ => stop.Cancel(), TaskScheduler.Default),
        };

        await using var app = WebUi.Build(ctx, builder => WebUi.ConfigureKestrel(builder, config.Web));
        await app.StartAsync();

        var url = $"http://127.0.0.1:{port}/#login={token}";
        Console.WriteLine();
        Console.WriteLine(openBrowser
            ? "Готово: «Снимки» открываются в браузере — скачайте нужное или восстановите в папку."
            : "Готово. Откройте в браузере на этом компьютере ссылку — там «Снимки»: скачать или восстановить в папку.");
        Console.WriteLine(openBrowser
            ? "Если браузер не открылся, откройте ссылку (действует, пока открыто это окно):"
            : "Ссылка действует, пока открыто это окно:");
        Console.WriteLine("  " + url);
        Console.WriteLine();
        Console.WriteLine("Не закрывайте это окно, пока идёт восстановление. Закончить — «Отключить» в браузере или Ctrl+C здесь.");
        Console.WriteLine();
        if (openBrowser)
        {
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                Console.WriteLine($"Браузер не открылся: {e.Message}");
            }
        }

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };

        try
        {
            await Task.Delay(Timeout.Infinite, stop.Token);
        }
        catch (OperationCanceledException)
        {
            // Отключить или Ctrl+C
        }

        if (ctx.CancelRestore())
        {
            Console.WriteLine("Восстановление прервано.");
            for (var i = 0; i < 50 && ctx.RestoreRunning; i++) await Task.Delay(200);
        }

        await app.StopAsync();
        return 0;
    }

    // ---------- временная папка ----------

    private static void WipeSecrets(string work)
    {
        foreach (var name in new[] { "rclone.conf", "web-password" })
        {
            try
            {
                File.Delete(Path.Combine(work, name));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // папку удалим целиком при следующем запуске
            }
        }
    }

    /// <summary>Папки прошлых запусков, оставшиеся после сбоя: удаляются, если их никто не держит.</summary>
    private static void CleanupStale()
    {
        foreach (var dir in Directory.EnumerateDirectories(Path.GetTempPath(), WorkPrefix + "*"))
        {
            try
            {
                var lockPath = Path.Combine(dir, "lock");
                if (File.Exists(lockPath))
                    using (new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    {
                        // не занята — запуск, которому она принадлежала, завершён
                    }

                DeleteQuietly(dir);
            }
            catch (IOException)
            {
                // идёт другой запуск восстановления
            }
        }
    }

    private static void DeleteQuietly(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // restic ещё держит файл кеша — удалится при следующем запуске
        }
    }

    // ---------- консоль ----------

    private static string? Ask(string prompt)
    {
        Console.Write(prompt);
        return Console.ReadLine()?.Trim();
    }

    private static string? TakeOption(List<string> rest, string name)
    {
        var i = rest.IndexOf(name);
        if (i < 0 || i + 1 >= rest.Count) return null;
        var value = rest[i + 1];
        rest.RemoveRange(i, 2);
        return value;
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
