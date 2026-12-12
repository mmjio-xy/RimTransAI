using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace RimTransAI.Loading;

/// <summary>Mod 的 About/About.xml 元数据（对应文档 §2 的“Mod 声明”与 §3 的 LoadFolders 入口）。</summary>
public sealed record ModAbout(
    string? PackageId,
    string? DisplayName,
    IReadOnlyList<string> Authors,
    IReadOnlyList<string> Dependencies,
    IReadOnlyList<string> SupportedVersions)
{
    /// <summary>读取 About/About.xml；文件不存在或不是 ModMetaData 时返回 null。</summary>
    public static ModAbout? TryRead(string modRoot)
    {
        var path = Path.Combine(modRoot, "About", "About.xml");
        return File.Exists(path) ? Read(path) : null;
    }

    public static ModAbout Read(string aboutXmlPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aboutXmlPath);
        var doc = XDocument.Load(aboutXmlPath, LoadOptions.SetLineInfo);
        var root = doc.Root;
        if (root is null || !string.Equals(root.Name.LocalName, "ModMetaData", StringComparison.OrdinalIgnoreCase))
            throw new FormatException($"不是 ModMetaData: {aboutXmlPath}");

        var packageId = root.Element("packageId")?.Value?.Trim();
        var name = root.Element("name")?.Value?.Trim();
        var authors = root.Elements("author").Select(e => (e.Value ?? string.Empty).Trim()).Where(s => s.Length > 0).ToArray()
            .Concat(SplitList(root.Element("authors")?.Value)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var dependencies = root.Element("modDependencies")?.Elements("li")
                .Select(li => li.Element("packageId")?.Value?.Trim() ?? li.Element("name")?.Value?.Trim() ?? (li.Value ?? string.Empty).Trim())
                .Where(s => s.Length > 0).ToArray()
            ?? root.Element("dependencies")?.Elements("li").Select(li => (li.Value ?? string.Empty).Trim())
                .Where(s => s.Length > 0).ToArray()
            ?? [];
        var versions = root.Element("supportedVersions")?.Elements("li").Select(li => (li.Value ?? string.Empty).Trim())
            .Where(s => s.Length > 0).ToArray() ?? [];
        return new ModAbout(string.IsNullOrWhiteSpace(packageId) ? null : packageId, string.IsNullOrWhiteSpace(name) ? null : name, authors, dependencies, versions);
    }

    private static IEnumerable<string> SplitList(string? value) =>
        string.IsNullOrWhiteSpace(value) ? [] : value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

/// <summary>从本地文件夹构建 Mod 清单：只接受含 About/About.xml 的目录（RimWorld 同规则）。</summary>
public static class ModCatalogBuilder
{
    public static IReadOnlyList<ModDescriptor> Build(IEnumerable<string> modRootFolders, string? targetGameVersion = null)
    {
        ArgumentNullException.ThrowIfNull(modRootFolders);
        var result = new List<ModDescriptor>();
        foreach (var root in modRootFolders.Where(Directory.Exists).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            var about = ModAbout.TryRead(root);
            if (about is null) continue;
            if (targetGameVersion is { Length: > 0 } && about.SupportedVersions.Count > 0 &&
                !about.SupportedVersions.Any(v => string.Equals(v, targetGameVersion, StringComparison.OrdinalIgnoreCase)))
            {
                // 仅作为筛选提示：官方对 About 版本声明只做兼容性展示，这里保留可开关的行为。
                continue;
            }
            var id = about.PackageId ?? about.DisplayName ?? Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar));
            result.Add(new ModDescriptor(id, root, about.Dependencies));
        }
        return new ModCatalog().Sort(result);
    }
}
