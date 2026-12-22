using System;
using System.Collections.Generic;
using System.Text;
using XRay.Content.Types;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// The last text pass over the assembled document: hyphens to ASCII, contextual ligatures,
/// ligature expansion and quote normalization, with each element's annotations moved along.
/// Ports <c>normalize_element_text</c> and <c>remap_repaired_annotations</c> from
/// <c>crates/xberg/src/pdf/structure/pipeline.rs</c> over the mapped repairs of
/// <c>text_repair.rs</c>.
/// </summary>
internal static class PdfElementText
{
    /// <summary>One replaced character, as UTF-8 byte ranges before and after the step.</summary>
    private readonly record struct Replacement(uint BeforeStart, uint BeforeEnd, uint AfterStart, uint AfterEnd);

    /// <summary>The text that replaces <c>text[index]</c>, or <c>null</c> to keep it.</summary>
    private delegate string? CharacterRepair(string text, int index);

    public static void Normalize(InternalElement element)
    {
        if (string.IsNullOrEmpty(element.Text)) return;
        bool isCode = element.Kind == ElementKind.Code;
        Apply(element, FinalizeHyphen);
        // Code keeps `!params` and `#comment`.
        if (!isCode) Apply(element, ContextualLigature);
        Apply(element, ExpandLigature);
        Apply(element, NormalizePunctuation);
        // The plain projection of an element with delimited math keeps in step.
        if (element.Attributes is { } attributes
            && attributes.TryGetValue(InternalElement.MarkdownPlainTextAttribute, out string? plain))
        {
            var projection = new InternalElement { Kind = element.Kind, Text = plain };
            Normalize(projection);
            attributes[InternalElement.MarkdownPlainTextAttribute] = projection.Text;
        }
    }

    private static void Apply(InternalElement element, CharacterRepair repair)
    {
        string text = element.Text;
        StringBuilder? result = null;
        List<Replacement>? replacements = null;
        bool track = element.Annotations.Count > 0;
        uint before = 0, after = 0;

        for (int i = 0; i < text.Length; i++)
        {
            uint length = Utf8Length(text, i);
            if (repair(text, i) is { } replacement)
            {
                result ??= new StringBuilder(text, 0, i, text.Length + 16);
                result.Append(replacement);
                uint newLength = (uint)Encoding.UTF8.GetByteCount(replacement);
                if (track)
                    (replacements ??= new List<Replacement>()).Add(new(before, before + length, after, after + newLength));
                after += newLength;
            }
            else
            {
                result?.Append(text[i]);
                after += length;
            }
            before += length;
        }

        if (result is null) return;
        element.Text = result.ToString();
        if (replacements is not null) Remap(element.Annotations, replacements);
    }

    /// <summary>The bytes this UTF-16 unit accounts for; a surrogate pair is counted on its first half.</summary>
    private static uint Utf8Length(string text, int index)
    {
        char c = text[index];
        if (c < 0x80) return 1;
        if (c < 0x800) return 2;
        if (char.IsHighSurrogate(c) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1])) return 4;
        return char.IsLowSurrogate(c) && index > 0 && char.IsHighSurrogate(text[index - 1]) ? 0u : 3u;
    }

    private static void Remap(List<TextAnnotation> annotations, List<Replacement> replacements)
    {
        foreach (var annotation in annotations)
        {
            annotation.Start = MapOffset(annotation.Start, replacements, isEnd: false);
            annotation.End = MapOffset(annotation.End, replacements, isEnd: true);
        }
        annotations.RemoveAll(a => a.Start >= a.End);
    }

    private static uint MapOffset(uint offset, List<Replacement> replacements, bool isEnd)
    {
        int low = 0, high = replacements.Count;
        while (low < high)
        {
            int middle = (low + high) / 2;
            if (replacements[middle].BeforeStart < offset) low = middle + 1;
            else high = middle;
        }
        if (low == 0) return offset;
        var last = replacements[low - 1];
        if (offset < last.BeforeEnd) return isEnd ? last.AfterEnd : last.AfterStart;
        return offset - last.BeforeEnd + last.AfterEnd;
    }

    /// <summary>U+2010 and U+2011 print as a hyphen (<c>finalize_hyphens</c>).</summary>
    private static string? FinalizeHyphen(string text, int i) => text[i] is '\u2010' or '\u2011' ? "-" : null;

    /// <summary>
    /// Characters a broken font map puts where a ligature was drawn
    /// (<c>repair_contextual_ligatures</c>). A colon or a capital M inside a word is not among
    /// them: <c>a:b</c> and <c>aMb</c> are ordinary identifiers, ratios and names.
    /// </summary>
    private static string? ContextualLigature(string text, int i)
    {
        char c = text[i];
        if (c is not ('!' or '"' or '#' or '*')) return null;
        char next = i + 1 < text.Length ? text[i + 1] : '\0';
        // Upstream reads the next UTF-8 byte alone, which takes the lead byte of a closing quote
        // for a letter and turns `Stop!”` into `Stopfi”`; the character itself is asked here.
        bool nextIsLetter = char.IsLetter(next);
        bool nextIsLower = next < 0x80 && char.IsLower(next);
        bool afterLetter = i > 0 && char.IsLetter(text[i - 1]);
        bool afterSpace = i == 0 || char.IsWhiteSpace(text[i - 1]);
        return c switch
        {
            '!' when afterLetter && next is 'a' or 'e' or 'i' or 'o' or 'u' or 'A' or 'E' or 'I' or 'O' or 'U' => "ff",
            '!' when afterLetter && nextIsLetter => "fi",
            '"' when afterLetter && nextIsLetter => "ffi",
            '#' when (afterLetter && nextIsLetter) || (afterSpace && nextIsLower) => "fi",
            '!' when afterSpace && nextIsLower => "fi",
            '*' when afterLetter && nextIsLetter => "tt",
            _ => null,
        };
    }

    /// <summary>
    /// A ligature code point becomes its letters. A space after it stays: only recognised (OCR)
    /// text breaks words there, and a native `staﬀ only` is two words (<c>expand_ligatures</c>).
    /// </summary>
    private static string? ExpandLigature(string text, int i) => text[i] switch
    {
        '\uFB00' => "ff",
        '\uFB01' => "fi",
        '\uFB02' => "fl",
        '\uFB03' => "ffi",
        '\uFB04' => "ffl",
        '\uFB05' or '\uFB06' => "st",
        _ => null,
    };

    private static string? NormalizePunctuation(string text, int i) => text[i] switch
    {
        '\u2018' or '\u2019' => "'",
        '\u201C' or '\u201D' => "\"",
        '\u2044' => "/",
        '\u2022' => "\u00B7",
        _ => null,
    };
}
