using System.Text.RegularExpressions;

namespace MyBackup.Core.Restic;

/// <summary>Облако, подключённое в rclone.conf.</summary>
public sealed record RcloneRemote(string Name, string Type);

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
