using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using RimTransAI.Loading;
using RimTransAI.Models;

namespace RimTransAI.Services;

/// <summary>隔离生成计划中的一个输出文件/元素（B11 §6.2：确认前给出完整文件、类型、键）。</summary>
public sealed record GenerationFile(string RelativeFile, string Element, string Text, ValueKind Kind);

/// <summary>隔离生成计划：全部条目可写才允许发布；问题清单给出不可写原因。</summary>
public sealed record IsolatedGenerationPlan(
    IReadOnlyList<GenerationFile> Files,
    IReadOnlyList<string> Problems)
{
    public bool CanPublish => Files.Count > 0 && Problems.Count == 0;
}

/// <summary>
/// §6.2 隔离生成：只使用已绑定（Binding/Value）的条目，投影到加载树外的新目录，
/// 经同卷暂存 → 回读校验 → 无覆盖重命名发布；绝不改写游戏/Mod 语言目录。
/// </summary>
public static class IsolatedFileGenerator
{
    /// <summary>确认前规划：逐条目做写投影，列出目标文件、元素名、译文与不可写原因。</summary>
    public static IsolatedGenerationPlan Plan(
        IEnumerable<TranslationItem> items,
        string language,
        IReadOnlyCollection<string>? excludedRelativeFiles = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        var excluded = new HashSet<string>(
            excludedRelativeFiles ?? Array.Empty<string>(),
            StringComparer.OrdinalIgnoreCase);
        var files = new List<GenerationFile>();
        var problems = new List<string>();
        var seen = new HashSet<(string File, string Element)>();

        foreach (var item in items)
        {
            if (item.IsExcluded)
            {
                continue;
            }

            if (item.Binding is null || item.Value is null)
            {
                problems.Add($"条目 `{item.Key}` 缺少结构绑定/结构化译文，需重新扫描后再生成（拒绝用展示文本猜测）。");
                continue;
            }

            var projected = WriteProjection.Project(item.Binding, item.Value, language);
            if (!projected.Success)
            {
                problems.Add($"条目 `{item.Key}` 无法投影：{projected.Error}（{projected.Detail}）");
                continue;
            }

            if (excluded.Contains(projected.RelativeFile))
            {
                continue;
            }

            var text = ValueText(item.Value);
            if (!seen.Add((projected.RelativeFile, projected.XmlElementName)))
            {
                problems.Add($"重复输出目标：{projected.RelativeFile} / {projected.XmlElementName}");
                continue;
            }

            files.Add(new GenerationFile(projected.RelativeFile, projected.XmlElementName, text, item.Value.Kind));
        }

        if (files.Count == 0 && problems.Count == 0)
        {
            problems.Add("没有任何可发布条目。");
        }

        return new IsolatedGenerationPlan(files, problems);
    }

    /// <summary>
    /// 生成到全新目录：暂存写入 → 解析回读核对 → 同卷无覆盖发布。
    /// 目的已存在时直接拒绝（不合并、不覆盖）。
    /// </summary>
    public static IsolatedGenerationPlan GenerateToNewDirectory(
        IEnumerable<TranslationItem> items,
        string destination,
        string language,
        IReadOnlyCollection<string>? excludedRelativeFiles = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        var plan = Plan(items, language, excludedRelativeFiles);
        if (!plan.CanPublish)
        {
            throw new InvalidOperationException("生成计划存在不可写项：" + string.Join("；", plan.Problems));
        }

        var destinationFull = Path.GetFullPath(destination);
        if (Directory.Exists(destinationFull) || File.Exists(destinationFull))
        {
            throw new IOException($"目的已存在，拒绝覆盖：{destinationFull}");
        }

        var stage = OutputPublisher.CreateStage(destinationFull);
        try
        {
            foreach (var group in plan.Files.GroupBy(file => file.RelativeFile, StringComparer.OrdinalIgnoreCase))
            {
                if (!OutputPublisher.TryValidateRelative(stage, group.Key, out var reason))
                {
                    throw new InvalidOperationException(reason);
                }

                var path = Path.Combine(stage, group.Key.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var document = new XDocument(
                    new XDeclaration("1.0", "utf-8", null),
                    new XElement("LanguageData",
                        group.Select(file => BuildElement(file)).ToArray()));
                document.Save(path);
            }

            VerifyStage(stage, plan.Files);
            OutputPublisher.PublishNew(stage, destinationFull);
            return plan;
        }
        catch
        {
            OutputPublisher.TryCleanupStage(stage);
            throw;
        }
    }

    private static XElement BuildElement(GenerationFile file)
    {
        var element = new XElement(file.Element);
        if (file.Kind == ValueKind.SlateXml)
        {
            try
            {
                var fragment = XElement.Parse("<v>" + file.Text + "</v>");
                element.Add(fragment.Nodes());
                return element;
            }
            catch (XmlException)
            {
                // 非法标记按纯文本写入，避免丢译文。
            }
        }

        element.Value = file.Text;
        return element;
    }

    private static string ValueText(TranslationValue value) => value.Kind switch
    {
        ValueKind.FullList => string.Join("\n", value.Items ?? []),
        _ => value.Text ?? string.Empty,
    };

    /// <summary>暂存回读：重解析每个 XML、核对根/元素/文本，不调用投影器。</summary>
    private static void VerifyStage(string stage, IReadOnlyList<GenerationFile> files)
    {
        foreach (var group in files.GroupBy(file => file.RelativeFile, StringComparer.OrdinalIgnoreCase))
        {
            var path = Path.Combine(stage, group.Key.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path))
            {
                throw new InvalidOperationException($"暂存缺少文件：{group.Key}");
            }

            XDocument document;
            try
            {
                document = XDocument.Load(path, LoadOptions.PreserveWhitespace);
            }
            catch (XmlException ex)
            {
                throw new InvalidOperationException($"暂存文件解析失败：{group.Key}", ex);
            }

            if (document.Root?.Name != "LanguageData")
            {
                throw new InvalidOperationException($"暂存根元素不是 LanguageData：{group.Key}");
            }

            foreach (var file in group)
            {
                var element = document.Root.Element(file.Element);
                if (element is null)
                {
                    throw new InvalidOperationException($"暂存缺少元素 {file.Element}：{group.Key}");
                }

                var loaded = element.Value.Replace("\r\n", "\n");
                if (!string.Equals(loaded, file.Text.Replace("\r\n", "\n"), StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"暂存文本与计划不一致：{group.Key} / {file.Element}");
                }
            }
        }
    }
}
