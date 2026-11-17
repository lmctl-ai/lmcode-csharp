using System.Text;
namespace LmCode.Rest;

public sealed record RestRequest(string Method, string Target, IReadOnlyList<KeyValuePair<string, string>> Headers, byte[] Body);
public sealed record RestResponse(int Status, IReadOnlyList<KeyValuePair<string, string>> Headers, byte[] Body);
public sealed class RestOptions
{
    public int MaxBodyBytes { get; set; } = 1024 * 1024;
    /// <summary>Request stream (default: process stdin).</summary>
    public Stream? Input { get; init; }
    /// <summary>Response stream (default: process stdout).</summary>
    public Stream? Output { get; init; }
    public Action<string, string>? OnHandlerError { get; init; }
}

internal sealed class Exchange(RestRequest request, IReadOnlyDictionary<string, string> parameters, Dictionary<string, string> query, string path, RestState state)
{
    public RestRequest Request = request; public IReadOnlyDictionary<string, string> Params = parameters;
    public readonly Dictionary<string, string> Query = query; public readonly string Path = path; public readonly RestState State = state;
    public int Status = 200; public byte[] Body = [];
    /// <summary>Insertion-ordered; replacing a name keeps its position (like a JS Map).</summary>
    public readonly List<(string Key, string Name, string Value)> Headers = [];
    public void SetHeader(string name, string value)
    {
        string key = name.ToLowerInvariant(); int i = Headers.FindIndex(h => h.Key == key);
        if (i < 0) Headers.Add((key, name, value)); else Headers[i] = (key, name, value);
    }
    public string[] RequestHeader(string name)
    {
        string wanted = name.ToLowerInvariant();
        return Request.Headers.Where(h => h.Key.ToLowerInvariant() == wanted).Select(h => h.Value).ToArray();
    }
}
internal sealed class RestState { public readonly Dictionary<string, VmString> Values = new(StringComparer.Ordinal); public readonly Dictionary<string, long> Counts = new(StringComparer.Ordinal); }

public sealed class RestController
{
    public const string HandlerInterface = "interface RestHandler(RestExchange) -> void";
    public const string RestGetInterface = "interface RestGet(RestExchange) -> void";
    public const string RestPostInterface = "interface RestPost(RestExchange) -> void";
    public const string RestPutInterface = "interface RestPut(RestExchange) -> void";
    public const string RestDeleteInterface = "interface RestDelete(RestExchange) -> void";
    public const string RestPatchInterface = "interface RestPatch(RestExchange) -> void";
    public const string RestHeadInterface = "interface RestHead(RestExchange) -> void";
    public const string RestOptionsInterface = "interface RestOptions(RestExchange) -> void";
    public const string CliCommandInterface = "interface CliCommand(RestExchange) -> void";
    public const string CliOptionInterface = "interface CliOption(RestExchange) -> void";

    public static string? MethodForRestInterface(string iface) => iface switch
    {
        RestGetInterface => "GET",
        RestPostInterface => "POST",
        RestPutInterface => "PUT",
        RestDeleteInterface => "DELETE",
        RestPatchInterface => "PATCH",
        RestHeadInterface => "HEAD",
        RestOptionsInterface => "OPTIONS",
        _ => null
    };

    public static bool IsRestOrCliInterface(string iface) =>
        iface == HandlerInterface || MethodForRestInterface(iface) is not null ||
        iface == CliCommandInterface || iface == CliOptionInterface;

    private Registry registry;
    internal readonly RestState State = new();
    public RestOptions Options { get; }
    public RouteTable Table { get; private set; } = new();
    private Program? program; private Context context = new();
    private readonly Dictionary<string, (int Index, string Name)> entryIndex = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (int Index, string Name)> autoEntryIndex = new(StringComparer.Ordinal);
    private readonly HashSet<int> autoEntryIndices = [];
    private readonly Dictionary<string, (int Index, string Name)> cliOptions = new(StringComparer.Ordinal);
    private string configPrefix = "";
    private bool autoRoutesMaterialized;
    private bool inControllerRun;
    private readonly Action<string, string> onHandlerError;

    public RestController(Registry registry, RestOptions? options = null)
    {
        this.registry = registry; Options = options ?? new RestOptions();
        onHandlerError = Options.OnHandlerError ?? ((entry, message) => Console.Error.WriteLine($"rest: handler {entry} failed: {message}"));
    }

    private bool serving, stopped;
    public bool Serving => serving;

    internal bool BeforeBodyRun(Program p, Context ctx, Registry reg)
    {
        if (inControllerRun) return false;
        registry = reg;
        Table = new RouteTable();
        serving = false;
        stopped = false;
        configPrefix = "";
        Attach(p, ctx);
        return true;
    }

    internal void AfterBodyRun()
    {
        if (serving && !stopped) Pump();
    }

    /// <summary>Binds the program, runs its body, then (if rest_serve was called and not rest_stop) serves Input to Output
    /// until EOF, rest_stop() or a framing error.</summary>
    public void Run(Program program, Context? context = null)
    {
        inControllerRun = true;
        try
        {
            stopped = false;
            Attach(program, context ?? new Context());
            program.Run(this.context, registry);
            if (serving && !stopped) Pump();
        }
        finally
        {
            inControllerRun = false;
        }
    }

    internal void Config(VmString key, VmString value) => Config(L(key), L(value), value);
    public void Config(string key, string value, VmString? rawValue = null)
    {
        if (serving) throw Host("rest: routes are frozen once rest_serve has been called");
        State.Values[key] = rawValue ?? V(value);
        if (key is "prefix" or "base_path")
        {
            configPrefix = value;
        }
        else if (key == "max_body_bytes" && value.Length > 0 && int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int n) && n > 0)
        {
            Options.MaxBodyBytes = n;
        }
    }

    internal void Route(VmString method, VmString path, VmString annotation)
    {
        if (serving) throw Host("rest: routes are frozen once rest_serve has been called");
        Table.Add(L(method), L(path), L(annotation));
    }
    public void Route(string method, string path, string annotation)
    {
        if (serving) throw Host("rest: routes are frozen once rest_serve has been called");
        Table.Add(method, path, annotation);
    }
    /// <summary>rest_serve: validate, then record that serving was requested (does not block).</summary>
    public void Serve()
    {
        if (serving) throw Host("rest: rest_serve already called");
        if (program is null) throw Host("rest: no program is bound (run the program through the controller)");
        MaterializeAutoRoutes();
        Bind();
        serving = true;
    }
    /// <summary>Ends serving once the current response is written.</summary>
    public void Stop() => stopped = true;

    /// <summary>Binds a program without running its body (tests and hosts that drive Dispatch directly).</summary>
    internal void Attach(Program p, Context c)
    {
        program = p;
        context = c;
        autoRoutesMaterialized = false;
        autoEntryIndex.Clear();
        autoEntryIndices.Clear();
        entryIndex.Clear();
        cliOptions.Clear();
    }

    private string NormalizedPrefix()
    {
        if (string.IsNullOrEmpty(configPrefix)) return "";
        string p = configPrefix.StartsWith('/') ? configPrefix : "/" + configPrefix;
        while (p.Length > 1 && p.EndsWith('/')) p = p[..^1];
        return p == "/" ? "" : p;
    }

    private void MaterializeAutoRoutes()
    {
        if (autoRoutesMaterialized || program is null) return;
        autoRoutesMaterialized = true;
        string prefix = NormalizedPrefix();
        var entries = program.Entries;
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (e.Iface == CliOptionInterface)
            {
                cliOptions[e.Annotation] = (i, e.Name);
                string stripped = e.Annotation.TrimStart('-');
                if (stripped.Length > 0) cliOptions[stripped] = (i, e.Name);
                autoEntryIndices.Add(i);
                continue;
            }
            string method, path;
            if (MethodForRestInterface(e.Iface) is string m)
            {
                int sp = e.Annotation.IndexOf(' ');
                if (sp >= 0) { method = e.Annotation[..sp]; path = e.Annotation[(sp + 1)..]; }
                else if (e.Annotation.StartsWith('/')) { method = m; path = e.Annotation; }
                else continue;
            }
            else if (e.Iface == HandlerInterface)
            {
                int sp = e.Annotation.IndexOf(' ');
                if (sp >= 0) { method = e.Annotation[..sp]; path = e.Annotation[(sp + 1)..]; }
                else if (e.Annotation.StartsWith('/')) { method = "GET"; path = e.Annotation; }
                else continue;
            }
            else if (e.Iface == CliCommandInterface)
            {
                int sp = e.Annotation.IndexOf(' ');
                if (sp >= 0) { method = e.Annotation[..sp]; path = e.Annotation[(sp + 1)..]; }
                else { method = "GET"; path = e.Annotation; }
                if (string.IsNullOrEmpty(path) || !path.StartsWith('/')) path = "/" + path;
            }
            else continue;

            if (prefix.Length > 0 && !path.StartsWith(prefix, StringComparison.Ordinal))
                path = path == "/" ? prefix : prefix + path;
            string tag = $"__auto_entry_{i}";
            Table.Add(method, path, tag);
            autoEntryIndex[tag] = (i, e.Name);
            autoEntryIndices.Add(i);
        }
    }

    private void EnsureDispatchReady()
    {
        if (program is null) return;
        MaterializeAutoRoutes();
        if (entryIndex.Count == 0 && autoEntryIndex.Count > 0)
        {
            foreach (var kv in autoEntryIndex) entryIndex[kv.Key] = kv.Value;
            var entries = program.Entries;
            for (int i = 0; i < entries.Count; i++)
            {
                if (!IsRestOrCliInterface(entries[i].Iface) || entries[i].Iface == CliOptionInterface) continue;
                if (autoEntryIndices.Contains(i)) continue;
                entryIndex.TryAdd(entries[i].Annotation, (i, entries[i].Name));
            }
        }
    }

    private void Pump()
    {
        Stream input = Options.Input ?? Console.OpenStandardInput(), output = Options.Output ?? Console.OpenStandardOutput();
        byte[] buf = new byte[8192]; int len = 0;
        var chunk = new byte[8192];
        while (true)
        {
            int n = input.Read(chunk, 0, chunk.Length);
            if (n <= 0) return;
            if (len + n > buf.Length) Array.Resize(ref buf, Math.Max(buf.Length * 2, len + n));
            Buffer.BlockCopy(chunk, 0, buf, len, n); len += n;
            while (true)
            {
                var taken = Http.TakeRequest(buf.AsSpan(0, len), Options.MaxBodyBytes);
                if (taken.Kind == Http.TakeKind.Need) break;
                if (taken.Kind == Http.TakeKind.Fatal) { Write(output, Http.EncodeResponse(Error_(taken.Status))); return; }
                Buffer.BlockCopy(buf, taken.Consumed, buf, 0, len - taken.Consumed); len -= taken.Consumed;
                var request = taken.Request!;
                Write(output, Http.EncodeResponse(Dispatch(request), request.Method == "HEAD"));
                if (stopped) return;
            }
        }
    }
    private static void Write(Stream output, byte[] bytes) { output.Write(bytes, 0, bytes.Length); output.Flush(); }

    internal static Error Host(string message) => Error.Host(message);
    internal static string L(VmString s) => Encoding.Latin1.GetString(s.Span);
    internal static VmString V(string s) => VmString.FromOwned(Encoding.Latin1.GetBytes(s));

    /// <summary>Validation performed by rest_serve before any byte is read.</summary>
    public void Bind()
    {
        MaterializeAutoRoutes();
        if (Table.Size == 0) throw Host("rest: no routes registered");
        var index = new Dictionary<string, (int Index, string Name)>(autoEntryIndex, StringComparer.Ordinal);
        var entries = program!.Entries;
        for (int i = 0; i < entries.Count; i++)
        {
            if (!IsRestOrCliInterface(entries[i].Iface) || entries[i].Iface == CliOptionInterface) continue;
            if (autoEntryIndices.Contains(i)) continue;
            if (!index.TryAdd(entries[i].Annotation, (i, entries[i].Name))) throw Host($"rest: duplicate annotation @{entries[i].Annotation}");
        }
        foreach (var route in Table.Routes)
        {
            if (index.ContainsKey(route.Annotation)) continue;
            var wrong = entries.FirstOrDefault(e => e.Annotation == route.Annotation);
            if (wrong is not null) throw Host($"rest: entry {wrong.Name} must implement RestHandler(RestExchange) -> void");
            throw Host($"rest: route {route.Method} {route.Path} references missing annotation @{route.Annotation}");
        }
        entryIndex.Clear();
        foreach (var kv in index) entryIndex[kv.Key] = kv.Value;
    }

    private void CallEntry(int index, Exchange x)
    {
        var handle = context.InsertCollection("RestExchange", x);
        try { program!.CallIsolated(index, context, registry, [Value.Object("RestExchange", handle)]); }
        finally { context.ReleaseCollection(handle); }
    }

    private static RestResponse ResponseOf(Exchange x)
    {
        var headers = x.Headers.Select(h => new KeyValuePair<string, string>(h.Name, h.Value)).ToList();
        byte[] body = x.Body;
        if (x.Status is 204 or 304) body = [];
        else if (body.Length > 0 && !x.Headers.Any(h => h.Key == "content-type")) headers.Insert(0, new("Content-Type", "text/plain; charset=utf-8"));
        return new(x.Status, headers, body);
    }

    public string Cli(IReadOnlyList<string> argv)
    {
        if (program is null) throw Host("rest: no program is bound (run the program through the controller)");
        EnsureDispatchReady();

        string method = "GET";
        string body = "";
        bool methodExplicit = false;
        var positionals = new List<string>();
        var parsedOpts = new List<(string Flag, string Key, string Val)>();

        for (int i = 0; i < argv.Count; i++)
        {
            string arg = argv[i];
            if (arg == "--")
            {
                string restBody = string.Join(" ", argv.Skip(i + 1));
                if (body.Length == 0) body = restBody;
                break;
            }
            if (arg.Length > 1 && arg[0] == '-')
            {
                string flag = arg, key, val = "true";
                int eq = arg.IndexOf('=');
                if (eq >= 0)
                {
                    flag = arg[..eq];
                    val = arg[(eq + 1)..];
                    key = flag.StartsWith("--", StringComparison.Ordinal) ? flag[2..] : flag[1..];
                }
                else
                {
                    key = flag.StartsWith("--", StringComparison.Ordinal) ? flag[2..] : flag[1..];
                    if (i + 1 < argv.Count && (argv[i + 1].Length == 0 || argv[i + 1][0] != '-'))
                    {
                        string next = argv[i + 1];
                        bool isSpecial = key is "method" or "X" or "body" or "d";
                        string probePath = next.StartsWith('/') ? next : "/" + next;
                        bool nextIsRootCmd = positionals.Count == 0 && !isSpecial && Table.Match("GET", probePath).Status != 404;
                        if (!nextIsRootCmd) val = argv[++i];
                    }
                }
                if (key is "method" or "X") { method = val.ToUpperInvariant(); methodExplicit = true; }
                else if (key is "body" or "d") body = val;
                parsedOpts.Add((flag, key, val));
            }
            else positionals.Add(arg);
        }

        string path = "/";
        if (positionals.Count > 0)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < positionals.Count; i++)
            {
                string seg = positionals[i];
                if (i == 0 && seg.StartsWith('/')) sb.Append(seg);
                else sb.Append('/').Append(seg);
            }
            path = sb.Length == 0 ? "/" : sb.ToString();
        }
        string prefix = NormalizedPrefix();
        if (prefix.Length > 0 && !path.StartsWith(prefix, StringComparison.Ordinal))
            path = path == "/" ? prefix : prefix + path;

        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var opt in parsedOpts)
        {
            query[opt.Key] = opt.Val;
            query[opt.Flag] = opt.Val;
            State.Values[opt.Key] = V(opt.Val);
        }

        var x = new Exchange(new(method, path, [], Encoding.Latin1.GetBytes(body)), new Dictionary<string, string>(), query, path, State);
        foreach (var opt in parsedOpts)
        {
            if (cliOptions.TryGetValue(opt.Flag, out var target) || cliOptions.TryGetValue(opt.Key, out target))
                CallEntry(target.Index, x);
        }
        if (stopped) return Encoding.Latin1.GetString(ResponseOf(x).Body);

        var match = Table.Match(method, path);
        if (match.Status == 405 && !methodExplicit)
        {
            if (body.Length > 0 && Table.Match("POST", path).Status == 200)
            {
                x.Request = x.Request with { Method = "POST" };
                match = Table.Match("POST", path);
            }
            else
            {
                foreach (string cand in new[] { "POST", "PUT", "DELETE", "PATCH", "OPTIONS", "HEAD" })
                {
                    var probe = Table.Match(cand, path);
                    if (probe.Status == 200)
                    {
                        x.Request = x.Request with { Method = cand };
                        match = probe;
                        break;
                    }
                }
            }
        }

        if (match.Status == 404)
        {
            if (positionals.Count == 0 && x.Body.Length > 0) return Encoding.Latin1.GetString(ResponseOf(x).Body);
            return Encoding.Latin1.GetString(Error_(404).Body);
        }
        if (match.Status == 405) return Encoding.Latin1.GetString(Error_(405, new KeyValuePair<string, string>("Allow", match.Allow!)).Body);
        if (!entryIndex.TryGetValue(match.Route!.Annotation, out var routeTarget)) return Encoding.Latin1.GetString(Error_(500).Body);
        x.Params = match.Params!;
        try { CallEntry(routeTarget.Index, x); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            onHandlerError(routeTarget.Name, e.Message);
            return Encoding.Latin1.GetString(Error_(500).Body);
        }
        return Encoding.Latin1.GetString(ResponseOf(x).Body);
    }

    private static RestResponse Error_(int status, params KeyValuePair<string, string>[] extra) => Http.ErrorResponse(status, extra);

    /// <summary>The transport-independent core. Not synchronised: the transport serialises calls.</summary>
    public RestResponse Dispatch(RestRequest request)
    {
        EnsureDispatchReady();
        int mark = request.Target.IndexOf('?');
        string rawPath = mark < 0 ? request.Target : request.Target[..mark], queryText = mark < 0 ? "" : request.Target[(mark + 1)..];
        string? path = Router.PercentDecode(rawPath);
        if (path is null) return Error_(400);
        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        if (queryText.Length > 0)
            foreach (string pair in queryText.Split('&'))
            {
                if (pair.Length == 0) continue;
                int eq = pair.IndexOf('=');
                string? key = Router.PercentDecode(eq < 0 ? pair : pair[..eq], true), value = Router.PercentDecode(eq < 0 ? "" : pair[(eq + 1)..], true);
                if (key is null || value is null) return Error_(400);
                query.TryAdd(key, value);
            }
        var match = Table.Match(request.Method, rawPath);
        if (match.Status == 404) return Error_(404);
        if (match.Status == 405) return Error_(405, new KeyValuePair<string, string>("Allow", match.Allow!));
        if (!entryIndex.TryGetValue(match.Route!.Annotation, out var target)) throw Host("rest: no program is serving (call rest_serve first)");
        var (index, name) = target;
        var x = new Exchange(request, match.Params!, query, path, State);
        try { CallEntry(index, x); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            onHandlerError(name, e.Message);
            return Error_(500);
        }
        return ResponseOf(x);
    }
}
