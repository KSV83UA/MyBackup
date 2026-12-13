using Microsoft.Extensions.Logging.Abstractions;
using MyBackup.Core.Restic;

namespace MyBackup.Core.Tests;

/// <summary>Восстановление в папку и поиск хранилищ в облаке — для режима восстановления на другом компьютере.</summary>
public class RestoreUnitTests
{
    [Fact]
    public void ResticRestoreJsonIsParsed()
    {
        var status = RestoreProgress.TryParse(
            """{"message_type":"status","seconds_elapsed":2,"percent_done":0.25,"total_files":8,"files_restored":2,"files_skipped":1,"total_bytes":4000,"bytes_restored":900,"bytes_skipped":100}""",
            out var error);
        Assert.Null(error);
        Assert.Equal(new RestoreProgress(0.25, 1000, 4000, 3, 8), status);

        var summary = RestoreProgress.TryParse(
            """{"message_type":"summary","total_files":8,"files_restored":8,"total_bytes":4000,"bytes_restored":4000}""", out _);
        Assert.Equal(1, summary!.Percent);
        Assert.Equal(4000, summary.BytesDone);

        Assert.Null(RestoreProgress.TryParse(
            """{"message_type":"error","error":{"message":"access denied"},"during":"restore","item":"/C/Data/a.txt"}""", out error));
        Assert.Equal("/C/Data/a.txt: access denied", error);

        Assert.Null(RestoreProgress.TryParse("restoring <Snapshot 1a2b3c4d> to D:\\R", out error));
        Assert.Null(RestoreProgress.TryParse("{not json", out error));
        Assert.Null(RestoreProgress.TryParse("""{"message_type":"verbose_status","action":"restored"}""", out error));
        Assert.Null(error);
    }

    [Fact]
    public void FileProgress()
    {
        Assert.Equal(0.5, RestoreProgress.ForFile(50, 100).Percent);
        Assert.Equal(0, RestoreProgress.ForFile(50, null).Percent);
        Assert.Equal(1, RestoreProgress.ForFile(100, 100).FilesDone);
    }

    [Theory]
    [InlineData("Бухгалтерия (05.12.2026 01-00)", "Бухгалтерия (05.12.2026 01-00)")]
    [InlineData("a:b/c\\d*e?.dt", "a_b_c_d_e_.dt")]
    [InlineData("  имя с пробелами.  ", "имя с пробелами")]
    [InlineData("..", "восстановление")]
    [InlineData("", "восстановление")]
    [InlineData(null, "восстановление")]
    [InlineData("..\\..\\Windows", ".._.._Windows")] // не выйти из выбранной папки
    [InlineData("CON", "_CON")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData("Console", "Console")]
    public void SafeName(string? name, string expected) => Assert.Equal(expected, RestoreNaming.SafeName(name));

    [Fact]
    public void LongNameIsShortened() => Assert.Equal(150, RestoreNaming.SafeName(new string('я', 400)).Length);

    [Fact]
    public void RepositoryListFromRcloneLsf()
    {
        var list = Rclone.ParseRepositoryList("MyBackup",
            ["config", "Склад/config", "Бухгалтерия 1С/config", "Склад/keys/config", "notes.txt", "Офис/config.bak", ""]);
        Assert.Equal(
        [
            new CloudRepository("MyBackup/Бухгалтерия 1С", "Бухгалтерия 1С"),
            new CloudRepository("MyBackup/Склад", "Склад"),
            new CloudRepository("MyBackup", "MyBackup"), // копии первого сервера до 0.2.6 — в конце
        ], list);
        Assert.Empty(Rclone.ParseRepositoryList("MyBackup", []));
    }

    [Fact]
    public void RemoteOptionReadsOnlyTheAskedKey()
    {
        var conf = Path.Combine(Path.GetTempPath(), "mybackup-rc-" + Guid.NewGuid().ToString("N") + ".conf");
        File.WriteAllText(conf, "[onedrive]\ntype = onedrive\ntoken = {\"secret\":1}\n\n[gdrive]\ntype = drive\nclient_id = 123.apps.googleusercontent.com\nscope = drive.file\n");
        try
        {
            Assert.Equal("123.apps.googleusercontent.com", Rclone.RemoteOption(conf, "GDRIVE", "client_id"));
            Assert.Null(Rclone.RemoteOption(conf, "onedrive", "client_id"));
            Assert.Null(Rclone.RemoteOption(conf, "нет", "type"));
            Assert.Null(Rclone.RemoteOption(conf + ".нет", "gdrive", "client_id"));
        }
        finally
        {
            File.Delete(conf);
        }
    }
}

/// <summary>Поиск хранилищ настоящим rclone в «облаке» типа «локальная папка».</summary>
public sealed class FindRepositoriesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mybackup-find-" + Guid.NewGuid().ToString("N"));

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

    [Fact]
    public async Task FindsServerFoldersAndOldRootRepository()
    {
        var conf = Path.Combine(_root, "rclone.conf");
        Directory.CreateDirectory(_root);
        File.WriteAllText(conf, "[localtest]\ntype = local\n");
        var cloud = Path.Combine(_root, "cloud", "MyBackup");
        foreach (var dir in new[] { cloud, Path.Combine(cloud, "Склад 1С"), Path.Combine(cloud, "Офис"), Path.Combine(cloud, "Пусто") })
            Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(cloud, "config"), "x");
        File.WriteAllText(Path.Combine(cloud, "Склад 1С", "config"), "x");
        File.WriteAllText(Path.Combine(cloud, "Офис", "config"), "x");
        Directory.CreateDirectory(Path.Combine(cloud, "Офис", "keys"));
        File.WriteAllText(Path.Combine(cloud, "Офис", "keys", "config"), "глубже — не хранилище");

        var found = await Rclone.FindRepositoriesAsync(TestPaths.Rclone, conf, "localtest", CancellationToken.None, cloud);

        Assert.Equal(["Офис", "Склад 1С", cloud], found.Select(r => r.Label));
        Assert.Equal(cloud + "/Склад 1С", found[1].Folder);

        Assert.Empty(await Rclone.FindRepositoriesAsync(TestPaths.Rclone, conf, "localtest", CancellationToken.None,
            Path.Combine(_root, "нет такой папки")));
    }
}

public class ResticRestoreTests(ResticRepoFixture repo) : IClassFixture<ResticRepoFixture>
{
    private static string ResticPath(string windowsPath) => "/" + windowsPath.Replace(":", "").Replace('\\', '/');

    [Fact]
    public async Task FolderAndFileAreRestoredWithProgress()
    {
        var src = repo.NewDir("src");
        Directory.CreateDirectory(Path.Combine(src, "вложенная"));
        await File.WriteAllTextAsync(Path.Combine(src, "договор.txt"), "договор");
        await File.WriteAllBytesAsync(Path.Combine(src, "вложенная", "база.dt"), Enumerable.Range(0, 300_000).Select(i => (byte)i).ToArray());
        var runner = repo.CreateRunner();
        var backup = await runner.BackupAsync(new ResticBackupRequest { Paths = [src], Tags = ["restore-test"] }, null, null,
            CancellationToken.None);
        Assert.Equal(ResticOutcome.Success, backup.Outcome);
        var id = backup.Summary!.SnapshotId!;

        // Папка: её содержимое — прямо в новую папку, без цепочки C\Users\…
        var target = Path.Combine(repo.NewDir("out"), "Документы (05.12.2026 01-00)");
        var progress = new List<RestoreProgress>();
        await runner.RestoreFolderAsync(id, ResticPath(src), target, progress.Add, CancellationToken.None);
        Assert.Equal("договор", await File.ReadAllTextAsync(Path.Combine(target, "договор.txt")));
        Assert.Equal(300_000, new FileInfo(Path.Combine(target, "вложенная", "база.dt")).Length);
        Assert.Equal(1, progress.Last().Percent);

        // Файл: через временный .part, готовый — под своим именем.
        var file = Path.Combine(repo.NewDir("out"), "база (05.12.2026 01-00).dt");
        progress.Clear();
        await runner.RestoreFileAsync(id, ResticPath(Path.Combine(src, "вложенная", "база.dt")), 300_000, file, progress.Add, CancellationToken.None);
        Assert.Equal(await File.ReadAllBytesAsync(Path.Combine(src, "вложенная", "база.dt")), await File.ReadAllBytesAsync(file));
        Assert.False(File.Exists(file + ".part"));
        Assert.Equal(new RestoreProgress(1, 300_000, 300_000, 1, 1), progress.Last());
    }

    [Fact]
    public async Task MissingPathIsAnErrorAndLeavesNothing()
    {
        var src = repo.NewDir("src");
        await File.WriteAllTextAsync(Path.Combine(src, "a.txt"), "a");
        var runner = repo.CreateRunner();
        var backup = await runner.BackupAsync(new ResticBackupRequest { Paths = [src] }, null, null, CancellationToken.None);
        var id = backup.Summary!.SnapshotId!;

        var file = Path.Combine(repo.NewDir("out"), "нет.txt");
        await Assert.ThrowsAnyAsync<Exception>(() =>
            runner.RestoreFileAsync(id, ResticPath(Path.Combine(src, "нет.txt")), null, file, null, CancellationToken.None));
        Assert.False(File.Exists(file));
        Assert.False(File.Exists(file + ".part"));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runner.RestoreFolderAsync(id, ResticPath(Path.Combine(src, "нет")), Path.Combine(repo.NewDir("out"), "x"), null, CancellationToken.None));
    }

    [Fact]
    public async Task EmptyHostListsSnapshotsOfAllServers()
    {
        var src = repo.NewDir("src");
        await File.WriteAllTextAsync(Path.Combine(src, "a.txt"), "a");
        var settings = ResticSettings.FromConfig(repo.CreateConfig());
        var other = new ResticRunner(settings with { Host = "другой-сервер" }, NullLogger.Instance);
        Assert.Equal(ResticOutcome.Success,
            (await other.BackupAsync(new ResticBackupRequest { Paths = [src], Tags = ["hosts-test"] }, null, null, CancellationToken.None)).Outcome);
        Assert.Equal(ResticOutcome.Success,
            (await repo.CreateRunner().BackupAsync(new ResticBackupRequest { Paths = [src], Tags = ["hosts-test"] }, null, null, CancellationToken.None)).Outcome);

        var own = await repo.CreateRunner().SnapshotsAsync(["hosts-test"], CancellationToken.None);
        Assert.All(own, s => Assert.Equal("test-host", s.Hostname));

        var all = await new ResticRunner(settings with { Host = "" }, NullLogger.Instance).SnapshotsAsync(["hosts-test"], CancellationToken.None);
        Assert.Equal(["test-host", "другой-сервер"], all.Select(s => s.Hostname).Distinct().Order(StringComparer.Ordinal));
    }
}
