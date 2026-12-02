namespace FleetBench.Api;

public sealed record FileEntry(string Name, long SizeBytes, DateTimeOffset ModifiedAt, string Kind);

public sealed class FileStore
{
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly Dictionary<string, string> _roots;

    public FileStore(IConfiguration configuration, IWebHostEnvironment environment)
    {
        var contentRoot = environment.ContentRootPath;
        var basePath = Directory.Exists(Path.Combine(contentRoot, "deploy"))
            ? contentRoot
            : Directory.GetParent(contentRoot)?.FullName ?? contentRoot;

        _roots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["pxe"] = ResolveRoot(basePath, configuration["FLEET_BENCH_PXE_DIR"], "deploy/pxe"),
            ["bios"] = ResolveRoot(basePath, configuration["FLEET_BENCH_BIOS_DIR"], "deploy/bios"),
            ["logs"] = ResolveRoot(basePath, configuration["FLEET_BENCH_LOGS_DIR"], "deploy/logs"),
        };
    }

    public static string? NormalizeKind(string? kind)
    {
        if (string.IsNullOrWhiteSpace(kind))
        {
            return null;
        }

        var normalized = kind.Trim().ToLowerInvariant();
        return normalized is "pxe" or "bios" or "logs" ? normalized : null;
    }

    public static bool IsValidFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name != name.Trim())
        {
            return false;
        }

        if (name[0] == '.' || name.EndsWith('.') || name.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.Equals(Path.GetFileName(name), name, StringComparison.Ordinal))
        {
            return false;
        }

        return name.All(character =>
            char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_' or ' ');
    }

    public void EnsureRoot(string kind)
    {
        Directory.CreateDirectory(GetRoot(kind));
    }

    public IReadOnlyList<FileEntry> List(string kind)
    {
        var root = GetRoot(kind);
        EnsureRoot(kind);
        return Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly)
            .Select(path => new FileInfo(path))
            .OrderBy(file => file.Name, StringComparer.OrdinalIgnoreCase)
            .Select(file => new FileEntry(file.Name, file.Length,
                new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero), kind))
            .ToList();
    }

    public string ResolvePath(string kind, string name)
    {
        var root = GetRoot(kind);
        if (!IsValidFileName(name))
        {
            throw new ArgumentOutOfRangeException(nameof(name), name, "Invalid file name.");
        }

        var path = Path.GetFullPath(Path.Combine(root, name));
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        if (!path.StartsWith(prefix, PathComparison))
        {
            throw new ArgumentOutOfRangeException(nameof(name), name, "File path escapes the configured directory.");
        }

        return path;
    }

    private string GetRoot(string kind)
    {
        var normalized = NormalizeKind(kind);
        if (normalized is null || !_roots.TryGetValue(normalized, out var root))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown file kind.");
        }

        return root;
    }

    private static string ResolveRoot(string basePath, string? configured, string fallback)
    {
        var value = string.IsNullOrWhiteSpace(configured) ? fallback : configured;
        return Path.IsPathRooted(value)
            ? Path.GetFullPath(value)
            : Path.GetFullPath(Path.Combine(basePath, value));
    }
}
