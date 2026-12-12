using System;
using System.Collections.Generic;
using System.IO;

namespace RimTransAI.Services;

/// <summary>隔离生成/另存的发布器（B11 §6.2）：只允许“全新目录、同卷、无覆盖”的发布。</summary>
public sealed class OutputPublisher
{
    /// <summary>暂存目录名前缀：只回收本工具创建的暂存目录。</summary>
    public const string StagePrefix = ".rimtrans-stage-";

    /// <summary>生成同卷暂存目录（目的父目录下，确保重命名同卷）。</summary>
    public static string CreateStage(string destination)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        var destinationFull = Path.GetFullPath(destination);
        var parent = Path.GetDirectoryName(destinationFull);
        if (string.IsNullOrEmpty(parent))
        {
            throw new InvalidOperationException("目的目录缺少父目录。");
        }

        if (!Directory.Exists(parent))
        {
            Directory.CreateDirectory(parent);
        }

        var stage = Path.Combine(parent, StagePrefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        return stage;
    }

    /// <summary>校验发布目的：必须不存在，且与暂存目录同卷。</summary>
    public static void ValidateDestination(string stage, string destination)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stage);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        var destinationFull = Path.GetFullPath(destination);
        var stageFull = Path.GetFullPath(stage);
        if (Directory.Exists(destinationFull) || File.Exists(destinationFull))
        {
            throw new IOException($"目的已存在，拒绝覆盖：{destinationFull}");
        }

        var destinationRoot = Path.GetPathRoot(destinationFull) ?? string.Empty;
        var stageRoot = Path.GetPathRoot(stageFull) ?? string.Empty;
        if (!string.Equals(destinationRoot, stageRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException($"暂存目录与目的不在同一卷：{stageRoot} / {destinationRoot}");
        }

        var stageParent = Path.GetDirectoryName(stageFull);
        if (stageParent is not null &&
            !string.Equals(Path.GetDirectoryName(destinationFull), stageParent, StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException("暂存目录必须与目的目录同级（同父目录）。");
        }
    }

    /// <summary>同卷无覆盖重命名发布；失败不留下半套结果。</summary>
    public static void PublishNew(string stage, string destination)
    {
        ValidateDestination(stage, destination);
        var destinationFull = Path.GetFullPath(destination);
        try
        {
            // Directory.Move 在目的存在时抛异常（无覆盖语义），跨卷会抛 IOException。
            Directory.Move(Path.GetFullPath(stage), destinationFull);
        }
        catch (IOException ex)
        {
            TryCleanupStage(stage);
            throw new IOException($"发布失败（未覆盖目的，已回收暂存）：{destinationFull}", ex);
        }
    }

    /// <summary>仅回收本工具创建的暂存目录；调用方不得回收未知内容。</summary>
    public static bool TryCleanupStage(string stage)
    {
        if (string.IsNullOrWhiteSpace(stage))
        {
            return false;
        }

        var stageFull = Path.GetFullPath(stage);
        var name = Path.GetFileName(stageFull);
        if (!name.StartsWith(StagePrefix, StringComparison.Ordinal) || !Directory.Exists(stageFull))
        {
            return false;
        }

        try
        {
            Directory.Delete(stageFull, recursive: true);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>校验相对路径（拒绝盘符、绝对路径、..、保留名、尾点空格与重复分隔符）。</summary>
    public static bool TryValidateRelative(string root, string relative, out string reason)
    {
        reason = string.Empty;
        if (string.IsNullOrWhiteSpace(relative))
        {
            reason = "相对路径为空";
            return false;
        }

        if (Path.IsPathRooted(relative) || relative.Contains(':') || relative.StartsWith("\\\\", StringComparison.Ordinal))
        {
            reason = $"相对路径不允许盘符/绝对路径：{relative}";
            return false;
        }

        var normalized = relative.Replace('\\', '/');
        var segments = normalized.Split('/');
        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment == "." || segment == "..")
            {
                reason = $"相对路径含空段或越界段：{relative}";
                return false;
            }

            if (segment.TrimEnd(' ', '.').Length != segment.Length)
            {
                reason = $"相对路径段以空格或点结尾：{relative}";
                return false;
            }

            var stem = segment.Split('.')[0];
            if (IsReservedName(stem))
            {
                reason = $"相对路径使用保留设备名：{relative}";
                return false;
            }
        }

        var full = Path.GetFullPath(Path.Combine(root, normalized));
        var rootFull = Path.GetFullPath(root);
        var rootWithSeparator = rootFull.EndsWith(Path.DirectorySeparatorChar)
            ? rootFull
            : rootFull + Path.DirectorySeparatorChar;
        if (!full.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
        {
            reason = $"相对路径越出根目录：{relative}";
            return false;
        }

        return true;
    }

    private static bool IsReservedName(string stem) =>
        stem.ToUpperInvariant() is "CON" or "PRN" or "AUX" or "NUL" ||
        (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
         stem[3] is >= '0' and <= '9');
}
