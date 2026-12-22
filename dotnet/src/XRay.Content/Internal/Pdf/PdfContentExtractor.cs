// Content-stream interpreter: tracks the graphics/text state (ISO 32000-1 §8–9),
// executes text-showing operators (Tj/TJ/'/"), and emits positioned text spans.
// Approximates pdf_oxide's TextExtractor span output.
using System.Text;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Text;

namespace XRay.Content.Internal.Pdf;

public struct Matrix
{
    public double A, B, C, D, E, F;
    public Matrix(double a, double b, double c, double d, double e, double f) { A = a; B = b; C = c; D = d; E = e; F = f; }
    public static readonly Matrix Identity = new(1, 0, 0, 1, 0, 0);

    public (double x, double y) Transform(double x, double y) => (A * x + C * y + E, B * x + D * y + F);

    // Result applies `this` first, then `m`  (result = this · m).
    public Matrix Multiply(in Matrix m) => new(
        m.A * A + m.C * B,
        m.B * A + m.D * B,
        m.A * C + m.C * D,
        m.B * C + m.D * D,
        m.A * E + m.C * F + m.E,
        m.B * E + m.D * F + m.F);

    // Single-precision twins of the two above, for the path pipeline. pdf_oxide's graphics
    // state is `f32`, so it rounds after every product and every sum; folding the same
    // expression at double width and rounding once at the end lands a fraction of an ulp
    // away, and that drift survives into the table bounding boxes the corpus compares.
    public (double x, double y) TransformSingle(double x, double y)
    {
        float a = (float)A, b = (float)B, c = (float)C, d = (float)D, e = (float)E, f = (float)F;
        float fx = (float)x, fy = (float)y;
        return (a * fx + c * fy + e, b * fx + d * fy + f);
    }

    public Matrix MultiplySingle(in Matrix m)
    {
        float a = (float)A, b = (float)B, c = (float)C, d = (float)D, e = (float)E, f = (float)F;
        float ma = (float)m.A, mb = (float)m.B, mc = (float)m.C;
        float md = (float)m.D, me = (float)m.E, mf = (float)m.F;
        return new Matrix(
            a * ma + b * mc,
            a * mb + b * md,
            c * ma + d * mc,
            c * mb + d * md,
            e * ma + f * mc + me,
            e * mb + f * md + mf);
    }
}

public sealed class TextSpan
{
    public string Text = "";
    public double X, Y, Width, Height;
    public double FontSize;
    public bool IsBold;
    public bool IsItalic;
    public bool IsMonospace;

    /// <summary>The font's <c>/BaseFont</c> name. A change of it across a span boundary is a
    /// font-run transition, which producers frequently leave without an explicit space glyph.</summary>
    public string FontName = "";

    /// <summary>Text-matrix rotation in degrees; 0 for upright text.</summary>
    public double RotationDegrees;

    /// <summary>
    /// The Text Rise operator's shift (ISO 32000-1 §9.3.7 `Ts`) as a fraction of the font size.
    /// A producer that raises or lowers a run this way has said outright that it is a super- or
    /// subscript, whatever its size or characters.
    /// </summary>
    public double TextRiseRatio;

    /// <summary>Emission order within the page, used to break ties in a stable way.</summary>
    public int Sequence;

    // Geometry accessors mirroring pdf_oxide Rect (PDF coords: Y grows up).
    public double Left => X;
    public double Right => X + Width;
    public double Top => Y;      // pdf_oxide Rect::top() == y (lower edge); larger Y = higher on page
    public double Bottom => Y + Height;
}

public sealed class PdfContentExtractor
{
    private readonly PdfDocument _doc;
    private readonly List<TextSpan> _spans = new();

    private sealed class GState
    {
        public Matrix Ctm = Matrix.Identity;
        public double CharSpace, WordSpace;
        public double Hscale = 100.0;
        public double Leading;
        public double FontSize;
        public double Rise;
        public PdfFont? Font;
        public double LineWidth = 1.0;
        public int LineCap;
        public int LineJoin;
        public double StrokeAlpha = 1.0, FillAlpha = 1.0;
        public OxColor StrokeColor = OxColor.Black, FillColor = OxColor.Black;
        public bool Dashed;
        /// <summary>The box painting is confined to; null while nothing has clipped.</summary>
        public PathRect? Clip;
        public bool ClippedAway;
        // pdf_oxide's path extractor carries its own f32 graphics state, and rounding
        // the product after every concatenation is what makes `.23999999 3.125 cm cm`
        // land on exactly 0.75. Keeping it separate leaves the text CTM alone.
        public Matrix PathCtm = Matrix.Identity;
        public GState Clone() => (GState)MemberwiseClone();
    }

    private GState _gs = new();
    private readonly Stack<GState> _stack = new();
    private Matrix _tm = Matrix.Identity;
    private Matrix _tlm = Matrix.Identity;
    private readonly long _deadline;
    private readonly PdfFormBudget _forms = new();
    private PdfDict? _resources;
    /// <summary>The state stack's height at the running form's start: its `Q`s stop there.</summary>
    private int _stackFloor;

    // Show-op span buffer, mirroring pdf_oxide's TjBuffer (extractors/text.rs).
    // A whole TJ array — and consecutive Tj operators — accumulate into ONE
    // span; only large negative TJ offsets (< SpaceInsertionThreshold) split
    // it. Emitting one span per show-string scrambles kerned runs once spans
    // are sorted by position (senate-expenditures fixture).
    private sealed class TjBuffer
    {
        public StringBuilder Text = new();
        public double StartX, StartY;          // user-space origin at buffer start
        public double RiseRatio;               // Ts shift ÷ font size at buffer start
        public double AccumWidth;              // text-space width (incl. Tz)
        public double UserHScale;              // sqrt(a²+c²) of combined matrix
        public double EffFontSize;             // font_size * sqrt(b²+d²)
        public bool IsBold, IsItalic, IsMonospace;
        public string FontName = "";
        public bool HasRtl;
        public double RotationDegrees;         // atan2(b, a) of the combined matrix
    }

    private TjBuffer? _buf;

    // pdf_oxide TextExtractionConfig::default().space_insertion_threshold.
    private const double SpaceInsertionThreshold = -120.0;

    // Painted paths, in device space. Ruling-line table detection reads these; text
    // extraction ignores them, so collection costs one list append per painting operator.
    private readonly List<PdfPath> _paths = new();
    private List<PathOp> _currentOps = new();
    private (double X, double Y)? _subpathStart;

    /// <summary>Paths painted by the content processed so far (pdf_oxide `extract_paths`).</summary>
    public List<PdfPath> Paths => _paths;

    /// <summary>The deadline passed before the content ended, so what was read is only its start.</summary>
    public bool CutShort { get; private set; }

    public PdfContentExtractor(PdfDocument doc, long deadlineTicks) { _doc = doc; _deadline = deadlineTicks; }

    public List<TextSpan> Extract(byte[] content, PdfDict? resources)
    {
        Run(content, resources, 0);
        FlushBuffer();
        return _spans;
    }

    private void Run(byte[] content, PdfDict? resources, int depth)
    {
        if (depth > 12) return;
        _resources = resources;
        var fonts = LoadFonts(resources);
        var xobjects = _doc.Resolve(resources?.Get("XObject")).AsDict();

        var lex = new PdfLexer(content, 0, null);
        var operands = new List<PdfObject>();
        int operatorCount = 0;
        while (lex.Pos < lex.Length)
        {
            Cancel.Every(operatorCount++, 0xFF);
            if ((operatorCount & 0xFF) == 1 && DateTime.UtcNow.Ticks > _deadline) { CutShort = true; return; }
            lex.SkipWhitespace();
            if (lex.Pos >= lex.Length) break;
            byte b = lex.Buffer[lex.Pos];
            if (b == (byte)'<' || b == (byte)'(' || b == (byte)'[' || b == (byte)'/' ||
                b == (byte)'+' || b == (byte)'-' || b == (byte)'.' || (b >= (byte)'0' && b <= (byte)'9'))
            {
                int before = lex.Pos;
                operands.Add(lex.ParseObject());
                if (lex.Pos == before) lex.Pos++;
                if (operands.Count > 64) operands.RemoveRange(0, operands.Count - 32);
                continue;
            }
            string? op = lex.ReadToken();
            if (op == null) break;
            if (op == "BI") { SkipInlineImage(lex); operands.Clear(); continue; }
            try { Execute(op, operands, fonts, xobjects, depth); }
            catch (Exception) when (Cancel.NotCancelling) { /* keep going */ }
            operands.Clear();
        }
    }

    // Per-document font cache: resolved font dicts are reference-cached by
    // PdfDocument, so the same PdfDict instance recurs across pages. Parsing
    // a font (ToUnicode CMap, widths, encoding) is expensive; without this
    // cache large books re-parse every font on every page (bayesian/intel
    // fixtures tripped the 25s guard).
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<PdfDocument, Dictionary<PdfDict, PdfFont>> FontCaches = new();

    private Dictionary<string, PdfFont> LoadFonts(PdfDict? resources)
    {
        var map = new Dictionary<string, PdfFont>(StringComparer.Ordinal);
        var fontsDict = _doc.Resolve(resources?.Get("Font")).AsDict();
        if (fontsDict == null) return map;
        var cache = FontCaches.GetOrCreateValue(_doc);
        foreach (var kv in fontsDict.Map)
        {
            var fd = _doc.Resolve(kv.Value).AsDict();
            if (fd != null)
            {
                if (cache.TryGetValue(fd, out var cached)) { map[kv.Key] = cached; continue; }
                try
                {
                    var font = PdfFont.Load(fd, _doc);
                    cache[fd] = font;
                    map[kv.Key] = font;
                }
                catch (Exception) when (Cancel.NotCancelling) { }
            }
        }
        return map;
    }

    private static double Num(List<PdfObject> ops, int i) => i < ops.Count ? (ops[i].AsNumber() ?? 0) : 0;

    private static float NumF(List<PdfObject> ops, int i) => (float)Num(ops, i);

    private void Execute(string op, List<PdfObject> ops, Dictionary<string, PdfFont> fonts, PdfDict? xobjects, int depth)
    {
        switch (op)
        {
            case "q": _stack.Push(_gs.Clone()); break;
            case "Q": FlushBuffer(); if (_stack.Count > _stackFloor) _gs = _stack.Pop(); _pendingClip = null; break;
            case "cm":
                if (ops.Count >= 6)
                {
                    FlushBuffer();
                    var cmMatrix = new Matrix(Num(ops, 0), Num(ops, 1), Num(ops, 2), Num(ops, 3), Num(ops, 4), Num(ops, 5));
                    _gs.Ctm = cmMatrix.Multiply(_gs.Ctm);
                    _gs.PathCtm =
                        new Matrix(NumF(ops, 0), NumF(ops, 1), NumF(ops, 2), NumF(ops, 3), NumF(ops, 4), NumF(ops, 5))
                            .MultiplySingle(_gs.PathCtm);
                }
                break;
            case "BT": FlushBuffer(); _tm = Matrix.Identity; _tlm = Matrix.Identity; break;
            case "ET": FlushBuffer(); break;
            case "Td":
                if (ops.Count >= 2) { FlushBuffer(); _tlm = new Matrix(1, 0, 0, 1, Num(ops, 0), Num(ops, 1)).Multiply(_tlm); _tm = _tlm; }
                break;
            case "TD":
                if (ops.Count >= 2)
                {
                    FlushBuffer();
                    _gs.Leading = -Num(ops, 1);
                    _tlm = new Matrix(1, 0, 0, 1, Num(ops, 0), Num(ops, 1)).Multiply(_tlm); _tm = _tlm;
                }
                break;
            case "Tm":
                if (ops.Count >= 6) { FlushBuffer(); _tlm = new Matrix(Num(ops, 0), Num(ops, 1), Num(ops, 2), Num(ops, 3), Num(ops, 4), Num(ops, 5)); _tm = _tlm; }
                break;
            case "T*":
                FlushBuffer();
                _tlm = new Matrix(1, 0, 0, 1, 0, -_gs.Leading).Multiply(_tlm); _tm = _tlm;
                break;
            case "Tc": _gs.CharSpace = Num(ops, 0); break;
            case "Tw": _gs.WordSpace = Num(ops, 0); break;
            case "Tz": _gs.Hscale = Num(ops, 0); break;
            case "TL": _gs.Leading = Num(ops, 0); break;
            case "Ts": _gs.Rise = Num(ops, 0); break;
            case "Tf":
                FlushBuffer();
                if (ops.Count >= 2 && ops[0] is PdfName fn)
                {
                    fonts.TryGetValue(fn.Value, out var font);
                    _gs.Font = font;
                    _gs.FontSize = Num(ops, 1);
                }
                break;
            case "Tj":
                if (ops.Count >= 1 && ops[^1] is PdfString s) ShowText(s.Bytes);
                break;
            case "'":
                FlushBuffer();
                _tlm = new Matrix(1, 0, 0, 1, 0, -_gs.Leading).Multiply(_tlm); _tm = _tlm;
                if (ops.Count >= 1 && ops[^1] is PdfString s2) ShowText(s2.Bytes);
                break;
            case "\"":
                if (ops.Count >= 3)
                {
                    FlushBuffer();
                    _gs.WordSpace = Num(ops, 0);
                    _gs.CharSpace = Num(ops, 1);
                    _tlm = new Matrix(1, 0, 0, 1, 0, -_gs.Leading).Multiply(_tlm); _tm = _tlm;
                    if (ops[^1] is PdfString s3) ShowText(s3.Bytes);
                }
                break;
            case "TJ":
                FlushBuffer();
                if (ops.Count >= 1 && ops[^1] is PdfArray arr) ShowTextArray(arr);
                break;
            case "Do":
                FlushBuffer();
                if (ops.Count >= 1 && ops[0] is PdfName xn) DoXObject(xn.Value, xobjects, depth);
                break;

            // ── Path construction and painting (pdf_oxide `extractors::paths`) ────────
            case "w": _gs.LineWidth = (float)Num(ops, 0); break;
            case "j": _gs.LineJoin = (int)Num(ops, 0); break;
            case "gs": if (ops.Count >= 1 && ops[0] is PdfName state) ApplyExtGState(state.Value); break;
            case "W": case "W*":
                if (_currentOps.Count > 0) _pendingClip = PdfPath.ComputeBbox(_currentOps);
                break;
            // Device colours only, as document/paths.rs reads them for paths.
            case "G": _gs.StrokeColor = DeviceColor(ops, 1); break;
            case "g": _gs.FillColor = DeviceColor(ops, 1); break;
            case "RG": _gs.StrokeColor = DeviceColor(ops, 3); break;
            case "rg": _gs.FillColor = DeviceColor(ops, 3); break;
            case "K": _gs.StrokeColor = DeviceColor(ops, 4); break;
            case "k": _gs.FillColor = DeviceColor(ops, 4); break;
            case "d": _gs.Dashed = ops.Count > 0 && HasOpenDash(_doc.Resolve(ops[0]) as PdfArray); break;
            case "J": _gs.LineCap = (int)Num(ops, 0); break;
            // Path operands are read as f32 upstream, so round them here too: a
            // rectangle's far corner is `x + width` in single precision, and a double
            // sum rounded afterwards is not the same number.
            case "m": PathMoveTo(NumF(ops, 0), NumF(ops, 1)); break;
            case "l": PathLineTo(NumF(ops, 0), NumF(ops, 1)); break;
            case "c": PathCurveTo(NumF(ops, 0), NumF(ops, 1), NumF(ops, 2), NumF(ops, 3), NumF(ops, 4), NumF(ops, 5)); break;
            case "v": PathCurveToV(NumF(ops, 0), NumF(ops, 1), NumF(ops, 2), NumF(ops, 3)); break;
            case "y": PathCurveToY(NumF(ops, 0), NumF(ops, 1), NumF(ops, 2), NumF(ops, 3)); break;
            case "re": PathRectangle(NumF(ops, 0), NumF(ops, 1), NumF(ops, 2), NumF(ops, 3)); break;
            case "h": PathClose(); break;
            case "S": FinalizePath(stroke: true, fill: false); break;
            case "s": PathClose(); FinalizePath(stroke: true, fill: false); break;
            case "f": case "F": case "f*": FinalizePath(stroke: false, fill: true); break;
            case "b": PathClose(); FinalizePath(stroke: true, fill: true); break;
            case "B": case "B*": FinalizePath(stroke: true, fill: true); break;
            case "b*": PathClose(); FinalizePath(stroke: true, fill: true); break;
            case "n": EndPath(); break;
        }
    }

    // ── Path construction ────────────────────────────────────────────────────────
    // Points are CTM-transformed as they are recorded, matching pdf_oxide's
    // `PathExtractor`: the path list is device-space geometry with no matrix attached.

    // pdf_oxide's path pipeline is f32 end to end, and the edge coordinates a table's
    // bounding box is built from come straight out of it.
    private (double x, double y) TransformPath(double x, double y) =>
        _gs.PathCtm.TransformSingle(x, y);

    private static Matrix RoundToSingle(in Matrix m) =>
        new((float)m.A, (float)m.B, (float)m.C, (float)m.D, (float)m.E, (float)m.F);

    /// <summary>
    /// `line_width * Matrix::stroke_scale()` (pdf_oxide `content/graphics_state.rs:93`).
    /// The `w` operand is user-space while the recorded path is already CTM-transformed
    /// (§8.4.3.2), so it is scaled by sqrt(|det|) — the uniform-scale approximation
    /// renderers use — to keep the width and the bbox in one coordinate space. Computed in
    /// single precision because the rendered bbox this feeds is compared against a
    /// reference produced by an f32 pipeline, and a double-width residue here shows up as
    /// a one-ulp drift in every table bounding box on the page.
    /// </summary>
    private static double StrokeWidthOf(GState gs)
    {
        float a = (float)gs.PathCtm.A, b = (float)gs.PathCtm.B;
        float c = (float)gs.PathCtm.C, d = (float)gs.PathCtm.D;
        return (float)gs.LineWidth * MathF.Sqrt(MathF.Abs(a * d - b * c));
    }

    private void PathMoveTo(double x, double y)
    {
        var (tx, ty) = TransformPath(x, y);
        _currentOps.Add(PathOp.MoveTo(tx, ty));
        _pathCurrent = (tx, ty);
        _subpathStart = (tx, ty);
    }

    private void PathLineTo(double x, double y)
    {
        var (tx, ty) = TransformPath(x, y);
        _currentOps.Add(PathOp.LineTo(tx, ty));
        _pathCurrent = (tx, ty);
    }

    private void PathCurveTo(double x1, double y1, double x2, double y2, double x3, double y3)
    {
        var p1 = TransformPath(x1, y1);
        var p2 = TransformPath(x2, y2);
        var p3 = TransformPath(x3, y3);
        _currentOps.Add(PathOp.CurveTo(p1.x, p1.y, p2.x, p2.y, p3.x, p3.y));
        _pathCurrent = (p3.x, p3.y);
    }

    private void PathCurveToV(double x2, double y2, double x3, double y3)
    {
        var p1 = _pathCurrent ?? (0.0, 0.0);
        var p2 = TransformPath(x2, y2);
        var p3 = TransformPath(x3, y3);
        _currentOps.Add(PathOp.CurveTo(p1.Item1, p1.Item2, p2.x, p2.y, p3.x, p3.y));
        _pathCurrent = (p3.x, p3.y);
    }

    private void PathCurveToY(double x1, double y1, double x3, double y3)
    {
        var p1 = TransformPath(x1, y1);
        var p3 = TransformPath(x3, y3);
        _currentOps.Add(PathOp.CurveTo(p1.x, p1.y, p3.x, p3.y, p3.x, p3.y));
        _pathCurrent = (p3.x, p3.y);
    }

    private void PathRectangle(double x, double y, double w, double h)
    {
        float right = (float)x + (float)w, top = (float)y + (float)h;
        var p1 = TransformPath(x, y);
        var p2 = TransformPath(right, y);
        var p3 = TransformPath(right, top);
        var p4 = TransformPath(x, top);
        if (p1.y == p2.y && p2.x == p3.x && p3.y == p4.y && p4.x == p1.x)
        {
            _currentOps.Add(PathOp.Rect(p1.x, p1.y, (float)(p3.x - p1.x), (float)(p3.y - p1.y)));
        }
        else
        {
            // Turned or slanted: its two opposite corners do not describe it.
            _currentOps.Add(PathOp.MoveTo(p1.x, p1.y));
            _currentOps.Add(PathOp.LineTo(p2.x, p2.y));
            _currentOps.Add(PathOp.LineTo(p3.x, p3.y));
            _currentOps.Add(PathOp.LineTo(p4.x, p4.y));
            _currentOps.Add(PathOp.Close);
        }
        _pathCurrent = (p1.x, p1.y);
        _subpathStart = (p1.x, p1.y);
    }

    private void PathClose()
    {
        _currentOps.Add(PathOp.Close);
        if (_subpathStart is { } s) _pathCurrent = s;
    }

    private void EndPath()
    {
        CommitPendingClip();
        _currentOps.Clear();
        _pathCurrent = null;
        _subpathStart = null;
    }

    /// <summary>
    /// `W` marks the path under construction; the clip takes effect once that path is painted
    /// or ended (extractors/paths.rs, <c>commit_pending_clip</c>).
    /// </summary>
    private void CommitPendingClip()
    {
        if (_pendingClip is not { } clip) return;
        _pendingClip = null;
        if (_gs.ClippedAway) return;

        var next = _gs.Clip is { } existing ? ClipBox(existing, clip) : clip;
        _gs.ClippedAway = !(clip.Width > 0.0 && clip.Height > 0.0) || next is null;
        _gs.Clip = next;
    }

    /// <summary>The part of a box inside a clip, or null when none of it shows.</summary>
    private static PathRect? ClipBox(in PathRect box, in PathRect clip)
    {
        double x0 = Math.Max(box.Left, clip.Left), y0 = Math.Max(box.Top, clip.Top);
        double x1 = Math.Min(box.Right, clip.Right), y1 = Math.Min(box.Bottom, clip.Bottom);
        if (x1 < x0 || y1 < y0) return null;
        // A box with an extent that only touches the clip's edge shows nothing; a hairline has none to lose.
        if ((box.Width > 0.0 && x1 == x0) || (box.Height > 0.0 && y1 == y0)) return null;
        return new PathRect(x0, y0, x1 - x0, y1 - y0);
    }

    /// <summary>
    /// The opacities an extended graphics state sets. A rule stroked at opacity zero is not on
    /// the page (document/paths.rs, <c>apply_path_extgstate</c>).
    /// </summary>
    private void ApplyExtGState(string name)
    {
        var states = _doc.Resolve(_resources?.Get("ExtGState")).AsDict();
        if (_doc.Resolve(states?.Get(name)).AsDict() is not { } state) return;

        if (_doc.Resolve(state.Get("CA")).AsNumber() is { } stroke && !double.IsNaN(stroke))
            _gs.StrokeAlpha = Math.Clamp(stroke, 0.0, 1.0);
        if (_doc.Resolve(state.Get("ca")).AsNumber() is { } fill && !double.IsNaN(fill))
            _gs.FillAlpha = Math.Clamp(fill, 0.0, 1.0);
    }

    private static OxColor DeviceColor(List<PdfObject> ops, int components)
    {
        if (components == 1) return new OxColor((float)Num(ops, 0), (float)Num(ops, 0), (float)Num(ops, 0));
        if (components == 3) return new OxColor((float)Num(ops, 0), (float)Num(ops, 1), (float)Num(ops, 2));
        var (r, g, b) = OxTextExtractor.CmykToRgb(
            (float)Num(ops, 0), (float)Num(ops, 1), (float)Num(ops, 2), (float)Num(ops, 3));
        return new OxColor(r, g, b);
    }

    /// <summary>Whether a dash array leaves visible gaps (extractors/paths.rs, <c>visible_dash</c>).</summary>
    private static bool HasOpenDash(PdfArray? dash)
    {
        if (dash is null || dash.Items.Count == 0) return false;
        bool open = false, odd = dash.Items.Count % 2 == 1;
        for (int i = 0; i < dash.Items.Count; i++)
        {
            double length = dash.Items[i].AsNumber() ?? 0.0;
            if (!double.IsFinite(length) || length < 0.0) return false;
            if ((odd || i % 2 == 1) && length > 0.0) open = true;
        }
        return open;
    }

    private void FinalizePath(bool stroke, bool fill)
    {
        // Cap the collected set: a chart or map can paint tens of thousands of paths,
        // none of which is a table rule, and the detector is quadratic in edge count.
        if (_currentOps.Count == 0 || _gs.ClippedAway || _paths.Count >= MaxPaths)
        {
            EndPath();
            return;
        }

        bool stroked = stroke && _gs.StrokeAlpha > 0.0;
        var candidate = new PdfPath
        {
            Operations = _currentOps,
            Bbox = PdfPath.ComputeBbox(_currentOps),
            Stroked = stroked,
            Filled = fill && _gs.FillAlpha > 0.0,
            LineCap = stroked ? _gs.LineCap : 0,
            StrokeWidth = stroked ? StrokeWidthOf(_gs) : 0.0,
            StrokeColor = stroked ? _gs.StrokeColor : null,
            FillColor = fill && _gs.FillAlpha > 0.0 ? _gs.FillColor : null,
            Dashed = stroked && _gs.Dashed,
        };

        bool shows = true;
        if (_gs.Clip is { } clip)
        {
            var visible = ClipBox(candidate.Bbox, clip);
            if (visible is null && candidate.HasStroke)
                visible = ClipBox(candidate.RenderedBbox(), clip) ?? ClipBox(candidate.MiterReach(_gs.LineJoin), clip);
            shows = visible is not null;
            if (visible is { } box) candidate.Bbox = box;
        }

        // Only rules and boxes are ever consulted; glyph outlines and chart fills
        // would otherwise dominate the list on graphics-heavy pages. Rule candidates
        // are kept alongside primitives because the borderless-table gate counts
        // drawn rules over a slightly wider thickness band.
        if (shows && (candidate.IsTablePrimitive() || candidate.IsRuleCandidate())) _paths.Add(candidate);

        _currentOps = new List<PathOp>();
        EndPath();
    }

    private PathRect? _pendingClip;
    private const int MaxPaths = 20000;
    private (double, double)? _pathCurrent;

    // TJ array (pdf_oxide process_tj_array_tiebreaker): accumulate all strings
    // into one span; only offsets below SpaceInsertionThreshold split the span
    // (flush + synthetic space span, mirroring insert_space_as_span).
    private void ShowTextArray(PdfArray arr)
    {
        for (int i = 0; i < arr.Items.Count; i++)
        {
            var it = arr.Items[i];
            if (it is PdfString s) ShowText(s.Bytes);
            else if (it is PdfNumber n)
            {
                if (n.Value < SpaceInsertionThreshold)
                {
                    bool bufEndsWithSpace = _buf != null && _buf.Text.Length > 0
                        && char.IsWhiteSpace(_buf.Text[^1]);
                    FlushBuffer();
                    bool nextStartsWithSpace = i + 1 < arr.Items.Count
                        && arr.Items[i + 1] is PdfString ns && ns.Bytes.Length > 0
                        && (ns.Bytes[0] == 0x20 || ns.Bytes[0] == 0x09 || ns.Bytes[0] == 0x0A || ns.Bytes[0] == 0x0D);
                    if (!bufEndsWithSpace && !nextStartsWithSpace) InsertSpaceSpan();
                }
                // TJ adjustment: subtract n/1000 * fontSize * Tz from text position.
                double adj = -n.Value / 1000.0 * _gs.FontSize * (_gs.Hscale / 100.0);
                _tm = new Matrix(1, 0, 0, 1, adj, 0).Multiply(_tm);
            }
        }
    }

    /// <summary>Text-matrix rotation in degrees. Zero for the overwhelming majority of spans;
    /// a sideways table or caption carries 90/180/270.</summary>
    private static double RotationOf(in Matrix m)
    {
        double deg = Math.Atan2(m.B, m.A) * (180.0 / Math.PI);
        // Snap float noise around an upright matrix to exactly zero so the "is this page
        // rotated at all" gate is not tripped by rounding.
        return Math.Abs(deg) < 1e-6 ? 0.0 : deg;
    }

    // Synthetic space span for a large TJ offset (pdf_oxide insert_space_as_span).
    private void InsertSpaceSpan()
    {
        var combined = _tm.Multiply(_gs.Ctm);
        double effSize = _gs.FontSize * Math.Sqrt(combined.D * combined.D + combined.B * combined.B);
        double spaceAdvance = (250.0 * _gs.FontSize / 1000.0 + _gs.WordSpace) * (_gs.Hscale / 100.0);
        _spans.Add(new TextSpan
        {
            Text = " ",
            X = combined.E,
            Y = combined.F,
            Width = spaceAdvance,
            Height = effSize,
            FontSize = effSize,
            IsBold = false,
            IsItalic = _gs.Font?.IsItalic ?? false,
            IsMonospace = false,
            FontName = _gs.Font?.BaseFont ?? "",
            RotationDegrees = RotationOf(combined),
            Sequence = _spans.Count,
        });
    }

    private void StartBuffer()
    {
        var combined = _tm.Multiply(_gs.Ctm);
        _buf = new TjBuffer
        {
            StartX = combined.E,
            StartY = combined.F,
            EffFontSize = _gs.FontSize * Math.Sqrt(combined.D * combined.D + combined.B * combined.B),
            UserHScale = Math.Sqrt(combined.A * combined.A + combined.C * combined.C),
            RotationDegrees = RotationOf(combined),
            IsBold = _gs.Font?.IsBold ?? false,
            IsItalic = _gs.Font?.IsItalic ?? false,
            IsMonospace = _gs.Font?.IsMonospace ?? false,
            FontName = _gs.Font?.BaseFont ?? "",
            RiseRatio = _gs.FontSize != 0 ? _gs.Rise / _gs.FontSize : 0,
        };
    }

    private void FlushBuffer()
    {
        var b = _buf;
        _buf = null;
        if (b == null || b.Text.Length == 0) return;
        string text = b.Text.ToString();
        // RTL correction (pdf_oxide flush_tj_buffer): text within a buffer is
        // in visual LTR draw order; when it contains RTL characters and the
        // buffer advanced left-to-right, reverse to logical order.
        if (text.Length > 1 && b.HasRtl && b.AccumWidth > 0.0)
            text = PdfBidi.ReverseRtlKeepNumbers(text);
        _spans.Add(new TextSpan
        {
            Text = text,
            X = b.StartX,
            Y = b.StartY,
            Width = b.AccumWidth * b.UserHScale,
            Height = b.EffFontSize,
            FontSize = b.EffFontSize,
            IsBold = b.IsBold,
            IsItalic = b.IsItalic,
            IsMonospace = b.IsMonospace,
            FontName = b.FontName,
            RotationDegrees = b.RotationDegrees,
            TextRiseRatio = b.RiseRatio,
            Sequence = _spans.Count,
        });
    }

    private void ShowText(byte[] bytes)
    {
        var font = _gs.Font;
        double fontSize = _gs.FontSize;
        double hs = _gs.Hscale / 100.0;
        double fmA = font?.FontMatrixA ?? 0.001;

        if (_buf == null) StartBuffer();
        var buf = _buf!;

        var codes = font != null ? font.DecodeCodes(bytes) : DefaultCodes(bytes);
        foreach (int code in codes)
        {
            string u = font != null ? font.CharToUnicode(code) : ((code >= 32 && code < 127) ? ((char)code).ToString() : "");
            double w0 = (font?.GlyphWidth(code) ?? 500.0) * fmA; // text-space width (em fraction)
            double tx = (w0 * fontSize + _gs.CharSpace + (code == 32 ? _gs.WordSpace : 0)) * hs;

            // Filter control chars like pdf_oxide (skip NUL and C0 except tab/newline/cr).
            foreach (var ch in u)
            {
                if (ch == '\0' || (char.IsControl(ch) && ch != '\t' && ch != '\n' && ch != '\r')) continue;
                buf.Text.Append(ch);
                if (!buf.HasRtl && PdfBidi.IsRtlText(ch)) buf.HasRtl = true;
            }

            // Advance text matrix.
            _tm = new Matrix(1, 0, 0, 1, tx, 0).Multiply(_tm);
            buf.AccumWidth += tx;
        }
    }

    private static IEnumerable<int> DefaultCodes(byte[] bytes)
    {
        foreach (var b in bytes) yield return b;
    }

    private void DoXObject(string name, PdfDict? xobjects, int depth)
    {
        var xobj = _doc.Resolve(xobjects?.Get(name));
        if (xobj is not PdfStream st) return;
        if (_doc.Resolve(st.Dict.Get("Subtype")).AsName() != "Form") return;
        if (!_forms.TryEnter(st))
        {
            if (_forms.Spent) PdfFormBudget.NoteSpent();
            return;
        }
        // Save state, apply form Matrix, run form content with its resources.
        _stack.Push(_gs.Clone());
        // A Form XObject is path-isolated at both boundaries: pdf_oxide discards whatever
        // path construction is pending on the way in and on the way out
        // (`process_form_xobject_paths`, document/paths.rs). Without that, a form
        // that ends mid-path leaves its subpaths in the buffer, and the next `S` on the page emits
        // them as one path — a single primitive spanning the whole form, which bridges
        // unrelated ruling-line clusters and widens the table bounding boxes built from them.
        EndPath();
        var savedTm = _tm; var savedTlm = _tlm;
        var savedResources = _resources;
        int savedFloor = _stackFloor;
        _stackFloor = _stack.Count;
        if (_doc.Resolve(st.Dict.Get("Matrix")).AsArray() is PdfArray fm && fm.Items.Count >= 6)
        {
            var m = new Matrix(fm.Items[0].AsNumber() ?? 1, fm.Items[1].AsNumber() ?? 0,
                fm.Items[2].AsNumber() ?? 0, fm.Items[3].AsNumber() ?? 1,
                fm.Items[4].AsNumber() ?? 0, fm.Items[5].AsNumber() ?? 0);
            _gs.Ctm = m.Multiply(_gs.Ctm);
            _gs.PathCtm = RoundToSingle(m).MultiplySingle(_gs.PathCtm);
        }
        var formRes = _doc.Resolve(st.Dict.Get("Resources")).AsDict() ?? savedResources; // absent: the caller's
        try
        {
            byte[] content = _doc.DecodeStream(st);
            _forms.Charge(content);
            Run(content, formRes, depth + 1);
        }
        catch (Exception) when (Cancel.NotCancelling) { }
        finally { _forms.Leave(st); }
        EndPath();
        FlushBuffer();
        _resources = savedResources;
        while (_stack.Count > _stackFloor) _stack.Pop(); // the form's unclosed `q`s
        _stackFloor = savedFloor;
        if (_stack.Count > 0) _gs = _stack.Pop();
        _tm = savedTm; _tlm = savedTlm;
    }

    private void SkipInlineImage(PdfLexer lex)
    {
        // Skip until "EI" delimiter.
        while (lex.Pos + 1 < lex.Length)
        {
            if (lex.Buffer[lex.Pos] == (byte)'E' && lex.Buffer[lex.Pos + 1] == (byte)'I'
                && (lex.Pos + 2 >= lex.Length || lex.Buffer[lex.Pos + 2] <= 32))
            {
                lex.Pos += 2;
                return;
            }
            lex.Pos++;
        }
    }
}
