using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.Win32;
using MyBackup.Core.Config;
using MyBackup.Core.Sources;
using MyBackup.Core.Util;

namespace MyBackup.Core.Watch;

/// <summary>База на сервере, которую не копирует ни одна задача.</summary>
public sealed record WatchItem
{
    public const string OneC = "oneC";
    public const string MsSql = "msSql";
    public const string PostgreSql = "postgreSql";

    /// <summary>Ключ для «не напоминать»: папка базы 1С, «sql:сервер/база», «pg:сервер:порт/база».</summary>
    public required string Key { get; init; }

    /// <summary><see cref="OneC"/>, <see cref="MsSql"/> или <see cref="PostgreSql"/>.</summary>
    public required string Kind { get; init; }

    public required string Name { get; init; }

    /// <summary>Папка базы 1С или сервер SQL.</summary>
    public required string Where { get; init; }

    public long? SizeBytes { get; init; }

    /// <summary>У кого база в списке баз 1С.</summary>
    public IReadOnlyList<string> Users { get; init; } = [];

    /// <summary>Например, «есть в задаче «Ночная», но задача выключена».</summary>
    public string? Note { get; init; }

    /// <summary>Когда база впервые найдена без копии.</summary>
    public DateTimeOffset FirstSeen { get; init; }

    /// <summary>Строка для журнала и консоли.</summary>
    public string Describe()
    {
        var sb = new StringBuilder(Kind switch { MsSql => "SQL ", PostgreSql => "PostgreSQL ", _ => "1С " });
        sb.Append(Kind == OneC ? $"«{Name}» — {Where}" : $"{Name} на {Where}");
        if (SizeBytes is { } size) sb.Append(", ").Append(Fmt.Size(size));
        if (Users.Count > 0) sb.Append(" (в списке у: ").Append(string.Join(", ", Users)).Append(')');
        if (Note is not null) sb.Append(" — ").Append(Note);
        return sb.ToString();
    }
}

/// <param name="Checked">что проверено — для показа («MS SQL .: баз 12»)</param>
/// <param name="Errors">что проверить не удалось</param>
public sealed record WatchResult(
    DateTimeOffset CheckedAt,
    IReadOnlyList<WatchItem> Items,
    IReadOnlyList<string> Checked,
    IReadOnlyList<string> Errors);

/// <summary>Откуда проверка берёт базы. В тестах подменяется.</summary>
public sealed class WatchProbes
{
    public Func<IReadOnlyList<OneCBaseInfo>> UserLists { get; init; } =
        () => OneCBaseDiscovery.FromUserLists(ProfileDiscovery.Discover([]));

    /// <summary>Папки с 1Cv8.1CD внутри папки (папка, глубина).</summary>
    public Func<string, int, IReadOnlyList<OneCBaseInfo>> ScanFolder { get; init; } =
        (root, depth) => OneCBaseDiscovery.ScanFolder(root, depth, TimeSpan.FromSeconds(30));

    /// <summary>Папки профилей, которые копирует источник «Профили пользователей».</summary>
    public Func<UserProfilesSourceConfig, IReadOnlyList<string>> ProfileFolders { get; init; } =
        c => UserProfilesSource.ResolvePaths(c, ProfileDiscovery.Discover(c.ExcludeUsers), KnownFolders.ReadShellFolder).Paths;

    /// <summary>Экземпляры MS SQL на этом сервере: «.» или «.\ИМЯ».</summary>
    public Func<IReadOnlyList<string>> LocalSqlInstances { get; init; } = SqlInstances.Local;

    public Func<string, CancellationToken, Task<IReadOnlyList<SqlDatabaseInfo>>> MsSqlDatabases { get; init; } =
        async (cs, ct) => (await MsSqlSource.ListDatabasesAsync(cs, ct).ConfigureAwait(false)).Databases;

    public Func<PostgreSqlSourceConfig, CancellationToken, Task<IReadOnlyList<string>>> PostgresDatabases { get; init; } =
        async (c, ct) => await PostgreSqlSource.ListDatabasesAsync(c, ct).ConfigureAwait(false);
}

/// <summary>
/// Поиск баз, которые не копирует ни одна задача: файловые базы 1С (списки баз пользователей, папки рядом
/// с уже копируемыми базами, папки из настроек) и базы MS SQL и PostgreSQL. Базы, исключённые в источнике,
/// и базы из списка «не напоминать» не показываются.
/// </summary>
public sealed class BaseWatch(WatchProbes? probes = null)
{
    /// <summary>Глубина поиска в папках из настроек: D:\ → D:\1С\Организация\База.</summary>
    internal const int FolderDepth = 4;

    /// <summary>Глубина поиска рядом с известными базами: D:\1С\Бух → D:\1С\*\*.</summary>
    internal const int NeighbourDepth = 2;

    private readonly WatchProbes _p = probes ?? new WatchProbes();

    public async Task<WatchResult> FindAsync(AppConfig cfg, CancellationToken ct)
    {
        var items = new List<WatchItem>();
        var checkedList = new List<string>();
        var errors = new List<string>();
        var ignore = new IgnoreList(cfg.Watch.Ignore);

        await Task.Run(() => FindOneC(cfg, ignore, items, checkedList, errors), ct).ConfigureAwait(false);
        await FindMsSqlAsync(cfg, ignore, items, checkedList, errors, ct).ConfigureAwait(false);
        await FindPostgresAsync(cfg, ignore, items, checkedList, errors, ct).ConfigureAwait(false);
        return new WatchResult(DateTimeOffset.Now, items, checkedList, errors);
    }

    // ---------- 1С ----------

    private void FindOneC(AppConfig cfg, IgnoreList ignore, List<WatchItem> items, List<string> checkedList, List<string> errors)
    {
        var found = new Dictionary<string, OneCBaseInfo>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var fromLists = _p.UserLists().Where(b => b.Kind == "file" && b.Exists && b.Path is not null).ToList();
            foreach (var b in fromLists)
                if (WatchPaths.TryNormalize(b.Path) is { } path) found.TryAdd(path, b);
            checkedList.Add($"списки баз 1С пользователей: файловых баз {fromLists.Count}");
        }
        catch (Exception e)
        {
            errors.Add("Списки баз 1С пользователей: " + OneLine(e.Message));
        }

        var scanned = new List<string>();
        foreach (var (root, depth, configured) in ScanRoots(cfg, found.Keys))
        {
            if (ignore.MatchesFolder(root)) continue;
            if (!Directory.Exists(root))
            {
                if (configured) errors.Add($"Папка {root} не найдена");
                continue;
            }

            try
            {
                foreach (var b in _p.ScanFolder(root, depth))
                    if (b.Exists && WatchPaths.TryNormalize(b.Path) is { } path) found.TryAdd(path, b);
                scanned.Add(root);
            }
            catch (Exception e)
            {
                errors.Add($"Папка {root}: {OneLine(e.Message)}");
            }
        }

        if (scanned.Count > 0) checkedList.Add("папки с базами 1С: " + string.Join(", ", scanned));

        var coverage = OneCCoverage.Build(cfg, _p.ProfileFolders, errors);
        foreach (var (path, b) in found.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (ignore.MatchesFolder(path)) continue;
            var (covered, note) = coverage.Check(path);
            if (covered) continue;
            items.Add(new WatchItem
            {
                Key = path, Kind = WatchItem.OneC, Name = b.Name, Where = path, SizeBytes = b.SizeBytes, Users = b.Users, Note = note,
            });
        }
    }

    /// <summary>
    /// Где искать базы на диске: папки из настроек (глубже) и папки, в которых уже лежат известные базы
    /// (из задач и списков пользователей) — новая база обычно появляется рядом со старыми.
    /// </summary>
    internal static List<(string Root, int Depth, bool Configured)> ScanRoots(AppConfig cfg, IEnumerable<string> knownBases)
    {
        var roots = new Dictionary<string, (int Depth, bool Configured)>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in cfg.Watch.Folders)
            if (WatchPaths.TryNormalize(folder) is { } root)
                roots[root] = (FolderDepth, true);

        var bases = cfg.Jobs.SelectMany(j => j.Sources).SelectMany(s => s switch
            {
                FileBase1CSourceConfig f => new[] { f.Path },
                OneCDumpSourceConfig { FilePath: { } p } => new[] { p },
                _ => Array.Empty<string>(),
            })
            .Concat(knownBases);
        foreach (var b in bases)
        {
            if (WatchPaths.TryNormalize(b) is not { } path || SystemInfo.IsNetworkPath(path)) continue;
            if (Path.GetDirectoryName(path) is not { } parentRaw || WatchPaths.TryNormalize(parentRaw) is not { } parent) continue;
            roots.TryAdd(parent, (NeighbourDepth, false));
        }

        return roots.Select(r => (r.Key, r.Value.Depth, r.Value.Configured)).ToList();
    }

    // ---------- MS SQL ----------

    private sealed record SqlSourceRef(JobConfig Job, MsSqlSourceConfig Source, string Server)
    {
        public bool Active => Job.Enabled && Source.Enabled;
    }

    private async Task FindMsSqlAsync(AppConfig cfg, IgnoreList ignore, List<WatchItem> items, List<string> checkedList,
        List<string> errors, CancellationToken ct)
    {
        var sources = new List<SqlSourceRef>();
        foreach (var job in cfg.Jobs.Where(j => !j.IsSync))
        foreach (var s in job.Sources.OfType<MsSqlSourceConfig>())
        {
            if (SqlServerOf(s.ConnectionString) is { } server) sources.Add(new SqlSourceRef(job, s, server));
            else errors.Add($"MS SQL в задаче «{job.Name}»: не удалось разобрать строку подключения");
        }

        // Строка подключения — из включённого источника, если есть; иначе — экземпляр на этом сервере.
        var servers = new Dictionary<string, (string Display, string ConnectionString)>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in sources.OrderByDescending(x => x.Active))
            servers.TryAdd(s.Server, (DataSource(s.Source.ConnectionString) ?? s.Server, s.Source.ConnectionString));
        if (cfg.Watch.LocalSql)
        {
            try
            {
                foreach (var instance in _p.LocalSqlInstances())
                    servers.TryAdd(NormalizeSqlServer(instance), (instance, SqlInstances.ConnectionString(instance)));
            }
            catch (Exception e)
            {
                errors.Add("Экземпляры MS SQL на этом сервере: " + OneLine(e.Message));
            }
        }

        foreach (var (server, (display, connectionString)) in servers)
        {
            IReadOnlyList<SqlDatabaseInfo> databases;
            try
            {
                databases = await _p.MsSqlDatabases(connectionString, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                errors.Add($"MS SQL {display}: {OneLine(e.Message)}");
                continue;
            }

            checkedList.Add($"MS SQL {display}: баз {databases.Count}");
            var onServer = sources.Where(s => s.Server.Equals(server, StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var db in databases.Where(d => d.State.Equals("ONLINE", StringComparison.OrdinalIgnoreCase)))
            {
                var key = $"sql:{server}/{db.Name}";
                if (ignore.MatchesKey(key)) continue;
                // Исключена в источнике — значит, её видели и решили не копировать.
                if (onServer.Any(s => s.Source.ExcludeDatabases.Contains(db.Name, StringComparer.OrdinalIgnoreCase))) continue;

                bool Copies(MsSqlSourceConfig s) =>
                    s.Databases.Contains("*") || s.Databases.Contains(db.Name, StringComparer.OrdinalIgnoreCase);
                if (onServer.Any(s => s.Active && Copies(s.Source))) continue;
                var off = onServer.FirstOrDefault(s => Copies(s.Source));
                items.Add(new WatchItem
                {
                    Key = key, Kind = WatchItem.MsSql, Name = db.Name, Where = display, SizeBytes = db.SizeBytes,
                    Note = off is null ? null : NoteFor(off.Job, off.Source),
                });
            }
        }
    }

    /// <summary>Сервер из строки подключения (для сравнения); null — строку не разобрать или не расшифровать.</summary>
    internal static string? SqlServerOf(string connectionString) =>
        DataSource(connectionString) is { } ds ? NormalizeSqlServer(ds) : null;

    private static string? DataSource(string connectionString)
    {
        try
        {
            var ds = new SqlConnectionStringBuilder(Secrets.Reveal(connectionString)).DataSource;
            return string.IsNullOrWhiteSpace(ds) ? null : ds.Trim();
        }
        catch (Exception e) when (e is ArgumentException or FormatException or KeyNotFoundException or ConfigException)
        {
            return null;
        }
    }

    /// <summary>«(local)», «localhost», «tcp:имя_сервера,1433» и «.» — один и тот же сервер; регистр не важен.</summary>
    public static string NormalizeSqlServer(string dataSource)
    {
        var s = dataSource.Trim();
        foreach (var prefix in new[] { "tcp:", "np:", "lpc:", "admin:" })
        {
            if (!s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            s = s[prefix.Length..];
            break;
        }

        var port = "";
        var comma = s.IndexOf(',');
        if (comma >= 0)
        {
            port = s[(comma + 1)..].Trim();
            s = s[..comma];
            if (port == "1433") port = "";
        }

        var slash = s.IndexOf('\\');
        var host = (slash < 0 ? s : s[..slash]).Trim().ToLowerInvariant();
        var instance = slash < 0 ? "" : s[(slash + 1)..].Trim().ToLowerInvariant();
        if (host is "." or "(local)" or "localhost" or "127.0.0.1" or "::1" ||
            host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase))
            host = ".";

        var result = instance.Length > 0 ? host + "\\" + instance : host;
        return port.Length > 0 ? result + "," + port : result;
    }

    // ---------- PostgreSQL ----------

    private sealed record PgSourceRef(JobConfig Job, PostgreSqlSourceConfig Source, string Server)
    {
        public bool Active => Job.Enabled && Source.Enabled;
    }

    private async Task FindPostgresAsync(AppConfig cfg, IgnoreList ignore, List<WatchItem> items, List<string> checkedList,
        List<string> errors, CancellationToken ct)
    {
        var sources = cfg.Jobs.Where(j => !j.IsSync)
            .SelectMany(j => j.Sources.OfType<PostgreSqlSourceConfig>().Select(s => new PgSourceRef(j, s, PgServer(s))))
            .ToList();
        foreach (var group in sources.GroupBy(s => s.Server, StringComparer.OrdinalIgnoreCase))
        {
            // «Все базы» во включённом источнике: новые базы копируются сами, проверять нечего.
            if (group.Any(s => s.Active && s.Source.Databases.Contains("*")))
            {
                checkedList.Add($"PostgreSQL {group.Key}: копируются все базы");
                continue;
            }

            IReadOnlyList<string> databases;
            try
            {
                databases = await _p.PostgresDatabases(group.OrderByDescending(s => s.Active).First().Source, ct).ConfigureAwait(false);
            }
            catch (FileNotFoundException)
            {
                errors.Add($"PostgreSQL {group.Key}: рядом с pg_dump нет psql.exe — список баз не получить");
                continue;
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                errors.Add($"PostgreSQL {group.Key}: {OneLine(e.Message)}");
                continue;
            }

            checkedList.Add($"PostgreSQL {group.Key}: баз {databases.Count}");
            foreach (var db in databases)
            {
                var key = $"pg:{group.Key}/{db}";
                if (ignore.MatchesKey(key)) continue;
                if (group.Any(s => s.Source.ExcludeDatabases.Contains(db))) continue;

                bool Copies(PostgreSqlSourceConfig s) => s.Databases.Contains("*") || s.Databases.Contains(db);
                if (group.Any(s => s.Active && Copies(s.Source))) continue;
                var off = group.FirstOrDefault(s => Copies(s.Source));
                items.Add(new WatchItem
                {
                    Key = key, Kind = WatchItem.PostgreSql, Name = db, Where = group.Key,
                    Note = off is null ? null : NoteFor(off.Job, off.Source),
                });
            }
        }
    }

    internal static string PgServer(PostgreSqlSourceConfig s)
    {
        var host = s.Host.Trim().ToLowerInvariant();
        if (host is "" or "." or "127.0.0.1" or "::1") host = "localhost";
        return $"{host}:{s.Port}";
    }

    // ---------- добавить в задачу ----------

    /// <summary>
    /// Добавляет найденную базу в задачу копирования (в настройках <paramref name="cfg"/>, без сохранения).
    /// База 1С — новым источником; база SQL — в включённый источник того же сервера или новым источником
    /// с той же строкой подключения. Возвращает, что сделано; при невозможности — InvalidOperationException.
    /// </summary>
    public static string AddToJob(AppConfig cfg, JobConfig job, WatchItem item)
    {
        if (job.IsSync) throw new InvalidOperationException("это задача синхронизации папки — выберите задачу копирования");
        switch (item.Kind)
        {
            case WatchItem.OneC:
            {
                var name = UniqueName(job, item.Name);
                job.Sources.Add(new FileBase1CSourceConfig { Name = name, Path = item.Where });
                return $"база 1С «{name}» добавлена в задачу «{job.Name}»";
            }

            case WatchItem.MsSql:
            {
                var server = ServerFromKey(item.Key, "sql:");
                var existing = job.Sources.OfType<MsSqlSourceConfig>()
                    .FirstOrDefault(s => s.Enabled && SqlServerOf(s.ConnectionString) == server);
                if (existing is not null)
                {
                    AddDatabase(existing.Databases, existing.ExcludeDatabases, item.Name, StringComparer.OrdinalIgnoreCase);
                    return $"база SQL {item.Name} добавлена в источник «{existing.EffectiveName}» задачи «{job.Name}»";
                }

                var template = cfg.Jobs.SelectMany(j => j.Sources.OfType<MsSqlSourceConfig>())
                    .OrderByDescending(s => s.Enabled)
                    .FirstOrDefault(s => SqlServerOf(s.ConnectionString) == server);
                var connectionString = template?.ConnectionString
                                       ?? (server.StartsWith('.') ? SqlInstances.ConnectionString(item.Where)
                                           : throw new InvalidOperationException($"нет строки подключения к серверу {item.Where}"));
                job.Sources.Add(new MsSqlSourceConfig
                {
                    ConnectionString = connectionString, Databases = [item.Name],
                    BackupDirectory = template?.BackupDirectory, Verify = template?.Verify ?? true,
                    ReserveFreeSpaceMiB = template?.ReserveFreeSpaceMiB ?? 1024,
                });
                return $"база SQL {item.Name} добавлена в задачу «{job.Name}»";
            }

            case WatchItem.PostgreSql:
            {
                var server = ServerFromKey(item.Key, "pg:");
                var existing = job.Sources.OfType<PostgreSqlSourceConfig>()
                    .FirstOrDefault(s => s.Enabled && PgServer(s).Equals(server, StringComparison.OrdinalIgnoreCase));
                if (existing is not null)
                {
                    AddDatabase(existing.Databases, existing.ExcludeDatabases, item.Name, StringComparer.Ordinal);
                    return $"база PostgreSQL {item.Name} добавлена в источник «{existing.EffectiveName}» задачи «{job.Name}»";
                }

                var template = cfg.Jobs.SelectMany(j => j.Sources.OfType<PostgreSqlSourceConfig>())
                                   .OrderByDescending(s => s.Enabled)
                                   .FirstOrDefault(s => PgServer(s).Equals(server, StringComparison.OrdinalIgnoreCase))
                               ?? throw new InvalidOperationException($"нет настроек подключения к PostgreSQL {item.Where}");
                job.Sources.Add(new PostgreSqlSourceConfig
                {
                    PgDumpPath = template.PgDumpPath, Host = template.Host, Port = template.Port, User = template.User,
                    Password = template.Password, Databases = [item.Name], ExcludeDatabases = [],
                });
                return $"база PostgreSQL {item.Name} добавлена в задачу «{job.Name}»";
            }

            default:
                throw new InvalidOperationException("неизвестный вид базы");
        }
    }

    private static void AddDatabase(List<string> databases, List<string> exclude, string name, StringComparer comparer)
    {
        if (databases.Contains("*")) exclude.RemoveAll(x => comparer.Equals(x, name));
        else if (!databases.Contains(name, comparer)) databases.Add(name);
    }

    private static string ServerFromKey(string key, string prefix)
    {
        var rest = key[prefix.Length..];
        var slash = rest.IndexOf('/');
        return slash < 0 ? rest : rest[..slash];
    }

    private static string UniqueName(JobConfig job, string name)
    {
        var names = job.Sources.Select(s => s.EffectiveName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = name;
        for (var n = 2; names.Contains(result); n++) result = $"{name} ({n})";
        return result;
    }

    private static string NoteFor(JobConfig job, SourceConfig source) => !job.Enabled
        ? $"есть в задаче «{job.Name}», но задача выключена"
        : $"есть в задаче «{job.Name}», но источник «{source.EffectiveName}» выключен";

    internal static string OneLine(string message)
    {
        var line = message.Split('\n', 2)[0].Trim();
        return line.Length > 300 ? line[..300] + "…" : line;
    }
}

/// <summary>Какие папки баз 1С копируются: базы 1С и выгрузки, свои папки, синхронизация, профили пользователей.</summary>
internal sealed class OneCCoverage
{
    private readonly List<(string Path, bool Tree)> _on = [];
    private readonly List<(string Path, bool Tree, string Note)> _off = [];

    public static OneCCoverage Build(AppConfig cfg, Func<UserProfilesSourceConfig, IReadOnlyList<string>> profileFolders,
        List<string> errors)
    {
        var c = new OneCCoverage();
        foreach (var job in cfg.Jobs)
        {
            if (job.Sync is { } sync)
            {
                c.Add(job.Enabled, sync.Source, tree: true, $"есть в синхронизации «{job.Name}», но задача выключена");
                continue;
            }

            foreach (var s in job.Sources)
            {
                var on = job.Enabled && s.Enabled;
                var note = !job.Enabled
                    ? $"есть в задаче «{job.Name}», но задача выключена"
                    : $"есть в задаче «{job.Name}», но источник «{s.EffectiveName}» выключен";
                switch (s)
                {
                    case FileBase1CSourceConfig f:
                        c.Add(on, f.Path, tree: false, note);
                        break;
                    case OneCDumpSourceConfig { FilePath: { } dump }:
                        c.Add(on, dump, tree: false, note);
                        break;
                    case PathsSourceConfig p:
                        foreach (var path in p.Paths) c.Add(on, path, tree: true, note);
                        break;
                    case UserProfilesSourceConfig u when on:
                        try
                        {
                            foreach (var path in profileFolders(u)) c.Add(true, path, tree: true, "");
                        }
                        catch (Exception e)
                        {
                            errors.Add("Профили пользователей: " + BaseWatch.OneLine(e.Message));
                        }

                        break;
                }
            }
        }

        return c;
    }

    private void Add(bool on, string? raw, bool tree, string note)
    {
        if (WatchPaths.TryNormalize(raw) is not { } path) return;
        if (on) _on.Add((path, tree));
        else _off.Add((path, tree, note));
    }

    /// <summary>Копируется ли база в этой папке; если нет — пояснение, если она есть в выключенной задаче.</summary>
    public (bool Covered, string? Note) Check(string basePath)
    {
        if (_on.Any(x => Matches(basePath, x.Path, x.Tree))) return (true, null);
        foreach (var x in _off)
            if (Matches(basePath, x.Path, x.Tree))
                return (false, x.Note);
        return (false, null);
    }

    private static bool Matches(string basePath, string path, bool tree) => tree
        ? WatchPaths.IsSameOrUnder(basePath, path) ||
          WatchPaths.Same(path, Path.Combine(basePath, OneCBaseDiscovery.DatabaseFile))
        : WatchPaths.Same(basePath, path);
}

/// <summary>Список «не напоминать»: папки (база и всё внутри) и ключи баз SQL.</summary>
internal sealed class IgnoreList
{
    private readonly List<string> _folders = [];
    private readonly HashSet<string> _keys = new(StringComparer.OrdinalIgnoreCase);

    public IgnoreList(IEnumerable<string> entries)
    {
        foreach (var raw in entries)
        {
            var e = raw.Trim();
            if (e.StartsWith("sql:", StringComparison.OrdinalIgnoreCase))
            {
                var rest = e[4..];
                var slash = rest.IndexOf('/');
                _keys.Add(slash < 0 ? e : $"sql:{BaseWatch.NormalizeSqlServer(rest[..slash])}/{rest[(slash + 1)..]}");
            }
            else if (e.StartsWith("pg:", StringComparison.OrdinalIgnoreCase))
            {
                _keys.Add(e);
            }
            else if (WatchPaths.TryNormalize(e) is { } folder)
            {
                _folders.Add(folder);
            }
        }
    }

    public bool MatchesFolder(string path) => _folders.Any(f => WatchPaths.IsSameOrUnder(path, f));

    public bool MatchesKey(string key) => _keys.Contains(key);
}

internal static class WatchPaths
{
    /// <summary>Полный путь без «\» в конце (кроме корня диска «D:\»); null — не путь.</summary>
    public static string? TryNormalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim()));
            return full.Length > 3 ? full.TrimEnd('\\', '/') : full;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return null;
        }
    }

    public static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

    public static bool IsSameOrUnder(string child, string parent)
    {
        if (Same(child, parent)) return true;
        var prefix = parent.EndsWith('\\') ? parent : parent + "\\";
        return child.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Экземпляры MS SQL Server на этом компьютере.</summary>
public static class SqlInstances
{
    private const string InstancesKey = @"SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\SQL";

    /// <summary>«.» для экземпляра по умолчанию, «.\ИМЯ» для именованных; отключённые службы пропускаются.</summary>
    public static IReadOnlyList<string> Local()
    {
        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = hklm.OpenSubKey(InstancesKey);
        if (key is null) return [];

        var result = new List<string>();
        foreach (var name in key.GetValueNames())
        {
            var isDefault = name.Equals("MSSQLSERVER", StringComparison.OrdinalIgnoreCase);
            using var service = hklm.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{(isDefault ? "MSSQLSERVER" : "MSSQL$" + name)}");
            if (service?.GetValue("Start") is int start && start == 4) continue; // служба отключена
            result.Add(isDefault ? "." : @".\" + name);
        }

        return result;
    }

    /// <summary>Подключение от имени службы (SYSTEM): списка баз для этого достаточно.</summary>
    public static string ConnectionString(string server) => new SqlConnectionStringBuilder
    {
        DataSource = server, IntegratedSecurity = true, TrustServerCertificate = true, ConnectTimeout = 10,
    }.ConnectionString;
}
