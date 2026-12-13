using System.Text.Json;

namespace MyBackup.Core.Restic;

/// <summary>Ход восстановления: сколько данных и файлов уже записано.</summary>
public sealed record RestoreProgress(double Percent, long BytesDone, long? TotalBytes, long FilesDone, long? TotalFiles)
{
    public static RestoreProgress ForFile(long written, long? size) =>
        new(size is > 0 ? Math.Min(1, (double)written / size.Value) : 0, written, size, written == size ? 1 : 0, 1);

    /// <summary>
    /// Строка JSON-вывода restic restore: status и summary — ход, error — ошибка отдельного файла
    /// (её текст — в <paramref name="error"/>). Остальное — null.
    /// </summary>
    public static RestoreProgress? TryParse(string line, out string? error)
    {
        error = null;
        if (!line.StartsWith('{')) return null;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var r = doc.RootElement;
            var type = r.TryGetProperty("message_type", out var t) ? t.GetString() : null;
            if (type == "error")
            {
                error = ErrorText(r);
                return null;
            }

            if (type is not ("status" or "summary")) return null;

            long Get(string name) => r.TryGetProperty(name, out var v) && v.TryGetInt64(out var x) ? x : 0;
            var total = Get("total_bytes");
            var done = Get("bytes_restored") + Get("bytes_skipped");
            var percent = type == "summary" ? 1
                : r.TryGetProperty("percent_done", out var pd) && pd.TryGetDouble(out var p) ? p
                : total > 0 ? (double)done / total : 0;
            return new RestoreProgress(percent, done, total, Get("files_restored") + Get("files_skipped"), Get("total_files"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ErrorText(JsonElement r)
    {
        if (!r.TryGetProperty("error", out var e)) return null;
        var text = e.ValueKind switch
        {
            JsonValueKind.String => e.GetString(),
            JsonValueKind.Object when e.TryGetProperty("message", out var m) => m.GetString(),
            _ => null,
        };
        return r.TryGetProperty("item", out var item) && item.GetString() is { Length: > 0 } path ? $"{path}: {text}" : text;
    }
}

/// <summary>Имена того, что восстанавливается: файл или папка с датой снимка, без недопустимых символов.</summary>
public static class RestoreNaming
{
    private static readonly char[] Invalid = Path.GetInvalidFileNameChars();

    // Имена устройств Windows: файл «CON» или «nul.txt» создать нельзя.
    private static readonly HashSet<string> Reserved = new(
        ["CON", "PRN", "AUX", "NUL", .. Enumerable.Range(1, 9).SelectMany(i => new[] { $"COM{i}", $"LPT{i}" })],
        StringComparer.OrdinalIgnoreCase);

    public static string SafeName(string? name)
    {
        var s = new string((name ?? "").Select(c => Invalid.Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.', ' ');
        if (s.Length > 150) s = s[..150].TrimEnd('.', ' ');
        if (s.Length == 0 || s.All(c => c == '.')) return "восстановление";
        return Reserved.Contains(s.Split('.')[0].TrimEnd()) ? "_" + s : s;
    }
}

/// <summary>Поток-обёртка, считающий записанные байты (для хода восстановления файла).</summary>
internal sealed class CountingStream(Stream inner, bool leaveOpen = false) : Stream
{
    private long _written;

    public long Written => Interlocked.Read(ref _written);

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        inner.Write(buffer, offset, count);
        Interlocked.Add(ref _written, count);
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        Interlocked.Add(ref _written, buffer.Length);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !leaveOpen) inner.Dispose();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (!leaveOpen) await inner.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }
}
