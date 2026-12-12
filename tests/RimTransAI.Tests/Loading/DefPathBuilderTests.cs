using RimTransAI.Loading;
using Xunit;

namespace RimTransAI.Tests.Loading;

public sealed class DefPathBuilderTests
{
    private readonly DefPathBuilder _builder = new();
    [Fact] public void Build_UsesDefNameOnlyWithoutSegments() => Assert.Equal("Gun", _builder.Build("Gun", []));
    [Fact] public void Build_UsesZeroBasedListIndex() => Assert.Equal("Gun.rulesStrings.0", _builder.Build("Gun", ["rulesStrings", "0"]));
    [Fact] public void Build_HandleTakesPrecedenceOverIndex() => Assert.Equal("Gun.comps.Core", _builder.Build("Gun", ["comps", "0"], "comps.Core"));
    [Fact] public void TKey_ReturnsCanonicalShortProjection() => Assert.Equal("Gun.label", _builder.TKey("ThingDef", "Gun", ["label"]));
    [Fact] public void Build_RejectsBlankDefName() => Assert.Throws<ArgumentException>(() => _builder.Build(" ", []));
}
