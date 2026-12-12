using RimTransAI.Loading;
using Xunit;

namespace RimTransAI.Tests.Loading;

public sealed class ConflictTrackerTests
{
    private static TranslationCandidate C(string key, string text, string mod = "m") => new(key, text, "Thing", new SourceLocation(mod, "Defs/a.xml"), []);
    [Fact] public void Merge_EmptyInputHasNoItemsOrConflicts() { var x = new ConflictTracker().Merge([]); Assert.Empty(x.Items); Assert.Empty(x.Conflicts); }
    [Fact] public void Merge_UniqueKeysAreAllWinners() { var x = new ConflictTracker().Merge([C("Thing.label", "a"), C("Other.label", "b")]); Assert.Equal(2, x.Items.Count); }
    [Fact] public void Merge_SameDefPathKeepsFirstAndMarksEveryLoser()
    {
        var x = new ConflictTracker().Merge([C("Thing.label", "first"), C("Thing.label", "second", "n"), C("Thing.label", "third", "o")]);
        Assert.Equal("first", Assert.Single(x.Items).Text); Assert.Equal(2, x.Conflicts.Count);
        Assert.All(x.Conflicts, c => Assert.Contains(c.Loser.Marks, m => m.Kind == OverReportKind.ConflictLoser));
    }
    [Fact] public void Merge_EqualTextFromDifferentModsStillReportsConflict() => Assert.Single(new ConflictTracker().Merge([C("Thing.label", "same"), C("Thing.label", "same", "other")]).Conflicts);
}
