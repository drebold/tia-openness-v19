using System.Xml.Linq;

namespace TiaOpennessMcp.Tools;

/// <summary>
/// Converts an exported LAD/FBD block (SimaticML XML) into SCL without involving a model. Covers contacts, coils,
/// AND/OR, comparisons, arithmetic, MOVE, TON and calls. Anything else becomes a marked FALSE/comment and is listed
/// in Unsupported, so it can be reviewed by hand.
/// </summary>
internal static class SclConverter
{
    internal sealed class Result
    {
        public string Scl = "";
        public List<string> Unsupported { get; } = new();
    }

    private static readonly Dictionary<string, string> ComparisonOperators = new()
    {
        ["Eq"] = "=", ["Ne"] = "<>", ["Lt"] = "<", ["Le"] = "<=", ["Gt"] = ">", ["Ge"] = ">=",
    };

    private static readonly Dictionary<string, string> ArithmeticOperators = new()
    {
        ["Add"] = "+", ["Sub"] = "-", ["Mul"] = "*", ["Div"] = "/",
    };

    private static readonly HashSet<string> KnownInstructions = new(
        new[] { "Contact", "Coil", "O", "And", "Move", "Convert", "TON", "Call" }
            .Concat(ComparisonOperators.Keys)
            .Concat(ArithmeticOperators.Keys));

    private static readonly HashSet<string> OutputPins = new() { "out", "out1", "out2", "Q", "ET", "ENO", "RET_VAL" };

    /// <param name="nameOverride">Block name to put in the SCL header. Defaults to the exported block's name.</param>
    public static Result Convert(XDocument document, string? nameOverride = null)
    {
        var result = new Result();
        var block = document.Descendants().FirstOrDefault(e => e.Name.LocalName is "SW.Blocks.FC" or "SW.Blocks.FB" or "SW.Blocks.OB")
            ?? throw new InvalidOperationException("No FC, FB or OB found in the export.");
        var attributes = block.Elements().First(e => e.Name.LocalName == "AttributeList");
        var name = nameOverride ?? Child(attributes, "Name") ?? "Block";
        var sections = attributes.Descendants().Where(e => e.Name.LocalName == "Section").ToList();

        var lines = new List<string>();
        var returnType = sections.FirstOrDefault(s => Attr(s, "Name") == "Return")?.Elements().FirstOrDefault();
        var returnDatatype = returnType == null ? "Void" : Attr(returnType, "Datatype") ?? "Void";
        var (header, footer) = block.Name.LocalName switch
        {
            "SW.Blocks.FC" => ($"FUNCTION \"{name}\" : {returnDatatype}", "END_FUNCTION"),
            "SW.Blocks.FB" => ($"FUNCTION_BLOCK \"{name}\"", "END_FUNCTION_BLOCK"),
            _ => ($"ORGANIZATION_BLOCK \"{name}\"", "END_ORGANIZATION_BLOCK"),
        };
        lines.Add(header);
        lines.Add("VERSION : 0.1");
        foreach (var (section, keyword) in new[]
                 {
                     ("Input", "VAR_INPUT"), ("Output", "VAR_OUTPUT"), ("InOut", "VAR_IN_OUT"),
                     ("Static", "VAR"), ("Temp", "VAR_TEMP"), ("Constant", "VAR CONSTANT"),
                 })
        {
            var members = sections.FirstOrDefault(s => Attr(s, "Name") == section)?
                .Elements().Where(e => e.Name.LocalName == "Member").ToList();
            if (members == null || members.Count == 0) continue;
            lines.Add(keyword);
            foreach (var member in members) AppendMember(lines, member, "    ");
            lines.Add("END_VAR");
        }
        lines.Add("BEGIN");

        var networkIndex = 0;
        foreach (var unit in block.Descendants().Where(e => e.Name.LocalName == "SW.Blocks.CompileUnit"))
        {
            networkIndex++;
            var title = TitleOf(unit);
            lines.Add("");
            lines.Add($"    // Network {networkIndex}" + (title.Length > 0 ? $": {title}" : ""));

            var source = unit.Elements().FirstOrDefault(e => e.Name.LocalName == "AttributeList")?
                .Elements().FirstOrDefault(e => e.Name.LocalName == "NetworkSource")?
                .Elements().FirstOrDefault();
            if (source == null) continue; // empty network: title only

            if (source.Name.LocalName != "FlgNet")
            {
                lines.Add($"    // UNSUPPORTED: {source.Name.LocalName} network, not converted");
                result.Unsupported.Add($"Network {networkIndex}: {source.Name.LocalName} source, not converted");
                continue;
            }

            var body = new NetworkConverter(networkIndex, result.Unsupported).Convert(source);
            lines.AddRange(body.Select(l => "    " + l));
        }

        lines.Add(footer);
        result.Scl = string.Join("\n", lines);
        return result;
    }

    private static void AppendMember(List<string> lines, XElement member, string indent)
    {
        var name = Attr(member, "Name") ?? "";
        var children = member.Elements().Where(e => e.Name.LocalName == "Member").ToList();
        if (children.Count == 0)
        {
            lines.Add($"{indent}\"{name}\" : {Attr(member, "Datatype") ?? "Void"};");
            return;
        }
        lines.Add($"{indent}\"{name}\" : STRUCT");
        foreach (var child in children) AppendMember(lines, child, indent + "    ");
        lines.Add($"{indent}END_STRUCT;");
    }

    private static string TitleOf(XElement unit)
    {
        var title = unit.Descendants().FirstOrDefault(e =>
            e.Name.LocalName == "MultilingualText" && Attr(e, "CompositionName") == "Title");
        return title?.Descendants().FirstOrDefault(e => e.Name.LocalName == "Text")?.Value.Trim() ?? "";
    }

    private static string? Child(XElement parent, string localName) =>
        parent.Elements().FirstOrDefault(e => e.Name.LocalName == localName)?.Value;

    private static string? Attr(XElement element, string name) => (string?)element.Attribute(name);

    private static string Quote(string name) => "\"" + name + "\"";

    private static string And(string a, string b)
    {
        if (a == "TRUE") return b;
        if (b == "TRUE") return a;
        return $"({a} AND {b})";
    }

    private enum EndKind { Power, Ident, Name, Open }

    private sealed class Endpoint
    {
        public EndKind Kind;
        public int Uid;
        public string Pin = "";
    }

    /// <summary>Converts one FlgNet. Builds the wiring graph, then emits statements in part order and coils last.</summary>
    private sealed class NetworkConverter
    {
        private readonly int _network;
        private readonly List<string> _unsupported;
        private readonly HashSet<string> _reported = new();
        private readonly Dictionary<int, XElement> _access = new();
        private readonly Dictionary<int, XElement> _parts = new();
        private readonly Dictionary<int, string> _kinds = new();
        private readonly List<int> _order = new();
        // (destination uid, input pin) -> what feeds it
        private readonly Dictionary<(int, string), Endpoint> _sourceOf = new();
        // (source uid, output pin) -> access uids it is written to
        private readonly Dictionary<(int, string), List<int>> _targetsOf = new();

        public NetworkConverter(int network, List<string> unsupported)
        {
            _network = network;
            _unsupported = unsupported;
        }

        public List<string> Convert(XElement flgNet)
        {
            var parts = flgNet.Elements().FirstOrDefault(e => e.Name.LocalName == "Parts");
            if (parts != null)
            {
                foreach (var e in parts.Elements())
                {
                    var uid = (int)e.Attribute("UId")!;
                    switch (e.Name.LocalName)
                    {
                        case "Access":
                            _access[uid] = e;
                            break;
                        case "Part":
                            _parts[uid] = e;
                            _kinds[uid] = (string)e.Attribute("Name")!;
                            _order.Add(uid);
                            break;
                        case "Call":
                            _parts[uid] = e;
                            _kinds[uid] = "Call";
                            _order.Add(uid);
                            break;
                    }
                }
            }

            var wires = flgNet.Elements().FirstOrDefault(e => e.Name.LocalName == "Wires");
            if (wires != null)
                foreach (var wire in wires.Elements().Where(e => e.Name.LocalName == "Wire"))
                    AddWire(wire);

            foreach (var uid in _order)
                if (!KnownInstructions.Contains(_kinds[uid]))
                    Report($"unsupported instruction '{_kinds[uid]}' (UId {uid})");

            var body = new List<string>();
            foreach (var uid in _order)
            {
                switch (_kinds[uid])
                {
                    case "TON": body.AddRange(TonCall(uid)); break;
                    case "Move": body.AddRange(MoveStatements(uid)); break;
                    case "Convert": body.AddRange(ConvertStatements(uid)); break;
                    case "Call": body.AddRange(CallStatements(uid)); break;
                }
            }
            foreach (var uid in _order)
                if (_kinds[uid] == "Coil")
                    body.Add(CoilStatement(uid));
            return body;
        }

        private void Report(string what)
        {
            var text = $"Network {_network}: {what}";
            if (_reported.Add(text)) _unsupported.Add(text);
        }

        private string Missing(string what)
        {
            Report(what);
            return $"/*UNSUPPORTED {what}*/FALSE";
        }

        private static Endpoint? ToEndpoint(XElement e) => e.Name.LocalName switch
        {
            "Powerrail" => new Endpoint { Kind = EndKind.Power },
            "IdentCon" => new Endpoint { Kind = EndKind.Ident, Uid = (int)e.Attribute("UId")! },
            "NameCon" => new Endpoint { Kind = EndKind.Name, Uid = (int)e.Attribute("UId")!, Pin = (string)e.Attribute("Name")! },
            "OpenCon" => new Endpoint { Kind = EndKind.Open, Uid = (int)e.Attribute("UId")! },
            _ => null,
        };

        private bool IsOutputPin(int uid, string pin)
        {
            if (!_kinds.TryGetValue(uid, out var kind)) return false;
            if (kind != "Call") return OutputPins.Contains(pin);
            var parameter = _parts[uid].Descendants().FirstOrDefault(p =>
                p.Name.LocalName == "Parameter" && Attr(p, "Name") == pin);
            if (parameter != null) return Attr(parameter, "Section") == "Output";
            return pin == "ENO";
        }

        private bool IsSource(Endpoint e, List<Endpoint> ends) => e.Kind switch
        {
            EndKind.Power => true,
            EndKind.Name => IsOutputPin(e.Uid, e.Pin),
            // A variable is a source unless the wire carries a box output, in which case it is where that output goes.
            EndKind.Ident => !ends.Any(o => o.Kind == EndKind.Name && IsOutputPin(o.Uid, o.Pin)),
            _ => false,
        };

        private void AddWire(XElement wire)
        {
            var ends = wire.Elements().Select(ToEndpoint).Where(e => e != null).Select(e => e!).ToList();
            var source = ends.FirstOrDefault(e => IsSource(e, ends));
            foreach (var dest in ends.Where(e => e.Kind != EndKind.Open && !IsSource(e, ends)))
            {
                if (dest.Kind == EndKind.Name && source != null)
                {
                    _sourceOf[(dest.Uid, dest.Pin)] = source;
                }
                else if (dest.Kind == EndKind.Ident && source is { Kind: EndKind.Name })
                {
                    var key = (source.Uid, source.Pin);
                    if (!_targetsOf.TryGetValue(key, out var targets))
                        _targetsOf[key] = targets = new List<int>();
                    targets.Add(dest.Uid);
                }
            }
        }

        private string Input(int uid, string pin, bool enable = false, int depth = 0) =>
            Value(_sourceOf.TryGetValue((uid, pin), out var source) ? source : null, enable, depth);

        private string Value(Endpoint? source, bool enable, int depth)
        {
            if (source == null) return enable ? "TRUE" : Missing("unconnected input");
            return source.Kind switch
            {
                EndKind.Power => "TRUE",
                EndKind.Ident => Access(source.Uid),
                EndKind.Name => PartValue(source.Uid, source.Pin, depth + 1),
                _ => enable ? "TRUE" : Missing("open input"),
            };
        }

        private string PartValue(int uid, string pin, int depth)
        {
            if (depth > 500) return Missing("wiring too deep (cycle?)");
            if (!_kinds.TryGetValue(uid, out var kind)) return Missing("unknown part");

            if (kind == "Contact" && pin == "out")
            {
                if (!_sourceOf.ContainsKey((uid, "operand"))) return Missing("contact without operand");
                var operand = Input(uid, "operand", false, depth);
                var negated = _parts[uid].Elements().Any(e =>
                    e.Name.LocalName == "Negated" && Attr(e, "Name") == "operand");
                return And(Input(uid, "in", false, depth), negated ? $"NOT {operand}" : operand);
            }

            if ((kind == "O" || kind == "And") && pin == "out")
            {
                var cardinality = _parts[uid].Descendants()
                    .FirstOrDefault(e => e.Name.LocalName == "TemplateValue" && Attr(e, "Name") == "Card")?.Value;
                var count = int.TryParse(cardinality, out var n) ? n : 2;
                var inputs = Enumerable.Range(1, count).Select(i => Input(uid, $"in{i}", false, depth)).ToList();
                return "(" + string.Join(kind == "O" ? " OR " : " AND ", inputs) + ")";
            }

            if (ComparisonOperators.TryGetValue(kind, out var comparison) && pin == "out")
            {
                var pre = Input(uid, "pre", true, depth);
                var a = Input(uid, "in1", false, depth);
                var b = Input(uid, "in2", false, depth);
                return And(pre, $"({a} {comparison} {b})");
            }

            if (ArithmeticOperators.TryGetValue(kind, out var arithmetic) && pin == "out")
            {
                var pre = Input(uid, "pre", true, depth);
                if (pre != "TRUE") return Missing($"{kind} with a conditional enable used as a value");
                return $"({Input(uid, "in1", false, depth)} {arithmetic} {Input(uid, "in2", false, depth)})";
            }

            if (kind == "TON" && (pin == "Q" || pin == "ET"))
                return $"{InstanceText(uid)}.{pin}";

            if (kind == "Convert" && pin == "out")
                return ConversionCall(uid, Input(uid, "in", false, depth));

            if (kind is "Move" or "Call")
            {
                if (_targetsOf.TryGetValue((uid, pin), out var targets) && targets.Count > 0)
                    return Access(targets[0]);
                return Missing($"{kind} output {pin} used as a value without a variable");
            }

            return Missing($"{kind} output {pin}");
        }

        private string Access(int uid)
        {
            if (!_access.TryGetValue(uid, out var element)) return Missing($"access {uid}");
            return AccessText(element);
        }

        private string AccessText(XElement element)
        {
            var scope = Attr(element, "Scope");
            if (scope is "LiteralConstant" or "TypedConstant")
            {
                var value = element.Descendants().FirstOrDefault(e => e.Name.LocalName == "ConstantValue")?.Value ?? "";
                return value.Equals("true", StringComparison.OrdinalIgnoreCase) ? "TRUE"
                     : value.Equals("false", StringComparison.OrdinalIgnoreCase) ? "FALSE"
                     : value;
            }

            var names = element.Descendants()
                .Where(e => e.Name.LocalName == "Component")
                .Select(e => Attr(e, "Name") ?? "")
                .ToList();
            if (names.Count == 0) return Missing($"access without a name ({scope})");

            var path = string.Join(".", names.Select(Quote));
            return scope == "LocalVariable" ? "#" + path : path;
        }

        private string InstanceText(int uid)
        {
            var instance = _parts[uid].Descendants().FirstOrDefault(e => e.Name.LocalName == "Instance");
            return instance == null ? Missing($"instance of UId {uid}") : AccessText(instance);
        }

        private List<string> TonCall(int uid)
        {
            var instance = InstanceText(uid);
            return MultilineCall($"{instance}.TON", new List<string>
            {
                $"IN := {Input(uid, "IN")}",
                $"PT := {Input(uid, "PT")}",
            });
        }

        /// <summary>One argument per line, so long calls stay readable: 'callee(' then indented arguments, then ');'.</summary>
        private static List<string> MultilineCall(string callee, List<string> arguments)
        {
            if (arguments.Count == 0) return new List<string> { $"{callee}();" };
            var lines = new List<string> { $"{callee}(" };
            for (var i = 0; i < arguments.Count; i++)
                lines.Add("    " + arguments[i] + (i < arguments.Count - 1 ? "," : ");"));
            return lines;
        }

        private List<string> MoveStatements(int uid)
        {
            var enable = Input(uid, "en", true);
            var value = Input(uid, "in");
            var statements = new List<string>();
            if (_targetsOf.TryGetValue((uid, "out1"), out var targets))
                foreach (var target in targets)
                    statements.Add($"{Access(target)} := {value};");
            return Guard(enable, statements);
        }

        private string ConversionCall(int uid, string value)
        {
            var part = _parts[uid];
            var source = part.Elements().FirstOrDefault(e => e.Name.LocalName == "TemplateValue" && Attr(e, "Name") == "SrcType")?.Value;
            var dest = part.Elements().FirstOrDefault(e => e.Name.LocalName == "TemplateValue" && Attr(e, "Name") == "DestType")?.Value;
            if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(dest))
                return Missing("Convert without source or destination type");
            return $"{source!.ToUpperInvariant()}_TO_{dest!.ToUpperInvariant()}({value})";
        }

        private List<string> ConvertStatements(int uid)
        {
            var enable = Input(uid, "en", true);
            var statements = new List<string>();
            if (_targetsOf.TryGetValue((uid, "out"), out var targets))
                foreach (var target in targets)
                    statements.Add($"{Access(target)} := {ConversionCall(uid, Input(uid, "in"))};");
            return Guard(enable, statements);
        }

        private List<string> CallStatements(int uid)
        {
            var call = _parts[uid].Elements().First(e => e.Name.LocalName == "CallInfo");
            var enable = Input(uid, "en", true);
            var arguments = new List<string>();
            foreach (var parameter in call.Elements().Where(e => e.Name.LocalName == "Parameter"))
            {
                var pin = Attr(parameter, "Name") ?? "";
                if (Attr(parameter, "Section") == "Output")
                {
                    if (_targetsOf.TryGetValue((uid, pin), out var targets) && targets.Count > 0)
                        arguments.Add($"{Quote(pin)} => {Access(targets[0])}");
                }
                else if (_sourceOf.ContainsKey((uid, pin)))
                {
                    arguments.Add($"{Quote(pin)} := {Input(uid, pin)}");
                }
            }

            var callee = Attr(call, "BlockType") == "FB" ? InstanceText(uid) : Quote(Attr(call, "Name") ?? "");
            return Guard(enable, MultilineCall(callee, arguments));
        }

        private static List<string> Guard(string enable, List<string> statements)
        {
            if (enable == "TRUE" || statements.Count == 0) return statements;
            var result = new List<string> { $"IF {enable} THEN" };
            result.AddRange(statements.Select(s => "    " + s));
            result.Add("END_IF;");
            return result;
        }

        private string CoilStatement(int uid) =>
            $"{Input(uid, "operand")} := {Input(uid, "in")};";
    }
}
