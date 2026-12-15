using System.Diagnostics;
using System.Text.RegularExpressions;
using MyBackup.Core.Util;

namespace MyBackup.Core.Restic;

/// <summary>Облако, подключённое в rclone.conf.</summary>
public sealed record RcloneRemote(string Name, string Type);

/// <summary>
/// Облако из rclone.conf для показа человеку: завершён ли вход, подключён ли Google Диск общим ключом rclone
/// и какой командой подключить заново.
/// </summary>
public sealed record RcloneRemoteState(string Name, string Type, bool SignedIn, bool SharedGoogleKey, string Command);

/// <summary>Хранилище restic в облаке: папка (MyBackup/сервер) и как её показать человеку.</summary>
public sealed record CloudRepository(string Folder, string Label);

/// <summary>Облако, которое умеет подключать команда MyBackup.exe cloud.</summary>
public sealed record CloudKind(string Key, string RcloneType, string DefaultName, string Title, IReadOnlyList<string> Options);

/// <summary>
/// Хранилище в облачном диске (Google Диск, OneDrive и др.): restic работает через rclone
/// (адрес вида rclone:gdrive:MyBackup). Настройки rclone с токенами облака лежат в папке данных MyBackup,
/// доступной только SYSTEM и администраторам.
/// </summary>
public static partial class Rclone
{
    public const string Prefix = "rclone:";

    public static readonly IReadOnlyList<CloudKind> Clouds =
    [
        // drive.file — доступ только к файлам, созданным самим rclone: остальное содержимое Диска ему не видно.
        new("gdrive", "drive", "gdrive", "Google Диск", ["scope=drive.file"]),
        new("onedrive", "onedrive", "onedrive", "OneDrive", []),
    ];

    public static CloudKind? FindCloud(string key) =>
        Clouds.FirstOrDefault(c => c.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
        ?? (key.Equals("google", StringComparison.OrdinalIgnoreCase) ? Clouds[0] : null);

    public static bool IsRcloneRepository(string? repository) =>
        repository?.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// Только «rclone:имя:путь» с именем облака из rclone.conf. Строки вида «rclone::sftp,ssh=…:» rclone понимает
    /// как облако «на лету» с параметрами — через них можно запустить любую программу, поэтому запрещены.
    /// </summary>
    public static bool IsSafeRepository(string repository) => SafeRepository().IsMatch(repository);

    public static string? RemoteName(string repository)
    {
        var m = SafeRepository().Match(repository);
        return m.Success ? m.Groups["name"].Value : null;
    }

    public static bool IsValidRemoteName(string name) => RemoteNamePattern().IsMatch(name);

    /// <summary>
    /// Состояние облака из rclone.conf: завершён ли вход (есть токен — для Google Диска и OneDrive) и подключён ли
    /// Google Диск общим ключом rclone. Сами токены и ключи наружу не отдаются. Облака нет — null.
    /// </summary>
    public static RcloneRemoteState? RemoteState(string configFile, string remote)
    {
        var r = ListRemotes(configFile).FirstOrDefault(x => x.Name.Equals(remote, StringComparison.OrdinalIgnoreCase));
        if (r is null) return null;
        // rclone записывает [имя] в rclone.conf с первого шага настройки — прерванная настройка оставляет облако без входа.
        var needsToken = Clouds.Any(c => c.RcloneType == r.Type);
        var signedIn = !needsToken || !string.IsNullOrEmpty(RemoteOption(configFile, r.Name, "token"));
        var sharedKey = r.Type == "drive" && string.IsNullOrEmpty(RemoteOption(configFile, r.Name, "client_id"));
        return new RcloneRemoteState(r.Name, r.Type, signedIn, sharedKey, ConnectCommand(r.Name, r.Type));
    }

    /// <summary>Команда подключения облака: MyBackup.exe cloud gdrive [имя].</summary>
    public static string ConnectCommand(string remote, string? type)
    {
        var cloud = Clouds.FirstOrDefault(c => c.RcloneType == type);
        if (cloud is null) return $"MyBackup.exe rclone config reconnect {remote}:";
        return remote.Equals(cloud.DefaultName, StringComparison.OrdinalIgnoreCase)
            ? $"MyBackup.exe cloud {cloud.Key}"
            : $"MyBackup.exe cloud {cloud.Key} {remote}";
    }

    /// <summary>Почему restic не откроет хранилище в этом облаке — по rclone.conf, без обращения к облаку; null — препятствий не видно.</summary>
    public static string? RemoteProblem(string configFile, string remote)
    {
        var state = RemoteState(configFile, remote);
        if (state is null)
            return $"Облако «{remote}» не подключено — на сервере от имени администратора выполните MyBackup.exe cloud gdrive (или cloud onedrive)";
        return state.SignedIn
            ? null
            : $"Вход в облако «{remote}» не завершён — на сервере от имени администратора выполните {state.Command}";
    }

    /// <summary>
    /// Строка-уведомление rclone в выводе restic («rclone: … NOTICE: …»): про общий ключ Google, отсутствующий
    /// rclone.conf и т. п. — не причина ошибки, в сообщение об ошибке не попадает.
    /// </summary>
    public static bool IsNotice(string line) =>
        (line.Contains(" NOTICE: ", StringComparison.Ordinal) && line.TrimStart().StartsWith("rclone:", StringComparison.Ordinal))
        || IsNoConfigNotice(line);

    /// <summary>Инструкция «Свой ключ Google» в README.</summary>
    public const string OwnGoogleKeyHelp = "https://github.com/KSV83UA/MyBackup#свой-ключ-google";

    /// <summary>
    /// «NOTICE: Config file "…\rclone.conf" not found - using defaults»: rclone пишет это, пока файла настроек нет
    /// (первое подключение облака, места FTP/SFTP) — не ошибка и не причина ошибки.
    /// </summary>
    public static bool IsNoConfigNotice(string line) =>
        line.Contains("NOTICE: Config file", StringComparison.Ordinal) && line.Contains("not found", StringComparison.Ordinal);

    /// <summary>ID клиента Google: 123456-abc….apps.googleusercontent.com — чтобы не перепутать с секретом.</summary>
    public static bool LooksLikeGoogleClientId(string id)
    {
        id = id.Trim();
        return id.EndsWith(".apps.googleusercontent.com", StringComparison.OrdinalIgnoreCase)
               && id.Length > ".apps.googleusercontent.com".Length && !id.Any(char.IsWhiteSpace);
    }

    /// <summary>Папка в облаке: MyBackup/название сервера — несколько серверов в одном облаке не смешиваются.</summary>
    public static string DefaultFolder(string serverName) => "MyBackup/" + serverName;

    public static string DefaultRepository(string remote, string serverName) => $"{Prefix}{remote}:{DefaultFolder(serverName)}";

    /// <summary>Облака из rclone.conf (секции [имя] со строкой type = …); токены не читаются.</summary>
    public static IReadOnlyList<RcloneRemote> ListRemotes(string configFile)
    {
        if (!File.Exists(configFile)) return [];
        var result = new List<RcloneRemote>();
        string? section = null;
        foreach (var raw in File.ReadLines(configFile))
        {
            var line = raw.Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line[1..^1].Trim();
                continue;
            }

            var eq = line.IndexOf('=');
            if (section is not null && eq > 0 && line[..eq].Trim().Equals("type", StringComparison.OrdinalIgnoreCase))
            {
                result.Add(new RcloneRemote(section, line[(eq + 1)..].Trim()));
                section = null;
            }
        }

        return result;
    }

    /// <summary>Параметр облака из rclone.conf (например, client_id); токены этим не читаются — только указанный ключ.</summary>
    public static string? RemoteOption(string configFile, string remote, string key)
    {
        if (!File.Exists(configFile)) return null;
        string? section = null;
        foreach (var raw in File.ReadLines(configFile))
        {
            var line = raw.Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line[1..^1].Trim();
                continue;
            }

            var eq = line.IndexOf('=');
            if (eq > 0 && section?.Equals(remote, StringComparison.OrdinalIgnoreCase) == true
                       && line[..eq].Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
                return line[(eq + 1)..].Trim();
        }

        return null;
    }

    /// <summary>
    /// Хранилища restic в папке MyBackup облака (признак — файл config): MyBackup/сервер — по одному на сервер,
    /// и сама MyBackup — так хранил копии первый сервер до версии 0.2.6. Папки нет — пустой список.
    /// </summary>
    public static async Task<IReadOnlyList<CloudRepository>> FindRepositoriesAsync(string rclone, string configFile, string remote,
        CancellationToken ct, string baseFolder = "MyBackup")
    {
        var psi = new ProcessStartInfo(rclone);
        foreach (var a in new[] { "lsf", $"{remote}:{baseFolder}", "--max-depth", "2", "--files-only", "--include", "config" })
            psi.ArgumentList.Add(a);
        foreach (var key in psi.Environment.Keys.Where(k => k.StartsWith("RCLONE_", StringComparison.OrdinalIgnoreCase)).ToList())
            psi.Environment.Remove(key);
        psi.Environment["RCLONE_CONFIG"] = configFile;

        var lines = new List<string>();
        var errors = new List<string>();
        var code = await ProcessRunner.RunAsync(psi, lines.Add, l => errors.Add(l), ct).ConfigureAwait(false);
        if (code == 3) return []; // rclone: папка не найдена
        if (code != 0)
            throw new InvalidOperationException(errors.LastOrDefault(e => e.Trim().Length > 0)?.Trim() ?? $"rclone завершился с кодом {code}");
        return ParseRepositoryList(baseFolder, lines);
    }

    /// <summary>Вывод rclone lsf: «config» — хранилище в самой папке, «Сервер/config» — в папке сервера.</summary>
    public static IReadOnlyList<CloudRepository> ParseRepositoryList(string baseFolder, IEnumerable<string> lines)
    {
        var result = new List<CloudRepository>();
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line == "config") result.Add(new CloudRepository(baseFolder, baseFolder));
            else if (line.EndsWith("/config", StringComparison.Ordinal) && line.Count(c => c == '/') == 1)
            {
                var name = line[..^"/config".Length];
                result.Add(new CloudRepository($"{baseFolder}/{name}", name));
            }
        }

        return result.OrderBy(r => r.Folder == baseFolder ? 1 : 0).ThenBy(r => r.Label, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>
    /// Первая команда пошаговой настройки (дальше — <see cref="RcloneConfigurator"/>):
    /// новое облако — create; подключённый OneDrive — заново выбрать хранилище без повторного входа;
    /// relogin (и Google Диск) — войти заново.
    /// </summary>
    public static IReadOnlyList<string> ConnectArguments(CloudKind cloud, string name, bool exists, bool relogin = false,
        IReadOnlyList<string>? extra = null)
    {
        extra ??= [];
        if (!exists) return ["config", "create", name, cloud.RcloneType, .. cloud.Options, .. extra];
        if (cloud.Key == "onedrive" && !relogin) return ["config", "update", name, "config_refresh_token=false", .. extra];
        return ["config", "update", name, .. extra];
    }

    [GeneratedRegex(@"^rclone:(?<name>[A-Za-z0-9_][A-Za-z0-9_.\-]*):(?!-)", RegexOptions.IgnoreCase)]
    private static partial Regex SafeRepository();

    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9_.\-]*$")]
    private static partial Regex RemoteNamePattern();
}
