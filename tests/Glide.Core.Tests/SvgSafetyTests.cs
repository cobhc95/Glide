using System.Text;
using Glide.Imaging;

namespace Glide.Core.Tests;

/// <summary>
/// GitHub issue #7 fuzz run: SVG shapes that overflowed the stack inside Svg.Skia (deep nesting, reference chains, filter chains,
/// a pattern painting with itself) or never finished (exponential &lt;use&gt;). <see cref="SvgSafety.Check(byte[], out string)"/>
/// refuses them without recursion; ordinary drawings, sprite sheets and gradient chains pass.
/// </summary>
[Trait("Area", "Decode")]
public sealed class SvgSafetyTests
{
    private static byte[] Svg(string body) =>
        Encoding.UTF8.GetBytes($"<svg xmlns=\"http://www.w3.org/2000/svg\" xmlns:xlink=\"http://www.w3.org/1999/xlink\" width=\"100\" height=\"100\">{body}</svg>");

    private static string Repeat(string open, string close, int count, string inner = "<rect width=\"1\" height=\"1\"/>")
    {
        var builder = new StringBuilder();
        for (var i = 0; i < count; i++) builder.Append(open);
        builder.Append(inner);
        for (var i = 0; i < count; i++) builder.Append(close);
        return builder.ToString();
    }

    [Fact]
    public void OrdinaryDrawings_Pass()
    {
        Assert.True(SvgSafety.Check(Svg("<rect width=\"10\" height=\"10\" fill=\"red\"/>"), out _));
        Assert.True(SvgSafety.Check(Svg(Repeat("<g>", "</g>", 200)), out _));
        // Gradients that inherit from each other, a sprite sheet used many times, a clip path inside the group that uses it.
        Assert.True(SvgSafety.Check(Svg(
            "<defs><linearGradient id=\"a\"><stop offset=\"0\"/></linearGradient><linearGradient id=\"b\" xlink:href=\"#a\"/>" +
            "<symbol id=\"icon\"><circle r=\"3\" fill=\"url(#b)\"/></symbol></defs>" +
            string.Concat(Enumerable.Range(0, 500).Select(i => $"<use href=\"#icon\" x=\"{i}\"/>")) +
            "<g id=\"g\" clip-path=\"url(#c)\"><clipPath id=\"c\"><rect width=\"5\" height=\"5\"/></clipPath></g>"), out var reason), reason);
    }

    [Fact]
    public void DeepNesting_IsRefused()
    {
        Assert.False(SvgSafety.Check(Svg(Repeat("<g>", "</g>", SvgSafety.MaxDepth + 10)), out var reason));
        Assert.Contains("nested", reason, StringComparison.Ordinal);
        Assert.False(SvgSafety.Check(Svg(Repeat("<tspan>", "</tspan>", SvgSafety.MaxDepth + 10, "x")), out _));
    }

    [Fact]
    public void PatternPaintingWithItself_IsRefused()
    {
        Assert.False(SvgSafety.Check(Svg(
            "<defs><pattern id=\"p\" width=\"10\" height=\"10\"><rect width=\"5\" height=\"5\" fill=\"url(#p)\"/></pattern></defs>" +
            "<rect width=\"100\" height=\"100\" fill=\"url(#p)\"/>"), out var reason));
        Assert.Contains("itself", reason, StringComparison.Ordinal);
        Assert.False(SvgSafety.Check(Svg("<g id=\"a\"><use href=\"#b\"/></g><g id=\"b\"><use xlink:href=\"#a\"/></g>"), out _));
    }

    [Fact]
    public void ExponentialUse_IsRefused()
    {
        var builder = new StringBuilder("<defs><g id=\"l0\"><rect width=\"1\" height=\"1\"/></g>");
        for (var i = 1; i < 40; i++) builder.Append($"<g id=\"l{i}\"><use href=\"#l{i - 1}\"/><use href=\"#l{i - 1}\"/></g>");
        builder.Append("</defs><use href=\"#l39\"/>");
        Assert.False(SvgSafety.Check(Svg(builder.ToString()), out var reason));
        Assert.Contains("expands", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void LongReferenceChainAndFilterChain_AreRefused()
    {
        var chain = new StringBuilder("<defs><g id=\"u0\"><rect width=\"1\" height=\"1\"/></g>");
        for (var i = 1; i <= SvgSafety.MaxReferenceChain + 5; i++) chain.Append($"<g id=\"u{i}\"><use href=\"#u{i - 1}\"/></g>");
        chain.Append("</defs>");
        Assert.False(SvgSafety.Check(Svg(chain.ToString()), out var reason));
        Assert.Contains("chain", reason, StringComparison.Ordinal);

        var filter = new StringBuilder("<defs><filter id=\"f\">");
        for (var i = 0; i <= SvgSafety.MaxFilterPrimitives; i++) filter.Append("<feOffset dx=\"1\"/>");
        filter.Append("</filter></defs><rect width=\"9\" height=\"9\" filter=\"url(#f)\"/>");
        Assert.False(SvgSafety.Check(Svg(filter.ToString()), out reason));
        Assert.Contains("filter", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void NotXml_IsRefused_AndTheStreamIsLeftWhereItWas()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("<svg><g></svg>"));
        stream.Position = 0;
        Assert.False(SvgSafety.Check(stream, out _));
        Assert.Equal(0, stream.Position);
    }

    [Fact]
    public void RunOnLargeStack_ReturnsTheResultAndPassesExceptionsOn()
    {
        Assert.Equal(42, SvgSafety.RunOnLargeStack(() => 42));
        Assert.Throws<InvalidDataException>(() => SvgSafety.RunOnLargeStack<int>(() => throw new InvalidDataException("x")));
    }
}
