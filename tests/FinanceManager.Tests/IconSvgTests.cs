using FinanceManager.Web.Services.Pictures;

namespace FinanceManager.Tests;

public sealed class IconSvgTests
{
    /// <summary>An icon as Claude Opus 5.5 drew it for "Milch".</summary>
    internal const string Milk = """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><defs><linearGradient id="a" x1="0" y1="0" x2="1" y2="0"><stop offset="0" stop-color="#ffffff"/><stop offset="1" stop-color="#dfe7f0"/></linearGradient><linearGradient id="c" x1="0" y1="0" x2="1" y2="0"><stop offset="0" stop-color="#3d8be0"/><stop offset="1" stop-color="#2a6cc0"/></linearGradient></defs><polygon points="20,16 32,16 44,16 44,9 20,9" fill="#e8eef5"/><rect x="20" y="5" width="24" height="5" rx="1.5" fill="#f4f7fb"/><polygon points="14,26 22,14 34,14 26,26" fill="url(#a)"/><rect x="14" y="38" width="12" height="16" fill="url(#c)"/><path d="M26 38 Q32 34 38 38 T50 38 V40 Q44 36 38 40 T26 40Z" fill="#ffffff" opacity=".6"/><ellipse cx="38" cy="47" rx="7" ry="4" fill="#ffffff"/><circle cx="35" cy="46" r="1.3" fill="#2a6cc0"/><path d="M14 58 h36 v0 a2 2 0 0 1 -2 2 h-32 a2 2 0 0 1 -2 -2z" fill="#9aa8b8"/></svg>""";

    /// <summary><see cref="Milk"/> as it is stored.</summary>
    internal static readonly string MilkClean = Milk.Replace("/>", " />");

    internal const string Small = """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><circle cx="32" cy="32" r="20" fill="#f5c542" /></svg>""";

    [Fact]
    public void A_drawn_icon_is_kept_and_canonical()
    {
        var clean = IconSvg.Sanitize(Milk);
        Assert.Equal(MilkClean, clean);
        Assert.Equal(clean, IconSvg.Sanitize(clean));
    }

    [Fact]
    public void Formatting_comments_and_size_are_dropped()
    {
        var svg = """
            <?xml version="1.0" encoding="UTF-8"?>
            <!-- a sun -->
            <svg width="64" height="64" viewBox="0,0,64,64" xmlns="http://www.w3.org/2000/svg">
              <g transform="translate(1 1) scale(0.9)">
                <circle cx="32" cy="32" r="20" fill="#f5c542"/>
              </g>
            </svg>
            """;
        Assert.Equal("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><g transform="translate(1 1) scale(0.9)"><circle cx="32" cy="32" r="20" fill="#f5c542" /></g></svg>""",
            IconSvg.Sanitize(svg));
    }

    [Theory]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><script>alert(1)</script></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64" onload="alert(1)"><circle r="1"/></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><circle r="1" onclick="alert(1)"/></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><style>circle{fill:red}</style></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><circle r="1" style="fill:red"/></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" xmlns:xlink="http://www.w3.org/1999/xlink" viewBox="0 0 64 64"><a xlink:href="javascript:alert(1)"><circle r="9"/></a></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><circle r="1" href="https://example.com/x"/></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><image href="https://example.com/x.png" width="64" height="64"/></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><circle r="1" fill="url(https://example.com/x.svg#a)"/></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><circle r="1" fill="url('#a')"/></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><circle r="1" transform="url(#a)"/></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><circle r="1" fill="javascript:alert(1)"/></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><circle r="1" fill="&lt;x&gt;"/></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><foreignObject><div xmlns="http://www.w3.org/1999/xhtml">x</div></foreignObject></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><text x="1" y="9">Milch</text></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><filter id="f"/></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><animate attributeName="r" to="9"/></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><g>hello</g></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><g><![CDATA[x]]></g></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><svg viewBox="0 0 64 64"/></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><circle r="1" id="a b"/></svg>""")]
    [InlineData("""<!DOCTYPE svg [<!ENTITY x SYSTEM "file:///etc/passwd">]><svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><g id="&x;"/></svg>""")]
    [InlineData("""<!DOCTYPE svg [<!ENTITY a "aaaaaaaaaa"><!ENTITY b "&a;&a;&a;&a;&a;&a;&a;&a;">]><svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"/>""")]
    [InlineData("""<svg viewBox="0 0 64 64"><circle r="1"/></svg>""")] // no SVG namespace
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24"><circle r="1"/></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg"><circle r="1"/></svg>""")]
    [InlineData("""<g xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"/>""")]
    [InlineData("""<html><svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"/></html>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><circle r="1"/>""")] // not well-formed
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"/><svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"/>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><circle r="9" fill="url(#missing)"/></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><defs><linearGradient id="a"/></defs></svg>""")] // draws nothing
    [InlineData("Milch")]
    [InlineData("")]
    public void Anything_else_is_refused(string svg) => Assert.Null(IconSvg.Sanitize(svg));

    [Fact]
    public void Harmless_extras_are_dropped_and_the_drawing_kept()
    {
        var svg = """
            <svg xmlns="http://www.w3.org/2000/svg" xmlns:xlink="http://www.w3.org/1999/xlink" version="1.1" role="img" aria-label="Sonne" viewBox="0 0 64 64">
              <title>Sonne</title><desc>Eine <b>gelbe</b> Sonne</desc><metadata><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#"/></metadata>
              <defs><radialGradient id="g" fr="0.1"><stop offset="0" stop-color="burlywood"/><stop offset="1" stop-color="rgba(255, 200, 0, 0.5)"/></radialGradient></defs>
              <circle cx="32" cy="32" r="20" fill="url(#g)" paint-order="stroke" class="sun" data-x="1"/>
            </svg>
            """;
        Assert.Equal("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><defs><radialGradient id="g"><stop offset="0" stop-color="burlywood" /><stop offset="1" stop-color="rgba(255, 200, 0, 0.5)" /></radialGradient></defs><circle cx="32" cy="32" r="20" fill="url(#g)" /></svg>""",
            IconSvg.Sanitize(svg));
    }

    [Theory]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" xmlns:xlink="http://www.w3.org/1999/xlink" viewBox="0 0 64 64"><circle r="9" xlink:href="#a"/></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><circle r="9" clip-path="url(#c)"/></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><circle r="9" src="x.png"/></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><circle r="9" ONMOUSEOVER="x()"/></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><circle r="9" fill="currentColor"/></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><circle r="9" fill="hsl(10, 50%, 50%)"/></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><circle r="9" fill="#ff000080"/></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><circle r="9" fill="notacolour"/></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><circle r="9" stroke="rgb(1 2 3)"/></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><defs><linearGradient id="g"><stop offset="0" stop-color="none"/></linearGradient></defs><circle r="9" fill="url(#g)"/></svg>""")]
    public void Suspicious_attributes_and_other_colours_are_refused(string svg) => Assert.Null(IconSvg.Sanitize(svg));

    [Fact]
    public void Transparent_is_written_the_way_every_renderer_knows()
    {
        var svg = """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><defs><linearGradient id="g"><stop offset="0" stop-color="#ff0000"/><stop offset="1" stop-color="transparent" stop-opacity="1"/></linearGradient></defs><circle r="9" fill="url(#g)" stroke="Transparent"/></svg>""";
        var clean = IconSvg.Sanitize(svg);
        Assert.Equal("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><defs><linearGradient id="g"><stop offset="0" stop-color="#ff0000" /><stop offset="1" stop-color="#000000" stop-opacity="0" /></linearGradient></defs><circle r="9" fill="url(#g)" stroke="none" /></svg>""", clean);
        Assert.Equal(clean, IconSvg.Sanitize(clean));
    }

    [Fact]
    public void Too_large_is_refused()
    {
        var circles = string.Concat(Enumerable.Repeat("""<circle cx="32" cy="32" r="20" fill="#f5c542"/>""", 200));
        Assert.Null(IconSvg.Sanitize($"""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64">{circles}</svg>"""));
    }
}
