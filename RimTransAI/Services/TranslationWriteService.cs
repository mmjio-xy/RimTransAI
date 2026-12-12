using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Extensions.Logging;
using RimTransAI.Models;

namespace RimTransAI.Services;

/// <summary>
/// 翻译写盘编排：写前自动备份 → 原子写入 + 回读校验 → 失败整体回滚。
/// 设计目标：任何一次保存失败都不得留下半截状态；持久备份供用户随时恢复。
/// </summary>
public sealed record TranslationWriteOutcome(
    int GeneratedFiles,
    int DeletedFiles,
    int FailedFiles,
    int FailedNodes,
    IReadOnlyList<string> BackupPaths,
    bool RolledBack,
    IReadOnlyList<string> RollbackErrors,
    IReadOnlyList<string> ShadowedArchives,
    bool Aborted,
    string? AbortReason)
{
    public bool Success => !Aborted && !RolledBack && FailedFiles == 0 && FailedNodes == 0;
}

public sealed class TranslationWriteService
{
    private readonly FileGeneratorService _generator;
    private readonly BackupService _backupService;
    private readonly ConfigService _configService;
    private readonly ILogger<TranslationWriteService> _logger;

    public TranslationWriteService(
        FileGeneratorService generator,
        BackupService backupService,
        ConfigService configService,
        ILogger<TranslationWriteService>? logger = null)
    {
        _generator = generator;
        _backupService = backupService;
        _configService = configService;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<TranslationWriteService>.Instance;
    }

    /// <summary>
    /// 执行一次完整保存。任何文件级失败或回读校验失败都会回滚到写前状态。
    /// </summary>
    public TranslationWriteOutcome Save(
        string modRootPath,
        string modName,
        string? packageId,
        string targetLang,
        IReadOnlyList<TranslationItem> items)
    {
        if (items.Count == 0)
        {
            return new TranslationWriteOutcome(0, 0, 0, 0, [], false, [], [], false, null);
        }

        var effectivePackageId = string.IsNullOrWhiteSpace(packageId) ? "UnknownMod" : packageId.Trim();
        var versions = items
            .Select(item => item.Version?.Trim() ?? string.Empty)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var targetLanguageDirs = versions.ToDictionary(
            version => version,
            version => Path.Combine(VersionRoot(modRootPath, version), "Languages", targetLang),
            StringComparer.OrdinalIgnoreCase);
        var preExistingLanguageDirs = targetLanguageDirs.ToDictionary(
            pair => pair.Key,
            pair => Directory.Exists(pair.Value),
            StringComparer.OrdinalIgnoreCase);

        // 1) 写前持久备份：任何“已有语言目录”的版本必须拿到备份，否则中止（不写）。
        IReadOnlyList<string> backupPaths = [];
        var autoBackupEnabled = _configService.CurrentConfig.EnableAutoBackup;
        if (autoBackupEnabled)
        {
            try
            {
                backupPaths = _backupService.BackupTranslationFolders(
                    modRootPath, modName, effectivePackageId, versions, targetLang);
            }
            catch (Exception ex)
            {
                var reason = "自动备份创建失败，已中止写入：" + ex.Message;
                _logger.LogUserError(ex, "{Reason}", reason);
                return new TranslationWriteOutcome(0, 0, 0, 0, [], false, [], [], true, reason);
            }

            var missingBackups = versions
                .Where(version => preExistingLanguageDirs[version])
                .Where(version => !HasBackupForVersion(backupPaths, effectivePackageId, version))
                .ToArray();
            if (missingBackups.Length > 0)
            {
                var reason = "自动备份未成功创建，已中止写入：版本 " + string.Join("、", missingBackups);
                _logger.LogUserError(null, "{Reason}", reason);
                return new TranslationWriteOutcome(0, 0, 0, 0, backupPaths, false, [], [], true, reason);
            }
        }
        else
        {
            _logger.LogUserWarning("自动备份未启用，本次仅使用临时快照回滚；建议开启自动备份。");
        }

        // 2) 目标文件快照（含将被删除的旧文件），用于确定性回滚。
        var targets = items
            .Select(item => FileGeneratorService.DetermineOutputPath(
                modRootPath, item.FilePath, item.DefType, item.Version, targetLang))
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        string rollbackRoot;
        try
        {
            rollbackRoot = Path.Combine(_backupService.GetBackupDirectory(), "_rollback_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(rollbackRoot);
        }
        catch (Exception ex)
        {
            var reason = "回滚快照目录创建失败，已中止写入：" + ex.Message;
            _logger.LogUserError(ex, "{Reason}", reason);
            return new TranslationWriteOutcome(0, 0, 0, 0, backupPaths, false, [], [], true, reason);
        }

        var snapshots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var target in targets)
            {
                if (!File.Exists(target))
                {
                    continue;
                }

                var snapshot = Path.Combine(rollbackRoot, snapshots.Count.ToString("D5") + ".bak");
                File.Copy(target, snapshot, overwrite: true);
                snapshots[target] = snapshot;
            }

            // 3) 写盘 + 回读校验。
            var result = _generator.GenerateFilesDetailed(modRootPath, targetLang, items);
            var failed = result.FailedFileCount > 0 || result.FailedNodeCount > 0;

            if (failed)
            {
                var rollbackErrors = Rollback(snapshots, targets, versions, preExistingLanguageDirs, targetLanguageDirs);
                _logger.LogUserError(
                    null,
                    "保存失败，已回滚到写入前状态：失败文件 {FailedFileCount} 个、失败节点 {FailedNodeCount} 个",
                    result.FailedFileCount,
                    result.FailedNodeCount);
                return new TranslationWriteOutcome(
                    result.SuccessfulFileCount,
                    result.DeletedFileCount,
                    result.FailedFileCount,
                    result.FailedNodeCount,
                    backupPaths,
                    true,
                    rollbackErrors,
                    result.ShadowedArchives,
                    false,
                    null);
            }

            return new TranslationWriteOutcome(
                result.SuccessfulFileCount,
                result.DeletedFileCount,
                result.FailedFileCount,
                result.FailedNodeCount,
                backupPaths,
                false,
                [],
                result.ShadowedArchives,
                false,
                null);
        }
        finally
        {
            TryDeleteDirectory(rollbackRoot);
        }
    }

    private List<string> Rollback(
        IReadOnlyDictionary<string, string> snapshots,
        IReadOnlyList<string> targets,
        IReadOnlyList<string> versions,
        IReadOnlyDictionary<string, bool> preExistingLanguageDirs,
        IReadOnlyDictionary<string, string> targetLanguageDirs)
    {
        var errors = new List<string>();

        foreach (var (target, snapshot) in snapshots)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(snapshot, target, overwrite: true);
            }
            catch (Exception ex)
            {
                errors.Add($"{target}: {ex.Message}");
                _logger.LogError(ex, "回滚文件失败 TargetPath={TargetPath}", target);
            }
        }

        foreach (var target in targets.Where(target => !snapshots.ContainsKey(target)))
        {
            try
            {
                if (File.Exists(target))
                {
                    File.Delete(target);
                }
            }
            catch (Exception ex)
            {
                errors.Add($"{target}: {ex.Message}");
                _logger.LogError(ex, "回滚删除新文件失败 TargetPath={TargetPath}", target);
            }
        }

        foreach (var version in versions)
        {
            if (preExistingLanguageDirs[version])
            {
                continue;
            }

            try
            {
                var languageDir = targetLanguageDirs[version];
                if (Directory.Exists(languageDir))
                {
                    Directory.Delete(languageDir, recursive: true);
                }
            }
            catch (Exception ex)
            {
                errors.Add($"{version}: {ex.Message}");
                _logger.LogError(ex, "回滚清理新建语言目录失败 Version={Version}", version);
            }
        }

        return errors;
    }

    private static bool HasBackupForVersion(
        IReadOnlyList<string> backupPaths,
        string packageId,
        string version)
    {
        var prefix = packageId.Replace('.', '_') + "_" + (string.IsNullOrEmpty(version) ? "Root" : version) + "_";
        return backupPaths.Any(path =>
            Path.GetFileName(path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    private static string VersionRoot(string modRootPath, string version) =>
        string.IsNullOrEmpty(version) ? modRootPath : Path.Combine(modRootPath, version);

    private static void TryDeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch
        {
            // 清理失败不影响结果；临时目录会被系统回收。
        }
    }
}
