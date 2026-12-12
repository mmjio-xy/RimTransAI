using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using RimTransAI.Models;
using RimTransAI.Services;
using Xunit;

namespace RimTransAI.Tests.Services;

/// <summary>§5 旧工作簿迁移：旧 Key 精确保留，按唯一/多重/未匹配分类。</summary>
public sealed class TranslationKeyMigrationServiceTests
{
    [Fact]
    public void Preview_ExactMatchIsUnique()
    {
        var preview = TranslationKeyMigrationService.Preview(["A.label"], ["A.label", "B.label"]);

        var entry = Assert.Single(preview.Entries);
        Assert.Equal(MigrationMatchKind.Unique, entry.Kind);
        Assert.Equal(["A.label"], entry.Candidates);
        Assert.Equal(1, preview.UniqueCount);
    }

    [Fact]
    public void Preview_NormalizedMatchIsUnique()
    {
        var preview = TranslationKeyMigrationService.Preview(
            ["Thing.comps.CompProperties_Explosive.explodeRadius"],
            ["Thing.comps.CompExplosive.explodeRadius"]);

        var entry = Assert.Single(preview.Entries);
        Assert.Equal(MigrationMatchKind.Unique, entry.Kind);
        Assert.Equal(["Thing.comps.CompExplosive.explodeRadius"], entry.Candidates);
    }

    [Fact]
    public void Preview_MultipleCandidatesIsMultiple()
    {
        var preview = TranslationKeyMigrationService.Preview(
            ["Thing.comps.CompProperties_Explosive.explodeRadius.li"],
            [
                "Thing.comps.CompExplosive.explodeRadius",
                "Thing.comps.CompProperties_Explosive.explodeRadius",
            ]);

        var entry = Assert.Single(preview.Entries);
        Assert.Equal(MigrationMatchKind.Multiple, entry.Kind);
        Assert.Equal(2, entry.Candidates.Count);
        Assert.Equal(1, preview.MultipleCount);
    }

    [Fact]
    public void Preview_NoCandidatesIsUnmatched()
    {
        var preview = TranslationKeyMigrationService.Preview(["Gone.label"], ["A.label"]);

        var entry = Assert.Single(preview.Entries);
        Assert.Equal(MigrationMatchKind.Unmatched, entry.Kind);
        Assert.Empty(entry.Candidates);
        Assert.Equal(1, preview.UnmatchedCount);
    }

    [Fact]
    public async Task ReadLegacyKeys_ReadsKeyColumnFromWorkbook()
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"rimtrans-migration-{System.Guid.NewGuid():N}.xlsx");
        try
        {
            var service = new TranslationExcelService();
            var items = new List<TranslationItem>
            {
                new() { Key = "A.label", OriginalText = "部件", TranslatedText = "组件", Version = "1.7" },
                new() { Key = "B.description", OriginalText = "描述", Version = "1.7" },
            };
            await service.ExportAsync(path, items);

            var keys = await TranslationKeyMigrationService.ReadLegacyKeysAsync(path);

            Assert.Equal(["A.label", "B.description"], keys);
        }
        finally
        {
            if (System.IO.File.Exists(path)) System.IO.File.Delete(path);
        }
    }
}
