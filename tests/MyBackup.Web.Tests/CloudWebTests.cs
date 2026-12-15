using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace MyBackup.Web.Tests;

/// <summary>Облако хранилища в веб-интерфейсе: вход не завершён, Google Диск общим ключом rclone.</summary>
public sealed class CloudWebTests
{
    // [gdrive] — настройку прервали ответом «n» (входа нет); [gshared] — вошли, но общим ключом rclone.
    private const string RcloneConf = """
        [gdrive]
        type = drive
        scope = drive.file

        [gshared]
        type = drive
        scope = drive.file
        token = {"access_token":"token-secret"}

        [gown]
        type = drive
        client_id = 1-x.apps.googleusercontent.com
        client_secret = client-secret-value
        token = {"access_token":"token-secret"}
        """;

    private static async Task<TestWebHost> HostAsync(string remote)
    {
        var host = new TestWebHost(configure: c =>
        {
            c.Restic.Repository = $"rclone:{remote}:MyBackup/srv";
            c.Restic.RcloneExecutable = Environment.ProcessPath!; // любой существующий файл: rclone здесь не запускается
        });
        Directory.CreateDirectory(host.Store.Current.ResolvedDataDirectory);
        await File.WriteAllTextAsync(host.Store.Current.RcloneConfigFile, RcloneConf);
        return host;
    }

    private static IEnumerable<string> Warnings(JsonObject status) =>
        status["warnings"]!.AsArray().Select(w => w!["text"]!.GetValue<string>());

    [Fact]
    public async Task UnfinishedSignInIsExplainedInsteadOfRcloneText()
    {
        await using var host = await HostAsync("gdrive");
        var client = await host.LoggedInAsync();
        const string problem = "Вход в облако «gdrive» не завершён — на сервере от имени администратора выполните MyBackup.exe cloud gdrive";

        var info = (await client.GetFromJsonAsync<JsonObject>("/api/rclone"))!;
        var remotes = info["remotes"]!.AsArray();
        Assert.Equal(["gdrive:False:True", "gshared:True:True", "gown:True:False"], remotes.Select(r =>
            $"{r!["name"]}:{r["signedIn"]!.GetValue<bool>()}:{r["sharedGoogleKey"]!.GetValue<bool>()}"));
        Assert.Equal("MyBackup.exe cloud gdrive gshared", remotes[1]!["command"]!.GetValue<string>());
        Assert.StartsWith("https://", info["ownKeyHelp"]!.GetValue<string>());
        Assert.DoesNotContain("token-secret", info.ToJsonString());
        Assert.DoesNotContain("client-secret-value", info.ToJsonString());

        Assert.Contains(problem, Warnings((await client.GetFromJsonAsync<JsonObject>("/api/status"))!));

        var check = (await (await client.PostAsync("/api/repository/check", null)).Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal(problem, check["error"]!.GetValue<string>());

        var init = await client.PostAsync("/api/repository/init", null);
        Assert.Equal(HttpStatusCode.BadRequest, init.StatusCode);
        Assert.Equal(problem, (await init.Content.ReadFromJsonAsync<JsonObject>())!["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task SharedGoogleKeyIsWarnedOnDashboard()
    {
        await using (var host = await HostAsync("gshared"))
        {
            var client = await host.LoggedInAsync();
            Assert.Contains(Warnings((await client.GetFromJsonAsync<JsonObject>("/api/status"))!),
                t => t.StartsWith("Google Диск «gshared» подключён общим ключом rclone", StringComparison.Ordinal));
        }

        await using (var host = await HostAsync("gown"))
        {
            var client = await host.LoggedInAsync();
            Assert.DoesNotContain(Warnings((await client.GetFromJsonAsync<JsonObject>("/api/status"))!),
                t => t.Contains("gown", StringComparison.Ordinal));
        }
    }
}
