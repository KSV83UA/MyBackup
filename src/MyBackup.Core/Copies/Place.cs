using System.Diagnostics;
using Microsoft.Extensions.Logging;
using MyBackup.Core.Config;
using MyBackup.Core.Util;

namespace MyBackup.Core.Copies;

/// <summary>Файл в месте для копий.</summary>
public sealed record PlaceEntry(string Name, long Size, DateTimeOffset ModTime);

/// <summary>
/// Запись файла в место: сначала во временный «имя.part», по <see cref="CompleteAsync"/> — переименование
/// в окончательное имя. Без CompleteAsync (ошибка, отмена) недописанный файл удаляется.
/// </summary>
public abstract class PlaceUpload : IAsyncDisposable
{
    public abstract Stream Stream { get; }
    public abstract Task CompleteAsync(CancellationToken ct);
    public abstract ValueTask DisposeAsync();
}

/// <summary>
/// Место для копий обычными файлами: папка (в том числе сетевая) или FTP/SFTP через rclone.
/// Пути внутри места — относительные, через «/».
/// </summary>
public abstract class Place : IAsyncDisposable
{
    protected Place(PlaceConfig config) => Config = config;

    public PlaceConfig Config { get; }

    /// <summary>Подключиться к месту (сетевая папка — вход с логином, FTP/SFTP — подготовка пароля для rclone).</summary>
    public static async Task<Place> OpenAsync(PlaceConfig config, AppConfig app, ILogger logger, CancellationToken ct,
        string? bwLimit = null)
    {
        // Ошибка в настройках места (относительный путь, пустой сервер) — не подключаться наугад.
        if (ConfigLoader.ValidatePlace(config) is [var error, ..]) throw new InvalidOperationException(error);
        return config.Type switch
        {
            PlaceConfig.Folder => FolderPlace.Open(config, logger),
            PlaceConfig.Ftp or PlaceConfig.Sftp => await RclonePlace.OpenAsync(config, app, bwLimit, ct).ConfigureAwait(false),
            _ => throw new InvalidOperationException($"место «{config.Name}»: неизвестный тип {config.Type}"),
        };
    }

    /// <summary>Где лежит файл — для отчёта и журнала (без пароля).</summary>
    public abstract string Describe(string rel);

    public abstract Task<PlaceUpload> CreateAsync(string rel, CancellationToken ct);
    public abstract Task DeleteAsync(string rel, CancellationToken ct);

    /// <summary>Файлы в папке (без вложенных); папки нет — пустой список.</summary>
    public abstract Task<IReadOnlyList<PlaceEntry>> ListFilesAsync(string relDir, CancellationToken ct);

    /// <summary>Вложенные папки; папки нет — пустой список.</summary>
    public abstract Task<IReadOnlyList<string>> ListDirsAsync(string relDir, CancellationToken ct);

    /// <summary>Удалить папку со всем содержимым.</summary>
    public abstract Task PurgeAsync(string relDir, CancellationToken ct);

    /// <summary>Адрес папки места для команд rclone (синхронизация).</summary>
    public abstract string RcloneTarget(string rel);

    /// <summary>Переменные окружения rclone для этого места (пароль FTP/SFTP).</summary>
    public virtual IReadOnlyDictionary<string, string> RcloneEnvironment => new Dictionary<string, string>();

    /// <summary>Дополнительные ключи rclone для синхронизации: ограничение скорости, число потоков.</summary>
    public virtual IReadOnlyList<string> RcloneSyncArgs => [];

    /// <summary>Проверка: записать, найти и удалить маленький файл. Возвращает, где лежит место.</summary>
    public async Task<string> TestAsync(CancellationToken ct)
    {
        var name = $".mybackup-проверка-{Guid.NewGuid():N}.txt";
        await using (var upload = await CreateAsync(name, ct).ConfigureAwait(false))
        {
            await upload.Stream.WriteAsync("MyBackup: проверка записи, файл можно удалить"u8.ToArray(), ct).ConfigureAwait(false);
            await upload.CompleteAsync(ct).ConfigureAwait(false);
        }

        var found = (await ListFilesAsync("", ct).ConfigureAwait(false)).Any(f => f.Name == name);
        await DeleteAsync(name, ct).ConfigureAwait(false);
        if (!found) throw new IOException("записанный файл не виден в списке — проверьте права на чтение");
        return Describe("");
    }

    public virtual ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>Относительный путь без «..» и пустых частей: «Склад/nightly/UT».</summary>
    public static string NormalizeRelative(string? rel)
    {
        var parts = (rel ?? "").Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Any(p => p is "." or ".."))
            throw new ArgumentException($"в пути «{rel}» нельзя использовать «.» и «..»");
        return string.Join('/', parts);
    }

    public static string Combine(params string[] parts) =>
        string.Join('/', parts.Where(p => !string.IsNullOrEmpty(p)).Select(p => p.Trim('/')));
}

/// <summary>Запуск rclone с настройками только из папки данных службы (как для хранилища в облаке).</summary>
internal static class RcloneCli
{
    public static ProcessStartInfo StartInfo(string rclone, string configFile, IEnumerable<string> args,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var psi = new ProcessStartInfo(rclone);
        foreach (var a in args) psi.ArgumentList.Add(a);
        foreach (var key in psi.Environment.Keys.Where(k => k.StartsWith("RCLONE_", StringComparison.OrdinalIgnoreCase)).ToList())
            psi.Environment.Remove(key);
        psi.Environment["RCLONE_CONFIG"] = configFile;
        if (environment is not null)
            foreach (var (k, v) in environment)
                psi.Environment[k] = v;
        return psi;
    }

    public static async Task<(int Code, List<string> Stdout, List<string> Stderr)> RunAsync(ProcessStartInfo psi, CancellationToken ct)
    {
        var stdout = new List<string>();
        var stderr = new List<string>();
        var code = await ProcessRunner.RunAsync(psi,
            l =>
            {
                lock (stdout) stdout.Add(l);
            },
            l =>
            {
                lock (stderr) stderr.Add(l);
            }, ct).ConfigureAwait(false);
        return (code, stdout, stderr);
    }

    /// <summary>Понятная строка ошибки из вывода rclone: последняя строка ERROR/Failed без даты.</summary>
    public static string ErrorText(IEnumerable<string> stderr, int code)
    {
        var lines = stderr.Select(Strip).Where(l => l.Length > 0 && !IsNoConfigNotice(l)).ToList();
        var line = lines.LastOrDefault(l => l.StartsWith("ERROR", StringComparison.Ordinal) || l.StartsWith("Failed", StringComparison.Ordinal)
                                            || l.StartsWith("CRITICAL", StringComparison.Ordinal))
                   ?? lines.LastOrDefault();
        return line is null ? $"rclone завершился с кодом {code}" : Fmt.Truncate(line, 400);
    }

    // «NOTICE: Config file "…\rclone.conf" not found - using defaults» — не причина ошибки: местам FTP/SFTP файл не нужен.
    private static bool IsNoConfigNotice(string line) =>
        line.StartsWith("NOTICE: Config file", StringComparison.Ordinal) && line.Contains("not found", StringComparison.Ordinal);

    // «2026/12/12 10:25:00 ERROR : file: text» → «ERROR : file: text»
    private static string Strip(string line)
    {
        line = line.Trim();
        return line.Length > 20 && line[4] == '/' && line[7] == '/' && line[10] == ' ' && line[13] == ':' ? line[20..].Trim() : line;
    }
}
