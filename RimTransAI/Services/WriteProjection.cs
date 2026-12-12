using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml;
using RimTransAI.Loading;
using RimTransAI.Models;

namespace RimTransAI.Services;

public enum ProjectionError
{
    None = 0,
    UnknownChannel,
    UnknownType,
    InvalidXmlName,
    PathConflict,
    AmbiguousEmptyTable,
    EmptyValue,
    Unbound,
    Unsupported,
}

/// <summary>§2.2 投影结果：包根相对文件 + 写入 XML 的元素名（或错误）。</summary>
public sealed record ProjectionResult(string RelativeFile, string XmlElementName, ProjectionError Error, string? Detail = null)
{
    public bool Success => Error == ProjectionError.None;

    public static ProjectionResult Fail(ProjectionError error, string detail) => new(string.Empty, string.Empty, error, detail);
}

/// <summary>§2.2 旧项绑定结果：唯一同目标才接受；歧义或不存在一律拒绝。</summary>
public sealed record BindResult(TranslationBinding? Binding, ProjectionError Error = ProjectionError.None, string? Detail = null)
{
    public bool Success => Binding is not null && Error == ProjectionError.None;

    public static BindResult Fail(ProjectionError error, string detail) => new(null, error, detail);
}

/// <summary>有效快照接口，只回答“该 Def 是否在快照内存在”。</summary>
public interface IEffectiveSnapshot
{
    bool Contains(string defType, string defName);
}

public sealed class InMemorySnapshot : IEffectiveSnapshot
{
    private readonly HashSet<(string Type, string Name)> _defs;

    public InMemorySnapshot(IEnumerable<(string Type, string Name)> defs)
    {
        _defs = defs.Select(d => (d.Type, d.Name)).ToHashSet();
    }

    public bool Contains(string defType, string defName) =>
        !string.IsNullOrEmpty(defType) && !string.IsNullOrEmpty(defName)
        && _defs.Contains((defType, defName));
}

/// <summary>
/// §2.2 纯函数写投影：把已验证的 <see cref="TranslationBinding"/> 投影成包根相对文件与 XML 元素名。
/// 不修改任何文件、不猜测类型；无法唯一解释时返回错误（拒写率 100% 由调用方保证）。
/// </summary>
public static class WriteProjection
{
    public static ProjectionResult Project(TranslationBinding binding, TranslationValue value) =>
        Project(binding, value, binding.Output.Language);

    public static ProjectionResult Project(TranslationBinding binding, TranslationValue value, string language)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(value);
        if (string.IsNullOrWhiteSpace(language)) language = binding.Output.Language;
        if (string.IsNullOrWhiteSpace(language)) return ProjectionResult.Fail(ProjectionError.Unbound, "缺少目标语言。");

        var valueError = ValidateValue(value);
        if (valueError is not null) return valueError;

        string relativeFile;
        string element;
        switch (binding.Target.Channel)
        {
            case TranslationChannel.DefInjected:
            {
                if (string.IsNullOrWhiteSpace(binding.Target.FullType))
                    return ProjectionResult.Fail(ProjectionError.UnknownType, "DefInjected 缺少完整类型。");
                if (string.IsNullOrWhiteSpace(binding.Target.DefName))
                    return ProjectionResult.Fail(ProjectionError.Unbound, "DefInjected 缺少 defName。");
                if (binding.Target.CanonicalPath.Count == 0)
                    return ProjectionResult.Fail(ProjectionError.Unbound, "DefInjected 缺少字段路径。");
                if (!string.Equals(binding.Target.CanonicalPath.First, binding.Target.DefName, StringComparison.Ordinal))
                    return ProjectionResult.Fail(ProjectionError.PathConflict, "字段路径第一段必须等于 defName。");
                element = binding.Target.CanonicalPath.Display;
                if (!IsValidXmlName(element))
                    return ProjectionResult.Fail(ProjectionError.InvalidXmlName, $"元素名不是合法 XML 名：{element}");
                var derived = DeriveDefInjectedFile(binding, language);
                if (derived is null)
                    return ProjectionResult.Fail(ProjectionError.PathConflict, $"来源路径中找不到 Defs 目录：{binding.Source.LogicalPath}");
                relativeFile = derived;
                break;
            }
            case TranslationChannel.Keyed:
            {
                if (binding.Target.CanonicalPath.Count != 1)
                    return ProjectionResult.Fail(ProjectionError.PathConflict, "Keyed 目标必须是单个完整键段。");
                element = binding.Target.CanonicalPath.First;
                if (!IsValidXmlName(element))
                    return ProjectionResult.Fail(ProjectionError.InvalidXmlName, $"Keyed 元素名不是合法 XML 名：{element}");
                relativeFile = DeriveKeyedFile(binding, language);
                break;
            }
            case TranslationChannel.LegacyBackstory:
            {
                if (string.IsNullOrWhiteSpace(binding.Target.DefName))
                    return ProjectionResult.Fail(ProjectionError.Unbound, "旧背景缺少 identifier。");
                element = binding.Target.CanonicalPath.Display;
                if (!IsValidXmlName(element))
                    return ProjectionResult.Fail(ProjectionError.InvalidXmlName, $"元素名不是合法 XML 名：{element}");
                relativeFile = $"Languages/{language}/Backstories/Backstories.xml";
                break;
            }
            default:
                return ProjectionResult.Fail(ProjectionError.UnknownChannel, $"不支持的目标通道：{binding.Target.Channel}");
        }

        var outputError = ValidateRelativeFile(relativeFile);
        if (outputError is not null) return outputError;
        if (!string.IsNullOrWhiteSpace(binding.Output.RelativeFile)
            && !string.Equals(Normalize(binding.Output.RelativeFile), Normalize(relativeFile), StringComparison.OrdinalIgnoreCase))
        {
            return ProjectionResult.Fail(
                ProjectionError.PathConflict,
                $"给定输出 `{binding.Output.RelativeFile}` 与规则推导 `{relativeFile}` 不一致。");
        }

        return new ProjectionResult(relativeFile, element, ProjectionError.None);
    }

    /// <summary>
    /// §2.2 旧项绑定：尝试“无前缀路径”和“类型前缀路径”两种解释，只在快照中唯一命中时接受；
    /// 绝不无条件删掉首段。
    /// </summary>
    public static BindResult BindLegacy(TranslationItem item, IEffectiveSnapshot snapshot, string language = "")
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(snapshot);
        if (item.Binding is not null) return new BindResult(item.Binding);
        if (string.IsNullOrWhiteSpace(item.Key)) return BindResult.Fail(ProjectionError.Unbound, "旧项缺少键。");

        var key = item.Key.Trim();
        var kind = item.IsListReplacement ? ValueKind.FullList : ValueKind.Scalar;
        var layer = LayerOf(item.FilePath);

        if (string.Equals(item.DefType, "Keyed", StringComparison.Ordinal)
            || item.FilePath.Contains("/Keyed/", StringComparison.OrdinalIgnoreCase))
        {
            var keyedTarget = TargetId.ForKeyed(key);
            var keyedSource = new AssetRef(string.Empty, layer, item.FilePath, item.FilePath);
            return new BindResult(new TranslationBinding(
                keyedTarget,
                new KeyForms(key, key, key, key),
                keyedSource,
                new OutputRef(string.Empty, layer, language, $"Languages/{language}/Keyed/{StripKeyedPrefix(item.FilePath)}"),
                kind));
        }

        var candidates = new List<TargetId>();
        var segments = key.Split('.');
        if (segments.Length >= 3)
        {
            // 带类型前缀：<Type>.<DefName>.<字段…>；类型名不猜，交给快照验证。
            candidates.Add(TargetId.ForDef(
                TranslationChannel.DefInjected,
                segments[0],
                segments[1],
                FieldPath.Parse(string.Join(".", segments.Skip(1)))));
        }
        if (!string.IsNullOrWhiteSpace(item.DefType) && segments.Length >= 2)
        {
            // 无前缀：<DefName>.<字段…>，类型取自旧条目的 DefType 线索。
            candidates.Add(TargetId.ForDef(
                TranslationChannel.DefInjected,
                item.DefType,
                segments[0],
                FieldPath.Parse(key)));
        }

        var matched = candidates
            .Where(target => snapshot.Contains(target.FullType!, target.DefName!))
            .Distinct()
            .ToList();
        if (matched.Count == 0)
            return BindResult.Fail(ProjectionError.Unbound, $"旧键 `{key}` 在快照中没有任何唯一解释。");
        if (matched.Count > 1)
            return BindResult.Fail(ProjectionError.PathConflict, $"旧键 `{key}` 在快照中命中多个目标，拒绝猜测。");

        var target = matched[0];
        var binding = new TranslationBinding(
            target,
            new KeyForms(key, target.CanonicalPath.Display, target.CanonicalPath.Display, target.CanonicalPath.Display),
            new AssetRef(string.Empty, layer, item.FilePath, item.FilePath),
            new OutputRef(string.Empty, layer, language, string.Empty),
            kind);
        return new BindResult(binding);
    }

    private static ProjectionResult? ValidateValue(TranslationValue value) => value.Kind switch
    {
        ValueKind.FullList when value.Items is null || value.Items.Count == 0 =>
            ProjectionResult.Fail(ProjectionError.AmbiguousEmptyTable, "整表为空，无法区分“空表”与“无译文”，拒绝写回。"),
        ValueKind.FullList when value.Items.Any(item => item is null) =>
            ProjectionResult.Fail(ProjectionError.EmptyValue, "整表包含空元素引用。"),
        ValueKind.Scalar or ValueKind.ListItem or ValueKind.TextLine when string.IsNullOrEmpty(value.Text) =>
            ProjectionResult.Fail(ProjectionError.EmptyValue, "译文为空串，不能当作“无译文”写回。"),
        _ => null,
    };

    private static string? DeriveDefInjectedFile(TranslationBinding binding, string language)
    {
        var parts = Normalize(binding.Source.LogicalPath).Split('/', StringSplitOptions.RemoveEmptyEntries);
        var defs = Array.FindIndex(parts, part => string.Equals(part, "Defs", StringComparison.OrdinalIgnoreCase));
        if (defs < 0) return null;
        var head = parts.Take(defs).ToList();
        var tail = parts.Skip(defs + 1).ToArray();
        if (tail.Length == 0) return null;
        head.Add("Languages");
        head.Add(language);
        head.Add("DefInjected");
        head.Add(binding.Target.FullType!);
        head.AddRange(tail);
        return string.Join("/", head);
    }

    private static string DeriveKeyedFile(TranslationBinding binding, string language)
    {
        var parts = Normalize(binding.Source.LogicalPath).Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        var languages = parts.FindIndex(part => string.Equals(part, "Languages", StringComparison.OrdinalIgnoreCase));
        if (languages >= 0 && languages + 1 < parts.Count)
        {
            parts[languages + 1] = language;
            return string.Join("/", parts);
        }

        var keyed = parts.FindIndex(part => string.Equals(part, "Keyed", StringComparison.OrdinalIgnoreCase));
        var tail = keyed >= 0 ? parts.Skip(keyed + 1).ToArray() : parts.ToArray();
        return string.Join("/", new[] { "Languages", language, "Keyed" }.Concat(tail));
    }

    private static string StripKeyedPrefix(string relativePath)
    {
        var normalized = Normalize(relativePath);
        var keyed = normalized.IndexOf("/Keyed/", StringComparison.OrdinalIgnoreCase);
        if (keyed >= 0) return normalized[(keyed + "/Keyed/".Length)..];
        if (normalized.StartsWith("Keyed/", StringComparison.OrdinalIgnoreCase))
            return normalized["Keyed/".Length..];
        return normalized;
    }

    public static string LayerOf(string relativePath)
    {
        var first = Normalize(relativePath).Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return first is not null && System.Text.RegularExpressions.Regex.IsMatch(first, @"^\d+\.\d+")
            ? first
            : string.Empty;
    }

    private static ProjectionResult? ValidateRelativeFile(string relativeFile)
    {
        var normalized = Normalize(relativeFile);
        if (!normalized.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            return ProjectionResult.Fail(ProjectionError.PathConflict, $"输出文件不是 .xml：{normalized}");
        if (normalized.Split('/').Any(segment => segment is ".." or ""))
            return ProjectionResult.Fail(ProjectionError.PathConflict, $"输出路径包含非法段：{normalized}");
        return null;
    }

    private static bool IsValidXmlName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        try
        {
            XmlConvert.VerifyName(name);
            return true;
        }
        catch (XmlException)
        {
            return false;
        }
    }

    private static string Normalize(string path) => (path ?? string.Empty).Replace('\\', '/');
}
