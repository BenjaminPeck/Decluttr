using System.IO.Abstractions;
using Decluttr.Core.Models;
using Decluttr.Core.Processes;

namespace Decluttr.Core.Scanning.PackageManagers;

/// <summary>One row of <c>winget list</c>.</summary>
public sealed record WingetRow(string Name, string Id, string? Version, string? Source)
{
    /// <summary>Rows like <c>ARP\Machine\X64\...</c> or <c>MSIX\...</c> are local entries winget found, not catalog packages.</summary>
    public bool IsLocalOnly => Id.StartsWith(@"ARP\", StringComparison.OrdinalIgnoreCase) || Id.StartsWith(@"MSIX\", StringComparison.OrdinalIgnoreCase);

    /// <summary>winget shortens long names with an ellipsis.</summary>
    public bool NameIsTruncated => Name.EndsWith('…');
}

/// <summary>
/// Runs <c>winget list</c>. Most rows are apps the registry or Store scanners already found; the
/// inventory attaches their winget ids to those apps, and keeps the rest (e.g. portable packages).
/// </summary>
public sealed class WingetScanner : IAppScanner
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(120);

    private readonly ICommandRunner _runner;
    private readonly IFileSystem _fileSystem;
    private readonly ScanEnvironment _environment;

    public WingetScanner(ICommandRunner runner, IFileSystem fileSystem, ScanEnvironment environment)
    {
        _runner = runner;
        _fileSystem = fileSystem;
        _environment = environment;
    }

    public string Name => "winget";

    public async Task<IReadOnlyList<InstalledItem>> ScanAsync(CancellationToken cancellationToken)
    {
        string? winget = _environment.FindOnPath(_fileSystem, "winget.exe")
            ?? ExistingFile(Path.Combine(_environment.LocalAppData, "Microsoft", "WindowsApps", "winget.exe"));
        if (winget is null)
        {
            return []; // winget isn't installed.
        }

        CommandResult result = await _runner.RunAsync(
            winget,
            ["list", "--accept-source-agreements", "--disable-interactivity"],
            Timeout,
            cancellationToken).ConfigureAwait(false);

        if (result.TimedOut)
        {
            throw new TimeoutException("winget took too long to respond.");
        }

        IReadOnlyList<WingetRow> rows = WingetListParser.Parse(result.StandardOutput);
        if (rows.Count == 0 && !result.Succeeded)
        {
            throw new InvalidOperationException($"winget list failed (exit code {result.ExitCode}).");
        }

        return rows
            .Where(r => !r.IsLocalOnly && !string.IsNullOrWhiteSpace(r.Source))
            .Select(r => new InstalledItem
            {
                Id = "winget:" + r.Id,
                Name = r.Name.TrimEnd('…'),
                Source = InstallSource.Winget,
                Version = r.Version is null or "Unknown" ? null : r.Version,
                Package = new PackageRef { Manager = InstallSource.Winget, PackageId = r.Id, Scope = r.Source, ToolPath = winget },
            })
            .ToList();
    }

    private string? ExistingFile(string path) => _fileSystem.File.Exists(path) ? path : null;
}

/// <summary>
/// Parses winget's fixed-width table. Column positions come from the header line (the line just
/// above the dashed separator), so it works whatever language the headers are in. East Asian wide
/// characters take two columns, as in the console.
/// </summary>
public static class WingetListParser
{
    public static IReadOnlyList<WingetRow> Parse(string output)
    {
        // winget draws a progress spinner with carriage returns; keep only what's after the last one.
        List<string> lines = output
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n')
            .Select(l => l.Contains('\r') ? l[(l.LastIndexOf('\r') + 1)..] : l)
            .ToList();

        int separator = lines.FindIndex(l => l.Trim().Length >= 10 && l.Trim().All(c => c == '-'));
        if (separator < 1)
        {
            return [];
        }

        int[] starts = ColumnStarts(lines[separator - 1]);
        if (starts.Length < 3)
        {
            return [];
        }

        var rows = new List<WingetRow>();
        foreach (string line in lines.Skip(separator + 1))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                break; // End of the table; anything after is a footer or a second table.
            }

            string[] cells = SplitByDisplayColumns(line, starts);
            string name = cells[0];
            string id = cells[1];
            if (name.Length == 0 || id.Length == 0)
            {
                continue;
            }

            string? version = Empty(cells[2]);
            string? source = starts.Length >= 4 ? Empty(cells[^1]) : null;
            rows.Add(new WingetRow(name, id, version, source));
        }

        return rows;
    }

    /// <summary>Display columns where each header word starts.</summary>
    internal static int[] ColumnStarts(string header)
    {
        var starts = new List<int>();
        int column = 0;
        char previous = ' ';
        foreach (char c in header)
        {
            if (c != ' ' && previous == ' ')
            {
                starts.Add(column);
            }

            column += Width(c);
            previous = c;
        }

        return [.. starts];
    }

    internal static string[] SplitByDisplayColumns(string line, int[] starts)
    {
        var cells = new System.Text.StringBuilder[starts.Length];
        for (int i = 0; i < cells.Length; i++)
        {
            cells[i] = new System.Text.StringBuilder();
        }

        int column = 0;
        foreach (char c in line)
        {
            int cell = starts.Length - 1;
            while (cell > 0 && column < starts[cell])
            {
                cell--;
            }

            cells[cell].Append(c);
            column += Width(c);
        }

        return cells.Select(sb => sb.ToString().Trim()).ToArray();
    }

    private static string? Empty(string value) => value.Length == 0 ? null : value;

    /// <summary>Console width of a character: 2 for East Asian wide/full-width, 1 otherwise.</summary>
    private static int Width(char c) => c switch
    {
        >= 'ᄀ' and <= 'ᅟ' => 2,
        >= '⺀' and <= '꓏' => 2,
        >= '가' and <= '힣' => 2,
        >= '豈' and <= '﫿' => 2,
        >= '︰' and <= '﹏' => 2,
        >= '＀' and <= '｠' => 2,
        >= '￠' and <= '￦' => 2,
        _ => 1,
    };
}
