using System.Text;
using System.Text.RegularExpressions;
using Acornima;
using Acornima.Ast;

namespace LMP.Core.Youtube.Bridge.Common;

/// <summary>
/// Provides high-performance player parsing and modification based on Acornima AST.
/// Uses a lexical scope analyzer to achieve maximum JS code compression (down to 10-15 KB).
/// </summary>
/// <remarks>
/// <para>
/// <b>YouTube deobfuscation architecture:</b>
/// <list type="bullet">
///   <item>
///     <b>URL constructor (<c>expressionCode</c>):</b> Located via direct C# AST pattern matching
///     (call marker <c>url.set("alr", "yes")</c>, including nested blocks and string-table constants).
///     Returns a <c>goog.Uri</c> instance.
///   </item>
///   <item>
///     <b>Signature (Sig) decryption:</b> Executed synchronously right inside the constructor call 
///     when passing the encrypted token as the third argument: <c>fn(url, "s", sig)</c>.
///   </item>
///   <item>
///     <b>N-Token decryption:</b> The token is set on the object via <c>url.set("n", n)</c>. 
///     The n-token deobfuscation algorithm is embedded in one of the anonymous methods on the prototype of the created object. 
///     The solver probes the object's methods along the prototype chain (<c>url[key]()</c>) until the 
///     value of <c>url.get("n")</c> changes, after which it immediately terminates iteration.
///   </item>
/// </list>
/// </para>
/// </remarks>
public static partial class YoutubeAstSolver
{
    private const string SetupScript = """
    if (typeof globalThis.__log === "undefined") {
        globalThis.__log = function() {};
    }
    if (typeof globalThis.setTimeout === "undefined") { globalThis.setTimeout = function() { return 0; }; }
    if (typeof globalThis.clearTimeout === "undefined") { globalThis.clearTimeout = function() {}; }
    if (typeof globalThis.setInterval === "undefined") { globalThis.setInterval = function() { return 0; }; }
    if (typeof globalThis.clearInterval === "undefined") { globalThis.clearInterval = function() {}; }
    if (typeof globalThis.performance === "undefined") { globalThis.performance = { now: function() { return Date.now(); } }; }
    globalThis._result = globalThis._result || {};

    globalThis._yt_player = globalThis._yt_player || {};
    (function() {
        var stsVal = typeof globalThis.__sts !== "undefined" ? globalThis.__sts : 0;
        globalThis._yt_player.sts = stsVal;
        globalThis._yt_player.signatureTimestamp = stsVal;
    })();

    if (typeof globalThis.g === "undefined") {
        try {
            var _gFallback = function() {}; 
            _gFallback.prototype = {};
            Object.defineProperty(globalThis, 'g', {
                value: new Proxy(globalThis._yt_player, {
                    get: function(t, p) {
                        if (p === 'then') return void 0;
                        if (typeof p === 'symbol') return void 0;
                        if (p in t) return t[p];
                        return _gFallback;
                    },
                    set: function(t, p, v) { t[p] = v; return true; },
                    has: function() { return true; }
                }),
                writable: true,
                configurable: true,
                enumerable: true
            });
        } catch (e) {
            globalThis.g = globalThis._yt_player;
        }
    }

    (function() {
        var URLPolyfill = function(url, base) {
            var absoluteUrl = url;
            if (base) {
                if (url.startsWith("/")) {
                    var originMatch = base.match(/^https?:\/\/[^\/]+/);
                    absoluteUrl = (originMatch ? originMatch[0] : "") + url;
                } else if (!url.startsWith("http")) {
                    absoluteUrl = base.replace(/\/?[^\/]*$/, "/") + url;
                }
            }
            
            var match = absoluteUrl.match(/^(https?:)\/\/([^\/?#]+)([^?#]*)(?:\?([^#]*))?(?:#(.*))?$/);
            if (!match) throw new Error("Invalid URL: " + url);
            
            this.protocol = match[1];
            this.host = match[2];
            this.hostname = match[2].split(":")[0];
            this.pathname = match[3] || "/";
            this.search = match[4] ? "?" + match[4] : "";
            this.hash = match[5] ? "#" + match[5] : "";
            this.href = absoluteUrl;
            this.origin = this.protocol + "//" + this.host;
        };
        URLPolyfill.prototype.toString = function() { return this.href; };

        function defineGlobal(name, val) {
            try {
                Object.defineProperty(globalThis, name, {
                    value: val,
                    writable: true,
                    configurable: true,
                    enumerable: true
                });
            } catch(e) {
                globalThis[name] = val;
            }
        }

        defineGlobal('URL', URLPolyfill);
        defineGlobal('location', new URLPolyfill("https://www.youtube.com/watch?v=bMD38TVNUF8"));
        defineGlobal('self', globalThis);
        defineGlobal('window', globalThis);
        defineGlobal('top', globalThis);
        defineGlobal('parent', globalThis);
        defineGlobal('document', Object.create(null));
        defineGlobal('navigator', Object.create(null));
    })();

    if (typeof globalThis.XMLHttpRequest === "undefined") {
        globalThis.XMLHttpRequest = { prototype: {} };
    }

    globalThis.console = {
        log: function() {
            var msg = Array.prototype.slice.call(arguments).join(' ');
            globalThis.__log("[JS console.log] " + msg);
        },
        error: function() {
            var msg = Array.prototype.slice.call(arguments).join(' ');
            globalThis.__log("[JS console.error] " + msg);
        }
    };
    """;

    /// <summary>
    /// Parses and preprocesses the JS player, stripping all unused components using Scope-Aware Tree Shaking.
    /// Reduces the resulting code size from 2.5 MB to ~10-15 KB.
    /// </summary>
    /// <param name="baseJs">The full source code of base.js.</param>
    /// <returns>Preprocessed and optimized JS code.</returns>
    public static string PreprocessPlayer(string baseJs)
    {
        Log.Debug($"[AstSolver] Preprocessing player script. Length: {baseJs.Length / 1024} KB");

        var stsMatch = StsRegex().Match(baseJs);
        string sts = stsMatch.Success ? stsMatch.Groups[1].Value : "1337";
        Log.Debug($"[AstSolver] Extracted Signature Timestamp (STS): {sts}");

        // In Acornima 1.1+ and 1.6.2+, heavy .NET regex compilation is disabled by default
        // unless an OnRegExp callback is provided. This eliminates unnecessary SOH allocations,
        // doubles parsing speed, and suppresses CS0618 compiler warnings.
        var parser = new Parser(new ParserOptions
        {
            Tolerant = false
        });
        var program = parser.ParseScript(baseJs);

        var body = program.Body;
        Node? iifeNode = null;
        FunctionExpression? iifeFunc = null;
        int iifeIndex = -1;

        for (int i = 0; i < body.Count; i++)
        {
            var node = body[i];
            if (node is ExpressionStatement es && es.Expression is CallExpression ce)
            {
                var callee = ce.Callee;
                while (callee is ParenthesizedExpression pe)
                {
                    callee = pe.Expression;
                }
                if (callee is FunctionExpression fe && fe.Body is not null)
                {
                    iifeNode = node;
                    iifeFunc = fe;
                    iifeIndex = i;
                    break;
                }
            }
        }

        if (iifeNode is null || iifeFunc is null)
        {
            throw new InvalidOperationException("Unexpected player structure: Failed to locate main IIFE wrapper.");
        }

        var targetStatements = iifeFunc.Body.Body;
        var plainStatements = new List<Statement>(targetStatements.Count);

        for (int i = 0; i < targetStatements.Count; i++)
        {
            var node = targetStatements[i];

            if (i == 0 && node is VariableDeclaration vd && vd.Declarations.Count == 1 &&
                vd.Declarations[0].Id is Identifier id && id.Name == "window")
            {
                continue;
            }

            if (node is ExpressionStatement exprEs)
            {
                if (exprEs.Expression is AssignmentExpression or Literal
                    || IsPrototypeInheritanceCall(exprEs.Expression, out _))
                {
                    plainStatements.Add(node);
                }
            }
            else
            {
                plainStatements.Add(node);
            }
        }

        var globalStringTables = CollectStringTables(plainStatements);

        // --- SCOPE-AWARE TREE SHAKING + SINGLE-PASS SOLVER EXTRACTION ---
        var declaredToStmt = new Dictionary<string, List<Statement>>(plainStatements.Count, StringComparer.Ordinal);
        var tempDeclared = new HashSet<string>(16, StringComparer.Ordinal);
        var requiredIdentifiers = new HashSet<string>(32, StringComparer.Ordinal);
        var prototypeAliases = new Dictionary<string, (string Owner, Statement AliasStmt)>(StringComparer.Ordinal);
        var nSolvers = new List<string>(2);
        var sigSolvers = new List<string>(2);
        int solverCount = 0;

        for (int i = 0; i < plainStatements.Count; i++)
        {
            var stmt = plainStatements[i];
            tempDeclared.Clear();
            RecordPrototypeAlias(stmt, globalStringTables, prototypeAliases);
            CollectDeclaredIdentifiers(stmt, tempDeclared, globalStringTables, prototypeAliases, out var aliasedProtoStmt);

            foreach (var name in tempDeclared)
            {
                if (!declaredToStmt.TryGetValue(name, out var list))
                {
                    list = [];
                    declaredToStmt[name] = list;
                }
                if (aliasedProtoStmt is not null && !list.Contains(aliasedProtoStmt))
                {
                    list.Add(aliasedProtoStmt);
                }
                list.Add(stmt);
            }

            var solver = TryExtractSolver(stmt, baseJs, globalStringTables);
            if (solver is not null)
            {
                solverCount++;
                nSolvers.Add(MakeSolver(solver, "n"));
                sigSolvers.Add(MakeSolver(solver, "sig"));
                foreach (var name in tempDeclared)
                    requiredIdentifiers.Add(name);
                Log.Info($"[AstSolver] Successfully extracted solver at statement index {i}");
            }
        }

        List<Statement> shakenStatements;
        if (solverCount > 0)
        {
            var topLevelNames = new HashSet<string>(declaredToStmt.Keys, StringComparer.Ordinal);
            var includedStatements = new HashSet<Statement>(plainStatements.Count);
            var queue = new Queue<string>(requiredIdentifiers);
            var visitedIdentifiers = new HashSet<string>(requiredIdentifiers, StringComparer.Ordinal);
            var collector = new ScopeCollector(topLevelNames);

            while (queue.Count > 0)
            {
                var id = queue.Dequeue();

                if (declaredToStmt.TryGetValue(id, out var stmts))
                {
                    foreach (var stmt in stmts)
                    {
                        if (includedStatements.Add(stmt))
                        {
                            var referenced = collector.Analyze(stmt);

                            foreach (var refId in referenced)
                            {
                                if (visitedIdentifiers.Add(refId))
                                {
                                    queue.Enqueue(refId);
                                }
                            }
                        }
                    }
                }
            }

            shakenStatements = new List<Statement>(includedStatements.Count);
            foreach (var stmt in plainStatements)
            {
                if (includedStatements.Contains(stmt))
                {
                    shakenStatements.Add(stmt);
                }
            }

            Log.Info($"[AstSolver] Tree shaking complete. Reduced statements from {plainStatements.Count} to {shakenStatements.Count}");
        }
        else
        {
            Log.Warn("[AstSolver] No solver statements found! Falling back to full player code.");
            shakenStatements = plainStatements;
        }

        // 32 KB (64 KB in bytes) is guaranteed to fit in SOH (< 85,000 bytes),
        // avoiding direct allocation of a 1 MB buffer in LOH when building a 15 KB script.
        var sb = new StringBuilder(32 * 1024);

        sb.Append("globalThis.__sts = ").Append(sts).AppendLine(";");
        sb.AppendLine(SetupScript);

        for (int i = 0; i < iifeIndex; i++)
        {
            var stmt = body[i];
            sb.Append(baseJs.AsSpan(stmt.Start, stmt.End - stmt.Start)).AppendLine(";");
        }

        int headerStart = iifeNode.Start;
        int headerEnd = iifeFunc.Body.Start + 1;
        sb.Append(baseJs.AsSpan(headerStart, headerEnd - headerStart)).AppendLine();

        for (int i = 0; i < shakenStatements.Count; i++)
        {
            var stmt = shakenStatements[i];
            int start = stmt.Start;
            int end = stmt.End;
            sb.Append(baseJs.AsSpan(start, end - start));
            sb.AppendLine(";");
        }

        AppendSolverAssignments(sb, "n", nSolvers);
        AppendSolverAssignments(sb, "sig", sigSolvers);

        int footerStart = iifeFunc.Body.End - 1;
        int footerEnd = iifeNode.End;
        sb.Append(baseJs.AsSpan(footerStart, footerEnd - footerStart)).AppendLine();

        var result = sb.ToString();

#if DEBUG
        try
        {
            var debugPath = Path.Combine(G.Folder.Logs, $"player_debug_{sts}.js");
            AtomicFile.WriteText(debugPath, result, createBackup: false);
            Log.Info($"[AstSolver] Preprocessed raw JS written to: {debugPath}");
        }
        catch (Exception ex)
        {
            Log.Warn($"[AstSolver] Failed to write raw JS debug file: {ex.Message}");
        }
#endif

        Log.Debug($"[AstSolver] Preprocessing complete. Final size: {result.Length / 1024} KB. Solvers - N: {nSolvers.Count}, Sig: {sigSolvers.Count}");
        return result;
    }

    /// <summary>
    /// Tracks sequential Closure Compiler prototype aliases (e.g. <c>g.k = Base.prototype;</c>
    /// or <c>var p = Base.prototype;</c>) so subsequent alias assignments retain both the
    /// alias setup and the method definition when <c>Base</c> is kept by tree-shaking.
    /// </summary>
    private static void RecordPrototypeAlias(
        Statement stmt,
        Dictionary<string, string?[]> globalStringTables,
        Dictionary<string, (string Owner, Statement AliasStmt)> prototypeAliases)
    {
        if (stmt is ExpressionStatement
        {
            Expression: AssignmentExpression { Operator: Operator.Assignment } ae
        })
        {
            var aliasPath = GetMemberPath(ae.Left);
            if (aliasPath is null) return;

            if (ae.Right is MemberExpression rightMe && TryGetExactPrototypeOwner(rightMe, globalStringTables) is { } owner)
            {
                prototypeAliases[aliasPath] = (owner, stmt);
            }
            else
            {
                prototypeAliases.Remove(aliasPath);
            }
        }
        else if (stmt is VariableDeclaration vd)
        {
            for (int i = 0; i < vd.Declarations.Count; i++)
            {
                var decl = vd.Declarations[i];
                if (decl.Id is not Identifier id) continue;

                if (decl.Init is MemberExpression initMe && TryGetExactPrototypeOwner(initMe, globalStringTables) is { } owner)
                {
                    prototypeAliases[id.Name] = (owner, stmt);
                }
                else
                {
                    prototypeAliases.Remove(id.Name);
                }
            }
        }
    }

    private static string? TryGetExactPrototypeOwner(
        MemberExpression me,
        Dictionary<string, string?[]> globalStringTables)
    {
        bool isPrototypeSegment = me.Computed
            ? string.Equals(
                TryResolveStringConstant(me.Property, globalStringTables, localStringTables: null),
                "prototype",
                StringComparison.Ordinal)
            : me.Property is Identifier { Name: "prototype" };

        return isPrototypeSegment ? GetMemberPath(me.Object) : null;
    }

    /// <summary>
    /// Recursively collects identifiers declared or initialized within the scope of a node.
    /// Prevents false capture of used variables from right-hand side expressions.
    /// </summary>
    private static void CollectDeclaredIdentifiers(
        Node? node,
        HashSet<string> declared,
        Dictionary<string, string?[]> globalStringTables,
        Dictionary<string, (string Owner, Statement AliasStmt)> prototypeAliases,
        out Statement? aliasedProtoStmt)
    {
        aliasedProtoStmt = null;
        if (node is null) return;

        switch (node)
        {
            case VariableDeclaration vd:
                foreach (var decl in vd.Declarations)
                {
                    CollectDeclaredIdentifiers(decl.Id, declared, globalStringTables, prototypeAliases, out _);
                }
                break;
            case VariableDeclarator vdr:
                CollectDeclaredIdentifiers(vdr.Id, declared, globalStringTables, prototypeAliases, out _);
                break;
            case FunctionDeclaration fd:
                if (fd.Id is not null)
                {
                    declared.Add(fd.Id.Name);
                }
                break;
            case ClassDeclaration cd:
                if (cd.Id is not null)
                {
                    declared.Add(cd.Id.Name);
                }
                break;
            case ExpressionStatement es:
                if (es.Expression is AssignmentExpression ae && ae.Operator == Operator.Assignment)
                {
                    if (ae.Left is MemberExpression me)
                    {
                        var path = !me.Computed ? GetMemberPath(me) : null;
                        if (path is not null)
                        {
                            // Bind sequential prototype alias writes (e.g. g.k.foo = ...) to the current owner.
                            if (GetMemberPath(me.Object) is { } objPath
                                && prototypeAliases.TryGetValue(objPath, out var aliasEntry))
                            {
                                declared.Add(aliasEntry.Owner);
                                aliasedProtoStmt = aliasEntry.AliasStmt;
                                break;
                            }

                            declared.Add(path);
                            // Bind prototype assignments (e.g. Base.prototype.addOnDisposeCallback = ...)
                            // to their owning constructor so tree-shaking retains them with Base/Sub.
                            const string protoSuffix = ".prototype";
                            int protoIdx = path.IndexOf(protoSuffix, StringComparison.Ordinal);
                            if (protoIdx > 0 && (protoIdx + protoSuffix.Length == path.Length || path[protoIdx + protoSuffix.Length] == '.'))
                            {
                                declared.Add(path[..protoIdx]);
                            }
                            break;
                        }

                        if (TryGetPrototypeOwner(me, globalStringTables) is { } protoOwner)
                        {
                            // Bind computed prototype assignments (e.g. g.ur[aa[9]][aa[19]] = ..., g.ur[aa[9]].foo = ...)
                            // to their owning constructor so tree-shaking does not drop Uri.prototype.set/get/clone.
                            declared.Add(protoOwner);
                            break;
                        }

                        // Bind computed writes on a prototype alias (e.g. g.k[aa[19]] = ...) to the current owner.
                        if (GetMemberPath(me.Object) is { } computedObjPath
                            && prototypeAliases.TryGetValue(computedObjPath, out var computedAlias))
                        {
                            declared.Add(computedAlias.Owner);
                            aliasedProtoStmt = computedAlias.AliasStmt;
                            break;
                        }
                    }
                    CollectDeclaredIdentifiers(ae.Left, declared, globalStringTables, prototypeAliases, out _);
                }
                else if (IsPrototypeInheritanceCall(es.Expression, out var inheritedTarget) && inheritedTarget is not null)
                {
                    declared.Add(inheritedTarget);
                }
                break;
            case AssignmentExpression aee when aee.Operator == Operator.Assignment:
                CollectDeclaredIdentifiers(aee.Left, declared, globalStringTables, prototypeAliases, out _);
                break;
            case MemberExpression me:
                var fullPath = GetMemberPath(me);
                if (fullPath is not null)
                    declared.Add(fullPath);   // "g.abc" instead of "g"
                else
                {
                    // computed access: g[x] — fallback to root
                    var root = GetRootIdentifier(me);
                    if (root is not null)
                        declared.Add(root);
                }
                break;
            case Identifier id:
                declared.Add(id.Name);
                break;
            case ObjectPattern op:
                foreach (var prop in op.Properties)
                {
                    if (prop is Property p) CollectDeclaredIdentifiers(p.Value, declared, globalStringTables, prototypeAliases, out _);
                    else if (prop is RestElement r) CollectDeclaredIdentifiers(r.Argument, declared, globalStringTables, prototypeAliases, out _);
                }
                break;
            case ArrayPattern ap:
                foreach (var el in ap.Elements)
                {
                    CollectDeclaredIdentifiers(el, declared, globalStringTables, prototypeAliases, out _);
                }
                break;
            case AssignmentPattern asp:
                CollectDeclaredIdentifiers(asp.Left, declared, globalStringTables, prototypeAliases, out _);
                break;
            case RestElement re:
                CollectDeclaredIdentifiers(re.Argument, declared, globalStringTables, prototypeAliases, out _);
                break;
        }
    }

    /// <summary>
    /// Extracts the owning constructor path for computed prototype assignments such as
    /// <c>g.ur[aa[9]][aa[19]] = ...</c>, <c>g.ur.prototype[aa[19]] = ...</c>, or <c>g.ur["prototype"]["set"] = ...</c>.
    /// </summary>
    private static string? TryGetPrototypeOwner(
        MemberExpression member,
        Dictionary<string, string?[]> globalStringTables)
    {
        Node? current = member;
        while (current is MemberExpression me)
        {
            bool isPrototypeSegment = me.Computed
                ? string.Equals(
                    TryResolveStringConstant(me.Property, globalStringTables, localStringTables: null),
                    "prototype",
                    StringComparison.Ordinal)
                : me.Property is Identifier { Name: "prototype" };

            if (isPrototypeSegment)
            {
                return GetMemberPath(me.Object);
            }

            current = me.Object;
        }

        return null;
    }

    private static string? GetRootIdentifier(Node? node)
    {
        while (node is MemberExpression me)
        {
            node = me.Object;
        }
        return node is Identifier id ? id.Name : null;
    }

    /// <summary>
    /// Builds the full path of a MemberExpression: g.abc → "g.abc", g.k.xyz → "g.k.xyz".
    /// Returns null for computed access (g[x]) and non-identifiers (f().abc).
    /// </summary>
    private static string? GetMemberPath(Node? node)
    {
        if (node is Identifier id) return id.Name;
        if (node is MemberExpression me && !me.Computed && me.Property is Identifier prop)
        {
            var objPath = GetMemberPath(me.Object);
            return objPath is not null ? $"{objPath}.{prop.Name}" : null;
        }
        return null;
    }

    /// <summary>
    /// Lexical Scope Analyzer for granular exclusion of local variables.
    /// Prevents false capture of global dependencies when short names (a, b, c) collide.
    /// </summary>
    private sealed class ScopeCollector(HashSet<string> topLevelDeclared)
    {
        private readonly HashSet<string> _topLevelDeclared = topLevelDeclared;
        private readonly HashSet<string> _referenced = new(32, StringComparer.Ordinal);
        private readonly List<HashSet<string>> _scopes = [];
        private int _scopeDepth;

        public HashSet<string> Analyze(Node node)
        {
            _referenced.Clear();
            _scopeDepth = 0;
            Visit(node);
            return _referenced;
        }

        private void PushScope()
        {
            if (_scopeDepth < _scopes.Count)
            {
                _scopes[_scopeDepth].Clear();
            }
            else
            {
                _scopes.Add(new HashSet<string>(StringComparer.Ordinal));
            }
            _scopeDepth++;
        }

        private void PopScope()
        {
            if (_scopeDepth > 0)
            {
                _scopeDepth--;
            }
        }

        private void DeclareLocal(string name)
        {
            if (_scopeDepth > 0)
            {
                _scopes[_scopeDepth - 1].Add(name);
            }
        }

        private bool IsLocal(string name)
        {
            for (int i = _scopeDepth - 1; i >= 0; i--)
            {
                if (_scopes[i].Contains(name)) return true;
            }
            return false;
        }

        private void Visit(Node? node)
        {
            if (node is null) return;

            if (node is IFunction func)
            {
                PushScope();
                foreach (var param in func.Params)
                {
                    DeclarePattern(param);
                }
                Visit(func.Body);
                PopScope();
                return;
            }

            if (node is VariableDeclaration vd)
            {
                foreach (var decl in vd.Declarations)
                {
                    Visit(decl.Init);
                    DeclarePattern(decl.Id);
                }
                return;
            }

            if (node is Identifier id)
            {
                var name = id.Name;
                if (_topLevelDeclared.Contains(name) && !IsLocal(name))
                {
                    _referenced.Add(name);
                }
                return;
            }

            if (node is MemberExpression me)
            {
                // Try full path: g.abc → "g.abc"
                if (!me.Computed)
                {
                    var fullPath = GetMemberPath(me);
                    if (fullPath is not null && _topLevelDeclared.Contains(fullPath))
                    {
                        _referenced.Add(fullPath);
                        return;  // Exact hit — do not traverse down to root
                    }
                }

                // Fallback: traverse down to object
                // g.unknown (undeclared) → Visit(g) → pulls only "var g = ..."
                // g[x] (computed) → Visit(g) + Visit(x)
                Visit(me.Object);
                if (me.Computed)
                    Visit(me.Property);
                return;
            }

            if (node is Property prop)
            {
                if (prop.Computed)
                {
                    Visit(prop.Key);
                }
                Visit(prop.Value);
                return;
            }

            foreach (var child in node.ChildNodes)
            {
                Visit(child);
            }
        }

        private void DeclarePattern(Node node)
        {
            if (node is Identifier id)
            {
                DeclareLocal(id.Name);
            }
            else if (node is ObjectPattern op)
            {
                foreach (var prop in op.Properties)
                {
                    if (prop is Property p) DeclarePattern(p.Value);
                    else if (prop is RestElement r) DeclarePattern(r.Argument);
                }
            }
            else if (node is ArrayPattern ap)
            {
                foreach (var el in ap.Elements)
                {
                    if (el is not null) DeclarePattern(el);
                }
            }
            else if (node is AssignmentPattern asp)
            {
                DeclarePattern(asp.Left);
            }
            else if (node is RestElement re)
            {
                DeclarePattern(re.Argument);
            }
        }
    }

    /// <summary>
    /// Recognizes top-level prototype inheritance helper calls like <c>g.z(Sub, Base);</c>
    /// (yt-dlp/ejs#79/#81) where callee and both arguments are non-computed identifiers/member paths.
    /// </summary>
    private static bool IsPrototypeInheritanceCall(Expression expr, out string? subTarget)
    {
        subTarget = null;
        if (expr is CallExpression { Optional: false } ce
            && ce.Arguments.Count == 2
            && GetMemberPath(ce.Callee) is not null
            && ce.Arguments[0] is Expression subArg
            && GetMemberPath(subArg) is { } subPath
            && ce.Arguments[1] is Expression baseArg
            && GetMemberPath(baseArg) is not null)
        {
            subTarget = subPath;
            return true;
        }
        return false;
    }

    private static Dictionary<string, string?[]> CollectStringTables(List<Statement> statements)
    {
        var tables = new Dictionary<string, string?[]>(StringComparer.Ordinal);
        for (int i = 0; i < statements.Count; i++)
        {
            TryRecordStringTable(statements[i], tables);
        }
        return tables;
    }

    private static void TryRecordStringTable(Statement stmt, Dictionary<string, string?[]> tables)
    {
        if (stmt is VariableDeclaration vd)
        {
            for (int i = 0; i < vd.Declarations.Count; i++)
            {
                var decl = vd.Declarations[i];
                if (decl.Id is Identifier id && TryExtractStringArray(decl.Init) is { } arr)
                {
                    tables[id.Name] = arr;
                }
            }
        }
        else if (stmt is ExpressionStatement
        {
            Expression: AssignmentExpression { Operator: Operator.Assignment, Left: Identifier leftId } ae
        })
        {
            if (TryExtractStringArray(ae.Right) is { } arr)
            {
                tables[leftId.Name] = arr;
            }
        }
    }

    private static string?[]? TryExtractStringArray(Expression? expr)
    {
        if (expr is CallExpression
        {
            Optional: false,
            Callee: MemberExpression
            {
                Computed: false,
                Optional: false,
                Object: Literal { Value: string source },
                Property: Identifier { Name: "split" }
            }
        } ce && ce.Arguments.Count == 1 && ce.Arguments[0] is Literal { Value: string sep })
        {
            return source.Split(sep);
        }

        if (expr is ArrayExpression ae && ae.Elements.Count > 0)
        {
            var result = new string?[ae.Elements.Count];
            bool anyString = false;
            for (int i = 0; i < ae.Elements.Count; i++)
            {
                if (ae.Elements[i] is Literal { Value: string s })
                {
                    result[i] = s;
                    anyString = true;
                }
            }
            return anyString ? result : null;
        }

        return null;
    }

    private static string? TryExtractSolver(
        Statement node,
        string baseJs,
        Dictionary<string, string?[]> globalStringTables)
    {
        if (node is FunctionDeclaration { Async: false, Id: not null, Body: not null } fd)
        {
            if (BodyHasAlrYesMarker(fd.Body, globalStringTables))
                return CreateSolver(baseJs[fd.Id.Start..fd.Id.End]);
            return null;
        }

        if (node is ExpressionStatement
        {
            Expression: AssignmentExpression
            {
                Operator: Operator.Assignment,
                Left: Identifier or MemberExpression,
                Right: FunctionExpression { Async: false, Body: not null } fe
            } ae
        })
        {
            if (BodyHasAlrYesMarker(fe.Body, globalStringTables))
                return CreateSolver(baseJs[ae.Left.Start..ae.Left.End]);
            return null;
        }

        if (node is VariableDeclaration vd)
        {
            for (int i = 0; i < vd.Declarations.Count; i++)
            {
                var decl = vd.Declarations[i];
                if (decl.Id is Identifier && decl.Init is FunctionExpression { Async: false, Body: not null } varFe
                    && BodyHasAlrYesMarker(varFe.Body, globalStringTables))
                {
                    return CreateSolver(baseJs[decl.Id.Start..decl.Id.End]);
                }
            }
        }

        return null;
    }

    private static bool BodyHasAlrYesMarker(
        BlockStatement body,
        Dictionary<string, string?[]> globalStringTables)
    {
        Dictionary<string, string?[]>? localStringTables = null;
        var stmts = body.Body;

        for (int i = 0; i < stmts.Count; i++)
        {
            var stmt = stmts[i];
            if (stmt is VariableDeclaration)
            {
                localStringTables ??= new Dictionary<string, string?[]>(StringComparer.Ordinal);
                TryRecordStringTable(stmt, localStringTables);
            }

            if (ContainsAlrYesSetCall(stmt, globalStringTables, localStringTables))
                return true;
        }

        return false;
    }

    private static bool ContainsAlrYesSetCall(
        Statement stmt,
        Dictionary<string, string?[]> globalStringTables,
        Dictionary<string, string?[]>? localStringTables)
    {
        switch (stmt)
        {
            case ExpressionStatement es:
                // Only match standalone ExpressionStatement calls; never descend into LogicalExpression
                // (e.g. `d.get("alr") || d.set("alr","yes")` in player helpers like g.GI).
                return IsAlrYesSetCall(es.Expression, globalStringTables, localStringTables);

            case BlockStatement bs:
                for (int i = 0; i < bs.Body.Count; i++)
                {
                    if (ContainsAlrYesSetCall(bs.Body[i], globalStringTables, localStringTables))
                        return true;
                }
                return false;

            case IfStatement ifs:
                return ContainsAlrYesSetCall(ifs.Consequent, globalStringTables, localStringTables)
                    || (ifs.Alternate is not null && ContainsAlrYesSetCall(ifs.Alternate, globalStringTables, localStringTables));

            case TryStatement ts:
                return ContainsAlrYesSetCall(ts.Block, globalStringTables, localStringTables)
                    || (ts.Handler?.Body is not null && ContainsAlrYesSetCall(ts.Handler.Body, globalStringTables, localStringTables))
                    || (ts.Finalizer is not null && ContainsAlrYesSetCall(ts.Finalizer, globalStringTables, localStringTables));

            default:
                return false;
        }
    }

    private static bool IsAlrYesSetCall(
        Expression expr,
        Dictionary<string, string?[]> globalStringTables,
        Dictionary<string, string?[]>? localStringTables)
    {
        if (expr is not CallExpression
        {
            Optional: false,
            Callee: MemberExpression { Optional: false, Object: Identifier }
        } ce || ce.Arguments.Count != 2)
        {
            return false;
        }

        return string.Equals(
                   TryResolveStringConstant(ce.Arguments[0], globalStringTables, localStringTables),
                   "alr",
                   StringComparison.Ordinal)
            && string.Equals(
                   TryResolveStringConstant(ce.Arguments[1], globalStringTables, localStringTables),
                   "yes",
                   StringComparison.Ordinal);
    }

    private static string? TryResolveStringConstant(
        Node arg,
        Dictionary<string, string?[]> globalStringTables,
        Dictionary<string, string?[]>? localStringTables)
    {
        if (arg is Literal { Value: string s })
            return s;

        if (arg is MemberExpression
        {
            Computed: true,
            Optional: false,
            Object: Identifier arrId,
            Property: Literal numLit
        })
        {
            int idx = numLit.Value switch
            {
                int i => i,
                long l when l is >= 0 and <= int.MaxValue => (int)l,
                double d when d is >= 0 and <= int.MaxValue && Math.Truncate(d) == d => (int)d,
                _ => -1
            };

            if (idx < 0) return null;

            if (localStringTables is not null
                && localStringTables.TryGetValue(arrId.Name, out var localArr)
                && (uint)idx < (uint)localArr.Length)
            {
                return localArr[idx];
            }

            if (globalStringTables.TryGetValue(arrId.Name, out var globalArr)
                && (uint)idx < (uint)globalArr.Length)
            {
                return globalArr[idx];
            }
        }

        return null;
    }

    /// <summary>
    /// Creates a cached JS solver factory for bypass deobfuscation.
    /// Caches the discovered prototype method key for <c>n</c>/<c>sig</c> after the first call,
    /// avoiding repeated prototype-chain traversal on every track.
    /// </summary>
    /// <param name="expressionCode">Signature of the extracted method.</param>
    /// <returns>JS factory expression returning the solver function.</returns>
    private static string CreateSolver(string expressionCode)
    {
        return $$"""
        (() => {
          let cachedNKey = null;
          let cachedSigKey = null;
          const ignored = { constructor: 1, set: 1, get: 1, clone: 1, toString: 1, toJSON: 1 };
          return ({sig, n}) => {
            const decodedSig = sig ? (sig.indexOf('%') >= 0 ? decodeURIComponent(sig) : sig) : undefined;
            const url = ({{expressionCode}})("https://www.youtube.com/watch?v=bMD38TVNUF8", "s", decodedSig);
            if (n) {
              url.set("n", n);
            }

            const prevS = url.get("s");
            const prevN = url.get("n");
            const needS = decodedSig !== undefined && prevS === decodedSig;
            const needN = n !== undefined && prevN === n;

            if (needS || needN) {
              let solved = false;
              const hintKey = needN ? cachedNKey : cachedSigKey;
              if (hintKey !== null) {
                try {
                  if (typeof url[hintKey] === "function") {
                    url[hintKey]();
                    const sAfter = url.get("s");
                    const nAfter = url.get("n");
                    const sOk = !needS || (typeof sAfter === "string" && sAfter.length > 0 && sAfter !== decodedSig);
                    const nOk = !needN || (typeof nAfter === "string" && nAfter.length > 0 && nAfter !== n);
                    if (sOk && nOk) {
                      solved = true;
                    } else {
                      if (needS && sAfter !== decodedSig) url.set("s", decodedSig);
                      if (needN && nAfter !== n) url.set("n", n);
                    }
                  }
                } catch (e) {
                  try {
                    if (needS) url.set("s", decodedSig);
                    if (needN) url.set("n", n);
                  } catch (e2) {}
                }
              }

              if (!solved) {
                let curr = url;
                while (curr && curr !== Object.prototype && !solved) {
                  const keys = Object.getOwnPropertyNames(curr);
                  for (let i = 0; i < keys.length; i++) {
                    const key = keys[i];
                    if (ignored[key]) continue;
                    try {
                      if (typeof url[key] === "function") {
                        url[key]();
                        const sAfter = url.get("s");
                        const nAfter = url.get("n");
                        const sChanged = needS && typeof sAfter === "string" && sAfter.length > 0 && sAfter !== decodedSig;
                        const nChanged = needN && typeof nAfter === "string" && nAfter.length > 0 && nAfter !== n;
                        if (sChanged || nChanged) {
                          if (nChanged) cachedNKey = key;
                          if (sChanged) cachedSigKey = key;
                          solved = true;
                          break; // CRITICAL: Stop calling subsequent functions to avoid re-scrambling!
                        }
                        // Restore inputs mutated by a rejected decoy before trying the next method.
                        if (needS && sAfter !== decodedSig) url.set("s", decodedSig);
                        if (needN && nAfter !== n) url.set("n", n);
                      }
                    } catch (e) {
                      try {
                        if (needS) url.set("s", decodedSig);
                        if (needN) url.set("n", n);
                      } catch (e2) {}
                    }
                  }
                  curr = Object.getPrototypeOf(curr);
                }
              }
            }

            const s = url.get("s");
            return {
              sig: s ? (s.indexOf('%') >= 0 ? decodeURIComponent(s) : s) : null,
              n: url.get("n") ?? null
            };
          };
        })()
        """;
    }

    private static string MakeSolver(string solverFactoryCode, string identName)
    {
        return $$"""
        (() => {
          const _solver = {{solverFactoryCode}};
          return ({{identName}}) => _solver({
            {{identName}}: {{identName}}
          }).{{identName}};
        })()
        """;
    }

    private static void AppendSolverAssignments(StringBuilder sb, string resultKey, List<string> solvers)
    {
        if (solvers.Count == 0)
        {
            Log.Warn($"[AstSolver] Warning: No solvers extracted for key '{resultKey}'");
            return;
        }

        sb.Append("globalThis._result.").Append(resultKey).AppendLine(" = (() => {");
        sb.AppendLine("  const _generators = [");
        for (int i = 0; i < solvers.Count; i++)
        {
            sb.Append(solvers[i]);
            if (i < solvers.Count - 1) sb.Append(',');
            sb.AppendLine();
        }
        sb.AppendLine("  ];");
        sb.AppendLine("  return (_input) => {");
        sb.AppendLine("    const _results = new Set();");
        sb.AppendLine("    const errors = [];");
        sb.AppendLine("    for (var i = 0; i < _generators.length; i++) {");
        sb.AppendLine("      try {");
        sb.AppendLine("        var res = _generators[i](_input);");
        sb.AppendLine("        _results.add(res);");
        sb.AppendLine("      } catch (e) {");
        sb.AppendLine("        errors.push(e);");
        sb.AppendLine("      }");
        sb.AppendLine("    }");
        sb.AppendLine("    if (!_results.size) {");
        sb.AppendLine("      throw `no solutions: ${errors.join(', ')}`;");
        sb.AppendLine("    }");
        sb.AppendLine("    if (_results.size !== 1) {");
        sb.AppendLine("      throw `invalid solutions: ${[..._results].map(x => JSON.stringify(x)).join(', ')}`;");
        sb.AppendLine("    }");
        sb.AppendLine("    return _results.values().next().value;");
        sb.AppendLine("  };");
        sb.AppendLine("})();");
    }

    /// <summary>
    /// Extracts the SignatureTimestamp (STS) from the player code using a compiled regex.
    /// </summary>
    public static string ExtractSts(string baseJs)
    {
        var stsMatch = StsRegex().Match(baseJs);
        return stsMatch.Success ? stsMatch.Groups[1].Value : "1337";
    }

    [GeneratedRegex(@"(?:signatureTimestamp|sts)\s*[:=]\s*(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex StsRegex();
}