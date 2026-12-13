using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using MyBackup.Core.Config;

namespace MyBackup.Web.Tests;

/// <summary>Места для копий и задачи-синхронизации в веб-интерфейсе.</summary>
public class PlacesWebTests
{
    [Fact]
    public async Task PlacePasswordIsMaskedAndKeptAndPlaceCanBeTested()
    {
        var target = Path.Combine(Path.GetTempPath(), "mybackup-place-" + Guid.NewGuid().ToString("N")[..8]);
        await using var host = new TestWebHost(configure: c =>
        {
            c.Places =
            [
                new PlaceConfig { Name = "NAS", Path = target },
                new PlaceConfig { Name = "FTP", Type = PlaceConfig.Ftp, Host = "nas", User = "backup", Password = Secrets.Protect("ftp-secret") },
            ];
            c.Jobs[0].Copy = new FileCopyConfig { Place = "NAS", KeepDays = 5 };
            c.Jobs.Add(new JobConfig { Name = "обмен", Sync = new SyncConfig { Source = target, Place = "FTP", Mode = "mirror" } });
        });
        try
        {
            var client = await host.LoggedInAsync();
            var raw = await client.GetStringAsync("/api/config");
            Assert.DoesNotContain("ftp-secret", raw);
            var config = JsonNode.Parse(raw)!["config"]!;
            Assert.Equal(ConfigMasking.Mask, config["places"]![1]!["password"]!.GetValue<string>());
            Assert.Equal(5, config["jobs"]![0]!["copy"]!["keepDays"]!.GetValue<int>());
            Assert.Equal("mirror", config["jobs"]![1]!["sync"]!["mode"]!.GetValue<string>());

            // Переименование места в браузере (вместе со ссылкой в задаче) не теряет пароль.
            config["places"]![1]!["name"] = "FTP на NAS";
            config["jobs"]![1]!["sync"]!["place"] = "FTP на NAS";
            var put = await client.PutAsync("/api/config", JsonContent.Create(config));
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            Assert.Equal("ftp-secret", Secrets.Reveal(host.Store.Current.Places[1].Password));
            Assert.DoesNotContain("ftp-secret", File.ReadAllText(host.Store.FilePath));

            var status = JsonNode.Parse(await client.GetStringAsync("/api/status"))!;
            Assert.Equal("backup", status["jobs"]![0]!["kind"]!.GetValue<string>());
            Assert.Equal("sync", status["jobs"]![1]!["kind"]!.GetValue<string>());

            // Проверка места — по сохранённым настройкам.
            var ok = JsonNode.Parse(await (await client.PostAsJsonAsync("/api/places/test", new { name = "nas" })).Content.ReadAsStringAsync())!;
            Assert.True(ok["ok"]!.GetValue<bool>());
            Assert.Equal(target, ok["location"]!.GetValue<string>());
            Assert.Empty(Directory.GetFileSystemEntries(target));

            var missing = await client.PostAsJsonAsync("/api/places/test", new { name = "нет такого" });
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }
        finally
        {
            if (Directory.Exists(target)) Directory.Delete(target, true);
        }
    }

    [Fact]
    public async Task BrokenCopyPlaceDoesNotBlockTheJob()
    {
        await using var host = new TestWebHost(configure: c => c.Jobs[0].Copy = new FileCopyConfig { Place = "удалённое место" });
        var client = await host.LoggedInAsync();
        var status = JsonNode.Parse(await client.GetStringAsync("/api/status"))!;
        Assert.Empty(status["jobs"]![0]!["blockingErrors"]!.AsArray());
        Assert.Contains(status["configErrors"]!.AsArray(), e => e!.GetValue<string>().Contains("удалённое место", StringComparison.Ordinal));
    }
}
