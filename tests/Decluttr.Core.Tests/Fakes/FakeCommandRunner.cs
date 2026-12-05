using Decluttr.Core.Processes;

namespace Decluttr.Core.Tests.Fakes;

/// <summary>Returns canned results for "file args..." command lines and records what was run.</summary>
public sealed class FakeCommandRunner : ICommandRunner
{
    private readonly Dictionary<string, CommandResult> _results = new(StringComparer.OrdinalIgnoreCase);

    public List<string> Calls { get; } = [];

    public FakeCommandRunner On(string commandLine, string stdout, int exitCode = 0, string stderr = "")
    {
        _results[commandLine] = new CommandResult(exitCode, stdout, stderr);
        return this;
    }

    public FakeCommandRunner OnTimeout(string commandLine)
    {
        _results[commandLine] = new CommandResult(-1, string.Empty, string.Empty, TimedOut: true);
        return this;
    }

    public Task<CommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout,
        CancellationToken cancellationToken, IReadOnlyDictionary<string, string>? environment = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string commandLine = string.Join(' ', new[] { fileName }.Concat(arguments));
        Calls.Add(commandLine);
        return Task.FromResult(_results.TryGetValue(commandLine, out CommandResult? result)
            ? result
            : new CommandResult(1, string.Empty, $"not faked: {commandLine}"));
    }
}
