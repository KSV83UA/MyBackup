using Microsoft.Extensions.Logging.Abstractions;
using MyBackup.Core.Config;
using MyBackup.Core.Restic;

namespace MyBackup.Core.Tests;

public class RcloneTests
{
    [Theory]
    [InlineData("rclone:gdrive:MyBackup", true)]
    [InlineData("RCLONE:onedrive:Backups/RDP", true)]
    [InlineData("rclone:my-drive.2:", true)]
    [InlineData("rclone::sftp,ssh=calc.exe,host=x:path", false)] // облако «на лету» с внешней программой
    [InlineData("rclone:gdrive,ssh=calc.exe:path", false)]
    [InlineData("rclone:-flag:path", false)]
    [InlineData("rclone:gdrive:--config=x", false)]
    [InlineData("rclone:gdrive", false)]
    public void OnlyNamedRemotesAreAllowed(string repository, bool safe) =>
        Assert.Equal(safe, Rclone.IsSafeRepository(repository));

    [Fact]
    public void RemoteNameAndCloudKinds()
    {
        Assert.Equal("gdrive", Rclone.RemoteName("rclone:gdrive:MyBackup"));
        Assert.Null(Rclone.RemoteName("rclone::sftp:x"));
        Assert.False(Rclone.IsRcloneRepository(@"D:\repo"));
        Assert.Equal("drive", Rclone.FindCloud("google")!.RcloneType);
        Assert.Null(Rclone.FindCloud("dropbox"));
    }

    [Fact]
    public void ConnectArguments()
    {
        var gdrive = Rclone.FindCloud("gdrive")!;
        var onedrive = Rclone.FindCloud("onedrive")!;
        Assert.Equal(["config", "create", "gdrive", "drive", "scope=drive.file"], Rclone.ConnectArguments(gdrive, "gdrive", exists: false));
        Assert.Equal(["config", "create", "gdrive", "drive", "scope=drive.file", "client_id=id", "client_secret=s"],
            Rclone.ConnectArguments(gdrive, "gdrive", false, extra: ["client_id=id", "client_secret=s"]));
        Assert.Equal(["config", "create", "od", "onedrive"], Rclone.ConnectArguments(onedrive, "od", false));
        // Подключённый OneDrive: заново выбрать хранилище без входа; --relogin — войти заново.
        Assert.Equal(["config", "update", "od", "config_refresh_token=false"], Rclone.ConnectArguments(onedrive, "od", exists: true));
        Assert.Equal(["config", "update", "od"], Rclone.ConnectArguments(onedrive, "od", exists: true, relogin: true));
        Assert.Equal(["config", "update", "gdrive"], Rclone.ConnectArguments(gdrive, "gdrive", exists: true));
    }

    [Fact]
    public void RemotesAreReadWithoutTokens()
    {
        var file = Path.Combine(Path.GetTempPath(), "mybackup-rclone-" + Guid.NewGuid().ToString("N") + ".conf");
        File.WriteAllText(file, """
            [gdrive]
            type = drive
            scope = drive.file
            token = {"access_token":"secret"}

            [onedrive]
            token = {"access_token":"secret2"}
            type = onedrive
            drive_type = personal
            """);
        Assert.Equal([new RcloneRemote("gdrive", "drive"), new RcloneRemote("onedrive", "onedrive")], Rclone.ListRemotes(file));
        File.Delete(file);
        Assert.Empty(Rclone.ListRemotes(file));
    }

    [Fact]
    public void ValidationRejectsInlineRemotesAndRcloneVariables()
    {
        var c = new AppConfig
        {
            Restic = { Repository = "rclone::sftp,ssh=calc.exe:x", Password = "p" },
            Jobs = [new JobConfig { Name = "a", Sources = [new PathsSourceConfig { Paths = [@"D:\x"] }] }],
        };
        Assert.Contains(ConfigLoader.ValidateForRun(c, c.Jobs[0]), e => e.Contains("rclone:имя_облака:папка"));

        c.Restic.Repository = "rclone:gdrive:MyBackup";
        Assert.Empty(ConfigLoader.ValidateForRun(c, c.Jobs[0]));

        c.Restic.Environment["RCLONE_SFTP_SSH"] = "calc.exe";
        Assert.Contains(ConfigLoader.ValidateForRun(c, c.Jobs[0]), e => e.Contains("RCLONE_SFTP_SSH"));
    }
}

/// <summary>Настоящий restic через настоящий rclone: облако типа «локальная папка», аккаунт не нужен.</summary>
public sealed class RcloneIntegrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mybackup-rc-" + Guid.NewGuid().ToString("N"));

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
    public async Task ResticWorksThroughRcloneEvenWithSpaceInPath()
    {
        var programDir = Path.Combine(_root, "Program Files", "MyBackup"); // путь с пробелом, как на сервере
        Directory.CreateDirectory(programDir);
        var rclone = Path.Combine(programDir, "rclone.exe");
        File.Copy(TestPaths.Rclone, rclone);

        var conf = Path.Combine(_root, "rclone.conf");
        File.WriteAllText(conf, "[localtest]\ntype = local\n");
        var repo = Path.Combine(_root, "cloud", "MyBackup", "Ферма 1С"); // папка сервера: кириллица и пробел
        var src = Path.Combine(_root, "src");
        Directory.CreateDirectory(src);
        await File.WriteAllTextAsync(Path.Combine(src, "договор.txt"), "договор");

        // Переменные rclone из окружения службы не должны мешать: настройки берутся только из папки данных.
        Environment.SetEnvironmentVariable("RCLONE_CONFIG", Path.Combine(_root, "чужой.conf"));
        try
        {
            var runner = new ResticRunner(new ResticSettings
            {
                ExecutablePath = TestPaths.Restic, Repository = "rclone:localtest:" + repo, Password = "test-only-password",
                Host = "test-host", TempDirectory = Path.Combine(_root, "tmp"), CacheDirectory = Path.Combine(_root, "cache"),
                RcloneExecutable = rclone, RcloneConfigFile = conf,
            }, NullLogger.Instance);

            var init = await runner.InitAsync(CancellationToken.None);
            Assert.True(init.Success, init.ErrorMessage);
            var backup = await runner.BackupAsync(new ResticBackupRequest { Paths = [src], Tags = ["mybackup"] }, null, null, CancellationToken.None);
            Assert.Equal(ResticOutcome.Success, backup.Outcome);
            Assert.Single(await runner.SnapshotsAsync(null, CancellationToken.None));
            Assert.True(File.Exists(Path.Combine(repo, "config"))); // хранилище действительно в «облаке»

            var (exists, error) = await runner.RepositoryExistsAsync(CancellationToken.None);
            Assert.True(exists, error);
        }
        finally
        {
            Environment.SetEnvironmentVariable("RCLONE_CONFIG", null);
        }
    }

    [Fact]
    public async Task MissingRcloneGivesClearError()
    {
        var runner = new ResticRunner(new ResticSettings
        {
            ExecutablePath = TestPaths.Restic, Repository = "rclone:gdrive:MyBackup", Password = "p", Host = "h",
            TempDirectory = _root, RcloneExecutable = Path.Combine(_root, "нет", "rclone.exe"), RcloneConfigFile = Path.Combine(_root, "rclone.conf"),
        }, NullLogger.Instance);
        var e = await Assert.ThrowsAsync<FileNotFoundException>(() => runner.InitAsync(CancellationToken.None));
        Assert.Contains("rclone", e.Message);
    }
}
