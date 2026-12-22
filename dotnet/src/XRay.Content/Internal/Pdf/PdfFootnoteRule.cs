using System.Linq;
using XRay.Content.Core;
using XRay.Content.Internal.PdfOxide;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// The rule a page draws above its footnote and the boxes of its images, read from the page's content stream. Ports
/// <c>document/pagination_separators.rs</c> and <c>document/image_placements.rs</c> of <c>xberg-native-pdf</c>.
/// </summary>
/// <remarks>
/// Only a filled rectangle inside <c>/Artifact</c> with <c>/Type /Pagination</c> and <c>/Attached [/Bottom]</c> counts.
/// A stream with an operator outside the basic set, unbalanced state, or a form proves nothing.
/// </remarks>
internal sealed record PdfFootnoteRule(OxRect Rule, List<OxRect> Images)
{
    private const int MAX_CONTENT_BYTES = 1024 * 1024;
    private const int MAX_OPERATORS = 8192;
    private const int MAX_IMAGES = 4096;
    private const float MIN_WIDTH = 24.0f;
    private const float MAX_HEIGHT = 2.0f;
    private const float BOTTOM_PAGE_FRACTION = 0.15f;

    /// <summary>The operators and their operand counts (<c>strict_operands</c>).</summary>
    private static readonly Dictionary<string, int> Arity = Build(
        (0, "q Q BT ET T* EMC h S s f F f* B B* b b* n W W*"), (1, "Tr Tj ' TJ Tc Tw Tz TL Ts w M i g G j J gs Do BMC ri"),
        (2, "Tf Td TD m l d BDC"), (3, "\" rg RG"), (4, "v y re k K"), (6, "Tm cm c"));

    private static Dictionary<string, int> Build(params (int Count, string Names)[] groups) =>
        groups.SelectMany(g => g.Names.Split(' ').Select(name => (name, g.Count))).ToDictionary(p => p.name, p => p.Count);

    /// <summary>The page's one bottom rule, or null when there is none, or more than one, or the page is turned.</summary>
    public static PdfFootnoteRule? Of(PdfDocument pdf, int page)
    {
        var view = PdfPageView.Of(pdf, page);
        if (view.Rotation != 0 || pdf.Resolve(pdf.Pages[page].Get("Contents")) is not PdfStream) return null;
        byte[] content = pdf.GetPageContent(page);
        if (content.Length is 0 or > MAX_CONTENT_BYTES || content.AsSpan().IndexOf("/Attached"u8) < 0) return null;
        var xobjects = pdf.Resolve(pdf.Resolve(pdf.Pages[page].Get("Resources")).AsDict()?.Get("XObject")).AsDict();
        if (Read(pdf, content, xobjects) is not ([var rule], var images)) return null;

        float limit = view.Bottom + (view.Top - view.Bottom) * BOTTOM_PAGE_FRACTION;
        return rule.X >= view.Left && rule.X + rule.Width <= view.Right && rule.Y >= view.Bottom && rule.Y + rule.Height <= limit
            ? new PdfFootnoteRule(rule, images) : null;
    }

    private static (List<OxRect> Rules, List<OxRect> Images)? Read(PdfDocument pdf, byte[] content, PdfDict? xobjects)
    {
        var rules = new List<OxRect>();
        var images = new List<OxRect>();
        var states = new Stack<(OxMatrix Ctm, bool Clipped)>();
        var marked = new Stack<(bool Bottom, bool Optional)>();
        var ctm = OxMatrix.Identity;
        bool clipped = false;
        int pathOperators = 0;
        (float X, float Y, float Width, float Height)? rectangle = null;

        var lexer = new PdfLexer(content, 0, null);
        var operands = new List<PdfObject>();
        for (int count = 0; ;)
        {
            lexer.SkipWhitespace();
            if (lexer.Pos >= lexer.Length) break;
            byte first = lexer.Buffer[lexer.Pos];
            if (first is (byte)'<' or (byte)'(' or (byte)'[' or (byte)'/' or (byte)'+' or (byte)'-' or (byte)'.' or (>= (byte)'0' and <= (byte)'9'))
            {
                int before = lexer.Pos;
                operands.Add(lexer.ParseObject());
                if (lexer.Pos == before || operands.Count > 6) return null;
                continue;
            }
            Cancel.Every(count, 0xFF);
            string? op = lexer.ReadToken();
            if (op is null || ++count > MAX_OPERATORS || !Arity.TryGetValue(op, out int arity) || arity != operands.Count) return null;
            float N(int i) => (float)(operands[i].AsNumber() ?? double.NaN);

            switch (op)
            {
                case "q": states.Push((ctm, clipped)); break;
                case "Q":
                    if (states.Count == 0) return null;
                    (ctm, clipped) = states.Pop();
                    break;
                case "cm":
                    ctm = new OxMatrix(N(0), N(1), N(2), N(3), N(4), N(5)).Multiply(ctm);
                    if (!float.IsFinite(ctm.A + ctm.B + ctm.C + ctm.D + ctm.E + ctm.F)) return null;
                    break;
                case "BMC" or "BDC":
                    var parent = marked.Count > 0 ? marked.Peek() : default;
                    string? tag = (operands[0] as PdfName)?.Value;
                    marked.Push((tag == "Artifact" ? op == "BDC" && AttachedToBottom(operands[1] as PdfDict) : parent.Bottom,
                        parent.Optional || tag == "OC"));
                    rectangle = null;
                    break;
                case "EMC":
                    if (!marked.TryPop(out _)) return null;
                    rectangle = null;
                    break;
                case "W" or "W*": clipped = true; break;
                case "Tr":
                    if (N(0) is >= 4 and <= 7) return null;
                    break;
                case "re":
                    rectangle = pathOperators++ == 0 && marked.Count > 0 && marked.Peek() is { Bottom: true, Optional: false }
                        ? (N(0), N(1), N(2), N(3)) : null;
                    break;
                case "m" or "l" or "c" or "v" or "y" or "h": pathOperators++; break;
                case "f" or "F" or "f*":
                    if (rectangle is { } r && pathOperators == 1 && !clipped && Transformed(ctm, r) is { } rule) rules.Add(rule);
                    pathOperators = 0;
                    rectangle = null;
                    break;
                case "S" or "s" or "B" or "B*" or "b" or "b*" or "n":
                    pathOperators = 0;
                    rectangle = null;
                    break;
                case "Do":
                    if (operands[0] is not PdfName name || images.Count == MAX_IMAGES
                        || pdf.Resolve(xobjects?.Get(name.Value)) is not PdfStream stream
                        || (pdf.Resolve(stream.Dict.Get("Subtype")) as PdfName)?.Value != "Image") return null;
                    images.Add(UnitSquare(ctm));
                    break;
            }
            operands.Clear();
        }
        return operands.Count == 0 && states.Count == 0 && marked.Count == 0 ? (rules, images) : null;
    }

    private static bool AttachedToBottom(PdfDict? properties) =>
        (properties?.Get("Type") as PdfName)?.Value == "Pagination"
        && properties!.Get("Attached") is PdfArray { Items: [PdfName { Value: "Bottom" }] };

    private static OxRect? Transformed(in OxMatrix ctm, (float X, float Y, float Width, float Height) r)
    {
        if (ctm.B != 0f || ctm.C != 0f) return null;
        var origin = ctm.TransformPoint(r.X, r.Y);
        float width = r.Width * ctm.A, height = r.Height * ctm.D;
        return width >= MIN_WIDTH && height is > 0f and <= MAX_HEIGHT ? new OxRect(origin.X, origin.Y, width, height) : null;
    }

    private static OxRect UnitSquare(in OxMatrix m)
    {
        float left = m.E + MathF.Min(0f, m.A) + MathF.Min(0f, m.C), right = m.E + MathF.Max(0f, m.A) + MathF.Max(0f, m.C);
        float bottom = m.F + MathF.Min(0f, m.B) + MathF.Min(0f, m.D), top = m.F + MathF.Max(0f, m.B) + MathF.Max(0f, m.D);
        return new OxRect(left, bottom, right - left, top - bottom);
    }
}
