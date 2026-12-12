using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RimTransAI.Models;

namespace RimTransAI.Services;

public sealed record FileGenerationResult(
    int SuccessfulFileCount,
    int DeletedFileCount,
    int FailedFileCount,
    int FailedNodeCount,
    IReadOnlyList<string> SuccessfulVersions,
    IReadOnlyList<string>? ShadowedLanguageArchives = null)
{
    /// <summary>
    /// 1.7 起 Languages 下的语言目录可以被同名 .tar 取代，且引擎优先读取 tar。
    /// 这些路径非空时，本次写入的散文件不会被游戏加载，因此不算完全成功。
    /// </summary>
    public IReadOnlyList<string> ShadowedArchives => ShadowedLanguageArchives ?? [];

    public bool IsCompleteSuccess =>
        FailedFileCount == 0 && FailedNodeCount == 0 && ShadowedArchives.Count == 0;

    public int ChangedFileCount => SuccessfulFileCount + DeletedFileCount;
}

public class FileGeneratorService
{
    private readonly ILogger<FileGeneratorService> _logger;

    public FileGeneratorService(ILogger<FileGeneratorService>? logger = null)
    {
        _logger = logger ?? NullLogger<FileGeneratorService>.Instance;
    }

    /// <summary>
    /// 生成翻译文件（兼容入口，返回成功文件数）。写盘前由 <see cref="TranslationWriteService"/> 负责备份与回滚。
    /// </summary>
    public int GenerateFiles(string modRootPath, string targetLang, IEnumerable<TranslationItem> items) =>
        GenerateFilesDetailed(modRootPath, targetLang, items).SuccessfulFileCount;

    /// <summary>
    /// 生成翻译文件并返回详细结果。只写确定的目标文件（原子替换），不删除无关文件；
    /// 每个文件写盘后做回读校验，校验失败计为失败文件，由调用方决定回滚。
    /// </summary>
    public FileGenerationResult GenerateFilesDetailed(
        string modRootPath,
        string targetLang,
        IEnumerable<TranslationItem> items)
    {
        var sourceItems = items.ToList();
        if (sourceItems.Count == 0)
        {
            return new FileGenerationResult(0, 0, 0, 0, []);
        }

        var groupedByTargetPath = sourceItems
            .Select(item => new
            {
                Item = item,
                TargetPath = DetermineOutputPath(modRootPath, item.FilePath, item.DefType, item.Version, targetLang)
            })
            .Where(x => !string.IsNullOrWhiteSpace(x.TargetPath))
            .GroupBy(x => x.TargetPath!, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var shadowedArchives = FindShadowedLanguageArchives(modRootPath, groupedByTargetPath
            .SelectMany(group => group.Select(x => x.Item.Version))
            .Distinct(StringComparer.OrdinalIgnoreCase),
            targetLang);

        var successfulFileCount = 0;
        var deletedFileCount = 0;
        var failedFileCount = 0;
        var failedNodeCount = 0;
        var successfulVersions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in groupedByTargetPath)
        {
            var targetPath = group.Key;
            var allGroupItems = group.Select(x => x.Item).ToList();
            if (allGroupItems.Count == 0)
            {
                continue;
            }

            var groupItems = allGroupItems
                .Where(item =>
                    !item.IsExcluded &&
                    !string.IsNullOrWhiteSpace(item.TranslatedText) &&
                    item.Status == "已翻译")
                .ToList();

            try
            {
                if (groupItems.Count == 0)
                {
                    if (allGroupItems.Any(item => item.IsExcluded) && File.Exists(targetPath))
                    {
                        EnsureTargetUnderRoot(modRootPath, targetPath);
                        var fileInfo = new FileInfo(targetPath);
                        if (fileInfo.IsReadOnly)
                        {
                            fileInfo.IsReadOnly = false;
                        }

                        File.Delete(targetPath);
                        deletedFileCount++;
                        foreach (var version in allGroupItems.Select(item => item.Version ?? string.Empty))
                        {
                            successfulVersions.Add(version);
                        }
                        _logger.LogInformation("已删除不再包含翻译字段的旧文件 TargetPath={TargetPath}", targetPath);
                    }

                    continue;
                }

                var isBackstoryFile = groupItems.All(x =>
                    x.DefType.Equals("BackstoryDef", StringComparison.OrdinalIgnoreCase));
                var isStringsFile = groupItems.All(x =>
                    x.DefType.Equals("Strings", StringComparison.OrdinalIgnoreCase));

                var dir = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrWhiteSpace(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                EnsureTargetUnderRoot(modRootPath, targetPath);

                if (File.Exists(targetPath))
                {
                    var fileInfo = new FileInfo(targetPath);
                    if (fileInfo.IsReadOnly)
                    {
                        fileInfo.IsReadOnly = false;
                    }
                }

                if (isStringsFile)
                {
                    var lines = groupItems
                        .OrderBy(x => ParseStringsLineIndex(x.Key))
                        .Select(x => x.TranslatedText)
                        .ToList();
                    WriteLinesAtomically(targetPath, lines);
                    VerifyStringsFile(targetPath, groupItems);
                }
                else
                {
                    var doc = isBackstoryFile
                        ? BuildBackstoryDocument(groupItems, () => failedNodeCount++)
                        : BuildLanguageDataDocument(groupItems, () => failedNodeCount++);
                    WriteDocumentAtomically(doc, targetPath);
                    VerifyDocumentFile(targetPath, groupItems, isBackstoryFile);
                }

                successfulFileCount++;
                foreach (var version in groupItems.Select(x => x.Version ?? string.Empty))
                {
                    successfulVersions.Add(version);
                }
                _logger.LogDebug("翻译文件已保存 TargetPath={TargetPath}", targetPath);
            }
            catch (Exception ex)
            {
                failedFileCount++;
                _logger.LogError(ex, "写入翻译文件失败 TargetPath={TargetPath}", targetPath);
            }
        }

        if (shadowedArchives.Count > 0 && (successfulFileCount > 0 || deletedFileCount > 0))
        {
            foreach (var archive in shadowedArchives)
            {
                _logger.LogUserError(
                    null,
                    "目标语言目录被压缩包遮蔽，本次写入不会生效：{ArchivePath}。" +
                    "1.7 引擎优先读取 .tar，请备份后删除或重命名该压缩包，再重新生成。",
                    archive);
            }
        }

        return new FileGenerationResult(
            successfulFileCount,
            deletedFileCount,
            failedFileCount,
            failedNodeCount,
            successfulVersions.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray(),
            shadowedArchives);
    }

    /// <summary>
    /// 找出会被 .tar 遮蔽的语言目录：1.7 的 AbstractFilesystem 在 Languages/X.tar 存在时读取 tar 并忽略 X 目录。
    /// </summary>
    private static List<string> FindShadowedLanguageArchives(
        string modRootPath,
        IEnumerable<string?> versions,
        string targetLang)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(targetLang))
        {
            return result;
        }

        var contentRoots = new List<string> { modRootPath };
        foreach (var version in versions)
        {
            if (!string.IsNullOrWhiteSpace(version))
            {
                contentRoots.Add(Path.Combine(modRootPath, version!));
            }
        }

        foreach (var contentRoot in contentRoots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var languagesRoot = Path.Combine(contentRoot, "Languages");
            if (!Directory.Exists(languagesRoot))
            {
                continue;
            }

            try
            {
                var archive = Directory
                    .EnumerateFiles(languagesRoot, "*.tar", SearchOption.TopDirectoryOnly)
                    .FirstOrDefault(file => string.Equals(
                        Path.GetFileNameWithoutExtension(file),
                        targetLang.Trim(),
                        StringComparison.OrdinalIgnoreCase));

                if (archive != null && !result.Contains(archive, StringComparer.OrdinalIgnoreCase))
                {
                    result.Add(archive);
                }
            }
            catch (Exception)
            {
                // 目录不可读时由后续写入路径给出明确错误。
            }
        }

        return result;
    }

    /// <summary>
    /// 由条目来源与版本推算目标语言文件路径（写盘与回读校验共用）。
    /// </summary>
    internal static string? DetermineOutputPath(string modRoot, string originalPath, string defType, string version, string targetLang)
    {
        var contentRoot = string.IsNullOrEmpty(version) ? modRoot : Path.Combine(modRoot, version);

        if (string.Equals(defType, "BackstoryDef", StringComparison.OrdinalIgnoreCase))
        {
            return Path.Combine(contentRoot, "Languages", targetLang, "Backstories", "Backstories.xml");
        }

        // 标准化路径
        var normalizedPath = (originalPath ?? string.Empty)
            .Replace('\\', Path.DirectorySeparatorChar)
            .Replace('/', Path.DirectorySeparatorChar);
        // 相对路径也按包含目录处理，保证 "Keyed/xxx.xml" 之类的来源能命中目录分支。
        if (!normalizedPath.StartsWith(Path.DirectorySeparatorChar))
        {
            normalizedPath = Path.DirectorySeparatorChar + normalizedPath;
        }

        // 处理 Strings（名称池等 .txt 文件，保持相对子目录结构）
        var stringsPattern = $"{Path.DirectorySeparatorChar}Strings{Path.DirectorySeparatorChar}";
        var stringsFolderIndex = normalizedPath.LastIndexOf(stringsPattern, StringComparison.OrdinalIgnoreCase);
        if (stringsFolderIndex != -1)
        {
            var stringsRelative = normalizedPath[(stringsFolderIndex + stringsPattern.Length)..];
            return Path.Combine(contentRoot, "Languages", targetLang, "Strings", stringsRelative);
        }

        // 处理 Keyed/CodeLinked
        var keyedPattern = $"{Path.DirectorySeparatorChar}Keyed{Path.DirectorySeparatorChar}";
        var codeLinkedPattern = $"{Path.DirectorySeparatorChar}CodeLinked{Path.DirectorySeparatorChar}";
        var keyedIndex = normalizedPath.LastIndexOf(keyedPattern, StringComparison.OrdinalIgnoreCase);
        var codeLinkedIndex = normalizedPath.LastIndexOf(codeLinkedPattern, StringComparison.OrdinalIgnoreCase);
        var keyedFolderIndex = Math.Max(keyedIndex, codeLinkedIndex);

        if (keyedFolderIndex != -1)
        {
            var selectedPattern = keyedFolderIndex == keyedIndex ? keyedPattern : codeLinkedPattern;
            var relativePath = normalizedPath[(keyedFolderIndex + selectedPattern.Length)..];
            return Path.Combine(contentRoot, "Languages", targetLang, "Keyed", relativePath);
        }

        // 处理 DefInjected/DefLinked（来源于语言目录时保留子目录结构）
        var defInjectedPattern = $"{Path.DirectorySeparatorChar}DefInjected{Path.DirectorySeparatorChar}";
        var defLinkedPattern = $"{Path.DirectorySeparatorChar}DefLinked{Path.DirectorySeparatorChar}";
        var defInjectedIndex = normalizedPath.LastIndexOf(defInjectedPattern, StringComparison.OrdinalIgnoreCase);
        var defLinkedIndex = normalizedPath.LastIndexOf(defLinkedPattern, StringComparison.OrdinalIgnoreCase);
        var defInjectedFolderIndex = Math.Max(defInjectedIndex, defLinkedIndex);
        if (defInjectedFolderIndex != -1)
        {
            var selectedPattern = defInjectedFolderIndex == defInjectedIndex ? defInjectedPattern : defLinkedPattern;
            var relativePath = normalizedPath[(defInjectedFolderIndex + selectedPattern.Length)..];
            return Path.Combine(contentRoot, "Languages", targetLang, "DefInjected", relativePath);
        }

        // 处理 DefInjected（来源于 Defs）
        if (!string.IsNullOrWhiteSpace(defType))
        {
            var defsPattern = $"{Path.DirectorySeparatorChar}Defs{Path.DirectorySeparatorChar}";
            var defsIndex = normalizedPath.LastIndexOf(defsPattern, StringComparison.OrdinalIgnoreCase);

            string relativeFileName;
            if (defsIndex != -1)
            {
                // 保留 Defs 后的子目录结构，防止同名文件冲突
                relativeFileName = normalizedPath[(defsIndex + defsPattern.Length)..];
            }
            else
            {
                relativeFileName = Path.GetFileName(normalizedPath);
            }

            return Path.Combine(contentRoot, "Languages", targetLang, "DefInjected", defType, relativeFileName);
        }

        // 处理虚拟路径/DLL
        if (normalizedPath.Contains(".dll", StringComparison.OrdinalIgnoreCase) || 
            normalizedPath.StartsWith("[") || 
            !Path.IsPathRooted(normalizedPath))
        {
            return Path.Combine(contentRoot, "Languages", targetLang, "Keyed", "Generated_Code.xml");
        }

    // 兜底
        return Path.Combine(contentRoot, "Languages", targetLang, "Keyed", "Misc_Generated.xml");
    }

    /// <summary>写盘安全闸：目标文件必须位于 Mod 根目录之内，防止路径穿越写出 Mod。</summary>
    private static void EnsureTargetUnderRoot(string modRoot, string targetPath)
    {
        var root = Path.GetFullPath(modRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                   + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(targetPath);
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"输出路径越界，已拒绝写入：{targetPath}");
        }
    }

    /// <summary>先写临时文件再原子替换，避免写入失败留下半截文档。</summary>
    private static void WriteDocumentAtomically(XDocument doc, string targetPath)
    {
        var tempPath = targetPath + ".rimtransai.tmp";
        try
        {
            using (var stream = new MemoryStream())
            {
                doc.Save(stream);
                File.WriteAllBytes(tempPath, stream.ToArray());
            }

            File.Move(tempPath, targetPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    /// <summary>Keyed Strings 纯文本文件的原子写入。</summary>
    private static void WriteLinesAtomically(string targetPath, IReadOnlyList<string> lines)
    {
        var tempPath = targetPath + ".rimtransai.tmp";
        try
        {
            File.WriteAllLines(tempPath, lines, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, targetPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    /// <summary>写盘后回读：确认每个条目的键与译文都真实落盘（防“写成功但内容丢失”）。</summary>
    private static void VerifyDocumentFile(
        string targetPath,
        IReadOnlyList<TranslationItem> items,
        bool isBackstoryFile)
    {
        if (!File.Exists(targetPath))
        {
            throw new InvalidOperationException($"回读校验失败：文件不存在 {targetPath}");
        }

        var descendants = XDocument.Load(targetPath).Descendants().ToList();
        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.Key))
            {
                continue;
            }

            if (isBackstoryFile)
            {
                SplitBackstoryKey(item.Key, out var identifier, out var fieldName);
                var mappedField = MapBackstoryFieldName(fieldName);
                if (string.IsNullOrWhiteSpace(identifier) || string.IsNullOrWhiteSpace(mappedField))
                {
                    continue;
                }

                var container = descendants.FirstOrDefault(element =>
                    string.Equals(element.Name.LocalName, identifier, StringComparison.OrdinalIgnoreCase));
                var valueElement = container?.Elements().FirstOrDefault(element =>
                    string.Equals(element.Name.LocalName, mappedField, StringComparison.OrdinalIgnoreCase));
                if (valueElement == null || !string.Equals(valueElement.Value, item.TranslatedText, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"回读校验失败：缺少或内容不一致 {item.Key}");
                }

                continue;
            }

            var element = descendants.FirstOrDefault(candidate =>
                string.Equals(candidate.Name.LocalName, item.Key, StringComparison.OrdinalIgnoreCase));
            if (element == null)
            {
                throw new InvalidOperationException($"回读校验失败：缺少键 {item.Key}");
            }

            if (item.IsListReplacement)
            {
                var expectedLines = (item.TranslatedText ?? string.Empty)
                    .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(line => !string.IsNullOrWhiteSpace(line))
                    .ToArray();
                var actualLines = element.Elements("li").Select(li => li.Value).ToArray();
                if (!actualLines.SequenceEqual(expectedLines, StringComparer.Ordinal))
                {
                    throw new InvalidOperationException($"回读校验失败：列表内容不一致 {item.Key}");
                }
            }
            else if (!string.Equals(element.Value, item.TranslatedText, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"回读校验失败：内容不一致 {item.Key}");
            }
        }
    }

    /// <summary>Strings 文本文件写盘后回读校验。</summary>
    private static void VerifyStringsFile(string targetPath, IReadOnlyList<TranslationItem> items)
    {
        if (!File.Exists(targetPath))
        {
            throw new InvalidOperationException($"回读校验失败：文件不存在 {targetPath}");
        }

        var lines = File.ReadAllLines(targetPath);
        foreach (var item in items)
        {
            var index = ParseStringsLineIndex(item.Key);
            if (index < 0 || index >= lines.Length || !string.Equals(lines[index], item.TranslatedText, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"回读校验失败：Strings 行内容不一致 {item.Key}");
            }
        }
    }

    private XDocument BuildLanguageDataDocument(List<TranslationItem> items, Action onNodeFailure)
    {
        var doc = new XDocument(new XDeclaration("1.0", "utf-8", "yes"));
        var root = new XElement("LanguageData");
        doc.Add(root);

        root.Add(new XComment(" Generated by RimTransAI "));

        var dedupedByKey = new Dictionary<string, TranslationItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.Key))
            {
                continue;
            }

            dedupedByKey[item.Key] = item;
        }

        foreach (var key in dedupedByKey.Keys.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            var item = dedupedByKey[key];
            try
            {
                var safeOriginal = (item.OriginalText ?? string.Empty).Replace("--", "- -");
                root.Add(new XComment($" EN: {safeOriginal} "));

                // 支持整体列表翻译（[TranslationCanChangeCount] 特性）
                if (item.IsListReplacement)
                {
                    // 创建包含 <li> 子元素的节点
                    var listElement = new XElement(item.Key);
                    var translatedLines = (item.TranslatedText ?? string.Empty)
                        .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                        .Select(line => line.Trim())
                        .Where(line => !string.IsNullOrWhiteSpace(line));

                    foreach (var line in translatedLines)
                    {
                        listElement.Add(new XElement("li", line));
                    }

                    root.Add(listElement);
                }
                else
                {
                    // 普通字段翻译
                    root.Add(new XElement(item.Key, item.TranslatedText));
                }
            }
            catch (Exception ex)
            {
                onNodeFailure();
                _logger.LogError(ex, "XML 节点创建失败 TranslationKey={TranslationKey}", item.Key);
                root.Add(new XComment($" ERROR: Could not save key '{item.Key}' "));
            }
        }

        return doc;
    }

    private XDocument BuildBackstoryDocument(List<TranslationItem> items, Action onNodeFailure)
    {
        var doc = new XDocument(new XDeclaration("1.0", "utf-8", "yes"));
        var root = new XElement("BackstoryTranslations");
        doc.Add(root);

        root.Add(new XComment(" Generated by RimTransAI "));

        var parsedItems = items
            .Select(item =>
            {
                SplitBackstoryKey(item.Key, out var identifier, out var fieldName);
                return new { Item = item, Identifier = identifier, FieldName = fieldName };
            })
            .ToList();

        foreach (var entry in parsedItems.Where(x =>
                     string.IsNullOrWhiteSpace(x.Identifier) ||
                     string.IsNullOrWhiteSpace(x.FieldName)))
        {
            onNodeFailure();
            _logger.LogWarning("Backstory 翻译键格式无效 TranslationKey={TranslationKey}", entry.Item.Key);
        }

        var groupedByIdentifier = parsedItems
            .Where(x => !string.IsNullOrWhiteSpace(x.Identifier) && !string.IsNullOrWhiteSpace(x.FieldName))
            .GroupBy(x => x.Identifier!, StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase);

        foreach (var identifierGroup in groupedByIdentifier)
        {
            var backstoryElement = new XElement(identifierGroup.Key);
            var perField = new Dictionary<string, TranslationItem>(StringComparer.OrdinalIgnoreCase);

            foreach (var entry in identifierGroup)
            {
                perField[entry.FieldName!] = entry.Item;
            }

            foreach (var fieldName in perField.Keys.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                var item = perField[fieldName];
                var legacyFieldName = MapBackstoryFieldName(fieldName);
                if (string.IsNullOrWhiteSpace(legacyFieldName))
                {
                    onNodeFailure();
                    _logger.LogWarning("Backstory 字段不受支持 TranslationKey={TranslationKey}", item.Key);
                    continue;
                }

                backstoryElement.Add(new XElement(legacyFieldName, item.TranslatedText));
            }

            if (backstoryElement.HasElements)
            {
                root.Add(backstoryElement);
            }
        }

        return doc;
    }

    private static void SplitBackstoryKey(string key, out string identifier, out string fieldName)
    {
        identifier = string.Empty;
        fieldName = string.Empty;

        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        var firstDot = key.IndexOf('.');
        if (firstDot <= 0 || firstDot >= key.Length - 1)
        {
            return;
        }

        identifier = key[..firstDot].Trim();
        fieldName = key[(firstDot + 1)..].Trim();
    }

    private static string MapBackstoryFieldName(string fieldName)
    {
        if (fieldName.Equals("description", StringComparison.OrdinalIgnoreCase))
        {
            return "desc";
        }

        if (fieldName.Equals("title", StringComparison.OrdinalIgnoreCase) ||
            fieldName.Equals("titleFemale", StringComparison.OrdinalIgnoreCase) ||
            fieldName.Equals("titleShort", StringComparison.OrdinalIgnoreCase) ||
            fieldName.Equals("titleShortFemale", StringComparison.OrdinalIgnoreCase))
        {
            return fieldName;
        }

        return string.Empty;
    }

    private static int ParseStringsLineIndex(string key)
    {
        var lastDot = key.LastIndexOf('.');
        if (lastDot >= 0 && lastDot < key.Length - 1 &&
            int.TryParse(key.Substring(lastDot + 1), out var index))
        {
            return index;
        }

        return int.MaxValue;
    }
}
