using Microsoft.Extensions.Logging.Abstractions;
using MyBackup.Core.Config;
using MyBackup.Core.Restic;

namespace MyBackup.Core.Tests;

public class ServerNameTests
{
    [Theory]
    [InlineData("RDP-1C", true)]
    [InlineData("Ферма 1С (бухгалтерия)", true)]
    [InlineData("srv_2.office", true)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(" RDP", false)]
    [InlineData("RDP ", false)]
    [InlineData("a/b", false)]
    [InlineData("a\\b", false)]
    [InlineData("C:", false)]
    [InlineData("что?", false)]
    [InlineData("<b>", false)]
    [InlineData("-x", false)] // ушло бы в restic как флаг
    [InlineData("..", false)]
    [InlineData("name.", false)]
    [InlineData("a\tb", false)]
    public void NameMustBeUsableAsFolder(string name, bool ok) =>
        Assert.Equal(ok, ConfigLoader.ServerNameError(name) is null);

    [Fact]
    public void ComputerNameAndLengthLimit()
    {
        Assert.Null(ConfigLoader.ServerNameError(Environment.MachineName)); // значение по умолчанию всегда подходит
        Assert.Null(ConfigLoader.ServerNameError(new string('я', 64)));
        Assert.NotNull(ConfigLoader.ServerNameError(new string('я', 65)));
    }

    [Fact]
    public void BadNameBlocksStorageAccess()
    {
        var c = new AppConfig { ServerName = "a/b", Restic = { Repository = @"D:\repo", Password = "p" } };
        Assert.Contains(ConfigLoader.ValidateStorage(c), e => e.StartsWith("serverName:"));
        c.ServerName = "RDP-1C";
        Assert.Empty(ConfigLoader.ValidateStorage(c));
    }

    [Fact]
    public void EachServerGetsOwnCloudFolder()
    {
        Assert.Equal("MyBackup/RDP-1C", Rclone.DefaultFolder("RDP-1C"));
        Assert.Equal("rclone:onedrive:MyBackup/Ферма 1С", Rclone.DefaultRepository("onedrive", "Ферма 1С"));
        Assert.True(Rclone.IsSafeRepository(Rclone.DefaultRepository("onedrive", "Ферма 1С")));
    }
}

public class RenameHostTests(ResticRepoFixture repo) : IClassFixture<ResticRepoFixture>
{
    private ResticRunner Runner(string serverName)
    {
        var c = repo.CreateConfig();
        c.ServerName = serverName;
        return new ResticRunner(ResticSettings.FromConfig(c), NullLogger.Instance);
    }

    private int DataFiles() => Directory.GetFiles(Path.Combine(repo.Repo, "data"), "*", SearchOption.AllDirectories).Length;

    [Fact]
    public async Task SnapshotsMoveToNewNameWithoutCopyingData()
    {
        var ct = CancellationToken.None;
        var src = repo.NewDir("src");
        await File.WriteAllTextAsync(Path.Combine(src, "база.1CD"), "данные базы");
        var old = Runner("WIN-OLD");
        for (var i = 0; i < 2; i++)
        {
            var b = await old.BackupAsync(new ResticBackupRequest { Paths = [src], Tags = ["mybackup", "job:night"] }, null, null, ct);
            Assert.Equal(ResticOutcome.Success, b.Outcome);
        }

        var dataBefore = DataFiles();
        var renamed = Runner("Ферма 1С");
        Assert.Equal(2, await renamed.RenameHostAsync("WIN-OLD", ct));

        Assert.Empty(await old.SnapshotsAsync(null, ct));
        var snapshots = await renamed.SnapshotsAsync(null, ct);
        Assert.Equal(2, snapshots.Count);
        Assert.All(snapshots, s =>
        {
            Assert.Equal("Ферма 1С", s.Hostname);
            Assert.Contains("job:night", s.Tags); // теги сохранились — правила хранения работают как раньше
            Assert.DoesNotContain("rewrite", s.Tags);
        });
        Assert.Equal(dataBefore, DataFiles()); // данные не копировались
        Assert.True((await renamed.RunAsync(["check"], ct)).Success);

        Assert.Equal(0, await renamed.RenameHostAsync("WIN-OLD", ct)); // повторно — переименовывать нечего
    }

    [Fact]
    public async Task OtherServersAndNewRepositoriesAreUntouched()
    {
        var ct = CancellationToken.None;
        var src = repo.NewDir("other");
        await File.WriteAllTextAsync(Path.Combine(src, "a.txt"), "a");
        var other = Runner("OTHER-SERVER");
        Assert.Equal(ResticOutcome.Success,
            (await other.BackupAsync(new ResticBackupRequest { Paths = [src], Tags = ["mybackup"] }, null, null, ct)).Outcome);

        Assert.Equal(0, await Runner("NEW-NAME").RenameHostAsync("NO-SUCH-NAME", ct));
        Assert.Single(await other.SnapshotsAsync(null, ct));
        await Assert.ThrowsAsync<ArgumentException>(() => Runner("SAME").RenameHostAsync("SAME", ct));

        // Хранилища ещё нет (новый сервер) — переименовывать нечего, это не ошибка.
        var c = repo.CreateConfig();
        c.Restic.Repository = Path.Combine(repo.Root, "not-created-" + Guid.NewGuid().ToString("N"));
        var empty = new ResticRunner(ResticSettings.FromConfig(c), NullLogger.Instance);
        Assert.Equal(0, await empty.RenameHostAsync("WIN-OLD", ct));
    }
}
