using System.Diagnostics;
using MyBackup.Core.Config;
using MyBackup.Core.Copies;
using MyBackup.Core.Jobs;
using MyBackup.Core.Notifications;
using MyBackup.Core.Restic;
using MyBackup.Core.Sources;
using MyBackup.Core.Util;
using MyBackup.Core.Watch;
using Serilog.Extensions.Logging;

namespace MyBackup.Service;

/// <summary>Команды администратора: MyBackup.exe &lt;команда&gt; [--config путь].</summary>
internal static class Cli
{
    private const string Usage = """
        MyBackup — резервное копирование сервера 1С через restic

        Использование: MyBackup.exe [команда] [--config путь\config.json]

          (без команды)        запуск службы (или в консоли — для отладки)
          check                проверить настройки, restic, хранилище и Telegram
          init                 создать хранилище restic, если его ещё нет
          run [задача]         выполнить задачу сейчас и показать отчёт
          snapshots [имя]      список снимков (имя — фильтр по источнику)
          profiles             какие профили и папки пользователей будут скопированы
          bases                найти базы 1С и SQL, которые не копирует ни одна задача
          protect <текст>      зашифровать пароль для config.json (значение dpapi:...)
          telegram-test        проверить бота; без allowedChatIds — показать chat_id написавших боту
          web-password         задать пароль веб-интерфейса (спросит дважды)
          restore [--no-browser] [--client-id ID]
                               восстановить данные из копии на ЭТОМ компьютере, когда сервер недоступен:
                               подключение к хранилищу, пароль — и «Снимки» в браузере (без установки)
          cloud gdrive|onedrive [имя] [--relogin] [--client-id ID]
                               подключить Google Диск или OneDrive для хранилища (вход через браузер)
          restic <аргументы>   выполнить restic с настройками хранилища (например, restore)
          rclone <аргументы>   выполнить rclone с подключёнными облаками (например, about gdrive:)

        Настройки по умолчанию: %ProgramData%\MyBackup\config.json
        """;

    public static async Task<int> RunAsync(string[] args)
    {
        string? configPath = null;
        string? command = null;
        var rest = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            // --config после restic/rclone тоже наш (у restic такого флага нет, rclone получает настройки через
            // переменную окружения); -c — только для своих команд: у restic и rclone это другие флаги.
            if ((args[i] == "--config" || args[i] == "-c" && command is not ("restic" or "rclone")) && i + 1 < args.Length)
            {
                configPath = args[++i];
                continue;
            }

            if (command is null) command = args[i].ToLowerInvariant();
            else rest.Add(args[i]);
        }

        configPath = Path.GetFullPath(configPath ?? ConfigLoader.DefaultPath);

        try
        {
            return command switch
            {
                null when RestoreMode.ShouldOffer(configPath) => await RestoreMode.OfferAsync(configPath),
                null or "service" => await ServiceHost.RunAsync(configPath),
                "restore" => await RestoreMode.RunAsync(rest),
                "help" or "-h" or "--help" or "/?" => Print(Usage, 0),
                "protect" => Protect(rest),
                "check" => await CheckAsync(configPath),
                "init" => await InitAsync(configPath),
                "run" => await RunJobAsync(configPath, rest),
                "snapshots" => await SnapshotsAsync(configPath, rest),
                "profiles" => Profiles(configPath),
                "bases" => await BasesAsync(configPath),
                "telegram-test" => await TelegramTestAsync(configPath),
                "web-password" => WebPassword(configPath, rest),
                "cloud" => await CloudAsync(configPath, rest),
                "restic" => await ResticPassthroughAsync(configPath, rest),
                "rclone" => await RclonePassthroughAsync(configPath, rest),
                _ => Print($"Неизвестная команда: {command}\n\n{Usage}", 2),
            };
        }
        catch (ConfigException e)
        {
            Console.Error.WriteLine(e.Message);
            return 2;
        }
    }

    private static int Print(string text, int code)
    {
        Console.WriteLine(text);
        return code;
    }

    /// <summary>
    /// Настройки для работы с хранилищем: останавливают только ошибки хранилища, повторов и скорости.
    /// Остальное (Telegram, веб-интерфейс, другие задачи) выводится как предупреждение.
    /// </summary>
    private static AppConfig LoadValid(string path)
    {
        var config = ConfigLoader.Load(path);
        var blocking = ConfigLoader.ValidateStorage(config);
        foreach (var e in ConfigLoader.Validate(config).Except(blocking)) Console.Error.WriteLine("  ⚠ " + e);
        if (blocking.Count == 0) return config;
        foreach (var e in blocking) Console.Error.WriteLine("  ✗ " + e);
        throw new ConfigException($"В настройках хранилища {blocking.Count} ошибок: {path}");
    }

    private static (ResticRunner Restic, Microsoft.Extensions.Logging.ILogger Logger, IDisposable Log) CreateRunner(AppConfig config)
    {
        var log = Logging.Create(config, console: true);
        var logger = new SerilogLoggerFactory(log, dispose: true).CreateLogger("MyBackup");
        return (new ResticRunner(ResticSettings.FromConfig(config), logger), logger, log);
    }

    private static CancellationTokenSource CancelOnCtrlC()
    {
        var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            Console.Error.WriteLine("Остановка…");
            cts.Cancel();
        };
        return cts;
    }

    private static AppConfig LoadOrDefault(string path) => File.Exists(path) ? ConfigLoader.Load(path) : new AppConfig();

    /// <summary>
    /// Подключение облачного диска: пошаговая настройка rclone (вход через браузер, выбор хранилища OneDrive),
    /// токен сохраняется в папке данных службы. Для подключённого OneDrive — заново выбрать хранилище без входа.
    /// </summary>
    private static async Task<int> CloudAsync(string path, List<string> rest)
    {
        var relogin = rest.Remove("--relogin");
        string? clientId = null;
        var idIndex = rest.IndexOf("--client-id");
        if (idIndex >= 0)
        {
            if (idIndex + 1 >= rest.Count) return Print("После --client-id укажите идентификатор клиента Google.", 2);
            clientId = rest[idIndex + 1];
            rest.RemoveRange(idIndex, 2);
        }

        var config = LoadOrDefault(path);
        var cloud = rest.Count > 0 ? Rclone.FindCloud(rest[0]) : null;
        if (cloud is null)
            return Print("""
                Укажите облако:
                  MyBackup.exe cloud gdrive  [имя] [--client-id ID]   Google Диск
                  MyBackup.exe cloud onedrive [имя] [--relogin]       OneDrive (повторно — заново выбрать хранилище)
                """, 2);

        var name = rest.Count > 1 ? rest[1] : cloud.DefaultName;
        if (!Rclone.IsValidRemoteName(name)) return Print("Имя облака: латинские буквы, цифры и знаки _ - .", 2);
        if (Console.IsInputRedirected) return Print("Команду нужно запускать в окне PowerShell: rclone может задать вопросы.", 2);

        var rclone = ResticSettings.ResolveExecutable(config.Restic.RcloneExecutable);
        if (!File.Exists(rclone)) return Print($"Не найден rclone: {rclone} — положите rclone.exe рядом с MyBackup.exe", 1);
        Directory.CreateDirectory(config.ResolvedDataDirectory);

        var exists = Rclone.ListRemotes(config.RcloneConfigFile).Any(r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        // Без токена облако не подключено: rclone записывает [имя] в rclone.conf с первого шага, даже если настройку прервали.
        var connected = exists && !string.IsNullOrEmpty(Rclone.RemoteOption(config.RcloneConfigFile, name, "token"));
        if (clientId is not null && cloud.Key != "gdrive") return Print("--client-id нужен только для Google Диска.", 2);
        if (cloud.Key == "gdrive" && clientId is null && !connected)
        {
            // Общий ключ rclone выводится из эксплуатации, а файлы на Диске (drive.file) привязаны к ключу:
            // сменить его потом без нового хранилища нельзя. Поэтому свой ключ спрашиваем сразу.
            Console.WriteLine("Google Диск лучше подключать своим ключом доступа (ID и секрет клиента Google):");
            Console.WriteLine("общий ключ rclone выводится из эксплуатации, а сменить ключ потом без нового хранилища нельзя.");
            Console.WriteLine($"Как создать свой ключ (10–15 минут, бесплатно): {Rclone.OwnGoogleKeyHelp}");
            Console.WriteLine();
            Console.Write("ID клиента Google (Enter — общий ключ rclone): ");
            clientId = Console.ReadLine()?.Trim();
            if (clientId is null) return 2;
            if (clientId.Length == 0) clientId = null;
        }

        var extra = new List<string>();
        if (clientId is not null)
        {
            if (!Rclone.LooksLikeGoogleClientId(clientId))
                return Print("Это не ID клиента Google: он заканчивается на .apps.googleusercontent.com (секрет вводится отдельно).", 2);
            var current = connected ? Rclone.RemoteOption(config.RcloneConfigFile, name, "client_id") : null;
            if (connected && !string.Equals(current, clientId, StringComparison.Ordinal))
            {
                Console.WriteLine($"Google Диск «{name}» подключён {(string.IsNullOrEmpty(current) ? "общим ключом rclone" : "другим ключом")}.");
                Console.WriteLine("С новым ключом rclone не увидит файлы, созданные со старым: хранилище нужно будет создать заново");
                Console.WriteLine("(или подключить новый ключ под другим именем: MyBackup.exe cloud gdrive gdrive2 --client-id …).");
                if (!Confirm("Сменить ключ?")) return 1;
            }

            var secret = ReadGoogleClientSecret();
            if (secret is null) return Print("Секрет не введён.", 2);
            extra.AddRange([$"client_id={clientId}", $"client_secret={secret}"]);
        }

        var reselect = connected && cloud.Key == "onedrive" && !relogin;
        Console.WriteLine(reselect
            ? $"{cloud.Title} «{name}» уже подключён — выбираем хранилище заново (без входа)."
            : $"{cloud.Title}: сейчас откроется браузер — войдите в аккаунт и разрешите доступ приложению rclone.");
        Console.WriteLine(cloud.Key == "gdrive"
            ? "rclone получит доступ только к файлам, которые создаст сам, — остальное содержимое Диска ему не видно."
            : "rclone получит доступ к файлам этого аккаунта OneDrive — для копий лучше завести отдельный аккаунт.");
        Console.WriteLine();

        var result = await RcloneConfigurator.RunAsync(rclone, config.RcloneConfigFile, name,
            Rclone.ConnectArguments(cloud, name, exists, relogin || !connected, extra), AskRcloneQuestion, Console.Error.WriteLine,
            CancellationToken.None);

        Console.WriteLine();
        if (!result.Success)
        {
            Console.WriteLine($"Не получилось: {Fmt.Truncate(result.Error, 600)}");
            if (reselect) Console.WriteLine($"Если вход устарел, войдите заново: MyBackup.exe cloud onedrive {name} --relogin");
            return 1;
        }

        Console.WriteLine($"Готово: {cloud.Title} подключён как «{name}».");
        if (result.DriveUrl is not null) Console.WriteLine($"Копии будут храниться здесь: {result.DriveUrl}/{Rclone.DefaultFolder(config.ServerName)}");
        Console.WriteLine($"Адрес хранилища для настроек: {Rclone.DefaultRepository(name, config.ServerName)}");
        Console.WriteLine($"(«{config.ServerName}» — название сервера; поменять его можно в веб-интерфейсе, «Настройки → Хранилище».)");
        Console.WriteLine("В веб-интерфейсе: «Настройки → Хранилище» → «Использовать» → «Сохранить» → «Проверить хранилище».");
        if (reselect)
            Console.WriteLine("Если хранилище поменялось, на новом месте его нужно создать заново («Создать хранилище»).");
        return 0;
    }

    /// <summary>Вопрос rclone, на который нельзя ответить автоматически, — пользователю в консоли.</summary>
    internal static string? AskRcloneQuestion(RcloneQuestionOption option)
    {
        Console.WriteLine();
        switch (option.Name)
        {
            case "config_shared_client_id":
                Console.WriteLine("Подключение общим ключом rclone. Он выводится из эксплуатации и может перестать работать,");
                Console.WriteLine("а сменить ключ потом без нового хранилища нельзя: файлы, созданные с одним ключом, с другим не видны.");
                Console.WriteLine($"Свой ключ: {Rclone.OwnGoogleKeyHelp}");
                return Confirm("Подключить общим ключом?") ? "true" : null;

            case "config_drive_ok":
                Console.WriteLine(option.Help.Trim());
                Console.WriteLine("Это не «Мои файлы» OneDrive. Если выберете «нет», можно будет выбрать другое хранилище.");
                return Confirm("Использовать это хранилище?") ? "true" : "false";

            case "config_driveid":
                Console.WriteLine("Выберите хранилище OneDrive (обычно «OneDrive», а не служебные библиотеки):");
                break;

            default:
                Console.WriteLine(option.Help.Trim());
                break;
        }

        for (var i = 0; i < option.Examples.Count; i++)
            Console.WriteLine($"  {i + 1}) {option.Examples[i].Help.Split('\n')[0]}");
        Console.Write(option.DefaultStr.Length > 0 ? $"Ответ [{option.DefaultStr}]: " : "Ответ: ");
        var answer = option.IsPassword ? ReadHidden() : Console.ReadLine()?.Trim();
        if (answer is null) return null;
        if (answer.Length == 0) return option.DefaultStr.Length > 0 ? option.DefaultStr : null;
        return int.TryParse(answer, out var n) && n >= 1 && n <= option.Examples.Count ? option.Examples[n - 1].Value : answer;
    }

    internal static bool Confirm(string question)
    {
        Console.Write($"{question} [y/n]: ");
        var answer = Console.ReadLine()?.Trim().ToLowerInvariant();
        return answer is "y" or "yes" or "д" or "да";
    }

    private static Task<int> RclonePassthroughAsync(string path, List<string> rest)
    {
        var config = LoadOrDefault(path);
        var rclone = ResticSettings.ResolveExecutable(config.Restic.RcloneExecutable);
        if (!File.Exists(rclone)) return Task.FromResult(Print($"Не найден rclone: {rclone}", 1));
        return RunRcloneAsync(rclone, config.RcloneConfigFile, rest);
    }

    /// <summary>rclone в этой же консоли (вход в облако интерактивный), с настройками из папки данных службы.</summary>
    private static async Task<int> RunRcloneAsync(string exe, string configFile, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        foreach (var key in psi.Environment.Keys.Where(k => k.StartsWith("RCLONE_", StringComparison.OrdinalIgnoreCase)).ToList())
            psi.Environment.Remove(key);
        psi.Environment["RCLONE_CONFIG"] = configFile;

        Console.CancelKeyPress += (_, e) => e.Cancel = true; // Ctrl+C получит сам rclone
        using var process = Process.Start(psi)!;
        await process.WaitForExitAsync();
        return process.ExitCode;
    }

    private static int WebPassword(string path, List<string> rest)
    {
        var config = File.Exists(path) ? ConfigLoader.Load(path) : new AppConfig();
        string password;
        if (rest.Count > 0)
        {
            password = string.Join(' ', rest);
        }
        else
        {
            if (Console.IsInputRedirected) return Print("Укажите пароль: MyBackup.exe web-password \"пароль\"", 2);
            Console.Write("Новый пароль веб-интерфейса: ");
            password = ReadHidden();
            Console.Write("Повторите: ");
            if (ReadHidden() != password) return Print("Пароли не совпадают.", 2);
        }

        if (password.Length < WebPasswordStore.MinLength)
            return Print($"Пароль должен быть не короче {WebPasswordStore.MinLength} символов.", 2);

        try
        {
            new WebPasswordStore(config.WebPasswordFile).Set(password);
        }
        catch (UnauthorizedAccessException)
        {
            return Print($"Нет доступа к {config.WebPasswordFile} — запустите от имени администратора.", 1);
        }

        Console.WriteLine("Пароль сохранён. Открытые сеансы веб-интерфейса завершены.");
        Console.WriteLine($"Веб-интерфейс: {string.Join(", ", config.Web.Urls)}");
        return 0;
    }

    /// <summary>
    /// Секрет клиента Google — виден при вводе, чтобы было видно, что вставилось (у приложения «для ПК» Google
    /// и сам не считает его тайной). ID клиента вместо секрета не принимаем. Пусто — null.
    /// </summary>
    internal static string? ReadGoogleClientSecret()
    {
        while (true)
        {
            Console.Write("Секрет клиента Google (client secret): ");
            var secret = Console.ReadLine()?.Trim();
            if (string.IsNullOrEmpty(secret)) return null;
            if (!Rclone.LooksLikeGoogleClientId(secret)) return secret;
            Console.WriteLine("Это ID клиента, а нужен секрет — Client secret (обычно начинается с GOCSPX-).");
        }
    }

    internal static string ReadHidden()
    {
        if (Console.IsInputRedirected) return Console.ReadLine() ?? "";
        var sb = new System.Text.StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.WriteLine();
                return sb.ToString();
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (sb.Length > 0) sb.Length--;
                continue;
            }

            if (!char.IsControl(key.KeyChar)) sb.Append(key.KeyChar);
        }
    }

    private static int Protect(List<string> rest)
    {
        if (rest.Count == 0) return Print("Укажите текст: MyBackup.exe protect \"пароль\"", 2);
        Console.WriteLine(Secrets.Protect(string.Join(' ', rest)));
        return 0;
    }

    private static async Task<int> CheckAsync(string path)
    {
        var config = ConfigLoader.Load(path);
        var errors = ConfigLoader.Validate(config);
        Console.WriteLine($"Настройки: {path}");
        foreach (var e in errors) Console.WriteLine("  ✗ " + e);
        if (errors.Count == 0) Console.WriteLine("  ✓ ошибок нет");
        if (config.Jobs.Count == 0) Console.WriteLine("  ! задач пока нет — создайте в веб-интерфейсе: «Задачи → Создать задачу»");

        // Места для копий обычными файлами: записать, найти и удалить проверочный файл.
        var placesOk = true;
        foreach (var p in config.Places)
        {
            try
            {
                await using var place = await Place.OpenAsync(p, config, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
                    CancellationToken.None);
                Console.WriteLine($"Место {p.Name}: ✓ запись работает — {await place.TestAsync(CancellationToken.None)}");
            }
            catch (Exception e)
            {
                Console.WriteLine($"Место {p.Name}: ✗ {e.Message}");
                placesOk = false;
            }
        }

        // Ошибки Telegram, веб-интерфейса или отдельной задачи не мешают проверить хранилище.
        // Задачам синхронизации restic не нужен: если других задач нет, хранилище не проверяется.
        var resticNeeded = config.Jobs.Count == 0 || config.Jobs.Any(j => !j.IsSync);
        if (resticNeeded && ConfigLoader.ValidateStorage(config).Count > 0)
        {
            Console.WriteLine("Хранилище не проверяется, пока не исправлены ошибки restic, retry или bandwidth выше.");
            return 2;
        }

        var ok = errors.Count == 0 && placesOk;
        if (resticNeeded)
        {
            var (restic, _, log) = CreateRunner(config);
            using (log)
            {
                Console.WriteLine($"restic: {restic.Settings.ExecutablePath}");
                if (!File.Exists(restic.Settings.ExecutablePath))
                {
                    Console.WriteLine("  ✗ файл не найден");
                    return 1;
                }

                var version = await restic.RunAsync(["version"], CancellationToken.None);
                Console.WriteLine("  ✓ " + version.Stdout.Trim());

                Console.WriteLine($"Хранилище: {ConfigMasking.MaskUrl(config.Restic.Repository)}");
                if (Rclone.IsRcloneRepository(restic.Settings.Repository))
                {
                    var remote = Rclone.RemoteName(restic.Settings.Repository);
                    var problem = remote is null ? null : Rclone.RemoteProblem(config.RcloneConfigFile, remote);
                    var shared = remote is not null && Rclone.RemoteState(config.RcloneConfigFile, remote) is { SharedGoogleKey: true, SignedIn: true };
                    Console.WriteLine(File.Exists(restic.Settings.RcloneExecutable) ? $"  ✓ rclone: {restic.Settings.RcloneExecutable}" : $"  ✗ не найден rclone: {restic.Settings.RcloneExecutable}");
                    Console.WriteLine(problem is null ? $"  ✓ облако «{remote}» подключено" : $"  ✗ {problem}");
                    if (shared) Console.WriteLine($"  ! общий ключ rclone выводится из эксплуатации — подключите Google Диск своим ключом: {Rclone.OwnGoogleKeyHelp}");
                }
                var (exists, error) = await restic.RepositoryExistsAsync(CancellationToken.None);
                Console.WriteLine(exists switch
                {
                    true => "  ✓ доступно",
                    false => "  ✗ не создано — выполните MyBackup.exe init",
                    null => $"  ✗ недоступно: {error}",
                });
                ok &= exists == true;
            }
        }
        else
            Console.WriteLine("Хранилище restic: не используется — все задачи только синхронизируют папки");

        Console.WriteLine(SystemInfo.IsAdministrator()
            ? "VSS: ✓ есть права администратора"
            : "VSS: ✗ нет прав администратора (служба работает как LocalSystem — там права есть)");

        if (config.Telegram.Enabled && !ConfigLoader.TelegramConfigured(config))
            Console.WriteLine("Telegram: не настроен (нет токена бота) — отчёты не отправляются");
        else if (config.Telegram.Enabled)
        {
            try
            {
                using var tg = new TelegramClient(Secrets.Reveal(config.Telegram.BotToken), Secrets.Reveal(config.Telegram.Proxy),
                    config.Telegram.ApiBaseUrl);
                var me = await tg.GetMeAsync(CancellationToken.None);
                Console.WriteLine($"Telegram: ✓ бот @{me?.Username}");
            }
            catch (Exception e)
            {
                Console.WriteLine($"Telegram: ✗ {e.Message}");
                ok = false;
            }
        }

        if (config.Web.Enabled)
        {
            var passwordSet = new WebPasswordStore(config.WebPasswordFile).IsSet;
            Console.WriteLine($"Веб-интерфейс: {string.Join(", ", config.Web.Urls)}");
            Console.WriteLine(passwordSet ? "  ✓ пароль задан" : "  ✗ пароль не задан — выполните MyBackup.exe web-password");
            ok &= passwordSet;
        }

        foreach (var job in config.Jobs)
        {
            string when;
            try
            {
                var next = Cronos.CronExpression.Parse(job.Schedule).GetNextOccurrence(DateTimeOffset.Now, TimeZoneInfo.Local);
                when = job.Enabled ? $"следующий запуск {next?.ToLocalTime():dd.MM.yyyy HH:mm}" : "отключена";
            }
            catch (Cronos.CronFormatException)
            {
                when = $"неверное расписание «{job.Schedule}»";
            }

            var blocked = ConfigLoader.ValidateForRun(config, job).Count > 0 ? " — ✗ не будет выполняться (см. ошибки выше)" : "";
            var what = job.Sync is { } sync
                ? $"синхронизация {sync.Source} → «{sync.Place}»" +
                  (sync.SourceKeepDays is { } sd ? $", в папке хранить {sd} дн." : "") +
                  (sync.TargetKeepDays is { } td ? $", в копии {td} дн." : "")
                : $"источников: {job.Sources.Count}";
            Console.WriteLine($"Задача {job.Name}: {when}, {what}{blocked}");
        }

        return ok ? 0 : 1;
    }

    private static async Task<int> InitAsync(string path)
    {
        var config = LoadValid(path);
        var (restic, _, log) = CreateRunner(config);
        using (log)
        {
            var (exists, error) = await restic.RepositoryExistsAsync(CancellationToken.None);
            if (exists == true) return Print("Хранилище уже создано.", 0);
            if (exists is null) return Print($"Хранилище недоступно: {error}", 1);

            var r = await restic.InitAsync(CancellationToken.None);
            if (!r.Success) return Print($"Не удалось создать хранилище: {r.ErrorMessage}", 1);
            Console.WriteLine(r.Stdout.Trim());
            Console.WriteLine();
            Console.WriteLine("ВАЖНО: сохраните пароль хранилища отдельно от сервера. Без него копии не восстановить.");
            return 0;
        }
    }

    private static async Task<int> RunJobAsync(string path, List<string> rest)
    {
        // Ошибки хранилища restic проверяет ValidateForRun ниже: синхронизации папки хранилище не нужно.
        var config = ConfigLoader.Load(path);
        var job = rest.Count > 0
            ? config.Jobs.FirstOrDefault(j => j.Name.Equals(rest[0], StringComparison.OrdinalIgnoreCase))
            : config.Jobs.Count == 1 ? config.Jobs[0] : null;
        if (job is null)
            return Print($"Укажите задачу: {string.Join(", ", config.Jobs.Select(j => j.Name))}", 2);

        var jobErrors = ConfigLoader.ValidateForRun(config, job);
        if (jobErrors.Count > 0)
        {
            foreach (var e in jobErrors) Console.Error.WriteLine("  ✗ " + e);
            return Print($"Задачу {job.Name} нельзя выполнить: в её настройках ошибки.", 2);
        }

        var log = Logging.Create(config, console: true);
        var logger = new SerilogLoggerFactory(log, dispose: true).CreateLogger("MyBackup");
        using (log)
        using (var cts = CancelOnCtrlC())
        {
            var report = await JobExecution.RunAsync(config, job, "вручную", null, logger, cts.Token);
            new HistoryStore(config.HistoryFile).Append(report);
            Console.WriteLine();
            Console.WriteLine(ReportFormatter.ToPlainText(report));

            if (ConfigLoader.TelegramConfigured(config))
            {
                // Неотправленный отчёт не должен превращать удачную копию в ошибку команды.
                try
                {
                    using var tg = new TelegramClient(Secrets.Reveal(config.Telegram.BotToken), Secrets.Reveal(config.Telegram.Proxy),
                        config.Telegram.ApiBaseUrl);
                    await new TelegramNotifier(tg, config.Telegram.AllowedChatIds, logger)
                        .NotifyAsync(ReportFormatter.ToTelegramHtml(report), CancellationToken.None);
                }
                catch (Exception e) when (e is ConfigException or ArgumentException or FormatException)
                {
                    Console.Error.WriteLine($"Отчёт в Telegram не отправлен: {e.Message}");
                }
            }

            return report.Status == UnitStatus.Failed ? 1 : 0;
        }
    }

    private static async Task<int> SnapshotsAsync(string path, List<string> rest)
    {
        var config = LoadValid(path);
        var (restic, _, log) = CreateRunner(config);
        using (log)
        {
            var snapshots = await restic.SnapshotsAsync(null, CancellationToken.None);
            var filter = rest.Count > 0 ? string.Join(' ', rest) : null;
            var rows = snapshots
                .Select(s => (Snapshot: s, Name: s.Tags.FirstOrDefault(t => t.StartsWith("name:"))?[5..] ?? "—"))
                .Where(x => filter is null || x.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                .OrderBy(x => x.Name).ThenBy(x => x.Snapshot.Time)
                .ToList();

            foreach (var (s, name) in rows)
            {
                var size = s.Summary is null ? "" : Fmt.Size(s.Summary.TotalBytesProcessed);
                Console.WriteLine($"{s.ShortId}  {s.Time.ToLocalTime():dd.MM.yyyy HH:mm}  {size,10}  {name}");
            }

            Console.WriteLine($"Всего снимков: {rows.Count}");
            return 0;
        }
    }

    private static async Task<int> BasesAsync(string path)
    {
        var config = File.Exists(path) ? ConfigLoader.Load(path) : new AppConfig();
        Console.WriteLine("Поиск баз 1С и SQL, которые не копирует ни одна задача…");
        var r = await new BaseWatch().FindAsync(config, CancellationToken.None);
        foreach (var c in r.Checked) Console.WriteLine("  · " + c);
        foreach (var e in r.Errors) Console.WriteLine("  ✗ " + e);
        if (r.Items.Count == 0)
        {
            Console.WriteLine("  ✓ все найденные базы копируются");
            return 0;
        }

        Console.WriteLine($"Не копируются ({r.Items.Count}):");
        foreach (var i in r.Items) Console.WriteLine("  ! " + i.Describe());
        Console.WriteLine("Добавьте их в задачу или в «Не напоминать» (watch.ignore) — в веб-интерфейсе на сводке.");
        return 1;
    }

    private static int Profiles(string path)
    {
        var config = ConfigLoader.Load(path);
        var profileSources = config.Jobs.SelectMany(j => j.Sources).OfType<UserProfilesSourceConfig>().ToList();
        if (profileSources.Count == 0) profileSources.Add(new UserProfilesSourceConfig());

        foreach (var src in profileSources)
        {
            var profiles = ProfileDiscovery.Discover(src.ExcludeUsers);
            Console.WriteLine($"Профилей: {profiles.Count} (папки: {string.Join(", ", src.Folders)})");
            foreach (var p in profiles)
                Console.WriteLine($"  {p.UserName,-24} {p.ProfilePath}  {(p.HiveLoaded ? "в системе" : "")}");

            var (paths, notes, users) = UserProfilesSource.ResolvePaths(src, profiles, KnownFolders.ReadShellFolder);
            Console.WriteLine($"Будет скопировано ({users} польз.):");
            foreach (var p in paths) Console.WriteLine("  " + p);
            foreach (var n in notes) Console.WriteLine("  ! " + n);
        }

        var oneC = config.Jobs.SelectMany(j => j.Sources).OfType<OneCServiceSourceConfig>().FirstOrDefault()
                   ?? new OneCServiceSourceConfig();
        var oneCPaths = OneCServiceSource.CollectPaths(oneC, ProfileDiscovery.Discover([]));
        Console.WriteLine($"Служебные файлы 1С: {oneCPaths.Count}");
        foreach (var p in oneCPaths) Console.WriteLine("  " + p);
        return 0;
    }

    private static async Task<int> TelegramTestAsync(string path)
    {
        var config = ConfigLoader.Load(path);
        if (!Secrets.IsFilled(config.Telegram.BotToken))
            return Print("Укажите telegram.botToken (токен от @BotFather).", 2);

        using var tg = new TelegramClient(Secrets.Reveal(config.Telegram.BotToken), Secrets.Reveal(config.Telegram.Proxy),
            config.Telegram.ApiBaseUrl);
        var me = await tg.GetMeAsync(CancellationToken.None);
        Console.WriteLine($"Бот: @{me?.Username}");

        if (config.Telegram.AllowedChatIds.Count == 0)
        {
            Console.WriteLine("allowedChatIds пуст. Напишите боту любое сообщение и запустите команду снова.");
            Console.WriteLine("(Служба MyBackup в этот момент должна быть остановлена.)");
            var updates = await tg.GetUpdatesAsync(0, 0, CancellationToken.None);
            foreach (var chat in updates.Where(u => u.Message is not null).Select(u => u.Message!.Chat).DistinctBy(c => c.Id))
                Console.WriteLine($"  chat_id {chat.Id}  {chat.Type}  {chat.Title ?? chat.Username}");
            return 0;
        }

        foreach (var chatId in config.Telegram.AllowedChatIds)
        {
            await tg.SendMessageAsync(chatId,
                $"🔔 <b>{Fmt.HtmlEscape(config.ServerName)}</b>: проверка уведомлений MyBackup", CancellationToken.None);
            Console.WriteLine($"  ✓ отправлено в {chatId}");
        }

        return 0;
    }

    private static async Task<int> ResticPassthroughAsync(string path, List<string> rest)
    {
        var config = LoadValid(path);
        var (restic, _, log) = CreateRunner(config);
        using (log)
        {
            Console.CancelKeyPress += (_, e) => e.Cancel = true; // Ctrl+C получит сам restic
            using var process = Process.Start(restic.CreatePassthroughStartInfo(rest))!;
            await process.WaitForExitAsync();
            return process.ExitCode;
        }
    }
}
