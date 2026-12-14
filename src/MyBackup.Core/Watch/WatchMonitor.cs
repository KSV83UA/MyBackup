using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using MyBackup.Core.Config;
using MyBackup.Core.Notifications;
using MyBackup.Core.Util;

namespace MyBackup.Core.Watch;

/// <summary>
/// Контроль баз в службе: последний результат проверки для веб-интерфейса и Telegram, память о том, какие базы
/// уже найдены (watch-state.json), и сообщение в Telegram о каждой новой базе без копии — один раз.
/// Если базу добавили в задачу, а потом убрали, о ней снова придёт сообщение.
/// </summary>
public sealed class WatchMonitor(ConfigStore store, INotifier notifier, ILogger logger, BaseWatch? watch = null)
{
    private const int MaxLines = 15;

    private static readonly JsonSerializerOptions StateJson =
        new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly BaseWatch _watch = watch ?? new BaseWatch();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile WatchResult? _last;
    private string _lastErrors = "";

    /// <summary>Последняя проверка; null — контроль выключен или ещё не проверял.</summary>
    public WatchResult? Last => store.Current.Watch.Enabled ? _last : null;

    /// <summary>Идёт проверка.</summary>
    public bool Running => _gate.CurrentCount == 0;

    /// <summary>
    /// Проверить сейчас. Если контроль включён — запомнить найденное и сообщить в Telegram о новых базах;
    /// если выключен — только показать (без памяти и сообщений).
    /// </summary>
    public async Task<WatchResult> CheckAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var cfg = store.Current;
            var found = await _watch.FindAsync(cfg, ct).ConfigureAwait(false);
            if (!cfg.Watch.Enabled) return found;

            var file = cfg.WatchStateFile;
            var known = LoadState(file);
            var items = found.Items
                .Select(i => i with { FirstSeen = known.TryGetValue(i.Key, out var at) ? at : found.CheckedAt })
                .ToList();
            var fresh = items.Where(i => !known.ContainsKey(i.Key)).ToList();
            SaveState(file, items);
            var result = found with { Items = items };
            _last = result;

            var errors = string.Join("\n", found.Errors);
            if (errors != _lastErrors && found.Errors.Count > 0)
                logger.LogWarning("Контроль баз: не удалось проверить: {Errors}", string.Join("; ", found.Errors));
            _lastErrors = errors;

            if (fresh.Count > 0)
            {
                logger.LogWarning("Контроль баз: не копируются ({Count}): {List}", fresh.Count,
                    string.Join("; ", fresh.Select(i => i.Describe())));
                // Не ждём: при недоступном Telegram повторы идут минутами, а проверку ждут сводка и кнопка «Проверить».
                _ = SendAsync(FormatNew(cfg.ServerName, fresh));
            }

            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task SendAsync(string html)
    {
        try
        {
            await notifier.NotifyAsync(html, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            logger.LogWarning("Контроль баз: сообщение в Telegram не отправлено: {Error}", e.Message);
        }
    }

    /// <summary>Убрать базу из последнего результата (добавлена в задачу или «не напоминать») — сводка обновится сразу.</summary>
    public void Forget(string key)
    {
        if (_last is not { } last) return;
        _last = last with { Items = last.Items.Where(i => !i.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).ToList() };
    }

    /// <summary>Сообщение в Telegram о новых базах без копии.</summary>
    public static string FormatNew(string serverName, IReadOnlyList<WatchItem> items)
    {
        var sb = new StringBuilder("🔎 <b>").Append(E(serverName)).Append("</b>: ")
            .Append(items.Count == 1 ? "новая база не копируется" : "новые базы не копируются").AppendLine();
        AppendLines(sb, items);
        sb.Append("Добавьте в задачу или отметьте «Не напоминать» на сводке веб-интерфейса.");
        return sb.ToString();
    }

    /// <summary>Ответ на /bases.</summary>
    public static string FormatList(string serverName, WatchResult? result)
    {
        if (result is null) return "Контроль баз выключен или ещё не проверял сервер.";
        var at = result.CheckedAt.ToLocalTime().ToString("dd.MM HH:mm", Fmt.Ru);
        var sb = new StringBuilder();
        if (result.Items.Count == 0)
        {
            sb.Append("✅ <b>").Append(E(serverName)).Append("</b>: все найденные базы копируются (проверено ").Append(at).Append(')');
        }
        else
        {
            sb.Append("⚠️ <b>").Append(E(serverName)).Append("</b>: не копируются (").Append(result.Items.Count).Append(')').AppendLine();
            AppendLines(sb, result.Items);
            sb.Append("Проверено ").Append(at);
        }

        if (result.Errors.Count > 0)
            sb.AppendLine().Append("Не удалось проверить: ").Append(E(string.Join("; ", result.Errors)));
        return sb.ToString();
    }

    private static void AppendLines(StringBuilder sb, IReadOnlyList<WatchItem> items)
    {
        foreach (var i in items.Take(MaxLines)) sb.Append("• ").Append(Line(i)).AppendLine();
        if (items.Count > MaxLines) sb.Append("…и ещё ").Append(items.Count - MaxLines).AppendLine();
    }

    private static string Line(WatchItem i)
    {
        var sb = new StringBuilder();
        switch (i.Kind)
        {
            case WatchItem.OneC:
                sb.Append("1С <b>").Append(E(i.Name)).Append("</b> — <code>").Append(E(i.Where)).Append("</code>");
                break;
            default:
                sb.Append(i.Kind == WatchItem.MsSql ? "SQL <b>" : "PostgreSQL <b>").Append(E(i.Name)).Append("</b> на ").Append(E(i.Where));
                break;
        }

        if (i.SizeBytes is { } size) sb.Append(", ").Append(Fmt.Size(size));
        if (i.Users.Count > 0)
        {
            sb.Append(" (в списке у: ").Append(E(string.Join(", ", i.Users.Take(5))));
            if (i.Users.Count > 5) sb.Append(" и ещё ").Append(i.Users.Count - 5);
            sb.Append(')');
        }

        if (i.Note is not null) sb.Append(" — ").Append(E(i.Note));
        return sb.ToString();
    }

    private static string E(string? s) => Fmt.HtmlEscape(s);

    private Dictionary<string, DateTimeOffset> LoadState(string file)
    {
        try
        {
            if (File.Exists(file))
                return new Dictionary<string, DateTimeOffset>(
                    JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(File.ReadAllText(file)) ?? [],
                    StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning("Контроль баз: не прочитан {File}: {Error}", file, e.Message);
        }

        return new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
    }

    private void SaveState(string file, IEnumerable<WatchItem> items)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var temp = file + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(
                items.GroupBy(i => i.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().FirstSeen),
                StateJson));
            File.Move(temp, file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Контроль баз: не записан {File}: {Error}", file, e.Message);
        }
    }
}
