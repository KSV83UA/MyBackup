using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using MyBackup.Core.Config;
using MyBackup.Core.Watch;

namespace MyBackup.Web;

internal sealed record WatchRequest(string? Key, string? Job);

/// <summary>Контроль баз: базы 1С и SQL, которые не копирует ни одна задача.</summary>
internal static partial class Api
{
    private static void MapWatch(RouteGroupBuilder api)
    {
        api.MapGet("/watch", (WebUiContext ctx) => Results.Ok(new
        {
            enabled = ctx.Store.Current.Watch.Enabled,
            running = ctx.Watch?.Running == true,
            last = ctx.Watch?.Last,
        }));
        api.MapPost("/watch/check", WatchCheckAsync);
        api.MapPost("/watch/ignore", WatchIgnore);
        api.MapPost("/watch/add", WatchAdd);
    }

    private static async Task<IResult> WatchCheckAsync(WebUiContext ctx, CancellationToken ct)
    {
        if (ctx.Watch is null) return Error("Контроль баз недоступен", StatusCodes.Status404NotFound);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromMinutes(3));
        var result = await ctx.Watch.CheckAsync(cts.Token);
        return Results.Ok(new { enabled = ctx.Store.Current.Watch.Enabled, result });
    }

    /// <summary>«Не напоминать»: ключ базы — в watch.ignore.</summary>
    private static IResult WatchIgnore(WatchRequest request, WebUiContext ctx)
    {
        var key = request.Key?.Trim();
        if (string.IsNullOrEmpty(key) || key.Length > 1000) return Error("Не указана база");

        var cfg = ConfigLoader.Clone(ctx.Store.Current);
        if (!cfg.Watch.Ignore.Contains(key, StringComparer.OrdinalIgnoreCase)) cfg.Watch.Ignore.Add(key);
        var saved = ctx.Store.Save(cfg);
        if (!saved.Saved) return Error(saved.Errors.FirstOrDefault() ?? "Настройки не сохранены", StatusCodes.Status409Conflict);

        ctx.Watch?.Forget(key);
        Log(ctx).LogInformation("Контроль баз: не напоминать о {Key} (веб-интерфейс)", key);
        return Results.Ok(new { ok = true });
    }

    /// <summary>Добавить найденную базу в задачу копирования.</summary>
    private static IResult WatchAdd(WatchRequest request, WebUiContext ctx)
    {
        var item = ctx.Watch?.Last?.Items.FirstOrDefault(i => i.Key.Equals(request.Key, StringComparison.OrdinalIgnoreCase));
        if (item is null)
            return Error("Этой базы нет в последней проверке — нажмите «Проверить сейчас»", StatusCodes.Status404NotFound);

        var cfg = ConfigLoader.Clone(ctx.Store.Current);
        var job = cfg.Jobs.FirstOrDefault(j => j.Name.Equals(request.Job, StringComparison.OrdinalIgnoreCase));
        if (job is null) return Error($"Задача «{request.Job}» не найдена", StatusCodes.Status404NotFound);
        if (!job.Enabled) return Error($"Задача «{job.Name}» выключена — выберите включённую");

        string what;
        try
        {
            what = BaseWatch.AddToJob(cfg, job, item);
        }
        catch (InvalidOperationException e)
        {
            return Error(char.ToUpperInvariant(e.Message[0]) + e.Message[1..]);
        }

        var saved = ctx.Store.Save(cfg);
        if (!saved.Saved) return Error(saved.Errors.FirstOrDefault() ?? "Настройки не сохранены", StatusCodes.Status409Conflict);

        ctx.Watch?.Forget(item.Key);
        Log(ctx).LogInformation("Контроль баз: {What} (веб-интерфейс)", what);
        return Results.Ok(new { ok = true, message = char.ToUpperInvariant(what[0]) + what[1..] });
    }
}
