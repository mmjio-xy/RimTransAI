using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using System.Xml.XPath;

namespace RimTransAI.Loading;

public sealed record StaticLoadOptions(
    string GameRoot,
    string? GameVersion = null,
    string? ModsConfigPath = null,
    IReadOnlyList<string>? LocalModRoots = null,
    IReadOnlySet<string>? ActiveMods = null,
    ITypeMetadataProvider? Metadata = null,
    string SourceLanguage = "English",
    // 只载入指定 Mod（其 About/ 根目录）：Core + 该 Mod 两个活动项，用于编辑器“扫描单个 Mod 文件夹”；
    // 为空时按 ModsConfig 的全量活动列表载入。
    string? TargetModRoot = null);

public sealed record StaticLoadResult(
    string GameVersion,
    IReadOnlyList<PlannedFolder> Folders,
    IReadOnlyList<TranslationCandidate> Candidates,
    IReadOnlyList<KeyedEntry> Keyed,
    IReadOnlyList<string> Diagnostics,
    // 合并后的 `<Defs>` 文档（已应用补丁、继承尚未执行）；供清理工具等下游复用，避免重复收集。
    XDocument? MergedDefs = null);

/// <summary>按语言载入的现有译文（DefInjected + Keyed），用于导入、对齐与覆盖率回归。</summary>
public sealed record LanguageLoadResult(
    string Language,
    DefInjectionTranslationSet DefInjected,
    KeyedTranslationSet Keyed,
    IReadOnlyList<string> Diagnostics);

/// <summary>
/// L1→L4 静态载入流程（§2）：游戏版本/活动 Mod → catalog → LoadFolders 目录 → 文件系统收集 → DefInjected 键提取。
/// 纯静态、不执行游戏；用于和官方 zh_core 做覆盖率与键路径回归。
/// </summary>
public static class StaticLoader
{
    public static StaticLoadResult Load(StaticLoadOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.GameRoot);
        var root = Path.GetFullPath(options.GameRoot);
        var version = options.GameVersion ?? ReadVersion(root) ?? "1.7";
        var diagnostics = new List<string>();
        var (mods, active, activeOrder) = ResolveActiveMods(root, options, diagnostics);
        // 活动 Mod 已知才做严格 MayRequire 过滤；未知时 fail-open 并记诊断（用户要求"严格模式 + 未知诊断"）。
        IReadOnlySet<string>? strictMods =
            options.ActiveMods is not null || (activeOrder?.Count ?? 0) > 0 ? active : null;
        if (strictMods is null)
            diagnostics.Add("活动 Mod 未知（无 ModsConfig.xml 且未提供 ActiveMods）：MayRequire 条件按 fail-open 保留。");

        var folders = new List<PlannedFolder>();
        var collected = new List<(CollectedXml Xml, int ModOrder)>();
        var patches = new List<(XElement Root, int ModOrder, XmlSource Source)>();
        var keyed = new List<KeyedEntry>();
        var keyedTexts = new Dictionary<string, string>(StringComparer.Ordinal);
        var profile = BuildActiveProfile(root, active, activeOrder, options);
        var modOrder = 0;
        foreach (var mod in mods)
        {
            foreach (var folder in ResolveFolders(mod, version, profile, diagnostics))
            {
                folders.Add(folder);
                // §2.2：官方 XmlAssetsInModFolder 对每个 loadFolders 条目只递归该条目的 `Defs/` 子目录
                // （folderPath="Defs/"），根条目 `/` 不会递归到 1.5/1.6/1.7 版本目录里。
                var defsDir = Path.Combine(folder.FullPath, "Defs");
                if (!Directory.Exists(defsDir))
                    continue;
                using var fs = new DiskFileSystem(defsDir);
                var prefix = folder.RelativePath == "." ? "Defs" : folder.RelativePath + "/Defs";
                foreach (var item in new XmlCollector().CollectFromFileSystem(fs, mod.PackageId, prefix))
                    collected.Add((item, modOrder));
            }

            // §2.4：官方 LoadPatches 读取 `<modRoot>/Patches/**/*.xml`，按路径排序后依次应用。
            var patchDir = Path.Combine(mod.RootPath, "Patches");
            if (Directory.Exists(patchDir))
            {
                foreach (var patchPath in Directory.EnumerateFiles(patchDir, "*.xml", SearchOption.AllDirectories)
                             .OrderBy(p => p, StringComparer.Ordinal))
                {
                    try
                    {
                        var document = XDocument.Load(patchPath);
                        if (document.Root is not null)
                        {
                            patches.Add((document.Root, modOrder,
                                new XmlSource(mod.PackageId, LoadingKey.Normalize(Path.GetRelativePath(mod.RootPath, patchPath)), patchPath)));
                        }
                    }
                    catch (Exception ex)
                    {
                        diagnostics.Add($"{mod.PackageId}: 补丁文件 `{Path.GetFileName(patchPath)}` 解析失败：{ex.Message}");
                    }
                }
            }

            // §8.3：Keyed 源 = `<modRoot>/Languages/<源语言>/Keyed/**`（官方 GetLanguageFolderPath），
            // 键 = 顶层元素名（DirectXmlLoaderSimple.ValuesFromXmlFile），后载入 Mod 覆盖先载入。
            var sourceLanguageDir = Path.Combine(mod.RootPath, "Languages", options.SourceLanguage);
            if (Directory.Exists(sourceLanguageDir))
            {
                using var languageFs = new DiskFileSystem(sourceLanguageDir);
                var keyedSet = KeyedLanguageLoader.LoadFromFileSystem(
                    languageFs, options.SourceLanguage, mod.PackageId);
                diagnostics.AddRange(keyedSet.Diagnostics);
                foreach (var entry in keyedSet.Entries)
                {
                    if (keyedTexts.TryGetValue(entry.Key, out var earlier) &&
                        !string.Equals(earlier, entry.Text, StringComparison.Ordinal))
                    {
                        diagnostics.Add($"Keyed 键冲突 {entry.Key}: `{entry.Source.RelativePath}` 覆盖了先前条目。");
                    }
                    keyedTexts[entry.Key] = entry.Text;
                    keyed.Add(entry);
                }
            }
            modOrder++;
        }

        // §2.4：CombineIntoUnifiedXML + ApplyPatches——把所有 def 合并进统一 Defs 文档后按加载顺序应用补丁。
        var mergedRoot = new XElement("Defs");
        var ownership = new Dictionary<XElement, (CollectedXml Xml, int ModOrder)>();
        var skippedByCondition = 0;
        foreach (var (xml, order) in collected)
        foreach (var element in xml.Document.Root?.Elements() ?? [])
        {
            // 官方在 def 元素上带 MayRequire 时按活动 Mod 过滤；活动列表未知时 fail-open。
            if (ConditionalXml.Evaluate(element, strictMods) == ConditionState.Unsatisfied)
            {
                skippedByCondition++;
                continue;
            }
            var clone = new XElement(element);
            mergedRoot.Add(clone);
            ownership[clone] = (xml, order);
        }
        if (skippedByCondition > 0)
            diagnostics.Add($"MayRequire 严格模式：跳过 {skippedByCondition} 个未激活 DLC/Mod 的 def。");

        var mergedDocument = new XDocument(mergedRoot);
        // §5.1：FindMod 比较活动显示名（About.xml name），缺显示名时回退包 ID；不使用尾段/模糊匹配。
        var activeNames = mods
            .Select(m => ModAbout.TryRead(m.RootPath)?.DisplayName ?? m.PackageId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        // §3 patch_may_add：未静态求值的补丁操作可能新增本引擎看不到的键，标记其 xpath 命中的 def。
        var patchMayAddDefs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (patchRoot, order, source) in patches)
        {
            var before = mergedRoot.Elements().ToHashSet();
            var report = PatchEngine.ApplyWithReport(mergedDocument, [patchRoot], activeNames, diagnostics, source.RelativePath);
            foreach (var unknown in report.UnknownOperations)
            foreach (var defName in ResolveDefNames(mergedDocument, unknown.XPath))
            {
                patchMayAddDefs.Add(defName);
            }
            foreach (var element in mergedRoot.Elements().Where(e => !before.Contains(e)))
            {
                ownership[element] = (new CollectedXml(source, new XDocument(new XElement("Defs")), []), order);
            }
        }
        if (patchMayAddDefs.Count > 0)
            diagnostics.Add($"未静态求值的补丁操作命中 {patchMayAddDefs.Count} 个 def，已标注 patch_may_add。");

        // §2.5：先做 ParentName 继承合并，再按合并后的 def 形状提取键。
        var inputs = new List<InheritanceInput>();
        foreach (var element in mergedRoot.Elements())
        {
            if (!ownership.TryGetValue(element, out var owner))
            {
                diagnostics.Add($"补丁新增的 def `{element.Name.LocalName}` 缺少来源记录，已跳过。");
                continue;
            }
            var document = new XDocument(new XElement("Defs", new XElement(element)));
            inputs.Add(new InheritanceInput(new CollectedXml(owner.Xml.Source, document, owner.Xml.Marks), owner.ModOrder));
        }

        var inherited = DefInheritance.Apply(inputs, diagnostics);
        var candidates = new Dictionary<string, TranslationCandidate>(StringComparer.Ordinal);
        foreach (var def in inherited)
        {
            var defType = def.Element.Name.LocalName;
            if (string.Equals(defType, "Defs", StringComparison.Ordinal)) continue;
            var defName = (string?)def.Element.Element("defName");
            if (string.IsNullOrWhiteSpace(defName)) continue; // 无 defName 的 Name 节点是继承模板，不是可翻译 def
            var source = new SourceLocation(def.Source.PackageId, def.Source.RelativePath);
            // §3：def 元素本身带 MayRequire 系列条件时，其候选标注 conditional（已满足或活动列表未知时仍在结果中）。
            var marks = def.Marks;
            if (ConditionalXml.HasConditions(def.Element))
                marks = marks.Append(new OverReport(OverReportKind.Conditional, defName!)).ToArray();
            if (patchMayAddDefs.Contains(defName!))
                marks = marks.Append(new OverReport(OverReportKind.PatchMayAdd, defName!)).ToArray();
            foreach (var candidate in (options.Metadata is null
                         ? DefInjectedExtractor.ExtractElement(defType, def.Element, defName!, def.Source, marks, strictMods)
                         : FieldModelDefInjectedExtractor.ExtractElement(defType, def.Element, defName!, def.Source, marks, options.Metadata, strictMods)))
            {
                if (candidates.TryGetValue(candidate.Key, out var existing) &&
                    !string.Equals(existing.Text, candidate.Text, StringComparison.Ordinal))
                {
                    diagnostics.Add($"键冲突 {candidate.Key}: `{existing.Source.RelativePath}`({existing.Text}) 被 `{candidate.Source.RelativePath}`({candidate.Text}) 覆盖（后载入 Mod 胜出）。");
                }
                candidates[candidate.Key] = candidate;
            }
        }

        return new StaticLoadResult(
            version,
            folders,
            candidates.Values.OrderBy(c => c.Key, StringComparer.Ordinal).ToArray(),
            keyed,
            diagnostics,
            mergedDocument);
    }

    /// <summary>把补丁 xpath 命中节点回溯到所属 def 的 defName（用于 patch_may_add 影响范围）。</summary>
    private static IEnumerable<string> ResolveDefNames(XDocument document, string? xpath)
    {
        if (string.IsNullOrWhiteSpace(xpath)) return [];
        IEnumerable<System.Xml.Linq.XElement> targets;
        try
        {
            targets = document.XPathSelectElements(xpath);
        }
        catch (System.Xml.XPath.XPathException)
        {
            return [];
        }
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var target in targets)
        {
            var def = target.AncestorsAndSelf().FirstOrDefault(e => e.Element("defName") is not null);
            var name = def?.Element("defName")?.Value?.Trim();
            if (!string.IsNullOrEmpty(name)) names.Add(name);
        }
        return names;
    }

    /// <summary>
    /// 按语言载入活动 Mod（Core → DLC → Mods）的现有译文：`&lt;modRoot&gt;/Languages/&lt;language&gt;` 目录，
    /// 或游戏自带的 `&lt;language&gt;.tar` / `&lt;language&gt;.zip` 语言包（官方 1.7 语言包以 tar 分发）。
    /// </summary>
    public static LanguageLoadResult LoadLanguages(StaticLoadOptions options, string language)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(language);
        var root = Path.GetFullPath(options.GameRoot);
        var version = options.GameVersion ?? ReadVersion(root) ?? "1.7";
        var diagnostics = new List<string>();
        var (mods, active, activeOrder) = ResolveActiveMods(root, options, diagnostics);
        var profile = BuildActiveProfile(root, active, activeOrder, options);

        var defEntries = new List<TranslatedEntry>();
        var keyedEntries = new List<KeyedEntry>();
        var defTexts = new Dictionary<string, string>(StringComparer.Ordinal);
        var keyedTexts = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var mod in mods)
        {
            var decision = LoadFolders.SelectGroup(Path.GetFullPath(mod.RootPath), version, profile, diagnostics);
            var seenSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var found = false;
            foreach (var layer in decision.Layers)
            foreach (var source in LanguageResolver.DiscoverSources(mod.RootPath, layer, language, mod.PackageId, diagnostics))
            {
                if (!seenSources.Add(source.ActualName))
                {
                    diagnostics.Add($"{mod.PackageId}: 语言 `{language}` 在多个选中层重复，保留高优先级层 `{layer}`。");
                    continue;
                }
                found = true;
                using var fileSystem = source.FileSystem;
                var defSet = DefInjectedLanguageLoader.LoadFromFileSystem(fileSystem, language);
                diagnostics.AddRange(defSet.Diagnostics);
                foreach (var entry in defSet.Entries)
                {
                    if (defTexts.TryGetValue(entry.Key, out var earlier) &&
                        !string.Equals(earlier, entry.Text, StringComparison.Ordinal))
                    {
                        diagnostics.Add($"DefInjected 键冲突 {entry.Key}: `{entry.Source.RelativePath}` 覆盖了先前条目。");
                    }
                    defTexts[entry.Key] = entry.Text;
                    defEntries.Add(entry);
                }

                var keyedSet = KeyedLanguageLoader.LoadFromFileSystem(fileSystem, language, mod.PackageId);
                diagnostics.AddRange(keyedSet.Diagnostics);
                foreach (var entry in keyedSet.Entries)
                {
                    if (keyedTexts.TryGetValue(entry.Key, out var earlier) &&
                        !string.Equals(earlier, entry.Text, StringComparison.Ordinal))
                    {
                        diagnostics.Add($"Keyed 键冲突 {entry.Key}: `{entry.Source.RelativePath}` 覆盖了先前条目。");
                    }
                    keyedTexts[entry.Key] = entry.Text;
                    keyedEntries.Add(entry);
                }
            }
            if (!found)
                diagnostics.Add($"{mod.PackageId}: 选中加载层内不存在语言 `{language}`（目录或 `{language}.tar`）。");
        }

        return new LanguageLoadResult(
            language,
            new DefInjectionTranslationSet(language, defEntries, []),
            new KeyedTranslationSet(language, keyedEntries, []),
            diagnostics);
    }

    /// <summary>
    /// 读取旧式 `Languages/&lt;language&gt;/Backstories/Backstories.xml` 翻译（官方 BackstoryDef 注入来源，
    /// 1.7 官方中文包已不再提供；保留给旧 Mod/旧语言包做清理迁移）。
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> LoadLegacyBackstoryTranslations(
        StaticLoadOptions options, string language, List<string> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(language);
        var root = Path.GetFullPath(options.GameRoot);
        var version = options.GameVersion ?? ReadVersion(root) ?? "1.7";
        var (mods, _, _) = ResolveActiveMods(root, options, diagnostics);
        var merged = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);

        foreach (var mod in mods)
        {
            var decision = LoadFolders.SelectGroup(Path.GetFullPath(mod.RootPath), version, null, diagnostics);
            var seenSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var layer in decision.Layers)
            foreach (var source in LanguageResolver.DiscoverSources(mod.RootPath, layer, language, mod.PackageId, diagnostics))
            {
                if (!seenSources.Add(source.ActualName)) continue;
                using var fileSystem = source.FileSystem;
                foreach (var path in fileSystem.EnumerateFiles()
                             .Where(p => p.StartsWith("Backstories/", StringComparison.OrdinalIgnoreCase) &&
                                         p.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                             .OrderBy(p => p, StringComparer.Ordinal))
                {
                    try
                    {
                        using var stream = fileSystem.Open(path);
                        foreach (var (defName, fields) in LegacyBackstoryTranslations.Parse(XDocument.Load(stream)))
                            merged[defName] = fields;
                    }
                    catch (Exception ex) when (ex is IOException or System.Xml.XmlException)
                    {
                        diagnostics.Add($"读取旧式 Backstories 翻译失败：`{path}`：{ex.Message}");
                    }
                }
            }
        }

        return merged;
    }

    private static (ModDescriptor[] Mods, IReadOnlySet<string> Active, IReadOnlyList<string>? ActiveOrder) ResolveActiveMods(
        string root, StaticLoadOptions options, List<string> diagnostics)
    {
        // 单 Mod 模式：Core + 目标 Mod。目标 Mod 需要 Core 才能解析 ParentName 继承与共享类型。
        if (!string.IsNullOrWhiteSpace(options.TargetModRoot))
        {
            var targetRoot = Path.GetFullPath(options.TargetModRoot);
            var target = ModCatalogBuilder.Build([targetRoot]).FirstOrDefault(m =>
                string.Equals(Path.GetFullPath(m.RootPath), targetRoot, StringComparison.OrdinalIgnoreCase));
            if (target is null)
            {
                diagnostics.Add($"目标 Mod 缺少有效的 About/About.xml：`{targetRoot}`，按空结果处理。");
                return ([], new HashSet<string>(StringComparer.OrdinalIgnoreCase), []);
            }

            var discovered = DiscoverMods(root, options.LocalModRoots ?? []).ToList();
            var core = discovered.Where(m => string.Equals(m.PackageId, "Ludeon.RimWorld", StringComparison.OrdinalIgnoreCase)).ToList();
            // 优先使用目标 Mod 自身的目录实例（可能不在游戏 Mods 目录下）。
            var selectedMods = core.Concat([target]).DistinctBy(m => m.PackageId, StringComparer.OrdinalIgnoreCase).ToArray();
            var selectedActive = new HashSet<string>(selectedMods.Select(m => m.PackageId), StringComparer.OrdinalIgnoreCase);
            // 单 Mod 模式仍按调用方提供的活动列表判断 MayRequire/IfModActive（用于 DLC/依赖过滤），
            // 但不会因此载入这些 Mod 的 def——只影响条件判断。
            if (options.ActiveMods is { Count: > 0 } activeMods)
            {
                selectedActive.UnionWith(activeMods);
            }
            var selectedOrder = selectedMods.Select(m => m.PackageId).ToArray();
            return (selectedMods, selectedActive, selectedOrder);
        }

        IReadOnlyList<string>? activeOrder = options.ActiveMods is null
            ? ReadActiveMods(options.ModsConfigPath ?? Path.Combine(root, "ModsConfig.xml"))
            : null;
        var active = options.ActiveMods ?? new HashSet<string>(activeOrder!, StringComparer.OrdinalIgnoreCase);
        var mods = DiscoverMods(root, options.LocalModRoots ?? [])
            .Where(m => active.Count == 0 || active.Contains(m.PackageId))
            .OrderBy(m => activeOrder is null ? int.MaxValue : IndexOf(activeOrder, m.PackageId))
            .ThenBy(m => m.PackageId, StringComparer.Ordinal)
            .ToArray();
        if (mods.Length == 0) diagnostics.Add("未发现任何含 About/About.xml 的 Mod，或活动列表为空。");
        return (mods, active, activeOrder);
    }

    private static string? ReadVersion(string gameRoot)
    {
        var path = Path.Combine(gameRoot, "Version.txt");
        return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
    }

    /// <summary>读取 ModsConfig.xml 的 activeMods 列表；文件不存在时返回空列表。</summary>
    public static List<string> ReadActiveMods(string modsConfigPath)
    {
        if (!File.Exists(modsConfigPath)) return [];
        var doc = XDocument.Load(modsConfigPath);
        return doc.Root?.Element("activeMods")?.Elements("li")
            .Select(li => (li.Value ?? string.Empty).Trim())
            .Where(s => s.Length > 0).ToList() ?? [];
    }

    private static IReadOnlyList<ModDescriptor> DiscoverMods(string gameRoot, IReadOnlyList<string> extraRoots)
    {
        var roots = new List<string> { gameRoot };
        roots.AddRange(SafeDirectories(Path.Combine(gameRoot, "Data")));
        roots.AddRange(SafeDirectories(Path.Combine(gameRoot, "Mods")));
        roots.AddRange(extraRoots);
        return ModCatalogBuilder.Build(roots);
    }

    private static IEnumerable<string> SafeDirectories(string path) =>
        Directory.Exists(path) ? Directory.EnumerateDirectories(path, "*", SearchOption.TopDirectoryOnly) : [];

    private static int IndexOf(IReadOnlyList<string> order, string packageId) =>
        Enumerable.Range(0, order.Count).Where(i => string.Equals(order[i], packageId, StringComparison.OrdinalIgnoreCase))
            .Select(i => (int?)i).FirstOrDefault() ?? int.MaxValue;

    private static ActiveProfile BuildActiveProfile(
        string gameRoot, IReadOnlySet<string> active, IReadOnlyList<string>? activeOrder, StaticLoadOptions options)
    {
        if (activeOrder is { Count: > 0 })
        {
            var mods = activeOrder
                .Select((id, index) => new ActiveMod(
                    id,
                    ActiveProfile.NoSuffixOf(id),
                    Order: index,
                    Version: null,
                    Root: gameRoot,
                    ContentAvailable: true))
                .ToList();
            return new ActiveProfile(ActiveState.KnownOrdered, mods, options.ModsConfigPath ?? "ModsConfig.xml");
        }
        if (options.ActiveMods is { Count: > 0 })
        {
            var mods = options.ActiveMods
                .Select((id, index) => new ActiveMod(id, ActiveProfile.NoSuffixOf(id), Order: index, Root: gameRoot))
                .ToList();
            return new ActiveProfile(ActiveState.KnownOrdered, mods, "options.ActiveMods");
        }
        if (active.Count > 0)
        {
            var mods = active
                .Select((id, index) => new ActiveMod(id, ActiveProfile.NoSuffixOf(id), Order: index, Root: gameRoot))
                .ToList();
            return new ActiveProfile(ActiveState.KnownOrdered, mods, "active-set");
        }
        return ActiveProfile.Unknown;
    }

    private static IEnumerable<PlannedFolder> ResolveFolders(
        ModDescriptor mod, string version, ActiveProfile profile, List<string> diagnostics)
    {
        var modRoot = Path.GetFullPath(mod.RootPath);
        var loadFoldersPath = LoadFolders.PathFor(modRoot);
        var decision = LoadFolders.SelectGroup(modRoot, version, profile, diagnostics);
        if (decision.SelectedKey is null && loadFoldersPath is null)
            diagnostics.Add($"{mod.PackageId}: 无 LoadFolders.xml，按默认目录回退（版本目录 → Common → 根）。");
        else if (decision.Layers.Count == 0)
            diagnostics.Add($"{mod.PackageId}: LoadFolders 组全被条件过滤，按官方行为不加载任何目录。");
        else if (loadFoldersPath is not null)
            diagnostics.Add($"{mod.PackageId}: LoadFolders 选中 `{decision.SelectedKey}`（{decision.Reason}），加载 {decision.Layers.Count} 层。");

        foreach (var rel in decision.Layers)
        {
            // 官方 LoadFolders 语义：`/` 表示 Mod 根目录；这里必须先把 `/`、`\` 与首尾分隔符归一化，
            // 否则 Path.Combine(modRoot, "/") 会得到驱动器根（如 C:\），枚举整个磁盘。
            var normalized = NormalizeRelativeFolder(rel);
            var full = Path.GetFullPath(Path.Combine(
                modRoot,
                normalized == "." ? string.Empty : normalized.Replace('/', Path.DirectorySeparatorChar)));
            if (Directory.Exists(full))
                yield return new PlannedFolder(mod.PackageId, LoadingKey.Normalize(normalized), full, false);
            else if (normalized != ".")
                diagnostics.Add($"{mod.PackageId}: 声明目录不存在，已跳过 `{rel}`。");
        }
    }

    private static string NormalizeRelativeFolder(string rel)
    {
        var normalized = rel.Trim().Replace('\\', '/');
        normalized = normalized.TrimStart('/');
        normalized = normalized.TrimEnd('/');
        return normalized.Length == 0 ? "." : normalized;
    }

}

/// <summary>从已收集的 Def XML 中提取 DefInjected 候选（§8.2：类型路德名 + AST 路径）。</summary>
public static class DefInjectedExtractor
{
    private static readonly HashSet<string> NonTextFields = new(StringComparer.OrdinalIgnoreCase)
        { "defName", "Class", "Name", "ParentName", "First" };

    public static IEnumerable<TranslationCandidate> Extract(
        CollectedXml collected, IReadOnlySet<string>? activeMods = null)
    {
        ArgumentNullException.ThrowIfNull(collected);
        var root = collected.Document.Root;
        if (root is null) yield break;
        foreach (var def in root.Elements())
        {
            var defType = def.Name.LocalName;
            if (string.Equals(defType, "Defs", StringComparison.Ordinal)) continue;
            var defName = (string?)def.Element("defName") ?? (string?)def.Attribute("Name");
            if (string.IsNullOrWhiteSpace(defName)) continue;
            foreach (var candidate in ExtractElement(defType, def, defName!, collected.Source, collected.Marks, activeMods))
                yield return candidate;
        }
    }

    /// <summary>对单个（继承合并后的）def 元素生成 AST 路径候选。</summary>
    public static IEnumerable<TranslationCandidate> ExtractElement(
        string defType, XElement def, string defName, XmlSource source, IReadOnlyList<OverReport> marks,
        IReadOnlySet<string>? activeMods = null)
    {
        if (ConditionalXml.Evaluate(def, activeMods) == ConditionState.Unsatisfied) yield break;
        foreach (var leaf in Leaves(def, def, activeMods))
        {
            var text = (leaf.Value ?? string.Empty).Trim();
            if (text.Length is 0 or > 400 || !text.Any(char.IsLetter)) continue;
            yield return new TranslationCandidate(
                AstPath.Build(defType, defName, def, leaf),
                text,
                defName,
                new SourceLocation(source.PackageId, source.RelativePath),
                marks);
        }
    }

    private static IEnumerable<XElement> Leaves(XElement defRoot, XElement node, IReadOnlySet<string>? activeMods)
    {
        foreach (var child in node.Elements())
        {
            if (NonTextFields.Contains(child.Name.LocalName)) continue;
            if (ConditionalXml.Evaluate(child, activeMods) == ConditionState.Unsatisfied) continue;
            if (child.HasElements) foreach (var nested in Leaves(defRoot, child, activeMods)) yield return nested;
            else yield return child;
        }
    }
}
