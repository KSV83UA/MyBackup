using System.Text.Json;
using System.Text.Json.Serialization;
using Cronos;
using MyBackup.Core.Jobs;

namespace MyBackup.Core.Config;

public sealed class ConfigException(string message, Exception? inner = null) : Exception(message, inner);

public static class ConfigLoader
{
    public static JsonSerializerOptions JsonOptions { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        AllowOutOfOrderMetadataProperties = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Для записи файла: без пустых полей, кириллица не экранируется.</summary>
    public static JsonSerializerOptions WriteOptions { get; } = new(JsonOptions)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "MyBackup", "config.json");

    public static string Serialize(AppConfig config) => JsonSerializer.Serialize(config, WriteOptions);

    /// <summary>Глубокая копия через JSON.</summary>
    public static AppConfig Clone(AppConfig config) => Parse(Serialize(config));

    public static AppConfig Load(string path)
    {
        if (!File.Exists(path)) throw new ConfigException($"Файл настроек не найден: {path}");
        try
        {
            return Parse(File.ReadAllText(path));
        }
        catch (JsonException e)
        {
            throw new ConfigException($"Ошибка в файле настроек {path}: {e.Message}", e);
        }
    }

    public static AppConfig Parse(string json) =>
        JsonSerializer.Deserialize<AppConfig>(json, JsonOptions) ?? throw new ConfigException("Файл настроек пуст");

    /// <summary>Проверяет настройки и возвращает все ошибки (пустой список — всё в порядке).</summary>
    public static IReadOnlyList<string> Validate(AppConfig c) => [.. ValidateBackup(c), .. ValidateServices(c)];

    /// <summary>Telegram включён и токен бота введён. Без токена Telegram просто не используется — это не ошибка.</summary>
    public static bool TelegramConfigured(AppConfig c) => c.Telegram.Enabled && Secrets.IsFilled(c.Telegram.BotToken);

    /// <summary>Ошибки Telegram и веб-интерфейса: копированию они не мешают.</summary>
    public static IReadOnlyList<string> ValidateServices(AppConfig c)
    {
        var errors = new List<string>();

        // Пустой allowedChatIds допустим: бот запоминает, кто ему писал, и чат можно разрешить в веб-интерфейсе.
        if (TelegramConfigured(c))
        {
            CheckSecret(c.Telegram.BotToken, "telegram.botToken", errors);
            CheckSecret(c.Telegram.Proxy, "telegram.proxy", errors);
            if (!string.IsNullOrWhiteSpace(c.Telegram.Proxy) && !IsProtectedOrUrl(c.Telegram.Proxy))
                errors.Add("telegram.proxy: ожидается адрес вида socks5://host:port");
        }

        if (c.Web.Enabled)
        {
            foreach (var url in c.Web.Urls)
            {
                if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https"))
                    errors.Add($"web.urls: \"{url}\" — ожидается адрес вида http://127.0.0.1:8480");
                else if (u.Scheme == "https" && string.IsNullOrWhiteSpace(c.Web.CertificatePath))
                    errors.Add($"web.certificatePath: для {url} нужен сертификат .pfx");
            }

            CheckSecret(c.Web.CertificatePassword, "web.certificatePassword", errors);
        }

        return errors;
    }

    /// <summary>
    /// Ошибки, из-за которых копирование не выполняется: хранилище, повторы и скорость — все задачи,
    /// ошибка в задаче — только эта задача.
    /// </summary>
    public static IReadOnlyList<string> ValidateBackup(AppConfig c)
    {
        var errors = new List<string>();
        ValidateCommon(c, errors);
        // Хранилище restic нужно только задачам копирования: задачи-синхронизации работают и без него.
        if (c.Jobs.Count == 0 || c.Jobs.Any(j => !j.IsSync)) ValidateRestic(c, errors);
        ValidatePlaces(c, errors);

        if (c.Jobs.Count == 0) errors.Add("jobs: нет ни одной задачи");

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var job in c.Jobs)
        {
            if (string.IsNullOrWhiteSpace(job.Name)) errors.Add("jobs: у задачи не указано имя");
            else if (!names.Add(job.Name)) errors.Add($"jobs: имя задачи \"{job.Name}\" повторяется");
            ValidateJob(c, job, errors);
            ValidateCopy(c, job, errors);
        }

        // Ошибка места синхронизации видна и в местах, и в задаче — показываем её один раз.
        return errors.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>Ошибки хранилища, повторов и скорости — без них нельзя ни копировать, ни обращаться к хранилищу.</summary>
    public static IReadOnlyList<string> ValidateStorage(AppConfig c)
    {
        var errors = new List<string>();
        ValidateCommon(c, errors);
        ValidateRestic(c, errors);
        return errors;
    }

    /// <summary>
    /// Ошибки, из-за которых задачу нельзя выполнить: хранилище (кроме синхронизации), повторы, скорость
    /// и сама задача. Ошибки Telegram, веб-интерфейса, других задач и дополнительной копии файлами
    /// копированию не мешают: копия в restic делается, а о копии файлами будет предупреждение в отчёте.
    /// </summary>
    public static IReadOnlyList<string> ValidateForRun(AppConfig c, JobConfig job)
    {
        var errors = new List<string>();
        ValidateCommon(c, errors);
        if (!job.IsSync) ValidateRestic(c, errors);
        ValidateJob(c, job, errors);
        return errors;
    }

    /// <summary>Ошибки дополнительной копии файлами в задаче (место не найдено и т. п.).</summary>
    public static IReadOnlyList<string> ValidateCopy(AppConfig c, JobConfig job)
    {
        var errors = new List<string>();
        ValidateCopy(c, job, errors);
        return errors;
    }

    private const string ForbiddenServerNameChars = "\\/:*?\"<>|";

    /// <summary>
    /// Название сервера — имя в снимках restic и папка в облаке (MyBackup/название), поэтому
    /// без символов, недопустимых в именах папок, и без «-» в начале.
    /// </summary>
    public static string? ServerNameError(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "serverName: укажите название сервера";
        if (name != name.Trim()) return "serverName: без пробелов в начале и в конце";
        if (name.Length > 64) return "serverName: не длиннее 64 символов";
        if (name.Any(ch => char.IsControl(ch) || ForbiddenServerNameChars.Contains(ch)))
            return "serverName: нельзя использовать символы \\ / : * ? \" < > |";
        if (name[0] is '-' or '.' || name[^1] == '.') return "serverName: не может начинаться с «-» или «.» и заканчиваться точкой";
        return null;
    }

    private static void ValidateCommon(AppConfig c, List<string> errors)
    {
        if (ServerNameError(c.ServerName) is { } nameError) errors.Add(nameError);
        if (c.Retry.MaxAttempts < 1) errors.Add("retry.maxAttempts: должно быть не меньше 1");
        if (c.Retry.InitialDelay <= TimeSpan.Zero || c.Retry.MaxDelay < c.Retry.InitialDelay)
            errors.Add("retry: пауза должна быть больше нуля, а максимальная — не меньше начальной");

        if (!string.IsNullOrWhiteSpace(c.Bandwidth.WorkHours) && !BandwidthSchedule.TryParseHours(c.Bandwidth.WorkHours, out _, out _))
            errors.Add("bandwidth.workHours: ожидается формат \"08:00-20:00\" (начало раньше конца)");
        if (c.Bandwidth.WorkHoursUploadLimitKiB < 0 || c.Bandwidth.OffHoursUploadLimitKiB < 0)
            errors.Add("bandwidth: ограничение скорости не может быть отрицательным");
    }

    private static void ValidateRestic(AppConfig c, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(c.Restic.Repository)) errors.Add("restic.repository: не указан адрес хранилища");
        if (string.IsNullOrWhiteSpace(c.Restic.Password)) errors.Add("restic.password: не указан пароль хранилища");
        CheckSecret(c.Restic.Repository, "restic.repository", errors);
        CheckSecret(c.Restic.Password, "restic.password", errors);
        var repository = TryReveal(c.Restic.Repository);
        if (Restic.Rclone.IsRcloneRepository(repository) && !Restic.Rclone.IsSafeRepository(repository!))
            errors.Add("restic.repository: облачный диск указывается как rclone:имя_облака:папка (например, rclone:gdrive:MyBackup)");
        foreach (var (key, value) in c.Restic.Environment)
        {
            if (Restic.ResticRunner.IsForbiddenVariable(key))
                errors.Add($"restic.environment.{key}: эту переменную задавать нельзя (адрес и пароль — в repository и password)");
            CheckSecret(value, $"restic.environment.{key}", errors);
        }

        if (c.Restic.PackSizeMiB is < 4 or > 128) errors.Add("restic.packSizeMiB: допустимо от 4 до 128");
        if (c.Restic.Compression is { Length: > 0 } comp && comp is not ("auto" or "off" or "max"))
            errors.Add("restic.compression: допустимо auto, off или max");
    }

    private static void ValidatePlaces(AppConfig c, List<string> errors)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in c.Places)
        {
            if (string.IsNullOrWhiteSpace(p.Name)) errors.Add("places: у места не указано название");
            else if (!names.Add(p.Name.Trim())) errors.Add($"places: название места \"{p.Name}\" повторяется");
            errors.AddRange(ValidatePlace(p));
        }
    }

    /// <summary>Ошибки в настройках одного места (без проверки повторов названий).</summary>
    public static IReadOnlyList<string> ValidatePlace(PlaceConfig p)
    {
        var errors = new List<string>();
        var where = $"место {(string.IsNullOrWhiteSpace(p.Name) ? "(без имени)" : p.Name)}";
        CheckSecret(p.Password, where + ": пароль", errors);

        switch (p.Type)
        {
            case PlaceConfig.Folder:
                var path = Environment.ExpandEnvironmentVariables(p.Path?.Trim() ?? "");
                if (path.Length == 0) errors.Add($"{where}: не указана папка");
                else if (!Path.IsPathFullyQualified(path))
                    errors.Add($"{where}: папка указывается полностью — D:\\Копии или \\\\сервер\\папка");
                else if (!string.IsNullOrWhiteSpace(p.User) && !path.StartsWith(@"\\", StringComparison.Ordinal))
                    errors.Add($"{where}: логин и пароль нужны только для сетевой папки (\\\\сервер\\папка)");
                break;
            case PlaceConfig.Ftp or PlaceConfig.Sftp:
                if (string.IsNullOrWhiteSpace(p.Host)) errors.Add($"{where}: не указан сервер");
                else if (p.Host.Trim().Contains("://", StringComparison.Ordinal) || p.Host.Contains('/'))
                    errors.Add($"{where}: сервер указывается без ftp:// и папки — только имя или адрес");
                if (p.Port is < 1 or > 65535) errors.Add($"{where}: порт от 1 до 65535");
                if (string.IsNullOrWhiteSpace(p.User)) errors.Add($"{where}: не указан логин");
                if (p.Type == PlaceConfig.Ftp && p.FtpTls is not ("none" or "explicit" or "implicit"))
                    errors.Add($"{where}: ftpTls — none, explicit или implicit");
                if (p.Path?.Contains("..", StringComparison.Ordinal) == true) errors.Add($"{where}: в папке нельзя использовать «..»");
                break;
            default:
                errors.Add($"{where}: неизвестный тип \"{p.Type}\" (folder, ftp или sftp)");
                break;
        }

        return errors;
    }

    private static PlaceConfig? FindPlace(AppConfig c, string? name) =>
        string.IsNullOrWhiteSpace(name) ? null : c.Places.FirstOrDefault(p => p.Name.Trim().Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));

    private static void ValidateCopy(AppConfig c, JobConfig job, List<string> errors)
    {
        if (job.IsSync || job.Copy is not { } copy) return;
        var label = string.IsNullOrWhiteSpace(job.Name) ? "(без имени)" : job.Name;
        if (string.IsNullOrWhiteSpace(copy.Place)) errors.Add($"задача {label}: для копии файлами не выбрано место");
        else if (FindPlace(c, copy.Place) is null) errors.Add($"задача {label}: место для копии файлами \"{copy.Place}\" не найдено");
        if (copy.KeepDays is < 1 or > 3650) errors.Add($"задача {label}: копии файлами хранятся от 1 до 3650 дней");
    }

    private static void ValidateSync(AppConfig c, JobConfig job, string label, List<string> errors)
    {
        var sync = job.Sync!;
        var source = Environment.ExpandEnvironmentVariables(sync.Source?.Trim() ?? "");
        if (source.Length == 0) errors.Add($"задача {label}: не указана папка, которую синхронизировать");
        else if (!Path.IsPathFullyQualified(source)) errors.Add($"задача {label}: папка указывается полностью, например D:\\Обмен");

        var place = FindPlace(c, sync.Place);
        if (string.IsNullOrWhiteSpace(sync.Place)) errors.Add($"задача {label}: не выбрано место, куда синхронизировать");
        else if (place is null) errors.Add($"задача {label}: место \"{sync.Place}\" не найдено");
        else errors.AddRange(ValidatePlace(place)); // без места синхронизации нет — его ошибки останавливают задачу

        if (sync.Mode is not (SyncConfig.CopyMode or SyncConfig.MirrorMode)) errors.Add($"задача {label}: режим — copy или mirror");
        if (sync.KeepArchiveDays is < 0 or > 3650) errors.Add($"задача {label}: архив хранится от 0 до 3650 дней");
        if (sync.SourceKeepDays is < 1 or > 3650) errors.Add($"задача {label}: в папке файлы хранятся от 1 до 3650 дней");
        if (sync.TargetKeepDays is < 1 or > 3650) errors.Add($"задача {label}: в копии файлы хранятся от 1 до 3650 дней");
        if (sync.Mode == SyncConfig.MirrorMode && (sync.SourceKeepDays is not null || sync.TargetKeepDays is not null))
            errors.Add($"задача {label}: в режиме «зеркало» копия повторяет папку — сроки хранения в папке и в копии " +
                       "задаются только в режиме «добавлять и обновлять»");
        else if (sync.SourceKeepDays > sync.TargetKeepDays)
            errors.Add($"задача {label}: в копии файлы хранятся не меньше дней, чем в папке");
        if (sync.Exclude.Any(string.IsNullOrWhiteSpace)) errors.Add($"задача {label}: пустая маска в исключениях");

        string folder;
        try
        {
            folder = Copies.Place.NormalizeRelative(sync.Folder);
        }
        catch (ArgumentException)
        {
            errors.Add($"задача {label}: в папке внутри места нельзя использовать «.» и «..»");
            return;
        }

        // Копия внутри самой папки — каждая синхронизация копировала бы и прежнюю копию.
        if (place is { Type: PlaceConfig.Folder } && source.Length > 0 && Path.IsPathFullyQualified(source)
            && Path.IsPathFullyQualified(Environment.ExpandEnvironmentVariables(place.Path?.Trim() ?? "")))
        {
            var target = Path.GetFullPath(Path.Combine(Environment.ExpandEnvironmentVariables(place.Path!.Trim()),
                folder.Length > 0 ? folder.Replace('/', '\\') : Path.Combine(c.ServerName ?? "", job.Name ?? "")));
            var src = Path.GetFullPath(source);
            if (IsSameOrInside(target, src) || IsSameOrInside(src, target))
                errors.Add($"задача {label}: копия не может лежать в синхронизируемой папке (и наоборот)");
        }
    }

    private static bool IsSameOrInside(string path, string folder)
    {
        path = path.TrimEnd('\\') + "\\";
        folder = folder.TrimEnd('\\') + "\\";
        return path.StartsWith(folder, StringComparison.OrdinalIgnoreCase);
    }

    private static void ValidateJob(AppConfig c, JobConfig job, List<string> errors)
    {
        var label = string.IsNullOrWhiteSpace(job.Name) ? "(без имени)" : job.Name;
        try
        {
            CronExpression.Parse(job.Schedule);
        }
        catch (CronFormatException)
        {
            errors.Add($"задача {label}: неверное расписание \"{job.Schedule}\" (ожидается cron из 5 полей, например \"0 3 * * *\")");
        }

        if (job.MaxDuration <= TimeSpan.Zero) errors.Add($"задача {label}: maxDuration должно быть больше нуля");
        if (job.IsSync)
        {
            ValidateSync(c, job, label, errors);
            return;
        }

        if (job.Sources.Count == 0) errors.Add($"задача {label}: не указано, что копировать (sources)");

        foreach (var s in job.Sources) ValidateSource(s, label, errors);

        // Имя источника — тег цепочки снимков: у двух источников одной задачи оно должно различаться,
        // иначе правила хранения смешают их снимки. Для баз имя дополняется именем базы.
        var sourceNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in job.Sources.Where(s => s is not (MsSqlSourceConfig or PostgreSqlSourceConfig)))
            if (!string.IsNullOrWhiteSpace(s.EffectiveName) && !sourceNames.Add(s.EffectiveName))
                errors.Add($"задача {label}: два источника с именем \"{s.EffectiveName}\" — задайте разные имена");
    }

    private static string? TryReveal(string? value)
    {
        try
        {
            return Secrets.Reveal(value);
        }
        catch (ConfigException)
        {
            return null;
        }
    }

    private static void CheckSecret(string? value, string field, List<string> errors)
    {
        if (!Secrets.IsProtected(value)) return;
        try
        {
            Secrets.Reveal(value);
        }
        catch (ConfigException e) when (e.InnerException is FormatException)
        {
            // "dpapi:ЗАМЕНИТЕ" из примера настроек — это не зашифрованное значение, а заготовка.
            errors.Add($"{field}: не заполнено (в настройках заготовка из примера) — введите значение");
        }
        catch (ConfigException)
        {
            errors.Add($"{field}: не удаётся расшифровать значение dpapi — оно создано на другом компьютере или повреждено; введите заново");
        }
    }

    private static bool IsProtectedOrUrl(string value) =>
        Secrets.IsProtected(value) || Uri.TryCreate(value, UriKind.Absolute, out _);

    private static void ValidateSource(SourceConfig s, string job, List<string> errors)
    {
        var where = $"задача {job}, источник {s.TypeName}{(string.IsNullOrEmpty(s.Name) ? "" : $" \"{s.Name}\"")}";
        switch (s)
        {
            case FileBase1CSourceConfig f when string.IsNullOrWhiteSpace(f.Path):
                errors.Add($"{where}: не указан path — папка базы");
                break;
            case MsSqlSourceConfig m:
                if (string.IsNullOrWhiteSpace(m.ConnectionString)) errors.Add($"{where}: не указан connectionString");
                CheckSecret(m.ConnectionString, $"{where}: connectionString", errors);
                if (m.Databases.Count == 0) errors.Add($"{where}: не указаны databases (имена баз или \"*\")");
                break;
            case PostgreSqlSourceConfig p:
                if (string.IsNullOrWhiteSpace(p.PgDumpPath)) errors.Add($"{where}: не указан pgDumpPath — путь к pg_dump.exe");
                else if (!System.IO.Path.GetFileName(p.PgDumpPath.Trim()).Equals("pg_dump.exe", StringComparison.OrdinalIgnoreCase))
                    errors.Add($"{where}: pgDumpPath должен указывать на pg_dump.exe");
                CheckSecret(p.Password, $"{where}: password", errors);
                if (p.Databases.Count == 0) errors.Add($"{where}: не указаны databases (имена баз или \"*\")");
                break;
            case OneCDumpSourceConfig d:
                var hasFile = !string.IsNullOrWhiteSpace(d.FilePath);
                var hasServer = !string.IsNullOrWhiteSpace(d.ServerBase);
                if (hasFile == hasServer)
                    errors.Add($"{where}: укажите либо папку файловой базы (filePath), либо серверную базу (serverBase)");
                else if (hasServer && !d.ServerBase!.Trim().Contains('\\'))
                    errors.Add($"{where}: серверная база указывается как сервер\\имя_базы");
                if (!string.IsNullOrWhiteSpace(d.PlatformPath)
                    && !Path.GetFileName(d.PlatformPath.Trim()).Equals("1cv8.exe", StringComparison.OrdinalIgnoreCase))
                    errors.Add($"{where}: platformPath должен указывать на 1cv8.exe");
                if (d.Timeout <= TimeSpan.Zero) errors.Add($"{where}: timeout должно быть больше нуля");
                CheckSecret(d.Password, $"{where}: password", errors);
                break;
            case PathsSourceConfig ps when ps.Paths.Count == 0:
                errors.Add($"{where}: не указаны paths");
                break;
        }
    }
}
