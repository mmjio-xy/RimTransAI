using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml.Linq;

namespace RimTransAI.Loading;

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

    public ZipFileSystem(string zipPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(zipPath);
        _archive = ZipFile.OpenRead(zipPath);
    }

    public IEnumerable<string> EnumerateFiles() =>
        _archive.Entries
            .Where(e => !string.IsNullOrEmpty(e.Name))
            .Select(e => LoadingKey.Normalize(e.FullName))
            .OrderBy(path => path, StringComparer.Ordinal);

    public Stream Open(string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        var entry = _archive.GetEntry(relativePath.Replace('\\', '/'))
                    ?? throw new FileNotFoundException($"zip 中不存在: {relativePath}");
        // 解压到内存，保证返回的流可随机访问，并允许调用方随后释放 ZipArchive。
        var memory = new MemoryStream();
        using (var stream = entry.Open()) stream.CopyTo(memory);
        memory.Position = 0;
        return memory;
    }

    public void Dispose() => _archive.Dispose();
}

public sealed class TarFileSystem : IResourceFileSystem
{
    private readonly string _path;

    public TarFileSystem(string tarPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tarPath);
        _path = Path.GetFullPath(tarPath);
        if (!File.Exists(_path)) throw new FileNotFoundException("tar 不存在", _path);
    }

    public IEnumerable<string> EnumerateFiles()
    {
        using var stream = File.OpenRead(_path);
        using var reader = new TarReader(stream);
        var files = new List<string>();
        while (reader.GetNextEntry() is { } entry)
        {
            if (entry.EntryType is TarEntryType.Directory) continue;
            var name = entry.Name.Replace('\\', '/').TrimStart('/');
            if (name.Length > 0) files.Add(name);
        }
        return files.OrderBy(path => path, StringComparer.Ordinal).ToArray();
    }

    public Stream Open(string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        using var stream = File.OpenRead(_path);
        using var reader = new TarReader(stream);
        while (reader.GetNextEntry() is { } entry)
        {
            var name = entry.Name.Replace('\\', '/').TrimStart('/');
            if (!string.Equals(name, relativePath.Replace('\\', '/'), StringComparison.Ordinal) || entry.DataStream is null) continue;
            var memory = new MemoryStream();
            entry.DataStream.CopyTo(memory);
            memory.Position = 0;
            return memory;
        }
        throw new FileNotFoundException($"tar 中不存在: {relativePath}");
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
            if (prefix.Length == 0 || string.Equals(key, prefix, StringComparison.Ordinal))
            {
                try { return fileSystem.Open(prefix.Length == 0 ? key : key[(prefix.Length + 1)..]); }
                catch (FileNotFoundException) { }
                catch (KeyNotFoundException) { }
                continue;
            }
            if (key.StartsWith(prefix + "/", StringComparison.Ordinal))
            {
                try { return fileSystem.Open(key[(prefix.Length + 1)..]); }
                catch (FileNotFoundException) { }
                catch (KeyNotFoundException) { }
            }
        }
        throw new FileNotFoundException($"未找到文件: {relativePath}");
    }

    public void Dispose()
    {
        foreach (var (_, fileSystem) in _mounts) fileSystem.Dispose();
    }
}
