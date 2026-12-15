using MyBackup.Core.Restic;

namespace MyBackup.Core.Tests;

public class RcloneConfiguratorTests
{
    private static RcloneQuestionOption Option(string name, string help = "", string def = "", params (string Value, string Help)[] examples) =>
        new() { Name = name, Help = help, DefaultStr = def, Examples = examples.Select(e => new RcloneExample(e.Value, e.Help)).ToList() };

    [Fact]
    public void ParsesRcloneJson()
    {
        var q = RcloneConfigurator.Parse("""
            NOTICE: something
            {
            	"State": "choose_type_done",
            	"Option": { "Name": "config_type", "Help": "Type of connection", "Default": "onedrive", "DefaultStr": "onedrive",
            	            "Examples": [ { "Value": "onedrive", "Help": "OneDrive Personal or Business" } ], "IsPassword": false },
            	"Error": "", "Result": ""
            }
            """);
        Assert.Equal("choose_type_done", q!.State);
        Assert.Equal("config_type", q.Option!.Name);
        Assert.Equal("onedrive", q.Option.Examples.Single().Value);
        Assert.Null(RcloneConfigurator.Parse("не json"));
    }

    [Fact]
    public void WorkAccountPicksOneDriveNotHiddenLibrary()
    {
        // Так выглядел список у рабочего аккаунта, где rclone по умолчанию выбрал первое — служебную библиотеку.
        var drives = Option("config_driveid", examples: [("b!cache", "PersonalCacheLibrary (business)"), ("b!docs", "OneDrive (business)")]);
        Assert.Equal("b!docs", RcloneConfigurator.AutoAnswer(drives));

        Assert.Equal("p1", RcloneConfigurator.PickDrive([new("p1", "OneDrive (personal)")]));
        Assert.Equal("x", RcloneConfigurator.PickDrive([new("cache", "PersonalCacheLibrary (business)"), new("x", "Documents (business)")]));
        Assert.Null(RcloneConfigurator.PickDrive([new("a", "Team A (documentLibrary)"), new("b", "Team B (documentLibrary)")])); // спросить
    }

    [Theory]
    [InlineData("Drive OK?\n\nFound drive \"root\" of type \"business\"\nURL: https://contoso-my.sharepoint.com/personal/ivan_contoso_com/Documents\n", true)]
    [InlineData("Drive OK?\n\nFound drive \"root\" of type \"personal\"\nURL: https://onedrive.live.com/?cid=abc\n", true)]
    [InlineData("Drive OK?\n\nFound drive \"root\" of type \"business\"\nURL: https://contoso-my.sharepoint.com/personal/ivan_contoso_com/Lists/PersonalCacheLibrary\n", false)]
    [InlineData("Drive OK?\n\nFound drive \"root\" of type \"documentLibrary\"\nURL: https://contoso.sharepoint.com/sites/Team/Shared%20Documents\n", false)]
    public void OnlyOwnFilesAreAcceptedWithoutAsking(string help, bool auto)
    {
        Assert.Equal(auto ? "true" : null, RcloneConfigurator.AutoAnswer(Option("config_drive_ok", help)));
        Assert.StartsWith("https://", RcloneConfigurator.DriveUrl(help));
    }

    [Fact]
    public void OtherAnswers()
    {
        Assert.Equal("true", RcloneConfigurator.AutoAnswer(Option("config_is_local", def: "true")));
        Assert.Equal("onedrive", RcloneConfigurator.AutoAnswer(Option("config_type", def: "onedrive", examples: [("sharepoint", "Root"), ("onedrive", "OneDrive")])));
        Assert.Equal("false", RcloneConfigurator.AutoAnswer(Option("config_change_team_drive", def: "false")));
        Assert.Null(RcloneConfigurator.AutoAnswer(Option("config_shared_client_id", def: "false"))); // решает пользователь
        Assert.Equal("x", RcloneConfigurator.AutoAnswer(Option("something_new", def: "x")));
        Assert.Null(RcloneConfigurator.AutoAnswer(Option("something_new")));
    }
}

/// <summary>Пошаговая настройка с настоящим rclone (без входа в облака).</summary>
public sealed class RcloneConfiguratorIntegrationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mybackup-rcq-" + Guid.NewGuid().ToString("N"));
    private string Conf => Path.Combine(_dir, "rclone.conf");

    public RcloneConfiguratorIntegrationTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, true);

    private Task<RcloneConfigResult> Run(string remote, IReadOnlyList<string> command, List<string> asked, List<string>? log = null) =>
        RcloneConfigurator.RunAsync(TestPaths.Rclone, Conf, remote, command, o =>
        {
            asked.Add(o.Name);
            return null;
        }, l => log?.Add(l), CancellationToken.None);

    [Fact]
    public async Task SimpleRemoteCompletes()
    {
        var asked = new List<string>();
        var r = await Run("lt", ["config", "create", "lt", "local"], asked);
        Assert.True(r.Success, r.Error);
        Assert.Empty(asked);
        Assert.Contains(Rclone.ListRemotes(Conf), x => x.Name == "lt" && x.Type == "local");
    }

    [Fact]
    public async Task ConnectedOneDriveWithDeadTokenStopsWithError()
    {
        File.WriteAllText(Conf, """
            [od]
            type = onedrive
            token = {"access_token":"fake","token_type":"Bearer","refresh_token":"fake","expiry":"2099-01-01T00:00:00Z"}
            drive_id = b!old
            drive_type = business
            """);
        var asked = new List<string>();
        var r = await Run("od", Rclone.ConnectArguments(Rclone.FindCloud("onedrive")!, "od", exists: true), asked);

        Assert.False(r.Success);
        Assert.False(string.IsNullOrEmpty(r.Error)); // без сети или с отказом Microsoft — ошибка, а не зависание
        Assert.Empty(asked); // тип подключения выбран автоматически, до вопросов человеку не дошло
    }

    [Fact]
    public async Task GoogleSharedClientIdIsLeftToUser()
    {
        var asked = new List<string>();
        var log = new List<string>();
        var r = await Run("gd", Rclone.ConnectArguments(Rclone.FindCloud("gdrive")!, "gd", exists: false), asked, log);

        Assert.False(r.Success); // пользователь (тест) не ответил — настройка прервана, браузер не открывался
        Assert.Equal(["config_shared_client_id"], asked);
        // rclone.conf ещё не было — служебное «Config file … not found» человеку не показываем.
        Assert.DoesNotContain(log, Rclone.IsNoConfigNotice);
        // Прерванная настройка оставляет [gd] без токена — поэтому cloud gdrive смотрит на токен, а не на имя.
        Assert.Contains(Rclone.ListRemotes(Conf), x => x.Name == "gd");
        Assert.Null(Rclone.RemoteOption(Conf, "gd", "token"));
    }

    [Theory]
    [InlineData("123456789012-abcdefghijklmnop.apps.googleusercontent.com", true)]
    [InlineData("  123-x.apps.googleusercontent.com  ", true)]
    [InlineData("GOCSPX-secretvalue", false)] // секрет вместо ID
    [InlineData(".apps.googleusercontent.com", false)]
    [InlineData("123 456.apps.googleusercontent.com", false)]
    [InlineData("", false)]
    public void GoogleClientIdIsRecognized(string id, bool expected) => Assert.Equal(expected, Rclone.LooksLikeGoogleClientId(id));

    [Fact]
    public void MissingConfigNoticeIsRecognized()
    {
        Assert.True(Rclone.IsNoConfigNotice(@"2026/12/14 13:12:04 NOTICE: Config file ""C:\\ProgramData\\MyBackup\\rclone.conf"" not found - using defaults"));
        Assert.False(Rclone.IsNoConfigNotice("2026/12/14 13:12:05 NOTICE: Make sure your Redirect URL is set to \"http://127.0.0.1:53682/\""));
        Assert.False(Rclone.IsNoConfigNotice("ERROR : config file not found"));
    }
}
