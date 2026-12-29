using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>JSON as jq prints it: two spaces, or one line with -c.</summary>
internal static class SimJson
{
    public static string Write(JsonNode? node, bool compact)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = !compact, IndentSize = 2, NewLine = "\n", Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            if (node is null) writer.WriteNullValue();
            else node.WriteTo(writer);
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }
}

/// <summary>jq, as far as reading and checking JSON goes.</summary>
public sealed partial class SimCommands
{
    private Result Jq(List<string> args, string stdin, string user)
    {
        var (raw, compact, silent, noInput) = (false, false, false, false);
        string? program = null;
        var files = new List<string>();
        foreach (var arg in args)
        {
            if (program is null && arg.Length > 1 && arg[0] == '-')
            {
                foreach (var flag in arg.StartsWith("--", StringComparison.Ordinal) ? [arg] : arg[1..].Select(c => "-" + c))
                    switch (flag)
                    {
                        case "-r" or "--raw-output": raw = true; break;
                        case "-c" or "--compact-output": compact = true; break;
                        case "-e" or "--exit-status": silent = true; break;
                        case "-n" or "--null-input": noInput = true; break;
                        case "-M" or "-C" or "--monochrome-output" or "--color-output": break;
                        default: return Fail($"jq: the simulated server does not have the option {flag}", 2);
                    }
            }
            else if (program is null) program = arg;
            else files.Add(arg);
        }
        if (program is null)
        {
            if (stdin.Length == 0) return Fail("jq - commandline JSON processor\n\nUsage:\tjq [options] <jq filter> [file...]", 2);
            program = ".";
        }
        Func<JsonNode?, IEnumerable<JsonNode?>> filter;
        try { filter = JqFilter.Compile(program); }
        catch (JqException fault) { return Fail($"{fault.Message}\njq: 1 compile error", 3); }
        catch (JsonException) { return Fail("jq: error: syntax error in a string or number\njq: 1 compile error", 3); }

        var output = new StringBuilder();
        var errors = new StringBuilder();
        var code = 0;
        JsonNode? last = null;
        var any = false;
        var inputs = noInput ? [("<null>", "null")] : files.Count == 0 ? [("<stdin>", stdin)] : new List<(string Name, string Text)>();
        foreach (var file in noInput ? [] : files)
        {
            var (content, error) = Read(Full(file), user);
            if (error is null) inputs.Add((file, content!));
            else
            {
                errors.Append($"jq: error: Could not open {file}: {error}\n");
                code = 2;
            }
        }
        foreach (var (name, text) in inputs)
        {
            var (values, parseError) = JsonValues(text);
            foreach (var (value, line) in values)
            {
                try
                {
                    foreach (var result in filter(value))
                    {
                        (last, any) = (result, true);
                        output.Append(raw && result?.GetValueKind() == JsonValueKind.String ? result.GetValue<string>() : SimJson.Write(result, compact)).Append('\n');
                        if (output.Length > 2_000_000) throw new JqException("the simulated server stops output this long");
                    }
                }
                catch (JqException fault)
                {
                    errors.Append($"jq: error (at {name}:{line}): {fault.Message}\n");
                    code = 5;
                }
            }
            if (parseError is not null)
            {
                errors.Append($"jq: parse error: {parseError}\n");
                code = 5;
            }
        }
        if (silent && code == 0) code = !any ? 4 : JqFilter.Truthy(last) ? 0 : 1;
        return new Result(output.ToString(), code, errors.ToString());
    }

    // jq reads one value after another, and uses those that came before a mistake.
    private static (List<(JsonNode? Value, int Line)> Values, string? Error) JsonValues(string text)
    {
        var values = new List<(JsonNode?, int)>();
        var bytes = Encoding.UTF8.GetBytes(text);
        var from = 0;
        while (from < bytes.Length)
        {
            if (bytes[from] is (byte)' ' or (byte)'\n' or (byte)'\r' or (byte)'\t') { from++; continue; }
            var reader = new Utf8JsonReader(bytes.AsSpan(from), new JsonReaderOptions { MaxDepth = 64 });
            try
            {
                var value = JsonNode.Parse(ref reader);
                from += (int)reader.BytesConsumed;
                // jq names the line on which the value ended.
                values.Add((value, bytes.AsSpan(0, from).Count((byte)'\n') + (from < bytes.Length && bytes[from] == '\n' ? 1 : 0)));
            }
            catch (JsonException)
            {
                return (values, JsonMistake.Find(text)?.Message ?? "Invalid JSON");
            }
        }
        return (values, null);
    }
}
