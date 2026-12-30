using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>
/// What httpd says about its configuration, at "httpd -t" and when the service starts or reloads. The names and the words
/// are those of httpd on a real Rocky Linux 10.3 ("httpd -L" and wrong files tried there).
/// </summary>
public sealed partial class SimMachine
{
    // Inside these a setting counts only under a condition, so nothing in them is called wrong.
    private static readonly string[] ConditionalSections = ["IfModule", "IfDefine", "IfFile", "IfDirective", "IfSection", "IfVersion", "Macro", "If", "ElseIf", "Else"];

    /// <summary>The first thing httpd refuses in its files, in its own words, or null when they are right.</summary>
    internal string? HttpdFault()
    {
        if (!Files.TryGetValue(WebConf, out var main)) return $"httpd: Could not open configuration file {WebConf}: No such file or directory";
        var include = Array.FindIndex(main.Content.Split('\n'), l => l.TrimStart().StartsWith("Include", StringComparison.OrdinalIgnoreCase)) + 1;
        var files = Files.Keys.Where(p => p == WebConf || p.StartsWith("/etc/httpd/conf.d/", StringComparison.Ordinal) && p.EndsWith(".conf", StringComparison.Ordinal))
            .OrderBy(p => p == WebConf ? 0 : 1).ThenBy(p => p, StringComparer.Ordinal).ToList();
        // The sections of every file are read before any setting is looked at.
        foreach (var file in files)
            if (WrongSection(file) is { } wrong)
                return $"httpd: Syntax error on line {(file == WebConf ? wrong.Line : include)} of {WebConf}: "
                    + (file == WebConf ? "" : $"Syntax error on line {wrong.Line} of {file}: ") + wrong.Why;
        foreach (var file in files)
            if (WrongSetting(file) is { } wrong) return $"AH00526: Syntax error on line {wrong.Line} of {file}:\n{wrong.Why}";
        return null;
    }

    // Each line that is not a comment, with its number. A line that ends in a backslash goes on in the next.
    private IEnumerable<(int Line, string Text)> HttpdLines(string file)
    {
        var lines = Files[file].Content.Split('\n');
        // A file whose text this server does not have stands for the one the package brings, which is right.
        if (lines[0].StartsWith(UnusedSettings, StringComparison.Ordinal)) yield break;
        for (var i = 0; i < lines.Length; i++)
        {
            var (start, text) = (i + 1, lines[i].Trim());
            while (text.EndsWith('\\') && i + 1 < lines.Length) text = text[..^1] + lines[++i].Trim();
            if (text.Length > 0 && text[0] != '#') yield return (start, text);
        }
    }

    private (int Line, string Why)? WrongSection(string file)
    {
        var open = new Stack<(string Name, int Line)>();
        foreach (var (line, text) in HttpdLines(file))
        {
            if (SectionEnd().Match(text) is { Success: true } end)
            {
                var name = end.Groups[1].Value;
                if (open.Count == 0) return (line, $"</{name}> without matching <{name}> section");
                if (!open.Peek().Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return (line, $"Expected </{open.Peek().Name}> but saw </{name}>");
                open.Pop();
            }
            else if (SectionStart().Match(text) is { Success: true } start) open.Push((start.Groups[1].Value, line));
        }
        return open.Count == 0 ? null : (open.Peek().Line, $"{file}:{open.Peek().Line}: <{open.Peek().Name}> was not closed.");
    }

    private (int Line, string Why)? WrongSetting(string file)
    {
        var conditions = 0;
        foreach (var (line, text) in HttpdLines(file))
        {
            var section = SectionStart().Match(text) is { Success: true } start ? start.Groups[1].Value : SectionEnd().Match(text) is { Success: true } end ? end.Groups[1].Value : "";
            if (section.Length > 0)
            {
                if (ConditionalSections.Contains(section, StringComparer.OrdinalIgnoreCase)) conditions += text[1] == '/' ? -1 : 1;
                continue;
            }
            if (conditions > 0) continue;
            var words = text.Split((char[])[' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries);
            var (name, value) = (words[0], words.Length > 1 ? words[1].Trim().Trim('"') : "");
            // Modules of other packages bring settings of their own.
            var known = HttpdDirectives.Contains(name) || name.StartsWith("SSL", StringComparison.OrdinalIgnoreCase) && IsInstalled("mod_ssl")
                || name.StartsWith("php_", StringComparison.OrdinalIgnoreCase);
            if (!known) return (line, $"Invalid command '{name}', perhaps misspelled or defined by a module not included in the server configuration");
            if (name.Equals("Listen", StringComparison.OrdinalIgnoreCase))
            {
                if (value.Length == 0) return (line, "Listen requires 1 or 2 arguments, A port number or a numeric IP address and a port number, and an optional protocol");
                var port = value.Split(' ')[0];
                port = port[(port.LastIndexOf(':') + 1)..];
                if (!int.TryParse(port, out _)) return (line, "Port must be specified");
            }
            if (name.Equals("DocumentRoot", StringComparison.OrdinalIgnoreCase))
            {
                if (value.Length == 0) return (line, "DocumentRoot takes one argument, Root directory of the document tree");
                var root = value.StartsWith('/') ? value : "/etc/httpd/" + value;
                if (root.Length > 1) root = root.TrimEnd('/');
                if (!Files.TryGetValue(root, out var folder) || !folder.IsDirectory && folder.Link is null) return (line, $"DocumentRoot '{value}' is not a directory, or is not readable");
            }
        }
        return null;
    }

    // Every setting the server knows with the modules it comes with. Upper and lower case are the same to it.
    private static readonly HashSet<string> HttpdDirectives = new("""
        AddDefaultCharset AcceptPathInfo Define UnDefine Error AccessFileName DocumentRoot ErrorDocument AllowOverride AllowOverrideList Options DefaultType
        FileETag EnableMMAP EnableSendfile ReadBufferSize FlushMaxThreshold FlushMaxPipelined Protocol AcceptFilter Port HostnameLookups ServerAdmin
        ServerName ServerSignature ServerRoot DefaultRuntimeDir DefaultStateDir ErrorLog ErrorLogFormat ServerAlias ServerPath Timeout ContentDigest
        UseCanonicalName UseCanonicalPhysicalPort Include IncludeOptional LogLevel NameVirtualHost ServerTokens LimitRequestLine LimitRequestFieldsize
        LimitRequestFields LimitRequestBody LimitXMLRequestBody Mutex MaxRanges MaxRangeOverlaps MaxRangeReversals RLimitCPU RLimitMEM RLimitNPROC
        RegexDefaultOptions LimitInternalRecursion CGIPassAuth CGIVar QualifyRedirectURL StrictHostCheck ForceType SetHandler SetOutputFilter SetInputFilter
        AllowEncodedSlashes ScoreBoardFile ExtendedStatus SeeRequestTail PidFile MaxRequestsPerChild MaxConnectionsPerChild CoreDumpDirectory MaxMemFree
        ThreadStackSize TraceEnable MergeTrailers Protocols ProtocolsHonorOrder HttpProtocolOptions RegisterHttpMethod MergeSlashes LoadModule LoadFile
        KeepAliveTimeout MaxKeepAliveRequests KeepAlive Satisfy Action Script Alias ScriptAlias Redirect AliasMatch ScriptAliasMatch RedirectMatch
        RedirectTemp RedirectPermanent RedirectRelative AliasPreservePath AllowMethods AuthBasicProvider AuthBasicAuthoritative AuthBasicFake
        AuthBasicUseDigestAlgorithm AuthDigestProvider AuthDigestQop AuthDigestNonceLifetime AuthDigestNcCheck AuthDigestAlgorithm AuthDigestDomain
        AuthDigestShmemSize Anonymous Anonymous_MustGiveEmail Anonymous_NoUserId Anonymous_VerifyEmail Anonymous_LogEmail AuthType AuthName AuthDBDUserPWQuery
        AuthDBDUserRealmQuery AuthDBMUserFile AuthDBMType AuthUserFile AuthnCacheSOCache AuthnCacheEnable AuthnCacheProvideFor AuthnCacheTimeout
        AuthnCacheContext AuthnzFcgiDefineProvider AuthnzFcgiCheckAuthnProvider Require AuthMerging AuthzSendForbiddenOnFailure AuthzDBDLoginToReferer
        AuthzDBDQuery AuthzDBDRedirectQuery AuthDBMGroupFile AuthzDBMType AuthGroupFile AddIcon AddIconByType AddIconByEncoding AddAlt AddAltByType
        AddAltByEncoding IndexOptions IndexOrderDefault IndexIgnore IndexIgnoreReset AddDescription HeaderName ReadmeName FancyIndexing DefaultIcon
        IndexStyleSheet IndexHeadInsert CacheEnable CacheDisable CacheMaxExpire CacheMinExpire CacheDefaultExpire CacheQuickHandler CacheIgnoreNoLastMod
        CacheIgnoreCacheControl CacheStoreExpired CacheStorePrivate CacheStoreNoStore CacheIgnoreHeaders CacheIgnoreQueryString
        CacheIgnoreURLSessionIdentifiers CacheLastModifiedFactor CacheLock CacheLockPath CacheLockMaxAge CacheHeader CacheDetailHeader CacheKeyBaseURL
        CacheStaleOnError CacheRoot CacheDirLevels CacheDirLength CacheMinFileSize CacheMaxFileSize CacheReadSize CacheReadTime CacheSocache
        CacheSocacheMaxTime CacheSocacheMinTime CacheSocacheMaxSize CacheSocacheReadSize CacheSocacheReadTime DBDriver DBDParams DBDPersist DBDPrepareSQL
        DBDInitSQL DBDMin DBDKeep DBDMax DBDExptime DeflateFilterNote DeflateWindowSize DeflateBufferSize DeflateMemLevel DeflateCompressionLevel
        DeflateInflateLimitRequestBody DeflateInflateRatioLimit DeflateInflateRatioBurst DeflateAlterEtag FallbackResource DirectoryIndex DirectorySlash
        DirectoryCheckHandler DirectoryIndexRedirect DumpIOInput DumpIOOutput ProtocolEcho PassEnv SetEnv UnsetEnv ExpiresActive ExpiresByType ExpiresDefault
        ExtFilterOptions ExtFilterDefine FilterDeclare FilterProvider FilterChain FilterTrace AddOutputFilterByType FilterProtocol Header RequestHeader
        XBitHack SSIErrorMsg SSITimeFormat SSIStartTag SSIEndTag SSIUndefinedEcho SSILegacyExprParser SSILastModified SSIEtag AddModuleInfo CustomLog
        GlobalLog TransferLog LogFormat BufferedLogs LogIOTrackTTFB Use UndefMacro MimeMagicFile AddCharset AddEncoding AddHandler AddInputFilter AddLanguage
        AddOutputFilter AddType DefaultLanguage MultiviewsMatch RemoveCharset RemoveEncoding RemoveHandler RemoveInputFilter RemoveLanguage RemoveOutputFilter
        RemoveType TypesConfig ModMimeUsePathInfo CacheNegotiatedDocs LanguagePriority ForceLanguagePriority RemoteIPHeader RemoteIPProxiesHeader
        RemoteIPTrustedProxy RemoteIPInternalProxy RemoteIPTrustedProxyList RemoteIPInternalProxyList RemoteIPProxyProtocol RemoteIPProxyProtocolExceptions
        RequestReadTimeout KeptBodySize RewriteEngine RewriteOptions RewriteBase RewriteCond RewriteRule RewriteMap SetEnvIf SetEnvIfNoCase SetEnvIfExpr
        BrowserMatch BrowserMatchNoCase MemcacheConnTTL RedisConnPoolTTL RedisTimeout Substitute SubstituteMaxLineLength SubstituteInheritBefore
        SuexecUserGroup User Group ChrootDir Suexec UserDir VirtualScriptAlias VirtualDocumentRoot VirtualScriptAliasIP VirtualDocumentRootIP WatchdogInterval
        BrotliFilterNote BrotliCompressionQuality BrotliCompressionWindow BrotliCompressionMaxInputBlock BrotliAlterETag DAV DAVBasePath DAVMinTimeout
        DAVDepthInfinity DAVLockDiscovery DAVLockDB DAVLockDBType DAVGenericLockDB LuaRoot LuaPackagePath LuaPackageCPath LuaAuthzProvider
        LuaHookPreTranslateName LuaHookTranslateName LuaHookFixups LuaHookMapToStorage LuaHookCheckUserID LuaHookTypeChecker LuaHookAccessChecker
        LuaHookAuthChecker LuaHookInsertFilter LuaHookLog LuaScope LuaInherit LuaCodeCache LuaQuickHandler LuaMapHandler LuaOutputFilter LuaInputFilter
        ListenBacklog ListenCoresBucketsRatio Listen ListenFree SendBufferSize ReceiveBufferSize StartServers ServerLimit MinSpareThreads MaxSpareThreads
        MaxClients MaxRequestWorkers ThreadsPerChild ThreadLimit AsyncRequestWorkerFactor GracefulShutdownTimeout ProxyRequests ProxyRemote ProxyRemoteMatch
        ProxyPassInterpolateEnv ProxyPass ProxyPassMatch ProxyPassReverse ProxyPassReverseCookiePath ProxyPassReverseCookieDomain ProxyBlock
        ProxyReceiveBufferSize ProxyIOBufferSize ProxyMaxForwards NoProxy ProxyDomain ProxyVia ProxyErrorOverride ProxyPreserveHost ProxyTimeout
        ProxyBadHeader BalancerMember BalancerGrowth BalancerPersist BalancerInherit ProxyPassInherit ProxyStatus ProxySet ProxySourceAddress ProxyAddHeaders
        Proxy100Continue HeartbeatStorage AllowCONNECT ProxyExpressEnable ProxyExpressDBMFile ProxyExpressDBMType ProxyFCGIBackendType ProxyFCGISetEnvIf
        ProxyFtpListOnWildcard ProxyFtpEscapeWildcards ProxyFtpDirCharset ProxyHCTemplate ProxyHCExpr ProxyHCTPsize ProxySCGISendfile
        ProxySCGIInternalRedirect ProxyWebsocketFallbackToProxyHttp ProxyWebsocketIdleTimeout ScriptLog ScriptLogLength ScriptLogBuffer ScriptSock
        CGIDScriptTimeout H2MaxSessionStreams H2WindowSize H2MinWorkers H2MaxWorkers H2MaxWorkerIdleSeconds H2StreamMaxMemSize H2SerializeHeaders
        H2ModernTLSOnly H2Upgrade H2Direct H2SessionExtraFiles H2TLSWarmUpSize H2TLSCoolDownSecs H2Push H2PushPriority H2PushDiarySize H2CopyFiles
        H2PushResource H2EarlyHints H2Padding H2OutputBuffering H2StreamTimeout H2MaxDataFrameLen H2EarlyHint H2ProxyRequests H2WebSockets
        """.Split((char[])[' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"\A<([A-Za-z]+)")] private static partial Regex SectionStart();
    [GeneratedRegex(@"\A</([A-Za-z]+)\s*>")] private static partial Regex SectionEnd();
}

public sealed partial class SimCommands
{
    /// <summary>"httpd -t" and "apachectl configtest", which only look at the files, and what apachectl does to the service.</summary>
    private Result? WebServer(string command, List<string> args, string user)
    {
        if (command is not ("httpd" or "apachectl") || !machine.IsInstalled("httpd-core") && !machine.IsInstalled("httpd")) return null;
        switch (args)
        {
            case ["-t"] or ["configtest"] when args[0] == "-t" || command == "apachectl":
                return machine.HttpdFault() is { } fault ? Fail(fault) : new Result("", 0, "Syntax OK\n");
            case ["-v" or "version"]: return new Result($"Server version: Apache/2.4.63 (Rocky Linux)\n");
            case ["start" or "stop" or "restart" or "graceful"] when command == "apachectl":
                return RhcsaSystemctl([args[0] == "graceful" ? "reload" : args[0], "httpd"], user);
            default: return Fail($"{command}: the practice server has -t{(command == "apachectl" ? ", configtest, start, stop, restart and graceful" : ". Start and stop the service with systemctl")}.");
        }
    }
}
