using System.Management;
using Microsoft.Extensions.Logging;

namespace MyBackup.Core.Copies;

/// <summary>
/// Собственные теневые копии (VSS) дисков — для копий обычными файлами: база 1С и открытые файлы читаются
/// в согласованном виде, как на момент создания снимка. restic делает свой снимок отдельно.
/// Нужны права администратора; снимки удаляются по Dispose.
/// </summary>
public sealed class ShadowCopySet : IDisposable
{
    private readonly Dictionary<string, (string Id, string Device)> _volumes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ILogger _logger;

    private ShadowCopySet(ILogger logger) => _logger = logger;

    /// <summary>Снимки всех локальных дисков, на которых лежат пути. Сетевые пути читаются как есть.</summary>
    public static ShadowCopySet Create(IEnumerable<string> paths, ILogger logger)
    {
        var set = new ShadowCopySet(logger);
        try
        {
            foreach (var volume in paths.Select(VolumeOf).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
                set._volumes[volume] = CreateShadow(volume);
            return set;
        }
        catch
        {
            set.Dispose();
            throw;
        }
    }

    /// <summary>«D:\1C\Buh» → «\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy7\1C\Buh».</summary>
    public string Map(string path)
    {
        var volume = VolumeOf(path);
        return volume is not null && _volumes.TryGetValue(volume, out var s)
            ? s.Device + "\\" + Path.GetFullPath(path)[volume.Length..]
            : path;
    }

    public int Count => _volumes.Count;

    /// <summary>«D:\…» → «D:\»; сетевой путь — null.</summary>
    internal static string? VolumeOf(string path)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(path));
        return root is { Length: 3 } && root[1] == ':' ? root.ToUpperInvariant() : null;
    }

    private static (string Id, string Device) CreateShadow(string volume)
    {
        using var shadowClass = new ManagementClass(@"\\.\root\cimv2", "Win32_ShadowCopy", null);
        using var input = shadowClass.GetMethodParameters("Create");
        input["Volume"] = volume;
        input["Context"] = "ClientAccessible";
        using var output = shadowClass.InvokeMethod("Create", input, null);
        var code = Convert.ToUInt32(output["ReturnValue"]);
        if (code != 0) throw new InvalidOperationException($"теневая копия диска {volume} не создана: {Describe(code)} (код {code})");
        var id = (string)output["ShadowID"];

        using var searcher = new ManagementObjectSearcher(@"\\.\root\cimv2", $"SELECT DeviceObject FROM Win32_ShadowCopy WHERE ID = '{id}'");
        using var found = searcher.Get();
        var device = found.Cast<ManagementObject>().Select(o => (string)o["DeviceObject"]).FirstOrDefault()
                     ?? throw new InvalidOperationException($"теневая копия диска {volume} создана, но не найдена");
        return (id, device);
    }

    private static string Describe(uint code) => code switch
    {
        1 => "нет прав (нужны права администратора)",
        2 => "неверный параметр",
        3 => "диск не найден",
        4 => "диск не поддерживает теневые копии",
        5 => "этот вид теневых копий не поддерживается",
        6 => "недостаточно места для теневой копии",
        7 => "диск занят",
        8 => "достигнут предел числа теневых копий",
        9 => "уже идёт другая операция с теневыми копиями",
        10 => "поставщик теневых копий отказал",
        11 => "поставщик теневых копий не зарегистрирован",
        12 => "сбой поставщика теневых копий",
        _ => "неизвестная ошибка",
    };

    public void Dispose()
    {
        foreach (var (volume, s) in _volumes)
        {
            try
            {
                using var searcher = new ManagementObjectSearcher(@"\\.\root\cimv2", $"SELECT * FROM Win32_ShadowCopy WHERE ID = '{s.Id}'");
                using var found = searcher.Get();
                foreach (var o in found.Cast<ManagementObject>())
                    using (o)
                        o.Delete();
            }
            catch (Exception e) when (e is ManagementException or System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
            {
                _logger.LogWarning("Теневая копия диска {Volume} ({Id}) не удалена: {Error}", volume, s.Id, e.Message);
            }
        }

        _volumes.Clear();
    }
}
