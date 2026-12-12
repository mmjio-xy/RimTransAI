using System.Linq;
using FluentAssertions;
using RimTransAI.Loading;
using RimTransAI.Models;
using RimTransAI.Services;
using Xunit;

namespace RimTransAI.Tests.Services;

/// <summary>§2.2 写投影：键形态、输出路径与值类别必须可逆、精确、拒写未知。</summary>
public class WriteProjectionTests
{
    private static TranslationBinding DefBinding(
        string fullType, string defName, string canonicalPath, string logicalPath,
        string language = "zh", ValueKind kind = ValueKind.Scalar) =>
        new(
            TargetId.ForDef(TranslationChannel.DefInjected, fullType, defName, FieldPath.Parse(canonicalPath)),
            new KeyForms($"{fullType}.{canonicalPath}", canonicalPath, canonicalPath, canonicalPath),
            new AssetRef("pkg", WriteProjection.LayerOf(logicalPath), logicalPath, logicalPath),
            new OutputRef("pkg", WriteProjection.LayerOf(logicalPath), language, string.Empty),
            kind);

    private static TranslationBinding KeyedBinding(string key, string logicalPath, string language = "zh") =>
        new(
            TargetId.ForKeyed(key),
            new KeyForms(key, key, key, key),
            new AssetRef("pkg", WriteProjection.LayerOf(logicalPath), logicalPath, logicalPath),
            new OutputRef("pkg", WriteProjection.LayerOf(logicalPath), language, string.Empty),
            ValueKind.Scalar);

    [Fact]
    public void Projection_MatrixMatchesLiteralPaths()
    {
        var defInjected = WriteProjection.Project(
            DefBinding("ThingDef", "Gun", "Gun.label", "1.7/Defs/Items/Guns.xml"),
            TranslationValue.Scalar("枪"));
        defInjected.Success.Should().BeTrue(defInjected.Detail);
        defInjected.RelativeFile.Should().Be("1.7/Languages/zh/DefInjected/ThingDef/Items/Guns.xml");
        defInjected.XmlElementName.Should().Be("Gun.label");

        var customType = WriteProjection.Project(
            DefBinding("My.Mod.CustomDef", "X", "X.title", "Defs/X.xml"),
            TranslationValue.Scalar("标题"));
        customType.Success.Should().BeTrue(customType.Detail);
        customType.RelativeFile.Should().Be("Languages/zh/DefInjected/My.Mod.CustomDef/X.xml");
        customType.XmlElementName.Should().Be("X.title");

        var keyed = WriteProjection.Project(
            KeyedBinding("Buttons.Close", "Languages/English/Keyed/UI/Buttons.xml"),
            TranslationValue.Scalar("关闭"));
        keyed.Success.Should().BeTrue(keyed.Detail);
        keyed.RelativeFile.Should().Be("Languages/zh/Keyed/UI/Buttons.xml");
        keyed.XmlElementName.Should().Be("Buttons.Close");

        var backstory = new TranslationBinding(
            new TargetId(TranslationChannel.LegacyBackstory, null, "MyBackstory", FieldPath.Parse("MyBackstory.title")),
            new KeyForms("MyBackstory.title"),
            new AssetRef("pkg", string.Empty, "Defs/Backstories/Backstories.xml", "Defs/Backstories/Backstories.xml"),
            new OutputRef("pkg", string.Empty, "zh", string.Empty),
            ValueKind.Scalar);
        var legacy = WriteProjection.Project(backstory, TranslationValue.Scalar("标题"));
        legacy.Success.Should().BeTrue(legacy.Detail);
        legacy.RelativeFile.Should().Be("Languages/zh/Backstories/Backstories.xml");
        legacy.XmlElementName.Should().Be("MyBackstory.title");

        WriteProjection.Project(
                DefBinding("ThingDef", "Gun", "Gun.names.0", "1.7/Defs/Items/Guns.xml", kind: ValueKind.ListItem),
                TranslationValue.ListItem("步枪"))
            .Success.Should().BeTrue();
    }

    [Fact]
    public void LegacyKeys_NeverStripBlindly()
    {
        var snapshot = new InMemorySnapshot([("ThingDef", "Gun"), ("ApparelLayerDef", "Belt")]);
        var item = new TranslationItem
        {
            Key = "ThingDef.Gun.label",
            DefType = "ThingDef",
            FilePath = "1.7/Defs/Items/Guns.xml",
            OriginalText = "gun",
        };

        var bound = WriteProjection.BindLegacy(item, snapshot, "zh");
        bound.Success.Should().BeTrue(bound.Detail);
        bound.Binding!.Target.FullType.Should().Be("ThingDef");
        bound.Binding.Target.DefName.Should().Be("Gun");
        bound.Binding.Target.CanonicalPath.Display.Should().Be("Gun.label");

        var noPrefix = new TranslationItem { Key = "Belt.label", DefType = "ApparelLayerDef" };
        WriteProjection.BindLegacy(noPrefix, snapshot, "zh").Success.Should().BeTrue();

        // 快照里只有别的类型同名 def：绝不能靠“删首段”猜出目标。
        var wrongType = new TranslationItem { Key = "Belt.label", DefType = "ThingDef" };
        WriteProjection.BindLegacy(wrongType, snapshot, "zh").Success.Should().BeFalse();

        var unknown = new TranslationItem { Key = "Ghost.label", DefType = "ThingDef" };
        WriteProjection.BindLegacy(unknown, snapshot, "zh").Success.Should().BeFalse();

        // 两种解释都命中 → 歧义，拒绝猜测。
        var ambiguousSnapshot = new InMemorySnapshot([("A", "B"), ("A", "A")]);
        var ambiguous = new TranslationItem { Key = "A.B.c", DefType = "A" };
        var ambiguousResult = WriteProjection.BindLegacy(ambiguous, ambiguousSnapshot, "zh");
        ambiguousResult.Success.Should().BeFalse();
        ambiguousResult.Error.Should().Be(ProjectionError.PathConflict);
    }

    [Fact]
    public void List_EmptyAndMultilineRemainDistinct()
    {
        var full = TranslationValue.FullList(["bandage", "bandage\n", ""]);
        var item = TranslationValue.ListItem("bandage");
        full.Items!.Count.Should().Be(3);
        item.Items.Should().BeNull();

        var binding = DefBinding("ThingDef", "Gun", "Gun.verbs.0.label", "1.7/Defs/Guns.xml");
        WriteProjection.Project(binding, TranslationValue.ListItem("射击")).Success.Should().BeTrue();

        var emptyTable = WriteProjection.Project(binding, new TranslationValue(ValueKind.FullList, string.Empty, []));
        emptyTable.Success.Should().BeFalse();
        emptyTable.Error.Should().Be(ProjectionError.AmbiguousEmptyTable);
    }

    [Fact]
    public void UnknownType_InvalidName_EmptyValue_AreRefused()
    {
        var noType = new TranslationBinding(
            TargetId.ForDef(TranslationChannel.DefInjected, null!, "Gun", FieldPath.Parse("Gun.label")),
            new KeyForms("Gun.label"),
            new AssetRef("pkg", "1.7", "1.7/Defs/Guns.xml", "1.7/Defs/Guns.xml"),
            new OutputRef("pkg", "1.7", "zh", string.Empty),
            ValueKind.Scalar);
        WriteProjection.Project(noType, TranslationValue.Scalar("枪")).Error.Should().Be(ProjectionError.UnknownType);

        var badName = DefBinding("ThingDef", "Gun", "Gun.bad name", "1.7/Defs/Guns.xml");
        WriteProjection.Project(badName, TranslationValue.Scalar("枪")).Error.Should().Be(ProjectionError.InvalidXmlName);

        var badKeyed = KeyedBinding("Bad Key", "Languages/English/Keyed/UI.xml");
        WriteProjection.Project(badKeyed, TranslationValue.Scalar("x")).Error.Should().Be(ProjectionError.InvalidXmlName);

        var good = DefBinding("ThingDef", "Gun", "Gun.label", "1.7/Defs/Guns.xml");
        WriteProjection.Project(good, TranslationValue.Scalar(string.Empty)).Error.Should().Be(ProjectionError.EmptyValue);

        var mismatch = good with
        {
            Output = new OutputRef("pkg", "1.7", "zh", "1.7/Languages/zh/DefInjected/Wrong/Guns.xml"),
        };
        WriteProjection.Project(mismatch, TranslationValue.Scalar("枪")).Error.Should().Be(ProjectionError.PathConflict);
    }
}
