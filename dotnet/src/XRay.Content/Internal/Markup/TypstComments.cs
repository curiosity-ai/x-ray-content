using System.Globalization;
using System.Text;
using XRay.Content.Core;

namespace XRay.Content.Internal.Markup;

/// <summary>
/// Removes the comments of a Typst source (Rust <c>TypstExtractor::strip_comments</c>). Upstream parses the source
/// with the <c>typst-syntax</c> crate; this follows the same grammar only as far as telling where <c>//</c> and
/// <c>/*</c> are comments: not in a string, raw text, an escape or an address in prose.
/// </summary>
internal sealed class TypstComments
{
    private enum Mode
    {
        /// <summary>Text, up to an unmatched <c>]</c> when it is a content block.</summary>
        Markup,
        /// <summary>Up to the next <c>$</c>.</summary>
        Math,
        /// <summary>Code in parentheses or braces.</summary>
        Group,
        /// <summary>A <c>#let</c>, <c>#set</c> and the like: code up to the end of the line.</summary>
        Statement,
        /// <summary>A <c>#if</c>, <c>#for</c> or <c>#while</c>: code up to its last block.</summary>
        Conditional,
        /// <summary>After a name: field accesses, arguments and content blocks may follow it.</summary>
        Call,
    }

    private readonly string _source;
    private readonly StringBuilder _output;
    private readonly Stack<(Mode Mode, int Brackets)> _modes = new();
    private int _at, _copied;
    private bool _lineBlank = true;

    private TypstComments(string source)
    {
        _source = source;
        _output = new StringBuilder(source.Length);
    }

    public static string Strip(string source) =>
        source.Contains("//", StringComparison.Ordinal) || source.Contains("/*", StringComparison.Ordinal)
            ? new TypstComments(source).Run()
            : source;

    private string Run()
    {
        _modes.Push((Mode.Markup, 0));
        while (_at < _source.Length)
        {
            Cancel.ThrowIfRequested();
            if (SkipComment() || SkipLiteral()) continue;
            var (mode, _) = _modes.Peek();
            if (mode is Mode.Markup or Mode.Math) StepText(mode);
            else if (mode == Mode.Call) StepCall();
            else StepCode(mode);
        }
        Push(_source.Length);
        return _output.ToString();
    }

    private char Peek(int ahead = 0) => _at + ahead < _source.Length ? _source[_at + ahead] : '\0';

    private bool At(string text) => string.CompareOrdinal(_source, _at, text, 0, text.Length) == 0;

    private void Enter(Mode mode, int length)
    {
        _modes.Push((mode, 0));
        _at += length;
    }

    /// <summary>Leaves a construct. A conditional ends with its last block, unless an <c>else</c> follows.</summary>
    private void Leave(bool block)
    {
        _modes.Pop();
        if (!block || !_modes.TryPeek(out var outer) || outer.Mode != Mode.Conditional) return;
        int next = _at;
        while (next < _source.Length && _source[next] is ' ' or '\t') next++;
        if (string.CompareOrdinal(_source, next, "else", 0, 4) != 0) _modes.Pop();
    }

    private bool SkipComment()
    {
        int start = _at;
        bool line = At("//");
        if (!line && !At("/*")) return false;

        if (line)
        {
            int length = _source.AsSpan(start).IndexOfAny("\n\r\u000B\u000C\u0085\u2028\u2029");
            _at = length < 0 ? _source.Length : start + length;
        }
        else
        {
            int depth = 1;
            for (_at += 2; _at < _source.Length && depth > 0;)
            {
                Cancel.Every(_at, 0xFF);
                if (At("/*")) { depth++; _at += 2; }
                else if (At("*/")) { depth--; _at += 2; }
                else _at++;
            }
        }

        Push(start);
        if (line ? At("\r\n") : _output.Length > 0 && _output[^1] == ' ' && Peek() == ' ') _at++;
        DropCommentLine();
        _copied = _at;
        return true;
    }

    /// <summary>Appends the source up to <paramref name="end"/>, keeping track of whether its last line is blank.</summary>
    private void Push(int end)
    {
        var segment = _source.AsSpan(_copied, end - _copied);
        int newline = segment.LastIndexOf('\n');
        _lineBlank = newline >= 0 ? segment[(newline + 1)..].IsWhiteSpace() : _lineBlank && segment.IsWhiteSpace();
        _output.Append(segment);
    }

    /// <summary>
    /// When a comment had its line to itself, the line goes with it: a comment is not a blank line, so it must not
    /// end the paragraph around it.
    /// </summary>
    private void DropCommentLine()
    {
        if (!_lineBlank) return;
        int end = _at;
        while (end < _source.Length && _source[end] is ' ' or '\t') end++;
        if (end >= _source.Length || _source[end] != '\n') return;
        int start = _output.Length;
        while (start > 0 && _output[start - 1] is ' ' or '\t') start--;
        _output.Length = start;
        // The line break may end a statement, so it is still seen by the mode it was written in.
        while (_modes.Peek().Mode is Mode.Statement or Mode.Conditional or Mode.Call) _modes.Pop();
        _at = end + 1;
    }

    /// <summary>Raw text everywhere, strings in code and math, escapes and addresses in text.</summary>
    private bool SkipLiteral()
    {
        var mode = _modes.Peek().Mode;
        bool text = mode is Mode.Markup or Mode.Math;
        switch (Peek())
        {
            case '`' when mode is not (Mode.Math or Mode.Call):
                int ticks = _source.AsSpan(_at).IndexOfAnyExcept('`');
                if (ticks < 0) ticks = _source.Length - _at;
                if (ticks != 2)
                {
                    int close = _source.IndexOf(new string('`', ticks), _at + ticks, StringComparison.Ordinal);
                    _at = close < 0 ? _source.Length : close;
                }
                _at += Math.Min(ticks, _source.Length - _at);
                return true;
            case '"' when mode is not (Mode.Markup or Mode.Call):
                for (_at++; _at < _source.Length && _source[_at] != '"'; _at++)
                    if (_source[_at] == '\\') _at++;
                _at = Math.Min(_at + 1, _source.Length);
                return true;
            case '\\' when text:
                _at = Math.Min(_at + 2, _source.Length);
                return true;
            case 'h' when mode == Mode.Markup && (At("http://") || At("https://")):
                while (_at < _source.Length && !char.IsWhiteSpace(_source[_at]) && _source[_at] is not (']' or '"' or '<' or '>' or '`')) _at++;
                return true;
            default:
                return false;
        }
    }

    private void StepText(Mode mode)
    {
        char c = Peek();
        if (c == '#') { _at++; Embed(); }
        else if (c == '$')
        {
            if (mode == Mode.Math) _modes.Pop();
            else _modes.Push((Mode.Math, 0));
            _at++;
        }
        else if (mode == Mode.Markup && c is '[' or ']')
        {
            _at++;
            int brackets = _modes.Peek().Brackets;
            if (c == ']' && brackets == 0 && _modes.Count > 1) { Leave(block: true); return; }
            _modes.Pop();
            _modes.Push((mode, Math.Max(0, brackets + (c == '[' ? 1 : -1))));
        }
        else _at++;
    }

    /// <summary>What follows a <c>#</c> in text.</summary>
    private void Embed()
    {
        char c = Peek();
        if (c is '(' or '{') { Enter(Mode.Call, 0); Enter(Mode.Group, 1); return; }
        if (c == '[') { Enter(Mode.Markup, 1); return; }
        if (c == '"') { _modes.Push((Mode.Group, 0)); SkipLiteral(); _modes.Pop(); return; }
        if (c == '!' && _at == 1) { _at = _source.IndexOf('\n') is var end and >= 0 ? end : _source.Length; return; }
        switch (Identifier())
        {
            case "": break;
            case "let" or "set" or "show" or "import" or "include" or "return": Enter(Mode.Statement, 0); break;
            case "if" or "for" or "while": Enter(Mode.Conditional, 0); break;
            case "context":
                while (Peek() is ' ' or '\t') _at++;
                if (Identifier().Length != 0) Enter(Mode.Call, 0);
                break;
            default: Enter(Mode.Call, 0); break;
        }
    }

    private string Identifier()
    {
        int start = _at;
        if (!char.IsLetter(Peek()) && Peek() != '_') return "";
        while (_at < _source.Length && (char.IsLetterOrDigit(_source[_at]) || _source[_at] is '_' or '-'
            || char.GetUnicodeCategory(_source[_at]) == UnicodeCategory.NonSpacingMark)) _at++;
        return _source[start.._at];
    }

    private void StepCall()
    {
        char c = Peek();
        if (c == '(') Enter(Mode.Group, 1);
        else if (c == '[') Enter(Mode.Markup, 1);
        else if (c == '.' && (char.IsLetter(Peek(1)) || Peek(1) == '_')) { _at++; Identifier(); }
        else _modes.Pop();
    }

    private void StepCode(Mode mode)
    {
        char c = Peek();
        if (mode != Mode.Group && (c is '\n' or ')' or '}' or ']' || (c == '$' && _modes.Skip(1).First().Mode == Mode.Math)))
        {
            // The enclosing text or group reads the character that ended the statement.
            _modes.Pop();
            return;
        }
        if (mode != Mode.Group && c == ';') { _modes.Pop(); _at++; return; }
        switch (c)
        {
            case '(' or '{': Enter(Mode.Group, 1); break;
            case '[': Enter(Mode.Markup, 1); break;
            case '$': Enter(Mode.Math, 1); break;
            case ')' or '}': _at++; Leave(block: c == '}'); break;
            default: _at++; break;
        }
    }
}
