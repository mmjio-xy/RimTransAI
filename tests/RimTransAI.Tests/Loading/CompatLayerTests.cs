using RimTransAI.Loading;
using Xunit;

namespace RimTransAI.Tests.Loading;

public sealed class CompatLayerTests
{
    private readonly CompatLayer _compat = new();
    [Fact] public void Resolve_MapsExactLegacyKey() => Assert.Equal("Thing.label", _compat.Resolve("old.key", [new("old.key", "Thing.label", "Thing.short")]));
    [Fact] public void Resolve_UnknownLegacyKeyReturnsNull() => Assert.Null(_compat.Resolve("missing", [new("old", "new", null)]));
    [Fact] public void Resolve_DoesNotNormalizeCase() => Assert.Null(_compat.Resolve("OLD", [new("old", "new", null)]));
    [Fact] public void MapLegacyKeys_SortsDeterministically() => Assert.Equal(new[] { "a", "z" }, _compat.MapLegacyKeys([new("z", "2", null), new("a", "1", null)]).Select(x => x.LegacyKey));
    [Fact] public void MapLegacyKeys_PreservesDuplicateLegacyKeysForConflictReview() => Assert.Equal(2, _compat.MapLegacyKeys([new("a", "1", null), new("a", "2", null)]).Count);
}
