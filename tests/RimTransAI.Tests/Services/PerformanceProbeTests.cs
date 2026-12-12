using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using FluentAssertions;
using RimTransAI.Models;
using RimTransAI.Services;
using Xunit;

namespace RimTransAI.Tests.Services;

/// <summary>
/// B12 §7.2 性能探针：Core + 目标 Mod 的冷/暖两跑。默认跳过（避免日常测试变慢）；
/// 设置 RT_PERF_FIXTURES=1 启用，设置 RT_REQUIRE_FIXTURES=1 时缺语料必须失败。
/// 阈值仅作粗筛（正式验收记录需固定机器 Release 三次新进程冷跑与同进程暖跑）。
/// </summary>
public sealed class PerformanceProbeTests
{
    [Fact]
    public void CombinedProfile_ColdWarmAndCounters()
    {
        if (Environment.GetEnvironmentVariable("RT_PERF_FIXTURES") != "1")
        {
            return;
        }

        var root = FindRepositoryRoot();
        var modRoot = root is null ? null : Path.Combine(root, ".local", "check-3267464767");
        var dll = root is null ? null : Path.Combine(root, ".local", "rimworld-1.7", "Assembly-CSharp.dll");
        if (modRoot is null || !Directory.Exists(modRoot) || dll is null || !File.Exists(dll))
        {
            if (Environment.GetEnvironmentVariable("RT_REQUIRE_FIXTURES") == "1")
            {
                Assert.Fail("RT_PERF_FIXTURES=1 但缺少性能语料（.local 游戏安装 / 目标 Mod）。");
            }

            return;
        }

        var config = new AppConfig { AssemblyCSharpPath = dll };

        var clock = Stopwatch.StartNew();
        var cold = StaticScanService.TryScanModFolder(modRoot, config);
        clock.Stop();
        var coldTime = clock.Elapsed;
        cold.Result.Should().NotBeNull(cold.FailureReason);
        var coldCount = cold.Result!.Items.Count;

        clock.Restart();
        var warm = StaticScanService.TryScanModFolder(modRoot, config);
        clock.Stop();
        var warmTime = clock.Elapsed;
        warm.Result.Should().NotBeNull(warm.FailureReason);
        warm.Result!.Items.Count.Should().Be(coldCount);

        // 粗筛：冷跑不超过 10 分钟、暖跑不超过冷跑两倍加 30 秒；峰值工作集不超过 1 GB。
        coldTime.Should().BeLessThan(TimeSpan.FromMinutes(10), $"冷跑耗时 {coldTime}");
        warmTime.Should().BeLessThan(coldTime * 2 + TimeSpan.FromSeconds(30), $"暖跑 {warmTime} vs 冷跑 {coldTime}");
        Process.GetCurrentProcess().PeakWorkingSet64.Should().BeLessThan(1L * 1024 * 1024 * 1024);
    }

    private static string? FindRepositoryRoot()
    {
        var explicitRoot = Environment.GetEnvironmentVariable("RIMTRANS_REPO");
        if (!string.IsNullOrWhiteSpace(explicitRoot) &&
            File.Exists(Path.Combine(explicitRoot, "RimTransAI.sln")))
        {
            return explicitRoot;
        }

        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var current = new DirectoryInfo(start);
            while (current is not null)
            {
                if (File.Exists(Path.Combine(current.FullName, "RimTransAI.sln")))
                {
                    return current.FullName;
                }

                current = current.Parent;
            }
        }

        return null;
    }
}
