using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml.Linq;

namespace RimTransAI.Loading;

/// <summary>§3.2 归档条目引用：逻辑名（统一斜线）、原始名、序号、长度；打开时使用原始名，逻辑名只做查找。</summary>
public sealed record ArchiveEntryRef(string LogicalName, string RawName, int Ordinal, long Length);

/// <summary>§3.2 归档预算：限制条目数、单项与累计实际解包字节，防止恶意/损坏归档耗尽资源。</summary>
public sealed record ArchiveBudget(
    int MaxEntries = 20_000,
    long MaxSingleBytes = 128L * 1024 * 1024,
    long MaxTotalBytes = 512L * 1024 * 1024)
{
    public static readonly ArchiveBudget Default = new();
}

internal static class ArchivePath
{
    /// <summary>规范化归档条目名；拒绝绝对路径、穿越与空名。</summary>
    internal static bool TryNormalize(string rawName, out string logicalName)
    {
        logicalName = string.Empty;
        if (string.IsNullOrWhiteSpace(rawName)) return false;
        var name = rawName.Replace('\\', '/').Trim();
        while (name.StartsWith("./", StringComparison.Ordinal)) name = name[2..];
        if (name.Length == 0) return false;
        if (name.StartsWith('/') || name.Contains(':')) return false;
        foreach (var segment in name.Split('/'))
        {
            if (segment == "..") return false;
            if (segment.Length == 0) return false;
        }
        logicalName = name;
        return true;
    }

    internal static void CopyLimited(Stream source, Stream destination, long limit)
    {
        var buffer = new byte[64 * 1024];
        long total = 0;
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > limit)
                throw new InvalidDataException($"归档条目的实际解包字节超过上限 {limit}。");
            destination.Write(buffer, 0, read);
        }
    }
}

/// <summary>
/// §2.2 资源文件系统抽象：磁盘目录、zip、tar 用同一接口枚举与打开，
/// 后挂载的集合优先（与游戏 ContentPack 的挂载次序一致）。
/// </summary>
public interface IResourceFileSystem : IDisposable
{
    /// <summary>枚举全部文件相对路径，统一使用正斜线。</summary>
    IEnumerable<string> EnumerateFiles();
    Stream Open(string relativePath);
}

public sealed class DiskFileSystem : IResourceFileSystem
{
    private readonly string _root;

    public DiskFileSystem(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        _root = Path.GetFullPath(root);
    }

    public IEnumerable<string> EnumerateFiles() =>
        Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)
            .Select(path => LoadingKey.Normalize(Path.GetRelativePath(_root, path)))
            .OrderBy(path => path, StringComparer.Ordinal);

    public Stream Open(string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        return File.OpenRead(Path.Combine(_root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
    }

    public void Dispose() { }
}

public sealed class ZipFileSystem : IResourceFileSystem
{
    private readonly ZipArchive _archive;
    private readonly IReadOnlyDictionary<string, ZipArchiveEntry> _entries;

    public ZipFileSystem(string zipPath, ArchiveBudget? budget = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(zipPath);
        budget ??= ArchiveBudget.Default;
        _archive = ZipFile.OpenRead(zipPath);
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        var ordinal = 0;
        long total = 0;
        foreach (var entry in _archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;
            if (!ArchivePath.TryNormalize(entry.FullName, out var logical)) continue;
            if (!entries.TryAdd(logical, entry))
                throw new InvalidDataException($"zip 条目重复：{logical}");
            if (++ordinal > budget.MaxEntries)
                throw new InvalidDataException($"zip 条目数超过上限 {budget.MaxEntries}。");
            total += entry.Length;
            if (entry.Length > budget.MaxSingleBytes)
                throw new InvalidDataException($"zip 条目 {logical} 超过单项上限 {budget.MaxSingleBytes}。");
            if (total > budget.MaxTotalBytes)
                throw new InvalidDataException($"zip 累计解包字节超过上限 {budget.MaxTotalBytes}。");
        }
        _entries = entries;
    }

    public IEnumerable<string> EnumerateFiles() => _entries.Keys.OrderBy(path => path, StringComparer.Ordinal);

    public Stream Open(string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        if (!ArchivePath.TryNormalize(relativePath, out var logical) || !_entries.TryGetValue(logical, out var entry))
            throw new FileNotFoundException($"zip 中不存在: {relativePath}");
        // 解压到内存，保证返回的流可随机访问，并允许调用方随后释放 ZipArchive。
        var memory = new MemoryStream();
        using (var stream = entry.Open()) ArchivePath.CopyLimited(stream, memory, ArchiveBudget.Default.MaxSingleBytes);
        memory.Position = 0;
        return memory;
    }

    public void Dispose() => _archive.Dispose();
}

public sealed class TarFileSystem : IResourceFileSystem
{
    private readonly IReadOnlyDictionary<string, byte[]> _entries;

    public TarFileSystem(string tarPath, ArchiveBudget? budget = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tarPath);
        budget ??= ArchiveBudget.Default;
        var path = Path.GetFullPath(tarPath);
        if (!File.Exists(path)) throw new FileNotFoundException("tar 不存在", path);
        var entries = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        using var stream = File.OpenRead(path);
        using var reader = new TarReader(stream);
        var ordinal = 0;
        long total = 0;
        while (reader.GetNextEntry() is { } entry)
        {
            if (entry.EntryType is TarEntryType.Directory || entry.DataStream is null) continue;
            if (!ArchivePath.TryNormalize(entry.Name, out var name)) continue;
            if (++ordinal > budget.MaxEntries)
                throw new InvalidDataException($"tar 条目数超过上限 {budget.MaxEntries}。");
            if (entries.ContainsKey(name))
                throw new InvalidDataException($"tar 条目重复：{name}");
            using var memory = new MemoryStream();
            ArchivePath.CopyLimited(entry.DataStream, memory, budget.MaxSingleBytes);
            total += memory.Length;
            if (total > budget.MaxTotalBytes)
                throw new InvalidDataException($"tar 累计解包字节超过上限 {budget.MaxTotalBytes}。");
            entries[name] = memory.ToArray();
        }
        _entries = entries;
    }

    public IEnumerable<string> EnumerateFiles() => _entries.Keys.OrderBy(path => path, StringComparer.Ordinal);

    public Stream Open(string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        return ArchivePath.TryNormalize(relativePath, out var key) && _entries.TryGetValue(key, out var bytes)
            ? new MemoryStream(bytes)
            : throw new FileNotFoundException($"tar 中不存在: {relativePath}");
    }

    public void Dispose() { }
}

public sealed class CompositeFileSystem : IResourceFileSystem
{
    private readonly IReadOnlyList<(string Prefix, IResourceFileSystem FileSystem)> _mounts;

    public CompositeFileSystem(IEnumerable<(string Prefix, IResourceFileSystem FileSystem)> mounts)
    {
        ArgumentNullException.ThrowIfNull(mounts);
        _mounts = mounts.Select(m => (m.Prefix.Trim('/'), m.FileSystem)).ToArray();
    }

    public IEnumerable<string> EnumerateFiles()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        for (var i = _mounts.Count - 1; i >= 0; i--)
        {
            var (prefix, fileSystem) = _mounts[i];
            foreach (var relative in fileSystem.EnumerateFiles())
            {
                var key = string.IsNullOrEmpty(prefix) ? relative : $"{prefix}/{relative}";
                if (seen.Add(key)) result.Add(key);
            }
        }
        result.Sort(StringComparer.Ordinal);
        return result;
    }

    public Stream Open(string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        var key = relativePath.Replace('\\', '/');
        for (var i = _mounts.Count - 1; i >= 0; i--)
        {
            var (prefix, fileSystem) = _mounts[i];
            if (prefix.Length == 0)
            {
                try { return fileSystem.Open(key); }
                catch (FileNotFoundException) { }
                catch (KeyNotFoundException) { }
                continue;
            }
            // 挂载目录本身不是可打开文件：继续下层，或最终 FileNotFound（§3.2）。
            if (!key.StartsWith(prefix + "/", StringComparison.Ordinal)) continue;
            try { return fileSystem.Open(key[(prefix.Length + 1)..]); }
            catch (FileNotFoundException) { }
            catch (KeyNotFoundException) { }
        }
        throw new FileNotFoundException($"未找到文件: {relativePath}");
    }

    public void Dispose()
    {
        foreach (var (_, fileSystem) in _mounts) fileSystem.Dispose();
    }
}
