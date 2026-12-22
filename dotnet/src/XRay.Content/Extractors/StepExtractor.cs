// Ported from Rust `crates/xberg/src/extractors/ifc.rs`.

using System.Globalization;
using XRay.Content.Core;
using XRay.Content.Internal.Cad;
using XRay.Content.Types;
using static XRay.Content.Internal.Geo.SummaryText;

namespace XRay.Content.Extractors;

/// <summary>
/// ISO 10303-21 exchange files: the header and how many entities of each type there are; of an IFC model the names of its
/// project, site, building, storeys, spaces and elements, its units and property sets; of a STEP model its products and
/// their assembly. Geometry is left out.
/// </summary>
public sealed class StepExtractor : IExtractor
{
    private const string Source = "ifc", OtherTypes = "(other)";
    private const int MaxEntities = 5_000_000, MaxStored = 500_000, MaxListed = 1000, MaxEntityTypes = 1000, MaxUnits = 64;
    private const int MaxRelatedPerSet = 10_000, MaxElementsNamed = 3;

    public IEnumerable<string> SupportedMimeTypes => [Mime.IfcMimeType, Mime.StepMimeType];

    public int Priority => 60;

    public InternalDocument Extract(ReadOnlySpan<byte> content, string mimeType, ExtractionConfig config)
    {
        long limit = (config.SecurityLimits ?? new SecurityLimits()).MaxContentSize;
        if (content.Length > limit)
            throw new InvalidDataException($"STEP/IFC file is {content.Length} bytes, above the {limit} byte content limit");
        var reader = new Part21Reader(content);
        if (reader.Next() is not { Kind: StepKind.Keyword, Text: "ISO-10303-21" } || reader.Next().Kind != StepKind.Semicolon)
            throw new InvalidDataException("Not an ISO 10303-21 file: expected an `ISO-10303-21;` start");

        var model = new Model();
        model.Read(ref reader);
        return model.Build(mimeType);
    }

    // ── parameters ────────────────────────────────────────────────────────

    private static string? Text(List<StepValue> values, int index) =>
        index < values.Count && values[index].Kind == StepKind.Text && Clip(values[index].Text) is { Length: > 0 } text ? text : null;

    private static string? Enum(List<StepValue> values, int index) =>
        index < values.Count && values[index].Kind == StepKind.Enum ? values[index].Text : null;

    /// <summary>The strings of a value or an untyped list; the reader bounds how deep lists nest.</summary>
    private static List<string> Strings(List<StepValue> values, int index)
    {
        var found = new List<string>();
        void Add(StepValue value)
        {
            if (value.Kind == StepKind.Text && Clip(value.Text) is { Length: > 0 } text) found.Add(text);
            else if (value is { Kind: StepKind.List, Text: "" }) foreach (var item in value.Items!) Add(item);
        }
        if (index < values.Count) Add(values[index]);
        return found;
    }

    private static List<ulong> References(List<StepValue> values, int index)
    {
        if (index >= values.Count) return [];
        var value = values[index];
        if (value.Kind == StepKind.Reference) return [value.Id];
        return value is { Kind: StepKind.List, Text: "" } ? value.Items!.Where(i => i.Kind == StepKind.Reference).Select(i => i.Id).ToList() : [];
    }

    private static string? Display(StepValue value)
    {
        switch (value.Kind)
        {
            case StepKind.Text: return Clip(value.Text) is { Length: > 0 } text ? text : null;
            case StepKind.Number: return value.Text;
            case StepKind.Enum: return value.Text switch { "T" => "true", "F" => "false", var name => name };
            case StepKind.List when value.Text.Length > 0: return value.Items!.Select(Display).FirstOrDefault(t => t is not null);
            case StepKind.List:
                string joined = string.Join(", ", value.Items!.Select(Display).Where(t => t is not null));
                return joined.Length > 0 ? Clip(joined) : null;
            default: return null;
        }
    }

    // ── the model ─────────────────────────────────────────────────────────

    private sealed record Element(string Type, string Name, string? Description);

    private sealed class Model
    {
        private List<string> _descriptions = [], _authors = [], _organizations = [], _schemas = [];
        private string? _fileName, _timeStamp, _preprocessor, _system;

        private readonly SortedDictionary<string, int> _types = new(StringComparer.Ordinal);
        private readonly List<Element> _spatial = [], _elements = [];
        private readonly Dictionary<ulong, string> _names = [], _productNames = [];
        private readonly SortedDictionary<ulong, (string Name, List<ulong> Properties)> _sets = [];
        private readonly Dictionary<ulong, (string Name, string Value)> _properties = [];
        private readonly Dictionary<ulong, List<List<ulong>>> _setTargets = [];
        private readonly List<string> _units = [];
        private readonly List<List<string>> _products = [];
        private readonly Dictionary<ulong, ulong> _formations = [], _definitions = [];
        private readonly List<(string Name, ulong Parent, ulong Child)> _assemblies = [];
        private int _total, _spatialTotal, _elementTotal, _productTotal, _assemblyTotal, _stored, _dropped, _malformed, _cutStrings;
        private bool _ended;

        public void Read(ref Part21Reader reader)
        {
            while (!_ended)
            {
                var token = reader.Next();
                if (token.Kind == StepKind.End) break;
                if (token.Kind != StepKind.Keyword) continue;
                switch (token.Text)
                {
                    case "HEADER": reader.SkipStatement(); ReadSection(ref reader, header: true); break;
                    // Edition 3 may give the section parameters: `DATA(...);`.
                    case "DATA": reader.SkipStatement(); ReadSection(ref reader, header: false); break;
                    case "END-ISO-10303-21": _ended = true; break;
                    default: SkipSection(ref reader); break;
                }
            }
            _cutStrings = reader.CutStrings;
        }

        /// <summary>An ANCHOR, REFERENCE or SIGNATURE section.</summary>
        private static void SkipSection(ref Part21Reader reader)
        {
            while (reader.Next() is var token && token.Kind != StepKind.End)
                if (token is { Kind: StepKind.Keyword, Text: "ENDSEC" }) { reader.SkipStatement(); return; }
        }

        /// <summary>Header records <c>KEYWORD(…);</c> or data instances <c>#1=KEYWORD(…);</c>, through <c>ENDSEC;</c>.</summary>
        private void ReadSection(ref Part21Reader reader, bool header)
        {
            while (true)
            {
                var token = reader.Next();
                bool read;
                if (token.Kind == StepKind.End) return;
                if (token.Kind == StepKind.Semicolon) continue;
                if (token is { Kind: StepKind.Keyword, Text: "ENDSEC" }) { reader.SkipStatement(); return; }
                if (header && token.Kind == StepKind.Keyword) read = ReadHeaderRecord(ref reader, token.Text);
                else if (!header && token.Kind == StepKind.Reference)
                {
                    if (_total >= MaxEntities) { _total++; read = false; }
                    else read = ReadInstance(ref reader, token.Id);
                }
                else { _malformed++; read = false; }
                if (!read && !reader.SkipStatement()) return;
            }
        }

        private bool ReadHeaderRecord(ref Part21Reader reader, string keyword)
        {
            if (reader.Parameters() is not { } values) { _malformed++; return false; }
            switch (keyword)
            {
                case "FILE_DESCRIPTION": _descriptions = Strings(values, 0); break;
                case "FILE_SCHEMA": _schemas = Strings(values, 0); break;
                case "FILE_NAME":
                    (_fileName, _timeStamp) = (Text(values, 0), Text(values, 1));
                    (_authors, _organizations) = (Strings(values, 2), Strings(values, 3));
                    (_preprocessor, _system) = (Text(values, 4), Text(values, 5));
                    break;
            }
            return true;
        }

        /// <summary>False leaves the rest of a malformed statement to be skipped; its <c>;</c> is never read here.</summary>
        private bool ReadInstance(ref Part21Reader reader, ulong id)
        {
            // A complex instance, `#1=(A() B());`, has no one keyword to read.
            if (reader.Peek() == StepKind.Equals)
            {
                reader.Next();
                if (reader.Peek() == StepKind.Keyword)
                {
                    string keyword = reader.Next().Text;
                    if (reader.Parameters() is { } values) { Record(id, keyword, values); return true; }
                }
            }
            _malformed++;
            return false;
        }

        private bool Store()
        {
            if (_stored >= MaxStored) { _dropped++; return false; }
            _stored++;
            return true;
        }

        private void Record(ulong id, string keyword, List<StepValue> values)
        {
            _total++;
            string type = _types.ContainsKey(keyword) || _types.Count < MaxEntityTypes ? keyword : OtherTypes;
            _types[type] = _types.GetValueOrDefault(type) + 1;
            switch (keyword)
            {
                case "IFCPROPERTYSET":
                    if (Text(values, 2) is { } set && Store()) _sets[id] = (set, References(values, 4));
                    break;
                case "IFCPROPERTYSINGLEVALUE" or "IFCPROPERTYENUMERATEDVALUE":
                    if (Text(values, 0) is { } property && values.Count > 2 && Display(values[2]) is { } value && Store())
                        _properties[id] = (property, value);
                    break;
                case "IFCRELDEFINESBYPROPERTIES":
                    // The list of elements is shared by the sets of the relation, not copied to each.
                    var related = References(values, 4);
                    foreach (ulong target in References(values, 5))
                    {
                        if (!_setTargets.TryGetValue(target, out var lists))
                        {
                            if (!Store()) continue;
                            _setTargets[target] = lists = [];
                        }
                        lists.Add(related);
                    }
                    break;
                case "IFCSIUNIT":
                    if (Enum(values, 1) is { } kind && Enum(values, 3) is { } unit) AddUnit($"{kind}: {Enum(values, 2)}{unit}");
                    break;
                case "IFCCONVERSIONBASEDUNIT":
                    if (Enum(values, 1) is { } converted && Text(values, 2) is { } name) AddUnit($"{converted}: {name}");
                    break;
                case "PRODUCT":
                    _productTotal++;
                    if ((Text(values, 1) ?? Text(values, 0)) is not { } product) break;
                    if (Store()) _productNames[id] = product;
                    if (_products.Count < MaxListed) _products.Add([$"#{id}", product, Text(values, 2) ?? ""]);
                    break;
                case "PRODUCT_DEFINITION_FORMATION" or "PRODUCT_DEFINITION_FORMATION_WITH_SPECIFIED_SOURCE":
                    if (References(values, 2) is [var formed, ..] && Store()) _formations[id] = formed;
                    break;
                case "PRODUCT_DEFINITION":
                    if (References(values, 2) is [var formation, ..] && Store()) _definitions[id] = formation;
                    break;
                case "NEXT_ASSEMBLY_USAGE_OCCURRENCE":
                    _assemblyTotal++;
                    if (_assemblies.Count < MaxListed)
                        _assemblies.Add((Text(values, 1) ?? Text(values, 0) ?? "",
                            References(values, 3).FirstOrDefault(), References(values, 4).FirstOrDefault()));
                    break;
            }

            // An IFC entity with a global id: a part of the building, not a relation or a property.
            if (values.Count < 3 || values[0].Kind != StepKind.Text || System.Text.Encoding.UTF8.GetByteCount(values[0].Text) != 22
                || !keyword.StartsWith("IFC", StringComparison.Ordinal) || keyword.StartsWith("IFCREL", StringComparison.Ordinal)
                || keyword.StartsWith("IFCPROPERTY", StringComparison.Ordinal) || Text(values, 2) is not { } label) return;
            if (Store()) _names[id] = label;
            bool spatial = keyword is "IFCPROJECT" or "IFCSITE" or "IFCBUILDING" or "IFCBUILDINGSTOREY" or "IFCSPACE";
            if (spatial) _spatialTotal++;
            else _elementTotal++;
            var listed = spatial ? _spatial : _elements;
            if (listed.Count < MaxListed) listed.Add(new Element(keyword, label, Text(values, 3)));
        }

        private void AddUnit(string label)
        {
            if (_units.Count < MaxUnits && !_units.Contains(label)) _units.Add(label);
        }

        /// <summary>An assembly names product definitions, whose formation names the product.</summary>
        private string ProductOf(ulong definition) =>
            _definitions.TryGetValue(definition, out ulong formation) && _formations.TryGetValue(formation, out ulong product)
                ? _productNames.GetValueOrDefault(product) ?? "" : "";

        /// <summary>The first elements a property set is attached to.</summary>
        private string ElementsOf(ulong set)
        {
            if (!_setTargets.TryGetValue(set, out var lists)) return "";
            var names = lists.SelectMany(l => l).Take(MaxRelatedPerSet)
                .Select(id => _names.GetValueOrDefault(id)).Where(n => n is not null).Take(MaxElementsNamed).ToList();
            long more = Math.Min(MaxRelatedPerSet, lists.Sum(l => (long)l.Count)) - names.Count;
            return string.Join(", ", names) + (more > 0 && names.Count > 0 ? $" (+{more} more)" : "");
        }

        private (List<List<string>> Rows, long Total) Properties()
        {
            var rows = new List<List<string>>();
            long total = 0;
            foreach (var (id, set) in _sets)
            {
                string? elements = null;
                foreach (ulong property in set.Properties)
                {
                    if (!_properties.TryGetValue(property, out var pair)) continue;
                    if (++total <= MaxListed) rows.Add([elements ??= ElementsOf(id), set.Name, pair.Name, pair.Value]);
                }
            }
            return (rows, total);
        }

        private static void Push(InternalDocumentBuilder builder, string heading, List<string> header, IEnumerable<List<string>> rows)
        {
            List<List<string>> table = [header, .. rows];
            if (table.Count == 1) return;
            builder.PushHeading(2, heading, null, null);
            builder.PushTableFromCells(table, null, null);
        }

        public InternalDocument Build(string mimeType)
        {
            bool ifc = mimeType == Mime.IfcMimeType || _schemas.Exists(s => s.StartsWith("IFC", StringComparison.Ordinal));
            var builder = new InternalDocumentBuilder(ifc ? "ifc" : "step");
            builder.SetMimeType(mimeType);
            string? title = _spatial.Find(e => e.Type == "IFCPROJECT")?.Name ?? _fileName;
            builder.PushTitle(title ?? (ifc ? "IFC model" : "STEP model"), null, null);
            var entries = new (string Label, string? Value)[]
            {
                ("Schema", string.Join(", ", _schemas)), ("Description", string.Join("; ", _descriptions)), ("File name", _fileName),
                ("Time stamp", _timeStamp), ("Authors", string.Join(", ", _authors)), ("Organizations", string.Join(", ", _organizations)),
                ("Preprocessor", _preprocessor), ("Originating system", _system),
                ("Entities", _total.ToString(CultureInfo.InvariantCulture)),
            };
            builder.PushMetadataBlock(entries.Where(e => !string.IsNullOrEmpty(e.Value)).Select(e => (e.Label, e.Value!)).ToList(), null);

            if (_units.Count > 0)
            {
                builder.PushHeading(2, "Units", null, null);
                builder.PushParagraph(string.Join("; ", _units), new(), null, null);
            }
            static List<string> Row(Element e) => [e.Type, e.Name, e.Description ?? ""];
            Push(builder, "Spatial structure", ["Type", "Name", "Description"], _spatial.Select(Row));
            Push(builder, "Elements", ["Type", "Name", "Description"], _elements.Select(Row));
            var (properties, propertyTotal) = Properties();
            Push(builder, "Properties", ["Element", "Property set", "Property", "Value"], properties);
            Push(builder, "Products", ["Id", "Name", "Description"], _products);
            Push(builder, "Assemblies", ["Relation", "Parent", "Child"],
                _assemblies.Select(a => new List<string> { a.Name, ProductOf(a.Parent), ProductOf(a.Child) }));
            PushCounts(builder, "Entity types", "Type", "Count", _types.OrderByDescending(t => t.Value));

            var metadata = new Metadata { Title = title, Authors = _authors.Count > 0 ? _authors : null, CreatedAt = _timeStamp };
            metadata.Additional[ifc ? "ifc_summary" : "step_summary"] = Json(new Dictionary<string, object?>
            {
                ["schemas"] = _schemas,
                ["entity_count"] = _total,
                ["entity_types"] = _types,
                ["units"] = _units,
                ["spatial_element_count"] = _spatialTotal,
                ["element_count"] = _elementTotal,
                ["property_count"] = propertyTotal,
                ["product_count"] = _productTotal,
                ["assembly_count"] = _assemblyTotal,
            });
            builder.SetMetadata(metadata);

            if (_total > MaxEntities) Warn(builder, Source, $"The file holds {_total} instances; only the first {MaxEntities} were read");
            if (_malformed > 0) Warn(builder, Source, $"{_malformed} malformed instances or records were skipped");
            if (_cutStrings > 0) Warn(builder, Source, $"{_cutStrings} strings longer than {Part21Reader.MaxStringBytes} bytes were cut");
            if (_dropped > 0)
                Warn(builder, Source, $"Only the first {MaxStored} names, property sets and properties were kept; {_dropped} were dropped");
            if (!_ended) Warn(builder, Source, "The file ends without `END-ISO-10303-21;`; it may be truncated");
            WarnTruncated(builder, Source, "spatial elements", _spatialTotal, MaxListed);
            WarnTruncated(builder, Source, "building elements", _elementTotal, MaxListed);
            WarnTruncated(builder, Source, "properties", propertyTotal, MaxListed);
            WarnTruncated(builder, Source, "products", _productTotal, MaxListed);
            WarnTruncated(builder, Source, "assembly relations", _assemblyTotal, MaxListed);
            return builder.Build();
        }
    }
}
