using System.Text;
using MyBackup.Core.Jobs;
using MyBackup.Core.Util;

namespace MyBackup.Core.Notifications;

/// <summary>Текст отчёта для Telegram (HTML) и для консоли.</summary>
public static class ReportFormatter
{
    public const int TelegramLimit = 4000;

    public static string Icon(UnitStatus s) => s switch
    {
        UnitStatus.Ok => "✅",
        UnitStatus.Warning => "⚠️",
        UnitStatus.Failed => "❌",
        _ => "⏭",
    };

    public static string ToTelegramHtml(RunReport r)
    {
        var sb = new StringBuilder();
        var started = r.Started.ToLocalTime();
        var finished = r.Finished.ToLocalTime();
        sb.Append(Icon(r.Status)).Append(" <b>").Append(Fmt.HtmlEscape(r.ServerName)).Append("</b> · ")
            .Append(Fmt.HtmlEscape(r.JobName)).Append(" · ")
            .Append(started.ToString("dd.MM HH:mm", Fmt.Ru)).Append('–').Append(finished.ToString("HH:mm", Fmt.Ru))
            .Append(" (").Append(Fmt.Duration(finished - started)).Append(')').AppendLine();

        foreach (var u in r.Units)
        {
            sb.Append(Icon(u.Status)).Append(' ').Append(Fmt.HtmlEscape(u.Title)).Append(" — ")
                .Append(Fmt.HtmlEscape(Detail(u))).AppendLine();
            foreach (var n in u.Notes.Take(3)) sb.Append("    · ").Append(Fmt.HtmlEscape(Fmt.Truncate(n, 200))).AppendLine();
            if (CopyLine(u.Copy) is { } copy)
            {
                sb.Append("    ").Append(Fmt.HtmlEscape(copy)).AppendLine();
                foreach (var n in u.Copy!.Notes.Take(2)) sb.Append("        · ").Append(Fmt.HtmlEscape(Fmt.Truncate(n, 200))).AppendLine();
            }
        }

        foreach (var n in r.Notes.Take(5)) sb.Append("ℹ️ ").Append(Fmt.HtmlEscape(Fmt.Truncate(n, 300))).AppendLine();

        sb.Append("Передано: ").Append(Fmt.Size(r.TotalUploaded));
        if (r.TotalRetries > 0) sb.Append(" · повторов после обрывов: ").Append(r.TotalRetries);

        var text = sb.ToString();
        return text.Length <= TelegramLimit ? text : text[..TelegramLimit] + "\n…";
    }

    public static string ToPlainText(RunReport r)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{Icon(r.Status)} {r.ServerName} · {r.JobName} · {r.Started.ToLocalTime():dd.MM HH:mm}–{r.Finished.ToLocalTime():HH:mm}");
        foreach (var u in r.Units)
        {
            sb.AppendLine($"  {Icon(u.Status)} {u.Title} — {Detail(u)}");
            foreach (var n in u.Notes) sb.AppendLine($"      · {n}");
            if (CopyLine(u.Copy) is { } copy)
            {
                sb.AppendLine($"      {copy}");
                foreach (var n in u.Copy!.Notes) sb.AppendLine($"          · {n}");
            }
        }

        foreach (var n in r.Notes) sb.AppendLine($"  ℹ️ {n}");
        sb.Append($"  Передано: {Fmt.Size(r.TotalUploaded)}, повторов: {r.TotalRetries}");
        return sb.ToString();
    }

    /// <summary>Короткая строка «последний запуск» для /status.</summary>
    public static string OneLine(RunReport r) =>
        $"{Icon(r.Status)} {r.JobName} {r.Started.ToLocalTime().ToString("dd.MM HH:mm", Fmt.Ru)}–{r.Finished.ToLocalTime().ToString("HH:mm", Fmt.Ru)}";

    private static string Detail(UnitResult u)
    {
        if (u.SourceType == Copies.SyncRunner.SourceType || u.Status is UnitStatus.Failed or UnitStatus.Skipped)
            return Fmt.Truncate(u.Message ?? "", 300);
        var size = $"{Fmt.Size(u.BytesProcessed)}, новых {Fmt.Size(u.DataAddedPacked)}";
        return u.Message is null ? size : $"{size}; {u.Message}";
    }

    /// <summary>«↳ ✅ копия в «NAS»: 12 ГБ → 1,5 ГБ» — для единицы с копией обычными файлами.</summary>
    public static string? CopyLine(CopyResult? c)
    {
        if (c is null) return null;
        if (c.Status == UnitStatus.Failed) return $"↳ {Icon(c.Status)} копия в «{c.Place}» не сделана: {Fmt.Truncate(c.Message ?? "", 300)}";
        var size = c.BytesWritten > 0 && c.BytesWritten < c.Bytes * 0.95
            ? $"{Fmt.Size(c.Bytes)} → {Fmt.Size(c.BytesWritten)}"
            : Fmt.Size(c.BytesWritten);
        return $"↳ {Icon(c.Status)} копия в «{c.Place}»: {size}{(c.Message is null ? "" : "; " + c.Message)}";
    }
}
