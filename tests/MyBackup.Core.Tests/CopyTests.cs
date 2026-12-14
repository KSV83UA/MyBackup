using System.IO.Compression;
using Microsoft.Extensions.Logging.Abstractions;
using MyBackup.Core.Config;
using MyBackup.Core.Copies;
using MyBackup.Core.Jobs;
using MyBackup.Core.Notifications;
using MyBackup.Core.Restic;
using MyBackup.Core.Sources;

namespace MyBackup.Core.Tests;

/// <summary>Копия обычными файлами в место и задачи «Синхронизация папки».</summary>
public class CopyUnitTests
{
    [Fact]
    public void ExcludesWorkLikeResticIExclude()
    {
        var m = new ExcludeMatcher(["*.tmp", "1Cv8FTxt*", @"C:\Users\ivanov\AppData", @"AppData\Local\Temp", "  "]);
        Assert.True(m.IsExcluded(@"D:\a\b\x.TMP"));
        Assert.True(m.IsExcluded(@"D:\1C\Buh\1Cv8FTxt2"));
        Assert.False(m.IsExcluded(@"D:\1C\Buh\1Cv8.1CD"));
        Assert.True(m.IsExcluded(@"c:\users\IVANOV\AppData"));
        Assert.False(m.IsExcluded(@"C:\Users\petrov\AppData"));
        Assert.True(m.IsExcluded(@"C:\Users\petrov\AppData\Local\Temp"));
        Assert.False(m.IsExcluded(@"C:\Users\petrov\AppData\Local\Temp2"));
        Assert.True(new ExcludeMatcher([]).IsEmpty);
    }

    [Fact]
    public void CopyNamesAndExpiry()
    {
        var stamp = new DateTimeOffset(2026, 12, 12, 3, 5, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 12)));
        Assert.Equal("UT 2026-12-12 03-05.bak", CopyLayout.FileName("UT", stamp, ".bak"));
        Assert.Equal("Склад_1 2026-12-12 03-05.zip", CopyLayout.FileName("Склад/1", stamp, ".zip"));
        Assert.Equal("Сервер/ночная", CopyLayout.JobFolder("Сервер", "ночная"));
        Assert.Equal(new DateTime(2026, 12, 12, 3, 5, 0), CopyLayout.StampOf("UT 2026-12-12 03-05.bak"));
        Assert.Null(CopyLayout.StampOf("UT.bak"));
        Assert.Null(CopyLayout.StampOf("UT 2026-13-12 03-05.bak"));

        var now = new DateTime(2026, 12, 12, 3, 5, 0);
        var expired = FileCopier.SelectExpired(
            ["UT 2026-12-01 03-00.bak", "UT 2026-12-10 03-00.bak", "UT 2026-12-12 03-05.bak", "UT 2026-12-11 03-00.bak.part", "UT 2026-12-12 03-04.bak.part",
                "readme.txt", "чужой.part"], now, 7);
        Assert.Equal(["UT 2026-12-01 03-00.bak", "UT 2026-12-11 03-00.bak.part", "UT 2026-12-12 03-04.bak.part"], expired);
        // Недописанный файл не считается самой свежей копией.
        Assert.Equal(["UT 2026-01-01 03-00.bak.part"], FileCopier.SelectExpired(["UT 2026-01-01 03-00.bak.part"], now, 7));

        // Самая свежая копия остаётся, даже если копии давно не делались.
        Assert.Empty(FileCopier.SelectExpired(["UT 2026-01-01 03-00.bak"], now, 7));
    }

    [Fact]
    public void ZipRootsAreShortUnlessTheyCollide()
    {
        Assert.Equal(["Buh", "Склад"], FileCopier.ZipRoots([@"D:\1C\Buh", @"E:\Базы\Склад\"]));
        Assert.Equal(["C/Users/ivanov/Desktop", "C/Users/petrov/Desktop"],
            FileCopier.ZipRoots([@"C:\Users\ivanov\Desktop", @"C:\Users\petrov\Desktop"]));
        Assert.Equal(["nas/share/Docs", "D/Docs"], FileCopier.ZipRoots([@"\\nas\share\Docs", @"D:\Docs"]));
    }

    [Fact]
    public void FtpRemoteIsDescribedOnTheCommandLine()
    {
        var ftp = new PlaceConfig
        {
            Name = "NAS", Type = PlaceConfig.Ftp, Host = "nas.local", Port = 2121, User = "o'neil", Path = @"\backup\",
            SkipCertificateCheck = true,
        };
        var root = RclonePlace.RemoteRoot(ftp);
        Assert.StartsWith(":ftp,host='nas.local',port=2121,user='o''neil',", root);
        Assert.Contains("explicit_tls=true", root);
        Assert.Contains("no_check_certificate=true", root);
        Assert.EndsWith(":/backup", root);
        Assert.DoesNotContain("pass", root);

        ftp.FtpTls = "none";
        Assert.DoesNotContain("tls", RclonePlace.RemoteRoot(ftp));
        Assert.DoesNotContain("no_check_certificate", RclonePlace.RemoteRoot(ftp));

        // «TLS сразу» без порта — 990, а не 21 по умолчанию у rclone.
        ftp.FtpTls = "implicit";
        ftp.Port = null;
        Assert.Contains(",port=990,", RclonePlace.RemoteRoot(ftp));
        Assert.Contains("tls=true", RclonePlace.RemoteRoot(ftp));

        var sftp = new PlaceConfig { Name = "S", Type = PlaceConfig.Sftp, Host = "10.0.0.5", User = "u", Path = "" };
        Assert.Equal(":sftp,host='10.0.0.5',user='u',disable_hashcheck=true:", RclonePlace.RemoteRoot(sftp));
    }

    [Fact]
    public void RelativePathsAreChecked()
    {
        Assert.Equal("a/b", Place.NormalizeRelative(@"\a\\b/"));
        Assert.Equal("", Place.NormalizeRelative(null));
        Assert.Throws<ArgumentException>(() => Place.NormalizeRelative("a/../b"));
        Assert.Equal("a/b/c", Place.Combine("a", "", "/b/", "c"));
        Assert.Equal(@"\\nas\backup", FolderPlace.ShareOf(@"\\nas\backup\Склад\1"));
        Assert.Null(FolderPlace.ShareOf(@"D:\Копии"));
        Assert.Null(FolderPlace.ShareOf(@"\\nas"));
    }

    [Fact]
    public void BandwidthBecomesRcloneTimetable()
    {
        Assert.Null(new BandwidthSchedule(new BandwidthConfig()).RcloneLimit());
        Assert.Equal("1024K", new BandwidthSchedule(new BandwidthConfig { OffHoursUploadLimitKiB = 1024 }).RcloneLimit());

        var table = new BandwidthSchedule(new BandwidthConfig
        {
            WorkHours = "08:00-20:00", WorkHoursUploadLimitKiB = 512, WorkDays = [DayOfWeek.Monday, DayOfWeek.Friday],
        }).RcloneLimit();
        Assert.Equal("Mon-00:00,off Mon-08:00,512K Mon-20:00,off Tue-00:00,off Wed-00:00,off Thu-00:00,off "
                     + "Fri-00:00,off Fri-08:00,512K Fri-20:00,off Sat-00:00,off Sun-00:00,off", table);
    }

    [Fact]
    public void SyncArguments()
    {
        Assert.Equal("*.tmp", SyncRunner.RclonePattern(" *.tmp "));
        Assert.Equal("Temp/**", SyncRunner.RclonePattern(@"Temp\"));
        Assert.Equal("/Корень/**", SyncRunner.RclonePattern(@"\Корень\"));
        Assert.Equal("Сервер/Обмен (архив)", SyncRunner.ArchiveFolder("Сервер/Обмен"));

        var sync = new SyncConfig { Mode = SyncConfig.MirrorMode, Exclude = ["*.tmp", ""] };
        var args = SyncRunner.BuildArgs(sync, @"D:\Обмен", @"\\nas\b\Обмен", @"\\nas\b\Обмен (архив)\2026-12-12 03-00", ["--bwlimit", "1M"]);
        Assert.Equal(["sync", @"D:\Обмен", @"\\nas\b\Обмен"], args.Take(3));
        Assert.Contains("--backup-dir", args);
        Assert.Equal(@"\\nas\b\Обмен (архив)\2026-12-12 03-00", args[args.IndexOf("--backup-dir") + 1]);
        Assert.Single(args, a => a == "--exclude");
        Assert.Equal("--bwlimit", args[^2]);

        var copy = SyncRunner.BuildArgs(new SyncConfig(), @"D:\A", @"E:\B", null, []);
        Assert.Equal("copy", copy[0]);
        Assert.DoesNotContain("--backup-dir", copy);
        Assert.Contains("--create-empty-src-dirs", copy);

        // Перенос старых файлов: те же исключения и архив, но пустые папки не трогаются.
        var move = SyncRunner.BuildArgs(sync, @"D:\A", @"E:\B", @"E:\B (архив)\x", [], "move");
        Assert.Equal("move", move[0]);
        Assert.DoesNotContain("--create-empty-src-dirs", move);
        Assert.Contains("--backup-dir", move);
        Assert.Equal("*.tmp", move[move.IndexOf("--exclude") + 1]);
    }

    [Fact]
    public void IncompressibleFilesAreStored()
    {
        var random = new byte[300 * 1024];
        new Random(1).NextBytes(random);
        Assert.False(FileCopier.Compressible(random));
        Assert.True(FileCopier.Compressible(new byte[300 * 1024]));
        Assert.True(FileCopier.Compressible(random.AsSpan(0, 1000))); // маленький — не проверяется
    }

    [Fact]
    public void SyncRetentionHelpers()
    {
        Assert.Equal("2026-12-02T03:00:00+02:00",
            SyncRunner.RcloneTime(new DateTimeOffset(2026, 12, 2, 3, 0, 0, TimeSpan.FromHours(2))));

        var tree = SyncRunner.ParseTree("""
            [
            {"Path":"a.bak","Name":"a.bak","Size":2,"ModTime":"2026-11-02T19:46:00.3792140+02:00","IsDir":false},
            {"Path":"Ноябрь","Name":"Ноябрь","Size":0,"ModTime":"2026-12-12T19:46:00Z","IsDir":true}
            ]
            """);
        Assert.Equal(2, tree.Count);
        Assert.Equal(new DateTimeOffset(2026, 11, 2, 17, 46, 0, TimeSpan.Zero), tree[0].ModTime.AddTicks(-3792140));
        Assert.True(tree[1].IsDir);
        Assert.Empty(SyncRunner.ParseTree(""));

        // Опустевшие папки: только верхняя из тех, которых нет в источнике.
        var dirs = SyncRunner.EmptiedDirs(["a.bak", "Ноябрь/01/x.bak", "Ноябрь/02/y.bak", "Есть/Нет/z.bak", "Есть/w.bak"],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "есть" });
        Assert.Equal(["Есть/Нет", "Ноябрь"], dirs);
    }

    [Fact]
    public void RcloneErrorTextSkipsMissingConfigNotice()
    {
        // Без rclone.conf (служба без облака, сервер сборки) rclone первой строкой пишет NOTICE — это не причина.
        const string notice = @"2026/12/14 10:23:00 NOTICE: Config file ""C:\Users\x\AppData\Roaming\rclone\rclone.conf"" not found - using defaults";
        Assert.Equal("rclone завершился с кодом 1", RcloneCli.ErrorText([notice], 1));
        Assert.Equal("couldn't connect: 530 Login incorrect.",
            RcloneCli.ErrorText([notice, "2026/12/14 10:23:01 couldn't connect: 530 Login incorrect."], 1));
        Assert.Equal("ERROR : UT.bak: 530 Login incorrect.",
            RcloneCli.ErrorText([notice, "2026/12/14 10:23:01 ERROR : UT.bak: 530 Login incorrect.", "2026/12/14 10:23:01 NOTICE: done"], 1));
    }

    [Fact]
    public void SyncStatsFromRcloneJsonLog()
    {
        var stats = new SyncRunner.SyncStats();
        var progress = new RecordingProgress();
        stats.Parse("""{"level":"error","msg":"Failed to copy: access denied","object":"a.txt"}""", progress);
        stats.Parse("""{"level":"notice","msg":"...","stats":{"bytes":2048,"checks":3,"deletes":1,"errors":1,"serverSideMoves":2,"renames":2,"totalBytes":4096,"totalTransfers":4,"transfers":2,"elapsedTime":1.5,"eta":2}}""", progress);
        stats.Parse("panic: something", progress);

        Assert.Equal(2048, stats.Bytes);
        Assert.Equal(2, stats.Transfers);
        Assert.Equal(1, stats.Errors);
        Assert.Equal(["a.txt: Failed to copy: access denied", "panic: something"], stats.ErrorLines);
        Assert.Equal(0.5, progress.Last!.PercentDone);
        Assert.Equal("скопировано файлов: 2 (2 КБ), в архив: 2", stats.Summary(mirror: true, archive: true));
        Assert.Equal("скопировано файлов: 2 (2 КБ), удалено: 1", stats.Summary(mirror: true, archive: false));
        Assert.Equal("без изменений", new SyncRunner.SyncStats().Summary(false, true));
    }

    [Fact]
    public void ReportShowsCopyLine()
    {
        var report = new RunReport
        {
            JobName = "nightly", ServerName = "srv", Started = DateTimeOffset.Now, Finished = DateTimeOffset.Now,
            Units =
            [
                new UnitResult
                {
                    Title = "1С: Бухгалтерия", Status = UnitStatus.Warning, BytesProcessed = 10L << 30,
                    Copy = new CopyResult { Place = "NAS", Status = UnitStatus.Ok, Bytes = 10L << 30, BytesWritten = 1L << 30 },
                },
                new UnitResult
                {
                    Title = "SQL: UT", Status = UnitStatus.Failed, Message = "хранилище недоступно",
                    Copy = new CopyResult { Place = "NAS", Status = UnitStatus.Failed, Message = "нет доступа к \\\\nas\\b" },
                },
                new UnitResult { Title = "Синхронизация: D:\\Обмен", SourceType = SyncRunner.SourceType, Status = UnitStatus.Ok, Message = "без изменений" },
            ],
        };

        var html = ReportFormatter.ToTelegramHtml(report);
        Assert.Contains("1С: Бухгалтерия — 10 ГБ, новых 0 Б\n", html.Replace("\r", ""));
        Assert.Contains("↳ ✅ копия в «NAS»: 10 ГБ → 1 ГБ", html);
        Assert.Contains("↳ ❌ копия в «NAS» не сделана: нет доступа", html);
        Assert.Contains("Синхронизация: D:\\Обмен — без изменений", html);
    }

    internal sealed class RecordingProgress : IJobProgress
    {
        public ResticStatus? Last { get; private set; }
        public List<string?> Stages { get; } = [];
        public void OnUnitStarted(string unitTitle, int index, int total) { }
        public void OnStatus(ResticStatus status) => Last = status;
        public void OnStage(string? stage) => Stages.Add(stage);
    }
}

public class CopyConfigTests
{
    private static AppConfig Config(params PlaceConfig[] places) => new()
    {
        ServerName = "srv",
        Restic = new ResticConfig { Repository = @"D:\repo", Password = "p" },
        Places = [.. places],
        Jobs = [new JobConfig { Name = "nightly", Sources = [new PathsSourceConfig { Paths = [@"D:\Data"] }] }],
    };

    [Fact]
    public void PlacesAreValidated()
    {
        var errors = ConfigLoader.ValidateBackup(Config(
            new PlaceConfig { Name = "A", Path = "" },
            new PlaceConfig { Name = "B", Path = @"Копии" },
            new PlaceConfig { Name = "C", Path = @"D:\Копии", User = "u" },
            new PlaceConfig { Name = "c", Type = PlaceConfig.Ftp, Host = "ftp://nas/backup", Port = 70000 },
            new PlaceConfig { Name = "E", Type = "smb", Path = @"\\nas\b" },
            new PlaceConfig { Name = "F", Path = @"\\nas\b", User = "u", Password = "p" },
            new PlaceConfig { Name = "G", Type = PlaceConfig.Sftp, Host = "nas", User = "u" }));

        Assert.Contains("место A: не указана папка", errors);
        Assert.Contains(errors, e => e.StartsWith("место B: папка указывается полностью", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("место C: логин и пароль нужны только для сетевой папки", StringComparison.Ordinal));
        Assert.Contains("places: название места \"c\" повторяется", errors);
        Assert.Contains(errors, e => e.StartsWith("место c: сервер указывается без ftp://", StringComparison.Ordinal));
        Assert.Contains("место c: порт от 1 до 65535", errors);
        Assert.Contains("место c: не указан логин", errors);
        Assert.Contains(errors, e => e.StartsWith("место E: неизвестный тип", StringComparison.Ordinal));
        Assert.DoesNotContain(errors, e => e.StartsWith("место F", StringComparison.Ordinal) || e.StartsWith("место G", StringComparison.Ordinal));
    }

    [Fact]
    public void BrokenCopyDoesNotBlockTheBackup()
    {
        var c = Config(new PlaceConfig { Name = "NAS", Path = @"\\nas\b" });
        var job = c.Jobs[0];
        job.Copy = new FileCopyConfig { Place = "Нет такого", KeepDays = 0 };

        Assert.Contains("задача nightly: место для копии файлами \"Нет такого\" не найдено", ConfigLoader.ValidateBackup(c));
        Assert.Contains("задача nightly: копии файлами хранятся от 1 до 3650 дней", ConfigLoader.ValidateCopy(c, job));
        Assert.Empty(ConfigLoader.ValidateForRun(c, job));

        job.Copy = new FileCopyConfig { Place = "nas" };
        Assert.Empty(ConfigLoader.ValidateBackup(c));
    }

    [Fact]
    public void SyncJobDoesNotNeedRestic()
    {
        var c = Config(new PlaceConfig { Name = "NAS", Path = @"D:\Копии" });
        c.Restic = new ResticConfig();
        c.Jobs = [new JobConfig { Name = "обмен", Sync = new SyncConfig { Source = @"E:\Обмен", Place = "NAS" } }];

        Assert.Empty(ConfigLoader.ValidateBackup(c));
        Assert.Empty(ConfigLoader.ValidateForRun(c, c.Jobs[0]));
        Assert.NotEmpty(ConfigLoader.ValidateStorage(c));

        // Как только появляется задача копирования — хранилище снова обязательно.
        c.Jobs.Add(new JobConfig { Name = "nightly", Sources = [new PathsSourceConfig { Paths = [@"D:\Data"] }] });
        Assert.Contains(ConfigLoader.ValidateBackup(c), e => e.StartsWith("restic.repository", StringComparison.Ordinal));
        Assert.Empty(ConfigLoader.ValidateForRun(c, c.Jobs[0]));
    }

    [Fact]
    public void SyncJobIsValidated()
    {
        var c = Config(new PlaceConfig { Name = "NAS", Path = @"D:\Копии" });
        var job = new JobConfig
        {
            Name = "обмен",
            Sync = new SyncConfig { Source = "Обмен", Place = "Нет", Mode = "move", KeepArchiveDays = -1, Folder = "../x", Exclude = [" "] },
        };
        c.Jobs = [job];
        var errors = ConfigLoader.ValidateForRun(c, job);
        Assert.Contains(errors, e => e.StartsWith("задача обмен: папка указывается полностью", StringComparison.Ordinal));
        Assert.Contains("задача обмен: место \"Нет\" не найдено", errors);
        Assert.Contains("задача обмен: режим — copy или mirror", errors);
        Assert.Contains("задача обмен: архив хранится от 0 до 3650 дней", errors);
        Assert.Contains("задача обмен: пустая маска в исключениях", errors);
        Assert.Contains(errors, e => e.Contains("«..»", StringComparison.Ordinal));
        Assert.DoesNotContain(errors, e => e.Contains("sources", StringComparison.Ordinal));

        // Копия внутри синхронизируемой папки (и наоборот).
        job.Sync = new SyncConfig { Source = @"D:\", Place = "NAS" };
        Assert.Contains(ConfigLoader.ValidateForRun(c, job), e => e.Contains("не может лежать в синхронизируемой папке", StringComparison.Ordinal));
        job.Sync = new SyncConfig { Source = @"D:\Копии\srv\обмен\вложенная", Place = "NAS" };
        Assert.Contains(ConfigLoader.ValidateForRun(c, job), e => e.Contains("не может лежать в синхронизируемой папке", StringComparison.Ordinal));
        job.Sync = new SyncConfig { Source = @"D:\Копии2", Place = "NAS" };
        Assert.Empty(ConfigLoader.ValidateForRun(c, job));

        // Ошибка в самом месте останавливает синхронизацию, а место с ошибкой не открывается.
        c.Places[0].Path = "Копии";
        Assert.Contains(ConfigLoader.ValidateForRun(c, job), e => e.StartsWith("место NAS: папка указывается полностью", StringComparison.Ordinal));
        Assert.Single(ConfigLoader.ValidateBackup(c), e => e.StartsWith("место NAS: папка указывается полностью", StringComparison.Ordinal));
        var ex = Assert.Throws<InvalidOperationException>(() =>
            Place.OpenAsync(c.Places[0], c, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None).GetAwaiter().GetResult());
        Assert.StartsWith("место NAS: папка указывается полностью", ex.Message);
    }

    [Fact]
    public void PlacePasswordsAreMaskedAndKept()
    {
        var current = Config(new PlaceConfig { Name = "FTP", Type = PlaceConfig.Ftp, Host = "nas", User = "u", Password = Secrets.Protect("секрет") });

        var client = ConfigMasking.ForClient(current);
        Assert.Equal(ConfigMasking.Mask, client.Places[0].Password);

        // Маска — прежний пароль; переименование места не теряет пароль (ищется по позиции).
        client.Places[0].Name = "FTP на NAS";
        var (merged, errors) = ConfigMasking.MergeFromClient(client, current);
        Assert.Empty(errors);
        Assert.Equal("секрет", Secrets.Reveal(merged.Places[0].Password));

        client.Places[0].Password = "новый";
        (merged, _) = ConfigMasking.MergeFromClient(client, current);
        Assert.True(Secrets.IsProtected(merged.Places[0].Password));
        Assert.Equal("новый", Secrets.Reveal(merged.Places[0].Password));
    }

    [Fact]
    public void SyncRetentionIsValidated()
    {
        var c = Config(new PlaceConfig { Name = "NAS", Path = @"\\nas\b" });
        var job = new JobConfig { Name = "sql", Sync = new SyncConfig { Source = @"D:\SQL", Place = "NAS", SourceKeepDays = 3, TargetKeepDays = 30 } };
        c.Jobs = [job];
        Assert.Empty(ConfigLoader.ValidateForRun(c, job));

        job.Sync.TargetKeepDays = 2;
        Assert.Contains("задача sql: в копии файлы хранятся не меньше дней, чем в папке", ConfigLoader.ValidateForRun(c, job));
        job.Sync.TargetKeepDays = null; // в копии — без срока
        Assert.Empty(ConfigLoader.ValidateForRun(c, job));

        job.Sync.SourceKeepDays = 0;
        job.Sync.TargetKeepDays = 4000;
        var errors = ConfigLoader.ValidateForRun(c, job);
        Assert.Contains("задача sql: в папке файлы хранятся от 1 до 3650 дней", errors);
        Assert.Contains("задача sql: в копии файлы хранятся от 1 до 3650 дней", errors);

        job.Sync = new SyncConfig { Source = @"D:\SQL", Place = "NAS", Mode = SyncConfig.MirrorMode, TargetKeepDays = 30 };
        Assert.Contains(ConfigLoader.ValidateForRun(c, job), e => e.StartsWith("задача sql: в режиме «зеркало»", StringComparison.Ordinal));

        // Не заданы — в настройки не пишутся.
        job.Sync = new SyncConfig { Source = @"D:\SQL", Place = "NAS" };
        Assert.DoesNotContain("KeepDays\"", ConfigLoader.Serialize(c).Replace("keepArchiveDays\"", ""), StringComparison.OrdinalIgnoreCase);
        job.Sync.SourceKeepDays = 3;
        Assert.Contains("\"sourceKeepDays\": 3", ConfigLoader.Serialize(c));
    }

    [Fact]
    public void JsonRoundTrip()
    {
        var c = Config(new PlaceConfig { Name = "NAS", Path = @"\\nas\b" });
        c.Jobs[0].Copy = new FileCopyConfig { Place = "NAS", KeepDays = 14, Compress = true };
        c.Jobs[0].Sources[0].NoCopy = true;
        c.Jobs.Add(new JobConfig { Name = "обмен", Sync = new SyncConfig { Source = @"E:\Обмен", Place = "NAS", Mode = "mirror" } });

        var json = ConfigLoader.Serialize(c);
        var back = ConfigLoader.Parse(json);
        Assert.Equal(14, back.Jobs[0].Copy!.KeepDays);
        Assert.True(back.Jobs[0].Sources[0].NoCopy);
        Assert.True(back.Jobs[1].IsSync);
        Assert.Equal("mirror", back.Jobs[1].Sync!.Mode);
        Assert.Contains("\"noCopy\": true", json);
        Assert.DoesNotContain("isSync", json, StringComparison.OrdinalIgnoreCase);

        // noCopy по умолчанию не пишется — старые настройки не меняются.
        c.Jobs[0].Sources[0].NoCopy = false;
        Assert.DoesNotContain("noCopy", ConfigLoader.Serialize(c));
    }
}

/// <summary>Копия в папку на диске и синхронизация через rclone — по-настоящему, во временной папке.</summary>
public sealed class CopyIntegrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mybackup-copy-" + Guid.NewGuid().ToString("N")[..8]);

    public CopyIntegrationTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // уберёт система
        }
    }

    private string Dir(string name)
    {
        var d = Path.Combine(_root, name);
        Directory.CreateDirectory(d);
        return d;
    }

    private AppConfig Config(string target) => new()
    {
        ServerName = "srv",
        DataDirectory = Path.Combine(_root, "data"),
        Restic = new ResticConfig { RcloneExecutable = TestPaths.Rclone },
        Places = [new PlaceConfig { Name = "Папка", Path = target }],
    };

    private sealed class StubUnit : BackupUnit
    {
        public override Task<ResticBackupRequest> PrepareAsync(BackupContext ctx, IList<string> notes, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task MissingPathsAreReportedNotZippedEmpty()
    {
        var docs = Dir("Документы");
        await File.WriteAllTextAsync(Path.Combine(docs, "a.txt"), "a");
        var gone = Path.Combine(_root, "нет такой");
        var target = Dir("target");
        var job = new JobConfig { Name = "ночная", Copy = new FileCopyConfig { Place = "Папка" } };
        var unit = new StubUnit { Title = "Папки", SourceType = "paths", Name = "Папки" };

        await using var copier = new FileCopier(Config(target), job, DateTimeOffset.Now, NullLogger.Instance, null);
        var part = await copier.CopyAsync(unit, new ResticBackupRequest { Paths = [docs, gone] }, null, CancellationToken.None);
        Assert.Equal(UnitStatus.Warning, part.Status);
        Assert.Equal("не прочитано: 1", part.Message);
        Assert.Contains($"{gone}: не найдено", part.Notes);
        Assert.Equal(1, part.Files);

        var none = await copier.CopyAsync(unit, new ResticBackupRequest { Paths = [gone] }, null, CancellationToken.None);
        Assert.Equal(UnitStatus.Failed, none.Status);
        Assert.Equal($"не найдено: {gone}", none.Message);
    }

    [Fact]
    public async Task FolderIsZippedWithExcludesAndOldCopiesExpire()
    {
        var src = Dir("Бухгалтерия");
        await File.WriteAllTextAsync(Path.Combine(src, "1Cv8.1CD"), new string('x', 100_000));
        Directory.CreateDirectory(Path.Combine(src, "1Cv8Log"));
        await File.WriteAllTextAsync(Path.Combine(src, "1Cv8Log", "log.lgp"), "журнал");
        Directory.CreateDirectory(Path.Combine(src, "1Cv8tmp"));
        await File.WriteAllTextAsync(Path.Combine(src, "1Cv8tmp", "tmp.bin"), "временное");
        Directory.CreateDirectory(Path.Combine(src, "пустая"));

        var target = Dir("target");
        var config = Config(target);
        var job = new JobConfig { Name = "ночная", Copy = new FileCopyConfig { Place = "папка", KeepDays = 7 } };
        var unitFolder = Path.Combine(target, "srv", "ночная", "Бухгалтерия");
        Directory.CreateDirectory(unitFolder);
        await File.WriteAllTextAsync(Path.Combine(unitFolder, "Бухгалтерия 2020-01-01 03-00.zip"), "старая копия");
        await File.WriteAllTextAsync(Path.Combine(unitFolder, "Бухгалтерия 2020-01-02 03-00.zip.part"), "недописанная");
        await File.WriteAllTextAsync(Path.Combine(unitFolder, "заметки.txt"), "чужой файл");

        var stamp = DateTimeOffset.Now;
        var progress = new CopyUnitTests.RecordingProgress();
        CopyResult result;
        await using (var copier = new FileCopier(config, job, stamp, NullLogger.Instance, null))
        {
            var unit = new StubUnit { Title = "1С: Бухгалтерия", SourceType = "fileBase1C", Name = "Бухгалтерия" };
            result = await copier.CopyAsync(unit, new ResticBackupRequest { Paths = [src], IExcludes = ["1Cv8tmp"] }, progress,
                CancellationToken.None);
        }

        Assert.Equal(UnitStatus.Ok, result.Status);
        Assert.Null(result.Message);
        Assert.Equal(2, result.Files);
        var zipPath = Path.Combine(unitFolder, CopyLayout.FileName("Бухгалтерия", stamp, ".zip"));
        Assert.Equal(zipPath, result.Location);
        Assert.True(result.BytesWritten < result.Bytes); // сжато
        Assert.Equal(new FileInfo(zipPath).Length, result.BytesWritten);

        using (var zip = ZipFile.OpenRead(zipPath))
        {
            var names = zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal).ToList();
            Assert.Equal(["Бухгалтерия/1Cv8.1CD", "Бухгалтерия/1Cv8Log/log.lgp", "Бухгалтерия/пустая/"], names);
            using var reader = new StreamReader(zip.GetEntry("Бухгалтерия/1Cv8.1CD")!.Open());
            Assert.Equal(100_000, (await reader.ReadToEndAsync()).Length);
        }

        Assert.Equal([Path.GetFileName(zipPath), "заметки.txt"],
            Directory.GetFiles(unitFolder).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(["копия в «папка»", null], progress.Stages);
        Assert.Equal(1, progress.Last!.PercentDone);
    }

    [Fact]
    public async Task SingleFileIsCopiedAsIsAndPlaceErrorsAreReported()
    {
        var bak = Path.Combine(Dir("staging"), "UT.bak");
        await File.WriteAllBytesAsync(bak, Enumerable.Range(0, 300_000).Select(i => (byte)i).ToArray());
        var target = Dir("target");
        var config = Config(target);
        var job = new JobConfig { Name = "sql", Copy = new FileCopyConfig { Place = "Папка" } };
        var stamp = DateTimeOffset.Now;

        await using (var copier = new FileCopier(config, job, stamp, NullLogger.Instance, null))
        {
            // Две единицы с одинаковым именем не мешают друг другу.
            var a = await copier.CopyAsync(new StubUnit { Title = "SQL: UT", SourceType = "msSql", Name = "UT" },
                new ResticBackupRequest { Paths = [bak] }, null, CancellationToken.None);
            var b = await copier.CopyAsync(new StubUnit { Title = "SQL: UT", SourceType = "msSql", Name = "UT" },
                new ResticBackupRequest { Paths = [bak] }, null, CancellationToken.None);

            Assert.Equal(UnitStatus.Ok, a.Status);
            Assert.Equal(Path.Combine(target, "srv", "sql", "UT", CopyLayout.FileName("UT", stamp, ".bak")), a.Location);
            Assert.Equal(await File.ReadAllBytesAsync(bak), await File.ReadAllBytesAsync(a.Location!));
            Assert.Equal(Path.Combine(target, "srv", "sql", "UT (2)", CopyLayout.FileName("UT", stamp, ".bak")), b.Location);
        }

        job.Copy = new FileCopyConfig { Place = "Папка", Compress = true };
        await using (var copier = new FileCopier(config, job, stamp, NullLogger.Instance, null))
        {
            var z = await copier.CopyAsync(new StubUnit { Title = "SQL: UT", SourceType = "msSql", Name = "UT" },
                new ResticBackupRequest { Paths = [bak] }, null, CancellationToken.None);
            Assert.EndsWith(".zip", z.Location);
            using var zip = ZipFile.OpenRead(z.Location!);
            Assert.Equal("UT.bak", Assert.Single(zip.Entries).FullName);
        }

        job.Copy = new FileCopyConfig { Place = "Нет такого" };
        await using (var copier = new FileCopier(config, job, stamp, NullLogger.Instance, null))
        {
            var r = await copier.CopyAsync(new StubUnit { Title = "SQL: UT", SourceType = "msSql", Name = "UT" },
                new ResticBackupRequest { Paths = [bak] }, null, CancellationToken.None);
            Assert.Equal(UnitStatus.Failed, r.Status);
            Assert.Equal("место «Нет такого» не найдено в настройках", r.Message);
        }
    }

    [Fact]
    public async Task PlaceSelfTest()
    {
        var target = Path.Combine(_root, "новая");
        var config = Config(target);
        await using var place = await Place.OpenAsync(config.Places[0], config, NullLogger.Instance, CancellationToken.None);
        Assert.Equal(target, await place.TestAsync(CancellationToken.None));
        Assert.Empty(Directory.GetFileSystemEntries(target));
    }

    [Fact]
    public async Task MirrorSyncKeepsOldVersionsInArchive()
    {
        var src = Dir("Обмен");
        await File.WriteAllTextAsync(Path.Combine(src, "a.txt"), "первая");
        Directory.CreateDirectory(Path.Combine(src, "вложенная"));
        await File.WriteAllTextAsync(Path.Combine(src, "вложенная", "b.txt"), "b");
        await File.WriteAllTextAsync(Path.Combine(src, "x.TMP"), "мусор");

        var target = Dir("target");
        var config = Config(target);
        var job = new JobConfig
        {
            Name = "обмен",
            Sync = new SyncConfig { Source = src, Place = "Папка", Mode = SyncConfig.MirrorMode, Exclude = ["*.tmp"], KeepArchiveDays = 30 },
        };
        var copy = Path.Combine(target, "srv", "обмен");

        var first = await new SyncRunner(config, NullLogger.Instance).RunAsync(job, "тест", null, CancellationToken.None);
        var unit = Assert.Single(first.Units);
        Assert.Equal(UnitStatus.Ok, unit.Status);
        Assert.Equal("скопировано файлов: 2 (13 Б)", unit.Message);
        Assert.Equal("первая", await File.ReadAllTextAsync(Path.Combine(copy, "a.txt")));
        Assert.False(File.Exists(Path.Combine(copy, "x.TMP")));

        await File.WriteAllTextAsync(Path.Combine(src, "a.txt"), "вторая");
        File.Delete(Path.Combine(src, "вложенная", "b.txt"));
        job.Sync.Folder = null;
        var second = await new SyncRunner(config, NullLogger.Instance).RunAsync(job, "тест", null, CancellationToken.None);
        Assert.Equal(UnitStatus.Ok, second.Status);
        Assert.Equal("вторая", await File.ReadAllTextAsync(Path.Combine(copy, "a.txt")));
        Assert.False(File.Exists(Path.Combine(copy, "вложенная", "b.txt")));

        var archive = Path.Combine(target, "srv", "обмен (архив)");
        var dated = Assert.Single(Directory.GetDirectories(archive));
        Assert.Equal("первая", await File.ReadAllTextAsync(Path.Combine(dated, "a.txt")));
        Assert.True(File.Exists(Path.Combine(dated, "вложенная", "b.txt")));
        Assert.StartsWith("скопировано файлов: 1", second.Units[0].Message);
        Assert.Contains("в архив: 2", second.Units[0].Message);

        // Пустая папка (например, не подключён диск) не стирает копию.
        foreach (var f in Directory.GetFileSystemEntries(src)) if (File.Exists(f)) File.Delete(f); else Directory.Delete(f, true);
        var third = await new SyncRunner(config, NullLogger.Instance).RunAsync(job, "тест", null, CancellationToken.None);
        Assert.Equal(UnitStatus.Failed, third.Status);
        Assert.Contains("пуста", third.Units[0].Message);
        Assert.True(File.Exists(Path.Combine(copy, "a.txt")));

        // Нет папки — ошибка, а не пустая синхронизация.
        job.Sync.Source = Path.Combine(_root, "нет");
        var fourth = await new SyncRunner(config, NullLogger.Instance).RunAsync(job, "тест", null, CancellationToken.None);
        Assert.Contains("не найдена", fourth.Units[0].Message);
    }

    private static string Aged(string path, int days, string text = "x")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        File.SetLastWriteTime(path, DateTime.Now.AddDays(-days));
        return path;
    }

    [Fact]
    public async Task CopySyncKeepsDaysInFolderAndInCopy()
    {
        // Папка выгрузок SQL: в ней 3 дня, в копии 30.
        var src = Dir("SQL");
        Aged(Path.Combine(src, "new.bak"), 0);
        Aged(Path.Combine(src, "old.bak"), 10);
        Aged(Path.Combine(src, "Базы", "old2.bak"), 10);
        Aged(Path.Combine(src, "old.tmp"), 10); // исключён — не трогается

        var target = Dir("target");
        var copy = Path.Combine(target, "srv", "sql");
        Aged(Path.Combine(copy, "gone-old.bak"), 40);
        Aged(Path.Combine(copy, "gone-new.bak"), 10);
        Aged(Path.Combine(copy, "Старое", "Ноябрь", "x.bak"), 40);
        Aged(Path.Combine(copy, "keep.tmp"), 40);

        var config = Config(target);
        var job = new JobConfig
        {
            Name = "sql",
            Sync = new SyncConfig { Source = src, Place = "Папка", Exclude = ["*.tmp"], SourceKeepDays = 3, TargetKeepDays = 30 },
        };
        var progress = new CopyUnitTests.RecordingProgress();
        var first = await new SyncRunner(config, NullLogger.Instance).RunAsync(job, "тест", progress, CancellationToken.None);
        var unit = Assert.Single(first.Units);
        Assert.Equal(UnitStatus.Ok, unit.Status);
        Assert.Equal("скопировано файлов: 3 (3 Б), удалено из папки (старше 3 дн.): 2, удалено из копии (старше 30 дн.): 2", unit.Message);
        Assert.Contains("удаление старых файлов", progress.Stages);

        string[] Files(string root) =>
            [.. Directory.GetFiles(root, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(root, p)).Order(StringComparer.Ordinal)];
        Assert.Equal(["new.bak", "old.tmp"], Files(src));
        Assert.True(Directory.Exists(Path.Combine(src, "Базы"))); // папки программ остаются
        Assert.Equal(["gone-new.bak", "keep.tmp", "new.bak", "old.bak", @"Базы\old2.bak"], Files(copy));
        Assert.False(Directory.Exists(Path.Combine(copy, "Старое")));

        // Только срок в копии: старый файл, который ещё есть в папке, из копии не удаляется.
        job.Sync.SourceKeepDays = null;
        Aged(Path.Combine(src, "справочник.xml"), 100);
        var second = await new SyncRunner(config, NullLogger.Instance).RunAsync(job, "тест", null, CancellationToken.None);
        Assert.Equal(UnitStatus.Ok, second.Status);
        Assert.Equal("скопировано файлов: 1 (1 Б)", second.Units[0].Message);
        Assert.True(File.Exists(Path.Combine(copy, "справочник.xml")));

        // Пустая папка (не подключился диск) — копия не чистится.
        foreach (var f in Directory.GetFiles(src, "*", SearchOption.AllDirectories)) File.Delete(f);
        Aged(Path.Combine(copy, "gone-new.bak"), 40);
        var third = await new SyncRunner(config, NullLogger.Instance).RunAsync(job, "тест", null, CancellationToken.None);
        Assert.Equal(UnitStatus.Warning, third.Status);
        Assert.Contains("папка пуста — старые файлы в копии не удаляются", third.Units[0].Notes);
        Assert.True(File.Exists(Path.Combine(copy, "gone-new.bak")));
    }
}

/// <summary>Копия файлами внутри задачи копирования: после restic и даже без доступа к хранилищу.</summary>
public class JobCopyIntegrationTests(ResticRepoFixture repo) : IClassFixture<ResticRepoFixture>
{
    [Fact]
    public async Task JobCopiesFilesEvenWhenResticFails()
    {
        var docs = repo.NewDir("docs");
        await File.WriteAllTextAsync(Path.Combine(docs, "договор.txt"), "текст");
        var other = repo.NewDir("other");
        await File.WriteAllTextAsync(Path.Combine(other, "b.txt"), "b");
        var target = repo.NewDir("place");

        JobConfig Job(bool skipSecond) => new()
        {
            Name = "ночная",
            Sources =
            [
                new PathsSourceConfig { Name = "Документы", Paths = [docs], UseVss = false },
                new PathsSourceConfig { Name = "Прочее", Paths = [other], UseVss = false, NoCopy = skipSecond },
            ],
            Copy = new FileCopyConfig { Place = "NAS" },
        };

        var config = repo.CreateConfig();
        config.Places = [new PlaceConfig { Name = "NAS", Path = target }];
        var progress = new CopyUnitTests.RecordingProgress();
        var ok = await new JobRunner(config, repo.CreateRunner(), NullLogger.Instance).RunAsync(Job(skipSecond: true), "тест", progress,
            CancellationToken.None);

        Assert.Equal(UnitStatus.Ok, ok.Status);
        Assert.NotNull(ok.Units[0].SnapshotId);
        Assert.Equal(UnitStatus.Ok, ok.Units[0].Copy!.Status);
        Assert.Null(ok.Units[1].Copy);
        Assert.True(File.Exists(ok.Units[0].Copy!.Location));
        Assert.Contains("копия в «NAS»", progress.Stages);

        // Хранилище недоступно (неверный пароль — ошибка без повторов): restic не выполняется, копия в место делается.
        var bad = repo.CreateConfig("неверный");
        bad.Places = config.Places;
        var failed = await new JobRunner(bad, repo.CreateRunner("неверный"), NullLogger.Instance).RunAsync(Job(skipSecond: false), "тест",
            null, CancellationToken.None);

        Assert.Equal(UnitStatus.Failed, failed.Status);
        Assert.All(failed.Units, u =>
        {
            Assert.Equal(UnitStatus.Failed, u.Status);
            Assert.Equal(UnitStatus.Ok, u.Copy!.Status);
            Assert.True(File.Exists(u.Copy.Location));
        });
        Assert.Equal(failed.Units[0].Message, failed.Units[1].Message);
        Assert.Equal(1, failed.Units[0].Attempts);
        Assert.Equal(0, failed.Units[1].Attempts);
    }
}

/// <summary>FTP: временный сервер (rclone serve ftp) на 127.0.0.1 — копия потоком, переименование, список и удаление.</summary>
public sealed class FtpPlaceTests : IAsyncLifetime
{
    private const string User = "tuser";
    private const string Password = "test-only-ftp-pass";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mybackup-ftp-" + Guid.NewGuid().ToString("N")[..8]);
    private System.Diagnostics.Process? _server;
    private int _port;

    private string ServerRoot => Path.Combine(_root, "ftp");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(ServerRoot);
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        _port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var psi = new System.Diagnostics.ProcessStartInfo(TestPaths.Rclone)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
        };
        foreach (var a in new[] { "serve", "ftp", ServerRoot, "--addr", $"127.0.0.1:{_port}", "--user", User, "--pass", Password,
                     "--config", Path.Combine(_root, "none.conf"), "--dir-cache-time", "0s" })
            psi.ArgumentList.Add(a);
        _server = System.Diagnostics.Process.Start(psi)!;
        _server.BeginErrorReadLine();
        _server.BeginOutputReadLine();

        for (var i = 0; i < 100; i++)
        {
            try
            {
                using var client = new System.Net.Sockets.TcpClient();
                await client.ConnectAsync(System.Net.IPAddress.Loopback, _port);
                return;
            }
            catch (System.Net.Sockets.SocketException)
            {
                await Task.Delay(100);
            }
        }

        throw new InvalidOperationException("FTP-сервер rclone не запустился");
    }

    public Task DisposeAsync()
    {
        try
        {
            if (_server is { HasExited: false }) _server.Kill(entireProcessTree: true);
            _server?.WaitForExit(5000);
        }
        finally
        {
            _server?.Dispose();
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
                // уберёт система
            }
        }

        return Task.CompletedTask;
    }

    private AppConfig Config() => new()
    {
        ServerName = "srv",
        DataDirectory = Path.Combine(_root, "data"),
        Restic = new ResticConfig { RcloneExecutable = TestPaths.Rclone },
        Places =
        [
            new PlaceConfig
            {
                Name = "FTP", Type = PlaceConfig.Ftp, Host = "127.0.0.1", Port = _port, User = User, Password = Password,
                FtpTls = "none", Path = "/копии",
            },
        ],
    };

    private sealed class StubUnit : BackupUnit
    {
        public override Task<ResticBackupRequest> PrepareAsync(BackupContext ctx, IList<string> notes, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task CopyToFtp()
    {
        var src = Path.Combine(_root, "Склад");
        Directory.CreateDirectory(Path.Combine(src, "вложенная"));
        var random = new byte[24_000_000]; // не сжимается — хранится в архиве как есть, большими блоками
        new Random(7).NextBytes(random);
        await File.WriteAllBytesAsync(Path.Combine(src, "1Cv8.1CD"), random);
        await File.WriteAllBytesAsync(Path.Combine(src, "1Cv8Log.lgp"), new byte[3_000_000]);
        await File.WriteAllTextAsync(Path.Combine(src, "вложенная", "a.txt"), "a");
        var bak = Path.Combine(_root, "UT.bak");
        await File.WriteAllBytesAsync(bak, Enumerable.Range(0, 200_000).Select(i => (byte)(i * 7)).ToArray());

        var config = Config();
        await using (var place = await Place.OpenAsync(config.Places[0], config, NullLogger.Instance, CancellationToken.None))
            Assert.Equal($"ftp://127.0.0.1:{_port}/копии", await place.TestAsync(CancellationToken.None));

        var folder = Path.Combine(ServerRoot, "копии", "srv", "ночная");
        Directory.CreateDirectory(Path.Combine(folder, "UT"));
        await File.WriteAllTextAsync(Path.Combine(folder, "UT", "UT 2020-01-01 03-00.bak"), "старая");
        await File.WriteAllTextAsync(Path.Combine(folder, "UT", "UT 2020-01-02 03-00.bak.part"), "недописанная");

        var stamp = DateTimeOffset.Now;
        var job = new JobConfig { Name = "ночная", Copy = new FileCopyConfig { Place = "FTP" } };
        await using (var copier = new FileCopier(config, job, stamp, NullLogger.Instance, null))
        {
            var zip = await copier.CopyAsync(new StubUnit { Title = "1С: Склад", SourceType = "fileBase1C", Name = "Склад" },
                new ResticBackupRequest { Paths = [src] }, null, CancellationToken.None);
            var file = await copier.CopyAsync(new StubUnit { Title = "SQL: UT", SourceType = "msSql", Name = "UT" },
                new ResticBackupRequest { Paths = [bak] }, null, CancellationToken.None);

            Assert.True(zip.Status == UnitStatus.Ok, $"{zip.Message} | {string.Join(" | ", zip.Notes)}");
            Assert.True(file.Status == UnitStatus.Ok, $"{file.Message} | {string.Join(" | ", file.Notes)}");
            var zipName = CopyLayout.FileName("Склад", stamp, ".zip");
            Assert.Equal($"ftp://127.0.0.1:{_port}/копии/srv/ночная/Склад/{zipName}", zip.Location);

            using (var archive = ZipFile.OpenRead(Path.Combine(folder, "Склад", zipName)))
            {
                Assert.Equal(["Склад/1Cv8.1CD", "Склад/1Cv8Log.lgp", "Склад/вложенная/a.txt"],
                    archive.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal));
                // Содержимое, а не только список: порядок записей в поток rclone однажды нарушался.
                foreach (var entry in archive.Entries)
                {
                    using var ms = new MemoryStream();
                    using (var es = entry.Open()) es.CopyTo(ms);
                    var original = await File.ReadAllBytesAsync(Path.Combine(src, entry.FullName["Склад/".Length..]));
                    Assert.True(original.AsSpan().SequenceEqual(ms.ToArray()), entry.FullName);
                }
            }
            Assert.Equal(await File.ReadAllBytesAsync(bak),
                await File.ReadAllBytesAsync(Path.Combine(folder, "UT", CopyLayout.FileName("UT", stamp, ".bak"))));
            Assert.Equal([CopyLayout.FileName("UT", stamp, ".bak")], Directory.GetFiles(Path.Combine(folder, "UT")).Select(Path.GetFileName));
        }

        // Неверный пароль — понятная ошибка.
        config.Places[0].Password = "неверный";
        await using (var copier = new FileCopier(config, job, stamp, NullLogger.Instance, null) { RetryDelay = TimeSpan.FromMilliseconds(100) })
        {
            var r = await copier.CopyAsync(new StubUnit { Title = "SQL: UT", SourceType = "msSql", Name = "UT" },
                new ResticBackupRequest { Paths = [bak] }, null, CancellationToken.None);
            Assert.Equal(UnitStatus.Failed, r.Status);
            Assert.Contains("530", r.Message);
        }
    }

    [Fact]
    public async Task SyncToFtp()
    {
        var src = Path.Combine(_root, "Обмен");
        Directory.CreateDirectory(src);
        await File.WriteAllTextAsync(Path.Combine(src, "отчёт.xlsx"), "1");
        var config = Config();
        var job = new JobConfig
        {
            Name = "обмен", Sync = new SyncConfig { Source = src, Place = "FTP", Folder = "Обмен", Mode = SyncConfig.MirrorMode },
        };

        var first = await new SyncRunner(config, NullLogger.Instance).RunAsync(job, "тест", null, CancellationToken.None);
        Assert.Equal(UnitStatus.Ok, first.Status);
        Assert.Contains($"куда: ftp://127.0.0.1:{_port}/копии/Обмен", first.Units[0].Notes);
        Assert.True(File.Exists(Path.Combine(ServerRoot, "копии", "Обмен", "отчёт.xlsx")));

        File.Delete(Path.Combine(src, "отчёт.xlsx"));
        await File.WriteAllTextAsync(Path.Combine(src, "новый.txt"), "2");
        var second = await new SyncRunner(config, NullLogger.Instance).RunAsync(job, "тест", null, CancellationToken.None);
        Assert.Equal(UnitStatus.Ok, second.Status);
        Assert.False(File.Exists(Path.Combine(ServerRoot, "копии", "Обмен", "отчёт.xlsx")));
        var dated = Assert.Single(Directory.GetDirectories(Path.Combine(ServerRoot, "копии", "Обмен (архив)")));
        Assert.True(File.Exists(Path.Combine(dated, "отчёт.xlsx")));
    }

    [Fact]
    public async Task SyncToFtpKeepsDays()
    {
        var src = Path.Combine(_root, "SQL");
        Directory.CreateDirectory(src);
        await File.WriteAllTextAsync(Path.Combine(src, "new.bak"), "1");
        await File.WriteAllTextAsync(Path.Combine(src, "old.bak"), "2");
        File.SetLastWriteTime(Path.Combine(src, "old.bak"), DateTime.Now.AddDays(-10));
        var remote = Path.Combine(ServerRoot, "копии", "SQL");
        Directory.CreateDirectory(remote);
        await File.WriteAllTextAsync(Path.Combine(remote, "gone.bak"), "3");
        File.SetLastWriteTime(Path.Combine(remote, "gone.bak"), DateTime.Now.AddDays(-40));

        var job = new JobConfig
        {
            Name = "sql", Sync = new SyncConfig { Source = src, Place = "FTP", Folder = "SQL", SourceKeepDays = 3, TargetKeepDays = 30 },
        };
        var r = await new SyncRunner(Config(), NullLogger.Instance).RunAsync(job, "тест", null, CancellationToken.None);
        Assert.Equal(UnitStatus.Ok, r.Status);
        Assert.EndsWith("удалено из папки (старше 3 дн.): 1, удалено из копии (старше 30 дн.): 1", r.Units[0].Message);
        Assert.Equal(["new.bak"], Directory.GetFiles(src).Select(Path.GetFileName));
        Assert.Equal(["new.bak", "old.bak"], Directory.GetFiles(remote).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }
}

/// <summary>Своя теневая копия через WMI: с правами администратора — настоящий снимок, без них — понятная ошибка.</summary>
public class ShadowCopyTests
{
    [Fact]
    public void ShadowCopyOfSystemDrive()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "MyBackup.Core.dll");
        if (!MyBackup.Core.Util.SystemInfo.IsAdministrator())
        {
            var e = Record.Exception(() => ShadowCopySet.Create([file], NullLogger.Instance).Dispose());
            Assert.NotNull(e);
            Assert.True(e is InvalidOperationException or UnauthorizedAccessException or System.Management.ManagementException, e.ToString());
            return;
        }

        using var set = ShadowCopySet.Create([file, @"\\nas\share\x"], NullLogger.Instance);
        Assert.Equal(1, set.Count);
        var mapped = set.Map(file);
        Assert.StartsWith(@"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy", mapped);
        Assert.Equal(File.ReadAllBytes(file), File.ReadAllBytes(mapped));
        Assert.Equal(@"\\nas\share\x", set.Map(@"\\nas\share\x"));
    }

    [Fact]
    public async Task MissingDriveIsExplained()
    {
        var used = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        var free = Enumerable.Range('D', 23).Select(i => (char)i).First(l => !used.Contains(l));
        var place = new PlaceConfig { Name = "USB", Type = PlaceConfig.Folder, Path = $@"{free}:\Копии" };
        var ex = await Assert.ThrowsAsync<IOException>(() => Place.OpenAsync(place, new AppConfig(), NullLogger.Instance, CancellationToken.None));
        Assert.Equal($"диск {free}: не найден", ex.Message);
    }

    [Fact]
    public void VolumeOfPath()
    {
        Assert.Equal(@"D:\", ShadowCopySet.VolumeOf(@"d:\1C\Buh"));
        Assert.Null(ShadowCopySet.VolumeOf(@"\\nas\share\x"));
    }
}
