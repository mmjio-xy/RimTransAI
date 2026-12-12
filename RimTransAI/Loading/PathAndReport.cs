using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;

namespace RimTransAI.Loading;

/// <summary>
/// §8.2：在任意 XML 文档内按 AST 路径生成 DefInjected 短路径（如 categories.0.label、stages.1.workAmount）。
/// 重复同名兄弟按出现顺序追加 0 基序号；单节点层级使用元素名。
/// </summary>
public static class AstPath
{
    public static IReadOnlyList<string> Segments(XElement root, XElement target)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(target);
        var chain = new List<XElement>();
        for (var node = target; node is not null; node = node.Parent)
        {
            chain.Add(node);
            if (node == root) break;
        }
        if (chain[^1] != root) throw new ArgumentException("target 不是 root 的后代节点", nameof(target));
        chain.Reverse();

        var segments = new List<string>(chain.Count - 1);
        for (var i = 1; i < chain.Count; i++)
        {
            var node = chain[i];
            var siblings = node.Parent!.Elements(node.Name).ToList();
            segments.Add(siblings.Count == 1
                ? node.Name.LocalName
                : $"{node.Name.LocalName}.{siblings.IndexOf(node)}");
        }
        return segments;
    }

    /// <summary>DefInjected/DefModExtension 的完整短路径：类型名.DefName.AST 路径（handle 存在时优先 handle 对象路径）。</summary>
    public static string Build(string defType, string defName, XElement root, XElement target, string? handle = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(defType);
        ArgumentException.ThrowIfNullOrWhiteSpace(defName);
        var tail = !string.IsNullOrWhiteSpace(handle) ? handle.Trim() : string.Join('.', Segments(root, target));
        return tail.Length == 0 ? $"{defType}.{defName}" : $"{defType}.{defName}.{tail}";
    }
}

public enum CoverageReason
{
    MissingKey,
    NameDrift,
    ObjectAbsent,
    Unused,
    Conditional,
    Conflict,
    UnknownKey,
    Unverified
}

public sealed record CoverageEntry(string Key, string RelativePath, CoverageReason Reason, string Detail = "");

public sealed record CoverageSummary(int Expected, int Translated, int Matched, int Missing, IReadOnlyDictionary<CoverageReason, int> Counts)
{
    public double Coverage => Expected == 0 ? 0 : Matched / (double)Expected;
}

/// <summary>§9：把翻译结果组织成加载语义诊断报告（纯文本 + Markdown，不依赖游戏运行时）。</summary>
public static class CoverageReport
{
    public static CoverageSummary Summarize(int expected, int translated, int matched, IEnumerable<CoverageEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var counts = entries.GroupBy(e => e.Reason).ToDictionary(g => g.Key, g => g.Count());
        return new CoverageSummary(expected, translated, matched, Math.Max(0, expected - matched), counts);
    }

    public static string ToMarkdown(string gameVersion, string translationName, CoverageSummary summary, IEnumerable<CoverageEntry> entries)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(translationName);
        ArgumentNullException.ThrowIfNull(summary);
        ArgumentNullException.ThrowIfNull(entries);
        var items = entries.ToArray();
        var lines = new List<string>
        {
            $"# 翻译诊断（{translationName} / {gameVersion}）",
            "",
            "## 结果摘要",
            "",
            "| 项 | 值 |",
            "|---|---|",
            $"| 扫描是否完成 | 是（纯静态，未执行游戏） |",
            $"| 预期加载文本数 | {summary.Expected} |",
            $"| 已存在翻译数 | {summary.Translated} |",
            $"| 键命中数 | {summary.Matched} |",
            $"| 覆盖率 | {summary.Coverage:P1} |",
            "",
            "## Why 区块（键为何匹配/不匹配）",
            "",
            "| 键空间 | 解释 |",
            "|---|---|",
            "| `Pkg.Keyed.Dir.Name` | 语言目录的 `Keyed/` 下直接按**路径**取键，与 DefName 无关，最容易命中。 |",
            "| `Pkg.DefInjected.Type.Def` | 先按类型目录、再按 DefName、再按 XML 节点路径分层查找，要求 AST 路径**逐段相等**；拼接字符串相等也会判为未命中。 |",
            "| `Pkg.DefInjected.Type.Def(handle)` | `li`/`slateRef` 类槽位改用 handle 对象路径（如 `stages.1`），漏 handle 是命名漂移的常见来源。 |",
            "| `Pkg.TKey.Path` | TKey 是英文短路径别名；`TKeySystem.Parse` 只处理硬编码前缀，其余原样返回。 |",
            "",
            "## 对象不存在明细",
            "",
        };
        var missing = items.Where(e => e.Reason is CoverageReason.MissingKey or CoverageReason.NameDrift or CoverageReason.ObjectAbsent).ToArray();
        lines.Add(missing.Length == 0 ? "（无）" : "| 键 | 相对路径 | 原因 | 提示 |\n|---|---|---|---|");
        lines.AddRange(missing.Take(200).Select(e => $"| `{e.Key}` | `{e.RelativePath}` | {ReasonText(e.Reason)} | {Esc(e.Detail)} |"));

        lines.AddRange(["", "## 未被使用明细", ""]);
        var unused = items.Where(e => e.Reason == CoverageReason.Unused).ToArray();
        lines.Add(unused.Length == 0 ? "（无）" : string.Join("\n", unused.Take(200).Select(e => $"- `{e.Key}`（`{e.RelativePath}`）")));

        lines.AddRange(["", "## 条件对象 / 未验证", ""]);
        var strict = items.Where(e => e.Reason is CoverageReason.Conditional or CoverageReason.UnknownKey or CoverageReason.Unverified or CoverageReason.Conflict).ToArray();
        lines.Add(strict.Length == 0 ? "（无）" : string.Join("\n", strict.Take(200).Select(e => $"- [{ReasonText(e.Reason)}] `{e.Key}`：{Esc(e.Detail)}")));

        lines.AddRange(["", "## 原因统计", ""]);
        lines.AddRange(summary.Counts.OrderBy(kv => kv.Key).Select(kv => $"- {ReasonText(kv.Key)}：{kv.Value}"));
        return string.Join("\n", lines);
    }

    private static string ReasonText(CoverageReason reason) => reason switch
    {
        CoverageReason.MissingKey => "键缺失",
        CoverageReason.NameDrift => "名称漂移",
        CoverageReason.ObjectAbsent => "对象不存在",
        CoverageReason.Unused => "翻译未被使用",
        CoverageReason.Conditional => "条件对象",
        CoverageReason.Conflict => "同键冲突",
        CoverageReason.UnknownKey => "未知键空间",
        _ => "无法静态验证"
    };

    private static string Esc(string text) => text.Replace("|", "\\|").Replace("\n", " ");
}
