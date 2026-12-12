using RimTransAI.Loading;
using Xunit;

namespace RimTransAI.Tests.Loading;

public sealed class FolderPlannerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

    [Fact]
    public void Plan_IncludesVersionCommonAndRoot()
    {
        Directory.CreateDirectory(Path.Combine(_root, "1.7"));
        Directory.CreateDirectory(Path.Combine(_root, "Common"));
        var folders = Plan();
        Assert.Contains(folders, x => x.RelativePath == ".");
        Assert.Contains(folders, x => x.RelativePath == "1.7");
        Assert.Contains(folders, x => x.RelativePath == "Common");
    }

    [Fact]
    public void Plan_MarksEveryOtherVersionAsUnusedCandidate()
    {
        Directory.CreateDirectory(Path.Combine(_root, "1.5"));
        Directory.CreateDirectory(Path.Combine(_root, "1.8"));
        Assert.All(Plan().Where(x => x.RelativePath is "1.5" or "1.8"), x => Assert.True(x.UnusedVersionFolder));
    }

    [Fact]
    public void Plan_MissingModRootStillReturnsStableRootCandidate()
    {
        var result = new FolderPlanner().Plan(new ScanProfile("1.7", [new ModDescriptor("x", _root, [])]));
        Assert.Contains(result, x => x.RelativePath == ".");
    }

    [Fact]
    public void Plan_IsDeterministicAcrossTenRuns()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Z"));
        Directory.CreateDirectory(Path.Combine(_root, "A"));
        var signatures = Enumerable.Range(0, 10).Select(_ => string.Join('|', Plan().Select(x => x.RelativePath))).Distinct().ToArray();
        Assert.Single(signatures);
    }

    [Fact]
    public void Plan_EmptyModSetReturnsEmpty()
    {
        Assert.Empty(new FolderPlanner().Plan(new ScanProfile("1.7", [])));
    }

    [Fact]
    public void Plan_MissingModRootReturnsOnlyRootCandidate()
    {
        var result = new FolderPlanner().Plan(new ScanProfile("1.7", [new ModDescriptor("x", Path.Combine(_root, "missing"), [])]));
        Assert.Equal("." , Assert.Single(result).RelativePath);
    }

    [Fact]
    public void Plan_CurrentVersionFolderIsNotMarkedUnused()
    {
        Directory.CreateDirectory(Path.Combine(_root, "1.7"));
        Assert.False(Assert.Single(Plan().Where(x => x.RelativePath == "1.7")).UnusedVersionFolder);
    }

    [Fact]
    public void Plan_NonVersionFolderIsNotMarkedUnused()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Common"));
        Assert.False(Assert.Single(Plan().Where(x => x.RelativePath == "Common")).UnusedVersionFolder);
    }

    private IReadOnlyList<PlannedFolder> Plan() => new FolderPlanner().Plan(new ScanProfile("1.7", [new ModDescriptor("x", _root, [])]));
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
