// The address-list grammar `mail_parser` applies to From/To/Cc/Bcc/Reply-To (RFC 5322 §3.4).
using System.Text;

namespace XRay.Content.Internal.Email;

/// <summary>A mailbox: its display name, if the header gives one, and its address.</summary>
internal readonly record struct Mailbox(string? Name, string? Address)
{
    /// <summary>
    /// The mailbox as a mail client writes it: <c>Name &lt;address&gt;</c>, the name quoted only
    /// where it would otherwise read as something else, and not repeated when it is the address.
    /// </summary>
    public override string ToString()
    {
        if (Name is null) return Address ?? "";
        if (Address is null) return Name;
        if (Name.Equals(Address, StringComparison.OrdinalIgnoreCase)) return Address;
        return Name.AsSpan().IndexOfAny(",;:<>\"") >= 0
            ? $"\"{Name.Replace("\"", "\\\"")}\" <{Address}>"
            : $"{Name} <{Address}>";
    }
}

/// <summary>
/// An address list. The header is taken apart before its encoded words are decoded: a comma inside
/// <c>=?utf-8?q?Doe=2C_John?=</c> belongs to the name and does not separate two recipients.
/// </summary>
internal sealed class AddressHeader
{
    internal static readonly AddressHeader Empty = new();

    private const int MaxUnclosedComments = 64;

    /// <summary>Every mailbox, those of a group included, in header order.</summary>
    public List<Mailbox> Mailboxes { get; } = new();

    /// <summary>The whole list as text, groups with their names.</summary>
    public string Display { get; private set; } = "";

    /// <summary>The address of each mailbox; the name stands in for one that has none.</summary>
    public List<string> Addresses()
    {
        var list = new List<string>();
        foreach (var m in Mailboxes)
            if ((m.Address ?? m.Name) is { Length: > 0 } a) list.Add(a);
        return list;
    }

    internal static AddressHeader Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Empty;

        var result = new AddressHeader();
        var shown = new List<string>();
        var text = new StringBuilder();      // words outside angle brackets and comments
        var comment = new StringBuilder();
        string? angle = null;
        string? group = null;
        int groupStart = 0;

        // What keeps a header full of openers linear: past a quote or bracket that has no end, no later
        // one has an end either. Past an unclosed comment one may, so those get a number of tries.
        bool quotesEnd = true, anglesEnd = true, mayBeGroup = true;
        int unclosedComments = 0;

        void Flush()
        {
            string words = Unquote(text.ToString());
            string note = Clean(comment.ToString());
            mayBeGroup = true;
            text.Clear();
            comment.Clear();
            string? address = angle?.Trim();
            angle = null;

            Mailbox box;
            if (address is { Length: > 0 }) box = new(NullIfEmpty(words) ?? NullIfEmpty(note), address);
            else if (words.Length == 0) return;
            else if (words.Contains('@') && !words.Contains(' ')) box = new(NullIfEmpty(note), words);
            else box = new(words, null);
            result.Mailboxes.Add(box);
            shown.Add(box.ToString());
        }

        void EndGroup()
        {
            if (group is null) return;
            string members = string.Join(", ", shown.Skip(groupStart));
            shown.RemoveRange(groupStart, shown.Count - groupStart);
            shown.Add(members.Length == 0 ? $"{group}:;" : $"{group}: {members};");
            group = null;
        }

        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            switch (c)
            {
                case '"':
                    {
                        // An unclosed quote is a stray character, not the start of the rest.
                        int end = quotesEnd ? QuotedEnd(raw, i) : -1;
                        if (end < 0) { quotesEnd = false; break; }
                        text.Append(raw, i, end - i + 1);
                        i = end;
                        break;
                    }
                case '(':
                    {
                        int end = unclosedComments < MaxUnclosedComments ? CommentEnd(raw, i) : -1;
                        if (end < 0) { unclosedComments++; text.Append(c); break; }
                        if (comment.Length > 0) comment.Append(' ');
                        comment.Append(raw, i + 1, end - i - 1);
                        text.Append(' ');
                        i = end;
                        break;
                    }
                case '<':
                    {
                        int end = anglesEnd ? raw.IndexOf('>', i + 1) : -1;
                        if (end < 0) { anglesEnd = false; text.Append(' '); break; }
                        angle ??= raw.Substring(i + 1, end - i - 1);
                        text.Append(' ');
                        i = end;
                        break;
                    }
                case ',':
                    Flush();
                    break;
                case ':' when mayBeGroup && group is null && angle is null && text.ToString() is var name
                              && name.Trim().Length > 0
                              && (mayBeGroup = !name.Contains('@') && !name.Contains("=?")):
                    group = Unquote(name);
                    text.Clear();
                    comment.Clear();
                    groupStart = shown.Count;
                    break;
                case ';':
                    Flush();
                    EndGroup();
                    break;
                default:
                    text.Append(c);
                    break;
            }
        }
        Flush();
        EndGroup();
        result.Display = string.Join(", ", shown);
        return result;
    }

    private static int QuotedEnd(string s, int open)
    {
        for (int i = open + 1; i < s.Length; i++)
        {
            if (s[i] == '\\') i++;
            else if (s[i] == '"') return i;
        }
        return -1;
    }

    private static int CommentEnd(string s, int open)
    {
        int depth = 0;
        for (int i = open; i < s.Length; i++)
        {
            if (s[i] == '\\') i++;
            else if (s[i] == '(') depth++;
            else if (s[i] == ')' && --depth == 0) return i;
        }
        return -1;
    }

    /// <summary>Take the quotes and backslashes out of a phrase and decode its encoded words.</summary>
    private static string Unquote(string phrase)
    {
        var sb = new StringBuilder(phrase.Length);
        bool quoted = false;
        for (int i = 0; i < phrase.Length; i++)
        {
            char c = phrase[i];
            if (c == '"') quoted = !quoted;
            else if (c == '\\' && quoted && i + 1 < phrase.Length) sb.Append(phrase[++i]);
            else sb.Append(c);
        }
        return Clean(sb.ToString());
    }

    private static string Clean(string s) =>
        string.Join(' ', HeaderDecoder.DecodeEncodedWords(s).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string? NullIfEmpty(string s) => s.Length == 0 ? null : s;
}
