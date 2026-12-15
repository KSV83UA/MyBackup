using System.Diagnostics;
using System.Text;
using System.Text.Json;
using MyBackup.Core.Util;

namespace MyBackup.Core.Restic;

/// <summary>Вопрос пошаговой настройки rclone (rclone config … --non-interactive).</summary>
public sealed class RcloneQuestion
{
    public string State { get; set; } = "";
    public RcloneQuestionOption? Option { get; set; }
    public string Error { get; set; } = "";
}

public sealed class RcloneQuestionOption
{
    public string Name { get; set; } = "";
    public string Help { get; set; } = "";
    public string DefaultStr { get; set; } = "";
    public List<RcloneExample> Examples { get; set; } = [];
    public bool IsPassword { get; set; }
}

public sealed record RcloneExample(string Value, string Help);

public sealed record RcloneConfigResult(bool Success, string? Error, string? DriveUrl);

/// <summary>
/// Подключение облака через пошаговую настройку rclone: вместо ответов «по умолчанию» на каждый вопрос
/// отвечаем осознанно. Главное — выбор хранилища OneDrive: у рабочих аккаунтов Microsoft их несколько,
/// и первым в списке бывает скрытая служебная библиотека PersonalCacheLibrary, в которой копий не видно.
/// </summary>
public static class RcloneConfigurator
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public static RcloneQuestion? Parse(string stdout)
    {
        var start = stdout.IndexOf('{');
        if (start < 0) return null;
        try
        {
            return JsonSerializer.Deserialize<RcloneQuestion>(stdout[start..], Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Ответ без участия человека; null — спросить пользователя.</summary>
    public static string? AutoAnswer(RcloneQuestionOption option)
    {
        var values = option.Examples.Select(e => e.Value).ToList();
        switch (option.Name)
        {
            case "config_is_local":
                return "true"; // вход через браузер на этом же компьютере
            case "config_type":
                return values.Contains("onedrive") ? "onedrive" : null; // личный или рабочий OneDrive, не сайт SharePoint
            case "config_driveid":
                return PickDrive(option.Examples);
            case "config_drive_ok":
                return LooksLikeOwnOneDrive(option.Help) ? "true" : null;
            case "config_change_team_drive":
                return "false"; // не общий диск Google
            case "config_shared_client_id":
                return null; // решение пользователя: общий ключ rclone выводится из эксплуатации
            default:
                return option.DefaultStr.Length > 0 ? option.DefaultStr : null;
        }
    }

    /// <summary>Хранилище «OneDrive», а не служебные библиотеки; если однозначно выбрать нельзя — null.</summary>
    public static string? PickDrive(IReadOnlyList<RcloneExample> drives)
    {
        var usable = drives.Where(d => !d.Help.Contains("PersonalCacheLibrary", StringComparison.OrdinalIgnoreCase)).ToList();
        var oneDrive = usable.Where(d => d.Help.StartsWith("OneDrive (", StringComparison.OrdinalIgnoreCase)).ToList();
        if (oneDrive.Count == 1) return oneDrive[0].Value;
        return usable.Count == 1 ? usable[0].Value : null;
    }

    /// <summary>Адрес хранилища из вопроса «Drive OK?» (строка URL: …).</summary>
    public static string? DriveUrl(string help)
    {
        var line = help.Split('\n').FirstOrDefault(l => l.TrimStart().StartsWith("URL:", StringComparison.OrdinalIgnoreCase));
        return line?.Trim()[4..].Trim();
    }

    /// <summary>«Мои файлы» рабочего OneDrive (…-my.sharepoint.com/personal/…/Documents) или личный OneDrive.</summary>
    public static bool LooksLikeOwnOneDrive(string help)
    {
        var url = DriveUrl(help);
        if (url is null) return false;
        if (url.Contains("onedrive.live.com", StringComparison.OrdinalIgnoreCase)) return true;
        return url.Contains("-my.sharepoint.com/personal/", StringComparison.OrdinalIgnoreCase)
               && url.TrimEnd('/').EndsWith("/Documents", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Проходит настройку до конца. stderr rclone (ссылка для входа, предупреждения) идёт в <paramref name="log"/>,
    /// вопросы без автоматического ответа — в <paramref name="ask"/> (null — прервать).
    /// </summary>
    public static async Task<RcloneConfigResult> RunAsync(string rclone, string configFile, string remote,
        IReadOnlyList<string> firstCommand, Func<RcloneQuestionOption, string?> ask, Action<string> log, CancellationToken ct)
    {
        var args = firstCommand.ToList();
        string? driveUrl = null;
        for (var step = 0; step < 30; step++)
        {
            var stdout = new StringBuilder();
            var psi = new ProcessStartInfo(rclone);
            foreach (var a in args.Append("--non-interactive")) psi.ArgumentList.Add(a);
            foreach (var key in psi.Environment.Keys.Where(k => k.StartsWith("RCLONE_", StringComparison.OrdinalIgnoreCase)).ToList())
                psi.Environment.Remove(key);
            psi.Environment["RCLONE_CONFIG"] = configFile;

            var code = await ProcessRunner.RunAsync(psi, l => stdout.AppendLine(l), l =>
            {
                if (!Rclone.IsNoConfigNotice(l)) log(l); // первое подключение: файла настроек ещё нет — это нормально
            }, ct).ConfigureAwait(false);
            var question = Parse(stdout.ToString());
            if (question is null) return new RcloneConfigResult(false, $"rclone завершился с кодом {code} без ответа", driveUrl);

            if (question.Option is null)
            {
                // Конец настройки — или ошибка, после которой rclone предлагает ввести всё вручную.
                return question.Error.Length > 0
                    ? new RcloneConfigResult(false, question.Error, driveUrl)
                    : new RcloneConfigResult(question.State.Length == 0 && code == 0, null, driveUrl);
            }

            if (question.Option.Name == "config_drive_ok") driveUrl = DriveUrl(question.Option.Help);
            var answer = AutoAnswer(question.Option) ?? ask(question.Option);
            if (answer is null) return new RcloneConfigResult(false, "настройка прервана", driveUrl);

            args = ["config", "update", remote, "--continue", "--state", question.State, "--result", answer];
        }

        return new RcloneConfigResult(false, "слишком много шагов настройки", driveUrl);
    }
}
