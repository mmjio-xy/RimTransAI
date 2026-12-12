using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using RimTransAI.Loading;
using Xunit;

namespace RimTransAI.Tests.Loading;

public sealed class FieldPathExtractorTests
{
    private sealed class FakeProvider : ITypeMetadataProvider
    {
        private readonly Dictionary<string, TypeMetadata> types = new(StringComparer.Ordinal);

        public FakeProvider Add(TypeMetadata type) { types[type.FullName] = type; return this; }
        public FakeProvider Add(string fullName, params TypeFieldMetadata[] fields) =>
            Add(new TypeMetadata(fullName, false, fields));
        public TypeMetadata? Find(string typeName)
        {
            if (types.TryGetValue(typeName, out var type)) return type;
            var suffix = "." + typeName;
            foreach (var pair in types)
            {
                if (pair.Key.EndsWith(suffix, StringComparison.Ordinal)) return pair.Value;
            }
            return null;
        }
    }

    private static TypeFieldMetadata Field(
        string name,
        FieldKind kind = FieldKind.String,
        string? elementType = null,
        bool noTranslate = false,
        bool unsaved = false,
        bool mayTranslate = false,
        bool mustTranslate = false,
        bool mustTranslateSlateRef = false,
        bool isDefReference = false,
        int? handlePriority = null,
        params string[] aliases) =>
        new()
        {
            Name = name,
            FieldTypeName = kind == FieldKind.String ? "System.String" : (elementType ?? name),
            Kind = kind,
            ElementTypeName = elementType,
            NoTranslate = noTranslate,
            Unsaved = unsaved,
            MayTranslate = mayTranslate,
            MustTranslate = mustTranslate,
            MustTranslateSlateRef = mustTranslateSlateRef,
            IsDefReference = isDefReference,
            HasTranslationHandle = handlePriority is not null,
            TranslationHandlePriority = handlePriority ?? 0,
            LoadAliases = aliases,
        };

    private static readonly FakeProvider Provider = new FakeProvider()
        .Add("RimWorld.SimpleDef", Field("label", mustTranslate: true))
        .Add("RimWorld.AliasDef", Field("realName", aliases: ["legacyName"]))
        .Add("RimWorld.SkipDef", Field("noTranslate", noTranslate: true), Field("hidden", unsaved: true), Field("label", mustTranslate: true))
        .Add("RimWorld.ListDef", Field("lines", FieldKind.StringCollection, mustTranslate: true))
        .Add("RimWorld.DefRefDef", Field("kind", isDefReference: true), Field("label", mustTranslate: true))
        .Add("RimWorld.ThoughtStage",
            Field("label", mustTranslate: true),
            Field("untranslatedLabel", unsaved: true, handlePriority: 100))
        .Add("RimWorld.ThoughtDef", Field("stages", FieldKind.CustomTypeCollection, "RimWorld.ThoughtStage"))
        .Add("RimWorld.RulePack", Field("rulesStrings", FieldKind.StringCollection))
        .Add("RimWorld.InteractionDef", Field("label"), Field("logRulesInitiator", FieldKind.CustomType, "RimWorld.RulePack"))
        .Add("RimWorld.TipSetDef", Field("tips", FieldKind.StringCollection));

    private static XElement Load(string xml) => XElement.Parse(xml);

    [Fact]
    public void ResolvesConcreteClassByIdForAbstractCollectionElements()
    {
        var provider = new FakeProvider()
            .Add("RimWorld.CompProperties", Field("chargeNoun"))
            .Add("RimWorld.CompProperties_ApparelReloadable", Field("chargeNoun"))
            .Add("RimWorld.ThingDef", Field("comps", FieldKind.CustomTypeCollection, "RimWorld.CompProperties"));
        var xml = Load("""
            <ThingDef>
              <defName>T</defName>
              <comps>
                <li Class="CompProperties_ApparelReloadable"><chargeNoun>firefoam pop</chargeNoun></li>
              </comps>
            </ThingDef>
            """);
        var fields = new FieldPathExtractor(provider).Extract("ThingDef", xml);
        Assert.Equal("T.comps.0.chargeNoun", Assert.Single(fields).Key);
    }

    [Fact]
    public void MapsSlateRefTextToSlateRefKeyUnderTKey()
    {
        var provider = new FakeProvider()
            .Add("RimWorld.QuestGen.SlateRef`1", Field("slateRef", mustTranslateSlateRef: true))
            .Add("RimWorld.QuestNode_Letter", Field("label", FieldKind.CustomType, "RimWorld.QuestGen.SlateRef`1"));
        var xml = Load("""
            <QuestNode_Letter>
              <defName>Q</defName>
              <label TKey="LetterLabelX">Quest expired: [resolvedQuestName]</label>
            </QuestNode_Letter>
            """);
        var fields = new FieldPathExtractor(provider).Extract("QuestNode_Letter", xml);
        Assert.Equal("Q.LetterLabelX.slateRef", Assert.Single(fields).Key);
    }

    [Fact]
    public void ExtractsStringFieldPath()
    {
        var fields = new FieldPathExtractor(Provider).Extract("SimpleDef", Load("<SimpleDef><defName>A</defName><label>Hello world</label></SimpleDef>"));
        var field = Assert.Single(fields);
        Assert.Equal("A.label", field.Key);
        Assert.Equal("A.label", field.NormalizedKey);
        Assert.Equal("Hello world", field.Text);
    }

    [Fact]
    public void MapsLoadAliasElementToRealFieldName()
    {
        var fields = new FieldPathExtractor(Provider).Extract("AliasDef", Load("<AliasDef><defName>B</defName><legacyName>Old text</legacyName></AliasDef>"));
        Assert.Equal("B.realName", Assert.Single(fields).Key);
    }

    [Fact]
    public void SkipsNoTranslateAndUnsavedFields()
    {
        var fields = new FieldPathExtractor(Provider).Extract("SkipDef", Load("<SkipDef><defName>C</defName><noTranslate>x</noTranslate><hidden>y</hidden><label>Shown</label></SkipDef>"));
        Assert.Equal("C.label", Assert.Single(fields).Key);
    }

    [Fact]
    public void SkipsDefReferenceFields()
    {
        var fields = new FieldPathExtractor(Provider).Extract("DefRefDef", Load("<DefRefDef><defName>D</defName><kind>Foo</kind><label>Bar baz</label></DefRefDef>"));
        Assert.Equal("D.label", Assert.Single(fields).Key);
    }

    [Fact]
    public void EmitsIndexKeyPerStringCollectionElement()
    {
        var fields = new FieldPathExtractor(Provider).Extract("ListDef", Load("<ListDef><defName>E</defName><lines><li>one</li><li>two</li></lines></ListDef>"));
        Assert.Equal(2, fields.Count);
        Assert.Equal("E.lines.0", fields[0].Key);
        Assert.Equal("E.lines.0", fields[0].NormalizedKey);
        Assert.Equal("one", fields[0].Text);
        Assert.Equal("E.lines.1", fields[1].Key);
        Assert.Equal("two", fields[1].Text);
    }

    [Fact]
    public void UsesDefNamePrefixedTKeyForTKeyElements()
    {
        var xml = Load("""
            <TipSetDef>
              <defName>GameplayTips</defName>
              <tips>
                <li TKey="DismissLetters">You can dismiss letters by right-clicking them.</li>
                <li>Plain tip without key.</li>
              </tips>
            </TipSetDef>
            """);
        var fields = new FieldPathExtractor(Provider).Extract("TipSetDef", xml);
        Assert.Equal(2, fields.Count);
        Assert.Equal("GameplayTips.DismissLetters", fields[0].Key);
        Assert.Equal("GameplayTips.tips.0", fields[0].NormalizedKey);
        Assert.Equal("GameplayTips.tips.1", fields[1].Key);
        Assert.Equal("Plain tip without key.", fields[1].Text);
    }

    [Fact]
    public void RecursesRulePackStringsListsInsideInteractionDef()
    {
        var xml = Load("""
            <InteractionDef>
              <defName>Breakup</defName>
              <label>breakup</label>
              <logRulesInitiator>
                <rulesStrings><li>a</li><li>b</li></rulesStrings>
              </logRulesInitiator>
            </InteractionDef>
            """);
        var fields = new FieldPathExtractor(Provider).Extract("InteractionDef", xml);
        Assert.Equal(3, fields.Count);
        Assert.Equal(new[] { "Breakup.label", "Breakup.logRulesInitiator.rulesStrings.0", "Breakup.logRulesInitiator.rulesStrings.1" },
            fields.Select(f => f.Key).ToArray());
    }

    [Fact]
    public void UsesTranslationHandleForListElements()
    {
        var xml = Load("""
            <ThoughtDef>
              <defName>F</defName>
              <stages>
                <li><label>anesthetic wooziness</label></li>
                <li><label>另一段</label></li>
              </stages>
            </ThoughtDef>
            """);
        var fields = new FieldPathExtractor(Provider).Extract("ThoughtDef", xml);
        Assert.Equal(2, fields.Count);
        Assert.Equal("F.stages.anesthetic_wooziness.label", fields[0].Key);
        Assert.Equal("F.stages.0.label", fields[0].NormalizedKey);
        Assert.Equal("F.stages.1.label", fields[1].Key, ignoreCase: false);
    }

    [Fact]
    public void AppendsIndexSuffixForDuplicateHandles()
    {
        var xml = Load("""
            <ThoughtDef>
              <defName>G</defName>
              <stages>
                <li><label>same</label></li>
                <li><label>same</label></li>
              </stages>
            </ThoughtDef>
            """);
        var fields = new FieldPathExtractor(Provider).Extract("ThoughtDef", xml);
        // 官方 GetBestHandleWithIndexForListElement：同一列表内重复句柄统一追加 "-"+出现序号（0 基）。
        Assert.Equal("G.stages.same-0.label", fields[0].Key);
        Assert.Equal("G.stages.same-1.label", fields[1].Key);
    }

    [Fact]
    public void ResolvesLoadAliasAtNestedLevels()
    {
        // 官方 DoFieldSearch 对任意被反序列化类型的字段查 LoadAlias（不是仅 def 根节点）。
        var provider = new FakeProvider()
            .Add("RimWorld.Inner", Field("text", aliases: ["legacy"]))
            .Add("RimWorld.AliasHost", Field("inner", FieldKind.CustomType, "RimWorld.Inner"));
        var xml = Load("<AliasHost><defName>H</defName><inner><legacy>hi</legacy></inner></AliasHost>");
        var fields = new FieldPathExtractor(provider).Extract("AliasHost", xml);
        var field = Assert.Single(fields);
        Assert.Equal("H.inner.text", field.Key);
        Assert.Equal("H.inner.text", field.NormalizedKey);
    }

    [Fact]
    public void PrefersHighestPriorityTranslationHandle()
    {
        var provider = new FakeProvider()
            .Add("RimWorld.HandleItem",
                Field("label", mustTranslate: true, handlePriority: 10),
                Field("other", handlePriority: 100))
            .Add("RimWorld.HandleDef", Field("items", FieldKind.CustomTypeCollection, "RimWorld.HandleItem"));
        var xml = Load("""
            <HandleDef>
              <defName>D</defName>
              <items><li><other>Top</other><label>low</label></li></items>
            </HandleDef>
            """);
        var fields = new FieldPathExtractor(provider).Extract("HandleDef", xml);
        // Priority 100 的 other 优先于 Priority 10 的 label。
        Assert.Equal("D.items.Top.label", fields.Single(f => f.NormalizedKey == "D.items.0.label").Key);
    }
}
