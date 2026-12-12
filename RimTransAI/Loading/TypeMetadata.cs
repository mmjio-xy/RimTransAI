using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;

namespace RimTransAI.Loading;

/// <summary>游戏 C# 字段的种类（对应 §5.2 文本取值与 §8.2 路径解析的字段模型）。</summary>
public enum FieldKind
{
    Other,
    String,
    StringCollection,
    CustomType,
    CustomTypeCollection,
}

/// <summary>单个 C# 字段的元数据：名称、类型、翻译相关 Attribute（Cecil 静态读取，不执行游戏）。</summary>
public sealed class TypeFieldMetadata
{
    public string Name { get; init; } = "";
    public string FieldTypeName { get; init; } = "";
    public FieldKind Kind { get; init; }
    /// <summary>集合元素类型（CustomTypeCollection 时用于递归）。</summary>
    public string? ElementTypeName { get; init; }
    public bool IsDefReference { get; init; }
    public bool NoTranslate { get; init; }
    public bool Unsaved { get; init; }
    public bool MayTranslate { get; init; }
    public bool MustTranslate { get; init; }
    public bool MustTranslateSlateRef { get; init; }
    public bool TranslationCanChangeCount { get; init; }
    /// <summary>是否有 [TranslationHandle]；Priority 默认 0，数值越大越优先（源码取值见 TranslationHandleUtility）。</summary>
    public bool HasTranslationHandle { get; init; }
    public int TranslationHandlePriority { get; init; }
    public IReadOnlyList<string> LoadAliases { get; init; } = Array.Empty<string>();

    /// <summary>
    /// [Unsaved] 的句柄字段是运行期拷贝（如 untranslatedLabel 由 PostLoad 从 label 复制）；
    /// 静态 XML 里取去掉 "untranslated" 前缀后的同名字段。
    /// </summary>
    public string? StaticSourceName =>
        Unsaved && Name.StartsWith("untranslated", StringComparison.Ordinal) && Name.Length > "untranslated".Length
            ? char.ToLowerInvariant(Name["untranslated".Length]) + Name[("untranslated".Length + 1)..]
            : null;
}

/// <summary>字段名 → 元数据的解析（含 LoadAlias 与大小写不敏感）。</summary>
public sealed class TypeMetadata
{
    private readonly Dictionary<string, TypeFieldMetadata> byName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TypeFieldMetadata> byAlias = new(StringComparer.OrdinalIgnoreCase);

    public TypeMetadata(string fullName, bool isDefReference, IEnumerable<TypeFieldMetadata> fields)
    {
        FullName = fullName;
        IsDefReference = isDefReference;
        Fields = fields.ToArray();
        foreach (var field in Fields)
        {
            byName.TryAdd(field.Name, field);
            foreach (var alias in field.LoadAliases) byAlias.TryAdd(alias, field);
        }
    }

    public string FullName { get; }
    public string ShortName => FullName[(FullName.LastIndexOf('.') + 1)..];
    public bool IsDefReference { get; }
    public IReadOnlyList<TypeFieldMetadata> Fields { get; }

    public TypeFieldMetadata? FindField(string name) =>
        byName.TryGetValue(name, out var field) ? field : byAlias.TryGetValue(name, out field) ? field : null;
}

public interface ITypeMetadataProvider
{
    TypeMetadata? Find(string typeName);
}

/// <summary>
/// 用 Cecil 读取游戏的托管程序集（Assembly-CSharp.dll 等），构建 §8.2 所需字段模型。
/// 不执行游戏代码、不依赖 Unity；找不到类型/字段时返回 null，由调用方回退。
/// </summary>
public sealed class CecilTypeMetadataProvider : ITypeMetadataProvider, IDisposable
{
    private const string MayTranslate = "Verse.MayTranslateAttribute";
    private const string MustTranslate = "Verse.MustTranslateAttribute";
    private const string MustTranslateSlateRef = "Verse.MustTranslate_SlateRefAttribute";
    private const string NoTranslate = "Verse.NoTranslateAttribute";
    private const string Unsaved = "Verse.UnsavedAttribute";
    private const string TranslationCanChangeCount = "Verse.TranslationCanChangeCountAttribute";
    private const string TranslationHandle = "Verse.TranslationHandleAttribute";
    private const string LoadAlias = "Verse.LoadAliasAttribute";
    private const string DefTypeName = "Verse.Def";

    private readonly List<AssemblyDefinition> assemblies = new();
    private readonly Dictionary<string, TypeDefinition> typeDefinitions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TypeMetadata?> cache = new(StringComparer.Ordinal);

    private CecilTypeMetadataProvider(IEnumerable<AssemblyDefinition> loaded)
    {
        foreach (var assembly in loaded)
        {
            assemblies.Add(assembly);
            foreach (var type in assembly.MainModule.Types) Index(type);
        }
    }

    public static CecilTypeMetadataProvider FromAssemblyPaths(IEnumerable<string> assemblyPaths)
    {
        var loaded = assemblyPaths
            .Where(File.Exists)
            .Select(path => AssemblyDefinition.ReadAssembly(path))
            .ToArray();
        if (loaded.Length == 0) throw new ArgumentException("未找到可读取的程序集", nameof(assemblyPaths));
        return new CecilTypeMetadataProvider(loaded);
    }

    public static CecilTypeMetadataProvider FromAssemblyPath(string assemblyPath) => FromAssemblyPaths([assemblyPath]);

    public TypeMetadata? Find(string typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName)) return null;
        var full = ResolveFullName(typeName);
        if (cache.TryGetValue(full, out var cached)) return cached;
        var result = Build(full);
        cache[full] = result;
        return result;
    }

    public void Dispose()
    {
        foreach (var assembly in assemblies) assembly.Dispose();
    }

    private void Index(TypeDefinition type)
    {
        typeDefinitions.TryAdd(type.FullName, type);
        if (type.HasNestedTypes)
        {
            foreach (var nested in type.NestedTypes) Index(nested);
        }
    }

    private string ResolveFullName(string typeName)
    {
        if (typeDefinitions.ContainsKey(typeName)) return typeName;
        foreach (var pair in typeDefinitions)
        {
            var shortName = pair.Key[(pair.Key.LastIndexOf('.') + 1)..];
            if (string.Equals(shortName, typeName, StringComparison.Ordinal)) return pair.Key;
        }
        return typeName;
    }

    private TypeMetadata? Build(string fullName)
    {
        if (!typeDefinitions.TryGetValue(fullName, out var type)) return null;
        var fields = new List<TypeFieldMetadata>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var current = type; current != null; current = Resolve(current.BaseType))
        {
            foreach (var field in current.Fields)
            {
                if (field.IsStatic || !seen.Add(field.Name)) continue;
                fields.Add(ToField(field));
            }
        }
        return new TypeMetadata(fullName, IsDefSubclass(type), fields);
    }

    private TypeFieldMetadata ToField(FieldDefinition field)
    {
        var (kind, elementTypeName) = Classify(field.FieldType, out var isDefReference);
        return new TypeFieldMetadata
        {
            Name = field.Name,
            FieldTypeName = field.FieldType.FullName,
            Kind = kind,
            ElementTypeName = elementTypeName,
            IsDefReference = isDefReference,
            NoTranslate = HasAttribute(field, NoTranslate),
            Unsaved = HasAttribute(field, Unsaved),
            MayTranslate = HasAttribute(field, MayTranslate),
            MustTranslate = HasAttribute(field, MustTranslate),
            MustTranslateSlateRef = HasAttribute(field, MustTranslateSlateRef),
            TranslationCanChangeCount = HasAttribute(field, TranslationCanChangeCount),
            HasTranslationHandle = field.CustomAttributes.Any(a => a.AttributeType.FullName == TranslationHandle),
            TranslationHandlePriority = ReadHandlePriority(field),
            LoadAliases = ReadAliases(field),
        };
    }

    private (FieldKind Kind, string? ElementTypeName) Classify(TypeReference fieldType, out bool isDefReference)
    {
        isDefReference = false;
        if (fieldType.FullName == "System.String") return (FieldKind.String, null);
        // SlateRef<T> 是值类型包装：内部字段 slateRef 带 [MustTranslate_SlateRef]，官方 walker 会递归其 fields。
        if (fieldType is GenericInstanceType slateRefType && slateRefType.ElementType.FullName.Contains("SlateRef`1", StringComparison.Ordinal))
        {
            return (FieldKind.CustomType, slateRefType.ElementType.FullName);
        }
        if (fieldType is GenericInstanceType generic && generic.GenericArguments.Count == 1)
        {
            var element = generic.GenericArguments[0];
            if (element.FullName == "System.String") return (FieldKind.StringCollection, null);
            var resolved = Resolve(element);
            if (resolved != null && IsCustomClass(resolved))
            {
                if (IsDefSubclass(resolved))
                {
                    isDefReference = true;
                    return (FieldKind.Other, null);
                }
                return (FieldKind.CustomTypeCollection, resolved.FullName);
            }
            return (FieldKind.Other, null);
        }
        var type = Resolve(fieldType);
        if (type != null && IsCustomClass(type))
        {
            if (IsDefSubclass(type))
            {
                isDefReference = true;
                return (FieldKind.Other, null);
            }
            return (FieldKind.CustomType, type.FullName);
        }
        return (FieldKind.Other, null);
    }

    private static bool IsCustomClass(TypeDefinition type) =>
        type.IsClass && !type.IsEnum && !type.IsValueType &&
        !type.FullName.StartsWith("System.", StringComparison.Ordinal) &&
        !type.FullName.StartsWith("UnityEngine.", StringComparison.Ordinal);

    private bool IsDefSubclass(TypeDefinition type)
    {
        var current = type.BaseType;
        while (current != null)
        {
            if (current.FullName == DefTypeName) return true;
            current = Resolve(current)?.BaseType;
        }
        return false;
    }

    private TypeDefinition? Resolve(TypeReference reference)
    {
        // 跨程序集引用（例如 Mod DLL 的类型继承自 Assembly-CSharp 的 Verse.Def/自定义基类）：
        // Cecil 的 reference.Resolve() 依赖磁盘解析器，未注册解析器时会抛 AssemblyResolutionException，
        // 导致 Mod 自定义 Def 类型无法解析字段。这里优先使用已索引的类型字典。
        if (typeDefinitions.TryGetValue(reference.FullName, out var known)) return known;
        try
        {
            var resolved = reference.Resolve();
            if (resolved is null) return null;
            if (typeDefinitions.TryGetValue(resolved.FullName, out var loaded)) return loaded;
            return assemblies.Contains(resolved.Module.Assembly) ? resolved : null;
        }
        catch (AssemblyResolutionException)
        {
            return null;
        }
    }

    private static bool HasAttribute(FieldDefinition field, string fullName) =>
        field.CustomAttributes.Any(a => a.AttributeType.FullName == fullName);

    private static int ReadHandlePriority(FieldDefinition field)
    {
        var attribute = field.CustomAttributes.FirstOrDefault(a => a.AttributeType.FullName == TranslationHandle);
        if (attribute is null) return 0;
        var argument = attribute.Properties.FirstOrDefault(p => p.Name == "Priority").Argument;
        return argument.Value is int value ? value : 0;
    }

    private static IReadOnlyList<string> ReadAliases(FieldDefinition field) =>
        field.CustomAttributes
            .Where(a => a.AttributeType.FullName == LoadAlias && a.ConstructorArguments.Count == 1)
            .Select(a => a.ConstructorArguments[0].Value as string)
            .Where(alias => !string.IsNullOrWhiteSpace(alias))
            .Select(alias => alias!)
            .ToArray();
}
