using System;
using System.Collections.Generic;
using XRay.Content.Core;
using XRay.Content.Internal.Pdf;

namespace XRay.Content.Internal.PdfOxide.Content;

/// <summary>
/// Where a page paints something that is not white: its filled and stroked paths and its images.
/// White text over none of it cannot be seen.
/// </summary>
/// <remarks>
/// Ports <c>crates/xberg-native-pdf/src/document/painted.rs</c>. Upstream audits the colours in
/// one walk and collects the paths in another; one walk does both here. The answer is
/// <c>null</c> (nothing may be dropped) whenever a colour cannot be told: a shading, a fill in
/// another colour space than the device and calibrated ones, a path painted under a colour set by
/// <c>sc</c>/<c>scn</c>, or a page past the limits below.
/// </remarks>
internal sealed class OxPaintedRegions
{
    private const int MAX_OPERATORS = 1_000_000;
    private const long MAX_FORM_BYTES = 64L * 1024 * 1024;
    private const int MAX_FORM_DEPTH = 16;

    private readonly PdfDocument _doc;
    private readonly List<OxRect> _regions = new();
    private readonly Dictionary<(int, int), List<OxOperator>> _formOperators = new();
    private readonly List<(int, int)> _openForms = new();
    private int _operators = MAX_OPERATORS;
    private long _formBytes = MAX_FORM_BYTES;

    private OxPaintedRegions(PdfDocument doc) => _doc = doc;

    /// <summary>What the page paints, or <c>null</c> when that cannot be decided.</summary>
    public static List<OxRect>? Read(PdfDocument doc, byte[] content, PdfObject? resources)
    {
        var reader = new OxPaintedRegions(doc);
        var operators = OxContentParser.ParseContentStream(content);
        return operators.Count < MAX_OPERATORS && reader.Walk(operators, Ox.Dict(doc, resources), new Paint())
            ? reader._regions
            : null;
    }

    /// <summary>The part of the graphics state that decides whether paint shows, and where.</summary>
    private struct Paint
    {
        public OxMatrix Ctm = OxMatrix.Identity;
        public float LineWidth = 1f;
        public bool FillIsWhite, StrokeIsWhite;
        /// <summary>Whether the colour was set by an operator that names it outright.</summary>
        public bool FillIsKnown = true, StrokeIsKnown = true;

        public Paint() { }
    }

    /// <summary>The device-space box of the path under construction.</summary>
    private struct Box
    {
        public float X0, Y0, X1, Y1;
        public bool Any;

        public void Add(in OxMatrix ctm, float x, float y)
        {
            var point = ctm.TransformPoint(x, y);
            (float px, float py) = (point.X, point.Y);
            if (!float.IsFinite(px) || !float.IsFinite(py)) return;
            (X0, Y0, X1, Y1) = Any
                ? (MathF.Min(X0, px), MathF.Min(Y0, py), MathF.Max(X1, px), MathF.Max(Y1, py))
                : (px, py, px, py);
            Any = true;
        }

        public void AddRectangle(in OxMatrix ctm, float x, float y, float width, float height)
        {
            Add(ctm, x, y);
            Add(ctm, x + width, y);
            Add(ctm, x, y + height);
            Add(ctm, x + width, y + height);
        }

        public readonly OxRect Outset(float by) => new(X0 - by, Y0 - by, X1 - X0 + 2 * by, Y1 - Y0 + 2 * by);
    }

    private bool Walk(List<OxOperator> operators, PdfDict? resources, Paint paint)
    {
        var xobjects = Ox.GetDict(_doc, resources, "XObject");
        var saved = new Stack<Paint>();
        var path = new Box();

        foreach (var op in operators)
        {
            Cancel.Every(_operators, 0xFFF);
            if (_operators-- <= 0) return false;

            switch (op)
            {
                case OxOperator.PaintShading: return false;

                case OxOperator.SaveState: saved.Push(paint); break;
                case OxOperator.RestoreState: if (saved.Count > 0) paint = saved.Pop(); break;
                case OxOperator.Cm m: paint.Ctm = new OxMatrix(m.A, m.B, m.C, m.D, m.E, m.F).Multiply(paint.Ctm); break;
                case OxOperator.SetLineWidth w: paint.LineWidth = w.Width; break;

                case OxOperator.SetFillRgb c:    (paint.FillIsKnown, paint.FillIsWhite) = (true, IsWhite(c.R, c.G, c.B)); break;
                case OxOperator.SetFillGray c:   (paint.FillIsKnown, paint.FillIsWhite) = (true, IsWhite(c.Gray, c.Gray, c.Gray)); break;
                case OxOperator.SetFillCmyk c:   (paint.FillIsKnown, paint.FillIsWhite) = (true, IsWhite(c.C, c.M, c.Y, c.K)); break;
                case OxOperator.SetStrokeRgb c:  (paint.StrokeIsKnown, paint.StrokeIsWhite) = (true, IsWhite(c.R, c.G, c.B)); break;
                case OxOperator.SetStrokeGray c: (paint.StrokeIsKnown, paint.StrokeIsWhite) = (true, IsWhite(c.Gray, c.Gray, c.Gray)); break;
                case OxOperator.SetStrokeCmyk c: (paint.StrokeIsKnown, paint.StrokeIsWhite) = (true, IsWhite(c.C, c.M, c.Y, c.K)); break;

                case OxOperator.SetFillColorSpace space:
                    if (space.Name is not ("DeviceGray" or "DeviceRGB" or "DeviceCMYK" or "CalGray" or "CalRGB")) return false;
                    paint.FillIsKnown = false;
                    break;
                case OxOperator.SetFillColor or OxOperator.SetFillColorN: paint.FillIsKnown = false; break;
                case OxOperator.SetStrokeColorSpace or OxOperator.SetStrokeColor or OxOperator.SetStrokeColorN:
                    paint.StrokeIsKnown = false;
                    break;

                case OxOperator.MoveTo p: path.Add(paint.Ctm, p.X, p.Y); break;
                case OxOperator.LineTo p: path.Add(paint.Ctm, p.X, p.Y); break;
                case OxOperator.CurveTo c:
                    path.Add(paint.Ctm, c.X1, c.Y1);
                    path.Add(paint.Ctm, c.X2, c.Y2);
                    path.Add(paint.Ctm, c.X3, c.Y3);
                    break;
                case OxOperator.CurveToV c: path.Add(paint.Ctm, c.X2, c.Y2); path.Add(paint.Ctm, c.X3, c.Y3); break;
                case OxOperator.CurveToY c: path.Add(paint.Ctm, c.X1, c.Y1); path.Add(paint.Ctm, c.X3, c.Y3); break;
                case OxOperator.Rectangle r: path.AddRectangle(paint.Ctm, r.X, r.Y, r.Width, r.Height); break;

                case OxOperator.Fill or OxOperator.FillEvenOdd:
                    if (!PaintPath(ref path, paint, fill: true, stroke: false)) return false;
                    break;
                case OxOperator.Stroke:
                    if (!PaintPath(ref path, paint, fill: false, stroke: true)) return false;
                    break;
                case OxOperator.FillStroke or OxOperator.FillStrokeEvenOdd
                    or OxOperator.CloseFillStroke or OxOperator.CloseFillStrokeEvenOdd:
                    if (!PaintPath(ref path, paint, fill: true, stroke: true)) return false;
                    break;
                case OxOperator.EndPath: path = default; break;

                case OxOperator.InlineImage: AddImage(paint.Ctm); break;
                case OxOperator.Do invoke:
                    if (Ox.RefOf(xobjects?.Get(invoke.Name)) is { } reference
                        && !PaintXObject(reference, resources, paint)) return false;
                    break;
            }
        }
        return true;
    }

    private bool PaintPath(ref Box path, in Paint paint, bool fill, bool stroke)
    {
        var box = path;
        path = default;
        if ((fill && !paint.FillIsKnown) || (stroke && !paint.StrokeIsKnown)) return false;

        bool strokeShows = stroke && !paint.StrokeIsWhite;
        if (!box.Any || !((fill && !paint.FillIsWhite) || strokeShows)) return true;

        float half = strokeShows ? MathF.Abs(paint.LineWidth) * paint.Ctm.StrokeScale() * 0.5f : 0f;
        _regions.Add(box.Outset(float.IsFinite(half) ? half : 0f));
        return true;
    }

    /// <summary>An image fills the unit square of its coordinate system.</summary>
    private void AddImage(in OxMatrix ctm)
    {
        var box = new Box();
        box.AddRectangle(ctm, 0f, 0f, 1f, 1f);
        if (box.Any) _regions.Add(box.Outset(0f));
    }

    private bool PaintXObject((int Number, int Generation) reference, PdfDict? resources, Paint paint)
    {
        // A form inside itself paints nothing new.
        if (_openForms.Contains(reference)) return true;
        if (_openForms.Count >= MAX_FORM_DEPTH) return false;
        if (_doc.LoadObject(reference.Number, reference.Generation) is not PdfStream stream) return false;

        string? subtype = Ox.GetName(_doc, stream.Dict, "Subtype");
        if (subtype == "Image") AddImage(paint.Ctm);
        if (subtype != "Form") return true;

        if (!_formOperators.TryGetValue(reference, out var operators))
        {
            byte[] data;
            try { data = PdfFilters.Decode(stream, _doc, _formBytes); }
            catch (Exception) when (Cancel.NotCancelling) { return false; }
            if ((_formBytes -= data.LongLength) < 0) return false;

            operators = OxContentParser.ParseContentStream(data);
            if (operators.Count >= MAX_OPERATORS) return false;
            _formOperators[reference] = operators;
        }

        if (Ox.Matrix6(_doc, stream.Dict.Get("Matrix")) is { } matrix) paint.Ctm = matrix.Multiply(paint.Ctm);
        _openForms.Add(reference);
        bool decided = Walk(operators, Ox.GetDict(_doc, stream.Dict, "Resources") ?? resources, paint);
        _openForms.RemoveAt(_openForms.Count - 1);
        return decided;
    }

    private static bool IsWhite(float r, float g, float b) =>
        r >= Text.OxTextExtractor.WhitePaintMin
        && g >= Text.OxTextExtractor.WhitePaintMin
        && b >= Text.OxTextExtractor.WhitePaintMin;

    private static bool IsWhite(float c, float m, float y, float k) =>
        IsWhite((1f - c) * (1f - k), (1f - m) * (1f - k), (1f - y) * (1f - k));
}
