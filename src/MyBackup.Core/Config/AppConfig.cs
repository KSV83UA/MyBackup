using System.Text.Json.Serialization;

namespace MyBackup.Core.Config;

/// <summary>Корень файла настроек (config.json).</summary>
public sealed class AppConfig
{
    /// <summary>Имя сервера в отчётах и в снимках restic (--host).</summary>
    public string ServerName { get; set; } = Environment.MachineName;

    /// <summary>Папка для журналов, истории и временных файлов. По умолчанию %ProgramData%\MyBackup.</summary>
    public string? DataDirectory { get; set; }

    public ResticConfig Restic { get; set; } = new();
    public RetryConfig Retry { get; set; } = new();
    public BandwidthConfig Bandwidth { get; set; } = new();
    public TelegramConfig Telegram { get; set; } = new();
    public WebConfig Web { get; set; } = new();

    /// <summary>Места для копий обычными файлами (не restic): папка, сетевая папка, FTP, SFTP.</summary>
    public List<PlaceConfig> Places { get; set; } = [];

    public List<JobConfig> Jobs { get; set; } = [];

    /// <summary>Контроль баз: базы 1С и SQL на сервере, которые не копирует ни одна задача.</summary>
    public WatchConfig Watch { get; set; } = new();

    [JsonIgnore]
    public string ResolvedDataDirectory => string.IsNullOrWhiteSpace(DataDirectory)
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "MyBackup")
        : Path.GetFullPath(Environment.ExpandEnvironmentVariables(DataDirectory));

    [JsonIgnore] public string StagingDirectory => Path.Combine(ResolvedDataDirectory, "staging");
    [JsonIgnore] public string LogDirectory => Path.Combine(ResolvedDataDirectory, "logs");
    [JsonIgnore] public string HistoryFile => Path.Combine(ResolvedDataDirectory, "history.jsonl");
    [JsonIgnore] public string ScheduleStateFile => Path.Combine(ResolvedDataDirectory, "schedule-state.json");
    [JsonIgnore] public string WatchStateFile => Path.Combine(ResolvedDataDirectory, "watch-state.json");
    [JsonIgnore] public string WebPasswordFile => Path.Combine(ResolvedDataDirectory, "web-password");
    [JsonIgnore] public string WebKeysDirectory => Path.Combine(ResolvedDataDirectory, "web-keys");
    [JsonIgnore] public string ConfigBackupDirectory => Path.Combine(ResolvedDataDirectory, "config-backups");

    /// <summary>Настройки rclone (подключённые облака и их токены) — рядом с остальными данными службы.</summary>
    [JsonIgnore] public string RcloneConfigFile => Path.Combine(ResolvedDataDirectory, "rclone.conf");
}

public sealed class ResticConfig
{
    /// <summary>Путь к restic.exe; относительный путь считается от папки программы.</summary>
    public string Executable { get; set; } = "restic.exe";

    /// <summary>Путь к rclone.exe для хранилищ в облачных дисках; относительный путь считается от папки программы.</summary>
    public string RcloneExecutable { get; set; } = "rclone.exe";

    /// <summary>
    /// Адрес хранилища: rest:https://..., s3:..., sftp:..., D:\repo, \\nas\repo,
    /// rclone:gdrive:MyBackup (облако, подключённое командой MyBackup.exe cloud).
    /// </summary>
    public string Repository { get; set; } = "";

    /// <summary>Пароль хранилища. Лучше хранить в виде "dpapi:..." (команда MyBackup protect).</summary>
    public string Password { get; set; } = "";

    public string? CacheDirectory { get; set; }

    /// <summary>Дополнительные переменные окружения (например, ключи S3). Значения могут быть "dpapi:...".</summary>
    public Dictionary<string, string> Environment { get; set; } = new();

    /// <summary>Размер пакета restic в МиБ (4–128). Меньше — меньше потерь при обрыве.</summary>
    public int? PackSizeMiB { get; set; }

    /// <summary>auto | off | max.</summary>
    public string? Compression { get; set; }

    /// <summary>Использовать VSS-снимки для открытых файлов (нужны права администратора).</summary>
    public bool UseVss { get; set; } = true;
}

public sealed class RetryConfig
{
    public int MaxAttempts { get; set; } = 10;
    public TimeSpan InitialDelay { get; set; } = TimeSpan.FromMinutes(1);
    public TimeSpan MaxDelay { get; set; } = TimeSpan.FromMinutes(30);
}

public sealed class BandwidthConfig
{
    /// <summary>Рабочее время в формате "08:00-20:00". Пусто — ограничение не меняется по времени.</summary>
    public string? WorkHours { get; set; }

    public List<DayOfWeek> WorkDays { get; set; } =
        [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday];

    /// <summary>Ограничение отправки в рабочее время, КиБ/с. 0 — без ограничения.</summary>
    public int WorkHoursUploadLimitKiB { get; set; }

    /// <summary>Ограничение отправки в нерабочее время, КиБ/с. 0 — без ограничения.</summary>
    public int OffHoursUploadLimitKiB { get; set; }
}

public sealed class TelegramConfig
{
    public bool Enabled { get; set; }
    public string BotToken { get; set; } = "";
    public List<long> AllowedChatIds { get; set; } = [];

    /// <summary>Прокси для api.telegram.org: http://host:port или socks5://host:port.</summary>
    public string? Proxy { get; set; }

    public bool NotifyOnStart { get; set; }
    public bool EnableCommands { get; set; } = true;
    public string ApiBaseUrl { get; set; } = "https://api.telegram.org";
}

public sealed class WebConfig
{
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Адреса веб-интерфейса. По умолчанию — только с самого сервера. Для доступа по сети (через VPN)
    /// добавьте, например, "https://0.0.0.0:8443" и сертификат.
    /// </summary>
    public List<string> Urls { get; set; } = ["http://127.0.0.1:8480"];

    /// <summary>Сертификат .pfx для https-адресов.</summary>
    public string? CertificatePath { get; set; }

    /// <summary>Пароль сертификата; можно "dpapi:...".</summary>
    public string? CertificatePassword { get; set; }
}

public sealed class JobConfig
{
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;

    /// <summary>Расписание в формате cron из 5 полей: "0 3 * * *" — каждый день в 03:00.</summary>
    public string Schedule { get; set; } = "0 3 * * *";

    /// <summary>Сколько времени задача может повторять попытки после старта.</summary>
    public TimeSpan MaxDuration { get; set; } = TimeSpan.FromHours(6);

    public List<SourceConfig> Sources { get; set; } = [];
    public RetentionConfig Retention { get; set; } = new();

    /// <summary>Дополнительная копия обычными файлами (.bak, .dt, zip папок) в одно из мест — кроме restic.</summary>
    public FileCopyConfig? Copy { get; set; }

    /// <summary>
    /// Задача-синхронизация: папка копируется в одно из мест как есть, без restic. Если задано, sources,
    /// retention и copy не используются.
    /// </summary>
    public SyncConfig? Sync { get; set; }

    [JsonIgnore] public bool IsSync => Sync is not null;
}

/// <summary>Место для копий обычными файлами.</summary>
public sealed class PlaceConfig
{
    public const string Folder = "folder";
    public const string Ftp = "ftp";
    public const string Sftp = "sftp";

    /// <summary>Название, по которому задачи ссылаются на место.</summary>
    public string Name { get; set; } = "";

    /// <summary>folder — папка на этом сервере или сетевая (\\nas\backup); ftp; sftp.</summary>
    public string Type { get; set; } = Folder;

    /// <summary>folder: D:\Копии или \\nas\backup; ftp/sftp: папка на сервере (/backup). Пусто — корень.</summary>
    public string Path { get; set; } = "";

    /// <summary>ftp/sftp: имя или адрес сервера.</summary>
    public string? Host { get; set; }

    /// <summary>ftp/sftp: порт; пусто — 21 или 22.</summary>
    public int? Port { get; set; }

    /// <summary>ftp/sftp; для сетевой папки — если служба сама не имеет к ней доступа (не домен).</summary>
    public string? User { get; set; }

    /// <summary>Пароль; можно "dpapi:...".</summary>
    public string? Password { get; set; }

    /// <summary>ftp: explicit — FTPS (команда AUTH TLS), implicit — FTPS на отдельном порту, none — без шифрования.</summary>
    public string FtpTls { get; set; } = "explicit";

    /// <summary>ftp: не проверять сертификат сервера (самоподписанный на NAS).</summary>
    public bool SkipCertificateCheck { get; set; }
}

/// <summary>Копия результатов задачи обычными файлами в одно из мест.</summary>
public sealed class FileCopyConfig
{
    public string Place { get; set; } = "";

    /// <summary>Сколько дней хранить копии в месте. Самая свежая копия каждого источника не удаляется никогда.</summary>
    public int KeepDays { get; set; } = 7;

    /// <summary>Упаковывать в zip и одиночные файлы (.bak, дампы). Папки упаковываются всегда.</summary>
    public bool Compress { get; set; }
}

/// <summary>Синхронизация папки с одним из мест.</summary>
public sealed class SyncConfig
{
    public const string CopyMode = "copy";
    public const string MirrorMode = "mirror";

    /// <summary>Папка на этом сервере (или сетевая), которую копировать.</summary>
    public string Source { get; set; } = "";

    public string Place { get; set; } = "";

    /// <summary>Папка внутри места; пусто — «сервер/задача».</summary>
    public string? Folder { get; set; }

    /// <summary>copy — только добавлять и обновлять; mirror — удалённое в источнике удаляется и в копии.</summary>
    public string Mode { get; set; } = CopyMode;

    /// <summary>
    /// Прежние версии изменённых файлов и удалённые файлы откладываются в папку «(архив)» рядом и хранятся
    /// столько дней. 0 — не откладывать (перезаписывать и удалять сразу).
    /// </summary>
    public int KeepArchiveDays { get; set; } = 30;

    /// <summary>
    /// Сколько дней файлы хранятся в самой папке: старше — удаляются из папки, когда такой же файл уже есть
    /// в копии (папка выгрузок SQL, 1С). null — из папки ничего не удаляется. Только в режиме copy.
    /// </summary>
    public int? SourceKeepDays { get; set; }

    /// <summary>
    /// Сколько дней в копии хранятся файлы, которых уже нет в папке (по дате изменения). null — хранятся все.
    /// Файлы, которые есть в папке, не удаляются. Только в режиме copy.
    /// </summary>
    public int? TargetKeepDays { get; set; }

    /// <summary>Маски исключений (без учёта регистра), например *.tmp.</summary>
    public List<string> Exclude { get; set; } = [];
}

/// <summary>
/// Контроль баз. Раз в час ищет файловые базы 1С (списки баз пользователей, папки рядом с уже копируемыми базами
/// и <see cref="Folders"/>) и базы MS SQL и PostgreSQL, которых нет ни в одной задаче, и сообщает о новых в Telegram.
/// </summary>
public sealed class WatchConfig
{
    public bool Enabled { get; set; } = true;

    /// <summary>Где ещё искать файловые базы 1С (папки с 1Cv8.1CD), например D:\Базы.</summary>
    public List<string> Folders { get; set; } = [];

    /// <summary>Проверять экземпляры MS SQL на этом сервере, даже если источника «Базы MS SQL» ещё нет.</summary>
    public bool LocalSql { get; set; } = true;

    /// <summary>
    /// Не напоминать: папка базы 1С (или папка, внутри которой все базы не нужны), «sql:сервер/база»,
    /// «pg:сервер:порт/база».
    /// </summary>
    public List<string> Ignore { get; set; } = [];
}

public sealed class RetentionConfig
{
    /// <summary>
    /// Удалять старые снимки с этого сервера. Для хранилища в режиме append-only должно быть false:
    /// очистка выполняется на стороне хранилища.
    /// </summary>
    public bool ApplyFromClient { get; set; }

    public int KeepDaily { get; set; } = 7;
    public int KeepWeekly { get; set; } = 4;
    public int KeepMonthly { get; set; } = 12;
    public bool Prune { get; set; }
}
