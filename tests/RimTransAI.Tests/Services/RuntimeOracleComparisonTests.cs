using System.IO;
using FluentAssertions;
using RimTransAI.Services;
using Xunit;

namespace RimTransAI.Tests.Services;

/// <summary>运行时 oracle 对照工具（§5 可选收敛项）的合成数据测试。</summary>
public sealed class RuntimeOracleComparisonTests : IDisposable
{
    private readonly string _tempDirectory =
        Path.Combine(Path.GetTempPath(), $"rta_oracle_{Guid.NewGuid():N}");

    public RuntimeOracleComparisonTests()
    {
        Directory.CreateDirectory(_tempDirectory);
    }

    [Fact]
    public void Compare_ReportsMissingFromScanAndExtraInScan()
    {
        var result = RuntimeOracleComparison.Compare(
            ["ThingDef.Wall.label", "B.description.li"],
            ["ThingDef.Wall.label", "C.label"]);

        result.ScanCount.Should().Be(2);
        result.RuntimeCount.Should().Be(2);
        result.Matched.Should().Be(1);
        result.MissingFromScan.Should().Equal("C.label");
        result.ExtraInScan.Should().Equal("B.description");
    }

    [Fact]
    public void LoadKeys_ReadsJsonArrayAndObjectForm()
    {
        var arrayPath = Path.Combine(_tempDirectory, "array.json");
        File.WriteAllText(arrayPath, "[\"A.label\", \"B.description\"]");
        var objectPath = Path.Combine(_tempDirectory, "object.json");
        File.WriteAllText(objectPath, "{\"keys\":[\"A.label\"]}");
        var textPath = Path.Combine(_tempDirectory, "keys.txt");
        File.WriteAllText(textPath, "A.label\r\nB.description\r\n");

        RuntimeOracleComparison.LoadKeys(arrayPath).Should().Equal("A.label", "B.description");
        RuntimeOracleComparison.LoadKeys(objectPath).Should().Equal("A.label");
        RuntimeOracleComparison.LoadKeys(textPath).Should().Equal("A.label", "B.description");
    }

    [Fact]
    public void LoadKeys_MissingFile_Throws()
    {
        var path = Path.Combine(_tempDirectory, "absent.json");
        Action act = () => RuntimeOracleComparison.LoadKeys(path);
        act.Should().Throw<FileNotFoundException>();
    }

    [Fact]
    public void EarlySnapshotOrPlaceholder_NotSuccess()
    {
        // B12 §7.2：早期快照或占位符导出不能计为成功对照。
        var early = RuntimeOracleComparison.Compare(
            ["A.label"],
            ["A.label"],
            new OracleEvidence(IsEarlySnapshot: true, HasPlaceholders: false));
        early.IsVerified.Should().BeFalse();
        early.Problems.Should().Contain(problem => problem.Contains("早于翻译注入"));

        var placeholder = RuntimeOracleComparison.Compare(
            ["A.label"],
            ["A.label"],
            new OracleEvidence(IsEarlySnapshot: false, HasPlaceholders: true));
        placeholder.IsVerified.Should().BeFalse();
        placeholder.Problems.Should().Contain(problem => problem.Contains("占位符"));

        var verified = RuntimeOracleComparison.Compare(["A.label"], ["A.label"]);
        verified.IsVerified.Should().BeTrue();
        verified.Problems.Should().BeEmpty();
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, recursive: true);
        }
    }
}
