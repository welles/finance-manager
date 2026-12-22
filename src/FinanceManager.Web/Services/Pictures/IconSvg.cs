using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace FinanceManager.Web.Services.Pictures;

/// <summary>The only SVG a pictogram may be: basic shapes and gradients on a 64×64 canvas. Claude draws them and the
/// browser shows them, so everything that is not on the allowlist (scripts, styles, links, external references, text) is
/// refused, and what is kept is written out anew from the parsed tree. Sanitising the result again gives the same string.
/// Taken over from the owner's notes app.</summary>
public static partial class IconSvg
{
    /// <summary>Upper limit of a stored icon (UTF-8).</summary>
    public const int MaxBytes = 8 * 1024;

    private const int MaxInputChars = 64 * 1024;
    private const int MaxElements = 400;
    private const int MaxDepth = 12;

    private static readonly XNamespace Svg = "http://www.w3.org/2000/svg";

    private static readonly HashSet<string> Elements =
    [
        "svg", "g", "defs", "path", "circle", "ellipse", "rect", "polygon", "polyline", "line", "linearGradient", "radialGradient", "stop",
    ];

    private static readonly HashSet<string> Attributes =
    [
        "viewBox", "d", "cx", "cy", "r", "rx", "ry", "x", "y", "width", "height", "x1", "y1", "x2", "y2", "fx", "fy", "points",
        "fill", "stroke", "stroke-width", "stroke-linecap", "stroke-linejoin", "stroke-dasharray", "stroke-dashoffset", "stroke-miterlimit", "fill-rule", "clip-rule", "opacity", "fill-opacity",
        "stroke-opacity", "transform", "id", "offset", "stop-color", "stop-opacity", "gradientUnits", "gradientTransform", "spreadMethod",
    ];

    private static readonly HashSet<string> Shapes = ["path", "circle", "ellipse", "rect", "polygon", "polyline", "line"];

    /// <summary>The attributes that may point at a gradient of the icon itself.</summary>
    private static readonly HashSet<string> Paint = ["fill", "stroke"];

    private static readonly HashSet<string> Colours = ["fill", "stroke", "stop-color"];

    /// <summary>Descriptions models like to add: dropped with everything in them, the drawing stays.</summary>
    private static readonly HashSet<string> Skipped = ["title", "desc", "metadata"];

    /// <summary>The CSS colour names (SVG 1.1), which every browser knows.</summary>
    private static readonly HashSet<string> NamedColours =
    [
        "aliceblue", "antiquewhite", "aqua", "aquamarine", "azure", "beige", "bisque", "black", "blanchedalmond", "blue",
        "blueviolet", "brown", "burlywood", "cadetblue", "chartreuse", "chocolate", "coral", "cornflowerblue", "cornsilk",
        "crimson", "cyan", "darkblue", "darkcyan", "darkgoldenrod", "darkgray", "darkgreen", "darkgrey", "darkkhaki",
        "darkmagenta", "darkolivegreen", "darkorange", "darkorchid", "darkred", "darksalmon", "darkseagreen", "darkslateblue",
        "darkslategray", "darkslategrey", "darkturquoise", "darkviolet", "deeppink", "deepskyblue", "dimgray", "dimgrey",
        "dodgerblue", "firebrick", "floralwhite", "forestgreen", "fuchsia", "gainsboro", "ghostwhite", "gold", "goldenrod",
        "gray", "grey", "green", "greenyellow", "honeydew", "hotpink", "indianred", "indigo", "ivory", "khaki", "lavender",
        "lavenderblush", "lawngreen", "lemonchiffon", "lightblue", "lightcoral", "lightcyan", "lightgoldenrodyellow",
        "lightgray", "lightgreen", "lightgrey", "lightpink", "lightsalmon", "lightseagreen", "lightskyblue", "lightslategray",
        "lightslategrey", "lightsteelblue", "lightyellow", "lime", "limegreen", "linen", "magenta", "maroon",
        "mediumaquamarine", "mediumblue", "mediumorchid", "mediumpurple", "mediumseagreen", "mediumslateblue",
        "mediumspringgreen", "mediumturquoise", "mediumvioletred", "midnightblue", "mintcream", "mistyrose", "moccasin",
        "navajowhite", "navy", "oldlace", "olive", "olivedrab", "orange", "orangered", "orchid", "palegoldenrod", "palegreen",
        "paleturquoise", "palevioletred", "papayawhip", "peachpuff", "peru", "pink", "plum", "powderblue", "purple", "red",
        "rosybrown", "royalblue", "saddlebrown", "salmon", "sandybrown", "seagreen", "seashell", "sienna", "silver", "skyblue",
        "slateblue", "slategray", "slategrey", "snow", "springgreen", "steelblue", "tan", "teal", "thistle", "tomato",
        "turquoise", "violet", "wheat", "white", "whitesmoke", "yellow", "yellowgreen",
    ];

    /// <summary>The canonical icon, or null if <paramref name="svg"/> is not an allowed icon.</summary>
    public static string? Sanitize(string? svg)
    {
        if (string.IsNullOrWhiteSpace(svg) || svg.Length > MaxInputChars) return null;
        XElement root;
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, // no entities, no external anything
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
                IgnoreWhitespace = true,
                MaxCharactersInDocument = MaxInputChars,
            };
            using var reader = XmlReader.Create(new StringReader(svg.Trim()), settings);
            root = XDocument.Load(reader).Root!;
        }
        catch (XmlException)
        {
            return null;
        }

        if (root.Name != Svg + "svg" || !Canvas(root.Attribute("viewBox")?.Value)) return null;
        var count = 0;
        var clean = Copy(root, 0, ref count);
        if (clean is null || !Drawable(clean)) return null;
        // Sized by whoever shows it.
        clean.Attribute("width")?.Remove();
        clean.Attribute("height")?.Remove();
        clean.SetAttributeValue("viewBox", "0 0 64 64");
        var text = clean.ToString(SaveOptions.DisableFormatting);
        return Encoding.UTF8.GetByteCount(text) <= MaxBytes ? text : null;
    }

    /// <summary>Something is drawn, and every url(#id) points at a gradient of the icon (else it draws nothing there).</summary>
    private static bool Drawable(XElement svg)
    {
        var all = svg.Descendants().ToList();
        if (!all.Any(e => Shapes.Contains(e.Name.LocalName))) return false;
        var gradients = all.Where(e => e.Name.LocalName is "linearGradient" or "radialGradient")
            .Select(e => e.Attribute("id")?.Value).OfType<string>().ToHashSet();
        return all.SelectMany(e => e.Attributes()).Where(a => a.Value.StartsWith("url(", StringComparison.Ordinal))
            .All(a => gradients.Contains(a.Value[5..^1]));
    }

    private static XElement? Copy(XElement source, int depth, ref int count)
    {
        if (depth > MaxDepth || ++count > MaxElements) return null;
        if (source.Name.Namespace != Svg || !Elements.Contains(source.Name.LocalName)) return null;
        if (source.Name.LocalName == "svg" && depth > 0) return null;
        var copy = new XElement(Svg + source.Name.LocalName);
        if (depth == 0) copy.Add(new XAttribute("xmlns", Svg.NamespaceName)); // first, as everyone writes it
        var transparentStop = false;
        foreach (var attribute in source.Attributes())
        {
            // Namespace declarations are not copied (the root gets the SVG one above); what uses another namespace is
            // refused or dropped below.
            if (attribute.IsNamespaceDeclaration) continue;
            var name = attribute.Name.LocalName;
            if (attribute.Name.Namespace == XNamespace.None && Attributes.Contains(name))
            {
                var value = attribute.Value.Trim();
                // A common colour value, written in the plain form.
                if (Colours.Contains(name) && value.Equals("transparent", StringComparison.OrdinalIgnoreCase))
                {
                    if (name == "stop-color") (transparentStop, value) = (true, "#000000"); // CSS transparent: black at 0 opacity
                    else value = "none";
                }
                if (!Value(name, value)) return null;
                copy.SetAttributeValue(name, value);
            }
            // Anything else is not copied. Harmless extras (role, aria-*, version, …) only cost the attribute, but what
            // hints at scripts, links or styles makes the whole drawing suspect.
            else if (Dangerous(name, attribute.Value)) return null;
        }
        if (transparentStop) copy.SetAttributeValue("stop-opacity", "0");
        foreach (var node in source.Nodes())
        {
            switch (node)
            {
                case XElement child when child.Name.Namespace == Svg && Skipped.Contains(child.Name.LocalName):
                    break;
                case XElement child:
                    if (Copy(child, depth + 1, ref count) is not { } c) return null;
                    copy.Add(c);
                    break;
                case XText text when string.IsNullOrWhiteSpace(text.Value):
                    break;
                default:
                    return null; // text, CDATA: an icon has no words
            }
        }
        return copy;
    }

    private static bool Value(string name, string value)
    {
        if (value.Length > 4000 || !SafeChars().IsMatch(value)) return false;
        if (name == "id") return Id().IsMatch(value);
        var v = value.Trim();
        if (v.Contains("url(", StringComparison.OrdinalIgnoreCase)) return Paint.Contains(name) && LocalUrl().IsMatch(v);
        if (Colours.Contains(name)) return (v == "none" && Paint.Contains(name)) || Colour(v);
        return true;
    }

    /// <summary>Hex, rgb() and the named colours.</summary>
    private static bool Colour(string value) =>
        Hex().IsMatch(value) || Rgb().IsMatch(value) || NamedColours.Contains(value.ToLowerInvariant());

    private static bool Dangerous(string name, string value) =>
        name.StartsWith("on", StringComparison.OrdinalIgnoreCase)
        || name.Equals("href", StringComparison.OrdinalIgnoreCase) || name.Equals("src", StringComparison.OrdinalIgnoreCase)
        || name.Equals("style", StringComparison.OrdinalIgnoreCase)
        || value.Contains("url(", StringComparison.OrdinalIgnoreCase) || value.Contains("javascript:", StringComparison.OrdinalIgnoreCase);

    private static bool Canvas(string? viewBox) =>
        viewBox is not null && Numbers().Split(viewBox.Trim()) is var parts && parts.Length == 4
            && parts.Select(p => double.TryParse(p, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : double.NaN)
                .SequenceEqual([0d, 0d, 64d, 64d]);

    /// <summary>Numbers, colours, ids, path data and transform functions: no quotes, colons, slashes, semicolons or markup.</summary>
    [GeneratedRegex(@"^[A-Za-z0-9#.,%()\s+\-_]*$")]
    private static partial Regex SafeChars();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_.\-]{0,63}$")]
    private static partial Regex Id();

    [GeneratedRegex(@"^url\(#[A-Za-z_][A-Za-z0-9_.\-]{0,63}\)$")]
    private static partial Regex LocalUrl();

    [GeneratedRegex(@"[\s,]+")]
    private static partial Regex Numbers();

    [GeneratedRegex(@"^#([0-9A-Fa-f]{3}|[0-9A-Fa-f]{6})$")]
    private static partial Regex Hex();

    [GeneratedRegex(@"^rgba?\(\s*\d{1,3}(\.\d+)?%?\s*,\s*\d{1,3}(\.\d+)?%?\s*,\s*\d{1,3}(\.\d+)?%?\s*(,\s*(0|1|0?\.\d+|\d{1,3}%)\s*)?\)$")]
    private static partial Regex Rgb();
}
