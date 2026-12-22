namespace XRay.Content.Internal.Pdf;

/// <summary>
/// What reads as a heading, and which level it has.
/// Ported from <c>xberg/src/pdf/structure/classify.rs</c> and the heading predicates of
/// <c>pipeline.rs</c> (<c>names_a_section</c>, <c>is_bold_numbered_section_heading</c>,
/// <c>refine_existing_font_heading_tiers</c>).
/// </summary>
/// <remarks>
/// Not ported: the changelog version pairs (<c>split_combined_changelog_version_headings</c>,
/// <c>promote_changelog_version_headings</c>).
/// </remarks>
public static partial class PdfStructure
{
    private const int MAX_TITLE_WORD_COUNT = 12;
    private const int MIN_TABULAR_NUMERIC_TOKENS = 3;
    private const int TABULAR_NUMERIC_TOKEN_DIVISOR = 4;
    private const int MAX_NUMBERED_HEADING_LINES = 2;
    private const float BODY_SIZE_TOLERANCE_PT = 0.5f;
    private const float TITLE_SCALE_FONT_RATIO = 1.5f;
    private const int MIN_SECTION_KEYWORD_CHARS = 3;
    private const int MAX_SECTION_NUMBER_COMPONENT_DIGITS = 3;
    private const int MIN_TOP_LEVEL_NUMBERED_HEADINGS = 3;
    private const int TOP_LEVEL_SECTION_HEADING_LEVEL = 2;
    private const int MAX_OUTLINE_MARKER_CHARS = 5;
    private const int MAX_OUTLINE_HEADING_LINES = 3;
    private const float OUTLINE_HEADING_FONT_TOLERANCE = 0.5f;
    private const float WRAPPED_TITLE_MAX_PITCH_EM = 2.0f;
    private const int SECTION_LABEL_MAX_PART_NAME = 3;

    private static readonly string[] CAPTION_LABELS =
        { "table", "figure", "fig.", "fig", "chart", "exhibit", "plate", "scheme" };

    internal enum OutlineEnumerator { Roman, Letter }

    // ── what a line reads as ────────────────────────────────────────────────────

    internal static bool EndsWithSentencePeriod(string text)
    {
        var t = text.AsSpan().TrimEnd();
        return t.EndsWith(".") && !t.EndsWith("..");
    }

    private static bool StartsWithLowercaseOrContinuation(string text) =>
        text.Length > 0 && (char.IsLower(text[0])
            || FirstWhitespaceSeparatedWord(text).ToLowerInvariant()
                is "is" or "are" or "was" or "were" or "to" or "of" or "in" or "on" or "for" or "and" or "or"
                or "but" or "the" or "a" or "an" or "that" or "which" or "with");

    /// <summary>A bulleted line, or a long one shaped like a sentence, several sentences or a
    /// flattened table row.</summary>
    private static bool ReadsAsBodyContent(string text, int wordCount)
    {
        string trimmed = text.Trim();
        if (trimmed.Length > 0 && PdfListMarker.IsBulletGlyph(trimmed[0])) return true;
        if (IsSectionPattern(trimmed) || wordCount <= MAX_TITLE_WORD_COUNT) return false;
        if (EndsWithSentencePeriod(trimmed)) return true;

        bool afterSentence = false;
        int tokens = 0, numeric = 0;
        foreach (string token in Words(trimmed))
        {
            if (afterSentence && char.IsUpper(token[0])) return true;
            afterSentence = EndsWithSentencePeriod(token);
            tokens++;
            if (token.All(char.IsAsciiDigit)) numeric++;
        }
        return numeric >= MIN_TABULAR_NUMERIC_TOKENS && numeric * TABULAR_NUMERIC_TOKEN_DIVISOR >= tokens;
    }

    /// <summary>A large capitalised line may open with a word a sentence continues with
    /// (`The Rise of…`).</summary>
    private static bool IsTitleScaleCapitalizedOpener(string text, float fontSize, float bodyFontSize) =>
        bodyFontSize > 0f && fontSize >= bodyFontSize * TITLE_SCALE_FONT_RATIO
        && !EndsWithSentencePeriod(text) && TextStartsUppercase(text);

    private static bool IsBoldNumberedSectionHeading(
        string text, int wordCount, float fontSize, float bodyFontSize, bool clearsBoldFontGate)
    {
        string[] tokens = Words(text);
        return bodyFontSize > 0f
            && fontSize > bodyFontSize + BODY_SIZE_TOLERANCE_PT
            && StartsWithSectionNumber(text)
            && tokens.Length > 1 && IsSectionShapedNumber(tokens[0]) && char.IsUpper(tokens[1][0])
            && (clearsBoldFontGate || (IsNumberedSectionHeading(text) && InferSectionLevel(text) >= 3))
            && text[^1] is not ('.' or ',' or ';' or ':')
            && !ReadsAsBodyContent(text, wordCount)
            && !IsSeparatorText(text) && !LooksLikeFigureLabel(text);
    }

    /// <summary>`3.1.` is a section number; `2026`, `0.45` and `03` are not.</summary>
    private static bool IsSectionShapedNumber(string token)
    {
        string number = token.TrimEnd('.', ')');
        if (!number.All(c => char.IsAsciiDigit(c) || c == '.')) return true;
        return number.Length > 0 && Array.TrueForAll(number.Split('.'), part =>
            part.Length is >= 1 and <= MAX_SECTION_NUMBER_COMPONENT_DIGITS && !(part.Length > 1 && part[0] == '0'));
    }

    /// <summary>A heading has words or is a section label (`§ 12.3(a)`); a caption, a piece of a
    /// formula and the entries of a matrix are none.</summary>
    private static bool NamesASection(string text) =>
        (text.Any(char.IsLetter) || IsSignLedSectionLabel(text))
        && !OpensWithCaptionLabel(text) && !ReadsAsMathFragment(text) && !IsMatrixFragment(text);

    internal static bool IsLetterlessSectionLabel(string text) =>
        !text.Any(char.IsLetter) && IsSignLedSectionLabel(text);

    private static bool IsSignLedSectionLabel(string text)
    {
        if (text.Length == 0 || text[0] is not ('§' or '¶')) return false;
        int at = 0;
        while (at < text.Length && text[at] is '§' or '¶') at++;
        SkipSpaces();
        if (!SkipOperand()) return false;
        while (true)
        {
            SkipSpaces();
            if (at == text.Length) return true;
            if (text[at] is not ('-' or '\u2013' or '\u2014' or ',' or '/')) return false;
            at++;
            SkipSpaces();
            if (!SkipOperand()) return false;
        }

        void SkipSpaces() { while (at < text.Length && char.IsWhiteSpace(text[at])) at++; }
        void SkipDigits() { while (at < text.Length && char.IsAsciiDigit(text[at])) at++; }
        bool DigitAt(int i) => i < text.Length && char.IsAsciiDigit(text[i]);
        bool SkipOperand()
        {
            if (!DigitAt(at)) return false;
            SkipDigits();
            while (at < text.Length && text[at] is '.' or ':' && DigitAt(at + 1)) { at++; SkipDigits(); }
            if (at < text.Length && text[at] == '.') at++;
            while (true)
            {
                int open = at;
                while (open < text.Length && char.IsWhiteSpace(text[open])) open++;
                if (open >= text.Length || text[open] != '(') return true;
                int close = text.IndexOf(')', open);
                if (close < 0 || close - open - 1 is < 1 or > SECTION_LABEL_MAX_PART_NAME
                    || !text.AsSpan(open + 1, close - open - 1).ToString().All(char.IsAsciiLetterOrDigit))
                    return false;
                at = close + 1;
            }
        }
    }

    private static bool OpensWithCaptionLabel(string text)
    {
        string lower = text.TrimStart().ToLowerInvariant();
        foreach (string label in CAPTION_LABELS)
        {
            if (!lower.StartsWith(label, StringComparison.Ordinal)) continue;
            string rest = lower[label.Length..].TrimStart();
            if (rest.Length > 0 && char.IsAsciiDigit(rest[0]) && CaptionNumberEndsLabel(rest)) return true;
        }
        return false;
    }

    private static bool CaptionNumberEndsLabel(string rest)
    {
        int at = 0;
        while (at < rest.Length && char.IsAsciiDigit(rest[at])) at++;
        while (at + 1 < rest.Length && rest[at] == '.' && char.IsAsciiDigit(rest[at + 1]))
        {
            at++;
            while (at < rest.Length && char.IsAsciiDigit(rest[at])) at++;
        }
        if (at < rest.Length && char.IsLetter(rest[at]) && !(at + 1 < rest.Length && char.IsLetter(rest[at + 1]))) at++;
        string tail = rest[at..].TrimStart();
        return tail.Length == 0 || tail[0] is '\u2014' or '\u2013' or ':' or '.' or '-';
    }

    internal static bool IsMatrixFragment(string text)
    {
        string[] tokens = Words(text);
        return tokens.Length is 2 or 3 && Array.TrueForAll(tokens, t => t.Length == 1 && char.IsAsciiLetterUpper(t[0]));
    }

    internal static bool IsMathOperator(char c) =>
        c is '+' or '<' or '=' or '>' or '\u00B1' or '\u00D7' or '\u00F7'
            or (>= '\u2200' and <= '\u22FF') or (>= '\u2A00' and <= '\u2AFF');

    private static bool IsMathCharacter(char c) =>
        c is '\u2200' or '\u2203' or '\u2208' or '\u2209' or '\u2282' or '\u2283' or '\u222A' or '\u2229'
            or '\u2211' or '\u222B' or '\u220F' or '\u2202' or '\u2207' or '\u2264' or '\u2265' or '\u2260'
            or '\u2248' or '\u00B1' or '\u221E' or '\u221A' or '\u2192' or '\u2190' or '\u2194' or '\u21D2'
            or '\u21D0' or '\u27E8' or '\u27E9' or '\u00D7' or '\u00F7' or '+' or '=' or '^'
            or '\u00B9' or '\u00B2' or '\u00B3' or (>= '\u2070' and <= '\u209F')
        || IsGreekLetter(c);

    private static bool IsGreekLetter(char c) =>
        c is (>= '\u0391' and <= '\u03A9') or (>= '\u03B1' and <= '\u03C9');

    /// <summary>
    /// Marks the paragraphs whose text reads as an equation of its own, whatever font sets it. Ports
    /// <c>classify_formula_paragraphs</c> (<c>pdf/structure/classify.rs</c>): a fragment, a legend or a
    /// row of numbers carries math characters without a relation that joins two operands.
    /// </summary>
    private static void ClassifyFormulaParagraphs(List<PdfParagraph> paragraphs)
    {
        const int maxWords = 30;
        foreach (var para in paragraphs)
        {
            if (para.IsFormula || para.HeadingLevel is not null || para.IsListItem || para.IsCodeBlock || para.IsPageFurniture)
                continue;
            string text = para.Text.Length > 0 ? para.Text
                : string.Join(" ", para.Lines.SelectMany(l => l.Segments).Select(s => s.Text));
            if (Words(text).Length <= maxWords && ReadsAsFormula(text)) para.IsFormula = true;
        }
    }

    internal static bool ReadsAsFormula(string text)
    {
        const int minMathCharacters = 3;
        const double minMathDensity = 0.15;
        if (text.Length == 0) return false;
        int math = text.Count(IsMathOperator);
        return (math >= minMathCharacters || (double)math / text.EnumerateRunes().Count() >= minMathDensity)
            && ReadsAsEquationStructure(text)
            && PdfInlineMath.RelationsJoinOperands(text)
            && !PdfInlineMath.RelationsSideBySide(text);
    }

    /// <summary>An equation holds only operands, function names and operators, so one ordinary
    /// lowercase word keeps the line prose.</summary>
    private static bool ReadsAsEquationStructure(string text)
    {
        int start = 0;
        for (int i = 0; i <= text.Length; i++)
        {
            if (i < text.Length && (char.IsLetterOrDigit(text[i]) || char.IsNumber(text[i]) || text[i] == '_'
                || char.IsSurrogate(text[i]))) continue;
            string word = text[start..i];
            start = i + 1;
            if (word.Count(char.IsLetter) > 2 && !word.Any(char.IsNumber) && word.Any(char.IsLower)
                && !PdfInlineMath.IsMathName(word)) return false;
        }
        return true;
    }

    private static bool ReadsAsMathFragment(string text)
    {
        text = text.Trim();
        int operators = 0, symbols = 0, visible = 0;
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c)) continue;
            visible++;
            if (IsMathOperator(c)) { operators++; symbols++; }
            else if (c is '(' or ')' or '[' or ']' or '{' or '}') symbols++;
        }
        if (operators == 0) return false;
        return IsMathOperator(text[0])
            || !Array.Exists(Words(text), w => w.Count(char.IsLetter) >= 2)
            || symbols * 2 >= visible;
    }

    // ── section numbers ─────────────────────────────────────────────────────────

    /// <summary>End, kind and depth of a number a line opens with: `IV.`, `3.2`.</summary>
    private static (int End, bool Roman, int Levels)? ScanBareEnumerator(string t)
    {
        int roman = 0;
        while (roman < t.Length && "IVXLCDM".Contains(t[roman])) roman++;
        if (roman > 0 && roman < t.Length && t[roman] is '.' or ' ' or ')' && IsValidRoman(t[..roman]))
            return (roman, true, 1);
        int levels = 0;
        int end = DottedNumberEnd(t, ref levels);
        return levels > 0 ? (end, false, levels) : null;
    }

    private static int DottedNumberEnd(string t, ref int levels)
    {
        int at = 0;
        while (at < t.Length && char.IsAsciiDigit(t[at]))
        {
            levels++;
            while (at < t.Length && char.IsAsciiDigit(t[at])) at++;
            if (at + 1 < t.Length && t[at] == '.' && char.IsAsciiDigit(t[at + 1])) at++;
            else break;
        }
        return at;
    }

    /// <summary>
    /// Whether a line is a numbered section heading: a bare number (`3.2 Results`, `IV. METHODS`,
    /// `3. RESULTS`), or a capitalised keyword with one (`Artikel 12`, `Appendix A Tables`). What
    /// follows a keyword's number has to open with a capital, or it is prose about the section;
    /// what follows a bare number must not be an operator, or it is a formula.
    /// </summary>
    internal static bool IsNumberedSectionHeading(string text)
    {
        string t = text.Trim();
        if (t.Length == 0) return false;
        if (ScanBareEnumerator(t) is { } number && !StartsWithMathOperator(t[number.End..]))
        {
            if (number.Roman || number.Levels >= 2) return true;
            string rest = t[number.End..];
            if (rest.Length > 0 && rest[0] is '.' or ')') rest = rest[1..];
            if (rest.Any(char.IsLetter) && rest.Where(char.IsLetter).All(char.IsUpper)) return true;
        }

        if (!char.IsUpper(t[0])) return false;
        int wordEnd = 0;
        while (wordEnd < t.Length && char.IsLetter(t[wordEnd])) wordEnd++;
        if (wordEnd < MIN_SECTION_KEYWORD_CHARS || wordEnd >= t.Length || !char.IsWhiteSpace(t[wordEnd])) return false;
        string operand = t[wordEnd..].TrimStart();
        if (SectionEnumeratorEnd(operand) is not { } end) return false;
        foreach (char c in operand.AsSpan(end))
            if (char.IsLetter(c)) return char.IsUpper(c);
        return true;
    }

    private static int? SectionEnumeratorEnd(string rest)
    {
        if (rest.Length == 0) return null;
        bool Terminated(int end) => end >= rest.Length || rest[end] is '.' or ')' or ' ';
        int levels = 0;
        int number = DottedNumberEnd(rest, ref levels);
        if (number > 0) return Terminated(number) ? number : null;
        int roman = 0;
        while (roman < rest.Length && "IVXLCDM".Contains(rest[roman])) roman++;
        if (roman > 0 && Terminated(roman) && IsValidRoman(rest[..roman])) return roman;
        return char.IsAsciiLetterUpper(rest[0]) && Terminated(1) ? 1 : null;
    }

    /// <summary>A line that is a term and an operator (`I = …`, `2 × …`).</summary>
    private static bool IsFormulaLine(string text)
    {
        string t = text.Trim();
        int? end = ScanBareEnumerator(t)?.End ?? (t.Length > 0 && char.IsUpper(t[0]) ? 1 : null);
        return end is { } at && StartsWithMathOperator(t[at..]);
    }

    private static bool StartsWithMathOperator(string rest)
    {
        var after = rest.AsSpan().TrimStart(".)");
        if (after.Length == 0) return false;
        char c = after[0];
        if (c is '/' or '*') return after.Length > 1 && !char.IsWhiteSpace(after[1]);
        if (char.IsWhiteSpace(c))
        {
            after = after.TrimStart();
            c = after.Length > 0 ? after[0] : ' ';
        }
        return (IsMathCharacter(c) && !IsGreekLetter(c)) || c is '<' or '>' or '\u2212';
    }

    /// <summary>How deep the section number a heading opens with goes: `2 Methods` is 1,
    /// `A.2.1 Proof` is 3. A number of more than three digits is a year or a quantity.</summary>
    internal static int? SectionNumberDepth(string text)
    {
        string t = text.Trim();
        bool letterLed = t.Length > 2 && char.IsAsciiLetterUpper(t[0]) && t[1] == '.' && char.IsAsciiDigit(t[2]);
        int at = letterLed ? 1 : 0, depth = letterLed ? 1 : 0;
        while (true)
        {
            if (depth > 0)
            {
                if (at + 1 < t.Length && t[at] == '.' && char.IsAsciiDigit(t[at + 1])) at++;
                else break;
            }
            int start = at;
            while (at < t.Length && char.IsAsciiDigit(t[at])) at++;
            if (at - start is < 1 or > MAX_SECTION_NUMBER_COMPONENT_DIGITS) return null;
            depth++;
        }
        if (at < t.Length && t[at] == '.') at++;
        if (at >= t.Length || !char.IsWhiteSpace(t[at])) return null;
        string title = t[at..].TrimStart();
        return title.Length > 0 && char.IsLetter(title[0]) ? depth : null;
    }

    internal static OutlineEnumerator? ParseOutlineEnumerator(string text)
    {
        text = text.TrimStart();
        int end = 0;
        while (end < text.Length && char.IsAsciiLetterUpper(text[end])) end++;
        if (end is 0 or > MAX_OUTLINE_MARKER_CHARS || end + 1 >= text.Length
            || text[end] is not ('.' or ')') || !char.IsWhiteSpace(text[end + 1])
            || !TextStartsUppercase(text[(end + 1)..]))
            return null;
        string marker = text[..end];
        if (end == 1 && marker is not ("I" or "V" or "X")) return OutlineEnumerator.Letter;
        return IsValidRoman(marker) ? OutlineEnumerator.Roman : null;
    }

    /// <summary>Whether every run with text is emphasised; the enumerator itself often is not.</summary>
    private static bool SegmentsAllEmphasized(IEnumerable<SegmentData> segments, Func<SegmentData, bool> isEmphasized)
    {
        bool any = false;
        foreach (var segment in segments)
        {
            string text = segment.Text.Trim();
            if (text.Length == 0 || IsOutlineMarkerOnly(text)) continue;
            if (!isEmphasized(segment)) return false;
            any = true;
        }
        return any;
    }

    private static bool IsOutlineMarkerOnly(string text) =>
        text.Length > 1 && text[^1] is '.' or ')'
        && ((text.Length == 2 && char.IsAsciiLetterUpper(text[0])) || IsValidRoman(text[..^1]));

    // ── document passes ─────────────────────────────────────────────────────────

    /// <summary>
    /// Give each distinct heading size its own level. Clustering decides what is a heading; its
    /// few clusters must not merge sizes the document keeps apart.
    /// </summary>
    private static void RefineExistingFontHeadingTiers(List<List<PdfParagraph>> allPages)
    {
        var sizes = new List<float>();
        foreach (float size in allPages.SelectMany(p => p)
                     .Where(p => p.HeadingLevel is not null && float.IsFinite(p.DominantFontSize) && p.DominantFontSize > 0f)
                     .Select(p => p.DominantFontSize).OrderByDescending(s => s))
            if (sizes.Count == 0 || sizes[^1] - size > SPARSE_FONT_TIER_TOLERANCE)
                sizes.Add(size);
        if (sizes.Count > MAX_MARKDOWN_HEADING_LEVEL) sizes.RemoveRange(MAX_MARKDOWN_HEADING_LEVEL, sizes.Count - MAX_MARKDOWN_HEADING_LEVEL);
        if (sizes.Count < 3) return;
        foreach (var paragraph in allPages.SelectMany(p => p))
        {
            if (paragraph.HeadingLevel is null || !float.IsFinite(paragraph.DominantFontSize) || paragraph.DominantFontSize <= 0f)
                continue;
            int tier = sizes.FindIndex(s => Math.Abs(s - paragraph.DominantFontSize) <= SPARSE_FONT_TIER_TOLERANCE);
            paragraph.HeadingLevel = (byte)(tier < 0 ? MAX_MARKDOWN_HEADING_LEVEL : tier + 1);
        }
    }

    /// <summary>When a document numbers its sections, the number's depth is the level.</summary>
    private static void LevelNumberedHeadingsByDepth(List<List<PdfParagraph>> allPages)
    {
        var headings = allPages.SelectMany(p => p).Where(p => p.HeadingLevel is not null)
            .Select(p => (Paragraph: p, Level: (int)p.HeadingLevel!.Value, Depth: SectionNumberDepth(ParagraphPlainText(p))))
            .ToList();
        int firstTopLevel = headings.FindIndex(h => h.Depth == 1);
        if (firstTopLevel < 0) return;
        var formerTopLevels = new int[7];
        foreach (var heading in headings)
            if (heading.Depth == 1) formerTopLevels[Math.Min(heading.Level, 6)]++;
        if (formerTopLevels.Sum() < MIN_TOP_LEVEL_NUMBERED_HEADINGS) return;
        int formerTopLevel = 1;
        for (int level = 2; level < formerTopLevels.Length; level++)
            if (formerTopLevels[level] > formerTopLevels[formerTopLevel]) formerTopLevel = level;

        for (int i = 0; i < headings.Count; i++)
        {
            var (paragraph, level, depth) = headings[i];
            if (depth is { } d) paragraph.HeadingLevel = (byte)Math.Min(d + 1, 6);
            else if (i > firstTopLevel && level == formerTopLevel)
                paragraph.HeadingLevel = TOP_LEVEL_SECTION_HEADING_LEVEL;
        }
    }

    /// <summary>In a document whose sections are roman numerals (or numbers), lettered lines set
    /// in italics or bold are the subsections: `A. Budgets` one level under `II. BACKGROUND`.</summary>
    private static void LevelOutlineEnumeratedHeadings(List<List<PdfParagraph>> allPages, float? bodyFontSize)
    {
        int roman = 0, numbered = 0;
        foreach (var paragraph in allPages.SelectMany(p => p))
        {
            if (paragraph.HeadingLevel is null || paragraph.IsPageFurniture) continue;
            string text = ParagraphPlainText(paragraph);
            if (ParseOutlineEnumerator(text) == OutlineEnumerator.Roman) roman++;
            else if (SectionNumberDepth(text) == 1) numbered++;
        }
        bool romanOutline = roman >= MIN_TOP_LEVEL_NUMBERED_HEADINGS && numbered < MIN_TOP_LEVEL_NUMBERED_HEADINGS;
        if (!romanOutline && numbered < MIN_TOP_LEVEL_NUMBERED_HEADINGS) return;

        int? sectionLevel = null;
        foreach (var paragraph in allPages.SelectMany(p => p))
        {
            if (paragraph.IsPageFurniture) continue;
            string text = ParagraphPlainText(paragraph);
            var enumerator = ParseOutlineEnumerator(text);
            if ((enumerator == OutlineEnumerator.Letter || (enumerator == OutlineEnumerator.Roman && romanOutline))
                && ReadsAsEmphasizedOutlineHeading(paragraph, text.Trim(), bodyFontSize))
            {
                paragraph.IsListItem = false;
                paragraph.HeadingLevel = TOP_LEVEL_SECTION_HEADING_LEVEL;
            }
            if (paragraph.HeadingLevel is not { } level) continue;
            if (enumerator == OutlineEnumerator.Roman && romanOutline)
            {
                paragraph.HeadingLevel = TOP_LEVEL_SECTION_HEADING_LEVEL;
                sectionLevel = TOP_LEVEL_SECTION_HEADING_LEVEL;
            }
            else if (enumerator == OutlineEnumerator.Letter && level >= TOP_LEVEL_SECTION_HEADING_LEVEL)
                paragraph.HeadingLevel = (byte)(sectionLevel is { } section
                    ? Math.Min(section + 1, MAX_MARKDOWN_HEADING_LEVEL)
                    : TOP_LEVEL_SECTION_HEADING_LEVEL);
            else if (SectionNumberDepth(text) is not null) sectionLevel = level;
            else if (level <= TOP_LEVEL_SECTION_HEADING_LEVEL) sectionLevel = null;
        }
    }

    private static bool ReadsAsEmphasizedOutlineHeading(PdfParagraph para, string text, float? bodyFontSize)
    {
        if (!para.IsListItem || para.HeadingLevel is not null || para.IsCodeBlock || para.IsFormula
            || para.Lines.Count > MAX_OUTLINE_HEADING_LINES || para.WordCount > MAX_HEADING_WORD_COUNT
            || (bodyFontSize is { } body && para.DominantFontSize < body - OUTLINE_HEADING_FONT_TOLERANCE))
            return false;
        var segments = para.Lines.SelectMany(l => l.Segments);
        return (SegmentsAllEmphasized(segments, s => s.IsItalic) || SegmentsAllEmphasized(segments, s => s.IsBold))
            && !EndsWithSentencePeriod(text) && !text.EndsWith(':');
    }

    private static bool LooksLikeTitleContinuation(PdfParagraph prev, PdfParagraph next)
    {
        string nextText = EffectiveText(next);
        if (LooksLikeStandaloneHeadingText(nextText)) return false;
        string prevText = EffectiveText(prev).TrimEnd();
        if (prevText.Length > 0 && prevText[^1] is '.' or '!' or '?' or ':') return false;
        int prevWords = WordCount(prevText), nextWords = WordCount(nextText);
        return (prevWords <= 4 && nextWords <= 4) || WrapsOntoNextLine(prev, next, prevWords + nextWords);
    }

    /// <summary>A title that runs over two lines: both short enough together, at a title's pitch.</summary>
    private static bool WrapsOntoNextLine(PdfParagraph prev, PdfParagraph next, int wordCount)
    {
        if (prev.Lines.Count == 0 || next.Lines.Count == 0) return false;
        float pitch = prev.Lines[^1].BaselineY - next.Lines[0].BaselineY;
        return wordCount <= MAX_HEADING_WORD_COUNT
            && pitch > 0f && pitch <= Math.Max(prev.DominantFontSize, 1f) * WRAPPED_TITLE_MAX_PITCH_EM;
    }

    private static bool LooksLikeStandaloneHeadingText(string text)
    {
        string[] words = text.Trim().Split(' ', 3);
        string first = words[0];
        string second = words.Length > 1 ? words[1] : "";
        // `4 percent of adults` is the rest of a title; `4 Results` is a heading.
        if (first.Length > 0 && char.IsAsciiDigit(first[0]))
            return !(first.All(char.IsAsciiDigit) && second.Length > 0 && char.IsLower(second[0]));
        if (first.Any(char.IsAsciiLetter) && first.Any(char.IsAsciiDigit)) return true;
        return second.Length > 0 && first.All(char.IsAsciiLetter) && char.IsAsciiDigit(second[0]);
    }
}
