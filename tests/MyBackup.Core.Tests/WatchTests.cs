using Microsoft.Extensions.Logging.Abstractions;
using MyBackup.Core.Config;
using MyBackup.Core.Notifications;
using MyBackup.Core.Sources;
using MyBackup.Core.Watch;

namespace MyBackup.Core.Tests;

/// <summary>Контроль баз: какие базы 1С и SQL не копирует ни одна задача.</summary>
public sealed class WatchTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mybackup-watch-" + Guid.NewGuid().ToString("N"));

    public WatchTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>Папка с файлом 1Cv8.1CD — как база 1С.</summary>
    private string Base(params string[] parts)
    {
        var dir = Path.Combine([_root, .. parts]);
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, OneCBaseDiscovery.DatabaseFile), new byte[1000]);
        return dir;
    }

    private static OneCBaseInfo Listed(string name, string path, params string[] users) =>
        new(name, "file", path, null, null, true, 1000, users);

    /// <summary>Без SQL и списков пользователей — только диск.</summary>
    private static WatchProbes Probes(
        IReadOnlyList<OneCBaseInfo>? lists = null,
        Func<string, IReadOnlyList<SqlDatabaseInfo>>? sql = null,
        IReadOnlyList<string>? instances = null,
        Func<PostgreSqlSourceConfig, IReadOnlyList<string>>? pg = null) => new()
    {
        UserLists = () => lists ?? [],
        ProfileFolders = _ => [],
        LocalSqlInstances = () => instances ?? [],
        MsSqlDatabases = (cs, _) => Task.FromResult(sql?.Invoke(cs) ?? throw new InvalidOperationException("нет SQL")),
        PostgresDatabases = (c, _) => Task.FromResult(pg?.Invoke(c) ?? throw new InvalidOperationException("нет PostgreSQL")),
    };

    private AppConfig Config(params SourceConfig[] sources) => new()
    {
        ServerName = "srv",
        DataDirectory = Path.Combine(_root, "data"),
        Watch = new WatchConfig { LocalSql = false },
        Jobs = [new JobConfig { Name = "Ночная", Sources = [.. sources] }],
    };

    private static SqlDatabaseInfo Db(string name, string state = "ONLINE", long size = 1 << 20) =>
        new(name, size, "SIMPLE", state, true);

    [Fact]
    public async Task NewBaseNextToCopiedOneIsFound()
    {
        // В задаче D:\1С\Бух; рядом появилась D:\1С\Склад — её никто не добавил.
        var buh = Base("1С", "Бух");
        var sklad = Base("1С", "Склад");
        Base("1С", "Архив", "Старая"); // глубже на уровень — тоже рядом

        var r = await new BaseWatch(Probes()).FindAsync(Config(new FileBase1CSourceConfig { Path = buh }), default);

        Assert.Empty(r.Errors);
        Assert.Equal([Path.Combine(_root, "1С", "Архив", "Старая"), sklad], r.Items.Select(i => i.Where).Order(StringComparer.OrdinalIgnoreCase));
        var item = r.Items.Single(i => i.Where == sklad);
        Assert.Equal(WatchItem.OneC, item.Kind);
        Assert.Equal("Склад", item.Name);
        Assert.Equal(sklad, item.Key);
        Assert.Equal(1000, item.SizeBytes);
        Assert.Contains(r.Checked, c => c.Contains(Path.Combine(_root, "1С"), StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task BaseFromUserListIsFoundWithUsers()
    {
        var path = Base("Документы", "Новая база");
        var lists = new[] { Listed("Торговля (новая)", path, "ivanov", "petrov") };

        var r = await new BaseWatch(Probes(lists)).FindAsync(Config(), default);

        var item = Assert.Single(r.Items);
        Assert.Equal("Торговля (новая)", item.Name);
        Assert.Equal(["ivanov", "petrov"], item.Users);
    }

    [Fact]
    public async Task CoveredBasesAreNotReported()
    {
        var file = Base("A", "Файловая");
        var dump = Base("A", "Выгрузка");
        var inPaths = Base("B", "Внутри папки");
        var byFile = Base("A", "Только файл");
        var synced = Base("C", "Синхронизация");
        var inProfile = Base("Профиль", "Документы", "База");
        var lists = new[] { file, dump, inPaths, byFile, synced, inProfile }.Select(p => Listed(Path.GetFileName(p), p)).ToList();

        var cfg = Config(
            new FileBase1CSourceConfig { Path = file.ToUpperInvariant() + "\\" }, // регистр и «\» в конце не важны
            new OneCDumpSourceConfig { FilePath = dump },
            new PathsSourceConfig { Paths = [Path.Combine(_root, "B")] },
            new PathsSourceConfig { Paths = [Path.Combine(byFile, OneCBaseDiscovery.DatabaseFile)] },
            new UserProfilesSourceConfig());
        cfg.Jobs.Add(new JobConfig { Name = "Синхр", Sync = new SyncConfig { Source = Path.Combine(_root, "C"), Place = "NAS" } });
        var probes = new WatchProbes
        {
            UserLists = () => lists, ProfileFolders = _ => [Path.Combine(_root, "Профиль", "Документы")],
            LocalSqlInstances = () => [],
        };

        var r = await new BaseWatch(probes).FindAsync(cfg, default);

        Assert.Empty(r.Items);
        Assert.Empty(r.Errors);
    }

    [Fact]
    public async Task BaseInDisabledJobOrSourceIsReportedWithNote()
    {
        var a = Base("1С", "А");
        var b = Base("1С", "Б");
        var cfg = Config(new FileBase1CSourceConfig { Name = "База Б", Path = b, Enabled = false });
        cfg.Jobs.Add(new JobConfig { Name = "Старая", Enabled = false, Sources = [new FileBase1CSourceConfig { Path = a }] });

        var r = await new BaseWatch(Probes()).FindAsync(cfg, default);

        Assert.Equal("есть в задаче «Старая», но задача выключена", r.Items.Single(i => i.Where == a).Note);
        Assert.Equal("есть в задаче «Ночная», но источник «База Б» выключен", r.Items.Single(i => i.Where == b).Note);
    }

    [Fact]
    public async Task IgnoredBasesAndFoldersAreSkipped()
    {
        var buh = Base("1С", "Бух");
        Base("1С", "Демо");
        Base("1С", "Тесты", "Т1");
        Base("1С", "Тесты", "Т2");
        var keep = Base("1С", "Склад");
        var cfg = Config(new FileBase1CSourceConfig { Path = buh });
        cfg.Watch.Ignore = [Path.Combine(_root, "1С", "демо"), Path.Combine(_root, "1С", "Тесты") + "\\"];

        var r = await new BaseWatch(Probes()).FindAsync(cfg, default);

        Assert.Equal([keep], r.Items.Select(i => i.Where));
    }

    [Fact]
    public async Task ConfiguredFolderIsSearchedDeeper()
    {
        var deep = Base("Базы", "Организация", "Отдел", "Склад");
        var cfg = Config();
        cfg.Watch.Folders = [Path.Combine(_root, "Базы"), Path.Combine(_root, "Нет такой")];

        var r = await new BaseWatch(Probes()).FindAsync(cfg, default);

        Assert.Equal([deep], r.Items.Select(i => i.Where));
        Assert.Equal([$"Папка {Path.Combine(_root, "Нет такой")} не найдена"], r.Errors);
    }

    [Fact]
    public void ScanRootsSkipNetworkAndUseDepth()
    {
        var cfg = Config(
            new FileBase1CSourceConfig { Path = @"D:\1С\Бух" },
            new FileBase1CSourceConfig { Path = @"\\nas\1c\Зуп" },
            new OneCDumpSourceConfig { FilePath = @"D:\1С\Торговля" });
        cfg.Watch.Folders = [@"E:\Базы\"];

        var roots = BaseWatch.ScanRoots(cfg, [@"C:\Users\ivanov\Documents\InfoBase"]);

        Assert.Equal(
            [(@"E:\Базы", BaseWatch.FolderDepth, true), (@"D:\1С", BaseWatch.NeighbourDepth, false), (@"C:\Users\ivanov\Documents", BaseWatch.NeighbourDepth, false)],
            roots);
    }

    [Theory]
    [InlineData(".", ".")]
    [InlineData("(local)", ".")]
    [InlineData("LOCALHOST", ".")]
    [InlineData("tcp:127.0.0.1,1433", ".")]
    [InlineData(@".\SQLEXPRESS", @".\sqlexpress")]
    [InlineData(@"localhost\SqlExpress", @".\sqlexpress")]
    [InlineData("sql01,1500", "sql01,1500")]
    [InlineData(@"SQL01\ONE", @"sql01\one")]
    public void SqlServerNamesAreNormalized(string dataSource, string expected)
    {
        Assert.Equal(expected, BaseWatch.NormalizeSqlServer(dataSource));
        Assert.Equal(".", BaseWatch.NormalizeSqlServer(Environment.MachineName));
    }

    [Fact]
    public async Task NewSqlDatabaseNotInListIsFound()
    {
        // Источник копирует только buh и zup; на сервере появилась trade. Выключенные (OFFLINE) базы не показываем.
        var cfg = Config(new MsSqlSourceConfig { ConnectionString = "Server=(local);Integrated Security=true", Databases = ["buh", "ZUP"] });
        var probes = Probes(sql: _ => [Db("buh"), Db("zup"), Db("trade", size: 5 << 20), Db("old", "OFFLINE")]);

        var r = await new BaseWatch(probes).FindAsync(cfg, default);

        var item = Assert.Single(r.Items);
        Assert.Equal(WatchItem.MsSql, item.Kind);
        Assert.Equal("trade", item.Name);
        Assert.Equal("(local)", item.Where);
        Assert.Equal("sql:./trade", item.Key);
        Assert.Equal(5 << 20, item.SizeBytes);
        Assert.Equal(["MS SQL (local): баз 4"], r.Checked.Where(c => c.StartsWith("MS SQL")));
    }

    [Fact]
    public async Task AllDatabasesSourceAndExcludesAreNotReported()
    {
        // «Все, кроме test»: новые базы копируются сами, test исключена намеренно.
        var cfg = Config(new MsSqlSourceConfig { ConnectionString = "Server=.", Databases = ["*"], ExcludeDatabases = ["test"] });
        var probes = Probes(sql: _ => [Db("buh"), Db("new"), Db("test")]);

        var r = await new BaseWatch(probes).FindAsync(cfg, default);

        Assert.Empty(r.Items);
    }

    [Fact]
    public async Task LocalInstanceWithoutSourceIsChecked()
    {
        // Источника SQL нет совсем, но на сервере есть SQL Server: все его базы — без копии.
        // Экземпляр из источника не проверяется второй раз; ошибка одного экземпляра не мешает другим.
        var cfg = Config(new MsSqlSourceConfig { ConnectionString = "Server=localhost;Integrated Security=true", Databases = ["buh"] });
        cfg.Watch.LocalSql = true;
        var asked = new List<string>();
        var probes = Probes(instances: [".", @".\SQLEXPRESS", @".\BROKEN"], sql: cs =>
        {
            asked.Add(cs);
            if (cs.Contains("BROKEN")) throw new InvalidOperationException("Login failed for user 'NT AUTHORITY\\SYSTEM'.\nвторая строка");
            return cs.Contains("SQLEXPRESS") ? [Db("ReportServer")] : [Db("buh")];
        });

        var r = await new BaseWatch(probes).FindAsync(cfg, default);

        Assert.Equal(3, asked.Count);
        Assert.Contains("localhost", asked[0]); // строка подключения — из источника
        var item = Assert.Single(r.Items);
        Assert.Equal((@".\SQLEXPRESS", "ReportServer", @"sql:.\sqlexpress/ReportServer"), (item.Where, item.Name, item.Key));
        Assert.Equal([@"MS SQL .\BROKEN: Login failed for user 'NT AUTHORITY\SYSTEM'."], r.Errors);

        cfg.Watch.Ignore = [@"sql:localhost\SQLExpress/reportserver"];
        Assert.Empty((await new BaseWatch(probes).FindAsync(cfg, default)).Items);
    }

    [Fact]
    public async Task SqlDatabaseInDisabledSourceHasNote()
    {
        var cfg = Config(new MsSqlSourceConfig { Name = "SQL", ConnectionString = "Server=.", Databases = ["buh"], Enabled = false });

        var r = await new BaseWatch(Probes(sql: _ => [Db("buh")])).FindAsync(cfg, default);

        Assert.Equal("есть в задаче «Ночная», но источник «SQL» выключен", Assert.Single(r.Items).Note);
    }

    [Fact]
    public async Task PostgresIsCheckedOnlyWithoutAllDatabases()
    {
        var listed = new PostgreSqlSourceConfig { Host = "127.0.0.1", Databases = ["buh"], ExcludeDatabases = ["postgres"] };
        var calls = 0;
        var probes = Probes(pg: _ =>
        {
            calls++;
            return ["buh", "postgres", "trade"];
        });

        var r = await new BaseWatch(probes).FindAsync(Config(listed), default);
        Assert.Equal(("trade", "localhost:5432", "pg:localhost:5432/trade"), (Assert.Single(r.Items).Name, r.Items[0].Where, r.Items[0].Key));

        var all = new PostgreSqlSourceConfig { Host = "localhost", Databases = ["*"] };
        r = await new BaseWatch(probes).FindAsync(Config(listed, all), default);
        Assert.Empty(r.Items);
        Assert.Equal(1, calls); // при «все базы» psql не нужен
    }

    [Fact]
    public void AddToJobAddsSourceOrDatabase()
    {
        var cfg = Config(new FileBase1CSourceConfig { Path = @"D:\1С\Склад" });
        var job = cfg.Jobs[0];

        // 1С: новый источник с уникальным именем
        BaseWatch.AddToJob(cfg, job, new WatchItem { Key = @"E:\Склад", Kind = WatchItem.OneC, Name = "Склад", Where = @"E:\Склад" });
        var added = Assert.IsType<FileBase1CSourceConfig>(job.Sources[^1]);
        Assert.Equal(("Склад (2)", @"E:\Склад"), (added.Name, added.Path));

        // SQL, источника на этом сервере нет: строка подключения для экземпляра на этом сервере
        var sqlItem = new WatchItem { Key = @"sql:.\sqlexpress/trade", Kind = WatchItem.MsSql, Name = "trade", Where = @".\SQLEXPRESS" };
        BaseWatch.AddToJob(cfg, job, sqlItem);
        var sql = Assert.IsType<MsSqlSourceConfig>(job.Sources[^1]);
        Assert.Equal(["trade"], sql.Databases);
        Assert.Contains(@".\SQLEXPRESS", sql.ConnectionString);

        // ещё одна база того же сервера — в тот же источник
        var count = job.Sources.Count;
        BaseWatch.AddToJob(cfg, job, sqlItem with { Key = @"sql:.\sqlexpress/zup", Name = "zup" });
        Assert.Equal(count, job.Sources.Count);
        Assert.Equal(["trade", "zup"], sql.Databases);

        // «все, кроме»: база убирается из исключений
        var all = new MsSqlSourceConfig { ConnectionString = "Server=srv2", Databases = ["*"], ExcludeDatabases = ["x", "Y"] };
        job.Sources.Add(all);
        BaseWatch.AddToJob(cfg, job, new WatchItem { Key = "sql:srv2/y", Kind = WatchItem.MsSql, Name = "y", Where = "srv2" });
        Assert.Equal(["x"], all.ExcludeDatabases);

        // чужой сервер без источника — не придумываем строку подключения
        Assert.Throws<InvalidOperationException>(() => BaseWatch.AddToJob(cfg, job,
            new WatchItem { Key = "sql:far/db", Kind = WatchItem.MsSql, Name = "db", Where = "far" }));

        // синхронизация — не задача копирования
        Assert.Throws<InvalidOperationException>(() => BaseWatch.AddToJob(cfg, new JobConfig { Sync = new SyncConfig() }, sqlItem));
    }

    [Fact]
    public void AddToJobCopiesSqlConnectionFromOtherJob()
    {
        var secret = new MsSqlSourceConfig { ConnectionString = "Server=sql01;User Id=sa;Password=dpapi-like", Databases = ["buh"], BackupDirectory = @"E:\bak" };
        var cfg = Config(secret);
        var other = new JobConfig { Name = "Вторая" };
        cfg.Jobs.Add(other);

        BaseWatch.AddToJob(cfg, other, new WatchItem { Key = "sql:sql01/trade", Kind = WatchItem.MsSql, Name = "trade", Where = "sql01" });

        var added = Assert.IsType<MsSqlSourceConfig>(Assert.Single(other.Sources));
        Assert.Equal((secret.ConnectionString, @"E:\bak"), (added.ConnectionString, added.BackupDirectory));
        Assert.Equal(["trade"], added.Databases);
    }

    // ---------- память и сообщения ----------

    private sealed class FakeNotifier : INotifier
    {
        public List<string> Sent { get; } = [];

        public Task NotifyAsync(string html, CancellationToken ct)
        {
            Sent.Add(html);
            return Task.CompletedTask;
        }
    }

    private (WatchMonitor Monitor, FakeNotifier Notifier, ConfigStore Store) Monitor(AppConfig cfg, WatchProbes probes)
    {
        var path = Path.Combine(_root, "config.json");
        File.WriteAllText(path, ConfigLoader.Serialize(cfg));
        var store = new ConfigStore(path, ConfigLoader.Load(path));
        var notifier = new FakeNotifier();
        return (new WatchMonitor(store, notifier, NullLogger.Instance, new BaseWatch(probes)), notifier, store);
    }

    [Fact]
    public async Task EachNewBaseIsNotifiedOnce()
    {
        var buh = Base("1С", "Бух");
        Base("1С", "Склад");
        var cfg = Config(new FileBase1CSourceConfig { Path = buh });
        var (monitor, notifier, store) = Monitor(cfg, Probes());

        var first = await monitor.CheckAsync(default);
        Assert.Single(first.Items);
        var message = Assert.Single(notifier.Sent);
        Assert.Contains("<b>srv</b>: новая база не копируется", message);
        Assert.Contains("1С <b>Склад</b>", message);

        // та же база — повторно не сообщаем; время находки сохраняется, в том числе после перезапуска службы
        var restarted = new WatchMonitor(store, notifier, NullLogger.Instance, new BaseWatch(Probes()));
        var second = await restarted.CheckAsync(default);
        Assert.Single(notifier.Sent);
        Assert.Equal(first.Items[0].FirstSeen, second.Items[0].FirstSeen);

        // появилась ещё одна — сообщение только о ней
        Base("1С", "Зуп");
        await restarted.CheckAsync(default);
        Assert.Equal(2, notifier.Sent.Count);
        Assert.Contains("Зуп", notifier.Sent[1]);
        Assert.DoesNotContain("Склад", notifier.Sent[1]);
        Assert.Equal(2, restarted.Last!.Items.Count);

        // «не напоминать»/«в задачу» — сразу пропадает со сводки
        restarted.Forget(restarted.Last.Items[0].Key);
        Assert.Single(restarted.Last.Items);
    }

    [Fact]
    public async Task DisabledWatchOnlyShows()
    {
        Base("1С", "Склад");
        var cfg = Config();
        cfg.Watch.Folders = [Path.Combine(_root, "1С")];
        cfg.Watch.Enabled = false;
        var (monitor, notifier, _) = Monitor(cfg, Probes());

        var r = await monitor.CheckAsync(default);

        Assert.Single(r.Items);
        Assert.Empty(notifier.Sent);
        Assert.Null(monitor.Last);
        Assert.False(File.Exists(cfg.WatchStateFile));
    }

    [Fact]
    public void MessagesAreEscapedAndShort()
    {
        var items = Enumerable.Range(1, 20)
            .Select(i => new WatchItem { Key = $"k{i}", Kind = WatchItem.MsSql, Name = $"<b{i}>", Where = "srv&1", SizeBytes = 1024 })
            .ToList();

        var text = WatchMonitor.FormatNew("A&B", items);

        Assert.Contains("<b>A&amp;B</b>: новые базы не копируются", text);
        Assert.Contains("SQL <b>&lt;b1&gt;</b> на srv&amp;1, 1 КБ", text);
        Assert.Contains("…и ещё 5", text);
        Assert.DoesNotContain("&lt;b16&gt;", text);

        Assert.Contains("все найденные базы копируются", WatchMonitor.FormatList("A", new WatchResult(DateTimeOffset.Now, [], [], [])));
        Assert.Contains("выключен", WatchMonitor.FormatList("A", null));
    }

    [Fact]
    public void BotShowsBasesWithoutCopy()
    {
        var result = new WatchResult(DateTimeOffset.Now,
            [new WatchItem { Key = "D:\\1С\\Склад", Kind = WatchItem.OneC, Name = "Склад", Where = "D:\\1С\\Склад", Users = ["ivanov"] }], [], []);
        var ctx = new BotContext
        {
            ServerName = "srv", Jobs = [], Current = () => null, NextRun = _ => null, History = (_, _) => [],
            Enqueue = (_, _) => true, Watch = () => result,
        };

        Assert.Contains("Баз без копии: 1 — /bases", BotCommands.Handle("/status", ctx, "u"));
        var bases = BotCommands.Handle("/bases", ctx, "u")!;
        Assert.Contains("1С <b>Склад</b> — <code>D:\\1С\\Склад</code> (в списке у: ivanov)", bases);
        Assert.Contains("/bases", BotCommands.Handle("/help", ctx, "u"));
    }
}
