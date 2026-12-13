using System.Text.RegularExpressions;

namespace MyBackup.Core.Copies;

/// <summary>
/// Исключения для архива zip — как --iexclude у restic: без учёта регистра; маска без «\» относится к имени
/// файла или папки на любом уровне («*.tmp», «1Cv8FTxt*»), полный путь («C:\Users\ivanov\AppData») — к этой
/// папке, путь без диска («AppData\Local\Temp») — к такой цепочке папок где угодно.
/// </summary>
public sealed class ExcludeMatcher
{
    private readonly List<Regex> _names = [];
    private readonly List<Regex> _full = [];
    private readonly List<Regex> _tails = [];

    public ExcludeMatcher(IEnumerable<string> patterns)
    {
        foreach (var raw in patterns)
        {
            var p = raw.Trim().Replace('/', '\\').TrimEnd('\\');
            if (p.Length == 0) continue;
            if (!p.Contains('\\')) _names.Add(ToRegex(p, "^", "$"));
            else if (Path.IsPathFullyQualified(p)) _full.Add(ToRegex(p, "^", "$"));
            else _tails.Add(ToRegex(p.TrimStart('\\'), @"(^|\\)", "$"));
        }
    }

    public bool IsEmpty => _names.Count + _full.Count + _tails.Count == 0;

    /// <summary>Исключён ли файл или папка (по исходному пути, не по пути в теневой копии).</summary>
    public bool IsExcluded(string fullPath)
    {
        var path = fullPath.TrimEnd('\\');
        var name = Path.GetFileName(path);
        return _names.Any(r => r.IsMatch(name)) || _full.Any(r => r.IsMatch(path)) || _tails.Any(r => r.IsMatch(path));
    }

    private static Regex ToRegex(string glob, string prefix, string suffix)
    {
        var body = Regex.Escape(glob)
            .Replace(@"\*\*", "\u0001")
            .Replace(@"\*", @"[^\\]*")
            .Replace(@"\?", @"[^\\]")
            .Replace("\u0001", ".*");
        return new Regex(prefix + body + suffix, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
