using System.Xml.Linq;
using RimTransAI.Loading;
using Xunit;

namespace RimTransAI.Tests.Loading;

public sealed class TextValueReaderTests
{
    private readonly TextValueReader _reader = new();
    [Fact] public void Read_PlainTextReturnsTextWithoutMarkup() { var v = _reader.Read(XElement.Parse("<x>Hello</x>")); Assert.Equal("Hello", v.Value); Assert.False(v.HasInlineMarkup); }
    [Fact] public void Read_EmptyElementReturnsEmptyText() { var v = _reader.Read(XElement.Parse("<x/>")); Assert.Equal("", v.Value); Assert.False(v.HasInlineMarkup); }
    [Fact] public void Read_CDataReturnsItsText() { var v = _reader.Read(XElement.Parse("<x><![CDATA[a < b]]></x>")); Assert.Equal("a < b", v.Value); Assert.False(v.HasInlineMarkup); }
    [Fact] public void Read_InlineElementRetainsMarkup() { var v = _reader.Read(XElement.Parse("<x>A <b>B</b></x>")); Assert.True(v.HasInlineMarkup); Assert.Contains("<b>B</b>", v.Value); }
    [Fact] public void Read_MultipleInlineElementsRetainsAll() { var v = _reader.Read(XElement.Parse("<x><b>A</b><i>B</i></x>")); Assert.Contains("<b>A</b>", v.Value); Assert.Contains("<i>B</i>", v.Value); }
}
