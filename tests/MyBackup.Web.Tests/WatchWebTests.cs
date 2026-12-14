using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using MyBackup.Core.Config;
using MyBackup.Core.Sources;
using MyBackup.Core.Watch;

namespace MyBackup.Web.Tests;

/// <summary>Контроль баз в веб-интерфейсе: сводка, «В задачу», «Не напоминать».</summary>
public sealed class WatchWebTests : IDisposable
{
    private const string SqlSecret = "sql-secret";

    // Базы лежат вне папки тестового сервера: её целиком копирует источник «Docs».
    private readonly string _disk = Path.Combine(Path.GetTempPath(), "mybackup-watchweb-" + Guid.NewGuid().ToString("N"));
    private readonly string _sklad;

    public WatchWebTests()
    {
        _sklad = Path.Combine(_disk, "1С", "Склад");
        Directory.CreateDirectory(_sklad);
        File.WriteAllBytes(Path.Combine(_sklad, OneCBaseDiscovery.DatabaseFile), new byte[2048]);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_disk, true);
        }
        catch (IOException)
        {
        }
    }

    private TestWebHost Host() => new(
        configure: c =>
        {
            // SQL: копируется только buh — trade новая.
            var sql = c.Jobs[0].Sources.OfType<MsSqlSourceConfig>().Single();
            sql.Databases = ["buh"];
            c.Watch.LocalSql = false;
        },
        watch: new WatchProbes
        {
            UserLists = () => [new OneCBaseInfo("Склад", "file", _sklad, null, null, true, 2048, ["ivanov"])],
            ProfileFolders = _ => [],
            LocalSqlInstances = () => [],
            MsSqlDatabases = (_, _) => Task.FromResult<IReadOnlyList<SqlDatabaseInfo>>(
                [new SqlDatabaseInfo("buh", 1, "SIMPLE", "ONLINE", true), new SqlDatabaseInfo("trade", 1, "SIMPLE", "ONLINE", true)]),
        });

    private static async Task<JsonArray> CheckAsync(HttpClient client)
    {
        var r = await client.PostAsync("/api/watch/check", null);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var body = (await r.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.True(body["enabled"]!.GetValue<bool>());
        return body["result"]!["items"]!.AsArray();
    }

    private static async Task<JsonArray> StatusItemsAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<JsonObject>("/api/status"))!["watch"]!["items"]!.AsArray();

    [Fact]
    public async Task CheckShowsBasesOnDashboard()
    {
        await using var host = Host();
        var client = await host.LoggedInAsync();

        Assert.Null((await client.GetFromJsonAsync<JsonObject>("/api/watch"))!["last"]);
        Assert.Null((await client.GetFromJsonAsync<JsonObject>("/api/status"))!["watch"]);

        var items = await CheckAsync(client);
        Assert.Equal(["Склад", "trade"], items.Select(i => i!["name"]!.GetValue<string>()));
        var oneC = items[0]!;
        Assert.Equal(("oneC", _sklad, "ivanov"), (oneC["kind"]!.GetValue<string>(), oneC["where"]!.GetValue<string>(),
            oneC["users"]![0]!.GetValue<string>()));
        Assert.Equal(2, (await StatusItemsAsync(client)).Count);

        // Пароль из строки подключения SQL в ответ не попадает.
        Assert.DoesNotContain(SqlSecret, await (await client.PostAsync("/api/watch/check", null)).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task AddToJobSavesConfigAndKeepsSecrets()
    {
        await using var host = Host();
        var client = await host.LoggedInAsync();
        var items = await CheckAsync(client);

        var r = await client.PostAsJsonAsync("/api/watch/add", new { key = items[0]!["key"]!.GetValue<string>(), job = "test" });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("База 1С «Склад» добавлена в задачу «test»",
            (await r.Content.ReadFromJsonAsync<JsonObject>())!["message"]!.GetValue<string>());
        var base1C = host.Store.Current.Jobs[0].Sources.OfType<FileBase1CSourceConfig>().Single();
        Assert.Equal(_sklad, base1C.Path);
        Assert.Single(await StatusItemsAsync(client)); // со сводки пропала сразу

        r = await client.PostAsJsonAsync("/api/watch/add", new { key = "sql:./trade", job = "TEST" });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var sql = host.Store.Current.Jobs[0].Sources.OfType<MsSqlSourceConfig>().Single();
        Assert.Equal(["buh", "trade"], sql.Databases);
        Assert.Contains(SqlSecret, Secrets.Reveal(sql.ConnectionString)); // пароль SQL не заменился маской

        Assert.Empty(await CheckAsync(client));
    }

    [Fact]
    public async Task IgnoreHidesBaseUntilRemoved()
    {
        await using var host = Host();
        var client = await host.LoggedInAsync();
        await CheckAsync(client);

        var r = await client.PostAsJsonAsync("/api/watch/ignore", new { key = "sql:./trade" });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal(["sql:./trade"], host.Store.Current.Watch.Ignore);
        Assert.Equal(["Склад"], (await StatusItemsAsync(client)).Select(i => i!["name"]!.GetValue<string>()));
        Assert.Equal(["Склад"], (await CheckAsync(client)).Select(i => i!["name"]!.GetValue<string>()));
    }

    [Fact]
    public async Task WrongRequestsAreRejected()
    {
        await using var host = Host();
        var client = await host.LoggedInAsync();
        await CheckAsync(client);

        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/api/watch/add", new { key = "нет такой", job = "test" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/api/watch/add", new { key = "sql:./trade", job = "нет" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/watch/ignore", new { key = " " })).StatusCode);
        client.DefaultRequestHeaders.Remove(WebUi.CsrfHeader); // запрос с чужой страницы
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/watch/ignore", new { key = "x" })).StatusCode);
        Assert.Empty(host.Store.Current.Watch.Ignore);
    }
}
