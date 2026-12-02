using Microsoft.Extensions.Logging.Abstractions;
using MyBackup.Core.Config;
using MyBackup.Core.Notifications;

namespace MyBackup.Core.Tests;

public class TelegramHubTests
{
    [Fact]
    public void BadProxyTurnsTelegramOffInsteadOfThrowing()
    {
        // Раньше прокси «не адрес», сохранённый в веб-интерфейсе, ронял всю службу вместе с копированием.
        var dir = Path.Combine(Path.GetTempPath(), "mybackup-tg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var config = new AppConfig { Telegram = { Enabled = true, BotToken = "1:x", Proxy = "плохой прокси" } };
            using var hub = new TelegramHub(new ConfigStore(Path.Combine(dir, "config.json"), config), NullLogger.Instance);

            Assert.Null(hub.GetClient(out var key));
            Assert.Equal("", key);
            Assert.Null(hub.GetClient()); // повторно — тоже без исключения

            config.Telegram.Proxy = null; // исправили настройки — Telegram снова работает
            Assert.NotNull(hub.GetClient());
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("dpapi:ЗАМЕНИТЕ")]
    public void NoTokenMeansNoClient(string token)
    {
        var config = new AppConfig { Telegram = { Enabled = true, BotToken = token } };
        using var hub = new TelegramHub(new ConfigStore(Path.Combine(Path.GetTempPath(), "nonexistent-" + Guid.NewGuid().ToString("N"), "c.json"), config),
            NullLogger.Instance);
        Assert.Null(hub.GetClient());
    }
}
