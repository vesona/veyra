using System.Globalization;
using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>What was asked of curl.</summary>
internal sealed class CurlRequest
{
    public List<string> Urls = [];
    public string Method = "", Form = "";
    public string? Target, Format;
    public bool Silent, ShowErrors, Fail, FailWithBody, Headers, Follow;

    private const string WithValue = "owdXHmuAeFTbc", Plain = "sSfiILvk4gN";
    private static readonly Dictionary<string, char> Long = new(StringComparer.Ordinal)
    {
        ["--output"] = 'o', ["--write-out"] = 'w', ["--data"] = 'd', ["--data-raw"] = 'd', ["--data-ascii"] = 'd', ["--data-binary"] = 'd', ["--data-urlencode"] = 'U', ["--request"] = 'X', ["--header"] = 'H',
        ["--max-time"] = 'm', ["--connect-timeout"] = 'm', ["--retry"] = 'm', ["--retry-delay"] = 'm', ["--retry-max-time"] = 'm', ["--user-agent"] = 'A', ["--url"] = 'R', ["--user"] = 'u', ["--form"] = 'F',
        ["--silent"] = 's', ["--show-error"] = 'S', ["--fail"] = 'f', ["--include"] = 'i', ["--head"] = 'I', ["--location"] = 'L', ["--verbose"] = 'v', ["--insecure"] = 'k', ["--fail-with-body"] = 'B',
        ["--retry-connrefused"] = 'N', ["--retry-all-errors"] = 'N', ["--compressed"] = 'N', ["--no-progress-meter"] = 'N', ["--ipv4"] = 'N',
    };

    /// <summary>Null, with the reason, when curl itself would not take the words or the simulated curl does not have them.</summary>
    public static CurlRequest? Read(List<string> args, out string wrong)
    {
        wrong = "";
        var request = new CurlRequest();
        for (var i = 0; i < args.Count; i++)
        {
            var word = args[i];
            if (word.StartsWith("--", StringComparison.Ordinal))
            {
                if (!Long.TryGetValue(word, out var letter)) { wrong = $"curl: option {word}: is unknown\ncurl: try 'curl --help' or 'curl --manual' for more information\n"; return null; }
                if (letter is 'U' or 'R' || WithValue.Contains(letter)) { if (i + 1 == args.Count) { wrong = $"curl: option {word}: requires parameter\n"; return null; } request.Take(letter, args[++i]); }
                else request.Take(letter, "");
            }
            else if (word.StartsWith('-') && word.Length > 1)
                for (var j = 1; j < word.Length; j++)
                {
                    if (WithValue.Contains(word[j]))
                    {
                        var rest = word[(j + 1)..];
                        if (rest.Length == 0 && i + 1 == args.Count) { wrong = $"curl: option -{word[j]}: requires parameter\n"; return null; }
                        request.Take(word[j], rest.Length > 0 ? rest : args[++i]);
                        break;
                    }
                    if (!Plain.Contains(word[j])) { wrong = $"curl: option {word}: is unknown\ncurl: try 'curl --help' or 'curl --manual' for more information\n"; return null; }
                    request.Take(word[j], "");
                }
            else request.Urls.Add(word);
        }
        if (request.Method.Length == 0) request.Method = request.Form.Length > 0 ? "POST" : "GET";
        return request;
    }

    private void Take(char option, string value)
    {
        switch (option)
        {
            case 'o': Target = value; break;
            case 'w': Format = value; break;
            case 'd': Form += (Form.Length > 0 ? "&" : "") + value; break;
            case 'U':
                var at = value.IndexOf('=');
                Form += (Form.Length > 0 ? "&" : "") + (at < 0 ? Uri.EscapeDataString(value) : value[..(at + 1)] + Uri.EscapeDataString(value[(at + 1)..]));
                break;
            case 'X': Method = value; break;
            case 'I': (Method, Headers) = ("HEAD", true); break;
            case 'R': Urls.Add(value); break;
            case 's': Silent = true; break;
            case 'S': ShowErrors = true; break;
            case 'f': Fail = true; break;
            case 'B': FailWithBody = true; break;
            case 'i': Headers = true; break;
            case 'L': Follow = true; break;
        }
    }

    public string Error(string text) => Silent && !ShowErrors ? "" : text;
}

/// <summary>curl to a container, from the server itself and from another container.</summary>
public sealed partial class SimCommands
{
    /// <summary>Null when no container has to do with the address, so that the server's own programs may answer.</summary>
    private Result? CurlContainer(List<string> args, string user)
    {
        if (machine.Inside is null && Containers().Count == 0) return null;
        if (args is ["--version" or "-V"]) return machine.Inside is null ? null : new Result("curl 8.17.0 (x86_64-alpine-linux-musl) libcurl/8.17.0\n");
        if (CurlRequest.Read(args, out var wrong) is not { } request) return machine.Inside is null ? null : new Result("", 2, wrong);
        if (request.Urls.Count == 0) return machine.Inside is null ? null : Fail("curl: (2) no URL specified", 2);
        var output = new StringBuilder();
        var errors = new StringBuilder();
        var code = 0;
        foreach (var url in request.Urls)
        {
            if (!Uri.TryCreate(url.Contains("://") ? url : "http://" + url, UriKind.Absolute, out var uri)) return machine.Inside is null ? null : Fail("curl: (3) URL rejected", 3);
            var answer = FetchFor(uri, request.Method, request.Form, out var why);
            if (answer is null && why == "other") return null;
            for (var hop = 0; answer is { Location: { } to } && request.Follow && hop < 5; hop++)
            {
                uri = new Uri(uri, to);
                answer = FetchFor(uri, request.Method == "HEAD" ? "HEAD" : "GET", "", out why);
            }
            var shown = "";
            if (answer is { Status: > 0 })
            {
                if (request.Headers) shown = $"HTTP/1.1 {answer.Status} {Reason(answer.Status)}\n{(answer.Location is { } place ? $"Location: {place}\n" : "")}Content-Type: {(answer.Body.TrimStart().StartsWith('<') ? "text/html" : "text/plain")}; charset=utf-8\nContent-Length: {Encoding.UTF8.GetByteCount(answer.Body)}\n\n";
                if (request.Method != "HEAD") shown += answer.Body;
                if (answer.Status >= 400 && (request.Fail || request.FailWithBody))
                {
                    if (request.Fail) shown = "";
                    code = 22;
                    errors.Append(request.Error($"curl: (22) The requested URL returned error: {answer.Status}\n"));
                }
            }
            else if (why == "name") { code = 6; errors.Append(request.Error($"curl: (6) Could not resolve host: {uri.Host}\n")); }
            // The port is published, but nothing in the container listens there for others.
            else if (answer is not null) { code = 56; errors.Append(request.Error("curl: (56) Recv failure: Connection reset by peer\n")); }
            else { code = 7; errors.Append(request.Error($"curl: (7) Failed to connect to {uri.Host} port {uri.Port} after 0 ms: Could not connect to server\n")); }
            if (request.Target is not null and not "-") { if (request.Target != "/dev/null" && answer is { Status: > 0 } && Write(Full(request.Target), shown, user) is { } refused) return Fail($"curl: (23) Failure writing output to destination, {refused}", 23); }
            else output.Append(shown);
            if (request.Format is { } format)
                output.Append(format.Replace("%{http_code}", (answer?.Status ?? 0).ToString("000", CultureInfo.InvariantCulture)).Replace("%{response_code}", (answer?.Status ?? 0).ToString("000", CultureInfo.InvariantCulture)).Replace("\\n", "\n").Replace("%{url_effective}", uri.ToString()));
        }
        return new Result(output.ToString(), code, errors.ToString());
    }

    private WebAnswer? FetchFor(Uri uri, string method, string form, out string why)
    {
        if (machine.Inside is not null) { var (answer, reason) = Ask(uri, method, form); why = reason; return answer; }
        // A secure address on a plain web server gets no sensible answer, so the server's other programs are asked.
        why = "other";
        return uri.Scheme == "https" ? null : DockerFetch(uri.Host, uri.Port, uri.PathAndQuery, method, form);
    }
}
