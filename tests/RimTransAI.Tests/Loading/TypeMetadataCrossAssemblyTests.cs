using Mono.Cecil;
using RimTransAI.Loading;
using Xunit;

namespace RimTransAI.Tests.Loading;

/// <summary>
/// 元数据提供器必须能解析“Mod 程序集类型继承自另一程序集基类”的跨程序集引用。
/// 用 Cecil 现场生成两个小程序集来复现：MetaA.Base 被 MetaB.Child 继承。
/// </summary>
public sealed class TypeMetadataCrossAssemblyTests
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "rtai-meta-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void FromAssemblyPaths_ResolvesCrossAssemblyBaseTypeAndInheritedFields()
    {
        Directory.CreateDirectory(_root);
        var basePath = Path.Combine(_root, "MetaA.dll");
        var childPath = Path.Combine(_root, "MetaB.dll");

        WriteAssembly(basePath, "MetaA", module =>
        {
            var baseType = new TypeDefinition(
                "MetaA", "Base",
                TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.BeforeFieldInit,
                module.TypeSystem.Object);
            baseType.Fields.Add(new FieldDefinition(
                "sharedLabel", FieldAttributes.Public, module.TypeSystem.String));
            module.Types.Add(baseType);
        });

        WriteAssembly(childPath, "MetaB", module =>
        {
            var scope = new AssemblyNameReference("MetaA", new Version(1, 0));
            module.AssemblyReferences.Add(scope);
            var baseReference = new TypeReference("MetaA", "Base", module, scope);
            var child = new TypeDefinition(
                "MetaB", "Child",
                TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.BeforeFieldInit,
                baseReference);
            child.Fields.Add(new FieldDefinition(
                "label", FieldAttributes.Public, module.TypeSystem.String));
            module.Types.Add(child);
        });

        using var provider = CecilTypeMetadataProvider.FromAssemblyPaths([basePath, childPath]);

        var byFullName = provider.Find("MetaB.Child");
        Assert.NotNull(byFullName);
        Assert.Contains(byFullName!.Fields, f => f.Name == "label");
        Assert.Contains(byFullName.Fields, f => f.Name == "sharedLabel");

        var byShortName = provider.Find("Child");
        Assert.NotNull(byShortName);
        Assert.Contains(byShortName!.Fields, f => f.Name == "sharedLabel");
    }

    [Fact]
    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private static void WriteAssembly(string path, string assemblyName, Action<ModuleDefinition> build)
    {
        var assembly = AssemblyDefinition.CreateAssembly(
            new AssemblyNameDefinition(assemblyName, new Version(1, 0)),
            assemblyName,
            ModuleKind.Dll);
        build(assembly.MainModule);
        assembly.Write(path);
        assembly.Dispose();
    }
}
