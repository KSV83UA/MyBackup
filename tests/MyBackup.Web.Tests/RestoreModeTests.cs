using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using MyBackup.Core.Config;
using MyBackup.Core.Restic;

namespace MyBackup.Web.Tests;

/// <summary>Режим восстановления (MyBackup.exe restore) и памятка на случай аварии.</summary>
public class RestoreModeTests
{
    [Fact]
    public async Task RestoreModeHasOnlySnapshotsAndRestore()
    {
        await using var host = new TestWebHost(restoreMode: true);
        var client = await host.LoggedInAsync();

        var session = await client.GetFromJsonAsync<JsonObject>("/api/session");
        Assert.True(session!["restoreMode"]!.GetValue<bool>());
        Assert.Equal("OneDrive · MyBackup/Склад", session["storage"]!.GetValue<string>());
        Assert.EndsWith(@"\Восстановление", session["defaultRestoreFolder"]!.GetValue<string>());

        // Ни настроек, ни задач, ни копирования, ни памятки с паролем — только чтение хранилища.
        foreach (var url in new[] { "/api/status", "/api/config", "/api/history", "/api/rclone" })
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(url)).StatusCode);
        foreach (var url in new[] { "/api/jobs/test/run", "/api/current/cancel", "/api/repository/init", "/api/snapshots/rename-host", "/api/emergency", "/api/password", "/api/watch/check", "/api/watch/ignore", "/api/watch/add" })
            Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(url, new { })).StatusCode);

        Assert.Null((await client.GetFromJsonAsync<JsonObject>("/api/restore"))!["restore"]);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/api/restore/cancel", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Client().GetAsync("/api/restore")).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/api/disconnect", null)).StatusCode);
        Assert.True(host.Disconnected);
    }

    [Fact]
    public async Task ServerHasNoRestoreToFolder()
    {
        await using var host = new TestWebHost();
        var client = await host.LoggedInAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/restore")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/api/disconnect", null)).StatusCode);
        Assert.False((await client.GetFromJsonAsync<JsonObject>("/api/session"))!["restoreMode"]!.GetValue<bool>());
    }

    [Fact]
    public async Task RestoreRequestIsValidated()
    {
        await using var host = new TestWebHost(restoreMode: true);
        var client = await host.LoggedInAsync();
        var existing = Path.Combine(host.Root, "out", "Уже есть");
        Directory.CreateDirectory(existing);

        async Task<HttpStatusCode> Post(object body) => (await client.PostAsJsonAsync("/api/restore", body)).StatusCode;
        Assert.Equal(HttpStatusCode.BadRequest, await Post(new { snapshot = "zzz", path = "/", folder = host.Root, name = "x" }));
        Assert.Equal(HttpStatusCode.BadRequest, await Post(new { snapshot = "a2a91978", path = "/C/../x", folder = host.Root, name = "x" }));
        Assert.Equal(HttpStatusCode.BadRequest, await Post(new { snapshot = "a2a91978", path = "/", folder = "out", name = "x" }));
        Assert.Equal(HttpStatusCode.BadRequest, await Post(new { snapshot = "a2a91978", path = "/", folder = "", name = "x" }));
        // Существующее не перезаписывается — ни папка, ни файл.
        Assert.Equal(HttpStatusCode.Conflict, await Post(new { snapshot = "a2a91978", path = "/", folder = Path.Combine(host.Root, "out"), name = "Уже есть" }));
        Assert.Null((await client.GetFromJsonAsync<JsonObject>("/api/restore"))!["restore"]);
    }

    [Fact]
    public async Task EmergencySheetNeedsPasswordAgain()
    {
        await using var host = new TestWebHost();
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await host.Client().PostAsJsonAsync("/api/emergency", new { password = TestWebHost.Password })).StatusCode);

        var client = await host.LoggedInAsync();
        var wrong = await client.PostAsJsonAsync("/api/emergency", new { password = "не тот" });
        Assert.Equal(HttpStatusCode.Forbidden, wrong.StatusCode); // не 401: сеанс не завершается
        Assert.DoesNotContain(TestWebHost.RepoPassword, await wrong.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/status")).StatusCode);

        var sheet = await (await client.PostAsJsonAsync("/api/emergency", new { password = TestWebHost.Password })).Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("test-server", sheet!["serverName"]!.GetValue<string>());
        Assert.Equal(TestWebHost.RepoPassword, sheet["password"]!.GetValue<string>());
        Assert.Equal("rest:https://backup:repo-url-secret@backup.example:8000/test/", sheet["repository"]!.GetValue<string>());
        Assert.Equal("aws-secret", sheet["environment"]!["AWS_SECRET_ACCESS_KEY"]!.GetValue<string>());
        Assert.Null(sheet["cloud"]);
    }

    [Fact]
    public async Task EmergencySheetForGoogleDriveWithOwnKey()
    {
        await using var host = new TestWebHost(configure: c => c.Restic.Repository = "rclone:gdrive:MyBackup/Склад");
        File.WriteAllText(host.Store.Current.RcloneConfigFile,
            "[gdrive]\ntype = drive\nclient_id = 123.apps.googleusercontent.com\nclient_secret = s3cr3t\nscope = drive.file\ntoken = {\"access_token\":\"не для браузера\"}\n");
        var client = await host.LoggedInAsync();

        var json = await (await client.PostAsJsonAsync("/api/emergency", new { password = TestWebHost.Password })).Content.ReadAsStringAsync();
        Assert.DoesNotContain("access_token", json);
        var cloud = JsonNode.Parse(json)!["cloud"]!;
        Assert.Equal("Google Диск", cloud["title"]!.GetValue<string>());
        Assert.Equal("MyBackup/Склад", cloud["folder"]!.GetValue<string>());
        Assert.Equal("123.apps.googleusercontent.com", cloud["clientId"]!.GetValue<string>());
        Assert.Equal("s3cr3t", cloud["clientSecret"]!.GetValue<string>());
    }

    [Fact]
    public async Task WrongEmergencyPasswordIsThrottled()
    {
        await using var host = new TestWebHost();
        var client = await host.LoggedInAsync();
        for (var i = 0; i < 5; i++) await client.PostAsJsonAsync("/api/emergency", new { password = "не тот" });
        var r = await client.PostAsJsonAsync("/api/emergency", new { password = TestWebHost.Password });
        Assert.Equal(HttpStatusCode.TooManyRequests, r.StatusCode);
    }

    /// <summary>Настоящий restic: копия папки, затем восстановление папки и файла из браузера.</summary>
    [Fact]
    public async Task FolderAndFileAreRestoredFromBrowser()
    {
        var root = Path.Combine(Path.GetTempPath(), "mybackup-wr-" + Guid.NewGuid().ToString("N"));
        var src = Path.Combine(root, "src");
        Directory.CreateDirectory(Path.Combine(src, "Отчёты"));
        await File.WriteAllTextAsync(Path.Combine(src, "Отчёты", "март.txt"), "отчёт за март");
        await File.WriteAllTextAsync(Path.Combine(src, "база.dt"), new string('x', 50_000));
        var repo = Path.Combine(root, "repo");
        var restic = FindRestic();

        // Копию делает «сервер» со своим именем; на компьютере оператора видны снимки всех серверов.
        var server = new ResticRunner(new ResticSettings
        {
            ExecutablePath = restic, Repository = repo, Password = "test-only-password", Host = "Склад",
            CacheDirectory = Path.Combine(root, "cache"), TempDirectory = Path.Combine(root, "tmp"),
        }, NullLogger.Instance);
        Assert.True((await server.InitAsync(CancellationToken.None)).Success);
        var backup = await server.BackupAsync(new ResticBackupRequest { Paths = [src], Tags = ["mybackup", "name:Документы"] }, null, null, CancellationToken.None);
        Assert.Equal(ResticOutcome.Success, backup.Outcome);
        var id = backup.Summary!.SnapshotId!;
        var srcPath = "/" + src.Replace(":", "").Replace('\\', '/');

        try
        {
            await using var host = new TestWebHost(restoreMode: true, configure: c =>
            {
                c.ServerName = "";
                c.Jobs = [];
                c.Restic = new ResticConfig { Executable = restic, Repository = repo, Password = "test-only-password" };
            });
            var client = await host.LoggedInAsync();

            var snapshots = await client.GetFromJsonAsync<JsonArray>("/api/snapshots");
            Assert.Equal("Склад", Assert.Single(snapshots!)!["hostname"]!.GetValue<string>());

            var output = Path.Combine(root, "Восстановление");
            var started = await client.PostAsJsonAsync("/api/restore", new { snapshot = id, path = srcPath + "/", folder = output, name = "Документы (05.12.2026 01-00)" });
            Assert.Equal(HttpStatusCode.OK, started.StatusCode);
            var done = await WaitAsync(client);
            Assert.Null(done["error"]);
            Assert.False(done["isFile"]!.GetValue<bool>());
            var target = Path.Combine(output, "Документы (05.12.2026 01-00)");
            Assert.Equal(target, done["target"]!.GetValue<string>());
            Assert.Equal("отчёт за март", await File.ReadAllTextAsync(Path.Combine(target, "Отчёты", "март.txt")));

            // Тот же адрес второй раз — отказ, ничего не перезаписывается.
            Assert.Equal(HttpStatusCode.Conflict,
                (await client.PostAsJsonAsync("/api/restore", new { snapshot = id, path = srcPath, folder = output, name = "Документы (05.12.2026 01-00)" })).StatusCode);

            // Файл: тип и размер сервер узнаёт по снимку; несуществующая папка назначения создаётся.
            var fileFolder = Path.Combine(output, "базы");
            Assert.Equal(HttpStatusCode.OK,
                (await client.PostAsJsonAsync("/api/restore", new { snapshot = id, path = srcPath + "/база.dt", folder = fileFolder, name = "база (05.12.2026 01-00).dt" })).StatusCode);
            done = await WaitAsync(client);
            Assert.Null(done["error"]);
            Assert.True(done["isFile"]!.GetValue<bool>());
            Assert.Equal(50_000, new FileInfo(Path.Combine(fileFolder, "база (05.12.2026 01-00).dt")).Length);
            Assert.Equal(50_000, done["totalBytes"]!.GetValue<long>());

            Assert.Equal(HttpStatusCode.NotFound,
                (await client.PostAsJsonAsync("/api/restore", new { snapshot = id, path = srcPath + "/нет.txt", folder = output, name = "нет.txt" })).StatusCode);
        }
        finally
        {
            try
            {
                Directory.Delete(root, true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static async Task<JsonObject> WaitAsync(HttpClient client)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromMinutes(2))
        {
            var r = (await client.GetFromJsonAsync<JsonObject>("/api/restore"))!["restore"]!.AsObject();
            if (!r["running"]!.GetValue<bool>()) return r;
            await Task.Delay(200);
        }

        throw new TimeoutException("восстановление не закончилось за 2 минуты");
    }

    private static string FindRestic()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "MyBackup.slnx"))) dir = dir.Parent;
        var path = Path.Combine(dir?.FullName ?? ".", "tools", "restic", "restic.exe");
        if (!File.Exists(path)) throw new InvalidOperationException($"Для теста положите restic.exe в {path}");
        return path;
    }
}
