using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using RimTransAI.Models;
using RimTransAI.ViewModels;
using Xunit;

namespace RimTransAI.Tests.ViewModels;

/// <summary>
/// 翻译工具窗口的端到端逻辑：清理计划生成 → 二次确认 → 写入；依赖 `.local` 中的真实 1.7 游戏数据。
/// </summary>
public class TranslationToolsViewModelTests
{
    private static string RepoRoot =>
        Environment.GetEnvironmentVariable("RIMTRANS_REPO") ?? FindRepoRoot();

    private static string? FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "RimTransAI.sln")))
                return directory.FullName;
            directory = directory.Parent;
        }

        return null;
    }

    private static AppConfig? CreateConfig()
    {
        var root = RepoRoot;
        if (string.IsNullOrEmpty(root))
            return null;

        var assemblyPath = Path.Combine(
            root, ".local", "rimworld-1.7", "Assembly-CSharp.dll");
        if (!File.Exists(assemblyPath))
            return null;

        return new AppConfig { AssemblyCSharpPath = assemblyPath };
    }

    [Fact]
    public async Task PlanDefInjected_GeneratesFiles_FromRealGameData()
    {
        var config = CreateConfig();
        if (config is null)
            return; // 本机缺少 .local 真实数据时跳过（与 AcceptanceTests 一致）。

        var vm = new TranslationToolsViewModel(config, () => []);
        await vm.PlanDefInjectedCommand.ExecuteAsync(null);

        Assert.True(vm.HasPlan, vm.Status);
        Assert.NotEmpty(vm.PlanFiles);
        Assert.Contains(vm.PlanFiles, file => file.RelativePath.StartsWith("DefInjected/", StringComparison.Ordinal));
        Assert.Contains("DefInjected", vm.PlanSummary);
    }

    [Fact]
    public async Task ConfirmApply_WritesFiles_AfterExplicitConfirmation()
    {
        var config = CreateConfig();
        if (config is null)
            return;

        var vm = new TranslationToolsViewModel(config, () => []);
        await vm.PlanDefInjectedCommand.ExecuteAsync(null);
        if (!vm.HasPlan)
            return;

        var targetRoot = Path.Combine(
            RepoRoot!, ".local", "tmp", "cleanup-tool-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(targetRoot);
        try
        {
            vm.TargetLanguagePath = targetRoot;

            // 未确认前不写盘
            vm.RequestApplyCommand.Execute(null);
            Assert.True(vm.WaitingForApplyConfirm);
            Assert.Empty(Directory.EnumerateFileSystemEntries(targetRoot));

            await vm.ConfirmApplyCommand.ExecuteAsync(null);

            Assert.False(vm.WaitingForApplyConfirm);
            Assert.Contains("已写入", vm.Status);
            Assert.NotEmpty(Directory.EnumerateFiles(targetRoot, "*.xml", SearchOption.AllDirectories));
        }
        finally
        {
            if (Directory.Exists(targetRoot))
                Directory.Delete(targetRoot, recursive: true);
        }
    }
}
