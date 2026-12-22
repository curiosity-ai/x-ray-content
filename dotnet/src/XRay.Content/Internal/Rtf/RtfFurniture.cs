// Ported from crates/xberg/src/extractors/rtf/parser/formatting_extract.rs
// The running headers and footers. Upstream's pass also computes the spans of the body again, which nothing reads.

using System.Text;

namespace XRay.Content.Internal.Rtf;

/// <summary>Reads the text of the header and footer groups, which the text pass leaves out of the body.</summary>
internal sealed class RtfFurniture
{
    private readonly RtfScope _scope;
    private readonly List<string> _headers = new();
    private readonly List<string> _footers = new();
    private readonly StringBuilder _text = new();
    private List<string>? _target;
    private int _depth;

    private RtfFurniture(string content) => _scope = new RtfScope(content);

    /// <summary>The distinct headers and footers (left, right and first-page ones), in order of appearance.</summary>
    public static (List<string> Headers, List<string> Footers) Read(string content)
    {
        var pass = new RtfFurniture(content);
        pass.Parse(new CharCursor(content));
        pass.EndCapture();
        return (pass._headers, pass._footers);
    }

    private void Parse(CharCursor chars)
    {
        int c;
        for (int tick = 0; (c = chars.Next()) >= 0; tick++)
        {
            Cancel.Every(tick, 0xFFF);
            switch (c)
            {
                case '{':
                    _scope.Open();
                    break;
                case '}':
                    _scope.Close();
                    if (_scope.Depth < _depth) EndCapture();
                    break;
                case '\\':
                    ReadEscape(chars);
                    break;
                case '\n' or '\r':
                    break;
                case ' ' or '\t':
                    if (_text.Length > 0 && !char.IsWhiteSpace(_text[^1])) Append(" ");
                    break;
                default:
                    _scope.ExpectDestination = false;
                    if (_target is not null) Append(char.ConvertFromUtf32(c));
                    break;
            }
        }
    }

    private void ReadEscape(CharCursor chars)
    {
        int next = chars.Peek();
        if (next == '*')
        {
            chars.Next();
            _scope.IgnorablePending = true;
            return;
        }
        if (next is '\\' or '{' or '}' or '~' or '_' or '-' or '\'')
        {
            chars.Next();
            _scope.ExpectDestination = false;
            Append(next switch
            {
                '~' => "\u00A0",
                '_' => "\u2011",
                '-' => "",
                '\'' => _scope.ReadHexEscapes(chars) ?? "",
                _ => ((char)next).ToString(),
            });
            return;
        }

        var (word, parameter) = RtfEncoding.ParseRtfControlWord(chars);
        if (_scope.ExpectDestination || _scope.IgnorablePending)
        {
            bool skipped = _scope.IgnorablePending || word is "fldinst" or "pict" || RtfScope.IsSkippedDestination(word);
            _scope.ExpectDestination = _scope.IgnorablePending = false;
            if (skipped)
            {
                _scope.StartSkip();
                return;
            }
        }
        if (_scope.Apply(word, parameter) || _scope.Skipping) return;

        switch (word)
        {
            case "plain": _scope.Show(); break;
            case "u": Append(_scope.ReadUnicode(parameter, chars) ?? ""); break;
            case "par" or "line": Append("\n"); break;
            case "cell" or "nestcell": Append("\t"); break;
            case "row" or "nestrow":
                while (_text.Length > 0 && _text[^1] == '\t') _text.Length--;
                Append("\n");
                break;
            default:
                if (RtfScope.IsHeader(word)) StartCapture(_headers);
                else if (RtfScope.IsFooter(word)) StartCapture(_footers);
                else if (RtfScope.Literal(word) is { } literal) Append(literal);
                break;
        }
    }

    private void StartCapture(List<string> target)
    {
        EndCapture();
        _target = target;
        _depth = _scope.Depth;
    }

    private void EndCapture()
    {
        string text = _text.ToString().Trim();
        if (_target is not null && text.Length > 0 && !_target.Contains(text)) _target.Add(text);
        _text.Clear();
        _target = null;
        _depth = 0;
    }

    private void Append(string text)
    {
        if (_target is not null && !_scope.Skipping && !_scope.Hidden && !_scope.Deleted) _text.Append(text);
    }
}
