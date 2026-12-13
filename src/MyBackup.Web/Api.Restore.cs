using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using MyBackup.Core.Config;
using MyBackup.Core.Restic;
using MyBackup.Core.Util;

namespace MyBackup.Web;

internal sealed record RestoreRequest(string? Snapshot, string? Path, string? Folder, string? Name);

internal sealed record EmergencyRequest(string? Password);

/// <summary>Восстановление на другом компьютере и памятка на случай аварии.</summary>
internal static partial class Api
{
    /// <summary>
    /// Режим восстановления: только просмотр снимков, скачивание и восстановление в папку. Настроек, задач, журнала
    /// и копирования здесь нет — это компьютер оператора, а не сервер.
    /// </summary>
    private static void MapRestoreMode(RouteGroupBuilder api)
    {
        api.MapGet("/snapshots", SnapshotsAsync);
        api.MapGet("/snapshots/{id}/ls", SnapshotLsAsync);
        api.MapGet("/snapshots/{id}/download", SnapshotDownloadAsync);
        api.MapGet("/fs", Fs);
        api.MapGet("/restore", (WebUiContext ctx) => Results.Ok(new { restore = ctx.Restores.Current?.View() }));
        api.MapPost("/restore", StartRestoreAsync);
        api.MapPost("/restore/cancel", (WebUiContext ctx) =>
            ctx.Restores.Cancel() ? Results.Ok(new { ok = true }) : Error("Сейчас ничего не восстанавливается", StatusCodes.Status404NotFound));
        api.MapPost("/restore/open", OpenRestored);
        api.MapPost("/disconnect", (WebUiContext ctx) =>
        {
            ctx.Restores.Cancel();
            Log(ctx).LogInformation("Отключение по кнопке в браузере");
            ctx.Disconnect?.Invoke();
            return Results.Ok(new { ok = true });
        });
    }

    /// <summary>Куда восстанавливать по умолчанию: диск с наибольшим свободным местом, папка «Восстановление».</summary>
    internal static string DefaultRestoreFolder()
    {
        try
        {
            var drive = DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady).MaxBy(d => d.AvailableFreeSpace);
            return Path.Combine(drive?.RootDirectory.FullName ?? @"C:\", "Восстановление");
        }
        catch (IOException)
        {
            return @"C:\Восстановление";
        }
    }

    private static async Task<IResult> StartRestoreAsync(RestoreRequest request, WebUiContext ctx, HttpContext http)
    {
        if (!IsSnapshotId(request.Snapshot) || !IsSnapshotPath(request.Path)) return Error("Неверный снимок или путь");
        if (ctx.Restores.Running)
            return Error("Уже идёт восстановление — дождитесь окончания или остановите его", StatusCodes.Status409Conflict);

        // Только полный путь: относительный («out») ушёл бы в текущую папку процесса.
        var input = Environment.ExpandEnvironmentVariables(request.Folder?.Trim() ?? "");
        if (input.Length == 0 || !Path.IsPathFullyQualified(input))
            return Error(@"Укажите полный путь к папке, например D:\Восстановление");
        string folder;
        try
        {
            folder = Path.GetFullPath(input);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Error("Неверный путь к папке");
        }

        var snapshot = request.Snapshot!;
        var path = request.Path!.Length > 1 ? request.Path.TrimEnd('/') : request.Path;
        var restic = CreateRestic(ctx);

        // Папка это или файл и какого размера — по самому снимку, а не со слов браузера.
        var isFile = false;
        long? size = null;
        if (path != "/")
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
            cts.CancelAfter(TimeSpan.FromMinutes(3));
            try
            {
                var self = (await restic.LsAsync(snapshot, path, cts.Token, includeSelf: true))
                    .FirstOrDefault(n => n.Path.TrimEnd('/') == path);
                if (self is null) return Error($"В снимке нет {path}", StatusCodes.Status404NotFound);
                if (self.Type is not ("dir" or "file")) return Error("Восстановить можно папку или файл");
                isFile = self.Type == "file";
                size = self.Size;
            }
            catch (Exception e) when (!http.RequestAborted.IsCancellationRequested)
            {
                return Error(e is OperationCanceledException ? "хранилище не ответило за 3 минуты" : e.Message,
                    StatusCodes.Status502BadGateway);
            }
        }

        var target = Path.Combine(folder, RestoreNaming.SafeName(request.Name ?? path.Split('/').Last()));
        if (File.Exists(target) || Directory.Exists(target))
            return Error($"«{target}» уже есть — выберите другую папку или удалите старую копию", StatusCodes.Status409Conflict);

        try
        {
            Directory.CreateDirectory(folder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Error($"Не удалось создать папку {folder}: {e.Message}");
        }

        if (isFile && size is > 0 && FreeSpace(folder) is { } free && free < size)
            return Error($"Не хватает места: нужно {Fmt.Size(size.Value)}, на диске свободно {Fmt.Size(free)}");

        var state = new RestoreState(snapshot, path, target, isFile, size);
        var started = ctx.Restores.TryStart(state, (s, ct) => s.IsFile
                ? restic.RestoreFileAsync(snapshot, path, size, target, s.Report, ct)
                : restic.RestoreFolderAsync(snapshot, path, target, s.Report, ct),
            Log(ctx));
        return started
            ? Results.Ok(new { restore = state.View() })
            : Error("Уже идёт восстановление — дождитесь окончания или остановите его", StatusCodes.Status409Conflict);
    }

    private static long? FreeSpace(string folder)
    {
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(folder)!);
            return drive.IsReady ? drive.AvailableFreeSpace : null;
        }
        catch (ArgumentException)
        {
            return null; // сетевая папка
        }
    }

    /// <summary>Открыть восстановленное в Проводнике — это компьютер оператора, Проводник у него на экране.</summary>
    private static IResult OpenRestored(WebUiContext ctx)
    {
        var s = ctx.Restores.Current;
        if (s is null || s.Running || s.Error is not null || s.Cancelled) return Error("Нечего открывать");
        if (!File.Exists(s.Target) && !Directory.Exists(s.Target)) return Error($"Не найдено: {s.Target}");

        var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
        psi.ArgumentList.Add(s.IsFile ? "/select," + s.Target : s.Target);
        Process.Start(psi)?.Dispose();
        return Results.Ok(new { ok = true });
    }

    /// <summary>
    /// Памятка на случай аварии: адрес и пароль хранилища — всё, что нужно, чтобы восстановить данные на другом
    /// компьютере, если сервер погибнет. Единственное место, где пароль хранилища уходит в браузер: только после
    /// повторного ввода пароля веб-интерфейса, с записью в журнал и сообщением в Telegram.
    /// </summary>
    private static IResult EmergencyAsync(EmergencyRequest request, HttpContext http, WebUiContext ctx)
    {
        var ip = http.Connection.RemoteIpAddress?.ToString() ?? "?";
        if (!ctx.Throttle.CanTry(ip, out var wait))
            return Error($"Слишком много неудачных попыток. Подождите {wait} с.", StatusCodes.Status429TooManyRequests);
        if (!ctx.Password.Verify(request.Password ?? ""))
        {
            ctx.Throttle.Failed(ip);
            Log(ctx).LogWarning("Веб-интерфейс: неверный пароль при открытии памятки на случай аварии, адрес {Ip}", ip);
            return Error("Неверный пароль", StatusCodes.Status403Forbidden); // не 401: сеанс при этом не завершается
        }

        ctx.Throttle.Succeeded(ip);
        var cfg = ctx.Store.Current;
        string repository, password;
        Dictionary<string, string> environment;
        try
        {
            repository = Secrets.Reveal(cfg.Restic.Repository);
            password = Secrets.Reveal(cfg.Restic.Password);
            environment = cfg.Restic.Environment.ToDictionary(kv => kv.Key, kv => Secrets.Reveal(kv.Value));
        }
        catch (ConfigException e)
        {
            return Error(e.Message);
        }

        if (repository.Length == 0 || password.Length == 0) return Error("Хранилище ещё не настроено: «Настройки → Хранилище»");

        object? cloud = null;
        if (Rclone.IsRcloneRepository(repository) && Rclone.RemoteName(repository) is { } remote)
        {
            var type = Rclone.ListRemotes(cfg.RcloneConfigFile)
                .FirstOrDefault(r => r.Name.Equals(remote, StringComparison.OrdinalIgnoreCase))?.Type;
            // Google Диск со своим ключом: на другом компьютере без того же ID клиента копий не будет видно (drive.file).
            var clientId = type == "drive" ? Rclone.RemoteOption(cfg.RcloneConfigFile, remote, "client_id") : null;
            cloud = new
            {
                remote,
                title = Rclone.Clouds.FirstOrDefault(c => c.RcloneType == type)?.Title ?? type ?? remote,
                folder = repository[(Rclone.Prefix.Length + remote.Length + 1)..],
                clientId = string.IsNullOrEmpty(clientId) ? null : clientId,
                clientSecret = string.IsNullOrEmpty(clientId) ? null : Rclone.RemoteOption(cfg.RcloneConfigFile, remote, "client_secret"),
            };
        }

        Log(ctx).LogWarning("Веб-интерфейс: открыта памятка на случай аварии с паролем хранилища, адрес {Ip}", ip);
        _ = NotifyQuietlyAsync(ctx,
            $"🔑 <b>{Fmt.HtmlEscape(cfg.ServerName)}</b>: в веб-интерфейсе открыта памятка на случай аварии (с паролем хранилища), адрес {Fmt.HtmlEscape(ip)}");

        return Results.Ok(new
        {
            serverName = cfg.ServerName,
            repository,
            password,
            environment,
            cloud,
            version = WebUiContext.Version,
            createdAt = DateTimeOffset.Now,
        });
    }

    private static async Task NotifyQuietlyAsync(WebUiContext ctx, string html)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            await ctx.Telegram.NotifyAsync(html, cts.Token);
        }
        catch (Exception e)
        {
            Log(ctx).LogDebug(e, "Telegram: уведомление не отправлено");
        }
    }
}
