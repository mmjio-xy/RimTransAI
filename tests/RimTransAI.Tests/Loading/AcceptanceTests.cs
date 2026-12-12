using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RimTransAI.Loading;
using RimTransAI.Services;
using Xunit;

namespace RimTransAI.Tests.Loading;

/// <summary>
/// 流水线文档 §15 验收门禁：以官方 1.7 中文语言包（.local 内，不入库）为金标准，
/// 验证静态载入引擎的键空间覆盖率与代表键/句柄路径。语料缺失时跳过，保证干净
/// 克隆也能跑完整测试。
/// </summary>
public sealed class AcceptanceTests
{
    private const double MinimumCoverage = 0.85;

    [Fact]
    public void StaticLoader_ReproducesOfficialChineseKeySpace()
    {
        var local = LocalData.Default;
        if (local is null)
        {
            // 干净克隆没有 .local 语料（游戏安装 + 官方语言包），跳过验收；
            // 本地/CI 需检出语料后设置 RIMTRANS_REPO 或从仓库根运行。
            if (Environment.GetEnvironmentVariable("RT_REQUIRE_FIXTURES") == "1")
            {
                Assert.Fail("RT_REQUIRE_FIXTURES=1 但缺少 .local 验收语料（游戏安装 / 官方语言包）。");
            }

            return;
        }

        var options = new StaticLoadOptions(local.GameRoot, Metadata: local.Metadata);
        var result = StaticLoader.Load(options);

        // 官方语言包回归基线：1.7 中文 DefInjected 键空间（Core + 5 个 DLC 语言包合并，
        // 官方两代导出器混合格式；固定键数，变化时需人工确认版本）。
        var languages = StaticLoader.LoadLanguages(options, "ChineseSimplified");
        Assert.NotEmpty(languages.DefInjected.ByKey);
        Assert.Equal(39283, languages.DefInjected.ByKey.Count);

        // 官方两代格式归一化后比较：旧导出器的 .li/.slateRef 后缀、comps 段类名、
        // CompProperties_ 前缀等格式差异不算引擎缺口（与官方 walker 的字段路径模型一致）。
        var comparison = ScanAcceptanceService.Compare(
            languages.DefInjected.ByKey.Keys,
            result.Candidates.Select(candidate => candidate.Key));
        Assert.True(
            comparison.Coverage >= MinimumCoverage,
            $"键空间覆盖率 {comparison.Coverage:P1}（{comparison.MatchedAfterNormalization}/{comparison.LegacyCount}）低于门槛 {MinimumCoverage:P1}。");

        // §15 口径：剔除代码生成 def（程序集 IL 常量中出现、XML 不可见）后的 XML 覆盖率门禁。
        var classification = ScanAcceptanceService.ClassifyMissing(
            languages.DefInjected.ByKey.Keys,
            result.Candidates.Select(candidate => candidate.Key),
            CodeDefDiscovery.Discover(local.AssemblyPath));
        Assert.True(
            classification.XmlOnlyCoverage >= 0.90,
            $"XML 口径覆盖率 {classification.XmlOnlyCoverage:P1} 低于门槛 90%（XML 缺口 {classification.MissingXml.Count}，代码生成 def 缺口 {classification.MissingCodeDef.Count}，归一化旧键 {classification.LegacyNormalizedCount}）。");

        var candidates = result.Candidates.Select(candidate => candidate.Key).ToArray();

        // 代表键：句柄路径（HediffDef.stages 的元素句柄 + label）与 List<string> 逐元素键。
        Assert.Contains(candidates, key => key.EndsWith(".stages.anesthetic_wooziness.label", StringComparison.Ordinal));
        Assert.Contains(candidates, key => key.EndsWith(".rulesStrings.0", StringComparison.Ordinal));

        // SlateRef 深引用：QuestScriptDef 的 TKey 节点 → `TKey.slateRef`，与官方导出器一致。
        var slateSamples = candidates.Where(key => key.Contains("slateRef", StringComparison.Ordinal)).Take(3).ToArray();
        Assert.True(
            candidates.Any(key => key.EndsWith("LetterLabelQuestExpired.slateRef", StringComparison.Ordinal)),
            string.Join(" | ", slateSamples));

        // 句柄路径（§8）：列表元素在 XML 无翻译句柄时回退数字索引，有句柄时用规范化句柄。
        Assert.Contains(
            candidates,
            key => key.Contains(".parts.", StringComparison.Ordinal) && key.EndsWith(".customLabel", StringComparison.Ordinal));

        // 溯源（§10）：候选必须带提取原因与来源上下文。
        var items = StaticScanItemMapper.ToItems(result, usedFieldModel: true);
        Assert.Equal(items.Count, ScanAcceptanceService.CountTraceable(items));
    }

    /// <summary>
    /// B12 固定基线端到端：同一输入连续两次扫描的候选键序列必须完全一致（确定性），
    /// 且结果非空；缺少语料时按 RT_REQUIRE_FIXTURES 约定失败而不是静默通过。
    /// </summary>
    [Fact]
    public void Pinned9833_EndToEnd()
    {
        var local = LocalData.Default;
        if (local is null)
        {
            if (Environment.GetEnvironmentVariable("RT_REQUIRE_FIXTURES") == "1")
            {
                Assert.Fail("RT_REQUIRE_FIXTURES=1 但缺少 .local 验收语料（游戏安装 / 官方语言包）。");
            }

            return;
        }

        var options = new StaticLoadOptions(local.GameRoot, Metadata: local.Metadata);
        var first = StaticLoader.Load(options).Candidates.Select(candidate => candidate.Key).ToArray();
        var second = StaticLoader.Load(options).Candidates.Select(candidate => candidate.Key).ToArray();

        Assert.NotEmpty(first);
        Assert.Equal(first, second);
    }

    /// <summary>仓库内 .local 语料目录（游戏安装 + 官方语言包 + 反编译程序集）的定位。</summary>
    private sealed record LocalData(string GameRoot, string AssemblyPath, ITypeMetadataProvider Metadata)
    {
        public static LocalData? Default
        {
            get
            {
                var root = FindRepositoryRoot();
                if (root is null)
                    return null;
                var gameRoot = System.IO.Path.Combine(root, ".local", "rimworld-1.7");
                var dll = System.IO.Path.Combine(gameRoot, "Assembly-CSharp.dll");
                if (!Directory.Exists(gameRoot) || !File.Exists(dll))
                    return null;
                return new LocalData(gameRoot, dll, CecilTypeMetadataProvider.FromAssemblyPath(dll));
            }
        }

        private static string? FindRepositoryRoot()
        {
            // 优先显式环境变量，其次从当前目录/Bin 目录向上查找 RimTransAI.sln。
            var explicitRoot = Environment.GetEnvironmentVariable("RIMTRANS_REPO");
            if (!string.IsNullOrWhiteSpace(explicitRoot) &&
                File.Exists(System.IO.Path.Combine(explicitRoot, "RimTransAI.sln")))
                return explicitRoot;

            foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
            {
                foreach (var dir in Ancestors(start))
                {
                    if (File.Exists(System.IO.Path.Combine(dir, "RimTransAI.sln")))
                        return dir;
                }
            }

            return null;
        }

        private static IEnumerable<string> Ancestors(string start)
        {
            var current = new DirectoryInfo(start);
            while (current is not null)
            {
                yield return current.FullName;
                current = current.Parent;
            }
        }
    }
}
