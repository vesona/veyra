using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipelines;
using System.Text;
using System.Text.RegularExpressions;
using Lokad.Bash;
using Lokad.Bash.Commands;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Files;
using Lokad.Bash.Memory;

namespace Veyra.Labs.Simulated;

/// <summary>What a script printed and how it ended.</summary>
public sealed record SimScriptRun(string Output, string Error, int Code);

/// <summary>
/// Runs one script with the Lokad.Bash interpreter against the simulated server: its files and its commands, nothing of
/// the real computer.
/// </summary>
/// <remarks>
/// The interpreter calls back from several threads, while the thread that asked holds the machine's lock. So everything
/// that touches the machine is queued and run by that one thread. Pipes are the only thing handled elsewhere.
/// </remarks>
internal sealed partial class SimScriptHost : IBashHost, IReadablePipeHost, IShellTiming
{
    /// <summary>How the message starts when a script had to be ended.</summary>
    internal const string StoppedLine = "The script was stopped: ";
    private const int MostOutput = 200_000, MostCommands = 5000;
    private static readonly HashSet<string> ReadsInput =
        ["awk", "cat", "cut", "grep", "head", "less", "more", "sed", "sha256sum", "sort", "tail", "tee", "tr", "uniq", "wc", "xargs", "diff", "cmp",
            "column", "nl", "rev", "tac", "paste", "md5sum", "sha1sum", "sha512sum", "comm", "gzip", "gunzip", "zcat"];

    private readonly SimMachine _machine;
    private readonly SimCommands _commands;
    private readonly string _user;
    private readonly int[] _spent;
    private const int MostOpened = 500;
    private int _opened;
    private readonly BlockingCollection<Action> _work = [];
    private readonly ConcurrentDictionary<int, Handle> _handles = new();
    private readonly ConcurrentDictionary<string, FileDescriptor> _named = new(StringComparer.Ordinal);
    private readonly StringBuilder _output = new(), _errors = new(), _both = new();

    /// <summary>Whether this is the shell at the prompt, whose own output is the terminal.</summary>
    public bool AtTerminal { get; init; }

    /// <summary>What was printed on both streams, in the order it came, as a terminal shows it.</summary>
    public string InOrder => Named(_both.ToString());
    private readonly Lock _printed = new();
    private int _next = 10;
    private bool _flooded;
    private readonly CancellationTokenSource _stop = new();
    private readonly SimScriptClock _clock = SimScriptClock.Real();
    // Tells a script's clock when one of the app's threads takes the script up, and when it lets go of it.
    private static readonly AsyncLocal<SimScriptClock?> Running = new(change =>
    {
        change.PreviousValue?.LetGo();
        change.CurrentValue?.TookUp();
    });

    public SimScriptHost(SimMachine machine, SimCommands commands, string user, string input, int[] spent)
    {
        (_machine, _commands, _user, _spent) = (machine, commands, user, spent);
        _handles[0] = new ReadHandle(Encoding.UTF8.GetBytes(input), MemoryBudget);
    }

    public IMemoryBudget MemoryBudget { get; } = new MemoryGovernor(64 * 1024 * 1024);
    public IShellTiming Timing => this;
    public ShellExecutionContext? Execution => null;

    public IDisposable BeginEvaluation() => new MemoryStream();
    public ShellTimingSnapshot Read() => default;

    /// <summary>Runs the script here, on the calling thread, until it ends or is stopped.</summary>
    public SimScriptRun Run(string source)
    {
        var options = new EvaluationOptions(0, new ShellPath(_commands.Cwd), InMachineZone(_machine.Now));
        // PreferFairness, here and in OnMachine: this thread is about to wait, and work it kept to itself would wait with it.
        var running = Task.Factory.StartNew(() =>
        {
            Running.Value = _clock;
            return BashScript.RunAsync(this, HomesFilled(ShellText.WithoutBackground(ScriptDepth.Watched(ExtendedGlobs.Rewrite(source)))), options, _stop.Token);
        }, _stop.Token, TaskCreationOptions.PreferFairness, TaskScheduler.Default).Unwrap();
        running.ContinueWith(_ => _work.CompleteAdding(), TaskScheduler.Default);
        // The time is watched from this thread, since a timer needs a free thread too.
        var threadWasFree = false;
        while (!_work.IsCompleted)
        {
            if (_work.TryTake(out var work, 250)) work();
            if (_stop.IsCancellationRequested) continue;
            var idle = _clock.Idle();
            if (idle >= SimScriptClock.Longest)
            {
                _stop.Cancel();
                _work.CompleteAdding();
                return Stopped("the computer was too busy to run it. Try it again");
            }
            // A free thread takes up whatever waits. A script that still does nothing after that will never go on.
            var stuck = idle >= SimScriptClock.Still;
            if (_clock.Expired() || stuck && threadWasFree) _stop.Cancel();
            threadWasFree = stuck && ThreadFree();
        }
        try
        {
            var code = running.GetAwaiter().GetResult().ExitCode;
            return new SimScriptRun(ScriptDepth.Unwatched(_output.ToString()), Named(_errors.ToString()), code);
        }
#pragma warning disable CA1031 // Whatever a script does, the learner gets a message and the next prompt.
        catch (Exception fault)
#pragma warning restore CA1031
        {
            var why = _flooded ? "it printed too much"
                : _spent[0] > MostCommands || _opened > MostOpened ? "it ran too many commands"
                : _stop.IsCancellationRequested ? "it ran too long. Look for a loop that never ends"
                : fault is MemoryBudgetExceededException ? "it used too much memory"
                : "the simulated server cannot run something in it";
            return Stopped(why);
        }
        finally
        {
            _stop.Dispose();
        }
    }

    // Says why the script ended early, after everything it had printed until then.
    private SimScriptRun Stopped(string why)
    {
        lock (_printed)
        {
            var line = $"{StoppedLine}{why}.\n";
            _errors.Append(line);
            _both.Append(line);
            return new SimScriptRun(ScriptDepth.Unwatched(_output.ToString()), Named(_errors.ToString()), 1);
        }
    }

    // The interpreter knows "~" but not "~anna", so the home of another account is written out for it.
    private string HomesFilled(string script)
    {
        if (!_machine.IsRhcsa || !script.Contains('~')) return script;
        var mask = ShellText.Mask(script);
        var text = new StringBuilder(script);
        foreach (var home in OtherHome().Matches(mask).Reverse())
            if (_machine.UserExists(home.Groups[1].Value)) text.Remove(home.Index, home.Length).Insert(home.Index, _machine.HomeDirOf(home.Groups[1].Value));
        return text.ToString();
    }

    [GeneratedRegex(@"(?<=^|[\s=:])~([a-z_][a-z0-9_-]*)(?=$|[\s/;:&|)])", RegexOptions.Multiline)]
    private static partial Regex OtherHome();

    // Whether work handed to the shared threads is picked up at once.
    private static bool ThreadFree()
    {
        var ran = new TaskCompletionSource();
        ThreadPool.UnsafeQueueUserWorkItem(static done => done.SetResult(), ran, preferLocal: false);
        return ran.Task.Wait(TimeSpan.FromSeconds(1));
    }

    // Queues work on the machine for the thread that holds its lock, and waits for the answer.
    private Task<T> OnMachine<T>(Func<T> work)
    {
        var done = new TaskCompletionSource<T>();
        try
        {
            _work.Add(() =>
            {
                _clock.TookUp();
                var asked = new Task<T>(work);
                asked.RunSynchronously(TaskScheduler.Default);
                _clock.LetGo();
                // The script goes on on a shared thread, also when the work failed.
                ThreadPool.UnsafeQueueUserWorkItem(static both => both.done.SetFromTask(both.asked), (done, asked), preferLocal: false);
            });
        }
        catch (InvalidOperationException)
        {
            done.SetCanceled();
        }
        return done.Task;
    }

    // ---- commands ------------------------------------------------------------------------------

    public Task<IReadOnlyList<CommandLookupResult>> ResolveCommandsAsync(
        IReadOnlyList<string> commandNames, ShellPath currentDirectory, IReadOnlyList<EnvironmentVariable> environment,
        CancellationToken cancellationToken) => OnMachine<IReadOnlyList<CommandLookupResult>>(() => [.. commandNames.Select(n =>
            _machine.IsRhcsa && !n.Contains('/') && _commands.FoundIn(n, _user) is { } folder ? new CommandLookupResult.Found($"{folder}/{n}") : Lookup(n))]);

    private CommandLookupResult Lookup(string name) =>
        name.Contains('/') ? new CommandLookupResult.Found(name)
        : name is "bash" or "sh" or "wait" || SimCommands.Has(_machine, name) ? new CommandLookupResult.Found("/usr/bin/" + name)
        : new CommandLookupResult.Missing();

    /// <summary>The script's name and its lines, for the messages that name them as bash does.</summary>
    public (string Name, string Body)? Script { get; init; }

    /// <summary>What was put before the script on its first line, to give it its name and arguments. Messages leave it out.</summary>
    public string Opening { get; init; } = "";

    private static int LineOf(string body, string text) => Math.Max(0, Array.FindIndex(body.Split('\n'), l => l.Contains(text, StringComparison.Ordinal))) + 1;

    // The interpreter's own messages, with the script's name and line in front as bash has them.
    private string Named(string errors)
    {
        if (errors.Length == 0 || Script is not { } script) return errors;
        errors = ScriptDepth.Unwatched(errors);
        if (Opening.Length > 0) errors = errors.Replace(Opening, "", StringComparison.Ordinal);
        var body = script.Body.Split('\n');
        errors = SyntaxError().Replace(errors, m =>
        {
            var last = Array.FindLastIndex(body, l => l.Length > 0) + 1;
            var line = m.Groups["line"].Success ? Array.FindLastIndex(body, l => l.TrimEnd() == m.Groups["line"].Value.TrimEnd()) + 1 : last + 1;
            var place = $"{script.Name}: line {Math.Max(line, 1)}: ";
            return $"{place}{m.Groups["what"].Value}\n{(m.Groups["line"].Success ? $"{place}`{m.Groups["line"].Value}'\n" : "")}";
        });
        return FromShell().Replace(errors, script.Name + ": ");
    }

    [GeneratedRegex(@"^(?<what>syntax error[^\n]*)\n(?:`(?<line>[^\n]*)'\n)?", RegexOptions.Multiline)]
    private static partial Regex SyntaxError();

    // "line 3: [: ..." is the shell speaking. What a learner prints reads otherwise.
    [GeneratedRegex(@"^(?=line \d+: (?:(?:\[|\[\[|\(\(|test|cd|trap|set|shift|let|read|printf|declare|local|export|unset|source|\.|return|exit|break|continue|eval|exec|getopts|mapfile|shopt|readonly): |[^\n]*(?:No such file or directory|Permission denied|Is a directory|unbound variable|bad substitution|ambiguous redirect|readonly variable|division by 0|syntax error|too great for base)))", RegexOptions.Multiline)]
    private static partial Regex FromShell();

    // A command the server only lacks says so. Anything else is a mistake, and reads as bash's own with its line.
    private string NotFound(string name)
    {
        if (_machine.Inside is { } box) return box.NotFound(name);
        if (name.Contains('/')) return $"{(Script is { } own ? $"{own.Name}: line {LineOf(own.Body, name)}" : "bash")}: {name}: No such file or directory\n";
        // The practice server's prompt runs its harder lines here too, where a mistake is told as at any prompt.
        if (Script is null && _machine.IsRhcsa) return $"bash: {name}: command not found\n";
        if (Script is not { } script || SimCommands.Lacks(name)) return $"{name}: command not found on the simulated server\n";
        var lines = script.Body.Split('\n');
        var sought = name.Length > 1 && name[0] == '[' ? "[$" : name;
        var found = Array.FindIndex(lines, l => l.Contains(name, StringComparison.Ordinal));
        if (found < 0) found = Array.FindIndex(lines, l => l.Contains(sought, StringComparison.Ordinal));
        return $"{script.Name}: {(found < 0 ? "" : $"line {found + 1}: ")}{name}: command not found\n";
    }

    public async Task<CommandExecutionResult> RunCommandAsync(
        CommandInvocation command, CommandLaunchFailureReporting failureReporting, CancellationToken cancellationToken)
    {
        try
        {
            var name = command.CommandName;
            if (name.StartsWith("/usr/bin/", StringComparison.Ordinal) || name.StartsWith("/bin/", StringComparison.Ordinal))
                name = name[(name.LastIndexOf('/') + 1)..];
            // What a script put in the background is over by now.
            if (name == "wait") return new CommandExecutionResult.Completed(0);
            if (++_spent[0] > MostCommands)
            {
                await _stop.CancelAsync().ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }
            var environment = Exported(command);
            // A script may also call another one that lies in a folder on its path.
            if (!name.Contains('/') && Lookup(name) is CommandLookupResult.Missing
                && (!_machine.IsRhcsa || !await OnMachine(() => _commands.CanFind(name, _user, environment)).ConfigureAwait(false)))
            {
                await Say(command.StdErr, NotFound(name), cancellationToken).ConfigureAwait(false);
                return new CommandExecutionResult.Completed(127);
            }

            if (!command.TryGetTextArguments(out var arguments, out _))
            {
                await Say(command.StdErr, $"{name}: the simulated server reads text only\n", cancellationToken).ConfigureAwait(false);
                return new CommandExecutionResult.Completed(2);
            }
            List<string> words = [name, .. arguments];
            var directory = command.CurrentDirectory.Path;
            var filled = await FillNamed(words, cancellationToken).ConfigureAwait(false);
            var takesInput = await OnMachine(() => TakesInput(words, directory)).ConfigureAwait(false);
            var input = takesInput ? await Drain(command.StdIn, cancellationToken).ConfigureAwait(false) : "";
            // Output that is neither piped nor redirected still goes to the terminal.
            var onTerminal = AtTerminal && command.StdOut.Id == 1;
            // Waiting for a turn on the machine, and the command itself, are not the script going round.
            _clock.Began();
            SimCommands.Result result;
            try
            {
                result = await OnMachine(() =>
                {
                    var ran = _commands.ScriptCommand(words, input, _user, directory, environment, onTerminal);
                    foreach (var path in filled) _machine.Files.Remove(path);
                    return ran;
                }).ConfigureAwait(false);
            }
            finally { _clock.Ended(); }
            // A script that writes both streams to one place, as with 2>&1, keeps the order it wrote them in.
            if (result.Mixed is { } mixed && command.StdErr.Id == command.StdOut.Id)
            {
                await Say(command.StdOut, mixed, cancellationToken).ConfigureAwait(false);
                return new CommandExecutionResult.Completed(result.Code);
            }
            await Say(command.StdErr, result.Error, cancellationToken).ConfigureAwait(false);
            await Say(command.StdOut, result.Output, cancellationToken).ConfigureAwait(false);
            return new CommandExecutionResult.Completed(result.Code);
        }
        finally
        {
            foreach (var descriptor in command.DescriptorsToClose)
                await CloseDescriptorAsync(descriptor).ConfigureAwait(false);
        }
    }

    private static List<(string Name, string Value)> Exported(CommandInvocation command)
    {
        var all = new List<(string Name, string Value)>();
        foreach (var each in command.Environment)
            if (command.TryDecodeEnvironmentVariable(each, out var name, out var value, out _)) all.Add((name, value));
        return all;
    }

    // A command that names a file leaves the input alone, so that "while read" keeps its list.
    private bool TakesInput(List<string> words, string directory)
    {
        var at = 0;
        while (at < words.Count && (words[at] is "sudo" or "command" || at > 0 && (words[at].StartsWith('-') || SimCommands.Assigned(words[at]) is not null))) at++;
        // tar reads the input only when the archive comes through a pipe.
        if (at < words.Count && words[at] == "tar")
            return !words.Skip(at + 1).Where((a, i) => i == 0 || a.StartsWith('-')).Any(a => a.Contains('f', StringComparison.Ordinal))
                || words.Skip(at + 1).Any(a => a == "-" || a.EndsWith("f-", StringComparison.Ordinal));
        // "sudo -u NAME command": the name belongs to the option.
        if (at > 1 && words[at - 1] == "-u" && at + 1 < words.Count) at++;
        if (at < words.Count && AsksForInput(words[at], words.Skip(at + 1).ToList())) return true;
        // Passwords: "sudo -S" reads one, and so does su, unless root asks.
        if (words.Take(at).Contains("-S") || words[0] == "su" && _user != "root") return true;
        if (at >= words.Count || !ReadsInput.Contains(words[at]) && words[at] is not ("bash" or "sh")) return false;
        var name = words[at];
        // "-" is the input wherever it stands, and "bash -c" hands it to what it runs.
        if (name is "tr" or "tee" or "xargs" || words.Skip(at + 1).Contains("-") || name is "bash" or "sh" && at + 1 < words.Count && words[at + 1] is ['-', .., 'c']) return true;
        var operands = words.Skip(at + 1).Where(a => a == "-" || !a.StartsWith('-'));
        // The first operand of these is a pattern or a program.
        if (name is "grep" or "awk" or "sed") operands = operands.Skip(1);
        return operands.All(a => a == "-" || !_machine.Files.ContainsKey(_commands.Follow(a.StartsWith('/') ? a : directory.TrimEnd('/') + "/" + a)));
    }

    // Commands that take jobs, passwords or answers from a pipe, when they are asked to.
    private static bool AsksForInput(string name, List<string> args) => name switch
    {
        "su" => false, // its "-" is a login, and it asks for a password only when root does not run it
        _ when args.Any(a => a is "-" or "--stdin") => true,
        "batch" or "chpasswd" or "gdisk" or "mail" or "parted" or "sfdisk" => true,
        "crontab" => args.Count == 0,
        // As in "docker exec -i db psql < backup.sql". Compose passes the input on without being asked.
        "docker" => args.FirstOrDefault() is "exec" or "run" or "container" && args.Any(a => a == "--interactive" || a is ['-', not '-', ..] && a.Length <= 4 && a.Contains('i')) || args.FirstOrDefault() == "compose" && args.Any(a => a is "exec" or "run") || args.FirstOrDefault() == "load",
        "psql" => !args.Any(a => a.StartsWith("--command", StringComparison.Ordinal) || a.StartsWith("--file", StringComparison.Ordinal) || a is ['-', not '-', ..] && a.Length <= 5 && (a.EndsWith('c') || a.EndsWith('f'))),
        "pg_restore" => true,
        "fdisk" => !args.Contains("-l"),
        "chage" or "passwd" => args.All(a => !a.StartsWith('-')),
        "at" => !args.Any(a => a is "-f" or "-l" or "-c" or "-d" or "-r"),
        "cp" or "mv" or "rm" => args.Any(a => a is ['-', not '-', ..] && a.Contains('i')),
        _ => false,
    };

    private async Task<string> Drain(FileDescriptor descriptor, CancellationToken cancel)
    {
        var bytes = new ArrayBufferWriter<byte>();
        while (bytes.WrittenCount <= MostOutput)
        {
            using var read = await ReadAsync(descriptor, DescriptorReadRequest.UpTo(32 * 1024), cancel).ConfigureAwait(false);
            if (read.Content.Length > 0)
            {
                bytes.Write(read.Content.Span);
                read.Consume(read.Content.Length);
            }
            if (read.Result.ReachedEoF || read.Result.IsError) break;
        }
        return Encoding.UTF8.GetString(bytes.WrittenSpan);
    }

    private async Task Say(FileDescriptor descriptor, string text, CancellationToken cancel)
    {
        if (text.Length > 0) await WriteAsync(descriptor, Encoding.UTF8.GetBytes(text), cancel).ConfigureAwait(false);
    }

    // ---- reading and writing ---------------------------------------------------------------------

    private abstract class Handle;

    private sealed class ReadHandle : Handle
    {
        private readonly byte[] _content;
        private int _at;

        public ReadHandle(byte[] content, IMemoryBudget memory)
        {
            _content = content;
            Owner = new DescriptorReadBufferOwner(count => _at += count, memory);
        }

        private DescriptorReadBufferOwner Owner { get; }

        public DescriptorReadBuffer Next(int most)
        {
            var count = Math.Min(most, _content.Length - _at);
            return count == 0 ? DescriptorReadBuffer.EndOfFile
                : Owner.Borrow(_content.AsMemory(_at, count), ByteReadResult.Success(count, _at + count == _content.Length), canRetain: true);
        }
    }

    private sealed class WriteHandle(string path) : Handle
    {
        public string Path { get; } = path;
        public Decoder Decoder { get; } = Encoding.UTF8.GetDecoder();
    }

    private sealed class PipeHandle : Handle
    {
        private readonly Pipe _pipe;
        private readonly DescriptorReadBufferOwner _owner;
        private ReadOnlySequence<byte> _pending;
        private readonly IMemoryBudget _memory;

        public PipeHandle(Pipe pipe, bool writes, IMemoryBudget memory)
        {
            (_pipe, Writes, _memory) = (pipe, writes, memory);
            _owner = new DescriptorReadBufferOwner(count => _pipe.Reader.AdvanceTo(_pending.GetPosition(count)), memory);
        }

        public bool Writes { get; }

        public PipeHandle Again() => new(_pipe, Writes, _memory);

        public async ValueTask<DescriptorWriteResult> Write(ReadOnlyMemory<byte> content, CancellationToken cancel)
        {
            var result = await _pipe.Writer.WriteAsync(content, cancel).ConfigureAwait(false);
            return result.IsCompleted ? DescriptorWriteResult.Closed : DescriptorWriteResult.Open;
        }

        public async ValueTask<DescriptorReadBuffer> Next(DescriptorReadRequest request, CancellationToken cancel)
        {
            var read = await _pipe.Reader.ReadAtLeastAsync(request.MinimumBytes, cancel).ConfigureAwait(false);
            var buffer = read.Buffer;
            if (buffer.IsEmpty)
            {
                _pipe.Reader.AdvanceTo(buffer.End);
                return DescriptorReadBuffer.EndOfFile;
            }
            var content = buffer.Slice(0, Math.Min(buffer.Length, request.MaximumBytes)).ToArray();
            _pending = buffer;
            return _owner.Borrow(content, ByteReadResult.Success(content.Length, read.IsCompleted && content.Length == buffer.Length), canRetain: true);
        }

        public ValueTask Close() => Writes ? _pipe.Writer.CompleteAsync() : _pipe.Reader.CompleteAsync();
    }

    private FileDescriptor Add(Handle handle)
    {
        var id = Interlocked.Increment(ref _next);
        _handles[id] = handle;
        return id;
    }

    public async ValueTask<DescriptorWriteResult> WriteAsync(
        FileDescriptor fileDescriptor, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        if (fileDescriptor.IsDevNull) return DescriptorWriteResult.Open;
        if (_handles.TryGetValue(fileDescriptor.Id, out var handle))
        {
            if (handle is PipeHandle { Writes: true } pipe) return await pipe.Write(content, cancellationToken).ConfigureAwait(false);
            if (handle is not WriteHandle file) return DescriptorWriteResult.WriteFailure;
            var chars = new char[Encoding.UTF8.GetMaxCharCount(content.Length)];
            var count = file.Decoder.GetChars(content.Span, chars, flush: false);
            var text = new string(chars, 0, count);
            var why = await OnMachine(() => _commands.Write(file.Path, text, _user, append: true)).ConfigureAwait(false);
            return why is null ? DescriptorWriteResult.Open : DescriptorWriteResult.Failure(new OperationError(why + "\n"));
        }
        if (fileDescriptor.Id is not (1 or 2)) return DescriptorWriteResult.WriteFailure;
        lock (_printed)
        {
            var to = fileDescriptor.Id == 1 ? _output : _errors;
            var printed = Encoding.UTF8.GetString(content.Span);
            to.Append(printed);
            if (_output.Length + _errors.Length <= MostOutput) { _both.Append(printed); return DescriptorWriteResult.Open; }
            to.Length = Math.Max(0, to.Length - content.Length);
            _flooded = true;
        }
        await _stop.CancelAsync().ConfigureAwait(false);
        return DescriptorWriteResult.WriteFailure;
    }

    public async ValueTask<DescriptorReadBuffer> ReadAsync(
        FileDescriptor descriptor, DescriptorReadRequest request, CancellationToken cancellationToken)
    {
        if (descriptor.IsDevNull) return DescriptorReadBuffer.EndOfFile;
        return _handles.GetValueOrDefault(descriptor.Id) switch
        {
            ReadHandle file => file.Next(request.MaximumBytes),
            PipeHandle { Writes: false } pipe => await pipe.Next(request, cancellationToken).ConfigureAwait(false),
            _ => DescriptorReadBuffer.Failure(ByteReadResult.ReadFailure),
        };
    }

    public async Task<OperationError?> CloseDescriptorAsync(FileDescriptor descriptor)
    {
        if (descriptor.Id > 2 && _handles.TryRemove(descriptor.Id, out var handle) && handle is PipeHandle pipe)
            await pipe.Close().ConfigureAwait(false);
        return null;
    }

    public Task<PipeCreationResult> CreatePipeAsync(CancellationToken lifetimeToken, CancellationToken cancellationToken)
    {
        // Nothing blocks a writer: the output limit is what stops one that never ends.
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 0, resumeWriterThreshold: 0, useSynchronizationContext: false));
        var read = Add(new PipeHandle(pipe, false, MemoryBudget));
        var write = Add(new PipeHandle(pipe, true, MemoryBudget));
        return Task.FromResult(PipeCreationResult.Created(new PipeDescriptors(read, write)));
    }

    // "<( )": a pipe with a path of its own, read by "done < <( )" or named to a command such as diff.
    public async Task<ReadablePipeCreationResult> CreateReadablePipeAsync(CancellationToken lifetimeToken, CancellationToken cancellationToken)
    {
        var made = await CreatePipeAsync(lifetimeToken, cancellationToken).ConfigureAwait(false);
        var path = "/dev/fd/" + made.Descriptors!.Value.Read.Id.ToString(CultureInfo.InvariantCulture);
        _named[path] = made.Descriptors.Value.Read;
        return ReadablePipeCreationResult.Created(made.Descriptors.Value, new ShellPath(path));
    }

    public ValueTask<FileOpenResult?> TryOpenReadablePipeAsync(FilePathLookup path, CancellationToken cancellationToken)
    {
        if (!_named.TryGetValue(path.ResolveWithoutSymbolicLinks().Path.Path, out var read)
            || !_handles.TryGetValue(read.Id, out var handle) || handle is not PipeHandle pipe)
            return default;
        // A handle of its own, so that closing it leaves the first one to whoever made the pipe.
        return ValueTask.FromResult<FileOpenResult?>(FileOpenResult.Opened(Add(pipe.Again()), null));
    }

    // A simulated command reads files, so a pipe named to it is read to its end and stands there while it runs.
    private async Task<List<string>> FillNamed(List<string> words, CancellationToken cancel)
    {
        var filled = new List<string>();
        foreach (var word in words)
            if (_named.TryGetValue(word, out var read) && _handles.ContainsKey(read.Id) && !filled.Contains(word))
            {
                var text = await Drain(read, cancel).ConfigureAwait(false);
                await OnMachine(() => { _machine.Put(word, text, _user, _user, "600"); return true; }).ConfigureAwait(false);
                filled.Add(word);
            }
        return filled;
    }

    public Task<IReadOnlyList<bool>> GetTerminalStatusesAsync(IReadOnlyList<FileDescriptor> descriptors, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<bool>>(new bool[descriptors.Count]);

    // ---- files -----------------------------------------------------------------------------------

    private sealed class Snapshot(byte[] content) : FileSnapshot(content.Length, true)
    {
        public byte[] Content { get; } = content;
        public override bool TryGetKnownMd5(Span<byte> destination) => false;
    }

    public Task<FileOpenResult> OpenReadAsync(FileSnapshot file, FileReadOpenMode mode, CancellationToken cancellationToken)
    {
        var content = ((Snapshot)file).Content;
        return Task.FromResult(FileOpenResult.Opened(Add(new ReadHandle(content, MemoryBudget)), content.Length));
    }

    public Task<FileOpenResult> OpenWritableFileAsync(
        FilePathLookup path, WritableFileOpenMode mode, FileCreationMode creationMode, FileWriteRetention retention,
        CancellationToken cancellationToken) => OnMachine(() =>
    {
        var (resolved, _) = path.ResolveWithoutSymbolicLinks();
        if (resolved.Path == "/dev/null") return FileOpenResult.Opened(FileDescriptor.ForWritableDevNull(mode), 0);
        var exists = _machine.Files.ContainsKey(Place(resolved.Path));
        if (exists && creationMode == FileCreationMode.CreateNew) return Refused("File exists", OperationErrorKind.AlreadyExists);
        // Writing nothing makes the file, or empties it, and says why it may not be written.
        var keep = mode != WritableFileOpenMode.WriteTruncate;
        return _commands.Write(resolved.Path, "", _user, append: keep) is { } why
            ? Refused(why, Kind(why)) : FileOpenResult.Opened(Add(new WriteHandle(resolved.Path)), null);
    });

    private static FileOpenResult Refused(string why, OperationErrorKind kind) => FileOpenResult.Failed(Error(why, kind));

    private static OperationError Error(string why, OperationErrorKind kind) => new(why + "\n") { Kind = kind };

    private static OperationErrorKind Kind(string why) => why switch
    {
        "No such file or directory" => OperationErrorKind.NotFound,
        "Not a directory" => OperationErrorKind.NotDirectory,
        "Is a directory" => OperationErrorKind.IsDirectory,
        "Permission denied" => OperationErrorKind.PermissionDenied,
        _ => OperationErrorKind.Unknown,
    };

    public Task<IReadOnlyList<FilePathResolutionResult>> ResolvePathsAsync(
        IReadOnlyList<FilePathLookup> paths, FilePathInfoRequest request, FileSnapshotRequest snapshots, CancellationToken cancellationToken)
    {
        // Files that read a file with "." are counted, so that one that reads itself comes to an end.
        if (snapshots == FileSnapshotRequest.Capture && paths.Any(ReadsAnother) && Interlocked.Increment(ref _opened) > MostOpened)
        {
            _stop.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
        }
        return OnMachine<IReadOnlyList<FilePathResolutionResult>>(() => [.. paths.Select(p => Describe(p, snapshots == FileSnapshotRequest.Capture))]);
    }

    private bool ReadsAnother(FilePathLookup lookup) =>
        _machine.Files.TryGetValue(Place(lookup.ResolveWithoutSymbolicLinks().Path.Path), out var file) && Reads().IsMatch(file.Content);

    [GeneratedRegex(@"(?:^|[;&|{(\s])(?:\.|source)\s", RegexOptions.Multiline)]
    private static partial Regex Reads();

    // Where a path leads once every link in it is followed.
    private string Place(string path) => _commands.Follow(_commands.Full(path));

    private FilePathResolutionResult Describe(FilePathLookup lookup, bool capture)
    {
        var (resolved, _) = lookup.ResolveWithoutSymbolicLinks();
        var path = Place(resolved.Path);
        if (path == "/dev/null")
            return FilePathResolutionResult.Success(new FilePathInfo(FilePathKind.CharacterDevice, Metadata(0, _machine.Now, 4 | 2))) with
            {
                File = capture ? FileSnapshotResult.Success(new Snapshot([])) : null
            };
        if (!_machine.Files.TryGetValue(path, out var file))
            return FilePathResolutionResult.Success(FilePathInfo.FromKind(FilePathKind.Missing)) with
            {
                File = capture ? FileSnapshotResult.Failure(Error("No such file or directory", OperationErrorKind.NotFound)) : null
            };
        var bits = new[] { 4, 2, 1 }.Where(bit => _machine.Allows(file, _user, bit)).Sum();
        var kind = file.IsDirectory ? FilePathKind.Directory : FilePathKind.File;
        var result = FilePathResolutionResult.Success(new FilePathInfo(kind,
            Metadata(file.IsDirectory ? 4096 : Math.Max(file.Size, Encoding.UTF8.GetByteCount(file.Content)), InMachineZone(file.Modified), bits)));
        if (!capture) return result;
        var (content, why) = _commands.Read(path, _user);
        return result with
        {
            File = file.IsDirectory ? FileSnapshotResult.NotFile(FilePathKind.Directory)
                : why is null ? FileSnapshotResult.Success(new Snapshot(Encoding.UTF8.GetBytes(content!)))
                : FileSnapshotResult.Failure(Error(why, Kind(why)))
        };
    }

    // The machine's times are read in its own zone, never the computer's.
    private DateTimeOffset InMachineZone(DateTime local) => new(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), _machine.LocalZone.GetUtcOffset(local));

    private static FileMetadata Metadata(long size, DateTimeOffset modified, int bits)
    {
        var access = default(FileAccessRights);
        if ((bits & 4) != 0) access |= FileAccessRights.Read;
        if ((bits & 2) != 0) access |= FileAccessRights.Write;
        if ((bits & 1) != 0) access |= FileAccessRights.Execute;
        return new FileMetadata(size, modified, access, null, null, null, null, null);
    }

    public Task<IReadOnlyList<DirectoryListingResult>> ListDirectoriesAsync(
        IReadOnlyList<FilePathLookup> paths, DirectoryMetadataRequest metadata, DirectorySnapshotRequest snapshots,
        DirectoryAccessPattern accessPattern, CancellationToken cancellationToken) =>
        OnMachine<IReadOnlyList<DirectoryListingResult>>(() => [.. paths.Select(List)]);

    private DirectoryListingResult List(FilePathLookup lookup)
    {
        var path = Place(lookup.ResolveWithoutSymbolicLinks().Path.Path);
        if (!_machine.Files.TryGetValue(path, out var folder))
            return DirectoryListingResult.Failure(Error("No such file or directory", OperationErrorKind.NotFound));
        if (!folder.IsDirectory) return DirectoryListingResult.Failure(Error("Not a directory", OperationErrorKind.NotDirectory));
        if (!_machine.Allows(folder, _user, 4)) return DirectoryListingResult.Failure(Error("Permission denied", OperationErrorKind.PermissionDenied));
        return DirectoryListingResult.Success([.. _commands.Listable(path, _user)
            .Select(c => new DirectoryEntry(c.Name, c.IsDirectory ? FilePathKind.Directory : FilePathKind.File))]);
    }
}
