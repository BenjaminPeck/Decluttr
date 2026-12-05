using System.Text;

namespace Decluttr.Core.Uninstall;

/// <summary>Splitting and building Windows command lines.</summary>
public static class CommandLine
{
    /// <summary>
    /// Splits a registry-style command line into the program and the rest. The program is the
    /// quoted part, or (unquoted) everything up to the first <c>.exe</c>, so unquoted paths with
    /// spaces like <c>C:\Program Files\App\unins000.exe /SILENT</c> work. Environment variables in
    /// the program path are expanded. Returns null if no program can be found.
    /// </summary>
    public static (string Program, string Arguments)? Split(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return null;
        }

        string text = commandLine.Trim();
        string program;
        string rest;

        if (text.StartsWith('"'))
        {
            int close = text.IndexOf('"', 1);
            if (close <= 1)
            {
                return null;
            }

            program = text[1..close];
            rest = text[(close + 1)..];
        }
        else
        {
            int exe = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (exe > 0 && (exe + 4 == text.Length || text[exe + 4] is ' ' or '\t' or '"'))
            {
                program = text[..(exe + 4)];
                rest = text[(exe + 4)..];
            }
            else
            {
                int space = text.IndexOf(' ');
                program = space > 0 ? text[..space] : text;
                rest = space > 0 ? text[space..] : string.Empty;
            }
        }

        program = Environment.ExpandEnvironmentVariables(program.Trim());
        return program.Length == 0 ? null : (program, rest.Trim());
    }

    /// <summary>Quotes one argument the way the Microsoft C runtime parses it.</summary>
    public static string Quote(string argument)
    {
        if (argument.Length > 0 && argument.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0)
        {
            return argument;
        }

        var sb = new StringBuilder("\"");
        int backslashes = 0;
        foreach (char c in argument)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }

            if (c == '"')
            {
                sb.Append('\\', (backslashes * 2) + 1);
            }
            else
            {
                sb.Append('\\', backslashes);
            }

            backslashes = 0;
            sb.Append(c);
        }

        sb.Append('\\', backslashes * 2).Append('"');
        return sb.ToString();
    }

    /// <summary>Builds a full command line: the quoted program followed by the arguments.</summary>
    public static string Build(string program, string arguments) =>
        arguments.Length == 0 ? Quote(program) : Quote(program) + " " + arguments;

    public static string Join(IEnumerable<string> arguments) => string.Join(" ", arguments.Select(Quote));
}
