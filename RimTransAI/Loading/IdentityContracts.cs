using System;
using System.Collections.Generic;
using System.Linq;

namespace RimTransAI.Loading;

/// <summary>§2.2 目标身份：在有效快照内标识唯一翻译目标。</summary>
public enum TranslationChannel
{
    DefInjected,
    Keyed,
    LegacyBackstory,
    Strings,
}

/// <summary>译文值的结构类别；空串、精确 TODO 等不计入已有译文。</summary>
public enum ValueKind
{
    Scalar = 1,
    ListItem = 2,
    FullList = 4,
    SlateXml = 8,
    Placeholder = 16,
    TextLine = 32,
}

/// <summary>
/// 不可变字段路径：按段比较（Ordinal），不依赖集合引用相等。
/// 段之间用点号展示，段内部允许包含点号（如 Keyed 完整键作为单段）。
/// </summary>
public sealed class FieldPath : IEquatable<FieldPath>
{
    public static readonly FieldPath Empty = new([]);

    private readonly string[] _segments;

    public FieldPath(IEnumerable<string> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        _segments = segments.Select(segment => segment ?? string.Empty).ToArray();
    }

    public IReadOnlyList<string> Segments => _segments;

    public int Count => _segments.Length;

    public static FieldPath Parse(string dotted)
    {
        if (string.IsNullOrEmpty(dotted)) return Empty;
        return new FieldPath(dotted.Split('.'));
    }

    public static FieldPath Single(string segment) => new([segment]);

    public FieldPath Append(string segment) => new(_segments.Append(segment));

    public FieldPath Append(params string[] segments) => new(_segments.Concat(segments));

    public bool StartsWith(FieldPath prefix)
    {
        if (prefix.Count > Count) return false;
        for (var i = 0; i < prefix.Count; i++)
        {
            if (!string.Equals(_segments[i], prefix._segments[i], StringComparison.Ordinal)) return false;
        }
        return true;
    }

    public string First => Count == 0 ? string.Empty : _segments[0];

    public string Display => string.Join(".", _segments);

    public bool Equals(FieldPath? other) =>
        other is not null && _segments.AsSpan().SequenceEqual(other._segments.AsSpan());

    public override bool Equals(object? obj) => obj is FieldPath other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var segment in _segments)
        {
            hash.Add(segment, StringComparer.Ordinal);
        }
        return hash.ToHashCode();
    }

    public override string ToString() => Display;
}

/// <summary>有效快照内的唯一目标；显示键、原因、译文均不参与目标相等性。</summary>
public sealed record TargetId(
    TranslationChannel Channel,
    string? FullType,
    string? DefName,
    FieldPath CanonicalPath)
{
    public static TargetId ForDef(TranslationChannel channel, string fullType, string defName, FieldPath path) =>
        new(channel, fullType, defName, path);

    /// <summary>Keyed 使用完整键作为单段，不拆点。</summary>
    public static TargetId ForKeyed(string fullKey) =>
        new(TranslationChannel.Keyed, null, null, FieldPath.Single(fullKey));

    public bool Equals(TargetId? other) =>
        other is not null
        && Channel == other.Channel
        && string.Equals(FullType, other.FullType, StringComparison.Ordinal)
        && string.Equals(DefName, other.DefName, StringComparison.Ordinal)
        && CanonicalPath.Equals(other.CanonicalPath);

    public override int GetHashCode() =>
        HashCode.Combine(Channel, FullType, DefName, CanonicalPath);
}

/// <summary>键的多种形态：原始键、兼容键（无类型前缀）、建议键（句柄形态）、写入 XML 的键。</summary>
public sealed record KeyForms(string Raw, string? Compatible = null, string? Suggested = null, string XmlKey = "");

/// <summary>来源资源身份：包、层（1.7 / 根层）、逻辑路径、虚拟路径、归档内条目名、行号。</summary>
public sealed record AssetRef(
    string PackageId,
    string Layer,
    string LogicalPath,
    string VirtualPath,
    string? EntryName = null,
    int? Line = null);

/// <summary>输出投影身份：包、层、语言、包根相对文件。</summary>
public sealed record OutputRef(string PackageId, string Layer, string Language, string RelativeFile);

/// <summary>§2.2 翻译绑定：目标身份 + 键形态 + 来源 + 输出 + 值类别 + 快照。</summary>
public sealed record TranslationBinding(
    TargetId Target,
    KeyForms Keys,
    AssetRef Source,
    OutputRef Output,
    ValueKind Kind,
    string SnapshotId = "");

/// <summary>结构化的译文值；不允许用换行重建整表。</summary>
public sealed record TranslationValue(ValueKind Kind, string Text, IReadOnlyList<string>? Items = null)
{
    public static TranslationValue Scalar(string text) => new(ValueKind.Scalar, text);

    public static TranslationValue ListItem(string item) => new(ValueKind.ListItem, item);

    public static TranslationValue FullList(IReadOnlyList<string> items) =>
        new(ValueKind.FullList, string.Join("\n", items), items);

    public static TranslationValue SlateXml(string xml) => new(ValueKind.SlateXml, xml);

    public static TranslationValue TextLine(string line) => new(ValueKind.TextLine, line);
}
