using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using MyBackup.Core.Config;

namespace MyBackup.Core.Copies;

/// <summary>
/// Папка на этом сервере или сетевая (\\nas\backup). Служба работает от имени системы: в домене она входит
/// в сетевую папку как учётная запись компьютера (СЕРВЕР$), без домена — с указанными логином и паролем.
/// </summary>
internal sealed class FolderPlace : Place
{
    private readonly string _root;
    private readonly string? _connectedShare;

    private FolderPlace(PlaceConfig config, string root, string? connectedShare) : base(config)
    {
        _root = root;
        _connectedShare = connectedShare;
    }

    public static FolderPlace Open(PlaceConfig config, ILogger logger)
    {
        var root = Path.GetFullPath(Environment.ExpandEnvironmentVariables(config.Path.Trim()));
        string? share = null;
        if (!string.IsNullOrWhiteSpace(config.User) && ShareOf(root) is { } s)
        {
            if (Connect(s, config.User.Trim(), Secrets.Reveal(config.Password))) share = s;
            logger.LogDebug("Место {Place}: вход в {Share} как {User}", config.Name, s, config.User);
        }

        // Вложенные папки создаются сами, а сетевая папка или диск должны быть — иначе понятная ошибка
        // вместо «Could not find a part of the path».
        if (ShareOf(root) is { } unc)
        {
            if (!Directory.Exists(unc))
                throw new IOException($"сетевая папка {unc} недоступна: нет такого сервера или общей папки либо нет доступа " +
                                      $"(в домене дайте доступ на запись компьютеру {Environment.MachineName}$, без домена — укажите логин)");
        }
        else if (Path.GetPathRoot(root) is { Length: > 0 } drive && !Directory.Exists(drive))
            throw new IOException($"диск {drive.TrimEnd('\\')} не найден");

        return new FolderPlace(config, root, share);
    }

    private string Full(string rel)
    {
        rel = NormalizeRelative(rel);
        return rel.Length == 0 ? _root : Path.Combine(_root, rel.Replace('/', '\\'));
    }

    public override string Describe(string rel) => Full(rel);

    public override Task<PlaceUpload> CreateAsync(string rel, CancellationToken ct)
    {
        var final = Full(rel);
        Directory.CreateDirectory(Path.GetDirectoryName(final)!);
        var part = final + ".part";
        var stream = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true);
        return Task.FromResult<PlaceUpload>(new Upload(stream, part, final));
    }

    public override Task DeleteAsync(string rel, CancellationToken ct)
    {
        File.Delete(Full(rel));
        return Task.CompletedTask;
    }

    public override Task<IReadOnlyList<PlaceEntry>> ListFilesAsync(string relDir, CancellationToken ct)
    {
        var dir = new DirectoryInfo(Full(relDir));
        IReadOnlyList<PlaceEntry> list = dir.Exists
            ? dir.EnumerateFiles().Select(f => new PlaceEntry(f.Name, f.Length, f.LastWriteTimeUtc)).ToList()
            : [];
        return Task.FromResult(list);
    }

    public override Task<IReadOnlyList<string>> ListDirsAsync(string relDir, CancellationToken ct)
    {
        var dir = new DirectoryInfo(Full(relDir));
        IReadOnlyList<string> list = dir.Exists ? dir.EnumerateDirectories().Select(d => d.Name).ToList() : [];
        return Task.FromResult(list);
    }

    public override Task PurgeAsync(string relDir, CancellationToken ct)
    {
        var dir = Full(relDir);
        if (NormalizeRelative(relDir).Length == 0) throw new InvalidOperationException("нельзя удалять корень места");
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        return Task.CompletedTask;
    }

    public override string RcloneTarget(string rel) => Full(rel);

    public override ValueTask DisposeAsync()
    {
        // Без force: если тем же подключением сейчас пишет задача (а это — кнопка «Проверить»), оно не обрывается.
        if (_connectedShare is not null) WNetCancelConnection2(_connectedShare, 0, false);
        return ValueTask.CompletedTask;
    }

    private sealed class Upload(FileStream stream, string part, string final) : PlaceUpload
    {
        private bool _done;

        public override Stream Stream => stream;

        public override async Task CompleteAsync(CancellationToken ct)
        {
            await stream.FlushAsync(ct).ConfigureAwait(false);
            await stream.DisposeAsync().ConfigureAwait(false);
            File.Move(part, final, overwrite: true);
            _done = true;
        }

        public override async ValueTask DisposeAsync()
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            if (_done) return;
            try
            {
                File.Delete(part);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // удалится при очистке старых копий
            }
        }
    }

    // ---------- вход в сетевую папку ----------

    /// <summary>«\\nas\backup\Склад» → «\\nas\backup»; не сетевой путь — null.</summary>
    internal static string? ShareOf(string path)
    {
        if (!path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith(@"\\?\", StringComparison.Ordinal)) return null;
        var parts = path[2..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? $@"\\{parts[0]}\{parts[1]}" : null;
    }

    /// <summary>true — подключились сами (отключимся в конце); false — служба уже вошла туда под другим именем.</summary>
    private static bool Connect(string share, string user, string password)
    {
        var resource = new NetResource { Type = 1 /* RESOURCETYPE_DISK */, RemoteName = share };
        var code = WNetAddConnection2(ref resource, password, user, 0);
        switch (code)
        {
            case 0:
                return true;
            case 1219:
                // ERROR_SESSION_CREDENTIAL_CONFLICT: служба уже вошла в этот сервер под другим именем — пробуем как есть.
                return false;
            default:
                throw new IOException($"вход в {share} как {user}: {new Win32Exception(code).Message} (код {code})");
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NetResource
    {
        public int Scope;
        public int Type;
        public int DisplayType;
        public int Usage;
        public string? LocalName;
        public string? RemoteName;
        public string? Comment;
        public string? Provider;
    }

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetAddConnection2(ref NetResource resource, string? password, string? user, int flags);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetCancelConnection2(string name, int flags, bool force);
}
