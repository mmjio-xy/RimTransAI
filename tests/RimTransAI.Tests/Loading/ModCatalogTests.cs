using RimTransAI.Loading;
using Xunit;

namespace RimTransAI.Tests.Loading;

public sealed class ModCatalogTests
{
    [Fact] public void Sort_EmptyReturnsEmpty() => Assert.Empty(new ModCatalog().Sort([]));
    [Fact] public void Sort_UsesOrdinalComparison() => Assert.Equal(new[] { "A", "a", "b" }, new ModCatalog().Sort([Mod("b"), Mod("a"), Mod("A")]).Select(x => x.PackageId));
    [Fact] public void Sort_PreservesDuplicateEntries() => Assert.Equal(2, new ModCatalog().Sort([Mod("a"), Mod("a")]).Count);
    [Fact] public void Sort_IsStableAcrossTenRuns()
    {
        var mods = new[] { Mod("z"), Mod("B"), Mod("b") };
        Assert.Single(Enumerable.Range(0, 10).Select(_ => string.Join(',', new ModCatalog().Sort(mods).Select(x => x.PackageId))).Distinct());
    }
    [Fact] public void Sort_EmptyPackageIdSortsFirst() => Assert.Equal(new[] { "", "A", "a" }, new ModCatalog().Sort([Mod("A"), Mod(""), Mod("a")]).Select(x => x.PackageId));
    [Fact] public void Sort_ThrowsOnNull() => Assert.Throws<ArgumentNullException>(() => new ModCatalog().Sort(null!));
    [Fact] public void Sort_DuplicateIdsKeepInputOrder() =>
        Assert.Equal(new[] { "first", "second" }, new ModCatalog().Sort([new ModDescriptor("dup", "first", []), new ModDescriptor("dup", "second", [])]).Select(x => x.RootPath));
    private static ModDescriptor Mod(string id) => new(id, ".", []);
}
