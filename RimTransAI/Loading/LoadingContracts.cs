using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace RimTransAI.Loading;

public enum OverReportKind
{
    Conditional,
    UnknownField,
    FromUnusedVersionFolder,
    ConflictLoser,
    PatchMayAdd
}

public sealed record OverReport(OverReportKind Kind, string Detail = "");
public sealed record SourceLocation(string PackageId, string RelativePath, int? Line = null, int? Column = null);
public sealed record ModDescriptor(string PackageId, string RootPath, IReadOnlyList<string> Dependencies, string? LoadFoldersPath = null);
public sealed record ScanProfile(string GameVersion, IReadOnlyList<ModDescriptor> Mods, string GameRoot = "", bool IncludeAllFolders = true);
public sealed record PlannedFolder(string PackageId, string RelativePath, string FullPath, bool UnusedVersionFolder);
public sealed record XmlSource(string PackageId, string RelativePath, string FullPath, bool UnusedVersionFolder = false);
public sealed record CollectedXml(XmlSource Source, XDocument Document, IReadOnlyList<OverReport> Marks);
public sealed record DocumentNode(XElement Element, SourceLocation Source, IReadOnlyList<OverReport> Marks);
public sealed record UnifiedDocument(IReadOnlyList<DocumentNode> Nodes, IReadOnlyDictionary<XElement, SourceLocation> Sources)
{
    public static UnifiedDocument Merge(IEnumerable<CollectedXml> documents)
    {
        ArgumentNullException.ThrowIfNull(documents);
        var nodes = new List<DocumentNode>();
        var sourceMap = new Dictionary<XElement, SourceLocation>(ReferenceEqualityComparer.Instance);
        foreach (var item in documents)
        foreach (var element in item.Document.Root?.Elements() ?? [])
        {
            var copy = new XElement(element);
            var source = new SourceLocation(item.Source.PackageId, item.Source.RelativePath);
            sourceMap.Add(copy, source);
            nodes.Add(new DocumentNode(copy, source, item.Marks));
        }
        return new UnifiedDocument(nodes, sourceMap);
    }
}

public sealed record TranslationCandidate(string Key, string Text, string DefName, SourceLocation Source,
    IReadOnlyList<OverReport> Marks, string? TKey = null);
public sealed record Conflict(string Key, TranslationCandidate Winner, TranslationCandidate Loser);
public sealed record MergeResult(IReadOnlyList<TranslationCandidate> Items, IReadOnlyList<Conflict> Conflicts);

internal static class LoadingKey
{
    // File and folder keys are always stored with forward slashes so they stay stable across
    // Windows and Linux hosts and can be compared with StringComparer.Ordinal.
    public static string Normalize(string path) => path.Replace('\\', '/');
}

public sealed class ModCatalog
{
    public IReadOnlyList<ModDescriptor> Sort(IEnumerable<ModDescriptor> mods)
    {
        ArgumentNullException.ThrowIfNull(mods);
        return mods.OrderBy(m => m.PackageId, StringComparer.Ordinal).ToArray();
    }
}

public sealed class FolderPlanner
{
    public IReadOnlyList<PlannedFolder> Plan(ScanProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var result = new List<PlannedFolder>();
        foreach (var mod in new ModCatalog().Sort(profile.Mods))
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            IEnumerable<string> directories = Directory.Exists(mod.RootPath)
                ? Directory.EnumerateDirectories(mod.RootPath, "*", SearchOption.TopDirectoryOnly).OrderBy(Path.GetFileName, StringComparer.Ordinal)
                : Array.Empty<string>();
            foreach (var dir in directories)
            {
                var rel = LoadingKey.Normalize(Path.GetRelativePath(mod.RootPath, dir));
                if (!seen.Add(rel)) continue;
                var unused = IsVersionDirectory(rel) && !string.Equals(rel, profile.GameVersion, StringComparison.Ordinal);
                result.Add(new PlannedFolder(mod.PackageId, rel, Path.GetFullPath(dir), unused));
            }
            if (seen.Add(".")) result.Add(new PlannedFolder(mod.PackageId, ".", Path.GetFullPath(mod.RootPath), false));
        }
        return result;
    }
    private static bool IsVersionDirectory(string path) => System.Text.RegularExpressions.Regex.IsMatch(path, @"^\d+\.\d+(?:\.\d+)?$");
}

public sealed class XmlCollector
{
    public IReadOnlyList<CollectedXml> Collect(IEnumerable<XmlSource> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        var results = new List<CollectedXml>();
        foreach (var source in sources.OrderBy(x => x.PackageId, StringComparer.Ordinal).ThenBy(x => x.RelativePath, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(source.FullPath);
            if (name.StartsWith(".", StringComparison.Ordinal) || name.StartsWith("._", StringComparison.Ordinal)) continue;
            var normalized = source with { RelativePath = LoadingKey.Normalize(source.RelativePath) };
            try
            {
                var doc = XDocument.Load(normalized.FullPath, LoadOptions.SetLineInfo | LoadOptions.PreserveWhitespace);
                var marks = normalized.UnusedVersionFolder
                    ? new[] { new OverReport(OverReportKind.FromUnusedVersionFolder, normalized.RelativePath) }
                    : Array.Empty<OverReport>();
                results.Add(new CollectedXml(normalized, doc, marks));
            }
            catch (Exception ex) when (ex is IOException or System.Xml.XmlException or UnauthorizedAccessException)
            {
                // Bad input is isolated to this file so remaining translation sources are still collected.
            }
        }
        return results;
    }

    /// <summary>§2.2：从任意资源文件系统（磁盘/zip/tar）收集 XML，Hidden 文件名与损坏文件按同一规则跳过。</summary>
    public IReadOnlyList<CollectedXml> CollectFromFileSystem(IResourceFileSystem fileSystem, string packageId, string prefix = "")
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);
        var results = new List<CollectedXml>();
        foreach (var relative in fileSystem.EnumerateFiles()
                     .Where(p => p.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                     .OrderBy(p => p, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(relative);
            if (name.StartsWith(".", StringComparison.Ordinal) || name.StartsWith("._", StringComparison.Ordinal)) continue;
            var normalizedPrefix = prefix.Trim('/');
            var key = string.IsNullOrEmpty(normalizedPrefix) ? relative : $"{normalizedPrefix}/{relative}";
            try
            {
                using var stream = fileSystem.Open(relative);
                var doc = XDocument.Load(stream, LoadOptions.SetLineInfo | LoadOptions.PreserveWhitespace);
                results.Add(new CollectedXml(new XmlSource(packageId, key, "fs://" + key), doc, Array.Empty<OverReport>()));
            }
            catch (Exception ex) when (ex is IOException or System.Xml.XmlException or UnauthorizedAccessException)
            {
            }
        }
        return results;
    }
}

public sealed record PatchResult(IReadOnlyList<XElement> Nodes, IReadOnlyList<OverReport> Marks, IReadOnlyList<string> UnknownOperations);
public sealed class PatchEngine
{
    private static readonly HashSet<string> Known = new(StringComparer.Ordinal)
        { "Patch", "Operation", "Add", "Insert", "Remove", "Replace", "Set", "Attribute", "Conditional", "Sequence", "FindMod", "Test" };
    public PatchResult Apply(UnifiedDocument document, IEnumerable<XElement> operations)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(operations);
        var nodes = document.Nodes.Select(n => new XElement(n.Element)).ToList();
        var unknown = operations.Where(o => !Known.Contains(o.Name.LocalName)).Select(o => o.Name.LocalName).Distinct(StringComparer.Ordinal).ToArray();
        var marks = unknown.Length == 0 ? Array.Empty<OverReport>() : new[] { new OverReport(OverReportKind.PatchMayAdd, string.Join(",", unknown)) };
        return new PatchResult(nodes, marks, unknown);
    }
}

public sealed record InheritanceResult(IReadOnlyList<XElement> Expanded, IReadOnlyList<string> Cycles, IReadOnlyDictionary<XElement, IReadOnlyList<OverReport>> Marks);
public sealed class Inheritance
{
    public InheritanceResult Expand(IEnumerable<XElement> definitions)
    {
        ArgumentNullException.ThrowIfNull(definitions);
        var input = definitions.ToArray();
        var defs = new Dictionary<string, XElement>(StringComparer.Ordinal);
        foreach (var def in input)
        {
            var name = (string?)def.Element("defName") ?? (string?)def.Attribute("Name") ?? string.Empty;
            defs.TryAdd(name, def);
        }
        var output = new List<XElement>(); var cycles = new List<string>();
        var marks = new Dictionary<XElement, IReadOnlyList<OverReport>>(ReferenceEqualityComparer.Instance);
        foreach (var def in input)
        {
            var name = (string?)def.Element("defName") ?? (string?)def.Attribute("Name") ?? string.Empty;
            var clone = new XElement(def); var path = new HashSet<string>(StringComparer.Ordinal) { name };
            var parent = (string?)def.Attribute("ParentName");
            while (!string.IsNullOrEmpty(parent) && defs.TryGetValue(parent, out var baseDef))
            {
                if (!path.Add(parent)) { cycles.Add(name); break; }
                foreach (var child in baseDef.Elements().Where(x => x.Name.LocalName != "defName"))
                    if (clone.Element(child.Name) is null) clone.AddFirst(new XElement(child));
                parent = (string?)baseDef.Attribute("ParentName");
            }
            var conditional = def.DescendantsAndSelf().Any(x => x.Attributes().Any(a => a.Name.LocalName.StartsWith("MayRequire", StringComparison.Ordinal)));
            marks[clone] = conditional ? new[] { new OverReport(OverReportKind.Conditional, name) } : Array.Empty<OverReport>();
            output.Add(clone);
        }
        return new InheritanceResult(output, cycles, marks);
    }
}

public readonly record struct TextValue(string Value, bool HasInlineMarkup);
public sealed class TextValueReader
{
    public TextValue Read(XElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        var childElements = element.Elements().ToArray();
        return childElements.Length == 0
            ? new TextValue(element.Value, false)
            : new TextValue(string.Concat(element.Nodes().Select(n => n.ToString(SaveOptions.DisableFormatting))), true);
    }
}

public sealed class DefShape
{
    public IReadOnlyList<OverReport> ClassifyField(string fieldName, IEnumerable<string> knownFields)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fieldName);
        ArgumentNullException.ThrowIfNull(knownFields);
        return knownFields.Contains(fieldName, StringComparer.Ordinal)
            ? Array.Empty<OverReport>()
            : new[] { new OverReport(OverReportKind.UnknownField, fieldName) };
    }
}

public sealed class DefPathBuilder
{
    public string Build(string defName, IEnumerable<string> segments, string? handle = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(defName); ArgumentNullException.ThrowIfNull(segments);
        var tail = !string.IsNullOrWhiteSpace(handle) ? handle.Trim() : string.Join('.', segments.Select(s => s.Trim()).Where(s => s.Length > 0));
        return tail.Length == 0 ? defName.Trim() : $"{defName.Trim()}.{tail}";
    }
    public string TKey(string defType, string defName, IEnumerable<string> segments, string? handle = null) => Build(defName, segments, handle);
}

public sealed class ConflictTracker
{
    public MergeResult Merge(IEnumerable<TranslationCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        var items = new Dictionary<string, TranslationCandidate>(StringComparer.Ordinal);
        var conflicts = new List<Conflict>();
        foreach (var candidate in candidates)
        {
            if (!items.TryGetValue(candidate.Key, out var winner)) items.Add(candidate.Key, candidate);
            else
            {
                var loser = candidate with { Marks = candidate.Marks.Append(new OverReport(OverReportKind.ConflictLoser, candidate.Key)).ToArray() };
                conflicts.Add(new Conflict(candidate.Key, winner, loser));
            }
        }
        return new MergeResult(items.Values.ToArray(), conflicts);
    }
}

public sealed record LegacyKeyMapping(string LegacyKey, string NewKey, string? TKey);
public sealed class CompatLayer
{
    public IReadOnlyList<LegacyKeyMapping> MapLegacyKeys(IEnumerable<LegacyKeyMapping> mappings) =>
        (mappings ?? throw new ArgumentNullException(nameof(mappings))).OrderBy(x => x.LegacyKey, StringComparer.Ordinal).ToArray();
    public string? Resolve(string legacyKey, IEnumerable<LegacyKeyMapping> mappings) =>
        MapLegacyKeys(mappings).FirstOrDefault(x => string.Equals(x.LegacyKey, legacyKey, StringComparison.Ordinal))?.NewKey;
}

public interface IRuntimeSupplement
{
    ValueTask<IReadOnlyList<TranslationCandidate>> CollectAsync(CancellationToken cancellationToken = default);
}

public interface IDirectXmlDeserializer
{
    object Deserialize(XElement element, Type targetType);
}

public sealed class DirectXmlDeserializer : IDirectXmlDeserializer
{
    public object Deserialize(XElement element, Type targetType) => throw new NotImplementedException("游戏字段映射需在 M4 引入版本化 Cecil 契约后实现。");
}
