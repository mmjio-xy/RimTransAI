using RimTransAI.Loading;
using Xunit;

namespace RimTransAI.Tests.Loading;

public sealed class CodeDefDiscoveryTests
{
    [Theory]
    [InlineData("Granite_Rough", true)]
    [InlineData("Demolish", true)]
    [InlineData("ThingDef", true)]
    [InlineData("", false)]
    [InlineData("has space", false)]
    [InlineData("has.dot", false)]
    [InlineData("中文名", false)]
    public void LooksLikeDefName_FollowsIdentifierShape(string value, bool expected)
        => Assert.Equal(expected, CodeDefDiscovery.LooksLikeDefName(value));

    [Fact]
    public void Discover_FindsStringLiterals_InGameAssembly_WhenAvailable()
    {
        var assembly = Path.Combine(
            RepositoryRoot(), ".local", "rimworld-1.7", "Assembly-CSharp.dll");
        if (!File.Exists(assembly)) return;

        var names = CodeDefDiscovery.Discover(assembly);

        Assert.NotEmpty(names);
        Assert.All(names, name => Assert.True(CodeDefDiscovery.LooksLikeDefName(name)));
    }

    private static string RepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "RimTransAI.sln")))
            current = current.Parent;
        return current?.FullName ?? throw new InvalidOperationException("找不到仓库根目录（RimTransAI.sln）。");
    }
}
